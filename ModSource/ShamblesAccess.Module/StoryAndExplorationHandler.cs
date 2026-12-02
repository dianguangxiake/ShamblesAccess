using System.Text;
using ShamblesAccess.Contracts;
using UnityEngine;

namespace ShamblesAccess.Module;

internal sealed class StoryAndExplorationHandler
{
    private readonly IModHost _host;
    private readonly FocusNavigator _navigator;

    private string _lastSpokenStory = string.Empty;
    private DateTime _lastSpokenStoryUtc = DateTime.MinValue;
    private DateTime _lastChoicePromptUtc = DateTime.MinValue;
    private readonly List<string> _recentTurnSentences = new();
    private bool _clearTurnOnNextSentence;
    private static int _closingShopInstanceId;
    private int _lastShopClickFrame = -1;
    private int _lastShopClickItemId;

    private enum StorySurface
    {
        None = 0,
        InsideAreaShop,
        DeleteCardPopup,
        ExplorationMain
    }

    private enum ShopZoneMode
    {
        All = 0,
        AffordableOnly = 1,
        CardsOnly = 2,
        EquipmentsOnly = 3,
        ActionsAndDetail = 4
    }

    private enum DeleteCardZoneMode
    {
        All = 0,
        SelectedOnly = 1,
        UnselectedOnly = 2,
        ActionsOnly = 3
    }

    private enum ExploreZoneMode
    {
        All = 0,
        StoryAndChoices = 1,
        DeckCardsOnly = 2,
        HudAndTools = 3
    }

    private ShopZoneMode _shopZoneMode = ShopZoneMode.All;
    private DeleteCardZoneMode _deleteZoneMode = DeleteCardZoneMode.All;
    private ExploreZoneMode _exploreZoneMode = ExploreZoneMode.All;
    private string _lastExploreScene = string.Empty;
    private readonly HashSet<int> _exploreDeckCardIds = new();
    private int _lastFilteredRealCount;

    internal readonly struct ShopPurchaseSnapshot
    {
        public ShopPurchaseSnapshot(bool hadSelection, bool wasSoldOut, int itemId, string itemSummary, int itemCost, int goldBefore, int purchasedCountBefore)
        {
            HadSelection = hadSelection;
            WasSoldOut = wasSoldOut;
            ItemId = itemId;
            ItemSummary = itemSummary;
            ItemCost = itemCost;
            GoldBefore = goldBefore;
            PurchasedCountBefore = purchasedCountBefore;
        }

        public bool HadSelection { get; }
        public bool WasSoldOut { get; }
        public int ItemId { get; }
        public string ItemSummary { get; }
        public int ItemCost { get; }
        public int GoldBefore { get; }
        public int PurchasedCountBefore { get; }
    }

    public string LatestStorySentence => _recentTurnSentences.Count > 0
        ? string.Join("，", _recentTurnSentences)
        : _lastSpokenStory;

    public void ResetTurnHistory()
    {
        _recentTurnSentences.Clear();
        _clearTurnOnNextSentence = false;
    }

    public StoryAndExplorationHandler(IModHost host, FocusNavigator navigator)
    {
        _host = host;
        _navigator = navigator;
    }

    public void OnEncounterInitialized(EventEncounterManager mgr)
    {
        ResetTurnHistory();
        _exploreZoneMode = ExploreZoneMode.All;
        try
        {
            var titles = new List<string>();
            if (mgr.eventEncounterButtonObjectList != null)
            {
                for (int i = 0; i < mgr.eventEncounterButtonObjectList.Count; i++)
                {
                    var btn = mgr.eventEncounterButtonObjectList[i];
                    if (btn == null || !btn.gameObject.activeInHierarchy) continue;
                    string t = RichTextCleaner.Clean(btn.titleText != null ? btn.titleText.text : null);
                    if (!string.IsNullOrWhiteSpace(t))
                        titles.Add(t);
                }
            }

            string rerollInfo = string.Empty;
            if (mgr.encounterRerollButton != null && mgr.encounterRerollButton.interactable)
            {
                string cnt = RichTextCleaner.Clean(mgr.encounterRerollButton.rerollCountText?.text);
                rerollInfo = string.IsNullOrWhiteSpace(cnt)
                    ? GameLocale.Msg("story_reroll_short")
                    : GameLocale.FmtMsg("story_reroll_cnt_short_fmt", new { count = cnt });
            }

            string msg = titles.Count > 0
                ? GameLocale.FmtMsg("encounter_list_prompt_fmt", new
                {
                    count = titles.Count,
                    titles = string.Join("、", titles),
                    reroll = rerollInfo
                })
                : GameLocale.FmtMsg("encounter_empty_prompt_fmt", new { reroll = rerollInfo });

            _host.Speak(msg, interrupt: true, channel: "story");
            _navigator.ScheduleRescan(280, FocusKind.Encounter);
            _navigator.ScheduleRescan(650, FocusKind.Encounter);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnEncounterInitialized error: {ex.Message}");
        }
    }

    public void OnEncounterSelected(EventEncounterButtonObject? btn)
    {
        ResetTurnHistory();
        if (btn == null) return;
        string title = RichTextCleaner.Clean(btn.titleText != null ? btn.titleText.text : null);
        if (!string.IsNullOrWhiteSpace(title))
            _host.Speak(GameLocale.FmtMsg("encounter_goto_fmt", new { title }), interrupt: true, channel: "story");
        _navigator.ScheduleRescan(300, FocusKind.NextStory);
    }

    public void OnStorySentenceAdded(SentenceController sc, StorySentence? sentenceData)
    {
        try
        {
            string? raw = !string.IsNullOrWhiteSpace(sentenceData?.text)
                ? sentenceData!.text
                : sc?.fullString;
            if (string.IsNullOrWhiteSpace(raw))
                return;

            try
            {
                string parsed = TextParser.ParseInsideAreaString(raw) ?? raw;
                raw = TextParser.EndParse(parsed) ?? parsed;
            }
            catch { }

            string cleaned = RichTextCleaner.Clean(raw, resolvePlayerName: true);
            if (string.IsNullOrWhiteSpace(cleaned))
                return;

            var now = DateTime.UtcNow;
            if (cleaned == _lastSpokenStory && (now - _lastSpokenStoryUtc).TotalMilliseconds < 1200)
                return;

            if (_clearTurnOnNextSentence)
            {
                _recentTurnSentences.Clear();
                _clearTurnOnNextSentence = false;
            }
            if (_recentTurnSentences.Count >= 6)
                _recentTurnSentences.RemoveAt(0);
            if (_recentTurnSentences.Count == 0 || _recentTurnSentences[^1] != cleaned)
                _recentTurnSentences.Add(cleaned);

            bool recentStory = (now - _lastSpokenStoryUtc).TotalMilliseconds < 3500;
            bool recentChoice = (now - _lastChoicePromptUtc).TotalMilliseconds < 350;
            _lastSpokenStory = cleaned;
            _lastSpokenStoryUtc = now;

            // Queue rapid back-to-back story beats sequentially so consecutive speaker lines are not truncated.
            bool interrupt = !recentStory && !recentChoice;
            _host.Speak(cleaned, interrupt: interrupt, channel: "story");
            _navigator.ScheduleRescan(220, FocusKind.NextStory);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnStorySentenceAdded error: {ex.Message}");
        }
    }

    public void OnNextStoryIconActivated()
    {
        _navigator.ScheduleRescan(120, FocusKind.NextStory);
    }

    public void OnSelectionInitialized(SelectionController sc, Il2CppSystem.Collections.Generic.List<StorySelection>? selectionList)
    {
        try
        {
            _lastChoicePromptUtc = DateTime.UtcNow;
            _clearTurnOnNextSentence = true;
            _host.Speak(GameLocale.Msg("story_choice_available"), interrupt: false, channel: "story");
            _navigator.ScheduleRescan(260, FocusKind.StoryChoice);
            _navigator.ScheduleRescan(680, FocusKind.StoryChoice);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnSelectionInitialized error: {ex.Message}");
        }
    }

