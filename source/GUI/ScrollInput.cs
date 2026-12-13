using System;
using Cosmos.Kernel.System.Input;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// The single scroll source of the desktop. Wheel clicks (PS/2 IntelliMouse,
    /// USB HID, virtio) arrive through Cosmos' MouseManager.ScrollDelta; finer
    /// sources (touchpad edge/two-finger scroll) feed <see cref="AddFine"/>.
    /// Everything is converted to one unit: 1/120 of a wheel notch. A positive
    /// value scrolls the content DOWN (the view moves toward the end of the
    /// document, the same direction as the Down key), negative scrolls up.
    /// </summary>
    public static class ScrollInput
    {
        /// <summary>One wheel notch expressed in scroll units.</summary>
        public const int UnitsPerNotch = 120;

        /// <summary>
        /// Upper bound of one frame's delta, in notches. A burst (a free-spinning
        /// wheel, a noisy device) is coalesced into one frame and clamped; the
        /// excess is discarded, so the queue stays bounded and a page never
        /// flies away.
        /// </summary>
        public const int MaxNotchesPerFrame = 8;

        /// <summary>Largest value one touchpad report may add, in units.</summary>
        public const int MaxFineUnitsPerCall = UnitsPerNotch * MaxNotchesPerFrame;

        private static int lastSeenWheel;
        private static bool wheelBaselineKnown;
        private static int pendingFine;

        /// <summary>
        /// Adds a fine (sub-notch) scroll amount from a source other than the wheel,
        /// in 1/120 notch units. Clamped, allocation free, safe to call from IRQ context.
        /// </summary>
        public static void AddFine(int units)
        {
            if (units > MaxFineUnitsPerCall) units = MaxFineUnitsPerCall;
            else if (units < -MaxFineUnitsPerCall) units = -MaxFineUnitsPerCall;
            pendingFine = Clamp(pendingFine + units);
        }

        /// <summary>
        /// Takes everything that arrived since the last call as one clamped delta in
        /// 1/120 notch units. Never throws, never allocates.
        /// </summary>
        public static int TakeFrameDelta()
        {
            int total = 0;
            try
            {
                int wheel = MouseManager.ScrollDelta;
                if (!wheelBaselineKnown)
                {
                    // Anything accumulated before the GUI started is stale.
                    wheelBaselineKnown = true;
                    lastSeenWheel = wheel;
                }
                else if (wheel != lastSeenWheel)
                {
                    // ScrollDelta only ever accumulates (the driver never clears it),
                    // so the difference is race-free against the interrupt writer.
                    int diff = unchecked(wheel - lastSeenWheel);
                    lastSeenWheel = wheel;
                    total = Clamp(diff) * UnitsPerNotch;
                }
            }
            catch
            {
                // Mouse support compiled out or not initialized: no wheel.
            }

            int fine = pendingFine;
            pendingFine = 0;
            total = Clamp(total + fine);

            int limit = MaxNotchesPerFrame * UnitsPerNotch;
            if (total > limit) total = limit;
            else if (total < -limit) total = -limit;
            return total;
        }

        /// <summary>
        /// Converts a scroll delta into whole steps (lines, rows, pixels...) with
        /// <paramref name="stepsPerNotch"/> steps per wheel notch. The sub-step
        /// rest stays in <paramref name="remainder"/> so slow touchpad motion
        /// still adds up. Positive = down.
        /// </summary>
        public static int ToSteps(int units, int stepsPerNotch, ref int remainder)
        {
            if (stepsPerNotch < 1) stepsPerNotch = 1;
            long scaled = (long)units * stepsPerNotch + remainder;
            int steps = (int)(scaled / UnitsPerNotch);
            remainder = (int)(scaled - (long)steps * UnitsPerNotch);
            return steps;
        }

        /// <summary>Stateless variant: at least one step per non-zero delta of a whole notch.</summary>
        public static int ToSteps(int units, int stepsPerNotch)
        {
            int rest = 0;
            int steps = ToSteps(units, stepsPerNotch, ref rest);
            if (steps == 0 && units != 0)
                steps = units > 0 ? 1 : -1;
            return steps;
        }

        private static int Clamp(int value)
        {
            const int Limit = 1 << 20;
            if (value > Limit) return Limit;
            if (value < -Limit) return -Limit;
            return value;
        }
    }
}
