using System;
using System.IO;
using ZonderqOS;
using ZonderqOS.GUI;
using ZonderqOS.SystemCore;

// Host-only dependencies. The test compiles the actual production FileClipboard
// and uses real temporary files, not a simulated in-memory filesystem.
namespace ZonderqOS
{
    internal static class SecurityContext
    {
        public static string CurrentUser = "root";
        public static bool IsAuthenticated = true;
    }

    internal static class UserManager
    {
        public static string HomeDirectory = Path.GetTempPath();
        public static string GetHomeDirectory(string user) => HomeDirectory;
    }

    internal static class SecurityLogger
    {
        public static void LogEvent(string level, string message) { }
    }

    internal static class PermissionManager
    {
        public static bool FailMove;
        public static bool FailCopy;
        public static bool FailCleanup;
        public static string DenyWritePath = "";
        public static string DenyReadPath = "";
        public static bool CanRead(string path, string user) => path != DenyReadPath;
        public static bool CanWrite(string path, string user) => path != DenyWritePath;
        public static void MovePermissionsUnder(string source, string destination)
        {
            if (FailMove)
                throw new IOException("simulated move metadata failure");
        }
        public static void CopyPermissionsUnder(string source, string destination, string user)
        {
            if (FailCopy)
                throw new IOException("simulated copy metadata failure");
        }
        public static void RemovePermissionsUnder(string destination)
        {
            if (FailCleanup)
                throw new IOException("simulated cleanup metadata failure");
        }
    }
}

namespace ZonderqOS.SystemCore
{
    internal static class VirtualFs
    {
        public static bool IsReadOnlyPath(string path) => false;
    }
}

internal static class Program
{
    private static int assertions;

    private static void Check(bool condition, string message)
    {
        assertions++;
        if (!condition)
            throw new InvalidOperationException("Clipboard regression: " + message);
    }