    public void OnRewardPopupInitialized(InsideAreaRewardPopupController? popup)
    {
        try
        {
            var parts = new List<string>();
            if (popup != null)
            {
                var expCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupEXPController>(true);
                if (expCtrl != null && expCtrl.gameObject.activeSelf)
                {
                    string g = RichTextCleaner.Clean(expCtrl.gainedExpText?.text);
                    string lv = RichTextCleaner.Clean(expCtrl.currentLevelText?.text);
                    string cur = RichTextCleaner.Clean(expCtrl.currentExpText?.text);
                    string item = string.Join("，", new[] { g, lv, cur }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (!string.IsNullOrWhiteSpace(item)) parts.Add(GameLocale.FmtMsg("reward_exp_fmt", new { detail = item }));
                }

                var goldCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupGoldController>(true);
                if (goldCtrl != null && goldCtrl.gameObject.activeSelf)
                {
                    string g = RichTextCleaner.Clean(goldCtrl.goldText?.text);
                    if (!string.IsNullOrWhiteSpace(g)) parts.Add(GameLocale.FmtMsg("reward_gold_fmt", new { detail = g }));
                }

                var hpCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupHPController>(true);
                if (hpCtrl != null && hpCtrl.gameObject.activeSelf)
                {
                    string gh = RichTextCleaner.Clean(hpCtrl.gainedHpText?.text);
                    string ch = RichTextCleaner.Clean(hpCtrl.currentHpText?.text);
                    string item = string.Join("，", new[] { gh, ch }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (!string.IsNullOrWhiteSpace(item)) parts.Add(GameLocale.FmtMsg("reward_hp_fmt", new { detail = item }));
                }

                var repCtrls = popup.GetComponentsInChildren<InsideAreaRewardPopupReputationController>(true);
                if (repCtrls != null)
                {
                    foreach (var repCtrl in repCtrls)
                    {
                        if (repCtrl == null || !repCtrl.gameObject.activeSelf) continue;
                        string fac = RichTextCleaner.Clean(repCtrl.repuataionFactionText?.text);
                        string chg = RichTextCleaner.Clean(repCtrl.repuataionChangeText?.text);
                        string item = string.Join(" ", new[] { fac, chg }.Where(s => !string.IsNullOrWhiteSpace(s)));
                        if (!string.IsNullOrWhiteSpace(item)) parts.Add(GameLocale.FmtMsg("reward_rep_fmt", new { detail = item }));
                    }
                }

                var gainCardCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupGainCardController>(true);
                if (gainCardCtrl != null && gainCardCtrl.gameObject.activeSelf && gainCardCtrl.cardList != null)
                {
                    var cards = new List<string>();
                    for (int i = 0; i < gainCardCtrl.cardList.Count; i++)
                    {
                        var go = gainCardCtrl.cardList[i];
                        var c = go != null ? go.GetComponent<CardObjectUI>()?.cardData : null;
                        if (c != null) cards.Add(FocusNavigator.DescribeCardData(c));
                    }
                    if (cards.Count > 0) parts.Add(GameLocale.FmtMsg("reward_gain_cards_fmt", new { cards = string.Join("；", cards) }));
                }

                var lostCardCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupLostCardController>(true);
                if (lostCardCtrl != null && lostCardCtrl.gameObject.activeSelf && lostCardCtrl.cardList != null)
                {
                    var lost = new List<string>();
                    for (int i = 0; i < lostCardCtrl.cardList.Count; i++)
                    {
                        var go = lostCardCtrl.cardList[i];
                        var c = go != null ? go.GetComponent<CardObjectUI>()?.cardData : null;
                        if (c != null) lost.Add(RichTextCleaner.StripAllTags(c.Name));
                    }
                    if (lost.Count > 0) parts.Add(GameLocale.FmtMsg("reward_lost_cards_fmt", new { cards = string.Join("、", lost) }));
                }

                var eqCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupGainEquipmentController>(true);
                if (eqCtrl != null && eqCtrl.gameObject.activeSelf && eqCtrl.equipmentList != null)
                {
                    var eqs = new List<string>();
                    for (int i = 0; i < eqCtrl.equipmentList.Count; i++)
                    {
                        var go = eqCtrl.equipmentList[i];
                        var eq = go != null ? go.GetComponent<InsideAreaRewardPopupEquipmentObject>()?.EquipmentData : null;
                        if (eq != null) eqs.Add(FocusNavigator.DescribeEquipmentData(eq));
                    }
                    if (eqs.Count > 0) parts.Add(GameLocale.FmtMsg("reward_gain_equip_fmt", new { items = string.Join("；", eqs) }));
                }

                var jCtrl = popup.GetComponentInChildren<InsideAreaRewardPopupGainJournalController>(true);
                if (jCtrl != null && jCtrl.gameObject.activeSelf)
                {
                    string jt = RichTextCleaner.Clean(jCtrl.journalListText?.text);
                    if (!string.IsNullOrWhiteSpace(jt)) parts.Add(GameLocale.FmtMsg("reward_gain_journal_fmt", new { journals = jt }));
                }
            }

            string summary = parts.Count > 0
                ? GameLocale.FmtMsg("reward_summary_fmt", new { parts = string.Join("；", parts) })
                : GameLocale.Msg("reward_fallback");

            _host.Speak(summary, interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(280);
            _navigator.ScheduleRescan(700);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnRewardPopupInitialized error: {ex.Message}");
        }
    }

    internal static InsideAreaShopController? FindActiveShopController()
    {
        try
        {
            var ctrls = UnityEngine.Object.FindObjectsOfType<InsideAreaShopController>();
            if (ctrls == null) return null;
            foreach (var c in ctrls)
            {
                if (c == null || !c.isActiveAndEnabled || !c.gameObject.activeInHierarchy)
                    continue;
                if (c.shopPopupCanvas != null && !c.shopPopupCanvas.activeInHierarchy)
                    continue;
                if (c.shopPopup != null && !c.shopPopup.activeSelf)
                    continue;
                return c;
            }
        }
        catch { }
        return null;
    }

    internal static bool IsInsideAreaShopActive(out InsideAreaShopController? shop)
    {
        shop = FindActiveShopController();
        if (shop == null)
        {
            _closingShopInstanceId = 0;
            return false;
        }
        if (_closingShopInstanceId == shop.GetInstanceID())
            return false;
        return true;
    }

    internal static bool IsInsideAreaShopActive() => IsInsideAreaShopActive(out _);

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

    private static bool HasVisibleUnlockPopup()
    {
        var arr = UnityEngine.Object.FindObjectsOfType<UnlockContentsPopupObject>();
        if (arr == null) return false;
        foreach (var up in arr)
        {
            if (up != null && up.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(up.transform) &&
                up.isActivated && !up.isClosed)
                return true;
        }
        return false;
    }

    private static bool HasGlobalOverlayBlocker()
    {
        return HasVisibleComponent<OptionPopup>() ||
               HasVisibleComponent<AlertPopup>() ||
               HasVisibleComponent<ButtonPopup>() ||
               HasVisibleComponent<ErrorPopupController>() ||
               HasVisibleComponent<EventHintManager>() ||
               TutorialAndOverlayHandler.IsTrailerOverlayActive() ||
               HasVisibleUnlockPopup() ||
               TutorialAndOverlayHandler.IsTutorialOverlayActive();
    }

    private static bool HasAnyExplorationSubModalOpen()
    {
        return HasGlobalOverlayBlocker() ||
               HasVisibleComponent<UIBarCharacterInfoUIController>() ||
               HasVisibleComponent<UIBarMapController>() ||
               HasVisibleComponent<CurrentDeckPopupController>() ||
               HasVisibleComponent<SelectedStarterPackLoader>() ||
               HasVisibleComponent<EquipmentEffectPopup>() ||
               HasVisibleComponent<ExplorerDirectoryLoader>() ||
               HasVisibleComponent<ExplorerInfoLoader>() ||
               HasVisibleComponent<InsideAreaSentenceImagePopup>() ||
               HasVisibleComponent<AchieveCardLayerController>() ||
               HasVisibleComponent<InsideAreaRewardPopupController>() ||
               HasVisibleComponent<InsideAreaInteractableSelectionPrefabController>() ||
               HasVisibleComponent<MiniGame_PopupController>() ||
               HasVisibleComponent<InteratableSelection_100001_BunkerPanel>() ||
               HasVisibleComponent<EquipmentTreeLayer>() ||
               HasVisibleComponent<GenerationLayerSwitcher>();
    }

    public bool IsInsideAreaShopTopModal()
    {
        if (!IsInsideAreaShopActive(out _))
            return false;
        if (HasGlobalOverlayBlocker() ||
            HasVisibleComponent<UIBarCharacterInfoUIController>() ||
            HasVisibleComponent<UIBarMapController>() ||
            HasVisibleComponent<CurrentDeckPopupController>() ||
            HasVisibleComponent<SelectedStarterPackLoader>() ||
            HasVisibleComponent<EquipmentEffectPopup>() ||
            HasVisibleComponent<ExplorerDirectoryLoader>() ||
            HasVisibleComponent<ExplorerInfoLoader>())
            return false;
        return true;
    }

    private static InsideAreaDeleteCardPopup? FindActiveDeleteCardPopup()
    {
        var arr = UnityEngine.Object.FindObjectsOfType<InsideAreaDeleteCardPopup>();
        if (arr == null) return null;
        foreach (var p in arr)
        {
            if (p == null || !p.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(p.transform))
                continue;
            if (p.deleteCardCanvas != null && !p.deleteCardCanvas.activeInHierarchy)
                continue;
            return p;
        }
        return null;
    }

    private StorySurface DetectStorySurface(out InsideAreaShopController? activeShop, out InsideAreaDeleteCardPopup? activeDelete)
    {
        activeShop = null;
        activeDelete = null;

        string scene = FocusNavigator.GetActiveSceneName();
        if (!string.Equals(scene, _lastExploreScene, StringComparison.Ordinal))
        {
            _lastExploreScene = scene;
            _shopZoneMode = ShopZoneMode.All;
            _deleteZoneMode = DeleteCardZoneMode.All;
            _exploreZoneMode = ExploreZoneMode.All;
        }

        if (!string.IsNullOrEmpty(scene) && !string.Equals(scene, "InsideArea", StringComparison.Ordinal))
            return StorySurface.None;

        if (HasGlobalOverlayBlocker())
            return StorySurface.None;

        if (IsInsideAreaShopActive(out activeShop) && activeShop != null)
            return IsInsideAreaShopTopModal() ? StorySurface.InsideAreaShop : StorySurface.None;

        activeDelete = FindActiveDeleteCardPopup();
        if (activeDelete != null)
        {
            if (HasVisibleComponent<UIBarCharacterInfoUIController>() ||
                HasVisibleComponent<UIBarMapController>() ||
                HasVisibleComponent<CurrentDeckPopupController>() ||
                HasVisibleComponent<EquipmentEffectPopup>())
                return StorySurface.None;
            return StorySurface.DeleteCardPopup;
        }

        if (HasAnyExplorationSubModalOpen())
            return StorySurface.None;

        return string.Equals(scene, "InsideArea", StringComparison.Ordinal)
            ? StorySurface.ExplorationMain
            : StorySurface.None;
    }

    private static InsideAreaShopItemObject? ResolveShopItemComponent(FocusEntry entry)
    {
        var go = entry.GameObject;
        if (go == null) return null;
        return go.GetComponent<InsideAreaShopItemObject>() ?? go.GetComponentInParent<InsideAreaShopItemObject>(true);
    }

    private static bool IsStoryPrimaryEntry(FocusKind kind) =>
        kind == FocusKind.StoryChoice ||
        kind == FocusKind.Encounter ||
        kind == FocusKind.EncounterReroll ||
        kind == FocusKind.NextStory ||
        kind == FocusKind.MiniGameItem ||
        kind == FocusKind.EventHintItem;

    private string GetCurrentZoneModeLabel(StorySurface surface) => surface switch
    {
        StorySurface.InsideAreaShop => _shopZoneMode switch
        {
            ShopZoneMode.AffordableOnly => GameLocale.Msg("zone_shop_affordable"),
            ShopZoneMode.CardsOnly => GameLocale.Msg("zone_shop_cards"),
            ShopZoneMode.EquipmentsOnly => GameLocale.Msg("zone_shop_equips"),
            ShopZoneMode.ActionsAndDetail => GameLocale.Msg("zone_shop_actions"),
            _ => GameLocale.Msg("zone_shop_all")
        },
        StorySurface.DeleteCardPopup => _deleteZoneMode switch
        {
            DeleteCardZoneMode.SelectedOnly => GameLocale.Msg("zone_del_selected"),
            DeleteCardZoneMode.UnselectedOnly => GameLocale.Msg("zone_del_unselected"),
            DeleteCardZoneMode.ActionsOnly => GameLocale.Msg("zone_del_actions"),
            _ => GameLocale.Msg("zone_del_all")
        },
        StorySurface.ExplorationMain => _exploreZoneMode switch
        {
            ExploreZoneMode.StoryAndChoices => GameLocale.Msg("zone_explore_story"),
            ExploreZoneMode.DeckCardsOnly => GameLocale.Msg("zone_explore_deck"),
            ExploreZoneMode.HudAndTools => GameLocale.Msg("zone_explore_hud"),
            _ => GameLocale.Msg("zone_explore_all")
        },
        _ => string.Empty
    };

    public bool TryHandleStoryOrShopHotkey()
    {
        if (!Input.GetKeyDown(KeyCode.F))
            return false;

        string scene = FocusNavigator.GetActiveSceneName();
        if (!string.IsNullOrEmpty(scene) && !string.Equals(scene, "InsideArea", StringComparison.Ordinal))
            return false;

        if (HasGlobalOverlayBlocker())
            return false;

        StorySurface surface = DetectStorySurface(out _, out _);
        if (surface == StorySurface.None)
        {
            bool hasInSceneDeckOrUiBar =
                HasVisibleComponent<UIBarCharacterInfoUIController>() ||
                HasVisibleComponent<UIBarMapController>() ||
                HasVisibleComponent<CurrentDeckPopupController>() ||
                HasVisibleComponent<EquipmentEffectPopup>();
            if (hasInSceneDeckOrUiBar && (IsInsideAreaShopActive() || FindActiveDeleteCardPopup() != null))
            {
                _host.Speak(GameLocale.Msg("prep_tab_close_popup_first"), interrupt: true, channel: "focus");
                return true;
            }
            return false;
        }

        switch (surface)
        {
            case StorySurface.InsideAreaShop:
                _shopZoneMode = (ShopZoneMode)(((int)_shopZoneMode + 1) % 5);
                break;
            case StorySurface.DeleteCardPopup:
                _deleteZoneMode = (DeleteCardZoneMode)(((int)_deleteZoneMode + 1) % 4);
                break;
            case StorySurface.ExplorationMain:
                _exploreZoneMode = (ExploreZoneMode)(((int)_exploreZoneMode + 1) % 4);
                break;
        }

        FocusNavigator.BumpTopologyVersion();
        var items = _navigator.RefreshItems(keepCurrent: false);
        int count = _lastFilteredRealCount > 0 ? _lastFilteredRealCount : (items.Count > 1 ? items.Count : _lastFilteredRealCount);
        string modeLabel = GetCurrentZoneModeLabel(surface);
        _host.Speak(GameLocale.FmtMsg("prep_zone_switched_fmt", new { mode = modeLabel, count }), interrupt: true, channel: "focus");
        return true;
    }

    public void FilterStoryOrShopFocusEntries(List<FocusEntry> items, int maxBoost)
    {
        if (maxBoost >= 3)
            return;

        for (int i = 0; i < items.Count; i++)
        {
            var kind = items[i].Kind;
            if (kind == FocusKind.TutorialStep || kind == FocusKind.TrailerControl)
                return;
        }

        StorySurface surface = DetectStorySurface(out var activeShop, out var activeDelete);
        if (surface == StorySurface.None)
            return;

        if (surface == StorySurface.InsideAreaShop && activeShop != null)
        {
            items.RemoveAll(e => e.GameObject == null || !e.GameObject.transform.IsChildOf(activeShop.transform));
            if (_shopZoneMode == ShopZoneMode.All)
            {
                _lastFilteredRealCount = items.Count;
                return;
            }

            int gold = _shopZoneMode == ShopZoneMode.AffordableOnly ? GetShopPlayerGold(activeShop) : 0;
            var kept = new List<FocusEntry>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var entry = items[i];
                if (_shopZoneMode == ShopZoneMode.ActionsAndDetail)
                {
                    if (entry.Kind != FocusKind.ShopItem)
                        kept.Add(entry);
                    continue;
                }

                if (entry.Kind != FocusKind.ShopItem)
                    continue;

                var shopItem = ResolveShopItemComponent(entry);
                if (shopItem == null)
                    continue;

                bool keep = _shopZoneMode switch
                {
                    ShopZoneMode.AffordableOnly => !shopItem.is_purchased && GetShopItemCost(shopItem) <= gold,
                    ShopZoneMode.CardsOnly => TryResolveShopItemKind(shopItem, out bool isCard, out _) && isCard,
                    ShopZoneMode.EquipmentsOnly => TryResolveShopItemKind(shopItem, out _, out bool isEquip) && isEquip,
                    _ => true
                };
                if (keep)
                    kept.Add(entry);
            }

            _lastFilteredRealCount = kept.Count;
            items.Clear();
            if (kept.Count > 0)
            {
                items.AddRange(kept);
                return;
            }

            GameObject anchor = activeShop.endButton?.gameObject ?? activeShop.buyButton?.gameObject ?? activeShop.gameObject;
            string modeLabel = GetCurrentZoneModeLabel(surface);
            items.Add(FocusNavigator.BuildEntry(
                anchor,
                null,
                FocusKind.InfoCard,
                true,
                GameLocale.FmtMsg("zone_empty_placeholder_fmt", new { mode = modeLabel }),
                customActivator: e => e.Label,
                modalBoostOverride: 2,
                sortGroup: 1,
                sortOrder: 0));
            return;
        }

        if (surface == StorySurface.DeleteCardPopup && activeDelete != null)
        {
            if (maxBoost != 2 || _deleteZoneMode == DeleteCardZoneMode.All)
            {
                _lastFilteredRealCount = items.Count;
                return;
            }

            var kept = new List<FocusEntry>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var entry = items[i];
                bool isCard = entry.Kind == FocusKind.DeleteCard;
                if (_deleteZoneMode == DeleteCardZoneMode.ActionsOnly)
                {
                    if (!isCard) kept.Add(entry);
                    continue;
                }

                if (!isCard || entry.GameObject == null)
                    continue;

                var cardObj = entry.GameObject.GetComponent<InsideAreaCardObject>();
                bool selected = cardObj != null && cardObj.isSelected;
                if ((_deleteZoneMode == DeleteCardZoneMode.SelectedOnly && selected) ||
                    (_deleteZoneMode == DeleteCardZoneMode.UnselectedOnly && !selected))
                {
                    kept.Add(entry);
                }
            }

            _lastFilteredRealCount = kept.Count;
            items.Clear();
            if (kept.Count > 0)
            {
                items.AddRange(kept);
                return;
            }

            GameObject anchor = activeDelete.cardDeleteButton?.gameObject ?? activeDelete.gameObject;
            string modeLabel = GetCurrentZoneModeLabel(surface);
            items.Add(FocusNavigator.BuildEntry(
                anchor,
                null,
                FocusKind.InfoCard,
                true,
                GameLocale.FmtMsg("zone_empty_placeholder_fmt", new { mode = modeLabel }),
                customActivator: e => e.Label,
                modalBoostOverride: 2,
                sortGroup: 1,
                sortOrder: 0));
            return;
        }

        if (surface == StorySurface.ExplorationMain && maxBoost == 0)
        {
            if (_exploreZoneMode == ExploreZoneMode.All)
            {
                _lastFilteredRealCount = items.Count;
                return;
            }

            var kept = new List<FocusEntry>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var entry = items[i];
                bool isStory = IsStoryPrimaryEntry(entry.Kind);
                bool isDeck = _exploreDeckCardIds.Contains(entry.InstanceId);
                bool keep = _exploreZoneMode switch
                {
                    ExploreZoneMode.StoryAndChoices => isStory,
                    ExploreZoneMode.DeckCardsOnly => isDeck,
                    ExploreZoneMode.HudAndTools => !isStory && !isDeck,
                    _ => true
                };
                if (keep)
                    kept.Add(entry);
            }

            _lastFilteredRealCount = kept.Count;
            items.Clear();
            if (kept.Count > 0)
            {
                items.AddRange(kept);
                return;
            }

            GameObject? anchor = UnityEngine.Object.FindObjectOfType<InsideAreaCharacterInfoController>()?.gameObject;
            if (anchor == null)
                anchor = UnityEngine.Object.FindObjectOfType<Canvas>()?.gameObject;
            if (anchor != null)
            {
                string modeLabel = GetCurrentZoneModeLabel(surface);
                items.Add(FocusNavigator.BuildEntry(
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
    }

    internal static List<InsideAreaShopItemObject> CollectShopItemsOrdered(InsideAreaShopController shop)
    {
        var result = new List<InsideAreaShopItemObject>();
        var seenIds = new HashSet<int>();
        if (shop.itemList != null)
        {
            for (int i = 0; i < shop.itemList.Count; i++)
            {
                var it = shop.itemList[i];
                if (it == null) continue;
                int id = it.GetInstanceID();
                if (seenIds.Add(id))
                    result.Add(it);
            }
        }
        var childItems = shop.GetComponentsInChildren<InsideAreaShopItemObject>(true);
        if (childItems != null)
        {
            foreach (var it in childItems)
            {
                if (it == null) continue;
                if (seenIds.Add(it.GetInstanceID()))
                    result.Add(it);
            }
        }
        return result;
    }

    internal static int GetShopPlayerGold(InsideAreaShopController? shop)
    {
        if (TryParseFirstNonNegativeInt(RichTextCleaner.Clean(shop?.currentGoldText?.text), out int uiGold))
            return uiGold;
        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw != null)
                return Math.Max(0, raw.gold);
        }
        catch { }
        return 0;
    }

    internal static int GetShopItemCost(InsideAreaShopItemObject? item)
    {
        if (item == null) return 0;
        try
        {
            if (item.costTable != null && item.costTable.ContainsKey(item.discountGrade))
                return item.costTable[item.discountGrade];
        }
        catch { }

        string rawCost = RichTextCleaner.Clean(item.itemCost != null && item.itemCost.gameObject.activeInHierarchy ? item.itemCost.text : null);
        if (string.IsNullOrWhiteSpace(rawCost))
            rawCost = RichTextCleaner.Clean(item.itemCost_Card != null ? item.itemCost_Card.text : null);
        return ParseFirstNonNegativeInt(rawCost);
    }

    internal static bool IsNonEmptyShopCard(Card? card)
    {
        return card != null &&
               (card.Index > 0 ||
                !string.IsNullOrWhiteSpace(card.Name) ||
                !string.IsNullOrWhiteSpace(card.Description));
    }

    internal static bool IsNonEmptyShopEquipment(Equipment? eq)
    {
        return eq != null &&
               (eq.Index > 0 ||
                !string.IsNullOrWhiteSpace(eq.Name) ||
                !string.IsNullOrWhiteSpace(eq.Description) ||
                !string.IsNullOrWhiteSpace(eq.effectDescription));
    }

    internal static bool TryResolveShopItemKind(InsideAreaShopItemObject? item, out bool isCard, out bool isEquip)
    {
        isCard = false;
        isEquip = false;
        if (item == null) return false;

        bool hasCard = IsNonEmptyShopCard(item.cardData);
        bool hasEquip = IsNonEmptyShopEquipment(item.equipmentData);
        if (hasCard && !hasEquip)
        {
            isCard = true;
            return true;
        }
        if (hasEquip && !hasCard)
        {
            isEquip = true;
            return true;
        }

        if (item.itemTypeEnum == ENUM_INSIDE_AREA_SHOP_ITEM_TYPE.CARD)
        {
            isCard = true;
            return true;
        }
        if (item.cardObject != null && item.cardObject.gameObject.activeSelf &&
            (item.equipmentObject == null || !item.equipmentObject.activeSelf))
        {
            isCard = true;
            return true;
        }

        isEquip = true;
        return true;
    }

    internal static string GetShopItemShortName(InsideAreaShopItemObject? item)
    {
        if (item == null) return GameLocale.Msg("shop_item_unknown");
        if (TryResolveShopItemKind(item, out bool isCard, out bool isEquip))
        {
            if (isCard && item.cardData != null && !string.IsNullOrWhiteSpace(item.cardData.Name))
                return RichTextCleaner.StripAllTags(item.cardData.Name);
            if (isEquip && item.equipmentData != null && !string.IsNullOrWhiteSpace(item.equipmentData.Name))
                return RichTextCleaner.StripAllTags(item.equipmentData.Name);
        }
        string live = RichTextCleaner.Clean(item.itemName?.text);
        return string.IsNullOrWhiteSpace(live) ? GameLocale.Msg("shop_item_unknown") : live;
    }

    internal static bool TryParseFirstNonNegativeInt(string? raw, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        int val = 0;
        bool found = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c >= '0' && c <= '9')
            {
                found = true;
                val = val * 10 + (c - '0');
            }
            else if (found)
            {
                break;
            }
        }
        if (!found) return false;
        value = val;
        return true;
    }

