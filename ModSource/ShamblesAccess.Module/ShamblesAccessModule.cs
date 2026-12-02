using System.Reflection;
            using HarmonyLib;
using ShamblesAccess.Contracts;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

public sealed class ShamblesAccessModule : IHotModModule
{
    public string Version =>
        typeof(ShamblesAccessModule).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static ShamblesAccessModule? _active;
    private static bool _loadingNetworkFailed;

    private IModHost _host = null!;
    private Harmony _harmony = null!;
    private FocusNavigator _navigator = null!;
    private SceneAndPopupMonitor _monitor = null!;
    private StoryAndExplorationHandler _story = null!;
    private BattleHandler _battle = null!;
    private GenerationAndMaintenanceHandler _genMaint = null!;
    private MetaMenusAndMapHandler _meta = null!;
    private TutorialAndOverlayHandler _overlays = null!;
    private bool _modPaused;
    private long _lastLanguagePollMs;

    public void Initialize(IModHost host)
    {
        _host = host;
        _active = this;
        GameLocale.Initialize(host);
        ModDebugLog.Initialize(host);
        _navigator = new FocusNavigator(host);
        _monitor = new SceneAndPopupMonitor(host, _navigator);
        _story = new StoryAndExplorationHandler(host, _navigator);
        _battle = new BattleHandler(host, _navigator);
        _genMaint = new GenerationAndMaintenanceHandler(host, _navigator);
        _meta = new MetaMenusAndMapHandler(host, _navigator);
        _overlays = new TutorialAndOverlayHandler(host, _navigator);

        _navigator.RegisterEscapeInterceptor(() => _battle.TryHandleEscape());
        _navigator.RegisterEscapeInterceptor(() => _overlays.TryHandleEscape());
        _navigator.RegisterSpecialCollector((c, g) => _overlays.CollectOverlayControls(c, g));
        _navigator.RegisterSpecialCollector((c, g) => _battle.CollectBattleControls(c, g));
        _navigator.RegisterSpecialCollector((c, g) => _story.CollectExplorationControls(c, g));
        _navigator.RegisterSpecialCollector((c, g) => _genMaint.CollectGenerationAndMaintenanceControls(c, g));
        _navigator.RegisterSpecialCollector((c, g) => _meta.CollectMetaAndMapControls(c, g));
        _navigator.RegisterPostLayerFilter((items, boost) => _battle.FilterBattleFocusEntries(items, boost));
        _navigator.RegisterPostLayerFilter((items, boost) => _genMaint.FilterPreparationFocusEntries(items, boost));
        _navigator.RegisterPostLayerFilter((items, boost) => _story.FilterStoryOrShopFocusEntries(items, boost));
        _navigator.RegisterPostLayerFilter((items, boost) => _meta.FilterMetaFocusEntries(items, boost));

        _monitor.AttachHandlers(_story, _battle, _genMaint, _meta, _overlays);
        _harmony = new Harmony("com.shambles.access.module");

        ApplySafePatches();
        _monitor.OnInitialize();
        _host.Speak(GameLocale.FmtMeta("welcome", new { version = Version }), interrupt: false, channel: "system");
    }

