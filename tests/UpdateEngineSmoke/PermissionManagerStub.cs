// Host-only stub (see tests/NetworkOtaSmoke/Stubs.cs): SystemLogger calls PermissionManager.SetPermission
// for the log file mode; the real class needs the kernel console.
namespace ZonderqOS
{
    public static class PermissionManager
    {
        public static void SetPermission(string path, string owner, int perms) { }
    }
}
