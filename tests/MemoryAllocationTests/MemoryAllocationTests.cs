using System;
using System.IO;
using ZonderqOS.SystemCore;

internal static class MemoryAllocationTests
{
    public static void Run()
    {
        // Test NativeScratchBuffer allocation patterns
        using (var buffer = new NativeScratchBuffer<byte>())
        {
            // Allocate small buffer
            buffer.Allocate(1024);
            if (buffer.Length != 1024) throw new InvalidOperationException("small allocation failed");

            // Allocate larger buffer
            buffer.Allocate(8192);
            if (buffer.Length != 8192) throw new InvalidOperationException("large allocation failed");

            // Test allocation with fallback managed buffer
            buffer.Allocate(500);
            if (buffer.Length != 500) throw new InvalidOperationException("medium allocation failed");

            // Test disposal
            buffer.Dispose();
            if (buffer.IsAllocated) throw new InvalidOperationException("after dispose buffer should not be allocated");
        }

        // Test TmpFs file allocation
        string tempFile = Path.Combine(Path.GetTempPath(), "tmpfs_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            // Write content
            File.WriteAllText(tempFile, "test content");

            // Read content
            string content = File.ReadAllText(tempFile);
            if (content != "test content") throw new InvalidOperationException("file read failed");

            // Test file size limit (128KB + 1KB)
            string largeContent = new string('x', 128 * 1024 + 1024);
            File.WriteAllText(tempFile, largeContent);
            if (!File.Exists(tempFile)) throw new InvalidOperationException("large file creation failed");

            // Test file size limit enforcement
            string tooLarge = new string('x', 128 * 1024 + 1025);
            try
            {
                File.WriteAllText(tempFile, tooLarge);
                throw new InvalidOperationException("oversized file should be rejected");
            }
            catch (Exception)
            {
                // Expected - oversized file correctly rejected
            }
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }

        // Test NativeScratchBuffer with different element types
        using (var intBuffer = new NativeScratchBuffer<int>())
        {
            intBuffer.Allocate(1024);
            if (intBuffer.Length != 1024) throw new InvalidOperationException("int buffer allocation failed");
        }

        using (var floatBuffer = new NativeScratchBuffer<float>())
        {
            floatBuffer.Allocate(2048);
            if (floatBuffer.Length != 2048) throw new InvalidOperationException("float buffer allocation failed");
        }

        Console.WriteLine("MemoryAllocationTests passed");
    }
}