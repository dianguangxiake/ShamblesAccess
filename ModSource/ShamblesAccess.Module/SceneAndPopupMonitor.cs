using ShamblesAccess.Contracts;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

internal sealed class SceneAndPopupMonitor
{
    private readonly IModHost _host;
    private readonly FocusNavigator _navigator;
    private StoryAndExplorationHandler? _story;
    private BattleHandler? _battle;
    private GenerationAndMaintenanceHandler? _genMaint;
    private MetaMenusAndMapHandler? _meta;
    private TutorialAndOverlayHandler? _overlays;

    private string _lastSceneName = string.Empty;
    private string _lastLoadingStageText = string.Empty;
    private bool _lastLoadingReady;
    private DateTime _loadingSceneEnteredAtUtc = DateTime.MinValue;
    private DateTime _nextLoadingPollAtUtc = DateTime.MinValue;
    private string _lastSpokenScreenKey = string.Empty;
    private DateTime _pendingReadScreenAtUtc = DateTime.MinValue;
    private string _lastHelpPopupText = string.Empty;

    private string _pendingPopupHint = string.Empty;
    private GameObject? _pendingPopupRoot;
    private bool _pendingPopupInterrupt = true;
    private int _pendingPopupRetries;
    private DateTime _pendingPopupOpenAtUtc = DateTime.MinValue;

    private DateTime _sceneEnteredAtUtc = DateTime.MinValue;
    private bool _dlcPostSettleRescanDone = true;
    private bool _dlcTermsOpen;
    private bool _dlcAgreeOpen;
    private DateTime _nextDlcModalPollAtUtc = DateTime.MinValue;
    private DateTime _dlcSteamPurchasePendingAtUtc = DateTime.MinValue;

    internal bool IsWithinDlcShopSettleWindow =>
        _lastSceneName == "DlcShop" &&
        _sceneEnteredAtUtc != DateTime.MinValue &&
        (DateTime.UtcNow - _sceneEnteredAtUtc).TotalMilliseconds < 680.0;

    internal void NotifyDlcSteamPurchaseStarted()
    {
        if (_lastSceneName == "DlcShop")
            _dlcSteamPurchasePendingAtUtc = DateTime.UtcNow.AddMilliseconds(180);
    }

    public SceneAndPopupMonitor(IModHost host, FocusNavigator navigator)
    {
        _host = host;
        _navigator = navigator;
    }

    public void AttachHandlers(
        StoryAndExplorationHandler story,
        BattleHandler battle,
        GenerationAndMaintenanceHandler genMaint,
        MetaMenusAndMapHandler meta,
        TutorialAndOverlayHandler overlays)
    {
        _story = story;
        _battle = battle;
        _genMaint = genMaint;
        _meta = meta;
        _overlays = overlays;
    }

    public void OnInitialize()
    {
        string scene = SceneManager.GetActiveScene().name ?? string.Empty;
        _lastSceneName = scene;
        if (!string.IsNullOrEmpty(scene))
        {
            if (scene == "LoadingScene")
            {
                _loadingSceneEnteredAtUtc = DateTime.UtcNow;
                _lastLoadingReady = false;
            }
            _host.LogInfo($"Attached inside active scene: {scene}");
            _navigator.ScheduleRescan(100);
        }
    }

