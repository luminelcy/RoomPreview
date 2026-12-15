using System;
using System.Collections.Generic;

namespace RoomPreview
{
    /// <summary>P5-C: in-process loopback self-test (Ctrl+Shift+F10). Default off; no disk writes;
    /// only exercises the existing parser/handlers. Real P2P remains the only acceptance.</summary>
    internal static class SoloTest
    {
        public static bool Active => _phase != 0 || SingleGuest;
        public static bool SingleGuest { get; private set; }

        private static int _guestPhase;
        private static int _srcSlot = -1;
        private static string _srcName = "-";
        private static int _srcItems = -1;
        private static long _srcBytes = 0;
        private static string _srcSha = "-";
        private static int _selBefore = -1;
        private static DateTime _guestDeadline;
        private static bool _deadlineReported;
        private static DateTime _guestHard;
        private static int _lastPlacedSeen = -1;
        public static int ChunkSize = 4096;

        private static int _phase; // 0 idle, 1 host send, 2 guest feed, 3 done
        private static DateTime _deadline;
        private static readonly List<byte[]> Q = new List<byte[]>();
        private static int _pass, _total;
        private static int _sentLen;
        private static string _sha90Before = "-";
        private static bool _armOk;

        public static void Start()
        {
            if (Active) return;
            Q.Clear();
            _pass = 0; _total = 0;
            _phase = 1;
            _deadline = DateTime.UtcNow.AddSeconds(25);
            _deadlineReported = false;
            _sha90Before = P20.SlotSha(90);
            _armOk = false;
            GameBridge.Log("solo_begin chunk=" + ChunkSize);
            SnapP2P.SoloStartHost(1);
        }

        public static void OnLoopback(byte[] data)
        {
            if (_phase == 1 || _phase == 2) Q.Add(data ?? Array.Empty<byte>());
        }

        public static void NoteArm(bool ok) { _armOk = ok; }

        public static void StartGuest(int srcSlot, string name, int items, long bytes)
        {
        SnapP2P.ResetHelloMismatch();
            if (Active) return;
            int cur = -1;
            try { cur = RoomProbe.ResolveCurrentSlot(); } catch { }
            if (cur < 0) { try { GameBridge.TryReadCurrentSelectUserRoomId(out cur); } catch { } }
            if (cur < 0)
            {
                GameBridge.Log("solo_guest fail reason=current_unknown src=" + srcSlot);
                return;
            }
            string dir = SaveStore.DefaultDir();
            string path = System.IO.Path.Combine(dir, "RoomSaveDataV2_" + srcSlot + ".bin");
            if (srcSlot < 0 || !System.IO.File.Exists(path))
            {
                GameBridge.Log("solo_guest fail reason=source_missing src=" + srcSlot);
                return;
            }
            if (srcSlot == cur)
            {
                GameBridge.Log("solo_guest fail reason=same_slot src=" + srcSlot);
                return;
            }
            byte[] raw = System.IO.File.ReadAllBytes(path);
            byte[] plain = null;
            if (!SaveStore.TryDecrypt(raw, srcSlot, out plain, out _))
            {
                for (int i = 0; i <= 999 && plain == null; i++) SaveStore.TryDecrypt(raw, i, out plain, out _);
            }
            if (plain == null)
            {
                GameBridge.Log("solo_guest fail reason=source_missing src=" + srcSlot);
                return;
            }
            int roomId = SlotInjector.RoomIdOfSlot(srcSlot);
            if (roomId < 0) roomId = 0;
            _srcSlot = srcSlot;
            _srcName = string.IsNullOrEmpty(name) ? "-" : name;
            _srcItems = items;
            _srcBytes = bytes;
            _srcSha = P20.SlotSha(srcSlot);
            _selBefore = -1;
            try { GameBridge.TryReadCurrentSelectUserRoomId(out _selBefore); } catch { }
            SingleGuest = true;
            _guestPhase = 1;
            _guestDeadline = DateTime.UtcNow.AddSeconds(60);
            _guestHard = DateTime.UtcNow.AddSeconds(180);
            _lastPlacedSeen = -1;
            uint crc = SnapP2P.SoloCrc32(plain);
            var frames = new List<byte[]>();
            frames.Add(System.Text.Encoding.ASCII.GetBytes("RP2|" + srcSlot + "|" + roomId + "|" +
                plain.Length + "|" + crc + "\n"));
            int off = 0;
            while (off < plain.Length)
            {
                int n = Math.Min(ChunkSize, plain.Length - off);
                byte[] c = new byte[n];
                Buffer.BlockCopy(plain, off, c, 0, n);
                frames.Add(c);
                off += n;
            }
            frames.Add(Array.Empty<byte>());
            GameBridge.Log("solo_guest start src=" + srcSlot + " name=" + _srcName +
                " items=" + _srcItems + " bytes=" + _srcBytes +
                " roomid=" + roomId + " len=" + plain.Length +
                " crc=" + crc.ToString("x8") + " chunks=" + (frames.Count - 1));
            FurnitureSync.SetPeerToken("solo");
            SnapP2P.SoloBeginGuest(1);
            try { P3Link.NoteGuestBegin(1); } catch { }
            for (int i = 0; i < frames.Count; i++) SnapP2P.SoloFeed(frames[i]);
            _guestPhase = 2;
        }