    public void OnUpdate()
    {
        if (Input.GetKeyDown(KeyCode.F7))
        {
            _modPaused = !_modPaused;
            if (_modPaused)
            {
                EventSystem.current?.SetSelectedGameObject(null);
                _host.Speak(GameLocale.Msg("mod_paused"), interrupt: true, channel: "system");
            }
            else
            {
                _host.Speak(GameLocale.Msg("mod_resumed"), interrupt: true, channel: "system");
                _navigator.ScheduleRescan(120);
            }
            return;
        }

        if (_modPaused)
            return;

        if (Input.GetKeyDown(KeyCode.F1))
        {
            _monitor.ReadFullCurrentScreen();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F2))
        {
            _monitor.ReadScreenPromptTextsOnly();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F3))
        {
            _monitor.ReadPlayerStatusSummary();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F4))
        {
            _monitor.ReadEnemiesOrContextOverview();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F6))
        {
            _host.Silence();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F8))
        {
            _monitor.ReadSkillsAndEquipmentMetrics();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F9))
        {
            _monitor.ReadDeckAndPilesMetrics();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F10))
        {
            _monitor.ReadAttributesBuffsCursesAndReputationMetrics();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F11))
        {
            _monitor.ReadStatisticsAndCollectionMetrics();
            return;
        }
        if (Input.GetKeyDown(KeyCode.F12))
        {
            if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
            {
                bool on = ModDebugLog.Toggle();
                if (on)
                    _navigator.DumpDebugSnapshot("hotkey_shift_f12");
                _host.Speak(
                    on
                        ? GameLocale.FmtMsg("debug_mode_on_fmt", new { path = ModDebugLog.LogFilePath })
                        : GameLocale.Msg("debug_mode_off"),
                    interrupt: true,
                    channel: "system");
                return;
            }
            _monitor.ReadHotkeyHelp();
            return;
        }

        if (!FocusNavigator.IsEditingTextField())
        {
            if (_story.TryHandleBunkerKeypadKey())
                return;

            if (!StoryAndExplorationHandler.IsBunkerKeypadActive())
            {
                if (Input.GetKeyDown(KeyCode.Alpha1)) { _monitor.ReadMetric1_Vitals(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha2)) { _monitor.ReadMetric2_Resources(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha3)) { _monitor.ReadMetric3_Attributes(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha4)) { _monitor.ReadMetric4_BuffsAndCurses(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha5)) { _monitor.ReadMetric5_EnemiesOrAreaHints(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha6)) { _monitor.ReadMetric6_Skills(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha7)) { _monitor.ReadMetric7_Equipment(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha8)) { _monitor.ReadMetric8_DeckAndPiles(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha9)) { _monitor.ReadMetric9_Reputations(); return; }
                if (Input.GetKeyDown(KeyCode.Alpha0)) { _monitor.ReadMetric0_StatsAndCollection(); return; }
                if (Input.GetKeyDown(KeyCode.H)) { _monitor.ReadHotkeyHelp(); return; }
            }
        }

        long nowLangMs = Environment.TickCount64;
        if (nowLangMs - _lastLanguagePollMs >= 500)
        {
            _lastLanguagePollMs = nowLangMs;
            if (GameLocale.SyncGameLanguage())
                _navigator.ScheduleRescan(120);
        }

        _monitor.OnUpdate();
        _meta.OnUpdate();
        _overlays.OnUpdate();
        _genMaint.OnFrameTick();
        if (!FocusNavigator.IsEditingTextField() && !StoryAndExplorationHandler.IsBunkerKeypadActive())
        {
            if (_battle.TryHandleBattleHotkey() ||
                _genMaint.TryHandlePreparationHotkey() ||
                _story.TryHandleStoryOrShopHotkey() ||
                _meta.TryHandleMetaHotkey())
                return;
        }
        _navigator.OnUpdate();
    }

    public void Dispose()
    {
        try
        {
            _harmony?.UnpatchSelf();
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Harmony UnpatchSelf warning: {ex.Message}");
        }
        _active = null;
    }

    private void ApplySafePatches()
    {
        // Option 3: Loading / MainMenu / Pre-game / Settings / Modals
        TryPostfix(typeof(LoadingSceneManager), "Start", nameof(Postfix_LoadingStart));
        TryPostfix(typeof(LoadingSceneManager), "SetStage", nameof(Postfix_LoadingSetStage));
        TryPrefix(typeof(LoadingSceneManager._DownloadWithProgress_d__17), "MoveNext", nameof(Prefix_DownloadWithProgressMoveNext));
        TryPrefix(typeof(LoadingSceneManager._CheckVersion_d__20), "MoveNext", nameof(Prefix_CheckVersionMoveNext));
        TryPrefix(typeof(LoadingSceneManager._DownloadGameData_d__21), "MoveNext", nameof(Prefix_DownloadGameDataMoveNext));
        TryPrefix(typeof(LoadingSceneManager._DownloadNotice_d__22), "MoveNext", nameof(Prefix_DownloadNoticeMoveNext));
        TryPostfix(typeof(MainMenuUIText), "Start", nameof(Postfix_MainMenuUIStart));
        TryPostfix(typeof(LocalePopup), "Start", nameof(Postfix_LocalePopupStart));
        TryPostfix(typeof(DataCollectingWarningPopup), "Start", nameof(Postfix_DataConsentPopupStart));
        TryPostfix(typeof(MainMenuNewGamePopupUIText), "Start", nameof(Postfix_NewGameConfirmPopupStart));
        TryPostfix(typeof(MainMenuNoDataPopupText), "Start", nameof(Postfix_NoDataPopupStart));
        TryPostfix(typeof(MainMenuTutorialSkipPopup), "Start", nameof(Postfix_TutorialSkipPopupStart));
        TryPostfix(typeof(DifficultyPopup), "Start", nameof(Postfix_DifficultyPopupStart));
        TryPostfix(typeof(DifficultyPopupButtonHelpPopup), "OpenPopup", nameof(Postfix_DifficultyHelpOpenPopup));
        TryPostfix(typeof(OptionPopup), "OnEnable", nameof(Postfix_OptionPopupOnEnable));
        TryPostfix(typeof(OptionPopup), "SetTabButton", nameof(Postfix_OptionSetTab));
        TryPostfix(typeof(OptionPopup), "ChangeLanguage", nameof(Postfix_OptionChangeLanguage));
        TryPostfix(typeof(SettingManager), "SetLanguage", nameof(Postfix_SettingLanguageChanged), new[] { typeof(ENUM_LANGUAGE) });
        TryPostfix(typeof(SettingManager), "BringSettingData", nameof(Postfix_SettingLanguageChanged));
        TryPostfix(typeof(OptionPopup), "TogglePostProcessing", nameof(Postfix_OptionTogglePostProcessing));
        TryPostfix(typeof(OptionPopup_PC), "ToggleVsync", nameof(Postfix_OptionToggleVsync));
        TryPostfix(typeof(ContinueExplorePopup), "Start", nameof(Postfix_ContinueExplorePopupStart));
        TryPostfix(typeof(AreaSelectionReturnToBunkerPopup), "Start", nameof(Postfix_ReturnToBunkerPopupStart));
        TryPostfix(typeof(ReloadWarningPopup), "Start", nameof(Postfix_ReloadWarningPopupStart));
        TryPostfix(typeof(RestartWarningPopup), "Start", nameof(Postfix_RestartWarningPopupStart));
        TryPostfix(typeof(ResetGameDataPopup), "Start", nameof(Postfix_ResetGameDataPopupStart));
        TryPostfix(typeof(UIBarCharacterInfoUIController), "Start", nameof(Postfix_UIBarCharInfoStart));

        // Option 2: InsideArea Story / Encounter / Choice / Rewards / Shop / Card Removal
        TryPostfix(typeof(EventEncounterManager), "InitializeEventEncounter", nameof(Postfix_InitializeEventEncounter));
        TryPostfix(typeof(EventEncounterManager), "SelectEvent", nameof(Postfix_EncounterManagerSelectEvent));
        TryPostfix(typeof(EventEncounterButtonObject), "OnPointerEnter", nameof(Postfix_EncounterButtonHover));
        TryPostfix(typeof(SentenceController), "AddStorySentence", nameof(Postfix_AddStorySentence), new[] { typeof(StorySentence) });
        TryPostfix(typeof(SentenceController), "AddStorySentenceText", nameof(Postfix_AddStorySentenceText));
        TryPostfix(typeof(SentenceController), "AddStorySentenceTextWithoutAnimation", nameof(Postfix_AddStorySentenceTextWithoutAnimation));
        TryPostfix(typeof(SentenceController), "ActiveNextStoryIcon", nameof(Postfix_ActiveNextStoryIcon));
        TryPostfix(typeof(SelectionController), "InitializeSelection", nameof(Postfix_InitializeSelection));
        TryPostfix(typeof(InsideAreaRewardPopupController), "Initialize", nameof(Postfix_RewardPopupInitialize));
        TryPostfix(typeof(InsideAreaShopController), "InitializeShop", nameof(Postfix_ShopInitialize));
        TryPostfix(typeof(InsideAreaShopController), "SelectItem", nameof(Postfix_ShopSelectItem));
        TryPostfix(typeof(InsideAreaShopItemObject), "_Start_b__23_0", nameof(Postfix_ShopItemClicked));
        TryPrefix(typeof(InsideAreaShopController), "_Start_b__29_0", nameof(Prefix_ShopBuy));
        TryPostfix(typeof(InsideAreaShopController), "_Start_b__29_0", nameof(Postfix_ShopBuy));
        TryPostfix(typeof(InsideAreaShopController), "_Start_b__29_1", nameof(Postfix_ShopExit));
        TryPostfix(typeof(InsideAreaDeleteCardPopup), "Initialize", nameof(Postfix_DeleteCardPopupInitialize));
        TryPostfix(typeof(AchieveCardLayerController), "Start", nameof(Postfix_AchieveCardLayerStart));
        TryPostfix(typeof(InteratableSelection_100001_BunkerPanel), "Start", nameof(Postfix_BunkerKeypadStart));

        // Battle
        TryPostfix(typeof(BattleManager), "Start", nameof(Postfix_BattleStart));
        TryPostfix(typeof(BattleManager), "SetCurrentTurn", nameof(Postfix_BattleSetCurrentTurn), new[] { typeof(ENUM_BATTLE_PHASE_TARGET) });
        TryPostfix(typeof(BattleDialogueManager), "ShowNextDialogue", nameof(Postfix_BattleDialogueNext));
        TryPostfix(typeof(BattleStartEndAnimator), "PlayBattleVictory", nameof(Postfix_BattleVictory));
        TryPostfix(typeof(BattleStartEndAnimator), "PlayBattleLose", nameof(Postfix_BattleLose));
        TryPostfix(typeof(BattleCursePopupObject), "StartSelectCurse", nameof(Postfix_BattleCurseStart));
        TryPostfix(typeof(BattleCardListPopup), "InitializePopup", nameof(Postfix_BattleCardListPopup));
        TryPostfix(typeof(BattleCardListPopup), "UpdateDeckList", nameof(Postfix_BattleCardListUpdated));
        TryPostfix(typeof(BattleCardManager), "UseCard", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(BattleCardManager), "DrawCards", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(BattleCardManager), "MakeCard", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(BattleCardManager), "BringCard", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(BattleCardManager), "DiscardCard", nameof(Postfix_BattleHandUpdated), new[] { typeof(GameObject) });
        TryPostfix(typeof(BattleCardManager), "DiscardCard", nameof(Postfix_BattleHandUpdated), new[] { typeof(int) });
        TryPostfix(typeof(BattleCardManager), "RevealHand", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(BattleCardManager), "HideHand", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(HandCardUIController), "DrawUI", nameof(Postfix_BattleHandUpdated));
        TryPostfix(typeof(BattleEquipmentPopup), "Start", nameof(Postfix_BattleEquipmentPopup));
        TryPostfix(typeof(BattleBuffPopup), "OpenPopup", nameof(Postfix_BattleBuffPopup));
        TryPostfix(typeof(BattleCurseDescriptionPopup), "OpenPopup", nameof(Postfix_BattleCurseDescPopup));

        // Generation & Maintenance
        TryPostfix(typeof(GenerationLayerSwitcher), "NextLayer", nameof(Postfix_GenerationLayerChanged));
        TryPostfix(typeof(GenerationLayerSwitcher), "PreviousLayer", nameof(Postfix_GenerationLayerChanged));
        TryPostfix(typeof(GenerationLayerSwitcher), "OpenCharacterSelectLayer", nameof(Postfix_GenerationLayerChanged));
        TryPostfix(typeof(GenerationLayerSwitcher), "OpenDeckLayer", nameof(Postfix_GenerationLayerChanged));
        TryPostfix(typeof(GenerationLayerSwitcher), "OpenSkillLayer", nameof(Postfix_GenerationLayerChanged));
        TryPostfix(typeof(GenerationLayerSwitcher), "OpenMainLayer", nameof(Postfix_GenerationLayerChanged));
        TryPostfix(typeof(GenerationCharacterSelection), "UpdateUI", nameof(Postfix_GenerationCharUpdateUI));
        TryPrefix(typeof(GenerationPortraitPopup), "OnEnable", nameof(Prefix_GenerationPortraitPopupEnable));
        TryPostfix(typeof(GenerationPortraitPopup), "OnEnable", nameof(Postfix_GenerationPortraitPopupEnable));
        TryPostfix(typeof(GenerationPortraitPopup), "DrawUI", nameof(Postfix_GenerationPortraitDrawUI));
        TryPostfix(typeof(GenerationDeckLayer), "UpdateInfo", nameof(Postfix_GenerationDeckUpdateInfo));
        TryPostfix(typeof(NameInputPopup), "_InitializeButtons_b__14_0", nameof(Postfix_NamePopupOpen));
        TryPostfix(typeof(NameInputPopup), "InputRandomName", nameof(Postfix_NameRandomize));
        TryPostfix(typeof(NameInputPopup), "_InitializeButtons_b__14_1", nameof(Postfix_NameRandomize));
        TryPostfix(typeof(NameInputPopup), "_InitializeButtons_b__14_2", nameof(Postfix_NameConfirm));
        TryPostfix(typeof(StartingEquipmentPopup), "Init", nameof(Postfix_StartingEquipInit));
        TryPostfix(typeof(StartingEquipmentPopup), "RollEquipment", nameof(Postfix_StartingEquipRoll));
        TryPostfix(typeof(StartingEquipmentPopup), "Equip", nameof(Postfix_StartingEquipEquip));
        TryPrefix(typeof(LayerSwitcher), "Start", nameof(Prefix_LayerSwitcherStart));
        TryPostfix(typeof(LayerSwitcher), "Start", nameof(Postfix_LayerSwitcherStart));
        TryPostfix(typeof(LayerSwitcher), "DragLayerOnTop", nameof(Postfix_LayerSwitcherDragOnTop), new[] { typeof(int) });
        TryPostfix(typeof(EquipmentTreeLayer), "OnEnable", nameof(Postfix_EquipmentTreeOnEnable));
        TryPostfix(typeof(GoBack), "Back", nameof(Postfix_GoBack), new[] { typeof(bool) });
        TryPostfix(typeof(MaintenanceMainLayer), "DrawUI", nameof(Postfix_MaintenanceMainDrawUI));
        TryPostfix(typeof(MaintenanceCardPopup), "InitializePopup", nameof(Postfix_MaintenanceCardPopup));
        TryPostfix(typeof(MaintenanceBuffPopup), "Initialize", nameof(Postfix_MaintenanceBuffPopup));
        TryPostfix(typeof(EquipmentEffectPopup), "OpenPopup", nameof(Postfix_EquipmentEffectPopup));
        TryPostfix(typeof(PassivePopup), "UpdateUI", nameof(Postfix_PassivePopup));
        TryPostfix(typeof(SkillPointResetPopup), "Start", nameof(Postfix_SkillPointResetPopup));
        TryPostfix(typeof(EquipmentPopupObject), "Init", nameof(Postfix_EquipmentPopupInit));
        TryPostfix(typeof(EquipmentPopupObject), "_SetButton_b__31_0", nameof(Postfix_EquipmentAction));
        TryPostfix(typeof(EquipmentPopupObject), "_SetButton_b__31_1", nameof(Postfix_EquipmentAction));
        TryPostfix(typeof(EquipmentPopupObject), "_SetButton_b__31_2", nameof(Postfix_EquipmentAction));
        TryPostfix(typeof(MaintenanceEquipmentTreeHandler), "RenewInfos", nameof(Postfix_EquipmentTreeRenewInfos));
        TryPostfix(typeof(SkillPopupObject), "Init", nameof(Postfix_SkillPopupInit));

        // Area / Collection / Shops / Ending / MiniGames
        TryPostfix(typeof(AreaSelectionPopup), "Init", nameof(Postfix_AreaSelectionPopupInit));
        TryPostfix(typeof(CollectionSceneController), "SetPanelActive", nameof(Postfix_CollectionSetPanelActive));
        TryPostfix(typeof(ExplorerDirectoryLoader), "Start", nameof(Postfix_ExplorerDirectoryStart));
        TryPostfix(typeof(ExplorerInfoLoader), "Initilaize", nameof(Postfix_ExplorerInfoInit));
        TryPostfix(typeof(AchievementShopItemGenerator), "RefreshItems", nameof(Postfix_AchievementShopRefresh));
        TryPostfix(typeof(AchievementShopPortraitPopup), "InitializeObject", nameof(Postfix_AchPortraitPopupInit));
        TryPostfix(typeof(AchievementShopSkillPopup), "InitializeObject", nameof(Postfix_AchSkillPopupInit));
        TryPostfix(typeof(AchievementShopStarterPackPopup), "InitializeObject", nameof(Postfix_AchStarterPackPopupInit));
        TryPostfix(typeof(AchievementShopEquipmentPopup), "InitializeObject", nameof(Postfix_AchEquipPopupInit));
        TryPostfix(typeof(DlcShopItemPanel), "UpdateDlcShopItemPanel", nameof(Postfix_DlcShopItemPanelUpdate));
        TryPostfix(typeof(DlcShopBellaText), "SetRandomText", nameof(Postfix_DlcBellaSetRandomText));
        TryPostfix(typeof(DlcShopManager), "PurchaseProductOnSteam", nameof(Postfix_DlcPurchaseSteam));
        TryPostfix(typeof(DlcPopupPanel), "InitializeDlcPopupPanel", nameof(Postfix_DlcPopupPanelInit));
        TryPostfix(typeof(UnlockContentsPopupObject), "ActivePopup", nameof(Postfix_UnlockContentsPopup));
        TryPostfix(typeof(EndingPanelController), "LoadEnding", nameof(Postfix_EndingLoad));
        TryPostfix(typeof(EndingPanelController), "SelectPanel", nameof(Postfix_EndingSelectPanel));
        TryPostfix(typeof(MiniGame_Evidence), "InitializeMinigame", nameof(Postfix_MiniGameEvidenceInit));
        TryPostfix(typeof(MiniGame_HerbMix), "InitializeMinigame", nameof(Postfix_MiniGameHerbInit));
        TryPostfix(typeof(MiniGame_LockPick), "Start", nameof(Postfix_MiniGameLockPickStart));
        TryPostfix(typeof(MiniGame_3101408), "Start", nameof(Postfix_MiniGame3101408Start));
        TryPostfix(typeof(MiniGame_1510199), "OnEnable", nameof(Postfix_MiniGame1510199Enable));
        TryPostfix(typeof(MiniGame_1520115), "OnEnable", nameof(Postfix_MiniGame1520115Enable));
        TryPostfix(typeof(MiniGame_1590310), "OnEnable", nameof(Postfix_MiniGame1590310Enable));

        // Tutorials, UIBar Overlays & Trailers
        TryPostfix(typeof(TutorialController), "StartTutorial", nameof(Postfix_TutorialStarted));
        TryPostfix(typeof(TutorialController), "ProcessTutorial", nameof(Postfix_TutorialProcess), new[] { typeof(TutorialObject) });
        TryPostfix(typeof(TutorialEndMessagePopup), "Start", nameof(Postfix_TutorialEndPopupStart));
        TryPostfix(typeof(EventHintManager), "Init", nameof(Postfix_EventHintManagerInit));
        TryPostfix(typeof(UIBarMapController), "Start", nameof(Postfix_UIBarMapStart));
        TryPostfix(typeof(UIBarController), "OpenEventHintPopup", nameof(Postfix_UIBarOpenEventHint));
        TryPostfix(typeof(UIBarController), "OpenMapPopup", nameof(Postfix_UIBarOpenMap));
        TryPostfix(typeof(UIBarController), "OpenCharacterInfoPopup", nameof(Postfix_UIBarOpenCharInfo));
        TryPostfix(typeof(TrailerVideo), "SetTrailerClip", nameof(Postfix_TrailerSetClip));
        TryPostfix(typeof(EndingTrailerThanksString), "Start", nameof(Postfix_EndingTrailerThanksStart));

        // Universal popup stack + hover + GameManager key guard
        TryPrefix(typeof(GameManager), "Update", nameof(Prefix_GameManagerUpdate));
        TryPostfix(typeof(GameManager), "Update", nameof(Postfix_GameManagerUpdate));
        TryPostfix(typeof(GameManager), "PushPopup", nameof(Postfix_PushPopup));
        TryPostfix(typeof(GameManager), "PopPopup", nameof(Postfix_PopPopup));
        TryPrefix(typeof(GameManager), "ClosePopup", nameof(Prefix_GameManagerClosePopup));
        TryPostfix(typeof(GameManager), "ClosePopup", nameof(Postfix_GameManagerClosePopup));
        TryPostfix(typeof(Selectable), "OnPointerEnter", nameof(Postfix_SelectableOnPointerEnter));
    }

    private void TryPrefix(Type targetType, string methodName, string patchMethodName, Type[]? paramTypes = null)
    {
        try
        {
            MethodInfo? original = paramTypes != null
                ? AccessTools.Method(targetType, methodName, paramTypes)
                : AccessTools.Method(targetType, methodName);
            MethodInfo? prefix = typeof(ShamblesAccessModule).GetMethod(patchMethodName, BindingFlags.Static | BindingFlags.NonPublic);
            if (original == null || prefix == null)
            {
                _host.LogWarning($"Prefix skip (not found): {targetType.Name}.{methodName}");
                return;
            }
            _harmony.Patch(original, prefix: new HarmonyMethod(prefix));
            _host.LogInfo($"Prefixed {targetType.Name}.{methodName}");
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Prefix failed {targetType.Name}.{methodName}: {ex.Message}");
        }
    }

    private void TryPostfix(Type targetType, string methodName, string patchMethodName, Type[]? paramTypes = null)
    {
        try
        {
            MethodInfo? original = paramTypes != null
                ? AccessTools.Method(targetType, methodName, paramTypes)
                : AccessTools.Method(targetType, methodName);
            MethodInfo? postfix = typeof(ShamblesAccessModule).GetMethod(patchMethodName, BindingFlags.Static | BindingFlags.NonPublic);
            if (original == null || postfix == null)
            {
                _host.LogWarning($"Patch skip (not found): {targetType.Name}.{methodName}");
                return;
            }
            _harmony.Patch(original, postfix: new HarmonyMethod(postfix));
            _host.LogInfo($"Patched {targetType.Name}.{methodName}");
        }
        catch (Exception ex)
        {
            _host.LogWarning($"Patch failed {targetType.Name}.{methodName}: {ex.Message}");
        }
    }

    private static void Postfix_LoadingStart()
    {
        _loadingNetworkFailed = false;
    }

    private static void Postfix_LoadingSetStage(LoadingSceneManager __instance) => _active?._monitor.OnLoadingStageUpdated(__instance);

    private static bool Prefix_DownloadWithProgressMoveNext(LoadingSceneManager._DownloadWithProgress_d__17 __instance, ref bool __result)
    {
        try
        {
            if (__instance != null && __instance.__1__state == 1)
            {
                var req = __instance.req;
                if (req == null ||
                    req.result == UnityEngine.Networking.UnityWebRequest.Result.ConnectionError ||
                    req.result == UnityEngine.Networking.UnityWebRequest.Result.ProtocolError ||
                    req.result == UnityEngine.Networking.UnityWebRequest.Result.DataProcessingError ||
                    !string.IsNullOrEmpty(req.error))
                {
                    _active?._host.LogWarning($"[LoadingFix] DownloadWithProgress early abort on error (stage={__instance.stage}, result={req?.result}, error={req?.error})");
                    try { req?.Abort(); } catch { }
                    __instance.__1__state = -1;
                    __result = false;
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            _active?._host.LogWarning($"Prefix_DownloadWithProgressMoveNext error: {ex.Message}");
        }
        return true;
    }

    private static bool Prefix_CheckVersionMoveNext(LoadingSceneManager._CheckVersion_d__20 __instance, ref bool __result)
    {
        try
        {
            if (__instance != null && __instance.__1__state == 1)
            {
                var req = __instance._webRequest_5__3;
                bool valid = req != null &&
                             req.result == UnityEngine.Networking.UnityWebRequest.Result.Success &&
                             req.downloadHandler != null &&
                             !string.IsNullOrWhiteSpace(req.downloadHandler.text);
                if (!valid)
                {
                    _loadingNetworkFailed = true;
                    _active?._host.LogWarning($"[LoadingFix] CheckVersion webRequest did not succeed (result={req?.result}, error={req?.error}); skipping online version check and using local data.");
                    try { __instance.__m__Finally1(); } catch { }
                    __instance._webRequest_5__3 = null!;
                    __instance.__1__state = -1;
                    __result = false;
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            _active?._host.LogWarning($"Prefix_CheckVersionMoveNext error: {ex.Message}");
        }
        return true;
    }

    private static bool Prefix_DownloadGameDataMoveNext(LoadingSceneManager._DownloadGameData_d__21 __instance, ref bool __result)
    {
        try
        {
            if (__instance != null && __instance.__1__state == 1)
            {
                var req = __instance._webRequest_5__2;
                var data = req?.downloadHandler?.data;
                bool valid = req != null &&
                             req.result == UnityEngine.Networking.UnityWebRequest.Result.Success &&
                             data != null &&
                             data.Length > 0;
                if (!valid)
                {
                    _active?._host.LogWarning($"[LoadingFix] DownloadGameData webRequest did not succeed (result={req?.result}, error={req?.error}); preserving existing local database.");
                    try { __instance.__m__Finally1(); } catch { }
                    __instance._webRequest_5__2 = null!;
                    __instance.__1__state = -1;
                    __result = false;
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            _active?._host.LogWarning($"Prefix_DownloadGameDataMoveNext error: {ex.Message}");
        }
        return true;
    }

    private static bool Prefix_DownloadNoticeMoveNext(LoadingSceneManager._DownloadNotice_d__22 __instance, ref bool __result)
    {
        try
        {
            if (__instance != null)
            {
                if (__instance.__1__state == 0 && _loadingNetworkFailed)
                {
                    _active?._host.LogWarning("[LoadingFix] Skipping DownloadNotice because CheckVersion already failed due to network/TLS.");
                    __instance.__1__state = -1;
                    __result = false;
                    return false;
                }

                if (__instance.__1__state == 1)
                {
                    var req = __instance._webRequest_5__4;
                    bool valid = req != null &&
                                 req.result == UnityEngine.Networking.UnityWebRequest.Result.Success &&
                                 req.downloadHandler != null &&
                                 !string.IsNullOrWhiteSpace(req.downloadHandler.text);
                    if (!valid)
                    {
                        _active?._host.LogWarning($"[LoadingFix] DownloadNotice webRequest did not succeed (result={req?.result}, error={req?.error}); preserving cached notice data.");
                        try { __instance.__m__Finally1(); } catch { }
                        __instance._webRequest_5__4 = null!;
                        __instance.__1__state = -1;
                        __result = false;
                        return false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _active?._host.LogWarning($"Prefix_DownloadNoticeMoveNext error: {ex.Message}");
        }
        return true;
    }

    private static void Postfix_MainMenuUIStart()
    {
        _active?._navigator.ScheduleRescan(150);
        _active?._monitor.ScheduleScreenSummary(250);
    }

    private static void Postfix_LocalePopupStart(LocalePopup __instance) => _active?._monitor.OnPopupOpened(nameof(LocalePopup), __instance?.gameObject);
    private static void Postfix_DataConsentPopupStart(DataCollectingWarningPopup __instance) => _active?._monitor.OnPopupOpened(nameof(DataCollectingWarningPopup), __instance?.gameObject);
    private static void Postfix_NewGameConfirmPopupStart(MainMenuNewGamePopupUIText __instance) => _active?._monitor.OnPopupOpened(nameof(MainMenuNewGamePopupUIText), __instance?.gameObject);
    private static void Postfix_NoDataPopupStart(MainMenuNoDataPopupText __instance) => _active?._monitor.OnPopupOpened(nameof(MainMenuNoDataPopupText), __instance?.gameObject);
    private static void Postfix_TutorialSkipPopupStart(MainMenuTutorialSkipPopup __instance) => _active?._monitor.OnPopupOpened(nameof(MainMenuTutorialSkipPopup), __instance?.gameObject);
    private static void Postfix_DifficultyPopupStart(DifficultyPopup __instance) => _active?._monitor.OnPopupOpened(nameof(DifficultyPopup), __instance?.gameObject);
    private static void Postfix_DifficultyHelpOpenPopup(DifficultyPopupButtonHelpPopup __instance) => _active?._monitor.OnDifficultyHelpOpened(__instance);
    private static void Postfix_OptionPopupOnEnable(OptionPopup __instance)
    {
        if (_active == null || __instance == null || !__instance.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(__instance.transform))
            return;
        _active._monitor.OnPopupOpened(nameof(OptionPopup), __instance.gameObject);
    }

    private static void Postfix_OptionSetTab(OptionPopup __instance)
    {
        if (_active == null || __instance == null || !__instance.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(__instance.transform))
            return;
        // Skip spurious initial SetTabButton triggered while OptionPopup still holds CommonDefine.* template keys.
        if (__instance.masterVolumeText != null && GameLocale.IsPlaceholderTemplate(__instance.masterVolumeText.text))
            return;
        _active._monitor.OnOptionTabOrSettingChanged(GameLocale.Msg("option_tab_changed"));
    }

    private static void Postfix_SettingLanguageChanged() =>
        GameLocale.SyncGameLanguage();

    private static void Postfix_OptionChangeLanguage(OptionPopup __instance)
    {
        GameLocale.SyncGameLanguage();
        _active?._monitor.OnOptionTabOrSettingChanged(GameLocale.FmtMsg("option_lang_changed_fmt", new { lang = RichTextCleaner.Clean(__instance?.currentLanguageText?.text) }));
    }

    private static void Postfix_OptionTogglePostProcessing(bool toggle) =>
        _active?._monitor.OnOptionTabOrSettingChanged(GameLocale.FmtMsg("option_postproc_fmt", new { state = GameLocale.Nav(toggle ? "state_on" : "state_off") }));

    private static void Postfix_OptionToggleVsync(bool toggle) =>
        _active?._monitor.OnOptionTabOrSettingChanged(GameLocale.FmtMsg("option_vsync_fmt", new { state = GameLocale.Nav(toggle ? "state_on" : "state_off") }));

    private static void Postfix_ContinueExplorePopupStart(ContinueExplorePopup __instance) => _active?._monitor.OnPopupOpened(nameof(ContinueExplorePopup), __instance?.gameObject);
    private static void Postfix_ReturnToBunkerPopupStart(AreaSelectionReturnToBunkerPopup __instance) => _active?._monitor.OnPopupOpened(nameof(AreaSelectionReturnToBunkerPopup), __instance?.gameObject);
    private static void Postfix_ReloadWarningPopupStart(ReloadWarningPopup __instance) => _active?._monitor.OnPopupOpened(nameof(ReloadWarningPopup), __instance?.gameObject);
    private static void Postfix_RestartWarningPopupStart(RestartWarningPopup __instance) => _active?._monitor.OnPopupOpened(nameof(RestartWarningPopup), __instance?.gameObject);
    private static void Postfix_ResetGameDataPopupStart(ResetGameDataPopup __instance) => _active?._monitor.OnPopupOpened(nameof(ResetGameDataPopup), __instance?.gameObject);
    private static void Postfix_UIBarCharInfoStart(UIBarCharacterInfoUIController __instance) => _active?._monitor.OnPopupOpened(nameof(UIBarCharacterInfoUIController), __instance?.gameObject);

    private static void Postfix_InitializeEventEncounter(EventEncounterManager __instance) => _active?._story.OnEncounterInitialized(__instance);
    private static void Postfix_EncounterManagerSelectEvent(EventEncounterButtonObject selectedEventEncounterButtonObject) => _active?._story.OnEncounterSelected(selectedEventEncounterButtonObject);
    private static void Postfix_EncounterButtonHover(EventEncounterButtonObject __instance) => _active?._navigator.NotifyHoverObject(__instance?.gameObject);
    private static void Postfix_AddStorySentence(SentenceController __instance, StorySentence _sentenceData) => _active?._story.OnStorySentenceAdded(__instance, _sentenceData);
    private static void Postfix_AddStorySentenceText(SentenceController __instance, StorySentence _sentenceData) => _active?._story.OnStorySentenceAdded(__instance, _sentenceData);
    private static void Postfix_AddStorySentenceTextWithoutAnimation(SentenceController __instance, StorySentence _sentenceData) => _active?._story.OnStorySentenceAdded(__instance, _sentenceData);
    private static void Postfix_ActiveNextStoryIcon() => _active?._story.OnNextStoryIconActivated();
    private static void Postfix_InitializeSelection(SelectionController __instance, Il2CppSystem.Collections.Generic.List<StorySelection> storySelectionDataList) => _active?._story.OnSelectionInitialized(__instance, storySelectionDataList);
    private static void Postfix_RewardPopupInitialize(InsideAreaRewardPopupController __instance) => _active?._story.OnRewardPopupInitialized(__instance);
    private static StoryAndExplorationHandler.ShopPurchaseSnapshot _pendingShopSnapshot;
    private static NameInputPopup? _stashedNamePopup;

    private static void Postfix_ShopInitialize(InsideAreaShopController __instance) => _active?._story.OnShopInitialized(__instance);
    private static void Postfix_ShopSelectItem(InsideAreaShopItemObject _insideAreaShopItemObject) => _active?._story.OnShopItemSelected(_insideAreaShopItemObject);
    private static void Postfix_ShopItemClicked(InsideAreaShopItemObject __instance) => _active?._story.OnShopItemSelected(__instance, __instance?.insideAreaShopController);
    private static void Prefix_ShopBuy(InsideAreaShopController __instance)
    {
        if (_active != null)
            _active._story.OnShopBeforeBuy(__instance, out _pendingShopSnapshot);
        else
            _pendingShopSnapshot = default;
    }
    private static void Postfix_ShopBuy(InsideAreaShopController __instance) => _active?._story.OnShopAfterBuy(__instance, _pendingShopSnapshot);
    private static void Postfix_ShopExit(InsideAreaShopController __instance) => _active?._story.OnShopExit(__instance);
    private static void Postfix_DeleteCardPopupInitialize(InsideAreaDeleteCardPopup __instance) => _active?._story.OnDeleteCardPopupInitialized(__instance);
    private static void Postfix_AchieveCardLayerStart(AchieveCardLayerController __instance) => _active?._story.OnAchieveCardLayerStarted(__instance);
    private static void Postfix_BunkerKeypadStart(InteratableSelection_100001_BunkerPanel __instance) => _active?._story.OnBunkerKeypadStarted(__instance);

    private static void Postfix_BattleStart(BattleManager __instance) => _active?._battle.OnBattleStart(__instance);
    private static void Postfix_BattleSetCurrentTurn(BattleManager __instance, ENUM_BATTLE_PHASE_TARGET target) => _active?._battle.OnTurnChanged(__instance, target);
    private static void Postfix_BattleDialogueNext(BattleDialogueManager __instance) => _active?._battle.OnBattleDialogueShown(__instance);
    private static void Postfix_BattleVictory(BattleStartEndAnimator __instance) => _active?._battle.OnBattleResult(true, __instance);
    private static void Postfix_BattleLose(BattleStartEndAnimator __instance) => _active?._battle.OnBattleResult(false, __instance);
    private static void Postfix_BattleCurseStart(BattleCursePopupObject __instance) => _active?._battle.OnCurseSelectStarted(__instance);
    private static void Postfix_BattleCardListPopup(BattleCardListPopup __instance) => _active?._battle.OnBattleCardListPopupOpened(__instance);
    private static void Postfix_BattleCardListUpdated(BattleCardListPopup __instance) => _active?._battle.OnBattleCardListUpdated(__instance);
    private static void Postfix_BattleHandUpdated() => _active?._battle.OnBattleHandUpdated();
    private static void Postfix_BattleEquipmentPopup(BattleEquipmentPopup __instance) => _active?._monitor.OnPopupOpened(nameof(BattleEquipmentPopup), __instance?.gameObject);
    private static void Postfix_BattleBuffPopup(BattleBuffPopup __instance) => _active?._monitor.OnPopupOpened(nameof(BattleBuffPopup), __instance?.gameObject);
    private static void Postfix_BattleCurseDescPopup(BattleCurseDescriptionPopup __instance) => _active?._monitor.OnPopupOpened(nameof(BattleCurseDescriptionPopup), __instance?.gameObject);

    private static void Postfix_GenerationLayerChanged(GenerationLayerSwitcher __instance) => _active?._genMaint.OnGenerationLayerChanged(__instance);
    private static void Postfix_GenerationCharUpdateUI(Portrait portrait) => _active?._genMaint.OnGenerationPortraitSelected(portrait);
    private static void Prefix_GenerationPortraitPopupEnable() => _active?._genMaint.OnGenerationPortraitPopupEnable(true);
    private static void Postfix_GenerationPortraitPopupEnable() => _active?._genMaint.OnGenerationPortraitPopupEnable(false);
    private static void Postfix_GenerationPortraitDrawUI(GenerationPortraitPopup __instance, Portrait portrait) =>
        _active?._genMaint.OnGenerationPortraitPreviewed(__instance, portrait);
    private static void Postfix_GenerationDeckUpdateInfo(GenerationDeckLayer __instance) => _active?._genMaint.OnGenerationDeckUpdated(__instance);
    private static void Postfix_NamePopupOpen(NameInputPopup __instance) => _active?._genMaint.OnNamePopupOpened(__instance);
    private static void Postfix_NameRandomize(NameInputPopup __instance) => _active?._genMaint.OnNameRandomized(__instance);
    private static void Postfix_NameConfirm(NameInputPopup __instance) => _active?._genMaint.OnNameConfirmed(__instance);
    private static void Postfix_StartingEquipInit(StartingEquipmentPopup __instance) => _active?._monitor.OnPopupOpened(nameof(StartingEquipmentPopup), __instance?.gameObject);
    private static void Postfix_StartingEquipRoll(StartingEquipmentPopup __instance) => _active?._genMaint.OnStartingEquipmentUpdated(__instance, GameLocale.Msg("equip_rolled_prefix"));
    private static void Postfix_StartingEquipEquip(StartingEquipmentPopup __instance) => _active?._genMaint.OnStartingEquipmentUpdated(__instance, GameLocale.Msg("equip_equipped_prefix"));
    private static void Prefix_LayerSwitcherStart() => _active?._genMaint.BeginLayerSwitcherStart();
    private static void Postfix_LayerSwitcherStart()
    {
        _active?._genMaint.EndLayerSwitcherStart();
        _active?._navigator.ScheduleRescan(220);
    }
    private static void Postfix_LayerSwitcherDragOnTop(LayerSwitcher __instance, int num) => _active?._genMaint.OnLayerSwitcherChanged(__instance, num);
    private static void Postfix_EquipmentTreeOnEnable(EquipmentTreeLayer __instance) => _active?._genMaint.OnEquipmentTreeOpened(__instance);
    private static void Postfix_GoBack()
    {
        GenerationAndMaintenanceHandler.InvalidateEquipmentCache();
        _active?._navigator.ScheduleRescan(180);
    }
    private static void Postfix_MaintenanceMainDrawUI(MaintenanceMainLayer __instance) => _active?._genMaint.OnMaintenanceMainUpdated(__instance);
    private static void Postfix_MaintenanceCardPopup(MaintenanceCardPopup __instance) => _active?._genMaint.OnInfoPopupOpened<MaintenanceCardPopup>(GameLocale.PopupName(nameof(MaintenanceCardPopup)), $"{RichTextCleaner.Clean(__instance?.titleText?.text)}：{RichTextCleaner.Clean(__instance?.descriptionText?.text)}");
    private static void Postfix_MaintenanceBuffPopup(MaintenanceBuffPopup __instance) => _active?._genMaint.OnInfoPopupOpened<MaintenanceBuffPopup>(GameLocale.PopupName(nameof(MaintenanceBuffPopup)), $"{RichTextCleaner.Clean(__instance?.nameText?.text)}：{RichTextCleaner.Clean(__instance?.descText?.text)}");
    private static void Postfix_EquipmentEffectPopup(EquipmentEffectPopup __instance) => _active?._genMaint.OnInfoPopupOpened<EquipmentEffectPopup>(GameLocale.PopupName(nameof(EquipmentEffectPopup)), RichTextCleaner.Clean(__instance?.effectText?.text));
    private static void Postfix_PassivePopup(PassivePopup __instance) => _active?._genMaint.OnInfoPopupOpened<PassivePopup>(GameLocale.PopupName(nameof(PassivePopup)), RichTextCleaner.Clean(__instance?.passiveSkillText?.text));
    private static void Postfix_SkillPointResetPopup(SkillPointResetPopup __instance) => _active?._monitor.OnPopupOpened(nameof(SkillPointResetPopup), __instance?.gameObject);
    private static void Postfix_EquipmentPopupInit(EquipmentPopupObject __instance)
    {
        GenerationAndMaintenanceHandler.InvalidateEquipmentCache();
        _active?._monitor.OnPopupOpened(nameof(EquipmentPopupObject), __instance?.gameObject);
    }
    private static void Postfix_EquipmentAction()
    {
        GenerationAndMaintenanceHandler.InvalidateEquipmentCache();
        _active?._navigator.ScheduleRescan(160);
    }
    private static void Postfix_EquipmentTreeRenewInfos()
    {
        GenerationAndMaintenanceHandler.InvalidateEquipmentCache();
        FocusNavigator.BumpTopologyVersion();
    }
    private static void Postfix_SkillPopupInit(SkillPopupObject __instance)
    {
        GenerationAndMaintenanceHandler.InvalidateEquipmentCache();
        _active?._monitor.OnPopupOpened(nameof(SkillPopupObject), __instance?.gameObject);
    }

    private static void Postfix_AreaSelectionPopupInit(AreaSelectionPopup __instance) => _active?._meta.OnAreaPopupOpened(__instance);
    private static void Postfix_CollectionSetPanelActive() => _active?._navigator.ScheduleRescan(240);
    private static void Postfix_ExplorerDirectoryStart(ExplorerDirectoryLoader __instance) => _active?._monitor.OnPopupOpened(nameof(ExplorerDirectoryLoader), __instance?.gameObject);
    private static void Postfix_ExplorerInfoInit(ExplorerInfoLoader __instance) => _active?._meta.OnExplorerInfoInitialized(__instance);
    private static void Postfix_AchievementShopRefresh(ENUM_SHOP_CATEGORIES category) => _active?._meta.OnAchievementShopRefreshed(category);
    private static void Postfix_AchPortraitPopupInit(AchievementShopPortraitPopup __instance) => _active?._monitor.OnPopupOpened(nameof(AchievementShopPortraitPopup), __instance?.gameObject);
    private static void Postfix_AchSkillPopupInit(AchievementShopSkillPopup __instance) => _active?._monitor.OnPopupOpened(nameof(AchievementShopSkillPopup), __instance?.gameObject);
    private static void Postfix_AchStarterPackPopupInit(AchievementShopStarterPackPopup __instance) => _active?._monitor.OnPopupOpened(nameof(AchievementShopStarterPackPopup), __instance?.gameObject);
    private static void Postfix_AchEquipPopupInit(AchievementShopEquipmentPopup __instance) => _active?._monitor.OnPopupOpened(nameof(AchievementShopEquipmentPopup), __instance?.gameObject);
    private static void Postfix_DlcShopItemPanelUpdate(DlcShopItemPanel __instance)
    {
        if (_active == null || __instance == null) return;
        _active._navigator.ScheduleRescan(180);
        if (_active._monitor.IsWithinDlcShopSettleWindow)
            return;

        string name = RichTextCleaner.Clean(__instance.productNameText?.text);
        if (string.IsNullOrWhiteSpace(name))
            name = RichTextCleaner.StripAllTags(__instance.dlcShopItemData?.name);
        if (string.IsNullOrWhiteSpace(name))
            name = RichTextCleaner.StripAllTags(__instance.currentDlcShopObject?.dlcShopItemData?.name);
        string status = RichTextCleaner.Clean(__instance.currentStatusText?.text);
        string desc = RichTextCleaner.Clean(__instance.productDescriptionText?.text);
        string msg = string.Join("，", new[] { name, status, desc }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(msg))
        {
            _active._navigator.SuppressNextActionEchoIfActivating();
            _active._host.Speak(msg, interrupt: true, channel: "action");
        }
    }

    private static void Postfix_DlcBellaSetRandomText(DlcShopBellaText __instance)
    {
        if (_active == null || __instance == null) return;
        if (_active._monitor.IsWithinDlcShopSettleWindow) return;
        string quote = RichTextCleaner.Clean(__instance.bellaCommentText?.text);
        if (string.IsNullOrWhiteSpace(quote)) return;
        _active._navigator.SuppressNextActionEchoIfActivating();
        _active._host.Speak(GameLocale.FmtMsg("dlc_bella_reply_fmt", new { quote }), interrupt: true, channel: "action");
        _active._navigator.ScheduleRescan(120);
    }

    private static void Postfix_DlcPurchaseSteam()
    {
        if (_active == null) return;
        try
        {
            if (!SteamManager.Initialized)
            {
                _active._navigator.SuppressNextActionEchoIfActivating();
                _active._host.Speak(GameLocale.Msg("dlc_steam_not_initialized"), interrupt: true, channel: "action");
                return;
            }
        }
        catch { }
        _active._monitor.NotifyDlcSteamPurchaseStarted();
    }
    private static void Postfix_DlcPopupPanelInit(DlcPopupPanel __instance) => _active?._monitor.OnPopupOpened(nameof(DlcPopupPanel), __instance?.gameObject);
    private static void Postfix_UnlockContentsPopup(UnlockContentsPopupObject __instance) => _active?._monitor.OnPopupOpened(nameof(UnlockContentsPopupObject), __instance?.gameObject);
    private static void Postfix_EndingLoad(EndingPanelController __instance) => _active?._meta.OnEndingLoaded(__instance);
    private static void Postfix_EndingSelectPanel(EndingPanelController __instance) => _active?._meta.OnEndingLoaded(__instance);
    private static void Postfix_MiniGameEvidenceInit(MiniGame_Evidence __instance) => _active?._meta.OnMiniGameStarted(GameLocale.Msg("meta_evidence_prompt"), RichTextCleaner.Clean(__instance?.questionText?.text));
    private static void Postfix_MiniGameHerbInit(MiniGame_HerbMix __instance) => _active?._meta.OnMiniGameStarted(GameLocale.Msg("meta_herb_prompt"), RichTextCleaner.Clean(__instance?.controller?.guideText?.text));
    private static void Postfix_MiniGameLockPickStart() => _active?._meta.OnMiniGameStarted(GameLocale.Msg("meta_lockpick_title"), GameLocale.Msg("meta_lockpick_guide"));
    private static void Postfix_MiniGame3101408Start(MiniGame_3101408 __instance) => _active?._meta.OnMiniGame3101408Started(__instance);
    private static void Postfix_MiniGame1510199Enable(MiniGame_1510199 __instance) => _active?._meta.OnMiniGameStarted(string.Empty, RichTextCleaner.Clean(__instance?.contentText?.text));
    private static void Postfix_MiniGame1520115Enable(MiniGame_1520115 __instance) => _active?._meta.OnMiniGameStarted(string.Empty, RichTextCleaner.Clean(__instance?.contentText?.text));
    private static void Postfix_MiniGame1590310Enable(MiniGame_1590310 __instance) => _active?._meta.OnMiniGameStarted(string.Empty, RichTextCleaner.Clean(__instance?.contentText?.text));

    private static void Postfix_TutorialStarted(TutorialController __instance) => _active?._overlays.OnTutorialStarted(__instance);
    private static void Postfix_TutorialProcess(TutorialController __instance, TutorialObject tutorialObj) => _active?._overlays.OnTutorialStep(__instance, tutorialObj);
    private static void Postfix_TutorialEndPopupStart(TutorialEndMessagePopup __instance) => _active?._overlays.OnTutorialEndPopup(__instance);
    private static void Postfix_EventHintManagerInit(EventHintManager __instance) => _active?._overlays.OnEventHintOpened(__instance);
    private static void Postfix_UIBarMapStart(UIBarMapController __instance) => _active?._overlays.OnUIBarMapOpened(__instance);
    private static void Postfix_UIBarOpenEventHint(UIBarController __instance) => _active?._overlays.OnUIBarPopupOpened(nameof(EventHintManager), __instance?.eventHintPopupObject);
    private static void Postfix_UIBarOpenMap(UIBarController __instance) => _active?._overlays.OnUIBarPopupOpened(nameof(UIBarMapController), __instance?.mapPopupObject);
    private static void Postfix_UIBarOpenCharInfo(UIBarController __instance) => _active?._monitor.OnPopupOpened(nameof(UIBarCharacterInfoUIController), __instance?.characterInfoPopupObject);
    private static void Postfix_TrailerSetClip(TrailerVideo __instance) => _active?._overlays.OnTrailerStarted(__instance);
    private static void Postfix_EndingTrailerThanksStart(EndingTrailerThanksString __instance) => _active?._overlays.OnEndingThanksShown(__instance);

    private static void Postfix_PushPopup(IPopup? popup)
    {
        if (_active == null) return;
        var objBase = popup as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
        var comp = objBase?.TryCast<Component>();
        string name = comp != null ? comp.GetIl2CppType().Name : nameof(IPopup);
        if (comp != null)
            name = SceneAndPopupMonitor.ResolvePopupHint(name, comp.gameObject);
        _active._monitor.OnPopupOpened(name, comp != null ? comp.gameObject : null);
    }

    private static bool Prefix_GameManagerUpdate()
    {
        if (_active == null || _active._modPaused)
            return true;

        if (FocusNavigator.IsEditingTextField())
            return false;

        if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
        {
            var cur = GameManager.currentNameInputPopup;
            if (cur != null)
            {
                _stashedNamePopup = cur;
                GameManager.currentNameInputPopup = null;
            }
        }
        return true;
    }

    private static void Postfix_GameManagerUpdate()
    {
        if (_stashedNamePopup != null)
        {
            GameManager.currentNameInputPopup = _stashedNamePopup;
            _stashedNamePopup = null;
        }
    }

    private static void Postfix_PopPopup() => _active?._monitor.OnPopupClosed();
    private static bool Prefix_GameManagerClosePopup(ref bool __result)
    {
        if (!FocusNavigator.ShouldSuppressNativeClosePopup())
            return true;

        __result = true;
        return false;
    }
    private static void Postfix_GameManagerClosePopup() => FocusNavigator.NotifyGamePopupChangedFrame();
    private static void Postfix_SelectableOnPointerEnter(Selectable __instance, PointerEventData? eventData) => _active?._navigator.NotifyHovered(__instance);
}