    public void OnUpdate()
    {
        string currentScene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (!string.IsNullOrEmpty(currentScene) && currentScene != _lastSceneName)
        {
            _lastSceneName = currentScene;
            if (currentScene == "LoadingScene")
            {
                _loadingSceneEnteredAtUtc = DateTime.UtcNow;
                _lastLoadingReady = false;
                _lastLoadingStageText = string.Empty;
            }
            _pendingPopupOpenAtUtc = DateTime.MinValue;
            _pendingPopupRoot = null;
            _pendingPopupRetries = 0;
            _sceneEnteredAtUtc = DateTime.UtcNow;
            _dlcPostSettleRescanDone = currentScene != "DlcShop";
            _dlcTermsOpen = false;
            _dlcAgreeOpen = false;
            _nextDlcModalPollAtUtc = DateTime.MinValue;
            _dlcSteamPurchasePendingAtUtc = DateTime.MinValue;
            _story?.ResetTurnHistory();
            _battle?.ResetState();
            _meta?.ResetEndingState();
            GenerationAndMaintenanceHandler.InvalidateEquipmentCache();
            RichTextCleaner.InvalidatePlayerNameCache();
            string localizedScene = GameLocale.SceneName(currentScene);
            _host.SendEvent("scene_changed", new { scene = currentScene, label = localizedScene });
            _host.Speak(GameLocale.FmtMsg("enter_scene_fmt", new { scene = localizedScene }), interrupt: true, channel: "scene");
            if (currentScene == "DlcShop")
            {
                _navigator.ScheduleRescan(480);
                ScheduleScreenSummary(920);
            }
            else
            {
                _navigator.ScheduleRescan(320);
                ScheduleScreenSummary(480);
            }
        }

        if (_lastSceneName == "LoadingScene" && DateTime.UtcNow >= _nextLoadingPollAtUtc)
        {
            _nextLoadingPollAtUtc = DateTime.UtcNow.AddMilliseconds(200);
            PollLoadingScene();
        }

        if (_lastSceneName == "DlcShop")
        {
            if (!_dlcPostSettleRescanDone && !IsWithinDlcShopSettleWindow)
            {
                _dlcPostSettleRescanDone = true;
                _navigator.ScheduleRescan(120);
            }

            if (DateTime.UtcNow >= _nextDlcModalPollAtUtc)
            {
                _nextDlcModalPollAtUtc = DateTime.UtcNow.AddMilliseconds(100);
                PollDlcShopModals();
            }

            if (_dlcSteamPurchasePendingAtUtc != DateTime.MinValue && DateTime.UtcNow >= _dlcSteamPurchasePendingAtUtc)
            {
                _dlcSteamPurchasePendingAtUtc = DateTime.MinValue;
                CheckAndSpeakSteamOverlayOpening();
            }
        }

        if (_pendingPopupOpenAtUtc != DateTime.MinValue && DateTime.UtcNow >= _pendingPopupOpenAtUtc)
        {
            _pendingPopupOpenAtUtc = DateTime.MinValue;
            EmitPendingPopupOpen();
        }

        if (_pendingReadScreenAtUtc != DateTime.MinValue && DateTime.UtcNow >= _pendingReadScreenAtUtc)
        {
            _pendingReadScreenAtUtc = DateTime.MinValue;
            AnnounceScreenAndFocus(onlyIfChanged: true);
        }
    }

    private void PollLoadingScene()
    {
        try
        {
            var mgr = UnityEngine.Object.FindObjectOfType<LoadingSceneManager>();
            if (mgr == null || mgr.gameStartButton == null)
                return;

            bool ready = mgr.gameStartButton.gameObject.activeInHierarchy && mgr.gameStartButton.IsInteractable();
            if (ready && !_lastLoadingReady)
            {
                _lastLoadingReady = true;
                OnLoadingStageUpdated(mgr);
                return;
            }

            if (!ready && _loadingSceneEnteredAtUtc != DateTime.MinValue &&
                (DateTime.UtcNow - _loadingSceneEnteredAtUtc).TotalSeconds >= 8.0)
            {
                _host.LogWarning("[LoadingWatchdog] LoadingScene exceeded 8s without enabling gameStartButton; forcing completion to END.");
                _lastLoadingReady = true;
                mgr.gameStartButton.interactable = true;
                if (mgr.titleCG != null)
                    mgr.titleCG.alpha = 1f;
                mgr.SetStage(ENUM_LOADING_PROGRESS.END);
                OnLoadingStageUpdated(mgr);
            }
        }
        catch (Exception ex)
        {
            _host.LogWarning($"PollLoadingScene error: {ex.Message}");
        }
    }

    public void OnLoadingStageUpdated(LoadingSceneManager mgr)
    {
        try
        {
            bool ready = mgr.gameStartButton != null &&
                         mgr.gameStartButton.gameObject.activeInHierarchy &&
                         mgr.gameStartButton.IsInteractable();
            if (ready)
                _lastLoadingReady = true;

            string stageText = ready
                ? GameLocale.LoadingReadyText(mgr)
                : RichTextCleaner.Clean(mgr.loadingText != null ? mgr.loadingText.text : null, resolvePlayerName: false);

            if (!string.IsNullOrWhiteSpace(stageText) && stageText != _lastLoadingStageText)
            {
                _lastLoadingStageText = stageText;
                if (ready)
                {
                    _host.Speak(GameLocale.FmtMsg("loading_ready_fmt", new { text = stageText }), interrupt: true, channel: "scene");
                    _navigator.ScheduleRescan(80, FocusKind.LoadingStart);
                    ScheduleScreenSummary(220);
                }
                else
                {
                    _host.Speak(GameLocale.FmtMsg("loading_stage_fmt", new { text = stageText }), interrupt: false, channel: "scene");
                    _navigator.ScheduleRescan(150, FocusKind.LoadingStart);
                }
            }
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnLoadingStageUpdated error: {ex.Message}");
        }
    }

