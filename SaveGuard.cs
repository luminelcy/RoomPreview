using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace RoomPreview
{
    /// <summary>
    /// T-203/T-206: read-only witness. Keeps name→sha of the SaveData directory and reports
    /// changed/deleted/added files instead of just a boolean.
    /// </summary>
    internal static class SaveGuard
    {
        private static string _dir;
        /// <summary>d183: slot to report on (set by the caller; -1 = unknown).</summary>
        public static int Slot = -1;
        private static Dictionary<string, string> _map;
        private static int _count;

        public static void Capture()
        {
            _dir = null;
            _map = null;
            _count = 0;
            try
            {
                string dir = SaveStore.DefaultDir();
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    Log("save_guard=skip dir_missing");
                    return;
                }
                _dir = dir;
                _map = Snapshot(dir, out _count);
                Log("save_guard capture files=" + _count);
            }
            catch (Exception e)
            {
                _dir = null;
                Log("save_guard=skip err=" + e.GetType().Name);
            }
        }

        public static bool Verify(string tag)
        {
            if (_dir == null || _map == null)
            {
                Log("save_untouched=? tag=" + tag + " guard=skip");
                return false;
            }
            try
            {
                Dictionary<string, string> now = Snapshot(_dir, out int count);
                List<string> changed = new List<string>();
                List<string> added = new List<string>();
                List<string> deleted = new List<string>();

                foreach (var kv in _map)
                {
                    if (!now.TryGetValue(kv.Key, out string sha)) deleted.Add(kv.Key);
                    else if (!string.Equals(sha, kv.Value, StringComparison.Ordinal)) changed.Add(kv.Key);
                }
                foreach (var kv in now)
                    if (!_map.ContainsKey(kv.Key)) added.Add(kv.Key);

                bool same = changed.Count == 0 && deleted.Count == 0 && added.Count == 0;
                Log("save_untouched=" + (same ? 1 : 0) + " tag=" + tag +
                    " files=" + _count + "->" + count);
                Log("save_diff changed=" + List(changed) + " deleted=" + List(deleted) +
                    " added=" + List(added));
                Log("changed_files=" + (changed.Count + deleted.Count + added.Count));
                try
                {
                    string slotPath = Slot >= 0
                        ? Path.Combine(_dir, "RoomSaveDataV2_" + Slot + ".bin") : null;
                    if (slotPath != null && File.Exists(slotPath))
                    {
                        var fi = new FileInfo(slotPath);
                        using SHA256 s = SHA256.Create();
                        using FileStream fs = File.OpenRead(slotPath);
                        Log("slot_sha slot=" + Slot + " sha=" + Convert.ToHexString(s.ComputeHash(fs)).Substring(0, 8) +
                            " mtime=" + fi.LastWriteTime.ToString("HH:mm:ss"));
                    }
                }
                catch { }
                return same;
            }
            catch (Exception e)
            {
                Log("save_untouched=? tag=" + tag + " err=" + e.GetType().Name);
                return false;
            }
        }

        private static string List(List<string> names)
        {
            if (names == null || names.Count == 0) return "0";
            return names.Count + "[" + string.Join(",", names.Take(8)) + "]";
        }

        private static Dictionary<string, string> Snapshot(string dir, out int count)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            string[] files = Directory.GetFiles(dir);
            Array.Sort(files, StringComparer.Ordinal);
            count = files.Length;
            using SHA256 sha = SHA256.Create();
            foreach (string p in files)
            {
                string name = Path.GetFileName(p);
                if (!(name.StartsWith("RoomSaveDataV2_", StringComparison.Ordinal) ||
                      name == "CurrentSelectUserRoomId.bin")) continue;
                try
                {
                    using FileStream fs = File.OpenRead(p);
                    map[name] = Convert.ToHexString(sha.ComputeHash(fs));
                }
                catch { map[name] = "unreadable"; }
            }
            count = map.Count;
            return map;
        }

        private static void Log(string s)
        {
            try { GameBridge.Log(s); } catch { }
        }
    }
}