        public static void Tick()
        {
            if (_phase == 0 && _guestPhase == 0) return;
            if (_phase != 0 && DateTime.UtcNow > _deadline)
            {
                if (!_deadlineReported)
                {
                    _deadlineReported = true;
                    Case("deadline", false);
                }
                Finish();
                return;
            }
            if (_phase == 1)
            {
                if (!SnapP2P.SoloSendDone) return;
                _sentLen = SnapP2P.SoloSentLen;
                Case("send_bytes", _sentLen > 0);
                Case("chunks_ge2", Q.Count >= 3);
                _phase = 2;
                FeedValid();
                return;
            }
            if (_phase == 2)
            {
                _phase = 3;
                Evaluate();
                Finish();
                return;
            }
            if (_guestPhase == 2)
            {
                int placedNow = -1;
                try { placedNow = GameBridge.PlacedRoomObjectCount(out _); } catch { }
                if (placedNow != _lastPlacedSeen)
                {
                    _lastPlacedSeen = placedNow;
                    DateTime nd = DateTime.UtcNow.AddSeconds(20);
                    if (nd > _guestHard) nd = _guestHard;
                    _guestDeadline = nd;
                    GameBridge.Log("solo_guest progress placed=" + placedNow +
                        " expect=" + P20.ExpectItems);
                }
                if (GameBridge.IsEditSceneLoaded())
                {
                    _guestPhase = 3;
                    int placed = -1;
                    try { placed = RoomProbe.CountHandlers(); } catch { }
                    GameBridge.Log("solo_guest ok slot=" + P20.ArmSlot + " room=" + P20.ArmRoomId +
                        " placed=" + placed + " source=" + _srcSlot + " name=" + _srcName);
                    return;
                }
                int expectNow = P20.ExpectItems;
                bool reached = placedNow >= 0 && expectNow > 0 && placedNow >= expectNow;
                if (!reached && (DateTime.UtcNow > _guestDeadline || DateTime.UtcNow > _guestHard))
                {
                    GameBridge.Log("solo_guest fail reason=arm_fail src=" + _srcSlot +
                        " placed=" + placedNow);
                    GuestCleanup();
                }
                return;
            }
            if (_guestPhase == 3)
            {
                if (!GameBridge.IsEditSceneLoaded()) GuestCleanup();
            }
        }

        private static void FeedValid()
        {
            SnapP2P.SoloBeginGuest(1);
            for (int i = 0; i < Q.Count; i++) SnapP2P.SoloFeed(Q[i]);
            Case("snap_len", SnapP2P.SoloRecvLen == _sentLen);
            Case("crc_ok", SnapP2P.SoloCrcOk);
            Case("snap_ack", SnapP2P.SoloAck > 0);
            Case("arm", _armOk);
            Case("slot90_sha", P20.SlotSha(90) == _sha90Before);
            Case("resend_le2", SnapP2P.SoloResendLeft <= 2);
        }

        private static void Evaluate()
        {
            // CRC negative
            SnapP2P.SoloBeginGuest(1);
            int badIdx = -1;
            for (int i = 1; i < Q.Count; i++)
            {
                byte[] f = Q[i];
                if (f == null || f.Length < 16) continue;
                if (f[0] == (byte)'R' && f.Length > 3 && f[1] == (byte)'P') continue;
                badIdx = i;
                break;
            }
            if (badIdx >= 0)
            {
                byte[] bad = (byte[])Q[badIdx].Clone();
                bad[bad.Length - 1] ^= 0x5A;
                for (int i = 0; i < Q.Count; i++) SnapP2P.SoloFeed(i == badIdx ? bad : Q[i]);
                Case("crc_bad_reject", !SnapP2P.SoloCrcOk);
            }
            else Case("crc_bad_reject", false);

            // duplicate feed
            SnapP2P.SoloBeginGuest(1);
            for (int k = 0; k < 2; k++)
                for (int i = 0; i < Q.Count; i++) SnapP2P.SoloFeed(Q[i]);
            Case("dup_ok", SnapP2P.SoloRecvLen == _sentLen);

            // RT1 negatives (log/counter only)
            int s0 = FurnitureSync.SoloStale, p0 = FurnitureSync.SoloParent, c0 = FurnitureSync.SoloConflict;
            FurnitureSync.SetPeerToken("soloabcd");
            FurnitureSync.SoloApply("RT1|1|1|deadbeef|id1|p|z|0|0|0|0");
            Case("stale_sender", FurnitureSync.SoloStale > s0);
            FurnitureSync.SoloParentProbe();
            Case("parent_change", FurnitureSync.SoloParent > p0);
            FurnitureSync.SoloConflictProbe();
            Case("conflict", FurnitureSync.SoloConflict > c0);
        }

        private static void Case(string name, bool ok)
        {
            _total++;
            if (ok) _pass++;
            GameBridge.Log("solo_case name=" + name + " ok=" + (ok ? 1 : 0));
        }

        private static void GuestCleanup()
        {
            try { P20.ExitNow("solo"); } catch { }
            int sel = -1;
            try { GameBridge.TryReadCurrentSelectUserRoomId(out sel); } catch { }
            string sha = P20.SlotSha(_srcSlot);
            GameBridge.Log("solo_guest sha src=" + _srcSlot + " same=" + (sha == _srcSha ? 1 : 0) +
                " src_readonly=1 sha_before=" + _srcSha + " sha_after=" + sha +
                " select_before=" + _selBefore + " select_after=" + sel);
            SingleGuest = false;
            _guestPhase = 0;
            _srcSlot = -1;
        }

        private static void Finish()
        {
            GameBridge.Log("solo_test pass=" + _pass + "/" + _total);
            SnapP2P.SoloReset();
            try { P20.Restore("solo", false); } catch { }
            _phase = 0;
            _guestPhase = 0;
            _deadline = DateTime.MaxValue;
            Q.Clear();
        }
    }
}