    public void OnPopupOpened(string popupHint, GameObject? rootGo = null, bool interrupt = true)
    {
        if (string.Equals(popupHint, nameof(UnlockContentsPopupObject), StringComparison.Ordinal))
            _dlcSteamPurchasePendingAtUtc = DateTime.MinValue;

        FocusNavigator.NotifyGamePopupChangedFrame();
        _navigator.ScheduleRescan(200);
        // Preserve a more specific handler hint queued in the same settle window (e.g. OptionPopup over generic IPopup).
        bool keepExistingHint = _pendingPopupOpenAtUtc != DateTime.MinValue &&
                                !string.IsNullOrWhiteSpace(_pendingPopupHint) &&
                                IsGenericPopupHint(popupHint);
        if (!keepExistingHint)
            _pendingPopupHint = popupHint;
        if (rootGo != null)
            _pendingPopupRoot = rootGo;
        _pendingPopupInterrupt = interrupt;
        _pendingPopupRetries = 0;
        _pendingPopupOpenAtUtc = DateTime.UtcNow.AddMilliseconds(70);
    }

    private void EmitPendingPopupOpen()
    {
        var rootGo = _pendingPopupRoot;
        string rawHint = _pendingPopupHint;
        bool interrupt = _pendingPopupInterrupt;
        int retries = _pendingPopupRetries;
        _pendingPopupRoot = null;
        _pendingPopupHint = string.Empty;
        _pendingPopupRetries = 0;

        if (rootGo != null && !rootGo.activeInHierarchy)
            return;

        bool visible = rootGo == null || FocusNavigator.IsStrictlyVisible(rootGo.transform);
        string body = (rootGo != null && visible) ? CollectPopupTexts(rootGo) : string.Empty;
        if (rootGo != null && (!visible || string.IsNullOrWhiteSpace(body)) && retries < 2)
        {
            _pendingPopupRoot = rootGo;
            _pendingPopupHint = rawHint;
            _pendingPopupInterrupt = interrupt;
            _pendingPopupRetries = retries + 1;
            _pendingPopupOpenAtUtc = DateTime.UtcNow.AddMilliseconds(90);
            return;
        }

        // If a transient template/pre-warm popup remained collapsed/invisible after retries, ignore silently.
        if (rootGo != null && !visible)
            return;

        string resolvedHint = ResolvePopupHint(rawHint, rootGo);
        string hint = GameLocale.PopupName(resolvedHint);
        string msg = string.IsNullOrWhiteSpace(body)
            ? GameLocale.FmtMsg("popup_open_no_body_fmt", new { hint })
            : GameLocale.FmtMsg("popup_open_body_fmt", new { hint, body });
        _host.Speak(msg, interrupt: interrupt, channel: "popup");
    }

