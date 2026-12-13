using System;
using System.IO;

namespace ZonderqOS.SystemCore.Updates
{
    /// <summary>
    /// Random-access, read-only byte source for the ISO 9660 reader. Plain C#, so the
    /// reader runs unchanged on the host (tests) and inside the OS.
    /// </summary>
    public interface IIsoSource
    {
        long Length { get; }

        /// <summary>Reads exactly <paramref name="count"/> bytes at <paramref name="offset"/>; false when that range is not fully available.</summary>
        bool TryRead(long offset, byte[] buffer, int count);
    }

    /// <summary>An in-memory image (tests, small images).</summary>
    public sealed class IsoMemorySource : IIsoSource
    {
        private readonly byte[] data;

        public IsoMemorySource(byte[] image)
        {
            data = image ?? Array.Empty<byte>();
        }

        public long Length => data.Length;

        public bool TryRead(long offset, byte[] buffer, int count)
        {
            if (buffer == null || count < 0 || count > buffer.Length || offset < 0 ||
                offset > data.Length || count > data.Length - offset)
                return false;
            Buffer.BlockCopy(data, (int)offset, buffer, 0, count);
            return true;
        }
    }

    /// <summary>An image on disk, read through a FileStream with no caching of its own.</summary>
    public sealed class IsoFileSource : IIsoSource, IDisposable
    {
        private readonly FileStream stream;
        private readonly long length;

        public IsoFileSource(string path)
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read);
            length = stream.Length;
        }

        public long Length => length;

        public bool TryRead(long offset, byte[] buffer, int count)
        {
            if (buffer == null || count < 0 || count > buffer.Length || offset < 0 ||
                offset > length || count > length - offset)
                return false;
            try
            {
                stream.Seek(offset, SeekOrigin.Begin);
                int done = 0;
                while (done < count)
                {
                    int n = stream.Read(buffer, done, count - done);
                    if (n <= 0)
                        return false;
                    done += n;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            stream.Dispose();
        }
    }
}
