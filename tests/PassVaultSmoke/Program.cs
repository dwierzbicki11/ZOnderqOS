using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ZonderqOS;
using ZonderqOS.SystemCore.Networking;

// Host-side functional tests for PassVault: real encryption, real files on disk,
// legacy v2/v3/v4 fixtures produced by the historical writers, and injected I/O faults.
internal static class Program
{
    private static int failures;
    private static int passes;

    private static void Check(bool condition, string name)
    {
        if (condition)
        {
            passes++;
            Console.WriteLine("PASS " + name);
        }
        else
        {
            failures++;
            Console.WriteLine("FAIL " + name);
        }
    }

    private static List<PassVaultEntry> SampleEntries()
    {
        return new List<PassVaultEntry>
        {
            new PassVaultEntry { Title = "Mail", Username = "alice", Password = "c0rrect-Horse!", Category = "Web", Notes = "primary" },
            new PassVaultEntry { Title = "Bank|Main", Username = "alice", Password = "p@ss|w0rd", Category = "Finance", Notes = "pipe gets cleaned" },
            new PassVaultEntry { Title = "Zażółć", Username = "ünï", Password = "x", Category = "UTF8", Notes = "" },
        };
    }

    private static bool SameEntries(IList<PassVaultEntry> a, IList<PassVaultEntry> b)
    {
        return PassVaultFormat.Serialize(a) == PassVaultFormat.Serialize(b);
    }