    private static bool IsGenericPopupHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return true;
        return string.Equals(hint, "IPopup", StringComparison.Ordinal) ||
               string.Equals(hint, nameof(PopupClose), StringComparison.Ordinal) ||
               string.Equals(hint, nameof(PopupObject), StringComparison.Ordinal) ||
               string.Equals(hint, nameof(CloseAnimationPopup), StringComparison.Ordinal);
    }

    internal static string ResolvePopupHint(string rawHint, GameObject? rootGo)
    {
        if (rootGo == null || !IsGenericPopupHint(rawHint))
            return rawHint;

        return MatchPopupHint(rootGo, includeInactiveChildren: false)
            ?? MatchPopupHint(rootGo, includeInactiveChildren: true)
            ?? (!string.IsNullOrWhiteSpace(rootGo.name) ? rootGo.name : rawHint);
    }

    private static string? MatchPopupHint(GameObject rootGo, bool includeInactiveChildren)
    {
        bool HasComp<T>() where T : Component =>
            rootGo.GetComponent<T>() != null ||
            rootGo.GetComponentInChildren<T>(includeInactiveChildren) != null ||
            rootGo.GetComponentInParent<T>() != null;

        if (HasComp<OptionSceneRouter>() || HasComp<OptionPopup>()) return nameof(OptionPopup);
        if (HasComp<UIBarCharacterInfoUIController>() || HasComp<UIBarCharacterInfoDataController>())
            return nameof(UIBarCharacterInfoUIController);
        if (HasComp<DlcDescriptionPopup>()) return nameof(DlcDescriptionPopup);
        if (HasComp<DlcPopupPanel>()) return nameof(DlcPopupPanel);
        if (HasComp<ReloadWarningPopup>()) return nameof(ReloadWarningPopup);
        if (HasComp<RestartWarningPopup>()) return nameof(RestartWarningPopup);
        if (HasComp<RestartAskPopup>()) return nameof(RestartAskPopup);
        if (HasComp<ResetGameDataPopup>()) return nameof(ResetGameDataPopup);
        if (HasComp<AlertPopup>()) return nameof(AlertPopup);
        if (HasComp<ErrorPopupController>()) return nameof(ErrorPopupController);
        if (HasComp<ButtonPopup>()) return nameof(ButtonPopup);
        if (HasComp<BattleCardListPopup>()) return nameof(BattleCardListPopup);
        if (HasComp<BattleEquipmentPopup>()) return nameof(BattleEquipmentPopup);
        if (HasComp<DifficultyPopup>()) return nameof(DifficultyPopup);
        if (HasComp<StartingEquipmentPopup>()) return nameof(StartingEquipmentPopup);
        if (HasComp<InsideAreaRewardPopupController>()) return nameof(InsideAreaRewardPopupController);
        if (HasComp<InsideAreaShopController>()) return nameof(InsideAreaShopController);
        if (HasComp<InsideAreaDeleteCardPopup>()) return nameof(InsideAreaDeleteCardPopup);
        if (HasComp<AchieveCardLayerController>()) return nameof(AchieveCardLayerController);
        if (HasComp<ExplorerInfoLoader>()) return nameof(ExplorerInfoLoader);
        if (HasComp<ExplorerDirectoryLoader>()) return nameof(ExplorerDirectoryLoader);
        if (HasComp<SelectedStarterPackLoader>()) return nameof(SelectedStarterPackLoader);
        if (HasComp<EquipmentPopupObject>()) return nameof(EquipmentPopupObject);
        if (HasComp<SkillPopupObject>()) return nameof(SkillPopupObject);
        if (HasComp<AchievementShopPortraitPopup>()) return nameof(AchievementShopPortraitPopup);
        if (HasComp<AchievementShopSkillPopup>()) return nameof(AchievementShopSkillPopup);
        if (HasComp<AchievementShopStarterPackPopup>()) return nameof(AchievementShopStarterPackPopup);
        if (HasComp<AchievementShopEquipmentPopup>()) return nameof(AchievementShopEquipmentPopup);
        if (HasComp<InteratableSelection_100001_BunkerPanel>()) return nameof(InteratableSelection_100001_BunkerPanel);
        if (HasComp<BattleBuffPopup>()) return nameof(BattleBuffPopup);
        if (HasComp<BattleCurseDescriptionPopup>()) return nameof(BattleCurseDescriptionPopup);
        if (HasComp<BattleDescriptionPopup>()) return nameof(BattleDescriptionPopup);
        if (HasComp<AreaSelectionPopup>()) return nameof(AreaSelectionPopup);
        if (HasComp<GenerationPortraitPopup>()) return nameof(GenerationPortraitPopup);
        if (HasComp<UnlockContentsPopupObject>() || HasComp<UnlockContentsPopupManager>())
            return nameof(UnlockContentsPopupObject);
        if (HasComp<DlcShopItemPopup>()) return nameof(DlcShopItemPopup);
        if (HasComp<InsideAreaCharacterInfoController>() || HasComp<InsideAreaCharacterInfoDataController>())
            return nameof(InsideAreaCharacterInfoController);
        if (HasComp<InsideAreaEquipmentInfoController>()) return nameof(InsideAreaEquipmentInfoController);
        if (HasComp<InsideAreaInfoCardPopupObject>()) return nameof(InsideAreaInfoCardPopupObject);
        if (HasComp<MaintenanceChangeStatusCautionPopupText>()) return nameof(MaintenanceChangeStatusCautionPopupText);
        if (HasComp<DataCollectingWarningPopup>()) return nameof(DataCollectingWarningPopup);
        if (HasComp<JPWarningPopup>()) return nameof(JPWarningPopup);
        if (HasComp<LocalePopup>()) return nameof(LocalePopup);
        if (HasComp<DescribePopup>()) return nameof(DescribePopup);

        return null;
    }

    public void OnPopupClosed()
    {
        FocusNavigator.NotifyGamePopupChangedFrame();
        _navigator.ScheduleRescan(200);
        if (_pendingPopupOpenAtUtc != DateTime.MinValue)
        {
            // Opened and closed within settle window (e.g., scene init pre-warming); suppress both open and close noise.
            _pendingPopupOpenAtUtc = DateTime.MinValue;
            _pendingPopupRoot = null;
            _pendingPopupHint = string.Empty;
            _pendingPopupRetries = 0;
            return;
        }

        _host.Speak(GameLocale.Msg("popup_closed"), interrupt: true, channel: "popup");
        ScheduleScreenSummary(280);
    }

    public void OnDifficultyHelpOpened(DifficultyPopupButtonHelpPopup help)
    {
        try
        {
            string t = RichTextCleaner.Clean(help.titleText?.text);
            string d = RichTextCleaner.Clean(help.descText?.text);
            string msg = string.Join("：", new[] { t, d }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrWhiteSpace(msg) && msg != _lastHelpPopupText)
            {
                _lastHelpPopupText = msg;
                _host.Speak(msg, interrupt: true, channel: "focus");
            }
        }
        catch { }
    }

    public void OnOptionTabOrSettingChanged(string feedback)
    {
        if (!string.IsNullOrWhiteSpace(feedback))
            _host.Speak(feedback, interrupt: true, channel: "action");
        _navigator.ScheduleRescan(180);
    }

    public void ScheduleScreenSummary(int delayMs = 300)
    {
        var t = DateTime.UtcNow.AddMilliseconds(delayMs);
        if (t > _pendingReadScreenAtUtc)
            _pendingReadScreenAtUtc = t;
    }

    public void ReadFullCurrentScreen()
    {
        string sceneLabel = GameLocale.SceneName(_lastSceneName);
        string summary = _navigator.GetCurrentSummary();
        string body = _lastSceneName == "DlcShop" ? string.Empty : CollectVisibleNonButtonTexts();

        var parts = new List<string> { GameLocale.FmtMsg("screen_header_fmt", new { scene = sceneLabel }) };
        if (_lastSceneName == "InsideArea" && _story != null && _story.IsInsideAreaShopTopModal())
        {
            string shopSummary = _story.BuildActiveShopSummary();
            if (!string.IsNullOrWhiteSpace(shopSummary))
                parts.Add(shopSummary);
            parts.Add(summary);
            _host.Speak(string.Join("，", parts), interrupt: true, channel: "screen");
            return;
        }
        if (_lastSceneName == "Battle" && _battle != null)
        {
            string bStat = _battle.BuildBattlePlayerSummary();
            string eStat = _battle.BuildEnemiesOverview();
            if (!string.IsNullOrWhiteSpace(bStat)) parts.Add(bStat);
            if (!string.IsNullOrWhiteSpace(eStat)) parts.Add(GameLocale.FmtMsg("enemy_prefix_fmt", new { detail = eStat }));
        }
        else if (!string.IsNullOrWhiteSpace(body))
        {
            parts.Add(body);
        }
        else if (_lastSceneName == "InsideArea" && _story != null && !string.IsNullOrWhiteSpace(_story.LatestStorySentence))
        {
            parts.Add(GameLocale.FmtMsg("current_story_fmt", new { text = _story.LatestStorySentence }));
        }

        string overlay = _overlays != null ? _overlays.BuildOverlaySummary() : string.Empty;
        if (!string.IsNullOrWhiteSpace(overlay) && !body.Contains(overlay, StringComparison.Ordinal))
            parts.Add(overlay);

        string extra = string.Empty;
        if (_genMaint != null)
            extra = _genMaint.BuildMaintenanceOrGenerationSummary();
        if (string.IsNullOrWhiteSpace(extra) && _meta != null)
            extra = _meta.BuildMetaOrEndingSummary(_lastSceneName);
        if (!string.IsNullOrWhiteSpace(extra) && !body.Contains(extra, StringComparison.Ordinal))
            parts.Add(extra);

        parts.Add(summary);
        _host.Speak(string.Join("，", parts), interrupt: true, channel: "screen");
    }

    public void ReadScreenPromptTextsOnly()
    {
        string overlay = _overlays != null ? _overlays.BuildOverlaySummary() : string.Empty;
        if (!string.IsNullOrWhiteSpace(overlay))
        {
            _host.Speak(overlay, interrupt: true, channel: "screen");
            return;
        }

        if (_lastSceneName == "InsideArea" && _story != null && _story.IsInsideAreaShopTopModal())
        {
            string shopSummary = _story.BuildActiveShopSummary();
            if (!string.IsNullOrWhiteSpace(shopSummary))
            {
                _host.Speak(shopSummary, interrupt: true, channel: "screen");
                return;
            }
        }

        if (_lastSceneName == "InsideArea" && _story != null && !string.IsNullOrWhiteSpace(_story.LatestStorySentence))
        {
            _host.Speak(_story.LatestStorySentence, interrupt: true, channel: "screen");
            return;
        }

        string meta = _meta != null ? _meta.BuildMetaOrEndingSummary(_lastSceneName) : string.Empty;
        if (!string.IsNullOrWhiteSpace(meta))
        {
            _host.Speak(meta, interrupt: true, channel: "screen");
            return;
        }

        string body = CollectVisibleNonButtonTexts();
        _host.Speak(string.IsNullOrWhiteSpace(body) ? GameLocale.Msg("no_extra_prompt") : body, interrupt: true, channel: "screen");
    }

    public void ReadPlayerStatusSummary()
    {
        if (_lastSceneName == "Battle" && _battle != null)
        {
            string bSum = _battle.BuildBattlePlayerSummary();
            if (!string.IsNullOrWhiteSpace(bSum))
            {
                _host.Speak(bSum, interrupt: true, channel: "status");
                return;
            }
        }

        if (_story != null)
            _host.Speak(_story.BuildPlayerStatusSummary(), interrupt: true, channel: "status");
    }

    public void ReadEnemiesOrContextOverview()
    {
        string overlay = _overlays != null ? _overlays.BuildOverlaySummary() : string.Empty;
        if (!string.IsNullOrWhiteSpace(overlay))
        {
            _host.Speak(overlay, interrupt: true, channel: "status");
            return;
        }

        if (_lastSceneName == "Battle" && _battle != null)
        {
            _host.Speak(_battle.BuildEnemiesOverview(), interrupt: true, channel: "status");
            return;
        }

        string genOrMaint = _genMaint != null ? _genMaint.BuildMaintenanceOrGenerationSummary() : string.Empty;
        if (!string.IsNullOrWhiteSpace(genOrMaint))
        {
            _host.Speak(genOrMaint, interrupt: true, channel: "status");
            return;
        }

        string meta = _meta != null ? _meta.BuildMetaOrEndingSummary(_lastSceneName) : string.Empty;
        if (!string.IsNullOrWhiteSpace(meta))
        {
            _host.Speak(meta, interrupt: true, channel: "status");
            return;
        }

        ReadFullCurrentScreen();
    }

    public void ReadSkillsAndEquipmentMetrics()
    {
        if (_story == null) return;
        string skills = _story.BuildSkillsMetric();
        string equip = _story.BuildEquipmentMetric();
        string combined = string.Join("。", new[] { skills, equip }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(combined))
            _host.Speak(combined, interrupt: true, channel: "status");
    }

    public void ReadDeckAndPilesMetrics()
    {
        if (_lastSceneName == "Battle" && _battle != null)
        {
            string bPiles = _battle.BuildBattlePilesMetric();
            if (!string.IsNullOrWhiteSpace(bPiles))
            {
                _host.Speak(bPiles, interrupt: true, channel: "status");
                return;
            }
        }

        if (_story != null)
            _host.Speak(_story.BuildPilesMetric(), interrupt: true, channel: "status");
    }

    public void ReadAttributesBuffsCursesAndReputationMetrics()
    {
        if (_story == null) return;
        var parts = new List<string>();
        string attrs = _story.BuildAttributesMetric();
        if (!string.IsNullOrWhiteSpace(attrs)) parts.Add(attrs);

        if (_lastSceneName == "Battle" && _battle != null)
        {
            string bc = _battle.BuildBattleBuffsAndCursesMetric();
            if (!string.IsNullOrWhiteSpace(bc)) parts.Add(bc);
        }

        string rep = _story.BuildReputationMetric();
        if (!string.IsNullOrWhiteSpace(rep)) parts.Add(rep);

        if (parts.Count > 0)
            _host.Speak(string.Join("。", parts), interrupt: true, channel: "status");
    }

    public void ReadStatisticsAndCollectionMetrics()
    {
        if (_story != null)
            _host.Speak(_story.BuildStatisticsAndCollectionMetric(), interrupt: true, channel: "status");
    }

    public void ReadHotkeyHelp()
    {
        _host.Speak(GameLocale.Msg("metric_hotkey_help"), interrupt: true, channel: "system");
    }

    public void ReadMetric1_Vitals()
    {
        if (_lastSceneName == "Battle" && _battle != null)
        {
            string bv = _battle.BuildBattleVitalsMetric();
            if (!string.IsNullOrWhiteSpace(bv))
            {
                _host.Speak(bv, interrupt: true, channel: "status");
                return;
            }
        }
        if (_story != null)
            _host.Speak(_story.BuildVitalsMetric(), interrupt: true, channel: "status");
    }

    public void ReadMetric2_Resources()
    {
        if (_story != null)
            _host.Speak(_story.BuildResourcesMetric(), interrupt: true, channel: "status");
    }

    public void ReadMetric3_Attributes()
    {
        if (_story != null)
            _host.Speak(_story.BuildAttributesMetric(), interrupt: true, channel: "status");
    }

    public void ReadMetric4_BuffsAndCurses()
    {
        if (_battle != null && BattleManager.Instance != null)
        {
            _host.Speak(_battle.BuildBattleBuffsAndCursesMetric(), interrupt: true, channel: "status");
            return;
        }
        _host.Speak(GameLocale.Msg("metric_buffs_curses_none"), interrupt: true, channel: "status");
    }

    public void ReadMetric5_EnemiesOrAreaHints()
    {
        ReadEnemiesOrContextOverview();
    }

    public void ReadMetric6_Skills()
    {
        if (_story != null)
            _host.Speak(_story.BuildSkillsMetric(), interrupt: true, channel: "status");
    }

    public void ReadMetric7_Equipment()
    {
        if (_story != null)
            _host.Speak(_story.BuildEquipmentMetric(), interrupt: true, channel: "status");
    }

    public void ReadMetric8_DeckAndPiles()
    {
        ReadDeckAndPilesMetrics();
    }

    public void ReadMetric9_Reputations()
    {
        if (_story != null)
            _host.Speak(_story.BuildReputationMetric(), interrupt: true, channel: "status");
    }

    public void ReadMetric0_StatsAndCollection()
    {
        ReadStatisticsAndCollectionMetrics();
    }

    private void AnnounceScreenAndFocus(bool onlyIfChanged)
    {
        string summary = _navigator.GetCurrentSummary();
        string key = $"{_lastSceneName}|{summary}";
        if (onlyIfChanged && key == _lastSpokenScreenKey)
            return;

        _lastSpokenScreenKey = key;
        if (_navigator.ItemCount > 0)
            _host.Speak(summary, interrupt: false, channel: "focus");
    }

    private static bool ShouldIncludePopupText(Transform textTransform, int rootId)
    {
        if (!IsTextAncestorsVisible(textTransform))
            return false;

        var ownerSel = textTransform.GetComponentInParent<Selectable>();
        if (ownerSel == null)
            return true;

        return ownerSel.gameObject.GetInstanceID() == rootId ||
               FocusNavigator.IsPopupContainerOrBackdropSelectable(ownerSel);
    }

    private static void AppendDistinctTextLines<TComp>(GameObject rootGo, int rootId, List<string> lines, Func<TComp, string?> textSelector)
        where TComp : Component
    {
        var comps = rootGo.GetComponentsInChildren<TComp>(false);
        if (comps == null) return;
        foreach (var comp in comps)
        {
            if (comp == null || !ShouldIncludePopupText(comp.transform, rootId)) continue;
            string cleaned = MetaMenusAndMapHandler.NormalizeAchievementAlertText(textSelector(comp));
            if (!string.IsNullOrWhiteSpace(cleaned) && !lines.Contains(cleaned))
                lines.Add(cleaned);
            if (lines.Count >= 12) break;
        }
    }

    private static string CollectPopupTexts(GameObject rootGo)
    {
        if (rootGo == null || !IsTextAncestorsVisible(rootGo.transform)) return string.Empty;
        var genPortPop = rootGo.GetComponent<GenerationPortraitPopup>() ?? rootGo.GetComponentInChildren<GenerationPortraitPopup>(false);
        if (genPortPop != null)
        {
            string portraitBody = GenerationAndMaintenanceHandler.BuildPortraitPopupOpenBody(genPortPop);
            if (!string.IsNullOrWhiteSpace(portraitBody))
                return portraitBody;
        }
        string achShopBody = MetaMenusAndMapHandler.BuildAchievementShopPopupBody(rootGo);
        if (!string.IsNullOrWhiteSpace(achShopBody))
            return achShopBody;
        var lines = new List<string>();
        int rootId = rootGo.GetInstanceID();
        AppendDistinctTextLines<TMP_Text>(rootGo, rootId, lines, t => t.text);
        if (lines.Count == 0)
            AppendDistinctTextLines<Text>(rootGo, rootId, lines, t => t.text);
        AppendCollapsedPopupBuffDescriptions(rootGo, lines);
        return string.Join("，", lines);
    }

    private static void AppendCollapsedPopupBuffDescriptions(GameObject rootGo, List<string> lines)
    {
        try
        {
            static void AddIfMissing(List<string> target, string? val)
            {
                if (!string.IsNullOrWhiteSpace(val) && !target.Contains(val))
                    target.Add(val);
            }

            var skPop = rootGo.GetComponent<SkillPopupObject>() ?? rootGo.GetComponentInChildren<SkillPopupObject>(true);
            if (skPop?.skillData != null)
                AddIfMissing(lines, FocusNavigator.FormatBuffListDescriptions(skPop.skillData.buffIndexList));

            var eqPop = rootGo.GetComponent<EquipmentPopupObject>() ?? rootGo.GetComponentInChildren<EquipmentPopupObject>(true);
            if (eqPop?.equipmentData != null)
                AddIfMissing(lines, FocusNavigator.FormatBuffListDescriptions(eqPop.equipmentData.buffIndexList));

            var iaEq = rootGo.GetComponent<InsideAreaEquipmentInfoController>() ?? rootGo.GetComponentInChildren<InsideAreaEquipmentInfoController>(true);
            if (iaEq?.equipmentData != null)
                AddIfMissing(lines, FocusNavigator.FormatBuffListDescriptions(iaEq.equipmentData.buffIndexList));

            var cardInfo = rootGo.GetComponent<CardListPopupCardInfoController>() ?? rootGo.GetComponentInChildren<CardListPopupCardInfoController>(true);
            if (cardInfo?.selectedCard != null)
            {
                AddIfMissing(lines, GameLocale.CardTypeName(cardInfo.selectedCard));
                AddIfMissing(lines, GameLocale.CardStatTypeName(cardInfo.selectedCard));
                AddIfMissing(lines, FocusNavigator.FormatBuffListDescriptions(cardInfo.selectedCard.buffIndexList));
            }

            if (rootGo.GetComponent<DifficultyPopup>() != null || rootGo.GetComponentInChildren<DifficultyPopup>(true) != null)
            {
                var diffCards = rootGo.GetComponentsInChildren<SelectedDifficultyPopup>(false);
                if (diffCards != null)
                {
                    foreach (var sd in diffCards)
                        AddIfMissing(lines, FocusNavigator.GetDisabledDifficultyCardReason(sd));
                }
            }
        }
        catch { }
    }

    private static string CollectVisibleNonButtonTexts()
    {
        var lines = new List<string>();
        var all = UnityEngine.Object.FindObjectsOfType<TMP_Text>();
        if (all == null) return string.Empty;

        foreach (var t in all)
        {
            if (t == null || !IsTextAncestorsVisible(t.transform)) continue;
            if (FocusNavigator.IsHiddenBehindLayerSwitcher(t.transform)) continue;
            if (t.GetComponentInParent<CurrentDeckLoader>() != null || t.GetComponentInParent<DeckManager>() != null)
                continue;
            var ownerSel = t.GetComponentInParent<Selectable>();
            if (ownerSel != null && !FocusNavigator.IsPopupContainerOrBackdropSelectable(ownerSel))
                continue;

            string cleaned = RichTextCleaner.Clean(t.text);
            if (IsBuildVersionWatermark(cleaned)) continue;
            if (!string.IsNullOrWhiteSpace(cleaned) && cleaned.Length > 1 && !lines.Contains(cleaned))
                lines.Add(cleaned);
            if (lines.Count >= 10) break;
        }

        return string.Join("，", lines);
    }

    private static bool IsBuildVersionWatermark(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string ver = Application.version;
        string plat = Application.platform.ToString();
        return !string.IsNullOrEmpty(ver) &&
               !string.IsNullOrEmpty(plat) &&
               text.Contains(ver, StringComparison.Ordinal) &&
               text.Contains(plat, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextAncestorsVisible(Transform t)
    {
        if (t == null || !t.gameObject.activeInHierarchy) return false;
        Vector3 s = t.lossyScale;
        if (Mathf.Abs(s.x) <= 1e-5f || Mathf.Abs(s.y) <= 1e-5f) return false;

        float relScaleX = 1f;
        float relScaleY = 1f;
        Transform? cur = t;
        while (cur != null)
        {
            if (!cur.gameObject.activeSelf) return false;
            Vector3 ls = cur.localScale;
            if (cur.GetComponent<Canvas>() != null)
            {
                if (Mathf.Abs(ls.x) <= 1e-5f || Mathf.Abs(ls.y) <= 1e-5f) return false;
            }
            else
            {
                if (Mathf.Abs(ls.x) <= 0.0005f || Mathf.Abs(ls.y) <= 0.0005f) return false;
                relScaleX *= ls.x;
                relScaleY *= ls.y;
            }
            var cg = cur.GetComponent<CanvasGroup>();
            if (cg != null && cg.alpha <= 0.05f) return false;
            cur = cur.parent;
        }
        return Mathf.Abs(relScaleX) > 0.0005f && Mathf.Abs(relScaleY) > 0.0005f;
    }

    private void PollDlcShopModals()
    {
        FocusNavigator.GetActiveDlcModalRoots(out var termsPanel, out var agreePanel);
        bool termsNow = termsPanel != null;
        bool agreeNow = agreePanel != null;

        if (agreeNow && !_dlcAgreeOpen)
        {
            _dlcAgreeOpen = true;
            OnPopupOpened("DlcAgreePopup", agreePanel, interrupt: true);
        }
        else if (!agreeNow && _dlcAgreeOpen)
        {
            _dlcAgreeOpen = false;
            if (!(termsNow && !_dlcTermsOpen))
                OnPopupClosed();
        }

        if (termsNow && !_dlcTermsOpen)
        {
            _dlcTermsOpen = true;
            OnPopupOpened("DlcTermsPopup", termsPanel, interrupt: true);
        }
        else if (!termsNow && _dlcTermsOpen)
        {
            _dlcTermsOpen = false;
            OnPopupClosed();
        }
    }

    private void CheckAndSpeakSteamOverlayOpening()
    {
        try
        {
            var mgr = UnityEngine.Object.FindObjectOfType<DlcShopManager>();
            var activeUnlock = mgr?.dlcShopPurchaseProductPopupManager?.currentPopup;
            if (activeUnlock != null && activeUnlock.activeInHierarchy)
                return;
            _host.Speak(GameLocale.Msg("dlc_steam_overlay_opening"), interrupt: false, channel: "action");
        }
        catch { }
    }

    public static string MapSceneName(string sceneName) => GameLocale.SceneName(sceneName);
}