    private static int ParseFirstNonNegativeInt(string? raw)
    {
        return TryParseFirstNonNegativeInt(raw, out int val) ? val : 0;
    }

    private static void ComputeShopCounts(
        InsideAreaShopController shop,
        out int availTotal,
        out int availCards,
        out int availEquips,
        out int soldOutCount)
    {
        availTotal = 0;
        availCards = 0;
        availEquips = 0;
        soldOutCount = 0;
        var items = CollectShopItemsOrdered(shop);
        foreach (var it in items)
        {
            if (it == null || !it.gameObject.activeSelf) continue;
            if (it.is_purchased)
            {
                soldOutCount++;
                continue;
            }
            availTotal++;
            if (TryResolveShopItemKind(it, out bool isCard, out _) && isCard)
                availCards++;
            else
                availEquips++;
        }
    }

    private static string BuildShopAvailabilityClause(InsideAreaShopController shop)
    {
        ComputeShopCounts(shop, out int availTotal, out int availCards, out int availEquips, out int soldOutCount);
        if (availTotal <= 0)
            return GameLocale.Msg("shop_none_avail");

        string soldOutPart = soldOutCount > 0
            ? GameLocale.FmtMsg("shop_sold_out_part_fmt", new { sold = soldOutCount })
            : string.Empty;
        return GameLocale.FmtMsg("shop_avail_detail_fmt", new
        {
            avail = availTotal,
            cards = availCards,
            equips = availEquips,
            soldOutPart
        });
    }