    private static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "passvault-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RoundTripOnDisk(root);
            EmptyVaultHasNoDemoSecrets(root);
            LegacyFixturesOpen();
            TamperDetection();
            HeaderHandling();
            WriteFailuresKeepPreviousVault();
            InterruptedCommitRecovery();
            VerifyFailureKeepsPreviousVault();
            SecretValidation();
            PasswordGenerator();
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine("PassVaultSmoke: " + passes + " passed, " + failures + " failed");
        return failures == 0 ? 0 : 1;
    }

    // Create -> Save -> Close -> Reopen -> Unlock -> Verify entries, on a real file.
    private static void RoundTripOnDisk(string root)
    {
        var fs = PassVaultDiskFileSystem.Instance;
        string path = Path.Combine(root, "home", "alice", ".zonderq-vault.enc");
        var entries = SampleEntries();

        PassVaultSaveResult save = PassVaultStore.Save(fs, path, entries, "Master-Pass-2026", "salt-A", "nonce-1");
        Check(save.Succeeded, "roundtrip: save succeeds");
        Check(File.Exists(path) && !File.Exists(path + ".new") && !File.Exists(path + ".bak"), "roundtrip: only committed file remains");

        string[] lines = File.ReadAllLines(path);
        Check(lines[0] == PassVaultFormat.HeaderV4, "roundtrip: file is v4");
        Check(PassVaultFormat.TryReadHeader(lines, out _), "roundtrip: header readable after reopen");
        Check(!File.ReadAllText(path).Contains("c0rrect-Horse!"), "roundtrip: plaintext password not on disk");

        var opened = new List<PassVaultEntry>();
        PassVaultOpenStatus st = PassVaultFormat.Open(lines, "Master-Pass-2026", opened, out string ver, out string salt);
        Check(st == PassVaultOpenStatus.Success, "roundtrip: reopen + unlock succeeds");
        Check(ver == PassVaultFormat.HeaderV4 && salt == "salt-A", "roundtrip: version and salt reported");
        Check(opened.Count == 3 && opened[0].Password == "c0rrect-Horse!" && opened[2].Title == "Zażółć", "roundtrip: entries match");
        Check(opened[1].Password == "p@ss/w0rd", "roundtrip: separator sanitised");

        var untouched = new List<PassVaultEntry> { new PassVaultEntry { Title = "keep" } };
        st = PassVaultFormat.Open(lines, "wrong-password", untouched, out _, out _);
        Check(st == PassVaultOpenStatus.WrongSecret, "roundtrip: wrong secret rejected");
        Check(untouched.Count == 1 && untouched[0].Title == "keep", "roundtrip: failed open leaves caller list untouched");

        // Second save replaces the first and keeps it readable.
        entries.Add(new PassVaultEntry { Title = "Added", Username = "u", Password = "p", Category = "c", Notes = "n" });
        save = PassVaultStore.Save(fs, path, entries, "Master-Pass-2026", "salt-A", "nonce-2");
        Check(save.Succeeded && !File.Exists(path + ".bak"), "roundtrip: resave succeeds and backup removed");
        opened.Clear();
        st = PassVaultFormat.Open(File.ReadAllLines(path), "Master-Pass-2026", opened, out _, out _);
        Check(st == PassVaultOpenStatus.Success && opened.Count == 4, "roundtrip: resaved vault reopens with 4 entries");

        // Master password change: new secret + salt, old secret no longer works.
        save = PassVaultStore.Save(fs, path, entries, "New-Master-Pass", "salt-B", "nonce-3");
        lines = File.ReadAllLines(path);
        Check(save.Succeeded && PassVaultFormat.Open(lines, "New-Master-Pass", opened, out _, out _) == PassVaultOpenStatus.Success,
            "roundtrip: changed master password unlocks");
        Check(PassVaultFormat.Open(lines, "Master-Pass-2026", new List<PassVaultEntry>(), out _, out _) == PassVaultOpenStatus.WrongSecret,
            "roundtrip: previous master password rejected");
    }

    private static void EmptyVaultHasNoDemoSecrets(string root)
    {
        var fs = PassVaultDiskFileSystem.Instance;
        string path = Path.Combine(root, "empty", ".zonderq-vault.enc");
        PassVaultSaveResult save = PassVaultStore.Save(fs, path, new List<PassVaultEntry>(), "Empty-Vault-1", "s", "n");
        var opened = new List<PassVaultEntry> { new PassVaultEntry { Title = "stale" } };
        PassVaultOpenStatus st = PassVaultFormat.Open(File.ReadAllLines(path), "Empty-Vault-1", opened, out _, out _);
        Check(save.Succeeded && st == PassVaultOpenStatus.Success && opened.Count == 0, "empty vault: reopens with zero entries (no demo secrets)");
    }

    // ---------------------------------------------------------------------
    // Historical writers, transcribed from the released code paths:
    //   v2: commit 69258ac3 PassVaultApp.SaveEncryptedVault
    //   v3: tag v2.1.0-alpha PassVaultApp.SaveEncryptedVault
    //   v4: commit 44fdf632 PassVaultApp.SaveEncryptedVault (v2.1.0-alpha ISO)
    // They intentionally do not call PassVaultFormat.EncodeV4.
    // ---------------------------------------------------------------------
    private static string LegacySerialize(IList<PassVaultEntry> entries)
    {
        var sw = new StringWriter();
        sw.WriteLine(entries.Count);
        foreach (var e in entries)
            sw.WriteLine(e.Title + "|" + e.Username + "|" + e.Password + "|" + e.Category + "|" + e.Notes);
        return sw.ToString();
    }

    private static string Hex(byte[] b)
    {
        var sb = new StringBuilder();
        foreach (byte x in b) sb.Append(x.ToString("X2"));
        return sb.ToString();
    }

    private static byte[] Unhex(string h)
    {
        byte[] r = new byte[h.Length / 2];
        for (int i = 0; i < r.Length; i++) r[i] = Convert.ToByte(h.Substring(i * 2, 2), 16);
        return r;
    }

    private static byte[] OldCtr(byte[] input, string keyHex, string nonce)
    {
        byte[] output = new byte[input.Length];
        int block = 0, offset = 0;
        while (offset < input.Length)
        {
            byte[] k = Unhex(Crypto.ComputeSha256("CTR:" + keyHex + ":" + nonce + ":" + block));
            int take = Math.Min(k.Length, input.Length - offset);
            for (int i = 0; i < take; i++) output[offset + i] = (byte)(input[offset + i] ^ k[i]);
            offset += take;
            block++;
        }
        return output;
    }

    private static string[] WriteV2(IList<PassVaultEntry> entries, string pin, string salt)
    {
        string serialized = LegacySerialize(entries);
        byte[] plain = new byte[serialized.Length];
        for (int i = 0; i < serialized.Length; i++) plain[i] = (byte)serialized[i];
        string pinHash = Crypto.ComputeSha256("VAULT_HASH:" + salt + ":" + pin);
        string key = Crypto.ComputeSha256("KEY:" + pin + ":" + salt);
        string macKey = Crypto.ComputeSha256("MAC:" + pin + ":" + salt);
        byte[] keyBytes = Unhex(key);
        byte[] cipher = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++)
            cipher[i] = (byte)(plain[i] ^ keyBytes[i % keyBytes.Length] ^ ((i * 37) & 0xFF));
        string cipherHex = Hex(cipher);
        return new[] { "ZONDERQ_VAULT_v2", salt, pinHash, Crypto.ComputeSha256(cipherHex + macKey), cipherHex };
    }

    private static string[] WriteV3(IList<PassVaultEntry> entries, string pin, string salt, string nonce)
    {
        string pinHash = Crypto.ComputeSha256("VAULT_HASH:" + salt + ":" + pin);
        string key = Crypto.ComputeSha256("KEY:" + pin + ":" + salt);
        string macKey = Crypto.ComputeSha256("MAC:" + pin + ":" + salt);
        string cipherHex = Hex(OldCtr(Encoding.UTF8.GetBytes(LegacySerialize(entries)), key, nonce));
        string tag = Crypto.ComputeHmacSha256(macKey, "v3:" + salt + ":" + pinHash + ":" + nonce + ":" + cipherHex);
        return new[] { "ZONDERQ_VAULT_v3", salt, pinHash, tag, nonce, cipherHex };
    }

    private static string[] WriteV4(IList<PassVaultEntry> entries, string pin, string salt, string nonce)
    {
        string pinHash = Crypto.HashPasswordV2(pin, "VAULT_PIN:" + salt, Crypto.PasswordHashIterations);
        string masterDerived = Crypto.HashPasswordV2(pin, "VAULT_MASTER:" + salt, Crypto.PasswordHashIterations);
        string key = Crypto.ComputeSha256("KEY:" + masterDerived + ":" + salt);
        string macKey = Crypto.ComputeSha256("MAC:" + masterDerived + ":" + salt);
        string cipherHex = Hex(OldCtr(Encoding.UTF8.GetBytes(LegacySerialize(entries)), key, nonce));
        string tag = Crypto.ComputeHmacSha256(macKey, "v4:" + salt + ":" + pinHash + ":" + nonce + ":" + cipherHex);
        return new[] { "ZONDERQ_VAULT_v4", salt, pinHash, tag, nonce, cipherHex };
    }

    private static List<PassVaultEntry> AsciiEntries()
    {
        return new List<PassVaultEntry>
        {
            new PassVaultEntry { Title = "Router", Username = "admin", Password = "Legacy-Secret-1", Category = "Network", Notes = "n1" },
            new PassVaultEntry { Title = "SSH", Username = "root", Password = "Legacy-Secret-2", Category = "Server", Notes = "n2" },
        };
    }

    private static void LegacyFixturesOpen()
    {
        var expected = AsciiEntries();
        var fixtures = new[]
        {
            ("v2", WriteV2(expected, "4821", "ZONDERQ_VAULT_SECURE_SALT_2026")),
            ("v3", WriteV3(expected, "4821", "SALT3", "NONCE3")),
            ("v4", WriteV4(expected, "4821", "SALT4", "NONCE4")),
        };

        foreach (var (name, lines) in fixtures)
        {
            var opened = new List<PassVaultEntry>();
            PassVaultOpenStatus st = PassVaultFormat.Open(lines, "4821", opened, out string ver, out _);
            Check(st == PassVaultOpenStatus.Success && SameEntries(opened, expected), "legacy " + name + ": opens with the original PIN");
            Check(ver == "ZONDERQ_VAULT_" + name, "legacy " + name + ": version detected");
            Check(PassVaultFormat.Open(lines, "0000", new List<PassVaultEntry>(), out _, out _) == PassVaultOpenStatus.WrongSecret,
                "legacy " + name + ": wrong PIN rejected");
        }

        // Migration path: legacy v2 -> verified v4 save via the store, original kept until commit.
        var mem = new MemoryFs();
        string path = "/root/.zonderq-vault.enc";
        mem.Files[path] = WriteV2(expected, "4821", "ZONDERQ_VAULT_SECURE_SALT_2026");
        var loaded = new List<PassVaultEntry>();
        PassVaultFormat.Open(mem.Files[path], "4821", loaded, out _, out string v2salt);
        PassVaultSaveResult upgrade = PassVaultStore.Save(mem, path, loaded, "4821", v2salt, "N");
        var reopened = new List<PassVaultEntry>();
        Check(upgrade.Succeeded && mem.Files[path][0] == PassVaultFormat.HeaderV4 &&
              PassVaultFormat.Open(mem.Files[path], "4821", reopened, out _, out _) == PassVaultOpenStatus.Success &&
              SameEntries(reopened, expected), "migration v2 -> v4: data preserved and reopens");

        mem.Files[path] = WriteV2(expected, "4821", "ZONDERQ_VAULT_SECURE_SALT_2026");
        string[] originalV2 = mem.Files[path];
        mem.FailWriteWith = new IOException("No space left on device");
        upgrade = PassVaultStore.Save(mem, path, loaded, "4821", v2salt, "N");
        mem.FailWriteWith = null;
        Check(!upgrade.Succeeded && ReferenceEquals(mem.Files[path], originalV2), "migration v2 -> v4: failed upgrade keeps v2 file");
    }

    private static void TamperDetection()
    {
        var fixtures = new[]
        {
            WriteV3(AsciiEntries(), "4821", "S", "N"),
            WriteV4(AsciiEntries(), "4821", "S", "N"),
        };
        foreach (string[] original in fixtures)
        {
            string[] lines = (string[])original.Clone();
            char[] c = lines[5].ToCharArray();
            c[0] = c[0] == 'A' ? 'B' : 'A';
            lines[5] = new string(c);
            Check(PassVaultFormat.Open(lines, "4821", new List<PassVaultEntry>(), out _, out _) == PassVaultOpenStatus.IntegrityFailure,
                "tamper " + original[0] + ": modified ciphertext detected");
        }
        string[] v2 = WriteV2(AsciiEntries(), "4821", "S");
        v2[4] = "00" + v2[4].Substring(2);
        Check(PassVaultFormat.Open(v2, "4821", new List<PassVaultEntry>(), out _, out _) == PassVaultOpenStatus.IntegrityFailure,
            "tamper v2: modified ciphertext detected");
    }

    private static void HeaderHandling()
    {
        Check(!PassVaultFormat.TryReadHeader(new[] { "garbage" }, out _), "header: garbage rejected");
        Check(!PassVaultFormat.TryReadHeader(new[] { PassVaultFormat.HeaderV4, "s" }, out _), "header: truncated v4 rejected");
        Check(PassVaultFormat.Open(new[] { "ZONDERQ_VAULT_v9", "a", "b", "c", "d", "e" }, "x", new List<PassVaultEntry>(), out _, out _)
              == PassVaultOpenStatus.UnsupportedVersion, "header: future version reported as unsupported");
        Check(PassVaultFormat.Open(new string[0], "x", new List<PassVaultEntry>(), out _, out _) == PassVaultOpenStatus.Corrupted,
            "header: empty file reported as corrupted");

        var mem = new MemoryFs();
        mem.Files["/v.bak"] = new[] { "x" };
        Check(PassVaultStore.AnyVaultFileExists(mem, "/v"), "header: leftover backup blocks new-vault creation");
    }

    private static string[] SeedVault(MemoryFs mem, string path)
    {
        PassVaultSaveResult r = PassVaultStore.Save(mem, path, AsciiEntries(), "Seed-Password", "S", "N0");
        if (!r.Succeeded) throw new Exception("seed failed");
        return mem.Files[path];
    }

    private static void WriteFailuresKeepPreviousVault()
    {
        string path = "/home/bob/.zonderq-vault.enc";
        var cases = new (Exception error, string expect, string name)[]
        {
            (new IOException("No space left on device"), "disk full", "disk full"),
            (new UnauthorizedAccessException("denied"), "permission denied", "permission denied"),
        };
        foreach (var (error, expect, name) in cases)
        {
            var mem = new MemoryFs();
            string[] original = SeedVault(mem, path);
            mem.FailWriteWith = error;
            var changed = SampleEntries();
            PassVaultSaveResult r = PassVaultStore.Save(mem, path, changed, "Seed-Password", "S", "N1");
            Check(!r.Succeeded && r.Status == PassVaultSaveStatus.WriteFailed, "write failure (" + name + "): reported as failure");
            Check(r.Message.Contains(expect) && !r.Message.Contains("Seed-Password"), "write failure (" + name + "): message names cause, no secret");
            Check(ReferenceEquals(mem.Files[path], original) && !mem.Files.ContainsKey(path + ".new"),
                "write failure (" + name + "): previous vault untouched, temp removed");
        }

        // Commit (rename) failure restores the previous vault.
        var m2 = new MemoryFs();
        string[] before = SeedVault(m2, path);
        m2.FailMoveTo = path;
        PassVaultSaveResult cr = PassVaultStore.Save(m2, path, SampleEntries(), "Seed-Password", "S", "N2");
        Check(!cr.Succeeded && cr.Status == PassVaultSaveStatus.CommitFailed, "commit failure: reported as failure");
        var reopened = new List<PassVaultEntry>();
        Check(ReferenceEquals(m2.Files[path], before) &&
              PassVaultFormat.Open(m2.Files[path], "Seed-Password", reopened, out _, out _) == PassVaultOpenStatus.Success &&
              SameEntries(reopened, AsciiEntries()), "commit failure: previous vault restored and readable");
    }

    private static void InterruptedCommitRecovery()
    {
        // Simulated power loss after vault -> .bak, before .new -> vault.
        string path = "/root/.zonderq-vault.enc";
        var mem = new MemoryFs();
        string[] original = SeedVault(mem, path);
        mem.Files.Remove(path);
        mem.Files[path + ".bak"] = original;
        mem.Files[path + ".new"] = new[] { "ZONDERQ_VAULT_v4", "half" }; // truncated temp

        Check(PassVaultStore.RecoverInterruptedCommit(mem, path, out string note) && note != null, "recovery: interrupted commit detected");
        var reopened = new List<PassVaultEntry>();
        Check(ReferenceEquals(mem.Files[path], original) &&
              PassVaultFormat.Open(mem.Files[path], "Seed-Password", reopened, out _, out _) == PassVaultOpenStatus.Success,
            "recovery: backup restored and unlocks");

        // First-ever save interrupted after temp written: temp becomes the vault.
        var m2 = new MemoryFs();
        string[] fresh = PassVaultFormat.EncodeV4(AsciiEntries(), "Seed-Password", "S", "N", out _);
        m2.Files[path + ".new"] = fresh;
        Check(PassVaultStore.RecoverInterruptedCommit(m2, path, out _) && ReferenceEquals(m2.Files[path], fresh),
            "recovery: complete temp promoted when no backup exists");

        // Unrecognisable leftovers are never deleted and block new-vault creation.
        var m3 = new MemoryFs();
        m3.Files[path + ".bak"] = new[] { "garbage" };
        Check(!PassVaultStore.RecoverInterruptedCommit(m3, path, out _) && m3.Files.ContainsKey(path + ".bak") &&
              PassVaultStore.AnyVaultFileExists(m3, path), "recovery: unreadable leftovers preserved");
    }

    private static void VerifyFailureKeepsPreviousVault()
    {
        string path = "/root/.zonderq-vault.enc";
        var mem = new MemoryFs();
        string[] original = SeedVault(mem, path);
        mem.CorruptWrites = true;
        PassVaultSaveResult r = PassVaultStore.Save(mem, path, SampleEntries(), "Seed-Password", "S", "N9");
        Check(!r.Succeeded && r.Status == PassVaultSaveStatus.VerifyFailed, "verify failure: corrupted write detected before commit");
        Check(ReferenceEquals(mem.Files[path], original) && !mem.Files.ContainsKey(path + ".new"), "verify failure: previous vault untouched");
    }

    private static void SecretValidation()
    {
        Check(!PassVaultFormat.ValidateNewSecret("1234", null, out string e1) && e1.Contains("at least"), "secret: 4-digit PIN rejected for new vaults");
        Check(!PassVaultFormat.ValidateNewSecret("Long-enough-1", "Long-enough-2", out string e2) && e2.Contains("do not match"), "secret: confirmation mismatch rejected");
        Check(!PassVaultFormat.ValidateNewSecret("        ", "        ", out _), "secret: blank rejected");
        Check(!PassVaultFormat.ValidateNewSecret("pass\u0001word", null, out _), "secret: control characters rejected");
        Check(!PassVaultFormat.ValidateNewSecret(new string('a', PassVaultFormat.MaxSecretLength + 1), null, out _), "secret: over-long rejected");
        Check(PassVaultFormat.ValidateNewSecret("Long-enough-1", "Long-enough-1", out _), "secret: valid passphrase accepted");
        Check(PassVaultFormat.IsDigitsOnly("12345678") && !PassVaultFormat.IsDigitsOnly("1234567a"), "secret: numeric-only PIN detected for warning");
    }

    private static void PasswordGenerator()
    {
        // Fail closed: no fallback when the entropy source throws.
        bool ok = PassVaultFormat.TryGeneratePassword(18, b => throw new System.Security.Cryptography.CryptographicException("no rng"),
            out string pw, out string err);
        Check(!ok && pw == null && err.Contains("unavailable"), "generator: refuses without CSPRNG");

        CryptoRandom.SimulateUnavailableForTesting(true);
        ok = PassVaultFormat.TryGeneratePassword(18, b => CryptoRandom.Fill(b, 0, b.Length), out pw, out _);
        CryptoRandom.SimulateUnavailableForTesting(false);
        Check(!ok && pw == null, "generator: refuses when CryptoRandom is unavailable");

        // Rejection sampling: a constant source of rejected bytes must not loop forever or bias.
        ok = PassVaultFormat.TryGeneratePassword(18, b => { for (int i = 0; i < b.Length; i++) b[i] = 255; }, out pw, out _);
        Check(!ok, "generator: unusable random stream is rejected");

        if (!CryptoRandom.HasHardwareRngInstruction(out string src))
        {
            Console.WriteLine("SKIP generator: host CPU has no RDRAND/RDSEED (" + src + ")");
            return;
        }

        var seen = new HashSet<string>();
        bool allValid = true;
        for (int i = 0; i < 50; i++)
        {
            if (!PassVaultFormat.TryGeneratePassword(18, b => CryptoRandom.Fill(b, 0, b.Length), out pw, out _) || pw.Length != 18)
            {
                allValid = false;
                break;
            }
            foreach (char ch in pw)
                if (PassVaultFormat.PasswordAlphabet.IndexOf(ch) < 0) allValid = false;
            seen.Add(pw);
        }
        Check(allValid, "generator: 18 chars from the documented alphabet via CryptoRandom");
        Check(seen.Count == 50, "generator: 50 passwords are all distinct");
    }

    private sealed class MemoryFs : IPassVaultFileSystem
    {
        public readonly Dictionary<string, string[]> Files = new Dictionary<string, string[]>();
        public Exception FailWriteWith;
        public string FailMoveTo;
        public bool CorruptWrites;

        public bool Exists(string path) => Files.ContainsKey(path);

        public string[] ReadAllLines(string path)
        {
            if (!Files.TryGetValue(path, out string[] lines))
                throw new FileNotFoundException(path);
            return lines;
        }

        public void WriteAllLines(string path, string[] lines)
        {
            if (FailWriteWith != null)
            {
                Files[path] = new[] { "partial" }; // partial temp left behind
                throw FailWriteWith;
            }
            string[] copy = (string[])lines.Clone();
            if (CorruptWrites && copy.Length > 5)
                copy[5] = copy[5].Substring(0, copy[5].Length - 2) + "00";
            Files[path] = copy;
        }

        public void Move(string source, string destination)
        {
            if (destination == FailMoveTo && source.EndsWith(".new", StringComparison.Ordinal))
                throw new IOException("rename failed");
            if (!Files.TryGetValue(source, out string[] lines))
                throw new FileNotFoundException(source);
            if (Files.ContainsKey(destination))
                throw new IOException("destination exists");
            Files.Remove(source);
            Files[destination] = lines;
        }

        public void Delete(string path) => Files.Remove(path);

        public void EnsureParentDirectory(string path) { }
    }
}
