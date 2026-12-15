using System;

namespace RoomPreview
{
    /// <summary>SP9-d10: temp-slot feature removed; compile-only stub (always off).</summary>
    internal static class TempSlot
    {
        public static readonly bool On = false;
        public static readonly bool SuppressSaveGuard = false;
        public const bool Disabled = true;

        public static bool Active { get { return false; } }
        public static int Slot { get { return -1; } }
        public static bool HoldSave { get { return false; } }
        public static int GetSlotsCalls { get { return 0; } }
        public static bool SelectDone { get { return true; } }
        public static bool SelectOk { get { return true; } }
        public static string SelectVia { get { return "off"; } }
        public static bool ForceFail { get; set; }

        public static bool Create(string json, int srcSlot, out int slot, out string err)
        {
            slot = -1;
            err = "disabled";
            return false;
        }

        public static void Tick() { }
        public static void Cleanup(string why) { }
        public static void AbortEnter(string why) { }
        public static void RollbackSelect() { }
        public static void LogExtraOnce() { }
        public static void StartupCleanup() { }
        public static void StartupLegacy27() { }
        public static void ScanLegacyPublic() { }
    }
}