    public string BuildActiveShopSummary()
    {
        if (!IsInsideAreaShopActive(out var shop) || shop == null)
            return string.Empty;

        int gold = GetShopPlayerGold(shop);
        string goldStr = RichTextCleaner.Clean(shop.currentGoldText?.text);
        if (string.IsNullOrWhiteSpace(goldStr))
            goldStr = gold.ToString();

        string goldPart = GameLocale.FmtMsg("shop_gold_fmt", new { gold = goldStr });
        string availPart = BuildShopAvailabilityClause(shop);
        string selectedPart = shop.currentItem != null
            ? GameLocale.FmtMsg("shop_summary_selected_fmt", new
            {
                item = FocusNavigator.DescribeShopItem(shop.currentItem, shop, includeSelectionMarker: false, playerGold: gold)
            })
            : GameLocale.Msg("shop_summary_none_selected");

        return GameLocale.FmtMsg("shop_summary_fmt", new
        {
            gold = goldPart,
            avail = availPart,
            selectedPart
        });
    }

    public void OnShopInitialized(InsideAreaShopController shop)
    {
        if (shop == null) return;
        _closingShopInstanceId = 0;
        _lastShopClickFrame = -1;
        _lastShopClickItemId = 0;
        _shopZoneMode = ShopZoneMode.All;
        try
        {
            string gold = RichTextCleaner.Clean(shop.currentGoldText?.text);
            if (string.IsNullOrWhiteSpace(gold))
                gold = GetShopPlayerGold(shop).ToString();

            string goldPart = string.IsNullOrWhiteSpace(gold)
                ? string.Empty
                : GameLocale.FmtMsg("shop_gold_fmt", new { gold });
            string availPart = BuildShopAvailabilityClause(shop);

            _host.Speak(
                GameLocale.FmtMsg("shop_enter_detail_fmt", new { gold = goldPart, avail = availPart }),
                interrupt: true,
                channel: "popup");
            _navigator.ScheduleRescan(80, FocusKind.ShopItem);
            _navigator.ScheduleRescan(450, FocusKind.ShopItem);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnShopInitialized error: {ex.Message}");
        }
    }

