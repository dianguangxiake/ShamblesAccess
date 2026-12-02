using System.Text;
using System.Text.RegularExpressions;
using ShamblesAccess.Contracts;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

internal sealed class MetaMenusAndMapHandler
{
    private readonly IModHost _host;
    private readonly FocusNavigator _navigator;

    private bool _endingInitialSpoken;
    private DateTime _pendingEndingSummaryAtUtc = DateTime.MinValue;
    private bool _endingAnimActive;
    private bool _endingAnimPlaying;
    private bool _endingClaimed;
    private float? _lockPickTargetAngle;
    private int _achShopRefreshSeq;
    private static readonly Dictionary<int, string> _areaNameCache = new();
    private static readonly Dictionary<int, (MetaRole Role, bool FlagA, bool FlagB)> _metaItemMeta = new();

    private enum MetaRole
    {
        None = 0,
        Item = 1,
        TabOrNav = 2
    }

    private enum MetaSurface
    {
        None = 0,
        AchievementShop,
        DlcShop,
        Collection,
        AreaSelection
    }

    private enum AchShopZoneMode
    {
        All = 0,
        AffordableOnly = 1,
        ItemsOnly = 2,
        TabsAndNav = 3
    }

    private enum DlcShopZoneMode
    {
        All = 0,
        UnpurchasedOnly = 1,
        OwnedOnly = 2,
        DetailAndActions = 3
    }

    private enum CollectionZoneMode
    {
        All = 0,
        ItemsOnly = 1,
        TabsAndSort = 2
    }

    private enum AreaMapZoneMode
    {
        All = 0,
        AreasOnly = 1,
        UnexploredAreas = 2,
        HudAndNav = 3
    }

    private AchShopZoneMode _achShopZoneMode = AchShopZoneMode.All;
    private DlcShopZoneMode _dlcShopZoneMode = DlcShopZoneMode.All;
    private CollectionZoneMode _collectionZoneMode = CollectionZoneMode.All;
    private AreaMapZoneMode _areaZoneMode = AreaMapZoneMode.All;
    private string _lastMetaScene = string.Empty;
    private int _lastFilteredRealCount;

    public static void InvalidateStaticCaches()
    {
        _areaNameCache.Clear();
        _metaItemMeta.Clear();
    }

    public MetaMenusAndMapHandler(IModHost host, FocusNavigator navigator)
    {
        _host = host;
        _navigator = navigator;
    }

    public void ResetEndingState()
    {
        _endingInitialSpoken = false;
        _pendingEndingSummaryAtUtc = DateTime.MinValue;
        _endingAnimActive = false;
        _endingAnimPlaying = false;
        _endingClaimed = false;
    }

    public void OnUpdate()
    {
        if (_lockPickTargetAngle.HasValue)
        {
            var lp = UnityEngine.Object.FindObjectOfType<MiniGame_LockPick>();
            if (lp != null && lp.gameObject.activeInHierarchy && lp.lockPickImageRect != null)
                lp.lockPickImageRect.localEulerAngles = new Vector3(0f, 0f, _lockPickTargetAngle.Value);
            else
                _lockPickTargetAngle = null;
        }

        string scene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (scene is not ("Ending" or "EndingTrailer"))
        {
            if (_endingInitialSpoken || _pendingEndingSummaryAtUtc != DateTime.MinValue || _endingAnimActive)
                ResetEndingState();
            return;
        }

        if (_pendingEndingSummaryAtUtc != DateTime.MinValue && DateTime.UtcNow >= _pendingEndingSummaryAtUtc)
        {
            _pendingEndingSummaryAtUtc = DateTime.MinValue;
            if (!_endingInitialSpoken)
            {
                _endingInitialSpoken = true;
                var ep = FindEndingPanelController();
                string summary = ep != null ? BuildEndingSummary(ep) : string.Empty;
                if (!string.IsNullOrWhiteSpace(summary))
                    _host.Speak(summary, interrupt: false, channel: "scene");
                _navigator.ScheduleRescan(120);
            }
        }

        var anim = UnityEngine.Object.FindObjectOfType<EndingPanelAnimation>();
        if (anim == null) return;

        if (!_endingAnimActive && anim.isPanelActive)
        {
            _endingAnimActive = true;
            _endingAnimPlaying = anim.isAnimationPlaying;
            _endingClaimed = false;
            _host.Speak(GameLocale.Msg("ending_calculating"), interrupt: true, channel: "scene");
            _navigator.ScheduleRescan(120, FocusKind.EndingPrimary);
        }
        else if (_endingAnimActive && !anim.isPanelActive)
        {
            _endingAnimActive = false;
            _endingAnimPlaying = false;
            var ep = FindEndingPanelController();
            string summary = ep != null ? BuildEndingSummary(ep) : string.Empty;
            if (!string.IsNullOrWhiteSpace(summary))
                _host.Speak(summary, interrupt: true, channel: "scene");
            _navigator.ScheduleRescan(160);
        }
        else if (_endingAnimActive)
        {
            if (_endingAnimPlaying && !anim.isAnimationPlaying)
            {
                _endingAnimPlaying = false;
                bool backReady = anim.backButton != null && anim.backButton.gameObject.activeInHierarchy && anim.backButton.IsInteractable();
                bool getPtReady = anim.getPointButton != null && anim.getPointButton.gameObject.activeInHierarchy && anim.getPointButton.IsInteractable();
                if (backReady && !getPtReady && !_endingClaimed)
                {
                    _endingClaimed = true;
                    _host.Speak(GameLocale.Msg("ending_points_claimed"), interrupt: true, channel: "scene");
                }
                else
                {
                    string breakdown = BuildEndingAnimationSummary(anim);
                    if (!string.IsNullOrWhiteSpace(breakdown))
                        _host.Speak(breakdown, interrupt: true, channel: "scene");
                }
                _navigator.ScheduleRescan(80, FocusKind.EndingPrimary);
            }
            else if (!_endingAnimPlaying && anim.isAnimationPlaying)
            {
                _endingAnimPlaying = true;
                _navigator.ScheduleRescan(80);
            }
        }
    }

    public void OnAreaPopupOpened(AreaSelectionPopup? popup)
    {
        if (popup == null) return;
        _navigator.SuppressNextActionEchoIfActivating();
        string name = RichTextCleaner.Clean(popup.areaName?.text);
        string cur = RichTextCleaner.Clean(popup.currentArea?.text);
        string desc = RichTextCleaner.Clean(popup.areaDescrible?.text);
        bool canEnter = popup.enterButton != null && popup.enterButton.IsInteractable();
        ModDebugLog.Write("POPUP", $"AreaSelectionPopup opened: name={name} cur={cur} canEnter={canEnter}");
        string tail = GameLocale.Msg(canEnter ? "meta_area_can_enter" : "meta_area_locked");
        string body = string.Join("，", new[] { name, cur, desc }.Where(s => !string.IsNullOrWhiteSpace(s)));
        _host.Speak(
            string.IsNullOrWhiteSpace(body)
                ? GameLocale.Msg("meta_area_default")
                : GameLocale.FmtMsg("meta_area_body_fmt", new { body, tail }),
            interrupt: true,
            channel: "popup");
        _navigator.ScheduleRescan(220);
    }

    public void OnEndingLoaded(EndingPanelController? panel)
    {
        if (panel == null) return;
        if (!_endingInitialSpoken)
        {
            // EndingPanelController.Start invokes LoadEnding + SelectPanel before SceneAndPopupMonitor
            // sees the active scene change; defer briefly so it queues cleanly after scene entry.
            if (_pendingEndingSummaryAtUtc == DateTime.MinValue)
                _pendingEndingSummaryAtUtc = DateTime.UtcNow.AddMilliseconds(220);
            return;
        }

        string summary = BuildEndingSummary(panel);
        if (!string.IsNullOrWhiteSpace(summary))
            _host.Speak(summary, interrupt: true, channel: "scene");
        _navigator.ScheduleRescan(220);
    }

    public void OnAchievementShopRefreshed(ENUM_SHOP_CATEGORIES cat)
    {
        _achShopRefreshSeq++;
        if (_achShopZoneMode == AchShopZoneMode.TabsAndNav)
            _achShopZoneMode = AchShopZoneMode.All;
        string raw = cat.ToString();
        string catName = GameLocale.EnumLabel("shop_categories", raw);
        if (catName == raw) catName = GameLocale.Msg("shop_cat_default");
        _host.Speak(GameLocale.FmtMsg("meta_shop_switch_fmt", new { cat = catName }), interrupt: true, channel: "action");
        _navigator.ScheduleRescan(220, FocusKind.AchievementShopItem);
    }

    public void OnMiniGameStarted(string title, string detail)
    {
        _lockPickTargetAngle = null;
        string msg = string.IsNullOrWhiteSpace(detail) ? title : $"{title}：{detail}";
        _host.Speak(msg, interrupt: true, channel: "popup");
        _navigator.ScheduleRescan(260, FocusKind.MiniGameItem);
    }

