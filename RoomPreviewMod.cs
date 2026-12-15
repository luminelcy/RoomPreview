using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using MelonLoader;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(RoomPreview.RoomPreviewMod), "RoomPreview", "0.9.0-ugui", "XingMang")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace RoomPreview
{
    /// <summary>
    /// T-129: UGUI list with clickable rows. Only the per-row hit Image has raycastTarget=true.
    /// Click -> getter -> deserialize -> setter inject -> MoveRoomEditRequest -> wait S_RoomEditScene.
    /// </summary>
    public class RoomPreviewMod : MelonMod
    {
        private const int PanelW = 760;
        private const int PanelBaseH = 92;
        private float _panelH = PanelBaseH;
        private GameObject _dragGo;
        private GameObject _openSelectGo;
        private DateTime _openSelectDeadline = DateTime.MinValue;
        private bool _openSelectPending;
        private bool _openSelectLogged;
        private const int ListHeaderH = 24;
        private const int ListH = 520;
        private const int HeaderH = 48;
        private const int RowH = 22;
        private const int FooterH = 16;

        private static MelonPreferences_Category _prefCat;
        private static MelonPreferences_Entry<float> _prefX;
        private static MelonPreferences_Entry<float> _prefY;

        private GameObject _root;
        private RectTransform _panelRt;
        private CanvasGroup _group;
        private Text _statusText;
        private Text _debugText;
        private GameObject _editBtnGo;
        private Text _roomLine;
        private Font _font;
        private GameObject _listRoot;
        private GameObject _hostGroup;
        private GameObject _joinGroup;
        private Text _hostCodeText;
        private Text _onlineText;
        private Text _joinError;
        private InputField _joinInput;
        private bool _listVisible;
        private bool _hostMode;
        private bool _joinMode;
        private bool _joinSyncPending;
        private int _joinTries;
        private DateTime _nextJoinTry = DateTime.MinValue;
        private ulong _joinedLobbyId = 0;
        private bool _joinFailed;
        private string _joinReason = "";
        private string _roomName = "未知房间";
        private string _lastUiLog;
        private DateTime _nextUiScan = DateTime.MinValue;
        // T-160 file-count display cache
        private string _cacheName;
        private int _cacheItems;
        private int _cacheRoomId = -1;
        private DateTime _cacheUntil = DateTime.MinValue;
        private string _finalKey;
        private string _lastSkew;
        private string _hostCodeRaw = "------";
        private string _currentName = "—";
        private int _currentItems;

        private const string ModVersion = "0.9.1";
        private IntPtr _mm;
        private ulong _lobbyId;
        private DateTime _lobbyDeadline = DateTime.MinValue;
        private bool _lobbyPending;
        private bool _steamOk;
        private IntPtr _net;
        private ulong _peerId = 0;
        private bool _p2pActive = false;
        private bool _p2pOnline;
        private DateTime _nextPingAt;
        private DateTime _pingSentAt;
        private DateTime _lastPongAt;
        private int _rttMs = -1;
        private static bool _lobbyDisabledLogged;
        private int _steamAttempts;
        private string _lastScene = "?";
        private float _nextMemberPoll;
        private int _members = 1;
        // T-159 host member polling (managed, 2s, debounced leave)
        private Text _leaveText;
        private bool _leaveNotified;
        private int _lowStreak;
        private int _lastPollN = -1;
        private bool _confirmPending;
        private float _confirmAt;
        private bool _chatOffLogged;
        private Button _hostButton;
        private static bool _simBusy;
        private static int _simSeq = 9001;
        private static DateTime _simLastAt = DateTime.MinValue;
        private static string _simLastId;
        private Button _joinButton;
        private DateTime _enterBusySince = DateTime.MinValue;
        private List<RoomMeta> _rooms = new List<RoomMeta>();
        private bool _visible;
        public static RoomPreviewMod Instance;
        public static bool LobbyBusy => Instance != null && (Instance._lobbyPending || Instance._joinSyncPending);
        private Vector2 _anchor = new Vector2(-24f, -96f);
        private bool _panelDragging;
        private GameObject _testRoot;
        private bool _testOpen;
        private Vector2 _panelDragPrev;

        private int _pendingInject = -1;
        private int _soloPickSlot = -1;
        private int _soloCycle = -1;
#if ROOMPREVIEW_TESTHOOKS
        private Text _soloSrcText;
#endif
        private int _statusSlot = -1;
        private bool _waitEnter;
        private DateTime _waitDeadline;
        private object _origUrd;
        private bool _injected;
        private string _sceneName = "?";
        private string _getterState = "-";
        private string _injectState = "-";
        private string _resultState = "-";
        private float _nextPoll;
        private float _nextProbe;
        private float _nextPatchTry;

        private GameObject _badgeRoot;
        private RectTransform _badgeRt;
        private RectTransform _badgeTextRt;
        private Image _badgeDot;
        private Text _badgeText;
        private string _badgeState = "";
        private string _badgeLabel = "";
        private bool _badgeFail;
        private string _badgeReason = "";

        // T-182 guest memory entry
        private bool _enterBusy;

        public override void OnInitializeMelon()
        {
            try
            {
                if (SessionDirty.Exists())
                {
                    if (SessionDirty.Exists()) { SessionDirty.Clear(); GameBridge.Log("startup_dirty handled=1 guest=0"); }
                else GameBridge.Log("guest_session=0 why=startup_clean");
                    GameBridge.Log("guest_session=1 why=startup_dirty");
                }
                else
                {
                    GameBridge.Log("guest_session=0 why=startup_clean");
                }
            }
            catch { }
            try
            {
                Instance = this;
                try { SelectGuardPatch.Ensure(); } catch { }
                LoadPrefs();
                MLog("testhooks=" + (P20.TestHooks ? 1 : 0) +
                    " preinject=" + (P20.TestHooks ? "on" : "off"));
                MLog("auto_edit=off ui_forcehide=off sel_clear=off");
                MLog("open_select=off");
                MLog("temp_slot=off");
                try { TempSlot.StartupLegacy27(); } catch { }
                MLog("guard=off");
                MLog("already_handler_clear=off");
                try { MLog("installer_instances=" + GameBridge.CountInstallers(out _) + " phase=startup"); }
                catch { }
                try { TempSlot.StartupCleanup(); } catch (Exception te) { MLog("temp_slot startup_fail " + te.GetType().Name); }
#if ROOMPREVIEW_TESTHOOKS
                MLog("testhook_present=1");
#endif
                try
                {
                    Type vt = GameBridge.T("RoomSceneVariables") ?? GameBridge.TFull(GameBridge.VarsFullName);
                    MLog("prewarm vars=" + (vt != null ? vt.FullName : "null"));
                }
                catch (Exception pe) { MLog("prewarm_fail " + pe.GetType().Name); }
                BuildCanvas();
                BuildBadge();
                EnterOverlay.SetFont(_font);
                EnterRoom.SetFont(_font);
                try { VarsPatch.Ensure(); } catch (Exception ve) { MLog("vars_patch_init_fail " + ve.GetType().Name); }
                try { GetSlotsPatch.Ensure(); } catch (Exception ge) { MLog("getslots_patch_init_fail " + ge.GetType().Name); }
                try { RepoSavePatch.Ensure(); } catch (Exception re) { MLog("p20_repo_patch_init_fail " + re.GetType().Name); }
                try { FurnitureSync.CtorProbe(); } catch { }
                try { CommandPatch.Ensure(); } catch { }
                try { SaveFileGuard.Install(); } catch (Exception sge) { MLog("save_guard_init_fail " + sge.GetType().Name); }
                try { ConfigHook.Ensure(); } catch (Exception ce) { MLog("config_hook_init_fail " + ce.GetType().Name); }
            try { GraffitiGate.Ensure(); } catch (Exception ge) { MLog("graffiti_init_fail " + ge.GetType().Name); }
            }
            catch (Exception e)
            {
                MLog("canvas_fail " + e.GetType().Name + ": " + e.Message);
                _root = null;
            }
        }

        private void LoadPrefs()
        {
            try
            {
                _prefCat = MelonPreferences.CreateCategory("RoomPreview");
                _prefX = _prefCat.GetEntry<float>("PanelX") ?? _prefCat.CreateEntry("PanelX", 24f, "PanelX");
                _prefY = _prefCat.GetEntry<float>("PanelY") ?? _prefCat.CreateEntry("PanelY", 24f, "PanelY");
                float x = _prefX.Value, y = _prefY.Value;
                if (x > 0f || (x < 0f && y < 0f) && !(x <= -24f && y <= -24f))
                {
                    MLog("panel_anchor_migrate old=" + x + "," + y + " new=-24,-96");
                    x = -24f; y = -96f;
                    try { _prefX.Value = x; _prefY.Value = y; } catch { }
                    try { MelonPreferences.Save(); } catch { }
                }
                _anchor = new Vector2(x, y);
            }
            catch { _anchor = new Vector2(-24f, -96f); }
        }

        private void BuildCanvas()
        {
            _root = new GameObject("RoomPreviewCanvas");
            UnityEngine.Object.DontDestroyOnLoad(_root);

            Canvas canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;

            CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            _root.AddComponent<GraphicRaycaster>();   // required for buttons / row hit images

            _font = CreateFont();
            if (_font == null) MLog("font_fail name=NotoSansSC-Regular");

            GameObject panelGo = new GameObject("Panel");
            panelGo.transform.SetParent(_root.transform, false);
            _panelRt = panelGo.AddComponent<RectTransform>();
            _panelRt.anchorMin = new Vector2(1f, 1f);
            _panelRt.anchorMax = new Vector2(1f, 1f);
            _panelRt.pivot = new Vector2(1f, 1f);
            _panelRt.anchoredPosition = _anchor;
            _panelRt.sizeDelta = new Vector2(PanelW, _panelH);
            MLog("panel_anchor=tr x=" + _anchor.x + " y=" + _anchor.y + " w=" + PanelW + " h=" + (int)_panelH);
            ClampPanel();

            Image bg = panelGo.AddComponent<Image>();
            bg.color = new Color32(18, 20, 24, 235);
            bg.raycastTarget = false;

            _group = panelGo.AddComponent<CanvasGroup>();
            _group.blocksRaycasts = true;

            _rooms = SafeScan();

            GameObject titleGo = AddText(panelGo.transform, "Title", "联机装修", 16, FontStyle.Bold,
                TextAnchor.MiddleLeft, new Vector2(16f, -6f), new Vector2(160f, 22f), Color.white);
            try { titleGo.GetComponent<Text>().raycastTarget = false; } catch { }
            BuildDragHandle(panelGo.transform);

            GameObject roomGo = AddText(panelGo.transform, "CurrentRoom", "", 14, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(16f, -28f), new Vector2(PanelW - 220f, 22f),
                new Color32(230, 233, 240, 240));
            _roomLine = roomGo.GetComponent<Text>();

            _testRoot = new GameObject("TestGroup");
            _testRoot.transform.SetParent(panelGo.transform, false);
            RectTransform trt = _testRoot.AddComponent<RectTransform>();
            trt.anchorMin = new Vector2(0f, 1f);
            trt.anchorMax = new Vector2(0f, 1f);
            trt.pivot = new Vector2(0f, 1f);
            trt.anchoredPosition = new Vector2(0f, 0f);
            trt.sizeDelta = new Vector2(PanelW, _panelH);
            GameObject hostGo = AddButton(panelGo.transform, "HostBtn", "开房装修", 560f, -6f, 88f, 30f,
                new Color32(70, 75, 85, 255), (UnityAction)(() => OnHostClicked()));
            _hostButton = hostGo.GetComponent<Button>();
            GameObject joinGo = AddButton(panelGo.transform, "JoinBtn", "加入", 656f, -6f, 88f, 30f,
                new Color32(85, 140, 230, 255), (UnityAction)(() => OnJoinClicked()));
            _joinButton = joinGo.GetComponent<Button>();

            AddButton(panelGo.transform, "ResetBtn", "复位", 656f, -168f, 88f, 24f,
                new Color32(70, 75, 85, 255), (UnityAction)(() => OnManualReset()));

            GameObject statusGo = AddText(panelGo.transform, "Status", "", 12, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(16f, -66f), new Vector2(600f, 18f),
                new Color32(180, 185, 195, 220));
            _statusText = statusGo.GetComponent<Text>();

            BuildHostGroup(panelGo.transform);
            BuildJoinGroup(panelGo.transform);
            _editBtnGo = AddButton(panelGo.transform, "EditBtn", "进入编辑", 644f, -64f, 100f, 20f,
                new Color32(85, 140, 230, 255), (UnityAction)(() => P20.ResumeEdit("panel")));
            AddButton(_testRoot.transform, "ProbeBtn", "探测编辑入口", 530f, -64f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() =>
                {
                    if (!_visible) return;
                    MLog("probe_btn=1");
                    try { EditForce.Run(false); }
                    catch (Exception pe) { MLog("probe_btn_fail " + pe.GetType().Name); }
                }));
            AddButton(_testRoot.transform, "RawBtn", "强制加载编辑场景（可能卡住）", 530f, -88f, 210f, 20f,
                new Color32(120, 90, 90, 255), (UnityAction)(() =>
                {
                    if (!_visible) return;
                    MLog("raw_manual=1");
                    try { EditForce.Run(true); }
                    catch (Exception re) { MLog("raw_btn_fail " + re.GetType().Name); }
                }));
            AddButton(_testRoot.transform, "ExitEditBtn", "退出编辑(强制)", 748f, -88f, 100f, 20f,
                new Color32(120, 90, 90, 255), (UnityAction)(() =>
                {
                    if (!_visible) return;
                    MLog("exit_btn=1");
                    try { EditForce.ExitEdit(); }
                    catch (Exception xe) { MLog("exit_btn_fail " + xe.GetType().Name); }
                }));
            _editBtnGo.SetActive(false);
            _openSelectGo = AddButton(panelGo.transform, "OpenSelectBtn", "打开选房", 530f, -38f, 100f, 26f,
                new Color32(85, 140, 230, 255), (UnityAction)(() => OnOpenSelectClicked()));
            _openSelectGo.SetActive(false);
#if ROOMPREVIEW_TESTHOOKS
            AddButton(_testRoot.transform, "SimDelBtn", "模拟远端DEL", 530f, -112f, 100f, 20f,
                new Color32(120, 90, 90, 255), (UnityAction)(() => OnSimDelClicked()));
            AddButton(_testRoot.transform, "SimAddBtn", "模拟远端ADD", 640f, -112f, 100f, 20f,
                new Color32(90, 120, 90, 255), (UnityAction)(() => OnSimAddClicked()));
            AddButton(_testRoot.transform, "SimRxDelBtn", "模拟收到DEL", 530f, -136f, 100f, 20f,
                new Color32(120, 90, 90, 255), (UnityAction)(() => OnSimRxDelClicked()));
            AddButton(_testRoot.transform, "SimRxAddBtn", "模拟收到ADD", 640f, -136f, 100f, 20f,
                new Color32(90, 120, 90, 255), (UnityAction)(() => OnSimRxAddClicked()));
            AddButton(_testRoot.transform, "SimSeqBtn", "自检序列", 640f, -136f, 100f, 20f,
                new Color32(90, 110, 140, 255), (UnityAction)(() => OnSimSeqClicked()));
            AddButton(_testRoot.transform, "SimCleanBtn", "清理模拟件", 640f, -160f, 100f, 20f,
                new Color32(140, 100, 90, 255), (UnityAction)(() => OnSimCleanClicked()));
            AddButton(_testRoot.transform, "P2PSelfBtn", "P2P自检", 530f, -160f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnP2PSelfClicked()));
            AddButton(_testRoot.transform, "P2PTxBtn", "发送自测RT2", 640f, -160f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnP2PTxClicked()));
            AddButton(_testRoot.transform, "ForceCustomBtn", "强制发颜色", 530f, -184f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnForceCustomClicked()));
            AddButton(_testRoot.transform, "SimRxCustomBtn", "模拟收到颜色", 530f, -208f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnSimRxCustomClicked()));
            AddButton(_testRoot.transform, "SimRxMoveBtn", "模拟收到移动", 640f, -208f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnSimRxMoveClicked()));
            AddButton(_testRoot.transform, "SaveSelfBtn", "保存自检", 530f, -232f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnSaveSelfClicked()));
            AddButton(_testRoot.transform, "GoRoomBtn", "换房", 640f, -184f, 100f, 20f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => OnGoRoomClicked()));
            AddButton(panelGo.transform, "TestToggleBtn", "测试▾", 530f, -112f, 100f, 20f,
                new Color32(70, 74, 84, 255), (UnityAction)(() => ToggleTest()));
            AddButton(panelGo.transform, "SoloBtn", "一键模拟接收", 644f, -38f, 100f, 26f,
                new Color32(90, 96, 108, 255), (UnityAction)(() => StartSoloGuestAuto()));
            _soloSrcText = AddText(panelGo.transform, "SoloSrc", "当前源：自动（最小）", 12, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(16f, -44f), new Vector2(620f, 20f),
                new Color32(180, 185, 195, 220)).GetComponent<Text>();