    public void OnShopItemSelected(InsideAreaShopItemObject? item, InsideAreaShopController? ctrl = null)
    {
        if (item == null) return;
        int frame = Time.frameCount;
        int itemId = item.GetInstanceID();
        if (frame == _lastShopClickFrame && itemId == _lastShopClickItemId)
            return;
        _lastShopClickFrame = frame;
        _lastShopClickItemId = itemId;

        var shop = ctrl ?? item.insideAreaShopController ?? FindActiveShopController();
        _navigator.SuppressNextActionEchoIfActivating();
        try
        {
            string desc = FocusNavigator.DescribeShopItem(item, shop, includeSelectionMarker: false);
            if (item.is_purchased)
            {
                _host.Speak(GameLocale.FmtMsg("shop_selected_sold_out_fmt", new { item = desc }), interrupt: true, channel: "action");
            }
            else
            {
                int cost = GetShopItemCost(item);
                int gold = GetShopPlayerGold(shop);
                string msg = (cost > 0 && gold < cost)
                    ? GameLocale.FmtMsg("shop_selected_unaffordable_fmt", new { item = desc, cost, gold })
                    : GameLocale.FmtMsg("shop_selected_fmt", new { item = desc });
                _host.Speak(msg, interrupt: true, channel: "action");
            }
        }
        catch { }
        _navigator.ScheduleRescan(120);
    }

    public void OnShopBeforeBuy(InsideAreaShopController? shop, out ShopPurchaseSnapshot snapshot)
    {
        if (shop == null)
        {
            snapshot = default;
            return;
        }
        var cur = shop.currentItem;
        snapshot = new ShopPurchaseSnapshot(
            hadSelection: cur != null,
            wasSoldOut: cur != null && cur.is_purchased,
            itemId: cur != null ? cur.GetInstanceID() : 0,
            itemSummary: GetShopItemShortName(cur),
            itemCost: GetShopItemCost(cur),
            goldBefore: GetShopPlayerGold(shop),
            purchasedCountBefore: shop.purchasedItemList?.Count ?? 0);
    }

    public void OnShopAfterBuy(InsideAreaShopController? shop, ShopPurchaseSnapshot snapshot)
    {
        if (shop == null) return;
        _navigator.SuppressNextActionEchoIfActivating();
        try
        {
            int goldAfter = GetShopPlayerGold(shop);
            int boughtCountAfter = shop.purchasedItemList?.Count ?? 0;
            bool boughtNewItem = boughtCountAfter > snapshot.PurchasedCountBefore || goldAfter < snapshot.GoldBefore;
            if (!boughtNewItem && snapshot.HadSelection && !snapshot.WasSoldOut)
            {
                foreach (var it in CollectShopItemsOrdered(shop))
                {
                    if (it != null && it.GetInstanceID() == snapshot.ItemId && it.is_purchased)
                    {
                        boughtNewItem = true;
                        break;
                    }
                }
            }

            if (boughtNewItem)
            {
                ComputeShopCounts(shop, out int remainAvail, out _, out _, out _);
                string remainPart = remainAvail > 0
                    ? GameLocale.FmtMsg("shop_remain_avail_fmt", new { count = remainAvail })
                    : GameLocale.Msg("shop_remain_none");
                int spent = snapshot.GoldBefore > goldAfter ? snapshot.GoldBefore - goldAfter : snapshot.ItemCost;
                _host.Speak(
                    GameLocale.FmtMsg("shop_purchased_detail_fmt", new
                    {
                        item = snapshot.ItemSummary,
                        cost = spent,
                        gold = goldAfter,
                        remainPart
                    }),
                    interrupt: true,
                    channel: "action");
                _navigator.ScheduleRescan(120, FocusKind.ShopItem);
                return;
            }

            string failMsg;
            if (!snapshot.HadSelection)
                failMsg = GameLocale.Msg("shop_buy_disabled_no_selection");
            else if (snapshot.WasSoldOut)
                failMsg = GameLocale.Msg("shop_sold_out");
            else if (snapshot.ItemCost > snapshot.GoldBefore)
                failMsg = GameLocale.FmtMsg("shop_buy_disabled_no_gold_fmt", new { cost = snapshot.ItemCost, gold = snapshot.GoldBefore });
            else
                failMsg = GameLocale.Msg("shop_buy_failed_fallback");

            _host.Speak(failMsg, interrupt: true, channel: "action");
            _navigator.ScheduleRescan(120);
        }
        catch { }
    }

    public void OnShopExit(InsideAreaShopController? shop)
    {
        if (shop == null) return;
        _closingShopInstanceId = shop.GetInstanceID();
        _shopZoneMode = ShopZoneMode.All;
        _navigator.SuppressNextActionEchoIfActivating();
        try
        {
            int boughtCount = shop.purchasedItemList?.Count ?? 0;
            string msg = boughtCount > 0
                ? GameLocale.FmtMsg("shop_exit_count_fmt", new { count = boughtCount })
                : GameLocale.Msg("shop_exit_none");
            _host.Speak(msg, interrupt: true, channel: "action");
        }
        catch { }
        _navigator.ScheduleRescan(360);
    }

