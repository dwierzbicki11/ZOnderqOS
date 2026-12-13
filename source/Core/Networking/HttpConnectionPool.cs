using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>One TCP (and TLS) connection of the HTTP client, optionally owned by the pool.</summary>
    internal sealed class HttpConnection
    {
        public string Key;
        public TcpClient Tcp;
        public NetworkStream Net;
        public ManagedTlsConnection Tls;
        /// <summary>The stream requests are written to and responses read from (TLS stream or the socket stream).</summary>
        public Stream Io;
        /// <summary>Requests already served on this connection.</summary>
        public int Requests;
        public long IdleSinceTicks;
        /// <summary>True when the pool counts this connection against its per-host limit.</summary>
        public bool Counted;
        public int Generation;

        /// <summary>Closes everything in the order the non-pooled client always used.</summary>
        public void Close()
        {
            try { Tls?.Dispose(); } catch { }
            try { Net?.Close(); } catch { }
            HttpConnectionPool.SafeCloseTcpClient(Tcp);
        }
    }

    /// <summary>
    /// Bounded pool of persistent HTTP/1.1 connections, keyed by scheme, host and port. A connection
    /// serves one request at a time (checkout is exclusive) and is only put back after its response
    /// ended exactly at its framing boundary. All limits are fixed: 4 connections per host (busy and
    /// idle), 8 idle in total, 15 s idle time, 100 requests per connection.
    /// </summary>
    public static class HttpConnectionPool
    {
        public const int MaxConnectionsPerHost = 4;
        public const int MaxIdleConnections = 8;
        public const int IdleTimeoutMs = 15000;
        public const int MaxRequestsPerConnection = 100;

        private static readonly object Gate = new object();
        private static readonly List<HttpConnection> Idle = new List<HttpConnection>(MaxIdleConnections + 1);
        private static readonly Dictionary<string, int> Counts = new Dictionary<string, int>();
        private static int s_generation;

        // Counters since start (the browser prints them; tests compare them with the server's view).
        private static long s_requests, s_connects, s_tlsFull, s_tlsResumed, s_reused, s_staleRetries;

        public static long Requests => Interlocked.Read(ref s_requests);
        public static long TcpConnects => Interlocked.Read(ref s_connects);
        public static long TlsFullHandshakes => Interlocked.Read(ref s_tlsFull);
        public static long TlsResumedHandshakes => Interlocked.Read(ref s_tlsResumed);
        public static long ReusedConnections => Interlocked.Read(ref s_reused);
        public static long StaleRetries => Interlocked.Read(ref s_staleRetries);

        internal static void CountRequest() => Interlocked.Increment(ref s_requests);
        internal static void CountConnect() => Interlocked.Increment(ref s_connects);
        internal static void CountTls(bool resumed)
        {
            if (resumed) Interlocked.Increment(ref s_tlsResumed); else Interlocked.Increment(ref s_tlsFull);
        }
        internal static void CountReuse() => Interlocked.Increment(ref s_reused);
        internal static void CountStaleRetry() => Interlocked.Increment(ref s_staleRetries);

        /// <summary>Connections that exist now (busy + idle) that the pool counts.</summary>
        public static int OpenConnections
        {
            get
            {
                lock (Gate)
                {
                    int n = 0;
                    foreach (KeyValuePair<string, int> kv in Counts) n += kv.Value;
                    return n;
                }
            }
        }

        public static int IdleConnections
        {
            get { lock (Gate) return Idle.Count; }
        }

        /// <summary>One-line state for logs: "open 3 idle 2 | requests 40 connects 6 tls 4+2 reused 34 retries 0".</summary>
        public static string Describe()
        {
            return "open " + OpenConnections + " idle " + IdleConnections + " | requests " + Requests + " connects " + TcpConnects +
                   " tls " + TlsFullHandshakes + "+" + TlsResumedHandshakes + "r reused " + ReusedConnections + " retries " + StaleRetries;
        }

        /// <summary>
        /// Takes an idle connection for <paramref name="key"/> (null when there is none) or, when the host has
        /// room, reserves a slot for a new one (<paramref name="reserved"/>). When the host is at its limit the call
        /// waits (polling) up to <paramref name="waitMs"/> for a connection to come back; after that it returns
        /// null without a slot and the caller reports saturation without opening another connection.
        /// </summary>
        internal static HttpConnection Acquire(string key, HttpCancellation cancel, int waitMs, bool forceFresh, out bool reserved)
        {
            reserved = false;
            long deadline = Stopwatch.GetTimestamp() + (long)waitMs * Stopwatch.Frequency / 1000;
            List<HttpConnection> toClose = null;
            try
            {
                while (true)
                {
                    if (cancel != null && cancel.IsCancelled) return null;
                    lock (Gate)
                    {
                        SweepLocked(ref toClose);
                        if (!forceFresh)
                        {
                            for (int i = Idle.Count - 1; i >= 0; i--)
                            {
                                HttpConnection c = Idle[i];
                                if (c.Key != key) continue;
                                Idle.RemoveAt(i);
                                if (LooksClosed(c))
                                {
                                    Forget(c);
                                    (toClose ?? (toClose = new List<HttpConnection>(2))).Add(c);
                                    continue;
                                }
                                return c;
                            }
                        }
                        Counts.TryGetValue(key, out int have);
                        if (have < MaxConnectionsPerHost)
                        {
                            Counts[key] = have + 1;
                            reserved = true;
                            return null;
                        }
                    }
                    if (toClose != null) { CloseList(toClose); toClose = null; }
                    if ((cancel != null && cancel.IsCancelled) || Stopwatch.GetTimestamp() >= deadline)
                        return null;
                    Thread.Sleep(20);
                }
            }
            finally
            {
                if (toClose != null) CloseList(toClose);
            }
        }

        /// <summary>The connection came back after a response that ended exactly at its boundary.</summary>
        internal static void Release(HttpConnection c)
        {
            List<HttpConnection> toClose = null;
            lock (Gate)
            {
                c.Requests++;
                if (!c.Counted || c.Generation != s_generation || c.Requests >= MaxRequestsPerConnection)
                {
                    if (c.Counted) Forget(c);
                    (toClose = new List<HttpConnection>(1)).Add(c);
                }
                else
                {
                    c.IdleSinceTicks = Stopwatch.GetTimestamp();
                    Idle.Add(c);
                    while (Idle.Count > MaxIdleConnections)
                    {
                        HttpConnection oldest = Idle[0];
                        Idle.RemoveAt(0);
                        Forget(oldest);
                        (toClose ?? (toClose = new List<HttpConnection>(1))).Add(oldest);
                    }
                    SweepLocked(ref toClose);
                }
            }
            if (toClose != null) CloseList(toClose);
        }

        /// <summary>Closes the connection and gives its slot back (any failure, half-read response, cancel).</summary>
        internal static void Discard(HttpConnection c)
        {
            if (c == null) return;
            if (c.Counted)
            {
                lock (Gate) { Forget(c); }
            }
            c.Close();
        }

        /// <summary>Closes the idle connections that were idle longer than the idle timeout.</summary>
        public static void Sweep()
        {
            List<HttpConnection> toClose = null;
            lock (Gate)
            {
                if (Idle.Count == 0) return;
                SweepLocked(ref toClose);
            }
            if (toClose != null) CloseList(toClose);
        }

        /// <summary>
        /// Closes every idle connection now and makes the busy ones close when they finish (link down,
        /// DHCP renewal, address change). New requests open fresh connections.
        /// </summary>
        public static void CloseAll()
        {
            List<HttpConnection> toClose;
            lock (Gate)
            {
                s_generation++;
                toClose = new List<HttpConnection>(Idle);
                Idle.Clear();
                for (int i = 0; i < toClose.Count; i++) Forget(toClose[i]);
            }
            CloseList(toClose);
        }

        private static void SweepLocked(ref List<HttpConnection> toClose)
        {
            if (Idle.Count == 0) return;
            long now = Stopwatch.GetTimestamp();
            long limit = (long)IdleTimeoutMs * Stopwatch.Frequency / 1000;
            for (int i = Idle.Count - 1; i >= 0; i--)
            {
                HttpConnection c = Idle[i];
                if (now - c.IdleSinceTicks <= limit && c.Generation == s_generation) continue;
                Idle.RemoveAt(i);
                Forget(c);
                (toClose ?? (toClose = new List<HttpConnection>(2))).Add(c);
            }
        }

        private static void Forget(HttpConnection c)
        {
            if (!c.Counted) return;
            c.Counted = false;
            if (Counts.TryGetValue(c.Key, out int n))
            {
                if (n <= 1) Counts.Remove(c.Key); else Counts[c.Key] = n - 1;
            }
        }

        internal static int CurrentGeneration
        {
            get { lock (Gate) return s_generation; }
        }

        private static void CloseList(List<HttpConnection> list)
        {
            for (int i = 0; i < list.Count; i++)
                list[i].Close();
        }

        /// <summary>
        /// True when the server closed (or sent anything on) an idle connection: a connection that is
        /// readable while no request is outstanding cannot be reused. Where the socket cannot say, the
        /// connection is assumed fine and the single transparent retry covers the rest.
        /// </summary>
        private static bool LooksClosed(HttpConnection c)
        {
            try
            {
                Socket s = c.Tcp?.Client;
                if (s == null) return true;
                if (!s.Connected) return true;
                return s.Poll(0, SelectMode.SelectRead);
            }
            catch (ObjectDisposedException) { return true; }
            catch (SocketException) { return true; }
            catch { return false; }
        }

        internal static void SafeCloseTcpClient(TcpClient client)
        {
            if (client == null)
                return;
            try { client.Client?.Close(1000); } catch { }
            try { client.Close(); } catch { }
        }
    }
}
