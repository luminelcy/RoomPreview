using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RoomPreview
{
    /// <summary>
    /// T-145 B-plan: guest snapshot -> brand-new empty slot (max+1, never overwrite) ->
    /// SelectCurrentUserRoomIdRequest -> native entry (mod pushes MoveRoomEditRequest after reload).
    /// Only the temp slot and CurrentSelectUserRoomId.bin are touched; backup + restore on close.
    /// </summary>
    internal static class SlotInjector
    {
        private const string Prefix = "PASSWORD_NOT_IN_USE_";
        private const string BinName = "CurrentSelectUserRoomId.bin";

        private static string _slotPath;
        private static string _backupPath;
        private static bool _hadBin;

        public static string LastBackupPath => _backupPath;
        public static string LastSlotPath => _slotPath;

        public static bool Prepare(string json, int srcSlot, out int slot, out string err)
        {
            slot = -1;
            err = null;
            try
            {
                if (string.IsNullOrEmpty(json)) { err = "snapshot_empty"; return false; }
                string dir = SaveStore.DefaultDir();
                if (!Directory.Exists(dir)) { err = "save_dir_missing"; return false; }

                slot = NextFreeSlot(dir);
                if (slot < 0) { err = "no_free_slot"; return false; }

                string dst = Path.Combine(dir, "RoomSaveDataV2_" + slot + ".bin");
                if (File.Exists(dst)) { err = "slot_exists"; return false; }

                string src = "RoomSaveDataV2_" + srcSlot + ".bin";
                byte[] plain = Encoding.UTF8.GetBytes(json);

                string jsonText = Encoding.UTF8.GetString(plain);
                string idxNeedle = "\"UserRoomId\":{\"Index\":" + srcSlot + "}";
                string slotNeedle = "\"LocalFileSlot\":{\"SlotId\":" + srcSlot + "}";
                if (jsonText.IndexOf(idxNeedle, StringComparison.Ordinal) < 0) { err = "index_field_missing"; return false; }
                if (jsonText.IndexOf(slotNeedle, StringComparison.Ordinal) < 0) { err = "slot_field_missing"; return false; }

                string newText = jsonText
                    .Replace(idxNeedle, "\"UserRoomId\":{\"Index\":" + slot + "}")
                    .Replace(slotNeedle, "\"LocalFileSlot\":{\"SlotId\":" + slot + "}");
                byte[] newPlain = Encoding.UTF8.GetBytes(newText);

                byte[] salt = RandomBytes(16);
                byte[] iv = RandomBytes(16);
                byte[] key;
                using (var kdf = new Rfc2898DeriveBytes(Prefix + slot, salt, 1000, HashAlgorithmName.SHA1))
                    key = kdf.GetBytes(16);

                using Aes aes = Aes.Create();
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using ICryptoTransform enc = aes.CreateEncryptor();
                byte[] ct = enc.TransformFinalBlock(newPlain, 0, newPlain.Length);

                byte[] raw = new byte[salt.Length + iv.Length + ct.Length];
                Buffer.BlockCopy(salt, 0, raw, 0, 16);
                Buffer.BlockCopy(iv, 0, raw, 16, 16);
                Buffer.BlockCopy(ct, 0, raw, 32, ct.Length);

                if (!SaveFileGuard.BlockFile(dst)) File.WriteAllBytes(dst, raw);
                _slotPath = dst;

                if (!ReadBack(dst, slot, out string rbErr))
                {
                    TryDelete(dst);
                    err = "readback_fail:" + rbErr;
                    return false;
                }

                BackupBin(dir);
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        public static bool PushSelect(int slot, out string err)
        {
            err = null;
            try
            {
                if (!GameBridge.PushSelectSlot(slot, out err)) return false;
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name;
                return false;
            }
        }

        /// <summary>C50: drop the mod guest slot this session created (never the origin slot, never a
        /// slot whose room id does not match ours). Source slots stay untouched.</summary>
        public static void DiscardSlot(int slot, int expectRoomId)
        {
            try
            {
                if (slot < 0) return;
                string dir = SaveStore.DefaultDir();
                string path = Path.Combine(dir, "RoomSaveDataV2_" + slot + ".bin");
                if (!File.Exists(path)) return;
                int rid = RoomIdOfSlot(slot);
                if (expectRoomId >= 0 && rid != expectRoomId)
                {
                    GameBridge.Log("guest_slot_discard=skip slot=" + slot + " rid=" + rid +
                                   " expect=" + expectRoomId);
                    return;
                }
                long size = new FileInfo(path).Length;
                File.Delete(path);
                if (_slotPath != null &&
                    string.Equals(_slotPath, path, StringComparison.OrdinalIgnoreCase)) _slotPath = null;
                GameBridge.Log("guest_slot_discard=1 slot=" + slot + " roomid=" + rid +
                               " size=" + size);
            }
            catch (Exception e) { GameBridge.Log("guest_slot_discard=err " + e.GetType().Name); }
        }

        public static void Cleanup()
        {
            try
            {
                if (_slotPath != null && File.Exists(_slotPath))
                {
                    File.Delete(_slotPath);
                    GameBridge.Log("slotinject_cleanup slot=" + Path.GetFileNameWithoutExtension(_slotPath) +
                                   " deleted=1 backup=" + (_backupPath ?? "-"));
                }
                RestoreBin();
            }
            catch (Exception e)
            {
                GameBridge.Log("slotinject_cleanup err=" + e.GetType().Name);
            }
            finally
            {
                _slotPath = null;
                _backupPath = null;
                _hadBin = false;
            }
        }

        /// <summary>
        /// T-173: write CurrentSelectUserRoomId.bin directly (no DI push).
        /// 48 B = salt16 + IV16 + AES-128-CBC/PKCS7(6 B plain: 01 01 &lt;i32 roomId LE&gt;).
        /// Backs up first; readback must decrypt to the same roomId.
        /// </summary>
        public static bool WriteSelectFile(int roomId, out string err)
        {
            err = null;
            try
            {
                string dir = SaveStore.DefaultDir();
                if (!Directory.Exists(dir)) { err = "save_dir_missing"; return false; }
                string bin = Path.Combine(dir, "CurrentSelectUserRoomId.bin");

                BackupBin(dir);

                byte[] plain = new byte[6];
                plain[0] = 1;
                plain[1] = 1;
                byte[] id = BitConverter.GetBytes(roomId);
                Buffer.BlockCopy(id, 0, plain, 2, 4);

                byte[] salt = RandomBytes(16);
                byte[] iv = RandomBytes(16);
                byte[] key;
                using (var kdf = new Rfc2898DeriveBytes(RoomProbe.SelectPassword, salt, 1000, HashAlgorithmName.SHA1))
                    key = kdf.GetBytes(16);

                using Aes aes = Aes.Create();
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using ICryptoTransform enc = aes.CreateEncryptor();
                byte[] ct = enc.TransformFinalBlock(plain, 0, plain.Length);
                if (ct.Length != 16) { err = "ct_len_" + ct.Length; GameBridge.Log("select_file fail err=" + err); return false; }

                byte[] raw = new byte[48];
                Buffer.BlockCopy(salt, 0, raw, 0, 16);
                Buffer.BlockCopy(iv, 0, raw, 16, 16);
                Buffer.BlockCopy(ct, 0, raw, 32, 16);
                if (!SaveFileGuard.BlockFile(bin)) File.WriteAllBytes(bin, raw);

                bool ok = RoomProbe.TryReadSelectRoomId(out int back) && back == roomId;
                GameBridge.Log("select_file write roomId=" + roomId +
                               " readback=" + (ok ? roomId : -1) + " ok=" + (ok ? 1 : 0));
                if (!ok)
                {
                    err = "readback";
                    GameBridge.Log("select_file fail err=readback");
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                GameBridge.Log("select_file fail err=" + err);
                return false;
            }
        }

        /// <summary>T-175: room name of a written slot (plain JSON only; no account info).</summary>
        public static string RoomNameOfSlot(int slot)
        {
            try
            {
                string dir = SaveStore.DefaultDir();
                string path = Path.Combine(dir, "RoomSaveDataV2_" + slot + ".bin");
                if (!File.Exists(path)) return null;
                byte[] raw = File.ReadAllBytes(path);
                if (!SaveStore.TryDecrypt(raw, slot, out byte[] plain, out _)) return null;
                using JsonDocument doc = JsonDocument.Parse(plain);
                if (doc.RootElement.TryGetProperty("UserRoomDataWrapper", out JsonElement w) &&
                    w.TryGetProperty("RoomName", out JsonElement n) &&
                    n.ValueKind == JsonValueKind.String)
                    return (n.GetString() ?? "").Trim();
            }
            catch { }
            return null;
        }

        /// <summary>T-169: find the source slot password (header hint first, then 0..999).</summary>
        public static bool TryResolveSourceSlot(string path, int hint, out int slot)
        {
            slot = -1;
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (raw.Length < 33) return false;
                if (hint >= 0 && hint <= 999 && SaveStore.TryDecrypt(raw, hint, out _, out _))
                {
                    slot = hint;
                    return true;
                }
                for (int s = 0; s <= 999; s++)
                {
                    if (SaveStore.TryDecrypt(raw, s, out _, out _)) { slot = s; return true; }
                }
            }
            catch { }
            return false;
        }

        /// <summary>T-169: rewrite Index/SlotId and re-encrypt with the target slot password.</summary>
        public static bool Reencrypt(string json, int roomId, int slot, out byte[] raw, out string err)
        {
            raw = null;
            err = null;
            try
            {
                if (string.IsNullOrEmpty(json)) { err = "json_empty"; return false; }

                string newText = Regex.Replace(json,
                    "\"UserRoomId\"\\s*:\\s*\\{\\s*\"Index\"\\s*:\\s*-?\\d+",
                    "\"UserRoomId\":{\"Index\":" + roomId,
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                newText = Regex.Replace(newText,
                    "\"LocalFileSlot\"\\s*:\\s*\\{\\s*\"SlotId\"\\s*:\\s*-?\\d+",
                    "\"LocalFileSlot\":{\"SlotId\":" + slot,
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                if (newText.IndexOf("\"UserRoomId\":{\"Index\":" + roomId, StringComparison.Ordinal) < 0)
                { err = "index_rewrite_fail"; return false; }
                if (newText.IndexOf("\"LocalFileSlot\":{\"SlotId\":" + slot, StringComparison.Ordinal) < 0)
                { err = "slot_rewrite_fail"; return false; }

                byte[] plain = Encoding.UTF8.GetBytes(newText);
                byte[] salt = RandomBytes(16);
                byte[] iv = RandomBytes(16);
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

                byte[] outRaw = new byte[salt.Length + iv.Length + ct.Length];
                Buffer.BlockCopy(salt, 0, outRaw, 0, 16);
                Buffer.BlockCopy(iv, 0, outRaw, 16, 16);
                Buffer.BlockCopy(ct, 0, outRaw, 32, ct.Length);
                raw = outRaw;
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>T-157: the slot T-157 will use, peeked before any write (for enter_begin logging).</summary>
        public static int PeekNextSlot()
        {
            try
            {
                string dir = SaveStore.DefaultDir();
                if (!Directory.Exists(dir)) return -1;
                return NextFreeSlot(dir);
            }
            catch { return -1; }
        }

        /// <summary>
        /// T-157: snapshot file (RoomSaveDataV2 format) -> brand-new slot at max+1, new unique room id,
        /// re-encrypted with the new slot password. Source file is read-only; any existing slot aborts.
        /// Decrypts the snapshot by trying slot passwords 0..999 (it came from another save slot).
        /// </summary>
        public static bool PrepareFromFile(string srcPath, int srcHint, out int slot, out int newId, out int items,
                                           out int srcSlot, out string err)
        {
            slot = -1; newId = -1; items = -1; srcSlot = -1; err = null;
            try
            {
                if (string.IsNullOrEmpty(srcPath) || !File.Exists(srcPath)) { err = "snapshot_missing"; return false; }
                string dir = SaveStore.DefaultDir();
                if (!Directory.Exists(dir)) { err = "save_dir_missing"; return false; }

                byte[] raw = File.ReadAllBytes(srcPath);   // source stays read-only
                if (raw.Length < 33) { err = "snapshot_short"; return false; }

                // Header hostSlot is a free hint (T-158); fall back to 0..999 only when it is absent/wrong.
                byte[] plain = null;
                if (srcHint >= 0 && srcHint <= 999 &&
                    SaveStore.TryDecrypt(raw, srcHint, out byte[] ph, out _)) { srcSlot = srcHint; plain = ph; }
                if (plain == null)
                {
                    for (int s = 0; s <= 999; s++)
                    {
                        if (SaveStore.TryDecrypt(raw, s, out byte[] p, out _)) { srcSlot = s; plain = p; break; }
                    }
                }
                if (plain == null) { err = "snapshot_decrypt"; return false; }

                string json = new UTF8Encoding(false).GetString(plain);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("UserRoomDataWrapper", out JsonElement wrapper)) { err = "wrapper_missing"; return false; }
                if (!wrapper.TryGetProperty("UserRoomData", out JsonElement urd)) { err = "urd_missing"; return false; }
                if (!urd.TryGetProperty("UserRoomItemPlacementDataList", out JsonElement arr) ||
                    arr.ValueKind != JsonValueKind.Array) { err = "items_missing"; return false; }
                items = arr.GetArrayLength();
                if (items <= 0) { err = "snapshot_empty_room"; return false; }
                if (!root.TryGetProperty("UserRoomId", out JsonElement urid) ||
                    !urid.TryGetProperty("Index", out _)) { err = "index_field_missing"; return false; }
                if (!root.TryGetProperty("LocalFileSlot", out JsonElement lfs) ||
                    !lfs.TryGetProperty("SlotId", out _)) { err = "slot_field_missing"; return false; }

                slot = NextFreeSlot(dir);
                if (slot < 0) { err = "no_free_slot"; return false; }
                string dst = Path.Combine(dir, "RoomSaveDataV2_" + slot + ".bin");
                if (File.Exists(dst)) { err = "slot_exists"; return false; }
                try
                {
                    if (string.Equals(Path.GetFullPath(dst), Path.GetFullPath(srcPath), StringComparison.OrdinalIgnoreCase))
                    { err = "slot_exists"; return false; }
                }
                catch { }

                newId = NextFreeRoomId(dir, slot);

                string newText = Regex.Replace(json,
                    "\"UserRoomId\"\\s*:\\s*\\{\\s*\"Index\"\\s*:\\s*-?\\d+",
                    "\"UserRoomId\":{\"Index\":" + newId,
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                newText = Regex.Replace(newText,
                    "\"LocalFileSlot\"\\s*:\\s*\\{\\s*\"SlotId\"\\s*:\\s*-?\\d+",
                    "\"LocalFileSlot\":{\"SlotId\":" + slot,
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                if (newText.IndexOf("\"UserRoomId\":{\"Index\":" + newId, StringComparison.Ordinal) < 0)
                { err = "index_rewrite_fail"; return false; }
                if (newText.IndexOf("\"LocalFileSlot\":{\"SlotId\":" + slot, StringComparison.Ordinal) < 0)
                { err = "slot_rewrite_fail"; return false; }

                byte[] newPlain = Encoding.UTF8.GetBytes(newText);
                byte[] salt = RandomBytes(16);
                byte[] iv = RandomBytes(16);
                byte[] key;
                using (var kdf = new Rfc2898DeriveBytes(Prefix + slot, salt, 1000, HashAlgorithmName.SHA1))
                    key = kdf.GetBytes(16);

                using Aes aes = Aes.Create();
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using ICryptoTransform enc = aes.CreateEncryptor();
                byte[] ct = enc.TransformFinalBlock(newPlain, 0, newPlain.Length);

                byte[] outRaw = new byte[salt.Length + iv.Length + ct.Length];
                Buffer.BlockCopy(salt, 0, outRaw, 0, 16);
                Buffer.BlockCopy(iv, 0, outRaw, 16, 16);
                Buffer.BlockCopy(ct, 0, outRaw, 32, ct.Length);

                BackupBin(dir);
                if (!SaveFileGuard.BlockFile(dst)) File.WriteAllBytes(dst, outRaw);
                _slotPath = dst;

                if (!ReadBackNew(dst, slot, newId, out string rbErr))
                {
                    TryDelete(dst);
                    err = "readback_fail:" + rbErr;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>C50: guest snapshot bytes (P2P/import) -> mod free slot. Same RoomClone semantics as
        /// PrepareFromFile: rewrite Index/SlotId, encrypt with the target slot password, readback.
        /// Source bytes/slot stay read-only; never touches the origin slot.</summary>
        public static bool PrepareFromBytes(byte[] raw, int srcHint,
                                            out int slot, out int newId, out int items,
                                            out int srcSlot, out string err)
        {
            slot = -1; newId = -1; items = -1; srcSlot = -1; err = null;
            try
            {
                if (raw == null || raw.Length < 33) { err = "snapshot_short"; return false; }
                string dir = SaveStore.DefaultDir();
                if (!Directory.Exists(dir)) { err = "save_dir_missing"; return false; }

                byte[] plain = null;
                if (srcHint >= 0 && srcHint <= 999 &&
                    SaveStore.TryDecrypt(raw, srcHint, out byte[] ph, out _)) { srcSlot = srcHint; plain = ph; }
                if (plain == null)
                {
                    for (int s = 0; s <= 999; s++)
                    {
                        if (SaveStore.TryDecrypt(raw, s, out byte[] p, out _)) { srcSlot = s; plain = p; break; }
                    }
                }
                if (plain == null) { err = "snapshot_decrypt"; return false; }

                string json = new UTF8Encoding(false).GetString(plain);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("UserRoomDataWrapper", out JsonElement wrapper)) { err = "wrapper_missing"; return false; }
                if (!wrapper.TryGetProperty("UserRoomData", out JsonElement urd)) { err = "urd_missing"; return false; }
                if (!urd.TryGetProperty("UserRoomItemPlacementDataList", out JsonElement arr) ||
                    arr.ValueKind != JsonValueKind.Array) { err = "items_missing"; return false; }
                items = arr.GetArrayLength();
                if (items <= 0) { err = "snapshot_empty_room"; return false; }
                if (!root.TryGetProperty("UserRoomId", out JsonElement urid) ||
                    !urid.TryGetProperty("Index", out _)) { err = "index_field_missing"; return false; }
                if (!root.TryGetProperty("LocalFileSlot", out JsonElement lfs) ||
                    !lfs.TryGetProperty("SlotId", out _)) { err = "slot_field_missing"; return false; }

                slot = NextFreeSlot(dir);
                if (slot < 0) { err = "no_free_slot"; return false; }
                string dst = Path.Combine(dir, "RoomSaveDataV2_" + slot + ".bin");
                if (File.Exists(dst)) { err = "slot_exists"; return false; }

                newId = NextFreeRoomId(dir, slot);
                string newText = Regex.Replace(json,
                    "\"UserRoomId\"\\s*:\\s*\\{\\s*\"Index\"\\s*:\\s*-?\\d+",
                    "\"UserRoomId\":{\"Index\":" + newId,
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                newText = Regex.Replace(newText,
                    "\"LocalFileSlot\"\\s*:\\s*\\{\\s*\"SlotId\"\\s*:\\s*-?\\d+",
                    "\"LocalFileSlot\":{\"SlotId\":" + slot,
                    RegexOptions.None, TimeSpan.FromSeconds(2));
                if (newText.IndexOf("\"UserRoomId\":{\"Index\":" + newId, StringComparison.Ordinal) < 0)
                { err = "index_rewrite_fail"; return false; }
                if (newText.IndexOf("\"LocalFileSlot\":{\"SlotId\":" + slot, StringComparison.Ordinal) < 0)
                { err = "slot_rewrite_fail"; return false; }

                  // P1.1: official registration first — RoomSceneLoader reads the repository's memory
                  // collection, so a bare file write never shows up there.
                  BackupBin(dir);
                  object saveObj = GameBridge.DeserializeSave(newText, out string dsErr);
                  string repoVia = "-";
                  int datasBefore = -1, datasAfter = -1;
                  string repoErr = dsErr;
                  string saveErr = null;
                  bool repoOk = false;
                  bool saveInvoked = false;
                  if (saveObj != null)
                      repoOk = GameBridge.RepoSaveObject(saveObj, slot, newId, out repoVia,
                          out datasBefore, out datasAfter, out saveInvoked, out saveErr);
                  if (!string.IsNullOrEmpty(saveErr))
                      repoErr = string.IsNullOrEmpty(repoErr) ? saveErr : repoErr + "|" + saveErr;

                  if (!repoOk && !saveInvoked)
                  {
                      // Fallback: hand-built AES write (the repo never saw this slot at all).
                      byte[] newPlain = Encoding.UTF8.GetBytes(newText);
                      byte[] salt = RandomBytes(16);
                      byte[] iv = RandomBytes(16);
                      byte[] key;
                      using (var kdf = new Rfc2898DeriveBytes(Prefix + slot, salt, 1000, HashAlgorithmName.SHA1))
                          key = kdf.GetBytes(16);

                      using Aes aes = Aes.Create();
                      aes.Key = key;
                      aes.IV = iv;
                      aes.Mode = CipherMode.CBC;
                      aes.Padding = PaddingMode.PKCS7;
                      using ICryptoTransform enc = aes.CreateEncryptor();
                      byte[] ct = enc.TransformFinalBlock(newPlain, 0, newPlain.Length);

                      byte[] outRaw = new byte[salt.Length + iv.Length + ct.Length];
                      Buffer.BlockCopy(salt, 0, outRaw, 0, 16);
                      Buffer.BlockCopy(iv, 0, outRaw, 16, 16);
                      Buffer.BlockCopy(ct, 0, outRaw, 32, ct.Length);

                      if (!SaveFileGuard.BlockFile(dst)) File.WriteAllBytes(dst, outRaw);
                      _slotPath = dst;
                  }

                  string repoPath = repoOk ? "official" : (saveInvoked ? "official_file" : "file");
                  GameBridge.Log("repo_save=" + (repoOk ? "ok" : "fail") + " slot=" + slot + " roomid=" + newId +
                      " repo_save_via=" + (repoOk ? (repoVia ?? "-") : "-") +
                      " path=" + repoPath + " save_invoked=" + (saveInvoked ? 1 : 0) +
                      " datas_count_before=" + datasBefore + " datas_count_after=" + datasAfter +
                      (string.IsNullOrEmpty(repoErr) ? "" : " err=" + repoErr));

                  if (!File.Exists(dst))
                  {
                      err = "write_missing:repo=" + repoPath;
                      return false;
                  }

                  int writtenItems = -1;
                  long writtenBytes = -1;
                  try { writtenBytes = new FileInfo(dst).Length; } catch { }

                  if (repoOk)
                  {
                      // Official path: verify through repo.Load, never through SaveStore's AES.
                      // On failure keep the file (the repo already registered it) and fail the enter.
                      object loaded = GameBridge.RepoLoad(slot, out string rlErr);
                      string rbReason = null;
                      if (loaded == null) rbReason = rlErr ?? "load_null";
                      else
                      {
                          int lIdx = GameBridge.SaveRoomId(loaded, out int lSlot);
                          writtenItems = GameBridge.SaveItemCount(loaded);
                          if (lIdx != newId) rbReason = "index_mismatch:" + lIdx + "/" + newId;
                          else if (lSlot != slot) rbReason = "slot_mismatch:" + lSlot + "/" + slot;
                          else if (writtenItems <= 0) rbReason = "items_zero";
                      }
                      GameBridge.Log("readback_official=" + (rbReason == null ? "ok" : "fail") +
                          " slot=" + slot + " roomid=" + newId +
                          (rbReason == null ? " items=" + writtenItems : " reason=" + rbReason));
                      if (rbReason != null)
                      {
                          err = "readback_official:" + rbReason;
                          return false;
                      }

                      // P1.1c: the official path owns the slot file too; without this Cleanup()
                      // never knows about it and every run leaks one slot (NextFreeSlot keeps rising).
                      _slotPath = dst;
                      if (!File.Exists(dst))
                      {
                          GameBridge.Log("official_path_miss dst=" + dst);
                          err = "official_path_miss";
                          return false;
                      }
                  }
                  else if (saveInvoked)
                  {
                      // The official Save wrote (or may have written) this slot but the repo does not
                      // see the object. Keep the file as evidence; never overwrite it with our AES.
                      GameBridge.Log("repo_registered=0 save_invoked=1 path=official_file keep=1 slot=" +
                          slot + " roomid=" + newId);
                      err = "repo_not_registered_after_save";
                      return false;
                  }
                  else if (!ReadBackNew(dst, slot, newId, out string rbErr))
                  {
                      TryDelete(dst);
                      err = "readback_fail:" + rbErr;
                      return false;
                  }

                  bool cacheOk = false;
                  string cacheDetail = null;
                  object wrapperObj = saveObj == null ? null : GameBridge.Prop(saveObj, "UserRoomDataWrapper");
                  if (wrapperObj != null)
                  {
                      try { cacheOk = GameBridge.CachePut(newId, wrapperObj, out _, out cacheDetail); }
                      catch (Exception e) { cacheDetail = e.GetType().Name; }
                  }
                  GameBridge.Log("cache_add=" + (cacheOk ? "ok" : "fail") + " roomid=" + newId + " slot=" + slot +
                      (string.IsNullOrEmpty(cacheDetail) ? " reason=no_wrapper" : " " + cacheDetail));

                  if (writtenItems < 0) writtenItems = CountItems(dst, slot);
                  GameBridge.Log("slot_after_write slot=" + slot + " bytes=" + writtenBytes + " items=" +
                      (writtenItems < 0 ? items : writtenItems) + " roomid=" + newId +
                      " repo=" + repoPath);

                  // P1.1d: read-only probes after the write; never gate the entry.
                  try { GameBridge.ProbeRepoLoadAll(slot, newId); } catch { }
                  try { GameBridge.ProbeRepoCounts(slot, newId); } catch { }
                  try { GameBridge.ProbeSlotSchema(); } catch { }
                  return true;
            }
            catch (Exception e)
            {
                err = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>C50: roomId (UserRoomId.Index) of an existing slot, read-only.</summary>
        public static int RoomIdOfSlot(int slot)
        {
            try
            {
                string dir = SaveStore.DefaultDir();
                string path = Path.Combine(dir, "RoomSaveDataV2_" + slot + ".bin");
                if (!File.Exists(path)) return -1;
                byte[] raw = File.ReadAllBytes(path);
                if (!SaveStore.TryDecrypt(raw, slot, out byte[] plain, out _)) return -1;
                using JsonDocument doc = JsonDocument.Parse(plain);
                if (doc.RootElement.TryGetProperty("UserRoomId", out JsonElement u) &&
                    u.TryGetProperty("Index", out JsonElement ix) && ix.ValueKind == JsonValueKind.Number)
                    return ix.GetInt32();
            }
            catch { }
            return -1;
        }

        /// <summary>T-157 failure rollback: delete the temp slot and restore CurrentSelectUserRoomId.bin.</summary>
        public static bool Rollback()
        {
            bool ok = true;
            try
            {
                if (_slotPath != null && File.Exists(_slotPath)) File.Delete(_slotPath);
                GameBridge.Log("slotinject_rollback slot=" +
                               (_slotPath == null ? "-" : Path.GetFileNameWithoutExtension(_slotPath)));
            }
            catch (Exception e) { ok = false; GameBridge.Log("slotinject_rollback delete_err=" + e.GetType().Name); }
            try { RestoreBin(); }
            catch (Exception e) { ok = false; GameBridge.Log("slotinject_rollback bin_err=" + e.GetType().Name); }
            _slotPath = null;
            _backupPath = null;
            _hadBin = false;
            return ok;
        }

        private static int NextFreeRoomId(string dir, int start)
        {
            HashSet<int> used = new HashSet<int>();
            try
            {
                foreach (string p in Directory.GetFiles(dir, "RoomSaveDataV2_*.bin"))
                {
                    if (!TryParseSlotFile(p, out int s)) continue;
                    try
                    {
                        byte[] raw = File.ReadAllBytes(p);
                        if (!SaveStore.TryDecrypt(raw, s, out byte[] plain, out _)) continue;
                        using JsonDocument doc = JsonDocument.Parse(plain);
                        if (doc.RootElement.TryGetProperty("UserRoomId", out JsonElement u) &&
                            u.TryGetProperty("Index", out JsonElement ix) && ix.ValueKind == JsonValueKind.Number)
                            used.Add(ix.GetInt32());
                    }
                    catch { }
                }
            }
            catch { }
            int id = start < 1 ? 1 : start;
            while (used.Contains(id) && id < 1000000) id++;
            return id;
        }

        private static bool TryParseSlotFile(string path, out int slot)
        {
            slot = -1;
            string name = Path.GetFileNameWithoutExtension(path);
            const string p = "RoomSaveDataV2_";
            if (!name.StartsWith(p, StringComparison.Ordinal)) return false;
            return int.TryParse(name.Substring(p.Length), out slot);
        }

        /// <summary>P1.1: item count of a written slot, read back through the slot password.</summary>
        private static int CountItems(string path, int slot)
        {
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (!SaveStore.TryDecrypt(raw, slot, out byte[] plain, out _)) return -1;
                using JsonDocument doc = JsonDocument.Parse(plain);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("UserRoomDataWrapper", out JsonElement w) &&
                    w.TryGetProperty("UserRoomData", out JsonElement u) &&
                    u.TryGetProperty("UserRoomItemPlacementDataList", out JsonElement a) &&
                    a.ValueKind == JsonValueKind.Array)
                    return a.GetArrayLength();
            }
            catch { }
            return -1;
        }

        private static bool ReadBackNew(string path, int slot, int roomId, out string err)
        {
            err = null;
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (!SaveStore.TryDecrypt(raw, slot, out byte[] plain, out _)) { err = "decrypt"; return false; }
                using JsonDocument doc = JsonDocument.Parse(plain);
                JsonElement root = doc.RootElement;
                int idx = root.GetProperty("UserRoomId").GetProperty("Index").GetInt32();
                int sid = root.GetProperty("LocalFileSlot").GetProperty("SlotId").GetInt32();
                if (idx != roomId || sid != slot) { err = "index_mismatch"; return false; }
                return true;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        private static int NextFreeSlot(string dir)
        {
            int max = -1;
            foreach (string p in Directory.GetFiles(dir, "RoomSaveDataV2_*.bin"))
            {
                Match m = Regex.Match(Path.GetFileNameWithoutExtension(p), @"^RoomSaveDataV2_(\d+)$");
                if (m.Success) max = Math.Max(max, int.Parse(m.Groups[1].Value));
            }
            int next = max + 1;
            return next <= 999 ? next : -1;
        }

        private static bool ReadBack(string path, int slot, out string err)
        {
            err = null;
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (!SaveStore.TryDecrypt(raw, slot, out byte[] plain, out _)) { err = "decrypt"; return false; }
                using JsonDocument doc = JsonDocument.Parse(plain);
                JsonElement root = doc.RootElement;
                int idx = root.GetProperty("UserRoomId").GetProperty("Index").GetInt32();
                int sid = root.GetProperty("LocalFileSlot").GetProperty("SlotId").GetInt32();
                if (idx != slot || sid != slot) { err = "index_mismatch"; return false; }
                return true;
            }
            catch (Exception e) { err = e.GetType().Name; return false; }
        }

        private static void BackupBin(string dir)
        {
            string bin = Path.Combine(dir, BinName);
            _hadBin = File.Exists(bin);
            if (!_hadBin) return;

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string backupDir = Path.Combine(@"D:\gogh_backup", "slotinject_" + stamp);
            Directory.CreateDirectory(backupDir);
            _backupPath = Path.Combine(backupDir, BinName);
            File.Copy(bin, _backupPath, true);
        }

        private static void RestoreBin()
        {
            string dir = SaveStore.DefaultDir();
            string bin = Path.Combine(dir, BinName);
            if (_backupPath != null && File.Exists(_backupPath))
            {
                File.Copy(_backupPath, bin, true);
                GameBridge.Log("slotinject_restore bin=1 backup=" + _backupPath);
            }
            else if (!_hadBin && File.Exists(bin))
            {
                File.Delete(bin);
                GameBridge.Log("slotinject_restore bin=deleted backup=-");
            }
        }

        private static byte[] RandomBytes(int n)
        {
            byte[] b = new byte[n];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(b);
            return b;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
