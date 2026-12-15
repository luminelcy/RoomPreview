using System;

namespace RoomPreview
{
    /// <summary>d199: single session gate - online subsystems run only while hosting or guesting.</summary>
    internal static class SessionGate
    {
        public enum Mode { Idle, Hosting, Guesting, Exiting }

        private static Mode _mode = Mode.Idle;
        private static DateTime _since = DateTime.MinValue;
        private static DateTime _tickAt = DateTime.MinValue;
        private static DateTime _idleLogAt = DateTime.MinValue;

        public static bool Active => _mode == Mode.Hosting || _mode == Mode.Guesting;
        public static bool IsHosting => _mode == Mode.Hosting;
        public static bool IsGuesting => _mode == Mode.Guesting;
        public static string Name
        {
            get
            {
                switch (_mode)
                {
                    case Mode.Hosting: return "hosting";
                    case Mode.Guesting: return "guesting";
                    case Mode.Exiting: return "exiting";
                    default: return "idle";
                }
            }
        }

        private static void Move(Mode m, string why)
        {
            string from = Name;
            bool wasActiveM = _mode == Mode.Hosting || _mode == Mode.Guesting;
            _mode = m;
            _since = DateTime.UtcNow;
            if ((m == Mode.Hosting || m == Mode.Guesting) && !wasActiveM)
            {
                try { FurnitureSync.SessionReset(); } catch { }
            }
            bool g = false; try { g = P3Link.GuestActive; } catch { }
            bool hp = false; try { hp = SnapP2P.HasPeer; } catch { }
            bool ownerSelf = false;
            try
            {
                ulong lid = ManagedSteam.LobbyId;
                ulong self = ManagedSteam.SelfId();
                ulong own = lid != 0 ? ManagedSteam.Owner(lid) : 0;
                ownerSelf = own != 0 && own == self;
                GameBridge.Log("owner=" + (ownerSelf ? "self" : "other") + " owner_id=" + SnapP2P.Hash8(own) + " self_id=" + SnapP2P.Hash8(self));
            }
            catch { }
            string roleSrc = g ? "conn" : (ownerSelf ? "solo" : (hp ? "conn" : "solo"));
            GameBridge.Log("session=" + Name + " why=" + (why ?? "-") + " from=" + from +
                " role=" + (g ? "guest" : "host") + " role_src=" + roleSrc + " peer=" + (hp ? 1 : 0));
            if (!g && roleSrc == "solo")
            {
                try { GuestSession.BeginHost("solo"); } catch { }
            }
            try { RoomPreviewMod.SimSeqAbort("session_change"); } catch { }
        }

        /// <summary>d221: only truly disconnected idle sessions gate incoming applies.</summary>
        public static bool IdleAndDisconnected()
        {
            if (Active) return false;
            try
            {
                if (SnapP2P.HasPeer) return false;
                if (SnapP2P.Rt2Count > 0) return false;
            }
            catch { }
            return true;
        }

        public static void SetHosting(string why) { Move(Mode.Hosting, why); try { FurnitureSync.DumpZoneListOnce(); } catch { } }
        public static void SetGuesting(string why) { Move(Mode.Guesting, why); try { FurnitureSync.DumpZoneListOnce(); } catch { } }
        public static void SetExiting(string why) { Move(Mode.Exiting, why); }

        public static void SetIdle(string why)
        {
            bool wasActive = _mode != Mode.Idle;
            Move(Mode.Idle, why);
            // d280: disarm drops the guest baseline snapshot; verify/restore BEFORE disarming so a guest
            // native save written just before watchdog/timeout idle is still rolled back.
            if (wasActive) { try { SaveFileGuard.VerifySlots(); } catch { } }
            try { P20.ResetP222Log(); } catch { }
            try { SaveFileGuard.Disarm(); } catch { }
            try { FurnitureSync.OnLinkEnd(); } catch { }
            if (!wasActive) return;
        }

        private static void ForceIdle(string reason, ulong lobby, bool peer, double el)
        {
            GameBridge.Log("watchdog_reset=1 reason=" + reason + " mode=" + Name +
                " lobby=" + lobby + " peer=" + (peer ? 1 : 0) + " el=" + (int)el);
            GameBridge.Log("force_idle reason=" + reason + " role=" + (P3Link.GuestActive ? "guest" : "host"));
            SetIdle("watchdog");
        }

        /// <summary>Call every frame from FurnitureSync.Tick; internally 2s, and only when not idle.</summary>
        public static void Watchdog()
        {
            var now = DateTime.UtcNow;
            if (_mode == Mode.Idle)
            {
                if (now >= _idleLogAt)
                {
                    _idleLogAt = now.AddSeconds(60);
                    GameBridge.Log("session=idle alive=1");
                }
                return;
            }
            if (now < _tickAt) return;
            _tickAt = now.AddSeconds(2);
            double el = _since == DateTime.MinValue ? 0 : (now - _since).TotalSeconds;
            ulong lobbyId = 0;
            try { lobbyId = ManagedSteam.LobbyId; } catch { }
            bool hasPeer = false;
            try { hasPeer = SnapP2P.HasPeer; } catch { }
            bool lobbyBusy = false;
            try { lobbyBusy = RoomPreviewMod.LobbyBusy; } catch { }
            if (_mode == Mode.Hosting)
            {
                if (lobbyId == 0 && !lobbyBusy && el > 30.0) ForceIdle("no_lobby", lobbyId, hasPeer, el);
            }
            else if (_mode == Mode.Guesting)
            {
                if (!hasPeer && el > 30.0)
                {
                    bool rxRecent = false;
                    try { rxRecent = SnapP2P.LastRxAt != DateTime.MinValue && (DateTime.UtcNow - SnapP2P.LastRxAt).TotalSeconds < 10.0; } catch { }
                    if (rxRecent) GameBridge.Log("watchdog_skip reason=rx_recent rt2_rx=" + SnapP2P.Rt2Count);
                    else ForceIdle("no_peer", lobbyId, hasPeer, el);
                }
            }
            else if (_mode == Mode.Exiting && el > 12.0) ForceIdle("exit_timeout", lobbyId, hasPeer, el);
        }
    }
}
