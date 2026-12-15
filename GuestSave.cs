using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoomPreview
{
    /// <summary>
    /// T-186 v2: guest explicit save. Only called from the native save request (button), never during
    /// editing. Writes ONE new/own slot: first nonexistent RoomSaveDataV2_&lt;n&gt;.bin, rejects any other
    /// existing slot, rewrites UserRoomId.Index / LocalFileSlot.SlotId via JSON nodes, re-encrypts with
    /// PASSWORD_NOT_IN_USE_&lt;dst&gt;, readback-checks, and backs up before overwrite.
    /// </summary>
    internal static class GuestSave
    {
        private const string Prefix = "PASSWORD_NOT_IN_USE_";
        private static int _savedSlot = -1;

        /// <summary>New guest session: the next explicit save allocates a fresh free slot.</summary>
        public static void ResetSession() { _savedSlot = -1; }

        public static bool SaveCurrent(out string detail) => SaveCurrent("user", out detail);

        public static bool SaveCurrent(string sourceKind, out string detail)        {
            detail = null;
            try
            {
                if (!EnterRoom.GuestInjected) { detail = "not_guest_injected"; return false; }
                if (string.IsNullOrEmpty(sourceKind)) sourceKind = "user";

                object current = GameBridge.GetCurrentUserRoomData(null, out string gvia, out string gerr);
                if (current == null) { detail = "getter:" + gerr; Log("save_fail at=getter err=" + gerr); return true; }

                string curJson = GameBridge.SerializeCurrent(current, out string serr);
                if (string.IsNullOrEmpty(curJson)) { detail = "serialize:" + serr; Log("save_fail at=serialize err=" + serr); return true; }

                string source = EnterRoom.SourceJson;
                if (string.IsNullOrEmpty(source)) { detail = "source_missing"; Log("save_fail at=source"); return true; }

                string expectedUrd = null;
                try { expectedUrd = JsonNode.Parse(curJson)?["UserRoomData"]?.ToJsonString(); } catch { }
                if (string.IsNullOrEmpty(expectedUrd)) { detail = "urd_serialize"; Log("save_fail at=urd_serialize"); return true; }

                if (!SaveStore.TrySelectWriteDir(out string dir, out int accounts, out string dvia, out string derr))
                {
                    detail = "dir:" + derr;
                    Log("save_refuse " + derr + " accounts=" + accounts);
                    return true;
                }
                Log("save_dir accounts=" + accounts + " via=" + dvia);

                int dst;
                if (_savedSlot >= 0 && File.Exists(Path.Combine(dir, FileName(_savedSlot))))
                {
                    dst = _savedSlot;
                }
                else
                {
                    dst = FirstFreeSlot(dir);
                    if (dst < 0) { detail = "no_free_slot"; Log("save_refuse no_free_slot"); return true; }
                }

                string path = Path.Combine(dir, FileName(dst));
                bool own = dst == _savedSlot && File.Exists(path);
                if (File.Exists(path) && !own)
                {
                    detail = "slot_exists";
                    Log("save_refuse slot_exists slot=" + dst);
                    return true;
                }

                string rewritten;
                if (!MergeAndRewrite(source, curJson, dst, out rewritten, out string rerr))
                {
                    detail = "rewrite:" + rerr;
                    Log("save_fail at=rewrite err=" + rerr);
                    return true;
                }

                byte[] raw;
                if (!Encrypt(rewritten, dst, out raw, out string eerr))
                {
                    detail = "encrypt:" + eerr;
                    Log("save_fail at=encrypt err=" + eerr);
                    return true;
                }

                string backupFile = own ? Backup(dir, dst, path) : null;
                if (!own) BackupNewSlot(dir, dst, source);

                if (!SaveFileGuard.BlockFile(path)) File.WriteAllBytes(path, raw);

                bool decOk = SaveStore.TryDecrypt(raw, dst, out byte[] plain, out _);
                string rberr = null;
                bool rb = decOk && VerifyWritten(plain == null ? null : Encoding.UTF8.GetString(plain),
                                                 dst, expectedUrd, out rberr);
                string sha = Sha8(raw);
                if (!rb)
                {
                    detail = "readback:" + (rberr ?? "decrypt");
                    Log("save_readback ok=0 slot=" + dst + " at=" + (rberr ?? "decrypt"));
                    CleanupFailedWrite(path, own, backupFile, dst);
                    return true;
                }
                Log("save_readback ok=1 slot=" + dst + " index=" + dst + " urd=1");

                Log("save_explicit slot=" + dst + " src=guest=1 source=" + sourceKind + " via=" + (gvia ?? "-"));
                Log("save_source=" + sourceKind + " slot=" + dst);
                Log("save_ok slot=" + dst + " sha=" + sha + " bytes=" + raw.Length);
                _savedSlot = dst;
                detail = "slot=" + dst;
                return true;
            }
            catch (Exception e)
            {
                detail = e.GetType().Name;
                Log("save_fail at=exception err=" + e.GetType().Name);
                return true;
            }
        }

        private static bool VerifyWritten(string json, int dst, string expectedUrd, out string err)
        {
            err = null;
            try
            {
                if (string.IsNullOrEmpty(json)) { err = "empty"; return false; }
                JsonNode root = JsonNode.Parse(json);
                if (root == null) { err = "root_null"; return false; }

                JsonObject urid = root["UserRoomId"] as JsonObject;
                if (urid == null) { err = "urid_missing"; return false; }
                if (urid["Index"] == null || urid["Index"].GetValue<int>() != dst) { err = "index"; return false; }

                JsonObject slot = root["LocalFileSlot"] as JsonObject;
                if (slot == null) { err = "slot_missing"; return false; }
                if (slot["SlotId"] == null || slot["SlotId"].GetValue<int>() != dst) { err = "slot"; return false; }

                JsonObject wrapper = root["UserRoomDataWrapper"] as JsonObject;
                if (wrapper == null) { err = "wrapper_missing"; return false; }
                JsonNode back = wrapper["UserRoomData"];
                if (back == null) { err = "urd_missing"; return false; }
                if (back.ToJsonString() != expectedUrd) { err = "urd_diff"; return false; }
                return true;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        private static string FileName(int slot) => "RoomSaveDataV2_" + slot + ".bin";

        private static int FirstFreeSlot(string dir)
        {
            for (int s = 0; s <= 999; s++)
            {
                if (!File.Exists(Path.Combine(dir, FileName(s)))) return s;
            }
            return -1;
        }

        private static bool MergeAndRewrite(string sourceJson, string currentJson, int dst,
                                             out string rewritten, out string err)
        {
            rewritten = null;
            err = null;
            try
            {
                JsonNode source = JsonNode.Parse(sourceJson);
                JsonNode current = JsonNode.Parse(currentJson);
                if (source == null) { err = "source_null"; return false; }
                if (current == null) { err = "current_null"; return false; }

                JsonNode urd = current["UserRoomData"];
                if (urd == null) { err = "current_urd_missing"; return false; }

                JsonObject wrapper = source["UserRoomDataWrapper"] as JsonObject;
                if (wrapper == null) { err = "wrapper_missing"; return false; }
                wrapper["UserRoomData"] = JsonNode.Parse(urd.ToJsonString());

                JsonObject urid = source["UserRoomId"] as JsonObject;
                if (urid == null) { err = "UserRoomId_missing"; return false; }
                urid["Index"] = dst;

                JsonObject slot = source["LocalFileSlot"] as JsonObject;
                if (slot == null) { err = "LocalFileSlot_missing"; return false; }
                slot["SlotId"] = dst;

                rewritten = source.ToJsonString();
                return true;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        private static bool Encrypt(string json, int slot, out byte[] raw, out string err)
        {
            raw = null;
            err = null;
            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(json);
                byte[] salt = Random(16);
                byte[] iv = Random(16);
                byte[] key;
                using (var kdf = new Rfc2898DeriveBytes(Prefix + slot, salt, 1000, HashAlgorithmName.SHA1))
                    key = kdf.GetBytes(16);

                using Aes aes = Aes.Create();
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using ICryptoTransform enc = aes.CreateEncryptor();
                byte[] ct = enc.TransformFinalBlock(plain, 0, plain.Length);

                raw = new byte[32 + ct.Length];
                Buffer.BlockCopy(salt, 0, raw, 0, 16);
                Buffer.BlockCopy(iv, 0, raw, 16, 16);
                Buffer.BlockCopy(ct, 0, raw, 32, ct.Length);
                return true;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        private static string Backup(string dir, int slot, string path)
        {
            try
            {
                string bdir = BackupDir();
                Directory.CreateDirectory(bdir);
                string dst = Path.Combine(bdir, FileName(slot));
                File.Copy(path, dst, true);
                Log("save_backup dir=" + GameBridge.SafePath(bdir));
                return dst;
            }
            catch (Exception e) { Log("save_backup_fail err=" + e.GetType().Name); return null; }
        }

        /// <summary>T-186: readback failed → remove the bad new slot, or restore the overwritten own slot.</summary>
        private static void CleanupFailedWrite(string path, bool own, string backupFile, int slot)
        {
            try
            {
                bool restored = false;
                if (own && !string.IsNullOrEmpty(backupFile) && File.Exists(backupFile))
                {
                    File.Copy(backupFile, path, true);
                    restored = true;
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }
                Log("save_cleanup slot=" + slot + " deleted=" + (restored ? 0 : 1) + " restored=" + (restored ? 1 : 0));
            }
            catch (Exception e) { Log("save_cleanup_fail slot=" + slot + " err=" + e.GetType().Name); }
        }

        private static void BackupNewSlot(string dir, int dst, string sourceJson)
        {
            try
            {
                string bdir = BackupDir();
                Directory.CreateDirectory(bdir);
                File.WriteAllText(Path.Combine(bdir, "source.json"), sourceJson, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(bdir, "manifest.txt"),
                    "T-186 guest save\r\ndst=" + dst + "\r\nsrc_dir=" + dir + "\r\n", new UTF8Encoding(false));
                Log("save_backup dir=" + GameBridge.SafePath(bdir) + " source=1");
            }
            catch (Exception e) { Log("save_backup_fail err=" + e.GetType().Name); }
        }

        private static string BackupDir()
        {
            return Path.Combine(@"D:\gogh_backup", "roomclone_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        }

        private static byte[] Random(int n)
        {
            byte[] b = new byte[n];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(b);
            return b;
        }

        private static string Sha8(byte[] b)
        {
            using SHA256 sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(b)).Substring(0, 8);
        }

        private static void Log(string s)
        {
            try { GameBridge.Log(s); } catch { }
        }
    }
}