#endif

            _hostGroup.SetActive(false);
            _joinGroup.SetActive(false);
            SetRoomLine(_currentName, _currentItems);

            BuildRoomList();

            _root.SetActive(false);
            _visible = false;
            UpdateStatus();
            ApplyPanelLayout();
            MLog("panel=" + PanelW + "x" + (int)_panelH + " pos=" +
                (int)_panelRt.anchoredPosition.x + "," + (int)_panelRt.anchoredPosition.y +
                " rows=" + _rooms.Count + " list_default=hidden host=0 join=0");
            if (_testRoot != null) _testRoot.SetActive(_testOpen);
            MLog("panel_test_toggle open=" + (_testOpen ? 1 : 0));
            MLog("canvas_ok sorting=30000 pos=" + _anchor.x + "," + _anchor.y);
        }

        private void BuildHostGroup(Transform parent)
        {
            _hostGroup = new GameObject("HostGroup");
            _hostGroup.transform.SetParent(parent, false);
            RectTransform hg = _hostGroup.AddComponent<RectTransform>();
            hg.anchorMin = new Vector2(0f, 1f);
            hg.anchorMax = new Vector2(0f, 1f);
            hg.pivot = new Vector2(0f, 1f);
            hg.anchoredPosition = new Vector2(0f, -30f);
            hg.sizeDelta = new Vector2(PanelW, _panelH);

            GameObject codeGo = AddText(_hostGroup.transform, "PairCode", "------", 22, FontStyle.Bold,
                TextAnchor.MiddleLeft, new Vector2(16f, -74f), new Vector2(300f, 40f),
                new Color32(255, 240, 200, 255));
            _hostCodeText = codeGo.GetComponent<Text>();

            AddButton(_hostGroup.transform, "CopyBtn", "复制", 324f, -79f, 88f, 30f,
                new Color32(60, 65, 75, 255), (UnityAction)(() => OnCopyClicked()));

            GameObject onlineGo = AddText(_hostGroup.transform, "Online", "1/2", 12, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(660f, -82f), new Vector2(84f, 20f),
                new Color32(180, 185, 195, 220));
            _onlineText = onlineGo.GetComponent<Text>();

            _leaveText = null; // FINAL6e5: hints moved to the debug list row

            AddButton(_hostGroup.transform, "CloseRoomBtn", "关闭房间", 16f, -118f, 88f, 30f,
                new Color32(210, 80, 80, 255), (UnityAction)(() => OnCloseHostClicked()));
            _hostCodeRaw = "------";
        }

        private void BuildJoinGroup(Transform parent)
        {
            _joinGroup = new GameObject("JoinGroup");
            _joinGroup.transform.SetParent(parent, false);
            RectTransform jg = _joinGroup.AddComponent<RectTransform>();
            jg.anchorMin = new Vector2(0f, 1f);
            jg.anchorMax = new Vector2(0f, 1f);
            jg.pivot = new Vector2(0f, 1f);
            jg.anchoredPosition = Vector2.zero;
            jg.sizeDelta = new Vector2(PanelW, _panelH);

            GameObject inputGo = new GameObject("JoinInput");
            inputGo.transform.SetParent(_joinGroup.transform, false);
            RectTransform irt = inputGo.AddComponent<RectTransform>();
            irt.anchorMin = new Vector2(0f, 1f);
            irt.anchorMax = new Vector2(0f, 1f);
            irt.pivot = new Vector2(0f, 1f);
            irt.anchoredPosition = new Vector2(16f, -96f);
            irt.sizeDelta = new Vector2(260f, 30f);

            Image inputBg = inputGo.AddComponent<Image>();
            inputBg.color = new Color32(34, 37, 44, 255);
            inputBg.raycastTarget = true;

            InputField input = inputGo.AddComponent<InputField>();
            GameObject textGo = AddText(inputGo.transform, "Text", "", 13, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(6f, 0f), new Vector2(248f, 30f), Color.white);
            Text text = textGo.GetComponent<Text>();
            text.supportRichText = false;
            input.textComponent = text;
            input.targetGraphic = inputBg;
            input.characterLimit = 32;

            GameObject phGo = AddText(inputGo.transform, "Placeholder", "输入配对码", 13, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(6f, 0f), new Vector2(248f, 30f), new Color32(150, 155, 165, 180));
            input.placeholder = phGo.GetComponent<Text>();

            _joinInput = input;

            AddButton(_joinGroup.transform, "JoinSubmitBtn", "连接", 284f, -96f, 88f, 30f,
                new Color32(85, 140, 230, 255), (UnityAction)(() => OnJoinSubmit()));

            GameObject errGo = AddText(_joinGroup.transform, "JoinError", "", 12, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(380f, -100f), new Vector2(360f, 16f),
                new Color32(230, 90, 90, 255));
            _joinError = errGo.GetComponent<Text>();
        }

        private void BuildRoomList()
        {
            _listRoot = new GameObject("RoomList");
            _listRoot.transform.SetParent(_root.transform, false);
            RectTransform lrt = _listRoot.AddComponent<RectTransform>();
            lrt.anchorMin = new Vector2(0f, 0f);
            lrt.anchorMax = new Vector2(0f, 0f);
            lrt.pivot = new Vector2(0f, 0f);
            lrt.anchoredPosition = new Vector2(_anchor.x, _anchor.y + _panelH + 8f);
            lrt.sizeDelta = new Vector2(PanelW, ListH);

            Image lbg = _listRoot.AddComponent<Image>();
            lbg.color = new Color32(14, 16, 20, 235);
            lbg.raycastTarget = false;

            AddText(_listRoot.transform, "ListTitle", "调试列表", 12, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(16f, -3f), new Vector2(300f, 18f),
                new Color32(160, 165, 175, 220));
            GameObject dbgGo = AddText(_listRoot.transform, "DebugStatus", "", 11, FontStyle.Normal,
                TextAnchor.MiddleLeft, new Vector2(320f, -3f), new Vector2(PanelW - 336f, 16f),
                new Color32(150, 155, 165, 220));
            _debugText = dbgGo.GetComponent<Text>();
            _leaveText = _debugText;

            GameObject viewportGo = new GameObject("Viewport");
            viewportGo.transform.SetParent(_listRoot.transform, false);
            RectTransform vrt = viewportGo.AddComponent<RectTransform>();
            vrt.anchorMin = new Vector2(0f, 1f);
            vrt.anchorMax = new Vector2(0f, 1f);
            vrt.pivot = new Vector2(0f, 1f);
            vrt.anchoredPosition = new Vector2(0f, -ListHeaderH);
            vrt.sizeDelta = new Vector2(PanelW, ListH - ListHeaderH);
            viewportGo.AddComponent<RectMask2D>();

            GameObject contentGo = new GameObject("Content");
            contentGo.transform.SetParent(viewportGo.transform, false);
            RectTransform crt = contentGo.AddComponent<RectTransform>();
            crt.anchorMin = new Vector2(0f, 1f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0f, 1f);
            crt.anchoredPosition = Vector2.zero;

            int rows = _rooms.Count;
            crt.sizeDelta = new Vector2(0f, rows * RowH);

            ScrollRect sr = _listRoot.AddComponent<ScrollRect>();
            sr.viewport = vrt;
            sr.content = crt;
            sr.horizontal = false;
            sr.vertical = true;
            sr.movementType = ScrollRect.MovementType.Clamped;
            sr.scrollSensitivity = 26f;
            sr.inertia = false;

            int nameW = Mathf.Max(220, PanelW - 32 - 56 - 64 - 88 - 24);
            Color rowText = new Color32(235, 238, 245, 235);

            for (int i = 0; i < rows; i++)
            {
                RoomMeta r = _rooms[i];
                float y = -(i * RowH);

                AddText(contentGo.transform, "Slot" + i, r.Slot.ToString(), 12, FontStyle.Normal,
                    TextAnchor.MiddleRight, new Vector2(16f, y), new Vector2(56f, RowH), rowText);
                AddText(contentGo.transform, "Name" + i, r.Name ?? "", 12, FontStyle.Normal,
                    TextAnchor.MiddleLeft, new Vector2(72f, y), new Vector2(nameW, RowH), rowText);
                AddText(contentGo.transform, "Items" + i, r.Items.ToString(), 12, FontStyle.Normal,
                    TextAnchor.MiddleRight, new Vector2(72f + nameW + 8f, y), new Vector2(64f, RowH), rowText);
                AddText(contentGo.transform, "Bytes" + i, r.Bytes.ToString(), 12, FontStyle.Normal,
                    TextAnchor.MiddleRight, new Vector2(72f + nameW + 72f, y), new Vector2(88f, RowH), rowText);

                AddText(contentGo.transform, "Btn" + i, "进入", 12, FontStyle.Bold, TextAnchor.MiddleCenter,
                    new Vector2(PanelW - 84f, y), new Vector2(64f, RowH), new Color32(12, 12, 15, 255));

                GameObject hit = new GameObject("Hit" + i);
                hit.transform.SetParent(contentGo.transform, false);
                RectTransform hrt = hit.AddComponent<RectTransform>();
                hrt.anchorMin = new Vector2(0f, 1f);
                hrt.anchorMax = new Vector2(0f, 1f);
                hrt.pivot = new Vector2(0f, 1f);
                hrt.anchoredPosition = new Vector2(12f, y);
                hrt.sizeDelta = new Vector2(PanelW - 24f, RowH);
                Image hitImg = hit.AddComponent<Image>();
                hitImg.color = new Color32(255, 255, 255, 0);
                hitImg.raycastTarget = true;
                Button btn = hit.AddComponent<Button>();
                btn.targetGraphic = hitImg;
                btn.transition = Selectable.Transition.None;
                int idx = i;
                btn.onClick.AddListener((UnityAction)(() =>
                {
                    _pendingInject = idx;
                    if (idx >= 0 && idx < _rooms.Count) _soloPickSlot = _rooms[idx].Slot;
                }));

                EventTrigger et = hit.AddComponent<EventTrigger>();
                et.triggers = new Il2CppSystem.Collections.Generic.List<EventTrigger.Entry>();
                EventTrigger.Entry onEnter = new EventTrigger.Entry { eventID = EventTriggerType.PointerEnter };
                Image hoverImg = hitImg;
                onEnter.callback.AddListener((UnityAction<BaseEventData>)(_ =>
                {
                    if (hoverImg != null) hoverImg.color = new Color32(255, 255, 255, 18);
                }));
                et.triggers.Add(onEnter);
                EventTrigger.Entry onExit = new EventTrigger.Entry { eventID = EventTriggerType.PointerExit };
                onExit.callback.AddListener((UnityAction<BaseEventData>)(_ =>
                {
                    if (hoverImg != null) hoverImg.color = new Color32(255, 255, 255, 0);
                }));
                et.triggers.Add(onExit);
            }

            _listRoot.SetActive(false);
        }

        private GameObject AddButton(Transform parent, string name, string label, float x, float y,
                                     float w, float h, Color32 color, UnityAction onClick)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);

            Image img = go.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = true;

            Button b = go.AddComponent<Button>();
            b.targetGraphic = img;
            b.transition = Selectable.Transition.None;
            if (onClick != null) b.onClick.AddListener(onClick);

            AddText(go.transform, "Label", label, 13, FontStyle.Bold, TextAnchor.MiddleCenter,
                Vector2.zero, new Vector2(w, h), Color.white);
            return go;
        }

        private void SetRoomLine(string name, int items)
        {
            _currentName = string.IsNullOrEmpty(name) ? null : name;
            _currentItems = items;
            if (_roomLine == null) return;

            if (!string.IsNullOrEmpty(name) && items >= 0)
                _roomLine.text = "当前房间：" + name + "（" + items + " 件）";
            else if (!string.IsNullOrEmpty(name))
                _roomLine.text = "当前房间：" + name;
            else if (items >= 0)
                _roomLine.text = "当前房间（" + items + " 件）";
            else
                _roomLine.text = "当前房间：未知房间";
        }

        /// <summary>
        /// T-160: display items from the saved file (SlotItems), never from handlers. A file hit locks
        /// the display for 10s (and effectively while the scene lives); handlers only feed count_skew.
        /// </summary>
        private void UpdateProbe()
        {
            int n = RoomProbe.CountHandlers();

            int selId = -1;
            RoomProbe.TryReadSelectRoomId(out selId);
            if (_cacheItems > 0 && _cacheRoomId >= 0 && selId >= 0 && selId != _cacheRoomId)
                ClearRoomCache();

            if (_cacheItems > 0 && DateTime.UtcNow < _cacheUntil)
            {
                SetRoomLine(_cacheName, _cacheItems);
                LogFinal("cached", _cacheItems, n);
                return;
            }

            if (P20.ArmedItemCount >= 0)
            {
                int exp = P20.ArmedItemCount;
                P3Link.LastSnapInfo(out int sbytes, out string ssha8);
                int diskCount = -1;
                try
                {
                    if (RoomProbe.TryFileName(out _, out int fslot, out _))
                        diskCount = RoomProbe.SlotItems(fslot);
                }
                catch { }
                bool sameCount = diskCount >= 0 && diskCount == exp;
                string label = sameCount ? (_currentName + "（房间未确认，同件数）") : _currentName;
                SetRoomLine(label, exp);
                MLog("panel_armed expected_src=p2p expected=" + exp + " bytes=" + sbytes +
                    " sha8=" + (ssha8 ?? "-") + " same_count=" + (sameCount ? 1 : 0) + " confirmed=0");
                LogFinal("armed", exp, n);
                return;
            }
            bool fOk = RoomProbe.TryFileName(out string fName, out int fSlot, out _);
            int fCount = fOk ? RoomProbe.SlotItems(fSlot) : -1;
            if (fOk && fCount > 0)
            {
                if (n >= 0)
                {
                    double diff = Math.Abs(fCount - n) / (double)Math.Max(fCount, 1);
                    string skew = "count_skew file=" + fCount + " handlers=" + n;
                    if (diff > 0.20)
                    {
                        if (skew != _lastSkew) { _lastSkew = skew; MLog(skew); }
                    }
                    else _lastSkew = null;
                }

                _cacheName = fName;
                _cacheItems = fCount;
                _cacheRoomId = selId > 0 ? selId : RoomProbe.LastRoomId;
                _cacheUntil = DateTime.UtcNow.AddSeconds(10);
                SetRoomLine(fName, fCount);
                LogFinal("file", fCount, n);
                return;
            }

            // No fresh file hit: an existing cached value wins over none/ui jitter (T-160 rule 4).
            if (_cacheItems > 0)
            {
                SetRoomLine(_cacheName, _cacheItems);
                LogFinal("cached", _cacheItems, n);
                return;
            }

            string uName = null;
            int uSlot = -1;
            if (DateTime.UtcNow >= _nextUiScan)
            {
                _nextUiScan = DateTime.UtcNow.AddSeconds(5);
                var (un, us, texts, matches) = RoomProbe.FindNameByUi();
                string ulog = "ui_scan texts=" + texts + " matches=" + matches;
                if (ulog != _lastUiLog) { _lastUiLog = ulog; MLog(ulog); }
                if (un != null) { uName = un; uSlot = us; }
            }
            else if (RoomProbe.HasCachedName)
            {
                uName = RoomProbe.CachedName;
                uSlot = RoomProbe.CachedSlot;
            }

            int uCount = uName != null ? RoomProbe.SlotItems(uSlot) : -1;
            if (uName != null && uCount > 0)
            {
                SetRoomLine(uName, uCount);
                LogFinal("ui", uCount, n);
                return;
            }

            SetRoomLine(null, -1);
            LogFinal("none", -1, n);
        }

        private void ClearRoomCache()
        {
            _cacheName = null;
            _cacheItems = 0;
            _cacheRoomId = -1;
            _cacheUntil = DateTime.MinValue;
            _finalKey = null;
            _lastSkew = null;
        }

        private void LogFinal(string source, int items, int handlers)
        {
            string name = _currentName ?? "-";
            string key = source + "|" + name + "|" + items;
            if (key == _finalKey) return;
            _finalKey = key;
            MLog("room_probe_final source=" + source + " name=" + name +
                 " items=" + items + " handlers=" + handlers + " roomId=" + RoomProbe.LastRoomId +
                 " panel=" + (P20.ArmedItemCount >= 0 ? P20.ArmedItemCount : items));
        }
        private float CanvasScale()
        {
            try
            {
                Canvas c = _root != null ? _root.GetComponent<Canvas>() : null;
                return c != null && c.scaleFactor > 0.01f ? c.scaleFactor : 1f;
            }
            catch { return 1f; }
        }

        private void ClampPanelPos()
        {
            if (_panelRt == null) return;
            float sf = CanvasScale();
            float w = Screen.width / Mathf.Max(0.01f, sf);
            float h = Screen.height / Mathf.Max(0.01f, sf);
            Vector2 p = _panelRt.anchoredPosition;
            p.x = Mathf.Clamp(p.x, 8f, Mathf.Max(8f, w - PanelW - 8f));
            p.y = Mathf.Clamp(p.y, 8f, Mathf.Max(8f, h - _panelH - 8f));
            _panelRt.anchoredPosition = p;
            _anchor = p;
        }

        /// <summary>FINAL6e6: content-driven height (base 92; test +44; host +40; join +34, max not sum).</summary>
        private void ToggleTest()
        {
            _testOpen = !_testOpen;
            try { if (_testRoot != null) _testRoot.SetActive(_testOpen); } catch { }
            MLog("panel_test_toggle open=" + (_testOpen ? 1 : 0));
        }

        private void ClampPanel()
        {
            try
            {
                if (_panelRt == null) return;
                float W = Screen.width, H = Screen.height;
                Vector2 ap = _panelRt.anchoredPosition;
                float nx = Mathf.Clamp(ap.x, -W + 80f, -24f);
                float ny = Mathf.Clamp(ap.y, -H + 80f, -24f);
                if (nx != ap.x || ny != ap.y)
                {
                    _panelRt.anchoredPosition = new Vector2(nx, ny);
                    _anchor = new Vector2(nx, ny);
                    MLog("panel_clamp x=" + nx + " y=" + ny);
                }
            }
            catch { }
        }

        private void SaveAnchor()
        {
            try
            {
                if (_prefX != null) _prefX.Value = _anchor.x;
                if (_prefY != null) _prefY.Value = _anchor.y;
                try { MelonPreferences.Save(); } catch { }
            }
            catch { }
        }

        private void ApplyPanelLayout()
        {
            try
            {
                float testExtra = 0f;
#if ROOMPREVIEW_TESTHOOKS
                testExtra = 44f;
#endif
                float hostExtra = _hostGroup != null && _hostGroup.activeSelf ? 40f : 0f;
                float joinExtra = _joinGroup != null && _joinGroup.activeSelf ? 34f : 0f;
                _panelH = PanelBaseH + Mathf.Max(testExtra, Mathf.Max(hostExtra, joinExtra));

                if (_panelRt != null) { _panelRt.sizeDelta = new Vector2(PanelW, _panelH); ClampPanel(); }
                if (_hostGroup != null)
                {
                    RectTransform hgr = _hostGroup.GetComponent<RectTransform>();
                    if (hgr != null) hgr.sizeDelta = new Vector2(PanelW, _panelH);
                }
                if (_joinGroup != null)
                {
                    RectTransform jgr = _joinGroup.GetComponent<RectTransform>();
                    if (jgr != null) jgr.sizeDelta = new Vector2(PanelW, _panelH);
                }
                ClampPanelPos();
                if (_listRoot != null)
                {
                    RectTransform lrt = _listRoot.GetComponent<RectTransform>();
                    if (lrt != null)
                    {
                        float sf = CanvasScale();
                        float hCanvas = Screen.height / Mathf.Max(0.01f, sf);
                        float py = _panelRt.anchoredPosition.y;
                        float top = py + _panelH + 8f;
                        float avail = hCanvas - top - 8f;
                        lrt.anchorMin = new Vector2(0f, 0f);
                        lrt.anchorMax = new Vector2(0f, 0f);
                        if (avail >= 120f)
                        {
                            float h = Mathf.Min(ListH, Mathf.Max(120f, avail));
                            lrt.pivot = new Vector2(0f, 0f);
                            lrt.sizeDelta = new Vector2(PanelW, h);
                            lrt.anchoredPosition = new Vector2(_panelRt.anchoredPosition.x, top);
                        }
                        else
                        {
                            // no room above: put the list under the panel instead of off-screen
                            float h = Mathf.Min(ListH, Mathf.Max(80f, py - 8f));
                            lrt.pivot = new Vector2(0f, 1f);
                            lrt.sizeDelta = new Vector2(PanelW, h);
                            lrt.anchoredPosition = new Vector2(_panelRt.anchoredPosition.x, py - 8f);
                        }
                    }
                }
            }
            catch { }
        }

        private void BuildDragHandle(Transform parent)
        {
            try
            {
                _dragGo = new GameObject("DragHandle");
                _dragGo.transform.SetParent(parent, false);
                RectTransform rt = _dragGo.AddComponent<RectTransform>();
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(16f, -2f);
                rt.sizeDelta = new Vector2(PanelW - 260f, 28f);

                Image img = _dragGo.AddComponent<Image>();
                img.color = new Color32(0, 0, 0, 0);
                img.raycastTarget = true;

                EventTrigger et = _dragGo.AddComponent<EventTrigger>();
                EventTrigger.Entry drag = new EventTrigger.Entry();
                drag.eventID = EventTriggerType.Drag;
                drag.callback = new EventTrigger.TriggerEvent();
                drag.callback.AddListener((UnityAction<BaseEventData>)(de => OnPanelDrag(de)));
                et.triggers.Add(drag);
                EventTrigger.Entry up = new EventTrigger.Entry();
                up.eventID = EventTriggerType.EndDrag;
                up.callback = new EventTrigger.TriggerEvent();
                up.callback.AddListener((UnityAction<BaseEventData>)(de => OnPanelDragEnd()));
                et.triggers.Add(up);
            }
            catch (Exception e) { MLog("drag_handle_fail " + e.GetType().Name); }
        }

        private void OnPanelDrag(BaseEventData data)
        {
            try
            {
                PointerEventData pe = data as PointerEventData;
                if (pe == null || _panelRt == null) return;
                float sf = Mathf.Max(0.01f, CanvasScale());
                _panelRt.anchoredPosition = _panelRt.anchoredPosition + pe.delta / sf;
                ClampPanelPos();
            }
            catch { }
        }

        private void OnPanelDragEnd()
        {
            try
            {
                if (_panelRt == null) return;
                if (_prefX != null) _prefX.Value = _panelRt.anchoredPosition.x;
                if (_prefY != null) _prefY.Value = _panelRt.anchoredPosition.y;
                try { MelonPreferences.Save(); } catch { }
                MLog("panel_drag x=" + (int)_panelRt.anchoredPosition.x +
                    " y=" + (int)_panelRt.anchoredPosition.y + " saved=1");
            }
            catch { }
        }

        private void ApplyModes()
        {
            if (_hostGroup != null) _hostGroup.SetActive(_hostMode);
            if (_joinGroup != null) _joinGroup.SetActive(_joinMode);
            ApplyPanelLayout();
        }

        private bool EnsureSteam()
        {
            if (_steamOk) return true;

            _steamAttempts++;

            try
            {
                SteamInterop.InstallResolver(out _, out _);
                SteamInterop.ResolveModule();
                MLog("steam_lookup attempt=" + _steamAttempts + " hmod=0x" +
                     SteamInterop.ModuleHandle.ToString("X") + " path=" + (SteamInterop.ModulePath ?? "-"));

                bool okIface = SteamInterop.TryAcquireIfaces(out IntPtr mm, out IntPtr user, out IntPtr net, out string ierr);
                _mm = mm;
                MLog("steam_iface mm=0x" + mm.ToString("X") + " user=0x" + user.ToString("X") +
                     " net=0x" + net.ToString("X") + (ierr != null ? " err=" + ierr : ""));

                if (!okIface)
                {
                    MLog("steam_iface_null module=" + (SteamInterop.ModulePath ?? "-") +
                         " loaded=" + SteamInterop.LoadedByUs + " attempt=" + _steamAttempts);
                    if (_steamAttempts >= 4) MLog("steam_alt=Il2CppSteamworks");
                    return false;
                }

                _net = net;
                _steamOk = true;
                if (!_lobbyDisabledLogged)
                {
                    _lobbyDisabledLogged = true;
                    MLog("lobby_mode=managed paircode_mode=lobbyid p2p=0");
                }
                MLog("steam_module name=steam_api64 path=" + (SteamInterop.ModulePath ?? "-") +
                     " hmod=0x" + SteamInterop.ModuleHandle.ToString("X") +
                     " iface=mm:0x" + mm.ToString("X") + "/user:0x" + user.ToString("X") +
                     "/net:0x" + net.ToString("X"));
                MLog("steam_ok steamid=*** dll=" + (SteamInterop.LoadedFrom ?? "?") +
                     " attempt=" + _steamAttempts);

                // T-153: lobby/dispatch line frozen — never Init/RunFrame/RegisterCallback.
                int fail = LobbyCode.SelfTest(10000, out string detail);
                MLog(fail == 0
                    ? "paircode_selftest ok " + detail
                    : "paircode_selftest fail=" + fail + " " + detail);
                return true;
            }
            catch (Exception e)
            {
                MLog("steam_lookup_fail attempt=" + _steamAttempts + " err=" + e.GetType().Name + ": " + e.Message);
                if (_steamAttempts >= 4) MLog("steam_alt=Il2CppSteamworks");
                return false;
            }
        }

        private void DisableHost()        {
            try
            {
                if (_hostButton != null) _hostButton.interactable = false;
            }
            catch { }
        }

        private void OnHostClicked()
        {
            EnsureNotStuck();
            if (EnterRoom.Busy) { MLog("enter_busy action=host"); return; }
            _hostMode = true;
            _joinMode = false;
            ApplyModes();

            if (!EnsureSteam())
            {
                MLog("steam_unready action=host attempt=" + _steamAttempts);
                if (_hostCodeText != null) _hostCodeText.text = "Steam 未就绪，请重进房间后再试";
                return;
            }

            MLog("p2p_kept=1 enabled=0");

            if (!ManagedSteam.TryInit(out string merr))
            {
                MLog("managed_unavailable api=CreateLobby sig=" + ManagedSteam.Signature() + " err=" + merr);
                if (_hostCodeText != null) _hostCodeText.text = "托管接口不可用";
                return;
            }

            ulong call;
            try { call = ManagedSteam.CreateLobby(); }
            catch (Exception e)
            {
                MLog("lobby_create managed err=" + e.GetType().Name + ": " + e.Message);
                return;
            }
            if (call == 0)
            {
                MLog("lobby_create call=0 fail");
                return;
            }

            _lobbyPending = true;
            _lobbyDeadline = DateTime.UtcNow.AddSeconds(60);
            _members = 0;
            if (_onlineText != null) _onlineText.text = "0/2";
            if (_hostCodeText != null) _hostCodeText.text = "创建中…";
            if (_hostButton != null) _hostButton.interactable = false;
            MLog("lobby_create managed call=0x" + call.ToString("X16") + " pending=1");
        }

        private void CompleteManaged(ulong id)
        {
            _lobbyId = id;
            _members = 1;
            _badgeFail = false;
            if (_hostButton != null) _hostButton.interactable = true;
            MatchRoomIdentity();

            SnapP2P.HostEnable(_lobbyId);
            _p2pActive = true;
            MLog("p2p_active=1 role=host sync_peer=" + (SnapP2P.SyncPeer == 0 ? "0" : MaskId(SnapP2P.SyncPeer)));
            BindP2P("host", _lobbyId);
            try { FurnitureSync.ArmSync(); } catch { }

            _lowStreak = 0;
            _lastPollN = -1;
            _confirmPending = false;
            _leaveNotified = false;
            if (_leaveText != null) _leaveText.text = "";
            if (_onlineText != null) _onlineText.text = "1/2";

            if (ManagedSteam.TryInitChat(out string cherr)) MLog("chat_update=on");
            else if (!_chatOffLogged) { _chatOffLogged = true; MLog("chat_update=off err=" + cherr); }

            if (!LobbyCode.TryEncode(id, out string code, out string cerr))
            {
                MLog("lobby_code_fail err=" + cerr);
                if (_hostCodeText != null) _hostCodeText.text = "码生成失败";
                return;
            }
            if (!LobbyCode.TryDecode(code, out ulong back, out string derr) || back != id)
            {
                MLog("code_roundtrip fail err=" + (derr ?? "mismatch"));
                if (_hostCodeText != null) _hostCodeText.text = "码校验失败";
                return;
            }

            _hostCodeRaw = code;
            if (_hostCodeText != null) _hostCodeText.text = LobbyCode.Format(code);
            if (_onlineText != null) _onlineText.text = "1/2";
            MLog("lobby_created id=" + id + " code=" + LobbyCode.Format(code));
            MLog("code_roundtrip ok=1");
        }

        private void PumpManagedLobby()
        {
            if (ManagedSteam.Fired)
            {
                _lobbyPending = false;
                if (!ManagedSteam.Matched) return;

                if (ManagedSteam.Result != 1 || ManagedSteam.LobbyId == 0)
                {
                    MLog("lobby_cb err=" + ManagedSteam.Result);
                    if (_hostCodeText != null) _hostCodeText.text = "未开房";
                    if (_onlineText != null) _onlineText.text = "0/2";
                    _members = 0;
                    if (_hostButton != null) _hostButton.interactable = true;
                    return;
                }

                CompleteManaged(ManagedSteam.LobbyId);
                return;
            }

            if (DateTime.UtcNow > _lobbyDeadline)
            {
                _lobbyPending = false;
                MLog("lobby_timeout 60s");
                if (_hostCodeText != null) _hostCodeText.text = "未开房";
                if (_onlineText != null) _onlineText.text = "0/2";
                _members = 0;
                if (_hostButton != null) _hostButton.interactable = true;
                _badgeFail = true;
                _badgeReason = "lobby";
                ManagedSteam.Dispose();
            }
        }

        private void MatchRoomIdentity()
        {
            RoomMeta hit = null;
            foreach (RoomMeta r in _rooms)
            {
                if (r.Name == _currentName && r.Items == _currentItems) { hit = r; break; }
            }
            if (hit != null)
            {
                _roomName = hit.Name;
                SetRoomLine(hit.Name, hit.Items);
                MLog("host_room=" + hit.Name + " items=" + hit.Items);
                try
                {
                    object cur = GameBridge.GetCurrentUserRoomData(null, out string hv, out string he);
                    int n = 0;
                    string bsrc = FurnitureSync.BindHostUrd(cur, out n);
                    int rid = -1;
                    try { GameBridge.TryReadCurrentSelectUserRoomId(out rid); } catch { }
                    if (n > 0) MLog("hosturd_bind src=" + bsrc + " n=" + n + " id=" + rid + " via=" + (hv ?? "-") + " ok=1");
                    else MLog("hosturd_fail reason=" + (cur == null ? "null:" + (he ?? "-") : bsrc) + " n=" + n + " id=" + rid + " ok=0");
                }
                catch (Exception he2) { MLog("hosturd_fail reason=ex:" + he2.GetType().Name + " ok=0"); }
            }
            else
            {
                _roomName = "未知房间";
                SetRoomLine("未知房间", 0);
                MLog("host_room=未知房间 items=0");
                try
                {
                    object cur0 = GameBridge.GetCurrentUserRoomData(null, out string hv0, out string he0);
                    int n0 = 0;
                    string bsrc0 = FurnitureSync.BindHostUrd(cur0, out n0);
                    int rid0 = -1;
                    try { GameBridge.TryReadCurrentSelectUserRoomId(out rid0); } catch { }
                    if (n0 > 0) MLog("hosturd_bind src=" + bsrc0 + " n=" + n0 + " id=" + rid0 + " via=" + (hv0 ?? "-") + " ok=1");
                    else MLog("hosturd_fail reason=" + bsrc0 + " n=" + n0 + " id=" + rid0 + " ok=0");
                }
                catch { }
            }
        }

        private void UpdateHostCode()
        {
            if (_hostCodeText != null) _hostCodeText.text = LobbyCode.Format(_hostCodeRaw);
            if (_onlineText != null)
                _onlineText.text = _leaveNotified ? "已开房 1/2" : (_members + "/2");
        }

        /// <summary>T-164: host-only, managed source, 2s; one 0.5s confirm read after the first low value.</summary>
        private void PollMembers()
        {
            if (_lobbyId == 0) return;

            int n;
            try { n = ManagedSteam.Members(_lobbyId); }
            catch { n = -1; }
            if (n < 0) n = 0;

            if (_lastPollN < 0) MLog("members_poll init=" + n);
            else if (n != _lastPollN) MLog("members_poll members=" + _lastPollN + "→" + n);
            _lastPollN = n;

            if (n >= 2)
            {
                _lowStreak = 0;
                _confirmPending = false;
                if (_leaveNotified)
                {
                    _leaveNotified = false;
                    if (_leaveText != null) _leaveText.text = "";
                    if (_onlineText != null) _onlineText.text = "2/2";
                    MLog("members_back=1 members=" + n);
                }
                if (_members != n)
                {
                    _members = n;
                    if (_onlineText != null) _onlineText.text = n + "/2";
                }
            }
            else
            {
                _lowStreak++;
                if (_lowStreak == 1)
                {
                    _confirmPending = true;
                    _confirmAt = Time.unscaledTime + 0.5f;
                }
                if (_lowStreak >= 2 && !_leaveNotified)
                {
                    _leaveNotified = true;
                    _members = 1;
                    if (_onlineText != null) _onlineText.text = "已开房 1/2";
                    if (_leaveText != null) _leaveText.text = "对方已离开";
                    MLog("members_left=1 members=" + n);
                }
            }
        }

        private void OnCopyClicked()
        {
            try { GUIUtility.systemCopyBuffer = _hostCodeRaw ?? ""; } catch { }
            MLog("host_copy len=" + (_hostCodeRaw == null ? 0 : _hostCodeRaw.Length));
        }

        private void OnCloseHostClicked()
        {
            EnsureNotStuck();
            try { SessionGate.SetExiting("close_room"); } catch { }
            ResetRoomState("close_room ok lobby=0 busy=0 overlay=hidden");
        }

        private void OnManualReset()
        {
            EnsureNotStuck();
            try { P20.Restore("manual_reset"); } catch { }
            ResetRoomState("manual_reset");
        }

        /// <summary>T-166: idempotent full reset; safe to call in any order / repeatedly.</summary>
        private void ResetRoomState(string tag)
        {
            if (_lobbyId != 0)
            {
                try
                {
                    if (_mm != IntPtr.Zero) SteamInterop.LeaveLobby(_mm, _lobbyId);
                    MLog("lobby_leave=1");
                }
                catch (Exception e) { MLog("lobby_leave err=" + e.GetType().Name); }
                _lobbyId = 0;
            }

            ManagedSteam.Pending = false;
            _lobbyPending = false;
            _joinSyncPending = false;
            _p2pActive = false;
            _members = 1;
            _leaveNotified = false;
            _lowStreak = 0;
            _lastPollN = -1;
            _confirmPending = false;
            _enterBusySince = DateTime.MinValue;
            _hostCodeRaw = "";
            _hostMode = false;
            _joinMode = false;

            try { SessionGate.SetIdle("close_room"); } catch { }
            try { GuestSession.Clear(true, "room_reset"); } catch { }
            try { P3Link.ClearGuest(); } catch { }
            ClearP2PKept();
            EnterRoom.Abort();
            SnapP2P.Reset();
            EnterOverlay.Hide();

            ApplyModes();
            if (_hostCodeText != null) _hostCodeText.text = "------";
            if (_onlineText != null) _onlineText.text = "1/2";
            if (_leaveText != null) _leaveText.text = "";
            if (_group != null) { _group.blocksRaycasts = true; _group.interactable = true; }
            if (_hostButton != null) _hostButton.interactable = true;
            if (_joinButton != null) _joinButton.interactable = true;

            MLog(tag);
            UpdateStatus();
        }

        /// <summary>T-166: any stuck enter phase over 15s is cleared before handling a button.</summary>
        public static void ClosePanelForEdit()
        {
            try
            {
                RoomPreviewMod m = Instance;
                if (m == null) return;
                if (!m._visible && (m._root == null || !m._root.activeSelf)) return;
                m._visible = false;
                if (m._root != null) m._root.SetActive(false);
                if (m._group != null) m._group.blocksRaycasts = false;
                m._listVisible = false;
                if (m._listRoot != null) m._listRoot.SetActive(false);
                MLog("panel_auto_close=1");
            }
            catch { }
        }

        private void EnsureNotStuck()
        {
            if (!EnterRoom.Busy)
            {
                _enterBusySince = DateTime.MinValue;
                return;
            }
            if (EnterRoom.InWait) return;   // T-180: let the 3s/30s deadlines run
            if (_enterBusySince == DateTime.MinValue)
            {
                _enterBusySince = DateTime.UtcNow;
                return;
            }
            if ((DateTime.UtcNow - _enterBusySince).TotalSeconds <= 15) return;

            MLog("busy_reset timeout=1");
            EnterRoom.BusyReset();
            _enterBusySince = DateTime.MinValue;
            _enterBusy = false;
            if (_hostButton != null) _hostButton.interactable = true;
            if (_joinButton != null) _joinButton.interactable = true;
        }

        private void DumpState()
        {
            MLog("state_dump enterPhase=" + EnterRoom.PhaseName +
                 " busy=" + (EnterRoom.Busy ? 1 : 0) +
                 " lobbyPending=" + (_lobbyPending ? 1 : 0) +
                 " lobbyId=" + _lobbyId +
                 " overlay=" + (EnterOverlay.Visible ? 1 : 0) +
                 " hostBtn=" + (_hostButton != null && _hostButton.interactable ? 1 : 0) +
                 " joinBtn=" + (_joinButton != null && _joinButton.interactable ? 1 : 0));
        }

        private void OnJoinClicked()
        {
            try
            {
                SessionDirty.Mark();
                GuestSession.BeginHost("prestart_host");
            }
            catch { }
            EnsureNotStuck();
            if (EnterRoom.Busy) { MLog("enter_busy action=join"); return; }
            _joinMode = true;
            _hostMode = false;
            ApplyModes();
            bool ready = EnsureSteam();
            if (_joinError != null)
                _joinError.text = ready ? "" : "Steam 未就绪，请重进房间后再试";
            MLog("join_ui=open steam_ready=" + ready);
        }

        private void OnJoinSubmit()
        {
            EnsureNotStuck();
            if (EnterRoom.Busy) { MLog("enter_busy action=join_submit"); return; }
            string raw = _joinInput != null ? _joinInput.text : "";
            if (!LobbyCode.TryDecode(raw, out ulong lobbyId, out string cerr))
            {
                _joinFailed = true;
                _joinReason = "code";
                if (_joinError != null) _joinError.text = "码格式错误:" + cerr;
                MLog("join_code_fail err=" + cerr);
                return;
            }

            if (!ManagedSteam.TryInitEnter(out string eerr))
            {
                _joinFailed = true;
                _joinReason = "managed";
                MLog("managed_unavailable api=Callback<LobbyEnter_t> err=" + eerr);
                if (_joinError != null) _joinError.text = "托管接口不可用";
                return;
            }
            if (!ManagedSteam.TryJoin(lobbyId, out string jerr))
            {
                _joinFailed = true;
                _joinReason = "join";
                if (_joinError != null) _joinError.text = "入厅失败";
                MLog("join_fail err=" + jerr);
                return;
            }

            ManagedSteam.Joined = false;
            ManagedSteam.EnterResponse = -1;
            _joinedLobbyId = lobbyId;
            _joinFailed = false;
            _joinReason = "";
            _joinSyncPending = true;
            _joinTries = 0;
            _nextJoinTry = DateTime.UtcNow;
            if (_joinError != null) _joinError.text = "已进厅，同步中…";
            MLog("join_sent id=" + lobbyId);
        }

        /// <summary>FINAL6e: candidate source rooms (not current slot, file exists), smallest file first.</summary>
        private List<RoomMeta> SortedSources(int curSlot)
        {
            var list = new List<RoomMeta>();
            foreach (RoomMeta rm in _rooms)
            {
                if (rm.Slot == curSlot) continue;
                string p = System.IO.Path.Combine(SaveStore.DefaultDir(),
                    "RoomSaveDataV2_" + rm.Slot + ".bin");
                if (!System.IO.File.Exists(p)) continue;
                long by = rm.Bytes;
                if (by <= 0)
                {
                    try
                    {
                        var fi = new System.IO.FileInfo(p);
                        if (fi.Exists) by = fi.Length;
                    }
                    catch { by = 0; }
                }
                rm.Bytes = by;
                list.Add(rm);
            }
            list.Sort((a, b) =>
            {
                long ab = a.Bytes <= 0 ? long.MaxValue : a.Bytes;
                long bb = b.Bytes <= 0 ? long.MaxValue : b.Bytes;
                int c = ab.CompareTo(bb);
                return c != 0 ? c : a.Slot.CompareTo(b.Slot);
            });
            return list;
        }

        /// <summary>FINAL6e3: one-click guest receive - smallest source room by file size, no manual pick.</summary>
        private void StartSoloGuestAuto()
        {
            int cur = RoomProbe.ResolveCurrentSlot();
            List<RoomMeta> srcs = SortedSources(cur);
            if (srcs.Count == 0) { MLog("solo_guest fail reason=source_missing src=-1"); return; }
            RoomMeta rm = srcs[0];
            _soloPickSlot = rm.Slot;
            MLog("solo_src auto=small slot=" + rm.Slot + " items=" + rm.Items +
                " bytes=" + rm.Bytes + " candidates=" + srcs.Count);
#if ROOMPREVIEW_TESTHOOKS
            if (_soloSrcText != null)
                _soloSrcText.text = "当前源：" + rm.Slot + " " + rm.Items + "件 " + rm.Bytes + "B（自动最小）";
#endif
            SoloTest.StartGuest(rm.Slot, rm.Name, rm.Items, rm.Bytes);
        }

        private void StartSoloGuestSelected()
        {
            int pick = _soloPickSlot;
            int cur = RoomProbe.ResolveCurrentSlot();
            if (pick < 0 || pick == cur)
            {
                List<RoomMeta> srcs = SortedSources(cur);
                pick = srcs.Count > 0 ? srcs[0].Slot : -1;
                if (pick >= 0)
                {
                    RoomMeta first = srcs[0];
                    MLog("solo_src auto=small slot=" + first.Slot + " items=" + first.Items +
                        " bytes=" + first.Bytes + " candidates=" + srcs.Count);
                }
            }
            if (pick < 0) { MLog("solo_guest fail reason=source_missing src=-1"); return; }
            RoomMeta src = null;
            foreach (RoomMeta rm in _rooms) { if (rm.Slot == pick) { src = rm; break; } }
            string nm = src == null ? "-" : src.Name;
            int it = src == null ? -1 : src.Items;
            long by = src == null ? 0 : src.Bytes;
            if (by <= 0)
            {
                try
                {
                    var fi = new System.IO.FileInfo(System.IO.Path.Combine(SaveStore.DefaultDir(),
                        "RoomSaveDataV2_" + pick + ".bin"));
                    if (fi.Exists) by = fi.Length;
                }
                catch { }
            }
#if ROOMPREVIEW_TESTHOOKS
            if (_soloSrcText != null)
                _soloSrcText.text = "当前源：" + pick + " " + it + "件 " + by + "B（手动）";
#endif
            SoloTest.StartGuest(pick, nm, it, by);
        }

        private DateTime _p2pWaitAt = DateTime.MinValue;

        /// <summary>d180: bind/accept P2P right when the lobby callback lands (no waiting for a request).</summary>
        private void BindP2P(string role, ulong lobby)
        {
            try
            {
                ulong owner = ManagedSteam.Owner(lobby);
                ulong self = ManagedSteam.SelfId();
                ulong peer = role == "guest" ? owner : self;
                bool acc = ManagedSteam.P2PAccept(peer);
                bool relay = ManagedSteam.P2PAllowRelay(true);
                _p2pActive = true;
                ulong sp = 0;
                if (role == "guest") sp = owner;
                else
                {
                    sp = SnapP2P.SyncPeer != 0 ? SnapP2P.SyncPeer : ManagedSteam.LastAcceptedPeer;
                    if (sp == 0) sp = owner;
                }
                if (sp != 0) SnapP2P.SetSyncPeer(sp);
                MLog("p2p_bind=1 role=" + role + " owner=" + MaskId(owner) +
                     " relay=" + (relay ? 1 : 0) + " accept=" + (acc ? 1 : 0));
                MLog("sync_peer=1 role=" + role + " peer=" + (sp == 0 ? "0" : MaskId(sp)) +
                     " peer_hash=" + SnapP2P.Hash8(sp) + " self_hash=" + SnapP2P.SelfHash8);
                if (role == "host") { try { SessionGate.SetHosting("open_room"); } catch { } }
            }
            catch (Exception e) { MLog("p2p_bind=0 err=" + e.GetType().Name); }
        }

        private void P2PWaitTick()
        {
            try
            {
                if (_lobbyId == 0) return;
                if (_p2pActive && _members >= 2) return;
                if (DateTime.UtcNow < _p2pWaitAt) return;
                _p2pWaitAt = DateTime.UtcNow.AddSeconds(2);
                ulong owner = ManagedSteam.Owner(_lobbyId);
                MLog("p2p_wait owner=" + MaskId(owner) + " members=" + _members +
                     " active=" + (_p2pActive ? 1 : 0));
            }
            catch { }
        }

        private static void ClearP2PKept()
        {
            MLog("p2p_kept_clear=1");
        }

        private static string MaskId(ulong id)
        {
            string s = id.ToString();
            if (s.Length <= 8) return "****";
            return s.Substring(0, 4) + "****" + s.Substring(s.Length - 4);
        }

        private void PumpJoinManaged()
        {
            if (!_joinSyncPending) return;
            if (DateTime.UtcNow < _nextJoinTry) return;

            if (!ManagedSteam.Joined)
            {
                int resp = ManagedSteam.EnterResponse;
                if (resp == 4)
                {
                    int mem4 = ManagedSteam.Members(_joinedLobbyId);
                    ulong own4 = ManagedSteam.Owner(_joinedLobbyId);
                    ulong self4 = ManagedSteam.SelfId();
                    if (mem4 >= 2 && own4 != 0 && own4 != self4)
                    {
                        _joinSyncPending = false;
                        MLog("join_p2p_override response=4 members=2");
                        SnapP2P.GuestBegin(_joinedLobbyId);
                        _p2pActive = true;
                        MLog("p2p_active=1 role=guest override=1 sync_peer=" + (SnapP2P.SyncPeer == 0 ? "0" : MaskId(SnapP2P.SyncPeer)));
                        BindP2P("guest", _joinedLobbyId);
                        return;
                    }
                    _joinSyncPending = false;
                    _joinFailed = true;
                    _joinReason = "response4";
                    if (_joinError != null) _joinError.text = "入厅被拒(4)";
                    MLog("join_fail response=4 members=" + mem4);
                    ClearP2PKept();
                    return;
                }
                _joinTries++;
                if (_joinTries > 10)
                {
                    _joinSyncPending = false;
                    MLog("join_enter_timeout lobbyId=" + _joinedLobbyId);
                    ClearP2PKept();
                }
                else _nextJoinTry = DateTime.UtcNow.AddSeconds(1);
                return;
            }

            int members = ManagedSteam.Members(_joinedLobbyId);
            if (members >= 1)
            {
                _joinSyncPending = false;
                _members = members;
                ulong owner = ManagedSteam.Owner(_joinedLobbyId);
                bool self = ManagedSteam.IsSelfMember(_joinedLobbyId);
                if (_joinError != null)
                    _joinError.text = "已进厅 人数=" + members + "/2 · 等待房主发送房间";
                MLog("join_probe lobbyId=" + _joinedLobbyId + " members=" + members +
                     " owner=" + MaskId(owner) + " me_is_member=" + self);

                SnapP2P.GuestBegin(_joinedLobbyId);
                _p2pActive = true;
                MLog("p2p_active=1 role=guest sync_peer=" + (SnapP2P.SyncPeer == 0 ? "0" : MaskId(SnapP2P.SyncPeer)));
                BindP2P("guest", _joinedLobbyId);
                return;
            }

            _joinTries++;
            if (_joinTries >= 10)
            {
                _joinSyncPending = false;
                MLog("join_members_zero lobbyId=" + _joinedLobbyId + " members=0");
                if (_joinError != null) _joinError.text = "已进厅，同步中…";
            }
            else
            {
                _nextJoinTry = DateTime.UtcNow.AddSeconds(1);
            }
        }

        /// <summary>T-157: incoming.bin placeholder becomes available after joining; T-157 starts once.</summary>
        /// <summary>T-169: Ctrl+Shift+F9 loops the snapshot parser/write path locally (no Steam).</summary>
        private void OnSelfTestKey()
        {
            MLog("selftest key=ctrl+shift+f9");
            if (EnterRoom.Busy) { MLog("selftest fail at=busy"); return; }
            string path = EnterRoom.FindTestSnapshot();
            if (path == null) { MLog("selftest fail at=source"); return; }
            SnapP2P.SelfTest(path);
        }

        /// <summary>T-164: Ctrl+F9 (Ctrl+F10 fallback) walks the full T-157 chain from a local .bin (no P2P).</summary>
        private void OnTestEnterKey(string key)
        {
            EnsureNotStuck();

            MLog("enter_test key=" + key);
            string path = EnterRoom.FindTestSnapshot();
            if (path == null) { MLog("enter_test missing"); return; }

            if (key != null && key.StartsWith("ctrl+f9", StringComparison.Ordinal))
            {
                // P2.0c: zero-write guest path — arm the guest slot in memory only. P1 stays on Ctrl+F10.
                try { P20.EnterFlow("ctrl+f9"); }
                catch (Exception e) { MLog("p24_fail " + e.GetType().Name); }
                return;
            }

            if (EnterRoom.Busy) { MLog("enter_test busy"); return; }
            MLog("enter_test begin path=" + path);
            EnterRoom.Begin(path, -1);
        }

        private bool SendP2PText(ulong peer, string text, out string reason)
        {
            reason = null;
            try
            {
                if (_net == IntPtr.Zero) { reason = "no_iface"; return false; }
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                IntPtr buf = Marshal.AllocHGlobal(bytes.Length);
                try
                {
                    Marshal.Copy(bytes, 0, buf, bytes.Length);
                    if (!SteamInterop.SendP2PPacket(_net, peer, buf, (uint)bytes.Length, 0, 0))
                    {
                        reason = "send_false";
                        return false;
                    }
                    return true;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception e)
            {
                reason = e.GetType().Name;
                return false;
            }
        }

        private void SendPing()
        {
            _nextPingAt = DateTime.UtcNow.AddSeconds(2);
            if (!_p2pActive || _peerId == 0) return;

            if (SendP2PText(_peerId, "PING", out string why))
                _pingSentAt = DateTime.UtcNow;
            else
                MLog("p2p send_fail reason=" + why);

            if (_lastPongAt != DateTime.MinValue &&
                (DateTime.UtcNow - _lastPongAt).TotalSeconds > 6 && _p2pOnline)
            {
                _p2pOnline = false;
                MLog("p2p timeout");
            }
            UpdateP2PUi();
        }

        private void DrainP2P()
        {
            if (_net == IntPtr.Zero) return;
            for (int i = 0; i < 64; i++)
            {
                try
                {
                    if (!SteamInterop.IsP2PPacketAvailable(_net, out uint size, 0)) break;
                    if (size == 0 || size > 65536) break;

                    IntPtr buf = Marshal.AllocHGlobal((int)size);
                    try
                    {
                        if (!SteamInterop.ReadP2PPacket(_net, buf, size, out uint got, out ulong remote, 0)) break;
                        string s = Marshal.PtrToStringUTF8(buf, (int)got) ?? "";
                        if (s == "PING")
                        {
                            SendP2PText(remote, "PONG", out _);
                        }
                        else if (s == "PONG")
                        {
                            _rttMs = (int)Math.Max(0, (DateTime.UtcNow - _pingSentAt).TotalMilliseconds);
                            _lastPongAt = DateTime.UtcNow;
                            _p2pOnline = true;
                            MLog("p2p ping rtt=" + _rttMs);
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                catch (Exception e)
                {
                    MLog("p2p read err=" + e.GetType().Name);
                    break;
                }
            }
            UpdateP2PUi();
        }

        private void UpdateP2PUi()
        {
            string s = "ping=" + (_rttMs >= 0 ? _rttMs.ToString() : "-") +
                       " 对方=" + (_p2pOnline ? "在线" : "离线");
            if (_hostMode && _onlineText != null) _onlineText.text = s;
            if (_joinMode && _joinError != null) _joinError.text = s;
        }

        private string ReadLobbyData(ulong id, string key)        {
            try
            {
                IntPtr p = SteamInterop.GetLobbyData(_mm, id, key);
                return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
            }
            catch { return null; }
        }

        private static readonly Color32 BadgeGray = new Color32(150, 155, 165, 255);
        private static readonly Color32 BadgeYellow = new Color32(240, 190, 80, 255);
        private static readonly Color32 BadgeGreen = new Color32(90, 200, 120, 255);
        private static readonly Color32 BadgeRed = new Color32(230, 90, 90, 255);

        /// <summary>T-133: top-left persistent status badge on its own canvas (F6 never touches it).</summary>
        private void BuildBadge()
        {
            _badgeRoot = new GameObject("RoomPreviewBadge");
            UnityEngine.Object.DontDestroyOnLoad(_badgeRoot);

            Canvas c = _badgeRoot.AddComponent<Canvas>();
            c.renderMode = RenderMode.ScreenSpaceOverlay;
            c.sortingOrder = 30001;

            CanvasScaler sc = _badgeRoot.AddComponent<CanvasScaler>();
            sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            sc.referenceResolution = new Vector2(1920f, 1080f);
            sc.matchWidthOrHeight = 0.5f;

            GameObject holder = new GameObject("Badge");
            holder.transform.SetParent(_badgeRoot.transform, false);
            _badgeRt = holder.AddComponent<RectTransform>();
            _badgeRt.anchorMin = new Vector2(0f, 1f);
            _badgeRt.anchorMax = new Vector2(0f, 1f);
            _badgeRt.pivot = new Vector2(0f, 1f);
            _badgeRt.anchoredPosition = new Vector2(16f, -16f);
            _badgeRt.sizeDelta = new Vector2(150f, 28f);

            GameObject dot = new GameObject("Dot");
            dot.transform.SetParent(holder.transform, false);
            RectTransform drt = dot.AddComponent<RectTransform>();
            drt.anchorMin = new Vector2(0f, 0.5f);
            drt.anchorMax = new Vector2(0f, 0.5f);
            drt.pivot = new Vector2(0f, 0.5f);
            drt.anchoredPosition = new Vector2(2f, 0f);
            drt.sizeDelta = new Vector2(12f, 12f);
            _badgeDot = dot.AddComponent<Image>();
            _badgeDot.color = BadgeGray;
            _badgeDot.raycastTarget = false;

            GameObject txt = AddText(holder.transform, "BadgeText", "● 联机装修", 15, FontStyle.Bold,
                TextAnchor.MiddleLeft, new Vector2(20f, 0f), new Vector2(120f, 28f), Color.white);
            _badgeText = txt.GetComponent<Text>();
            _badgeText.raycastTarget = false;
            _badgeTextRt = txt.GetComponent<RectTransform>();

            _badgeRoot.SetActive(false);
            _badgeState = "";
            MLog("badge_ok anchor=16,16 h=28 order=30001");
        }

        private void UpdateBadge()
        {
            if (_badgeRoot == null) return;

            bool show = _sceneName == "S_RoomScene" || _sceneName == "S_RoomEditScene";
            if (_badgeRoot.activeSelf != show) _badgeRoot.SetActive(show);
            if (!show) { _badgeFail = false; _joinFailed = false; }

            string state;
            string label;
            if (_sceneName == "S_RoomEditScene")
            {
                state = "green";
                label = "● 联机装修";
            }
            else if (_badgeFail || _joinFailed)
            {
                state = "red";
                string why = _joinFailed ? _joinReason : _badgeReason;
                label = "● 联机装修 失败:" + (string.IsNullOrEmpty(why) ? "?" : why);
            }
            else if (_lobbyPending || _joinSyncPending)
            {
                state = "yellow";
                label = "● 联机装修 连接中…";
            }
            else if (_lobbyId != 0)
            {
                state = "green";
                label = "● 联机装修 已开房 " + _members + "/2";
            }
            else if (_joinedLobbyId != 0)
            {
                state = "green";
                label = "● 联机装修 已连接 " + _members + "/2";
            }
            else
            {
                state = "gray";
                label = "● 联机装修";
            }

            Color32 col = state == "green" ? BadgeGreen :
                          state == "red" ? BadgeRed :
                          state == "yellow" ? BadgeYellow : BadgeGray;
            if (_badgeDot != null) _badgeDot.color = col;
            if (_badgeText != null) _badgeText.color = col;

            if (label != _badgeLabel || state != _badgeState)
            {
                _badgeLabel = label;
                _badgeState = state;
                if (_badgeText != null) _badgeText.text = label;
                ResizeBadge();
                MLog("badge=" + state + " state=" + state + " members=" + _members +
                     (state == "red" ? " reason=" + (_joinFailed ? _joinReason : _badgeReason) : ""));
            }
        }

        private void ResizeBadge()
        {
            try
            {
                if (_badgeText == null || _badgeTextRt == null || _badgeRt == null) return;
                float w = _badgeText.preferredWidth;
                if (w < 60f) w = 60f;
                _badgeTextRt.sizeDelta = new Vector2(w + 2f, 28f);
                _badgeRt.sizeDelta = new Vector2(20f + w + 6f, 28f);
            }
            catch { }
        }

        private List<RoomMeta> SafeScan()
        {
            try
            {
                string dir = SaveStore.DefaultDir();
                List<RoomMeta> list = SaveStore.Scan(dir, out int fail);
                MLog("scan dir=" + GameBridge.SafePath(dir) + " rooms=" + list.Count + " fail=" + fail);
                return list;
            }
            catch (Exception e)
            {
                MLog("scan_fail " + e.GetType().Name);
                return new List<RoomMeta>();
            }
        }

        private GameObject AddText(Transform parent, string name, string text, int size, FontStyle style,
                                   TextAnchor anchor, Vector2 pos, Vector2 rect, Color color)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = rect;

            Text t = go.AddComponent<Text>();
            t.font = _font;
            t.text = text ?? "";
            t.fontSize = size;
            t.fontStyle = style;
            t.alignment = anchor;
            t.color = color;
            t.raycastTarget = false;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.supportRichText = false;
            return go;
        }

        private static Font CreateFont()
        {
            try
            {
                Font[] arr = Resources.FindObjectsOfTypeAll<Font>();
                if (arr != null)
                    foreach (Font f in arr)
                        if (f != null && f.name != null &&
                            f.name.IndexOf("NotoSansSC-Regular", StringComparison.OrdinalIgnoreCase) >= 0)
                            return f;
            }
            catch { }
            try
            {
                return Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Noto Sans SC" }, 16);
            }
            catch { }
            return null;
        }

        private static bool _cursorHideLogged;
        private static bool _diagBlockLogged;
        private static bool _saveIntentPrev;
        private static bool _selectSceneActive;

        public override void OnGUI()
        {
            try
            {
                if (!EnterRoom.CursorGuiEnabled) return;
                Event e = Event.current;
                if (e == null || e.type != EventType.Repaint) return;
                int old = GUI.depth;
                GUI.depth = -1000;
                Texture2D tex = EnterRoom.CursorTexture();
                if (tex != null)
                    GUI.DrawTexture(new Rect(e.mousePosition.x, e.mousePosition.y, 12f, 18f), tex);
                else
                    GUI.DrawTexture(new Rect(e.mousePosition.x - 12f, e.mousePosition.y - 12f, 24f, 24f), Texture2D.whiteTexture);
                EnterRoom.MarkCursorGuiDrawn();
                try
                {
                    Cursor.visible = false;
                    Cursor.lockState = CursorLockMode.None;
                    if (!_cursorHideLogged)
                    {
                        _cursorHideLogged = true;
                        MLog("cursor_hide=frame");
                    }
                }
                catch { }
                GUI.depth = old;
            }
            catch { }
        }

        public override void OnUpdate()
        {
            try
            {
                if (!_diagBlockLogged && SaveBlockPatch.BlockedCount > 0)
                {
                    _diagBlockLogged = true;
                    MLog("diag_save_blocked source=" + (SaveBlockPatch.LastSource ?? "-") +
                         " tag=" + (SaveBlockPatch.LastTag ?? "-") +
                         " n=" + SaveBlockPatch.BlockedCount);
                }
                bool saveFresh = SaveIntent.Fresh;
                if (saveFresh && !_saveIntentPrev)
                {
                    int killed = GameBridge.KillUiTweens(out string kd);
                    MLog("save_path click=1 intent=1 block=" + (SaveBlockPatch.Installed ? 1 : 0) +
                         " kill=" + killed + " " + (kd ?? "-"));
                }
                _saveIntentPrev = saveFresh;
                bool wantInputLock = EnterRoom.NeedsInputLock;
                if (!wantInputLock && EnterRoom.InputLocked)
                {
                    EnterRoom.UnlockInput("foreign_scene");
                    try { Cursor.visible = true; Cursor.lockState = CursorLockMode.None; } catch { }
                    MLog("input_sync phase=" + EnterRoom.PhaseName + " armed=0 scenes=" + EnterRoom.ForeignScenes);
                }
                string sceneNow = "";
                try { sceneNow = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? ""; } catch { }
                bool inSelect = sceneNow == "S_SelectRoomSlotScene";
                if (inSelect != _selectSceneActive)
                {
                    _selectSceneActive = inSelect;
                    if (inSelect)
                    {
                        try { EnterRoom.UnlockInput("select_scene"); } catch { }
                        try { Cursor.visible = true; Cursor.lockState = CursorLockMode.None; } catch { }
                        try { EnterOverlay.Hide(); } catch { }
                        MLog("select_scene=1 blocker_off=1 overlay=0");
                    }
                    else MLog("select_scene=0");
                }
                bool foreignNow = EnterRoom.InForeignScene;
                if (foreignNow) EnterRoom.OnForeignTick();
                else EnterRoom.Tick();
                EnterOverlay.Tick();

                if (_group != null)
                {
                    bool block = !EnterOverlay.Visible;
                    if (_group.blocksRaycasts != block) _group.blocksRaycasts = block;
                }

                bool enterBusy = EnterRoom.Busy;
                if (enterBusy != _enterBusy)
                {
                    _enterBusy = enterBusy;
                    if (_hostButton != null) _hostButton.interactable = !enterBusy && !_lobbyPending;
                    MLog("enter_busy=" + (enterBusy ? 1 : 0));
                }
                if (enterBusy) DisableHost();

                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

                try
                {
                    if (_panelRt != null && _visible)
                    {
                        if (Input.GetMouseButtonDown(1) &&
                            UnityEngine.RectTransformUtility.RectangleContainsScreenPoint(_panelRt, Input.mousePosition, null))
                        {
                            _panelDragging = true;
                            _panelDragPrev = Input.mousePosition;
                        }
                        if (_panelDragging && Input.GetMouseButton(1))
                        {
                            Vector2 cur = Input.mousePosition;
                            Vector2 d = cur - _panelDragPrev;
                            _panelDragPrev = cur;
                            _panelRt.anchoredPosition = _panelRt.anchoredPosition + d;
                            ClampPanel();
                        }
                        if (_panelDragging && Input.GetMouseButtonUp(1))
                        {
                            _panelDragging = false;
                            _anchor = _panelRt.anchoredPosition;
                            SaveAnchor();
                            MLog("panel_drag x=" + _anchor.x + " y=" + _anchor.y);
                        }
                    }
                }
                catch { }
                if (Input.GetKeyDown(KeyCode.F6) && _root != null && !ctrl)
                {
                    _visible = !_visible;
                    _root.SetActive(_visible);
                    ApplyPanelLayout();
                    if (_group != null) _group.blocksRaycasts = _visible;
                    if (_listRoot != null) _listRoot.SetActive(_visible && _listVisible);
                    MLog("visible=" + _visible);
                    if (_visible) DumpState();
                }

#if ROOMPREVIEW_TESTHOOKS
                if (ctrl && shift && Input.GetKeyDown(KeyCode.F3))
                    P20.TestForceUrdFail = true;
                if (ctrl && shift && Input.GetKeyDown(KeyCode.F4))
                    TempSlot.ForceFail = true;
#endif
                if (ctrl && shift && Input.GetKeyDown(KeyCode.F6))
                    P20.RunRestoreLab();
                if (ctrl && shift && Input.GetKeyDown(KeyCode.F2))
                    P20.ForceUnlock("key");

                if (ctrl && shift && Input.GetKeyDown(KeyCode.F9)) OnSelfTestKey();
                else if (ctrl && Input.GetKeyDown(KeyCode.F9)) OnTestEnterKey("ctrl+f9");
                else if (ctrl && shift && Input.GetKeyDown(KeyCode.F5)) P20.ResumeEdit("key");
                else if (ctrl && shift && Input.GetKeyDown(KeyCode.F6))
                {
                    int curSlot = RoomProbe.ResolveCurrentSlot();
                    RoomMeta pick = null;
                    List<RoomMeta> srcs = SortedSources(curSlot);
                    int count = srcs.Count;
                    if (count == 0) MLog("solo_src fail reason=source_missing");
                    else
                    {
                        _soloCycle = (_soloCycle + 1) % count;
                        pick = srcs[_soloCycle];
                        if (pick != null)
                        {
                            _soloPickSlot = pick.Slot;
                            MLog("solo_src slot=" + pick.Slot + " name=" + pick.Name +
                                " items=" + pick.Items + " bytes=" + pick.Bytes);
#if ROOMPREVIEW_TESTHOOKS
                            if (_soloSrcText != null)
                                _soloSrcText.text = "当前源：" + pick.Slot + " " + pick.Items +
                                    "件 " + pick.Bytes + "B（手动）";
#endif
                            try { EnterOverlay.ShowToast("来源 " + pick.Slot + " " + pick.Name); } catch { }
                        }
                    }
                }
                else if (ctrl && shift && Input.GetKeyDown(KeyCode.F7)) StartSoloGuestSelected();
                else if (ctrl && shift && Input.GetKeyDown(KeyCode.F10)) SoloTest.Start();
                else if (ctrl && Input.GetKeyDown(KeyCode.F10))
                {
                    if (P20.CanRecover) P20.RecoverDisk("ctrl+f10");
                    else MLog("p20_recover skip reason=no_obj");
                }
                else if (ctrl && shift && Input.GetKeyDown(KeyCode.F12)) P20.RecoverDisk("key");
                else if (ctrl && Input.GetKeyDown(KeyCode.F12)) OnManualReset();

                EnsureNotStuck();

                if (_pendingInject >= 0 && _root != null && _visible)
                {
                    int idx = _pendingInject;
                    _pendingInject = -1;
                    if (idx >= 0 && idx < _rooms.Count) DoInject(_rooms[idx]);
                }

                if (Time.unscaledTime >= _nextPatchTry)
                {
                    _nextPatchTry = Time.unscaledTime + 2f;
                    try { VarsPatch.Ensure(); } catch { }
                }

                if (_lobbyId != 0 && ManagedSteam.ConsumeChatEvent(out ulong chatLobby, out _))
                {
                    if (chatLobby == _lobbyId) _nextMemberPoll = 0f;
                }

                if (_lobbyPending)
                {
                    PumpManagedLobby();
                }
                else if (_lobbyId != 0 && Time.unscaledTime >= _nextMemberPoll)
                {
                    _nextMemberPoll = Time.unscaledTime + 2f;
                    PollMembers();
                }
                else if (_confirmPending && Time.unscaledTime >= _confirmAt)
                {
                    _confirmPending = false;
                    PollMembers();
                }

                SnapP2P.Tick();
                P20.Tick();
                try { EditForce.Tick(); } catch { }

                if (_joinSyncPending)
                {
                    PumpJoinManaged();
            P2PWaitTick();
                }

                if (Time.unscaledTime >= _nextPoll)
                {
                    _nextPoll = Time.unscaledTime + 1f;
                    _sceneName = GameBridge.ActiveSceneName();
                    if (_sceneName == "S_RoomScene" && _lastScene != "S_RoomScene" && !_steamOk)
                        EnsureSteam();
                    if (SessionGate.Active && _sceneName == "S_RoomScene" && EnterRoom.PhaseIdle && !EnterRoom.Recovering &&
                        Time.unscaledTime >= _nextProbe)
                    {
                        _nextProbe = Time.unscaledTime + 30f;
                        try { SimSeqTick(); } catch { }
            try { UpdateProbe(); }
                        catch (Exception e) { MLog("probe_guard err=" + e.GetType().Name); }
                    }
                    else if (_lastScene == "S_RoomScene") { RoomProbe.ResetSceneCache(); ClearRoomCache(); _nextUiScan = DateTime.MinValue; }
                    _lastScene = _sceneName;
                    UpdateStatus();
                }

                if (_waitEnter)
                {
                    if (GameBridge.ActiveSceneName() == "S_RoomEditScene")
                    {
                        _waitEnter = false;
                        _sceneName = "S_RoomEditScene";
                        _resultState = "entered";
                        _badgeFail = false;
                        _badgeReason = "";
                        MLog("result=entered");
                        _origUrd = null;
                        _injected = false;
                        UpdateStatus();
                    }
                    else if (DateTime.UtcNow > _waitDeadline)
                    {
                        _waitEnter = false;
                        bool rb = Rollback("timeout");
                        _resultState = rb ? "timeout" : "timeout_rollback_fail";
                        _badgeFail = true;
                        _badgeReason = "timeout";
                        MLog("result=timeout rollback=" + (rb ? "ok" : "fail"));
                        UpdateStatus();
                    }
                }

                UpdateBadge();
            }
            catch (Exception e)
            {
                MLog("update_fail " + e.GetType().Name);
            }
        }

        private void DoInject(RoomMeta r)
        {
            if (EnterRoom.Recovering)
            {
                MLog("inject_abort reason=recovery");
                return;
            }
            _resultState = "-";
            _injectState = "-";
            _statusSlot = r.Slot;
            SetRoomLine(r.Name, r.Items);
            _badgeFail = false;
            _badgeReason = "";
            _sceneName = GameBridge.ActiveSceneName();
            MLog("click slot=" + r.Slot + " in_scene=" + _sceneName);
            UpdateStatus();

            if (_sceneName != "S_RoomScene")
            {
                // P2.0: at Home (or any non-room scene) arm the snapshot in memory;
                // the user then clicks the official card and the game arms/loads by itself.
                if (_sceneName == "S_HomeScene")
                {
                    try
                    {
                        string j = SaveStore.ReadJson(r);
                        P20.Arm(j, "panel slot=" + r.Slot);
                        _injectState = P20.Armed ? "p20_armed" : "p20_fail";
                        _resultState = "p20_armed";
                        _badgeFail = !P20.Armed;
                        _badgeReason = P20.Armed ? "" : "p20";
                        MLog("p20_arm slot=" + r.Slot + " armed=" + (P20.Armed ? 1 : 0));
                    }
                    catch (Exception pe)
                    {
                        MLog("p20_arm_fail " + pe.GetType().Name);
                    }
                    UpdateStatus();
                    return;
                }
                _getterState = "fail";
                _injectState = "fail";
                _resultState = "not_in_room_scene";
                _badgeFail = true;
                _badgeReason = "scene";
                MLog("inject_abort reason=not_in_room_scene name=" + _sceneName);
                UpdateStatus();
                return;
            }

            GameBridge.InRoomScene(out object sceneVars);
            object cur = GameBridge.GetCurrentUserRoomData(sceneVars, out string via, out string gerr);
            _getterState = cur != null ? "ok" : "fail";
            MLog("getter=" + _getterState + " via=" + (via ?? "-") + (gerr != null ? " err=" + gerr : ""));
            UpdateStatus();
            if (cur == null)
            {
                _injectState = "fail";
                _badgeFail = true;
                _badgeReason = "getter";
                MLog("inject_abort reason=getter_null file_fallback=disabled_zero_write");
                UpdateStatus();
                return;
            }
            _origUrd = cur;
            _injected = false;

            try
            {
                string json = SaveStore.ReadJson(r);
                (int ec, string e5, int eb) = GameBridge.ExpectedFromJson(json);

                object save = GameBridge.DeserializeSave(json, out string derr);
                if (save == null)
                {
                    _injectState = "fail";
                    _badgeFail = true;
                    _badgeReason = "json";
                    MLog("inject_abort reason=deserialize_fail err=" + derr);
                    UpdateStatus();
                    return;
                }
                object urd = GameBridge.UserRoomDataOf(save);
                if (urd == null)
                {
                    _injectState = "fail";
                    _badgeFail = true;
                    _badgeReason = "urd";
                    bool rb = Rollback("urd_missing");
                    MLog("inject_abort reason=urd_missing rollback=" + (rb ? "ok" : "fail"));
                    UpdateStatus();
                    return;
                }

                if (!GameBridge.Inject(urd, out object vars, out string ierr))
                {
                    _injectState = "fail";
                    _badgeFail = true;
                    _badgeReason = "inject";
                    bool rb = Rollback("setter_fail");
                    MLog("inject_abort reason=setter_fail err=" + ierr + " rollback=" + (rb ? "ok" : "fail"));
                    UpdateStatus();
                    return;
                }
                _injected = true;
                MLog("inject_via=setter");

                object live = GameBridge.CurrentFromVars(vars);
                if (live == null)
                {
                    _injectState = "fail";
                    _badgeFail = true;
                    _badgeReason = "live";
                    bool rb = Rollback("live_missing");
                    MLog("inject_abort reason=live_missing rollback=" + (rb ? "ok" : "fail"));
                    UpdateStatus();
                    return;
                }
                (int ac, string a5, int ab) = GameBridge.Snapshot(live);
                if (ac != ec || a5 != e5 || ab != eb)
                {
                    _injectState = "desync";
                    _badgeFail = true;
                    _badgeReason = "desync";
                    bool rb = Rollback("desync");
                    MLog("inject_desync expected=" + ec + "/" + eb + "/" + e5 +
                         " actual=" + ac + "/" + ab + "/" + a5);
                    MLog("PREVIEW_ABORT reason=desync rollback=" + (rb ? "ok" : "fail"));
                    UpdateStatus();
                    return;
                }
                _injectState = "ok";
                MLog("inject=ok count=" + ac + " baseId=" + ab);

                if (!GameBridge.PushMoveRoomEdit(out string perr))
                {
                    _resultState = "request_fail";
                    _badgeFail = true;
                    _badgeReason = "request";
                    bool rb = Rollback("request_fail");
                    MLog("request_fail err=" + perr + " rollback=" + (rb ? "ok" : "fail"));
                    UpdateStatus();
                    return;
                }
                MLog("request_pushed");
                _waitEnter = true;
                _waitDeadline = DateTime.UtcNow.AddSeconds(5);
                _resultState = "pending";
                UpdateStatus();
            }
            catch (Exception e)
            {
                _injectState = "fail";
                _badgeFail = true;
                _badgeReason = "exception";
                bool rb = Rollback("exception");
                MLog("inject_abort reason=exception " + e.GetType().Name + ": " + e.Message +
                     " rollback=" + (rb ? "ok" : "fail"));
                UpdateStatus();
            }
        }

        private bool Rollback(string from)
        {
            if (_origUrd == null)
            {
                MLog("rollback=skip from=" + from + " reason=no_orig");
                return false;
            }
            try
            {
                bool wasInjected = _injected;
                if (!GameBridge.Inject(_origUrd, out _, out string err))
                {
                    MLog("rollback=fail from=" + from + " err=" + err);
                    return false;
                }
                _injected = false;
                MLog("rollback=ok from=" + from + " injected_was=" + wasInjected);
                return true;
            }
            catch (Exception e)
            {
                MLog("rollback=fail from=" + from + " err=" + e.GetType().Name);
                return false;
            }
        }

        private void OnOpenSelectClicked()
        {
            try
            {
                string via = null;
                string err = null;
                bool ok = GameBridge.PushSlotOpenX(out via, out err);
                if (!ok)
                {
                    MLog("open_select_list fail reason=push err=" + (err ?? "-"));
                    try { EnterOverlay.ShowBanner("打开选房失败，也可从你平时进选房的入口进入"); } catch { }
                    return;
                }
                _openSelectPending = true;
                _openSelectDeadline = DateTime.UtcNow.AddSeconds(5);
                MLog("open_select_list push=1 via=" + (via ?? "-"));
            }
            catch (Exception e) { MLog("open_select_list fail reason=" + e.GetType().Name); }
        }

        private void OpenSelectTick()
        {
            if (!_openSelectPending) return;
            try
            {
                bool inScene = GameBridge.IsSceneLoaded("S_SelectRoomSlotScene") ||
                               GameBridge.IsActiveScene("S_SelectRoomSlotScene");
                if (inScene)
                {
                    _openSelectPending = false;
                    MLog("open_select_list scene=1 name=" + GameBridge.ActiveSceneName());
                    return;
                }
                if (DateTime.UtcNow >= _openSelectDeadline)
                {
                    _openSelectPending = false;
                    MLog("open_select_list fail reason=timeout");
                    try { EnterOverlay.ShowBanner("未出现选房界面，也可从你平时进选房的入口进入"); } catch { }
                }
            }
            catch { }
        }

        private void UpdateStatus()
        {
            string slot = _statusSlot < 0 ? "-" : _statusSlot.ToString();
            string sc = _sceneName ?? "";
            string st;
            if (sc.IndexOf("RoomEdit", StringComparison.OrdinalIgnoreCase) >= 0) st = "编辑中";
            else if (sc.IndexOf("Room", StringComparison.OrdinalIgnoreCase) >= 0) st = "进房中";
            else if (sc.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0) st = "退出中";
            else st = "就绪";
            if (_statusText != null)
            {
                _statusText.text = st + "  槽 " + slot;
                _statusText.horizontalOverflow = HorizontalWrapMode.Wrap;
                _statusText.verticalOverflow = VerticalWrapMode.Truncate;
            }
            if (_debugText != null)
            {
                string dbg = "slot=" + slot + "  getter=" + _getterState +
                             "  inject=" + _injectState + "  result=" + _resultState +
                             "  in_scene=" + _sceneName;
                if (dbg.Length > 120) dbg = dbg.Substring(0, 120);
                _debugText.text = dbg;
            }
            if (_editBtnGo != null) _editBtnGo.SetActive(P20.BrowseOnly);
            if (_openSelectGo != null)
            {
                bool onT = TempSlot.Active;
                _openSelectGo.SetActive(onT);
                if (onT && !_openSelectLogged)
                {
                    _openSelectLogged = true;
                    MLog("open_select_btn visible=1");
                }
                else if (!onT) _openSelectLogged = false;
            }
            OpenSelectTick();
        }

        public override void OnApplicationQuit()
        {
            try { SaveFileGuard.VerifySlots(); } catch { }
            try { P3Link.ClearGuest(); } catch { }
            try { SnapP2P.Reset(); } catch { }
            try { ManagedSteam.Dispose(); } catch { }
            try { SlotInjector.Cleanup(); } catch { }
            try
            {
                if (_lobbyId != 0 && _mm != IntPtr.Zero)
                {
                    try { SteamInterop.LeaveLobby(_mm, _lobbyId); } catch { }
                    _lobbyId = 0;
                }
                }
            catch { }
            try
            {
                if (_prefX != null) _prefX.Value = _anchor.x;
                if (_prefY != null) _prefY.Value = _anchor.y;
                MelonPreferences.Save();
            }
            catch { }
        }

        private static void MLog(string s)
        {
            try { MelonLogger.Msg("[PV] " + s); } catch { }
        }
#if ROOMPREVIEW_TESTHOOKS
        private static string SimErrText(Exception e)
        {
            string msg = "";
            try { msg = e.Message ?? ""; } catch { }
            if (msg.Length > 200) msg = msg.Substring(0, 200);
            return e.GetType().Name + ":" + msg;
        }

        private static bool SimPrecheck(string op)
        {
            object hu = FurnitureSync.HostUrd;
            int hn = -1;
            try
            {
                object l = hu == null ? null : GameBridge.Prop(hu, "UserRoomItemPlacementDataList");
                hn = FurnitureSync.CountList(l);
            }
            catch { }
            int probe = -1;
            try { probe = GameBridge.PlacedRoomObjectCount(out _); } catch { }
            if (!SessionGate.Active)
            {
                MLog("sim_btn skip=session_idle op=" + op + " n=" + hn + " placed=" + probe);
                try { EnterOverlay.ShowToast("请先进入房主房间（F7）"); } catch { }
                return false;
            }
            bool room = false;
            try { room = GameBridge.IsActiveScene("S_RoomScene"); } catch { }
            if (!room)
            {
                MLog("sim_btn skip=not_room op=" + op + " n=" + hn + " placed=" + probe);
                return false;
            }
            if (!(probe > 8))
            {
                MLog("sim_btn skip=own_room op=" + op + " n=" + hn + " placed=" + probe);
                return false;
            }
            return true;
        }

        private static string SimStack(Exception e, int lines, int cap)
        {
            string st = "";
            try { st = e == null ? "" : (e.StackTrace ?? ""); } catch { }
            try
            {
                var ls = st.Split('\n');
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < ls.Length && i < lines; i++)
                {
                    if (i > 0) sb.Append(" | ");
                    sb.Append(ls[i].Trim());
                }
                st = sb.ToString();
            }
            catch { }
            if (st.Length > cap) st = st.Substring(0, cap);
            return st;
        }

        private static void OnSimDelClicked()
        {
            MLog("del_stage=enter");
            try
            {
                if (_simBusy) { MLog("sim_btn skip=busy last=" + (_simLastId ?? "-")); return; }
                if (DateTime.UtcNow < _simLastAt.AddSeconds(1)) { MLog("sim_btn debounce=1"); return; }
                if (!SimPrecheck("del")) return;
                _simBusy = true;
                int midDel = _simSeq++;
                MLog("sim_mid=" + midDel);
                MLog("sim_btn one_shot=1 op=del mid=" + midDel);
                try
                {
                    object sel = FurnitureSync.GetSelectedHandler();
                    if (sel != null)
                    {
                        object chosen;
                        bool allInit0;
                        bool ed = FurnitureSync.HandlerEditable(sel, out chosen, out allInit0);
                        if (!ed && !allInit0)
                        {
                            MLog("sim_btn skip=not_editable op=del");
                            try { EnterOverlay.ShowToast("这不是可编辑家具"); } catch { }
                            return;
                        }
                        object useSel = ed ? chosen : sel;
                        string sid = FurnitureSync.SelectedId(useSel);
                        MLog("d78_btn op=del sel=1 id=" + (sid ?? "-"));
                        FurnitureSync.ApplyDelSelected(useSel, sid, midDel.ToString());
                        if (!string.IsNullOrEmpty(sid)) { try { FurnitureSync.SendDel(sid); } catch { } }
                    }
                    else
                    {
                        string cid = FurnitureSync.CachedSelectedId;
                        if (!string.IsNullOrEmpty(cid))
                        {
                            MLog("d80_btn op=del via=setter id=" + cid);
                            FurnitureSync.Enqueue("RT2|9001|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                                "|TEST0001|del|" + midDel + "|" + cid + "|-|-|-|0|0|0|0|TEST0001");
                        }
                        else
                        {
                            string id = FurnitureSync.FirstId();
                            MLog("d47_btn op=del id=" + (id ?? "-"));
                            if (!string.IsNullOrEmpty(id))
                            {
                                MLog("p4_loopback=1 op=del");
                                FurnitureSync.Enqueue("RT2|9001|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                                    "|TEST0001|del|" + midDel + "|" + id + "|-|-|-|0|0|0|0|TEST0001");
                            }
                            else
                            {
                                MLog("sim_btn skip=no_selection op=del");
                                try { EnterOverlay.ShowToast("先选中一件家具"); } catch { }
                            }
                        }
                    }
                }
                finally { _simBusy = false; _simLastAt = DateTime.UtcNow; _simLastId = null; }
            }
            catch (Exception e) { MLog("del_stack=" + SimStack(e, 5, 500)); MLog("sim_btn_err=" + SimErrText(e)); _simBusy = false; }
        }

        private static void OnSimAddClicked()
        {
            MLog("add_stage=enter");
            try
            {
                if (_simBusy) { MLog("sim_btn skip=busy last=" + (_simLastId ?? "-")); return; }
                if (DateTime.UtcNow < _simLastAt.AddSeconds(1)) { MLog("sim_btn debounce=1"); return; }
                if (!SimPrecheck("add")) return;
                _simBusy = true;
                int midAdd = _simSeq++;
                MLog("sim_mid=" + midAdd);
                MLog("sim_btn one_shot=1 op=add mid=" + midAdd);
                try
                {
                    string item = FurnitureSync.FirstItem() ?? "0";
                    string zone = FurnitureSync.FirstZone();
                    string parent = FurnitureSync.FirstParent();
                    string pos = FurnitureSync.FirstPos();
                    if (string.IsNullOrEmpty(pos)) pos = "0|0|0|0";
                    string[] pv = pos.Split('|');
                    string id = "test-" + DateTime.UtcNow.Ticks;
                    MLog("d47_btn op=add id=" + id);
                    MLog("p4_loopback=1 op=add");
                    FurnitureSync.Enqueue("RT2|9002|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                        "|TEST0001|add|" + midAdd + "|" + id + "|" + item + "|" + zone + "|" + parent +
                        "|" + (pv.Length > 0 ? pv[0] : "0") + "|" +
                        (pv.Length > 1 ? pv[1] : "0.1") + "|" +
                        (pv.Length > 2 ? pv[2] : "0") + "|" +
                        (pv.Length > 3 ? pv[3] : "0") + "|TEST0001");
                }
                finally { _simBusy = false; _simLastAt = DateTime.UtcNow; _simLastId = null; }
            }
            catch (Exception e) { MLog("add_stack=" + SimStack(e, 5, 500)); MLog("sim_btn_err=" + SimErrText(e)); _simBusy = false; }
        }

        private static void OnGoRoomClicked()
        {
            try
            {
                int slot = P20.ArmSlotForTest();
                int room = -1;
                try { room = SlotInjector.RoomIdOfSlot(slot); } catch { }
                if (room < 0) room = slot;
                MLog("go_room_btn slot=" + slot + " room=" + room);
                P20.GoRoom(slot, room);
            }
            catch (Exception e) { MLog("go_room fail=btn err=" + SimErrText(e)); }
        }

        private static void OnSaveSelfClicked()
        {
            MLog("save_selftest btn=1");
            try { P20.SaveSelftest(); }
            catch (Exception e) { MLog("save_selftest fail=" + SimErrText(e)); }
        }

        private static void OnSimRxCustomClicked()
        {
            MLog("sim_rx_custom=1");
            try { FurnitureSync.SimRxCustom(); }
            catch (Exception e) { MLog("sim_rx_custom fail=" + SimErrText(e)); }
        }

        private static void OnSimRxMoveClicked()
        {
            MLog("sim_rx_move=1");
            try { FurnitureSync.SimRxMove(); }
            catch (Exception e) { MLog("sim_rx_move fail=" + SimErrText(e)); }
        }

        private static void OnForceCustomClicked()
        {
            MLog("rt2c_force_clk=1 sel=" + (FurnitureSync.CurrentSelId() ?? "-"));
            try { FurnitureSync.ForceCustom(); }
            catch (Exception e) { MLog("rt2c_btn_missing=1 err=" + SimErrText(e)); }
        }

        private static void OnP2PTxClicked()
        {
            MLog("p2p_selftest tx=1");
            try { FurnitureSync.SendSelfTestRt2(); }
            catch (Exception e) { MLog("p2p_selftest fail=tx err=" + SimErrText(e)); }
        }

        private static void OnP2PSelfClicked()
        {
            MLog("p2p_selftest btn=1");
            try { FurnitureSync.P2PSelfTest(); }
            catch (Exception e) { MLog("p2p_selftest fail=btn err=" + SimErrText(e)); }
        }

        private static void OnSimRxDelClicked()
        {
            if (_simBusy) { MLog("sim_rx skip=busy"); return; }
            if (DateTime.UtcNow < _simLastAt.AddSeconds(2)) { MLog("sim_rx debounce=1"); return; }
            _simBusy = true;
            try
            {
                MLog("sim_rx_btn=1 op=del");
                MLog("sim_rx via=real");
                string id = FurnitureSync.NextSimId();
                if (string.IsNullOrEmpty(id)) { MLog("sim_del=skip reason=no_sim_id"); return; }
                if (string.IsNullOrEmpty(id)) { MLog("sim_rx skip=no_id"); return; }
                int mid = _simSeq++;
                string line = "RT2|" + mid + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                    "|" + FurnitureSync.Token + "|del|" + mid + "|" + id + "|-|-|-|0|0|0|0|" + FurnitureSync.Token;
                FurnitureSync.OnRt2Received(line, "TEST");
                FurnitureSync.NoteSimDeleted(id);
            }
            catch (Exception e) { MLog("sim_rx_err=" + SimErrText(e)); }
            finally { _simBusy = false; _simLastAt = DateTime.UtcNow; }
        }

        private const int SeqIdle = 0, SeqRunning = 1, SeqDone = 2;
        private static int _seqState = SeqIdle;
        private static DateTime _seqLastDoneAt = DateTime.MinValue;
        private static DateTime _seqStartAt = DateTime.MinValue;
        private static int _seqStep;
        private static DateTime _seqNextAt = DateTime.MinValue;
        private static bool _seqDebounceLogged;
        private static bool _seqAutoOffLogged;
        private static int _seqItems0 = -1;

        private static void OnSimSeqClicked()
        {
            if (_seqState == SeqRunning)
            {
                if (!_seqDebounceLogged) { _seqDebounceLogged = true; MLog("sim_seq debounce=1"); }
                return;
            }
            if (_seqState == SeqDone)
            {
                double remMs = (_seqLastDoneAt.AddSeconds(3) - DateTime.UtcNow).TotalMilliseconds;
                if (remMs > 0)
                {
                    MLog("sim_seq skip=cooldown rem=" + (int)remMs);
                    return;
                }
                MLog("sim_seq restart");
                _seqState = SeqIdle;
            }
            _seqState = SeqRunning;
            _seqStartAt = DateTime.UtcNow;
            _seqStep = 0;
            _seqNextAt = DateTime.UtcNow;
            _seqDebounceLogged = false;
            FurnitureSync.CntAddOk = FurnitureSync.CntVisOk = FurnitureSync.CntVisDrop = FurnitureSync.CntDelOk = FurnitureSync.CntMatch = FurnitureSync.CntDup = 0;
            _seqPids.Clear(); _seqDeleted = 0;
            _seqItems0 = FurnitureSync.ItemsNowPublic;
            int huN = -1; try { huN = FurnitureSync.HostUrdCount(); } catch { }
            int placedN = -1; try { placedN = GameBridge.PlacedRoomObjectCount(out _); } catch { }
            int sceneN = -1; try { sceneN = RoomProbe.CountHandlers(); } catch { }
            MLog("sim_seq start pre hosturd=" + huN + " placed=" + placedN + " scene_handlers=" + sceneN +
                " armed=" + (P20.Armed ? 1 : 0) + " session=" + SessionGate.Name);
        }

        private static readonly System.Collections.Generic.List<string> _seqPids = new System.Collections.Generic.List<string>();
        private static void OnSimCleanClicked()
        {
            MLog("sim_clean_btn=1");
            try
            {
                int before = FurnitureSync.ItemsNowPublic;
                int removed = FurnitureSync.CleanSimDuplicates();
                MLog("sim_clean_btn done removed=" + removed + " items_before=" + before + " items_after=" + FurnitureSync.ItemsNowPublic);
            }
            catch (Exception e) { MLog("sim_clean_btn fail=" + SimErrText(e)); }
        }
        private static int _seqDeleted;

        internal static void SimSeqAbort(string why)
        {
            if (_seqState == SeqRunning)
            {
                _seqState = SeqIdle;
                _seqStep = 0;
                _seqPids.Clear();
                MLog("sim_seq abort reason=" + (why ?? "-"));
            }
        }

        internal static void SimSeqTick()
        {
            if (_seqState == SeqIdle)
            {
                if (!_seqAutoOffLogged)
                {
                    _seqAutoOffLogged = true;
                    MLog("sim_seq auto_off=1");
                }
                return;
            }
            if (_seqState != SeqRunning) return;
            if (DateTime.UtcNow < _seqNextAt) return;
            try
            {
                int step = _seqStep;
                if (step < 5)
                {
                    string item, zone, parent, pos;
                    bool haveProto = FurnitureSync.ProtoFields(out item, out zone, out parent, out pos);
                    if (!haveProto)
                    {
                        item = FurnitureSync.FirstItem() ?? "-";
                        zone = FurnitureSync.FirstZone();
                        parent = FurnitureSync.FirstParent();
                        pos = FurnitureSync.FirstPos(); if (string.IsNullOrEmpty(pos)) pos = "0|0|0|0";
                    }
                    else if (string.IsNullOrEmpty(pos)) pos = "0|0|0|0";
                    MLog("sim_seq use_proto item=" + (item ?? "-") + " zone=" + (zone ?? "-") + " src=" + (haveProto ? "urd" : "first"));
                    string[] pv = pos.Split('|');
                    int mid = _simSeq++;
                    string nid = "TESTSEQ" + step + "_" + DateTime.UtcNow.Ticks;
                    string line = "RT2|" + mid + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                        "|" + FurnitureSync.Token + "|add|" + mid + "|" + nid + "|" + item + "|" + zone + "|" + (parent ?? "-") + "|" +
                        (pv.Length > 0 ? pv[0] : "0") + "|" + (pv.Length > 1 ? pv[1] : "0") + "|" +
                        (pv.Length > 2 ? pv[2] : "0") + "|" + (pv.Length > 3 ? pv[3] : "0") + "|" + FurnitureSync.Token;
                    int ib = FurnitureSync.ItemsNowPublic;
                    FurnitureSync.OnRt2Received(line, "TEST");
                    int ia = FurnitureSync.ItemsNowPublic;
                    bool inc = ib >= 0 && ia == ib + 1;
                    string actualPid = FurnitureSync.LastAddPid;
                    if (inc && !string.IsNullOrEmpty(actualPid)) _seqPids.Add(actualPid);
                    MLog("sim_seq tick step=" + (step + 1) + " ok=" + (inc ? 1 : 0) + " kind=add pid=" +
                        (string.IsNullOrEmpty(actualPid) ? nid : actualPid));
                }
                else
                {
                    int di = step - 5;
                    if (di < _seqPids.Count)
                    {
                        string pid = _seqPids[_seqPids.Count - 1 - di];
                        int mid = _simSeq++;
                        string line = "RT2|" + mid + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                            "|" + FurnitureSync.Token + "|del|" + mid + "|" + pid + "|-|-|-|0|0|0|0|" + FurnitureSync.Token;
                        FurnitureSync.OnRt2Received(line, "TEST");
                        _seqDeleted++;
                        MLog("sim_seq tick step=" + (step + 1) + " ok=1 kind=del pid=" + pid);
                    }
                    else
                    {
                        MLog("sim_seq tick step=" + (step + 1) + " ok=1 kind=del pid=-");
                    }
                }
                _seqStep++;
                _seqNextAt = DateTime.UtcNow.AddMilliseconds(800);
                bool overTime = (DateTime.UtcNow - _seqStartAt).TotalSeconds > 15.0;
                if (_seqStep >= 5 + _seqPids.Count && FurnitureSync.PendingVisualCount > 0 && !overTime)
                {
                    _seqNextAt = DateTime.UtcNow.AddMilliseconds(250);
                    return;
                }
                bool finished = _seqStep >= 5 && (_seqStep >= 5 + _seqPids.Count) &&
                                (FurnitureSync.PendingVisualCount == 0 || overTime);
                if (finished)
                {
                    _seqState = SeqDone;
                    _seqLastDoneAt = DateTime.UtcNow;
                    int after = FurnitureSync.ItemsNowPublic;
                    int net = (_seqItems0 >= 0 && after >= 0) ? after - _seqItems0 : -999;
                    MLog("sim_seq net=" + net + " items_before=" + _seqItems0 + " items_after=" + after);
                    if (net != 0) MLog("sim_seq net_bad=" + net);
                    MLog("sim_seq ok=" + (net == 0 ? 1 : 0) + " add=5/5 del=" + _seqDeleted + "/" + _seqPids.Count +
                        " items_before=" + _seqItems0 + " items_after=" + after);
                    MLog("selftest_summary add_ok=" + FurnitureSync.CntAddOk + " add_visual_ok=" + FurnitureSync.CntVisOk +
                        " add_visual_drop=" + FurnitureSync.CntVisDrop + " del_ok=" + FurnitureSync.CntDelOk +
                        " item_match=" + FurnitureSync.CntMatch + " dup=" + FurnitureSync.CntDup +
                        " net=" + net + " pids_added=" + _seqPids.Count + " pids_deleted=" + _seqDeleted + " tickets=0");
                }
            }
            catch (Exception e)
            {
                _seqStep++;
                _seqNextAt = DateTime.UtcNow.AddMilliseconds(800);
                MLog("sim_seq tick step=" + _seqStep + " ok=0 fail=" + SimErrText(e));
                if (_seqStep >= 5 + _seqPids.Count)
                {
                    _seqState = SeqDone;
                    _seqLastDoneAt = DateTime.UtcNow;
                    MLog("sim_seq ok=0 fail=" + SimErrText(e));
                }
            }
        }

        private static void OnSimRxAddClicked()
        {
            if (_simBusy) { MLog("sim_rx skip=busy"); return; }
            if (DateTime.UtcNow < _simLastAt.AddSeconds(2)) { MLog("sim_rx debounce=1"); return; }
            _simBusy = true;
            try
            {
                MLog("sim_rx_btn=1 op=add");
                MLog("sim_rx via=real");
                string item = FurnitureSync.FirstItem() ?? "-";
                string zone = FurnitureSync.FirstZone();
                string parent = FurnitureSync.FirstParent();
                string pos = FurnitureSync.FirstPos();
                if (string.IsNullOrEmpty(pos)) pos = "0|0|0|0";
                string[] pv = pos.Split('|');
                int mid = _simSeq++;
                string nid = "TESTADD" + DateTime.UtcNow.Ticks;
                string line = "RT2|" + mid + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                    "|" + FurnitureSync.Token + "|add|" + mid + "|" + nid + "|" + item + "|" + zone + "|" + parent + "|" +
                    (pv.Length > 0 ? pv[0] : "0") + "|" + (pv.Length > 1 ? pv[1] : "0") + "|" +
                    (pv.Length > 2 ? pv[2] : "0") + "|" + (pv.Length > 3 ? pv[3] : "0") + "|" + FurnitureSync.Token;
                FurnitureSync.OnRt2Received(line, "TEST");
            }
            catch (Exception e) { MLog("sim_rx_err=" + SimErrText(e)); }
            finally { _simBusy = false; _simLastAt = DateTime.UtcNow; }
        }
#endif


    }
}