    public void OnExplorerInfoInitialized(ExplorerInfoLoader? loader)
    {
        if (loader == null) return;
        try
        {
            string info = RichTextCleaner.Clean(loader.explorerInfoText?.text);
            var endTitles = new List<string>();
            if (loader.endingObjectList != null)
            {
                for (int i = 0; i < loader.endingObjectList.Count; i++)
                {
                    var go = loader.endingObjectList[i];
                    if (go == null || !go.activeInHierarchy) continue;
                    var eo = go.GetComponent<ExplorerEndingObject>();
                    string t = RichTextCleaner.Clean(eo?.endingTitle?.text);
                    if (!string.IsNullOrWhiteSpace(t))
                        endTitles.Add(t);
                }
            }
            string endHeader = RichTextCleaner.Clean(loader.endingTitleText?.text);
            string endings = endTitles.Count > 0
                ? $"，{(string.IsNullOrWhiteSpace(endHeader) ? GameLocale.Msg("col_ending_label") : endHeader)}：{string.Join("、", endTitles)}"
                : string.Empty;
            string stats = RichTextCleaner.Clean(loader.statisticsText?.text);
            string statsPart = string.IsNullOrWhiteSpace(stats) ? string.Empty : $"，{stats}";
            _host.Speak(GameLocale.FmtMsg("explorer_info_open_fmt", new { info, endings, stats = statsPart }), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(220);
        }
        catch { }
    }

    public void OnMiniGame3101408Started(MiniGame_3101408? mg)
    {
        if (mg == null) return;
        try
        {
            string gold = RichTextCleaner.Clean(mg.goldAmountText?.text);
            string content = FocusNavigator.ExtractGameObjectLabel(mg.gameObject);
            _host.Speak(GameLocale.FmtMsg("minigame_3101408_open_fmt", new { content, gold }), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(240);
        }
        catch { }
    }

    private static bool HasVisibleComponent<T>() where T : Component
    {
        var arr = UnityEngine.Object.FindObjectsOfType<T>();
        if (arr == null) return false;
        foreach (var c in arr)
        {
            if (c != null && c.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(c.transform))
                return true;
        }
        return false;
    }

    private static bool HasActiveDlcPurchasePopup()
    {
        var arr = UnityEngine.Object.FindObjectsOfType<DlcShopPurchaseProductPopupManager>();
        if (arr == null) return false;
        foreach (var mgr in arr)
        {
            if (mgr == null || !mgr.gameObject.activeInHierarchy) continue;
            if (mgr.currentPopup != null && mgr.currentPopup.activeInHierarchy && FocusNavigator.IsStrictlyVisible(mgr.currentPopup.transform))
                return true;
            if (mgr.blockInputImage != null && mgr.blockInputImage.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(mgr.blockInputImage.transform))
                return true;
        }
        return false;
    }

    private static bool HasGlobalOrCommonOverlayBlocker()
    {
        if (HasVisibleComponent<OptionPopup>() ||
            HasVisibleComponent<AlertPopup>() ||
            HasVisibleComponent<ButtonPopup>() ||
            HasVisibleComponent<ErrorPopupController>() ||
            HasVisibleComponent<EventHintManager>() ||
            TutorialAndOverlayHandler.IsTrailerOverlayActive() ||
            HasVisibleComponent<UIBarCharacterInfoUIController>() ||
            HasVisibleComponent<UIBarMapController>() ||
            HasVisibleComponent<CurrentDeckPopupController>() ||
            HasVisibleComponent<SelectedStarterPackLoader>() ||
            HasVisibleComponent<EquipmentEffectPopup>() ||
            HasVisibleComponent<ExplorerDirectoryLoader>() ||
            HasVisibleComponent<ExplorerInfoLoader>())
            return true;

        var unlocks = UnityEngine.Object.FindObjectsOfType<UnlockContentsPopupObject>();
        if (unlocks != null)
        {
            foreach (var up in unlocks)
            {
                if (up != null && up.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(up.transform) &&
                    up.isActivated && !up.isClosed)
                    return true;
            }
        }

        return TutorialAndOverlayHandler.IsTutorialOverlayActive();
    }

    private static bool HasBlockingMetaPopup(MetaSurface surface)
    {
        if (HasGlobalOrCommonOverlayBlocker())
            return true;

        switch (surface)
        {
            case MetaSurface.AchievementShop:
                return HasVisibleComponent<AchievementShopPortraitPopup>() ||
                       HasVisibleComponent<AchievementShopSkillPopup>() ||
                       HasVisibleComponent<AchievementShopStarterPackPopup>() ||
                       HasVisibleComponent<AchievementShopEquipmentPopup>() ||
                       HasVisibleComponent<StartingEquipmentPopup>();
            case MetaSurface.DlcShop:
                if (HasActiveDlcPurchasePopup() ||
                    HasVisibleComponent<DlcShopItemPopup>() ||
                    HasVisibleComponent<DlcDescriptionPopup>() ||
                    HasVisibleComponent<DlcPopupPanel>())
                    return true;
                FocusNavigator.GetActiveDlcModalRoots(out var termsPanel, out var agreePanel);
                return termsPanel != null || agreePanel != null;
            case MetaSurface.Collection:
                return HasVisibleComponent<CharacterCollectionPopup>() ||
                       HasVisibleComponent<EndingCollectionPopup>() ||
                       HasVisibleComponent<JournalCollectionPopup>() ||
                       HasVisibleComponent<PopupObject>();
            case MetaSurface.AreaSelection:
                return HasVisibleComponent<AreaSelectionPopup>() ||
                       HasVisibleComponent<ContinueExplorePopup>() ||
                       HasVisibleComponent<AreaSelectionReturnToBunkerPopup>();
            default:
                return false;
        }
    }

    private MetaSurface DetectMetaSceneSurface()
    {
        string scene = FocusNavigator.GetActiveSceneName();
        if (!string.Equals(scene, _lastMetaScene, StringComparison.Ordinal))
        {
            _lastMetaScene = scene;
            _achShopZoneMode = AchShopZoneMode.All;
            _dlcShopZoneMode = DlcShopZoneMode.All;
            _collectionZoneMode = CollectionZoneMode.All;
            _areaZoneMode = AreaMapZoneMode.All;
        }

        return scene switch
        {
            "AchievementShop" => MetaSurface.AchievementShop,
            "DlcShop" => MetaSurface.DlcShop,
            "Collection" => MetaSurface.Collection,
            "AreaSelection" => MetaSurface.AreaSelection,
            _ => MetaSurface.None
        };
    }

    private string GetCurrentZoneModeLabel(MetaSurface surface) => surface switch
    {
        MetaSurface.AchievementShop => _achShopZoneMode switch
        {
            AchShopZoneMode.AffordableOnly => GameLocale.Msg("zone_ach_affordable"),
            AchShopZoneMode.ItemsOnly => GameLocale.Msg("zone_ach_items"),
            AchShopZoneMode.TabsAndNav => GameLocale.Msg("zone_ach_tabs"),
            _ => GameLocale.Msg("zone_ach_all")
        },
        MetaSurface.DlcShop => _dlcShopZoneMode switch
        {
            DlcShopZoneMode.UnpurchasedOnly => GameLocale.Msg("zone_dlc_unpurchased"),
            DlcShopZoneMode.OwnedOnly => GameLocale.Msg("zone_dlc_owned"),
            DlcShopZoneMode.DetailAndActions => GameLocale.Msg("zone_dlc_actions"),
            _ => GameLocale.Msg("zone_dlc_all")
        },
        MetaSurface.Collection => _collectionZoneMode switch
        {
            CollectionZoneMode.ItemsOnly => GameLocale.Msg("zone_col_items"),
            CollectionZoneMode.TabsAndSort => GameLocale.Msg("zone_col_tabs"),
            _ => GameLocale.Msg("zone_col_all")
        },
        MetaSurface.AreaSelection => _areaZoneMode switch
        {
            AreaMapZoneMode.AreasOnly => GameLocale.Msg("zone_area_nodes"),
            AreaMapZoneMode.UnexploredAreas => GameLocale.Msg("zone_area_unexplored"),
            AreaMapZoneMode.HudAndNav => GameLocale.Msg("zone_area_hud"),
            _ => GameLocale.Msg("zone_area_all")
        },
        _ => string.Empty
    };

    private static GameObject? FindMetaAnchorObject(MetaSurface surface)
    {
        GameObject? go = surface switch
        {
            MetaSurface.AchievementShop => UnityEngine.Object.FindObjectOfType<AchievementShopItemGenerator>()?.gameObject,
            MetaSurface.DlcShop => UnityEngine.Object.FindObjectOfType<DlcShopManager>()?.gameObject ?? FocusNavigator.GetCachedDlcShopItemPanel()?.gameObject,
            MetaSurface.AreaSelection => UnityEngine.Object.FindObjectOfType<AreaSelectionController>()?.gameObject,
            _ => null
        };
        if (go != null) return go;
        return UnityEngine.Object.FindObjectOfType<GoBack>()?.gameObject ??
               UnityEngine.Object.FindObjectOfType<Canvas>()?.gameObject;
    }

    public bool TryHandleMetaHotkey()
    {
        bool isF = Input.GetKeyDown(KeyCode.F);
        bool isPrevTab = Input.GetKeyDown(KeyCode.LeftBracket);
        bool isNextTab = Input.GetKeyDown(KeyCode.RightBracket);
        if (!isF && !isPrevTab && !isNextTab)
            return false;

        MetaSurface surface = DetectMetaSceneSurface();
        if (surface == MetaSurface.None)
            return false;

        if (!isF && surface != MetaSurface.AchievementShop)
            return false;

        if (HasVisibleComponent<OptionPopup>() ||
            HasVisibleComponent<AlertPopup>() ||
            HasVisibleComponent<ButtonPopup>() ||
            HasVisibleComponent<ErrorPopupController>() ||
            HasVisibleComponent<EventHintManager>() ||
            TutorialAndOverlayHandler.IsTrailerOverlayActive())
            return false;

        if (HasBlockingMetaPopup(surface) || _navigator.CurrentItems.Any(e => e.LayerPriority >= 10000))
        {
            _host.Speak(GameLocale.Msg("prep_tab_close_popup_first"), interrupt: true, channel: "focus");
            return true;
        }

        if (isPrevTab || isNextTab)
            return TrySwitchAchievementCategory(isNextTab ? 1 : -1);

        switch (surface)
        {
            case MetaSurface.AchievementShop:
                _achShopZoneMode = (AchShopZoneMode)(((int)_achShopZoneMode + 1) % 4);
                break;
            case MetaSurface.DlcShop:
                _dlcShopZoneMode = (DlcShopZoneMode)(((int)_dlcShopZoneMode + 1) % 4);
                break;
            case MetaSurface.Collection:
                _collectionZoneMode = (CollectionZoneMode)(((int)_collectionZoneMode + 1) % 3);
                break;
            case MetaSurface.AreaSelection:
                _areaZoneMode = (AreaMapZoneMode)(((int)_areaZoneMode + 1) % 4);
                break;
        }

        FocusNavigator.BumpTopologyVersion();
        var items = _navigator.RefreshItems(keepCurrent: false);
        int count = _lastFilteredRealCount > 0 ? _lastFilteredRealCount : (items.Count > 1 ? items.Count : _lastFilteredRealCount);
        string modeLabel = GetCurrentZoneModeLabel(surface);
        _host.Speak(GameLocale.FmtMsg("prep_zone_switched_fmt", new { mode = modeLabel, count }), interrupt: true, channel: "focus");
        return true;
    }

    public void FilterMetaFocusEntries(List<FocusEntry> topLayer, int maxBoost)
    {
        if (maxBoost > 0)
            return;

        for (int i = 0; i < topLayer.Count; i++)
        {
            var kind = topLayer[i].Kind;
            if (kind == FocusKind.TutorialStep || kind == FocusKind.TrailerControl)
                return;
        }

        MetaSurface surface = DetectMetaSceneSurface();
        if (surface == MetaSurface.None || HasBlockingMetaPopup(surface))
            return;

        bool isDefaultAll = surface switch
        {
            MetaSurface.AchievementShop => _achShopZoneMode == AchShopZoneMode.All,
            MetaSurface.DlcShop => _dlcShopZoneMode == DlcShopZoneMode.All,
            MetaSurface.Collection => _collectionZoneMode == CollectionZoneMode.All,
            MetaSurface.AreaSelection => _areaZoneMode == AreaMapZoneMode.All,
            _ => true
        };
        if (isDefaultAll)
        {
            _lastFilteredRealCount = topLayer.Count;
            return;
        }

        var kept = new List<FocusEntry>(topLayer.Count);
        for (int i = 0; i < topLayer.Count; i++)
        {
            var entry = topLayer[i];
            _metaItemMeta.TryGetValue(entry.InstanceId, out var meta);

            bool keep = surface switch
            {
                MetaSurface.AchievementShop => _achShopZoneMode switch
                {
                    AchShopZoneMode.AffordableOnly => entry.Kind == FocusKind.AchievementShopItem && meta.FlagA,
                    AchShopZoneMode.ItemsOnly => entry.Kind == FocusKind.AchievementShopItem,
                    AchShopZoneMode.TabsAndNav => entry.Kind != FocusKind.AchievementShopItem,
                    _ => true
                },
                MetaSurface.DlcShop => _dlcShopZoneMode switch
                {
                    DlcShopZoneMode.UnpurchasedOnly => entry.Kind == FocusKind.DlcItem && meta.FlagA,
                    DlcShopZoneMode.OwnedOnly => entry.Kind == FocusKind.DlcItem && meta.FlagB,
                    DlcShopZoneMode.DetailAndActions => entry.Kind != FocusKind.DlcItem,
                    _ => true
                },
                MetaSurface.Collection => _collectionZoneMode switch
                {
                    CollectionZoneMode.ItemsOnly => entry.Kind == FocusKind.CollectionItem,
                    CollectionZoneMode.TabsAndSort => entry.Kind != FocusKind.CollectionItem,
                    _ => true
                },
                MetaSurface.AreaSelection => _areaZoneMode switch
                {
                    AreaMapZoneMode.AreasOnly => entry.Kind == FocusKind.AreaNodeItem,
                    AreaMapZoneMode.UnexploredAreas => entry.Kind == FocusKind.AreaNodeItem && meta.FlagA,
                    AreaMapZoneMode.HudAndNav => entry.Kind != FocusKind.AreaNodeItem,
                    _ => true
                },
                _ => true
            };

            if (keep)
                kept.Add(entry);
        }

        _lastFilteredRealCount = kept.Count;
        topLayer.Clear();
        if (kept.Count > 0)
        {
            topLayer.AddRange(kept);
            return;
        }

        GameObject? anchor = FindMetaAnchorObject(surface);
        if (anchor != null)
        {
            string modeLabel = GetCurrentZoneModeLabel(surface);
            topLayer.Add(FocusNavigator.BuildEntry(
                anchor,
                null,
                FocusKind.InfoCard,
                true,
                GameLocale.FmtMsg("zone_empty_placeholder_fmt", new { mode = modeLabel }),
                customActivator: e => e.Label,
                modalBoostOverride: 0,
                sortGroup: 1,
                sortOrder: 0));
        }
    }

    public bool CollectMetaAndMapControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        _metaItemMeta.Clear();
        string scene = FocusNavigator.GetActiveSceneName();
        bool anyScene = string.IsNullOrEmpty(scene);
        bool isBattleOrLoading = !anyScene && (string.Equals(scene, "Battle", StringComparison.Ordinal) || string.Equals(scene, "LoadingScene", StringComparison.Ordinal));

        if (anyScene || string.Equals(scene, "AreaSelection", StringComparison.Ordinal))
            CollectAreaNodes(candidates, coveredGoIds);
        if (anyScene || string.Equals(scene, "Collection", StringComparison.Ordinal))
        {
            CollectCollectionItems(candidates, coveredGoIds);
            CollectRearrangeSelections(candidates, coveredGoIds);
        }
        if (anyScene || string.Equals(scene, "AchievementShop", StringComparison.Ordinal))
        {
            CollectAchievementShopItems(candidates, coveredGoIds);
            CollectAchievementEquipmentPopupInspectables(candidates, coveredGoIds);
        }
        if (anyScene || string.Equals(scene, "DlcShop", StringComparison.Ordinal))
            CollectDlcShopItems(candidates, coveredGoIds);
        if (!isBattleOrLoading)
            CollectUnlockContentsPopups(candidates, coveredGoIds);
        if (anyScene || string.Equals(scene, "Ending", StringComparison.OrdinalIgnoreCase) || string.Equals(scene, "EndingTrailer", StringComparison.OrdinalIgnoreCase))
            CollectEndingControls(candidates, coveredGoIds);
        if (anyScene || string.Equals(scene, "InsideArea", StringComparison.Ordinal))
            CollectMiniGames(candidates, coveredGoIds);
        return false;
    }

    private static List<(AreaNode Node, bool InCtrlList)> GatherAllAreaNodes(out AreaSelectionController? areaCtrl)
    {
        areaCtrl = UnityEngine.Object.FindObjectOfType<AreaSelectionController>();
        var collected = new List<(AreaNode Node, bool InCtrlList)>();
        var seenIds = new HashSet<int>();

        if (areaCtrl != null)
        {
            var ctrlNodes = areaCtrl.NodeList;
            if (ctrlNodes != null)
            {
                for (int i = 0; i < ctrlNodes.Count; i++)
                {
                    var node = ctrlNodes[i];
                    if (node == null) continue;
                    int nid = node.GetInstanceID();
                    if (seenIds.Add(nid))
                        collected.Add((node, true));
                }
            }
        }

        var sceneNodes = UnityEngine.Object.FindObjectsOfType<AreaNode>(true);
        if (sceneNodes != null)
        {
            foreach (var node in sceneNodes)
            {
                if (node == null) continue;
                int nid = node.GetInstanceID();
                if (seenIds.Add(nid))
                    collected.Add((node, false));
            }
        }

        return collected;
    }

    private static bool ShouldCollectAreaNode(
        AreaNode node,
        bool inCtrlList,
        AreaSelectionController? areaCtrl,
        out string skipReason)
    {
        if (areaCtrl != null)
        {
            if (!inCtrlList && !node.transform.IsChildOf(areaCtrl.transform))
            {
                skipReason = "not_in_ctrl";
                return false;
            }
        }
        else if (node.transform.parent == null || !node.transform.parent.gameObject.activeInHierarchy)
        {
            skipReason = "inactive_parent";
            return false;
        }

        if (node.isInvisiableArea) { skipReason = "invisible"; return false; }
        if (node.noDataArea) { skipReason = "no_data"; return false; }
        if (node.isCovered) { skipReason = "covered"; return false; }
        if (node.currentNodeStatus == ENUM_CURRENT_NODE_STATUS.DISABLED) { skipReason = "disabled"; return false; }

        var btn = node.selectAreaButton;
        if (btn == null) { skipReason = "no_btn"; return false; }
        if (!btn.interactable) { skipReason = "btn_not_interactable"; return false; }

        skipReason = string.Empty;
        return true;
    }

    internal static bool IsAreaNodeNavigable(GameObject? go)
    {
        if (go == null) return false;
        var node = go.GetComponent<AreaNode>() ?? go.GetComponentInParent<AreaNode>();
        if (node == null) return false;
        var areaCtrl = node.areaNodeController ?? UnityEngine.Object.FindObjectOfType<AreaSelectionController>();
        if (areaCtrl != null && (!areaCtrl.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(areaCtrl.transform)))
            return false;
        return ShouldCollectAreaNode(node, true, areaCtrl, out _);
    }

    private static string ResolveAreaNodeName(int areaNumber)
    {
        if (_areaNameCache.TryGetValue(areaNumber, out string? areaName) && !string.IsNullOrWhiteSpace(areaName))
            return areaName;

        areaName = GameLocale.FmtMsg("meta_area_num_fmt", new { num = areaNumber });
        try
        {
            var area = AreaDao.GetArea(new Il2CppSystem.Nullable<int>(areaNumber));
            string n = RichTextCleaner.StripAllTags(area?.name);
            if (!string.IsNullOrWhiteSpace(n))
            {
                areaName = n;
                _areaNameCache[areaNumber] = areaName;
            }
        }
        catch { }
        return areaName;
    }

    private static int ComputeAreaSortOrder(AreaNode node, AreaSelectionController? areaCtrl)
    {
        try
        {
            Transform? mapRef = (Transform?)areaCtrl?.mapRectTransform ?? areaCtrl?.transform ?? node.transform.parent;
            Vector3 local = mapRef != null ? mapRef.InverseTransformPoint(node.transform.position) : node.transform.localPosition;
            int row = Math.Clamp(Mathf.RoundToInt(-local.y / 40f), -20000, 20000);
            int col = Math.Clamp(Mathf.RoundToInt(local.x), -4999, 4999);
            return row * 10000 + col;
        }
        catch
        {
            return node.areaNumber;
        }
    }

    private static string? ActivateAreaNode(AreaNode? node, Button? btn, AreaSelectionController? areaCtrl, FocusEntry entry)
    {
        if (node == null || btn == null) return null;

        ModDebugLog.Write(
            "AREA",
            $"Activate num={node.areaNumber} type={node.areaType} status={node.currentNodeStatus} act={node.gameObject.activeInHierarchy}");

        // If this node belongs to another zoom tier (fade-hidden by OnFadeStatusChange), switch zoom visually too.
        if (areaCtrl != null && !node.gameObject.activeInHierarchy)
        {
            try
            {
                ENUM_ZOOM_LEVEL targetZoom = node.areaType == ENUM_NODE_TYPE.SUB_NODE
                    ? ENUM_ZOOM_LEVEL.ZOOM_4
                    : ENUM_ZOOM_LEVEL.ZOOM_2;
                areaCtrl.ChangeZoomLevel(targetZoom);
            }
            catch { }
        }

        try { btn.onClick?.Invoke(); } catch { }
        return GameLocale.FmtNav("selected_fmt", new { label = entry.Label });
    }

    internal static void DumpAreaNodesDebug()
    {
        var nodes = GatherAllAreaNodes(out var areaCtrl);
        string zoom = areaCtrl?.zoomController != null ? areaCtrl.zoomController.CurrentZoomLevel.ToString() : "unknown";
        ModDebugLog.Write("AREA", $"=== AreaNodes dump count={nodes.Count} zoom={zoom} ===");
        foreach (var (node, inCtrl) in nodes)
        {
            bool keep = ShouldCollectAreaNode(node, inCtrl, areaCtrl, out string skipReason);
            string name = ResolveAreaNodeName(node.areaNumber);
            var btn = node.selectAreaButton;
            ModDebugLog.Write(
                "AREA",
                $"  num={node.areaNumber} name={name} type={node.areaType} status={node.currentNodeStatus} act={node.gameObject.activeInHierarchy} btnAct={btn?.gameObject.activeInHierarchy} btnInter={btn?.interactable} covered={node.isCovered} inv={node.isInvisiableArea} noData={node.noDataArea} -> {(keep ? "KEEP" : "SKIP:" + skipReason)}");
        }
    }

    private static void CollectAreaNodes(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var nodes = GatherAllAreaNodes(out var areaCtrl);
        if (nodes.Count == 0) return;

        if (areaCtrl != null && (!areaCtrl.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(areaCtrl.transform)))
            return;

        foreach (var (node, inCtrlList) in nodes)
        {
            if (node == null) continue;
            var btn = node.selectAreaButton;
            coveredGoIds.Add(node.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!ShouldCollectAreaNode(node, inCtrlList, areaCtrl, out string skipReason))
            {
                if (ModDebugLog.Enabled)
                    ModDebugLog.Write("AREA", $"SKIP num={node.areaNumber} type={node.areaType} status={node.currentNodeStatus} act={node.gameObject.activeInHierarchy} reason={skipReason}");
                continue;
            }

            if (btn == null) continue;
            string areaName = ResolveAreaNodeName(node.areaNumber);
            string nodeType = GameLocale.EnumLabel("area_node_type", node.areaType.ToString());
            string rawStatus = node.currentNodeStatus.ToString();
            string status = GameLocale.EnumLabel("area_node_status", rawStatus);
            if (status == rawStatus) status = string.Empty;

            string label = string.IsNullOrWhiteSpace(status)
                ? GameLocale.FmtMsg("meta_area_node_fmt", new { name = areaName, type = nodeType })
                : GameLocale.FmtMsg("meta_area_node_status_fmt", new { name = areaName, type = nodeType, status });

            bool isUnexplored = node.currentNodeStatus != ENUM_CURRENT_NODE_STATUS.CLEARED;
            _metaItemMeta[btn.gameObject.GetInstanceID()] = (MetaRole.Item, isUnexplored, false);

            var capturedNode = node;
            var capturedBtn = btn;
            var capturedCtrl = areaCtrl;
            int sortOrder = ComputeAreaSortOrder(node, areaCtrl);

            if (ModDebugLog.Enabled)
                ModDebugLog.Write("AREA", $"KEEP num={node.areaNumber} name={areaName} type={node.areaType} status={rawStatus} act={node.gameObject.activeInHierarchy} so={sortOrder}");

            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.AreaNodeItem,
                true,
                label,
                customActivator: e => ActivateAreaNode(capturedNode, capturedBtn, capturedCtrl, e),
                modalBoostOverride: 0,
                sortGroup: 0,
                sortOrder: sortOrder));
        }
    }

    private static void CollectCollectionItems(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var cards = UnityEngine.Object.FindObjectsOfType<CardCollectionObject>();
        if (cards != null)
        {
            foreach (var c in cards)
            {
                if (c == null) continue;
                var btn = c.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(c.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!c.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(c.transform))
                    continue;
                if (!c.IsUnlocked)
                    continue;

                var cui = c.GetComponentInChildren<CardObjectUI>(true);
                var co = c.GetComponentInChildren<CardObject>(true);
                Card? cardData = cui?.cardData ?? co?.cardData;
                string label = cardData != null ? FocusNavigator.DescribeCardData(cardData) : FocusNavigator.ExtractGameObjectLabel(c.gameObject);
                if (string.IsNullOrWhiteSpace(label)) continue;

                GameObject target = btn != null && btn.IsInteractable() ? btn.gameObject : c.gameObject;
                candidates.Add(FocusNavigator.BuildEntry(target, btn, FocusKind.CollectionItem, true, label, modalBoostOverride: 0));
            }
        }

        var chars = UnityEngine.Object.FindObjectsOfType<CharacterCollectionObject>();
        if (chars != null)
        {
            foreach (var ch in chars)
            {
                if (ch == null) continue;
                var btn = ch.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(ch.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!ch.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ch.transform) || !ch.IsUnlocked)
                    continue;

                string title = RichTextCleaner.Clean(ch.titleText?.text);
                string ap = RichTextCleaner.Clean(ch.apTagText?.text);
                string charLbl = GameLocale.Msg("col_char_label");
                string label = string.IsNullOrWhiteSpace(ap)
                    ? GameLocale.FmtMsg("meta_col_char_fmt", new { label = charLbl, title })
                    : GameLocale.FmtMsg("meta_col_char_ap_fmt", new { label = charLbl, title, ap });
                GameObject target = btn != null && btn.IsInteractable() ? btn.gameObject : ch.gameObject;
                candidates.Add(FocusNavigator.BuildEntry(target, btn, FocusKind.CollectionItem, true, label, modalBoostOverride: 0));
            }
        }

        var endings = UnityEngine.Object.FindObjectsOfType<EndingCollectionObject>();
        if (endings != null)
        {
            foreach (var en in endings)
            {
                if (en == null) continue;
                var btn = en.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(en.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!en.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(en.transform) || !en.IsUnlocked)
                    continue;

                string title = RichTextCleaner.Clean(en.titleText?.text);
                string endLbl = GameLocale.CleanStatLabel(c => c.EndingString, "col_ending_label");
                GameObject target = btn != null && btn.IsInteractable() ? btn.gameObject : en.gameObject;
                candidates.Add(FocusNavigator.BuildEntry(
                    target,
                    btn,
                    FocusKind.CollectionItem,
                    true,
                    GameLocale.FmtMsg("meta_col_ending_fmt", new { label = endLbl, title }),
                    modalBoostOverride: 0));
            }
        }

        var journals = UnityEngine.Object.FindObjectsOfType<JournalCollectionObject>();
        if (journals != null)
        {
            foreach (var j in journals)
            {
                if (j == null) continue;
                var btn = j.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(j.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!j.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(j.transform) || !j.IsUnlocked)
                    continue;

                string title = RichTextCleaner.Clean(j.titleText?.text);
                string jLbl = GameLocale.CleanStatLabel(c => c.JournalString, "col_journal_label");
                GameObject target = btn != null && btn.IsInteractable() ? btn.gameObject : j.gameObject;
                candidates.Add(FocusNavigator.BuildEntry(
                    target,
                    btn,
                    FocusKind.CollectionItem,
                    true,
                    GameLocale.FmtMsg("meta_col_journal_fmt", new { label = jLbl, title }),
                    modalBoostOverride: 0));
            }
        }

        var achs = UnityEngine.Object.FindObjectsOfType<AchievementCollectionObject>();
        if (achs != null)
        {
            foreach (var a in achs)
            {
                if (a == null) continue;
                var btn = a.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(a.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!a.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(a.transform))
                    continue;

                string state = GameLocale.Msg(a.IsUnlocked ? "col_ach_unlocked" : "col_ach_locked");
                string title = RichTextCleaner.Clean(a.titleText?.text);
                string desc = (!a.IsUnlocked && a.IsSpoiler)
                    ? GameLocale.Msg("col_ach_spoiler")
                    : RichTextCleaner.Clean(a.descriptionText?.text);
                if (string.IsNullOrWhiteSpace(desc) && a.achievement != null && (!a.IsSpoiler || a.IsUnlocked))
                    desc = RichTextCleaner.StripAllTags(a.achievement.Description);

                string apRaw = RichTextCleaner.Clean(a.apTagText?.text);
                string apPart = string.IsNullOrWhiteSpace(apRaw) ? string.Empty : $"，{GameLocale.Msg("ach_pt_label")} {apRaw}";
                string ratio = RichTextCleaner.Clean(a.achievementRatio?.text);
                string progPart = string.IsNullOrWhiteSpace(ratio) ? string.Empty : $"，{ratio}";

                string label = GameLocale.FmtMsg("col_ach_detail_fmt", new { state, title, desc, ap = apPart, prog = progPart });
                candidates.Add(FocusNavigator.BuildEntry(
                    a.gameObject,
                    null,
                    FocusKind.CollectionItem,
                    true,
                    label,
                    customActivator: e => e.Label,
                    modalBoostOverride: 0));
            }
        }

        var explorers = UnityEngine.Object.FindObjectsOfType<ExplorerCollectionObject>();
        if (explorers != null)
        {
            foreach (var ex in explorers)
            {
                if (ex == null) continue;
                var btn = ex.iconButton ?? ex.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(ex.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!ex.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ex.transform))
                    continue;
                if (btn != null && !btn.IsInteractable())
                    continue;

                string round = RichTextCleaner.Clean(ex.roundText?.text);
                string name = RichTextCleaner.Clean(ex.iconText?.text);
                string label = GameLocale.FmtMsg("explorer_dir_entry_fmt", new { round, name });
                GameObject target = btn != null ? btn.gameObject : ex.gameObject;
                candidates.Add(FocusNavigator.BuildEntry(target, btn, FocusKind.CollectionItem, true, label));
            }
        }

        var expInfo = UnityEngine.Object.FindObjectOfType<ExplorerInfoLoader>();
        if (expInfo != null && expInfo.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(expInfo.transform) &&
            expInfo.endingObjectList != null)
        {
            for (int i = 0; i < expInfo.endingObjectList.Count; i++)
            {
                var go = expInfo.endingObjectList[i];
                if (go == null) continue;
                coveredGoIds.Add(go.GetInstanceID());
                if (!go.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(go.transform))
                    continue;
                var eo = go.GetComponent<ExplorerEndingObject>();
                string t = RichTextCleaner.Clean(eo?.endingTitle?.text);
                if (string.IsNullOrWhiteSpace(t)) continue;
                candidates.Add(FocusNavigator.BuildEntry(
                    go,
                    null,
                    FocusKind.CollectionItem,
                    true,
                    GameLocale.FmtMsg("explorer_ending_entry_fmt", new { title = t, desc = string.Empty }).TrimEnd('，'),
                    customActivator: e => e.Label));
            }
        }
    }

    private static void CollectRearrangeSelections(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<CollectionRearrangeSelectionButton>();
        if (arr == null) return;

        foreach (var rb in arr)
        {
            if (rb == null) continue;
            coveredGoIds.Add(rb.gameObject.GetInstanceID());
            if (!rb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(rb.transform))
                continue;

            string label = RichTextCleaner.Clean(rb.buttonText?.text);
            if (string.IsNullOrWhiteSpace(label)) label = rb.mode.ToString();

            candidates.Add(FocusNavigator.BuildEntry(
                rb.gameObject,
                null,
                FocusKind.CollectionSort,
                true,
                GameLocale.FmtMsg("meta_sort_fmt", new { label }),
                customActivator: e =>
                {
                    FocusNavigator.SendPointerDownAndClick(e.GameObject);
                    return GameLocale.FmtMsg("meta_sort_switched_fmt", new { label });
                },
                modalBoostOverride: 0));
        }
    }

    private static bool IsAssistPurchaseLimitReached(string? limitText)
    {
        if (string.IsNullOrWhiteSpace(limitText))
            return false;
        if (limitText.Contains("MAX", StringComparison.OrdinalIgnoreCase) ||
            limitText.Contains("FULL", StringComparison.OrdinalIgnoreCase) ||
            limitText.Contains("上限") ||
            limitText.Contains("已满") ||
            limitText.Contains("最大") ||
            limitText.Contains("최대"))
            return true;

        int slash = limitText.IndexOf('/');
        if (slash > 0 &&
            StoryAndExplorationHandler.TryParseFirstNonNegativeInt(limitText.Substring(0, slash), out int cur) &&
            StoryAndExplorationHandler.TryParseFirstNonNegativeInt(limitText.Substring(slash + 1), out int max) &&
            max > 0)
        {
            return cur >= max;
        }
        return false;
    }

    private enum AchShopItemStatus
    {
        Buyable,
        Unaffordable,
        Locked,
        NeedsDlc,
        PurchasedOrMaxed
    }

    private readonly struct AchShopItemSummaryInfo
    {
        public AchShopItemStatus Status { get; }
        public string Label { get; }
        public bool IsAffordableOrBuyable => Status == AchShopItemStatus.Buyable;

        public AchShopItemSummaryInfo(AchShopItemStatus status, string label)
        {
            Status = status;
            Label = label;
        }
    }

    private static int GetCachedAchievementPointsOrUnknown()
    {
        try
        {
            if (FocusNavigator.TryGetCachedUserInfo(out var userInfo) && userInfo != null)
                return Math.Max(0, userInfo.achievementPoint);
        }
        catch { }
        return -1;
    }

    private static int GetActiveAchievementCategoryIndex(AchievementShopItemGenerator? gen)
    {
        if (gen?.shopCategories == null) return -1;
        for (int i = 0; i < gen.shopCategories.Length; i++)
        {
            var cat = gen.shopCategories[i];
            if (cat != null && cat.gameObject.activeInHierarchy)
                return i;
        }
        return -1;
    }

    private static string ResolveAchCategoryLabel(AchievementShopItemGenerator? gen, int catIdx)
    {
        if (gen?.shopCategoryButtonTexts != null && catIdx >= 0 && catIdx < gen.shopCategoryButtonTexts.Length)
        {
            string uiText = RichTextCleaner.Clean(gen.shopCategoryButtonTexts[catIdx]?.text);
            if (!string.IsNullOrWhiteSpace(uiText))
                return uiText;
        }
        if (catIdx >= 0)
        {
            string raw = ((ENUM_SHOP_CATEGORIES)catIdx).ToString();
            string localized = GameLocale.EnumLabel("shop_categories", raw);
            if (!string.IsNullOrWhiteSpace(localized) && localized != raw)
                return localized;
        }
        return GameLocale.Msg("shop_cat_default");
    }

    private bool TrySwitchAchievementCategory(int delta)
    {
        var gen = UnityEngine.Object.FindObjectOfType<AchievementShopItemGenerator>();
        if (gen?.shopCategoryButtons == null || gen.shopCategoryButtons.Length == 0)
        {
            _host.Speak(GameLocale.Msg("meta_shop_cat_none"), interrupt: true, channel: "action");
            return true;
        }

        var validIndices = new List<int>();
        for (int i = 0; i < gen.shopCategoryButtons.Length; i++)
        {
            var btn = gen.shopCategoryButtons[i];
            if (btn != null && btn.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(btn.transform) && btn.IsInteractable())
                validIndices.Add(i);
        }
        if (validIndices.Count == 0)
        {
            _host.Speak(GameLocale.Msg("meta_shop_cat_none"), interrupt: true, channel: "action");
            return true;
        }

        int activeIdx = GetActiveAchievementCategoryIndex(gen);
        int curPos = validIndices.IndexOf(activeIdx);
        if (curPos < 0) curPos = 0;
        int nextPos = (curPos + delta + validIndices.Count) % validIndices.Count;
        int nextIdx = validIndices[nextPos];
        var nextBtn = gen.shopCategoryButtons[nextIdx];

        if (_achShopZoneMode == AchShopZoneMode.TabsAndNav)
            _achShopZoneMode = AchShopZoneMode.All;

        int beforeSeq = _achShopRefreshSeq;
        nextBtn.onClick?.Invoke();
        if (_achShopRefreshSeq == beforeSeq)
        {
            string catName = ResolveAchCategoryLabel(gen, nextIdx);
            _host.Speak(GameLocale.FmtMsg("meta_shop_switch_fmt", new { cat = catName }), interrupt: true, channel: "action");
            _navigator.ScheduleRescan(220, FocusKind.AchievementShopItem);
        }
        return true;
    }

    private static AchShopItemSummaryInfo EvaluateAchievementItemObject(
        AchievementItemObject item,
        bool canClick,
        int achPoints,
        string achPtLabel)
    {
        string name = RichTextCleaner.Clean(item.itemName?.text);
        if (string.IsNullOrWhiteSpace(name))
        {
            try { name = RichTextCleaner.StripAllTags(item.itemData?.Name); }
            catch { }
        }
        string type = CleanActiveText(item.itemType);
        string title = CleanActiveText(item.itemTitle);
        string cost = RichTextCleaner.Clean(item.itemCost?.text);

        bool isSoldOut = item.soldOutImage != null && item.soldOutImage.gameObject.activeInHierarchy;
        bool needsDlc = item.needPurchaseImage != null && item.needPurchaseImage.gameObject.activeInHierarchy;
        bool isLocked = item.lockedImgae != null && item.lockedImgae.gameObject.activeInHierarchy;

        int costVal = 0;
        bool hasCost = !string.IsNullOrWhiteSpace(cost) && StoryAndExplorationHandler.TryParseFirstNonNegativeInt(cost, out costVal);
        if (!hasCost && !isSoldOut)
        {
            try
            {
                if (item.shopData != null && item.shopData.price > 0)
                {
                    costVal = item.shopData.price;
                    cost = costVal.ToString();
                    hasCost = true;
                }
            }
            catch { }
        }

        AchShopItemStatus status;
        if (isSoldOut)
            status = AchShopItemStatus.PurchasedOrMaxed;
        else if (needsDlc)
            status = AchShopItemStatus.NeedsDlc;
        else if (isLocked)
            status = AchShopItemStatus.Locked;
        else if (!canClick || (hasCost && achPoints >= 0 && costVal > achPoints))
            status = AchShopItemStatus.Unaffordable;
        else
            status = AchShopItemStatus.Buyable;

        var parts = new List<string>();
        AddUniquePart(parts, name);
        AddUniquePart(parts, title);
        AddUniquePart(parts, type);

        switch (status)
        {
            case AchShopItemStatus.PurchasedOrMaxed:
                parts.Add(GameLocale.Msg("meta_shop_status_purchased"));
                break;

            case AchShopItemStatus.NeedsDlc:
            {
                string dlcName = RichTextCleaner.Clean(item.needPurchaseText?.text);
                parts.Add(!string.IsNullOrWhiteSpace(dlcName)
                    ? GameLocale.FmtMsg("meta_shop_status_dlc_fmt", new { dlc = dlcName })
                    : GameLocale.Msg("meta_shop_status_dlc"));
                if (!string.IsNullOrWhiteSpace(cost))
                    parts.Add(GameLocale.FmtMsg("meta_shop_cost_fmt", new { achPtLabel, cost }));
                break;
            }

            case AchShopItemStatus.Locked:
            {
                string req = string.Empty;
                try { req = RichTextCleaner.Clean(item.shopData?.requirementText); }
                catch { }
                parts.Add(!string.IsNullOrWhiteSpace(req)
                    ? GameLocale.FmtMsg("meta_shop_status_locked_req_fmt", new { req })
                    : GameLocale.Msg("meta_shop_status_locked"));
                if (!string.IsNullOrWhiteSpace(cost))
                    parts.Add(GameLocale.FmtMsg("meta_shop_cost_fmt", new { achPtLabel, cost }));
                break;
            }

            case AchShopItemStatus.Unaffordable:
                if (!string.IsNullOrWhiteSpace(cost))
                {
                    parts.Add(GameLocale.FmtMsg("meta_shop_cost_fmt", new { achPtLabel, cost }));
                    parts.Add(hasCost && achPoints >= 0
                        ? GameLocale.FmtMsg("meta_shop_status_unaffordable_fmt", new { cost = costVal, points = achPoints })
                        : GameLocale.Msg("meta_shop_status_unaffordable_short"));
                }
                else
                {
                    parts.Add(GameLocale.Msg("meta_shop_status_unaffordable_short"));
                }
                break;

            default:
                if (!string.IsNullOrWhiteSpace(cost))
                    parts.Add(GameLocale.FmtMsg("meta_shop_cost_fmt", new { achPtLabel, cost }));
                parts.Add(GameLocale.Msg("meta_shop_status_buyable"));
                break;
        }

        string label;
        if (parts.Count == 0)
            label = GameLocale.Msg("meta_shop_item_default");
        else if (status == AchShopItemStatus.PurchasedOrMaxed)
            label = GameLocale.FmtMsg("meta_shop_purchased_fmt", new { parts = string.Join("，", parts) });
        else if (status == AchShopItemStatus.Buyable)
            label = GameLocale.FmtMsg("meta_shop_unlock_fmt", new { parts = string.Join("，", parts) });
        else
            label = GameLocale.FmtMsg("meta_shop_inspect_fmt", new { parts = string.Join("，", parts) });

        return new AchShopItemSummaryInfo(status, label);
    }

    private static (AchShopItemSummaryInfo Info, string Title) EvaluateAchievementAssistAbility(
        AchievementAssistAbility aa,
        bool canClick,
        int achPoints,
        string achPtLabel)
    {
        string title = RichTextCleaner.Clean(aa.titleText?.text);
        string desc = RichTextCleaner.Clean(aa.descriptionText?.text);
        string curLabel = RichTextCleaner.Clean(aa.currentPointStringText?.text);
        string cur = RichTextCleaner.Clean(aa.currentPointText?.text);
        string limit = CleanActiveText(aa.purchaseLimitText);
        bool limitReached = !canClick || (!string.IsNullOrWhiteSpace(limit) && IsAssistPurchaseLimitReached(limit));
        if (limitReached && string.IsNullOrWhiteSpace(limit))
            limit = GameLocale.CleanStatLabel(c => c.PurchaseLimitString, "meta_shop_status_maxed");

        bool costActive = aa.costText != null && aa.costText.gameObject.activeInHierarchy;
        string cost = costActive ? RichTextCleaner.Clean(aa.costText?.text) : string.Empty;
        int costVal = 0;
        bool hasCost = costActive && StoryAndExplorationHandler.TryParseFirstNonNegativeInt(cost, out costVal);
        bool pointsEnough = !hasCost || achPoints < 0 || costVal <= achPoints;

        AchShopItemStatus status = limitReached
            ? AchShopItemStatus.PurchasedOrMaxed
            : (pointsEnough ? AchShopItemStatus.Buyable : AchShopItemStatus.Unaffordable);

        string displayCost = string.IsNullOrWhiteSpace(cost) ? "?" : cost;
        string label;
        if (limitReached)
        {
            label = GameLocale.FmtMsg("shop_assist_maxed_fmt", new { title, desc, curLabel, cur, limit });
        }
        else if (!pointsEnough)
        {
            label = GameLocale.FmtMsg("shop_assist_unaffordable_fmt", new
            {
                title,
                desc,
                curLabel,
                cur,
                costLabel = achPtLabel,
                cost = displayCost
            });
        }
        else
        {
            label = GameLocale.FmtMsg("shop_assist_fmt", new
            {
                title,
                desc,
                curLabel,
                cur,
                costLabel = achPtLabel,
                cost = displayCost
            });
        }

        return (new AchShopItemSummaryInfo(status, label), title);
    }

    private static AchShopItemSummaryInfo EvaluateStartingEquipmentShopButton(
        StartingEquipmentButton sb,
        bool canClick,
        int achPoints,
        string achPtLabel)
    {
        ENUM_EQUIPMENT_PART part = sb.GetEquipmentPart();
        string partName = GameLocale.EquipmentPartName(part);
        string eqName = string.Empty;
        try { eqName = RichTextCleaner.StripAllTags(sb.targetData?.Name); }
        catch { }

        bool isLocked = sb.lockObject != null && sb.lockObject.activeInHierarchy;
        string lockReason = string.Empty;
        if (isLocked)
        {
            var locker = sb.GetComponent<AchievementShopButtonLocker>() ?? sb.GetComponentInParent<AchievementShopButtonLocker>();
            if (locker != null && locker.warnigText != null && locker.warnigText.gameObject.activeInHierarchy)
                lockReason = RichTextCleaner.Clean(locker.warnigText.text);
        }

        int costVal = 0;
        int owned = 0;
        int totalPool = 0;
        try
        {
            costVal = AchievementShopDao.GetStartingEquipmentCost((int)part);
            var pool = AchievementShopDao.GetStartingEquipmentPool((int)part);
            var purchased = AchievementShopDao.GetPurchasedEquipmentHashSet();
            if (pool != null)
            {
                totalPool = pool.Count;
                if (purchased != null)
                {
                    for (int i = 0; i < totalPool; i++)
                    {
                        if (purchased.Contains(pool[i]))
                            owned++;
                    }
                }
            }
        }
        catch { }

        bool poolFull = totalPool > 0 && owned >= totalPool;
        AchShopItemStatus status;
        if (isLocked || !canClick)
            status = AchShopItemStatus.Locked;
        else if (poolFull)
            status = AchShopItemStatus.PurchasedOrMaxed;
        else if (costVal > 0 && achPoints >= 0 && costVal > achPoints)
            status = AchShopItemStatus.Unaffordable;
        else
            status = AchShopItemStatus.Buyable;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(eqName))
            parts.Add(eqName);
        if (totalPool > 0)
        {
            parts.Add(poolFull
                ? GameLocale.Msg("meta_shop_pool_full")
                : GameLocale.FmtMsg("meta_shop_pool_owned_fmt", new { owned, total = totalPool }));
        }

        if (status == AchShopItemStatus.Locked)
        {
            parts.Add(!string.IsNullOrWhiteSpace(lockReason)
                ? GameLocale.FmtMsg("meta_shop_status_locked_req_fmt", new { req = lockReason })
                : GameLocale.Msg("meta_shop_status_locked"));
        }
        else if (!poolFull)
        {
            if (costVal > 0)
                parts.Add(GameLocale.FmtMsg("meta_shop_roll_cost_fmt", new { achPtLabel, cost = costVal }));
            if (status == AchShopItemStatus.Unaffordable)
            {
                parts.Add(achPoints >= 0
                    ? GameLocale.FmtMsg("meta_shop_status_unaffordable_fmt", new { cost = costVal, points = achPoints })
                    : GameLocale.Msg("meta_shop_status_unaffordable_short"));
            }
            else
            {
                parts.Add(GameLocale.Msg("meta_shop_status_buyable"));
            }
        }

        string joined = parts.Count > 0 ? string.Join("，", parts) : GameLocale.Msg("meta_shop_status_buyable");
        string label = !string.IsNullOrWhiteSpace(eqName)
            ? GameLocale.FmtMsg("meta_shop_start_equip_equipped_fmt", new { part = partName, parts = joined })
            : GameLocale.FmtMsg("meta_shop_start_equip_empty_fmt", new { part = partName, parts = joined });

        return new AchShopItemSummaryInfo(status, label);
    }

    private static void CollectAchievementShopItems(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        string achPtLabel = GameLocale.CleanStatLabel(c => c.AchievementPointString, "ach_pt_label");
        int achPoints = GetCachedAchievementPointsOrUnknown();

        var arr = UnityEngine.Object.FindObjectsOfType<AchievementItemObject>();
        if (arr != null)
        {
            foreach (var item in arr)
            {
                if (item == null) continue;
                var btn = item.itemButton ?? item.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(item.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!item.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(item.transform))
                    continue;
                if (btn == null || !btn.gameObject.activeInHierarchy)
                    continue;

                bool canClick = btn.IsInteractable();
                var info = EvaluateAchievementItemObject(item, canClick, achPoints, achPtLabel);
                _metaItemMeta[btn.gameObject.GetInstanceID()] = (MetaRole.Item, info.IsAffordableOrBuyable, false);

                candidates.Add(FocusNavigator.BuildEntry(
                    btn.gameObject,
                    btn,
                    FocusKind.AchievementShopItem,
                    canClick,
                    info.Label,
                    modalBoostOverride: 0,
                    sortGroup: 0));
            }
        }

        var assists = UnityEngine.Object.FindObjectsOfType<AchievementAssistAbility>();
        if (assists != null)
        {
            foreach (var aa in assists)
            {
                if (aa == null) continue;
                var btn = aa.purchaseButton ?? aa.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(aa.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!aa.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(aa.transform))
                    continue;
                if (btn == null || !btn.gameObject.activeInHierarchy)
                    continue;

                bool canClick = btn.IsInteractable();
                var (info, title) = EvaluateAchievementAssistAbility(aa, canClick, achPoints, achPtLabel);
                _metaItemMeta[btn.gameObject.GetInstanceID()] = (MetaRole.Item, info.IsAffordableOrBuyable, false);

                bool isMaxed = info.Status == AchShopItemStatus.PurchasedOrMaxed;
                var capturedAa = aa;
                candidates.Add(FocusNavigator.BuildEntry(
                    btn.gameObject,
                    btn,
                    FocusKind.AchievementShopItem,
                    canClick && !isMaxed,
                    info.Label,
                    disabledReason: isMaxed ? GameLocale.Msg("meta_shop_status_maxed") : null,
                    customActivator: canClick && !isMaxed
                        ? _ =>
                        {
                            int beforeCount = capturedAa.purchaseCount;
                            string beforeCur = RichTextCleaner.Clean(capturedAa.currentPointText?.text);
                            btn.onClick?.Invoke();
                            int afterCount = capturedAa.purchaseCount;
                            string newCur = RichTextCleaner.Clean(capturedAa.currentPointText?.text);
                            bool upgraded = afterCount > beforeCount ||
                                (!string.IsNullOrWhiteSpace(newCur) && !string.Equals(newCur, beforeCur, StringComparison.Ordinal));
                            if (upgraded)
                                return GameLocale.FmtMsg("shop_assist_purchased_fmt", new { title, cur = newCur });

                            bool nowMaxed = (capturedAa.purchaseLimitText != null && capturedAa.purchaseLimitText.gameObject.activeInHierarchy) ||
                                !btn.IsInteractable();
                            if (nowMaxed)
                                return GameLocale.FmtMsg("shop_assist_maxed_click_fmt", new { title, cur = newCur });

                            int livePoints = GetCachedAchievementPointsOrUnknown();
                            string liveCost = CleanActiveText(capturedAa.costText);
                            if (livePoints >= 0 && !string.IsNullOrWhiteSpace(liveCost))
                                return GameLocale.FmtMsg("shop_assist_unaffordable_click_fmt", new { title, cost = liveCost, points = livePoints });
                            return GameLocale.FmtMsg("shop_assist_purchase_failed_fmt", new { title });
                        }
                        : null,
                    modalBoostOverride: 0,
                    sortGroup: 0));
            }
        }

        var startEquips = UnityEngine.Object.FindObjectsOfType<StartingEquipmentButton>();
        if (startEquips != null)
        {
            foreach (var sb in startEquips)
            {
                if (sb == null) continue;
                var btn = sb.GetComponent<Button>() ?? sb.GetComponentInChildren<Button>(true);
                coveredGoIds.Add(sb.gameObject.GetInstanceID());
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

                if (!sb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(sb.transform))
                    continue;
                if (btn == null || !btn.gameObject.activeInHierarchy)
                    continue;

                bool lockedFlag = sb.lockObject != null && sb.lockObject.activeInHierarchy;
                bool canClick = !lockedFlag && btn.IsInteractable();
                var info = EvaluateStartingEquipmentShopButton(sb, canClick, achPoints, achPtLabel);
                _metaItemMeta[btn.gameObject.GetInstanceID()] = (MetaRole.Item, info.IsAffordableOrBuyable, false);

                candidates.Add(FocusNavigator.BuildEntry(
                    btn.gameObject,
                    btn,
                    FocusKind.AchievementShopItem,
                    canClick,
                    info.Label,
                    modalBoostOverride: 0,
                    sortGroup: 0));
            }
        }

        var eric = UnityEngine.Object.FindObjectOfType<AchievementShopEric>();
        if (eric != null && eric.button != null)
        {
            coveredGoIds.Add(eric.button.gameObject.GetInstanceID());
            if (eric.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(eric.transform) && eric.button.IsInteractable())
            {
                string quote = RichTextCleaner.Clean(eric.ericCommentText?.text);
                candidates.Add(FocusNavigator.BuildEntry(
                    eric.button.gameObject,
                    eric.button,
                    FocusKind.Selectable,
                    true,
                    string.IsNullOrWhiteSpace(quote)
                        ? GameLocale.Msg("meta_eric_talk")
                        : GameLocale.FmtMsg("meta_eric_quote_fmt", new { quote }),
                    modalBoostOverride: 0,
                    sortGroup: 2,
                    sortOrder: 10));
            }
        }
    }

    private static string ResolveDlcItemName(DlcShopItemObject item)
    {
        string name = RichTextCleaner.StripAllTags(item.dlcShopItemData?.name);
        if (string.IsNullOrWhiteSpace(name))
            name = RichTextCleaner.Clean(item.nameTaxt?.text);
        if (string.IsNullOrWhiteSpace(name))
            name = item.gameObject.name;
        return name;
    }

    private static void CollectDlcShopItems(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var shopMgr = UnityEngine.Object.FindObjectOfType<DlcShopManager>();
        var shopPanel = FocusNavigator.GetCachedDlcShopItemPanel() ?? shopMgr?.dlcShopItemPanel;

        var orderedItems = new List<DlcShopItemObject>();
        var seenItemIds = new HashSet<int>();
        if (shopMgr?.dlcShopItemObjectList != null)
        {
            foreach (var it in shopMgr.dlcShopItemObjectList)
            {
                if (it != null && seenItemIds.Add(it.gameObject.GetInstanceID()))
                    orderedItems.Add(it);
            }
        }
        var items = UnityEngine.Object.FindObjectsOfType<DlcShopItemObject>();
        if (items != null)
        {
            foreach (var it in items)
            {
                if (it != null && seenItemIds.Add(it.gameObject.GetInstanceID()))
                    orderedItems.Add(it);
            }
        }

        int selectedId = shopMgr?.currentSelectedObject != null
            ? shopMgr.currentSelectedObject.gameObject.GetInstanceID()
            : (shopPanel?.currentDlcShopObject != null ? shopPanel.currentDlcShopObject.gameObject.GetInstanceID() : 0);

        foreach (var it in orderedItems)
        {
            if (!it.gameObject.activeInHierarchy)
                continue;
            var btn = it.itemButton ?? it.GetComponentInChildren<Button>(true);
            if (btn == null || !btn.isActiveAndEnabled || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                continue;
            if (!FocusNavigator.IsStrictlyVisible(btn.transform))
                continue;

            coveredGoIds.Add(it.gameObject.GetInstanceID());
            coveredGoIds.Add(btn.gameObject.GetInstanceID());

            string name = ResolveDlcItemName(it);
            string status = GameLocale.DlcStatus(it.currentItemStatus);
            bool isSelected = selectedId != 0 && it.gameObject.GetInstanceID() == selectedId;
            bool isUnpurchased = it.currentItemStatus == ENUM_DLC_SHOP_ITEM_STATUS.NotPurchased;
            bool isOwned = it.currentItemStatus == ENUM_DLC_SHOP_ITEM_STATUS.Activated ||
                           it.currentItemStatus == ENUM_DLC_SHOP_ITEM_STATUS.NotActivated;
            _metaItemMeta[btn.gameObject.GetInstanceID()] = (MetaRole.Item, isUnpurchased, isOwned);
            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.DlcItem,
                true,
                GameLocale.FmtMsg(isSelected ? "dlc_item_selected_fmt" : "dlc_item_fmt", new { name, status }),
                sortGroup: 0,
                modalBoostOverride: 0));
        }

        if (shopPanel != null && shopPanel.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(shopPanel.transform))
        {
            var nat = shopPanel.dlcShopNationalChangeSetter;
            if (nat != null &&
                nat.agreeToBuyButton != null &&
                nat.agreeToBuyButton.gameObject.activeInHierarchy &&
                FocusNavigator.IsStrictlyVisible(nat.agreeToBuyButton.transform) &&
                shopPanel.buyProductButton != null)
            {
                // Avoid double-exposing underlying BuyProductButton when Korea agree overlay button is active on top of it.
                coveredGoIds.Add(shopPanel.buyProductButton.gameObject.GetInstanceID());
            }

            string selName = RichTextCleaner.Clean(shopPanel.productNameText?.text);
            if (string.IsNullOrWhiteSpace(selName))
                selName = RichTextCleaner.StripAllTags(shopPanel.dlcShopItemData?.name);
            if (string.IsNullOrWhiteSpace(selName) && shopPanel.currentDlcShopObject != null)
                selName = ResolveDlcItemName(shopPanel.currentDlcShopObject);

            string selStatus = RichTextCleaner.Clean(shopPanel.currentStatusText?.text);
            string selDesc = RichTextCleaner.Clean(shopPanel.productDescriptionText?.text);
            if (string.IsNullOrWhiteSpace(selDesc))
                selDesc = GameLocale.Msg("dlc_panel_no_desc");

            GameObject? detailAnchor = shopPanel.productDescriptionText?.gameObject
                ?? shopPanel.currentStatusText?.gameObject
                ?? shopPanel.productInfoObject
                ?? shopPanel.gameObject;

            AppendDlcSummaryEntrySorted(
                candidates,
                coveredGoIds,
                detailAnchor,
                modalBoost: 0,
                sortGroup: 1,
                selName,
                selStatus,
                selDesc);

            if (shopPanel.recommendDlcShopObjectList != null)
            {
                foreach (var smallObj in shopPanel.recommendDlcShopObjectList)
                {
                    if (smallObj == null || !smallObj.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(smallObj.transform))
                        continue;

                    int sid = smallObj.gameObject.GetInstanceID();
                    if (coveredGoIds.Contains(sid))
                        continue;
                    coveredGoIds.Add(sid);
                    if (smallObj.dlcShopItemSmallObjectInputHandler != null)
                        coveredGoIds.Add(smallObj.dlcShopItemSmallObjectInputHandler.gameObject.GetInstanceID());

                    var smallData = smallObj.dlcShopItemData;
                    string recName = RichTextCleaner.StripAllTags(smallData?.name);
                    if (string.IsNullOrWhiteSpace(recName))
                        recName = smallObj.gameObject.name;

                    DlcShopItemObject? targetItem = (shopMgr != null && smallData != null)
                        ? shopMgr.GetShopItemObject(smallData.Index)
                        : null;
                    if (targetItem != null && targetItem.gameObject.activeInHierarchy)
                    {
                        var capturedTarget = targetItem;
                        var capturedBtn = targetItem.itemButton ?? targetItem.GetComponentInChildren<Button>(true);
                        var capturedMgr = shopMgr;
                        string capturedName = recName;
                        string recStatus = GameLocale.DlcStatus(targetItem.currentItemStatus);
                        candidates.Add(FocusNavigator.BuildEntry(
                            smallObj.gameObject,
                            null,
                            FocusKind.InfoCard,
                            true,
                            GameLocale.FmtMsg("dlc_recommend_item_fmt", new { name = recName, status = recStatus }),
                            customActivator: _ =>
                            {
                                if (capturedBtn != null && capturedBtn.gameObject.activeInHierarchy && capturedBtn.IsInteractable())
                                    capturedBtn.onClick?.Invoke();
                                else if (capturedMgr != null)
                                    capturedMgr.SelectItem(capturedTarget);
                                return GameLocale.FmtMsg("dlc_recommend_jumped_fmt", new { name = capturedName });
                            },
                            modalBoostOverride: 0,
                            sortGroup: 1));
                    }
                    else
                    {
                        candidates.Add(FocusNavigator.BuildEntry(
                            smallObj.gameObject,
                            null,
                            FocusKind.InfoCard,
                            true,
                            GameLocale.FmtMsg("dlc_recommend_readonly_fmt", new { name = recName }),
                            customActivator: e => e.Label,
                            modalBoostOverride: 0,
                            sortGroup: 1));
                    }
                }
            }

            FocusNavigator.GetActiveDlcModalRoots(out var termsPanel, out var agreePanel);
            if (agreePanel != null)
            {
                AppendDlcSummaryEntrySorted(
                    candidates,
                    coveredGoIds,
                    nat?.agreePanelTermsText?.gameObject ?? agreePanel,
                    modalBoost: 3,
                    sortGroup: 0,
                    nat?.agreePanelTermsText?.text);
            }
            if (termsPanel != null)
            {
                AppendDlcSummaryEntrySorted(
                    candidates,
                    coveredGoIds,
                    shopPanel.termsText?.gameObject ?? termsPanel,
                    modalBoost: 3,
                    sortGroup: 0,
                    shopPanel.termsText?.text,
                    shopPanel.termsCheckText?.text);
            }
        }

        var popBtns = UnityEngine.Object.FindObjectsOfType<DlcPopupButton>();
        if (popBtns != null)
        {
            foreach (var db in popBtns)
            {
                if (db == null) continue;
                if (coveredGoIds.Contains(db.gameObject.GetInstanceID())) continue;
                coveredGoIds.Add(db.gameObject.GetInstanceID());
                if (!db.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(db.transform))
                    continue;

                string name = RichTextCleaner.StripAllTags(db.dlcShopItemData?.name);
                if (string.IsNullOrWhiteSpace(name)) name = db.gameObject.name;
                string status = GameLocale.DlcStatus(db.currentItemStatus);
                candidates.Add(FocusNavigator.BuildEntry(
                    db.gameObject,
                    null,
                    FocusKind.DlcItem,
                    true,
                    GameLocale.FmtMsg("dlc_item_fmt", new { name, status }),
                    customActivator: e =>
                    {
                        FocusNavigator.SendPointerClick(e.GameObject);
                        return GameLocale.FmtMsg("dlc_inspect_fmt", new { name });
                    },
                    sortGroup: 3));
            }
        }

        var panelBtns = UnityEngine.Object.FindObjectsOfType<DlcPopupPanelButton>();
        if (panelBtns != null)
        {
            foreach (var pb in panelBtns)
            {
                if (pb == null) continue;
                if (coveredGoIds.Contains(pb.gameObject.GetInstanceID())) continue;
                coveredGoIds.Add(pb.gameObject.GetInstanceID());
                if (!pb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(pb.transform))
                    continue;

                string name = RichTextCleaner.StripAllTags(pb.dlcShopItemData?.name);
                if (string.IsNullOrWhiteSpace(name)) name = pb.gameObject.name;
                string status = GameLocale.DlcStatus(pb.currentItemStatus);
                var capturedPb = pb;
                candidates.Add(FocusNavigator.BuildEntry(
                    pb.gameObject,
                    null,
                    FocusKind.DlcItem,
                    true,
                    GameLocale.FmtMsg("dlc_item_fmt", new { name, status }),
                    customActivator: e =>
                    {
                        try { capturedPb.OpenDescriptionPopup(); }
                        catch { FocusNavigator.SendPointerClick(e.GameObject); }
                        return GameLocale.FmtMsg("dlc_inspect_fmt", new { name });
                    },
                    sortGroup: 3));
            }
        }

        var dlcPanels = UnityEngine.Object.FindObjectsOfType<DlcPopupPanel>();
        if (dlcPanels != null)
        {
            foreach (var dp in dlcPanels)
            {
                if (dp == null || !dp.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(dp.transform))
                    continue;
                AppendDlcSummaryEntry(
                    candidates,
                    coveredGoIds,
                    dp.productDescriptionText?.gameObject ?? dp.currentStatusText?.gameObject,
                    2,
                    dp.currentStatusText?.text,
                    dp.productDescriptionText?.text);
            }
        }

        var dlcDescs = UnityEngine.Object.FindObjectsOfType<DlcDescriptionPopup>();
        if (dlcDescs != null)
        {
            foreach (var dd in dlcDescs)
            {
                if (dd == null || !dd.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(dd.transform))
                    continue;
                AppendDlcSummaryEntry(
                    candidates,
                    coveredGoIds,
                    dd.productDescriptionText?.gameObject ?? dd.productNameText?.gameObject,
                    0,
                    dd.productNameText?.text,
                    dd.currentStatusText?.text,
                    dd.productDescriptionText?.text);
            }
        }

        var itemPops = UnityEngine.Object.FindObjectsOfType<DlcShopItemPopup>();
        if (itemPops != null)
        {
            foreach (var ip in itemPops)
            {
                if (ip == null || !ip.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ip.transform))
                    continue;
                AppendDlcSummaryEntry(
                    candidates,
                    coveredGoIds,
                    ip.dlcShopItemDescriptionText?.gameObject ?? ip.dlcShopItemTitleText?.gameObject,
                    0,
                    ip.dlcShopItemTitleText?.text,
                    ip.currentStatusText?.text,
                    ip.dlcShopItemDescriptionText?.text);
            }
        }
    }

    private static void AppendDlcSummaryEntry(
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        GameObject? anchor,
        int modalBoost,
        params string?[] rawParts)
    {
        AppendDlcSummaryEntrySorted(candidates, coveredGoIds, anchor, modalBoost, 1, rawParts);
    }

    private static void AppendDlcSummaryEntrySorted(
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        GameObject? anchor,
        int modalBoost,
        int sortGroup,
        params string?[] rawParts)
    {
        if (anchor == null || coveredGoIds.Contains(anchor.GetInstanceID()))
            return;
        string detail = string.Join("，", rawParts.Select(s => RichTextCleaner.Clean(s)).Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(detail))
            return;

        coveredGoIds.Add(anchor.GetInstanceID());
        candidates.Add(FocusNavigator.BuildEntry(
            anchor,
            null,
            FocusKind.InfoCard,
            true,
            GameLocale.FmtMsg("dlc_panel_summary_fmt", new { detail }),
            customActivator: e => e.Label,
            modalBoostOverride: modalBoost,
            sortGroup: sortGroup));
    }

    private static void CollectUnlockContentsPopups(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var pops = UnityEngine.Object.FindObjectsOfType<UnlockContentsPopupObject>();
        if (pops == null) return;

        foreach (var up in pops)
        {
            if (up == null || !up.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(up.transform))
                continue;
            if (!up.isActivated || up.isClosed)
                continue;
            if (coveredGoIds.Contains(up.gameObject.GetInstanceID()))
                continue;

            coveredGoIds.Add(up.gameObject.GetInstanceID());
            string unlockTxt = RichTextCleaner.Clean(up.contentUnlockText?.text);
            string label = string.IsNullOrWhiteSpace(unlockTxt)
                ? GameLocale.Msg("unlock_close_entry")
                : GameLocale.FmtMsg("unlock_detail_fmt", new { detail = unlockTxt });

            var capturedUp = up;
            candidates.Add(FocusNavigator.BuildEntry(
                up.gameObject,
                null,
                FocusKind.Selectable,
                true,
                label,
                customActivator: _ =>
                {
                    try { capturedUp.ClosePopup(); } catch { }
                    return GameLocale.Msg("popup_closed");
                },
                modalBoostOverride: 3));
        }
    }

    private static void CollectEndingControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var anim = UnityEngine.Object.FindObjectOfType<EndingPanelAnimation>();
        if (anim != null)
        {
            if (anim.getPointButton != null) coveredGoIds.Add(anim.getPointButton.gameObject.GetInstanceID());
            if (anim.backButton != null) coveredGoIds.Add(anim.backButton.gameObject.GetInstanceID());

            if (anim.isPanelActive)
            {
                if (anim.closeMainPanelButton != null) coveredGoIds.Add(anim.closeMainPanelButton.gameObject.GetInstanceID());

                bool hasAnyAction = false;
                if (anim.getPointButton != null && anim.getPointButton.gameObject.activeInHierarchy &&
                    anim.getPointButton.IsInteractable())
                {
                    hasAnyAction = true;
                    string txt = GameLocale.LiveOrMsg(anim.getPointButtonText?.text, "ending_claim_points");
                    candidates.Add(FocusNavigator.BuildEntry(
                        anim.getPointButton.gameObject,
                        anim.getPointButton,
                        FocusKind.EndingPrimary,
                        true,
                        FocusNavigator.DescribeSelectablePublic(anim.getPointButton, txt),
                        modalBoostOverride: 2,
                        sortGroup: 0));
                }

                if (anim.backButton != null && anim.backButton.gameObject.activeInHierarchy &&
                    anim.backButton.IsInteractable())
                {
                    hasAnyAction = true;
                    string txt = GameLocale.Msg("ending_back_to_summary");
                    candidates.Add(FocusNavigator.BuildEntry(
                        anim.backButton.gameObject,
                        anim.backButton,
                        FocusKind.EndingPrimary,
                        true,
                        FocusNavigator.DescribeSelectablePublic(anim.backButton, txt),
                        modalBoostOverride: 2,
                        sortGroup: 1));
                }

                if (!hasAnyAction && anim.isAnimationPlaying)
                {
                    string waitLabel = GameLocale.Msg("ending_anim_wait");
                    candidates.Add(FocusNavigator.BuildEntry(
                        anim.gameObject,
                        null,
                        FocusKind.EndingPrimary,
                        true,
                        waitLabel,
                        customActivator: _ => waitLabel,
                        modalBoostOverride: 2,
                        sortGroup: 0));
                }
            }
        }

        var finish = UnityEngine.Object.FindObjectOfType<EndingFinishPanelController>();
        if (finish != null && finish.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(finish.transform))
        {
            if (finish.acquisitionButton != null && finish.acquisitionButton.gameObject.activeInHierarchy &&
                finish.acquisitionButton.IsInteractable())
            {
                coveredGoIds.Add(finish.acquisitionButton.gameObject.GetInstanceID());
                string txt = GameLocale.LiveOrMsg(finish.acquisitionButtonText?.text, "ending_claim_points");
                candidates.Add(FocusNavigator.BuildEntry(
                    finish.acquisitionButton.gameObject,
                    finish.acquisitionButton,
                    FocusKind.EndingPrimary,
                    true,
                    FocusNavigator.DescribeSelectablePublic(finish.acquisitionButton, txt)));
            }
        }
    }

    private void CollectMiniGames(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var evidenceMgr = UnityEngine.Object.FindObjectOfType<MiniGame_Evidence>();
        if (evidenceMgr != null && evidenceMgr.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(evidenceMgr.transform))
        {
            var evList = evidenceMgr.evidenceObjectList;
            if (evList != null)
            {
                for (int i = 0; i < evList.Count; i++)
                {
                    var ev = evList[i];
                    if (ev == null) continue;
                    coveredGoIds.Add(ev.gameObject.GetInstanceID());
                    bool submitted = evidenceMgr.submittedEvidenceIds != null && evidenceMgr.submittedEvidenceIds.Contains(ev.evidenceId);
                    if (!submitted && (!ev.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ev.transform)))
                        continue;

                    string name = RichTextCleaner.Clean(ev.objectController?.evidenceNameText?.text);
                    if (string.IsNullOrWhiteSpace(name))
                        name = RichTextCleaner.StripAllTags(ev.journalData?.Name);
                    if (string.IsNullOrWhiteSpace(name)) name = GameLocale.FmtMsg("meta_evidence_name_fmt", new { id = ev.evidenceId });

                    string content = RichTextCleaner.StripAllTags(ev.journalData?.Description);
                    string fullTitle = string.IsNullOrWhiteSpace(content) ? name : $"{name}（{content}）";
                    string state = GameLocale.Msg(submitted ? "meta_evidence_submitted" : "meta_evidence_pending");

                    var capturedEv = ev;
                    bool capturedSubmitted = submitted;
                    candidates.Add(FocusNavigator.BuildEntry(
                        ev.gameObject,
                        null,
                        FocusKind.MiniGameItem,
                        true,
                        GameLocale.FmtMsg("meta_evidence_entry_fmt", new { name = fullTitle, state }),
                        modalBoostOverride: 2,
                        customActivator: _ =>
                        {
                            try
                            {
                                if (capturedSubmitted)
                                {
                                    evidenceMgr.RemoveEvidence(capturedEv);
                                    return GameLocale.FmtMsg("meta_evidence_removed_fmt", new { name });
                                }
                                evidenceMgr.SubmitEvidence(capturedEv);
                                return GameLocale.FmtMsg("meta_evidence_added_fmt", new { name });
                            }
                            catch (Exception ex)
                            {
                                _host.LogWarning($"Evidence submit/remove fallback: {ex.Message}");
                                FocusNavigator.SendPointerClick(capturedEv.gameObject);
                                return GameLocale.FmtMsg("meta_evidence_click_fmt", new { name });
                            }
                        }));
                }
            }
        }

        var herbMgr = UnityEngine.Object.FindObjectOfType<MiniGame_HerbMix>();
        if (herbMgr != null && herbMgr.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(herbMgr.transform))
        {
            var herbs = UnityEngine.Object.FindObjectsOfType<MiniGame_HerbItem>();
            if (herbs != null)
            {
                foreach (var h in herbs)
                {
                    if (h == null) continue;
                    coveredGoIds.Add(h.gameObject.GetInstanceID());
                    if (!h.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(h.transform))
                        continue;

                    bool submitted = herbMgr.submittedHerbs != null && herbMgr.submittedHerbs.Contains(h.herbType);
                    string herbName = FocusNavigator.ExtractGameObjectLabel(h.gameObject);
                    if (string.IsNullOrWhiteSpace(herbName)) herbName = GameLocale.FmtMsg("meta_herb_name_fmt", new { type = h.herbType });
                    string state = GameLocale.Msg(submitted ? "meta_herb_submitted" : "meta_herb_pending");

                    candidates.Add(FocusNavigator.BuildEntry(
                        h.gameObject,
                        null,
                        FocusKind.MiniGameItem,
                        true,
                        GameLocale.FmtMsg("meta_herb_entry_fmt", new { name = herbName, state }),
                        customActivator: _ =>
                        {
                            try
                            {
                                if (submitted)
                                {
                                    herbMgr.RemoveHerb(h);
                                    return GameLocale.FmtMsg("meta_herb_removed_fmt", new { name = herbName });
                                }
                                herbMgr.SubmitHerb(h);
                                return GameLocale.FmtMsg("meta_herb_added_fmt", new { name = herbName });
                            }
                            catch (Exception ex)
                            {
                                _host.LogWarning($"Herb submit/remove fallback: {ex.Message}");
                                FocusNavigator.SendPointerClick(h.gameObject);
                                return GameLocale.FmtMsg("meta_herb_click_fmt", new { name = herbName });
                            }
                        }));
                }
            }
        }

        var lockPick = UnityEngine.Object.FindObjectOfType<MiniGame_LockPick>();
        if (lockPick != null && lockPick.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(lockPick.transform))
        {
            coveredGoIds.Add(lockPick.gameObject.GetInstanceID());
            if (lockPick.lockPickImageRect != null)
            {
                float cur = _lockPickTargetAngle ?? lockPick.GetCurrentEuler360Angle(lockPick.lockPickImageRect);
                lockPick.lockPickImageRect.localEulerAngles = new Vector3(0f, 0f, cur);
                float diff = Mathf.Abs(Mathf.DeltaAngle(cur, lockPick.middlePoint));
                bool inRange = lockPick.IsAngleInRange(lockPick.lockPickImageRect, lockPick.middlePoint, lockPick.angleRange);
                string proximity = GameLocale.Msg(inRange
                    ? "meta_lockpick_in_range"
                    : (diff < 22f ? "meta_lockpick_close" : "meta_lockpick_far"));

                candidates.Add(FocusNavigator.BuildEntry(
                    lockPick.lockPickImageRect.gameObject,
                    null,
                    FocusKind.MiniGameItem,
                    true,
                    GameLocale.FmtMsg("meta_lockpick_adjust_fmt", new { angle = Mathf.RoundToInt(cur), prox = proximity }),
                    customActivator: _ =>
                    {
                        var r = lockPick.lockPickImageRect;
                        float nextAngle = (cur + 6f) % 360f;
                        _lockPickTargetAngle = nextAngle;
                        r.localEulerAngles = new Vector3(0f, 0f, nextAngle);
                        bool okNow = lockPick.IsAngleInRange(r, lockPick.middlePoint, lockPick.angleRange);
                        float dNow = Mathf.Abs(Mathf.DeltaAngle(nextAngle, lockPick.middlePoint));
                        return okNow
                            ? GameLocale.FmtMsg("meta_lockpick_ready_fmt", new { angle = Mathf.RoundToInt(nextAngle) })
                            : GameLocale.FmtMsg("meta_lockpick_diff_fmt", new { angle = Mathf.RoundToInt(nextAngle), diff = Mathf.RoundToInt(dNow) });
                    }));

                candidates.Add(FocusNavigator.BuildEntry(
                    lockPick.gameObject,
                    null,
                    FocusKind.MiniGameItem,
                    true,
                    GameLocale.Msg(lockPick.rotateKeyHoleButtonClicked ? "meta_lockpick_release" : "meta_lockpick_turn"),
                    customActivator: _ =>
                    {
                        if (lockPick.rotateKeyHoleButtonClicked)
                        {
                            lockPick.RotateKeyHolePannelUp();
                            return GameLocale.Msg("meta_lockpick_released");
                        }
                        if (inRange)
                        {
                            _lockPickTargetAngle = lockPick.middlePoint;
                            lockPick.lockPickImageRect.localEulerAngles = new Vector3(0f, 0f, lockPick.middlePoint);
                        }
                        lockPick.RotateKeyHolePannelDown();
                        return GameLocale.Msg("meta_lockpick_turning");
                    }));
            }
        }
    }

    public string BuildMetaOrEndingSummary(string activeScene)
    {
        if (activeScene == "Collection")
        {
            var stats = UnityEngine.Object.FindObjectOfType<CollectionStatisticsLoader>();
            if (stats != null && stats.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(stats.transform))
            {
                string st = RichTextCleaner.Clean(stats.statisticsText?.text);
                if (!string.IsNullOrWhiteSpace(st))
                {
                    return GameLocale.FmtMsg("meta_stats_fmt", new
                    {
                        label = GameLocale.CleanStatLabel(c => c.StatisticsString, "collection_statistics"),
                        body = st
                    });
                }
            }
        }

        if (activeScene is "Ending" or "EndingTrailer")
        {
            var anim = UnityEngine.Object.FindObjectOfType<EndingPanelAnimation>();
            if (anim != null && anim.isPanelActive)
                return BuildEndingAnimationSummary(anim);

            var ep = FindEndingPanelController();
            if (ep != null)
                return BuildEndingSummary(ep);
        }

        var ev = UnityEngine.Object.FindObjectOfType<MiniGame_Evidence>();
        if (ev != null && ev.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(ev.transform))
        {
            return GameLocale.FmtMsg("meta_evidence_summary_fmt", new
            {
                q = RichTextCleaner.Clean(ev.questionText?.text),
                g = RichTextCleaner.Clean(ev.guideText?.text),
                left = ev.remainingChance
            });
        }

        var herb = UnityEngine.Object.FindObjectOfType<MiniGame_HerbMix>();
        if (herb != null && herb.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(herb.transform))
        {
            return GameLocale.FmtMsg("meta_herb_summary_fmt", new
            {
                guide = RichTextCleaner.Clean(herb.controller?.guideText?.text)
            });
        }

        if (activeScene == "DlcShop")
            return BuildDlcShopSummary();

        if (activeScene == "AchievementShop")
            return BuildAchievementShopSummary();

        return string.Empty;
    }

    private static string BuildAchievementShopSummary()
    {
        string achPtLabel = GameLocale.CleanStatLabel(c => c.AchievementPointString, "ach_pt_label");
        int achPoints = GetCachedAchievementPointsOrUnknown();
        var gen = UnityEngine.Object.FindObjectOfType<AchievementShopItemGenerator>();
        int catIdx = GetActiveAchievementCategoryIndex(gen);
        string catName = catIdx >= 0 ? ResolveAchCategoryLabel(gen, catIdx) : GameLocale.Msg("shop_cat_default");

        int total = 0, buyable = 0, unaffordable = 0, locked = 0, dlc = 0, purchased = 0;

        void CountStatus(AchShopItemStatus st)
        {
            total++;
            switch (st)
            {
                case AchShopItemStatus.Buyable: buyable++; break;
                case AchShopItemStatus.Unaffordable: unaffordable++; break;
                case AchShopItemStatus.Locked: locked++; break;
                case AchShopItemStatus.NeedsDlc: dlc++; break;
                case AchShopItemStatus.PurchasedOrMaxed: purchased++; break;
            }
        }

        var items = UnityEngine.Object.FindObjectsOfType<AchievementItemObject>();
        if (items != null)
        {
            foreach (var it in items)
            {
                if (it == null || !it.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(it.transform))
                    continue;
                var btn = it.itemButton ?? it.GetComponentInChildren<Button>(true);
                bool canClick = btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable();
                CountStatus(EvaluateAchievementItemObject(it, canClick, achPoints, achPtLabel).Status);
            }
        }

        var assists = UnityEngine.Object.FindObjectsOfType<AchievementAssistAbility>();
        if (assists != null)
        {
            foreach (var aa in assists)
            {
                if (aa == null || !aa.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(aa.transform))
                    continue;
                var btn = aa.purchaseButton ?? aa.GetComponentInChildren<Button>(true);
                if (btn == null || !btn.gameObject.activeInHierarchy)
                    continue;
                CountStatus(EvaluateAchievementAssistAbility(aa, btn.IsInteractable(), achPoints, achPtLabel).Info.Status);
            }
        }

        var startEquips = UnityEngine.Object.FindObjectsOfType<StartingEquipmentButton>();
        if (startEquips != null)
        {
            foreach (var sb in startEquips)
            {
                if (sb == null || !sb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(sb.transform))
                    continue;
                var btn = sb.GetComponent<Button>() ?? sb.GetComponentInChildren<Button>(true);
                bool lockedFlag = sb.lockObject != null && sb.lockObject.activeInHierarchy;
                bool canClick = !lockedFlag && btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable();
                CountStatus(EvaluateStartingEquipmentShopButton(sb, canClick, achPoints, achPtLabel).Status);
            }
        }

        string ptsStr = achPoints >= 0 ? achPoints.ToString() : "0";
        if (total == 0)
            return GameLocale.FmtMsg("meta_shop_summary_tab_only_fmt", new { cat = catName, achPtLabel, pts = ptsStr });

        string counts = GameLocale.FmtMsg("meta_shop_summary_counts_fmt", new
        {
            total,
            buyable,
            unaffordable,
            locked,
            dlc,
            purchased
        });
        return GameLocale.FmtMsg("meta_shop_summary_fmt", new { cat = catName, achPtLabel, pts = ptsStr, counts });
    }

    private static string BuildDlcShopSummary()
    {
        var shopMgr = UnityEngine.Object.FindObjectOfType<DlcShopManager>();
        var items = new List<DlcShopItemObject>();
        var seen = new HashSet<int>();
        if (shopMgr?.dlcShopItemObjectList != null)
        {
            foreach (var it in shopMgr.dlcShopItemObjectList)
            {
                if (it != null && it.gameObject.activeInHierarchy && seen.Add(it.gameObject.GetInstanceID()))
                    items.Add(it);
            }
        }
        var found = UnityEngine.Object.FindObjectsOfType<DlcShopItemObject>();
        if (found != null)
        {
            foreach (var it in found)
            {
                if (it != null && it.gameObject.activeInHierarchy && seen.Add(it.gameObject.GetInstanceID()))
                    items.Add(it);
            }
        }

        if (items.Count == 0)
            return GameLocale.Msg("dlc_shop_summary_empty");

        int activated = 0;
        int unactivated = 0;
        int unpurchased = 0;
        foreach (var it in items)
        {
            switch (it.currentItemStatus)
            {
                case ENUM_DLC_SHOP_ITEM_STATUS.Activated: activated++; break;
                case ENUM_DLC_SHOP_ITEM_STATUS.NotActivated: unactivated++; break;
                case ENUM_DLC_SHOP_ITEM_STATUS.NotPurchased: unpurchased++; break;
            }
        }

        var shopPanel = shopMgr?.dlcShopItemPanel ?? FocusNavigator.GetCachedDlcShopItemPanel();
        string current = string.Empty;
        if (shopMgr?.currentSelectedObject != null)
            current = ResolveDlcItemName(shopMgr.currentSelectedObject);
        else if (shopPanel != null)
            current = RichTextCleaner.Clean(shopPanel.productNameText?.text);
        if (string.IsNullOrWhiteSpace(current))
            current = RichTextCleaner.StripAllTags(shopPanel?.dlcShopItemData?.name);

        string status = RichTextCleaner.Clean(shopPanel?.currentStatusText?.text);
        string desc = RichTextCleaner.Clean(shopPanel?.productDescriptionText?.text);
        string detail = string.Join("，", new[] { status, desc }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(detail))
            detail = GameLocale.Msg("dlc_panel_no_desc");

        return GameLocale.FmtMsg("dlc_shop_summary_fmt", new
        {
            total = items.Count,
            activated,
            unactivated,
            unpurchased,
            current = string.IsNullOrWhiteSpace(current) ? "-" : current,
            detail
        });
    }

    private static EndingPanelController? FindEndingPanelController()
    {
        string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (!string.Equals(scene, "Ending", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(scene, "EndingTrailer", StringComparison.OrdinalIgnoreCase))
            return null;

        var all = UnityEngine.Object.FindObjectsOfType<EndingPanelController>(true);
        if (all == null || all.Length == 0) return null;
        return all[0];
    }

    private static string BuildEndingAnimationSummary(EndingPanelAnimation anim)
    {
        if (anim.isAnimationPlaying)
            return GameLocale.Msg("ending_calculating");

        var parts = new List<string>();
        if (anim.subCompletePanelList != null)
        {
            for (int i = 0; i < anim.subCompletePanelList.Count; i++)
            {
                var sub = anim.subCompletePanelList[i];
                if (sub == null || !sub.gameObject.activeInHierarchy) continue;
                string sec = RichTextCleaner.Clean(sub.sectionText?.text);
                string val = RichTextCleaner.Clean(sub.valueText?.text);
                string pt = RichTextCleaner.Clean(sub.pointText?.text);
                string row = string.Join(" ", new[] { sec, val, pt }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(row))
                    parts.Add(row);
            }
        }

        string total = RichTextCleaner.Clean(anim.resultValueText?.text);
        if (string.IsNullOrWhiteSpace(total))
        {
            var completeCtrl = UnityEngine.Object.FindObjectOfType<EndingCompletePanelController>();
            total = RichTextCleaner.Clean(completeCtrl?.resultPointValueText?.text);
        }
        if (string.IsNullOrWhiteSpace(total)) total = "0";

        if (parts.Count == 0)
            return GameLocale.FmtMsg("ending_points_ready_total_fmt", new { total });

        return GameLocale.FmtMsg("ending_points_ready_fmt", new { total, detail = string.Join("；", parts) });
    }

    private static string BuildEndingSummary(EndingPanelController ep)
    {
        var anim = ep.endingPanelAnimation ?? UnityEngine.Object.FindObjectOfType<EndingPanelAnimation>();
        if (anim != null && anim.isPanelActive)
            return BuildEndingAnimationSummary(anim);

        var sb = new StringBuilder();
        string title = RichTextCleaner.Clean(ep.titleText?.text);
        if (!string.IsNullOrWhiteSpace(title)) sb.Append(title);

        if (ep.endingPanel != null && ep.endingPanel.activeInHierarchy)
        {
            var eos = UnityEngine.Object.FindObjectsOfType<EndingObject>();
            if (eos != null)
            {
                foreach (var eo in eos)
                {
                    if (eo == null || !eo.gameObject.activeInHierarchy) continue;
                    string t = RichTextCleaner.Clean(eo.titleText?.text);
                    string c = RichTextCleaner.Clean(eo.contentText?.text);
                    if (!string.IsNullOrWhiteSpace(t) || !string.IsNullOrWhiteSpace(c))
                        sb.Append($"。{t}：{c}");
                }
            }
        }

        if (ep.statisticsPanel != null && ep.statisticsPanel.activeInHierarchy)
        {
            var s = ep.statisticsPanelController ?? ep.statisticsPanel.GetComponent<EndingStatisticsPanelController>() ?? UnityEngine.Object.FindObjectOfType<EndingStatisticsPanelController>();
            if (s != null)
            {
                var sParts = new[]
                {
                    $"{RichTextCleaner.Clean(s.explorationTitleText?.text)} {RichTextCleaner.Clean(s.explorationContentText?.text)}".Trim(),
                    $"{RichTextCleaner.Clean(s.battleTitleText?.text)} {RichTextCleaner.Clean(s.battleContentText?.text)}".Trim(),
                    $"{RichTextCleaner.Clean(s.characterTitleText?.text)} {RichTextCleaner.Clean(s.characterContentText?.text)}".Trim(),
                    $"{RichTextCleaner.Clean(s.collectionTitleText?.text)} {RichTextCleaner.Clean(s.collectionContentText?.text)}".Trim()
                }.Where(x => !string.IsNullOrWhiteSpace(x));
                string joined = string.Join("；", sParts);
                if (!string.IsNullOrWhiteSpace(joined)) sb.Append($"。{joined}");
            }
        }

        if (ep.finishPanel != null && ep.finishPanel.activeInHierarchy)
        {
            var fp = UnityEngine.Object.FindObjectOfType<EndingFinishPanelController>();
            if (fp != null)
            {
                var fParts = new[]
                {
                    $"{RichTextCleaner.Clean(fp.explorationTitleText?.text)} {RichTextCleaner.Clean(fp.explorationContentText?.text)} {RichTextCleaner.Clean(fp.explorationPointText?.text)}".Trim(),
                    $"{RichTextCleaner.Clean(fp.battleTitleText?.text)} {RichTextCleaner.Clean(fp.battleContentText?.text)} {RichTextCleaner.Clean(fp.battlePointText?.text)}".Trim(),
                    $"{RichTextCleaner.Clean(fp.characterTitleText?.text)} {RichTextCleaner.Clean(fp.characterContentText?.text)} {RichTextCleaner.Clean(fp.characterPointText?.text)}".Trim(),
                    $"{RichTextCleaner.Clean(fp.extraPointTitleText?.text)} {RichTextCleaner.Clean(fp.extraPointContentText?.text)} {RichTextCleaner.Clean(fp.extraPointPointText?.text)}".Trim()
                }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                if (fParts.Count > 0)
                    sb.Append(GameLocale.FmtMsg("ending_breakdown_fmt", new { items = string.Join("；", fParts) }));

                string pts = RichTextCleaner.Clean(fp.gainedPointText?.text);
                if (!string.IsNullOrWhiteSpace(pts))
                    sb.Append(GameLocale.FmtMsg("meta_ending_points_fmt", new { pts }));
            }
        }

        return sb.ToString();
    }

    /// <summary>Reads and cleans a TMP_Text only when its GameObject is active in the hierarchy.</summary>
    private static string CleanActiveText(TMP_Text? txt)
    {
        return txt != null && txt.gameObject.activeInHierarchy
            ? RichTextCleaner.Clean(txt.text)
            : string.Empty;
    }

    /// <summary>Appends a non-empty label segment unless an equal entry (case-insensitive) already exists.</summary>
    private static void AddUniquePart(List<string> parts, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        foreach (string existing in parts)
        {
            if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
                return;
        }
        parts.Add(value);
    }

    /// <summary>Converts raw AchievementShop alerts like "10 成就点数不足" into natural phrasing.</summary>
    internal static string NormalizeAchievementAlertText(string? rawAlert)
    {
        string cleaned = RichTextCleaner.Clean(rawAlert);
        if (string.IsNullOrWhiteSpace(cleaned))
            return string.Empty;

        var m = Regex.Match(cleaned, @"^(\d+)\s+(.+)$");
        if (!m.Success)
            return cleaned;

        string diff = m.Groups[1].Value;
        string suffix = m.Groups[2].Value.Trim();
        string gameLabel = GameLocale.CleanStatLabel(c => c.NotEnoughAchievementPointString, "shop_not_enough_points_fallback");
        if (!string.IsNullOrWhiteSpace(gameLabel) &&
            (string.Equals(suffix, gameLabel, StringComparison.OrdinalIgnoreCase) ||
             suffix.Contains(gameLabel, StringComparison.OrdinalIgnoreCase) ||
             gameLabel.Contains(suffix, StringComparison.OrdinalIgnoreCase)))
        {
            return GameLocale.FmtMsg("shop_not_enough_points_diff_fmt", new { label = suffix, diff });
        }

        return cleaned;
    }

    /// <summary>Splits multiline shop descriptions and strips leading markdown bullet prefixes.</summary>
    internal static string CleanShopBulletLines(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var parts = new List<string>();
        foreach (string line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string cleaned = RichTextCleaner.Clean(line);
            if (string.IsNullOrWhiteSpace(cleaned))
                continue;
            string stripped = Regex.Replace(cleaned, @"^[\-\*\u2022]\s+", string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(stripped))
                parts.Add(stripped);
        }
        return string.Join("，", parts);
    }

    /// <summary>Builds a clean, bullet-free announcement body for AchievementShop equipment/skill popups.</summary>
    internal static string BuildAchievementShopPopupBody(GameObject rootGo)
    {
        if (rootGo == null)
            return string.Empty;

        var eqPop = rootGo.GetComponent<AchievementShopEquipmentPopup>() ?? rootGo.GetComponentInChildren<AchievementShopEquipmentPopup>(false);
        if (eqPop != null && eqPop.gameObject.activeInHierarchy)
        {
            string equipListPart = BuildEquipmentPackSummaryText(eqPop);
            return FormatAchievementShopPopupParts(
                CleanActiveText(eqPop.titleText),
                RichTextCleaner.StripAllTags(eqPop.equipmentPack?.Name),
                eqPop.costText,
                eqPop.alertText,
                eqPop.purchaseButton,
                equipListPart,
                eqPop.descriptionText?.text);
        }

        var skPop = rootGo.GetComponent<AchievementShopSkillPopup>() ?? rootGo.GetComponentInChildren<AchievementShopSkillPopup>(false);
        if (skPop != null && skPop.gameObject.activeInHierarchy)
        {
            return FormatAchievementShopPopupParts(
                CleanActiveText(skPop.titleText),
                RichTextCleaner.StripAllTags(skPop.skillPack?.Name),
                skPop.costText,
                skPop.alertText,
                skPop.purchaseButton,
                null,
                skPop.descriptionText?.text);
        }

        return string.Empty;
    }

    private static string FormatAchievementShopPopupParts(
        string activeTitle,
        string fallbackName,
        TMP_Text? costText,
        TMP_Text? alertText,
        Button? purchaseButton,
        string? preferredBody,
        string? rawDescription)
    {
        var parts = new List<string>();
        string title = !string.IsNullOrWhiteSpace(activeTitle) ? activeTitle : fallbackName;
        if (!string.IsNullOrWhiteSpace(title))
            parts.Add(title);

        string alert = NormalizeAchievementAlertText(CleanActiveText(alertText));
        string purchasedStr = GameLocale.CleanStatLabel(c => c.PurchasedString, "meta_shop_status_purchased");
        bool isPurchased = !string.IsNullOrWhiteSpace(alert) &&
            string.Equals(alert, purchasedStr, StringComparison.OrdinalIgnoreCase);

        string cost = CleanActiveText(costText);
        if (!isPurchased && !string.IsNullOrWhiteSpace(cost) &&
            (purchaseButton == null || purchaseButton.gameObject.activeInHierarchy))
        {
            string achPtLabel = GameLocale.CleanStatLabel(c => c.AchievementPointString, "ach_pt_label");
            parts.Add(GameLocale.FmtMsg("meta_shop_cost_fmt", new { achPtLabel, cost }));
        }

        if (!string.IsNullOrWhiteSpace(alert))
            parts.Add(alert);

        string body = !string.IsNullOrWhiteSpace(preferredBody) ? preferredBody : CleanShopBulletLines(rawDescription);
        if (!string.IsNullOrWhiteSpace(body))
            parts.Add(body);

        return string.Join("，", parts);
    }

    private static List<Equipment> GetEquipmentPackEntries(AchievementShopEquipmentPopup eqPop)
    {
        var result = new List<Equipment>();
        var itemList = eqPop.equipmentPack?.itemList;
        if (itemList == null || itemList.Count == 0)
            return result;

        foreach (int eqId in itemList)
        {
            try
            {
                var eq = EquipmentDao.GetEquipmentInfo(new Il2CppSystem.Nullable<int>(eqId));
                if (eq != null)
                    result.Add(eq);
            }
            catch { }
        }
        return result;
    }

    private static string BuildEquipmentPackSummaryText(AchievementShopEquipmentPopup eqPop)
    {
        var entries = GetEquipmentPackEntries(eqPop);
        if (entries.Count == 0)
            return string.Empty;

        var names = new List<string>();
        foreach (var eq in entries)
        {
            string n = RichTextCleaner.StripAllTags(eq.Name);
            if (!string.IsNullOrWhiteSpace(n))
                names.Add(n);
        }
        if (names.Count == 0)
            return string.Empty;

        return GameLocale.FmtMsg("shop_popup_equips_list_fmt", new
        {
            count = names.Count,
            items = string.Join("、", names)
        });
    }

    /// <summary>Exposes individual unlocked equipment details as inspectable focus items inside AchievementShopEquipmentPopup.</summary>
    private static void CollectAchievementEquipmentPopupInspectables(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<AchievementShopEquipmentPopup>();
        if (arr == null || arr.Length == 0)
            return;

        foreach (var eqPop in arr)
        {
            if (eqPop == null || !eqPop.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(eqPop.transform))
                continue;

            var details = new List<string>();
            foreach (var eq in GetEquipmentPackEntries(eqPop))
            {
                string detail = FocusNavigator.FormatEquipmentSlotDetail(eq);
                if (!string.IsNullOrWhiteSpace(detail))
                    details.Add(detail);
            }
            if (details.Count == 0)
                continue;

            var iconGos = new List<GameObject>();
            var icons = eqPop.GetComponentsInChildren<AchievementSkill>(false);
            if (icons != null)
            {
                int prefabId = eqPop.imagePrefab != null ? eqPop.imagePrefab.gameObject.GetInstanceID() : 0;
                foreach (var ic in icons)
                {
                    if (ic == null || ic.gameObject.GetInstanceID() == prefabId)
                        continue;
                    iconGos.Add(ic.gameObject);
                }
            }

            if (iconGos.Count >= details.Count)
            {
                int total = details.Count;
                for (int i = 0; i < total; i++)
                {
                    FocusNavigator.AppendInfoInspectable(
                        candidates,
                        coveredGoIds,
                        iconGos[i],
                        GameLocale.FmtMsg("shop_popup_equip_item_fmt", new { idx = i + 1, total, detail = details[i] }),
                        modalBoostOverride: 2,
                        sortGroup: 2,
                        sortOrder: i);
                }
            }
            else
            {
                var anchor = eqPop.descriptionText?.gameObject ?? eqPop.titleText?.gameObject ?? eqPop.gameObject;
                FocusNavigator.AppendInfoInspectable(
                    candidates,
                    coveredGoIds,
                    anchor,
                    GameLocale.FmtMsg("shop_popup_equips_detail_fmt", new { count = details.Count, details = string.Join("；", details) }),
                    modalBoostOverride: 2,
                    sortGroup: 2,
                    sortOrder: 0);
            }
        }
    }
}
