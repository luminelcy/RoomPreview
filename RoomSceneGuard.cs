using System;

namespace RoomPreview
{
    /// <summary>P2-m8: unload only the NON-active S_RoomScene instances; the active room is never touched.</summary>
    internal static class RoomSceneGuard
    {
        private static string _phase;
        private static DateTime _nextAt = DateTime.MinValue;
        private static int _tries;
        private static DateTime _assertAt = DateTime.MinValue;
        private static DateTime _bannerAt = DateTime.MinValue;
        private static bool _countLogged;

        public static bool Busy { get { return _phase != null; } }

        public static void Queue(string phase)
        {
            _phase = string.IsNullOrEmpty(phase) ? "pre_enter" : phase;
            _tries = 0;
            _nextAt = DateTime.MinValue;
            _countLogged = false;
        }

        public static void AssertSingleAfter(double delay)
        {
            _assertAt = DateTime.UtcNow.AddSeconds(delay < 0 ? 0 : delay);
        }

        public static void Tick()
        {
            try
            {
                var now = DateTime.UtcNow;

                if (_assertAt != DateTime.MinValue && now >= _assertAt)
                {
                    _assertAt = DateTime.MinValue;
                    int na = GameBridge.CountLoadedRooms();
                    GameBridge.Log("room_scene_count=" + na + " phase=post_enter");
                    if (na == 1) GameBridge.Log("room_scene_single ok=1");
                    else if (na > 1)
                    {
                        GameBridge.Log("room_scene_multi n=" + na + " phase=post_enter");
                        if (now >= _bannerAt)
                        {
                            _bannerAt = now.AddSeconds(60);
                            try { EnterOverlay.ShowBanner("场景重叠，建议重启"); } catch { }
                        }
                    }
                }

                if (_phase == null) return;
                if (now < _nextAt) return;

                bool actRoom = false;
                try { actRoom = GameBridge.IsActiveScene("S_RoomScene"); } catch { }
                int keep = GameBridge.ActiveSceneHandle();
                int extra = actRoom ? GameBridge.CountExtraRoomScenes(keep) : 0;
                if (!_countLogged)
                {
                    _countLogged = true;
                    int total = GameBridge.CountLoadedRooms();
                    GameBridge.Log("room_scene_count=" + total +
                        (_phase == "startup" ? " phase=startup" : " phase=pre_enter"));
                }
                if (!actRoom || extra <= 0)
                {
                    _phase = null;
                    return;
                }
                if (_tries >= 4)
                {
                    GameBridge.Log("room_scene_unload fail reason=official_failed extra=" + extra);
                    _phase = null;
                    return;
                }
                _tries++;
                GameBridge.Log("drain_disabled=1 where=guard");
                _nextAt = now.AddSeconds(0.5);
                _phase = null;
            }
            catch (Exception e)
            {
                GameBridge.Log("room_scene_unload fail reason=ex_" + e.GetType().Name);
                _phase = null;
            }
        }
    }
}
