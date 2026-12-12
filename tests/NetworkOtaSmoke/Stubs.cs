// Host-only stub for the test project. The real ZonderqOS.PermissionManager (source/Security/PermissionManager.cs)
// writes through the kernel console; SystemLogger only calls it to restrict the log file mode, which has no
// meaning for a host test run. Nothing under test depends on its result.
namespace ZonderqOS
{
    public static class PermissionManager
    {
        public static void SetPermission(string path, string owner, int perms) { }
    }
}