    public void OnDeleteCardPopupInitialized(InsideAreaDeleteCardPopup popup)
    {
        _deleteZoneMode = DeleteCardZoneMode.All;
        try
        {
            string title = GameLocale.LiveOrMsg(popup.cardTitleText?.text, "delete_card_title_default");
            string desc = RichTextCleaner.Clean(popup.deleteCardText?.text);
            int need = popup.deleteCount;
            string msg = GameLocale.FmtMsg("delete_card_prompt_fmt", new { title, desc, count = need });
            _host.Speak(msg, interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(260, FocusKind.DeleteCard);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnDeleteCardPopupInitialized error: {ex.Message}");
        }
    }

    public void OnAchieveCardLayerStarted(AchieveCardLayerController? layer)
    {
        if (layer == null) return;
        try
        {
            string tip = RichTextCleaner.Clean(layer.tipText?.text);
            int min = layer.minSelectCardCount;
            int max = layer.maxSelectCardCount;
            int cur = layer.selectedCards != null ? layer.selectedCards.Count : 0;
            _host.Speak(GameLocale.FmtMsg("achieve_card_open_fmt", new { tip, min, max, cur }), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(260, FocusKind.DeleteCard);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnAchieveCardLayerStarted error: {ex.Message}");
        }
    }

    public void OnBunkerKeypadStarted(InteratableSelection_100001_BunkerPanel? panel)
    {
        if (panel == null) return;
        try
        {
            string code = FormatBunkerCode(panel);
            _host.Speak(GameLocale.FmtMsg("bunker_keypad_open_fmt", new { code }), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(240);
        }
        catch { }
    }

    public static bool IsBunkerKeypadActive()
    {
        var panel = UnityEngine.Object.FindObjectOfType<InteratableSelection_100001_BunkerPanel>();
        return panel != null && panel.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(panel.transform);
    }

    public bool TryHandleBunkerKeypadKey()
    {
        var panel = UnityEngine.Object.FindObjectOfType<InteratableSelection_100001_BunkerPanel>();
        if (panel == null || !panel.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(panel.transform))
            return false;

        if (Input.GetKeyDown(KeyCode.Backspace) || Input.GetKeyDown(KeyCode.Delete))
        {
            try
            {
                panel.DeleteNumber();
                _host.Speak(GameLocale.FmtMsg("bunker_keypad_del_fmt", new { code = FormatBunkerCode(panel) }), interrupt: true, channel: "action");
            }
            catch { }
            return true;
        }

        for (int d = 0; d <= 9; d++)
        {
            if (Input.GetKeyDown(KeyCode.Alpha0 + d) || Input.GetKeyDown(KeyCode.Keypad0 + d))
            {
                try
                {
                    panel.InputNumber(d);
                    _host.Speak(GameLocale.FmtMsg("bunker_keypad_input_fmt", new { digit = d, code = FormatBunkerCode(panel) }), interrupt: true, channel: "action");
                }
                catch { }
                return true;
            }
        }

        return false;
    }

    private static string FormatBunkerCode(InteratableSelection_100001_BunkerPanel panel)
    {
        try
        {
            var arr = panel.inputNumber;
            if (arr == null || arr.Length == 0)
                return GameLocale.Msg("bunker_keypad_empty");
            var digits = new List<string>();
            for (int i = 0; i < arr.Length; i++)
            {
                if (Il2CppNullableHelper.TryGetInt(arr[i], out int digit))
                    digits.Add(digit.ToString());
            }
            return digits.Count > 0 ? string.Join(" ", digits) : GameLocale.Msg("bunker_keypad_empty");
        }
        catch
        {
            return GameLocale.Msg("bunker_keypad_empty");
        }
    }

    public bool CollectExplorationControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        _exploreDeckCardIds.Clear();
        string scene = FocusNavigator.GetActiveSceneName();
        bool anyScene = string.IsNullOrEmpty(scene);
        bool isInside = anyScene || string.Equals(scene, "InsideArea", StringComparison.Ordinal);
        bool isPrep = anyScene || string.Equals(scene, "Generation", StringComparison.Ordinal) || string.Equals(scene, "Maintenance", StringComparison.Ordinal);
        bool isBattleOrLoading = !anyScene && (string.Equals(scene, "Battle", StringComparison.Ordinal) || string.Equals(scene, "LoadingScene", StringComparison.Ordinal));

        // 1. AchieveCardLayerController (card reward / selection layer)
        var achieveLayer = isInside ? UnityEngine.Object.FindObjectOfType<AchieveCardLayerController>() : null;
        if (achieveLayer != null && achieveLayer.gameObject.activeInHierarchy &&
            FocusNavigator.IsStrictlyVisible(achieveLayer.transform) &&
            achieveLayer.achieveCardObjects != null)
        {
            for (int i = 0; i < achieveLayer.achieveCardObjects.Count; i++)
            {
                var co = achieveLayer.achieveCardObjects[i];
                if (co == null) continue;
                coveredGoIds.Add(co.gameObject.GetInstanceID());
                if (!co.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(co.transform))
                    continue;

                bool isSelected = achieveLayer.selectedCards != null && achieveLayer.selectedCards.Contains(co);
                string state = GameLocale.Msg(isSelected ? "delete_card_selected" : "delete_card_unselected");
                string cardDesc = FocusNavigator.DescribeCardData(co.cardData);
                string label = GameLocale.FmtMsg("achieve_card_item_fmt", new { state, card = cardDesc });

                var capturedCo = co;
                candidates.Add(FocusNavigator.BuildEntry(
                    co.gameObject,
                    null,
                    FocusKind.DeleteCard,
                    true,
                    label,
                    customActivator: e =>
                    {
                        FocusNavigator.SendPointerClick(e.GameObject);
                        bool nowSel = achieveLayer.selectedCards != null && achieveLayer.selectedCards.Contains(capturedCo);
                        string s = GameLocale.Msg(nowSel ? "delete_card_selected" : "delete_card_canceled");
                        return GameLocale.FmtMsg("delete_card_toggle_fmt", new
                        {
                            state = s,
                            name = RichTextCleaner.StripAllTags(capturedCo.cardData?.Name)
                        });
                    },
                    modalBoostOverride: 2));
            }
        }

        // 2. CurrentDeckPopupController, CurrentDeckLoader & SelectedStarterPackLoader inspectable cards
        if (!isBattleOrLoading)
        {
            var deckPopup = UnityEngine.Object.FindObjectOfType<CurrentDeckPopupController>();
            if (deckPopup != null && deckPopup.gameObject.activeInHierarchy &&
                FocusNavigator.IsStrictlyVisible(deckPopup.transform) && deckPopup.cardObjects != null)
            {
                CollectCardGameObjectList(deckPopup.cardObjects, candidates, coveredGoIds, modalBoostOverride: 3);
            }

            var starterLoaders = UnityEngine.Object.FindObjectsOfType<SelectedStarterPackLoader>();
            if (starterLoaders != null)
            {
                foreach (var sl in starterLoaders)
                {
                    if (sl == null || !sl.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(sl.transform))
                        continue;
                    if (sl.cardObjects != null)
                        CollectCardGameObjectList(sl.cardObjects, candidates, coveredGoIds, modalBoostOverride: 3);
                }
            }
        }

        if (isInside || isPrep)
        {
            var deckLoaders = UnityEngine.Object.FindObjectsOfType<CurrentDeckLoader>();
            if (deckLoaders != null)
            {
                foreach (var dl in deckLoaders)
                {
                    if (dl == null || !dl.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(dl.transform))
                        continue;
                    if (dl.cardObjects != null)
                        CollectCardGameObjectList(dl.cardObjects, candidates, coveredGoIds, sortGroup: 4, recordIds: _exploreDeckCardIds);
                }
            }
        }

        return false;
    }

    private static void CollectCardGameObjectList(
        Il2CppSystem.Collections.Generic.List<GameObject> cardObjects,
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        int sortGroup = 1,
        int? modalBoostOverride = null,
        HashSet<int>? recordIds = null)
    {
        for (int i = 0; i < cardObjects.Count; i++)
        {
            var go = cardObjects[i];
            if (go == null) continue;
            if (! coveredGoIds.Add(go.GetInstanceID()))
                continue;
            if (!go.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(go.transform))
                continue;

            var co = go.GetComponent<CardObject>() ?? go.GetComponentInChildren<CardObject>(true);
            if (co?.cardData == null) continue;
            string desc = FocusNavigator.DescribeCardData(co.cardData);
            if (string.IsNullOrWhiteSpace(desc)) continue;

            recordIds?.Add(go.GetInstanceID());
            candidates.Add(FocusNavigator.BuildEntry(
                go,
                null,
                FocusKind.InfoCard,
                true,
                desc,
                customActivator: e =>
                {
                    FocusNavigator.SendPointerClick(e.GameObject);
                    return e.Label;
                },
                sortGroup: sortGroup,
                modalBoostOverride: modalBoostOverride));
        }
    }

    public string BuildPlayerStatusSummary()
    {
        try
        {
            var sb = new StringBuilder();
            var p = PlayerInfoDao.GetPlayerInfo();
            if (p != null)
            {
                string name = string.IsNullOrWhiteSpace(p.name) ? GameLocale.Meta("unnamed_explorer") : p.name;
                sb.Append(GameLocale.FmtMsg("player_status_fmt", new
                {
                    name,
                    lvLabel = GameLocale.CleanStatLabel(c => c.LevelString, "lv_label"),
                    level = p.level,
                    expLabel = GameLocale.CleanStatLabel(c => c.ExpString, "exp_label"),
                    exp = p.exp,
                    hpLabel = GameLocale.CleanStatLabel(c => c.HpString, "hp_label"),
                    hp = p.currentHp,
                    maxHp = p.maxHp,
                    apLabel = GameLocale.CleanStatLabel(c => c.ApString, "ap_label"),
                    ap = p.currentMp,
                    maxAp = p.maxMp,
                    goldLabel = GameLocale.CleanStatLabel(c => c.GoldString, "gold_label"),
                    gold = p.gold,
                    hpStat = GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp"),
                    statHp = p.statHp,
                    strStat = GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str"),
                    statStr = p.statStr,
                    dexStat = GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex"),
                    statDex = p.statDex,
                    intStat = GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int"),
                    statInt = p.statInt
                }));
                if (p.cardDeckList != null)
                    sb.Append(GameLocale.FmtMsg("player_deck_fmt", new { deckLabel = GameLocale.CleanStatLabel(c => c.DeckString, "deck_label"), count = p.cardDeckList.Count }));
                if (p.cardBagList != null)
                    sb.Append(GameLocale.FmtMsg("player_bag_fmt", new { count = p.cardBagList.Count }));
            }

            var storyMgr = UnityEngine.Object.FindObjectOfType<InsideAreaStoryEventManager>();
            if (storyMgr != null && storyMgr.gameObject.activeInHierarchy)
            {
                sb.Append(GameLocale.FmtMsg("player_event_prog_fmt", new { cur = storyMgr.eventCount, max = storyMgr.maxEventCount }));
            }

            var u = UserInfoDao.GetUserInfo();
            sb.Append(GameLocale.FmtMsg("player_user_pts_fmt", new
            {
                achPtLabel = GameLocale.CleanStatLabel(c => c.AchievementPointString, "ach_pt_label"),
                achPt = u.achievementPoint,
                spLabel = GameLocale.CleanStatLabel(c => c.AvailableSkillPointString, "sp_label"),
                sp = u.skillPoint
            }));
            return sb.ToString();
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }

    public string BuildVitalsMetric()
    {
        try
        {
            var p = PlayerInfoDao.GetPlayerInfo();
            if (p == null) return GameLocale.Msg("player_no_save");

            string name = string.IsNullOrWhiteSpace(p.name) ? GameLocale.Meta("unnamed_explorer") : p.name;
            string title = p.portrait != null && !string.IsNullOrWhiteSpace(p.portrait.title)
                ? $"（{RichTextCleaner.StripAllTags(p.portrait.title)}）"
                : string.Empty;

            string areaPart = string.Empty;
            int areaIdxVal = 0;
            bool hasAreaIdx = Il2CppNullableHelper.TryGetInt(p.currentAreaIndex, out areaIdxVal);
            try
            {
                if (hasAreaIdx)
                {
                    var area = AreaDao.GetArea(new Il2CppSystem.Nullable<int>(areaIdxVal));
                    string aName = RichTextCleaner.StripAllTags(area?.name);
                    if (!string.IsNullOrWhiteSpace(aName))
                        areaPart = GameLocale.FmtMsg("metric_area_fmt", new { area = aName });
                }
            }
            catch { }

            string progPart = string.Empty;
            var storyMgr = UnityEngine.Object.FindObjectOfType<InsideAreaStoryEventManager>();
            if (storyMgr != null && storyMgr.gameObject.activeInHierarchy)
            {
                progPart = GameLocale.FmtMsg("player_event_prog_fmt", new { cur = storyMgr.eventCount, max = storyMgr.maxEventCount });
            }
            else if (Il2CppNullableHelper.TryGetInt(p.currentEventCount, out int curEventCount))
            {
                int maxEv = 0;
                try
                {
                    if (hasAreaIdx)
                        maxEv = AreaDao.GetArea(new Il2CppSystem.Nullable<int>(areaIdxVal))?.eventCount ?? 0;
                }
                catch { }
                progPart = maxEv > 0
                    ? GameLocale.FmtMsg("player_event_prog_fmt", new { cur = curEventCount, max = maxEv })
                    : GameLocale.FmtMsg("player_event_count_fmt", new { count = curEventCount });
            }

            return GameLocale.FmtMsg("metric_vitals_explore_fmt", new
            {
                name,
                title,
                hpLabel = GameLocale.CleanStatLabel(c => c.HpString, "hp_label"),
                hp = p.currentHp,
                maxHp = p.maxHp,
                apLabel = GameLocale.CleanStatLabel(c => c.ApString, "ap_label"),
                ap = p.maxMp > 0 ? p.maxMp : p.statAp,
                area = areaPart,
                prog = progPart
            });
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }

    public string BuildResourcesMetric()
    {
        try
        {
            var p = PlayerInfoDao.GetPlayerInfo();
            var u = UserInfoDao.GetUserInfo();
            int level = p?.level ?? 1;
            int exp = p?.exp ?? 0;
            int gold = p?.gold ?? 0;
            int sp = p != null && p.skillPoint > 0 ? p.skillPoint : u.skillPoint;
            int achPt = u.achievementPoint;
            int reroll = p != null && Il2CppNullableHelper.TryGetInt(p.currentEncounterRerollCount, out int curReroll)
                ? curReroll
                : u.encounterRerollTicket;

            string battleGold = string.Empty;
            var bm = BattleManager.Instance;
            if (bm?.battleArchive != null && bm.battleArchive.totalGold > 0)
                battleGold = GameLocale.FmtMsg("metric_battle_gold_fmt", new { gold = bm.battleArchive.totalGold });

            string diff = string.Empty;
            try { diff = GameLocale.DifficultyName(SettingManager.CurrentDifficulty); } catch { }

            return GameLocale.FmtMsg("metric_resources_fmt", new
            {
                lvLabel = GameLocale.CleanStatLabel(c => c.LevelString, "lv_label"),
                level,
                expLabel = GameLocale.CleanStatLabel(c => c.ExpString, "exp_label"),
                exp,
                goldLabel = GameLocale.CleanStatLabel(c => c.GoldString, "gold_label"),
                gold,
                battleGold,
                spLabel = GameLocale.CleanStatLabel(c => c.AvailableSkillPointString, "sp_label"),
                sp,
                achPtLabel = GameLocale.CleanStatLabel(c => c.AchievementPointString, "ach_pt_label"),
                achPt,
                reroll,
                diff
            });
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }

    public string BuildAttributesMetric()
    {
        try
        {
            var p = PlayerInfoDao.GetPlayerInfo();
            var bm = BattleManager.Instance;
            var bps = bm?.battlePlayerObject?.battlePlayerStatus;

            int hp = p?.statHp ?? 0;
            int str = p?.statStr ?? 0;
            int dex = p?.statDex ?? 0;
            int intel = p?.statInt ?? 0;
            int ap = bps != null ? bps.MaxAp : (p != null && p.maxMp > 0 ? p.maxMp : (p?.statAp ?? 0));
            int extraDraw = bps != null ? bps.ExtraDraw : (p?.statExtraDraw ?? 0);

            if (bps?.Status != null && bps.Status.Length >= 4)
            {
                hp = bps.Status[0];
                str = bps.Status[1];
                dex = bps.Status[2];
                intel = bps.Status[3];
            }

            string passives = string.Empty;
            try
            {
                var u = UserInfoDao.GetUserInfo();
                int pCount = u.latestPassiveSkillList != null ? u.latestPassiveSkillList.Count : 0;
                if (pCount > 0)
                    passives = GameLocale.FmtMsg("metric_passive_count_fmt", new { count = pCount });
            }
            catch { }

            string assist = string.Empty;
            try
            {
                var u = UserInfoDao.GetUserInfo();
                var aParts = new List<string>();
                if (u.goldBoost > 0f) aParts.Add(GameLocale.FmtMsg("metric_assist_gold_fmt", new { pct = Mathf.RoundToInt(u.goldBoost * 100f) }));
                if (u.expBoost > 0f) aParts.Add(GameLocale.FmtMsg("metric_assist_exp_fmt", new { pct = Mathf.RoundToInt(u.expBoost * 100f) }));
                if (u.encounterRerollTicket > 0) aParts.Add(GameLocale.FmtMsg("metric_assist_reroll_fmt", new { count = u.encounterRerollTicket }));
                if (aParts.Count > 0)
                    assist = GameLocale.FmtMsg("metric_assist_fmt", new { items = string.Join(GameLocale.ListSeparator, aParts) });
            }
            catch { }

            return GameLocale.FmtMsg("metric_attrs_fmt", new
            {
                hpStat = GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp"),
                hp,
                strStat = GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str"),
                str,
                dexStat = GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex"),
                dex,
                intStat = GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int"),
                intel,
                apLabel = GameLocale.CleanStatLabel(c => c.ApString, "ap_label"),
                ap,
                extraDraw,
                passives,
                assist
            });
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }

    public string BuildSkillsMetric()
    {
        try
        {
            var bm = BattleManager.Instance;
            var bps = bm?.battlePlayerObject?.battlePlayerStatus;
            var p = PlayerInfoDao.GetPlayerInfo();

            Skill? activeSkill = BattleHandler.IsValidActiveSkill(bps?.PlayerSkill)
                ? bps!.PlayerSkill
                : (BattleHandler.IsValidActiveSkill(p?.playerSkill) ? p!.playerSkill : null);
            if (activeSkill == null)
            {
                try
                {
                    var u = UserInfoDao.GetUserInfo();
                    if (Il2CppNullableHelper.TryGetInt(u.latestEquipedActiveSkill, out int eqSkillIdx) && eqSkillIdx > 0)
                    {
                        var candidate = SkillDao.GetActiveSkillInfo(new Il2CppSystem.Nullable<int>(eqSkillIdx));
                        if (BattleHandler.IsValidActiveSkill(candidate))
                            activeSkill = candidate;
                    }
                }
                catch { }
            }

            var parts = new List<string>();
            if (activeSkill != null)
            {
                string sName = RichTextCleaner.StripAllTags(activeSkill.Name);
                string sDesc = FocusNavigator.FormatSkillDescription(activeSkill);
                string cdPart;
                if (bps != null)
                {
                    cdPart = bps.SkillCoolDown > 0
                        ? $"（{GameLocale.FmtMsg("battle_skill_cd_fmt", new { cd = bps.SkillCoolDown })}）"
                        : $"（{GameLocale.Msg("battle_skill_ready_short")}）";
                }
                else
                {
                    cdPart = activeSkill.cooldown > 0
                        ? GameLocale.FmtMsg("skill_cd_fmt", new { cdLabel = GameLocale.CleanStatLabel(c => c.SkillCooldownString, "cooldown_label"), cd = activeSkill.cooldown })
                        : string.Empty;
                }
                parts.Add(GameLocale.FmtMsg("active_skill_fmt", new { name = sName, cd = cdPart, desc = sDesc }));
            }
            else
            {
                parts.Add(GameLocale.Msg("metric_skills_none"));
            }

            try
            {
                var u = UserInfoDao.GetUserInfo();
                if (GenerationAndMaintenanceHandler.TryAggregateUserPassiveSkills(u, out int passiveCount, out string passiveStats))
                {
                    parts.Add(GameLocale.FmtMsg("metric_passive_list_fmt", new
                    {
                        count = passiveCount,
                        list = passiveStats
                    }));
                }
            }
            catch { }

            return string.Join("；", parts);
        }
        catch
        {
            return GameLocale.Msg("metric_skills_none");
        }
    }

    public string BuildEquipmentMetric()
    {
        try
        {
            var bm = BattleManager.Instance;
            var bps = bm?.battlePlayerObject?.battlePlayerStatus;
            var p = PlayerInfoDao.GetPlayerInfo();
            var eqDict = bps?.PlayerEquipments ?? p?.equipmentStatusDict;

            var slotParts = new List<string>();
            foreach (ENUM_EQUIPMENT_PART part in Enum.GetValues(typeof(ENUM_EQUIPMENT_PART)))
            {
                string partName = GameLocale.EquipmentPartName(part);
                Equipment? eq = null;
                if (eqDict != null && eqDict.ContainsKey(part))
                    eq = eqDict[part];

                if (eq != null && !string.IsNullOrWhiteSpace(eq.Name))
                {
                    slotParts.Add(GameLocale.FmtMsg("equip_slot_fmt", new
                    {
                        part = partName,
                        detail = FocusNavigator.FormatEquipmentSlotDetail(eq)
                    }));
                }
                else
                {
                    slotParts.Add(GameLocale.FmtMsg("equip_slot_fmt", new { part = partName, detail = GameLocale.Msg("metric_equip_empty") }));
                }
            }

            return GameLocale.FmtMsg("metric_equip_all_fmt", new { slots = string.Join("；", slotParts) });
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }

    public string BuildPilesMetric()
    {
        try
        {
            var p = PlayerInfoDao.GetPlayerInfo();
            if (p == null) return GameLocale.Msg("player_no_save");

            int deckCount = p.cardDeckList != null ? p.cardDeckList.Count : 0;
            int bagCount = p.cardBagList != null ? p.cardBagList.Count : 0;
            string deckLabel = GameLocale.CleanStatLabel(c => c.DeckString, "deck_label");
            string deckSummary = BattleHandler.SummarizeCardListCounts(p.cardDeckList);
            string bagSummary = BattleHandler.SummarizeCardListCounts(p.cardBagList);

            string deckDetail = !string.IsNullOrWhiteSpace(deckSummary)
                ? GameLocale.FmtMsg("metric_piles_deck_detail_fmt", new { deckLabel, cards = deckSummary })
                : string.Empty;
            string bagDetail = !string.IsNullOrWhiteSpace(bagSummary)
                ? GameLocale.FmtMsg("metric_piles_bag_detail_fmt", new { cards = bagSummary })
                : string.Empty;

            return GameLocale.FmtMsg("metric_piles_explore_fmt", new
            {
                deckLabel,
                deck = deckCount,
                bag = bagCount,
                deckDetail,
                bagDetail
            });
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }

    public string BuildReputationMetric()
    {
        try
        {
            var items = new List<string>();
            for (int i = 1; i <= 12; i++)
            {
                Reputation? rep = null;
                try
                {
                    rep = ReputationDao.GetReputation(new Il2CppSystem.Nullable<int>(i));
                }
                catch { }

                if (rep == null || string.IsNullOrWhiteSpace(rep.factionName))
                    continue;
                if (!rep.isDiaplay && rep.value == 0)
                    continue;

                string fName = RichTextCleaner.StripAllTags(rep.factionName);
                if (!string.IsNullOrWhiteSpace(fName))
                    items.Add($"{fName} {rep.value}");
            }

            return items.Count > 0
                ? GameLocale.FmtMsg("metric_reputation_fmt", new { items = string.Join("，", items) })
                : GameLocale.Msg("metric_reputation_empty");
        }
        catch
        {
            return GameLocale.Msg("metric_reputation_empty");
        }
    }

    public string BuildStatisticsAndCollectionMetric()
    {
        try
        {
            string statsPart = string.Empty;
            try
            {
                var dict = PlayerStatisticsDao.GetStatistics();
                string GetStat(ENUM_PLAYER_STATISTICS_TYPE t, string def = "0")
                {
                    if (dict != null && dict.ContainsKey(t) && !string.IsNullOrWhiteSpace(dict[t]))
                        return RichTextCleaner.Clean(dict[t]);
                    try { return PlayerStatisticsDao.GetValue(t).ToString(); }
                    catch { return def; }
                }

                statsPart = GameLocale.FmtMsg("metric_run_stats_fmt", new
                {
                    time = GetStat(ENUM_PLAYER_STATISTICS_TYPE.EXPLORATION_TIME, "00:00"),
                    areas = GetStat(ENUM_PLAYER_STATISTICS_TYPE.PLAYED_AREAS),
                    events = GetStat(ENUM_PLAYER_STATISTICS_TYPE.PLAYED_EVENTS),
                    kills = GetStat(ENUM_PLAYER_STATISTICS_TYPE.KILLED_ENEMIES),
                    cards = GetStat(ENUM_PLAYER_STATISTICS_TYPE.PLAYED_CARDS),
                    dmg = GetStat(ENUM_PLAYER_STATISTICS_TYPE.DAMAGED),
                    maxDmg = GetStat(ENUM_PLAYER_STATISTICS_TYPE.MAX_DAMAGED_IN_A_TURN),
                    heal = GetStat(ENUM_PLAYER_STATISTICS_TYPE.RECOVERED_HP),
                    shield = GetStat(ENUM_PLAYER_STATISTICS_TYPE.GAINED_SHIELD),
                    goldGain = GetStat(ENUM_PLAYER_STATISTICS_TYPE.GAINED_GOLD),
                    goldUse = GetStat(ENUM_PLAYER_STATISTICS_TYPE.USED_GOLD)
                });
            }
            catch { }

            string colPart = string.Empty;
            try
            {
                string cProg = $"{CardDao.GetUnlockedCount()}/{CardDao.GetTotalCount()}";
                string chProg = $"{CharacterDao.GetUnlockedCount()}/{CharacterDao.GetTotalCount()}";
                string eqProg = $"{EquipmentDao.GetUnlockedCount()}/{EquipmentDao.GetTotalCount()}";
                string jProg = $"{JournalDao.GetUnlockedCount()}/{JournalDao.GetTotalCount()}";
                string endProg = $"{EndingDao.GetUnlockedCount()}/{EndingDao.GetTotalCount()}";
                string achProg = $"{AchievementDao.GetUnlockedCount()}/{AchievementDao.GetUserTotalCount()}";
                colPart = GameLocale.FmtMsg("metric_collection_prog_fmt", new
                {
                    card = cProg,
                    character = chProg,
                    equip = eqProg,
                    journal = jProg,
                    ending = endProg,
                    ach = achProg
                });
            }
            catch { }

            if (string.IsNullOrWhiteSpace(statsPart) && string.IsNullOrWhiteSpace(colPart))
                return GameLocale.Msg("player_no_save");

            return GameLocale.FmtMsg("metric_stats_collection_fmt", new { stats = statsPart, collection = colPart });
        }
        catch
        {
            return GameLocale.Msg("player_no_save");
        }
    }
}
