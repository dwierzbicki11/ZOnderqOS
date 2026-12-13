using System;
using System.Collections.Generic;
using ZonderqOS.SystemCore;

internal static class MemoryAllocationTests
{
    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    private static unsafe void Check<T>(T value)
        where T : unmanaged
    {
        var buffer = new NativeScratchBuffer<T>();

        try
        {
            foreach (int size in new[] { 1, 128, 4096, 8192, 500 })
            {
                buffer.Allocate(size);

                Require(buffer.IsAllocated, "Allocation");
                Require(buffer.Length == size, "Length");
                Require(buffer.AsSpan().Length == size, "Span length");

                foreach (T item in buffer.AsSpan())
                    Require(
                        EqualityComparer<T>.Default.Equals(item, default),
                        "Zero initialization");

                buffer[0] = value;
                buffer[size - 1] = value;

                Require(
                    EqualityComparer<T>.Default.Equals(buffer[0], value),
                    "Write/read");

                buffer.Clear();

                Require(
                    EqualityComparer<T>.Default.Equals(buffer[0], default),
                    "Clear");

                if ((long)size * sizeof(T) < 4096)
                    Require(buffer.Pointer == null, "Managed storage");
            }

            buffer.Allocate(0);
            Require(!buffer.IsAllocated, "Zero allocation");

            buffer.Allocate(8192);
            Require(buffer.Pointer != null, "Native allocation");

            buffer.Dispose();
            buffer.Dispose();

            Require(!buffer.IsAllocated, "Disposal");
            Require(buffer.Length == 0, "Disposed length");
            Require(buffer.AsSpan().IsEmpty, "Disposed span");
        }
        finally
        {
            buffer.Dispose();
        }
    }

    public static void Run()
    {
        for (int i = 0; i < 128; i++)
        {
            Check<byte>(42);
            Check<int>(12345);
            Check<float>(1.25f);
        }

        Console.WriteLine("MemoryAllocationTests: PASS");
    }
}