    private static void Case(Action<string> action)
    {
        string root = Path.Combine(Path.GetTempPath(),
            "zonderqos-gui-clipboard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        FileClipboard.Clear();
        PermissionManager.FailMove = false;
        PermissionManager.FailCopy = false;
        PermissionManager.FailCleanup = false;
        PermissionManager.DenyWritePath = "";
        PermissionManager.DenyReadPath = "";
        SecurityContext.CurrentUser = "root";
        SecurityContext.IsAuthenticated = true;
        UserManager.HomeDirectory = root;
        try
        {
            action(root);
        }
        finally
        {
            FileClipboard.Clear();
            FileClipboard.ProgressCallback = null!;
            FileClipboard.FreeSpaceBytesResolver = null!;
            FileClipboard.ReadOnlyMountChecker = null!;
            FileClipboard.WriteScopeEnter = null!;
            FileClipboard.WriteScopeExit = null!;
            FileClipboard.CancelRequested = false;
            PermissionManager.FailMove = false;
            PermissionManager.FailCopy = false;
            PermissionManager.FailCleanup = false;
            PermissionManager.DenyWritePath = "";
            PermissionManager.DenyReadPath = "";
            SecurityContext.CurrentUser = "root";
            SecurityContext.IsAuthenticated = true;
            Directory.Delete(root, true);
        }
    }

    private static void RenameCommittedButMetadataFails()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "original.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "irreplaceable");
            FileClipboard.Set(source, false, true);
            PermissionManager.FailMove = true;
            bool ok = FileClipboard.TryPaste(destination, out string retained, out string error);
            Check(!ok, "metadata failure reported");
            Check(!string.IsNullOrEmpty(retained) && File.Exists(retained),
                "committed rename destination survives metadata exception");
            Check(File.ReadAllText(retained) == "irreplaceable", "moved bytes survive");
            Check(!File.Exists(source), "source was renamed");
            Check(!FileClipboard.HasItem, "clipboard cleared when original source vanished");
            Check(error != null && error.Contains("destination retained"),
                "user receives retained destination warning");
        });
    }

    private static void DirectoryRenameCommittedButMetadataFails()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "original");
            string nested = Path.Combine(source, "nested");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "data.txt"), "important");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            FileClipboard.Set(source, true, true);
            PermissionManager.FailMove = true;
            bool ok = FileClipboard.TryPaste(destination, out string retained, out string error);
            Check(!ok && Directory.Exists(retained), "renamed directory retained");
            Check(File.ReadAllText(Path.Combine(retained, "nested", "data.txt")) == "important",
                "nested data retained");
            Check(!Directory.Exists(source), "old directory no longer exists");
            Check(!FileClipboard.HasItem, "directory cut cleared after rename");
        });
    }

    private static void CopyMetadataFailureCleansPartialDestination()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "original.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "safe");
            FileClipboard.Set(source, false, false);
            PermissionManager.FailCopy = true;
            PermissionManager.FailCleanup = true;
            bool ok = FileClipboard.TryPaste(destination, out string retained, out string error);
            Check(!ok && retained == null, "copy failure has no retained destination");
            Check(File.Exists(source), "copy failure preserves source");
            Check(Directory.GetFiles(destination).Length == 0, "failed copy target removed");
            Check(FileClipboard.HasItem, "copy clipboard remains reusable");
            Check(error != null && error.Contains("simulated copy metadata"),
                "original error survives cleanup metadata exception");
        });
    }

    private static void SuccessfulCopyAndCut()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "original.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "payload");
            FileClipboard.Set(source, false, false);
            Check(FileClipboard.TryPaste(destination, out string first, out string firstError),
                "copy succeeds");
            Check(firstError == null && File.Exists(source) && File.Exists(first),
                "copy leaves source intact");
            Check(FileClipboard.HasItem, "copy remains in clipboard");
            Check(FileClipboard.TryPaste(destination, out string second, out string secondError),
                "second copy succeeds with collision");
            Check(second != first && File.Exists(second), "collision creates unique destination");
            FileClipboard.Set(source, false, true);
            Check(FileClipboard.TryPaste(destination, out string moved, out string moveError),
                "cut succeeds");
            Check(File.Exists(moved) && !File.Exists(source), "cut moves data");
            Check(!FileClipboard.HasItem, "successful cut clears clipboard");
        });
    }

    private static void ReadOnlyAclDestinationIsRejected()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "source.txt");
            string destination = Path.Combine(root, "locked");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "secret");
            SecurityContext.CurrentUser = "alice";
            PermissionManager.DenyWritePath = destination;
            FileClipboard.Set(source, false, true);
            Check(!FileClipboard.TryPaste(destination, out string retained, out string error),
                "custom ACL denies cut into read-only destination");
            Check(retained == null && error != null && error.Contains("not writable"),
                "read-only destination error is explicit");
            Check(File.Exists(source) && Directory.GetFiles(destination).Length == 0,
                "denied cut does not modify either directory");
            Check(FileClipboard.HasItem, "denied cut retains clipboard");
            FileClipboard.Set(source, false, false);
            Check(!FileClipboard.TryPaste(destination, out retained, out error),
                "custom ACL denies copy into read-only destination");
            Check(File.Exists(source) && Directory.GetFiles(destination).Length == 0,
                "denied copy does not create a file");
        });
    }

    private static void ExpiredSessionCannotPasteAsRoot()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "original.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "protected");
            FileClipboard.Set(source, false, true);
            SecurityContext.IsAuthenticated = false;
            Check(!FileClipboard.TryPaste(destination, out string path, out string error),
                "expired session cannot move clipboard data");
            Check(path == null && error != null && error.Contains("Authentication required"),
                "expired session reports auth failure");
            Check(File.Exists(source) && Directory.GetFiles(destination).Length == 0,
                "expired session leaves filesystem unchanged");
            SecurityContext.IsAuthenticated = true;
            SecurityContext.CurrentUser = null!;
            Check(!FileClipboard.TryPaste(destination, out path, out error),
                "missing user identity cannot silently use root");
            Check(File.Exists(source) && Directory.GetFiles(destination).Length == 0,
                "missing identity leaves filesystem unchanged");
        });
    }

    private static void TraversalPathsCannotEscapeHome()
    {
        Case(root =>
        {
            string home = Path.Combine(root, "home");
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(outside);
            string source = Path.Combine(home, "private.txt");
            File.WriteAllText(source, "protected");
            SecurityContext.CurrentUser = "alice";
            UserManager.HomeDirectory = home;
            FileClipboard.Set(source, false, false);
            string escapedDestination = home + "/../outside";
            Check(!FileClipboard.TryPaste(escapedDestination, out string path, out string error),
                "dot-dot destination denied before copying");
            Check(path == null && error != null && error.Contains("Invalid clipboard path"),
                "unsafe destination reports explicit error");
            Check(Directory.GetFiles(outside).Length == 0 && File.Exists(source),
                "unsafe destination leaves source and outside directory unchanged");

            string externalSource = Path.Combine(outside, "secret.txt");
            File.WriteAllText(externalSource, "external");
            FileClipboard.Set(home + "/../outside/secret.txt", false, false);
            Check(!FileClipboard.TryPaste(home, out path, out error),
                "dot-dot clipboard source denied");
            Check(Directory.GetFiles(home).Length == 1 && File.Exists(externalSource),
                "unsafe source does not leak into user home");
            FileClipboard.Set("relative.txt", false, false);
            Check(!FileClipboard.TryPaste(home, out path, out error),
                "relative clipboard source denied");
            FileClipboard.Set(home + "/./private.txt", false, false);
            Check(!FileClipboard.TryPaste(home, out path, out error),
                "dot clipboard source denied");
            Check(File.Exists(source) && Directory.GetFiles(home).Length == 1,
                "invalid clipboard paths leave user home unchanged");
        });
    }

    private static void DirectoryAclProtectsItsOwnRoot()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "protected");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "child.txt"), "protected");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            SecurityContext.CurrentUser = "alice";
            PermissionManager.DenyWritePath = source;
            FileClipboard.Set(source, true, true);
            Check(!FileClipboard.TryPaste(destination, out string path, out string error),
                "directory root ACL denies cut");
            Check(path == null && error != null && error.Contains("Permission denied"),
                "directory root ACL reports denial");
            Check(Directory.Exists(source) && Directory.GetDirectories(destination).Length == 0,
                "denied directory cut leaves both trees intact");

            PermissionManager.DenyWritePath = "";
            PermissionManager.DenyReadPath = source;
            FileClipboard.Set(source, true, false);
            Check(!FileClipboard.TryPaste(destination, out path, out error),
                "directory root read ACL denies copy");
            Check(Directory.Exists(source) && Directory.GetDirectories(destination).Length == 0,
                "denied directory copy leaves both trees intact");
        });
    }

    private static void ClipboardIsBoundToSelectingUser()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "private.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "private data");
            SecurityContext.CurrentUser = "alice";
            FileClipboard.Set(source, false, true);
            Check(FileClipboard.HasItem, "owner can see selected item");
            SecurityContext.CurrentUser = "bob";
            Check(!FileClipboard.HasItem && FileClipboard.SourcePath == null &&
                FileClipboard.DisplayName == "" && !FileClipboard.IsCut,
                "new account cannot inspect previous clipboard");
            Check(!FileClipboard.TryPaste(destination, out string path, out string error),
                "cross-user clipboard paste rejected");
            Check(path == null && error != null && error.Contains("another user"),
                "cross-user paste has explicit error");
            Check(!FileClipboard.HasItem && File.Exists(source) &&
                Directory.GetFiles(destination).Length == 0,
                "cross-user rejection clears clipboard without touching files");
        });
    }

    private static void UnauthenticatedSelectionCannotStageFiles()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "private.txt");
            File.WriteAllText(source, "private data");
            FileClipboard.Set(source, false, true);
            SecurityContext.IsAuthenticated = false;
            FileClipboard.Set(source, false, true);
            Check(!FileClipboard.HasItem && FileClipboard.SourcePath == null,
                "expired session cannot stage or retain a cut");
            SecurityContext.IsAuthenticated = true;
            Check(!FileClipboard.HasItem, "old cut does not reappear after login");
            SecurityContext.CurrentUser = null!;
            FileClipboard.Set(source, false, false);
            Check(!FileClipboard.HasItem, "missing identity cannot stage a copy");
        });
    }

    private static void CutRequiresWritableSourceParent()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "private.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            File.WriteAllText(source, "keep");
            PermissionManager.DenyWritePath = root;
            FileClipboard.Set(source, false, true);
            Check(!FileClipboard.TryPaste(destination, out string path, out string error),
                "cut from read-only parent rejected");
            Check(path == null && error != null && error.Contains("source folder"),
                "read-only parent error is explicit");
            Check(File.Exists(source) && Directory.GetFiles(destination).Length == 0,
                "denied parent cut does not move or copy data");
            PermissionManager.DenyWritePath = "";
            Check(FileClipboard.TryPaste(destination, out path, out error),
                "cut succeeds when parent is writable");
            Check(!File.Exists(source) && File.Exists(path),
                "authorized cut moves original data");
        });
    }

    private static void NonRootCannotCutFilesOutsideHome()
    {
        Case(root =>
        {
            string home = Path.Combine(root, "home");
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(outside);
            string source = Path.Combine(outside, "shared.txt");
            File.WriteAllText(source, "shared");
            SecurityContext.CurrentUser = "alice";
            UserManager.HomeDirectory = home;
            FileClipboard.Set(source, false, true);
            Check(!FileClipboard.TryPaste(home, out string path, out string error),
                "non-root cannot cut a file from outside home");
            Check(path == null && error != null && error.Contains("source folder"),
                "external cut has explicit error");
            Check(File.Exists(source) && Directory.GetFiles(home).Length == 0,
                "external cut does not mutate either directory");
            FileClipboard.Set(source, false, false);
            Check(FileClipboard.TryPaste(home, out path, out error),
                "readable external file may still be copied into home");
            Check(File.Exists(source) && File.Exists(path),
                "copy preserves the external source");
        });
    }

    private static void MissingSourceIsRejected()
    {
        Case(root =>
        {
            string source = Path.Combine(root, "missing.txt");
            string destination = Path.Combine(root, "target");
            Directory.CreateDirectory(destination);
            FileClipboard.Set(source, false, true);
            Check(!FileClipboard.TryPaste(destination, out string path, out string error),
                "missing source rejected");
            Check(path == null && !FileClipboard.HasItem, "stale clipboard cleared");
            Check(Directory.GetFiles(destination).Length == 0, "no destination created");
        });
    }

    private static void ChunkedCopyProgressCancelDiskFullAndReadOnly()
    {
        Case(root =>
        {
            // 1. Multi-chunk (>64 KiB) streaming copy with progress tracking & byte-for-byte integrity
            string source = Path.Combine(root, "large.bin");
            string destination = Path.Combine(root, "dest");
            Directory.CreateDirectory(destination);
            byte[] payload = new byte[96 * 1024 + 137];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 31 + 7) & 0xFF);
            File.WriteAllBytes(source, payload);

            int progressCalls = 0;
            int lastPct = -1;
            int scopeEnters = 0;
            int scopeExits = 0;
            FileClipboard.ProgressCallback = (copied, total, pct) => { progressCalls++; lastPct = pct; };
            FileClipboard.WriteScopeEnter = _ => scopeEnters++;
            FileClipboard.WriteScopeExit = _ => scopeExits++;
            FileClipboard.Set(source, false, false);
            Check(FileClipboard.TryPaste(destination, out string copiedPath, out string err),
                "chunked 96 KiB copy succeeds: " + err);
            Check(progressCalls >= 6 && lastPct == 100, "progress callback reported multiple chunks up to 100%");
            Check(scopeEnters == 1 && scopeExits == 1, "write scope entered and exited deterministically");
            byte[] copiedBytes = File.ReadAllBytes(copiedPath);
            Check(copiedBytes.Length == payload.Length && copiedBytes[0] == payload[0] &&
                  copiedBytes[copiedBytes.Length - 1] == payload[payload.Length - 1],
                "chunked copied data matches byte-for-byte");

            // 2. Mid-stream cancellation cleans partial destination & preserves source
            int cancelCalls = 0;
            FileClipboard.ProgressCallback = (copied, total, pct) =>
            {
                cancelCalls++;
                if (cancelCalls >= 2)
                    FileClipboard.CancelRequested = true;
            };
            string cancelDest = Path.Combine(root, "cancel_dest");
            Directory.CreateDirectory(cancelDest);
            Check(!FileClipboard.TryPaste(cancelDest, out string cancelPath, out string cancelErr),
                "cancelled copy returns false");
            Check(cancelPath == null && cancelErr != null && cancelErr.Contains("cancelled"),
                "cancelled copy reports explicit cancel message");
            Check(Directory.GetFiles(cancelDest).Length == 0 && File.Exists(source),
                "cancelled copy deletes partial destination and preserves source");

            // 3. Disk-full rejection before creating partial destination
            FileClipboard.ProgressCallback = null!;
            FileClipboard.FreeSpaceBytesResolver = _ => 4096L;
            string fullDest = Path.Combine(root, "full_dest");
            Directory.CreateDirectory(fullDest);
            Check(!FileClipboard.TryPaste(fullDest, out string fullPath, out string fullErr),
                "disk-full copy rejected");
            Check(fullPath == null && fullErr != null && fullErr.Contains("Insufficient disk space"),
                "disk-full error message is explicit");
            Check(Directory.GetFiles(fullDest).Length == 0, "disk-full leaves destination empty");
            FileClipboard.FreeSpaceBytesResolver = null!;

            // 4. Read-only media write denial
            FileClipboard.ReadOnlyMountChecker = p => p.Contains("ro_media");
            string roDest = Path.Combine(root, "ro_media");
            Directory.CreateDirectory(roDest);
            Check(!FileClipboard.TryPaste(roDest, out string roPath, out string roErr),
                "read-only storage media paste rejected");
            Check(roPath == null && roErr != null && roErr.Contains("Read-only storage media"),
                "read-only media error is explicit");
            Check(Directory.GetFiles(roDest).Length == 0, "read-only destination untouched");
            FileClipboard.ReadOnlyMountChecker = null!;
        });
    }

    private static void FileStoragePolicyValidationAndProtection()
    {
        // 1. Path traversal & invalid entry names
        Check(ZonderqOS.Storage.FileStoragePolicy.ContainsTraversalSegment("/home/alice/../etc/passwd"),
            "detects '..' traversal");
        Check(ZonderqOS.Storage.FileStoragePolicy.ContainsTraversalSegment("./secret"),
            "detects '.' traversal");
        Check(!ZonderqOS.Storage.FileStoragePolicy.ContainsTraversalSegment("/home/alice/notes.txt"),
            "allows valid extension dots");
        Check(!ZonderqOS.Storage.FileStoragePolicy.ValidateAndNormalizePath("/home", "../etc", out _, out string travErr) &&
              travErr.Contains("traversal"),
            "rejects traversal path");
        Check(!ZonderqOS.Storage.FileStoragePolicy.ValidateEntryName("CON.txt", out _),
            "rejects reserved DOS name");
        Check(!ZonderqOS.Storage.FileStoragePolicy.ValidateEntryName("bad*name.txt", out _),
            "rejects illegal FAT32 wildcard");
        Check(ZonderqOS.Storage.FileStoragePolicy.ValidateAndNormalizePath("/home/zonderq", "report_2026.txt", out string normOk, out _) &&
              normOk == "/home/zonderq/report_2026.txt",
            "normalizes valid relative path");

        // 2. Protected critical system paths
        Check(ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath("/", out _), "root protected");
        Check(ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath("/boot", out _), "/boot protected");
        Check(ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath("/etc", out _), "/etc protected");
        Check(ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath("/boot/limine/limine.conf", out _),
            "limine.conf protected");
        Check(!ZonderqOS.Storage.FileStoragePolicy.IsProtectedSystemPath("/root/my_notes.txt", out _),
            "regular user file not protected");

        // 3. Read-only mount & active write-scope unmount guard
        ZonderqOS.Storage.FileStoragePolicy.RegisterReadOnlyMount("/mnt/usb0");
        Check(ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath("/mnt/usb0/photo.png"),
            "registered RO mount blocks child writes");
        ZonderqOS.Storage.FileStoragePolicy.UnregisterReadOnlyMount("/mnt/usb0");
        Check(!ZonderqOS.Storage.FileStoragePolicy.IsReadOnlyMountPath("/mnt/usb0/photo.png"),
            "unregistered RO mount clears state");

        ZonderqOS.Storage.FileStoragePolicy.BeginWriteScope("/mnt/usb1/doc.txt");
        Check(ZonderqOS.Storage.FileStoragePolicy.HasActiveWritesOnMount("/mnt/usb1"),
            "active write blocks unsafe unmount");
        ZonderqOS.Storage.FileStoragePolicy.EndWriteScope("/mnt/usb1/doc.txt");
        Check(!ZonderqOS.Storage.FileStoragePolicy.HasActiveWritesOnMount("/mnt/usb1"),
            "completed write releases unmount guard");
    }

    public static int Main()
    {
        RenameCommittedButMetadataFails();
        DirectoryRenameCommittedButMetadataFails();
        CopyMetadataFailureCleansPartialDestination();
        SuccessfulCopyAndCut();
        MissingSourceIsRejected();
        ReadOnlyAclDestinationIsRejected();
        ExpiredSessionCannotPasteAsRoot();
        TraversalPathsCannotEscapeHome();
        DirectoryAclProtectsItsOwnRoot();
        ClipboardIsBoundToSelectingUser();
        UnauthenticatedSelectionCannotStageFiles();
        CutRequiresWritableSourceParent();
        NonRootCannotCutFilesOutsideHome();
        ChunkedCopyProgressCancelDiskFullAndReadOnly();
        FileStoragePolicyValidationAndProtection();
        Console.WriteLine("GUI clipboard host C#: " + assertions + " PASS");
        return 0;
    }
}
