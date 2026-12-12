// Host-only stub: MouseManager lives in Cosmos; ScrollInput (production code) reads only ScrollDelta.
namespace Cosmos.Kernel.System.Input
{
    public static class MouseManager
    {
        public static int ScrollDelta { get; set; }
    }
}
