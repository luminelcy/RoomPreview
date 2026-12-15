using System;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace RoomPreview
{
    /// <summary>P2.0d: the repo writes the slot directly (GenericLocalFileRepositoryWithSlot.Save /
    /// SaveAsync), which SaveBlockPatch cannot see. (d179: patch disabled.)</summary>
    internal static class RepoSavePatch
    {
        private static bool _installed;
        private static bool _tried;

        public static bool Installed => _installed;

        public static void Ensure()
        {
            _installed = false;
            if (_tried) return;
            _tried = true;
            // d179: save chain is untouched now; host uses the game's own save path.
            GameBridge.Log("repo_patch=off reason=d179");
        }

        private static bool Prefix(object[] __args, ref bool __runOriginal)
        {
            try
            {
                if (GuestSession.Guest || GuestSession.UrDPending)
                {
                    __runOriginal = false;
                    GameBridge.Log("save_block via=repo ret=ok n=guest");
                    return false;
                }
                try
                {
                    if (TempSlot.On && TempSlot.HoldSave)
                    {
                        int cur2 = -1;
                        try { GameBridge.TryReadCurrentSelectUserRoomId(out cur2); } catch { }
                        GameBridge.Log("save_block_hold reason=temp_select_pending temp=1 select=" + cur2);
                        __runOriginal = false;
                        return false;
                    }
                }
                catch { }
                try { P20.LogSaveReq("repo"); } catch { }
            try { if (P20.ForceRealSave) { GameBridge.Log("save_prefix src=repo ret=true acted=pass force=1"); return true; } } catch { }
            if (!P20.InjectLive) { try { P20.LogSaveSeen("repo", false); } catch { } try { GameBridge.Log("save_pass role=host src=repo"); GameBridge.Log("save_prefix src=repo ret=true acted=pass"); } catch { } return true; }
                object data = __args != null && __args.Length > 0 ? __args[0] : null;
                if (data == null) { try { P20.LogSaveSeen("repo", false); } catch { } return true; }
                int room = GameBridge.SaveRoomId(data, out int slot);
                bool mine = slot == P20.ArmSlot || room == P20.ArmRoomId;
                try { P20.LogSaveSeen("repo", P20.InjectLive && mine); } catch { }
                if (P20.AllowOnce && mine)
                {
                    P20.ConsumeAllowOnce();
                    return true;
                }
                if (P20.InjectLive && mine)
                {
                    __runOriginal = false;
                    GameBridge.Log("p20_save_block=1 src=repo10 slot=" + slot + " room=" + room +
                        " armed_slot=" + P20.ArmSlot + " armed_room=" + P20.ArmRoomId);
                    return false;
                }
            }
            catch { }
            return true;
        }
    }
}
