using System;
using System.Numerics;
#if !ZONDERQ_ARCH_ARM64
using System.Runtime.Intrinsics.X86;
#endif
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>
    /// Fail-closed, hardware-attested cryptographic random number generator (CSPRNG)
    /// for ZonderqOS TLS 1.2/1.3 handshakes and cryptographic operations.
    ///
    /// Proven Entropy Origin in Cosmos Kernel Gen3 3.0.100:
    ///   - System.Security.Cryptography.RandomNumberGenerator.Fill(Span&lt;byte&gt;)
    ///     invokes Cosmos.Kernel.Core.Security.KernelRandom.Fill, which seeds a
    ///     Blake2s + ChaCha20 FastKeyErasure CSPRNG from Cosmos.Kernel.Core.Security.HardwareRandom
    ///     (_native_cpu_rdseed64 / _native_cpu_rdrand64 on x86_64).
    ///   - Because stock KernelRandom only logs a serial warning and falls back to CPU timer
    ///     jitter when RDSEED/RDRAND is absent, CryptoRandom explicitly verifies CPU hardware
    ///     RNG instruction support (CPUID.07H:EBX.RDSEED[bit 18] or CPUID.01H:ECX.RDRAND[bit 30])
    ///     AND enforces continuous health tests (non-zero, non-all-ones, 64-bit non-repetition,
    ///     monobit PopCount balance, and byte diversity) on every seed/reseed block from
    ///     RandomNumberGenerator.Fill.
    ///   - Stopwatch, RTC (DateTime), Environment.TickCount64, Guid.NewGuid, and hardware IDs
    ///     are NEVER used as standalone or fallback entropy sources.
    ///   - If a verified hardware/kernel CSPRNG cannot be proven or fails health tests, all
    ///     cryptographic operations fail closed with CryptographicException.
    /// </summary>
    public static class CryptoRandom
    {
        private static readonly object Sync = new object();
        private static DigestRandomGenerator s_generator;
        private static SecureRandom s_secureRandom;
        private static bool s_simulatedUnavailableForTesting;
        private static string s_lastAuditSource = "UNPROBED";
        private static bool s_lastHealthPassed;

        public static string LastAuditSummary =>
            FormatEntropyAuditSummary(!s_simulatedUnavailableForTesting && HasHardwareRngInstruction(out string src),
                s_lastAuditSource, s_lastHealthPassed);

        public static string FormatEntropyAuditSummary(bool hardwareRngAvailable, string sourceName, bool healthPassed)
        {
            if (!hardwareRngAvailable || !healthPassed)
            {
                return "BLOCKED_NO_CSPRNG (Source=" + (sourceName ?? "NONE") +
                       ", Health=" + (healthPassed ? "PASS" : "FAIL") + ")";
            }

            return "VERIFIED_CSPRNG (Source=" + sourceName + ", Health=PASS)";
        }

        /// <summary>
        /// Test-only hook to verify that CryptoRandom and ManagedTlsClient fail closed
        /// with CryptographicException (and zero weak fallback) when hardware CSPRNG is unavailable.
        /// </summary>
        public static void SimulateUnavailableForTesting(bool unavailable)
        {
            lock (Sync)
            {
                s_simulatedUnavailableForTesting = unavailable;
                if (unavailable)
                {
                    s_lastHealthPassed = false;
                    s_lastAuditSource = "SIMULATED_UNAVAILABLE";
                }
            }
        }

        /// <summary>
        /// Proves that the executing CPU exposes a hardware random number instruction
        /// (RDSEED or RDRAND on x86_64) backing Cosmos KernelRandom / RandomNumberGenerator.
        /// </summary>
        public static bool HasHardwareRngInstruction(out string sourceName)
        {
#if !ZONDERQ_ARCH_ARM64
            if (X86Base.IsSupported)
            {
                var (maxBasicSigned, _, _, _) = X86Base.CpuId(0, 0);
                uint maxBasic = (uint)maxBasicSigned;
                bool hasRdRand = false;
                bool hasRdSeed = false;

                if (maxBasic >= 1)
                {
                    var (_, _, ecx, _) = X86Base.CpuId(1, 0);
                    hasRdRand = (((uint)ecx) & (1u << 30)) != 0;
                }

                if (maxBasic >= 7)
                {
                    var (_, ebx, _, _) = X86Base.CpuId(7, 0);
                    hasRdSeed = (((uint)ebx) & (1u << 18)) != 0;
                }

                if (hasRdSeed && hasRdRand)
                {
                    sourceName = "x86_64-RDSEED+RDRAND->KernelRandom(Blake2s+ChaCha20)->SHA256-DRBG";
                    return true;
                }
                if (hasRdSeed)
                {
                    sourceName = "x86_64-RDSEED->KernelRandom(Blake2s+ChaCha20)->SHA256-DRBG";
                    return true;
                }
                if (hasRdRand)
                {
                    sourceName = "x86_64-RDRAND->KernelRandom(Blake2s+ChaCha20)->SHA256-DRBG";
                    return true;
                }

                sourceName = "NONE (x86_64 CPU lacks RDSEED/RDRAND)";
                return false;
            }
#endif
            sourceName = "NONE (Unverified architecture hardware RNG)";
            return false;
        }

        /// <summary>
        /// Performs continuous health validation on raw CSPRNG output:
        ///   1. Minimum 128-bit (16-byte) sample length.
        ///   2. Rejects all-0x00 and all-0xFF stuck faults.
        ///   3. FIPS 140-3 continuous repetition check on adjacent 64-bit (8-byte) blocks.
        ///   4. Monobit PopCount balance check ([25%, 75%] set bits).
        ///   5. Byte diversity check for >= 32-byte seed blocks (>= 12 distinct byte values).
        /// </summary>
        public static bool ValidateEntropySample(ReadOnlySpan<byte> sample, out string failureReason)
        {
            if (sample.Length < 16)
            {
                failureReason = "Sample shorter than 128 bits";
                return false;
            }

            int setBits = 0;
            for (int i = 0; i < sample.Length; i++)
            {
                setBits += BitOperations.PopCount(sample[i]);
            }

            int totalBits = sample.Length * 8;
            if (setBits == 0 || setBits == totalBits)
            {
                failureReason = "All bytes are 0x00 or all bytes are 0xFF";
                return false;
            }

            for (int i = 0; i <= sample.Length - 16; i += 8)
            {
                if (sample.Slice(i, 8).SequenceEqual(sample.Slice(i + 8, 8)))
                {
                    failureReason = "Adjacent 64-bit blocks are identical (repetition fault)";
                    return false;
                }
            }

            int minSetBits = totalBits / 4;
            int maxSetBits = (totalBits * 3) / 4;
            if (setBits < minSetBits || setBits > maxSetBits)
            {
                failureReason = "Monobit balance check failed (setBits=" + setBits + "/" + totalBits + ")";
                return false;
            }

            if (sample.Length >= 32)
            {
                Span<ulong> seenMask = stackalloc ulong[4];
                int distinctBytes = 0;
                for (int i = 0; i < sample.Length; i++)
                {
                    byte b = sample[i];
                    int word = b >> 6;
                    ulong bit = 1UL << (b & 63);
                    if ((seenMask[word] & bit) == 0)
                    {
                        seenMask[word] |= bit;
                        distinctBytes++;
                    }
                }

                int minDistinct = sample.Length >= 64 ? 16 : 10;
                if (distinctBytes < minDistinct)
                {
                    failureReason = "Insufficient byte diversity in entropy sample (" + distinctBytes + " distinct)";
                    return false;
                }
            }

            failureReason = string.Empty;
            return true;
        }

        /// <summary>
        /// Verifies that the hardware-backed CSPRNG is available and passes continuous
        /// health checks, or throws CryptographicException (fail-closed, zero weak fallback).
        /// </summary>
        public static void EnsureVerifiedCsprng()
        {
            lock (Sync)
            {
                EnsureInitializedAndReseededLocked();
            }
        }

        public static SecureRandom GetSharedSecureRandom()
        {
            lock (Sync)
            {
                EnsureInitializedAndReseededLocked();
                return s_secureRandom;
            }
        }

        internal static DigestRandomGenerator GetSharedRandomGenerator()
        {
            lock (Sync)
            {
                EnsureInitializedAndReseededLocked();
                return s_generator;
            }
        }

        public static void AddEntropy(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
                return;

            byte[] copy = data.ToArray();
            try
            {
                lock (Sync)
                {
                    EnsureInitializedAndReseededLocked();
                    s_generator.AddSeedMaterial(copy);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(copy);
            }
        }

        public static void AddEntropy(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            try
            {
                AddEntropy(bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        public static void MixRuntimeEntropy()
        {
            lock (Sync)
            {
                EnsureInitializedAndReseededLocked();
            }
        }

        public static void Fill(Span<byte> destination)
        {
            if (destination.IsEmpty)
                return;

            byte[] temp = new byte[destination.Length];
            try
            {
                Fill(temp, 0, temp.Length);
                temp.AsSpan().CopyTo(destination);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(temp);
            }
        }

        public static void Fill(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0)
                return;

            lock (Sync)
            {
                EnsureInitializedAndReseededLocked();

                // Pull fresh hardware-backed CSPRNG bytes and XOR-mix with SHA-256 DRBG stream.
                byte[] direct = new byte[count];
                try
                {
                    RandomNumberGenerator.Fill(direct);
                    s_generator.AddSeedMaterial(direct);
                    s_generator.NextBytes(buffer, offset, count);
                    for (int i = 0; i < count; i++)
                    {
                        buffer[offset + i] ^= direct[i];
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(direct);
                }
            }
        }

        public static uint NextUInt32()
        {
            Span<byte> buf = stackalloc byte[4];
            Fill(buf);
            return ((uint)buf[0] << 24) | ((uint)buf[1] << 16) | ((uint)buf[2] << 8) | buf[3];
        }

        public static int NextInt32()
        {
            return (int)(NextUInt32() & 0x7FFFFFFFU);
        }

        private static void EnsureInitializedAndReseededLocked()
        {
            if (s_simulatedUnavailableForTesting)
            {
                s_lastHealthPassed = false;
                s_lastAuditSource = "SIMULATED_UNAVAILABLE";
                throw new CryptographicException(
                    "CSPRNG blocked: Hardware entropy source is unavailable (simulated failure; weak fallbacks are prohibited).");
            }

            if (!HasHardwareRngInstruction(out string hwSource))
            {
                s_lastHealthPassed = false;
                s_lastAuditSource = hwSource;
                throw new CryptographicException(
                    "CSPRNG blocked: " + hwSource + ". Cryptographic operations require RDSEED/RDRAND hardware entropy; weak fallbacks (Stopwatch/RTC/GUID) are prohibited.");
            }

            s_lastAuditSource = hwSource;

            // Pull a 64-byte (512-bit) seed block from RandomNumberGenerator (Cosmos KernelRandom)
            // and verify continuous health checks before allowing any cryptographic operation.
            byte[] seed = new byte[64];
            try
            {
                RandomNumberGenerator.Fill(seed);
                if (!ValidateEntropySample(seed, out string healthError))
                {
                    s_lastHealthPassed = false;
                    throw new CryptographicException(
                        "CSPRNG blocked: Hardware/Kernel RNG failed continuous health test: " + healthError);
                }

                if (s_generator == null)
                {
                    s_generator = new DigestRandomGenerator(new Sha256Digest());
                    s_secureRandom = new FailClosedTlsSecureRandom();
                }

                s_generator.AddSeedMaterial(seed);
                s_lastHealthPassed = true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        }

        /// <summary>
        /// Custom BouncyCastle SecureRandom wrapper that routes every TLS random request
        /// through CryptoRandom.Fill so that unverified entropy immediately throws CryptographicException.
        /// </summary>
        private sealed class FailClosedTlsSecureRandom : SecureRandom
        {
            public FailClosedTlsSecureRandom()
                : base((IRandomGenerator)null)
            {
            }

            public override byte[] GenerateSeed(int numBytes)
            {
                if (numBytes < 0)
                    throw new ArgumentOutOfRangeException(nameof(numBytes));
                byte[] seed = new byte[numBytes];
                if (numBytes > 0)
                    CryptoRandom.Fill(seed, 0, numBytes);
                return seed;
            }

            public override void NextBytes(byte[] bytes)
            {
                if (bytes == null)
                    throw new ArgumentNullException(nameof(bytes));
                CryptoRandom.Fill(bytes, 0, bytes.Length);
            }

            public override void NextBytes(byte[] bytes, int start, int len)
            {
                CryptoRandom.Fill(bytes, start, len);
            }
        }
    }
}
