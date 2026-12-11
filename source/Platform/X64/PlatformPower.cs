namespace ZonderqOS.Platform
{
    /// <summary>
    /// x86-64 power-state adapter delegating directly to Cosmos.Kernel.System.Power.
    /// </summary>
    public static class PlatformPower
    {
        public static void Reboot()
        {
            Cosmos.Kernel.System.Power.Reboot();
        }

        public static bool TryPowerOff()
        {
            Cosmos.Kernel.System.Power.Shutdown();
            return false;
        }

        public static void ShutdownOrHalt()
        {
            Cosmos.Kernel.System.Power.Shutdown();
            while (true)
            {
                Cosmos.Kernel.System.Power.Halt();
            }
        }
    }
}
