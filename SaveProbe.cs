using System;
using System.IO;

namespace RoomPreview
{
    /// <summary>
    /// C45/C46: read-only observation of IRoomSaver.SaveRoomAsync.
    /// Two stages: (1) wait for the returned UniTask to finish (save_probe=done);
    /// (2) only after leaving the room / changing scene, list the SaveData files touched
    /// (save_disk reason=scene_change). Never writes, never blocks, never asserts by mtime alone.
    /// </summary>
    internal static class SaveProbe
    {
        private static object _ut;
        private static DateTime _at = DateTime.MinValue;
        private static DateTime _nextPoll = DateTime.MinValue;
        private static DateTime _nextBegin = DateTime.MinValue;
        private static bool _done = true;
        private static bool _timeoutLogged;

        private static bool _diskPending;
        private static string _diskReason;
        private static DateTime _diskSince = DateTime.MinValue;
        private static string _sceneSigAtSave;

        public static void Begin(string src)
        {
            try
            {
                if (DateTime.UtcNow < _nextBegin) return;
                _nextBegin = DateTime.UtcNow.AddSeconds(1);
                GameBridge.Log("save_probe=begin src=" + (src ?? "-") +
                    " guest=" + (EnterRoom.GuestInjected ? 1 : 0) + " phase=" + EnterRoom.PhaseName);
            }
            catch { }
        }

        public static void Observe(object uniTask, string src)
        {
            try
            {
                _ut = uniTask;
                _at = DateTime.UtcNow;
                _nextPoll = DateTime.MinValue;
                _done = uniTask == null;
                _timeoutLogged = false;
                _sceneSigAtSave = SceneSig();
                _diskPending = false;
                GameBridge.Log("save_probe=caught src=" + (src ?? "-") +
                    " ut=" + (uniTask == null ? "null" : GameBridge.ClassName(uniTask)) +
                    " sig=" + _sceneSigAtSave);
            }
            catch { }
        }

        public static void Tick()
        {
            if (!_done && _ut != null) PollTask();
            if (_diskPending)
            {
                string sig = SceneSig();
                if (sig != _sceneSigAtSave)
                {
                    _diskPending = false;
                    DumpRecentFiles("scene_change");
                }
                else if ((DateTime.UtcNow - _diskSince).TotalSeconds >= 180)
                {
                    _diskPending = false;
                    DumpRecentFiles("timeout180");
                }
            }
        }

        /// <summary>Called on exit success / settle failure: read the disk right away.</summary>
        public static void Flush(string why)
        {
            if (!_diskPending) return;
            _diskPending = false;
            DumpRecentFiles(why ?? "flush");
        }

        private static void PollTask()
        {
            if (DateTime.UtcNow < _nextPoll) return;
            _nextPoll = DateTime.UtcNow.AddMilliseconds(_timeoutLogged ? 1000 : 200);

            int st;
            if (!GameBridge.TryReadUniTaskStatus(_ut, out st, out string det))
            {
                _done = true;
                GameBridge.Log("save_probe=na " + (det ?? "-"));
                return;
            }
            if (st == 0)
            {
                if (!_timeoutLogged && (DateTime.UtcNow - _at).TotalSeconds >= 30)
                {
                    _timeoutLogged = true;
                    GameBridge.Log("save_probe=pending timeout=1 waited=30s keep_watch=1");
                }
                return;
            }
            _done = true;
            GameBridge.Log("save_probe=done status=" + st +
                " waited_ms=" + (int)Math.Max(0, (DateTime.UtcNow - _at).TotalMilliseconds));
            if (st == 2)
            {
                string err = GameBridge.UniTaskException(_ut);
                GameBridge.Log("save_probe err=faulted" + (string.IsNullOrEmpty(err) ? "" : " detail=" + err));
            }
            // C46: do not judge by mtime right after the click — the write often lands on leaving the room.
            _diskPending = true;
            _diskReason = "wait_scene_change";
            _diskSince = DateTime.UtcNow;
            GameBridge.Log("save_disk=defer reason=" + _diskReason + " sig=" + _sceneSigAtSave);
        }

        private static string SceneSig()
        {
            try
            {
                string act = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "-";
                bool room = GameBridge.IsSceneLoaded("S_RoomScene");
                return act + "|room=" + (room ? 1 : 0);
            }
            catch { return "?"; }
        }

        /// <summary>List RoomSaveDataV2_*.bin touched in the last 60s (path/size/mtime/sha8). Read-only.</summary>
        private static void DumpRecentFiles(string reason)
        {
            try
            {
                string dir = SaveStore.DefaultDir();
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    GameBridge.Log("save_disk dir_missing reason=" + (reason ?? "-"));
                    return;
                }
                DateTime cutoff = DateTime.UtcNow.AddSeconds(-60);
                int n = 0;
                foreach (string p in Directory.GetFiles(dir, "RoomSaveDataV2_*.bin"))
                {
                    FileInfo fi;
                    try { fi = new FileInfo(p); } catch { continue; }
                    if (fi.LastWriteTimeUtc < cutoff) continue;
                    string sha8 = "-";
                    try
                    {
                        using FileStream fs = File.OpenRead(p);
                        using var sha = System.Security.Cryptography.SHA256.Create();
                        byte[] h = sha.ComputeHash(fs);
                        sha8 = h[0].ToString("x2") + h[1].ToString("x2") + h[2].ToString("x2") + h[3].ToString("x2");
                    }
                    catch { }
                    GameBridge.Log("save_disk reason=" + (reason ?? "-") + " path=" + Path.GetFileName(p) +
                        " size=" + fi.Length + " mtime=" + fi.LastWriteTime.ToString("HH:mm:ss") + " sha8=" + sha8);
                    n++;
                }
                GameBridge.Log("save_disk dir=" + GameBridge.SafePath(dir) + " recent=" + n + " reason=" + (reason ?? "-"));
            }
            catch (Exception e) { GameBridge.Log("save_disk=fail err=" + e.GetType().Name); }
        }
    }
}
