using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace RoomPreview
{
    /// <summary>
    /// T-182 v4: while the guest holds injected room data, block the save request (sync entry only;
    /// never patches the UniTask async body). Prefix on RoomEditSceneSequence's explicit
    /// ISaveRoomRequester.RequestSaveRoom implementation.
    /// </summary>
    internal static class SaveBlockPatch
    {
        private static bool _installed;

        /// <summary>SP8-exp4: hard block while the restore lab is running (covers both entry points).</summary>
        public static bool LabBlock;
        private static DateTime _passLogAt = DateTime.MinValue;
        /// <summary>SP9-d41: bitmask of gates that actually fired this session.</summary>
        public static int GateHits;
        private static int _tries;
        private static int _blocked;
        private static DateTime _nextTryUtc = DateTime.MinValue;
        private static string _lastSource;
        private static string _lastTag;
        private static string _lastStack;
        private static DateTime _nextReqAt = DateTime.MinValue;
        private static DateTime _nextPassAt = DateTime.MinValue;

        private static void LogReq(string src)
        {
            try
            {
                if (DateTime.UtcNow < _nextReqAt) return;
                _nextReqAt = DateTime.UtcNow.AddSeconds(1);
                int sel = -1;
                try { GameBridge.TryReadCurrentSelectUserRoomId(out sel); } catch { }
                string where = EnterRoom.InSelectScene ? "select" : (EnterRoom.InEditPhase ? "edit" : "other");
                GameBridge.Log("save_req src=" + where + " tag=" + src + " guest=" + (EnterRoom.GuestInjected ? 1 : 0) +
                    " intent=" + (SaveIntent.Fresh ? 1 : 0) + " select=" + sel +
                    " phase=" + EnterRoom.PhaseName);
            }
            catch { }
        }

        private static void LogForeignPass(string src)
        {
            try
            {
                if (DateTime.UtcNow < _nextPassAt) return;
                _nextPassAt = DateTime.UtcNow.AddSeconds(1);
                int sel = -1;
                try { GameBridge.TryReadCurrentSelectUserRoomId(out sel); } catch { }
                GameBridge.Log("save_pass reason=foreign_scene src=" + src + " select=" + sel +
                    " scenes=" + EnterRoom.ForeignScenes);
            }
            catch { }
        }

        private static void LogPass(string src)
        {
            try
            {
                if (DateTime.UtcNow < _nextPassAt) return;
                _nextPassAt = DateTime.UtcNow.AddSeconds(1);
                int sel = -1;
                try { GameBridge.TryReadCurrentSelectUserRoomId(out sel); } catch { }
                GameBridge.Log("save_pass src=" + src + " guest=0 select=" + sel);
            }
            catch { }
        }

        private static DateTime _p32bAt = DateTime.MinValue;

        private static void LogAllow(string src)
        {
            try
            {
                if (DateTime.UtcNow < _p32bAt) return;
                _p32bAt = DateTime.UtcNow.AddSeconds(1);
                int sel = -1;
                try { GameBridge.TryReadCurrentSelectUserRoomId(out sel); } catch { }
                GameBridge.Log("p32b_save_allow src=" + src + " armed=0 slot=" + sel);
            }
            catch { }
        }

        public static bool Installed => _installed;
        public static int BlockedCount => _blocked;
        public static string LastSource => _lastSource;
        public static string LastTag => _lastTag;
        public static string LastStack => _lastStack;

        private static void MarkBlocked(string source, string tag)
        {
            _blocked++;
            _lastSource = source;
            _lastTag = tag;
            try
            {
                string st = Environment.StackTrace;
                if (st != null)
                {
                    st = st.Replace("\r", " ").Replace("\n", " | ");
                    if (st.Length > 300) st = st.Substring(0, 300);
                    _lastStack = st;
                }
            }
            catch { }
        }

        private static bool IsAsync(MethodInfo m)
        {
            try
            {
                string rt = m.ReturnType == null ? "" : m.ReturnType.Name;
                if (rt.IndexOf("UniTask", StringComparison.Ordinal) >= 0 || rt.IndexOf("ValueTask", StringComparison.Ordinal) >= 0 ||
                    rt == "Task" || rt.StartsWith("Task`", StringComparison.Ordinal)) return true;
                string dt = m.DeclaringType == null ? "" : m.DeclaringType.Name;
                if (dt.IndexOf("d__", StringComparison.Ordinal) >= 0) return true;
            }
            catch { }
            return false;
        }

        public static void Ensure()
        {
            if (_installed || _tries >= 20 || DateTime.UtcNow < _nextTryUtc) return;
            _nextTryUtc = DateTime.UtcNow.AddSeconds(3);
            _tries++;
            try
            {
                Type t = GameBridge.T("RoomEditSceneSequence");
                if (t == null) { GameBridge.Log("save_block stage=type_missing try=" + _tries); return; }

                MethodInfo target = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name.EndsWith("RequestSaveRoom", StringComparison.Ordinal) &&
                                         m.GetParameters().Length == 0);
                if (target == null) { GameBridge.Log("save_block stage=method_missing try=" + _tries); return; }
                if (IsAsync(target)) { GameBridge.Log("patch_skip m=" + target.Name + " reason=async"); return; }

                // d179: RequestSaveRoom patch removed - native save must run untouched.
                GameBridge.Log("save_block stage=disabled target=" + target.Name);



                _installed = false;
                GameBridge.Log("save_block stage=off target=" + target.Name);
            }
            catch (Exception e)
            {
                GameBridge.Log("save_block fail try=" + _tries + " err=" + e.GetType().Name);
            }
        }

        /// <summary>C45: read-only — capture the UniTask so save_probe can report path/bytes/status.</summary>
        private static void PostfixAuto(bool __runOriginal, object __result)
        {
            try
            {
                if (!__runOriginal) return;
                SaveProbe.Observe(__result, "saver");
            }
            catch { }
        }

        /// <summary>SP9-d12: boxed UniTask<SaveRoomResult> success value.</summary>
        private static object FakeSaveOk()
        {
            try
            {
                Type sr = GameBridge.T("SaveRoomResult");
                if (sr == null) return null;
                object inst = Activator.CreateInstance(sr);
                Type ut1 = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] ts = null;
                    try { ts = asm.GetTypes(); } catch { continue; }
                    for (int i = 0; i < ts.Length; i++)
                    {
                        string fn = ts[i].FullName ?? "";
                        if (fn == "Cysharp.Threading.Tasks.UniTask`1") { ut1 = ts[i]; break; }
                        if (fn == "Cysharp.Threading.Tasks.UniTask") ut1 = ut1 ?? null;
                    }
                    if (ut1 != null) break;
                }
                Type ut0 = GameBridge.T("UniTask");
                Type host = ut1 != null && ut1.DeclaringType != null ? ut1.DeclaringType : ut0;
                if (host == null) return null;
                foreach (MethodInfo m in host.GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name != "FromResult") continue;
                    if (!m.IsGenericMethodDefinition) continue;
                    if (m.GetGenericArguments().Length != 1) continue;
                    if (m.GetParameters().Length != 1) continue;
                    MethodInfo g = m.MakeGenericMethod(sr);
                    return g.Invoke(null, new[] { inst });
                }
            }
            catch { }
            return null;
        }

        private static bool BlockSaver(string via, ref object __result)
        {
            try
            {
                try { P20.LogSaveReq(via); } catch { }
                if (P20.ForceRealSave) { GameBridge.Log("save_prefix src=" + via + " ret=true acted=pass force=1"); return true; }
                if (!(GuestSession.Guest || GuestSession.UrDPending))
                {
                    GameBridge.Log("save_prefix src=" + via + " ret=true acted=pass");
                    GameBridge.Log("save_pass role=host src=" + via);
                    return true;
                }
                object fake = FakeSaveOk();
                if (fake == null)
                {
                    GameBridge.Log("save_block via=" + via + " ret=fake_fail");
                    GameBridge.Log("save_prefix src=" + via + " ret=false acted=block");
                    return false;
                }
                __result = fake;
                MarkBlocked("guest", "SaveRoomAsync");
                GameBridge.Log("save_block via=" + via + " ret=fake_ok n=" + _blocked);
                GameBridge.Log("save_prefix src=" + via + " ret=false acted=block");
                return false;
            }
            catch { return true; }
        }

        private static bool PrefixSaver(ref object __result)
        {
            return BlockSaver("roomsaver", ref __result);
        }

        private static bool PrefixSaverBackup(ref object __result)
        {
            return BlockSaver("backup", ref __result);
        }

        private static bool PrefixPseudo(ref object __result)
        {
            return BlockSaver("pseudo", ref __result);
        }

        /// <summary>T-203: auto-save (idle/scene-switch) — never let it write while guest holds injected data.</summary>
        private static bool PrefixAuto(ref bool __runOriginal, ref object __result)
        {
            try
            {
                if (P20.ForceRealSave) { GameBridge.Log("save_prefix src=auto ret=true acted=pass force=1"); __runOriginal = true; return true; }
                if (!GuestSession.Guest && !GuestSession.UrDPending &&
                    DateTime.UtcNow >= _passLogAt)
                {
                    _passLogAt = DateTime.UtcNow.AddSeconds(5);
                    GameBridge.Log("save_pass reason=host src=auto");
                }
                if (GuestSession.Guest || GuestSession.UrDPending)
                {
                    __runOriginal = false;
                    object fake0 = FakeSaveOk();
                    if (fake0 != null) __result = fake0;
                    MarkBlocked("guest", "SaveRoomAsync");
                    GateHits |= 1;
                    GameBridge.Log("save_gate mask=" + GateHits);
                    GameBridge.Log("save_gate hit=1");
                    if (fake0 != null) GameBridge.Log("save_block via=roomsaver ret=fake_ok n=" + _blocked);
                    else GameBridge.Log("save_block via=roomsaver ret=fake_fail n=" + _blocked);
                    return false;
                }
                if (LabBlock)
                {
                    __runOriginal = false;
                    MarkBlocked("lab", "SaveRoomAsync");
                    GameBridge.Log("save_req src=lab blocked=1 n=" + _blocked);
                    return false;
                }
                LogReq("saver");
                SaveProbe.Begin("saver");
                try { P20.LogSaveSeen("saver"); } catch { }
                try
                {
                    if (TempSlot.On && TempSlot.HoldSave)
                    {
                        int cur0 = -1;
                        try { GameBridge.TryReadCurrentSelectUserRoomId(out cur0); } catch { }
                        GameBridge.Log("save_block_hold reason=temp_select_pending temp=1 select=" + cur0);
                        __runOriginal = false;
                        MarkBlocked("temp", "SaveRoomAsync");
                        return false;
                    }
                }
                catch { }
                if (!GameBridge.UiAliveCheck(out string ui))
                    GameBridge.Log("ui_dead_skip=1 " + ui + " (no tween work)");
                if (P20.InjectLive)
                {
                    __runOriginal = false;
                    MarkBlocked("p20", "SaveRoomAsync");
                    GameBridge.Log("p20_save_block=1 src=saver n=" + _blocked);
                    return false;
                }
                if (EnterRoom.InForeignScene)
                {
                    LogAllow("saver");
                    LogForeignPass("saver");
                    return true;
                }
                if (EnterRoom.GuestInjected)
                {
                    __runOriginal = false;
                    MarkBlocked("saver", "SaveRoomAsync");
                    GameBridge.Log("save_blocked=1 source=saver n=" + _blocked);
                    GameBridge.Log("save_block source=saver n=" + _blocked);
                    return false;
                }
                LogAllow("saver");
                LogPass("saver");
            }
            catch { }
            return true;
        }

        /// <summary>Return false only while guest-injected, so no SaveRoomAsync is ever queued.</summary>
        private static bool Prefix()
        {
            try
            {
                if (GuestSession.Guest || GuestSession.UrDPending)
                {
                    MarkBlocked("guest", "RequestSaveRoom");
                    GameBridge.Log("save_block via=repo ret=ok n=" + _blocked);
                    return false;
                }
                if (LabBlock)
                {
                    MarkBlocked("lab", "RequestSaveRoom");
                    GameBridge.Log("save_req src=lab blocked=1 n=" + _blocked);
                    return false;
                }
                LogReq("request");
                try { P20.LogSaveSeen("request"); } catch { }
                try
                {
                    if (TempSlot.On && TempSlot.HoldSave)
                    {
                        int cur1 = -1;
                        try { GameBridge.TryReadCurrentSelectUserRoomId(out cur1); } catch { }
                        GameBridge.Log("save_block_hold reason=temp_select_pending temp=1 select=" + cur1);
                        MarkBlocked("temp", "RequestSaveRoom");
                        return false;
                    }
                }
                catch { }
                if (P20.InjectLive)
                {
                    MarkBlocked("p20", "RequestSaveRoom");
                    GameBridge.Log("p20_save_block=1 src=request n=" + _blocked);
                    return false;
                }
                if (EnterRoom.InForeignScene)
                {
                    LogAllow("request");
                    LogForeignPass("request");
                    return true;
                }
                if (EnterRoom.GuestInjected)
                {
                    if (SaveIntent.Fresh)
                    {
                        MarkBlocked("user", "RequestSaveRoom");
                        bool consumed = GuestSave.SaveCurrent("user", out string detail);
                        GameBridge.Log("save_blocked=1 source=user n=" + _blocked +
                                       " guest_save=" + (detail ?? "-"));
                        GameBridge.Log("save_block source=user n=" + _blocked);
                        return !consumed;
                    }
                    MarkBlocked("idle", "RequestSaveRoom");
                    GameBridge.Log("save_blocked=1 source=idle n=" + _blocked);
                    GameBridge.Log("save_block source=idle n=" + _blocked);
                    return false;
                }
                LogAllow("request");
                LogPass("request");
            }
            catch { }
            return true;
        }
    }
}
