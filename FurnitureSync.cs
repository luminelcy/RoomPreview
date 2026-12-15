using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using UnityEngine.UI;

namespace RoomPreview
{
    /// <summary>P4.1: live furniture move sync (RT1 on ch0). String placement ids (class Id@0x10).
    /// No disk writes, no repo.Save.</summary>
    internal static class FurnitureSync
    {
        private static bool _tried;
        private static string _token = Guid.NewGuid().ToString("N").Substring(0, 8);
        private static string _peerToken = "0";

        private static readonly Queue<string> _inbox = new Queue<string>();
        private static readonly Dictionary<string, long> _lastSeq = new Dictionary<string, long>();
        private static readonly Dictionary<string, string> _lastSender = new Dictionary<string, string>();
        private static readonly Dictionary<string, DateTime> _lastSendAt = new Dictionary<string, DateTime>();
        private static DateTime _lastSendAny = DateTime.MinValue;

        private static readonly List<object> _handlers = new List<object>();
        private static DateTime _handlersAt = DateTime.MinValue;
        private static bool _remoteApply;
        private static long _seq;
        private static uint _msgId;
        private static readonly Dictionary<uint, DateTime> _pendingAt =
            new Dictionary<uint, DateTime>();
        private static readonly Dictionary<uint, string> _pendingMsg =
            new Dictionary<uint, string>();
        private static readonly Dictionary<uint, int> _pendingTries =
            new Dictionary<uint, int>();
        private static bool _peerLostLogged;
        private const string Proto = "RT2";

        private static DateTime _lSendAt, _lApplyAt, _lDropAt, _lConflictAt, _lPrefixAt, _lEchoAt;
        private static DateTime _lEpochAt;
        private static int _prefixCount;
        private static int _idLogs;
        private static int _anomaly;
        public static int SoloStale, SoloParent, SoloConflict;
        private static DateTime _lAnomalyAt;

        private static GameObject _badgeRoot;
        private static Text _badgeText;
        private static Font _badgeFont;
        private static DateTime _badgeHideAt = DateTime.MinValue;

        public static string Token => _token;
        public static string Token4 => _token.Substring(0, 4);
        public static bool PeerConnected => _peerSeen;
        private static void ResetSessionState()
        {
            int n = 0;
            try { _knownIds.Clear(); _handlers.Clear(); _handlersAt = DateTime.MinValue; n++; } catch { }
            try { _moveCache.Clear(); _moveDirty.Clear(); _moveLastAt.Clear(); n++; } catch { }
            try { _lastApplied.Clear(); n++; } catch { }
            try { _pendingAdd.Clear(); _addRetryAt.Clear(); n++; } catch { }
            try { _sentAddOnce.Clear(); n++; } catch { }
            try { _pendingAttach.Clear(); _pendingAttachAt.Clear(); _attachTries.Clear(); _attachSince.Clear(); _attachRestored.Clear(); _attachRebuilt.Clear(); n++; } catch { }
            try { _visualCheck.Clear(); n++; } catch { }
            try { _visualMeta.Clear(); n++; } catch { }
            try { _suppress.Clear(); n++; } catch { }
            try { _seenMid.Clear(); n++; } catch { }
            try { _pendingOps.Clear(); n++; } catch { }
            try { _batch.Clear(); n++; } catch { }
            try { _pendingAt.Clear(); n++; } catch { }
            try { _pendingMsg.Clear(); n++; } catch { }
            try { _pendingTries.Clear(); n++; } catch { }
            try { _pendAck.Clear(); n++; } catch { }
            try { _rt2cVer.Clear(); n++; } catch { }
            try { _lockedIds.Clear(); n++; } catch { }
            try { _visualStart.Clear(); n++; } catch { }
            try { _lastSendAt.Clear(); n++; } catch { }
            try { _localRetry.Clear(); n++; } catch { }
            try { _attachSkipAt.Clear(); _attachSkipN.Clear(); n++; } catch { }
            try { _rt2cVerifyAt.Clear(); _rt2cVerify2.Clear(); _rt2cSentAt.Clear(); _rt2cApplied.Clear(); _rt2cRecheckAt.Clear(); _hostQMap.Clear(); _numCache.Clear(); _customReqAt.Clear(); _stateRestoreAt.Clear(); _rt2cWasCust.Clear(); _rt2cClearN.Clear(); _rt2cClearAt.Clear(); _rt2cClearedAt.Clear(); n++; } catch { }
            _reconAt = DateTime.MinValue; _digestAt = DateTime.MinValue; _hostQTotal = 0; _hostQLast = 0; _rt2cEmptyLogAt = DateTime.MinValue; _customPollOffset = 0; _applierCustLogAt = DateTime.MinValue; _customSrcLogAt = DateTime.MinValue; _hostUrdCheckAt = DateTime.MinValue; _addRetryLogAt = DateTime.MinValue;
            GameBridge.Log("session_state_reset n=" + n);
        }

        public static void SessionReset()
        {
            try { ResetSessionState(); } catch { }
        }

        private static bool _applying;
        public static bool Applying => _applying || _remoteApply;

        public static void ArmSync()
        {
            try { CommandPatch.ResetSeen(); } catch { }
            try { OnRecvStart(); } catch { }
            string role = P3Link.GuestActive ? "guest" : "host";
            GameBridge.Log("rt2_arm ok=1 role=" + role + " token=" + Token4 + " peer=" + (_peerToken ?? "0"));
        }
        private static DateTime _syncLogAt = DateTime.MinValue;
        private static DateTime _inboxHoldAt = DateTime.MinValue;
        private static DateTime _sendSkipAt = DateTime.MinValue;
        private static int _txN, _rxN, _apN, _dpN;
        private static double _tickAcc; private static int _tickN;
        private static DateTime _perfAt = DateTime.MinValue;
        private static double _secWatch, _secCustom, _tickMax;
        private static int _sWatchN, _sCustomN;
        public static void NoteSec(string key, double ms)
        {
            if (key == "watch") { _secWatch += ms; _sWatchN++; }
            else if (key == "custom") { _secCustom += ms; _sCustomN++; }
        }
        public static void NoteTickMs(double ms)
        {
            if (!SessionGate.Active) return;
            _tickAcc += ms; _tickN++;
            if (ms > _tickMax) _tickMax = ms;
            if (DateTime.UtcNow < _perfAt) return;
            _perfAt = DateTime.UtcNow.AddSeconds(10);
            double avg = _tickN > 0 ? _tickAcc / _tickN : -1;
            double w = _sWatchN > 0 ? _secWatch / _sWatchN : 0;
            double c = _sCustomN > 0 ? _secCustom / _sCustomN : 0;
            long gc = -1; try { gc = GC.GetTotalMemory(false) / (1024 * 1024); } catch { }
            GameBridge.Log("perf tick_ms=" + avg.ToString("0.00") + " max=" + _tickMax.ToString("0.00") +
                " scan=0 sel=0 custom=" + c.ToString("0.00") + " probe=0 watch=" + w.ToString("0.00") +
                " handlers=" + _handlers.Count + " gc=" + gc);
            _tickAcc = 0; _tickN = 0; _tickMax = 0;
            _secWatch = 0; _sWatchN = 0; _secCustom = 0; _sCustomN = 0;
        }
        private static readonly Dictionary<string, string> _selLast = new Dictionary<string, string>();
        private static void LogSel(string key, string msg)
        {
            try
            {
                string old;
                if (_selLast.TryGetValue(key, out old) && old == msg) return;
                _selLast[key] = msg;
                GameBridge.Log(msg);
            }
            catch { }
        }
        private static string _lastSyncState = "-";
        private static string _lastScanSig = "-";

        public static void Ensure()
        {
            if (_tried) return;
            _tried = true;
            try { SaveFileGuard.Install(); } catch { }
            try
            {
                Type t = GameBridge.T("RoomItemDragMoveHandleObjectPresenter");
                if (t == null) { GameBridge.Log("p4_hook fail reason=type_missing"); return; }
                MethodInfo target = null;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name.IndexOf("b__16_2", StringComparison.Ordinal) >= 0) { target = m; break; }
                }
                if (target == null) { GameBridge.Log("p4_hook fail reason=lambda_missing"); return; }
                if (PatchGate.Skip(target)) { GameBridge.Log("p4_hook fail reason=async"); return; }
                var harmony = new HarmonyLib.Harmony("RoomPreview.p4furn");
                MethodInfo post = typeof(FurnitureSync).GetMethod(nameof(OnPresenterPostfix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(target, postfix: new HarmonyMethod(post));
                GameBridge.Log("p4_hook ok target=" + target.Name + " token=" + Token4);

            }
            catch (Exception e) { GameBridge.Log("p4_hook fail err=" + e.GetType().Name); }
            try { InstallSelHook(); } catch { }
        }

        public static void SetPeerToken(string tok)
        {
            if (string.IsNullOrEmpty(tok)) return;
            string nt = tok.Trim();
            if (nt != _peerToken) ResetEpochs();
            _peerToken = nt;
            GameBridge.Log("p4_peer token=" + _peerToken.Substring(0, Math.Min(4, _peerToken.Length)));
            // d186: the host owns the session token - a guest adopts it so both sides match.
            try
            {
                if (P3Link.GuestActive && nt != _token)
                {
                    _token = nt;
                    GameBridge.Log("tok_adopt own=" + Token4 + " peer=" + _peerToken.Substring(0, Math.Min(4, _peerToken.Length)) +
                        " via=guest");
                    GameBridge.Log("rt2_arm ok=1 token=" + Token4 + " peer=" + (_peerToken ?? "0"));
                }
            }
            catch { }
        }

        private static DateTime _tokLogAt = DateTime.MinValue;
        private static DateTime _badTokAt = DateTime.MinValue;

        public static bool NeedPeerToken => string.IsNullOrEmpty(_peerToken) || _peerToken == "0";
        public static string PeerToken4 => string.IsNullOrEmpty(_peerToken) || _peerToken == "0" ? "0" :
            _peerToken.Substring(0, Math.Min(4, _peerToken.Length));

        private static string _tokHit = "-";
        private static bool TokOk(string tok)
        {
            _tokHit = "-";
            if (string.IsNullOrEmpty(tok) || tok == "0") return false;
            if (tok == _token) { _tokHit = "own"; return true; }
            if (_peerToken != "0" && tok == _peerToken) { _tokHit = "peer"; return true; }
            // d261: no prefix matching - exact token or sim only
            if (tok == "TEST" && _curFrom == "TEST") { _tokHit = "sim"; return true; }
            return false;
        }

        private static void TokAccept(string tok, string where)
        {
            if (DateTime.UtcNow < _tokLogAt) return;
            _tokLogAt = DateTime.UtcNow.AddSeconds(1);
            string p4 = _peerToken == null ? "0" : _peerToken.Substring(0, Math.Min(4, _peerToken.Length));
            GameBridge.Log("tok_ok own=" + Token4 + " peer=" + p4 + " tok=" +
                (tok.Length > 4 ? tok.Substring(0, 4) : tok) + " hit=" + _tokHit + " at=" + where);
        }

        private static void TokDrop(string tok, string head)
        {
            if (DateTime.UtcNow < _badTokAt) return;
            _badTokAt = DateTime.UtcNow.AddSeconds(1);
            string p4 = _peerToken == null ? "0" : _peerToken.Substring(0, Math.Min(4, _peerToken.Length));
            GameBridge.Log("p4_drop reason=token own=" + Token4 + " peer=" + p4 +
                " got=" + (string.IsNullOrEmpty(tok) ? "-" : tok.Substring(0, Math.Min(8, tok.Length))) +
                " head=" + (head ?? "-"));
        }

        public static void ResetEpochs()
        {
            _lastSeq.Clear();
            _lastSender.Clear();
            GameBridge.Log("epochs_reset keep_peer=" + PeerToken4);
        }

        public static void OnRecvStart()
        {
            ResetEpochs();
        }

        public static void OnLinkEnd()
        {
            _inbox.Clear();
            ResetEpochs();
            try { ResetSessionState(); } catch { }
            _remoteApply = false;
            _anomaly = 0;
            // d193: keep _peerToken across reconnects; explicit ResetAll clears it.
        }

        public static void ResetAll()
        {
            _peerToken = "0";
            _inbox.Clear();
            ResetEpochs();
            try { ResetSessionState(); } catch { }
        }

        public static string BuildSha8
        {
            get
            {
                try
                {
                    return typeof(FurnitureSync).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8);
                }
                catch { return "--------"; }
            }
        }

        public static void Enqueue(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                string hd = text.Length > 120 ? text.Substring(0, 120) : text;
                GameBridge.Log("p4_line dir=tx len=" + text.Length + " head=" + hd);
            }
            catch { }
            if (_inbox.Count > 256) _inbox.Dequeue();
            _inbox.Enqueue(text); _txN++;
        }

        public static void NoteUnknownPrefix() { NoteUnknownPrefix(null); }
        public static void NoteUnknownPrefix(string head)
        {
            _prefixCount++;
            if (DateTime.UtcNow < _lPrefixAt) return;
            _lPrefixAt = DateTime.UtcNow.AddSeconds(1);
            string h3 = "-";
            try
            {
                if (!string.IsNullOrEmpty(head))
                {
                    string[] sp = head.Split('|');
                    h3 = string.Join("|", sp, 0, Math.Min(3, sp.Length));
                    if (h3.Length > 64) h3 = h3.Substring(0, 64);
                }
            }
            catch { }
            GameBridge.Log("p4_drop reason=prefix n=" + _prefixCount + " head=" + h3);
        }

        private static void OnPresenterPostfix(object[] __args)
        {
            try
            {
                if (!GameBridge.IsEditSceneLoaded()) return;
                if (_remoteApply) { EchoSkip(); return; }
                if (P20.Armed)
                {
                    int sel = -1;
                    try { GameBridge.TryReadCurrentSelectUserRoomId(out sel); } catch { }
                    if (sel > 0 && sel != P20.ArmRoomId)
                    {
                        if (DateTime.UtcNow >= _lDropAt)
                        {
                            _lDropAt = DateTime.UtcNow.AddSeconds(1);
                            GameBridge.Log("p4_send skip=select_mismatch select=" + sel +
                                " arm=" + P20.ArmRoomId);
                        }
                        return;
                    }
                }
                if (__args == null || __args.Length == 0 || __args[0] == null) return;
                SendFromRequest(__args[0]);
            }
            catch (Exception e) { GameBridge.Log("p4_send fail err=" + e.GetType().Name); }
        }

        private static void EchoSkip()
        {
            if (DateTime.UtcNow < _lEchoAt) return;
            _lEchoAt = DateTime.UtcNow.AddSeconds(1);
            GameBridge.Log("p4_echo_skip");
        }

        private static void SendFromRequest(object req)
        {
            long rp = GameBridge.PtrOf(req);
            object handler = GameBridge.Field(req, "MovedRoomItemObjectInfo");
            if (handler == null && rp != 0)
            {
                try
                {
                    IntPtr hp = Marshal.ReadIntPtr((IntPtr)rp, 0x18);
                    if (hp != IntPtr.Zero) handler = RetypeOf("RoomItemObjectHandler", hp);
                }
                catch { }
            }
            if (handler == null) { Drop("-", "no_handler", true); return; }
            if (!GameBridge.IsUnityAlive(handler)) { Drop("-", "dead_handler", true); return; }

            object data = GameBridge.Prop(handler, "UserRoomItemPlacementData");
            string id = StrId(data == null ? null : GameBridge.Prop(data, "RoomItemPlacementId"));
            if (id == null)
            {
                object bd = GameBridge.Prop(req, "BeforeDragUserRoomItemPlacementData");
                id = StrId(bd == null ? null : GameBridge.Prop(bd, "RoomItemPlacementId"));
                IdLog("beforedrag", id);
            }
            else IdLog("handler_data", id);
            if (string.IsNullOrEmpty(id)) { Drop("-", "no_data", true); return; }

            if (data == null) { Drop(id, "no_data", true); return; }
            object pos = GameBridge.Prop(data, "PlacedPosition");
            if (pos == null) { Drop(id, "no_data", true); return; }
            float x = F(pos, "x"), y = F(pos, "y"), z = F(pos, "z");
            float rotY = 0f;
            try
            {
                object r = GameBridge.Prop(data, "PlacedRotation");
                if (r != null) rotY = Convert.ToSingle(r);
            }
            catch { }
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z)) { Drop(id, "no_data", true); return; }

            // d280: MovePlacedRoomItemRequest.ParentRoomItemPlacementId carries the DESTINATION parent
            // (view RVA 0x7946EE0 loads it from the raycast target's placement id; null = zone floor/top-level).
            // The old fallback to data.Parent when the request parent was null made detach-to-top-level send the
            // old parent, and made cross-parent/zone moves hit the receiver's parent_change drop.
            string parentId = "";
            string zoneId = null;
            try
            {
                object prq = GameBridge.Prop(req, "ParentRoomItemPlacementId");
                object zrq = GameBridge.Prop(req, "RoomPlaceZoneId");
                if (prq != null) parentId = StrId(prq) ?? "";
                if (zrq != null) zoneId = StrId(zrq) ?? "";
            }
            catch { }
            if (string.IsNullOrEmpty(zoneId) && data != null) zoneId = StrId(GameBridge.Prop(data, "RoomPlaceZoneId"));
            parentId = parentId ?? "";
            zoneId = zoneId ?? "";

            // d280: data.PlacedPosition is still the PRE-drag value when the request is published (the game
            // command replaces the URD data asynchronously later). For same-parent moves the handler transform is
            // already at the final drag pose -> send its localPosition (+voff) so peers see the move immediately.
            // Cross-parent/zone moves keep the data values; MoveWatch corrects once the game command settles.
            try
            {
                string curPar = StrId(GameBridge.Prop(data, "ParentRoomItemPlacementId")) ?? "";
                string curZone = StrId(GameBridge.Prop(data, "RoomPlaceZoneId")) ?? "";
                bool sameParent = string.Equals(parentId ?? "", curPar, StringComparison.OrdinalIgnoreCase) &&
                                  (string.IsNullOrEmpty(zoneId) || string.Equals(zoneId, curZone, StringComparison.OrdinalIgnoreCase));
                if (sameParent)
                {
                    var hc = handler as UnityEngine.Component;
                    var tr = hc == null ? null : hc.transform;
                    if (tr != null)
                    {
                        float voff0 = 0f; try { float? vq = ReadNullableF(data, "VerticalOffset"); if (vq.HasValue) voff0 = vq.Value; } catch { }
                        var lp = tr.localPosition;
                        float ty = lp.y - voff0;
                        if (!BadNum(lp.x, ty, lp.z, 0f)) { x = lp.x; y = ty; z = lp.z; }
                    }
                }
            }
            catch { }

            bool datafix = false;
            if (data != null)
            {
                float dx, dy, dz;
                if (ReadDataPos(data, out dx, out dy, out dz) &&
                    (Math.Abs(dx - x) > 0.0005f || Math.Abs(dy - y) > 0.0005f || Math.Abs(dz - z) > 0.0005f))
                {
                    if (!WriteManaged(data, x, y, z, rotY)) WriteNative(data, x, y, z, rotY);
                    datafix = true;
                }
            }

            var now = DateTime.UtcNow;
            DateTime last;
            if (_lastSendAt.TryGetValue(id, out last) && (now - last).TotalMilliseconds < 200) return;
            if ((now - _lastSendAny).TotalMilliseconds < 100) return;
            _lastSendAt[id] = now;
            _lastSendAny = now;

            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            uint mid = ++_msgId;
            string msg = Proto + "|" + (++_seq) + "|" + ts + "|" + _token + "|" + id + "|" +
                parentId + "|" + zoneId + "|" +
                N(x) + "|" + N(y) + "|" + N(z) + "|" + N(rotY) + "|" + mid;
            if (msg.Length > 200)
            {
                if (DateTime.UtcNow >= _lDropAt)
                {
                    _lDropAt = DateTime.UtcNow.AddSeconds(1);
                    GameBridge.Log("p4_drop id=" + id + " reason=size bytes=" + msg.Length);
                }
                return;
            }
            _pendingAt[mid] = DateTime.UtcNow.AddMilliseconds(200);
            _pendingMsg[mid] = msg;
            _pendingTries[mid] = 0;
            if (SnapP2P.SendRt(msg))
            {
                if (DateTime.UtcNow >= _lSendAt)
                {
                    _lSendAt = DateTime.UtcNow.AddSeconds(1);
                    GameBridge.Log("p4_send op=move id=" + id + " pos=" + N(x) + "," + N(y) + "," + N(z) +
                        " rot=" + N(rotY) + " seq=" + _seq +
                        " parent=" + parentId + " zone=" + zoneId + " datafix=" + (datafix ? 1 : 0));
                }
            }
        }

        private static bool SceneDensityLog()
        {
            int hd = 0;
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht));
                    hd = arr == null ? 0 : arr.Length;
                }
            }
            catch { }
            int exp = -1;
            try
            {
                object hu = HostUrd;
                object l = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                exp = CountList(l);
            }
            catch { }
            bool sparse = exp > 20 && hd < exp / 2;
            GameBridge.Log("scene_density handlers=" + hd + " expect=" + exp + " sparse=" + (sparse ? 1 : 0));
            return sparse;
        }

        private static bool HasCollider(object h)
        {
            try
            {
                var c = h as UnityEngine.Component;
                var go = c == null ? null : c.gameObject;
                if (go == null) return false;
                Type ct = GameBridge.T("Collider");
                if (ct == null) return false;
                return go.GetComponent(Il2CppInterop.Runtime.Il2CppType.From(ct)) != null;
            }
            catch { return false; }
        }

        private static bool PlacedDictHas(string id)
        {
            try
            {
                string dsrc; int n;
                object dict = GetDictFromFactory(out dsrc, out n);
                if (dict == null) dict = GameBridge.GetPlacedDict(out n);
                if (dict == null) return false;
                object key = MakePlacementId(id);
                if (key == null) return false;
                foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "ContainsKey" || m.GetParameters().Length != 1) continue;
                    object r = m.Invoke(dict, new[] { key });
                    if (r is bool b) return b;
                }
                object keys = GameBridge.Prop(dict, "Keys");
                if (keys is System.Collections.IEnumerable ke)
                {
                    foreach (object k in ke)
                    {
                        string kid = StrId(GameBridge.Prop(k, "Id"));
                        if (string.Equals(kid, id, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static int CountDict(object d)
        {
            if (d == null) return -1;
            try
            {
                var m = d.GetType().GetMethod("get_Count", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null) return Convert.ToInt32(m.Invoke(d, null));
            }
            catch { }
            try { return Convert.ToInt32(GameBridge.Prop(d, "Count")); } catch { }
            return -1;
        }

        private static object ReaderReadDict(object reader, out object wrapper)
        {
            wrapper = null;
            if (reader == null) return null;
            try
            {
                var rm = reader.GetType().GetMethod("Read", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (rm != null) wrapper = rm.Invoke(reader, null);
            }
            catch { }
            if (wrapper == null) { try { wrapper = GameBridge.Prop(reader, "Value"); } catch { } }
            if (wrapper == null) return null;
            try { object d0 = GameBridge.Prop(wrapper, "PlacedRoomObjects"); if (d0 != null) return d0; } catch { }
            try { object d1 = GameBridge.Prop(wrapper, "CurrentPlacedRoomObjects"); if (d1 != null) return d1; } catch { }
            return null;
        }

        private static object ResolveClosedReader(string argTypeName, out string via)
        {
            via = "none";
            try
            {
                Type open = GameBridge.T("IVariableReader`1");
                Type at = GameBridge.T(argTypeName);
                if (open == null || at == null) { via = "type_missing"; return null; }
                Type closed = open.MakeGenericType(at);
                object r = GameBridge.Resolve(closed);
                if (r != null) { via = "resolve"; return r; }
                object cont = FindDiContainer();
                if (cont != null)
                {
                    r = DiResolve(cont, closed);
                    if (r != null) { via = "container"; return r; }
                }
            }
            catch { }
            return null;
        }

        private static object GetDictFromFactory(out string src, out int n)
        {
            src = "none"; n = -1;
            object f = _factory;
            if (f != null)
            {
                object reader = null;
                try { reader = ReadObjProp(f, "_currentPlacedRoomObjectsReader", "_currentPlacedRoomObjectsReader"); } catch { }
                if (reader == null) { try { reader = ReadPtrField(f, 0x18, "IVariableReader`1"); } catch { } }
                object wrapper;
                object dict = ReaderReadDict(reader, out wrapper);
                if (dict != null) { src = "factory"; n = CountDict(dict); return dict; }
            }
            try
            {
                object inst = FindFirstOf("RoomEditSceneInstaller");
                if (inst != null)
                {
                    string rv;
                    object reader = ResolveClosedReader("CurrentPlacedRoomObjects", out rv);
                    object wrapper;
                    object dict = ReaderReadDict(reader, out wrapper);
                    if (dict != null) { src = "installer"; n = CountDict(dict); GameBridge.Log("dict_rdr via=" + rv); return dict; }
                    try { GameBridge.Log("dict_rdr installer ok=0 reader=" + (reader != null ? 1 : 0) +
                        " wrapper=" + (wrapper != null ? 1 : 0) + " via=" + rv); } catch { }
                }
            }
            catch { }
            return null;
        }

        private static bool ColliderProbe(object h)
        {
            int cn = 0, self = 0, layer = 0;
            bool active = false;
            try
            {
                var c = h as UnityEngine.Component;
                var go = c == null ? null : c.gameObject;
                if (go != null)
                {
                    active = go.activeInHierarchy;
                    layer = go.layer;
                    Type ct = GameBridge.T("Collider");
                    if (ct != null)
                    {
                        var sc = go.GetComponent(Il2CppInterop.Runtime.Il2CppType.From(ct));
                        self = sc != null ? 1 : 0;
                        var arr = go.GetComponentsInChildren(Il2CppInterop.Runtime.Il2CppType.From(ct), true);
                        cn = arr == null ? 0 : arr.Length;
                    }
                }
            }
            catch { }
            GameBridge.Log("collider_probe self=" + self + " child=" + cn + " layer=" + layer + " active=" + (active ? 1 : 0));
            return cn > 0;
        }

        private static bool DictHas(string id)
        {
            try
            {
                string src; int n0;
                object dict = _placedDict;
                src = "captured";
                if (dict == null) dict = GetDictFromFactory(out src, out n0);
                if (dict == null) dict = GameBridge.GetPlacedDict(out n0);
                if (dict == null) return false;
                object key = MakePlacementId(id);
                foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "ContainsKey" || m.GetParameters().Length != 1) continue;
                    object r = m.Invoke(dict, new[] { key });
                    return r is bool b && b;
                }
            }
            catch { }
            return false;
        }

        private static bool DoDictAdd(string id)
        {
            try
            {
                string src;
                int n0;
                object dict = _placedDict;
                src = "captured";
                if (dict != null) n0 = CountList(dict);
                else dict = GetDictFromFactory(out src, out n0);
                if (dict == null)
                {
                    dict = GameBridge.GetPlacedDict(out n0);
                    src = "room";
                }
                GameBridge.Log("dict_src=" + src + " n_before=" + n0);
                object handler = FindHandlerById(id);
                if (dict == null || handler == null)
                {
                    if (DateTime.UtcNow >= _dictLogAt) { _dictLogAt = DateTime.UtcNow.AddSeconds(1); GameBridge.Log("dict_add ok=0 err=" + (dict == null ? "dict_null" : "no_handler")); }
                    return false;
                }
                object key = MakePlacementId(id);
                bool ok = false;
                foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Add" || m.GetParameters().Length != 2) continue;
                    try { m.Invoke(dict, new[] { key, handler }); ok = true; } catch { }
                    break;
                }
                if (!ok && key != null)
                {
                    try
                    {
                        var ip = dict.GetType().GetProperty("Item", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (ip != null && ip.CanWrite) { ip.SetValue(dict, handler, new object[] { key }); ok = true; }
                    }
                    catch { }
                }
                int n1 = CountDict(dict);
                bool contains = false;
                try
                {
                    foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != "ContainsKey" || m.GetParameters().Length != 1) continue;
                        object r = m.Invoke(dict, new[] { key });
                        if (r is bool b) contains = b;
                        break;
                    }
                }
                catch { }
                if (ok && contains) GameBridge.Log("dict_add ok=1 id=" + id + " src=" + src + " n_before=" + n0 + " n_after=" + n1 + " contains=1");
                else GameBridge.Log("dict_add ok=0 id=" + id + " src=" + src + " err=" + (ok ? "contains0" : "add_fail"));
                return ok && contains;
            }
            catch (Exception e) { GameBridge.Log("dict_add ok=0 err=" + e.GetType().Name); return false; }
        }

        private static bool EnsureHandlerInit(object h, string id)
        {
            try
            {
                if (h == null) return false;
                object data = ReadObjProp(h, "UserRoomItemPlacementData", "_userRoomItemPlacementData");
                if (data != null) return true;
                object urdData = null;
                try
                {
                    object hu = HostUrd;
                    object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                    int n = CountList(list);
                    RefreshHandlers();
                    var hmap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    for (int hi = 0; hi < _handlers.Count; hi++)
                    {
                        object hd = null, hh = _handlers[hi];
                        try { PropertyInfo hp = MvDataProp(hh); if (hp != null && hp.CanRead) hd = hp.GetValue(hh); } catch { }
                        string hid = IdOr(hd);
                        if (!string.IsNullOrEmpty(hid) && !hmap.ContainsKey(hid)) hmap[hid] = hh;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        object it = ListItem(list, i);
                        string iid = IdOr(it);
                        if (string.Equals(iid, id, StringComparison.OrdinalIgnoreCase)) { urdData = it; break; }
                    }
                }
                catch { }
                if (urdData == null) { GameBridge.Log("handler_init ok=0 err=no_data"); return false; }
                object zone = null;
                try
                {
                    Type ht = GameBridge.T("RoomItemObjectHandler");
                    var arr = ht == null ? null : Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        UnityEngine.Object o = null;
                        try { o = arr[i]; } catch { continue; }
                        if (o == null) continue;
                        if (!ReadBoolProp(o, "IsInitialized", "<IsInitialized>k__BackingField")) continue;
                        object z = ReadObjProp(o, "ParentPlaceZoneObjectInfo", "_parentPlaceZoneObjectInfo");
                        if (z != null) { zone = z; break; }
                    }
                }
                catch { }
                // Scheme A: let the game's IRoomItemObjectInitializer create UserRoomItem + view asynchronously.
                try
                {
                    Type it = GameBridge.T("IRoomItemObjectInitializer");
                    object ini = it == null ? null : GameBridge.Resolve(it);
                    if (ini == null)
                    {
                        object inst = FindFirstOf("RoomEditSceneInstaller");
                        if (inst != null)
                        {
                            ini = ReadObjProp(inst, "_roomItemObjectInitializer", "_roomItemObjectInitializer");
                            if (ini == null) ini = ReadPtrField(inst, 0xB0, "IRoomItemObjectInitializer");
                        }
                    }
                    if (ini == null) { object cont = FindDiContainer(); if (cont != null && it != null) ini = DiResolve(cont, it); }
                    if (ini != null)
                    {
                        foreach (MethodInfo mi in ini.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (mi.Name != "InitRoomItemObjectAsync") continue;
                            var ips = mi.GetParameters();
                            if (ips.Length < 3) continue;
                            object[] ia = new object[ips.Length];
                            ia[0] = h;
                            ia[1] = urdData;
                            {
                                Type pt2 = ips[2].ParameterType;
                                if (pt2 == typeof(Il2CppSystem.Threading.CancellationToken)) ia[2] = Il2CppSystem.Threading.CancellationToken.None;
                                else if (pt2.IsValueType) { try { ia[2] = Activator.CreateInstance(pt2); } catch { ia[2] = null; } }
                                else if (pt2.Namespace != null && pt2.Namespace.StartsWith("Il2Cpp") && pt2.BaseType != null && pt2.BaseType.Name == "ValueType") { try { ia[2] = Activator.CreateInstance(pt2); } catch { ia[2] = null; } }
                                else ia[2] = null;
                            }
                            for (int k = 3; k < ips.Length; k++)
                                ia[k] = ips[k].ParameterType == typeof(bool) ? (object)(k != 3) : (ips[k].ParameterType.IsValueType ? Activator.CreateInstance(ips[k].ParameterType) : null);
                            try
                            {
                                mi.Invoke(ini, ia);
                                GameBridge.Log("handler_init via=initializer n=" + ips.Length + " fired=1");
                                return false;
                            }
                            catch (Exception e)
                            {
                                Exception ie = e;
                                if (e is TargetInvocationException && e.InnerException != null) ie = e.InnerException;
                                GameBridge.Log("handler_init via=initializer err=" + ie.GetType().Name + " n=" + ips.Length);
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Exception ie = (e is TargetInvocationException && e.InnerException != null) ? e.InnerException : e;
                    GameBridge.Log("handler_init via=initializer err=" + ie.GetType().Name);
                }
                object donorItem = null;
                try
                {
                    string wantIt = StrId(GameBridge.Prop(urdData, "RoomItemId"));
                    IntPtr selfPtr = IntPtr.Zero; try { selfPtr = PtrOf(h); } catch { }
                    RefreshHandlers();
                    for (int hi = 0; hi < _handlers.Count && donorItem == null; hi++)
                    {
                        object hh = _handlers[hi];
                        if (hh == null) continue;
                        try { if (selfPtr != IntPtr.Zero && PtrOf(hh) == selfPtr) continue; } catch { }
                        object hd = null; try { hd = GameBridge.Prop(hh, "UserRoomItemPlacementData"); } catch { }
                        if (hd == null) continue;
                        if (!string.Equals(StrId(GameBridge.Prop(hd, "RoomItemId")), wantIt, StringComparison.Ordinal)) continue;
                        try { donorItem = ReadObjProp(hh, "UserRoomItem", "_userRoomItem"); } catch { }
                        if (donorItem == null) { try { donorItem = ReadPtrField(hh, 0xD0, "UserRoomItem"); } catch { } }
                    }
                }
                catch { }
                GameBridge.Log("handler_init_arg item=" + (donorItem != null ? 1 : 0));
                foreach (MethodInfo m in h.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Init") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 2)
                    {
                        try
                        {
                            m.Invoke(h, new[] { urdData, zone });
                            GameBridge.Log("handler_init ok=1 via=official n=2");
                            try { GameBridge.Log("handler_init_verify data=" + (ReadObjProp(h, "UserRoomItemPlacementData", "_userRoomItemPlacementData") != null ? 1 : 0) + " init=" + (ReadBoolProp(h, "IsInitialized", "<IsInitialized>k__BackingField") ? 1 : 0)); } catch { }
                            return true;
                        }
                        catch (Exception e) { GameBridge.Log("handler_init ok=0 err=" + e.GetType().Name + " n=2"); continue; }
                    }
                    if (ps.Length >= 3)
                    {
                        var args = new object[ps.Length];
                        string sig = "";
                        for (int pi = 0; pi < ps.Length; pi++)
                        {
                            Type pt = ps[pi].ParameterType;
                            string tn = pt.Name ?? "";
                            string pn = (ps[pi].Name ?? "").ToLowerInvariant();
                            if (pi < 4) sig += (pi > 0 ? "," : "") + tn + ":" + pn;
                            if (tn.IndexOf("UserRoomData", StringComparison.Ordinal) >= 0) args[pi] = HostUrd;
                            else if (tn.IndexOf("UserRoomItemPlacementData", StringComparison.Ordinal) >= 0 || pn.Contains("placement")) args[pi] = urdData;
                            else if (tn == "UserRoomItem" || (pn.Contains("userroomitem") && !tn.Contains("Placement"))) args[pi] = donorItem;
                            else if (tn.IndexOf("Zone", StringComparison.Ordinal) >= 0 || pn.Contains("zone")) args[pi] = zone;
                            else if (pt == typeof(bool)) args[pi] = false;
                            else if (pt == typeof(Il2CppSystem.Threading.CancellationToken)) args[pi] = Il2CppSystem.Threading.CancellationToken.None;
                            else if (pt.IsValueType) { try { args[pi] = Activator.CreateInstance(pt); } catch { args[pi] = null; } }
                            else if (pt.Namespace != null && pt.Namespace.StartsWith("Il2Cpp") && pt.BaseType != null && pt.BaseType.Name == "ValueType") { try { args[pi] = Activator.CreateInstance(pt); } catch { args[pi] = null; } }
                            else args[pi] = null;
                        }
                        try
                        {
                            m.Invoke(h, args);
                            GameBridge.Log("handler_init ok=1 via=official n=" + ps.Length + " sig=" + sig);
                            try { GameBridge.Log("handler_init_verify data=" + (ReadObjProp(h, "UserRoomItemPlacementData", "_userRoomItemPlacementData") != null ? 1 : 0) + " init=" + (ReadBoolProp(h, "IsInitialized", "<IsInitialized>k__BackingField") ? 1 : 0)); } catch { }
                            return true;
                        }
                        catch (Exception e)
                        {
                            Exception ie = e;
                            if (e is TargetInvocationException && e.InnerException != null) ie = e.InnerException;
                            GameBridge.Log("handler_init ok=0 err=" + ie.GetType().Name + " n=" + ps.Length + " sig=" + sig);
                            continue;
                        }
                    }
                }
                GameBridge.Log("handler_init ok=0 err=no_init");
            }
            catch (Exception e) { GameBridge.Log("handler_init ok=0 err=" + e.GetType().Name); }
            return false;
        }

        private static void AddInteractiveLog(string stage, string id)
        {
            bool inDict = PlacedDictHas(id);
            object h = FindHandlerById(id);
            bool dataOk = false, initOk = false, colOk = false;
            if (h != null)
            {
                string dv, di;
                dataOk = GetHandlerData(h, out dv, out di) != null;
                initOk = ReadBoolProp(h, "IsInitialized", "<IsInitialized>k__BackingField");
                colOk = ColliderProbe(h);
            }
            GameBridge.Log("add_interactive stage=" + stage + " id=" + id + " in_dict=" + (inDict ? 1 : 0) +
                " data=" + (dataOk ? 1 : 0) + " init=" + (initOk ? 1 : 0) + " collider=" + (colOk ? 1 : 0));
        }

        private static Type _mvHType;
        private static PropertyInfo _mvHDataPi;
        private static Type _mvDType, _mvNType;
        private static PropertyInfo _mvVoffPi, _mvHasPi, _mvValPi;
        private static FieldInfo _mvVoffFi, _mvHasFi, _mvValFi;

        private static PropertyInfo MvDataProp(object h)
        {
            if (h == null) return null;
            try
            {
                Type t = h.GetType();
                if (t != _mvHType)
                {
                    _mvHType = t;
                    _mvHDataPi = t.GetProperty("UserRoomItemPlacementData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                return _mvHDataPi;
            }
            catch { return null; }
        }

        private static float MvReadVoff(object data)
        {
            if (data == null) return 0f;
            try
            {
                Type t = data.GetType();
                if (t != _mvDType)
                {
                    _mvDType = t;
                    _mvVoffPi = t.GetProperty("VerticalOffset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _mvVoffFi = _mvVoffPi != null ? null : t.GetField("VerticalOffset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                object nv = null;
                if (_mvVoffPi != null && _mvVoffPi.CanRead) nv = _mvVoffPi.GetValue(data);
                else if (_mvVoffFi != null) nv = _mvVoffFi.GetValue(data);
                else return ReadNullableF(data, "VerticalOffset") ?? 0f;
                if (nv == null) return 0f;
                Type nt = nv.GetType();
                if (nt != _mvNType || (_mvHasPi == null && _mvHasFi == null && nt != typeof(float)))
                {
                    _mvNType = nt;
                    _mvHasPi = nt.GetProperty("HasValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _mvHasFi = _mvHasPi != null ? null : nt.GetField("HasValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _mvValPi = nt.GetProperty("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _mvValFi = _mvValPi != null ? null : nt.GetField("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                bool has = true;
                try
                {
                    if (_mvHasPi != null && _mvHasPi.CanRead) has = Convert.ToBoolean(_mvHasPi.GetValue(nv));
                    else if (_mvHasFi != null) has = Convert.ToBoolean(_mvHasFi.GetValue(nv));
                }
                catch { }
                if (!has) return 0f;
                if (nt == typeof(float)) { float fv = (float)nv; return (float.IsNaN(fv) || float.IsInfinity(fv)) ? 0f : fv; }
                object inner = null;
                try
                {
                    if (_mvValPi != null && _mvValPi.CanRead) inner = _mvValPi.GetValue(nv);
                    else if (_mvValFi != null) inner = _mvValFi.GetValue(nv);
                }
                catch { }
                if (inner == null || ReferenceEquals(inner, nv)) return ReadNullableF(data, "VerticalOffset") ?? 0f;
                float f = Convert.ToSingle(inner);
                if (float.IsNaN(f) || float.IsInfinity(f)) return 0f;
                return f;
            }
            catch { return 0f; }
        }

        private static void MoveWatch()
        {
            if (!SessionGate.Active) return;
            if (!GameBridge.IsEditSceneLoaded()) return;
            try
            {
                bool up = UnityEngine.Input.GetMouseButtonUp(0);
                if (DateTime.UtcNow >= _moveScanAt)
                {
                    _moveScanAt = DateTime.UtcNow.AddMilliseconds(300);
                    object hu = HostUrd;
                    object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                    int n = CountList(list);
                    RefreshHandlers();
                    var hmap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    for (int hi = 0; hi < _handlers.Count; hi++)
                    {
                        object hd = null, hh = _handlers[hi];
                        try { PropertyInfo hp = MvDataProp(hh); if (hp != null && hp.CanRead) hd = hp.GetValue(hh); } catch { }
                        string hid = IdOr(hd);
                        if (!string.IsNullOrEmpty(hid) && !hmap.ContainsKey(hid)) hmap[hid] = hh;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        string id = IdOr(ListItem(list, i));
                        if (string.IsNullOrEmpty(id)) continue;
                        object h;
                        if (!hmap.TryGetValue(id, out h)) h = null;
                        if (h == null) continue;
                        var comp = h as UnityEngine.Component;
                        var tr = comp == null ? null : comp.transform;
                        object mdata = null;
                        try { PropertyInfo hp2 = MvDataProp(h); if (hp2 != null && hp2.CanRead) mdata = hp2.GetValue(h); } catch { }
                        float voffY = MvReadVoff(mdata);
                        float px = float.NaN, py = 0, pz = 0, rot = 0;
                        bool havePos = false;
                        if (tr != null)
                        {
                            var p = tr.localPosition;
                            px = p.x; py = p.y - voffY; pz = p.z; rot = tr.localEulerAngles.y;
                            havePos = !BadNum(px, py, pz, rot);
                        }
                        if (!havePos && mdata != null)
                        {
                            try
                            {
                                if (ReadPos(mdata, out px, out py, out pz))
                                {
                                    try { rot = Convert.ToSingle(GameBridge.Prop(mdata, "PlacedRotation")); } catch { }
                                    havePos = !BadNum(px, py, pz, rot);
                                }
                            }
                            catch { }
                        }
                        if (!havePos)
                        {
                            DateTime bu;
                            if (_posBadUntil.TryGetValue(id, out bu) && DateTime.UtcNow < bu) continue;
                            _posBadUntil[id] = DateTime.UtcNow.AddSeconds(30);
                            GameBridge.Log("pos_bad_cached id=" + id);
                            if (DateTime.UtcNow >= _mvLogAt) { _mvLogAt = DateTime.UtcNow.AddSeconds(1); GameBridge.Log("watch_pos_err id=" + id); }
                            continue;
                        }
                        float[] prev;
                        if (!_moveCache.TryGetValue(id, out prev))
                        {
                            _moveCache[id] = new[] { px, py, pz, rot };
                            GameBridge.Log("watch_known id=" + id + " new=1 no_send");
                            continue;
                        }
                        bool changed = Math.Abs(px - prev[0]) > 0.005f || Math.Abs(py - prev[1]) > 0.005f ||
                                       Math.Abs(pz - prev[2]) > 0.005f || Math.Abs(rot - prev[3]) > 0.5f;
                        if (!changed) continue;
                        float[] la;
                        if (_lastApplied.TryGetValue(id, out la) &&
                            Math.Abs(px - la[0]) < 1e-3f && Math.Abs(py - la[1]) < 1e-3f &&
                            Math.Abs(pz - la[2]) < 1e-3f && Math.Abs(rot - la[3]) < 0.5f)
                        {
                            _moveCache[id] = new[] { px, py, pz, rot };
                            if (DateTime.UtcNow >= _mvLogAt)
                            {
                                _mvLogAt = DateTime.UtcNow.AddSeconds(1);
                                GameBridge.Log("move_echo_skip id=" + id);
                            }
                            continue;
                        }
                        if (IsLocked(id))
                        {
                            _moveCache[id] = new[] { px, py, pz, rot };
                            continue;
                        }
                        DateTime last;
                        if (_moveLastAt.TryGetValue(id, out last) && (DateTime.UtcNow - last).TotalMilliseconds < 200)
                        {
                            _moveDirty[id] = DateTime.UtcNow;
                            _moveSkip++;
                            GameBridge.Log("move_throttle skip=" + _moveSkip);
                            continue;
                        }
                        if (DateTime.UtcNow >= _mvLogAt)
                        {
                            _mvLogAt = DateTime.UtcNow.AddSeconds(1);
                            GameBridge.Log("move_send src=local id=" + id + " x=" + N(px) + " y=" + N(py) + " z=" + N(pz) + " rot=" + N(rot) + " voff=" + N(voffY));
                        }
                        _moveCache[id] = new[] { px, py, pz, rot };
                        _moveDirty.Remove(id);
                        _moveLastAt[id] = DateTime.UtcNow;
                        SendOne("move", id, "-", "-", "-", px, py, pz, rot);
                    }
                }
                if (_moveDirty.Count > 0)
                {
                    var dirtyIds = new List<string>(_moveDirty.Keys);
                    for (int di = 0; di < dirtyIds.Count; di++)
                    {
                        string did = dirtyIds[di];
                        DateTime dt0;
                        if (!_moveDirty.TryGetValue(did, out dt0)) continue;
                        if ((DateTime.UtcNow - dt0).TotalMilliseconds < 200) continue;
                        _moveDirty.Remove(did);
                        try
                        {
                            if (IsLocked(did)) continue;
                            object dh = FindHandlerById(did);
                            var dc = dh as UnityEngine.Component;
                            var dtr = dc == null ? null : dc.transform;
                            if (dtr == null) continue;
                            object ddata = null;
                            try { PropertyInfo hp3 = MvDataProp(dh); if (hp3 != null && hp3.CanRead) ddata = hp3.GetValue(dh); } catch { }
                            float dvoff = MvReadVoff(ddata);
                            var dp = dtr.localPosition;
                            float dy2 = dp.y - dvoff;
                            float drot = dtr.localEulerAngles.y;
                            if (BadNum(dp.x, dy2, dp.z, drot)) continue;
                            _moveLastAt[did] = DateTime.UtcNow;
                            _moveCache[did] = new[] { dp.x, dy2, dp.z, drot };
                            GameBridge.Log("move_late_send id=" + did + " x=" + N(dp.x) + " y=" + N(dy2) + " z=" + N(dp.z) + " rot=" + N(drot) + " voff=" + N(dvoff));
                            SendOne("move", did, "-", "-", "-", dp.x, dy2, dp.z, drot);
                        }
                        catch { }
                    }
                }
                // custom poll 1s
                if (DateTime.UtcNow >= _rt2cAt)
                {
                    _rt2cAt = DateTime.UtcNow.AddMilliseconds(1000);
                    var swC = System.Diagnostics.Stopwatch.StartNew();
                    PollCustom();
                    swC.Stop();
                    NoteSec("custom", swC.Elapsed.TotalMilliseconds);
                }
            }
            catch { }
        }

        private static object MemoryPackCall(string typeName, object obj, bool serialize, byte[] bytes)
        {
            try
            {
                Type ser = GameBridge.T("MemoryPackSerializer");
                Type tt = GameBridge.T(typeName);
                if (ser == null || tt == null) return null;
                string want = serialize ? "Serialize" : "Deserialize";
                foreach (MethodInfo m in ser.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != want || !m.IsGenericMethodDefinition) continue;
                    if (m.GetParameters().Length != 1) continue;
                    try
                    {
                        MethodInfo gm = m.MakeGenericMethod(tt);
                        object arg = serialize ? obj : (object)bytes;
                        return gm.Invoke(null, new[] { arg });
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        public static string CurrentSelId()
        {
            try { object sel = GetSelectedHandler(); return sel == null ? null : SelectedId(sel); } catch { return null; }
        }

        private static object GetCurrentUrd()
        {
            object fallback = null;
            try
            {
                // d280: RoomSceneVariables.CurrentUserRoomData property returns UserRoomDataV2 (the real URD).
                // The old IVariableReader<CurrentUserRoomData>.Read() path returns the CurrentUserRoomData
                // wrapper (no UserRoomItemPlacementDataList / UserCustomRoomItemDataList), so it was unusable.
                // Also: GameBridge's captured vars are only valid while a room scene is loaded; outside it they can
                // point at the previous room's URD, so refuse to use them in home/select scenes.
                string act = "?"; bool editL = false;
                try { act = GameBridge.ActiveSceneName() ?? "?"; } catch { }
                try { editL = GameBridge.IsEditSceneLoaded(); } catch { }
                if (!editL && act != "S_RoomScene") return null;
                object cur = null;
                try { cur = GameBridge.GetCurrentUserRoomData(null, out _, out _); } catch { }
                object urd = UnwrapUrd(cur);
                if (urd != null)
                {
                    try { if (GameBridge.Prop(urd, "UserRoomItemPlacementDataList") != null || GameBridge.Prop(urd, "UserCustomRoomItemDataList") != null) return urd; } catch { }
                    fallback = urd;
                }
                Type rt = GameBridge.T("CurrentUserRoomData");
                Type open = GameBridge.T("IVariableReader`1");
                if (rt == null || open == null) return fallback;
                object reader = GameBridge.Resolve(open.MakeGenericType(rt));
                if (reader == null) return fallback;
                var m = reader.GetType().GetMethod("Read", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                object v = m != null ? m.Invoke(reader, null) : GameBridge.Prop(reader, "Value");
                object u2 = UnwrapUrd(v);
                return u2 ?? fallback;
            }
            catch { return fallback; }
        }

        private static int CountCustomIn(object urd, string id)
        {
            try
            {
                if (urd == null) return -1;
                object cl = GameBridge.Prop(urd, "UserCustomRoomItemDataList");
                int cn = CountList(cl);
                int hit = 0;
                for (int i = 0; i < cn; i++)
                {
                    if (string.Equals(IdOr2(ListItem(cl, i)), id, StringComparison.OrdinalIgnoreCase)) hit++;
                }
                return hit;
            }
            catch { return -1; }
        }

        private static int CountCustomAll(object urd)
        {
            try { return urd == null ? -1 : CountList(GameBridge.Prop(urd, "UserCustomRoomItemDataList")); }
            catch { return -1; }
        }

        private static DateTime _customSrcLogAt = DateTime.MinValue;
        private static object FindCustomById(string id)
        {
            object cur = GetCurrentUrd();
            object found = FindCustomIn(cur, id);
            if (found != null)
            {
                if (DateTime.UtcNow >= _customSrcLogAt) { _customSrcLogAt = DateTime.UtcNow.AddSeconds(5); GameBridge.Log("custom_src_used=cur id=" + id); }
                return found;
            }
            found = FindCustomIn(HostUrd, id);
            if (found != null)
            {
                if (DateTime.UtcNow >= _customSrcLogAt) { _customSrcLogAt = DateTime.UtcNow.AddSeconds(5); GameBridge.Log("custom_src_used=urd id=" + id); }
                return found;
            }
            return null;
        }

        private static bool PickAnyCustom(out string id, out object cust, out string src, out int nmat)
        {
            id = null; cust = null; src = "none"; nmat = 0;
            object cur = GetCurrentUrd();
            object c = FirstCustomIn(cur);
            if (c != null) { cust = c; src = "cur"; }
            else { c = FirstCustomIn(HostUrd); if (c != null) { cust = c; src = "urd"; } }
            if (cust == null) return false;
            id = IdOr2(cust);
            int mn = 0; try { mn = CountList(GameBridge.Prop(cust, "CustomMaterialData")); } catch { }
            nmat = mn;
            return !string.IsNullOrEmpty(id);
        }

        private static object FirstCustomIn(object urd)
        {
            try
            {
                object cl = urd == null ? null : GameBridge.Prop(urd, "UserCustomRoomItemDataList");
                int cn = CountList(cl);
                for (int i = 0; i < cn; i++) { object it = ListItem(cl, i); if (it != null) return it; }
            }
            catch { }
            return null;
        }

        private static object FindCustomIn(object urd, string id)
        {
            try
            {
                object cl = urd == null ? null : GameBridge.Prop(urd, "UserCustomRoomItemDataList");
                int cn = CountList(cl);
                for (int i = 0; i < cn; i++)
                {
                    object it = ListItem(cl, i);
                    if (string.Equals(IdOr2(it), id, StringComparison.OrdinalIgnoreCase)) return it;
                }
            }
            catch { }
            return null;
        }

        private static string HashShort(byte[] b)
        {
            if (b == null) return "-";
            try
            {
                int h = 17;
                for (int i = 0; i < b.Length; i++) h = h * 31 + b[i];
                return (h & 0xffffff).ToString("x6");
            }
            catch { return "-"; }
        }

        private static string Trunc(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "-";
            return s.Length > n ? s.Substring(0, n) : s;
        }

        private static string Esc(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            return v.Replace("|", "%7C").Replace(",", "%2C");
        }

        private static string BuildCustomPayload(string id, object cust, out int nmat, out int nstk)
        {
            nmat = 0; nstk = 0;
            var sb = new System.Text.StringBuilder();
            sb.Append("RT2C|").Append(id).Append("|tok=").Append(_token);
            object ml = null; try { ml = GameBridge.Prop(cust, "CustomMaterialData"); } catch { }
            int mn = CountList(ml); nmat = mn;
            sb.Append("|NM=").Append(mn);
            for (int i = 0; i < mn; i++)
            {
                object it = ListItem(ml, i);
                bool cz = false; try { cz = ReadBoolProp(it, "IsCustomized", "<IsCustomized>k__BackingField"); } catch { }
                int ci = 0; try { ci = Convert.ToInt32(GameBridge.Prop(it, "ColorIndex")); } catch { }
                float lt = 0; try { lt = Convert.ToSingle(GameBridge.Prop(it, "ColorLightness")); } catch { }
                float r = 0, g2 = 0, b = 0, a = 0;
                try { object col = GameBridge.Prop(it, "MaterialColor"); r = F(col, "r"); g2 = F(col, "g"); b = F(col, "b"); a = F(col, "a"); } catch { }
                string nm = ""; try { nm = (GameBridge.Prop(it, "Name") as string) ?? ""; } catch { }
                string tx = ""; try { tx = (GameBridge.Prop(it, "TextureName") as string) ?? ""; } catch { }
                sb.Append("|M").Append(i).Append(":").Append(cz ? 1 : 0).Append(",").Append(ci).Append(",")
                  .Append(lt.ToString("F3", CultureInfo.InvariantCulture)).Append(",").Append(r.ToString("F3", CultureInfo.InvariantCulture)).Append(",").Append(g2.ToString("F3", CultureInfo.InvariantCulture))
                  .Append(",").Append(b.ToString("F3", CultureInfo.InvariantCulture)).Append(",").Append(a.ToString("F3", CultureInfo.InvariantCulture)).Append(",")
                  .Append(Esc(nm)).Append(",").Append(Esc(tx));
            }
            object sl = null; try { sl = GameBridge.Prop(cust, "StickerItemData"); } catch { }
            int sn = CountList(sl); nstk = sn;
            sb.Append("|NS=").Append(sn);
            return sb.ToString();
        }

        private static bool CustAnyCustomized(object cust)
        {
            try
            {
                if (cust == null) return false;
                object ml = GameBridge.Prop(cust, "CustomMaterialData");
                int mn = CountList(ml);
                for (int i = 0; i < mn; i++)
                {
                    object it = ListItem(ml, i);
                    bool cz = false; try { cz = ReadBoolProp(it, "IsCustomized", "<IsCustomized>k__BackingField"); } catch { }
                    if (cz) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool SendCustomClearIfNeeded(string id)
        {
            try
            {
                if (string.IsNullOrEmpty(id)) return false;
                if (!_rt2cWasCust.Contains(id)) return false;
                string payload = "RT2C|" + id + "|tok=" + _token + "|NM=0|NS=0";
                string hash = HashShort(System.Text.Encoding.UTF8.GetBytes(payload));
                int ver = payload.Length ^ (hash.GetHashCode() & 0xffff);
                int old = 0;
                bool sameVer = _rt2cVer.TryGetValue(id, out old) && old == ver;
                if (sameVer)
                {
                    DateTime lastT;
                    if (_rt2cSentAt.TryGetValue(id, out lastT) && (DateTime.UtcNow - lastT).TotalSeconds < 2.0) return false;
                }
                bool sent = false;
                try { sent = SnapP2P.SendRt(payload); } catch { }
                if (sent)
                {
                    _rt2cVer[id] = ver;
                    _rt2cSentAt[id] = DateTime.UtcNow;
                    _rt2cClearedAt[id] = DateTime.UtcNow;
                    int cn = 0; _rt2cClearN.TryGetValue(id, out cn); cn++;
                    DateTime first;
                    if (!_rt2cClearAt.TryGetValue(id, out first)) { first = DateTime.UtcNow; _rt2cClearAt[id] = first; }
                    _rt2cClearN[id] = cn;
                    bool done = cn >= 3 || (DateTime.UtcNow - first).TotalSeconds > 8.0;
                    if (done)
                    {
                        _rt2cWasCust.Remove(id);
                        _rt2cClearN.Remove(id);
                        _rt2cClearAt.Remove(id);
                    }
                    GameBridge.Log("rt2c_clear_tx id=" + id + " bytes=" + payload.Length + " sent=1 try=" + cn + " done=" + (done ? 1 : 0) + (sameVer ? " resend=1" : ""));
                }
                return sent;
            }
            catch { return false; }
        }

        private static bool SendCustomCandidate(string id, object cust)
        {
            if (cust == null) return SendCustomClearIfNeeded(id);
            bool anyCustMat = CustAnyCustomized(cust);
            if (!anyCustMat)
            {
                if (SendCustomClearIfNeeded(id)) return true;
                int nmC = -1, nsC = -1;
                try { nmC = CountList(GameBridge.Prop(cust, "CustomMaterialData")); } catch { }
                try { nsC = CountList(GameBridge.Prop(cust, "StickerItemData")); } catch { }
                if (DateTime.UtcNow >= _rt2cEmptyLogAt)
                {
                    _rt2cEmptyLogAt = DateTime.UtcNow.AddSeconds(5);
                    GameBridge.Log("rt2c_skip=empty id=" + id + " nmat=" + nmC + " nstk=" + nsC);
                }
                return false;
            }
            int nmat, nstk;
            string payload = BuildCustomPayload(id, cust, out nmat, out nstk);
            string hash = HashShort(System.Text.Encoding.UTF8.GetBytes(payload));
            int ver = payload.Length ^ (hash.GetHashCode() & 0xffff);
            int old = 0;
            bool sameVer = _rt2cVer.TryGetValue(id, out old) && old == ver;
            if (sameVer)
            {
                DateTime lastT;
                if (_rt2cSentAt.TryGetValue(id, out lastT) && (DateTime.UtcNow - lastT).TotalSeconds < 2.0) return false;
            }
            bool sent = false;
            try { sent = SnapP2P.SendRt(payload); } catch { }
            if (sent)
            {
                _rt2cVer[id] = ver; _rt2cSentAt[id] = DateTime.UtcNow;
                _rt2cWasCust.Add(id);
                _rt2cClearN.Remove(id); _rt2cClearAt.Remove(id);
                _rt2cClearedAt.Remove(id);
            }
            GameBridge.Log("custom_poll id=" + id + " has=1 bytes=" + payload.Length + " hash=" + hash + " skip=none sent=" + (sent ? 1 : 0));
            GameBridge.Log("rt2c_tx id=" + id + " bytes=" + payload.Length + " nmat=" + nmat + " nstk=" + nstk + " stk=" + nstk + " sent=" + (sent ? 1 : 0) + " resend=" + (sameVer ? 1 : 0));
            return sent;
        }

        private static void PollCustom()
        {
            if (!SessionGate.Active || !SnapP2P.HasPeer)
            {
                if (DateTime.UtcNow >= _sendSkipAt)
                {
                    _sendSkipAt = DateTime.UtcNow.AddSeconds(5);
                    GameBridge.Log("send_skip reason=idle haspeer=" + (SnapP2P.HasPeer ? 1 : 0) +
                        " session=" + SessionGate.Name);
                }
                return;
            }
            try
            {
                object sel = GetSelectedHandler();
                string id = sel == null ? null : SelectedId(sel);
                if (DateTime.UtcNow >= _customSrcAt)
                {
                    _customSrcAt = DateTime.UtcNow.AddSeconds(2);
                    int un = CountCustomIn(HostUrd, id);
                    object cu = GetCurrentUrd();
                    int cn2 = CountCustomIn(cu, id);
                    bool hp = false;
                    try { hp = sel != null && ReadObjProp(sel, "UserCustomRoomItemData", "_userCustomRoomItemData") != null; } catch { }
                    GameBridge.Log("custom_src urd=" + un + " urd_hit=" + (un > 0 ? 1 : 0) + " cur=" + cn2 +
                        " cur_hit=" + (cn2 > 0 ? 1 : 0) + " handler_ptr=" + (hp ? 1 : 0));
                }
                bool sceneNow = false;
                try { sceneNow = FindFirstOf("UserCustomRoomItemSceneSequence") != null; } catch { }
                if (_customSceneSeen && !sceneNow)
                {
                    _customSceneSeen = false;
                    GameBridge.Log("custom_scene closed=1 urd_custom=" + CountCustomAll(HostUrd) + " cur_custom=" + CountCustomAll(GetCurrentUrd()));
                    ForceCustom();
                }
                if (sceneNow) _customSceneSeen = true;
                object curU = GetCurrentUrd();
                object hostU = HostUrd;
                // d280: placement ids on this peer. PollCustom scans UserCustomRoomItemDataList; orphan custom
                // entries (placement already gone) used to be re-sent as RT2C and re-created on the peer.
                var placedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool placedOk = false;
                try
                {
                    object[] pUrds = new object[] { curU, hostU };
                    for (int ui = 0; ui < pUrds.Length; ui++)
                    {
                        object pu = pUrds[ui];
                        if (pu == null) continue;
                        if (ui > 0 && SamePtr(pUrds[0], pu)) continue;
                        object plL = GameBridge.Prop(pu, "UserRoomItemPlacementDataList");
                        if (plL == null) continue;
                        int pn = CountList(plL);
                        if (pn < 0) continue;
                        placedOk = true;
                        for (int pi = 0; pi < pn; pi++)
                        {
                            string pid = IdOr(ListItem(plL, pi));
                            if (!string.IsNullOrEmpty(pid)) placedIds.Add(pid);
                        }
                    }
                }
                catch { }
                var allCustom = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    object[] urdsMap = new object[] { curU, hostU };
                    for (int ui = 0; ui < urdsMap.Length; ui++)
                    {
                        if (ui > 0 && SamePtr(urdsMap[0], urdsMap[ui])) continue;
                        object clM = urdsMap[ui] == null ? null : GameBridge.Prop(urdsMap[ui], "UserCustomRoomItemDataList");
                        int cnM = CountList(clM);
                        for (int iM = 0; iM < cnM; iM++)
                        {
                            object itM = ListItem(clM, iM);
                            string cidM = IdOr2(itM);
                            if (!string.IsNullOrEmpty(cidM) && !allCustom.ContainsKey(cidM)) allCustom[cidM] = itM;
                        }
                    }
                }
                catch { }
                var cand = new List<KeyValuePair<string, object>>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(id))
                {
                    object c0 = null;
                    allCustom.TryGetValue(id, out c0);
                    if (c0 != null && (!placedOk || placedIds.Contains(id)) && seen.Add(id) && (CustAnyCustomized(c0) || _rt2cWasCust.Contains(id)))
                        cand.Add(new KeyValuePair<string, object>(id, c0));
                }
                try
                {
                    object[] urds = new object[] { curU, hostU };
                    for (int ui = 0; ui < urds.Length; ui++)
                    {
                        if (ui > 0 && SamePtr(urds[0], urds[ui])) continue;
                        object cl = urds[ui] == null ? null : GameBridge.Prop(urds[ui], "UserCustomRoomItemDataList");
                        int cn = CountList(cl);
                        if (cn <= 0) continue;
                        int startI = _customPollOffset % cn;
                        for (int k = 0; k < cn && cand.Count < 16; k++)
                        {
                            int i = (startI + k) % cn;
                            object it = ListItem(cl, i);
                            string cid = IdOr2(it);
                            if (string.IsNullOrEmpty(cid)) continue;
                            if (placedOk && !placedIds.Contains(cid)) continue;
                            if (!seen.Add(cid)) continue;
                            if (CustAnyCustomized(it) || _rt2cWasCust.Contains(cid))
                                cand.Add(new KeyValuePair<string, object>(cid, it));
                        }
                    }
                    _customPollOffset = (_customPollOffset + 1) % 997;
                }
                catch { }
                if (_rt2cWasCust.Count > 0)
                {
                    var was = new List<string>(_rt2cWasCust);
                    int clrN = 0;
                    for (int wi = 0; wi < was.Count && clrN < 16; wi++)
                    {
                        string wid = was[wi];
                        if (seen.Contains(wid)) continue;
                        if (placedOk && !placedIds.Contains(wid))
                        {
                            _rt2cWasCust.Remove(wid); _rt2cClearN.Remove(wid); _rt2cClearAt.Remove(wid);
                            continue;
                        }
                        object curW = null;
                        allCustom.TryGetValue(wid, out curW);
                        if (curW != null && CustAnyCustomized(curW)) continue;
                        if (SendCustomClearIfNeeded(wid)) clrN++;
                    }
                }
                if (cand.Count == 0)
                {
                    if (DateTime.UtcNow >= _customNoneAt)
                    {
                        _customNoneAt = DateTime.UtcNow.AddSeconds(1);
                        int nn = -1; try { nn = CountList(GameBridge.Prop(HostUrd, "UserCustomRoomItemDataList")); } catch { }
                        GameBridge.Log("custom_none n=" + nn);
                    }
                    GameBridge.Log("custom_poll id=" + (string.IsNullOrEmpty(id) ? "-" : id) + " has=0 bytes=- hash=- skip=none");
                    return;
                }
                for (int ci = 0; ci < cand.Count; ci++) SendCustomCandidate(cand[ci].Key, cand[ci].Value);
            }
            catch { GameBridge.Log("custom_poll id=- has=0 bytes=- hash=- skip=err"); }
        }

        public static void ForceCustom()
        {
            string id = null; int bytes = 0, nmat = 0, nstk = 0; bool ok = false;
            try
            {
                object sel = GetSelectedHandler();
                id = sel == null ? null : SelectedId(sel);
                if (string.IsNullOrEmpty(id)) id = FirstId();
                object cust = string.IsNullOrEmpty(id) ? null : FindCustomById(id);
                if (cust == null)
                {
                    string pid; object pc; string psrc; int pn;
                    if (PickAnyCustom(out pid, out pc, out psrc, out pn))
                    {
                        id = pid; cust = pc;
                        GameBridge.Log("custom_pick id=" + pid + " src=" + psrc + " nmat=" + pn);
                    }
                }
                if (cust != null && !CustAnyCustomized(cust))
                {
                    ok = SendCustomClearIfNeeded(id);
                    GameBridge.Log("rt2c_force_clear id=" + (id ?? "-") + " sent=" + (ok ? 1 : 0));
                }
                else if (cust != null)
                {
                    string payload = BuildCustomPayload(id, cust, out nmat, out nstk);
                    {
                        bytes = payload.Length;
                        try { ok = SnapP2P.SendRt(payload); } catch { ok = false; }
                        if (ok)
                        {
                            try
                            {
                                _rt2cVer[id] = payload.Length ^ (HashShort(System.Text.Encoding.UTF8.GetBytes(payload)).GetHashCode() & 0xffff);
                                _rt2cSentAt[id] = DateTime.UtcNow;
                            }
                            catch { }
                        }
                        if (ok) { try { _rt2cWasCust.Add(id); _rt2cClearN.Remove(id); _rt2cClearAt.Remove(id); } catch { } }
                        GameBridge.Log("rt2c_tx id=" + id + " bytes=" + bytes + " nmat=" + nmat + " nstk=" + nstk + " stk=" + nstk + " sent=" + (ok ? 1 : 0));
                    }
                }
                else if (!string.IsNullOrEmpty(id))
                {
                    ok = SendCustomClearIfNeeded(id);
                    GameBridge.Log("rt2c_force_clear id=" + id + " sent=" + (ok ? 1 : 0));
                }
            }
            catch { }
            GameBridge.Log("rt2c_force id=" + (id ?? "-") + " bytes=" + bytes + " nmat=" + nmat + " nstk=" + nstk + " ok=" + (ok ? 1 : 0));
        }

        private static string SimPickId(out string src)
        {
            src = "none";
            string id = CurrentSelId();
            if (!string.IsNullOrEmpty(id)) { src = "sel"; GameBridge.Log("sim_id src=sel id=" + id); return id; }
            int total, wd; string scenes;
            var all = ScanHandlersAll(out total, out wd, out scenes);
            string firstId = "-"; object pickD = null;
            for (int i = 0; i < all.Count; i++)
            {
                object o = all[i];
                object d = ReadObjProp(o, "UserRoomItemPlacementData", "_userRoomItemPlacementData");
                if (d == null) { try { string off; d = ReadDataByOffset(o, out off); } catch { } }
                string did = IdOr(d);
                if (!string.IsNullOrEmpty(did))
                {
                    if (firstId == "-") firstId = did;
                    if (pickD == null) pickD = d;
                }
            }
            GameBridge.Log("handler_scan total=" + total + " withData=" + wd + " firstId=" + firstId + " scenes=" + scenes);
            if (pickD != null) { src = "handler"; GameBridge.Log("sim_id src=handler id=" + firstId); return firstId; }
            try
            {
                object hu = HostUrd;
                object l = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                int n = CountList(l);
                if (n > 0)
                {
                    string uid = IdOr(ListItem(l, 0));
                    if (!string.IsNullOrEmpty(uid)) { src = "urd"; GameBridge.Log("sim_id src=urd id=" + uid); return uid; }
                }
            }
            catch { }
            GameBridge.Log("sim_id src=none id=-");
            return null;
        }

        public static void SimRxCustom()
        {
            string id = null; object cust = null;
            try
            {
                int cn = -1;
                try
                {
                    object cl = GameBridge.Prop(HostUrd, "UserCustomRoomItemDataList");
                    cn = CountList(cl);
                    object it = ListItem(cl, 0);
                    if (it != null) { id = IdOr2(it); cust = it; }
                }
                catch { }
                GameBridge.Log("sim_custom_pre n=" + cn + " id=" + (id ?? "-"));
                if (string.IsNullOrEmpty(id))
                {
                    string sid = CurrentSelId();
                    if (!string.IsNullOrEmpty(sid)) { object sc = FindCustomById(sid); if (sc != null) { id = sid; cust = sc; } }
                }
                if (string.IsNullOrEmpty(id))
                {
                    object hh = FirstSceneHandlerWithData();
                    if (hh != null) { object dd = ReadObjProp(hh, "UserRoomItemPlacementData", "_userRoomItemPlacementData"); id = IdOr(dd); }
                }
                if (string.IsNullOrEmpty(id))
                {
                    object hu = HostUrd; object l = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                    int n = CountList(l); if (n > 0) id = IdOr(ListItem(l, 0));
                }
            }
            catch { }
            GameBridge.Log("sim_rx_custom=1 id=" + (id ?? "-"));
            if (string.IsNullOrEmpty(id)) { GameBridge.Log("sim_rx_custom fail=no_id"); return; }
            try
            {
                string body; int nm = 0, ns = 0;
                if (cust != null)
                {
                    string payload = BuildCustomPayload(id, cust, out nm, out ns);
                    int p1 = payload.IndexOf('|');
                    int p2 = p1 >= 0 ? payload.IndexOf('|', p1 + 1) : -1;
                    body = p2 > p1 ? payload.Substring(p2 + 1) : "NM=0|NS=0";
                    GameBridge.Log("sim_body nmat=" + nm);
                }
                else
                {
                    body = "NM=0|NS=0";
                    GameBridge.Log("sim_body empty=1 reason=none");
                }
                OnRt2Custom(id, body);
                object uc = FindCustomById(id);
                int n = -1; int ci = 0; float lt = 0; bool has = false;
                try
                {
                    object ml = uc == null ? null : GameBridge.Prop(uc, "CustomMaterialData");
                    n = CountList(ml);
                    if (n < 0) n = 0;
                    if (n > 0)
                    {
                        has = true;
                        object it = ListItem(ml, 0);
                        ci = Convert.ToInt32(GameBridge.Prop(it, "ColorIndex"));
                        lt = Convert.ToSingle(GameBridge.Prop(it, "ColorLightness"));
                    }
                }
                catch { if (n < 0) n = 0; }
                GameBridge.Log("urd_custom id=" + id + " nmat=" + n + (has ? "" : " has=0") + " ci=" + ci + " lt=" + lt.ToString("F3"));
            }
            catch (Exception e) { GameBridge.Log("sim_rx_custom fail=" + e.GetType().Name); }
        }

        public static void SimRxMove()
        {
            try
            {
                int total, wd; string scenes;
                ScanHandlersAll(out total, out wd, out scenes);
                GameBridge.Log("sim_move_pre total=" + total + " withData=" + wd);
                string id = SimPickId(out _);
                if (string.IsNullOrEmpty(id)) { GameBridge.Log("sim_rx_move fail=no_id"); return; }
                object h = FindHandlerById(id);
                if (h == null) h = FirstSceneHandlerWithData();
                if (h == null) { GameBridge.Log("sim_rx_move fail=no_handler"); return; }
                object d = ReadObjProp(h, "UserRoomItemPlacementData", "_userRoomItemPlacementData");
                if (d == null) { try { string off; d = ReadDataByOffset(h, out off); } catch { } }
                string hid = IdOr(d);
                if (!string.IsNullOrEmpty(hid)) id = hid;
                GameBridge.Log("sim_rx_move=1 id=" + id + " handler=1");
                float x = 0, y = 0, z = 0, rot = 0; bool have = false;
                try
                {
                    var tr = (h as UnityEngine.Component)?.transform;
                    if (tr != null)
                    {
                        float vfs = 0f;
                        try { float? vqs = d == null ? null : ReadNullableF(d, "VerticalOffset"); if (vqs.HasValue) vfs = vqs.Value; } catch { }
                        var p = tr.localPosition; x = p.x; y = p.y - vfs; z = p.z;
                        rot = tr.localEulerAngles.y;
                        have = !BadNum(x, y, z, rot);
                        if (DateTime.UtcNow >= _moveSrcAt) { _moveSrcAt = DateTime.UtcNow.AddSeconds(1); GameBridge.Log("move_send src=local src=sim id=" + id); }
                    }
                }
                catch { }
                if (!have) { try { object pp = GameBridge.Prop(d, "PlacedPosition"); x = F(pp, "x"); y = F(pp, "y"); z = F(pp, "z"); } catch { } }
                float nx = x + 0.3f;
                string line = "RT2|1|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "|" + _token + "|move|1|" + id +
                    "|-|-|-|" + N(nx) + "|" + N(y) + "|" + N(z) + "|" + N(rot) + "|" + _token;
                OnRt2Received(line, "TEST");
            }
            catch { }
        }

        private static string IdOr2(object data) { return StrId(GameBridge.Prop(data, "RoomItemPlacementId")); }

        private static readonly Dictionary<string, DateTime> _rt2cVerifyAt = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> _rt2cVerify2 = new HashSet<string>();
        private static readonly Dictionary<string, DateTime> _rt2cSentAt = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> _rt2cWasCust = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> _rt2cClearN = new Dictionary<string, int>();
        private static readonly Dictionary<string, DateTime> _rt2cClearAt = new Dictionary<string, DateTime>();
        private static int _customPollOffset;
        private static DateTime _applierCustLogAt = DateTime.MinValue;
        private static DateTime _rt2cEmptyLogAt = DateTime.MinValue;
        private static readonly Dictionary<string, string> _rt2cApplied = new Dictionary<string, string>();
        private static readonly Dictionary<string, DateTime> _rt2cClearedAt = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> _rt2cRecheckAt = new Dictionary<string, DateTime>();

        private static string Unesc(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            return v.Replace("%7C", "|").Replace("%2C", ",").Replace("%7c", "|").Replace("%2c", ",");
        }

        private static object MakeColorObj(float r, float g, float b, float a, Type colorType)
        {
            try
            {
                if (colorType == null || colorType == typeof(UnityEngine.Color)) return new UnityEngine.Color(r, g, b, a);
                foreach (ConstructorInfo ci in colorType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length == 4 && ps[0].ParameterType == typeof(float))
                    { try { return ci.Invoke(new object[] { r, g, b, a }); } catch { } }
                }
            }
            catch { }
            return new UnityEngine.Color(r, g, b, a);
        }

        private static object MakeMaterialData(bool cz, int ci, float lt, float r, float g, float b, float a, string nm, string tx)
        {
            try
            {
                Type mt = GameBridge.T("SetMaterialRoomItemData");
                if (mt == null) return null;
                foreach (ConstructorInfo ct in mt.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ct.GetParameters();
                    if (ps.Length < 5) continue;
                    object[] args = new object[ps.Length];
                    bool ok = true;
                    int strIdx = 0;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        Type pt = ps[i].ParameterType;
                        string pn = (ps[i].Name ?? "").ToLowerInvariant();
                        string tn = pt.Name ?? "";
                        if (pt == typeof(bool) || tn == "Boolean") args[i] = cz;
                        else if (pt == typeof(int) || tn == "Int32") args[i] = ci;
                        else if (pt == typeof(float) || tn == "Single") args[i] = lt;
                        else if (tn.IndexOf("Color", StringComparison.Ordinal) >= 0) args[i] = MakeColorObj(r, g, b, a, pt);
                        else if (pt == typeof(string) || tn == "String")
                        {
                            if (pn.Contains("tex") || pn.Contains("address")) args[i] = tx;
                            else if (pn.Contains("name")) args[i] = nm;
                            else args[i] = strIdx == 0 ? nm : tx;
                            strIdx++;
                        }
                        else if (pt.IsValueType) { try { args[i] = Activator.CreateInstance(pt); } catch { args[i] = null; } }
                        else { ok = false; break; }
                    }
                    if (!ok) continue;
                    try
                    {
                        object mat = ct.Invoke(args);
                        if (mat != null)
                        {
                            try { GameBridge.SetProp(mat, "IsCustomized", cz); } catch { }
                            try { GameBridge.SetProp(mat, "ColorIndex", ci); } catch { }
                            try { GameBridge.SetProp(mat, "ColorLightness", lt); } catch { }
                            try { GameBridge.SetProp(mat, "Name", nm ?? ""); } catch { }
                            try { GameBridge.SetProp(mat, "TextureName", tx ?? ""); } catch { }
                            return mat;
                        }
                    }
                    catch { }
                }
                object m2 = null;
                try { m2 = Activator.CreateInstance(mt); } catch { }
                if (m2 == null) return null;
                try { GameBridge.SetProp(m2, "IsCustomized", cz); } catch { }
                try { GameBridge.SetProp(m2, "ColorIndex", ci); } catch { }
                try { GameBridge.SetProp(m2, "ColorLightness", lt); } catch { }
                try { GameBridge.SetProp(m2, "Name", nm ?? ""); } catch { }
                try { GameBridge.SetProp(m2, "TextureName", tx ?? ""); } catch { }
                try { GameBridge.SetProp(m2, "MaterialColor", MakeColorObj(r, g, b, a, null)); } catch { }
                return m2;
            }
            catch { return null; }
        }

        private static object NewListOf(Type elemType, List<object> items, Type listTypeHint = null)
        {
            try
            {
                if (elemType == null && listTypeHint == null) return null;
                Type lt = listTypeHint;
                if (lt == null) { try { lt = typeof(Il2CppSystem.Collections.Generic.List<>).MakeGenericType(elemType); } catch { lt = null; } }
                if (lt == null)
                {
                    try { Type open = GameBridge.T("List`1"); if (open != null) lt = open.MakeGenericType(elemType); } catch { }
                }
                if (lt == null) return null;
                object list = null;
                foreach (ConstructorInfo ci in lt.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length != 0) continue;
                    try { list = ci.Invoke(null); if (list != null) break; } catch { }
                }
                if (list == null) { try { list = Activator.CreateInstance(lt); } catch { } }
                if (list == null) return null;
                MethodInfo add = null;
                foreach (MethodInfo m in list.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Add" || m.GetParameters().Length != 1) continue;
                    add = m; break;
                }
                if (add == null) return null;
                for (int i = 0; i < items.Count; i++)
                {
                    try { add.Invoke(list, new[] { items[i] }); } catch { return null; }
                }
                return list;
            }
            catch { return null; }
        }

        private static object MakeCustomData(string id, object matsList)
        {
            try
            {
                Type ct = GameBridge.T("UserCustomRoomItemData");
                if (ct == null) return null;
                object pid = MakePlacementId(id);
                if (pid == null) return null;
                Type stType = GameBridge.T("SetStickerlItemData");
                object emptySt = stType == null ? null : NewListOf(stType, new List<object>());
                foreach (ConstructorInfo ci in ct.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length < 4) continue;
                    object[] args = new object[ps.Length];
                    bool ok = true;
                    int strIdx = 0;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        Type pt = ps[i].ParameterType;
                        string tn = pt.Name ?? "";
                        string pn = (ps[i].Name ?? "").ToLowerInvariant();
                        if (tn.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) >= 0) args[i] = pid;
                        else if (tn.IndexOf("SetMaterialRoomItemData", StringComparison.Ordinal) >= 0) args[i] = matsList;
                        else if (tn.IndexOf("SetStickerlItemData", StringComparison.Ordinal) >= 0) args[i] = emptySt;
                        else if (tn.IndexOf("List", StringComparison.Ordinal) >= 0)
                        {
                            if (pn.Contains("material")) args[i] = matsList;
                            else if (pn.Contains("sticker")) args[i] = emptySt;
                            else args[i] = null;
                        }
                        else if (pt == typeof(string) || tn == "String") { args[i] = ""; strIdx++; }
                        else if (pt.IsValueType) { try { args[i] = Activator.CreateInstance(pt); } catch { args[i] = null; } }
                        else args[i] = null;
                        if (args[i] == null && (tn.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) >= 0 || tn.IndexOf("SetMaterialRoomItemData", StringComparison.Ordinal) >= 0 || pn.Contains("material"))) ok = false;
                    }
                    if (!ok) continue;
                    try
                    {
                        object nc = ci.Invoke(args);
                        if (nc != null)
                        {
                            try { GameBridge.SetProp(nc, "CustomMaterialData", matsList); } catch { }
                            try { GameBridge.SetProp(nc, "RoomItemPlacementId", pid); } catch { }
                            if (emptySt != null) { try { GameBridge.SetProp(nc, "StickerItemData", emptySt); } catch { } }
                            return nc;
                        }
                    }
                    catch { }
                }
                return null;
            }
            catch { return null; }
        }

        private static bool CallApplyToUrdCustom(object urd, object cust)
        {
            if (urd == null || cust == null) return false;
            try
            {
                foreach (MethodInfo m in urd.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "ApplyToUserCustomRoomItem") continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 1 || !ps[0].ParameterType.IsInstanceOfType(cust)) continue;
                    try { m.Invoke(urd, new[] { cust }); return true; } catch { }
                }
            }
            catch { }
            return false;
        }

        private static object SyncCustomMaterials(string id, string[] seg, int start)
        {
            try
            {
                object urd = HostUrd ?? GetCurrentUrd();
                if (urd == null) { GameBridge.Log("cust_sync id=" + id + " skip=no_urd"); return null; }
                object list = null; try { list = GameBridge.Prop(urd, "UserCustomRoomItemDataList"); } catch { }
                if (list == null) { GameBridge.Log("cust_sync id=" + id + " skip=no_list"); return null; }
                var mats = new List<object>();
                Type matType = null;
                for (int i = start; i < seg.Length; i++)
                {
                    string sgm = seg[i] ?? "";
                    if (sgm.Length < 4 || sgm[0] != 'M') continue;
                    int col = sgm.IndexOf(':');
                    if (col <= 1) continue;
                    int mi;
                    if (!int.TryParse(sgm.Substring(1, col - 1), out mi)) continue;
                    string[] fs = sgm.Substring(col + 1).Split(',');
                    if (fs.Length < 9) continue;
                    bool cz = fs[0] == "1";
                    int ci = 0; try { int.TryParse(fs[1], out ci); } catch { }
                    float lt = 0, r = 0, g = 0, b = 0, a = 0;
                    TryF(fs[2], out lt); TryF(fs[3], out r); TryF(fs[4], out g); TryF(fs[5], out b); TryF(fs[6], out a);
                    string nm = Unesc(fs[7] ?? "");
                    string tx = Unesc(fs[8] ?? "");
                    object mat = MakeMaterialData(cz, ci, lt, r, g, b, a, nm, tx);
                    if (mat != null) { mats.Add(mat); if (matType == null) matType = mat.GetType(); }
                }
                if (matType == null) matType = GameBridge.T("SetMaterialRoomItemData");
                object cust = null;
                try { cust = FindCustomIn(urd, id); } catch { }
                Type listHint = null;
                if (cust != null)
                {
                    try
                    {
                        object oldMats = GameBridge.Prop(cust, "CustomMaterialData");
                        if (oldMats != null) listHint = oldMats.GetType();
                    }
                    catch { }
                }
                if (mats.Count == 0)
                {
                    if (cust == null) { GameBridge.Log("cust_sync id=" + id + " mats=0 skip=empty"); return null; }
                    object oldM = null; try { oldM = GameBridge.Prop(cust, "CustomMaterialData"); } catch { }
                    int oldN = CountList(oldM); if (oldN < 0) oldN = 0;
                    Type hl = oldM != null ? oldM.GetType() : listHint;
                    if (oldN == 0 && hl == null) { GameBridge.Log("cust_sync id=" + id + " mode=clear n=0 skip=empty"); return null; }
                    Type mtD = GameBridge.T("SetMaterialRoomItemData");
                    var defItems = new List<object>();
                    for (int di = 0; di < oldN; di++)
                    {
                        object dm = MakeMaterialData(false, 0, 0f, 0f, 0f, 0f, 0f, "", "");
                        if (dm != null) defItems.Add(dm);
                    }
                    object el = null;
                    if (defItems.Count > 0 && defItems.Count == oldN) el = NewListOf(mtD, defItems, hl);
                    if (el == null && hl != null) { try { el = NewListOf(mtD, new List<object>(), hl); } catch { } }
                    bool w0 = false;
                    if (el != null)
                    {
                        try { w0 = GameBridge.SetProp(cust, "CustomMaterialData", el); } catch { }
                        if (!w0)
                        {
                            var bf0 = cust.GetType().GetField("<CustomMaterialData>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (bf0 != null) { try { bf0.SetValue(cust, el); w0 = true; } catch { } }
                        }
                    }
                    bool ap0 = false;
                    if (w0) { try { ap0 = CallApplyToUrdCustom(urd, cust); } catch { } }
                    GameBridge.Log("cust_sync id=" + id + " mode=clear n=" + defItems.Count + "/" + oldN + " w=" + (w0 ? 1 : 0) + " urd=" + (ap0 ? 1 : 0));
                    return w0 ? cust : null;
                }
                object newList = NewListOf(matType, mats, listHint);
                if (newList == null) { GameBridge.Log("cust_sync id=" + id + " err=list_new"); return null; }
                if (cust != null)
                {
                    bool w = false;
                    try { w = GameBridge.SetProp(cust, "CustomMaterialData", newList); } catch { }
                    if (!w)
                    {
                        var bf = cust.GetType().GetField("<CustomMaterialData>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (bf != null) { try { bf.SetValue(cust, newList); w = true; } catch { } }
                    }
                    bool ap = false;
                    if (w) { try { ap = CallApplyToUrdCustom(urd, cust); } catch { } }
                    GameBridge.Log("cust_sync id=" + id + " mode=update mats=" + mats.Count + " w=" + (w ? 1 : 0) + " urd=" + (ap ? 1 : 0));
                    return w ? cust : null;
                }
                object nc = MakeCustomData(id, newList);
                if (nc == null) { GameBridge.Log("cust_sync id=" + id + " err=new_fail"); return null; }
                bool ok = false;
                try { ok = CallApplyToUrdCustom(urd, nc); } catch { }
                if (!ok) { try { ok = ListAdd(list, nc); } catch { } }
                GameBridge.Log("cust_sync id=" + id + " mode=new mats=" + mats.Count + " ok=" + (ok ? 1 : 0));
                return ok ? nc : null;
            }
            catch (Exception e) { GameBridge.Log("cust_sync id=" + id + " err=" + e.GetType().Name); return null; }
        }

        private static object MakeApplierCust(object cust)
        {
            if (cust == null) return null;
            try
            {
                Type ct = cust.GetType();
                foreach (ConstructorInfo ci in ct.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length != 1 || !ps[0].ParameterType.IsInstanceOfType(cust)) continue;
                    try
                    {
                        object cp = ci.Invoke(new[] { cust });
                        if (cp != null)
                        {
                            Type stType = GameBridge.T("SetStickerlItemData");
                            object emptySt = stType == null ? null : NewListOf(stType, new List<object>());
                            bool cleared = false;
                            if (emptySt != null) { try { cleared = GameBridge.SetProp(cp, "StickerItemData", emptySt); } catch { } }
                            if (!cleared && DateTime.UtcNow >= _applierCustLogAt)
                            {
                                _applierCustLogAt = DateTime.UtcNow.AddSeconds(5);
                                GameBridge.Log("applier_cust copy=1 stk_clear=0");
                            }
                            return cp;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            if (DateTime.UtcNow >= _applierCustLogAt)
            {
                _applierCustLogAt = DateTime.UtcNow.AddSeconds(5);
                GameBridge.Log("applier_cust copy=0");
            }
            return cust;
        }

        private static bool ApplyCustDirect(string id, object cust)
        {
            try
            {
                object handler = FindHandlerById(id);
                if (handler == null) { GameBridge.Log("cust_direct id=" + id + " skip=no_handler"); return false; }
                object custPass = MakeApplierCust(cust);
                object applier = null; string asrc = "none";
                try { Type at = GameBridge.T("IUserCustomRoomItemDataApplier"); if (at != null) { applier = GameBridge.Resolve(at); if (applier != null) asrc = "resolve"; } } catch { }
                if (applier == null) { try { Type at2 = GameBridge.T("IUserCustomRoomItemDataApplier"); if (at2 != null) { object cont = FindDiContainer(); if (cont != null) { applier = DiResolve(cont, at2); if (applier != null) asrc = "container"; } } } catch { } }
                if (applier == null) { try { object inst = FindFirstOf("RoomEditSceneInstaller"); applier = inst == null ? null : ReadPtrField(inst, 0x140, "IUserCustomRoomItemDataApplier"); if (applier != null) asrc = "installer"; } catch { } }
                if (applier == null) { try { Type impl = GameBridge.T("UserCustomRoomItemDataApplier"); if (impl != null) { applier = GameBridge.Resolve(impl); if (applier != null) asrc = "impl_resolve"; } } catch { } }
                if (applier == null) { try { Type impl2 = GameBridge.T("UserCustomRoomItemDataApplier"); if (impl2 != null) { object cont = FindDiContainer(); if (cont != null) { applier = DiResolve(cont, impl2); if (applier != null) asrc = "impl"; } } } catch { } }
                if (applier == null) { GameBridge.Log("cust_direct id=" + id + " skip=no_applier"); return false; }
                object callObj = applier, ciw = null;
                try
                {
                    IntPtr ap = PtrOf(applier);
                    if (ap != IntPtr.Zero)
                    {
                        object iw = RetypeOf("IUserCustomRoomItemDataApplier", ap);
                        if (iw != null) callObj = iw;
                        try { ciw = RetypeOf("UserCustomRoomItemDataApplier", ap); } catch { }
                    }
                }
                catch { }
                object hit = null; string aerr = "-";
                object[] ctry = new object[] { callObj, ciw, applier };
                for (int ci = 0; ci < ctry.Length && hit == null; ci++)
                {
                    object co = ctry[ci]; if (co == null) continue;
                    foreach (MethodInfo am in co.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (am.Name.IndexOf("ApplyUserCustomRoomItemDataAsync", StringComparison.Ordinal) < 0) continue;
                        var aps = am.GetParameters();
                        if (aps.Length < 2) continue;
                        object[] aa = new object[aps.Length]; bool fit = true;
                        for (int ai = 0; ai < aps.Length; ai++)
                        {
                            Type pt = aps[ai].ParameterType; string tn = pt.Name ?? ""; string pn = (aps[ai].Name ?? "").ToLowerInvariant();
                            if (tn.IndexOf("RoomItemObjectHandler", StringComparison.Ordinal) >= 0 || pn.Contains("handler") || pn.Contains("roomitemobject")) aa[ai] = handler;
                            else if (tn.IndexOf("UserCustomRoomItemData", StringComparison.Ordinal) >= 0 || pn.Contains("data")) aa[ai] = custPass;
                            else if (pt == typeof(bool)) aa[ai] = false;
                            else if (pt == typeof(Il2CppSystem.Threading.CancellationToken)) aa[ai] = Il2CppSystem.Threading.CancellationToken.None;
                            else if (pt.IsValueType) { try { aa[ai] = Activator.CreateInstance(pt); } catch { aa[ai] = null; } }
                            else if (pt.Namespace != null && pt.Namespace.StartsWith("Il2Cpp") && pt.BaseType != null && pt.BaseType.Name == "ValueType")
                            { try { aa[ai] = Activator.CreateInstance(pt); } catch { aa[ai] = null; } }
                            else aa[ai] = null;
                            if (ai < 2 && aa[ai] == null) { fit = false; break; }
                        }
                        if (!fit) continue;
                        try
                        {
                            am.Invoke(co, aa);
                            hit = co;
                            bool rsC = false;
                            try { rsC = Invoke(handler, "SetUserCustomRoomItemData", cust); } catch { }
                            GameBridge.Log("applier_cust_restore id=" + id + " ok=" + (rsC ? 1 : 0));
                            break;
                        }
                        catch (Exception e) { Exception ie = e; if (e is TargetInvocationException && e.InnerException != null) ie = e.InnerException; aerr = ie.GetType().Name; }
                    }
                }
                if (hit != null)
                {
                    string hv = hit == callObj ? (callObj == applier ? "impl" : "iface") : (hit == ciw ? "impl_retype" : "impl_fallback");
                    GameBridge.Log("cust_direct id=" + id + " ok=1 call=" + hv + " m=" + hit.GetType().Name + " asrc=" + asrc);
                    return true;
                }
                GameBridge.Log("cust_direct id=" + id + " err=" + aerr + " asrc=" + asrc);
                return false;
            }
            catch { return false; }
        }

        public static void OnRt2Custom(string id, string payload)
        {
            try
            {
                if (string.IsNullOrEmpty(id)) return;
                if (!SessionGate.Active)
                {
                    GameBridge.Log("apply_skip=none role=" + (P3Link.GuestActive ? "guest" : "host") + " head=RT2C");
                    return;
                }
                string[] seg = (payload ?? "").Split('|');
                string tok = "";
                int start = 0;
                if (seg.Length > 0 && seg[0].StartsWith("tok=", StringComparison.Ordinal))
                {
                    tok = seg[0].Substring(4);
                    start = 1;
                }
                if (NeedPeerToken && !string.IsNullOrEmpty(tok) && tok != _token && tok != "0")
                {
                    SetPeerToken(tok);
                    GameBridge.Log("peer_tok_set via=rt2c tok=" + PeerToken4);
                }
                if (string.IsNullOrEmpty(tok) || tok == "0")
                {
                    if (!NeedPeerToken) { TokDrop("-", "rt2c_no_tok"); return; }
                    GameBridge.Log("rt2c_tok=absent allow=sim");
                }
                else
                {
                    if (!TokOk(tok)) { TokDrop(tok, "rt2c"); return; }
                    TokAccept(tok, "rt2c");
                }
                if (P3Link.GuestActive && !SaveFileGuard.Armed)
                {
                    GameBridge.Log("apply_skip reason=guard_unarmed");
                    return;
                }
                string fullP = id + "|" + (payload ?? "");
                string ph = HashShort(System.Text.Encoding.UTF8.GetBytes(fullP));
                string prevPh;
                if (_rt2cApplied.TryGetValue(id, out prevPh) && prevPh == fullP)
                {
                    GameBridge.Log("rt2c_dup id=" + id + " skip=apply");
                    return;
                }
                int nmat = 0, nstk = 0;
                for (int i = start; i < seg.Length; i++)
                {
                    if (seg[i].StartsWith("NM=", StringComparison.Ordinal)) { int.TryParse(seg[i].Substring(3), out nmat); }
                    else if (seg[i].StartsWith("NS=", StringComparison.Ordinal)) { int.TryParse(seg[i].Substring(3), out nstk); }
                }
                GameBridge.Log("rt2c_rx id=" + id + " bytes=" + (payload == null ? 0 : payload.Length) + " nmat=" + nmat + " nstk=" + nstk);
                // d280 E1-c: the host just cleared this id's custom (rt2c_clear_tx). A stale guest RT2C carrying the
                // old customized materials used to recreate the custom on the host and undo the clear.
                try
                {
                    if (!P3Link.GuestActive && nmat > 0)
                    {
                        DateTime ct;
                        if (_rt2cClearedAt.TryGetValue(id, out ct) && (DateTime.UtcNow - ct).TotalSeconds < 8.0)
                        {
                            GameBridge.Log("rt2c_skip=host_cleared id=" + id + " nmat=" + nmat + " age=" + ((int)(DateTime.UtcNow - ct).TotalSeconds));
                            return;
                        }
                    }
                }
                catch { }
                // d280: do not create UserCustomRoomItemData for an id that has no placement on this peer
                // (orphan custom entries). The sender keeps re-sending (sameVer 2s throttle) until the add arrives.
                try
                {
                    object plc0 = FindUrdData(id);
                    if (plc0 == null && FindHandlerById(id) == null)
                    {
                        GameBridge.Log("rt2c_skip=no_placement id=" + id + " nmat=" + nmat + " nstk=" + nstk);
                        return;
                    }
                }
                catch { }
                object syncedCust = null;
                try { syncedCust = SyncCustomMaterials(id, seg, start); } catch { }
                object cust = null; string dsrc = "none";
                try
                {
                    Type gt = GameBridge.T("IUserCustomRoomItemGetter");
                    object getter = null;
                    if (gt != null)
                    {
                        getter = GameBridge.Resolve(gt);
                        if (getter == null) { object cont = FindDiContainer(); if (cont != null) getter = DiResolve(cont, gt); }
                    }
                    if (getter != null)
                    {
                        object pidObj = MakePlacementId(id);
                        if (pidObj != null)
                        {
                            object giw = null, gci = null;
                            try
                            {
                                IntPtr gp = PtrOf(getter);
                                if (gp != IntPtr.Zero)
                                {
                                    giw = RetypeOf("IUserCustomRoomItemGetter", gp);
                                    try { gci = RetypeOf("UserCustomRoomItemGetter", gp); } catch { }
                                }
                            }
                            catch { }
                            object[] gtry = new object[] { giw, gci, getter };
                            for (int gi = 0; gi < gtry.Length && cust == null; gi++)
                            {
                                object go = gtry[gi];
                                if (go == null) continue;
                                foreach (MethodInfo gm in go.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                                {
                                    if (gm.Name.IndexOf("GetUserCustomRoomItemData", StringComparison.Ordinal) < 0) continue;
                                    if (gm.GetParameters().Length != 1) continue;
                                    var gp0 = gm.GetParameters()[0];
                                    if (!gp0.ParameterType.IsInstanceOfType(pidObj) && gp0.ParameterType.Name.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) < 0) continue;
                                    try { cust = gm.Invoke(go, new[] { pidObj }); } catch { }
                                    if (cust != null) { dsrc = "getter"; break; }
                                }
                            }
                        }
                    }
                }
                catch { }
                if (cust == null) { cust = FindCustomById(id); if (cust != null) dsrc = "urd"; }
                if (syncedCust != null) { cust = syncedCust; dsrc = dsrc == "none" ? "urd_sync" : dsrc + "_sync"; }
                if (cust == null)
                {
                    GameBridge.Log("rt2c_no_data id=" + id);
                    GameBridge.Log("sticker=skip nstk=" + nstk);
                    return;
                }
                object custPass = MakeApplierCust(cust);
                object handler = FindHandlerById(id);
                if (handler == null)
                {
                    GameBridge.Log("rt2c_no_handler id=" + id + " data_src=" + dsrc);
                    GameBridge.Log("sticker=skip nstk=" + nstk);
                    return;
                }
                object applier = null; string asrc = "none";
                try { Type at = GameBridge.T("IUserCustomRoomItemDataApplier"); if (at != null) { applier = GameBridge.Resolve(at); if (applier != null) asrc = "resolve"; } } catch { }
                if (applier == null)
                {
                    try
                    {
                        Type at2 = GameBridge.T("IUserCustomRoomItemDataApplier");
                        if (at2 != null) { object cont = FindDiContainer(); if (cont != null) { applier = DiResolve(cont, at2); if (applier != null) asrc = "container"; } }
                    }
                    catch { }
                }
                if (applier == null) { try { object inst = FindFirstOf("RoomEditSceneInstaller"); applier = inst == null ? null : ReadPtrField(inst, 0x140, "IUserCustomRoomItemDataApplier"); if (applier != null) asrc = "installer"; } catch { } }
                if (applier == null) { try { Type impl = GameBridge.T("UserCustomRoomItemDataApplier"); if (impl != null) { applier = GameBridge.Resolve(impl); if (applier != null) asrc = "impl_resolve"; } } catch { } }
                if (applier == null) { try { Type impl2 = GameBridge.T("UserCustomRoomItemDataApplier"); if (impl2 != null) { object cont = FindDiContainer(); if (cont != null) { applier = DiResolve(cont, impl2); if (applier != null) asrc = "impl"; } } } catch { } }
                GameBridge.Log("applier_try src=" + asrc + " ok=" + (applier != null ? 1 : 0));
                if (applier == null) { GameBridge.Log("custom_apply skip=no_applier id=" + id); GameBridge.Log("sticker=skip nstk=" + nstk); return; }
                object callObj = applier; string cvia = "impl";
                object ciw = null;
                try
                {
                    IntPtr ap = PtrOf(applier);
                    if (ap != IntPtr.Zero)
                    {
                        object iw = RetypeOf("IUserCustomRoomItemDataApplier", ap);
                        if (iw != null) { callObj = iw; cvia = "iface"; }
                        try { ciw = RetypeOf("UserCustomRoomItemDataApplier", ap); } catch { }
                    }
                }
                catch { }
                bool fired = false; string aerr = "-";
                object hit = null;
                object[] ctry = new object[] { callObj, ciw, applier };
                for (int ci = 0; ci < ctry.Length && !fired; ci++)
                {
                    object co = ctry[ci];
                    if (co == null) continue;
                    foreach (MethodInfo am in co.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (am.Name.IndexOf("ApplyUserCustomRoomItemDataAsync", StringComparison.Ordinal) < 0) continue;
                        var aps = am.GetParameters();
                        if (aps.Length < 2) continue;
                        object[] aa = new object[aps.Length];
                        bool fit = true;
                        for (int ai = 0; ai < aps.Length; ai++)
                        {
                            Type pt = aps[ai].ParameterType;
                            string tn = pt.Name ?? "";
                            string pn = (aps[ai].Name ?? "").ToLowerInvariant();
                            if (tn.IndexOf("RoomItemObjectHandler", StringComparison.Ordinal) >= 0 || pn.Contains("handler") || pn.Contains("roomitemobject")) aa[ai] = handler;
                            else if (tn.IndexOf("UserCustomRoomItemData", StringComparison.Ordinal) >= 0 || pn.Contains("data")) aa[ai] = custPass;
                            else if (pt == typeof(bool)) aa[ai] = false;
                            else if (pt == typeof(Il2CppSystem.Threading.CancellationToken)) aa[ai] = Il2CppSystem.Threading.CancellationToken.None;
                            else if (pt.IsValueType) { try { aa[ai] = Activator.CreateInstance(pt); } catch { aa[ai] = null; } }
                            else if (pt.Namespace != null && pt.Namespace.StartsWith("Il2Cpp") && pt.BaseType != null && pt.BaseType.Name == "ValueType")
                            { try { aa[ai] = Activator.CreateInstance(pt); } catch { aa[ai] = null; } }
                            else aa[ai] = null;
                            if (ai < 2 && aa[ai] == null) { fit = false; break; }
                        }
                        if (!fit) continue;
                        try
                        {
                            am.Invoke(co, aa);
                            fired = true; hit = co;
                            bool rsC = false;
                            try { rsC = Invoke(handler, "SetUserCustomRoomItemData", cust); } catch { }
                            GameBridge.Log("applier_cust_restore id=" + id + " ok=" + (rsC ? 1 : 0));
                            break;
                        }
                        catch (Exception e)
                        {
                            Exception ie = e;
                            if (e is TargetInvocationException && e.InnerException != null) ie = e.InnerException;
                            aerr = ie.GetType().Name;
                        }
                    }
                }
                if (fired)
                {
                    string hitVia = hit == null ? "-" : (hit == callObj ? cvia : (hit == ciw ? "impl_retype" : "impl_fallback"));
                    GameBridge.Log("custom_apply via=async fired=1 id=" + id + " src=" + dsrc + " call=" + hitVia + " m=" + (hit != null ? hit.GetType().Name : "-") + " nmat=" + nmat + " nstk=" + nstk + " ph=" + ph);
                    _rt2cApplied[id] = fullP;
                    _rt2cVerifyAt[id] = DateTime.UtcNow.AddSeconds(1.5);
                    _rt2cVerify2.Remove(id);
                    try { if (nmat > 0) _rt2cClearedAt.Remove(id); } catch { }
                }
                else
                {
                    GameBridge.Log("custom_apply ok=0 err=" + aerr + " id=" + id + " asrc=" + asrc);
                }
                GameBridge.Log("sticker=skip nstk=" + nstk);
            }
            catch (Exception e) { GameBridge.Log("custom_apply ok=0 err=" + e.GetType().Name); }
        }

        private static void Rt2cVerifyTick()
        {
            try
            {
                if (_rt2cVerifyAt.Count == 0) return;
                DateTime now = DateTime.UtcNow;
                List<string> due = null;
                foreach (var kv in _rt2cVerifyAt) if (now >= kv.Value) (due ?? (due = new List<string>())).Add(kv.Key);
                if (due == null) return;
                for (int i = 0; i < due.Count; i++)
                {
                    string id = due[i];
                    _rt2cVerifyAt.Remove(id);
                    bool second = _rt2cVerify2.Contains(id);
                    object cp0 = null;
                    try
                    {
                        object h = FindHandlerById(id);
                        object hd = h == null ? null : ReadObjProp(h, "UserRoomItemPlacementData", "_userRoomItemPlacementData");
                        object cp = h == null ? null : ReadObjProp(h, "UserCustomRoomItemData", "userCustomRoomItemData");
                        cp0 = cp;
                        object cust = cp ?? FindCustomById(id);
                        int mat = -1, stk = -1;
                        try { mat = cust == null ? -1 : CountList(GameBridge.Prop(cust, "CustomMaterialData")); } catch { }
                        try { stk = cust == null ? -1 : CountList(GameBridge.Prop(cust, "StickerItemData")); } catch { }
                        GameBridge.Log("rt2c_verify id=" + id + " t=" + (second ? "4.0" : "1.5") + " data=" + (hd != null ? 1 : 0) + " custom=" + (cp != null ? 1 : 0) + " mat=" + mat + " stk=" + stk);
                    }
                    catch { }
                    if (!second) { _rt2cVerify2.Add(id); _rt2cVerifyAt[id] = DateTime.UtcNow.AddSeconds(2.5); }
                    else
                    {
                        _rt2cVerify2.Remove(id);
                        if (cp0 == null)
                        {
                            _rt2cApplied.Remove(id);
                            GameBridge.Log("rt2c_retry_arm id=" + id + " why=custom0_t4");
                        }
                    }
                }
            }
            catch { }
        }

        private static void Rt2cRecheckTick()
        {
            try
            {
                if (_rt2cApplied.Count == 0) return;
                DateTime now = DateTime.UtcNow;
                int checkedN = 0;
                var keys = new List<string>(_rt2cApplied.Keys);
                for (int i = 0; i < keys.Count && checkedN < 4; i++)
                {
                    string id = keys[i];
                    DateTime dueAt;
                    if (_rt2cRecheckAt.TryGetValue(id, out dueAt) && now < dueAt) continue;
                    _rt2cRecheckAt[id] = now.AddSeconds(5);
                    checkedN++;
                    object h = FindHandlerById(id);
                    object cp = h == null ? null : ReadObjProp(h, "UserCustomRoomItemData", "userCustomRoomItemData");
                    if (cp == null)
                    {
                        _rt2cApplied.Remove(id);
                        _rt2cRecheckAt.Remove(id);
                        GameBridge.Log("rt2c_recheck id=" + id + " handler=" + (h != null ? 1 : 0) + " custom=0 retry=1");
                    }
                    else if (!ReadBoolProp(h, "IsInitialized", "<IsInitialized>k__BackingField"))
                    {
                        _rt2cApplied.Remove(id);
                        _rt2cRecheckAt.Remove(id);
                        GameBridge.Log("rt2c_recheck id=" + id + " handler=1 custom=1 init=0 retry=1");
                    }
                }
            }
            catch { }
        }

        // ================= d272 Phase A: numeric watch + digest/reconcile + state record =================
        private static readonly Dictionary<string, float[]> _numCache = new Dictionary<string, float[]>();
        private static DateTime _numScanAt = DateTime.MinValue;
        private static DateTime _numSkipLogAt = DateTime.MinValue;
        private static DateTime _digestAt = DateTime.MinValue;
        private static DateTime _digestLogAt = DateTime.MinValue;
        private static DateTime _reconAt = DateTime.MinValue;
        private static readonly Dictionary<string, string> _hostQMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static int _hostQTotal;
        private static int _hostQLast;
        private static readonly Dictionary<string, DateTime> _customReqAt = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> _stateRestoreAt = new Dictionary<string, DateTime>();
        private static Type _mvScaleDType, _mvRotSpdDType;
        private static PropertyInfo _mvScalePi, _mvRotSpdPi;
        private static FieldInfo _mvScaleFi, _mvRotSpdFi;

        private static void EnsureNullableMeta(Type nt)
        {
            if (nt != _mvNType || (_mvHasPi == null && _mvHasFi == null && nt != typeof(float)))
            {
                _mvNType = nt;
                _mvHasPi = nt.GetProperty("HasValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _mvHasFi = _mvHasPi != null ? null : nt.GetField("HasValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _mvValPi = nt.GetProperty("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _mvValFi = _mvValPi != null ? null : nt.GetField("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
        }

        private static float? MvReadNullableProp(object data, string prop, ref Type dtype, ref PropertyInfo pi, ref FieldInfo fi)
        {
            if (data == null) return null;
            try
            {
                Type t = data.GetType();
                if (t != dtype)
                {
                    dtype = t;
                    pi = t.GetProperty(prop, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    fi = pi != null ? null : t.GetField(prop, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                object nv = null;
                if (pi != null && pi.CanRead) nv = pi.GetValue(data);
                else if (fi != null) nv = fi.GetValue(data);
                else return ReadNullableF(data, prop);
                if (nv == null) return null;
                Type nt = nv.GetType();
                if (nt == typeof(float))
                {
                    float fv = (float)nv;
                    return (float.IsNaN(fv) || float.IsInfinity(fv)) ? (float?)null : fv;
                }
                EnsureNullableMeta(nt);
                bool has = true;
                try
                {
                    if (_mvHasPi != null && _mvHasPi.CanRead) has = Convert.ToBoolean(_mvHasPi.GetValue(nv));
                    else if (_mvHasFi != null) has = Convert.ToBoolean(_mvHasFi.GetValue(nv));
                }
                catch { }
                if (!has) return null;
                object inner = null;
                try
                {
                    if (_mvValPi != null && _mvValPi.CanRead) inner = _mvValPi.GetValue(nv);
                    else if (_mvValFi != null) inner = _mvValFi.GetValue(nv);
                }
                catch { }
                if (inner == null || ReferenceEquals(inner, nv)) return ReadNullableF(data, prop);
                float f = Convert.ToSingle(inner);
                if (float.IsNaN(f) || float.IsInfinity(f)) return null;
                return f;
            }
            catch { return null; }
        }

        private static float NumValCached(object data, string prop)
        {
            float? v = null;
            if (prop == "VerticalOffset") v = MvReadNullableProp(data, "VerticalOffset", ref _mvDType, ref _mvVoffPi, ref _mvVoffFi);
            else if (prop == "Scale") v = MvReadNullableProp(data, "Scale", ref _mvScaleDType, ref _mvScalePi, ref _mvScaleFi);
            else if (prop == "RotationSpeed") v = MvReadNullableProp(data, "RotationSpeed", ref _mvRotSpdDType, ref _mvRotSpdPi, ref _mvRotSpdFi);
            return v.HasValue ? v.Value : float.NaN;
        }

        private static bool NumEq(float a, float b)
        {
            bool an = float.IsNaN(a), bn = float.IsNaN(b);
            if (an && bn) return true;
            if (an != bn) return false;
            return Math.Abs(a - b) < 1e-3f;
        }

        private static void NumBaselineSet(string id, object data)
        {
            try
            {
                if (string.IsNullOrEmpty(id) || data == null) return;
                _numCache[id] = new[] { NumValCached(data, "VerticalOffset"), NumValCached(data, "Scale"), NumValCached(data, "RotationSpeed") };
            }
            catch { }
        }

        private static void NumericWatch()
        {
            if (!SessionGate.Active || !GameBridge.IsEditSceneLoaded()) return;
            if (DateTime.UtcNow < _numScanAt) return;
            _numScanAt = DateTime.UtcNow.AddSeconds(1);
            try
            {
                object hu = HostUrd;
                object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                int n = CountList(list);
                if (n <= 0) return;
                for (int i = 0; i < n; i++)
                {
                    object d = ListItem(list, i);
                    string id = IdOr(d);
                    if (string.IsNullOrEmpty(id)) continue;
                    try
                    {
                        float v0 = NumValCached(d, "VerticalOffset");
                        float v1 = NumValCached(d, "Scale");
                        float v2 = NumValCached(d, "RotationSpeed");
                        float[] prev;
                        if (!_numCache.TryGetValue(id, out prev)) { _numCache[id] = new[] { v0, v1, v2 }; continue; }
                        if (NumEq(prev[0], v0) && NumEq(prev[1], v1) && NumEq(prev[2], v2)) continue;
                        if (IsLocked(id))
                        {
                            if (DateTime.UtcNow >= _numSkipLogAt) { _numSkipLogAt = DateTime.UtcNow.AddSeconds(5); GameBridge.Log("num_send_skip id=" + id + " reason=locked"); }
                            continue;
                        }
                        if (HostUrd == null || !SnapP2P.HasPeer)
                        {
                            if (DateTime.UtcNow >= _numSkipLogAt) { _numSkipLogAt = DateTime.UtcNow.AddSeconds(5); GameBridge.Log("num_send_skip id=" + id + " reason=gate"); }
                            continue;
                        }
                        float x, y, z; float rot = 0f;
                        if (!TryReadPosQuiet(d, out x, out y, out z)) { GameBridge.Log("num_send_skip id=" + id + " reason=no_pos"); continue; }
                        try { rot = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
                        if (BadNum(x, y, z, rot)) { GameBridge.Log("num_send_skip id=" + id + " reason=nan"); continue; }
                        bool nsent = false;
                        try { nsent = SendOne("move", id, "-", "-", "-", x, y, z, NormDeg(rot), v0, v1, v2); } catch { }
                        if (nsent)
                        {
                            _numCache[id] = new[] { v0, v1, v2 };
                            GameBridge.Log("num_send id=" + id + " voff=" + (float.IsNaN(v0) ? "n" : N(v0)) + " scale=" + (float.IsNaN(v1) ? "n" : N(v1)) + " rotspd=" + (float.IsNaN(v2) ? "n" : N(v2)));
                        }
                        else
                        {
                            if (DateTime.UtcNow >= _numSkipLogAt) { _numSkipLogAt = DateTime.UtcNow.AddSeconds(5); GameBridge.Log("num_send_skip id=" + id + " reason=gated"); }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void ApplyMoveNums(string id, string[] q)
        {
            try
            {
                object h = FindHandlerById(id);
                object d = null;
                try { d = FindUrdData(id); } catch { }
                if (d == null && h != null) d = GameBridge.Prop(h, "UserRoomItemPlacementData");
                if (d == null) { GameBridge.Log("move_nums id=" + id + " skip=no_data"); return; }
                bool any = false, okAll = true;
                bool didScale = false, didRotSpd = false; float rsVal = 0f;
                for (int i = 15; i <= 17 && i < q.Length; i++)
                {
                    if (string.IsNullOrEmpty(q[i])) continue;
                    string prop = i == 15 ? "VerticalOffset" : (i == 16 ? "Scale" : "RotationSpeed");
                    float v;
                    if (!TryF(q[i], out v)) { okAll = false; continue; }
                    float? nv = (float.IsNaN(v) || float.IsInfinity(v)) ? (float?)null : v;
                    bool w = SetNullableF(d, prop, nv);
                    if (!w) okAll = false;
                    if (i == 16) didScale = true;
                    if (i == 17) { didRotSpd = true; rsVal = nv ?? 0f; }
                    any = true;
                }
                if (any)
                {
                    try
                    {
                        if (h != null)
                        {
                            RelinkHandlerData(h, d);
                            try { Invoke(h, "UpdatePosition"); } catch { }
                            // d280: data-only writes never reach the visuals:
                            //  - Scale: game reads data.Scale at 0x58 inside ApplyScale (RVA 0x11F0D90) -> localScale
                            //  - RotationSpeed: SetRotationSpeed (RVA 0x11F4820) notifies IRoomItemAnimationRotator.
                            if (didScale) { try { Invoke(h, "ApplyScale"); } catch { } }
                            if (didRotSpd)
                            {
                                bool hasRs = false;
                                try { hasRs = ReadNullableF(d, "RotationSpeed").HasValue; } catch { }
                                if (hasRs) { try { Invoke(h, "SetRotationSpeed", rsVal); } catch { } }
                            }
                        }
                    }
                    catch { }
                    if (okAll) NumBaselineSet(id, d);
                    GameBridge.Log("move_nums id=" + id + " ok=" + (okAll ? 1 : 0) + " q15=" + (q.Length > 15 ? q[15] : "-") + " q16=" + (q.Length > 16 ? q[16] : "-") + " q17=" + (q.Length > 17 ? q[17] : "-"));
                }
            }
            catch { }
        }

        private static string Fnv1a32Hex(string s)
        {
            uint h = 2166136261u;
            byte[] b = System.Text.Encoding.UTF8.GetBytes(s ?? "");
            for (int i = 0; i < b.Length; i++) { h ^= b[i]; h *= 16777619u; }
            return h.ToString("x8");
        }

        private static string Fnv1a64Hex(string s)
        {
            ulong h = 14695981039346656037UL;
            byte[] b = System.Text.Encoding.UTF8.GetBytes(s ?? "");
            for (int i = 0; i < b.Length; i++) { h ^= b[i]; h *= 1099511628211UL; }
            return h.ToString("x16");
        }

        private static string FmtOptF(float? v) { return v.HasValue ? N(v.Value) : "n"; }

        private static float NormDeg(float r)
        {
            if (float.IsNaN(r) || float.IsInfinity(r)) return 0f;
            r %= 360f; if (r < 0f) r += 360f; if (r >= 359.9995f) r = 0f;
            return r;
        }

        private static bool TryReadPosQuiet(object data, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (data == null) return false;
            try
            {
                object p = GameBridge.Prop(data, "PlacedPosition");
                if (p == null) return false;
                object hv = GameBridge.Prop(p, "HasValue");
                bool has = true; try { if (hv != null) has = Convert.ToBoolean(hv); } catch { }
                if (!has) return false;
                object v = null; try { v = GameBridge.Prop(p, "Value"); } catch { }
                if (v != null) p = v;
                x = F(p, "x"); y = F(p, "y"); z = F(p, "z");
                if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z)) return false;
                if (float.IsInfinity(x) || float.IsInfinity(y) || float.IsInfinity(z)) return false;
                return true;
            }
            catch { return false; }
        }

        private static float? ParseOptF(string s)
        {
            if (string.IsNullOrEmpty(s) || s == "n") return null;
            float v;
            if (!TryF(s, out v)) return null;
            if (float.IsNaN(v) || float.IsInfinity(v)) return null;
            return v;
        }

        private static string ValToStr(object v)
        {
            if (v == null) return "n";
            if (v is string s) return s;
            if (v is bool bo) return bo ? "1" : "0";
            if (v is float f) return N(f);
            if (v is double d) return N((float)d);
            if (v is int i) return i.ToString(CultureInfo.InvariantCulture);
            if (v is uint u) return u.ToString(CultureInfo.InvariantCulture);
            try
            {
                float x = F(v, "x");
                if (!float.IsNaN(x))
                {
                    float w = F(v, "w");
                    return N(x) + "," + N(F(v, "y")) + "," + N(F(v, "z")) + (float.IsNaN(w) ? "" : "," + N(w));
                }
            }
            catch { }
            try { return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "n"; } catch { return "n"; }
        }

        private static string CustDigestOf(object cust)
        {
            if (cust == null) return "-";
            try
            {
                var sb = new System.Text.StringBuilder();
                int nm = 0, ns = 0;
                try
                {
                    string cp = BuildCustomPayload("x", cust, out nm, out ns);
                    if (nm <= 0) return "-";
                    object mlC = null; try { mlC = GameBridge.Prop(cust, "CustomMaterialData"); } catch { }
                    int mnC = CountList(mlC);
                    if (mnC <= 0) return "-";
                    bool anyCz = false;
                    for (int ii = 0; ii < mnC; ii++)
                    {
                        object itC = ListItem(mlC, ii);
                        bool czI = false; try { czI = ReadBoolProp(itC, "IsCustomized", "<IsCustomized>k__BackingField"); } catch { }
                        if (czI) { anyCz = true; break; }
                    }
                    if (!anyCz) return "-";
                    int ti = cp.IndexOf("|tok=", StringComparison.Ordinal);
                    if (ti >= 0)
                    {
                        int te = cp.IndexOf('|', ti + 1);
                        cp = te > 0 ? (cp.Substring(0, ti) + cp.Substring(te)) : cp.Substring(0, ti);
                    }
                    int ni = cp.IndexOf("|NS=", StringComparison.Ordinal);
                    if (ni >= 0) cp = cp.Substring(0, ni);
                    sb.Append(cp);
                }
                catch { }
                return Fnv1a32Hex(sb.ToString());
            }
            catch { return "-"; }
        }

        private static string CanonRecord(string id, object pl, string custHash)
        {
            try
            {
                string item = StrId(GameBridge.Prop(pl, "RoomItemId")) ?? "-";
                object pp = GameBridge.Prop(pl, "ParentRoomItemPlacementId");
                string parent = pp == null ? "" : (StrId(pp) ?? "");
                object zp = GameBridge.Prop(pl, "RoomPlaceZoneId");
                string zone = zp == null ? "" : (StrId(zp) ?? "");
                float x, y, z;
                bool rok = TryReadPosQuiet(pl, out x, out y, out z);
                string xs = rok ? (N(x) + "," + N(y) + "," + N(z)) : "bad";
                float rot = 0f; try { rot = Convert.ToSingle(GameBridge.Prop(pl, "PlacedRotation")); } catch { }
                float nv0 = NumValCached(pl, "VerticalOffset");
                float nv1 = NumValCached(pl, "Scale");
                float nv2 = NumValCached(pl, "RotationSpeed");
                string f0 = float.IsNaN(nv0) ? "n" : N(nv0);
                string f1 = float.IsNaN(nv1) ? "n" : N(nv1);
                string f2 = float.IsNaN(nv2) ? "n" : N(nv2);
                return id + "|" + item + "|" + parent + "|" + zone + "|" + xs + "|" + N(NormDeg(rot)) + "|" + f0 + "|" + f1 + "|" + f2 + "|" + (custHash ?? "-");
            }
            catch { return id + "|bad"; }
        }

        private static void BuildDigest(out int count, out string roomHash, out Dictionary<string, string> recMap)
        {
            count = -1; roomHash = "-"; recMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                object urd = HostUrd ?? GetCurrentUrd();
                if (urd == null) return;
                object listChk = null; try { listChk = GameBridge.Prop(urd, "UserRoomItemPlacementDataList"); } catch { }
                if (listChk == null) return;
                var cmap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    object cl = GameBridge.Prop(urd, "UserCustomRoomItemDataList");
                    int cn = CountList(cl);
                    for (int i = 0; i < cn; i++)
                    {
                        object it = ListItem(cl, i);
                        string cid = IdOr2(it);
                        if (!string.IsNullOrEmpty(cid) && !cmap.ContainsKey(cid)) cmap[cid] = it;
                    }
                }
                catch { }
                object list = listChk;
                int n = CountList(list);
                var keys = new List<string>();
                for (int i = 0; i < n; i++)
                {
                    object pl = ListItem(list, i);
                    string id = IdOr(pl);
                    if (string.IsNullOrEmpty(id)) continue;
                    object cust = null;
                    cmap.TryGetValue(id, out cust);
                    recMap[id] = CanonRecord(id, pl, CustDigestOf(cust));
                    keys.Add(id);
                }
                keys.Sort(StringComparer.Ordinal);
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < keys.Count; i++)
                {
                    string id = keys[i];
                    sb.Append(id).Append('=').Append(Fnv1a32Hex(recMap[id])).Append('\n');
                }
                count = keys.Count;
                roomHash = Fnv1a64Hex(sb.ToString());
            }
            catch { }
        }

        private static string MsgTok(string[] q)
        {
            try { return q.Length > 2 && q[2].StartsWith("tok=", StringComparison.Ordinal) ? q[2].Substring(4) : ""; } catch { return ""; }
        }

        private static bool Rt2MsgGate(string tok, string where, bool guestApply)
        {
            if (!SessionGate.Active)
            {
                GameBridge.Log("apply_skip=none role=" + (P3Link.GuestActive ? "guest" : "host") + " head=" + where);
                return false;
            }
            if (NeedPeerToken && !string.IsNullOrEmpty(tok) && tok != _token && tok != "0")
            {
                SetPeerToken(tok);
                GameBridge.Log("peer_tok_set via=" + where + " tok=" + PeerToken4);
            }
            if (string.IsNullOrEmpty(tok) || tok == "0")
            {
                if (!NeedPeerToken) { TokDrop("-", where + "_no_tok"); return false; }
            }
            else
            {
                if (!TokOk(tok)) { TokDrop(tok, where); return false; }
                TokAccept(tok, where);
            }
            if (guestApply && P3Link.GuestActive && !SaveFileGuard.Armed)
            {
                GameBridge.Log("apply_skip reason=guard_unarmed");
                return false;
            }
            return true;
        }

        private static void DigestTick()
        {
            try
            {
                if (!SessionGate.Active || !SnapP2P.HasPeer) return;
                if (DateTime.UtcNow < _digestAt) return;
                _digestAt = DateTime.UtcNow.AddSeconds(2);
                if (!P3Link.GuestActive) return;
                if (!SaveFileGuard.Armed) return;
                if (_inbox.Count > 0) return;
                int count; string rh; Dictionary<string, string> rm;
                BuildDigest(out count, out rh, out rm);
                if (count < 0) return;
                string msg = "RT2H|1|tok=" + _token + "|" + count + "|" + rh;
                bool sent = false; try { sent = SnapP2P.SendRt(msg); } catch { }
                if (DateTime.UtcNow >= _digestLogAt)
                {
                    _digestLogAt = DateTime.UtcNow.AddSeconds(10);
                    GameBridge.Log("digest_tx n=" + count + " h=" + rh + " sent=" + (sent ? 1 : 0));
                }
            }
            catch { }
        }

        public static void OnRt2Digest(string line)
        {
            try
            {
                string[] q = (line ?? "").Split('|');
                if (q.Length < 5) return;
                if (P3Link.GuestActive) return;
                // d280: never reconcile against a captured vars/URD that does not belong to the current room scene.
                try { if (!GameBridge.IsEditSceneLoaded()) return; } catch { }
                if (!Rt2MsgGate(MsgTok(q), "rt2h", false)) return;
                if (_inbox.Count > 0) return;
                int gcnt; int.TryParse(q[3], out gcnt);
                string gh = q[4];
                int count; string rh; Dictionary<string, string> rm;
                BuildDigest(out count, out rh, out rm);
                if (count < 0) { if (DateTime.UtcNow >= _digestLogAt) { _digestLogAt = DateTime.UtcNow.AddSeconds(10); GameBridge.Log("digest_skip=no_urd"); } return; }
                if (count == gcnt && rh == gh)
                {
                    if (DateTime.UtcNow >= _digestLogAt)
                    {
                        _digestLogAt = DateTime.UtcNow.AddSeconds(10);
                        GameBridge.Log("digest_ok n=" + count + " h=" + rh);
                    }
                    return;
                }
                if (DateTime.UtcNow >= _digestLogAt)
                {
                    _digestLogAt = DateTime.UtcNow.AddSeconds(10);
                    GameBridge.Log("digest_diff hostN=" + count + " guestN=" + gcnt + " hostH=" + rh + " guestH=" + gh);
                }
                if (DateTime.UtcNow < _reconAt) return;
                _reconAt = DateTime.UtcNow.AddSeconds(6);
                var entries = new List<string>();
                foreach (var kv in rm) entries.Add(kv.Key + ":" + Fnv1a32Hex(kv.Value));
                entries.Sort(StringComparer.Ordinal);
                string preBase = "RT2Q|1|tok=" + _token + "|";
                var chunks = new List<List<string>>();
                var cur = new List<string>(); int curLen = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    string e = entries[i];
                    if (cur.Count > 0 && curLen + 1 + e.Length + 32 > 398) { chunks.Add(cur); cur = new List<string>(); curLen = 0; }
                    cur.Add(e); curLen += (cur.Count > 1 ? 1 : 0) + e.Length;
                }
                if (cur.Count > 0) chunks.Add(cur);
                if (chunks.Count == 0) chunks.Add(new List<string>());
                int okN = 0;
                for (int ci = 0; ci < chunks.Count; ci++)
                {
                    string msg = preBase + (ci + 1) + "/" + chunks.Count + "|" + string.Join(";", chunks[ci].ToArray());
                    try { if (SnapP2P.SendRt(msg)) okN++; } catch { }
                }
                GameBridge.Log("recon_tx n=" + entries.Count + " chunks=" + chunks.Count + " sent=" + okN);
            }
            catch { }
        }

        public static void OnRt2Query(string line)
        {
            try
            {
                string[] q = (line ?? "").Split('|');
                if (q.Length < 4) return;
                if (!P3Link.GuestActive) return;
                try { if (!GameBridge.IsEditSceneLoaded()) return; } catch { }
                if (!Rt2MsgGate(MsgTok(q), "rt2q", true)) return;
                string pt = q[3];
                int sl = pt.IndexOf('/');
                int part = 0, total = 0;
                if (sl <= 0) return;
                int.TryParse(pt.Substring(0, sl), out part);
                int.TryParse(pt.Substring(sl + 1), out total);
                if (part <= 0 || total <= 0) return;
                if (part == 1) { _hostQMap.Clear(); _hostQLast = 0; }
                _hostQTotal = total;
                _hostQLast = part;
                if (q.Length > 4 && !string.IsNullOrEmpty(q[4]))
                {
                    string[] es = q[4].Split(';');
                    for (int i = 0; i < es.Length; i++)
                    {
                        string e = es[i];
                        int c = e.LastIndexOf(':');
                        if (c <= 0 || c >= e.Length - 1) continue;
                        _hostQMap[e.Substring(0, c)] = e.Substring(c + 1);
                    }
                }
                if (part < total) return;
                if (_inbox.Count > 0) { _hostQMap.Clear(); _hostQTotal = 0; _hostQLast = 0; return; }
                int count; string rh; Dictionary<string, string> rm;
                BuildDigest(out count, out rh, out rm);
                if (count < 0) return;
                var mism = new List<string>();
                foreach (var kv in _hostQMap)
                {
                    string local;
                    if (!rm.TryGetValue(kv.Key, out local)) { mism.Add(kv.Key); continue; }
                    if (Fnv1a32Hex(local) != kv.Value) mism.Add(kv.Key);
                }
                foreach (var kv in rm) if (!_hostQMap.ContainsKey(kv.Key)) mism.Add(kv.Key);
                _hostQMap.Clear(); _hostQTotal = 0; _hostQLast = 0;
                if (mism.Count == 0) { GameBridge.Log("recon_diff n=0"); return; }
                mism.Sort(StringComparer.Ordinal);
                if (mism.Count > 150)
                {
                    GameBridge.Log("recon_diff_cap total=" + mism.Count + " cap=150");
                    mism.RemoveRange(150, mism.Count - 150);
                }
                string pre = "RT2M|1|tok=" + _token + "|";
                var chunks = new List<List<string>>();
                var cur = new List<string>(); int curLen = 0;
                for (int i = 0; i < mism.Count; i++)
                {
                    string id = mism[i];
                    if (cur.Count > 0 && curLen + 1 + id.Length + 32 > 398) { chunks.Add(cur); cur = new List<string>(); curLen = 0; }
                    cur.Add(id); curLen += (cur.Count > 1 ? 1 : 0) + id.Length;
                }
                if (cur.Count > 0) chunks.Add(cur);
                int okN = 0;
                for (int ci = 0; ci < chunks.Count; ci++)
                {
                    string msg = pre + (ci + 1) + "/" + chunks.Count + "|" + string.Join(";", chunks[ci].ToArray());
                    try { if (SnapP2P.SendRt(msg)) okN++; } catch { }
                }
                GameBridge.Log("recon_diff n=" + mism.Count + " chunks=" + chunks.Count + " sent=" + okN);
            }
            catch { }
        }

        public static void OnRt2Mismatch(string line)
        {
            try
            {
                string[] q = (line ?? "").Split('|');
                if (q.Length < 4) return;
                if (P3Link.GuestActive) return;
                try { if (!GameBridge.IsEditSceneLoaded()) return; } catch { }
                if (!Rt2MsgGate(MsgTok(q), "rt2m", false)) return;
                int sl = q[3].IndexOf('/');
                if (sl <= 0) return;
                int part = 0, total = 0;
                int.TryParse(q[3].Substring(0, sl), out part);
                int.TryParse(q[3].Substring(sl + 1), out total);
                if (part <= 0 || total <= 0) return;
                if (q.Length <= 4 || string.IsNullOrEmpty(q[4])) return;
                string[] ids = q[4].Split(';');
                object urd = HostUrd ?? GetCurrentUrd();
                object list = urd == null ? null : GameBridge.Prop(urd, "UserRoomItemPlacementDataList");
                int n = CountList(list);
                if (urd == null || n < 0)
                {
                    GameBridge.Log("recon_serve skip=no_urd part=" + part + "/" + total + " req=" + ids.Length);
                    return;
                }
                var plMap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (int li = 0; li < n; li++)
                {
                    object cand = ListItem(list, li);
                    string cid = IdOr(cand);
                    if (!string.IsNullOrEmpty(cid) && !plMap.ContainsKey(cid)) plMap[cid] = cand;
                }
                var cuMap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    object cl = GameBridge.Prop(urd, "UserCustomRoomItemDataList");
                    int cn = CountList(cl);
                    for (int ci = 0; ci < cn; ci++)
                    {
                        object it = ListItem(cl, ci);
                        string cid = IdOr2(it);
                        if (!string.IsNullOrEmpty(cid) && !cuMap.ContainsKey(cid)) cuMap[cid] = it;
                    }
                }
                catch { }
                int sent = 0;
                for (int ii = 0; ii < ids.Length; ii++)
                {
                    string id = ids[ii].Trim();
                    if (string.IsNullOrEmpty(id)) continue;
                    object pl = null;
                    plMap.TryGetValue(id, out pl);
                    if (pl != null)
                    {
                        object cust = null;
                        cuMap.TryGetValue(id, out cust);
                        string rec = CanonRecord(id, pl, CustDigestOf(cust));
                        string msg = "RT2S|1|tok=" + _token + "|set|" + rec;
                        try { if (SnapP2P.SendRt(msg)) sent++; } catch { }
                    }
                    else
                    {
                        string msg = "RT2S|1|tok=" + _token + "|del|" + id;
                        try { if (SnapP2P.SendRt(msg)) sent++; } catch { }
                    }
                }
                GameBridge.Log("recon_serve part=" + part + "/" + total + " req=" + ids.Length + " sent=" + sent);
            }
            catch { }
        }

        private static object FindUrdData(string id)
        {
            try
            {
                object urd = HostUrd ?? GetCurrentUrd();
                object list = urd == null ? null : GameBridge.Prop(urd, "UserRoomItemPlacementDataList");
                int n = CountList(list);
                for (int i = 0; i < n; i++)
                {
                    object pl = ListItem(list, i);
                    if (string.Equals(IdOr(pl), id, StringComparison.OrdinalIgnoreCase)) return pl;
                }
            }
            catch { }
            return null;
        }

        public static void OnRt2State(string line)
        {
            try
            {
                string[] q = (line ?? "").Split('|');
                if (q.Length < 5) return;
                if (!P3Link.GuestActive) return;
                try { if (!GameBridge.IsEditSceneLoaded()) return; } catch { }
                if (!Rt2MsgGate(MsgTok(q), "rt2s", true)) return;
                string op = q[3];
                if (op == "set")
                {
                    string rec = string.Join("|", q, 4, q.Length - 4);
                    bool ok = ApplyStateRecord(rec);
                    GameBridge.Log("state_apply ok=" + (ok ? 1 : 0) + " rec=" + (rec.Length > 160 ? rec.Substring(0, 160) : rec));
                }
                else if (op == "del")
                {
                    string id = q[4];
                    if (string.IsNullOrEmpty(id)) return;
                    bool ok = false;
                    if (FindHandlerById(id) != null || FindUrdData(id) != null)
                    {
                        bool pa = _applying;
                        _applying = true;
                        try { ok = ApplySingleDel(id, "-"); } catch { }
                        finally { _applying = pa; }
                    }
                    else
                    {
                        // d280: idempotent delete - already absent -> success (also sweep orphan custom/tracking).
                        try { RemoveCustomEntries(id); ClearDelTracking(id); } catch { }
                        ok = true;
                    }
                    GameBridge.Log("state_del id=" + id + " ok=" + (ok ? 1 : 0));
                }
            }
            catch { }
        }

        public static void OnRt2CustomReq(string line)
        {
            try
            {
                string[] q = (line ?? "").Split('|');
                if (q.Length < 4) return;
                if (P3Link.GuestActive) return;
                try { if (!GameBridge.IsEditSceneLoaded()) return; } catch { }
                if (!Rt2MsgGate(MsgTok(q), "rt2r", false)) return;
                string id = q[3];
                if (string.IsNullOrEmpty(id)) return;
                _rt2cVer.Remove(id);
                _rt2cSentAt.Remove(id);
                object urd = HostUrd ?? GetCurrentUrd();
                object cust = FindCustomIn(urd, id);
                if (cust == null) cust = FindCustomIn(GetCurrentUrd(), id);
                bool sent = false;
                if (cust != null)
                {
                    try { sent = SendCustomCandidate(id, cust); } catch { }
                }
                GameBridge.Log("rt2c_req id=" + id + " sent=" + (sent ? 1 : 0));
            }
            catch { }
        }

        private static bool ApplyStateRecord(string rec)
        {
            try
            {
                string[] f = (rec ?? "").Split('|');
                if (f.Length < 10) return false;
                string id = f[0];
                if (string.IsNullOrEmpty(id)) return false;
                if (IsLocked(id)) { GameBridge.Log("state_apply id=" + id + " skip=locked"); return false; }
                object pl = FindUrdData(id);
                if (pl == null)
                {
                    // d280: digest/recon RT2S set for an id the receiver does not have (missed add / reconnect /
                    // host added before snapshot) used to dead-end with skip=no_data forever. Create it now.
                    bool created = CreatePlacementFromStateRecord(id, f);
                    if (!created) GameBridge.Log("state_apply id=" + id + " skip=no_data");
                    return created;
                }
                try
                {
                    if (UnityEngine.Input.GetMouseButton(0))
                    {
                        string selNow = CurrentSelId();
                        if (!string.IsNullOrEmpty(selNow) && string.Equals(selNow, id, StringComparison.OrdinalIgnoreCase))
                        {
                            GameBridge.Log("state_apply id=" + id + " skip=dragging");
                            return false;
                        }
                    }
                }
                catch { }
                string curParentNow = "";
                try { curParentNow = StrId(GameBridge.Prop(pl, "ParentRoomItemPlacementId")) ?? ""; } catch { }
                string curZoneNow = "";
                try { curZoneNow = StrId(GameBridge.Prop(pl, "RoomPlaceZoneId")) ?? ""; } catch { }
                string recParentNow = f[2] ?? "";
                bool parentChanged = !string.Equals(curParentNow, recParentNow, StringComparison.OrdinalIgnoreCase);
                string oldPend = null; _pendingAttach.TryGetValue(id, out oldPend);
                bool samePend = oldPend != null && string.Equals(oldPend, recParentNow, StringComparison.OrdinalIgnoreCase);
                DateTime oldPendAt = DateTime.MinValue; _pendingAttachAt.TryGetValue(id, out oldPendAt);
                _pendingAttach.Remove(id); _pendingAttachAt.Remove(id);
                _attachTries.Remove(id);
                if (parentChanged)
                {
                    _attachSince.Remove(id);
                    _attachRestored.Remove(id);
                    _attachRebuilt.Remove(id);
                }
                bool prevApply = _applying, prevRemote = _remoteApply;
                _applying = true; _remoteApply = true;
                bool okAll = true;
                try
                {
                    int wantItem;
                    if (int.TryParse(f[1], out wantItem))
                    {
                        try
                        {
                            Type rit = GameBridge.T("RoomItemId");
                            if (rit != null)
                            {
                                object rid = Activator.CreateInstance(rit, new object[] { wantItem });
                                bool iok = GameBridge.SetProp(pl, "RoomItemId", rid);
                                if (!iok)
                                {
                                    var bf = pl.GetType().GetField("<RoomItemId>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    if (bf != null) { bf.SetValue(pl, rid); iok = true; }
                                }
                                if (!iok) okAll = false;
                            }
                        }
                        catch { okAll = false; }
                    }
                    try
                    {
                        if (string.IsNullOrEmpty(f[2]))
                        {
                            var pbf = pl.GetType().GetField("<ParentRoomItemPlacementId>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (pbf != null) pbf.SetValue(pl, null);
                            else { try { GameBridge.SetProp(pl, "ParentRoomItemPlacementId", null); } catch { } }
                        }
                        else
                        {
                            object pid = MakePlacementId(f[2]);
                            bool pok = pid != null && GameBridge.SetProp(pl, "ParentRoomItemPlacementId", pid);
                            if (!pok) okAll = false;
                        }
                    }
                    catch { }
                    try
                    {
                        if (string.IsNullOrEmpty(f[3]))
                        {
                            var zbf = pl.GetType().GetField("<RoomPlaceZoneId>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (zbf != null) { try { zbf.SetValue(pl, null); } catch { } }
                            else { try { GameBridge.SetProp(pl, "RoomPlaceZoneId", null); } catch { } }
                        }
                        else { bool zok = false; try { zok = SetIdField(pl, "RoomPlaceZoneId", f[3]); } catch { } if (!zok) okAll = false; }
                    }
                    catch { }
                    float[] pp = new float[3]; bool posOk = false;
                    try
                    {
                        string[] xs = f[4].Split(',');
                        if (xs.Length == 3 && TryF(xs[0], out pp[0]) && TryF(xs[1], out pp[1]) && TryF(xs[2], out pp[2]))
                        {
                            posOk = SetNullableVector3(pl, "PlacedPosition", pp[0], pp[1], pp[2]);
                            if (!posOk) okAll = false;
                        }
                    }
                    catch { okAll = false; }
                    if (f[4] != "bad" && !posOk) okAll = false;
                    float rotV = 0f; bool rotOk = TryF(f[5], out rotV);
                    if (rotOk) { try { if (!GameBridge.SetProp(pl, "PlacedRotation", rotV)) okAll = false; } catch { okAll = false; } }
                    float? nv = ParseOptF(f[6]);
                    if (!SetNullableF(pl, "VerticalOffset", nv)) okAll = false;
                    float? ns = ParseOptF(f[7]);
                    if (!SetNullableF(pl, "Scale", ns)) okAll = false;
                    float? nr = ParseOptF(f[8]);
                    if (!SetNullableF(pl, "RotationSpeed", nr)) okAll = false;
                    try
                    {
                        object cust = FindCustomIn(HostUrd ?? GetCurrentUrd(), id);
                        string lh = CustDigestOf(cust);
                        if (!string.Equals(lh, f[9], StringComparison.OrdinalIgnoreCase))
                        {
                            _rt2cApplied.Remove(id);
                            bool clearedLocal = false;
                            if (f[9] == "-" && cust != null)
                            {
                                try
                                {
                                    object oldMatsC = GameBridge.Prop(cust, "CustomMaterialData");
                                    int mcnt = CountList(oldMatsC);
                                    if (mcnt > 0)
                                    {
                                        Type mtC = GameBridge.T("SetMaterialRoomItemData");
                                        var defItems = new List<object>();
                                        for (int di = 0; di < mcnt; di++)
                                        {
                                            object dm = MakeMaterialData(false, 0, 0f, 0f, 0f, 0f, 0f, "", "");
                                            if (dm != null) defItems.Add(dm);
                                        }
                                        object elC = defItems.Count > 0 ? NewListOf(mtC, defItems, oldMatsC.GetType()) : null;
                                        bool wc = false;
                                        if (elC != null)
                                        {
                                            try { wc = GameBridge.SetProp(cust, "CustomMaterialData", elC); } catch { }
                                            if (!wc)
                                            {
                                                var bfc = cust.GetType().GetField("<CustomMaterialData>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                                if (bfc != null) { try { bfc.SetValue(cust, elC); wc = true; } catch { } }
                                            }
                                        }
                                        bool apc = false;
                                        if (wc) { try { apc = CallApplyToUrdCustom(HostUrd ?? GetCurrentUrd(), cust); } catch { } }
                                        clearedLocal = wc && defItems.Count == mcnt;
                                        GameBridge.Log("cust_clear_local id=" + id + " n=" + defItems.Count + "/" + mcnt + " w=" + (wc ? 1 : 0) + " urd=" + (apc ? 1 : 0));
                                    }
                                    else clearedLocal = true;
                                }
                                catch { }
                            }
                            if (clearedLocal)
                            {
                                _rt2cApplied.Remove(id);
                                bool firedD = false;
                                try { firedD = ApplyCustDirect(id, cust); } catch { }
                                GameBridge.Log("cust_clear_apply id=" + id + " fired=" + (firedD ? 1 : 0));
                            }
                            else
                            {
                                DateTime lastReq;
                                if (!_customReqAt.TryGetValue(id, out lastReq) || (DateTime.UtcNow - lastReq).TotalSeconds > 30.0)
                                {
                                    _customReqAt[id] = DateTime.UtcNow;
                                    try { SnapP2P.SendRt("RT2R|1|tok=" + _token + "|" + id); } catch { }
                                    GameBridge.Log("rt2c_req id=" + id + " local=" + lh + " host=" + f[9]);
                                }
                            }
                        }
                    }
                    catch { }
                    try
                    {
                        bool parentAttached = false;
                        object h = FindHandlerById(id);
                        if (h == null)
                        {
                            GameBridge.Log("state_apply id=" + id + " handler=0");
                            DateTime lastR;
                            if (!_stateRestoreAt.TryGetValue(id, out lastR) || (DateTime.UtcNow - lastR).TotalSeconds > 10.0)
                            {
                                _stateRestoreAt[id] = DateTime.UtcNow;
                                _rt2cApplied.Remove(id);
                                try { bool rv = RestoreOneVisual(pl, id); GameBridge.Log("state_restore_visual id=" + id + " ok=" + (rv ? 1 : 0)); } catch { }
                            }
                            else GameBridge.Log("state_restore_wait id=" + id);
                        }
                        if (h != null)
                        {
                            object hd = GameBridge.Prop(h, "UserRoomItemPlacementData");
                            if (hd != null)
                            {
                                // d280: relink handler 0xC8 to the URD entry before touching the transform;
                                // UpdateRotation(float) would clone a detached data object, so use data field + 0-arg UpdateRotation().
                                RelinkHandlerData(h, pl);
                                hd = pl;
                                try { if (!string.IsNullOrEmpty(f[3]) && !string.Equals(curZoneNow, f[3], StringComparison.OrdinalIgnoreCase)) ApplyHandlerZoneInfo(h, f[3]); } catch { }
                                if (posOk) { try { Invoke(h, "UpdatePosition"); } catch { } }
                                try { Invoke(h, "UpdateRotation"); } catch { }
                                if (string.IsNullOrEmpty(f[2]))
                                {
                                    object hz = GameBridge.Prop(hd, "RoomPlaceZoneId");
                                    object zpt = null;
                                    try { zpt = InvokeRet(h, "GetRoomItemParentTransform", hz); } catch { }
                                    var c = h as UnityEngine.Component;
                                    var tr = c == null ? null : c.transform;
                                    UnityEngine.Transform zt = zpt as UnityEngine.Transform;
                                    if (zt != null && tr != null)
                                    {
                                        bool samePar = false;
                                        try
                                        {
                                            var curPar = tr.parent;
                                            if (curPar != null)
                                            {
                                                IntPtr pa = PtrOf(curPar), pb = PtrOf(zt);
                                                samePar = pa != IntPtr.Zero && pa == pb;
                                            }
                                        }
                                        catch { }
                                        if (!samePar)
                                        {
                                            string wasP = "-";
                                            try { wasP = tr.parent != null ? (tr.parent.name ?? "-") : "-"; } catch { }
                                            bool spz = false;
                                            try { spz = Invoke2(h, "SetParentAsync", zt, Il2CppSystem.Threading.CancellationToken.None); } catch { }
                                            if (!spz) { try { tr.SetParent(zt, true); spz = true; } catch { } }
                                            try { Invoke(h, "UpdatePosition"); } catch { }
                                            GameBridge.Log("state_detach id=" + id + " parent_was=" + wasP + " via=zone ok=" + (spz ? 1 : 0));
                                        }
                                    }
                                    else
                                    {
                                        GameBridge.Log("state_detach_skip id=" + id + " reason=no_zone_parent");
                                    }
                                }
                                else
                                {
                                    object ph = FindParentHandlerById(f[2]);
                                    if (ph != null && HandlerInitialized(ph))
                                    {
                                        object pdata = GameBridge.Prop(ph, "UserRoomItemPlacementData");
                                        object pidObj = pdata == null ? null : GameBridge.Prop(pdata, "RoomItemPlacementId");
                                        var pComp = ph as UnityEngine.Component;
                                        var pt = pComp == null ? null : pComp.transform;
                                        if (pidObj != null)
                                        {
                                            try { Invoke(hd, "UpdateParentPlacementId", pidObj); } catch { }
                                            if (pt != null)
                                            {
                                                bool sp = false;
                                                try { sp = Invoke2(h, "SetParentAsync", pt, Il2CppSystem.Threading.CancellationToken.None); } catch { }
                                                if (sp) { parentAttached = true; GameBridge.Log("state_attach id=" + id + " parent=" + f[2]); }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        if (!string.IsNullOrEmpty(f[2]) && !parentAttached)
                        {
                            _pendingAttach[id] = f[2];
                            _pendingAttachAt[id] = (samePend && oldPendAt != DateTime.MinValue) ? oldPendAt : DateTime.UtcNow;
                            GameBridge.Log("state_attach_wait id=" + id + " parent=" + f[2] + " h=" + (h != null ? 1 : 0));
                        }
                        if (posOk)
                        {
                            float rr = rotOk ? NormDeg(rotV) : 0f;
                            _moveCache[id] = new[] { pp[0], pp[1], pp[2], rr };
                            _lastApplied[id] = new[] { pp[0], pp[1], pp[2], rr };
                        }
                        NumBaselineSet(id, pl);
                    }
                    catch { }
                    GameBridge.Log("state_rec id=" + id + " ok=" + (okAll ? 1 : 0));
                }
                finally { _applying = prevApply; _remoteApply = prevRemote; }
                return okAll;
            }
            catch { return false; }
        }

        /// <summary>d280: RT2S set for an id not present in the local URD -> create the placement (missing add /
        /// late join / host added before snapshot). Requests the custom data via RT2R when the record has a hash.</summary>
        private static bool CreatePlacementFromStateRecord(string id, string[] f)
        {
            try
            {
                string item = f.Length > 1 ? (f[1] ?? "") : "";
                string parent = f.Length > 2 ? (f[2] ?? "") : "";
                string zone = f.Length > 3 ? (f[3] ?? "") : "";
                string posS = f.Length > 4 ? (f[4] ?? "") : "";
                float x = 0, y = 0, z = 0, rot = 0;
                bool posOk = false;
                try
                {
                    string[] xs = posS.Split(',');
                    if (xs.Length == 3) posOk = TryF(xs[0], out x) && TryF(xs[1], out y) && TryF(xs[2], out z);
                }
                catch { }
                if (!posOk) { GameBridge.Log("state_create id=" + id + " skip=no_pos pos=" + posS); return false; }
                try { TryF(f.Length > 5 ? f[5] : "0", out rot); } catch { }
                float? nv = ParseOptF(f.Length > 6 ? f[6] : "");
                float? ns = ParseOptF(f.Length > 7 ? f[7] : "");
                float? nr = ParseOptF(f.Length > 8 ? f[8] : "");
                string custH = f.Length > 9 ? (f[9] ?? "-") : "-";
                bool prevApply = _applying, prevRemote = _remoteApply;
                _applying = true; _remoteApply = true;
                bool aok = false;
                try
                {
                    aok = ApplySingleAdd(id, item, string.IsNullOrEmpty(zone) ? "-" : zone,
                        string.IsNullOrEmpty(parent) ? "-" : parent, "state", x, y, z, rot, nv, ns, nr);
                }
                catch (Exception e) { GameBridge.Log("state_create id=" + id + " err=" + e.GetType().Name); }
                finally { _applying = prevApply; _remoteApply = prevRemote; }
                GameBridge.Log("state_create id=" + id + " ok=" + (aok ? 1 : 0) + " item=" + item +
                    " parent=" + (string.IsNullOrEmpty(parent) ? "-" : parent) + " zone=" + (string.IsNullOrEmpty(zone) ? "-" : zone) +
                    " pos=" + N(x) + "," + N(y) + "," + N(z) + " rot=" + N(rot) + " cust=" + custH);
                if (aok)
                {
                    _moveCache[id] = new[] { x, y, z, NormDeg(rot) };
                    _lastApplied[id] = new[] { x, y, z, NormDeg(rot) };
                    try { object d2 = FindUrdData(id); if (d2 != null) NumBaselineSet(id, d2); } catch { }
                    try
                    {
                        object cust = FindCustomIn(HostUrd ?? GetCurrentUrd(), id);
                        string lh = CustDigestOf(cust);
                        if (!string.Equals(lh, custH, StringComparison.OrdinalIgnoreCase) && custH != "-")
                        {
                            DateTime lastReq;
                            if (!_customReqAt.TryGetValue(id, out lastReq) || (DateTime.UtcNow - lastReq).TotalSeconds > 5.0)
                            {
                                _customReqAt[id] = DateTime.UtcNow;
                                try { SnapP2P.SendRt("RT2R|1|tok=" + _token + "|" + id); } catch { }
                                GameBridge.Log("rt2c_req id=" + id + " via=state_create local=" + lh + " host=" + custH);
                            }
                        }
                    }
                    catch { }
                }
                return aok;
            }
            catch (Exception e) { GameBridge.Log("state_create id=" + id + " err=" + e.GetType().Name); return false; }
        }

        private static void TrackPending(uint mid, string line, string op)
        {
            try
            {
                if (mid == 0) return;
                if (_pendAck.Count >= 32)
                {
                    uint oldKey = 0; DateTime old = DateTime.MaxValue;
                    foreach (var kv in _pendAck) { if (kv.Value.at < old) { old = kv.Value.at; oldKey = kv.Key; } }
                    if (oldKey != 0) _pendAck.Remove(oldKey);
                    GameBridge.Log("op_retry_drop n=" + _pendAck.Count);
                }
                _pendAck[mid] = new Pend { line = line, op = op, at = DateTime.UtcNow, tries = 0 };
            }
            catch { }
        }

        private static void RetryTick()
        {
            try
            {
                if (_pendAck.Count == 0) return;
                var now = DateTime.UtcNow;
                var keys = new List<uint>(_pendAck.Keys);
                int resend = 0;
                for (int i = 0; i < keys.Count; i++)
                {
                    uint k = keys[i];
                    if (!_pendAck.ContainsKey(k)) continue;
                    var pe = _pendAck[k];
                    double age = (now - pe.at).TotalSeconds;
                    if (pe.tries < 3 && age >= 1.5)
                    {
                        var np = pe; np.tries = pe.tries + 1; np.at = now; _pendAck[k] = np;
                        bool ok = false;
                        try { ok = SnapP2P.SendRt(pe.line); } catch { }
                        GameBridge.Log("op_retry n=" + np.tries + " mid=" + k + " op=" + pe.op + " ok=" + (ok ? 1 : 0));
                        GameBridge.Log("retry_send mid=" + k + " try=" + np.tries + " via=tick ok=" + (ok ? 1 : 0));
                        resend++;
                    }
                    else if (pe.tries >= 3 && age >= 3.0)
                    {
                        bool peer = PeerConnected;
                        GameBridge.Log("op_retry_fail mid=" + k + " op=" + pe.op + " peer=" + (peer ? 1 : 0) + (peer ? "" : " quiet=1"));
                        _pendAck.Remove(k);
                    }
                }
                if (resend > 1) GameBridge.Log("rt2b_retry n=" + resend + " ok=1");
            }
            catch { }
        }

        private static void TickVisualVerify()
        {
            if (!_pvActive) return;
            try
            {
                double el = (DateTime.UtcNow - _pvAt).TotalSeconds;
                int stage = el >= 3.0 ? 3 : (el >= 1.0 ? 2 : (el >= 0.3 ? 1 : 0));
                if (stage <= 0) return;
                if (stage <= _pvTry) return;
                _pvTry = stage;
                object h = FindHandlerById(_pvNewId);
                if (h != null)
                {
                    EnsureHandlerInit(h, _pvNewId);
                    DoDictAdd(_pvNewId);
                    string gn = "-";
                    try { var c = h as UnityEngine.Component; if (c != null && c.gameObject != null) gn = c.gameObject.name ?? "-"; } catch { }
                    GameBridge.Log("add_visual_verify t=" + stage + " found=1 go=" + gn);
                    AddInteractiveLog("post", _pvNewId);
                    _pvActive = false;
                    return;
                }
                GameBridge.Log("add_visual_verify t=" + stage + " found=0");
                if (stage >= 3)
                {
                    _pvActive = false;
                }
            }
            catch { _pvActive = false; }
        }

        public static void Tick()
        {
            try { RoomPreviewMod.SimSeqTick(); } catch { }
            SessionGate.Watchdog();
            if (Rebuilding && _rebuildAt != DateTime.MinValue && (DateTime.UtcNow - _rebuildAt).TotalSeconds > 10)
            {
                int heldS = (int)(DateTime.UtcNow - _rebuildAt).TotalSeconds;
                Rebuilding = false;
                _rebuildAt = DateTime.MinValue;
                GameBridge.Log("rebuilding=timeout_reset held_s=" + heldS);
            }
            Ensure();
            if (!SessionGate.Active)
            {
                _remoteApply = false;
                return;
            }
            try { HostUrdTick(); } catch { }
            if (DateTime.UtcNow >= _syncLogAt)
            {
                _syncLogAt = DateTime.UtcNow.AddSeconds(5);
                bool armed = HostUrd != null && !string.IsNullOrEmpty(_peerToken) && _peerToken != "0";
                string st = armed ? "armed" : "idle";
                if (st != _lastSyncState)
                {
                    _lastSyncState = st;
                    GameBridge.Log("sync_state=" + st);
                }
                if (_rxN - _apN > 0) GameBridge.Log("rx_gap n=" + (_rxN - _apN));
                GameBridge.Log("sync_tx sent=" + _txN + " recv=" + _rxN + " recv_real=" + _rxReal + " recv_sim=" + _rxSim + " applied=" + _apN +
                    " dropped=" + _dpN + " tok=" + Token4 + " peer=" + PeerToken4 +
                    " peer_hash=" + SnapP2P.SyncPeerHash8 + " self_hash=" + SnapP2P.SelfHash8 +
                    " hosturd=" + HostUrdCount() + " armed=" + (HostUrd != null && !NeedPeerToken ? 1 : 0) +
                    " role=" + (P3Link.GuestActive ? "guest" : "host"));
            }
            try { SaveFileGuard.GuardTick(); } catch { }
            PumpPendingAdd();
            try
            {
                if (_pendingAttach.Count > 0)
                {
                    List<string> doneA = null;
                    foreach (var kv in _pendingAttach)
                    {
                        object phq = FindParentHandlerById(kv.Value);
                        if (phq != null && HandlerInitialized(phq)) (doneA ?? (doneA = new List<string>())).Add(kv.Key);
                    }
                    try
                    {
                        List<string> late = null;
                        foreach (var kv in _pendingAttachAt)
                            if ((DateTime.UtcNow - kv.Value).TotalSeconds > 5.0) (late ?? (late = new List<string>())).Add(kv.Key);
                        if (late != null)
                        {
                            string lastLid = "-"; int nNew = 0;
                            for (int li = 0; li < late.Count; li++)
                            {
                                string lid = late[li];
                                if (_attachRebuilt.Contains(lid)) continue;
                                _attachRebuilt.Add(lid);
                                lastLid = lid; nNew++;
                            }
                            if (nNew > 0)
                            {
                                bool rok = false; string rd = null;
                                try { rok = GameBridge.RestoreItemsFromUrd(HostUrd, out rd, out _); } catch { }
                                GameBridge.Log("attach_rebuild id=" + lastLid + " n=" + nNew + " ok=" + (rok ? 1 : 0));
                                TryAttachPendingAfterRebuild("attach_rebuild");
                            }
                        }
                    }
                    catch { }
                    if (doneA != null)
                        for (int ai = 0; ai < doneA.Count; ai++)
                        {
                            string cid = doneA[ai];
                            string pidStr = _pendingAttach[cid];
                            bool applied = false;
                            try
                            {
                                object ph = FindParentHandlerById(pidStr);
                                object pdata = ph == null ? null : GameBridge.Prop(ph, "UserRoomItemPlacementData");
                                object pidObj = pdata == null ? null : GameBridge.Prop(pdata, "RoomItemPlacementId");
                                object ch = FindHandlerById(cid);
                                object cdata = ch == null ? null : GameBridge.Prop(ch, "UserRoomItemPlacementData");
                                if (ch != null && cdata != null && pidObj != null)
                                {
                                    // d280: use the URD data object (handler data may be a clone) + relink.
                                    object urdC = null; try { urdC = FindUrdData(cid); } catch { }
                                    if (urdC != null) { cdata = urdC; RelinkHandlerData(ch, urdC); }
                                    string curParent = StrId(GameBridge.Prop(cdata, "ParentRoomItemPlacementId")) ?? "";
                                    if (!string.Equals(curParent, pidStr, StringComparison.OrdinalIgnoreCase))
                                    {
                                        _pendingAttach.Remove(cid);
                                        _pendingAttachAt.Remove(cid);
                                        _attachTries.Remove(cid);
                                        _attachSince.Remove(cid);
                                        GameBridge.Log("attach_stale id=" + cid + " want=" + pidStr + " cur=" + (curParent == "" ? "-" : curParent));
                                        continue;
                                    }
                                    Invoke(cdata, "UpdateParentPlacementId", pidObj);
                                    var pComp = ph as UnityEngine.Component;
                                    var pt = pComp != null ? pComp.transform : null;
                                    bool sp = false;
                                    if (pt != null)
                                    {
                                        try { sp = Invoke2(ch, "SetParentAsync", pt, Il2CppSystem.Threading.CancellationToken.None); } catch { }
                                        if (sp) GameBridge.Log("attach_setparent id=" + cid + " parent=" + pidStr);
                                        else LogAttachSkip(cid, _invoke2Err == "no_method" ? "no_method" : "invoke_fail", _invoke2Err);
                                    }
                                    else LogAttachSkip(cid, "no_pt", "-");
                                    if (sp)
                                    {
                                        Invoke(ch, "UpdatePosition");
                                        try { Invoke(ch, "UpdateRotation"); } catch { }
                                        applied = true;
                                        GameBridge.Log("attach_apply id=" + cid + " parent=" + pidStr);
                                    }
                                }
                                else if (ch == null && cdata == null && !_attachRestored.Contains(cid))
                                {
                                    _attachRestored.Add(cid);
                                    object src = FindHandlerDataCached(cid) ?? FindHandlerDataScan(cid);
                                    bool rvA = false;
                                    try { rvA = RestoreOneVisual(src, cid); } catch { }
                                    GameBridge.Log("attach_restore id=" + cid + " ok=" + (rvA ? 1 : 0) + " src=" + (src != null ? 1 : 0));
                                }
                            }
                            catch { }
                            if (applied)
                            {
                                _pendingAttach.Remove(cid);
                                _pendingAttachAt.Remove(cid);
                                _attachTries.Remove(cid);
                                _attachSince.Remove(cid);
                                _attachRestored.Remove(cid);
                                GameBridge.Log("attach_ok id=" + cid);
                            }
                            else
                            {
                                DateTime sinceA;
                                if (!_attachSince.TryGetValue(cid, out sinceA)) { sinceA = DateTime.UtcNow; _attachSince[cid] = sinceA; }
                                double ageS = (DateTime.UtcNow - sinceA).TotalSeconds;
                                if (ageS >= 30.0)
                                {
                                    _pendingAttach.Remove(cid);
                                    _pendingAttachAt.Remove(cid);
                                    _attachTries.Remove(cid);
                                    _attachSince.Remove(cid);
                                    _attachRestored.Remove(cid);
                                    GameBridge.Log("attach_giveup id=" + cid + " parent=" + pidStr + " age_s=" + (int)ageS);
                                }
                            }
                    List<string> missA = null;
                    foreach (var kv in _pendingAttach)
                    {
                        if (doneA != null && doneA.Contains(kv.Key)) continue;
                        object pm = FindParentHandlerById(kv.Value);
                        if (pm != null && HandlerInitialized(pm)) continue;
                        (missA ?? (missA = new List<string>())).Add(kv.Key);
                    }
                    if (missA != null)
                        for (int mi = 0; mi < missA.Count; mi++)
                        {
                            string mid2 = missA[mi];
                            string pidM;
                            if (!_pendingAttach.TryGetValue(mid2, out pidM)) continue;
                            DateTime sinceM;
                            if (!_attachSince.TryGetValue(mid2, out sinceM)) { sinceM = DateTime.UtcNow; _attachSince[mid2] = sinceM; }
                            double ageM = (DateTime.UtcNow - sinceM).TotalSeconds;
                            if (ageM >= 30.0)
                            {
                                _pendingAttach.Remove(mid2);
                                _pendingAttachAt.Remove(mid2);
                                _attachTries.Remove(mid2);
                                _attachSince.Remove(mid2);
                                _attachRestored.Remove(mid2);
                                GameBridge.Log("attach_giveup id=" + mid2 + " parent=" + pidM + " age_s=" + (int)ageM + " why=no_parent");
                            }
                        }
                }
            }
            }
            catch { }
            PumpVisualCheck();
            TickVisualVerify();
            var swW = System.Diagnostics.Stopwatch.StartNew();
            MoveWatch();
            swW.Stop();
            NoteSec("watch", swW.Elapsed.TotalMilliseconds);
            RetryTick();
            try
            {
                if (_pendingOps.Count > 0)
                {
                    bool g = false;
                    try { g = P20.EnterGateNow(); } catch { g = true; }
                    if (g)
                    {
                        var copy = _pendingOps.ToArray();
                        _pendingOps.Clear();
                        GameBridge.Log("op_flush n=" + copy.Length);
                        for (int i = 0; i < copy.Length; i++) { try { Apply(copy[i]); } catch { } }
                    }
                }
            }
            catch { }
            try
            {
                if (_batchAt != DateTime.MinValue && (DateTime.UtcNow - _batchAt).TotalMilliseconds >= 100) FlushBatch();
            }
            catch { }
            BadgeTick();
            if (!GameBridge.IsEditSceneLoaded())
            {
                while (_inbox.Count > 200) { try { _inbox.Dequeue(); } catch { break; } GameBridge.Log("inbox_drop n=1"); }
                if (_inbox.Count > 0 && DateTime.UtcNow >= _inboxHoldAt)
                {
                    _inboxHoldAt = DateTime.UtcNow.AddSeconds(5);
                    GameBridge.Log("inbox_hold n=" + _inbox.Count);
                }
                _remoteApply = false;
                return;
            }
            RetryLocalTick();
            Rt2cVerifyTick();
            Rt2cRecheckTick();
            NumericWatch();
            DigestTick();
            ResendPending();
            DetectAddDel();
            int n = 0;
            while (_inbox.Count > 0 && n < 32)
            {
                n++;
                string s = _inbox.Dequeue();
                try { Apply(s); } catch (Exception e) { _remoteApply = false; GameBridge.Log("p4_apply fail err=" + e.GetType().Name); }
            }
        }

        /// <summary>SP9-d41: local add/del/custom -> factory command, then broadcast op packet.</summary>
        public static bool SendOp(string op, string placementId, object request)
        {
            try
            {
                string v = TryCommand(op, request, placementId);
                if (v == null) { GameBridge.Log("p4_todo op=" + op + " id=" + placementId); return false; }
                uint mid = ++_msgId;
                string msg = Proto + "|" + (++_seq) + "|" +
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "|" + _token + "|" +
                    op + "|" + placementId + "|" + mid;
                _pendingAt[mid] = DateTime.UtcNow.AddMilliseconds(200);
                _pendingMsg[mid] = msg;
                _pendingTries[mid] = 0;
                SnapP2P.SendRt(msg);
                if (op == "add")
                    GameBridge.Log("p4_send op=add id=" + placementId + " seq=" + _seq);
                else if (op == "del")
                    GameBridge.Log("p4_send op=del id=" + placementId + " seq=" + _seq);
                else
                    GameBridge.Log("p4_send op=custom id=" + placementId + " seq=" + _seq);
                return true;
            }
            catch { return false; }
        }

        private static readonly HashSet<string> _knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, UnityEngine.GameObject> _cloneGo = new Dictionary<string, UnityEngine.GameObject>();
        private static bool _pvActive;
        private static string _pvNewId;
        private static string _pvItem;
        private static DateTime _pvAt = DateTime.MinValue;
        private static int _pvTry;
        private struct Pend { public string line; public string op; public DateTime at; public int tries; public int fails; }
        private static readonly Dictionary<uint, Pend> _pendAck = new Dictionary<uint, Pend>();
        private static object _factory;
        private static object _container;
        private static readonly Dictionary<string, float[]> _moveCache = new Dictionary<string, float[]>();
        private static readonly Dictionary<string, DateTime> _moveLastAt = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> _moveDirty = new Dictionary<string, DateTime>();
        private static DateTime _moveScanAt = DateTime.MinValue;
        private static DateTime _mvLogAt = DateTime.MinValue;
        private static readonly Dictionary<string, DateTime> _posLogAt = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> _posBadUntil = new Dictionary<string, DateTime>();
        private static readonly HashSet<long> _posViaLogged = new HashSet<long>();

        private static void LogPosErr(string id, string msg)
        {
            try
            {
                DateTime at;
                if (_posLogAt.TryGetValue(id, out at) && DateTime.UtcNow < at) return;
                _posLogAt[id] = DateTime.UtcNow.AddSeconds(10);
                GameBridge.Log(msg);
            }
            catch { }
        }
        private static readonly Dictionary<string, float[]> _lastApplied = new Dictionary<string, float[]>();
        private static DateTime _rebuildAt = DateTime.MinValue;
        private static DateTime _moveSrcAt = DateTime.MinValue;
        private static DateTime _rt2cAt = DateTime.MinValue;
        private static readonly Dictionary<string, int> _rt2cVer = new Dictionary<string, int>();
        private static DateTime _customSrcAt = DateTime.MinValue;
        private static DateTime _customNoneAt = DateTime.MinValue;
        private static bool _customSceneSeen;
        private static readonly List<string> _batch = new List<string>();
        private static readonly List<string> _pendingOps = new List<string>();
        private static DateTime _batchAt = DateTime.MinValue;
        private static int _moveSkip;
        private static readonly HashSet<string> _lockedIds = new HashSet<string>();
        private static DateTime _diffAt = DateTime.MinValue;

        private static void AddUrdPlacementIds(HashSet<string> set)
        {
            try
            {
                object hu = HostUrd ?? GetCurrentUrd();
                object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                int n = CountList(list);
                for (int i = 0; i < n; i++)
                {
                    string id = IdOr(ListItem(list, i));
                    if (!string.IsNullOrEmpty(id)) set.Add(id);
                }
            }
            catch { }
        }

        /// <summary>SP9-d43: handler set diff -> local add/del sends through the factory.</summary>
        private static void DetectAddDel()
        {
            try
            {
                if (DateTime.UtcNow < _diffAt) return;
                _diffAt = DateTime.UtcNow.AddMilliseconds(1000);
                RefreshHandlers();
                var now = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _handlers.Count; i++)
                {
                    object data = GameBridge.Prop(_handlers[i], "UserRoomItemPlacementData");
                    string id = data == null ? null : StrId(GameBridge.Prop(data, "RoomItemPlacementId"));
                    if (!string.IsNullOrEmpty(id)) now.Add(id);
                }
                // d280: URD placement ids are also "known". Snapshot-restored handlers appear asynchronously;
                // previously every late handler looked like a new add (diff_fallback op=add flood -> dup_guard),
                // and a handler temporarily missing (async rebuild) looked like a delete.
                AddUrdPlacementIds(now);
                if (DateTime.UtcNow < _suppressAllUntil)
                {
                    _knownIds.Clear();
                    foreach (string id in now) _knownIds.Add(id);
                    return;
                }
                if (!_suppressEndLogged && _suppressAllUntil != DateTime.MinValue)
                {
                    _suppressEndLogged = true;
                    GameBridge.Log("suppress_end=1");
                }
                if (_knownIds.Count > 0)
                {
                    foreach (string id in now)
                    {
                        if (Suppressed("add", id) || Suppressed("del", id))
                        {
                            if (DateTime.UtcNow >= _lEchoSuppressAt)
                            {
                                _lEchoSuppressAt = DateTime.UtcNow.AddSeconds(1);
                                GameBridge.Log("p4_echo_skip reason=suppress");
                            }
                            continue;
                        }
                        if (!_knownIds.Contains(id))
                        {
                            if (_pendingAdd.ContainsKey(id)) { _knownIds.Add(id); continue; }
                            GameBridge.Log("watch_known id=" + id + " new=1 send");
                            GameBridge.Log("diff_fallback op=add id=" + id);
                            // d280: go through the pending-add queue so send failures are retried (no peer/token gap).
                            QueueAddEvent(id);
                            _knownIds.Add(id);
                        }
                    }
                    foreach (string id in _knownIds)
                    {
                        if (Suppressed("add", id) || Suppressed("del", id))
                        {
                            if (DateTime.UtcNow >= _lEchoSuppressAt)
                            {
                                _lEchoSuppressAt = DateTime.UtcNow.AddSeconds(1);
                                GameBridge.Log("p4_echo_skip reason=suppress");
                            }
                            continue;
                        }
                        if (!now.Contains(id) && !_pendingAdd.ContainsKey(id)) { GameBridge.Log("diff_fallback op=del id=" + id); SendDelNow(id, "fallback"); }
                    }
                }
                _knownIds.Clear();
                foreach (string id in now) _knownIds.Add(id);
            }
            catch { }
        }

        private static void ResendPending()
        {
            if (_pendingAt.Count == 0) return;
            var now = DateTime.UtcNow;
            var done = new List<uint>();
            foreach (var kv in _pendingAt)
            {
                if (now < kv.Value) continue;
                int tries;
                _pendingTries.TryGetValue(kv.Key, out tries);
                tries++;
                if (tries > 3)
                {
                    done.Add(kv.Key);
                    if (!_peerLostLogged)
                    {
                        _peerLostLogged = true;
                        GameBridge.Log("p4_peer_lost=1 msgId=" + kv.Key);
                    }
                    continue;
                }
                _pendingTries[kv.Key] = tries;
                _pendingAt[kv.Key] = now.AddMilliseconds(200);
                string msg;
                if (_pendingMsg.TryGetValue(kv.Key, out msg))
                {
                    SnapP2P.SendRt(msg);
                    GameBridge.Log("p4_resend n=" + tries + " msgId=" + kv.Key);
                }
            }
            for (int i = 0; i < done.Count; i++)
            {
                _pendingAt.Remove(done[i]);
                _pendingMsg.Remove(done[i]);
                _pendingTries.Remove(done[i]);
            }
        }

        /// <summary>SP9-d39: official command factories resolved by name (no fixed RVA).</summary>
        /// <summary>SP9-d42: official executor by name for a built command.</summary>
        private static bool ExecuteCommand(object cmd)
        {
            try
            {
                string[] types = { "IRoomItemObjectCommandExecutor", "RoomItemObjectCommandExecutor" };
                for (int ti = 0; ti < types.Length; ti++)
                {
                    Type t = GameBridge.T(types[ti]);
                    if (t == null) continue;
                    object ex = null;
                    try { ex = GameBridge.Resolve(t); } catch { }
                    if (ex == null) continue;
                    foreach (MethodInfo m in ex.GetType().GetMethods(
                                 BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != "Execute" && m.Name != "Invoke" && m.Name != "Consume") continue;
                        var ps = m.GetParameters();
                        if (ps.Length != 1) continue;
                        if (!ps[0].ParameterType.IsInstanceOfType(cmd)) continue;
                        try
                        {
                            m.Invoke(ex, new[] { cmd });
                            GameBridge.Log("exec_method=" + m.Name);
                            return true;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>SP9-d44: drop the placement from the live URD list, return new count.</summary>
        private static int RemovePlacementById(string pid)
        {
            try
            {
                object urd = GameBridge.GetCurrentUserRoomData(null, out _, out _);
                object list = urd == null ? null : GameBridge.Prop(urd, "UserRoomItemPlacementDataList");
                if (!(list is System.Collections.IList il)) return -1;
                for (int i = 0; i < il.Count; i++)
                {
                    object pl = il[i];
                    object ido = pl == null ? null : GameBridge.Prop(pl, "RoomItemPlacementId");
                    string id = ido == null ? null : (GameBridge.Prop(ido, "Id") as string);
                    if (string.Equals(id, pid, StringComparison.Ordinal)) { il.RemoveAt(i); break; }
                }
                return il.Count;
            }
            catch { return -1; }
        }

        private static object TryCommand2(string op, object request, string placementId)
        {
            try
            {
                string[] types = { "IPlacedRoomItemCommandFactory", "PlacedRoomItemCommandFactory" };
            if (!_cmdTypeLogged) { _cmdTypeLogged = true; GameBridge.Log("cmd_fix via=type"); }
                for (int ti = 0; ti < types.Length; ti++)
                {
                    Type t = GameBridge.T(types[ti]);
                    if (t == null) continue;
                    foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                          BindingFlags.Instance | BindingFlags.Static))
                    {
                        string want = op == "add" ? "CreatePlaceCommand"
                            : op == "del" ? "CreateDeleteCommand"
                            : op == "move" ? "CreateMoveCommand" : null;
                        if (want == null || m.Name != want) continue;
                        object target = null;
                        if (!m.IsStatic)
                        {
                            try { target = GameBridge.Resolve(t); } catch { }
                            if (target == null) continue;
                        }
                        try
                        {
                            var ps = m.GetParameters();
                            object[] args = new object[ps.Length];
                            for (int i = 0; i < ps.Length; i++)
                            {
                                Type pt = ps[i].ParameterType;
                                if (pt == typeof(string)) args[i] = placementId;
                else if (pt.Name.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) >= 0)
                {
                    args[i] = MakePlacementId(placementId);
                    if (!_cmdArgLogged) { _cmdArgLogged = true; GameBridge.Log("cmd_fix via=arg type=" + pt.Name); }
                }
                                else if (pt == typeof(bool)) args[i] = false;
                                else if (request != null && pt.IsInstanceOfType(request)) args[i] = request;
                                else if (pt.IsValueType) args[i] = Activator.CreateInstance(pt);
                            }
                            object cmd = m.Invoke(target, args);
                            if (cmd != null) return cmd;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }


        public static string TryCommand(string op, object request, string placementId)
        {
            try
            {
                string[] types = { "IPlacedRoomItemCommandFactory", "PlacedRoomItemCommandFactory" };
                for (int ti = 0; ti < types.Length; ti++)
                {
                    Type t = GameBridge.T(types[ti]);
                    if (t == null) continue;
                    foreach (MethodInfo m in t.GetMethods(BindingFlags.Public |
                                                          BindingFlags.NonPublic |
                                                          BindingFlags.Instance |
                                                          BindingFlags.Static))
                    {
                        string want = op == "add" ? "CreatePlaceCommand"
                            : op == "del" ? "CreateDeleteCommand"
                            : op == "move" ? "CreateMoveCommand" : null;
                        if (want == null || m.Name != want) continue;
                        object target = null;
                        if (!m.IsStatic)
                        {
                            try { target = GameBridge.Resolve(t); } catch { }
                            if (target == null) continue;
                        }
                        try
                        {
                            var ps = m.GetParameters();
                            object[] args = new object[ps.Length];
                            for (int i = 0; i < ps.Length; i++)
                            {
                                Type pt = ps[i].ParameterType;
                                if (pt == typeof(string)) args[i] = placementId;
                else if (pt.Name.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) >= 0)
                {
                    args[i] = MakePlacementId(placementId);
                    if (!_cmdArgLogged) { _cmdArgLogged = true; GameBridge.Log("cmd_fix via=arg type=" + pt.Name); }
                }
                                else if (pt == typeof(bool)) args[i] = false;
                                else if (request != null && pt.IsInstanceOfType(request)) args[i] = request;
                                else if (pt.IsValueType) args[i] = Activator.CreateInstance(pt);
                            }
                            m.Invoke(target, args);
                            GameBridge.Log("p4_cmd op=" + op + " via=" + m.Name);
                            return m.Name;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            GameBridge.Log("cmd_missing op=" + op);
            return null;
        }

        private static string _curFrom = "-";
        private static DateTime _p4SenderAt = DateTime.MinValue;
        public static void OnRt2Received(string line, string from)
        {
            if (string.IsNullOrEmpty(line)) return;
            _curFrom = from ?? "-";
            _rxN++;
            if (_curFrom == "TEST") _rxSim++; else _rxReal++;
            string fr = string.IsNullOrEmpty(from) ? "?" : from;
            try
            {
                string hd = line.Length > 120 ? line.Substring(0, 120) : line;
                GameBridge.Log("p4_line dir=rx from=" + fr + " len=" + line.Length + " head=" + hd);
            }
            catch { }
            if (fr == "TEST") { try { GameBridge.Log("sim_rx via=real"); } catch { } }
            else if (!string.IsNullOrEmpty(fr) && fr != "?" && fr != "0") _peerSeen = true;
            // d280: do not apply move/add/del into a stale URD while the edit scene is not loaded. Hold in the
            // existing inbox; Tick drains it (<=32/tick) as soon as S_RoomEditScene is loaded.
            if (fr != "TEST")
            {
                bool editNow = false;
                try { editNow = GameBridge.IsEditSceneLoaded(); } catch { }
                if (!editNow)
                {
                    if (_inbox.Count >= 256) { GameBridge.Log("rx_hold_drop n=1"); return; }
                    _inbox.Enqueue(line);
                    if (DateTime.UtcNow >= _rxHoldLogAt) { _rxHoldLogAt = DateTime.UtcNow.AddSeconds(2); GameBridge.Log("rx_hold n=" + _inbox.Count); }
                    return;
                }
            }
            try { Apply(line); }
            catch (Exception e) { GameBridge.Log("p4_tx_fail err=" + e.GetType().Name); }
        }
        private static DateTime _rxHoldLogAt = DateTime.MinValue;

        private static void Apply(string text)
        {
            try
            {
                if (P3Link.GuestActive && !SaveFileGuard.Armed)
                {
                    GameBridge.Log("apply_skip reason=guard_unarmed");
                    return;
                }
            }
            catch { }
            if (SessionGate.IdleAndDisconnected())
            {
                GameBridge.Log("apply_skip=none role=" + (P3Link.GuestActive ? "guest" : "host") +
                    " hasPeer=" + (SnapP2P.HasPeer ? 1 : 0) + " session=" + SessionGate.Name);
                return;
            }
            try
            {
                string hdr0 = text.Length > 120 ? text.Substring(0, 120) : text;
                string[] q0 = text.Split('|');
                if ((q0.Length == 15 || q0.Length == 17 || q0.Length == 18) && q0[0] == "RT2")
                {
                    if (NeedPeerToken && !string.IsNullOrEmpty(q0[3]) && q0[3] != _token && q0[3] != "0")
                    {
                        SetPeerToken(q0[3]);
                        GameBridge.Log("peer_tok_set via=rt2 tok=" + PeerToken4);
                    }
                    if (!TokOk(q0[3])) { TokDrop(q0[3], hdr0); return; }
                    TokAccept(q0[3], "seg15");
                    string op0 = q0[4];
                    if (op0 != "add" && op0 != "del" && op0 != "move")
                    {
                        GameBridge.Log("p4_bad_op op=" + op0 + " segs=15");
                        return;
                    }
                    ApplyOp15(q0, text);
                    return;
                }
                if (q0.Length != 12 && q0.Length != 15 && q0.Length != 17 && q0.Length != 18 && q0[0] == "RT2")
                {
                    GameBridge.Log("p4_bad_len segs=" + q0.Length);
                    return;
                }
            }
            catch { }
            string[] p = text.Split('|');
            if (p.Length >= 2 && p[0] == "RT2_ACK")
            {
                uint ackId;
                if (uint.TryParse(p[1], out ackId))
                {
                    bool hasTok = p.Length > 4 && !string.IsNullOrEmpty(p[4]) && p[4] != "0";
                    if (hasTok)
                    {
                        if (!TokOk(p[4])) { TokDrop(p[4], "rt2_ack"); return; }
                        TokAccept(p[4], "rt2_ack");
                    }
                    else if (!NeedPeerToken)
                    {
                        TokDrop("-", "rt2_ack_no_tok");
                        return;
                    }
                    int okv = 1;
                    if (p.Length > 2) { int.TryParse(p[2], out okv); }
                    string rsn = p.Length > 3 ? p[3] : "-";
                    if (okv == 1)
                    {
                        _pendingAt.Remove(ackId);
                        _pendingMsg.Remove(ackId);
                        _pendingTries.Remove(ackId);
                        _pendAck.Remove(ackId);
                        GameBridge.Log("p4_ack msgId=" + ackId + " ok=1 reason=" + rsn);
                    }
                    else
                    {
                        Pend peA; int fails = 0;
                        if (_pendAck.TryGetValue(ackId, out peA)) { fails = peA.fails + 1; peA.fails = fails; _pendAck[ackId] = peA; }
                        GameBridge.Log("ack_fail mid=" + ackId + " reason=" + rsn + " fails=" + fails);
                        if (fails > 3)
                        {
                            _pendAck.Remove(ackId);
                            GameBridge.Log("op_giveup mid=" + ackId + " via=ack fails=" + fails);
                        }
                    }
                }
                return;
            }
            if (p.Length == 2 && p[0] == Proto + "_LOCK")
            {
                GameBridge.Log("p4_lock id=" + p[1] + " on=1");
                OnLock(p[1], true);
                return;
            }
            if (p.Length == 2 && p[0] == Proto + "_UNLOCK")
            {
                GameBridge.Log("p4_lock id=" + p[1] + " on=0");
                OnLock(p[1], false);
                return;
            }
            if (p.Length >= 6 && p[0] == Proto && (p[4] == "add" || p[4] == "del" || p[4] == "custom"))
            {
                string op = p[4];
                string oid = p[5];
                string fromTok = p.Length > 6 ? p[6] : "0";
                if (!TokOk(fromTok)) { TokDrop(fromTok, text.Length > 96 ? text.Substring(0, 96) : text); return; }
                TokAccept(fromTok, "seg6");
                if (op != "del")
                {
                    GameBridge.Log("apply_todo op=" + op + " id=" + oid);
                    if (op == "add")
                        GameBridge.Log("p4_apply op=add id=" + oid + " ok=0 reason=payload_todo");
                    else
                        GameBridge.Log("p4_apply op=custom id=" + oid + " ok=0 reason=payload_todo");
                    return;
                }
                object cmd = TryCommand2(op, null, oid);
                bool done = false;
                if (cmd != null) done = ExecuteCommand(cmd);
                int itemsAfter = -1;
                if (done) itemsAfter = RemovePlacementById(oid);
                if (done)
                    GameBridge.Log("p4_apply op=del id=" + oid + " from=" +
                        fromTok.Substring(0, Math.Min(4, fromTok.Length)) +
                        " ok=1 items_after=" + itemsAfter);
                else
                    GameBridge.Log("p4_apply op=del id=" + oid + " ok=0 reason=exec");
                return;
            }
            if (p.Length != 12 || p[0] != Proto)
            {
                if (p.Length == 11 && p[0] == "RT1")
                    GameBridge.Log("proto_mismatch ver=RT1");
                else Drop("-", "bad_packet", true);
                return;
            }
            long seq;
            string id = p[4];
            float x, y, z, rot;
            if (!long.TryParse(p[1], out seq) || string.IsNullOrEmpty(id) ||
                !TryF(p[7], out x) || !TryF(p[8], out y) || !TryF(p[9], out z) ||
                !TryF(p[10], out rot)) { Drop(id ?? "-", "bad_packet", true); return; }
            uint mid2 = 0;
            uint.TryParse(p[11], out mid2);
            string tok12 = p[3] ?? "0";
            if (!TokOk(tok12))
            {
                TokDrop(tok12, text.Length > 96 ? text.Substring(0, 96) : text);
                Drop(id, "token", true);
                return;
            }
            TokAccept(tok12, "seg12");
            string sender = !string.IsNullOrEmpty(_curFrom) && _curFrom != "-" ? _curFrom : (p[3] ?? "0");
            try { if (DateTime.UtcNow >= _p4SenderAt) { _p4SenderAt = DateTime.UtcNow.AddSeconds(10); GameBridge.Log("p4_sender src=remote id=" + id); } } catch { }

            string oldSender;
            if (_lastSender.TryGetValue(id, out oldSender) && oldSender != sender)
            {
                _lastSeq.Remove(id);
                _lastSender[id] = sender;
                EpochLog(id, oldSender, sender);
            }

            long prev;
            if (_lastSeq.TryGetValue(id, out prev) && seq <= prev)
            {
                GameBridge.Log("p4_stale id=" + id + " seq=" + seq + " last=" + prev);
                if (mid2 != 0 && _seenMid.Contains(mid2))
                {
                    try { SnapP2P.SendRt("RT2_ACK|" + mid2 + "|1|dup|" + _token); } catch { }
                    GameBridge.Log("p4_ack msgId=" + mid2 + " tx=1 seg=12 dup=1");
                }
                return;
            }

            object handler = FindHandler(id);
            if (handler == null) { Drop(id, "no_handler", true); return; }
            object hdata = GameBridge.Prop(handler, "UserRoomItemPlacementData");
            object pl = null; try { pl = FindUrdData(id); } catch { }
            if (pl == null) pl = hdata;
            if (pl == null) { Drop(id, "no_data", true); return; }
            object data = pl;

            string hp = StrId(GameBridge.Prop(data, "ParentRoomItemPlacementId")) ?? "";
            string hz = StrId(GameBridge.Prop(data, "RoomPlaceZoneId")) ?? "";
            // d280: request parent/zone are DESTINATION values. Apply reparent / zone change instead of dropping.
            // p[5]/p[6] == "-" (or missing) means "no info" (old sender) -> keep current.
            string reqParent = p.Length > 5 ? (p[5] ?? "") : "-";
            string reqZone = p.Length > 6 ? (p[6] ?? "") : "-";
            bool parentInfo = reqParent != "-";
            bool zoneInfo = reqZone != "-" && reqZone.Length > 0;
            string destParent = parentInfo ? reqParent.Trim() : hp;
            string destZone = zoneInfo ? reqZone.Trim() : hz;
            bool parentNe = parentInfo && !string.Equals(hp, destParent, StringComparison.OrdinalIgnoreCase);
            bool zoneNe = zoneInfo && !string.Equals(hz, destZone, StringComparison.OrdinalIgnoreCase);

            string prevSender = null;
            _lastSender.TryGetValue(id, out prevSender);
            if (!string.IsNullOrEmpty(prevSender) && prevSender != sender)
            {
                if (DateTime.UtcNow >= _lConflictAt)
                {
                    _lConflictAt = DateTime.UtcNow.AddSeconds(1);
                    SoloConflict++;
                    GameBridge.Log("p4_conflict id=" + id + " winner=" + sender.Substring(0, Math.Min(4, sender.Length)) +
                        " loser=" + prevSender.Substring(0, Math.Min(4, prevSender.Length)));
                }
                Badge("1 件被对方更新");
            }

            bool prevApp12 = _applying;
            _remoteApply = true; _applying = true;
            try
            {
                if (parentNe || zoneNe)
                {
                    bool att = ApplyReparentAndAttach(id, handler, data, destParent, destZone, "seg12");
                    GameBridge.Log("p4_reparent id=" + id + " old_parent=" + (hp == "" ? "-" : hp) + " new_parent=" + (destParent == "" ? "-" : destParent) +
                        " old_zone=" + (hz == "" ? "-" : hz) + " new_zone=" + (destZone == "" ? "-" : destZone) + " attached=" + (att ? 1 : 0));
                }
                RelinkHandlerData(handler, data);
                bool managed = WriteManaged(data, x, y, z, rot);
                if (!managed) WriteNative(data, x, y, z, rot);
                bool refresh = Invoke(handler, "UpdatePosition");
                bool urot = Invoke(handler, "UpdateRotation");
                if (DateTime.UtcNow >= _lApplyAt)
                {
                    _lApplyAt = DateTime.UtcNow.AddSeconds(1);
                    GameBridge.Log("urot_call arg=0 rot=" + N(rot) + " seg=12 ok=" + (urot ? 1 : 0));
                }
                if (!refresh && !managed) TransformFallback(handler, x, y, z, rot);
            }
            finally { _remoteApply = false; _applying = prevApp12; }

            _lastSeq[id] = seq;
            _lastSender[id] = sender;
            if (mid2 != 0) _seenMid.Add(mid2);
            _moveCache[id] = new[] { x, y, z, NormDeg(rot) };
            _lastApplied[id] = new[] { x, y, z, NormDeg(rot) };
            if (mid2 != 0 && SnapP2P.SendRt("RT2_ACK|" + mid2 + "|1|ok|" + _token) )
                GameBridge.Log("p4_ack msgId=" + mid2 + " tx=1 seg=12");
            if (DateTime.UtcNow >= _lApplyAt)
            {
                _lApplyAt = DateTime.UtcNow.AddSeconds(1);
                GameBridge.Log("remote_apply=1 id=" + id);
                GameBridge.Log("p4_apply op=move id=" + id +
                    " from=" + sender.Substring(0, Math.Min(4, sender.Length)) +
                    " seq=" + seq + " pos=" + N(x) + "," + N(y) + "," + N(z) +
                    " rot=" + N(rot));
            }
        }

        private static void EpochLog(string id, string oldTok, string newTok)
        {
            if (DateTime.UtcNow < _lEpochAt) return;
            _lEpochAt = DateTime.UtcNow.AddSeconds(1);
            GameBridge.Log("p4_epoch id=" + id +
                " old=" + (oldTok ?? "0").Substring(0, Math.Min(4, (oldTok ?? "0").Length)) +
                " new=" + (newTok ?? "0").Substring(0, Math.Min(4, (newTok ?? "0").Length)));
        }

        private static void Anomaly()
        {
            _anomaly++;
            if (_anomaly < 3 || DateTime.UtcNow < _lAnomalyAt) return;
            _lAnomalyAt = DateTime.UtcNow.AddSeconds(1.5);
            Badge("同步异常 " + _anomaly + " 件");
        }

        private static void IdLog(string src, string id)
        {
            if (id == null || _idLogs >= 5) return;
            _idLogs++;
            string head = id.Length > 8 ? id.Substring(0, 8) : id;
            GameBridge.Log("p4_id src=" + src + " value=" + head + "… len=" + id.Length + " type=string");
        }

        private static object FindHandler(string id)
        {
            RefreshHandlers();
            for (int i = 0; i < _handlers.Count; i++)
            {
                object h = _handlers[i];
                object data = GameBridge.Prop(h, "UserRoomItemPlacementData");
                if (data == null) continue;
                if (string.Equals(StrId(GameBridge.Prop(data, "RoomItemPlacementId")), id, StringComparison.OrdinalIgnoreCase))
                    return h;
            }
            return null;
        }

        private static DateTime _hScanAt = DateTime.MinValue;
        private static System.Collections.Generic.List<object> ScanHandlersAll(out int total, out int withData, out string scenes)
        {
            total = 0; withData = 0; scenes = "-";
            var list = new System.Collections.Generic.List<object>();
            var seen = new System.Collections.Generic.HashSet<IntPtr>();
            var scn = new System.Collections.Generic.List<string>();
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht == null) return list;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    UnityEngine.GameObject go = null;
                    try { var c = o as UnityEngine.Component; go = c == null ? null : c.gameObject; } catch { }
                    if (go == null) continue;
                    string sn = "?";
                    try { var sc = go.scene; if (!sc.IsValid() || !sc.isLoaded) continue; sn = sc.name ?? "?"; } catch { }
                    IntPtr ptr = PtrOf(o);
                    if (ptr != IntPtr.Zero && !seen.Add(ptr)) continue;
                    total++;
                    if (!scn.Contains(sn)) scn.Add(sn);
                    object d = null;
                    try { d = ReadObjProp(o, "UserRoomItemPlacementData", "_userRoomItemPlacementData"); } catch { }
                    if (d == null) { try { string off; d = ReadDataByOffset(o, out off); } catch { } }
                    if (d != null && !string.IsNullOrEmpty(IdOr(d))) withData++;
                    list.Add(o);
                }
            }
            catch { }
            scenes = string.Join(",", scn.ToArray());
            return list;
        }

        private static void RefreshHandlers()
        {
            if (!SessionGate.Active) return;
            if (_handlers.Count > 0 && (DateTime.UtcNow - _handlersAt).TotalSeconds < 5.0) return;
            _handlers.Clear();
            _handlersAt = DateTime.UtcNow;
            int total, wd; string scenes;
            var all = ScanHandlersAll(out total, out wd, out scenes);
            for (int i = 0; i < all.Count; i++) _handlers.Add(all[i]);
            if (DateTime.UtcNow >= _hScanAt)
            {
                _hScanAt = DateTime.UtcNow.AddSeconds(5);
                if (!SnapP2P.HasPeer) return;
                string sig = total + "/" + wd + "/" + scenes;
                if (sig != _lastScanSig)
                {
                    _lastScanSig = sig;
                    GameBridge.Log("handler_scan total=" + total + " withData=" + wd + " scenes=" + scenes);
                }
            }
        }

        private static string StrId(object idObj)
        {
            if (idObj == null) return null;
            try
            {
                object v = GameBridge.Prop(idObj, "Id");
                if (v != null) return v.ToString();
            }
            catch { }
            return null;
        }

        internal static void SoloApply(string text)
        {
            try { Apply(text); } catch { }
        }

        internal static void SoloParentProbe()
        {
            Drop("probe", "parent_change", true);
        }

        internal static void SoloConflictProbe()
        {
            SoloConflict++;
            GameBridge.Log("p4_conflict id=probe winner=test loser=test");
            Badge("1 件被对方更新");
        }

        private static void Drop(string id, string reason, bool edit)
        {
            if (reason == "stale_sender") SoloStale++;
            else if (reason == "parent_change") SoloParent++;
            if (!edit) return;
            _dpN++;
            if (DateTime.UtcNow >= _lDropAt)
            {
                _lDropAt = DateTime.UtcNow.AddSeconds(1);
                string sc = "-";
                int hn = -1;
                try { sc = GameBridge.ActiveSceneName(); } catch { }
                try { hn = GameBridge.CountHandlersInScene(sc); } catch { }
                GameBridge.Log("p4_drop id=" + (string.IsNullOrEmpty(id) ? "-" : id) + " reason=" + reason +
                    " scene=" + sc + " handlers=" + hn +
                    " scene_ready=" + (GameBridge.IsEditSceneLoaded() ? 1 : 0));
            }
        }

        private static bool ReadDataPos(object data, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            try
            {
                long dp = GameBridge.PtrOf(data);
                if (dp == 0) return false;
                var p = (IntPtr)dp;
                if (Marshal.ReadByte(p, 0x34) == 0) return false;
                x = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p, 0x28));
                y = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p, 0x2C));
                z = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p, 0x30));
                return true;
            }
            catch { return false; }
        }

        private static bool WriteManaged(object data, float x, float y, float z, float rot)
        {
            try
            {
                bool ok1 = GameBridge.SetProp(data, "PlacedRotation", rot);
                object nv = MakeNullableVec(x, y, z);
                bool ok2 = nv != null && GameBridge.SetProp(data, "PlacedPosition", nv);
                return ok1 && ok2;
            }
            catch { return false; }
        }

        private static object MakeNullableVec(float x, float y, float z)
        {
            try
            {
                Type nv = typeof(Il2CppSystem.Nullable<UnityEngine.Vector3>);
                return Activator.CreateInstance(nv, new object[] { new UnityEngine.Vector3(x, y, z) });
            }
            catch
            {
                try { return new Il2CppSystem.Nullable<UnityEngine.Vector3>(new UnityEngine.Vector3(x, y, z)); }
                catch { return null; }
            }
        }

        private static void WriteNative(object data, float x, float y, float z, float rot)
        {
            try
            {
                long dp = GameBridge.PtrOf(data);
                if (dp == 0) return;
                var p = (IntPtr)dp;
                Marshal.WriteInt32(p, 0x28, BitConverter.SingleToInt32Bits(x));
                Marshal.WriteInt32(p, 0x2C, BitConverter.SingleToInt32Bits(y));
                Marshal.WriteInt32(p, 0x30, BitConverter.SingleToInt32Bits(z));
                Marshal.WriteByte(p, 0x34, 1);
                Marshal.WriteInt32(p, 0x38, BitConverter.SingleToInt32Bits(rot));
            }
            catch { }
        }

        private static void TransformFallback(object handler, float x, float y, float z, float rot)
        {
            try
            {
                object tr = GameBridge.Prop(handler, "transform");
                if (tr == null) return;
                float voff = 0f;
                try { object d = GameBridge.Prop(handler, "UserRoomItemPlacementData"); float? vq = ReadNullableF(d, "VerticalOffset"); if (vq.HasValue) voff = vq.Value; } catch { }
                object v = MakeVec(x, y + voff, z);
                object e = MakeVec(0f, rot, 0f);
                if (v != null) GameBridge.SetProp(tr, "localPosition", v);
                if (e != null) GameBridge.SetProp(tr, "localEulerAngles", e);
            }
            catch { }
        }

        private static object MakeVec(float x, float y, float z)
        {
            try
            {
                Type vt = GameBridge.T("Vector3");
                if (vt == null) return null;
                object v = Activator.CreateInstance(vt);
                GameBridge.SetProp(v, "x", x);
                GameBridge.SetProp(v, "y", y);
                GameBridge.SetProp(v, "z", z);
                return v;
            }
            catch { return null; }
        }

        private static object InvokeRet(object obj, string name, params object[] args)
        {
            if (obj == null) return null;
            try
            {
                int want = args == null ? 0 : args.Length;
                foreach (MethodInfo m in obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != name) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != want) continue;
                    bool fit = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        object a = args[i];
                        if (a == null) { if (ps[i].ParameterType.IsValueType) { fit = false; break; } continue; }
                        if (!ps[i].ParameterType.IsInstanceOfType(a)) { fit = false; break; }
                    }
                    if (!fit) continue;
                    try { return m.Invoke(obj, args); } catch { }
                }
            }
            catch { }
            return null;
        }

        private static string _invoke2Err = "no_method";
        private static bool Invoke2(object obj, string name, object a1, object a2)
        {
            _invoke2Err = "no_method";
            try
            {
                bool found = false;
                foreach (MethodInfo m in obj.GetType().GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != name) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 2) continue;
                    found = true;
                    if (a1 == null || !ps[0].ParameterType.IsInstanceOfType(a1)) { _invoke2Err = "arg0_type"; continue; }
                    object b2 = a2;
                    if (a2 != null && !ps[1].ParameterType.IsInstanceOfType(a2))
                    {
                        try { b2 = ps[1].ParameterType.IsValueType ? Activator.CreateInstance(ps[1].ParameterType) : a2; }
                        catch { b2 = a2; }
                    }
                    try { m.Invoke(obj, new[] { a1, b2 }); return true; }
                    catch (Exception e)
                    {
                        Exception ie = e;
                        if (e is TargetInvocationException && e.InnerException != null) ie = e.InnerException;
                        _invoke2Err = ie.GetType().Name;
                    }
                }
                if (!found) _invoke2Err = "no_method";
            }
            catch (Exception e) { _invoke2Err = e.GetType().Name; }
            return false;
        }

        private static bool Invoke(object obj, string name, object arg = null)
        {
            try
            {
                foreach (MethodInfo m in obj.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != name) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (arg == null && ps.Length != 0) continue;
                    if (arg != null && ps.Length != 1) continue;
                    m.Invoke(obj, arg == null ? null : new[] { arg });
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static object RetypeOf(string typeName, IntPtr ptr)
        {
            try
            {
                Type t = GameBridge.T(typeName);
                if (t == null || ptr == IntPtr.Zero) return null;
                return Activator.CreateInstance(t, new object[] { ptr });
            }
            catch { return null; }
        }

        private static float F(object vec, string axis)
        {
            try
            {
                object v = GameBridge.Prop(vec, axis);
                if (v != null) return Convert.ToSingle(v);
            }
            catch { }
            return float.NaN;
        }

        private static bool TryF(string s, out float f)
        {
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out f);
        }

        private static string N(float f)
        {
            return f.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static void Badge(string text)
        {
            try
            {
                EnsureBadge();
                if (_badgeRoot == null || _badgeText == null) return;
                _badgeText.text = text;
                _badgeRoot.SetActive(true);
                _badgeHideAt = DateTime.UtcNow.AddSeconds(1.5);
            }
            catch { }
        }

        private static void BadgeTick()
        {
            try
            {
                if (_badgeHideAt != DateTime.MinValue && DateTime.UtcNow >= _badgeHideAt)
                {
                    _badgeHideAt = DateTime.MinValue;
                    if (_badgeRoot != null) _badgeRoot.SetActive(false);
                }
            }
            catch { }
        }

        private static void EnsureBadge()
        {
            if (_badgeRoot != null) return;
            if (_badgeFont == null)
            {
                try
                {
                    var fonts = Resources.FindObjectsOfTypeAll<Font>();
                    if (fonts != null && fonts.Length > 0) _badgeFont = fonts[0];
                }
                catch { }
            }
            _badgeRoot = new GameObject("RoomPreviewP4Badge");
            UnityEngine.Object.DontDestroyOnLoad(_badgeRoot);
            Canvas c = _badgeRoot.AddComponent<Canvas>();
            c.renderMode = RenderMode.ScreenSpaceOverlay;
            c.sortingOrder = 30001;
            CanvasScaler sc = _badgeRoot.AddComponent<CanvasScaler>();
            sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            sc.referenceResolution = new Vector2(1920f, 1080f);
            GameObject go = new GameObject("badge");
            go.transform.SetParent(_badgeRoot.transform, false);
            Image bg = go.AddComponent<Image>();
            bg.color = new Color32(18, 20, 24, 220);
            bg.raycastTarget = false;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(1f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(1f, 1f);
            rt.sizeDelta = new Vector2(260f, 44f);
            rt.anchoredPosition = new Vector2(-24f, -24f);
            GameObject tg = new GameObject("text");
            tg.transform.SetParent(go.transform, false);
            _badgeText = tg.AddComponent<Text>();
            _badgeText.font = _badgeFont;
            _badgeText.fontSize = 20;
            _badgeText.alignment = TextAnchor.MiddleCenter;
            _badgeText.color = Color.white;
            _badgeText.raycastTarget = false;
            RectTransform trt = tg.GetComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = Vector2.zero;
            trt.offsetMax = Vector2.zero;
            _badgeRoot.SetActive(false);
        }

        public static object HostUrd;
        public static object LiveUrd;

        /// <summary>d195: single position reader - backing field / HasValue / Value / prop fallback.</summary>
        public static bool ReadPos(object data, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (data == null) { GameBridge.Log("pos_read err=data_null"); return false; }
            object p = null;
            string via = null;
            try
            {
                var gm = data.GetType().GetMethod("get_PlacedPosition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (gm != null) { p = gm.Invoke(data, null); if (p != null) via = "getter"; }
            }
            catch { }
            if (p == null) { try { p = GameBridge.Prop(data, "<PlacedPosition>k__BackingField"); if (p != null) via = "backing"; } catch { } }
            if (p == null) { try { p = GameBridge.Prop(data, "PlacedPosition"); if (p != null) via = "prop"; } catch { } }
            if (p == null) { GameBridge.Log("pos_read err=missing id=" + (IdOr(data) ?? "-")); return false; }
            try
            {
                object hv = GameBridge.Prop(p, "HasValue");
                if (hv != null)
                {
                    bool has = true;
                    try { has = Convert.ToBoolean(hv); } catch { }
                    if (!has) { GameBridge.Log("pos_read err=novalue id=" + (IdOr(data) ?? "-")); return false; }
                    object v = null;
                    try { v = GameBridge.Prop(p, "Value"); } catch { }
                    if (v != null) p = v;
                }
            }
            catch { }
            x = F(p, "x"); y = F(p, "y"); z = F(p, "z");
            try
            {
                long ptr = GameBridge.PtrOf(data);
                if (ptr != 0 && !_posViaLogged.Contains(ptr))
                {
                    _posViaLogged.Add(ptr);
                    GameBridge.Log("pos_read via=" + (via ?? "prop") + " id=" + (IdOr(data) ?? "-"));
                }
            }
            catch { }
            if (BadNum(x, y, z, 0f)) { GameBridge.Log("pos_read err=nan id=" + (IdOr(data) ?? "-")); return false; }
            return true;
        }

        /// <summary>d192: bind host URD with list fallbacks (prop -> backing field -> offset 0x18 -> cached live).</summary>
        public static string BindHostUrd(object urd, out int n)
        {
            n = -1;
            string tw = "-";
            try { tw = urd == null ? "-" : GameBridge.ClassName(urd); } catch { }
            urd = UnwrapUrd(urd);
            string src = "prop";
            try
            {
                object cand = urd;
                bool have = false;
                if (cand != null)
                {
                    object list = null;
                    try { list = GetItemList(cand, "bind"); } catch { }
                    n = CountList(list);
                    GameBridge.Log("hosturd_try src=prop n=" + n);
                    if (list != null && n >= 0) have = true;
                    if (!have)
                    {
                        // d280: a CurrentUserRoomData wrapper has no placement list -> try its inner URD.
                        object inner = null;
                        try { inner = GameBridge.Prop(cand, "UserRoomData"); } catch { }
                        if (inner != null && !ReferenceEquals(inner, cand))
                        {
                            cand = inner;
                            list = null;
                            try { list = GetItemList(cand, "bind_inner"); } catch { }
                            n = CountList(list);
                            src = "inner";
                            GameBridge.Log("hosturd_try src=inner n=" + n);
                            if (list != null && n >= 0) have = true;
                        }
                    }
                }
                if (!have)
                {
                    // d280: allow n==0 (empty room must still bind, otherwise every SendOne/digest gate fails).
                    src = "live";
                    object live = null;
                    try { live = GameBridge.GetCurrentUserRoomData(null, out _, out _); } catch { }
                    if (live == null) live = LiveUrd;
                    live = UnwrapUrd(live);
                    if (live != null)
                    {
                        object ll = null;
                        try { ll = GameBridge.Prop(live, "UserRoomItemPlacementDataList"); } catch { }
                        int ln = CountList(ll);
                        n = ln;
                        if (ll != null && ln >= 0) { cand = live; have = true; }
                    }
                    GameBridge.Log("hosturd_try src=live n=" + n);
                }
                if (have && cand != null)
                {
                    HostUrd = cand;
                    LiveUrd = cand;
                }
                try
                {
                    object listD = have ? GameBridge.Prop(cand, "UserRoomItemPlacementDataList") : null;
                    GameBridge.Log("hosturd_bind type_wrapper=" + tw + " type_urd=" +
                        (cand == null ? "-" : GameBridge.ClassName(cand)) + " list=" +
                        (listD == null ? "-" : listD.GetType().Name) + " n=" + n);
                }
                catch { }
                return src;
            }
            catch { return "err"; }
        }

        private static object _hostListPtr;
        public static int HostUrdCount()
        {
            try { return CountList(GetItemList(HostUrd, "count")); } catch { return -1; }
        }
        private static DateTime _suppressAllUntil = DateTime.MinValue;
        private static bool _suppressEndLogged;
        private static readonly HashSet<uint> _seenMid = new HashSet<uint>();
        private static DateTime _lEchoSuppressAt = DateTime.MinValue;
        public static bool Suppressed(string op, string id)
        {
            try
            {
                DateTime until;
                return _suppress.TryGetValue(op + "|" + id, out until) && DateTime.UtcNow < until;
            }
            catch { return false; }
        }

        public static void SetSuppress(string op, string id, int ms)
        {
            try
            {
                if (string.IsNullOrEmpty(id)) return;
                _suppress[op + "|" + id] = DateTime.UtcNow.AddMilliseconds(ms);
                GameBridge.Log("suppress_set key=" + op + "|" + id + " ms=" + ms);
            }
            catch { }
        }

        private static readonly Dictionary<string, DateTime> _suppress =
            new Dictionary<string, DateTime>();
        public static bool Rebuilding;

        private static string Mask(ulong id)
        {
            try { string hx = id.ToString("x"); return hx.Length > 6 ? hx.Substring(0, 6) : hx; } catch { return "?"; }
        }

        public static void SendSelfTestRt2()
        {
            string line = "RT2|1|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                "|TEST|del|1|TEST|-|-|-|0|0|0|0|TEST";
            try { SnapP2P.SendRt(line); }
            catch (Exception e) { GameBridge.Log("rt2_tx_fail peer=- err=" + e.GetType().Name); }
        }

        public static void P2PSelfTest()
        {
            bool selfid = false, netif = false, lobbyOk = false;
            string mask = "-";
            int steam = 0;
            try { selfid = ManagedSteam.SelfId() != 0; steam = selfid ? 1 : 0; GameBridge.Log("selfid_ok=" + (selfid ? 1 : 0)); }
            catch (Exception e) { GameBridge.Log("p2p_selftest fail=selfid err=" + e.GetType().Name); }
            try { netif = SteamInterop.SteamAPI_SteamNetworking_v006() != IntPtr.Zero; GameBridge.Log("netif=" + (netif ? 1 : 0)); }
            catch (Exception e) { GameBridge.Log("p2p_selftest fail=netif err=" + e.GetType().Name); }
            try
            {
                ulong lob = ManagedSteam.LobbyId;
                if (lob != 0)
                {
                    ulong ow = ManagedSteam.Owner(lob);
                    if (ow != 0) { lobbyOk = true; mask = Mask(ow); }
                }
                GameBridge.Log("lobby_ok=" + (lobbyOk ? 1 : 0) + " mask=" + mask);
            }
            catch (Exception e) { GameBridge.Log("p2p_selftest fail=lobby err=" + e.GetType().Name); }
            GameBridge.Log("p2p_selftest steam=" + steam + " selfid_ok=" + (selfid ? 1 : 0) +
                " netif=" + (netif ? 1 : 0) + " lobby_ok=" + (lobbyOk ? 1 : 0) + " mask=" + mask + " listen=na");
        }

        public static void OnLock(string id, bool on)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (on)
            {
                _lockedIds.Add(id);
                GameBridge.Log("lock_set=1 n=" + _lockedIds.Count);
                try { EnterOverlay.ShowToast("对方正在移动此件"); } catch { }
            }
            else
            {
                _lockedIds.Remove(id);
                GameBridge.Log("lock_set=0 n=" + _lockedIds.Count);
            }
        }

        public static bool IsLocked(string id)
        {
            return !string.IsNullOrEmpty(id) && _lockedIds.Contains(id);
        }

        private static void EnqueueBatch(string msg)
        {
            _batch.Add(msg);
            if (_batchAt == DateTime.MinValue) _batchAt = DateTime.UtcNow;
            if (_batch.Count >= 4) FlushBatch();
        }

        private static void FlushBatch()
        {
            try
            {
                if (_batch.Count == 0) return;
                int n = _batch.Count;
                _batchAt = DateTime.MinValue;
                string payload;
                if (n == 1) payload = _batch[0];
                else
                {
                    payload = "RT2B|" + n + "|" + string.Join(";", _batch.ToArray());
                    GameBridge.Log("rt2b_batch n=" + n);
                }
                _batch.Clear();
                bool ok = false;
                try { ok = SnapP2P.SendRt(payload); }
                catch (Exception e) { GameBridge.Log("rt2b_tx_fail err=" + e.GetType().Name); return; }
                if (!ok) GameBridge.Log("rt2b_tx_fail err=sendrt");
            }
            catch { }
        }

        private static bool SendOne(string op, string id, string item, string zone, string parent,
            float x, float y, float z, float rot, float? voff = null, float? scale = null, float? rotSpeed = null)
        {
            try
            {
                if (HostUrd == null)
                {
                    GameBridge.Log("p4_send_gate reason=no_hosturd role=" + (P3Link.GuestActive ? "guest" : "host") +
                        " op=" + op + " id=" + id + " tok_own=" + Token4 + " tok_peer=" + PeerToken4);
                    return false;
                }
                if (string.IsNullOrEmpty(_peerToken) || _peerToken == "0")
                {
                    if (!SnapP2P.HasPeer)
                    {
                        GameBridge.Log("p4_send_gate reason=no_peer role=" + (P3Link.GuestActive ? "guest" : "host") +
                            " op=" + op + " id=" + id + " tok_own=" + Token4 + " tok_peer=" + PeerToken4 +
                            " sync_peer=0");
                        return false;
                    }
                    GameBridge.Log("peer_tok_gap sync_peer=1 op=" + op + " tok_own=" + Token4);
                }
                if (IsLocked(id))
                {
                    GameBridge.Log("p4_send_gate reason=locked op=" + op + " id=" + id);
                    return false;
                }
                long seq = ++_seq; uint mid = ++_msgId;
                string msg = "RT2|" + seq + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                    "|" + _token + "|" + op + "|" + mid + "|" + id + "|" + (item ?? "-") + "|" +
                    (zone ?? "-") + "|" + (parent ?? "-") + "|" + N(x) + "|" + N(y) + "|" + N(z) +
                    "|" + N(rot) + "|" + _token +
                    "|" + (voff.HasValue ? N(voff.Value) : "") +
                    "|" + (scale.HasValue ? N(scale.Value) : "") +
                    "|" + (rotSpeed.HasValue ? N(rotSpeed.Value) : "");
                if (BadNum(x, y, z, rot))
                {
                    GameBridge.Log("send_skip=nan op=" + op + " id=" + id);
                    return false;
                }
                try
                {
                    string hd0 = msg.Length > 120 ? msg.Substring(0, 120) : msg;
                    GameBridge.Log("p4_line dir=tx len=" + msg.Length + " head=" + hd0);
                }
                catch { }
                EnqueueBatch(msg);
                TrackPending(mid, msg, op);
                GameBridge.Log("p4_send op=" + op + " mid=" + mid + " id=" + id + " n=1 tx=1 bytes=" + msg.Length + " tok=" + Token4);
                return true;
            }
            catch { }
            return false;
        }

        private static string _countSig = "-";
        private static DateTime _countAt = DateTime.MinValue;
        private static string _countTag = "-";

        private static void CountLog(string src, int n, object list)
        {
            try
            {
                string tn = list == null ? "-" : list.GetType().Name;
                string sig = src + "|" + n + "|" + tn + "|" + _countTag;
                if (sig == _countSig) return;
                if (DateTime.UtcNow < _countAt) return;
                _countSig = sig;
                _countAt = DateTime.UtcNow.AddSeconds(1);
                GameBridge.Log("count_src=" + src + " n=" + n + " type=" + tn + " tag=" + _countTag);
            }
            catch { }
        }

        public static int CountList(object list)
        {
            if (list == null) return -1;
            long ptr = 0;
            try { ptr = GameBridge.PtrOf(list); } catch { }
            try
            {
                // d280: _countAt was only advanced inside CountLog when the signature CHANGED; with a stable
                // signature this line logged on EVERY CountList call once a second had passed (log flood).
                if (DateTime.UtcNow >= _countAt)
                {
                    _countAt = DateTime.UtcNow.AddSeconds(1);
                    GameBridge.Log("count_try type=" + list.GetType().Name + " ptr=0x" + ptr.ToString("x") + " tag=" + _countTag);
                }
            }
            catch { }

            try
            {
                var m = list.GetType().GetMethod("get_Count",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (m != null)
                {
                    object v = m.Invoke(list, null);
                    if (v != null) { int n = Convert.ToInt32(v); if (n >= 0) { CountLog("method", n, list); return n; } }
                }
            }
            catch { }
            try
            {
                object c = GameBridge.Prop(list, "Count");
                if (c != null) { int n = Convert.ToInt32(c); if (n >= 0) { CountLog("prop", n, list); return n; } }
            }
            catch { }
            try
            {
                var il = list as System.Collections.IList;
                if (il != null) { int n = il.Count; if (n >= 0) { CountLog("ilist", n, list); return n; } }
            }
            catch { }
            try
            {
                Type elem = GameBridge.T("UserRoomItemPlacementData");
                Type open = Type.GetType("Il2CppSystem.Collections.Generic.List`1, Il2CppSystem");
                if (open == null && elem != null)
                {
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type g = asm.GetType("Il2CppSystem.Collections.Generic.List`1");
                        if (g != null) { open = g; break; }
                    }
                }
                if (open != null && elem != null && open.IsGenericTypeDefinition)
                {
                    Type closed = open.MakeGenericType(elem);
                    object cast = GameBridge.TryCastTo(list, closed);
                    if (cast != null)
                    {
                        var cm = closed.GetMethod("get_Count", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        object cv = cm != null ? cm.Invoke(cast, null) : GameBridge.Prop(cast, "Count");
                        if (cv != null) { int n = Convert.ToInt32(cv); if (n >= 0) { CountLog("cast", n, cast); return n; } }
                    }
                }
            }
            catch { }
            try
            {
                if (ptr != 0)
                {
                    int n = System.Runtime.InteropServices.Marshal.ReadInt32((IntPtr)ptr, 0x18);
                    if (n >= 0 && n <= 100000) { CountLog("offset", n, list); return n; }
                }
            }
            catch { }
            try
            {
                var im = list.GetType().GetMethod("get_Item", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (im != null && im.GetParameters().Length == 1)
                {
                    int n = 0;
                    for (int i = 0; i < 5000; i++)
                    {
                        try { im.Invoke(list, new object[] { i }); n = i + 1; }
                        catch { break; }
                    }
                    if (n > 0) { CountLog("iterate", n, list); return n; }
                }
            }
            catch { }
            CountLog("fail", -1, list);
            return -1;
        }

        /// <summary>d209: GetCurrentUserRoomData returns CurrentUserRoomData (wrapper); unwrap to UserRoomDataV2.</summary>
        public static object UnwrapUrd(object o)
        {
            if (o == null) return null;
            string cn = "-";
            try { cn = GameBridge.ClassName(o); } catch { }
            if (cn == "UserRoomDataV2") return o;
            if (cn != "CurrentUserRoomData")
            {
                GameBridge.Log("unwrap in=" + cn + " out=" + cn + " via=skip");
                return o;
            }
            object inner = null;
            string via = "prop";
            try { inner = GameBridge.Prop(o, "UserRoomData"); } catch { }
            if (inner == null)
            {
                via = "backing";
                try { inner = GameBridge.Prop(o, "<UserRoomData>k__BackingField"); } catch { }
            }
            if (inner == null) via = "none";
            string on = "-";
            try { on = inner == null ? "-" : GameBridge.ClassName(inner); } catch { }
            GameBridge.Log("unwrap in=" + cn + " out=" + on + " via=" + via);
            return inner ?? o;
        }

        /// <summary>d207: URD item list via prop -> backing field -> offset 0x18.</summary>
        public static object GetItemList(object urd, string tag)
        {
            if (urd == null) return null;
            object list = null;
            string src = "prop";
            try { list = GameBridge.Prop(urd, "UserRoomItemPlacementDataList"); } catch { }
            if (list == null)
            {
                src = "backing";
                try { list = GameBridge.Prop(urd, "<UserRoomItemPlacementDataList>k__BackingField"); } catch { }
            }
            if (list == null)
            {
                src = "offset";
                try
                {
                    long p = GameBridge.PtrOf(urd);
                    if (p != 0)
                    {
                        IntPtr lp = System.Runtime.InteropServices.Marshal.ReadIntPtr((IntPtr)p, 0x18);
                        if (lp != IntPtr.Zero)
                        {
                            Type et = GameBridge.T("UserRoomItemPlacementDataV2") ?? GameBridge.T("UserRoomItemPlacementData");
                            list = GameBridge.ManagedListFor(lp, et);
                        }
                    }
                }
                catch { }
            }
            _countTag = tag ?? "-";
            int n = CountList(list);
            try { GameBridge.Log("list_src=" + (list == null ? "none" : src) + " tag=" + (tag ?? "-") + " type=" + (list == null ? "-" : list.GetType().Name) + " n=" + n); } catch { }
            return list;
        }

        private static object ListItem(object list, int i)
        {
            if (list == null) return null;
            try
            {
                var m = list.GetType().GetMethod("get_Item",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(int) }, null);
                if (m != null) return m.Invoke(list, new object[] { i });
            }
            catch { }
            try
            {
                var p = list.GetType().GetProperty("Item",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) return p.GetValue(list, new object[] { i });
            }
            catch { }
            return null;
        }

        private static bool ListRemoveAt(object list, int i)
        {
            if (list == null) return false;
            try
            {
                var m = list.GetType().GetMethod("RemoveAt",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(int) }, null);
                if (m != null) { m.Invoke(list, new object[] { i }); return true; }
            }
            catch { }
            return false;
        }

        private static bool ListRemoveObj(object list, object item)
        {
            if (list == null || item == null) return false;
            try
            {
                var m = list.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null && m.GetParameters().Length == 1) { m.Invoke(list, new[] { item }); return true; }
            }
            catch { }
            return false;
        }

        private static string IdOr(object data) { return StrId(GameBridge.Prop(data, "RoomItemPlacementId")); }

        public static void SendDel(string id) { SendOne("del", id, "-", "-", "-", 0, 0, 0, 0); }

        private static readonly Dictionary<string, DateTime> _pendingAdd = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> _addRetryAt = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> _sentAddOnce = new HashSet<string>();
        private static string _lastAddErr = "-";
        private static DateTime _dictLogAt = DateTime.MinValue;
        private static readonly Dictionary<string, DateTime> _visualCheck = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, string> _visualMeta = new Dictionary<string, string>();
        private static readonly Dictionary<string, DateTime> _visualStart = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> _visWaitLogged = new HashSet<string>();
        private static readonly HashSet<string> _visSrcLogged = new HashSet<string>();

        private static void QueueVisualCheck(string id, string item, string zone)
        {
            try
            {
                if (string.IsNullOrEmpty(id)) return;
                _visualCheck[id] = DateTime.UtcNow.AddMilliseconds(250);
                _visualStart[id] = DateTime.UtcNow;
                _visWaitLogged.Remove(id);
                _visualMeta[id] = (item ?? "-") + "|" + (zone ?? "-");
            }
            catch { }
        }

        public static int PendingVisualCount { get { try { return _visualCheck.Count; } catch { return 0; } } }

        private static DateTime _visScanAt = DateTime.MinValue;

        private static object DictGet(object dict, string id)
        {
            try
            {
                if (dict == null) return null;
                object key = MakePlacementId(id);
                foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "TryGetValue" && m.GetParameters().Length == 2)
                    {
                        object[] args = { key, null };
                        object okv = m.Invoke(dict, args);
                        if (okv is bool b && b) return args[1];
                    }
                }
                foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "ContainsKey" && m.GetParameters().Length == 1)
                    {
                        object okv = m.Invoke(dict, new[] { key });
                        if (okv is bool b && b)
                        {
                            var ip = dict.GetType().GetProperty("Item", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (ip != null) return ip.GetValue(dict, new object[] { key });
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static object ScanArrFor(object arr, string id)
        {
            try
            {
                var a = arr as Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<UnityEngine.Object>;
                if (a == null) return null;
                for (int i = 0; i < a.Length; i++)
                {
                    object o = null;
                    try { o = a[i]; } catch { continue; }
                    if (o == null) continue;
                    object d = null;
                    try { d = GameBridge.Prop(o, "UserRoomItemPlacementData"); } catch { }
                    if (d != null && string.Equals(IdOr(d), id, StringComparison.OrdinalIgnoreCase)) return o;
                }
            }
            catch { }
            return null;
        }

        private static void PumpVisualCheck()
        {
            if (_visualCheck.Count == 0) return;
            DateTime now = DateTime.UtcNow;
            if (now < _visScanAt) return;
            _visScanAt = now.AddMilliseconds(250);
            object dict = _placedDict;
            object arr = null;
            if (dict == null)
            {
                try
                {
                    Type ht = GameBridge.T("RoomItemObjectHandler");
                    if (ht != null) arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht));
                }
                catch { }
            }
            GameBridge.Log("vis_scan n=1 src=" + (dict != null ? "dict" : "scan"));
            List<string> ids = new List<string>(_visualCheck.Keys);
            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[i];
                DateTime next;
                if (!_visualCheck.TryGetValue(id, out next)) continue;
                if (now < next) continue;
                _visualCheck[id] = now.AddMilliseconds(250);
                string meta = "-";
                _visualMeta.TryGetValue(id, out meta);
                string item = "-", zone = "-";
                try { string[] mp = (meta ?? "").Split('|'); if (mp.Length > 0) item = mp[0]; if (mp.Length > 1) zone = mp[1]; } catch { }
                DateTime first;
                if (!_visualStart.TryGetValue(id, out first)) first = now;
                long waited = (long)(now - first).TotalMilliseconds;
                object h = null;
                if (_handlerGetter != null)
                {
                    h = GetterGet(id);
                    if (!_visSrcLogged.Contains(id)) { _visSrcLogged.Add(id); GameBridge.Log("vis_src=getter id=" + id); }
                }
                else if (dict != null)
                {
                    h = DictGet(dict, id);
                    if (!_visSrcLogged.Contains(id)) { _visSrcLogged.Add(id); GameBridge.Log("vis_src=dict id=" + id); }
                }
                else
                {
                    h = ScanArrFor(arr, id);
                    if (!_visSrcLogged.Contains(id)) { _visSrcLogged.Add(id); GameBridge.Log("vis_src=scan id=" + id); }
                }
                bool init = false;
                object hd = null;
                if (h != null)
                {
                    try { object iv = GameBridge.Prop(h, "IsInitialized"); if (iv != null) init = Convert.ToBoolean(iv); } catch { }
                    try { hd = GameBridge.Prop(h, "UserRoomItemPlacementData"); if (hd == null) init = false; } catch { }
                }
                if (h != null && init)
                {
                    _visualCheck.Remove(id);
                    _visualMeta.Remove(id);
                    _visualStart.Remove(id);
                    _visSrcLogged.Remove(id);
                    CntVisOk++;
                    GameBridge.Log("add_visual=ok id=" + id + " t=" + waited);
                    if (waited > 1500) GameBridge.Log("add_visual=late id=" + id + " t=" + waited);
                    try
                    {
                        string gotItem = hd == null ? "-" : StrId(GameBridge.Prop(hd, "RoomItemId"));
                        int match = string.Equals(gotItem, item, StringComparison.Ordinal) ? 1 : 0;
                        if (match == 1) CntMatch++;
                        GameBridge.Log("add_visual_item id=" + id + " item=" + gotItem + " want=" + item + " match=" + match);
                        GameBridge.Log("handler_item id=" + id + " got=" + gotItem);
                        if (match == 0) GameBridge.Log("add_visual_mismatch id=" + id + " item=" + gotItem + " want=" + item);
                    }
                    catch { }
                    continue;
                }
                if (!_visWaitLogged.Contains(id))
                {
                    _visWaitLogged.Add(id);
                    GameBridge.Log("vis_wait id=" + id + " t=" + waited);
                }
                if (waited >= 12000)
                {
                    if (h == null && _restorer != null)
                    {
                        object ldata = FindHandlerDataCached(id) ?? FindHandlerDataScan(id);
                        bool rok = false;
                        try { rok = RestoreOneVisual(ldata, id); } catch { }
                        GameBridge.Log("vis_late_restore id=" + id + " ok=" + (rok ? 1 : 0));
                        if (rok)
                        {
                            h = FindHandlerById(id);
                            if (h != null)
                            {
                                _visualCheck.Remove(id);
                                _visualMeta.Remove(id);
                                _visualStart.Remove(id);
                                CntVisOk++;
                                GameBridge.Log("add_visual=ok id=" + id + " t=" + waited + " via=late_restore");
                                TryAttachPendingAfterRebuild("vis_late_restore");
                                continue;
                            }
                        }
                    }
                    _visualCheck.Remove(id);
                    _visualMeta.Remove(id);
                    _visualStart.Remove(id);
                    _visSrcLogged.Remove(id);
                    string reason;
                    bool zoneFake = string.IsNullOrEmpty(zone) || zone == "-";
                    if (zoneFake) reason = "bad_op";
                    else if (h == null) reason = "no_item";
                    else reason = hd == null ? "no_data" : "uninit";
                    CntVisDrop++;
                    GameBridge.Log("add_visual=drop id=" + id + " reason=" + reason + " item=" + item + " zone=" + zone);
                    GameBridge.Log("visual=0 init=0 id=" + id);
                    try
                    {
                        if (h != null)
                        {
                            var c = h as UnityEngine.Component;
                            if (c != null && c.gameObject != null) c.gameObject.SetActive(false);
                        }
                    }
                    catch { }
                    try { EnterOverlay.ShowToast("对方可能没有这件家具"); } catch { }
                }
            }
        }

        /// <summary>d232: DEL removes the id from the visual window and clears any late handler.</summary>
        public static void CancelVisual(string id, bool destroyVisual)
        {
            try
            {
                if (string.IsNullOrEmpty(id)) return;
                if (_visualCheck.Remove(id))
                {
                    _visualMeta.Remove(id);
                    _visualStart.Remove(id);
                    GameBridge.Log("vis_cancel id=" + id + " reason=deleted");
                }
                if (destroyVisual)
                {
                    object h = _placedDict != null ? DictGet(_placedDict, id) : null;
                    if (h == null) h = FindHandlerById(id);
                    if (h != null)
                    {
                        GameBridge.Log("del_visual=late id=" + id);
                        try
                        {
                            var c = h as UnityEngine.Component;
                            if (c != null && c.gameObject != null) c.gameObject.SetActive(false);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        public static string LastAddErr => _lastAddErr;
        public static int ItemsNowPublic { get { try { return ItemsNow(); } catch { return -1; } } }

        private static readonly List<string> _simIds = new List<string>();
        public static string NextSimId()
        {
            try
            {
                object list = GetItemList(HostUrd, "sim_id");
                for (int i = _simIds.Count - 1; i >= 0; i--)
                {
                    string id = _simIds[i];
                    if (!IdExistsInUrd(list, id)) { _simIds.RemoveAt(i); continue; }
                    return id;
                }
            }
            catch { }
            return null;
        }
        public static void NoteSimDeleted(string id) { try { _simIds.Remove(id); } catch { } }

        private static object _placedDict;
        private static bool _zoneDumped;
        private static readonly List<string> _zoneKeys = new List<string>();

        public static void CapturePlacedDict(object dict)
        {
            try
            {
                if (dict == null) { GameBridge.Log("dict_capture ok=0 reason=null"); return; }
                _placedDict = dict;
                GameBridge.Log("dict_capture ok=1 n=" + CountList(dict) + " src=CreateConcurrentInitRoomItemTasks");
            }
            catch (Exception e) { GameBridge.Log("dict_capture ok=0 reason=" + e.GetType().Name); }
        }

        public static void DumpZoneListOnce()
        {
            if (_zoneDumped) return;
            _zoneDumped = true;
            try
            {
                Type ot = GameBridge.T("RoomObjectInfo");
                if (ot == null) { GameBridge.Log("zone_list ok=0 reason=no_objinfo"); return; }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ot));
                if (arr == null || arr.Length == 0) { GameBridge.Log("zone_list ok=0 reason=no_objinfo"); return; }
                object o = null;
                try { o = arr[0]; } catch { }
                object link = null;
                try { link = GameBridge.Prop(o, "_roomPlaceZoneIdLinkage"); } catch { }
                if (link == null) { GameBridge.Log("zone_list ok=0 reason=no_linkage"); return; }
                object keys = GameBridge.Prop(link, "Keys");
                _zoneKeys.Clear();
                if (keys != null)
                {
                    var im = keys.GetType().GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (im != null)
                    {
                        object en = im.Invoke(keys, null);
                        var mv = en == null ? null : en.GetType().GetMethod("MoveNext");
                        var cur = en == null ? null : en.GetType().GetProperty("Current");
                        int guard = 0;
                        while (mv != null && cur != null && guard++ < 200)
                        {
                            object more = mv.Invoke(en, null);
                            if (!(more is bool b) || !b) break;
                            object k = cur.GetValue(en, null);
                            if (k != null) _zoneKeys.Add(k.ToString());
                        }
                    }
                }
                if (_zoneKeys.Count == 0) { GameBridge.Log("zone_list ok=0 reason=no_keys"); return; }
                string head = string.Join(",", _zoneKeys.GetRange(0, Math.Min(10, _zoneKeys.Count)).ToArray());
                GameBridge.Log("zone_list n=" + _zoneKeys.Count + " keys=" + head);
            }
            catch (Exception e) { GameBridge.Log("zone_list ok=0 reason=" + e.GetType().Name); }
        }

        public static bool ProtoFields(out string item, out string zone, out string parent, out string pos)
        {
            item = zone = parent = null;
            pos = null;
            try
            {
                object list = GetItemList(HostUrd, "sim_proto");
                if (CountList(list) <= 0) return false;
                object d = ListItem(list, 0);
                if (d == null) return false;
                item = StrId(GameBridge.Prop(d, "RoomItemId"));
                zone = StrId(GameBridge.Prop(d, "RoomPlaceZoneId"));
                parent = StrId(GameBridge.Prop(d, "ParentRoomItemPlacementId"));
                float x, y, z; float rot = 0;
                bool ok = ReadPos(d, out x, out y, out z);
                try { rot = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
                if (ok) pos = N(x) + "|" + N(y) + "|" + N(z) + "|" + N(rot);
                return !string.IsNullOrEmpty(item) && !string.IsNullOrEmpty(zone);
            }
            catch { return false; }
        }

        public static int CleanSimDuplicates()
        {
            try
            {
                object list = GetItemList(HostUrd, "sim_clean");
                int n0 = CountList(list);
                if (n0 <= 1) { GameBridge.Log("sim_clean done n_before=" + n0 + " n_after=" + n0); return 0; }
                object first = ListItem(list, 0);
                string pkItem = StrId(GameBridge.Prop(first, "RoomItemId")) ?? "-";
                string pkZone = StrId(GameBridge.Prop(first, "RoomPlaceZoneId")) ?? "-";
                float x0, y0, z0; float r0 = 0;
                ReadPos(first, out x0, out y0, out z0);
                try { r0 = Convert.ToSingle(GameBridge.Prop(first, "PlacedRotation")); } catch { }
                string pk = pkItem + "|" + pkZone + "|" + N(x0) + "," + N(y0) + "," + N(z0) + "|" + N(r0);
                List<int> remove = new List<int>();
                int found = 0; bool kept = false;
                for (int i = 0; i < n0; i++)
                {
                    object d = ListItem(list, i);
                    if (d == null) continue;
                    string it = StrId(GameBridge.Prop(d, "RoomItemId")) ?? "-";
                    string z = StrId(GameBridge.Prop(d, "RoomPlaceZoneId")) ?? "-";
                    float x, y, zz; float r = 0;
                    if (!ReadPos(d, out x, out y, out zz)) continue;
                    try { r = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
                    string k = it + "|" + z + "|" + N(x) + "," + N(y) + "," + N(zz) + "|" + N(r);
                    if (k != pk) continue;
                    found++;
                    if (!kept) { kept = true; continue; }
                    remove.Add(i);
                }
                GameBridge.Log("sim_clean pk=" + pk + " found=" + found + " kept=" + (kept ? 1 : 0) + " removed=" + remove.Count);
                int removed = 0;
                for (int i = remove.Count - 1; i >= 0; i--)
                {
                    object d = ListItem(list, remove[i]);
                    string idv = d == null ? "-" : (StrId(GameBridge.Prop(d, "RoomItemPlacementId")) ?? "-");
                    GameBridge.Log("sim_clean removed_id=" + idv);
                    try { ListRemoveAt(list, remove[i]); removed++; } catch { }
                }
                int n1 = CountList(list);
                GameBridge.Log("sim_clean done n_before=" + n0 + " n_after=" + n1);
                if (n1 != n0) GameBridge.Log("sim_clean dirty=1 need_resave=1");
                return removed;
            }
            catch (Exception e) { GameBridge.Log("sim_clean fail=" + e.GetType().Name); return 0; }
        }

        private static int _rxSim, _rxReal;
        private static object _cmdFactory, _handlerGetter, _restorer;

        private static object FieldOrNull(object o, string name)
        {
            try { return GameBridge.Prop(o, name); } catch { return null; }
        }

        public static void CaptureFactory(object factory, string src)
        {
            try
            {
                if (factory == null) return;
                _cmdFactory = factory;
                object reader = FieldOrNull(factory, "_currentPlacedRoomObjectsReader");
                _handlerGetter = FieldOrNull(factory, "_placedRoomItemObjectHandlerGetter");
                _restorer = FieldOrNull(factory, "_roomItemObjectRestorer");
                int dn = -1;
                if (reader != null)
                {
                    try
                    {
                        object cpo = null;
                        var rm = reader.GetType().GetMethod("Read", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        if (rm != null) cpo = rm.Invoke(reader, null);
                        object d = cpo == null ? null : GameBridge.Prop(cpo, "PlacedRoomObjects");
                        if (d != null) { _placedDict = d; dn = CountList(d); }
                    }
                    catch { }
                }
                if (_placedDict != null)
                    GameBridge.Log("dict_capture ok=1 n=" + dn + " src=factory");
                GameBridge.Log("factory_cap ok=1 dict=" + (dn >= 0 ? dn.ToString() : "-") +
                    " getter=" + (_handlerGetter != null ? 1 : 0) + " restorer=" + (_restorer != null ? 1 : 0) + " src=" + (src ?? "-"));
            }
            catch { }
        }

        private static object GetterGet(string id)
        {
            try
            {
                if (_handlerGetter == null) return null;
                object key = MakePlacementId(id);
                foreach (MethodInfo m in _handlerGetter.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name.IndexOf("GetPlacedRoomItemObject", StringComparison.Ordinal) < 0) continue;
                    if (m.GetParameters().Length != 1) continue;
                    return m.Invoke(_handlerGetter, new[] { key });
                }
            }
            catch { }
            return null;
        }

        private static object MakeListOfMany(Type elem, List<object> items)
        {
            try
            {
                Type open = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type g = asm.GetType("Il2CppSystem.Collections.Generic.List`1");
                    if (g != null) { open = g; break; }
                }
                if (open == null || elem == null) return null;
                Type closed = open.MakeGenericType(elem);
                object list = Activator.CreateInstance(closed);
                var add = closed.GetMethod("Add", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; add != null && i < items.Count; i++) add.Invoke(list, new[] { items[i] });
                return list;
            }
            catch { return null; }
        }

        private static object MakeListOf(Type elem, object item)
        {
            try
            {
                Type open = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type g = asm.GetType("Il2CppSystem.Collections.Generic.List`1");
                    if (g != null) { open = g; break; }
                }
                if (open == null || elem == null) return null;
                Type closed = open.MakeGenericType(elem);
                object list = Activator.CreateInstance(closed);
                var add = closed.GetMethod("Add", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (add != null) add.Invoke(list, new[] { item });
                return list;
            }
            catch { return null; }
        }

        public static bool RestoreOneVisual(object pl, string id)
        {
            try
            {
                if (_restorer == null || pl == null) { GameBridge.Log("restore_try id=" + id + " n=1 ok=0 err=no_restorer"); return false; }
                Type et = GameBridge.T("UserRoomItemPlacementData");
                object list = MakeListOf(et, pl);
                if (list == null) { GameBridge.Log("restore_try id=" + id + " n=1 ok=0 err=no_list"); return false; }
                MethodInfo target = null;
                foreach (MethodInfo m in _restorer.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name.IndexOf("RestoreAsync", StringComparison.Ordinal) < 0) continue;
                    target = m; break;
                }
                if (target == null) { GameBridge.Log("restore_try id=" + id + " n=1 ok=0 err=no_method"); return false; }
                var ps = target.GetParameters();
                object[] args = new object[ps.Length];
                args[0] = list;
                for (int i = 1; i < ps.Length; i++)
                {
                    Type pt = ps[i].ParameterType;
                    if (pt == typeof(Il2CppSystem.Threading.CancellationToken))
                    {
                        args[i] = Il2CppSystem.Threading.CancellationToken.None;
                        continue;
                    }
                    if (pt.IsValueType)
                    {
                        try { args[i] = Activator.CreateInstance(pt); } catch { }
                    }
                    else if (pt.Namespace != null && pt.Namespace.StartsWith("Il2Cpp") &&
                             pt.BaseType != null && pt.BaseType.Name == "ValueType")
                    {
                        try { args[i] = Activator.CreateInstance(pt); } catch { }
                    }
                }
                try
                {
                    Type ct = GameBridge.T("UserCustomRoomItemData");
                    if (ct != null)
                    {
                        string cidR = id;
                        if (string.IsNullOrEmpty(cidR)) { try { cidR = IdOr(pl); } catch { } }
                        object urdR = HostUrd ?? GetCurrentUrd();
                        object custR = null;
                        if (!string.IsNullOrEmpty(cidR) && urdR != null) { try { custR = FindCustomIn(urdR, cidR); } catch { } }
                        if (custR != null)
                        {
                            object clR = MakeListOfMany(ct, new List<object> { custR });
                            if (clR != null) { args[1] = clR; GameBridge.Log("restore_custom=real id=" + cidR); }
                            else GameBridge.Log("restore_custom=fallback");
                        }
                        else
                        {
                            object cl = MakeListOfMany(ct, new List<object>());
                            if (cl != null) { args[1] = cl; GameBridge.Log("restore_custom=empty"); }
                            else GameBridge.Log("restore_custom=fallback");
                        }
                    }
                    else GameBridge.Log("restore_custom=fallback");
                }
                catch { GameBridge.Log("restore_custom=fallback"); }
                try
                {
                    target.Invoke(_restorer, args);
                    GameBridge.Log("restore_try id=" + id + " n=1 ok=1");
                    return true;
                }
                catch (Exception e)
                {
                    GameBridge.Log("restore_try id=" + id + " n=1 ok=0");
                    GameBridge.Log("restore_err=" + (e.InnerException ?? e).GetType().Name);
                    return false;
                }
            }
            catch (Exception e) { GameBridge.Log("restore_err=" + e.GetType().Name); return false; }
        }

        private static string ZoneHave(int max)
        {
            try
            {
                if (_zoneKeys.Count == 0)
                {
                    object list = GameBridge.Prop(HostUrd, "UserRoomItemPlacementDataList");
                    int n = CountList(list);
                    var set = new List<string>();
                    for (int i = 0; i < n && set.Count < max; i++)
                    {
                        string z = StrId(GameBridge.Prop(ListItem(list, i), "RoomPlaceZoneId"));
                        if (!string.IsNullOrEmpty(z) && !set.Contains(z)) set.Add(z);
                    }
                    return string.Join(",", set.ToArray());
                }
                return string.Join(",", _zoneKeys.GetRange(0, Math.Min(max, _zoneKeys.Count)).ToArray());
            }
            catch { return "-"; }
        }
        public static int CntAddOk, CntVisOk, CntVisDrop, CntDelOk, CntMatch, CntDup;
        public static string LastAddPid;
        private static readonly Dictionary<string, string> _pendingAttach = new Dictionary<string, string>();
        private static readonly Dictionary<string, DateTime> _pendingAttachAt = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> _attachRebuilt = new HashSet<string>();
        private static readonly Dictionary<string, int> _attachTries = new Dictionary<string, int>();
        private static readonly Dictionary<string, DateTime> _attachSince = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> _attachRestored = new HashSet<string>();

        /// <summary>d202: CreatePlaceCommand fires before the transform settles - queue and retry.</summary>
        public static void QueueAddEvent(string id)
        {
            if (string.IsNullOrEmpty(id)) { GameBridge.Log("create_skip op=add reason=no_id"); return; }
            if (Suppressed("add", id)) { GameBridge.Log("create_skip op=add reason=suppress id=" + id); return; }
            if (_sentAddOnce.Contains(id)) return;
            // d280: CreatePlaceCommand fires before the (async) command creates the handler; 500ms was too short
            // for slow prefabs (pos_timeout -> add lost). Wait up to 8s for handler data.
            _pendingAdd[id] = DateTime.UtcNow.AddMilliseconds(8000);
            GameBridge.Log("add_queue id=" + id);
        }

        private static void PumpPendingAdd()
        {
            if (_pendingAdd.Count == 0) return;
            List<string> ids = null;
            foreach (var kv in _pendingAdd) (ids ?? (ids = new List<string>())).Add(kv.Key);
            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[i];
                DateTime deadline;
                if (!_pendingAdd.TryGetValue(id, out deadline)) continue;
                DateTime retryAt;
                if (_addRetryAt.TryGetValue(id, out retryAt) && DateTime.UtcNow < retryAt) continue;
                object d = FindHandlerDataCached(id);
                if (d == null) d = FindHandlerDataScan(id);
                if (d != null)
                {
                    float x, y, z, rot = 0;
                    string src = "data";
                    bool ok = ReadPos(d, out x, out y, out z);
                    if (!ok)
                    {
                        src = "transform";
                        object h = FindHandlerById(id);
                        var tr = h is UnityEngine.Component c ? c.transform : null;
                        if (tr != null)
                        {
                            float vf0 = 0f;
                            try { float? vq = ReadNullableF(d, "VerticalOffset"); if (vq.HasValue) vf0 = vq.Value; } catch { }
                            var pv = tr.localPosition;
                            x = pv.x; y = pv.y - vf0; z = pv.z;
                            ok = !BadNum(x, y, z, 0f);
                        }
                    }
                    if (ok)
                    {
                        if (_sentAddOnce.Contains(id)) { _pendingAdd.Remove(id); _addRetryAt.Remove(id); continue; }
                        if (Suppressed("add", id))
                        {
                            _pendingAdd.Remove(id); _addRetryAt.Remove(id); _sentAddOnce.Add(id);
                            GameBridge.Log("add_skip=suppressed id=" + id);
                            continue;
                        }
                        try { rot = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
                        string item = StrId(GameBridge.Prop(d, "RoomItemId")) ?? "-";
                        string zone = StrId(GameBridge.Prop(d, "RoomPlaceZoneId")) ?? "-";
                        string parent = StrId(GameBridge.Prop(d, "ParentRoomItemPlacementId")) ?? "-";
                        bool posBad = BadNum(x, y, z, rot);
                        if (posBad) { GameBridge.Log("pos_bad id=" + id + " via=event"); x = y = z = 0; rot = 0; GameBridge.Log("pos_fixed=1 id=" + id); }
                        GameBridge.Log("zone_send want=" + (zone ?? "-") + " got=" + (zone ?? "-") + " fixed=0");
                        float? voffE = ReadNullableF(d, "VerticalOffset");
                        float? scaleE = ReadNullableF(d, "Scale");
                        float? rotSpdE = ReadNullableF(d, "RotationSpeed");
                        GameBridge.Log("voff_send=" + (voffE.HasValue ? N(voffE.Value) : "null") + " scale_send=" + (scaleE.HasValue ? N(scaleE.Value) : "null") + " rotspeed_send=" + (rotSpdE.HasValue ? N(rotSpdE.Value) : "null"));
                        GameBridge.Log("add_send id=" + id + " item=" + item + " zone=" + zone + " parent=" + parent +
                            " pos=" + N(x) + "," + N(y) + "," + N(z) + " via=event pos_src=" + src);
                        // d280: only mark sent when SendOne succeeded (no peer / token 0 used to drop the add forever;
                        // _sentAddOnce was set before the call). Retry every 500ms until sent or session reset.
                        bool sent = SendOne("add", id, item, zone, parent, x, y, z, rot, voffE, scaleE, rotSpdE);
                        if (sent)
                        {
                            SetSuppress("add", id, 500);
                            _pendingAdd.Remove(id); _addRetryAt.Remove(id);
                            _sentAddOnce.Add(id);
                            _knownIds.Add(id);
                        }
                        else
                        {
                            _addRetryAt[id] = DateTime.UtcNow.AddMilliseconds(500);
                            if (DateTime.UtcNow >= _addRetryLogAt)
                            {
                                _addRetryLogAt = DateTime.UtcNow.AddSeconds(2);
                                GameBridge.Log("add_wait id=" + id + " reason=gate");
                            }
                        }
                        continue;
                    }
                }
                if (DateTime.UtcNow >= deadline)
                {
                    _pendingAdd.Remove(id); _addRetryAt.Remove(id);
                    GameBridge.Log("send_skip=pos_timeout id=" + id);
                }
            }
        }

        /// <summary>d197: event-driven sends - no RefreshHandlers unless the cached map misses.</summary>
        public static void SendAddNow(string id)
        {
            if (string.IsNullOrEmpty(id)) { GameBridge.Log("create_skip op=add reason=no_id"); return; }
            if (Suppressed("add", id)) { GameBridge.Log("create_skip op=add reason=suppress id=" + id); return; }
            object d = FindHandlerDataCached(id);
            if (d == null) { GameBridge.Log("sendnow_scan=1 op=add id=" + id); d = FindHandlerDataScan(id); }
            if (d == null) { GameBridge.Log("create_skip op=add reason=no_handler id=" + id); return; }
            string item = StrId(GameBridge.Prop(d, "RoomItemId")) ?? "-";
            string zone = StrId(GameBridge.Prop(d, "RoomPlaceZoneId")) ?? "-";
            string parent = StrId(GameBridge.Prop(d, "ParentRoomItemPlacementId")) ?? "-";
            FieldDump(d, "local");
            float x = 0, y = 0, z = 0, rot = 0;
            string psrc = "data";
            bool pok = ReadPos(d, out x, out y, out z);
            if (!pok)
            {
                psrc = "transform";
                object h = FindHandlerById(id);
                var tr = h is UnityEngine.Component c ? c.transform : null;
                if (tr != null) { float vf0 = 0f; try { float? vq = ReadNullableF(d, "VerticalOffset"); if (vq.HasValue) vf0 = vq.Value; } catch { } var pv = tr.localPosition; x = pv.x; y = pv.y - vf0; z = pv.z; pok = !BadNum(x, y, z, 0f); }
            }
            if (!pok) psrc = "none";
            try { rot = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
            bool posBad2 = BadNum(x, y, z, rot);
            if (posBad2) { GameBridge.Log("pos_bad id=" + id + " via=sendnow"); x = y = z = 0; rot = 0; GameBridge.Log("pos_fixed=1 id=" + id); }
            GameBridge.Log("zone_send want=" + (zone ?? "-") + " got=" + (zone ?? "-") + " fixed=0");
            float? voff = ReadNullableF(d, "VerticalOffset");
            float? scaleV = ReadNullableF(d, "Scale");
            float? rotSpdV = ReadNullableF(d, "RotationSpeed");
            GameBridge.Log("voff_send=" + (voff.HasValue ? N(voff.Value) : "null") + " scale_send=" + (scaleV.HasValue ? N(scaleV.Value) : "null") + " rotspeed_send=" + (rotSpdV.HasValue ? N(rotSpdV.Value) : "null"));
            GameBridge.Log("add_send id=" + id + " item=" + item + " zone=" + zone + " parent=" + parent +
                " pos=" + N(x) + "," + N(y) + "," + N(z) + " via=event pos_src=" + psrc);
            bool sentNow = SendOne("add", id, item, zone, parent, x, y, z, rot, voff, scaleV, rotSpdV);
            if (sentNow) { SetSuppress("add", id, 500); _knownIds.Add(id); }
            else GameBridge.Log("add_wait id=" + id + " via=sendnow");
        }

        public static void SendDelNow(string id) { SendDelNow(id, "event"); }
        public static void SendDelNow(string id, string via)
        {
            if (string.IsNullOrEmpty(id)) { GameBridge.Log("create_skip op=del reason=no_id"); return; }
            if (Suppressed("del", id)) { GameBridge.Log("create_skip op=del reason=suppress id=" + id); return; }
            GameBridge.Log("del_send id=" + id + " via=" + (via ?? "event"));
            // d280: only suppress + drop from the diff baseline when the del packet actually went out.
            bool sent = SendOne("del", id, "-", "-", "-", 0, 0, 0, 0);
            if (sent)
            {
                SetSuppress("del", id, 500);
                try { _knownIds.Remove(id); } catch { }
            }
            else GameBridge.Log("del_wait id=" + id + " via=" + (via ?? "event"));
        }

        private static object FindHandlerDataCached(string id)
        {
            try
            {
                for (int i = 0; i < _handlers.Count; i++)
                {
                    object d = GameBridge.Prop(_handlers[i], "UserRoomItemPlacementData");
                    if (d != null && string.Equals(IdOr(d), id, StringComparison.OrdinalIgnoreCase)) return d;
                }
            }
            catch { }
            return null;
        }

        private static object FindHandlerDataScan(string id)
        {
            try
            {
                object h = FindHandlerById(id);
                return h == null ? null : GameBridge.Prop(h, "UserRoomItemPlacementData");
            }
            catch { return null; }
        }

        private static void SendAdd(string id)
        {
            object dFound = null;
            string item = "-", zone = "-", parent = "-";
            float x = 0, y = 0, z = 0, rot = 0;
            try
            {
                RefreshHandlers();
                for (int i = 0; i < _handlers.Count; i++)
                {
                    object d = GameBridge.Prop(_handlers[i], "UserRoomItemPlacementData");
                    if (d == null || !string.Equals(IdOr(d), id, StringComparison.Ordinal)) continue;
                    dFound = d;
                    item = StrId(GameBridge.Prop(d, "RoomItemId")) ?? "-";
                    zone = StrId(GameBridge.Prop(d, "RoomPlaceZoneId")) ?? "-";
                    parent = StrId(GameBridge.Prop(d, "ParentRoomItemPlacementId")) ?? "-";
                    object pos = GameBridge.Prop(d, "PlacedPosition");
                    x = F(pos, "x"); y = F(pos, "y"); z = F(pos, "z");
                    try { rot = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
                    break;
                }
            }
            catch { }
            float? voffS = null, scaleS = null, rotSpdS = null;
            if (dFound == null) dFound = FindHandlerDataCached(id);
            if (dFound == null) dFound = FindHandlerDataScan(id);
            if (dFound != null) { voffS = ReadNullableF(dFound, "VerticalOffset"); scaleS = ReadNullableF(dFound, "Scale"); rotSpdS = ReadNullableF(dFound, "RotationSpeed"); }
            else GameBridge.Log("voff_send=skip reason=no_data");
            if (voffS.HasValue || scaleS.HasValue || dFound != null)
                GameBridge.Log("voff_send=" + (voffS.HasValue ? N(voffS.Value) : "null") + " scale_send=" + (scaleS.HasValue ? N(scaleS.Value) : "null") + " rotspeed_send=" + (rotSpdS.HasValue ? N(rotSpdS.Value) : "null"));
            GameBridge.Log("add_send id=" + id + " item=" + item + " zone=" + zone + " parent=" + parent +
                " pos=" + N(x) + "," + N(y) + "," + N(z));
            bool sentAdd = SendOne("add", id, item, zone, parent, x, y, z, rot, voffS, scaleS, rotSpdS);
            if (sentAdd) { SetSuppress("add", id, 500); _knownIds.Add(id); }
            else GameBridge.Log("add_wait id=" + id + " via=sendadd");
        }

        public static string CachedSelectedId => _selId;

        private static void InstallSelHook()
        {
            if (_selSetterTried) return;
            _selSetterTried = true;
            try
            {
                Type t = GameBridge.T("CurrentSelectRoomObjectSetter");
                if (t == null) { GameBridge.Log("sel_setter_hook miss type=null"); return; }
                MethodInfo target = null;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Set") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType.Name.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) >= 0)
                    { target = m; break; }
                }
                if (target == null) { GameBridge.Log("sel_setter_hook miss method=null"); return; }
                if (PatchGate.Skip(target)) { GameBridge.Log("sel_setter_hook miss reason=async"); return; }
                var harmony = new HarmonyLib.Harmony("RoomPreview.selsetter");
                MethodInfo post = typeof(FurnitureSync).GetMethod(nameof(OnSelSetterPostfix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(target, postfix: new HarmonyMethod(post));
                GameBridge.Log("sel_setter_hook ok target=" + target.Name);
            }
            catch (Exception e) { GameBridge.Log("sel_setter_hook fail err=" + e.GetType().Name); }
        }

        private static void OnSelSetterPostfix(object[] __args)
        {
            try
            {
                object arg = (__args != null && __args.Length > 0) ? __args[0] : null;
                if (arg == null) return;
                string id = StrId(arg);
                if (string.IsNullOrEmpty(id)) { try { id = arg.ToString(); } catch { } }
                if (!string.IsNullOrEmpty(id)) { _selId = id; GameBridge.Log("sel_setter id=" + id); }
            }
            catch { }
        }

        private static void CacheSel(object h)
        {
            if (h == null) return;
            LastSelHandler = h;
            LastSelId = SelectedId(h);
        }

        private static object GetSelectedByGetter()
        {
            try
            {
                Type iface = GameBridge.T("ICurrentSelectRoomItemPlacementObjectGetter");
                if (iface == null) { LogSel("sel_getter", "sel_getter=miss"); return null; }
                object g = null;
                try { g = GameBridge.Resolve(iface); } catch { }
                if (g == null) { LogSel("sel_getter", "sel_getter=miss"); return null; }
                object r = null;
                foreach (MethodInfo m in g.GetType().GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "GetCurrentSelectRoomItemObject") continue;
                    if (m.GetParameters().Length != 0) continue;
                    try { r = m.Invoke(g, null); } catch { }
                    break;
                }
                if (r == null) { LogSel("sel_getter", "sel_getter=miss"); return null; }
                object h = r;
                try
                {
                    if (GameBridge.Prop(h, "UserRoomItemPlacementData") == null)
                    {
                        var hh = HandlerFromGo(h);
                        if (hh != null) h = hh;
                    }
                }
                catch { }
                string gn = "-";
                try { var cc = h as UnityEngine.Component; if (cc != null && cc.gameObject != null) gn = cc.gameObject.name ?? "-"; } catch { }
                LogSel("sel_getter", "sel_getter=ok go=" + gn);
                return h;
            }
            catch { LogSel("sel_getter", "sel_getter=miss"); return null; }
        }

        private static object GetHandlerData(object h, out string via, out string did)
        {
            via = "-"; did = null;
            if (h == null) return null;
            object data = null;
            try
            {
                string offp;
                data = ReadDataByOffset(h, out offp);
                if (data != null) via = "ptr";
            }
            catch { }
            if (data == null) { try { data = GameBridge.Prop(h, "UserRoomItemPlacementData"); } catch { } }
            if (data != null && via == "-") via = "prop";
            if (data == null)
            {
                try
                {
                    var f = h.GetType().GetField("_userRoomItemPlacementData",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null) data = f.GetValue(h);
                }
                catch { }
                if (data == null) { try { data = GameBridge.Prop(h, "_userRoomItemPlacementData"); } catch { } }
                if (data != null) via = "field";
            }
            if (data != null) { try { did = IdOr(data); } catch { } }
            LogPosErr(did ?? "-", (via == "ptr" ? "sel_data via=ptr id=" : "sel_data via=" + via + " id=") + (did ?? "-"));
            return data;
        }

        private static object PickHandlerWithData(object hit, out string dataId, out int lv)
        {
            dataId = null; lv = -1;
            try
            {
                var comp = hit as UnityEngine.Component;
                object node = comp != null ? comp.gameObject : (hit as UnityEngine.GameObject);
                Type ht = GameBridge.T("RoomItemObjectHandler");
                for (int d = 0; node != null && d < 10; d++)
                {
                    if (ht != null)
                    {
                        object[] arr = null;
                        try { arr = (node as UnityEngine.GameObject)?.GetComponentsInChildren(Il2CppInterop.Runtime.Il2CppType.From(ht), true); } catch { }
                        if (arr != null)
                        {
                            for (int i = 0; i < arr.Length; i++)
                            {
                                object h = arr[i];
                                if (h == null) continue;
                                object data = null;
                                try { data = GameBridge.Prop(h, "UserRoomItemPlacementData"); } catch { }
                                string did = data == null ? null : IdOr(data);
                                if (data == null || string.IsNullOrEmpty(did)) continue;
                                dataId = did; lv = d;
                                string gn = "-";
                                try { var cc = h as UnityEngine.Component; if (cc != null && cc.gameObject != null) gn = cc.gameObject.name ?? "-"; } catch { }
                                GameBridge.Log("sel_pick go=" + gn + " data_id=" + did + " lv=" + d);
                                return h;
                            }
                        }
                    }
                    object tr = GameBridge.Prop(node, "transform");
                    object p = tr == null ? null : GameBridge.Prop(tr, "parent");
                    node = p == null ? null : GameBridge.Prop(p, "gameObject");
                }
            }
            catch { }
            return null;
        }

        public static object GetSelectedHandler()
        {
            try
            {
                object gh0 = GetSelectedByGetter();
                if (gh0 != null)
                {
                    string did0; int lv0;
                    object pk0 = PickHandlerWithData(gh0, out did0, out lv0);
                    object pick0 = pk0 ?? gh0;
                    if (pk0 == null) GameBridge.Log("sel_no_data=1");
                    string gn0 = "-";
                    try { var c0 = pick0 as UnityEngine.Component; if (c0 != null && c0.gameObject != null) gn0 = c0.gameObject.name ?? "-"; } catch { }
                    GameBridge.Log("sel_handler=found go=" + gn0);
                    CacheSel(pick0);
                    return pick0;
                }
                Type rt = GameBridge.T("CurrentSelectRoomObject");
                Type open = GameBridge.T("IVariableReader`1");
                object cur = null;
                object reader = null;
                if (rt != null && open != null)
                {
                    try { reader = GameBridge.Resolve(open.MakeGenericType(rt)); } catch { }
                    if (reader != null)
                    {
                        foreach (MethodInfo m in reader.GetType().GetMethods(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (m.GetParameters().Length != 0) continue;
                            if (m.Name != "Read" && m.Name != "Get" && m.Name != "get_Value") continue;
                            try { cur = m.Invoke(reader, null); } catch { }
                            if (cur != null) break;
                        }
                    }
                }
                if (!_selProbeLogged)
                {
                    _selProbeLogged = true;
                    string rtName = "-", valName = "-", flds = "-";
                    try { rtName = rt == null ? "-" : rt.Name; } catch { }
                    try { valName = cur == null ? "null" : cur.GetType().Name; } catch { }
                    try
                    {
                        if (cur != null)
                        {
                            var fs2 = cur.GetType().GetFields(
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            var names = new System.Collections.Generic.List<string>();
                            for (int i = 0; i < fs2.Length && names.Count < 3; i++) names.Add(fs2[i].Name);
                            flds = string.Join(",", names.ToArray());
                        }
                    }
                    catch { }
                    GameBridge.Log("sel_probe reader=" + rtName + " value=" + valName + " fields=" + flds);
                }
                object h = null;
                if (cur != null)
                {
                    try { if (GameBridge.Prop(cur, "UserRoomItemPlacementData") != null) h = cur; } catch { }
                    if (h == null) { try { object fh = GameBridge.Prop(cur, "RoomItemObjectHandler"); if (fh != null) h = fh; } catch { } }
                    object go = null;
                    if (h == null)
                    {
                        try
                        {
                            var gm = cur.GetType().GetMethod("get_currentSelectedGameObject",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (gm != null) go = gm.Invoke(cur, null);
                        }
                        catch { }
                        if (go == null) { try { go = GameBridge.Prop(cur, "currentSelectedGameObject"); } catch { } }
                        if (go == null) { try { go = GameBridge.Prop(cur, "CurrentSelectedGameObject"); } catch { } }
                        h = HandlerFromGo(go);
                    }
                    if (h == null && cur is UnityEngine.Component cc0) h = HandlerFromGo(cc0.gameObject);
                }
                if (h == null) h = RayHandler();
                if (h == null) { LogSel("sel_none", "sel_none=1"); return null; }
                string didF; int lvF;
                object pk = PickHandlerWithData(h, out didF, out lvF);
                object pick = pk ?? h;
                if (pk == null) GameBridge.Log("sel_no_data=1");
                string gn = "-";
                try { var hc = pick as UnityEngine.Component; if (hc != null && hc.gameObject != null) gn = hc.gameObject.name ?? "-"; } catch { }
                GameBridge.Log("sel_handler=found go=" + gn);
                GameBridge.Log("sel_hit=1 go=" + gn);
                CacheSel(pick);
                return pick;
            }
            catch { LogSel("sel_none", "sel_none=1"); return null; }
        }

        private static object HandlerFromGo(object g)
        {
            if (g == null) return null;
            try
            {
                UnityEngine.GameObject go = g as UnityEngine.GameObject;
                if (go == null) { var gc = g as UnityEngine.Component; if (gc != null) go = gc.gameObject; }
                if (go == null) return null;
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht == null) return null;
                var c = go.GetComponent(Il2CppInterop.Runtime.Il2CppType.From(ht));
                if (c != null) return c;
                var arr = go.GetComponentsInChildren(Il2CppInterop.Runtime.Il2CppType.From(ht), true);
                if (arr != null && arr.Length > 0) return arr[0];
            }
            catch { }
            return null;
        }

        private static int ArrLen(object a)
        {
            if (a == null) return -1;
            try { var arr = a as System.Array; if (arr != null) return arr.Length; } catch { }
            try { object c = GameBridge.Prop(a, "Length"); if (c != null) return Convert.ToInt32(c); } catch { }
            return -1;
        }

        private static object ArrItem(object a, int i)
        {
            if (a == null) return null;
            try { var arr = a as System.Array; if (arr != null) return arr.GetValue(i); } catch { }
            try
            {
                var m = a.GetType().GetMethod("get_Item",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(int) }, null);
                if (m != null) return m.Invoke(a, new object[] { i });
            }
            catch { }
            return null;
        }

        private static object PathToHandler(object collider)
        {
            object node = collider == null ? null : GameBridge.Prop(collider, "gameObject");
            for (int d = 0; d < 8 && node != null; d++)
            {
                object h = HandlerFromGo(node);
                if (h != null) return h;
                object tr = GameBridge.Prop(node, "transform");
                object p = tr == null ? null : GameBridge.Prop(tr, "parent");
                node = p == null ? null : GameBridge.Prop(p, "gameObject");
            }
            return null;
        }

        private static object RayHandler()
        {
            try
            {
                var cams = UnityEngine.Camera.allCameras;
                if (cams == null || cams.Length == 0) { GameBridge.Log("sel_ray hit=0 reason=nocam"); return null; }
                for (int a = 0; a < cams.Length; a++)
                {
                    for (int b = a + 1; b < cams.Length; b++)
                    {
                        float da = 0, db = 0;
                        try { da = cams[a].depth; } catch { }
                        try { db = cams[b].depth; } catch { }
                        if (db > da) { var tmp = cams[a]; cams[a] = cams[b]; cams[b] = tmp; }
                    }
                }
                Type ph = GameBridge.T("Physics");
                if (ph == null) { GameBridge.Log("sel_ray hit=0 reason=types"); return null; }
                Type qti = GameBridge.T("QueryTriggerInteraction");
                object collide = null;
                if (qti != null) { try { collide = Enum.Parse(qti, "Collide"); } catch { } }
                MethodInfo ra = null;
                bool useQ = false;
                foreach (MethodInfo m in ph.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name != "RaycastAll") continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 3 || ps[1].ParameterType != typeof(float)) continue;
                    if (ps[2].ParameterType.Name.IndexOf("QueryTriggerInteraction", StringComparison.Ordinal) >= 0)
                    { ra = m; useQ = true; break; }
                    if (ps[2].ParameterType == typeof(int)) { ra = m; useQ = false; }
                }
                if (ra == null) { GameBridge.Log("sel_ray hit=0 reason=method"); return null; }
                for (int ci = 0; ci < cams.Length; ci++)
                {
                    UnityEngine.Camera cam = cams[ci];
                    if (cam == null) continue;
                    string cn = "?";
                    try { cn = cam.name ?? "?"; } catch { }
                    UnityEngine.Ray ray;
                    try { ray = cam.ScreenPointToRay(UnityEngine.Input.mousePosition); }
                    catch { continue; }
                    object[] args = useQ
                        ? new object[] { ray, 200f, collide }
                        : new object[] { ray, 200f, -1 };
                    object res = null;
                    try { res = ra.Invoke(null, args); } catch { continue; }
                    int n = ArrLen(res);
                    for (int i = 0; n > 0 && i < n; i++)
                    {
                        object hitObj = ArrItem(res, i);
                        if (hitObj == null) continue;
                        object col = GameBridge.Prop(hitObj, "collider");
                        object h = PathToHandler(col);
                        if (h == null) continue;
                        string gn = "-";
                        try { var cc = h as UnityEngine.Component; if (cc != null && cc.gameObject != null) gn = cc.gameObject.name ?? "-"; } catch { }
                        float dist = -1;
                        try { dist = Convert.ToSingle(GameBridge.Prop(hitObj, "distance")); } catch { }
                        LogSel("sel_ray", "sel_ray fresh=1 cam=" + cn + " hit=1 go=" + gn + " dist=" + dist.ToString("0.00"));
                        return h;
                    }
                }
                LogSel("sel_ray", "sel_ray hit=0");
                return null;
            }
            catch { GameBridge.Log("sel_ray hit=0 reason=ex"); return null; }
        }

        public static string SelectedId(object handler)
        {
            try
            {
                object d = handler == null ? null : GameBridge.Prop(handler, "UserRoomItemPlacementData");
                if (d == null) d = handler;
                return IdOr(d);
            }
            catch { return null; }
        }

        private static IntPtr PtrOf(object o)
        {
            if (o == null) return IntPtr.Zero;
            try
            {
                var b = o as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
                if (b != null) return b.Pointer;
            }
            catch { }
            try { var p = o.GetType().GetProperty("Pointer"); if (p != null) return (IntPtr)p.GetValue(o); } catch { }
            try { var f = o.GetType().GetField("Pointer"); if (f != null) return (IntPtr)f.GetValue(o); } catch { }
            return IntPtr.Zero;
        }

        private static bool ReadBoolProp(object o, string prop, string field)
        {
            if (o == null) return false;
            try { object v = GameBridge.Prop(o, prop); if (v is bool b1) return b1; } catch { }
            try
            {
                var f = o.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { object v2 = f.GetValue(o); if (v2 is bool b2) return b2; }
            }
            catch { }
            return false;
        }

        private static object ReadObjProp(object o, string prop, string field)
        {
            if (o == null) return null;
            try { object v = GameBridge.Prop(o, prop); if (v != null) return v; } catch { }
            try
            {
                var f = o.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(o);
            }
            catch { }
            return null;
        }

        private static object ReadDataByOffset(object cand, out string off)
        {
            off = "?";
            try
            {
                IntPtr p = PtrOf(cand);
                if (p == IntPtr.Zero) return null;
                IntPtr dp = System.Runtime.InteropServices.Marshal.ReadIntPtr(p, 0xC8);
                off = "0xC8";
                if (dp == IntPtr.Zero) return null;
                object d = RetypeOf("UserRoomItemPlacementData", dp);
                if (d == null && DateTime.UtcNow >= _castLogAt)
                {
                    _castLogAt = DateTime.UtcNow.AddSeconds(1);
                    GameBridge.Log("sel_cast_null type=UserRoomItemPlacementData");
                }
                return d;
            }
            catch { return null; }
        }

        public static bool HandlerEditable(object h, out object chosen, out bool allInit0)
        {
            chosen = h;
            allInit0 = true;
            Type ht = GameBridge.T("RoomItemObjectHandler");
            var cands = new System.Collections.Generic.List<object>();
            if (h != null) cands.Add(h);
            object node = null;
            try
            {
                var comp = h as UnityEngine.Component;
                node = comp != null ? comp.gameObject : (h as UnityEngine.GameObject);
            }
            catch { }
            for (int d = 0; node != null && d < 8; d++)
            {
                try
                {
                    var go = node as UnityEngine.GameObject;
                    if (go != null && ht != null)
                    {
                        object c = go.GetComponent(Il2CppInterop.Runtime.Il2CppType.From(ht));
                        if (c == null) GameBridge.Log("sel_cast_null type=GetComponent");
                        else
                        {
                            bool dup = false;
                            for (int k = 0; k < cands.Count; k++) if (ReferenceEquals(cands[k], c)) { dup = true; break; }
                            if (!dup) cands.Add(c);
                        }
                    }
                }
                catch { }
                try
                {
                    object tr = GameBridge.Prop(node, "transform");
                    object p = tr == null ? null : GameBridge.Prop(tr, "parent");
                    node = p == null ? null : GameBridge.Prop(p, "gameObject");
                }
                catch { break; }
            }
            object firstEd = null;
            bool anyInit = false;
            for (int i = 0; i < cands.Count && i < 8; i++)
            {
                object cand = cands[i];
                bool hasData = false, init = false, zone = false;
                string offd = "?";
                string gn = "-";
                try
                {
                    var cc = cand as UnityEngine.Component;
                    if (cc != null && cc.gameObject != null) gn = cc.gameObject.name ?? "-";
                }
                catch { }
                try
                {
                    object data = ReadDataByOffset(cand, out offd);
                    if (data == null) data = ReadObjProp(cand, "UserRoomItemPlacementData", "_userRoomItemPlacementData");
                    hasData = data != null;
                }
                catch { }
                try { init = ReadBoolProp(cand, "IsInitialized", "<IsInitialized>k__BackingField"); } catch { }
                bool zoneKnown = false;
                try
                {
                    zone = ReadObjProp(cand, "ParentPlaceZoneObjectInfo", "_parentPlaceZoneObjectInfo") != null;
                    zoneKnown = true;
                }
                catch { }
                if (init) anyInit = true;
                GameBridge.Log("cand lv=" + i + " go=" + gn + " data=" + (hasData ? 1 : 0) +
                    " init=" + (init ? 1 : 0) + " zone=" + (zone ? 1 : 0) + " off=" + offd +
                    (zoneKnown ? "" : " off_zone=?"));
                if (hasData && firstEd == null)
                {
                    firstEd = cand;
                    GameBridge.Log("editable=ptr");
                }
            }
            allInit0 = !anyInit;
            if (firstEd != null)
            {
                chosen = firstEd;
                GameBridge.Log("sel_editable=1 data=1 init=1 zone=1");
                return true;
            }
            GameBridge.Log("sel_not_editable=1 cands=" + cands.Count);
            if (allInit0) GameBridge.Log("editable=0 visual_only=1");
            return false;
        }

        public static bool ApplyDelSelected(object handler, string id, string mid)
        {
            int before = ItemsNow();
            Rebuilding = true;
            _rebuildAt = DateTime.UtcNow;
            _suppressAllUntil = DateTime.UtcNow.AddSeconds(3);
            if (!string.IsNullOrEmpty(id)) SetSuppress("add", id, 500);
            GameBridge.Log("apply_guard=1");
            string dvia, didv;
            object data = GetHandlerData(handler, out dvia, out didv);
            if (string.IsNullOrEmpty(id)) id = didv;
            bool offOk = false;
            try { offOk = OfficialDelete(id); } catch { }
            bool urdOk = false;
            int nb = -1, na = -1;
            bool hasData = data != null;
            if (!hasData)
            {
                GameBridge.Log("urd_skip=no_data");
            }
            else if (!offOk)
            {
                try
                {
                    object hu = HostUrd;
                    object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                    nb = CountList(list);
                    IntPtr hp = PtrOf(data);
                    string didPtr = IdOr(data);
                    if (hp != IntPtr.Zero && nb > 0)
                    {
                        for (int i = 0; i < nb; i++)
                        {
                            if (PtrOf(ListItem(list, i)) != hp) continue;
                            ListRemoveAt(list, i);
                            na = CountList(list);
                            GameBridge.Log("urd_ptr_match found=1 idx=" + i + " n_before=" + nb + " n_after=" + na);
                            urdOk = true;
                            break;
                        }
                        if (!urdOk) GameBridge.Log("urd_ptr_match found=0 n=" + nb);
                    }
                    else GameBridge.Log("urd_ptr_match found=0 n=" + (nb < 0 ? 0 : nb));
                    if (!urdOk && !string.IsNullOrEmpty(didPtr))
                    {
                        int n2 = CountList(list);
                        for (int i = 0; i < n2; i++)
                        {
                            string iid = IdOr(ListItem(list, i));
                            if (!(string.Equals(iid, didPtr, StringComparison.Ordinal) ||
                                  string.Equals(iid, didPtr, StringComparison.OrdinalIgnoreCase))) continue;
                            ListRemoveAt(list, i);
                            na = CountList(list);
                            GameBridge.Log("urd_id_match found=1 idx=" + i + " n_before=" + n2 + " n_after=" + na);
                            urdOk = true;
                            break;
                        }
                    }
                    if (!urdOk) GameBridge.Log("urd_match none=1 n=" + (nb < 0 ? 0 : nb));
                }
                catch { }
            }
            bool vis = false;
            try
            {
                var comp = handler as UnityEngine.Component;
                var go = comp == null ? null : comp.gameObject;
                if (go != null) { go.SetActive(false); vis = true; GameBridge.Log("del_via=deactivate go=" + (go.name ?? "-")); }
            }
            catch { }
            if (!string.IsNullOrEmpty(id)) _knownIds.Remove(id);
            Rebuilding = false;
            _rebuildAt = DateTime.MinValue;
            GameBridge.Log("apply_guard=0 ok=1");
            int after = ItemsNow();
            ApplyCtx();
            if (!offOk)
            {
                if (urdOk) GameBridge.Log("del_via=handler+urd id=" + id);
                else GameBridge.Log("del_via=visual_only id=" + id);
            }
            GameBridge.Log("p4_apply op=del mode=single mid=" + mid + " items_before=" + before +
                " items_after=" + after + " ok=1" + ((urdOk || offOk) ? "" : " visual_only=1"));
            try { if (vis || urdOk || offOk) CancelVisual(id, true); } catch { }
            LastSelHandler = null;
            LastSelId = null;
            Rebuilding = false;
            _rebuildAt = DateTime.MinValue;
            GameBridge.Log("rebuilding=reset");
            return vis || urdOk || offOk;
        }

        public static string FirstId()
        {
            // HostUrd first (same source as URD removal)
            try
            {
                object hu = HostUrd;
                object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                int n = CountList(list);
                if (n > 0)
                {
                    string hid = IdOr(ListItem(list, 0));
                    if (!string.IsNullOrEmpty(hid))
                    {
                        GameBridge.Log("first_id src=hosturd id=" + hid + " n=" + n);
                        return hid;
                    }
                }
            }
            catch { }
            // fallback: scene handler
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(
                        Il2CppInterop.Runtime.Il2CppType.From(ht));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        UnityEngine.Object o = null;
                        try { o = arr[i]; } catch { continue; }
                        if (o == null) continue;
                        string hid = null;
                        try
                        {
                            object d = GameBridge.Prop(o, "UserRoomItemPlacementData");
                            hid = d == null ? null : StrId(GameBridge.Prop(d, "RoomItemPlacementId"));
                        }
                        catch { }
                        if (!string.IsNullOrEmpty(hid))
                        {
                            GameBridge.Log("first_id src=handler id=" + hid);
                            return hid;
                        }
                    }
                }
            }
            catch { }
            GameBridge.Log("first_id fail reason=empty");
            return null;
        }

        public static string FirstItem()
        {
            try
            {
                RefreshHandlers();
                for (int i = 0; i < _handlers.Count; i++)
                {
                    object d = GameBridge.Prop(_handlers[i], "UserRoomItemPlacementData");
                    string it = d == null ? null : StrId(GameBridge.Prop(d, "RoomItemId"));
                    if (!string.IsNullOrEmpty(it)) return it;
                }
            }
            catch { }
            return null;
        }

        public static string FirstZone() { return "-"; }
        public static string FirstParent() { return "-"; }

        public static string FirstPos()
        {
            // selected first
            try
            {
                object sel = LastSelHandler;
                object d = sel == null ? null : GameBridge.Prop(sel, "UserRoomItemPlacementData");
                if (d != null)
                {
                    object pos = GameBridge.Prop(d, "PlacedPosition");
                    float x = F(pos, "x"), y = F(pos, "y"), z = F(pos, "z"), r = 0;
                    try { r = Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation")); } catch { }
                    string idv = IdOr(d) ?? "-";
                    if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y) ||
                        float.IsNaN(z) || float.IsInfinity(z))
                    {
                        GameBridge.Log("add_src id=" + idv + " nan=1 src=sel");
                        return "0|0|0|0";
                    }
                    GameBridge.Log("add_src id=" + idv + " pos=" + N(x) + "," + N(y) + "," + N(z) +
                        " rot=" + N(r) + " src=sel");
                    return N(x) + "|" + N(y) + "|" + N(z) + "|" + N(r);
                }
            }
            catch { }
            // hosturd
            try
            {
                object hu = HostUrd;
                object hl = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                int hcnt = CountList(hl);
                if (hcnt > 0)
                {
                    object pl = ListItem(hl, 0);
                    object pos = GameBridge.Prop(pl, "PlacedPosition");
                    float x = F(pos, "x"), y = F(pos, "y"), z = F(pos, "z"), r = 0;
                    try { r = Convert.ToSingle(GameBridge.Prop(pl, "PlacedRotation")); } catch { }
                    string idv = StrId(GameBridge.Prop(pl, "RoomItemPlacementId")) ?? "-";
                    if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y) ||
                        float.IsNaN(z) || float.IsInfinity(z))
                    {
                        GameBridge.Log("add_src id=" + idv + " nan=1 src=default");
                        return "0|0|0|0";
                    }
                    GameBridge.Log("add_src id=" + idv + " idx=0 pos=" + N(x) + "," + N(y) + "," + N(z) +
                        " rot=" + N(r) + " src=hosturd");
                    return N(x) + "|" + N(y) + "|" + N(z) + "|" + N(r);
                }
            }
            catch { }
            GameBridge.Log("add_src id=- src=default");
            return "0|0|0|0";
        }

        private static void ApplyCtx()
        {
            try
            {
                int rooms = -1, placed = -1, handlers = -1;
                try { rooms = GameBridge.CountLoadedRooms(); } catch { }
                try { placed = GameBridge.PlacedRoomObjectCount(out _); } catch { }
                try { handlers = GameBridge.CountHandlersInScene(GameBridge.ActiveSceneName()); } catch { }
                GameBridge.Log("apply_ctx rooms=" + rooms + " placed=" + placed + " handlers=" + handlers +
                    " urd_null=" + (HostUrd == null ? 1 : 0) + " scene=" + GameBridge.ActiveSceneName());
            }
            catch { }
        }

        private static DateTime _itemsLogAt = DateTime.MinValue;
        private static DateTime _itemsSkewAt = DateTime.MinValue;
        private static int _itemsOkLoggedN = -2;

        private static int ItemsNow()
        {
            int h = -1, probe = -1, urdN = -1;
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(
                        Il2CppInterop.Runtime.Il2CppType.From(ht));
                    h = arr == null ? 0 : arr.Length;
                }
            }
            catch { }
            try { probe = GameBridge.PlacedRoomObjectCount(out _); } catch { }
            try
            {
                object hu = HostUrd;
                object l = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                urdN = CountList(l);
            }
            catch { }
            int h4 = h >= 4 ? h - 4 : -1;
            if (DateTime.UtcNow >= _itemsLogAt)
            {
                _itemsLogAt = DateTime.UtcNow.AddSeconds(1);
                GameBridge.Log("items_probe=" + probe + " items_handler4=" + h4 + " items_urd=" + urdN);
            }
            int n = urdN >= 0 ? urdN : (probe >= 0 ? probe : h4);
            if (n >= 0 && _itemsOkLoggedN != n)
            {
                _itemsOkLoggedN = n;
                if (urdN >= 0) GameBridge.Log("items_now ok n=" + n + " items_src=urd");
                else if (probe >= 0) GameBridge.Log("items_now ok n=" + n + " items_src=probe");
                else GameBridge.Log("items_now ok n=" + n + " items_src=handler4");
            }
            if (n < 0) GameBridge.Log("items_now fail urd=- list=-");
            return n;
        }

        private static bool BadNum(float x, float y, float z, float r)
        {
            return float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y) ||
                   float.IsNaN(z) || float.IsInfinity(z);
        }

        private static void ApplyOp15(string[] q, string raw)
        {
            _applying = true;
            try { ApplyOp15Core(q, raw); }
            finally { _applying = false; }
        }

        private static void ApplyOp15Core(string[] q, string raw)
        {
            string op = q[4], mid = q[5], id = q[6];
            string scene = "-";
            try { scene = GameBridge.ActiveSceneName(); } catch { }
            GameBridge.Log("p4_apply_enter op=" + op + " id=" + id + " scene=" + scene +
                " edit_loaded=" + (GameBridge.IsEditSceneLoaded() ? 1 : 0));
            if (string.IsNullOrEmpty(id) || id == "-")
            {
                GameBridge.Log("p4_rx_unhandled op=" + op + " reason=no_id scene=" + scene);
                return;
            }
            // d280: HostUrdTick keeps HostUrd bound every second; EnsureHostUrd (full handler scan + logs) only
            // when it is still null, instead of on every received move/add message.
            if (HostUrd == null) EnsureHostUrd();
            if (HostUrd == null)
            {
                GameBridge.Log("p4_rx_unhandled op=" + op + " reason=no_hosturd scene=" + scene);
                return;
            }
            uint midU = 0;
            uint.TryParse(mid, out midU);
            if (midU != 0 && _seenMid.Contains(midU))
            {
                GameBridge.Log("p4_dup15 mid=" + midU + " op=" + op + " id=" + id + " why=mid");
                Ack(midU, true, "dup");
                return;
            }
            long seq15 = 0; long.TryParse(q[1], out seq15);
            string sender15 = !string.IsNullOrEmpty(_curFrom) && _curFrom != "-" ? _curFrom : (q[3] ?? "0");
            try
            {
                string oldS15;
                if (_lastSender.TryGetValue(id, out oldS15) && oldS15 != sender15)
                {
                    _lastSeq.Remove(id);
                    _lastSender[id] = sender15;
                }
                long prev15;
                if (seq15 > 0 && _lastSeq.TryGetValue(id, out prev15) && seq15 <= prev15)
                {
                    GameBridge.Log("p4_dup15 mid=" + mid + " op=" + op + " id=" + id + " why=seq seq=" + seq15 + " last=" + prev15);
                    if (midU != 0) Ack(midU, true, "dup");
                    return;
                }
            }
            catch { }
            if (op == "del")
            {
                bool dok = ApplySingleDel(id, mid);
                if (dok) { _apN++; CntDelOk++; }
                if (midU != 0) { if (dok) _seenMid.Add(midU); Ack(midU, dok, dok ? "ok" : "err"); }
                if (dok && seq15 > 0) { _lastSeq[id] = seq15; _lastSender[id] = sender15; }
                if (!dok) RetryOp("del", mid, midU, raw);
                return;
            }
            if (op == "add")
            {
                float x, y, z, r;
                TryF(q[10], out x); TryF(q[11], out y);
                TryF(q[12], out z); TryF(q[13], out r);
                int ib = ItemsNow();
                float? voffR = null, scaleR = null;
                if (q.Length > 15 && !string.IsNullOrEmpty(q[15])) { try { voffR = Convert.ToSingle(q[15], System.Globalization.CultureInfo.InvariantCulture); } catch { } }
                if (q.Length > 16 && !string.IsNullOrEmpty(q[16])) { try { scaleR = Convert.ToSingle(q[16], System.Globalization.CultureInfo.InvariantCulture); } catch { } }
                float? rotSpdR = null;
                if (q.Length > 17 && !string.IsNullOrEmpty(q[17])) { try { rotSpdR = Convert.ToSingle(q[17], System.Globalization.CultureInfo.InvariantCulture); } catch { } }
                GameBridge.Log("voff_recv=" + (voffR.HasValue ? N(voffR.Value) : "null") + " rotspeed_recv=" + (rotSpdR.HasValue ? N(rotSpdR.Value) : "null"));
                bool aok = ApplySingleAdd(id, q[7], q[8], q[9], mid, x, y, z, r, voffR, scaleR, rotSpdR);
                if (aok)
                {
                    _apN++;
                    SetSuppress("add", id, 500);
                    GameBridge.Log("add_apply id=" + id + " items_before=" + ib + " items_after=" + ItemsNow() + " ok=1");
                }
                if (midU != 0) { if (aok) _seenMid.Add(midU); Ack(midU, aok, aok ? "ok" : LastAddErr); }
                if (aok && seq15 > 0) { _lastSeq[id] = seq15; _lastSender[id] = sender15; }
                if (!aok) RetryOp("add", mid, midU, raw);
                return;
            }
            if (op == "custom")
            {
                bool cok = false;
                string cerr = null;
                try
                {
                    object sel = GetSelectedHandler();
                    object data = sel == null ? null : GameBridge.Prop(sel, "UserRoomItemPlacementData");
                    object cust = data == null ? null : GameBridge.Prop(data, "userCustomRoomItemData");
                    if (data == null) cerr = "no_sel";
                    else if (cust == null) cerr = "no_custom";
                    else
                    {
                        try { GameBridge.SetProp(data, "userCustomRoomItemData", cust); } catch { }
                        object hu = HostUrd;
                        cok = GameBridge.RestoreItemsFromUrd(hu, out string rd, out _);
                        if (!cok) cerr = rd ?? "restore";
                    }
                }
                catch (Exception ex) { cerr = ex.GetType().Name; }
                int ca = ItemsNow();
                if (cok) _apN++;
                GameBridge.Log("p4_apply op=custom ok=" + (cok ? 1 : 0) + " items_after=" + ca +
                    (cok ? "" : " err=" + (cerr ?? "gap")) + " mid=" + mid + " id=" + id);
                if (midU != 0) { if (cok) _seenMid.Add(midU); Ack(midU, cok, cok ? "ok" : "err"); }
                if (cok && seq15 > 0) { _lastSeq[id] = seq15; _lastSender[id] = sender15; }
                if (!cok) RetryOp("custom", mid, midU, raw);
                return;
            }
            float mx, my, mz, mr;
            TryF(q[10], out mx); TryF(q[11], out my);
            TryF(q[12], out mz); TryF(q[13], out mr);
            bool mok = ApplySingleMove(id, mx, my, mz, mr, mid);
            _apN++;
            if (mok)
            {
                if ((q.Length > 15 && !string.IsNullOrEmpty(q[15])) ||
                    (q.Length > 16 && !string.IsNullOrEmpty(q[16])) ||
                    (q.Length > 17 && !string.IsNullOrEmpty(q[17])))
                    ApplyMoveNums(id, q);
                if (seq15 > 0) { _lastSeq[id] = seq15; _lastSender[id] = sender15; }
                if (midU != 0) { _seenMid.Add(midU); Ack(midU, true, "ok"); }
            }
            else
            {
                if (midU != 0) Ack(midU, false, "move_fail");
                RetryOp("move", mid, midU, raw);
            }
        }

        private static bool _initFbLogged;
        private static bool _cmdArgLogged;
        private static bool _cmdTypeLogged;
        private static void TryAttachPendingAfterRebuild(string why)
        {
            try
            {
                List<string> pend = new List<string>(_pendingAttach.Keys);
                for (int i = 0; i < pend.Count; i++)
                {
                    string cid = pend[i];
                    string pidStr;
                    if (!_pendingAttach.TryGetValue(cid, out pidStr)) continue;
                    try
                    {
                        object ph = FindParentHandlerById(pidStr);
                        if (ph == null || !HandlerInitialized(ph)) continue;
                        object pdata = ph == null ? null : GameBridge.Prop(ph, "UserRoomItemPlacementData");
                        object pidObj = pdata == null ? null : GameBridge.Prop(pdata, "RoomItemPlacementId");
                        object ch = FindHandlerById(cid);
                        object cdata = ch == null ? null : GameBridge.Prop(ch, "UserRoomItemPlacementData");
                        if (ch == null || cdata == null || pidObj == null) continue;
                        object urdC2 = null; try { urdC2 = FindUrdData(cid); } catch { }
                        if (urdC2 != null) { cdata = urdC2; RelinkHandlerData(ch, urdC2); }
                        string curParent2 = StrId(GameBridge.Prop(cdata, "ParentRoomItemPlacementId")) ?? "";
                        if (!string.Equals(curParent2, pidStr, StringComparison.OrdinalIgnoreCase))
                        {
                            _pendingAttach.Remove(cid);
                            _pendingAttachAt.Remove(cid);
                            _attachTries.Remove(cid);
                            _attachSince.Remove(cid);
                            GameBridge.Log("attach_stale id=" + cid + " via=rebuild want=" + pidStr + " cur=" + (curParent2 == "" ? "-" : curParent2));
                            continue;
                        }
                        Invoke(cdata, "UpdateParentPlacementId", pidObj);
                        var pComp2 = ph as UnityEngine.Component;
                        var pt2 = pComp2 != null ? pComp2.transform : null;
                        bool sp2 = false;
                        if (pt2 != null)
                        {
                            try { sp2 = Invoke2(ch, "SetParentAsync", pt2, Il2CppSystem.Threading.CancellationToken.None); } catch { }
                            if (sp2) GameBridge.Log("attach_setparent id=" + cid + " parent=" + pidStr);
                            else LogAttachSkip(cid, _invoke2Err == "no_method" ? "no_method" : "invoke_fail", _invoke2Err);
                        }
                        else LogAttachSkip(cid, "no_pt", "-");
                        if (!sp2) continue;
                        Invoke(ch, "UpdatePosition");
                        try { Invoke(ch, "UpdateRotation"); } catch { }
                        _pendingAttach.Remove(cid);
                        _pendingAttachAt.Remove(cid);
                        _attachTries.Remove(cid);
                        _attachSince.Remove(cid);
                        _attachRestored.Remove(cid);
                        GameBridge.Log("attach_apply id=" + cid + " parent=" + pidStr);
                        GameBridge.Log("attach_apply_after_rebuild id=" + cid + " via=" + (why ?? "-"));
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>d280: apply a parent/zone change to a placement (URD data) and reattach the handler transform.
        /// Returns true when the handler is attached synchronously; otherwise queues _pendingAttach (retried in Tick).</summary>
        private static void ApplyHandlerZoneInfo(object handler, string zoneIdStr)
        {
            try
            {
                if (handler == null || string.IsNullOrEmpty(zoneIdStr) || zoneIdStr == "-") return;
                object zid = MakeZoneId(zoneIdStr);
                if (zid == null) return;
                object link = null;
                try { link = GameBridge.Prop(handler, "RoomPlaceZoneIdLinkage"); } catch { }
                if (link == null) { try { link = FindFirstOf("RoomPlaceZoneIdLinkage"); } catch { } }
                if (link == null) return;
                object info = null;
                try { info = InvokeRet(link, "GetRoomPlaceZoneObjectInfo", zid); } catch { }
                if (info == null) return;
                bool ok = false;
                try { ok = Invoke(handler, "SetParentPlaceZone", info); } catch { }
                GameBridge.Log("zone_info_set zone=" + zoneIdStr + " ok=" + (ok ? 1 : 0));
            }
            catch { }
        }

        private static bool ApplyReparentAndAttach(string id, object handler, object data, string newParent, string newZone, string via)
        {
            if (data == null) return false;
            string destParent = string.IsNullOrEmpty(newParent) || newParent == "-" ? "" : newParent.Trim();
            string oldZone = "";
            try { oldZone = StrId(GameBridge.Prop(data, "RoomPlaceZoneId")) ?? ""; } catch { }
            try
            {
                if (destParent.Length == 0)
                {
                    var pbf = data.GetType().GetField("<ParentRoomItemPlacementId>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (pbf != null) pbf.SetValue(data, null);
                    else { try { GameBridge.SetProp(data, "ParentRoomItemPlacementId", null); } catch { } }
                }
                else
                {
                    object pidObj = MakePlacementId(destParent);
                    if (pidObj != null)
                    {
                        if (!Invoke(data, "UpdateParentPlacementId", pidObj))
                        { try { GameBridge.SetProp(data, "ParentRoomItemPlacementId", pidObj); } catch { } }
                    }
                }
            }
            catch { }
            try
            {
                if (!string.IsNullOrEmpty(newZone) && newZone != "-") SetIdField(data, "RoomPlaceZoneId", newZone);
            }
            catch { }
            if (handler == null) return false;
            RelinkHandlerData(handler, data);
            bool zoneChanged = false;
            try { zoneChanged = !string.IsNullOrEmpty(newZone) && newZone != "-" && !string.Equals(oldZone, newZone, StringComparison.OrdinalIgnoreCase); } catch { }
            if (zoneChanged) ApplyHandlerZoneInfo(handler, newZone);
            bool attached = false;
            try
            {
                if (destParent.Length == 0)
                {
                    object hz = null; try { hz = GameBridge.Prop(data, "RoomPlaceZoneId"); } catch { }
                    object zpt = null; try { zpt = InvokeRet(handler, "GetRoomItemParentTransform", hz); } catch { }
                    UnityEngine.Transform zt = zpt as UnityEngine.Transform;
                    var c = handler as UnityEngine.Component;
                    UnityEngine.Transform tr = c == null ? null : c.transform;
                    if (zt != null && tr != null)
                    {
                        bool same = false;
                        try { IntPtr pa = PtrOf(tr.parent), pb = PtrOf(zt); same = pa != IntPtr.Zero && pa == pb; } catch { }
                        if (same) attached = true;
                        else
                        {
                            bool sp = false;
                            try { sp = Invoke2(handler, "SetParentAsync", zt, Il2CppSystem.Threading.CancellationToken.None); } catch { }
                            if (!sp) { try { tr.SetParent(zt, true); sp = true; } catch { } }
                            attached = sp;
                            GameBridge.Log("state_detach id=" + id + " parent_was=- via=zone ok=" + (sp ? 1 : 0) + " why=" + (via ?? "-"));
                        }
                    }
                    else GameBridge.Log("state_detach_skip id=" + id + " reason=no_zone_parent");
                }
                else
                {
                    object ph = FindParentHandlerById(destParent);
                    if (ph != null && HandlerInitialized(ph))
                    {
                        var pc = ph as UnityEngine.Component;
                        UnityEngine.Transform pt = pc == null ? null : pc.transform;
                        if (pt != null)
                        {
                            bool sp = false;
                            try { sp = Invoke2(handler, "SetParentAsync", pt, Il2CppSystem.Threading.CancellationToken.None); } catch { }
                            if (sp) { attached = true; GameBridge.Log("state_attach id=" + id + " parent=" + destParent); }
                            else LogAttachSkip(id, _invoke2Err == "no_method" ? "no_method" : "invoke_fail", _invoke2Err);
                        }
                        else LogAttachSkip(id, "no_pt", "-");
                    }
                }
            }
            catch { }
            if (!attached && destParent.Length > 0)
            {
                try
                {
                    _pendingAttach[id] = destParent;
                    _pendingAttachAt[id] = DateTime.UtcNow;
                    GameBridge.Log("state_attach_wait id=" + id + " parent=" + destParent + " h=" + (handler != null ? 1 : 0));
                }
                catch { }
            }
            else if (attached)
            {
                try { _pendingAttach.Remove(id); _pendingAttachAt.Remove(id); _attachTries.Remove(id); _attachSince.Remove(id); _attachRestored.Remove(id); } catch { }
            }
            try { Invoke(handler, "UpdatePosition"); } catch { }
            try { Invoke(handler, "UpdateRotation"); } catch { }
            return attached;
        }

        private static bool ApplySingleMove(string id, float x, float y, float z, float rot, string mid)
        {
            if (!_initFbLogged) { _initFbLogged = true; GameBridge.Log("init_fallback=removed"); }
            bool ok = false; string merr = null; string mvia = "-";
            bool hadEx = false;
            float fx = 0, fy = 0, fz = 0;
            object data = null, handler = null;
            try
            {
                RefreshHandlers();
                for (int i = 0; i < _handlers.Count; i++)
                {
                    object d = GameBridge.Prop(_handlers[i], "UserRoomItemPlacementData");
                    if (d == null || !string.Equals(IdOr(d), id, StringComparison.OrdinalIgnoreCase)) continue;
                    handler = _handlers[i]; break;
                }
                if (handler == null)
                {
                    handler = FindHandlerById(id);
                    if (handler != null) GameBridge.Log("handler_fb=scan id=" + id);
                }
                // d280: the URD list entry is the single source of truth; handler._userRoomItemPlacementData
                // may be a detached clone after UpdateRotation(float) -> relink before visual updates.
                try { data = FindUrdData(id); } catch { }
                if (data == null && handler != null) data = GameBridge.Prop(handler, "UserRoomItemPlacementData");
                if (data == null) merr = handler == null ? "handler_miss" : "data_null";
                else if (BadNum(x, y, z, rot)) merr = "nan";
                else
                {
                    try { if (ReadPos(data, out float rx, out float ry, out float rz)) { fx = rx; fy = ry; fz = rz; } } catch { }
                    var comp = handler as UnityEngine.Component;
                    var tr = comp == null ? null : comp.transform;
                    try
                    {
                        try { GameBridge.SetProp(data, "PlacedRotation", rot); } catch { }
                        bool posSet = SetNullableVector3(data, "PlacedPosition", x, y, z);
                        if (!posSet) { try { WriteNative(data, x, y, z, rot); } catch { } }
                        if (handler != null)
                        {
                            RelinkHandlerData(handler, data);
                            bool upd = false;
                            try { upd = Invoke(handler, "UpdatePosition"); } catch { }
                            try { Invoke(handler, "UpdateRotation"); } catch { }
                            if (upd) { mvia = "update"; GameBridge.Log("move_via=update pos=" + N(x) + "," + N(y) + "," + N(z) + " rot=" + N(rot)); }
                            if (mvia == "-" && tr != null)
                            {
                                try
                                {
                                    float voff = 0f; try { float? vq = ReadNullableF(data, "VerticalOffset"); if (vq.HasValue) voff = vq.Value; } catch { }
                                    tr.localPosition = new UnityEngine.Vector3(x, y + voff, z);
                                    mvia = "local"; GameBridge.Log("move_fallback=local");
                                }
                                catch (Exception e) { hadEx = true; GameBridge.Log("move_apply_err=" + Trunc(e.Message, 80)); }
                            }
                        }
                        else { mvia = "data"; }
                    }
                    catch (Exception e) { hadEx = true; GameBridge.Log("move_apply_err=" + Trunc(e.Message, 80)); merr = merr ?? "apply_ex"; }
                }
            }
            catch (Exception e) { hadEx = true; GameBridge.Log("move_apply_err=" + Trunc(e.Message, 80)); merr = merr ?? "apply_ex"; }
            // verify by result
            string verify = "-";
            bool pendingVisual = false;
            if (merr == null)
            {
                bool vpos = false, vlocal = false, vdata = false;
                try
                {
                    var comp2 = handler as UnityEngine.Component;
                    var tr2 = comp2 == null ? null : comp2.transform;
                    if (tr2 != null)
                    {
                        float voff2 = 0f; try { float? vq = ReadNullableF(data, "VerticalOffset"); if (vq.HasValue) voff2 = vq.Value; } catch { }
                        var pl2 = tr2.localPosition;
                        vlocal = Math.Abs(pl2.x - x) < 1e-3f && Math.Abs(pl2.y - (y + voff2)) < 1e-3f && Math.Abs(pl2.z - z) < 1e-3f;
                        var pw2 = tr2.position;
                        vpos = Math.Abs(pw2.x - x) < 1e-3f && Math.Abs(pw2.y - y) < 1e-3f && Math.Abs(pw2.z - z) < 1e-3f;
                    }
                }
                catch { }
                try
                {
                    object pp = data == null ? null : GameBridge.Prop(data, "PlacedPosition");
                    if (pp != null)
                    {
                        float dx = F(pp, "x"), dy = F(pp, "y"), dz = F(pp, "z");
                        vdata = Math.Abs(dx - x) < 1e-3f && Math.Abs(dy - y) < 1e-3f && Math.Abs(dz - z) < 1e-3f;
                    }
                }
                catch { }
                bool vrot = false;
                try
                {
                    float dr = Convert.ToSingle(GameBridge.Prop(data, "PlacedRotation"));
                    vrot = Math.Abs(dr - rot) < 0.5f;
                }
                catch { }
                bool vrottr = false;
                try
                {
                    var c3 = handler as UnityEngine.Component;
                    var tr3 = c3 == null ? null : c3.transform;
                    if (tr3 != null) vrottr = Mathf.Abs(Mathf.DeltaAngle(tr3.localEulerAngles.y, rot)) < 1.0f;
                }
                catch { }
                GameBridge.Log("move_verify local=" + (vlocal ? 1 : 0) + " data=" + (vdata ? 1 : 0) + " world=" + (vpos ? 1 : 0) +
                    " rotdata=" + (vrot ? 1 : 0) + " rottr=" + (vrottr ? 1 : 0) + " x=" + N(x) + " y=" + N(y) + " z=" + N(z));
                if (handler == null)
                {
                    // data updated, visual not present yet: keep retrying + queue visual restore
                    ok = false; pendingVisual = true; merr = vdata ? "handler_pending" : "handler_miss";
                    if (vdata && vrot)
                    {
                        try
                        {
                            string it = StrId(GameBridge.Prop(data, "RoomItemId")) ?? "-";
                            string zn = StrId(GameBridge.Prop(data, "RoomPlaceZoneId")) ?? "-";
                            QueueVisualCheck(id, it, zn);
                        }
                        catch { }
                    }
                }
                else if ((vlocal || vdata) && vrot) { ok = true; verify = vlocal ? "local" : "data"; }
                else { ok = false; merr = hadEx ? "apply_ex" : "apply_verify"; }
            }
            ApplyCtx();
            GameBridge.Log("p4_apply op=move mode=single mid=" + mid + " id=" + id + " ok=" +
                (ok ? 1 : 0) + (ok ? " pos=" + N(x) + "," + N(y) + "," + N(z) : " err=" + merr) + (pendingVisual ? " pending_visual=1" : ""));
            if (ok)
            {
                GameBridge.Log("move_apply id=" + id + " via=" + mvia + " verify=" + verify + " from=" + N(fx) + "," + N(fy) + "," + N(fz) + " to=" + N(x) + "," + N(y) + "," + N(z));
                _moveCache[id] = new[] { x, y, z, NormDeg(rot) };
                _lastApplied[id] = new[] { x, y, z, NormDeg(rot) };
            }
            return ok;
        }

        private static object MakePlacementId(string id)
        {
            try
            {
                Type t = GameBridge.T("RoomItemPlacementId");
                if (t == null) return null;
                foreach (ConstructorInfo ci in t.GetConstructors(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != typeof(string)) continue;
                    try { return ci.Invoke(new object[] { id }); } catch { }
                }
            }
            catch { }
            return null;
        }

        

        private static bool RemovePlacementById2(string id)
        {
            try
            {
                object hu = HostUrd;
                object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                if (!(list is System.Collections.IList il)) { GameBridge.Log("urd_miss id=" + id); return false; }
                for (int i = 0; i < il.Count; i++)
                {
                    object pl = il[i];
                    if (string.Equals(IdOr(pl), id, StringComparison.OrdinalIgnoreCase))
                    {
                        il.RemoveAt(i);
                        GameBridge.Log("urd_after=" + il.Count);
                        return true;
                    }
                }
                GameBridge.Log("urd_miss id=" + id);
                return false;
            }
            catch { return false; }
        }
        private static bool _dupLogged;
        private static bool _selProbeLogged;
        private static bool _peerSeen;
        private static DateTime _castLogAt = DateTime.MinValue;
        private static DateTime _editApiAt = DateTime.MinValue;
        private static DateTime _editSceneLogAt = DateTime.MinValue;
        private static volatile string _selId;
        public static object LastSelHandler;
        public static string LastSelId;
        private static bool _selSetterTried;

        // ================= d280: URD/handler helpers =================
        private static DateTime _hostUrdCheckAt = DateTime.MinValue;
        private static DateTime _addRetryLogAt = DateTime.MinValue;

        private static bool SamePtr(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            try { IntPtr pa = PtrOf(a), pb = PtrOf(b); return pa != IntPtr.Zero && pa == pb; } catch { return false; }
        }

        /// <summary>d280: keep HostUrd bound on both roles (empty rooms / lobby opened before entering the room /
        /// room reload). GetCurrentUrd returns the real UserRoomDataV2 (see GetCurrentUrd fix).</summary>
        private static void HostUrdTick()
        {
            if (!SessionGate.Active) return;
            if (DateTime.UtcNow < _hostUrdCheckAt) return;
            _hostUrdCheckAt = DateTime.UtcNow.AddSeconds(1);
            try
            {
                string act = "?"; bool editL = false;
                try { act = GameBridge.ActiveSceneName() ?? "?"; } catch { }
                try { editL = GameBridge.IsEditSceneLoaded(); } catch { }
                object cur = null;
                if (P3Link.GuestActive) { try { cur = EnterRoom.CurrentFriendUrd; } catch { } }
                if (cur == null && (editL || act == "S_RoomScene")) { try { cur = GameBridge.GetCurrentUserRoomData(null, out _, out _); } catch { } }
                if (cur == null) { try { cur = EnterRoom.CurrentFriendUrd; } catch { } }
                if (cur == null) return;
                cur = UnwrapUrd(cur);
                if (cur == null) return;
                object list = null;
                try { list = GameBridge.Prop(cur, "UserRoomItemPlacementDataList"); } catch { }
                if (list == null) return;
                if (HostUrd != null && SamePtr(HostUrd, cur)) return;
                int n = CountList(list);
                HostUrd = cur;
                if (LiveUrd == null || !SamePtr(LiveUrd, cur)) LiveUrd = cur;
                GameBridge.Log("hosturd_rebind src=tick n=" + n);
            }
            catch { }
        }

        /// <summary>d280: handler._userRoomItemPlacementData (0xC8) must be the SAME object as the URD list entry.
        /// UpdateRotation(float) (game RVA 0x11F5130) does `data with { PlacedRotation = angle }` (Clone slot 8),
        /// which replaced the handler data with a detached copy; after that every write through the handler left
        /// the URD stale (digest drift) and UpdatePosition/UpdateRotation read stale data. SetUserRoomItemPlacementData
        /// (RVA 0xDBE110) is a pure field write to 0xC8.</summary>
        private static DateTime _relinkLogAt = DateTime.MinValue;
        private static void RelinkHandlerData(object handler, object data)
        {
            try
            {
                if (handler == null || data == null) return;
                object cur = null;
                try { cur = GameBridge.Prop(handler, "UserRoomItemPlacementData"); } catch { }
                if (cur != null && SamePtr(cur, data)) return;
                bool inv = Invoke(handler, "SetUserRoomItemPlacementData", data);
                object after = null;
                try { after = GameBridge.Prop(handler, "UserRoomItemPlacementData"); } catch { }
                if (after == null || !SamePtr(after, data))
                {
                    if (DateTime.UtcNow >= _relinkLogAt)
                    {
                        _relinkLogAt = DateTime.UtcNow.AddSeconds(5);
                        GameBridge.Log("relink_fail inv=" + (inv ? 1 : 0) + " after=" + (after != null ? 1 : 0));
                    }
                }
            }
            catch { }
        }

        private static object MakeNullableFObj(float? v)
        {
            try
            {
                if (v.HasValue) return Activator.CreateInstance(typeof(Il2CppSystem.Nullable<float>), new object[] { v.Value });
                return Activator.CreateInstance(typeof(Il2CppSystem.Nullable<float>));
            }
            catch
            {
                try { return v.HasValue ? new Il2CppSystem.Nullable<float>(v.Value) : new Il2CppSystem.Nullable<float>(); }
                catch { return null; }
            }
        }

        private static void EnsureHostUrd()
        {
            int n = -1;
            try { object hl = HostUrd == null ? null : GameBridge.Prop(HostUrd, "UserRoomItemPlacementDataList"); n = CountList(hl); } catch { }
            object live = null;
            try { live = EnterRoom.CurrentFriendUrd; } catch { }
            if (live == null) { try { live = GameBridge.GetCurrentUserRoomData(null, out _, out _); } catch { } }
            if (live != null)
            {
                live = UnwrapUrd(live);
                object ll = null; try { ll = GetItemList(live, "ensure"); } catch { }
                if (ll != null && !ReferenceEquals(ll, _hostListPtr))
                {
                    long op2 = 0, np2 = 0;
                    try { op2 = GameBridge.PtrOf(_hostListPtr); } catch { }
                    try { np2 = GameBridge.PtrOf(ll); } catch { }
                    _hostListPtr = ll;
                    HostUrd = live;
                    try { n = CountList(ll); } catch { }
                    GameBridge.Log("hosturd_refresh=1 old=0x" + op2.ToString("x") + " new=0x" + np2.ToString("x") + " n=" + n);
                    LogHostUrd("refresh", n);
                    return;
                }
            }
            object cand = null;
            string src = "friend";
            try { cand = EnterRoom.CurrentFriendUrd; } catch { }
            if (cand == null) { src = "cur"; try { cand = GameBridge.GetCurrentUserRoomData(null, out _, out _); } catch { } }
            if (cand != null)
            {
                cand = UnwrapUrd(cand);
                try
                {
                    object cl = GetItemList(cand, "ensure");
                    if (cl != null && !ReferenceEquals(cl, _hostListPtr))
                    {
                        long op2 = 0; try { op2 = GameBridge.PtrOf(_hostListPtr); } catch { }
                        long np2 = 0; try { np2 = GameBridge.PtrOf(cl); } catch { }
                        GameBridge.Log("hosturd_refresh=1 old=0x" + op2.ToString("x") + " new=0x" + np2.ToString("x"));
                        _hostListPtr = cl;
                    }
                }
                catch { }
                HostUrd = cand;
                if (src == "cur") LiveUrd = cand;
                try
                {
                    object hl = GameBridge.Prop(cand, "UserRoomItemPlacementDataList");
                    n = CountList(hl);
                }
                catch { }
                LogHostUrd(src, n);
            }
            try
            {
                int h = -1;
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht != null)
                {
                    var arr = Resources.FindObjectsOfTypeAll(
                        Il2CppInterop.Runtime.Il2CppType.From(ht));
                    h = arr == null ? 0 : arr.Length;
                }
                GameBridge.Log("host_count=" + n + " expect=" + (h - 4) + " diff=" + ((h - 4) - n));
                if (n > 0 && h >= 4 && Math.Abs((h - 4) - n) > 8 && !_dupLogged)
                {
                    _dupLogged = true;
                    GameBridge.Log("dup_inject=1");
                    try { EnterOverlay.ShowToast("重复注入，请重启"); } catch { }
                }
            }
            catch { }
        }

        private static void LogHostUrd(string src, int n)
        {
            string idv = "-";
            try
            {
                object bid = HostUrd == null ? null : GameBridge.Prop(HostUrd, "RoomBaseId");
                if (bid != null) idv = GameBridge.Prop(bid, "Id")?.ToString() ?? "-";
            }
            catch { }
            GameBridge.Log("hosturd n=" + n + " id=" + idv);
            if (src == "friend") GameBridge.Log("hosturd src=friend n=" + n + " id=" + idv);
            else if (src == "cur")
            {
                GameBridge.Log("hosturd src=cur n=" + n + " id=" + idv);
                GameBridge.Log("hosturd src=host_room n=" + n + " id=" + idv);
            }
            else GameBridge.Log("hosturd src=cache n=" + n + " id=" + idv);
        }

        private static void TrySetCount(int n)
        {
            bool ok = false;
            try
            {
                Type cp = GameBridge.T("CurrentPlacedRoomItemCount");
                if (cp != null)
                {
                    object inst = GameBridge.Resolve(cp);
                    if (inst != null)
                    {
                        var bf = inst.GetType().GetField("<Value>k__BackingField",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (bf != null) { bf.SetValue(inst, Convert.ChangeType(n, bf.FieldType)); ok = true; }
                        else if (GameBridge.SetProp(inst, "Value", n)) ok = true;
                    }
                }
            }
            catch { }
            if (ok) GameBridge.Log("count_set n=" + n + " ok=1");
            else GameBridge.Log("count_set n=" + n + " ok=0 reason=no_field");
        }

        private static bool DeleteViaHandler(string id, out int total, out int idx)
        {
            total = -1; idx = -1;
            if (string.IsNullOrEmpty(id))
            {
                GameBridge.Log("del_via=none found=0 no_id=1");
                return false;
            }
            var samples = new System.Collections.Generic.List<string>();
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht == null) return false;
                var arr = Resources.FindObjectsOfTypeAll(
                    Il2CppInterop.Runtime.Il2CppType.From(ht));
                total = arr == null ? 0 : arr.Length;
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object data = null;
                    try { data = GameBridge.Prop(o, "UserRoomItemPlacementData"); } catch { }
                    if (data == null) continue;
                    string hid = null;
                    try { hid = StrId(GameBridge.Prop(data, "RoomItemPlacementId")); } catch { }
                    if (string.IsNullOrEmpty(hid)) continue;
                    if (samples.Count < 3) samples.Add(hid);
                    bool hit = string.Equals(hid, id, StringComparison.Ordinal) ||
                               string.Equals(hid, id, StringComparison.OrdinalIgnoreCase);
                    if (!hit) continue;
                    idx = i;
                    string goName = "-";
                    try
                    {
                        var comp = o as UnityEngine.Component;
                        var go = comp == null ? null : comp.gameObject;
                        if (go != null) { goName = go.name ?? "-"; UnityEngine.Object.Destroy(go, 0f); }
                        else UnityEngine.Object.Destroy(o, 0f);
                    }
                    catch { }
                    try { RemovePlacementById(id); } catch { }
                    int itemsH = ItemsNow();
                    int expH = itemsH + 4;
                    GameBridge.Log("del_via=handler found=1 go=" + goName + " total_handlers=" +
                        total + " handlers_expected=" + expH + " idx=" + idx +
                        " urd_after=" + (RemovePlacementById2(id) ? "ok" : "-1"));
                    if (itemsH >= 0 && Math.Abs(total - expH) > 8)
                        GameBridge.Log("handlers_skew n=" + total + " items=" + itemsH +
                            " rooms=" + GameBridge.CountLoadedRooms());
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool DeleteViaDict(string id, out int before, out int after)
        {
            before = -1; after = -1;
            try
            {
                int dn = -1;
                object dict = GameBridge.GetPlacedDict(out dn);
                if (dict == null)
                {
                    GameBridge.Log("del_via=none found=0 dict_src=wrapper_null target=" + id);
                    return false;
                }
                if (dn < 0) { try { dn = Convert.ToInt32(GameBridge.Prop(dict, "Count")); } catch { } }
                before = dn;
                GameBridge.Log("del_dict n=" + dn + " target=" + id);
                object keys = null;
                try { keys = GameBridge.Prop(dict, "Keys"); } catch { }
                object key = null, val = null;
                bool first = true;
                if (keys is System.Collections.IEnumerable ke)
                {
                    foreach (object k in ke)
                    {
                        string kid = "-", kstr = "-";
                        try { kid = StrId(GameBridge.Prop(k, "Id")) ?? "-"; } catch { }
                        try { kstr = k == null ? "-" : (k.ToString() ?? "-"); } catch { }
                        if (first)
                        {
                            first = false;
                            GameBridge.Log("key_sample=StrId:" + kid + "|ToString:" + kstr);
                        }
                        if (string.Equals(kid, id, StringComparison.Ordinal) ||
                            string.Equals(kstr, id, StringComparison.Ordinal))
                        { key = k; break; }
                    }
                }
                if (key != null)
                {
                    try
                    {
                        MethodInfo gi = null;
                        foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public |
                                                                    BindingFlags.NonPublic |
                                                                    BindingFlags.Instance))
                        {
                            if (m.Name != "get_Item" || m.GetParameters().Length != 1) continue;
                            if (!m.GetParameters()[0].ParameterType.IsInstanceOfType(key)) continue;
                            gi = m; break;
                        }
                        if (gi != null) val = gi.Invoke(dict, new[] { key });
                        if (val == null)
                        {
                            var pi = dict.GetType().GetProperty("Item");
                            if (pi != null) val = pi.GetValue(dict, new[] { key });
                        }
                    }
                    catch { }
                }
                if (key == null)
                {
                    GameBridge.Log("del_via=none found=0 dict_n=" + dn + " target=" + id);
                    return false;
                }
                try
                {
                    Type dt2 = GameBridge.T("CurrentPlacedRoomObjects");
                    object d2 = dict;
                    MethodInfo rm = null;
                    foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                                      BindingFlags.Instance))
                    {
                        if (m.Name == "get_Item") continue;
                        if (m.Name == "Remove" && m.GetParameters().Length == 1) { rm = m; break; }
                    }
                    if (rm != null) rm.Invoke(dict, new[] { key });
                }
                catch { }
                bool destroyed = false;
                string dvia2 = "dict_only";
                object target = val;
                if (target == null)
                {
                    GameBridge.Log("dict_val=null");
                    try { target = FindHandler(id); } catch { }
                }
                if (target != null)
                {
                    try
                    {
                        var comp = target as UnityEngine.Component;
                        var go = comp == null ? null : comp.gameObject;
                        if (go != null) { UnityEngine.Object.Destroy(go, 0f); destroyed = true; }
                        else
                        {
                            var uo = target as UnityEngine.Object;
                            if (uo != null) { UnityEngine.Object.Destroy(uo, 0f); destroyed = true; }
                        }
                    }
                    catch { }
                }
                if (destroyed)
                {
                    try
                    {
                        MethodInfo rm2 = null;
                        foreach (MethodInfo m in dict.GetType().GetMethods(BindingFlags.Public |
                                                                   BindingFlags.NonPublic |
                                                                   BindingFlags.Instance))
                        {
                            if (m.Name != "Remove" || m.GetParameters().Length != 1) continue;
                            rm2 = m; break;
                        }
                        if (rm2 != null) rm2.Invoke(dict, new[] { key });
                    }
                    catch { }
                }
                int dn2 = -1;
                try { dn2 = Convert.ToInt32(GameBridge.Prop(dict, "Count")); } catch { }
                after = dn2;
                bool urdOk = RemovePlacementById2(id);
                if (urdOk) GameBridge.Log("urd_remove ok=1 n_before=- n_after=-");
                else GameBridge.Log("urd_remove ok=0 reason=not_found");
                if (destroyed)
                    GameBridge.Log("del_via=destroy destroy=1 dict_before=" + dn + " dict_after=" + dn2 +
                        " urd_after=" + (urdOk ? "ok" : "-1"));
                else
                    GameBridge.Log("del_via=" + dvia2 + " found=1 dict_before=" + dn +
                        " dict_after=" + dn2 + " urd_after=" + (urdOk ? "ok" : "-1"));
                return true;
            }
            catch (Exception ex)
            {
                string m = ex.Message ?? "";
                if (m.Length > 200) m = m.Substring(0, 200);
                GameBridge.Log("del_err=" + ex.GetType().Name + ":" + m);
                return false;
            }
        }


        private static void Ack(uint mid, bool ok, string reason)
        {
            try
            {
                if (SnapP2P.SendRt("RT2_ACK|" + mid + "|" + (ok ? 1 : 0) + "|" + (reason ?? "-") + "|" + _token))
                    GameBridge.Log("p4_ack mid=" + mid + " tx=1 ok=" + (ok ? 1 : 0) +
                        " reason=" + (reason ?? "-"));
            }
            catch { }
        }

        private static int CountChildren(string parentId)
        {
            try
            {
                if (string.IsNullOrEmpty(parentId)) return -1;
                object list = GetItemList(HostUrd ?? GetCurrentUrd(), "children");
                int n = CountList(list);
                int c = 0;
                for (int i = 0; i < n; i++)
                {
                    string p = StrId(GameBridge.Prop(ListItem(list, i), "ParentRoomItemPlacementId"));
                    if (string.Equals(p, parentId, StringComparison.OrdinalIgnoreCase)) c++;
                }
                return c;
            }
            catch { return -1; }
        }

        private static List<string> ChildIds(string parentId)
        {
            var res = new List<string>();
            try
            {
                object list = GetItemList(HostUrd ?? GetCurrentUrd(), "children");
                int n = CountList(list);
                for (int i = 0; i < n; i++)
                {
                    object d = ListItem(list, i);
                    string p = StrId(GameBridge.Prop(d, "ParentRoomItemPlacementId"));
                    if (!string.Equals(p, parentId, StringComparison.OrdinalIgnoreCase)) continue;
                    string cid = StrId(GameBridge.Prop(d, "RoomItemPlacementId"));
                    if (!string.IsNullOrEmpty(cid)) res.Add(cid);
                }
            }
            catch { }
            return res;
        }

        private static int RemoveCustomEntries(string id)
        {
            int removed = 0;
            try
            {
                if (string.IsNullOrEmpty(id)) return 0;
                object urd = HostUrd ?? GetCurrentUrd();
                object cl = urd == null ? null : GameBridge.Prop(urd, "UserCustomRoomItemDataList");
                int cn = CountList(cl);
                for (int i = cn - 1; i >= 0; i--)
                {
                    object it = ListItem(cl, i);
                    if (string.Equals(IdOr2(it), id, StringComparison.OrdinalIgnoreCase))
                    {
                        if (ListRemoveAt(cl, i)) removed++;
                    }
                }
            }
            catch { }
            return removed;
        }

        private static void ClearDelTracking(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            try { _rt2cApplied.Remove(id); _rt2cWasCust.Remove(id); _rt2cClearN.Remove(id); _rt2cClearAt.Remove(id); _rt2cClearedAt.Remove(id); _rt2cVer.Remove(id); _rt2cSentAt.Remove(id); _rt2cRecheckAt.Remove(id); _rt2cVerifyAt.Remove(id); _rt2cVerify2.Remove(id); } catch { }
            try { _stateRestoreAt.Remove(id); _customReqAt.Remove(id); _pendingAttach.Remove(id); _pendingAttachAt.Remove(id); _attachTries.Remove(id); _attachSince.Remove(id); _attachRestored.Remove(id); _attachRebuilt.Remove(id); _pendingAdd.Remove(id); _addRetryAt.Remove(id); _sentAddOnce.Remove(id); } catch { }
        }

        private static bool ApplySingleDel(string id, string mid)
        {
            {
                // d280: idempotent delete - a retried/duplicated del for an already-removed id used to fail
                // (ok=0 -> retry storm). Also sweep any orphan custom entry + custom-sync tracking.
                bool hasH = false; try { hasH = FindHandlerById(id) != null; } catch { }
                object urdP0 = null; try { urdP0 = FindUrdData(id); } catch { }
                if (!hasH && urdP0 == null)
                {
                    int custGone = 0; try { custGone = RemoveCustomEntries(id); } catch { }
                    ClearDelTracking(id);
                    try { if (!string.IsNullOrEmpty(id)) _knownIds.Remove(id); } catch { }
                    GameBridge.Log("p4_apply op=del mode=single mid=" + mid + " id=" + id + " ok=1 reason=already_gone cust_removed=" + custGone);
                    return true;
                }
            }
            int before = ItemsNow();
            int cBefore = -1; List<string> childIds = null;
            try { cBefore = CountChildren(id); childIds = ChildIds(id); } catch { }
            SceneDensityLog();
            Rebuilding = true;
            _rebuildAt = DateTime.UtcNow;
            _suppressAllUntil = DateTime.UtcNow.AddSeconds(3);
            if (!string.IsNullOrEmpty(id)) SetSuppress("add", id, 500);
            if (!string.IsNullOrEmpty(id)) SetSuppress("del", id, 500);
            GameBridge.Log("apply_guard=1");
            bool offOk = false;
            try
            {
                object edDel, edRes; string ev;
                ResolveEditApi(out edDel, out edRes, out ev);
                if (edDel != null && !string.IsNullOrEmpty(id))
                {
                    object idObj = MakePlacementId(id);
                    if (idObj != null)
                    {
                        offOk = OfficialDelete(id);
                        if (offOk) GameBridge.Log("del_official ok=1 id=" + id);
                    }
                }
            }
            catch { }
            object urdData = null;
            int nb = -1, na = -1;
            bool urdOk = false;
            try
            {
                object hu = HostUrd ?? GetCurrentUrd();
                object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                nb = CountList(list);
                if (!offOk && nb > 0 && !string.IsNullOrEmpty(id))
                {
                    for (int i = 0; i < nb; i++)
                    {
                        string iid = IdOr(ListItem(list, i));
                        if (!(string.Equals(iid, id, StringComparison.Ordinal) ||
                              string.Equals(iid, id, StringComparison.OrdinalIgnoreCase))) continue;
                        urdData = ListItem(list, i);
                        break;
                    }
                }
                if (urdData != null)
                {
                    GameBridge.Log("del_data via=urd_fallback id=" + id);
                    for (int i = 0; i < CountList(list); i++)
                    {
                        string iid = IdOr(ListItem(list, i));
                        if (!(string.Equals(iid, id, StringComparison.Ordinal) ||
                              string.Equals(iid, id, StringComparison.OrdinalIgnoreCase))) continue;
                        ListRemoveAt(list, i);
                        urdOk = true;
                        break;
                    }
                }
                na = CountList(list);
            }
            catch { }
            if (!offOk && !urdOk)
            {
                Rebuilding = false;
                _rebuildAt = DateTime.MinValue;
                GameBridge.Log("apply_guard=0 ok=0");
                ApplyCtx();
                int hn = -1;
                try { hn = CountList(GameBridge.Prop(HostUrd, "UserRoomItemPlacementDataList")); } catch { }
                GameBridge.Log("p4_apply op=del mode=single mid=" + mid + " items_before=" + before +
                    " items_after=" + before + " ok=0 err=urd_missing n=" + hn + " want=" + id);
                return false;
            }
            GameBridge.Log("urd_remove ok=1 n_before=" + nb + " n_after=" + na + " via=" + (offOk ? "official" : "urd"));
            try
            {
                int cAfter = CountChildren(id);
                GameBridge.Log("del_cascade parent=" + id + " before=" + cBefore + " after=" + cAfter);
                if (cAfter > 0 && childIds != null)
                {
                    for (int ci = 0; ci < childIds.Count; ci++)
                    {
                        string kid = childIds[ci];
                        if (string.IsNullOrEmpty(kid) || string.Equals(kid, id, StringComparison.OrdinalIgnoreCase)) continue;
                        GameBridge.Log("del_child id=" + kid);
                        try { ApplySingleDel(kid, "-"); } catch { }
                    }
                }
            }
            catch { }
            // d280: official delete removes the UserCustomRoomItemData entry (ISIL PlacedRoomItemDeleter.Delete:
            // UserCustomRoomItemDataList.FirstOrDefault(id)->Remove); the urd fallback did not -> orphan custom entries
            // were re-broadcast by PollCustom and re-created on the peer.
            int custRemoved = 0; try { custRemoved = RemoveCustomEntries(id); } catch { }
            ClearDelTracking(id);
            try { GameBridge.Log("del_custom_left=" + CountCustomIn(HostUrd, id) + " removed=" + custRemoved + " id=" + id); } catch { }
            string dv = offOk ? "official" : "0";
            // clone first
            try
            {
                UnityEngine.GameObject cg = null;
                if (!string.IsNullOrEmpty(id) && _cloneGo.TryGetValue(id, out cg) && cg != null)
                {
                    UnityEngine.Object.Destroy(cg);
                    _cloneGo.Remove(id);
                    dv = "clone_destroy";
                }
            }
            catch { }
            if (dv == "0")
            {
                try
                {
                    object h = FindHandlerById(id);
                    if (h != null)
                    {
                        var comp = h as UnityEngine.Component;
                        var go = comp == null ? null : comp.gameObject;
                        if (go != null) { go.SetActive(false); dv = "hide"; }
                    }
                }
                catch { }
            }
            if (dv == "clone_destroy") GameBridge.Log("del_visual=clone_destroy id=" + id);
            else if (dv == "official") GameBridge.Log("del_visual=official id=" + id);
            else if (dv == "hide") GameBridge.Log("del_visual=hide id=" + id);
            else GameBridge.Log("del_visual=0");
            GameBridge.Log(dv != "0" ? "visual=1" : "visual=0");
            if (!string.IsNullOrEmpty(id)) _knownIds.Remove(id);
            Rebuilding = false;
            _rebuildAt = DateTime.MinValue;
            GameBridge.Log("apply_guard=0 ok=1");
            int after = ItemsNow();
            try { TrySetCount(after); } catch { }
            ApplyCtx();
            GameBridge.Log("p4_apply op=del mode=single mid=" + mid + " items_before=" + before +
                " items_after=" + after + " ok=1");
            LastSelHandler = null;
            LastSelId = null;
            return true;
        }


        private static string NewUlid()
        {
            const string A = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            var b = new System.Text.StringBuilder(26);
            long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 10; i++) { b.Insert(0, A[(int)(t & 31)]); t >>= 5; }
            var rnd = new System.Random(unchecked((int)DateTime.UtcNow.Ticks));
            while (b.Length < 26) b.Append(A[rnd.Next(32)]);
            return b.ToString();
        }

        private static bool ListAdd(object list, object item)
        {
            if (list == null || item == null) return false;
            try
            {
                var m = list.GetType().GetMethod("Add", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null && m.GetParameters().Length == 1) { m.Invoke(list, new[] { item }); return true; }
            }
            catch { }
            return false;
        }

        private struct LocalRetry { public string op; public string mid; public uint midU; public string raw; public DateTime at; public int tries; }
        private static readonly Dictionary<string, LocalRetry> _localRetry = new Dictionary<string, LocalRetry>();
        private static int _localRetryCtx;

        private static void RetryLocalTick()
        {
            try
            {
                if (_localRetry.Count == 0) return;
                if (!GameBridge.IsEditSceneLoaded()) return;
                DateTime now = DateTime.UtcNow;
                var keys = new List<string>(_localRetry.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    string k = keys[i];
                    LocalRetry r;
                    if (!_localRetry.TryGetValue(k, out r)) continue;
                    if (now < r.at) continue;
                    _localRetry.Remove(k);
                    int tn = r.tries + 1;
                    if (tn > 3)
                    {
                        GameBridge.Log("op_giveup mid=" + r.mid + " op=" + r.op + " via=local tries=" + r.tries);
                        continue;
                    }
                    if (string.IsNullOrEmpty(r.raw)) continue;
                    GameBridge.Log("retry_send mid=" + r.mid + " try=" + tn + " op=" + r.op + " via=local");
                    _localRetryCtx = tn;
                    try { ApplyOp15(r.raw.Split('|'), r.raw); }
                    catch { }
                    finally { _localRetryCtx = 0; }
                }
            }
            catch { }
        }

        private static void RetryOp(string op, string mid, uint midU, string raw)
        {
            try
            {
                if (string.IsNullOrEmpty(raw)) { GameBridge.Log("retry_skip=no_raw op=" + op + " mid=" + mid); return; }
                int ctx = _localRetryCtx;
                string key = midU != 0 ? "m" + midU : (mid ?? "-") + "|" + op;
                if (_localRetry.ContainsKey(key))
                {
                    if (ctx > 0)
                    {
                        LocalRetry e0 = _localRetry[key];
                        e0.tries = ctx; e0.at = DateTime.UtcNow.AddMilliseconds(600);
                        _localRetry[key] = e0;
                    }
                    return;
                }
                _localRetry[key] = new LocalRetry { op = op, mid = mid, midU = midU, raw = raw, at = DateTime.UtcNow.AddMilliseconds(600), tries = ctx };
                GameBridge.Log("retry_wait mid=" + mid + " op=" + op + " tries=" + ctx + " dir=local");
            }
            catch { }
        }

        private static readonly HashSet<string> _nullableBad = new HashSet<string>();
        private static float? ReadNullableF(object data, string prop)
        {
            try
            {
                object v = GameBridge.Prop(data, prop);
                if (v == null) return null;
                object hv = GameBridge.Prop(v, "HasValue");
                bool has = true; try { if (hv != null) has = Convert.ToBoolean(hv); } catch { }
                if (!has) return null;
                object inner = GameBridge.Prop(v, "Value") ?? v;
                float f = Convert.ToSingle(inner);
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    try { if (_nullableBad.Add(prop)) GameBridge.Log("nullable_bad prop=" + prop); } catch { }
                    return null;
                }
                return f;
            }
            catch { return null; }
        }

        private static object MakeZoneId(string zone)
        {
            try
            {
                Type zt = GameBridge.T("RoomPlaceZoneId");
                if (zt == null) return null;
                foreach (ConstructorInfo ci in zt.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(string))
                        return ci.Invoke(new object[] { zone });
                }
            }
            catch { }
            return null;
        }

        private static string NullableF(object holder, string prop)
        {
            try
            {
                object v = GameBridge.Prop(holder, prop);
                if (v == null) return "null";
                object hv = GameBridge.Prop(v, "HasValue");
                bool has = true;
                try { if (hv != null) has = Convert.ToBoolean(hv); } catch { }
                if (!has) return "null";
                object inner = GameBridge.Prop(v, "Value");
                return inner == null ? "null" : inner.ToString();
            }
            catch { return "?"; }
        }

        private static string VecStr(object holder, string prop)
        {
            try
            {
                object v = GameBridge.Prop(holder, prop);
                if (v == null) return "null";
                object hv = GameBridge.Prop(v, "HasValue");
                bool has = true;
                try { if (hv != null) has = Convert.ToBoolean(hv); } catch { }
                if (!has) return "null";
                object inner = GameBridge.Prop(v, "Value") ?? v;
                return N(F(inner, "x")) + "," + N(F(inner, "y")) + "," + N(F(inner, "z"));
            }
            catch { return "?"; }
        }

        private static readonly Dictionary<string, string> _localPosByItem = new Dictionary<string, string>();
        public static void FieldDump(object d, string tag)
        {
            try
            {
                if (d == null) { GameBridge.Log("field_dump tag=" + tag + " data_null=1"); return; }
                string id = StrId(GameBridge.Prop(d, "RoomItemPlacementId")) ?? "-";
                string item = StrId(GameBridge.Prop(d, "RoomItemId")) ?? "-";
                string zone = StrId(GameBridge.Prop(d, "RoomPlaceZoneId")) ?? "-";
                string parent = StrId(GameBridge.Prop(d, "ParentRoomItemPlacementId")) ?? "-";
                string pos = VecStr(d, "PlacedPosition");
                string rot = "-";
                try { rot = N(Convert.ToSingle(GameBridge.Prop(d, "PlacedRotation"))); } catch { }
                string vOff = NullableF(d, "VerticalOffset");
                string rotS = NullableF(d, "RotationSpeed");
                string scale = "-";
                try { object sc = GameBridge.Prop(d, "Scale"); if (sc != null) scale = sc.ToString(); } catch { }
                if (tag == "local") _localPosByItem[item] = pos;
                else if (tag == "remote")
                {
                    string lp;
                    if (_localPosByItem.TryGetValue(item, out lp) && lp != pos)
                        GameBridge.Log("pos_mismatch local=" + lp + " remote=" + pos + " item=" + item);
                }
                GameBridge.Log("field_dump tag=" + tag + " id=" + id + " item=" + item + " zone=" + zone +
                    " parent=" + parent + " pos=" + pos + " rot=" + rot + " vOff=" + vOff +
                    " rotSpeed=" + rotS + " scale=" + scale);
            }
            catch { }
        }

        public static void CtorProbe()
        {
            try
            {
                Type pt = GameBridge.T("UserRoomItemPlacementData");
                if (pt == null) { GameBridge.Log("ctor_probe type_missing"); return; }
                var ctors = pt.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                GameBridge.Log("ctor_probe n=" + ctors.Length);
                for (int i = 0; i < ctors.Length; i++)
                {
                    var ps = ctors[i].GetParameters();
                    string types = "";
                    for (int k = 0; k < ps.Length; k++) types += (k > 0 ? "," : "") + ps[k].ParameterType.Name;
                    GameBridge.Log("ctor_probe i=" + i + " sig=" + ps.Length + " types=" + types);
                }
                try
                {
                    Activator.CreateInstance(pt);
                    GameBridge.Log("ctor_probe default=ok");
                }
                catch (Exception e)
                {
                    GameBridge.Log("ctor_probe default=fail " + (e.InnerException ?? e).GetType().Name);
                }
            }
            catch (Exception e) { GameBridge.Log("ctor_probe fail " + e.GetType().Name); }
        }

        private static object BuildBlank(string id, string item, string zone, string parent,
            float x, float y, float z, float rot, out string err, float? voff = null, float? scale = null, float? rotSpeed = null)
        {
            err = null;
            try
            {
                Type pt = GameBridge.T("UserRoomItemPlacementData");
                if (pt == null) { err = "no_type"; return null; }
                ConstructorInfo best = null;
                foreach (ConstructorInfo ci in pt.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (best == null || ci.GetParameters().Length > best.GetParameters().Length) best = ci;
                }
                if (best == null) { err = "no_ctor"; GameBridge.Log("build_fail=ctor"); return null; }
                var ps = best.GetParameters();
                string names = "";
                for (int i = 0; i < ps.Length; i++) names += (i > 0 ? "," : "") + ps[i].ParameterType.Name;
                GameBridge.Log("build_ctor n=" + ps.Length + " params=" + names);

                object idObj = MakePlacementId(id);
                object parentObj = string.IsNullOrEmpty(parent) || parent == "-" ? null : MakePlacementId(parent);
                object zoneObj = MakeZoneId(zone);
                int iv = -1; if (!int.TryParse(item, out iv)) { err = "item_parse"; return null; }
                Type rit = GameBridge.T("RoomItemId");
                object itemObj = rit == null ? null : Activator.CreateInstance(rit, new object[] { iv });
                object npos = null;
                try
                {
                    Type nv = typeof(Il2CppSystem.Nullable<UnityEngine.Vector3>);
                    npos = Activator.CreateInstance(nv, new object[] { new UnityEngine.Vector3(x, y, z) });
                }
                catch
                {
                    try { npos = new Il2CppSystem.Nullable<UnityEngine.Vector3>(new UnityEngine.Vector3(x, y, z)); }
                    catch { npos = null; }
                }

                object[] args = new object[ps.Length];
                string ctorParent = "self";
                for (int i = 0; i < ps.Length; i++)
                {
                    string pn = (ps[i].Name ?? "").ToLowerInvariant();
                    string tn = ps[i].ParameterType.Name;
                    if (tn.IndexOf("RoomPlaceZoneId", StringComparison.Ordinal) >= 0) args[i] = zoneObj;
                    else if (tn.IndexOf("RoomItemPlacementId", StringComparison.Ordinal) >= 0)
                        args[i] = pn.Contains("parent") ? parentObj : idObj;
                    else if (tn.IndexOf("RoomItemId", StringComparison.Ordinal) >= 0) args[i] = itemObj;
                    else if (tn == "Single" || tn == "float" || tn == "Double") args[i] = rot;
                    else if (tn.IndexOf("Nullable", StringComparison.Ordinal) >= 0)
                    {
                        // d280: interop wrappers unbox their argument (Il2CppObjectBaseToPtrNotNull) -> a C# null
                        // threw NullReferenceException and BuildBlank always failed when voff/scale/rotspd were null.
                        if (pn.Contains("position")) args[i] = npos;
                        else if (pn.Contains("vertical")) args[i] = MakeNullableFObj(voff);
                        else if (pn.Contains("scale")) args[i] = MakeNullableFObj(scale);
                        else if (pn.Contains("rotation")) args[i] = MakeNullableFObj(rotSpeed);
                        else args[i] = MakeNullableFObj(null);
                    }
                    else args[i] = null;
                    try
                    {
                        GameBridge.Log("ctor_arg i=" + i + " type=" + tn + " null=" + (args[i] == null ? 1 : 0));
                    }
                    catch { }
                }
                // d226: parent null triggers NRE inside ctor - fall back to self id.
                for (int i = 0; i < ps.Length; i++)
                {
                    string pn2 = (ps[i].Name ?? "").ToLowerInvariant();
                    if (pn2.Contains("parent") && args[i] == null)
                    {
                        args[i] = idObj;
                        ctorParent = "self";
                        try { GameBridge.Log("ctor_parent=" + ctorParent); } catch { }
                    }
                }
                try
                {
                    object pl = best.Invoke(args);
                    try
                    {
                        if (ctorParent == "self" && string.IsNullOrEmpty(parent))
                        {
                            // d280: interop wrappers expose backing fields as properties (_X_k__BackingField), not
                            // fields, so GetField("<...>k__BackingField") was always null -> parent stayed = self id.
                            bool pok = false;
                            try { pok = GameBridge.SetProp(pl, "ParentRoomItemPlacementId", null); } catch { }
                            if (!pok)
                            {
                                try
                                {
                                    var bp = pl.GetType().GetProperty("_ParentRoomItemPlacementId_k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    if (bp != null && bp.CanWrite) { bp.SetValue(pl, null); pok = true; }
                                }
                                catch { }
                            }
                            GameBridge.Log("parent_null ok=" + (pok ? 1 : 0) + " id=" + (id ?? "-"));
                            if (!pok) GameBridge.Log("parent_self_fallback id=" + (id ?? "-"));
                        }
                    }
                    catch { }
                    GameBridge.Log("ctor_try n=" + ps.Length + " ok=1");
                    GameBridge.Log("build=blank");
                    return pl;
                }
                catch (Exception e)
                {
                    string ex = (e.InnerException ?? e).GetType().Name;
                    GameBridge.Log("ctor_try n=" + ps.Length + " ok=0 err=" + ex);
                    GameBridge.Log("build_ex=" + ex);
                    GameBridge.Log("build_fail=ctor");
                }

                // copy ctor fallback is done by the caller (needs proto); report failure here.
                err = "ctor";
                return null;
            }
            catch (Exception e) { err = "blank_" + e.GetType().Name; return null; }
        }

        private static object BuildDeepCopy(object protoOverride, string id, string item, float x, float y, float z, float rot,
            out string via, out string protoId, out bool posKeep)
        {
            via = "proto"; protoId = "-"; posKeep = false;
            try
            {
                object proto = protoOverride;
                if (proto == null)
                {
                    object hu0 = HostUrd;
                    object list0 = hu0 == null ? null : GameBridge.Prop(hu0, "UserRoomItemPlacementDataList");
                    int n0 = CountList(list0);
                    if (n0 <= 0)
                    {
                        GameBridge.Log("build_gap stage=proto");
                        return null;
                    }
                    proto = ListItem(list0, 0);
                    for (int i = 0; i < n0; i++)
                    {
                        object pl0 = ListItem(list0, i);
                        string it0 = pl0 == null ? null : StrId(GameBridge.Prop(pl0, "RoomItemId"));
                        if (string.Equals(it0, item, StringComparison.Ordinal)) { proto = pl0; break; }
                    }
                }
                if (proto == null) { GameBridge.Log("build_gap stage=proto"); return null; }
                protoId = proto == null ? "-" : (IdOr(proto) ?? "-");
                object cp = null;
                foreach (MethodInfo m in proto.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                                    BindingFlags.Instance))
                {
                    if (m.Name != "CreateDeepCopy" || m.GetParameters().Length != 0) continue;
                    try { cp = m.Invoke(proto, null); } catch { }
                    if (cp != null) { via = "deepcopy"; break; }
                }
                if (cp == null)
                {
                    try
                    {
                        foreach (ConstructorInfo ci in proto.GetType().GetConstructors(
                                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            var ps = ci.GetParameters();
                            if (ps.Length != 1 || !ps[0].ParameterType.IsInstanceOfType(proto)) continue;
                            try { cp = ci.Invoke(new[] { proto }); } catch { }
                            if (cp != null) { via = "ctor9"; break; }
                        }
                    }
                    catch { }
                }
                if (cp == null)
                {
                    GameBridge.Log("build_gap stage=copy");
                    return null;
                }
                return cp;
            }
            catch { GameBridge.Log("build_gap stage=copy"); return null; }
        }

        private static bool SetNullableF(object obj, string prop, float? v)
        {
            if (obj == null) return false;
            try
            {
                object nv = MakeNullableFObj(v);
                if (nv == null) return false;
                var p = obj.GetType().GetProperty(prop, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanWrite)
                {
                    bool plain = p.PropertyType == typeof(float) || Nullable.GetUnderlyingType(p.PropertyType) == typeof(float);
                    if (plain)
                    {
                        if (!v.HasValue) return false;
                        p.SetValue(obj, v.Value);
                    }
                    else p.SetValue(obj, nv);
                    float? back = ReadNullableF(obj, prop);
                    return v.HasValue ? (back.HasValue && Math.Abs(back.Value - v.Value) < 0.001f) : !back.HasValue;
                }
                var f = obj.GetType().GetField("<" + prop + ">k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null)
                {
                    bool fplain = f.FieldType == typeof(float) || Nullable.GetUnderlyingType(f.FieldType) == typeof(float);
                    if (fplain)
                    {
                        if (!v.HasValue) return false;
                        f.SetValue(obj, v.Value);
                    }
                    else f.SetValue(obj, nv);
                    float? back2 = ReadNullableF(obj, prop);
                    return v.HasValue ? (back2.HasValue && Math.Abs(back2.Value - v.Value) < 0.001f) : !back2.HasValue;
                }
                return GameBridge.SetProp(obj, prop, nv);
            }
            catch { return false; }
        }

        private static bool SetNullableVector3(object obj, string field, float x, float y, float z)
        {
            try
            {
                Type nt = typeof(Il2CppSystem.Nullable<UnityEngine.Vector3>);
                object nv = Activator.CreateInstance(nt, new object[] { new UnityEngine.Vector3(x, y, z) });
                var prop = obj.GetType().GetProperty(field,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (prop == null) { GameBridge.Log("add_stage=pos reason=no_prop"); AddStageErr("pos", null); return false; }
                prop.SetValue(obj, nv);
                bool eq = false;
                try
                {
                    object inner = null;
                    string pvia = "box";
                    object back = GameBridge.Prop(obj, field);
                    if (back != null)
                    {
                        object hv = GameBridge.Prop(back, "HasValue");
                        bool has = true; try { if (hv != null) has = Convert.ToBoolean(hv); } catch { }
                        if (has) { try { inner = GameBridge.Prop(back, "Value"); } catch { } }
                    }
                    if (inner == null && nv != null)
                    {
                        pvia = "direct";
                        try { inner = GameBridge.Prop(nv, "Value") ?? nv; } catch { inner = nv; }
                    }
                    float bx = inner == null ? float.NaN : F(inner, "x");
                    float by = inner == null ? float.NaN : F(inner, "y");
                    float bz = inner == null ? float.NaN : F(inner, "z");
                    eq = !float.IsNaN(bx) && Math.Abs(bx - x) < 1e-3f && Math.Abs(by - y) < 1e-3f && Math.Abs(bz - z) < 1e-3f;
                    GameBridge.Log("pos_set ok=" + (eq ? 1 : 0) + " want=" + N(x) + "," + N(y) + "," + N(z) +
                        " got=" + N(bx) + "," + N(by) + "," + N(bz) + " via=" + pvia);
                }
                catch { eq = false; }
                if (eq) { GameBridge.Log("add_stage=pos ok=1"); return true; }
                GameBridge.Log("add_stage=pos reason=verify");
                return false;
            }
            catch (Exception e) { GameBridge.Log("add_stage=pos reason=ex"); AddStageErr("pos", e); return false; }
        }

        private static void AddStageErr(string stage, Exception ex)
        {
            string msg = "";
            try { msg = ex == null ? "" : (ex.Message ?? ""); } catch { }
            if (msg.Length > 200) msg = msg.Substring(0, 200);
            GameBridge.Log("add_stage=" + stage + " err=" + (ex == null ? "null" : ex.GetType().Name) + ":" + msg);
            try
            {
                string st = ex == null ? "" : (ex.StackTrace ?? "");
                var lines = st.Split('\n');
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < lines.Length && i < 3; i++)
                {
                    if (i > 0) sb.Append(" | ");
                    sb.Append(lines[i].Trim());
                }
                GameBridge.Log("add_stack=" + sb.ToString());
            }
            catch { }
        }

        private static object BuildCtor9(object proto, string newId, string item, string zone, string parent,
            float x, float y, float z, float rot, out string protoId)
        {
            protoId = proto == null ? "-" : (IdOr(proto) ?? "-");
            if (proto == null) return null;
            try
            {
                foreach (ConstructorInfo ci in proto.GetType().GetConstructors(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length != 9) continue;
                    object[] args = new object[9];
                    for (int i = 0; i < 9; i++)
                    {
                        Type pt = ps[i].ParameterType;
                        string nm = ps[i].Name ?? "";
                        if (pt == typeof(string))
                        {
                            if (nm.IndexOf("Item", StringComparison.OrdinalIgnoreCase) >= 0) args[i] = item;
                            else if (nm.IndexOf("Zone", StringComparison.OrdinalIgnoreCase) >= 0) args[i] = zone;
                            else if (nm.IndexOf("Parent", StringComparison.OrdinalIgnoreCase) >= 0) args[i] = parent;
                            else args[i] = newId;
                        }
                        else if (pt == typeof(float)) args[i] = rot;
                        else if (pt == typeof(int)) args[i] = 0;
                        else if (pt == typeof(bool)) args[i] = false;
                        else args[i] = null;
                    }
                    try { object o = ci.Invoke(args); if (o != null) return o; } catch { }
                }
            }
            catch { }
            return null;
        }

        private static Type ScanDeleterType(out string asmHit)
        {
            asmHit = "-";
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int ai = 0; ai < asms.Length; ai++)
                {
                    var asm = asms[ai];
                    string an = "-";
                    try { an = asm.GetName().Name ?? "-"; } catch { }
                    Type[] ts = null;
                    try { ts = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException ex) { ts = ex.Types; }
                    catch { continue; }
                    int cnt = 0, hit = 0;
                    Type found = null;
                    if (ts != null)
                    {
                        for (int i = 0; i < ts.Length; i++)
                        {
                            var t = ts[i];
                            if (t == null) continue;
                            cnt++;
                            if (t.Name != null && t.Name.IndexOf("PlacedRoomItemDeleter", StringComparison.Ordinal) >= 0)
                            { hit = 1; if (found == null) found = t; }
                        }
                    }
                    bool il2 = an.IndexOf("Il2Cpp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               an.IndexOf("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (il2 || hit == 1)
                        GameBridge.Log("type_scan asm=" + an + " types=" + cnt + " deleter=" + hit);
                    if (hit == 1 && found != null)
                    {
                        asmHit = an;
                        GameBridge.Log("type_hit name=" + found.Name + " asm=" + an);
                        return found;
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool ContainsRoomEdit(string sn)
        {
            return !string.IsNullOrEmpty(sn) && sn.IndexOf("S_RoomEditScene", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GoScene(object o)
        {
            try
            {
                var c = o as UnityEngine.Component;
                var go = c != null ? c.gameObject : (o as UnityEngine.GameObject);
                if (go != null) return go.scene.name ?? "?";
            }
            catch { }
            return "?";
        }

        private static bool IsEditSceneLoaded()
        {
            bool loaded = false;
            string active = "?";
            var names = new System.Collections.Generic.List<string>();
            try
            {
                var a = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                active = a.name ?? "?";
                int cnt = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int i = 0; i < cnt; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    string sn = sc.name ?? "?";
                    names.Add(sn);
                    if (sc.isLoaded && ContainsRoomEdit(sn)) loaded = true;
                }
            }
            catch { }
            if (DateTime.UtcNow >= _editSceneLogAt)
            {
                _editSceneLogAt = DateTime.UtcNow.AddSeconds(1);
                GameBridge.Log("edit_scene_check active=" + active + " loaded=" + (loaded ? 1 : 0) +
                    " names=" + string.Join(",", names.ToArray()));
            }
            return loaded;
        }

        private static object FindFirstOf(string typeName)
        {
            try
            {
                Type t = GameBridge.T(typeName);
                if (t == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(t));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o != null) return o;
                }
            }
            catch { }
            return null;
        }

        private static object PickSceneContext(out string sceneName, out int count)
        {
            sceneName = "none"; count = 0;
            try
            {
                Type t = GameBridge.T("SceneContext");
                if (t == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(t));
                count = arr == null ? 0 : arr.Length;
                object first = null, edit = null;
                string fs = "none", es = "none";
                for (int i = 0; i < count; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    string sn = GoScene(o);
                    if (first == null) { first = o; fs = sn; }
                    if (ContainsRoomEdit(sn)) { edit = o; es = sn; break; }
                }
                object pick = edit != null ? edit : first;
                sceneName = edit != null ? es : fs;
                GameBridge.Log("scenecontext_pick scene=" + sceneName + " n=" + count);
                return pick;
            }
            catch { return null; }
        }

        private static object PickInstaller(out string sceneName, out int count)
        {
            sceneName = "none"; count = 0;
            try
            {
                Type t = GameBridge.T("RoomEditSceneInstaller");
                if (t == null)
                {
                    GameBridge.Log("installer_scan n=0 scene=none found=0");
                    GameBridge.Log("type_hit name=RoomEditSceneInstaller asm=none count=0");
                    return null;
                }
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(t));
                count = arr == null ? 0 : arr.Length;
                object first = null, edit = null;
                string fs = "none", es = "none";
                for (int i = 0; i < count; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    string sn = GoScene(o);
                    if (first == null) { first = o; fs = sn; }
                    if (ContainsRoomEdit(sn)) { edit = o; es = sn; break; }
                }
                object pick = edit != null ? edit : first;
                sceneName = edit != null ? es : fs;
                GameBridge.Log("installer_scan n=" + count + " scene=" + sceneName + " found=" + (pick != null ? 1 : 0));
                if (count == 0) GameBridge.Log("type_hit name=RoomEditSceneInstaller asm=none count=0");
                return pick;
            }
            catch { return null; }
        }

        private static object FindDiContainer()
        {
            if (_container != null) return _container;
            try
            {
                var ctxs = FindAllOf("SceneContext");
                for (int i = 0; ctxs != null && i < ctxs.Length; i++)
                {
                    object o = null; try { o = ctxs[i]; } catch { continue; }
                    object cont = null;
                    try { cont = ReadPtrField(o, 0xA8, "DiContainer"); } catch { }
                    if (cont == null) { try { cont = ReadObjProp(o, "Container", "_container"); } catch { } }
                    if (cont != null) { _container = cont; GameBridge.Log("di_container via=scene_context"); return cont; }
                }
            }
            catch { }
            return null;
        }

        public static bool ReloadRoomViaLoader(out string err)
        {
            err = null;
            try
            {
                object container = FindDiContainer();
                GameBridge.Log("route=loader step=resolve");
                object seq = null; bool seqOk = false;
                try { Type st = GameBridge.T("RoomSceneSequence"); if (container != null && st != null) { seq = DiResolve(container, st); seqOk = seq != null; } } catch { }
                GameBridge.Log("seq_resolve ok=" + (seqOk ? 1 : 0));
                object channel = null; bool chanOk = false;
                try
                {
                    if (seq != null)
                    {
                        FieldInfo cf = null;
                        foreach (FieldInfo fi in seq.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            string fn = fi.Name ?? "";
                            if (fn.IndexOf("ResetRoomRequestChannelWriter", StringComparison.OrdinalIgnoreCase) >= 0) { cf = fi; break; }
                        }
                        if (cf != null)
                        {
                            try { channel = cf.GetValue(seq); } catch { }
                            if (channel == null)
                            {
                                try
                                {
                                    IntPtr cp = PtrOf(seq);
                                    IntPtr fp = cp == IntPtr.Zero ? IntPtr.Zero : System.Runtime.InteropServices.Marshal.ReadIntPtr(cp, 0xB0);
                                    if (fp != IntPtr.Zero) { try { channel = Activator.CreateInstance(cf.FieldType, new object[] { fp }); } catch { } }
                                }
                                catch { }
                            }
                            GameBridge.Log("channel_field name=" + cf.Name + " type=" + cf.FieldType.Name);
                        }
                        if (channel == null && cf == null)
                        {
                            try
                            {
                                Type cwOpen = GameBridge.T("ChannelWriter`1");
                                Type rst = GameBridge.T("ResetRoomRequest");
                                if (cwOpen != null && rst != null)
                                {
                                    Type cw = cwOpen.MakeGenericType(rst);
                                    IntPtr cp = PtrOf(seq);
                                    IntPtr fp = cp == IntPtr.Zero ? IntPtr.Zero : System.Runtime.InteropServices.Marshal.ReadIntPtr(cp, 0xB0);
                                    if (fp != IntPtr.Zero) channel = Activator.CreateInstance(cw, new object[] { fp });
                                }
                            }
                            catch { }
                        }
                        chanOk = channel != null;
                    }
                }
                catch { }
                GameBridge.Log("channel_ok=" + (chanOk ? 1 : 0));
                object loader = null;
                try
                {
                    Type lt = GameBridge.T("IRoomSceneLoader");
                    if (lt != null)
                    {
                        loader = GameBridge.Resolve(lt);
                        if (loader == null && container != null) loader = DiResolve(container, lt);
                    }
                    if (loader == null)
                    {
                        Type lt2 = GameBridge.T("RoomSceneLoader");
                        if (lt2 != null)
                        {
                            loader = GameBridge.Resolve(lt2);
                            if (loader == null && container != null) loader = DiResolve(container, lt2);
                        }
                    }
                }
                catch { }
                GameBridge.Log("loader_resolve ok=" + (loader != null ? 1 : 0) + " via=" + (loader != null ? "di" : "none"));
                if (loader == null) { err = "loader_null"; GameBridge.Log("loader_call ok=0 err=loader_null"); return false; }
                GameBridge.Log("route=loader step=call");
                MethodInfo m = null;
                foreach (MethodInfo mi in loader.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (mi.Name.IndexOf("LoadSceneAsync", StringComparison.Ordinal) < 0) continue;
                    if (mi.GetParameters().Length >= 2) { m = mi; break; }
                }
                if (m == null) { err = "method_missing"; GameBridge.Log("loader_call ok=0 err=method_missing"); return false; }
                var ps = m.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    Type pt = ps[i].ParameterType;
                    if (pt.Name.IndexOf("Channel", StringComparison.Ordinal) >= 0 || pt.Name.IndexOf("ResetRoomRequest", StringComparison.Ordinal) >= 0)
                        args[i] = channel;
                    else if (pt == typeof(bool)) args[i] = false;
                    else if (pt == typeof(Il2CppSystem.Threading.CancellationToken)) args[i] = Il2CppSystem.Threading.CancellationToken.None;
                    else if (pt.IsValueType) { try { args[i] = Activator.CreateInstance(pt); } catch { args[i] = null; } }
                    else if (pt.Namespace != null && pt.Namespace.StartsWith("Il2Cpp") && pt.BaseType != null && pt.BaseType.Name == "ValueType") { try { args[i] = Activator.CreateInstance(pt); } catch { args[i] = null; } }
                    else args[i] = null;
                }
                try
                {
                    object r = m.Invoke(loader, args);
                    GameBridge.Log("loader_call ok=1 chan=" + (chanOk ? 1 : 0) + " loader=" + loader.GetType().Name);
                    return true;
                }
                catch (Exception e)
                {
                    err = e.GetType().Name;
                    GameBridge.Log("loader_call ok=0 err=" + err + " msg=" + Trunc(e.Message, 80));
                    return false;
                }
            }
            catch (Exception e) { err = e.GetType().Name; GameBridge.Log("loader_call ok=0 err=" + err); return false; }
        }

        public static object ResolveFromContainer(Type iface)
        {
            try { return DiResolve(_container, iface); } catch { return null; }
        }

        private static object DiResolve(object container, Type iface)
        {
            if (container == null || iface == null) return null;
            try
            {
                foreach (MethodInfo m in container.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Resolve" && m.Name != "TryResolve") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Type))
                    {
                        try { object r = m.Invoke(container, new object[] { iface }); if (r != null) return r; } catch { }
                    }
                    else if (ps.Length == 0 && m.IsGenericMethodDefinition)
                    {
                        try { object r = m.MakeGenericMethod(iface).Invoke(container, null); if (r != null) return r; } catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        private static object[] FindAllOf(string typeName)
        {
            try
            {
                Type t = GameBridge.T(typeName);
                if (t == null) return null;
                return Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(t));
            }
            catch { return null; }
        }

        private static object ReadPtrField(object inst, int off, string typeName)
        {
            try
            {
                IntPtr p = PtrOf(inst);
                if (p == IntPtr.Zero) return null;
                IntPtr dp = System.Runtime.InteropServices.Marshal.ReadIntPtr(p, off);
                if (dp == IntPtr.Zero) return null;
                return RetypeOf(typeName, dp);
            }
            catch { return null; }
        }

        private static bool _installerDumpLogged;
        private static void ResolveEditApi(out object deleter, out object restorer, out string via)
        {
            deleter = null; restorer = null; via = "-";
            IsEditSceneLoaded();
            object factory = null;
            object container = null;
            try
            {
                var ctxs = FindAllOf("SceneContext");
                int n = ctxs == null ? 0 : ctxs.Length;
                Type fT = GameBridge.T("IPlacedRoomItemCommandFactory");
                for (int i = 0; i < n; i++)
                {
                    object o = null;
                    try { o = ctxs[i]; } catch { continue; }
                    object cont = null;
                    try { cont = ReadPtrField(o, 0xA8, "DiContainer"); } catch { }
                    bool cok = cont != null;
                    if (!cok) { try { cont = ReadObjProp(o, "Container", "_container"); cok = cont != null; } catch { } }
                    GameBridge.Log("cont_ptr i=" + i + " ok=" + (cok ? 1 : 0));
                    object f = (cont == null || fT == null) ? null : DiResolve(cont, fT);
                    GameBridge.Log("container_try i=" + i + " factory=" + (f != null ? "ok" : "none"));
                    if (f != null) { factory = f; _factory = f; _container = cont; container = cont; GameBridge.Log("edit_container i=" + i + " via=resolve"); break; }
                }
            }
            catch { }
            if (factory != null)
            {
                restorer = ReadPtrField(factory, 0x58, "IRoomItemObjectRestorer");
                deleter = ReadPtrField(factory, 0x50, "IPlacedRoomItemDeleter");
                string rn0 = restorer == null ? "none" : restorer.GetType().Name;
                string dn0 = deleter == null ? "none" : deleter.GetType().Name;
                GameBridge.Log("cmd_factory restorer=" + rn0 + " deleter=" + dn0 + " off=0x58/0x50");
                if (restorer != null || deleter != null) via = "container";
            }
            if (factory == null || (restorer == null && deleter == null))
            {
                try
                {
                    Type pT = GameBridge.T("IPlaceCustomRoomItemProcessProvider");
                    object prov = (container == null || pT == null) ? null : DiResolve(container, pT);
                    if (prov == null && pT != null)
                    {
                        var all = FindFirstOf("PlaceCustomRoomItemProcessProvider");
                        prov = all;
                    }
                    object r2 = prov == null ? null : ReadPtrField(prov, 0x28, "IRoomItemObjectRestorer");
                    object d2 = prov == null ? null : ReadPtrField(prov, 0x38, "IPlacedRoomItemDeleter");
                    string rn2 = r2 == null ? "none" : r2.GetType().Name;
                    string dn2 = d2 == null ? "none" : d2.GetType().Name;
                    GameBridge.Log("proc_provider restorer=" + rn2 + " deleter=" + dn2 + " via=0x28");
                    if (restorer == null && r2 != null) { restorer = r2; via = "provider"; }
                    if (deleter == null && d2 != null) { deleter = d2; via = "provider"; }
                }
                catch { }
            }
            if (deleter == null)
            {
                try
                {
                    var seqs = FindAllOf("RoomEditSceneSequence");
                    int sn = seqs == null ? 0 : seqs.Length;
                    object seq = sn > 0 ? seqs[0] : null;
                    object sd = seq == null ? null : ReadPtrField(seq, 0x260, "IPlacedRoomItemDeleter");
                    GameBridge.Log("seq_scan n=" + sn + " deleter=" + (sd == null ? "none" : sd.GetType().Name) + " off=0x260");
                    if (sd != null) { deleter = sd; if (via == "-") via = "sequence"; }
                }
                catch { }
            }
            if (!_installerDumpLogged)
            {
                _installerDumpLogged = true;
                GameBridge.Log("installer_has_restorer=0 via=dump");
            }
            if (deleter == null && restorer == null)
            {
                try
                {
                    object seq = FindFirstOf("RoomEditSceneSequence");
                    if (seq != null)
                    {
                        if (deleter == null) deleter = ReadObjProp(seq, "PlacedRoomItemDeleter", "PlacedRoomItemDeleter");
                        if (restorer == null) restorer = ReadObjProp(seq, "RoomItemObjectRestorer", "RoomItemObjectRestorer");
                        if (deleter != null || restorer != null) via = "sequence";
                    }
                }
                catch { }
            }
            if (DateTime.UtcNow < _editApiAt) return;
            _editApiAt = DateTime.UtcNow.AddSeconds(1);
            string dn = deleter == null ? "none" : deleter.GetType().Name;
            string rn = restorer == null ? "none" : restorer.GetType().Name;
            if (via == "container") GameBridge.Log("edit_api deleter=" + dn + " restorer=" + rn + " via=container");
            else if (via == "provider") GameBridge.Log("edit_api deleter=" + dn + " restorer=" + rn + " via=provider");
            else if (via == "sequence") GameBridge.Log("edit_api deleter=" + dn + " restorer=" + rn + " via=sequence");
            else GameBridge.Log("edit_api deleter=" + dn + " restorer=" + rn + " via=none");
        }

        private static object ResolveDeleter(out string via)
        {
            via = "-";
            object d = null;
            try
            {
                string asm;
                Type dt = ScanDeleterType(out asm);
                if (dt != null) { d = GameBridge.Resolve(dt); if (d != null) via = "concrete"; }
            }
            catch { }
            if (d == null) { try { Type it = GameBridge.T("IPlacedRoomItemDeleter"); d = it == null ? null : GameBridge.Resolve(it); if (d != null) via = "iface"; } catch { } }
            return d;
        }

        private static bool OfficialDelete(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            try
            {
                object edDel, edRes;
                string edVia;
                ResolveEditApi(out edDel, out edRes, out edVia);
                string via = edVia;
                object d = edDel;
                if (d == null) d = ResolveDeleter(out via);
                if (d == null) return false;
                object idObj = MakePlacementId(id);
                if (idObj == null) return false;
                foreach (MethodInfo m in d.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "Delete" || m.GetParameters().Length != 1) continue;
                    try
                    {
                        m.Invoke(d, new[] { idObj });
                        object hu = HostUrd;
                        object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                        if (list == null)
                        {
                            GameBridge.Log("del_via=official id=" + id + " via=" + via + " verify=no_urd");
                            return true;
                        }
                        bool still = IdExistsInUrd(list, id);
                        if (still)
                        {
                            GameBridge.Log("del_via=official_stale id=" + id + " via=" + via + " still_urd=1");
                            return false;
                        }
                        GameBridge.Log("del_via=official id=" + id + " via=" + via + " verify=gone");
                        return true;
                    }
                    catch (Exception e) { AddStageErr("del_official", e); }
                    break;
                }
            }
            catch { }
            return false;
        }

        private static object FindParentHandlerById(string pid)
        {
            if (string.IsNullOrEmpty(pid)) return null;
            try { object h = _placedDict != null ? DictGet(_placedDict, pid) : null; if (h != null) return h; } catch { }
            return FindHandlerById(pid);
        }

        private static readonly Dictionary<string, DateTime> _attachSkipAt = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, int> _attachSkipN = new Dictionary<string, int>();
        private static void LogAttachSkip(string cid, string why, string detail)
        {
            try
            {
                int n = 0; _attachSkipN.TryGetValue(cid, out n); _attachSkipN[cid] = n + 1;
                DateTime at0;
                if (_attachSkipAt.TryGetValue(cid, out at0) && DateTime.UtcNow < at0) return;
                _attachSkipAt[cid] = DateTime.UtcNow.AddSeconds(2);
                GameBridge.Log("attach_setparent=skip reason=" + why + " err=" + detail + " id=" + cid + " n=" + (n + 1));
            }
            catch { }
        }

        private static bool HandlerInitialized(object h)
        {
            if (h == null) return false;
            try
            {
                object v = GameBridge.Prop(h, "IsInitialized");
                if (v == null) return true;
                return Convert.ToBoolean(v);
            }
            catch { return true; }
        }

        private static object FindHandlerById(string id)
        {
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object d = null;
                    try { d = GameBridge.Prop(o, "UserRoomItemPlacementData"); } catch { }
                    if (string.Equals(IdOr(d), id, StringComparison.OrdinalIgnoreCase)) return o;
                }
            }
            catch { }
            return null;
        }

        private static Type ScanRestorerType(out string asmHit)
        {
            asmHit = "-";
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int ai = 0; ai < asms.Length; ai++)
                {
                    var asm = asms[ai];
                    string an = "-";
                    try { an = asm.GetName().Name ?? "-"; } catch { }
                    Type[] ts = null;
                    try { ts = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException ex) { ts = ex.Types; }
                    catch { continue; }
                    int cnt = 0, hit = 0;
                    Type found = null;
                    if (ts != null)
                    {
                        for (int i = 0; i < ts.Length; i++)
                        {
                            var t = ts[i];
                            if (t == null) continue;
                            cnt++;
                            if (t.Name != null && t.Name.IndexOf("RoomItemObjectRestorer", StringComparison.Ordinal) >= 0)
                            { hit = 1; if (found == null) found = t; }
                        }
                    }
                    bool il2 = an.IndexOf("Il2Cpp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               an.IndexOf("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               an.IndexOf("RoomPreview", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (il2 || hit == 1)
                        GameBridge.Log("type_scan asm=" + an + " types=" + cnt + " restorer=" + hit);
                    if (hit == 1 && found != null)
                    {
                        asmHit = an;
                        GameBridge.Log("type_hit name=" + found.Name + " asm=" + an);
                        return found;
                    }
                }
            }
            catch { }
            return null;
        }

        private static object FirstSceneHandlerWithData()
        {
            int total, wd; string scenes;
            var all = ScanHandlersAll(out total, out wd, out scenes);
            for (int i = 0; i < all.Count; i++)
            {
                object o = all[i];
                object d = ReadObjProp(o, "UserRoomItemPlacementData", "_userRoomItemPlacementData");
                if (d == null) { try { string off; d = ReadDataByOffset(o, out off); } catch { } }
                if (d != null && !string.IsNullOrEmpty(IdOr(d))) return o;
            }
            GameBridge.Log("handler_scan total=" + total + " withData=" + wd + " scenes=" + scenes);
            return null;
        }

        private static bool IdExistsInUrd(object list, string id)
        {
            if (list == null || string.IsNullOrEmpty(id)) return false;
            try
            {
                int n = CountList(list);
                for (int i = 0; i < n; i++)
                {
                    string iid = IdOr(ListItem(list, i));
                    if (string.Equals(iid, id, StringComparison.Ordinal) ||
                        string.Equals(iid, id, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        private static UnityEngine.GameObject FindSceneGoByItem(string item)
        {
            try
            {
                Type ht = GameBridge.T("RoomItemObjectHandler");
                if (ht == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o = null;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object d = null;
                    try { d = GameBridge.Prop(o, "UserRoomItemPlacementData"); } catch { }
                    if (d == null) continue;
                    string it = StrId(GameBridge.Prop(d, "RoomItemId"));
                    if (!string.Equals(it, item, StringComparison.Ordinal)) continue;
                    var comp = o as UnityEngine.Component;
                    if (comp != null && comp.gameObject != null) return comp.gameObject;
                }
            }
            catch { }
            return null;
        }

        public static void PurgeClones()
        {
            int n = 0;
            try
            {
                var keys = new System.Collections.Generic.List<string>(_cloneGo.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    UnityEngine.GameObject go = null;
                    if (_cloneGo.TryGetValue(keys[i], out go) && go != null)
                    {
                        try { UnityEngine.Object.Destroy(go); n++; } catch { }
                    }
                }
                _cloneGo.Clear();
            }
            catch { }
            GameBridge.Log("clone_purge n=" + n);
        }

        private static bool ApplySingleAdd(string id, string item, string zone, string parent, string mid,
            float x, float y, float z, float rot, float? voff = null, float? scale = null, float? rotSpeed = null)
        {
            try
            {
                return ApplySingleAddCore(id, item, zone, parent, mid, x, y, z, rot, voff, scale, rotSpeed);
            }
            finally
            {
                if (Rebuilding)
                {
                    Rebuilding = false;
                    _rebuildAt = DateTime.MinValue;
                    GameBridge.Log("add_finally_reset=1 id=" + id);
                }
            }
        }

        private static bool ApplySingleAddCore(string id, string item, string zone, string parent, string mid,
            float x, float y, float z, float rot, float? voff = null, float? scale = null, float? rotSpeed = null)
        {
            if (zone == "-" || string.IsNullOrEmpty(zone)) { GameBridge.Log("dash_null field=zone"); zone = null; }
            if (parent == "-" || string.IsNullOrEmpty(parent)) { GameBridge.Log("dash_null field=parent"); parent = null; }
            try
            {
                object existing = FindHandlerById(id);
                if (existing != null)
                {
                    // d280: handler exists but the URD entry is missing (e.g. a previous add restored the visual
                    // but ListAdd failed) -> repair the URD link instead of blindly skipping.
                    object luE = null;
                    try { object huE = HostUrd ?? GetCurrentUrd(); luE = huE == null ? null : GameBridge.Prop(huE, "UserRoomItemPlacementDataList"); } catch { }
                    if (luE != null && !IdExistsInUrd(luE, id))
                    {
                        object hdE = null;
                        try { hdE = GameBridge.Prop(existing, "UserRoomItemPlacementData"); } catch { }
                        if (hdE != null && ListAdd(luE, hdE))
                        {
                            CntDup++;
                            GameBridge.Log("dup_guard id=" + id + " action=repair_urd");
                            _lastAddErr = "ok";
                            try { QueueVisualCheck(id, item, zone); } catch { }
                            return true;
                        }
                    }
                    CntDup++;
                    GameBridge.Log("dup_guard id=" + id + " action=skip");
                    _lastAddErr = "ok";
                    try { QueueVisualCheck(id, item, zone); } catch { }
                    return true;
                }
                // d280: the id already exists in the URD (snapshot item whose handler is still loading, or a
                // retried add after data_only) -> never rebuild/replace it; just make sure a visual check is queued.
                object lu0 = HostUrd == null ? null : GameBridge.Prop(HostUrd, "UserRoomItemPlacementDataList");
                if (lu0 != null && IdExistsInUrd(lu0, id))
                {
                    CntDup++;
                    GameBridge.Log("dup_guard id=" + id + " action=skip_urd");
                    _lastAddErr = "ok";
                    try { QueueVisualCheck(id, item, zone); } catch { }
                    return true;
                }
            }
            catch { }
            int before = ItemsNow();
            bool sparseAdd = SceneDensityLog();
            object proto = null;
            string protoId = "-";
            try
            {
                object hu0 = HostUrd ?? GetCurrentUrd();
                object l0 = hu0 == null ? null : GetItemList(hu0, "proto");
                int n0 = CountList(l0);
                string psrc = "none";
                if (n0 > 0)
                {
                    proto = ListItem(l0, 0);
                    psrc = "first";
                    for (int i = 0; i < n0; i++)
                    {
                        object pl0 = ListItem(l0, i);
                        string it0 = pl0 == null ? null : StrId(GameBridge.Prop(pl0, "RoomItemId"));
                        if (!string.IsNullOrEmpty(item) && string.Equals(it0, item, StringComparison.Ordinal))
                        { proto = pl0; psrc = "same"; break; }
                    }
                    if (psrc != "same" && !string.IsNullOrEmpty(zone))
                    {
                        for (int i = 0; i < n0; i++)
                        {
                            object pl0 = ListItem(l0, i);
                            string z0 = pl0 == null ? null : StrId(GameBridge.Prop(pl0, "RoomPlaceZoneId"));
                            if (string.Equals(z0, zone, StringComparison.Ordinal)) { proto = pl0; psrc = "zone"; break; }
                        }
                    }
                }
                GameBridge.Log("proto_pick item=" + (item ?? "-") + " src=" + psrc + " n=" + n0);
            }
            catch (Exception e) { AddStageErr("proto", e); }
            if (proto == null)
            {
                // d224: fall back to any scene handler data before giving up.
                try
                {
                    Type ht1 = GameBridge.T("RoomItemObjectHandler");
                    if (ht1 != null)
                    {
                        var arr1 = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht1));
                        for (int qi = 0; arr1 != null && qi < arr1.Length; qi++)
                        {
                            object o = null;
                            try { o = arr1[qi]; } catch { continue; }
                            if (o == null) continue;
                            object qd = null;
                            try { qd = GameBridge.Prop(o, "UserRoomItemPlacementData"); } catch { }
                            if (qd != null) { proto = qd; break; }
                        }
                    }
                }
                catch { }
                if (proto != null) GameBridge.Log("proto_src=scene");
                else GameBridge.Log("proto_src=blank");
            }
            protoId = proto == null ? "-" : (IdOr(proto) ?? "-");
            string newId = string.IsNullOrEmpty(id) ? NewUlid() : id;
            bool idReplaced = false;
            if (!string.IsNullOrEmpty(id) && id.StartsWith("TESTSEQ", StringComparison.OrdinalIgnoreCase))
            {
                newId = NewUlid();
                idReplaced = true;
            }
            GameBridge.Log("add_id_keep want=" + (id ?? "-") + " use=" + newId + " replaced=" + (idReplaced ? 1 : 0));
            float px = float.NaN, py = 0, pz = 0;
            bool havePos = false;
            try
            {
                object pp0 = GameBridge.Prop(proto, "PlacedPosition");
                if (pp0 != null) { px = F(pp0, "x"); py = F(pp0, "y"); pz = F(pp0, "z"); havePos = !float.IsNaN(px); }
            }
            catch (Exception e) { AddStageErr("proto", e); }
            float nx = x, ny = y, nz = z;
            GameBridge.Log("add_pos_src=remote x=" + N(nx) + " y=" + N(ny) + " z=" + N(nz));
            object edDel = null, edRes = null;
            string evia = "-";
            try { ResolveEditApi(out edDel, out edRes, out evia); } catch { }
            if (edRes == null)
            {
                try { ResolveEditApi(out _, out edRes, out evia); } catch { }
                GameBridge.Log("edit_api_retry ok=" + (edRes != null ? 1 : 0));
            }
            if (edRes != null && _restorer == null) { _restorer = edRes; GameBridge.Log("restorer_backfill=1"); }
            string rstName = edRes == null ? "none" : edRes.GetType().Name;
            GameBridge.Log("add_restorer via=" + evia + " restorer=" + rstName + " installer_found=" + (evia == "installer" ? 1 : 0));
            GameBridge.Log("apply_add begin mid=" + mid + " proto=" + protoId + " new=" + newId +
                " pos=" + N(nx) + "," + N(ny) + "," + N(nz));
            if (before < 0)
            {
                GameBridge.Log("apply_skip=no_count op=add");
                GameBridge.Log("p4_apply op=add mode=single mid=" + mid + " items_before=-1 items_after=-1 ok=0 err=no_count");
                return false;
            }
            Rebuilding = true;
            _rebuildAt = DateTime.UtcNow;
            _suppressAllUntil = DateTime.UtcNow.AddSeconds(3);
            _suppressEndLogged = false;
            SetSuppress("add", newId, 500);
            GameBridge.Log("apply_guard=1");
            bool ok = false;
            string err = null;
            string addVia = "-";
            string via = "deepcopy";
            bool posKeep = false;
            object pl = null;
            string blankErr = null;
            try { pl = BuildBlank(newId, item, zone, parent, nx, ny, nz, rot, out blankErr, voff, scale, rotSpeed); }
            catch (Exception e) { blankErr = e.GetType().Name; }
            if (pl != null) { via = "blank"; FieldDump(pl, "remote"); }
            else if (proto != null)
            {
                GameBridge.Log("build=deepcopy_fallback why=" + (blankErr ?? "-"));
                try { pl = BuildDeepCopy(proto, newId, item, nx, ny, nz, rot, out via, out protoId, out posKeep); }
                catch (Exception e) { AddStageErr("copy", e); }
                try
                {
                    if (pl != null && string.IsNullOrEmpty(parent))
                    {
                        // d280: clear the proto's parent via the interop property setter (backing field is a property here).
                        bool pdok = false;
                        try { pdok = GameBridge.SetProp(pl, "ParentRoomItemPlacementId", null); } catch { }
                        if (!pdok)
                        {
                            try
                            {
                                var bp = pl.GetType().GetProperty("_ParentRoomItemPlacementId_k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                if (bp != null && bp.CanWrite) { bp.SetValue(pl, null); pdok = true; }
                            }
                            catch { }
                        }
                        if (pdok) GameBridge.Log("parent_null_deep ok=1 id=" + newId);
                        else { GameBridge.Log("parent_null_deep ok=0 id=" + newId); GameBridge.Log("parent_deep_keep id=" + newId); }
                    }
                    else if (pl != null && !string.IsNullOrEmpty(parent))
                    {
                        bool pokd = false;
                        try
                        {
                            object pidObj = MakePlacementId(parent);
                            if (pidObj != null)
                            {
                                pokd = GameBridge.SetProp(pl, "ParentRoomItemPlacementId", pidObj);
                                if (!pokd)
                                {
                                    var pbf2 = pl.GetType().GetField("<ParentRoomItemPlacementId>k__BackingField",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    if (pbf2 != null) { pbf2.SetValue(pl, pidObj); pokd = true; }
                                }
                            }
                        }
                        catch { }
                        GameBridge.Log("parent_set_deep ok=" + (pokd ? 1 : 0) + " id=" + newId + " parent=" + parent);
                    }
                }
                catch { }
                try
                {
                    if (pl != null)
                    {
                        bool frot = false, fvoff = false, fscale = false, frspd = false;
                        try { frot = GameBridge.SetProp(pl, "PlacedRotation", rot); } catch { }
                        fvoff = SetNullableF(pl, "VerticalOffset", voff);
                        fscale = SetNullableF(pl, "Scale", scale);
                        frspd = SetNullableF(pl, "RotationSpeed", rotSpeed);
                        GameBridge.Log("deep_fields ok=" + (frot && fvoff && fscale && frspd ? 1 : 0) + " rot=" + (frot ? 1 : 0) + " voff=" + (fvoff ? 1 : 0) +
                            " scale=" + (fscale ? 1 : 0) + " rotspd=" + (frspd ? 1 : 0) + " rot_v=" + N(rot));
                    }
                }
                catch { }
            }
            if (pl == null && proto == null)
            {
                Rebuilding = false;
                _rebuildAt = DateTime.MinValue;
                _lastAddErr = "proto_none";
                GameBridge.Log("add_skip=proto_none");
                GameBridge.Log("p4_apply op=add mode=single mid=" + mid + " ok=0 err=proto_none");
                return false;
            }
            if (pl == null) { GameBridge.Log("add_skip=copy_null"); err = "copy"; }
            object hu = HostUrd ?? GetCurrentUrd();
            object list = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
            if (pl != null)
            {
                GameBridge.Log("build_via=" + via + " proto=" + protoId);
            GameBridge.Log("add_fields id=" + newId + " item=" + (item ?? "-") + " zone=" + (zone ?? "-") +
                " parent=" + (parent ?? "-") + " pos=" + N(nx) + "," + N(ny) + "," + N(nz));
                bool idOk = false;
                try { idOk = SetIdField(pl, "RoomItemPlacementId", newId); }
                catch (Exception e) { AddStageErr("id", e); }
                try
                {
                    string gotId = StrId(GameBridge.Prop(pl, "RoomItemPlacementId"));
                    if (!string.Equals(gotId, newId, StringComparison.OrdinalIgnoreCase))
                    {
                        string idBefore = gotId;
                        object rid = MakePlacementId(newId);
                        bool setOk = false;
                        try
                        {
                            var bf = pl.GetType().GetField("<RoomItemPlacementId>k__BackingField",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (bf != null && rid != null) { bf.SetValue(pl, rid); setOk = true; }
                        }
                        catch { }
                        if (!setOk)
                        {
                            try { setOk = GameBridge.SetProp(pl, "RoomItemPlacementId", rid); } catch { }
                        }
                        gotId = StrId(GameBridge.Prop(pl, "RoomItemPlacementId"));
                        idOk = setOk && string.Equals(gotId, newId, StringComparison.OrdinalIgnoreCase);
                        GameBridge.Log("id_set ok=" + (idOk ? 1 : 0) + " want=" + newId +
                            " got_before=" + (idBefore ?? "-") + " got_after=" + (gotId ?? "-") + " via=backing");
                    }
                }
                catch { }
                if (!idOk) { AddStageErr("id", null); err = "id"; }
                else
                {
                    bool posOk = SetNullableVector3(pl, "PlacedPosition", nx, ny, nz);
                    if (!posOk) { if (err == null) { err = "pos"; _lastAddErr = "pos"; } }
                    bool itemOk = false;
                    int wantItem = -1;
                    if (int.TryParse(item, out wantItem))
                    {
                        try
                        {
                            Type rit = GameBridge.T("RoomItemId");
                            if (rit != null)
                            {
                                object rid = Activator.CreateInstance(rit, new object[] { wantItem });
                                itemOk = GameBridge.SetProp(pl, "RoomItemId", rid);
                                if (!itemOk)
                                {
                                    try
                                    {
                                        var f = pl.GetType().GetField("<RoomItemId>k__BackingField",
                                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                        if (f != null) { f.SetValue(pl, rid); itemOk = true; }
                                    }
                                    catch { }
                                }
                            }
                        }
                        catch { }
                    }
                    else { if (err == null) { err = "item_parse"; _lastAddErr = "item_parse"; } GameBridge.Log("item_parse_fail item=" + (item ?? "-")); }
                    string gotItem = "-";
                    string prefabKey = "?";
                    try
                    {
                        object g = GameBridge.Prop(pl, "RoomItemId");
                        gotItem = g == null ? "-" : StrId(g);
                        if (g != null)
                        {
                            var pm = g.GetType().GetMethod("ToPrefabAddressableKey",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                            if (pm != null && pm.GetParameters().Length == 0)
                                prefabKey = pm.Invoke(pm.IsStatic ? null : g, null)?.ToString() ?? "?";
                        }
                    }
                    catch { }
                    GameBridge.Log("item_set ok=" + (itemOk ? 1 : 0) + " want=" + (item ?? "-") + " got=" + gotItem + " prefab=" + prefabKey);
                    if (!itemOk)
                    {
                        if (err == null) { err = "item"; _lastAddErr = "item"; }
                        GameBridge.Log("err=item want=" + (item ?? "-") + " got=" + gotItem);
                    }
                    else if (wantItem >= 0 && !string.Equals(gotItem, wantItem.ToString(), StringComparison.Ordinal))
                    {
                        err = "item_mismatch";
                        _lastAddErr = "item_mismatch";
                        GameBridge.Log("err=item_mismatch want=" + wantItem + " got=" + gotItem);
                    }
                    bool zoneWant = !string.IsNullOrEmpty(zone) && zone != "-";
                    bool zoneOk = false;
                    try { if (zoneWant) zoneOk = SetIdField(pl, "RoomPlaceZoneId", zone); } catch { }
                    string gotZone = "-";
                    try { object gz = GameBridge.Prop(pl, "RoomPlaceZoneId"); gotZone = gz == null ? "-" : StrId(gz); } catch { }
                    GameBridge.Log("zone_set ok=" + (zoneOk ? 1 : 0) + " want=" + (zone ?? "-") + " got=" + gotZone);
                    if (zoneWant && !zoneOk)
                    {
                        if (err == null) { err = "zone"; _lastAddErr = "zone"; }
                        GameBridge.Log("err=zone want=" + zone + " got=" + gotZone);
                    }
                    try
                    {
                        if (!string.IsNullOrEmpty(parent) && parent != "-")
                        {
                            object pid = MakePlacementId(parent);
                            if (pid != null) GameBridge.SetProp(pl, "ParentRoomItemPlacementId", pid);
                        }
                    }
                    catch { }
                }
            }
            if (pl != null && err == null && CountList(list) <= 0) err = "list";
            bool skipRestorer = false;             // single-piece add always runs the restorer
            if (skipRestorer) GameBridge.Log("sparse_restorer=skip id=" + newId + " sparse=" + (sparseAdd ? 1 : 0));
            if (pl != null && err == null && edRes != null && !skipRestorer)
            {
                try
                {
                    int dn = CountList(list);
                    int keep = -1;
                    for (int i = dn - 1; i >= 0; i--)
                    {
                        string iid = IdOr(ListItem(list, i));
                        if (!(string.Equals(iid, newId, StringComparison.Ordinal) ||
                              string.Equals(iid, newId, StringComparison.OrdinalIgnoreCase))) continue;
                        if (keep < 0) { keep = i; }
                        else { ListRemoveAt(list, i); }
                    }
                    if (keep >= 0) GameBridge.Log("urd_dedup n_after=" + CountList(list));
                }
                catch { }
                bool exists = IdExistsInUrd(list, newId);
                if (exists) { GameBridge.Log("urd_append skip=exists"); ok = true; addVia = "data_only"; }
                else
                {
                    GameBridge.Log("restorer_call fire=1 n=1 single=1");
                    bool rok = false;
                    string rd = null;
                    try
                    {
                        if (edRes != null) rok = GameBridge.RestoreWithInstance(edRes, hu, pl, out rd, out _);
                        else rok = GameBridge.RestoreItemsFromUrd(hu, out rd, out _);
                    }
                    catch { }
                    if (rok) { ok = true; addVia = "restorer"; }
                    else err = "restore";
                }
            }
            bool allowDataOnly = err == null || err == "restore";
            if (!ok && pl != null && allowDataOnly)
            {
                bool exists = IdExistsInUrd(list, newId);
                if (exists) { GameBridge.Log("urd_append skip=exists"); ok = true; addVia = "data_only"; }
                else if (ListAdd(list, pl)) { ok = true; addVia = "data_only"; }
                else err = "add";
            }
            bool vis = false;
            bool pending = false;
            if (ok)
            {
                if (addVia == "restorer")
                {
                    _pvActive = true; _pvNewId = newId; _pvItem = item; _pvAt = DateTime.UtcNow; _pvTry = 0;
                    pending = true;
                    GameBridge.Log("add_visual=official pending=1");
                }
                else GameBridge.Log("add_visual=0");
            }
            try
            {
                if (!string.IsNullOrEmpty(parent) && parent != "-")
                {
                    object ph = FindParentHandlerById(parent);
                    if (ph == null || !HandlerInitialized(ph))
                    {
                        _pendingAttach[newId] = parent;
                        _pendingAttachAt[newId] = DateTime.UtcNow;
                        GameBridge.Log("attach_wait id=" + newId + " parent=" + parent + " init=" + (ph == null ? 0 : 1));
                    }
                }
            }
            catch { }
            try
            {
                int dupN = 0;
                Type ht0 = GameBridge.T("RoomItemObjectHandler");
                if (ht0 != null)
                {
                    var arr0 = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(ht0));
                    for (int qi = 0; arr0 != null && qi < arr0.Length; qi++)
                    {
                        object o = null;
                        try { o = arr0[qi]; } catch { continue; }
                        if (o == null) continue;
                        object qd = null;
                        try { qd = GameBridge.Prop(o, "UserRoomItemPlacementData"); } catch { }
                        if (qd == null) continue;
                        if (!string.Equals(IdOr(qd), newId, StringComparison.OrdinalIgnoreCase)) continue;
                        dupN++;
                        if (dupN > 1)
                        {
                            GameBridge.Log("dup_guard id=" + newId + " action=destroy2 dup_n=" + dupN);
                            try { var c = o as UnityEngine.Component; if (c != null && c.gameObject != null) c.gameObject.SetActive(false); } catch { }
                        }
                    }
                    if (dupN > 1) GameBridge.Log("dup_guard id=" + newId + " dup_n=" + dupN);
                }
            }
            catch { }
            if (ok) AddInteractiveLog("pre", newId);
            Rebuilding = false;
            _rebuildAt = DateTime.MinValue;
            GameBridge.Log("apply_guard=0 ok=" + (ok ? 1 : 0));
            int after = ItemsNow();
            try
            {
                if (ok && after >= 0 && after == before)
                {
                    object huLu = HostUrd ?? GetCurrentUrd();
                    object lu = huLu == null ? null : GetItemList(huLu, "urd_add");
                    bool exU = IdExistsInUrd(lu, newId);
                    if (exU)
                    {
                        GameBridge.Log("urd_add skip=exists id=" + newId + " n_before=" + before + " n_after=" + after + " keep_ok=1");
                    }
                    else
                    {
                        bool added = lu != null && ListAdd(lu, pl);
                        int a2 = ItemsNow();
                        GameBridge.Log("urd_add ok=" + ((a2 == before + 1) ? 1 : 0) + " n_before=" + before + " n_after=" + a2 +
                            " add_false=" + (added ? 0 : 1) + " list_type=" + (lu == null ? "-" : lu.GetType().Name) +
                            " elem=" + (pl == null ? "-" : pl.GetType().Name));
                        if (a2 == before + 1)
                        {
                            after = a2;
                            try
                            {
                                object last = ListItem(lu, a2 - 1);
                                string idRead = StrId(GameBridge.Prop(last, "RoomItemPlacementId"));
                                GameBridge.Log("urd_add id_read=" + (idRead ?? "-") + " want=" + newId);
                                if (!string.Equals(idRead, newId, StringComparison.OrdinalIgnoreCase))
                                { ok = false; err = "id_not_written"; }
                            }
                            catch { }
                        }
                        else { ok = false; if (err == null) err = "urd_no_inc"; }
                    }
                }
                else if (ok)
                {
                    GameBridge.Log("urd_add ok=1 n_before=" + before + " n_after=" + after);
                }
            }
            catch { }
            ApplyCtx();
            bool inDict = ok && DictHas(newId);
            string vstr = pending ? "pending" : (vis ? "1" : "0");
            if (addVia == "restorer")
                GameBridge.Log("add_via=restorer visual=" + vstr + " proto=" + protoId + " new=" + newId +
                    " items_before=" + before + " items_after=" + after + " ok=1");
            else if (addVia == "data_only")
                GameBridge.Log("add_via=data_only visual=" + vstr + " proto=" + protoId + " new=" + newId +
                    " items_before=" + before + " items_after=" + after + " ok=1");
            else
                GameBridge.Log("add_via=none proto=" + protoId + " new=" + newId +
                    " items_before=" + before + " items_after=" + after + " ok=" + (ok ? 1 : 0) + " err=" + (err ?? "gap") +
                " in_dict=" + (inDict ? 1 : 0));
            if (ok)
            {
                _lastAddErr = "ok";
                LastAddPid = newId;
                _handlersAt = DateTime.MinValue;
                GameBridge.Log("handler_cache_invalidate=1 id=" + newId);
                try { if (_curFrom == "TEST") { _simIds.Add(newId); GameBridge.Log("sim_id_add n=" + _simIds.Count); } } catch { }
                CntAddOk++;
                QueueVisualCheck(newId, item, zone);
                GameBridge.Log("add_pid_actual=" + newId + " want=" + (id ?? "-"));
                if (addVia != "restorer") { try { RestoreOneVisual(pl, newId); } catch { } }
                if (!string.Equals(id, newId, StringComparison.OrdinalIgnoreCase))
                    GameBridge.Log("id_replaced want=" + (id ?? "-") + " actual=" + newId);
            }
            if (ok) GameBridge.Log("dict_has id=" + newId + " ok=" + (DictHas(newId) ? 1 : 0));
            GameBridge.Log("p4_apply op=add mode=single mid=" + mid + " items_before=" + before +
                " items_after=" + after + " ok=" + (ok ? 1 : 0) + " visual=" + vstr + (ok ? "" : " err=" + (err ?? "gap")));
            return ok;
        }

        private static bool SetIdField(object pl, string field, string id)
        {
            try
            {
                var prop = pl.GetType().GetProperty(field,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Type ft = prop == null ? null : prop.PropertyType;
                if (ft == null) return false;
                object idObj = null;
                foreach (ConstructorInfo ci in ft.GetConstructors(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ci.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != typeof(string)) continue;
                    try { idObj = ci.Invoke(new object[] { id }); } catch { }
                    break;
                }
                if (idObj == null) return false;
                prop.SetValue(pl, idObj);
                try
                {
                    var bf = pl.GetType().GetField("<" + field + ">k__BackingField",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (bf != null) bf.SetValue(pl, idObj);
                }
                catch { }
                return true;
            }
            catch { return false; }
        }
    }
}
