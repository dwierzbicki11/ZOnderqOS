using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.X509;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>
    /// Pure managed TLS 1.2 / 1.3 client built on BouncyCastle.Cryptography 2.7.0.
    /// Operates directly over any System.IO.Stream (such as Cosmos plugged TcpClient.GetStream())
    /// without platform OpenSSL/SChannel dependencies.
    /// </summary>
    public sealed class ManagedTlsConnection : IDisposable
    {
        private static readonly object CryptoLock = new object();
        private static DigestRandomGenerator s_randomGenerator;
        private static BcTlsCrypto s_sharedCrypto;
        private readonly TlsClientProtocol protocol;
        private bool disposed;

        public Stream Stream => protocol.Stream;

        /// <summary>True when the handshake resumed an earlier session (no certificate chain was sent or checked again).</summary>
        public bool Resumed { get; private set; }

        private ManagedTlsConnection(TlsClientProtocol protocol)
        {
            this.protocol = protocol;
        }

        public static ManagedTlsConnection Connect(Stream transportStream, string serverHost,
            X509Certificate extraTrustedRoot = null)
        {
            return Connect(transportStream, serverHost, extraTrustedRoot, false);
        }

        /// <param name="allowResumption">
        /// Opt-in session resumption (TLS 1.2 session id / ticket, TLS 1.3 PSK ticket) from the bounded
        /// <see cref="TlsSessionCache"/>. The cache key is the exact host name plus the identity of any extra trusted root. Only TLS 1.2 sessions are resumable in BouncyCastle 2.7.0 (a TLS 1.3 session is never marked resumable, so it is simply not cached).
        /// </param>
        public static ManagedTlsConnection Connect(Stream transportStream, string serverHost,
            X509Certificate extraTrustedRoot, bool allowResumption)
        {
            if (transportStream == null)
                throw new ArgumentNullException(nameof(transportStream));
            if (string.IsNullOrWhiteSpace(serverHost))
                throw new ArgumentException("Server host is required for TLS verification.", nameof(serverHost));

            BcTlsCrypto crypto = GetOrCreateSharedCrypto();
            string host = serverHost.Trim();
            string cacheKey = host + "|" + (extraTrustedRoot == null ? string.Empty : extraTrustedRoot.SubjectDN + "#" + extraTrustedRoot.SerialNumber);
            bool resume = allowResumption;
            var client = new ZonderqTlsClient(crypto, host, extraTrustedRoot, resume, cacheKey);
            var protocol = new TlsClientProtocol(transportStream);
            try
            {
                protocol.Connect(client);
                var conn = new ManagedTlsConnection(protocol);
                // A session that was resumed never ran NotifyServerCertificate: the chain was checked when it was created.
                conn.Resumed = client.AttemptedResume && !client.CertificateChecked;
                return conn;
            }
            catch
            {
                // Any failure drops what the cache holds for this host: the next connect starts from scratch.
                if (resume) TlsSessionCache.Remove(cacheKey);
                try { protocol.Close(); } catch { }
                throw;
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try { protocol.Close(); } catch { }
        }

        private static BcTlsCrypto GetOrCreateSharedCrypto()
        {
            lock (CryptoLock)
            {
                // Fail-closed gate: throws CryptographicException before any TLS ClientHello
                // if hardware-backed CSPRNG (RDSEED/RDRAND -> KernelRandom) cannot be verified.
                CryptoRandom.EnsureVerifiedCsprng();

                if (s_sharedCrypto == null)
                {
                    s_randomGenerator = CryptoRandom.GetSharedRandomGenerator();
                    s_sharedCrypto = new BcTlsCrypto(CryptoRandom.GetSharedSecureRandom());
                }

                return s_sharedCrypto;
            }
        }

        private sealed class ZonderqTlsClient : DefaultTlsClient
        {
            private readonly string serverHost;
            private readonly X509Certificate extraTrustedRoot;
            private readonly bool resume;
            private readonly string cacheKey;
            private bool certificateChecked;

            public bool AttemptedResume { get; private set; }
            public bool CertificateChecked => certificateChecked;

            public ZonderqTlsClient(BcTlsCrypto crypto, string serverHost, X509Certificate extraTrustedRoot, bool resume, string cacheKey)
                : base(crypto)
            {
                this.serverHost = serverHost;
                this.extraTrustedRoot = extraTrustedRoot;
                this.resume = resume;
                this.cacheKey = cacheKey;
            }

            public override TlsSession GetSessionToResume()
            {
                if (!resume)
                    return null;
                TlsSession session = TlsSessionCache.Take(cacheKey);
                AttemptedResume = session != null;
                return session;
            }

            public override void NotifyHandshakeComplete()
            {
                base.NotifyHandshakeComplete();
                RememberSession();
            }

            public override void NotifyNewSessionTicket(NewSessionTicket newSessionTicket)
            {
                base.NotifyNewSessionTicket(newSessionTicket);
                // TLS 1.3 sends its tickets after the handshake; each one is a new resumable session.
                RememberSession();
            }

            private void RememberSession()
            {
                // Only a session this client created through a full, verified handshake or resumed from one.
                if (!resume || !certificateChecked && !AttemptedResume)
                    return;
                try
                {
                    TlsSession session = m_context?.Session;
                    if (session != null && session.IsResumable)
                        TlsSessionCache.Put(cacheKey, session);
                }
                catch { }
            }

            protected override ProtocolVersion[] GetSupportedVersions()
            {
                return ProtocolVersion.TLSv13.DownTo(ProtocolVersion.TLSv12);
            }

            protected override IList<ServerName> GetSniServerNames()
            {
                // RFC 6066: IPv4 address literals must not be placed in SNI host_name.
                if (OtaUrlParser.IsIPv4Literal(serverHost))
                    return null;

                return new List<ServerName>(1)
                {
                    new ServerName(NameType.host_name, Encoding.ASCII.GetBytes(serverHost))
                };
            }

            public override TlsAuthentication GetAuthentication()
            {
                return new ZonderqTlsAuthentication(serverHost, extraTrustedRoot, () => certificateChecked = true);
            }
        }

        private sealed class ZonderqTlsAuthentication : ServerOnlyTlsAuthentication
        {
            private readonly string serverHost;
            private readonly X509Certificate extraTrustedRoot;

            private readonly Action onVerified;

            public ZonderqTlsAuthentication(string serverHost, X509Certificate extraTrustedRoot, Action onVerified)
            {
                this.serverHost = serverHost;
                this.extraTrustedRoot = extraTrustedRoot;
                this.onVerified = onVerified;
            }

            public override void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                if (serverCertificate == null || serverCertificate.Certificate == null)
                    throw new TlsFatalAlert(AlertDescription.bad_certificate, "Missing server certificate.");

                var rawList = serverCertificate.Certificate.GetCertificateList();
                if (rawList == null || rawList.Length == 0)
                    throw new TlsFatalAlert(AlertDescription.bad_certificate, "Empty server certificate chain.");

                var parser = new X509CertificateParser();
                var chain = new List<X509Certificate>(rawList.Length);
                for (int i = 0; i < rawList.Length; i++)
                {
                    if (rawList[i] == null)
                        continue;
                    X509Certificate cert = parser.ReadCertificate(rawList[i].GetEncoded());
                    if (cert != null)
                        chain.Add(cert);
                }

                if (!TlsTrustStore.VerifyChain(chain, serverHost, extraTrustedRoot, out string error))
                    throw new TlsFatalAlert(AlertDescription.bad_certificate, error);
                onVerified?.Invoke();
            }
        }
    }
    /// <summary>
    /// Small bounded cache of TLS sessions for resumption. A session is stored only after this client
    /// verified the server's certificate chain and host name for exactly that host name (the key), is used
    /// at most once (TLS 1.3 tickets must not be replayed), expires after 10 minutes and is dropped on any error.
    /// </summary>
    internal static class TlsSessionCache
    {
        public const int MaxEntries = 16;
        public const int MaxPerHost = 4;
        public const int TtlMs = 10 * 60 * 1000;

        private sealed class Entry
        {
            public string Host;
            public TlsSession Session;
            public long Ticks;
        }

        private static readonly object Gate = new object();
        private static readonly List<Entry> Entries = new List<Entry>(MaxEntries + 1);

        public static int Count
        {
            get { lock (Gate) return Entries.Count; }
        }

        public static void Put(string host, TlsSession session)
        {
            if (string.IsNullOrEmpty(host) || session == null)
                return;
            string key = host.ToLowerInvariant();
            lock (Gate)
            {
                PruneLocked();
                int forHost = 0;
                for (int i = 0; i < Entries.Count; i++)
                {
                    if (ReferenceEquals(Entries[i].Session, session))
                        return;
                    if (Entries[i].Host == key) forHost++;
                }
                if (forHost >= MaxPerHost)
                {
                    for (int i = 0; i < Entries.Count; i++)
                    {
                        if (Entries[i].Host == key) { Entries.RemoveAt(i); break; }
                    }
                }
                Entries.Add(new Entry { Host = key, Session = session, Ticks = Stopwatch.GetTimestamp() });
                while (Entries.Count > MaxEntries)
                    Entries.RemoveAt(0);
            }
        }

        /// <summary>The newest session for exactly this host name; it leaves the cache.</summary>
        public static TlsSession Take(string host)
        {
            if (string.IsNullOrEmpty(host))
                return null;
            string key = host.ToLowerInvariant();
            lock (Gate)
            {
                PruneLocked();
                for (int i = Entries.Count - 1; i >= 0; i--)
                {
                    if (Entries[i].Host != key)
                        continue;
                    TlsSession s = Entries[i].Session;
                    Entries.RemoveAt(i);
                    return s != null && s.IsResumable ? s : null;
                }
                return null;
            }
        }

        public static void Remove(string host)
        {
            if (string.IsNullOrEmpty(host))
                return;
            string key = host.ToLowerInvariant();
            lock (Gate)
            {
                for (int i = Entries.Count - 1; i >= 0; i--)
                {
                    if (Entries[i].Host == key)
                        Entries.RemoveAt(i);
                }
            }
        }

        public static void Clear()
        {
            lock (Gate) Entries.Clear();
        }

        private static void PruneLocked()
        {
            long now = Stopwatch.GetTimestamp();
            long ttl = (long)TtlMs * Stopwatch.Frequency / 1000;
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                if (now - Entries[i].Ticks > ttl)
                    Entries.RemoveAt(i);
            }
        }
    }
}
