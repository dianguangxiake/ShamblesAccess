using System.Diagnostics;
using System.Text;
using ShamblesAccess.Contracts;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

internal sealed class GenerationAndMaintenanceHandler
{
    private enum PrepRole
    {
        None = 0,
        DeckBag,
        DeckFixed,
        DeckActive,
        DeckTool,
        TreeNode,
        TreeAction,
        TabNav,
        Chrome
    }

    private enum PrepDeckZoneMode
    {
        All = 0,
        BagOnly = 1,
        ActiveOnly = 2,
        ToolsOnly = 3
    }

    private enum PrepTreeZoneMode
    {
        All = 0,
        ActionableOnly = 1,
        OwnedOnly = 2,
        ToolsOnly = 3
    }

    private enum PrepGenZoneMode
    {
        Content = 0,
        AllWithChrome = 1,
        NavOnly = 2
    }

    private enum PrepSurface
    {
        None = 0,
        Generation,
        MaintOverviewTab,
        EquipOverviewTab,
        EquipmentTree,
        PassiveSkillTab,
        ActiveSkillTab,
        DeckTab
    }

    private readonly IModHost _host;
    private readonly FocusNavigator _navigator;
    private bool _suppressLayerSwitchSpeech;
    private bool _inGenerationPortraitPopupEnable;
    private bool _portraitPreviewSpokenInClick;
    private PrepDeckZoneMode _deckZoneMode = PrepDeckZoneMode.All;
    private PrepTreeZoneMode _treeZoneMode = PrepTreeZoneMode.All;
    private PrepGenZoneMode _genZoneMode = PrepGenZoneMode.Content;
    private DateTime _lastPassiveSummaryPressUtc = DateTime.MinValue;
    private DateTime _pendingAutoPassiveTabUntilUtc = DateTime.MinValue;
    private static int _genFadeRescanCount;

    private static readonly Dictionary<int, (PrepRole Role, bool IsActionable, bool IsOwnedOrEquipped)> _prepItemMeta = new();

    private static readonly Dictionary<ENUM_EQUIPMENT_PART, (string Detail, string LiveRawName, string LiveRawDesc)> _equipSlotCache = new();
    private static bool _equipSlotCacheValid;
    private static string _equipSlotCacheScene = string.Empty;

    private static readonly Dictionary<int, int?> _portraitDedicatedPartByIndexCache = new();
    private static readonly Dictionary<int, string> _portraitAbilityByIndexCache = new();
    private const double FastEquipCacheTtlMs = 6000.0;
    private static bool _fastEquipCacheValid;
    private static long _fastEquipCacheTs;
    private static string _fastEquipCacheScene = string.Empty;
    private static int _fastEquipGold;
    private static int? _fastEquipDedicatedPart;
    private static HashSet<int>? _fastEquipOwnedIds;

    private static bool _inPrepRefreshPass;
    private static LayerSwitcher? _cachedMaintLayerSwitcher;
    private static bool _cachedMaintLayerSwitcherReady;
    private static bool _cachedPrepContextActive;
    private static bool _cachedPrepContextActiveReady;
    private static PrepSurface _cachedPrepSurface;
    private static bool _cachedPrepSurfaceReady;
    private static int _cachedAvailSp = -1;
    private static bool _cachedAvailSpReady;
    private static bool _cachedBlockingPopup;
    private static bool _cachedBlockingPopupReady;
    private static readonly Dictionary<int, (int Hp, int Str, int Dex, int Int, int Ap, int ExtraDraw)> _passiveSkillStatsCache = new();
    private static readonly Dictionary<int, int[]> _passiveSkillAdjCache = new();
    private static readonly HashSet<int> _passiveSkillMissingIds = new();
    private static readonly Dictionary<int, string> _passiveSkillDescCache = new();
    private static HashSet<int>? _cachedUnlockedSkillIds;
    private static bool _cachedUnlockedSkillIdsReady;
    private static HashSet<int>? _cachedBaseOwnedEquipIds;
    private static bool _cachedBaseOwnedEquipIdsReady;
    private static PassiveSkillNodeObject[]? _cachedPassiveNodesInPass;
    private static bool _cachedPassiveNodesInPassReady;

    public static void BeginPrepRefreshPass()
    {
        _inPrepRefreshPass = true;
        _cachedMaintLayerSwitcher = null;
        _cachedMaintLayerSwitcherReady = false;
        _cachedPrepContextActiveReady = false;
        _cachedPrepSurfaceReady = false;
        _cachedAvailSpReady = false;
        _cachedBlockingPopupReady = false;
        _cachedUnlockedSkillIds = null;
        _cachedUnlockedSkillIdsReady = false;
        _cachedBaseOwnedEquipIds = null;
        _cachedBaseOwnedEquipIdsReady = false;
        _cachedPassiveNodesInPass = null;
        _cachedPassiveNodesInPassReady = false;
    }

    public static void EndPrepRefreshPass()
    {
        _inPrepRefreshPass = false;
        _cachedMaintLayerSwitcher = null;
        _cachedMaintLayerSwitcherReady = false;
        _cachedPrepContextActiveReady = false;
        _cachedPrepSurfaceReady = false;
        _cachedAvailSpReady = false;
        _cachedBlockingPopupReady = false;
        _cachedUnlockedSkillIds = null;
        _cachedUnlockedSkillIdsReady = false;
        _cachedBaseOwnedEquipIds = null;
        _cachedBaseOwnedEquipIdsReady = false;
        _cachedPassiveNodesInPass = null;
        _cachedPassiveNodesInPassReady = false;
    }

    public static void InvalidateStaticCaches()
    {
        _equipSlotCacheValid = false;
        _equipSlotCache.Clear();
        _passiveSkillStatsCache.Clear();
        _passiveSkillAdjCache.Clear();
        _passiveSkillMissingIds.Clear();
        _passiveSkillDescCache.Clear();
        _activeSkillNameCache.Clear();
        _equipmentNameCache.Clear();
        _portraitDedicatedPartByIndexCache.Clear();
        _portraitAbilityByIndexCache.Clear();
        _fastEquipCacheValid = false;
        _genFadeRescanCount = 0;
        _fastEquipOwnedIds = null;
    }

    public static void InvalidateEquipmentCache()
    {
        _equipSlotCacheValid = false;
        _fastEquipCacheValid = false;
        _fastEquipOwnedIds = null;
        _cachedMaintLayerSwitcherReady = false;
        _cachedPrepContextActiveReady = false;
        _cachedPrepSurfaceReady = false;
        _cachedAvailSpReady = false;
        FocusNavigator.InvalidateRuntimeDataCache();
    }

    private static bool IsPossiblePreparationScene()
    {
        string scene = FocusNavigator.GetActiveSceneName();
        return string.IsNullOrEmpty(scene) ||
               string.Equals(scene, "Maintenance", StringComparison.Ordinal) ||
               string.Equals(scene, "Generation", StringComparison.Ordinal) ||
               string.Equals(scene, "InsideArea", StringComparison.Ordinal);
    }

    public void OnFrameTick()
    {
        if (_pendingAutoPassiveTabUntilUtc == DateTime.MinValue)
            return;
        if (DateTime.UtcNow > _pendingAutoPassiveTabUntilUtc)
        {
            _pendingAutoPassiveTabUntilUtc = DateTime.MinValue;
            return;
        }

        PrepSurface surface = DetectPrepSurfaceUncached();
        if (surface == PrepSurface.PassiveSkillTab)
        {
            _pendingAutoPassiveTabUntilUtc = DateTime.MinValue;
            return;
        }

        if (surface == PrepSurface.ActiveSkillTab && !HasOpenBlockingPrepPopup())
        {
            _pendingAutoPassiveTabUntilUtc = DateTime.MinValue;
            var swBtn = FindVisibleSwitchLayerButton();
            if (swBtn != null)
            {
                _treeZoneMode = PrepTreeZoneMode.All;
                swBtn.onClick?.Invoke();
                _navigator.ScheduleRescan(160, FocusKind.PassiveSkill);
            }
        }
    }

    public GenerationAndMaintenanceHandler(IModHost host, FocusNavigator navigator)
    {
        _host = host;
        _navigator = navigator;
    }

    public void BeginLayerSwitcherStart() => _suppressLayerSwitchSpeech = true;
    public void EndLayerSwitcherStart() => _suppressLayerSwitchSpeech = false;

    public void OnLayerSwitcherChanged(LayerSwitcher? switcher, int index)
    {
        if (switcher == null) return;
        try
        {
            InvalidateEquipmentCache();
            _treeZoneMode = PrepTreeZoneMode.All;
            if (!_suppressLayerSwitchSpeech)
            {
                string label = string.Empty;
                if (switcher.buttons != null && index >= 0 && index < switcher.buttons.Length && switcher.buttons[index] != null)
                {
                    label = FocusNavigator.ExtractDirectChildrenText(switcher.buttons[index].gameObject);
                    if (string.IsNullOrWhiteSpace(label))
                        label = FocusNavigator.ExtractGameObjectLabel(switcher.buttons[index].gameObject);
                }
                if (string.IsNullOrWhiteSpace(label) && switcher.currentLayerNamePlateText != null &&
                    switcher.currentLayerNamePlateText.gameObject.activeInHierarchy)
                    label = RichTextCleaner.Clean(switcher.currentLayerNamePlateText.text);
                if (!string.IsNullOrWhiteSpace(label))
                    _host.Speak(GameLocale.FmtMsg("maint_tab_switched_fmt", new { label }), interrupt: true, channel: "scene");
            }
            _navigator.ScheduleRescan(160);
        }
        catch { }
    }

    public void OnEquipmentTreeOpened(EquipmentTreeLayer? treeLayer)
    {
        if (treeLayer == null) return;
        try
        {
            InvalidateEquipmentCache();
            _treeZoneMode = PrepTreeZoneMode.All;
            string title = RichTextCleaner.Clean(treeLayer.layerName?.text);
            if (string.IsNullOrWhiteSpace(title))
                title = $"{GameLocale.PopupName("EquipmentTreeLayer")}，{GameLocale.EquipmentPartName(treeLayer.equipmentPart)}";
            _host.Speak(title, interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(180);
        }
        catch { }
    }

    public void OnGenerationLayerChanged(GenerationLayerSwitcher switcher)
    {
        try
        {
            _genFadeRescanCount = 0;
            _genZoneMode = PrepGenZoneMode.Content;
            string title = RichTextCleaner.Clean(switcher.currentLayerNamePlateText?.text);
            string msg = string.IsNullOrWhiteSpace(title)
                ? GameLocale.Msg("gen_step_changed")
                : GameLocale.FmtMsg("gen_step_fmt", new { title });
            _host.Speak(msg, interrupt: true, channel: "scene");
            _navigator.ScheduleRescan(240);
        }
        catch { }
    }

    private static bool IsPortraitUnlocked(Portrait? data)
    {
        if (data == null) return true;
        if (data.isUnlocked) return true;
        try { return PortraitDao.GetUnlockedPortrait(data.Index); }
        catch { return false; }
    }

    private static void AppendPortraitDetailParts(
        List<string> parts,
        Portrait portrait,
        bool unlocked,
        string? unlockReqOverride,
        bool includeDescription)
    {
        if (!unlocked)
        {
            string req = !string.IsNullOrWhiteSpace(unlockReqOverride)
                ? unlockReqOverride
                : RichTextCleaner.StripAllTags(portrait.unlockRequirementText);
            parts.Add(!string.IsNullOrWhiteSpace(req)
                ? GameLocale.FmtMsg("meta_shop_status_locked_req_fmt", new { req })
                : GameLocale.Msg("meta_shop_status_locked"));
        }

        string title = RichTextCleaner.StripAllTags(portrait.title);
        string stats = FormatStatusArray(portrait.status);
        string ab = RichTextCleaner.StripAllTags(portrait.abilityText);
        if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
        if (!string.IsNullOrWhiteSpace(stats)) parts.Add(stats);
        if (!string.IsNullOrWhiteSpace(ab)) parts.Add(GameLocale.FmtMsg("gen_trait_fmt", new { ability = ab }));
        if (includeDescription)
        {
            string desc = RichTextCleaner.StripAllTags(portrait.Description);
            if (!string.IsNullOrWhiteSpace(desc)) parts.Add(desc);
        }
    }

    public void OnGenerationPortraitPopupEnable(bool entering)
    {
        _inGenerationPortraitPopupEnable = entering;
    }

    private static string ResolvePortraitDisplayName(Portrait portrait, string? fallbackUiName = null)
    {
        string name = RichTextCleaner.StripAllTags(portrait.Name);
        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(fallbackUiName))
            name = RichTextCleaner.Clean(fallbackUiName);
        return string.IsNullOrWhiteSpace(name) ? GameLocale.Meta("unnamed_explorer") : name;
    }

    internal static string BuildPortraitPopupOpenBody(GenerationPortraitPopup? popup)
    {
        if (popup == null) return string.Empty;
        try
        {
            Portrait? p = popup.clickedPortrait ?? popup.currentPortrait;
            if (p == null) return string.Empty;

            bool isCurrent = popup.currentPortrait != null && popup.currentPortrait.Index == p.Index;
            bool unlocked = IsPortraitUnlocked(p);
            string uiReq = RichTextCleaner.Clean(popup.characterNotUnlockedText?.text);
            var parts = new List<string> { ResolvePortraitDisplayName(p, popup.characterNameText?.text) };
            if (isCurrent) parts.Add(GameLocale.Msg("gen_selected_tag"));
            AppendPortraitDetailParts(parts, p, unlocked, uiReq, includeDescription: true);
            return string.Join("，", parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void OnGenerationPortraitSelected(Portrait? portrait)
    {
        if (portrait == null) return;
        try
        {
            _navigator.SuppressNextActionEchoIfActivating();
            string name = RichTextCleaner.StripAllTags(portrait.Name);
            var parts = new List<string> { GameLocale.Msg("gen_current_portrait") };
            if (!string.IsNullOrWhiteSpace(name)) parts.Add(name);
            AppendPortraitDetailParts(parts, portrait, IsPortraitUnlocked(portrait), null, includeDescription: true);
            _host.Speak(string.Join("，", parts), interrupt: true, channel: "focus");
            _navigator.ScheduleRescan(220);
        }
        catch { }
    }

    public void OnGenerationPortraitPreviewed(GenerationPortraitPopup? popup, Portrait? portrait)
    {
        if (_inGenerationPortraitPopupEnable || popup == null)
            return;

        Portrait? p = portrait ?? popup.clickedPortrait;
        if (p == null) return;
        try
        {
            _portraitPreviewSpokenInClick = true;
            _navigator.SuppressNextActionEchoIfActivating();
            string name = ResolvePortraitDisplayName(p, popup.characterNameText?.text);

            bool isCurrent = popup.currentPortrait != null && popup.currentPortrait.Index == p.Index;
            bool unlocked = IsPortraitUnlocked(p);
            string uiReq = RichTextCleaner.Clean(popup.characterNotUnlockedText?.text);

            var parts = new List<string>
            {
                GameLocale.FmtMsg("gen_portrait_preview_fmt", new { name })
            };
            if (isCurrent) parts.Add(GameLocale.Msg("gen_selected_tag"));
            AppendPortraitDetailParts(parts, p, unlocked, uiReq, includeDescription: true);

            _host.Speak(string.Join("，", parts), interrupt: true, channel: "focus");
            _navigator.ScheduleRescan(140);
        }
        catch { }
    }

    public void OnGenerationDeckUpdated(GenerationDeckLayer? deckLayer)
    {
        if (deckLayer == null) return;
        try
        {
            bool unlocked = deckLayer.selectButton != null && deckLayer.selectButton.IsInteractable();
            string dName = RichTextCleaner.Clean(deckLayer.deckName?.text);
            string dExp = RichTextCleaner.Clean(deckLayer.deckExplain?.text);
            string dCnt = RichTextCleaner.Clean(deckLayer.deckNumberCountText?.text);
            if (!unlocked)
            {
                _host.Speak(GameLocale.FmtMsg("gen_deck_locked_fmt", new { name = dName }), interrupt: true, channel: "focus");
            }
            else
            {
                var parts = new List<string> { GameLocale.FmtMsg("gen_deck_fmt", new { name = dName }) };
                if (!string.IsNullOrWhiteSpace(dCnt)) parts.Add(GameLocale.FmtMsg("gen_deck_count_fmt", new { count = dCnt }));
                if (!string.IsNullOrWhiteSpace(dExp)) parts.Add(dExp);
                _host.Speak(string.Join("，", parts), interrupt: true, channel: "focus");
            }
            _navigator.ScheduleRescan(180);
        }
        catch { }
    }

    public void OnNamePopupOpened(NameInputPopup? popup)
    {
        if (popup == null) return;
        try
        {
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (!string.Equals(scene, "Generation", StringComparison.Ordinal))
                return;
            if (popup.nameInputPopup == null || !popup.nameInputPopup.activeInHierarchy)
                return;

            _navigator.SuppressNextActionEchoIfActivating();
            string curName = ResolvePopupPlayerName(popup.nameInputField?.text, popup.currentNameText?.text);
            string displayName = string.IsNullOrWhiteSpace(curName) ? GameLocale.Msg("name_input_hint") : curName;
            _host.Speak(GameLocale.FmtMsg("name_popup_open_fmt", new { name = displayName }), interrupt: true, channel: "popup");
            if (popup.nameInputField != null && popup.nameInputField.gameObject.activeInHierarchy)
            {
                _navigator.FocusElementByInstanceId(popup.nameInputField.gameObject.GetInstanceID(), _ => string.Empty);
                return;
            }
            _navigator.ScheduleRescan(150);
        }
        catch { }
    }

    public void OnNameRandomized(NameInputPopup? popup)
    {
        HandleNamePopupUpdated(popup, isConfirmation: false);
    }

    public void OnNameConfirmed(NameInputPopup? popup)
    {
        HandleNamePopupUpdated(popup, isConfirmation: true);
    }

    private void HandleNamePopupUpdated(NameInputPopup? popup, bool isConfirmation)
    {
        if (popup == null) return;
        string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (!string.Equals(scene, "Generation", StringComparison.Ordinal))
            return;

        RichTextCleaner.InvalidatePlayerNameCache();
        _navigator.SuppressNextActionEchoIfActivating();

        string name = isConfirmation
            ? ResolvePopupPlayerName(popup.currentNameText?.text, popup.nameInputField?.text)
            : ResolvePopupPlayerName(popup.nameInputField?.text, popup.currentNameText?.text);

        if (isConfirmation)
        {
            string msg = string.IsNullOrWhiteSpace(name)
                ? GameLocale.Msg("name_empty_warning")
                : GameLocale.FmtMsg("name_confirm_feedback_fmt", new { name });
            _host.Speak(msg, interrupt: true, channel: "action");
            if (popup.popupOpenbutton != null && popup.popupOpenbutton.gameObject.activeInHierarchy)
            {
                _navigator.FocusElementByInstanceId(popup.popupOpenbutton.gameObject.GetInstanceID(), _ => string.Empty);
                return;
            }
            _navigator.ScheduleRescan(200);
            return;
        }

        if (!string.IsNullOrWhiteSpace(name))
            _host.Speak(GameLocale.FmtMsg("name_random_feedback_fmt", new { name }), interrupt: true, channel: "action");
        _navigator.ScheduleRescan(150);
    }

    private static string ResolvePopupPlayerName(string? primary, string? secondary)
    {
        string name = RichTextCleaner.Clean(primary);
        if (!string.IsNullOrWhiteSpace(name))
            return name;
        name = RichTextCleaner.Clean(secondary);
        if (!string.IsNullOrWhiteSpace(name))
            return name;
        try
        {
            return RichTextCleaner.Clean(FocusNavigator.GetCachedPlayerRawInfo()?.name);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void OnStartingEquipmentUpdated(StartingEquipmentPopup? popup, string prefix)
    {
        if (popup == null) return;
        try
        {
            string eqName = RichTextCleaner.Clean(popup.equipmentNameText?.text);
            string rarity = RichTextCleaner.Clean(popup.rarityText?.text);
            string effect = RichTextCleaner.Clean(popup.equipmentEffectText?.text);
            string desc = RichTextCleaner.Clean(popup.equipmentDescriptionText?.text);
            string cost = RichTextCleaner.Clean(popup.costText?.text);
            string alert = popup.alertText != null && popup.alertText.gameObject.activeInHierarchy
                ? RichTextCleaner.Clean(popup.alertText.text)
                : string.Empty;

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(prefix)) parts.Add(prefix);
            if (!string.IsNullOrWhiteSpace(eqName)) parts.Add(eqName);
            if (!string.IsNullOrWhiteSpace(rarity)) parts.Add(rarity);
            if (!string.IsNullOrWhiteSpace(effect)) parts.Add(effect);
            if (!string.IsNullOrWhiteSpace(desc)) parts.Add(desc);
            if (!string.IsNullOrWhiteSpace(cost)) parts.Add(GameLocale.FmtMsg("equip_consume_fmt", new { label = GameLocale.Msg("consume_label"), val = cost }));
            if (!string.IsNullOrWhiteSpace(alert)) parts.Add(alert);
            if (parts.Count > 0)
                _host.Speak(string.Join("，", parts), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(200);
        }
        catch { }
    }

    public void OnMaintenanceMainUpdated(MaintenanceMainLayer? mainLayer)
    {
        if (mainLayer == null) return;
        try
        {
            InvalidateEquipmentCache();
            if (!mainLayer.gameObject.activeInHierarchy || FocusNavigator.IsHiddenBehindLayerSwitcher(mainLayer.transform))
                return;

            // MaintenanceMainLayer sits on Layers and stays active across all tabs; only announce its summary
            // when the MainLayer tab itself is active (not when DrawUI fires silently during Skill/Equipment edits).
            bool mainTabVisible = mainLayer.startButton != null &&
                mainLayer.startButton.gameObject.activeInHierarchy &&
                FocusNavigator.IsStrictlyVisible(mainLayer.startButton.transform) &&
                !FocusNavigator.IsHiddenBehindLayerSwitcher(mainLayer.startButton.transform);

            if (mainTabVisible)
            {
                string title = (mainLayer.layerName != null &&
                    mainLayer.layerName.gameObject.activeInHierarchy &&
                    FocusNavigator.IsStrictlyVisible(mainLayer.layerName.transform) &&
                    !FocusNavigator.IsHiddenBehindLayerSwitcher(mainLayer.layerName.transform))
                    ? RichTextCleaner.Clean(mainLayer.layerName.text)
                    : string.Empty;
                string eqSummary = (mainLayer.currentEquipmentsText != null &&
                    mainLayer.currentEquipmentsText.gameObject.activeInHierarchy &&
                    FocusNavigator.IsStrictlyVisible(mainLayer.currentEquipmentsText.transform) &&
                    !FocusNavigator.IsHiddenBehindLayerSwitcher(mainLayer.currentEquipmentsText.transform))
                    ? RichTextCleaner.Clean(mainLayer.currentEquipmentsText.text)
                    : string.Empty;
                string summary = string.Join("，", new[] { title, eqSummary }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(summary))
                    _host.Speak(summary, interrupt: false, channel: "scene");
            }
            _navigator.ScheduleRescan(240);
        }
        catch { }
    }

    public void OnInfoPopupOpened<T>(string title, string body)
    {
        string msg = string.IsNullOrWhiteSpace(body) ? title : $"{title}：{body}";
        if (!string.IsNullOrWhiteSpace(msg))
            _host.Speak(msg, interrupt: true, channel: "popup");
        _navigator.ScheduleRescan(180);
    }

    public bool CollectGenerationAndMaintenanceControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        _prepItemMeta.Clear();
        if (!IsPossiblePreparationScene())
            return false;

        string scene = FocusNavigator.GetActiveSceneName();
        bool isGenerationScene = string.IsNullOrEmpty(scene) || string.Equals(scene, "Generation", StringComparison.Ordinal);
        PrepSurface surface = DetectPrepSurface();

        if (surface == PrepSurface.EquipmentTree)
        {
            CollectEquipmentTreeNodes(candidates, coveredGoIds);
            return false;
        }

        if (isGenerationScene)
        {
            CollectGenerationPortraitButtons(candidates, coveredGoIds);
            CollectPortraits(candidates, coveredGoIds);
            CollectStartingEquipmentButtons(candidates, coveredGoIds);
        }

        if (surface is PrepSurface.PassiveSkillTab or PrepSurface.ActiveSkillTab or PrepSurface.Generation or PrepSurface.None)
        {
            CollectPassiveSkillNodes(candidates, coveredGoIds);
            CollectActiveSkillNodes(candidates, coveredGoIds);
            CollectPassivePopupEntry(candidates, coveredGoIds);
        }

        if (surface is PrepSurface.None || IsVisibleMono<EquipmentPopupObject>())
            CollectEquipmentTreeNodes(candidates, coveredGoIds);

        if (surface is PrepSurface.EquipOverviewTab or PrepSurface.MaintOverviewTab or PrepSurface.Generation or PrepSurface.None)
            CollectMaintenanceCurrentEquipmentSlots(candidates, coveredGoIds);

        if (surface is PrepSurface.DeckTab or PrepSurface.Generation or PrepSurface.None)
            CollectMaintenanceDeckCards(candidates, coveredGoIds);

        return false;
    }

    internal static int GetAvailableSkillPointsStatic()
    {
        if (_inPrepRefreshPass && _cachedAvailSpReady)
            return _cachedAvailSp;

        int res = ComputeAvailableSkillPointsStatic();
        if (_inPrepRefreshPass)
        {
            _cachedAvailSp = res;
            _cachedAvailSpReady = true;
        }
        return res;
    }

    private static PassiveSkillNodeObject[] GetCachedPassiveNodesInScene()
    {
        if (_inPrepRefreshPass && _cachedPassiveNodesInPassReady && _cachedPassiveNodesInPass != null)
            return _cachedPassiveNodesInPass;
        var found = UnityEngine.Object.FindObjectsOfType<PassiveSkillNodeObject>() ?? Array.Empty<PassiveSkillNodeObject>();
        if (_inPrepRefreshPass)
        {
            _cachedPassiveNodesInPass = found;
            _cachedPassiveNodesInPassReady = true;
        }
        return found;
    }

    private static int ComputeAvailableSkillPointsStatic()
    {
        try
        {
            var pNodes = GetCachedPassiveNodesInScene();
            if (pNodes != null)
            {
                foreach (var n in pNodes)
                {
                    if (n != null && n.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(n.transform))
                        return Math.Max(0, n.currentSkillPoint);
                }
            }
        }
        catch { }

        try
        {
            var st = UnityEngine.Object.FindObjectOfType<SkillTree>();
            if (st != null && st.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(st.transform) && st.skillPointText != null)
            {
                if (TryParseLastInt(RichTextCleaner.Clean(st.skillPointText.text), out int parsedSp))
                    return Math.Max(0, parsedSp);
            }
        }
        catch { }

        try
        {
            if (FocusNavigator.TryGetCachedUserInfo(out var u) && u != null && u.skillPoint >= 0)
                return u.skillPoint;
        }
        catch { }

        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw != null)
                return Math.Max(0, raw.skillPoint);
        }
        catch { }

        try { return Math.Max(0, PlayerInfoDao.GetPlayerSkillPoint(1)); } catch { }
        return -1;
    }

    private static bool TryParseLastInt(string? text, out int val)
    {
        val = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        int end = -1;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            if (char.IsDigit(text[i]))
            {
                if (end < 0) end = i;
            }
            else if (end >= 0)
            {
                return int.TryParse(text.Substring(i + 1, end - i), out val);
            }
        }
        if (end >= 0)
            return int.TryParse(text.Substring(0, end + 1), out val);
        return false;
    }

    private static LayerSwitcher? FindActiveMaintenanceLayerSwitcher()
    {
        if (!IsPossiblePreparationScene())
            return null;
        if (_inPrepRefreshPass && _cachedMaintLayerSwitcherReady)
            return _cachedMaintLayerSwitcher;

        LayerSwitcher? found = FindActiveMaintenanceLayerSwitcherUncached();
        if (_inPrepRefreshPass)
        {
            _cachedMaintLayerSwitcher = found;
            _cachedMaintLayerSwitcherReady = true;
        }
        return found;
    }

    private static LayerSwitcher? FindActiveMaintenanceLayerSwitcherUncached()
    {
        var switchers = UnityEngine.Object.FindObjectsOfType<LayerSwitcher>();
        if (switchers == null) return null;
        foreach (var ls in switchers)
        {
            if (ls == null || !ls.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ls.transform))
                continue;
            if (ls.GetComponentInChildren<MaintenanceMainLayer>(true) != null ||
                ls.GetComponentInChildren<DeckManager>(true) != null ||
                ls.GetComponentInChildren<SkillTree>(true) != null ||
                ls.GetComponentInChildren<MaintenanceCurrentEquipmentButton>(true) != null)
                return ls;

            if (ls.layers != null)
            {
                for (int i = 0; i < ls.layers.Length; i++)
                {
                    var layer = ls.layers[i];
                    if (layer == null) continue;
                    if (layer.GetComponentInChildren<MaintenanceMainLayer>(true) != null ||
                        layer.GetComponentInChildren<DeckManager>(true) != null ||
                        layer.GetComponentInChildren<SkillTree>(true) != null ||
                        layer.GetComponentInChildren<MaintenanceCurrentEquipmentButton>(true) != null)
                        return ls;
                }
            }
        }
        return null;
    }

    private static bool IsPreparationContextActive()
    {
        if (!IsPossiblePreparationScene())
            return false;
        if (_inPrepRefreshPass && _cachedPrepContextActiveReady)
            return _cachedPrepContextActive;
        if (_inPrepRefreshPass && _cachedPrepSurfaceReady)
        {
            _cachedPrepContextActive = _cachedPrepSurface != PrepSurface.None;
            _cachedPrepContextActiveReady = true;
            return _cachedPrepContextActive;
        }

        bool active = IsPreparationContextActiveUncached();
        if (_inPrepRefreshPass)
        {
            _cachedPrepContextActive = active;
            _cachedPrepContextActiveReady = true;
        }
        return active;
    }

    private static bool IsPreparationContextActiveUncached()
    {
        var eqTree = UnityEngine.Object.FindObjectOfType<EquipmentTreeLayer>();
        if (eqTree != null && eqTree.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(eqTree.transform))
            return true;

        var gen = UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>();
        if (gen != null && gen.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(gen.transform))
            return true;

        return FindActiveMaintenanceLayerSwitcher() != null;
    }

    internal static bool TryClassifyStandardPrepControl(
        Selectable sel,
        bool isLayerTab,
        int tabIdx,
        bool isOptionButton,
        bool isNotice,
        out int prepGroup,
        out int prepOrder)
    {
        prepGroup = 1;
        prepOrder = 0;
        if (sel == null) return false;
        if (!IsPreparationContextActive()) return false;

        int boost = FocusNavigator.GetPopupPriorityBoost(sel.transform);
        if (boost >= 3)
            return false;
        if (boost == 2)
        {
            bool isInEquipTreeLayer = sel.GetComponentInParent<EquipmentTreeLayer>() != null ||
                                      sel.GetComponentInParent<EquipmentNodeStatViewerManager>() != null;
            if (!isInEquipTreeLayer)
                return false;
        }

        int id = sel.gameObject.GetInstanceID();

        if (isNotice || isOptionButton || sel.GetComponentInParent<UIBarController>() != null)
        {
            prepGroup = 3;
            prepOrder = isOptionButton ? 100 : (isNotice ? 200 : 10);
            _prepItemMeta[id] = (PrepRole.Chrome, false, false);
            return true;
        }

        if (isLayerTab)
        {
            prepGroup = 2;
            prepOrder = tabIdx >= 0 ? tabIdx : 50;
            _prepItemMeta[id] = (PrepRole.TabNav, false, false);
            return true;
        }

        var genSwitch = sel.GetComponentInParent<GenerationLayerSwitcher>();
        if (genSwitch != null)
        {
            if (genSwitch.prevButton != null && genSwitch.prevButton.GetInstanceID() == id)
            {
                prepGroup = 2;
                prepOrder = 10;
                _prepItemMeta[id] = (PrepRole.TabNav, false, false);
                return true;
            }
            if (genSwitch.nextButton != null && genSwitch.nextButton.GetInstanceID() == id)
            {
                prepGroup = 2;
                prepOrder = 20;
                _prepItemMeta[id] = (PrepRole.TabNav, false, false);
                return true;
            }
            if (genSwitch.startButton != null && genSwitch.startButton.GetInstanceID() == id)
            {
                prepGroup = 2;
                prepOrder = 30;
                _prepItemMeta[id] = (PrepRole.TabNav, false, false);
                return true;
            }

            var genDeck = sel.GetComponentInParent<GenerationDeckLayer>();
            if (genDeck != null)
            {
                if (genDeck.leftButton != null && genDeck.leftButton.GetInstanceID() == id) prepOrder = 10;
                else if (genDeck.selectButton != null && genDeck.selectButton.GetInstanceID() == id) prepOrder = 20;
                else if (genDeck.deckButton != null && genDeck.deckButton.GetInstanceID() == id) prepOrder = 30;
                else if (genDeck.rightButton != null && genDeck.rightButton.GetInstanceID() == id) prepOrder = 40;
            }
            else
            {
                prepOrder = 10;
            }
            prepGroup = 1;
            _prepItemMeta[id] = (PrepRole.TreeNode, true, false);
            return true;
        }

        var deckMgr = sel.GetComponentInParent<DeckManager>();
        if (deckMgr != null)
        {
            prepGroup = 1;
            if (sel.GetComponent<AlignDropDown>() != null || sel.GetComponentInParent<AlignDropDown>() != null)
                prepOrder = 60;
            else if ((deckMgr.filterText != null && deckMgr.filterText.transform.IsChildOf(sel.transform)) ||
                     sel.gameObject.name.Contains("Filter", StringComparison.OrdinalIgnoreCase))
                prepOrder = 61;
            else
                prepOrder = 65;

            _prepItemMeta[id] = (PrepRole.DeckTool, false, false);
            return true;
        }

        if (sel.GetComponent<SwitchLayer>() != null || sel.GetComponentInParent<SwitchLayer>() != null)
        {
            prepGroup = 1;
            prepOrder = 50;
            _prepItemMeta[id] = (PrepRole.TreeAction, false, false);
            return true;
        }

        if (sel.GetComponent<ResetSkillPoint>() != null || sel.GetComponentInParent<ResetSkillPoint>() != null)
        {
            prepGroup = 1;
            prepOrder = 55;
            _prepItemMeta[id] = (PrepRole.TreeAction, false, false);
            return true;
        }

        if (sel.GetComponent<EquipmentNodeStatViewerManager>() != null || sel.GetComponentInParent<EquipmentNodeStatViewerManager>() != null)
        {
            prepGroup = 1;
            prepOrder = 60;
            _prepItemMeta[id] = (PrepRole.TreeAction, false, false);
            return true;
        }

        if (sel.GetComponent<GoBack>() != null || sel.GetComponentInParent<GoBack>() != null)
        {
            prepGroup = 2;
            prepOrder = 5;
            _prepItemMeta[id] = (PrepRole.TabNav, false, false);
            return true;
        }

        var maintMain = sel.GetComponentInParent<MaintenanceMainLayer>();
        if (maintMain != null && maintMain.startButton != null && maintMain.startButton.GetInstanceID() == id)
        {
            prepGroup = 1;
            prepOrder = 5;
            _prepItemMeta[id] = (PrepRole.TreeNode, true, false);
            return true;
        }

        var eqInfo = sel.GetComponent<MaintenanceCurrentEquipmentInfo>() ?? sel.GetComponentInParent<MaintenanceCurrentEquipmentInfo>();
        if (eqInfo != null)
        {
            prepGroup = 1;
            prepOrder = 10 + (int)eqInfo.equipmentPart;
            _prepItemMeta[id] = (PrepRole.TreeNode, false, true);
            return true;
        }

        prepGroup = 1;
        prepOrder = 40;
        _prepItemMeta[id] = (PrepRole.TreeAction, false, false);
        return true;
    }

    internal static void ClosePassivePopup(PassivePopup? pop)
    {
        if (pop == null) return;
        try
        {
            var nodes = UnityEngine.Object.FindObjectsOfType<PassiveSkillNodeObject>();
            if (nodes != null)
            {
                foreach (var n in nodes)
                {
                    if (n != null && n.isClicked) n.isClicked = false;
                }
            }
        }
        catch { }

        try
        {
            var buttons = pop.GetComponentsInChildren<Button>(false);
            if (buttons != null)
            {
                foreach (var b in buttons)
                {
                    if (b == null || !b.gameObject.activeInHierarchy) continue;
                    string bn = b.gameObject.name.ToLowerInvariant();
                    if (bn.Contains("close") || bn.Contains("passivepopupclosebutton"))
                    {
                        b.onClick?.Invoke();
                        break;
                    }
                }
            }
        }
        catch { }

        try { pop.isClicked = false; } catch { }
        try { pop.ClosePopupRequest(); } catch { }
        try
        {
            if (pop.gameObject.activeInHierarchy)
                pop.gameObject.SetActive(false);
        }
        catch { }
    }

    internal static void CloseEquipmentEffectPopup(EquipmentEffectPopup? pop)
    {
        if (pop == null) return;
        try { pop.isClicked = false; } catch { }
        try { pop.ClosePopupRequest(); } catch { }
        try
        {
            if (pop.gameObject.activeInHierarchy)
                pop.gameObject.SetActive(false);
        }
        catch { }
    }

    private void CollectPassivePopupEntry(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var pop = UnityEngine.Object.FindObjectOfType<PassivePopup>();
        if (pop == null || !pop.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(pop.transform))
            return;

        coveredGoIds.Add(pop.gameObject.GetInstanceID());
        string detail = RichTextCleaner.Clean(pop.passiveSkillText?.text);
        string label = string.IsNullOrWhiteSpace(detail)
            ? GameLocale.PopupName(nameof(PassivePopup))
            : GameLocale.FmtMsg("passive_popup_fmt", new { detail });

        candidates.Add(FocusNavigator.BuildEntry(
            pop.gameObject,
            null,
            FocusKind.InfoCard,
            true,
            label,
            modalBoostOverride: 3,
            customActivator: _ =>
            {
                ClosePassivePopup(pop);
                _navigator.ScheduleRescan(150);
                return GameLocale.Msg("passive_popup_closed");
            }));
    }

    private static void CollectStartingEquipmentButtons(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<StartingEquipmentButton>();
        if (arr == null) return;

        foreach (var sb in arr)
        {
            if (sb == null) continue;
            var btn = sb.GetComponent<Button>() ?? sb.GetComponentInChildren<Button>(true);
            coveredGoIds.Add(sb.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!sb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(sb.transform))
                continue;

            ENUM_EQUIPMENT_PART part = sb.GetEquipmentPart();
            string partName = GameLocale.EquipmentPartName(part);
            bool locked = sb.lockObject != null && sb.lockObject.activeInHierarchy;
            bool interactable = !locked && btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable();

            GameObject slotGo = btn != null ? btn.gameObject : sb.gameObject;
            if (!interactable)
            {
                _prepItemMeta[slotGo.GetInstanceID()] = (PrepRole.TreeNode, false, false);
                candidates.Add(FocusNavigator.BuildEntry(
                    slotGo,
                    btn,
                    FocusKind.Selectable,
                    false,
                    GameLocale.FmtMsg("start_equip_slot_locked_fmt", new { part = partName }),
                    disabledReason: GameLocale.Msg("start_equip_slot_locked_reason"),
                    modalBoostOverride: 0,
                    sortGroup: 1,
                    sortOrder: 10 + (int)part));
                continue;
            }

            Equipment? eq = sb.targetData;
            bool hasEquip = eq != null && !string.IsNullOrWhiteSpace(eq.Name);
            string label;
            if (hasEquip)
            {
                string detail = FocusNavigator.FormatEquipmentSlotDetail(eq);
                label = GameLocale.FmtMsg("start_equip_slot_equipped_fmt", new { part = partName, detail });
            }
            else
            {
                label = GameLocale.FmtMsg("start_equip_slot_empty_fmt", new { part = partName });
            }

            _prepItemMeta[btn!.gameObject.GetInstanceID()] = (PrepRole.TreeNode, !hasEquip, hasEquip);
            candidates.Add(FocusNavigator.BuildEntry(
                btn!.gameObject,
                btn,
                FocusKind.Selectable,
                true,
                label,
                modalBoostOverride: 0,
                sortGroup: 1,
                sortOrder: 10 + (int)part));
        }
    }

    internal static bool CanReuseGenerationSnapshot(IReadOnlyList<FocusEntry> items)
    {
        try
        {
            var gs = UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>();
            if (gs == null || !gs.gameObject.activeInHierarchy ||
                gs.currentLayer != GenerationLayerSwitcher.GenerationLayer.CharacterSelect)
                return true;

            var pBtns = UnityEngine.Object.FindObjectsOfType<GenerationPortraitButton>();
            if (pBtns != null)
            {
                foreach (var pb in pBtns)
                {
                    if (pb == null || !pb.gameObject.activeInHierarchy) continue;
                    var btn = pb.openPopupButton ?? pb.GetComponent<Button>() ?? pb.GetComponentInChildren<Button>(true);
                    if (btn == null || !btn.gameObject.activeInHierarchy) continue;
                    int btnId = btn.gameObject.GetInstanceID();
                    bool foundInItems = false;
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (items[i].InstanceId == btnId) { foundInItems = true; break; }
                    }
                    if (!foundInItems) return false;
                }
            }
            return true;
        }
        catch { return true; }
    }

    private static void LogGenerationPortraitButtonDebug()
    {
        if (!ModDebugLog.Enabled) return;
        try
        {
            var arr = UnityEngine.Object.FindObjectsOfType<GenerationPortraitButton>(true);
            if (arr == null || arr.Length == 0)
            {
                ModDebugLog.Write("GEN_PORTRAIT_BTN", "count=0");
                return;
            }
            for (int i = 0; i < arr.Length; i++)
            {
                var pb = arr[i];
                if (pb == null) continue;
                var btn = pb.openPopupButton ?? pb.GetComponent<Button>() ?? pb.GetComponentInChildren<Button>(true);
                bool strict = FocusNavigator.IsStrictlyVisible(pb.transform);
                bool btnAct = btn != null && btn.gameObject.activeInHierarchy;
                bool btnEnabled = btn != null && btn.isActiveAndEnabled;
                bool btnInter = btn != null && btn.IsInteractable();
                bool btnStrict = btn != null && FocusNavigator.IsStrictlyVisible(btn.transform);
                bool isContainer = btn != null && FocusNavigator.IsContainerOrHistorySelectable(btn);
                var rt = btn != null ? btn.GetComponent<RectTransform>() : null;
                bool isBackdrop = btn != null && rt != null && FocusNavigator.IsBackdropButton(btn, rt, GameLocale.Msg("gen_portrait_open"));
                int boost = btn != null ? FocusNavigator.GetPopupPriorityBoost(btn.transform) : -1;
                string rectStr = rt != null ? $"{rt.rect.width:F0}x{rt.rect.height:F0}" : "null";
                var cg = pb.GetComponentInParent<CanvasGroup>();
                float alpha = cg != null ? cg.alpha : 1f;
                bool cgInter = cg == null || cg.interactable;
                var unlocked = PortraitDao.GetUnlockedPortraitIndexList();
                int unlockedCnt = unlocked != null ? unlocked.Count : -1;
                ModDebugLog.Write(
                    "GEN_PORTRAIT_BTN",
                    $"[{i}] go={pb.gameObject.name} actSelf={pb.gameObject.activeSelf} actHier={pb.gameObject.activeInHierarchy} strict={strict} btnAct={btnAct} btnEn={btnEnabled} btnInter={btnInter} btnStrict={btnStrict} cont={isContainer} back={isBackdrop} boost={boost} rect={rectStr} scr={Screen.width}x{Screen.height} cgAlpha={alpha:F2} cgInter={cgInter} unlockedPortraits={unlockedCnt}");
            }
        }
        catch (Exception ex) { ModDebugLog.Write("GEN_PORTRAIT_BTN", $"err={ex.Message}"); }
    }

    private void CollectGenerationPortraitButtons(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<GenerationPortraitButton>(true);
        if (arr == null || arr.Length == 0)
            return;

        foreach (var pb in arr)
        {
            if (pb == null || !pb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(pb.transform))
                continue;

            var btn = pb.openPopupButton ?? pb.GetComponent<Button>() ?? pb.GetComponentInChildren<Button>(true);
            if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform))
                continue;

            int pbId = pb.gameObject.GetInstanceID();
            int btnId = btn.gameObject.GetInstanceID();
            if (!coveredGoIds.Add(btnId))
                continue;
            coveredGoIds.Add(pbId);

            bool isInter = btn.IsInteractable();
            string label = FocusNavigator.DescribeSelectablePublic(btn, GameLocale.Msg("gen_portrait_open"));
            string? disabledReason = isInter ? null : GameLocale.Nav("disabled_default");
            _prepItemMeta[btnId] = (PrepRole.TreeNode, isInter, false);

            var capturedBtn = btn;
            var capturedPb = pb;
            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.Selectable,
                isInter,
                label,
                disabledReason: disabledReason,
                customActivator: isInter
                    ? _ =>
                    {
                        if (capturedBtn.onClick != null)
                            capturedBtn.onClick.Invoke();
                        else
                            capturedPb._Start_b__2_0();
                        _navigator.ScheduleRescan(180);
                        return null;
                    }
                    : null,
                modalBoostOverride: 0,
                sortGroup: 1,
                sortOrder: 40));
        }
    }

    private void CollectPortraits(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        LogGenerationPortraitButtonDebug();
        var arr = UnityEngine.Object.FindObjectsOfType<GenerationPortraitObject>();
        if (arr == null) return;

        int collected = 0;
        bool sawHiddenPortrait = false;
        foreach (var po in arr)
        {
            if (po == null) continue;
            var btn = po.portraitButton ?? po.GetComponentInChildren<Button>(true);
            coveredGoIds.Add(po.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!po.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(po.transform))
            {
                if (po.gameObject.activeInHierarchy)
                    sawHiddenPortrait = true;
                continue;
            }
            if (btn == null || !btn.gameObject.activeInHierarchy)
                continue;

            bool canClick = btn.IsInteractable();
            Portrait? data = po.portraitData;
            bool unlocked = IsPortraitUnlocked(data);

            string name = RichTextCleaner.StripAllTags(data?.Name);
            bool isSelected = po.selectedEffect != null && po.selectedEffect.activeInHierarchy;

            var parts = new List<string>
            {
                GameLocale.FmtMsg("gen_portrait_item_fmt", new { name = string.IsNullOrWhiteSpace(name) ? po.gameObject.name : name })
            };
            if (isSelected) parts.Add(GameLocale.Msg("gen_selected_tag"));
            if (data != null)
                AppendPortraitDetailParts(parts, data, unlocked, null, includeDescription: false);

            string? disabledReason = null;
            if (!canClick)
            {
                string req = RichTextCleaner.StripAllTags(data?.unlockRequirementText);
                disabledReason = !unlocked
                    ? (!string.IsNullOrWhiteSpace(req)
                        ? GameLocale.FmtMsg("meta_shop_status_locked_req_fmt", new { req })
                        : GameLocale.Msg("meta_shop_status_locked"))
                    : GameLocale.Nav("disabled_default");
            }

            var capturedBtn = btn;
            _prepItemMeta[btn.gameObject.GetInstanceID()] = (PrepRole.TreeNode, unlocked && canClick, isSelected);
            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.PortraitItem,
                canClick,
                string.Join("，", parts),
                disabledReason: disabledReason,
                customActivator: e =>
                {
                    _portraitPreviewSpokenInClick = false;
                    capturedBtn.onClick?.Invoke();
                    return _portraitPreviewSpokenInClick
                        ? null
                        : GameLocale.FmtNav("selected_fmt", new { label = e.Label });
                },
                sortGroup: 0,
                sortOrder: po.transform.GetSiblingIndex()));
            collected++;
        }

        if (collected > 0)
        {
            _genFadeRescanCount = 0;
        }
        else if (sawHiddenPortrait && _genFadeRescanCount < 4)
        {
            try
            {
                var gs = UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>();
                if (gs != null && gs.gameObject.activeInHierarchy &&
                    gs.currentLayer == GenerationLayerSwitcher.GenerationLayer.CharacterSelect)
                {
                    _genFadeRescanCount++;
                    _navigator.ScheduleRescan(450);
                }
            }
            catch { }
        }
    }

    internal static bool IsPassiveNodeActivated(PassiveSkillNodeObject? node, HashSet<int>? runUnlockedPassives = null)
    {
        if (node == null) return false;
        try
        {
            if (node.isActiveNode)
                return true;

            var nodeImg = node.skillNodeImage;
            var glowSprite = node.skillNodeGlowSprite;
            if (nodeImg != null && glowSprite != null && nodeImg.sprite == glowSprite)
                return true;

            if (runUnlockedPassives != null && node.skillID > 0 && runUnlockedPassives.Contains(node.skillID))
                return true;
        }
        catch { }
        return false;
    }

    private static HashSet<int> GetCurrentRunUnlockedPassiveIds()
    {
        var set = new HashSet<int>();
        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw?.unlockedPassiveSkillIndexList != null)
            {
                foreach (int id in raw.unlockedPassiveSkillIndexList)
                {
                    if (id > 0) set.Add(id);
                }
            }
        }
        catch { }

        try
        {
            var pas = PlayerUnlockListDao.GetUnlockedPassiveSkillList();
            if (pas != null)
            {
                foreach (int id in pas)
                {
                    if (id > 0) set.Add(id);
                }
            }
        }
        catch { }

        try
        {
            var hs = PlayerUnlockListDao.GetEveryUnlockedSkillHashSet(1);
            if (hs != null)
            {
                foreach (int id in hs)
                {
                    if (id > 0) set.Add(id);
                }
            }
        }
        catch { }

        return set;
    }

    private void CollectPassiveSkillNodes(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = GetCachedPassiveNodesInScene();
        if (arr == null || arr.Length == 0) return;

        var runUnlockedPassives = GetCurrentRunUnlockedPassiveIds();
        var visibleNodes = new List<(PassiveSkillNodeObject Node, Selectable TargetSel, bool BtnReady, bool IsLit)>();
        foreach (var node in arr)
        {
            if (node == null) continue;
            coveredGoIds.Add(node.gameObject.GetInstanceID());
            if (node.skillButton != null) coveredGoIds.Add(node.skillButton.gameObject.GetInstanceID());
            if (node.skillLongButton != null) coveredGoIds.Add(node.skillLongButton.gameObject.GetInstanceID());
            if (node.popupButton != null) coveredGoIds.Add(node.popupButton.gameObject.GetInstanceID());

            if (!node.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(node.transform))
                continue;

            bool isLit = IsPassiveNodeActivated(node, runUnlockedPassives);
            if (!TryResolvePassiveNodeTarget(node, isLit, out var targetSel, out bool btnReady) || targetSel == null)
                continue;

            visibleNodes.Add((node, targetSel, btnReady, isLit));
        }

        if (visibleNodes.Count == 0)
            return;

        var unlockedSkills = GetUnlockedSkillIds();
        bool logPassiveDebug = ModDebugLog.Enabled;

        foreach (var (node, targetSel, btnReady, isLit) in visibleNodes)
        {
            var btn = node.skillButton;

            PassiveSkill? ps = node.skillData;
            int[] adjIds = GetCachedPassiveAdjIds(ps, node.skillID);
            bool prereqMet = IsSkillPrereqMet(adjIds, node.skillID, unlockedSkills);
            string statsDesc = DescribePassiveSkill(ps, node.skillID);
            string state = isLit
                ? GameLocale.Msg("passive_active_tag")
                : DescribePassiveNodeState(ps, node.skillID, node.isLocked, node.currentSkillPoint, unlockedSkills, prereqMet, includeActionPrompt: true);

            if (logPassiveDebug)
            {
                bool glowActive = false;
                string spriteKind = "none";
                try
                {
                    glowActive = node.glowImage != null && node.glowImage.gameObject.activeInHierarchy && node.glowImage.enabled;
                    var sp = node.skillNodeImage != null ? node.skillNodeImage.sprite : null;
                    if (sp != null)
                    {
                        if (sp == node.skillNodeGlowSprite) spriteKind = "glow";
                        else if (sp == node.skillNodeHalfGlowSprite) spriteKind = "half";
                        else if (sp == node.skillNodeOffSprite) spriteKind = "off";
                        else spriteKind = sp.name;
                    }
                }
                catch { }
                bool inDb = node.skillID > 0 && runUnlockedPassives.Contains(node.skillID);
                ModDebugLog.Write(
                    "PASSIVE",
                    $"id={node.skillID} lit={isLit} activeProp={node.isActiveNode} glowImg={glowActive} sprite={spriteKind} inDb={inDb} locked={node.isLocked} sp={node.currentSkillPoint} btnReady={btnReady}");
            }

            GameObject targetGo = targetSel.gameObject;
            bool isActionable = !node.isLocked && !isLit && prereqMet && node.currentSkillPoint > 0 && btnReady;
            _prepItemMeta[targetGo.GetInstanceID()] = (PrepRole.TreeNode, isActionable, isLit);

            candidates.Add(FocusNavigator.BuildEntry(
                targetGo,
                targetSel,
                FocusKind.PassiveSkill,
                true,
                GameLocale.FmtMsg("passive_node_fmt", new { desc = statsDesc, state }),
                customActivator: _ =>
                {
                    var latestRunPassives = GetCurrentRunUnlockedPassiveIds();
                    bool currentlyLit = IsPassiveNodeActivated(node, latestRunPassives);
                    if (currentlyLit)
                    {
                        if (node.popupButton != null && node.popupButton.gameObject.activeInHierarchy && node.popupButton.IsInteractable())
                        {
                            node.popupButton.onClick?.Invoke();
                            return null;
                        }
                        return GameLocale.FmtMsg("passive_already_active_fmt", new { desc = statsDesc });
                    }

                    var latestUnlocked = GetUnlockedSkillIds();
                    int[] latestAdj = GetCachedPassiveAdjIds(ps, node.skillID);
                    bool latestPrereqMet = IsSkillPrereqMet(latestAdj, node.skillID, latestUnlocked);
                    bool latestBtnReady = node.skillButton != null &&
                                          node.skillButton.gameObject.activeInHierarchy &&
                                          FocusNavigator.IsStrictlyVisible(node.skillButton.transform) &&
                                          node.skillButton.IsInteractable();

                    if (node.isLocked || !latestPrereqMet || node.currentSkillPoint <= 0 || !latestBtnReady)
                    {
                        return DescribePassiveNodeState(
                            ps,
                            node.skillID,
                            node.isLocked,
                            node.currentSkillPoint,
                            latestUnlocked,
                            latestPrereqMet,
                            includeActionPrompt: false);
                    }

                    node.SwitchButtonInteraction(false);
                    node.ActivateSkill();
                    InvalidateEquipmentCache();
                    _navigator.ScheduleRescan(160);
                    return GameLocale.FmtMsg("passive_unlock_done_fmt", new { desc = statsDesc });
                },
                modalBoostOverride: 0,
                sortGroup: 1,
                sortOrder: 0));
        }
    }

    private static void CollectActiveSkillNodes(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<SkillNodeObject>();
        if (arr == null || arr.Length == 0) return;

        var visibleNodes = new List<(SkillNodeObject Node, Button Btn, Skill? Sk)>();
        foreach (var node in arr)
        {
            if (node == null) continue;
            coveredGoIds.Add(node.gameObject.GetInstanceID());
            var btn = node.skillButton;
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!node.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(node.transform))
                continue;
            if (node.skillID <= 0)
                continue;
            if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform) || !btn.IsInteractable())
                continue;

            Skill? sk = node.skillData ?? node._skillData;
            if (sk != null && !BattleHandler.IsValidActiveSkill(sk))
                continue;

            visibleNodes.Add((node, btn, sk));
        }

        if (visibleNodes.Count == 0)
            return;

        int? equippedIdx = null;
        Il2CppSystem.Collections.Generic.List<int>? unlockedList = null;
        try
        {
            if (FocusNavigator.TryGetCachedUserInfo(out var u) && u != null)
            {
                if (u.latestEquipedActiveSkill != null && Il2CppNullableHelper.TryGetInt(u.latestEquipedActiveSkill, out int eqId) && eqId > 0)
                    equippedIdx = eqId;
                unlockedList = u.latestActiveSkillList;
            }
        }
        catch { }

        int availSp = GetAvailableSkillPointsStatic();
        var unlockedSkillIds = GetUnlockedSkillIds();

        foreach (var (node, btn, sk) in visibleNodes)
        {
            string sName = RichTextCleaner.StripAllTags(sk?.Name);
            string sDesc = FocusNavigator.FormatSkillDescription(sk);
            string cd = sk != null
                ? GameLocale.FmtMsg("skill_cd_fmt", new { cdLabel = GameLocale.Msg("cooldown_label"), cd = sk.cooldown })
                : string.Empty;
            string label = string.IsNullOrWhiteSpace(sName)
                ? GameLocale.FmtMsg("active_skill_node_fmt", new { id = node.skillID })
                : GameLocale.FmtMsg("active_skill_fmt", new { name = sName, cd, desc = sDesc });

            bool isEquipped = equippedIdx.HasValue && equippedIdx.Value == node.skillID;
            bool isUnlocked = !isEquipped && ((unlockedList != null && unlockedList.Contains(node.skillID)) || unlockedSkillIds.Contains(node.skillID));
            bool prereqMet = isEquipped || isUnlocked || IsSkillPrereqMet(sk?.adjacentNodeList, node.skillID, unlockedSkillIds);
            bool isActionable = !node.isLocked && !isEquipped && (isUnlocked || (prereqMet && availSp > 0));
            bool isOwnedOrEquipped = !node.isLocked && (isEquipped || isUnlocked);

            if (node.isLocked)
            {
                string lockedHint = DescribeActiveSkillLockReason(sk, node.skillID, isProductLocked: true, availSp, unlockedSkillIds, includeActionPrompt: true);
                label = $"{label}，{lockedHint}";
            }
            else if (isEquipped)
                label = $"{label}，{GameLocale.Term(c => c.IsEquippedString, "equipped_label")}，{GameLocale.Msg("active_skill_equipped_hint")}";
            else if (isUnlocked)
                label = $"{label}，{GameLocale.Msg("unlocked_label")}，{GameLocale.Msg("active_skill_unlocked_hint")}";
            else if (!prereqMet)
            {
                string prereqHint = DescribeActiveSkillLockReason(sk, node.skillID, isProductLocked: false, availSp, unlockedSkillIds, includeActionPrompt: true);
                label = $"{label}，{prereqHint}";
            }
            else if (availSp > 0)
                label = $"{label}，{GameLocale.Msg("active_skill_buyable_hint")}";
            else
                label = $"{label}，{GameLocale.Msg("active_skill_prereq_no_sp_hint")}";

            _prepItemMeta[btn.gameObject.GetInstanceID()] = (PrepRole.TreeNode, isActionable, isOwnedOrEquipped);
            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.ActiveSkillNode,
                true,
                label,
                modalBoostOverride: 0,
                sortGroup: 1,
                sortOrder: 0));
        }
    }

    private static void CollectEquipmentTreeNodes(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<EquipmentObject>();
        if (arr == null || arr.Length == 0) return;

        var visibleNodes = new List<(EquipmentObject Node, Button Btn)>();
        var treeEquippedIds = new HashSet<int>();
        foreach (var node in arr)
        {
            if (node == null) continue;
            coveredGoIds.Add(node.gameObject.GetInstanceID());
            var btn = node.equipmentButton;
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (node.markImage != null && node.markImage.activeInHierarchy)
            {
                Equipment? eqMark = node.equipmentData ?? node._equipmentData;
                int eqMarkId = eqMark != null && eqMark.Index > 0 ? eqMark.Index : node.equipmentId;
                if (eqMarkId > 0) treeEquippedIds.Add(eqMarkId);
            }

            if (!node.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(node.transform))
                continue;
            if (node.equipmentData == null && node.equipmentId <= 0)
                continue;
            if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform) || !btn.IsInteractable())
                continue;

            visibleNodes.Add((node, btn));
        }

        if (visibleNodes.Count == 0)
            return;

        bool hasPlayer = TryGetFastEquipmentContext(out int playerGold, out int? dedicatedPartIdx, out var ownedIds, treeEquippedIds);

        foreach (var (node, btn) in visibleNodes)
        {
            Equipment? eq = node.equipmentData ?? node._equipmentData;
            int eqId = eq != null && eq.Index > 0 ? eq.Index : node.equipmentId;
            string eqDesc = eq != null
                ? FocusNavigator.DescribeEquipmentData(eq)
                : GameLocale.FmtMsg("equip_node_fallback_fmt", new { id = node.equipmentId });
            string cost = node.costPanel != null && node.costPanel.activeInHierarchy
                ? RichTextCleaner.Clean(node.costText?.text)
                : string.Empty;
            bool equipped = node.markImage != null && node.markImage.activeInHierarchy;
            bool isOwned = equipped || (eqId > 0 && ownedIds.Contains(eqId));
            bool dedicatedBlocked = eq != null && dedicatedPartIdx.HasValue && dedicatedPartIdx.Value == (int)eq.partEnum;

            int eqCost = eq != null
                ? eq.cost
                : (!string.IsNullOrWhiteSpace(cost) && TryParseLastInt(cost, out int parsedCost) ? parsedCost : 0);
            bool prereqMet = IsEquipmentPrereqMet(eq, eqCost, ownedIds, out _, out _);
            bool goldEnough = eqCost <= 0 || !hasPlayer || playerGold >= eqCost;

            var parts = new List<string> { eqDesc };
            bool isActionable = false;
            bool isOwnedOrEquipped = false;

            if (node.isLocked)
            {
                if (!string.IsNullOrWhiteSpace(cost)) parts.Add(GameLocale.FmtMsg("equip_gold_fmt", new { cost }));
                parts.Add(DescribeEquipmentLockReasonCore(eq, eqCost, isProductLocked: true, equipped: false, isOwned: false, dedicatedBlocked, playerGold, ownedIds, includeActionPrompt: true));
            }
            else if (equipped)
            {
                parts.Add(GameLocale.Term(c => c.IsEquippedString, "equipped_label"));
                parts.Add(GameLocale.Msg("equip_node_equipped_hint"));
                if (dedicatedBlocked) parts.Add(GameLocale.Msg("equip_dedicated_unequip_reason"));
                isOwnedOrEquipped = true;
            }
            else if (isOwned)
            {
                parts.Add(GameLocale.Msg(dedicatedBlocked ? "equip_dedicated_slot_reason" : "equip_node_owned_hint"));
                isActionable = !dedicatedBlocked;
                isOwnedOrEquipped = true;
            }
            else if (dedicatedBlocked || !prereqMet)
            {
                if (!string.IsNullOrWhiteSpace(cost)) parts.Add(GameLocale.FmtMsg("equip_gold_fmt", new { cost }));
                parts.Add(DescribeEquipmentLockReasonCore(eq, eqCost, isProductLocked: false, equipped: false, isOwned: false, dedicatedBlocked, playerGold, ownedIds, includeActionPrompt: true));
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(cost)) parts.Add(GameLocale.FmtMsg("equip_gold_fmt", new { cost }));
                parts.Add(GameLocale.Msg(goldEnough ? "equip_gold_enough_hint" : "equip_gold_not_enough_hint"));
                isActionable = goldEnough;
            }

            _prepItemMeta[btn.gameObject.GetInstanceID()] = (PrepRole.TreeNode, isActionable, isOwnedOrEquipped);
            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.EquipmentNode,
                true,
                string.Join("，", parts),
                modalBoostOverride: 2,
                sortGroup: 1,
                sortOrder: 0));
        }
    }

    private static void CollectMaintenanceCurrentEquipmentSlots(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<MaintenanceCurrentEquipmentButton>();
        if (arr == null || arr.Length == 0) return;

        var coveredParts = new HashSet<ENUM_EQUIPMENT_PART>();
        var activeSlots = new List<(MaintenanceCurrentEquipmentButton Eb, Button Btn)>();
        foreach (var eb in arr)
        {
            if (eb == null) continue;
            var btn = eb.button ?? eb.GetComponent<Button>();
            coveredGoIds.Add(eb.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!eb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(eb.transform))
                continue;
            if (btn == null || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                continue;

            coveredParts.Add(eb.equipmentPart);
            activeSlots.Add((eb, btn));
        }

        if (activeSlots.Count == 0)
            return;

        // Hoist paired MaintenanceCurrentEquipmentInfo lookup once to avoid re-scanning and to detect live text drift.
        var infoBtns = UnityEngine.Object.FindObjectsOfType<MaintenanceCurrentEquipmentInfo>();
        var infoByPart = new Dictionary<ENUM_EQUIPMENT_PART, MaintenanceCurrentEquipmentInfo>();
        if (infoBtns != null)
        {
            foreach (var ib in infoBtns)
            {
                if (ib == null) continue;
                if (coveredParts.Contains(ib.equipmentPart))
                {
                    coveredGoIds.Add(ib.gameObject.GetInstanceID());
                    infoByPart.TryAdd(ib.equipmentPart, ib);
                }
            }
        }

        string activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
        bool needsRefresh = !_equipSlotCacheValid || !string.Equals(_equipSlotCacheScene, activeScene, StringComparison.Ordinal);
        if (!needsRefresh)
        {
            foreach (var (eb, _) in activeSlots)
            {
                if (!infoByPart.TryGetValue(eb.equipmentPart, out var ib) ||
                    !_equipSlotCache.TryGetValue(eb.equipmentPart, out var cached))
                {
                    needsRefresh = true;
                    break;
                }

                string rawName = ib.equipmentName?.text ?? string.Empty;
                string rawDesc = ib.equipmentDescription?.text ?? string.Empty;
                if (!string.Equals(rawName, cached.LiveRawName, StringComparison.Ordinal) ||
                    !string.Equals(rawDesc, cached.LiveRawDesc, StringComparison.Ordinal))
                {
                    needsRefresh = true;
                    break;
                }
            }
        }

        string unequipped = GameLocale.Msg("equip_slot_unequipped");
        if (needsRefresh)
        {
            PlayerRawInfo? raw = null;
            PlayerInfo? p = null;
            bool queriedOk = false;
            try
            {
                raw = FocusNavigator.GetCachedPlayerRawInfo();
                if (raw != null)
                {
                    queriedOk = true;
                }
                else
                {
                    p = FocusNavigator.GetCachedPlayerInfo();
                    queriedOk = p != null;
                }
            }
            catch { }

            if (!string.Equals(_equipSlotCacheScene, activeScene, StringComparison.Ordinal))
                _equipSlotCache.Clear();

            foreach (var (eb, _) in activeSlots)
            {
                string eqDetail = unequipped;
                try
                {
                    if (raw?.equipedEquipment != null)
                    {
                        int partIdx = (int)eb.equipmentPart;
                        if (partIdx >= 0 && partIdx < raw.equipedEquipment.Length &&
                            Il2CppNullableHelper.TryGetInt(raw.equipedEquipment[partIdx], out int eqIdx) &&
                            eqIdx > 0)
                        {
                            var eq = EquipmentDao.GetEquipmentInfo(new Il2CppSystem.Nullable<int>(eqIdx));
                            if (eq != null && !string.IsNullOrWhiteSpace(eq.Name))
                                eqDetail = FocusNavigator.FormatEquipmentSlotDetail(eq);
                        }
                    }
                    else if (p?.equipmentStatusDict != null && p.equipmentStatusDict.ContainsKey(eb.equipmentPart))
                    {
                        var eq = p.equipmentStatusDict[eb.equipmentPart];
                        if (eq != null && !string.IsNullOrWhiteSpace(eq.Name))
                            eqDetail = FocusNavigator.FormatEquipmentSlotDetail(eq);
                    }
                }
                catch { }

                infoByPart.TryGetValue(eb.equipmentPart, out var ib);
                _equipSlotCache[eb.equipmentPart] = (
                    eqDetail,
                    ib?.equipmentName?.text ?? string.Empty,
                    ib?.equipmentDescription?.text ?? string.Empty);
            }

            if (queriedOk)
            {
                _equipSlotCacheScene = activeScene;
                _equipSlotCacheValid = true;
            }
        }

        foreach (var (eb, btn) in activeSlots)
        {
            string partName = GameLocale.EquipmentPartName(eb.equipmentPart);
            string eqDetail = _equipSlotCache.TryGetValue(eb.equipmentPart, out var cached)
                ? cached.Detail
                : unequipped;
            bool isEmpty = string.Equals(eqDetail, unequipped, StringComparison.Ordinal);
            bool hasUnchecked = eb.uncheckedMark != null && eb.uncheckedMark.activeInHierarchy;
            _prepItemMeta[btn.gameObject.GetInstanceID()] = (PrepRole.TreeNode, isEmpty || hasUnchecked, !isEmpty);

            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.Selectable,
                true,
                GameLocale.FmtMsg("maintenance_equip_slot_fmt", new { part = partName, detail = eqDetail }),
                modalBoostOverride: 0,
                sortGroup: 1,
                sortOrder: 10 + (int)eb.equipmentPart));
        }
    }

    private void CollectMaintenanceDeckCards(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<DeckCardObject>();
        if (arr == null) return;

        foreach (var dco in arr)
        {
            if (dco == null) continue;
            coveredGoIds.Add(dco.gameObject.GetInstanceID());
            if (!dco.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(dco.transform))
                continue;

            var cardListOwner = dco.GetComponentInParent<DragDropList_Card>();
            var barListOwner = dco.GetComponentInParent<DragDropList_Bar>();
            if (cardListOwner == null && barListOwner == null)
                continue;

            Card? card = dco.cardData;
            string cardDesc = card != null
                ? FocusNavigator.DescribeCardData(card)
                : RichTextCleaner.Clean(dco.cardName_bar?.text);
            if (string.IsNullOrWhiteSpace(cardDesc)) continue;

            string countTxt = RichTextCleaner.Clean(dco.cardCount_bar?.text);
            string zoneTag;
            PrepRole deckRole;
            int deckSortOrder;
            if (cardListOwner != null)
            {
                zoneTag = GameLocale.Msg("deck_bag_zone");
                deckRole = PrepRole.DeckBag;
                deckSortOrder = 10;
            }
            else if (card != null && card.isFixedInDeck)
            {
                zoneTag = GameLocale.Msg("deck_fixed_zone");
                deckRole = PrepRole.DeckFixed;
                deckSortOrder = 20;
            }
            else
            {
                zoneTag = GameLocale.Msg("deck_active_zone");
                deckRole = PrepRole.DeckActive;
                deckSortOrder = 25;
            }

            string cardWithCount = string.IsNullOrWhiteSpace(countTxt)
                ? cardDesc
                : GameLocale.FmtMsg("deck_item_count_fmt", new { label = cardDesc, count = countTxt });
            string fullLabel = $"{cardWithCount}，{zoneTag}";

            _prepItemMeta[dco.gameObject.GetInstanceID()] = (deckRole, deckRole == PrepRole.DeckBag, deckRole != PrepRole.DeckBag);
            candidates.Add(FocusNavigator.BuildEntry(
                dco.gameObject,
                null,
                FocusKind.DeckCardItem,
                true,
                fullLabel,
                modalBoostOverride: 0,
                customActivator: _ => ActivateDeckCard(dco, card, cardListOwner, barListOwner, fullLabel),
                sortGroup: 1,
                sortOrder: deckSortOrder));
        }
    }

    private string ActivateDeckCard(
        DeckCardObject dco,
        Card? card,
        DragDropList_Card? cardListOwner,
        DragDropList_Bar? barListOwner,
        string fallbackLabel)
    {
        if (dco == null)
            return GameLocale.Msg("deck_move_failed");

        string cName = ResolveDeckCardName(dco, card, fallbackLabel);
        if (cardListOwner != null && cardListOwner.deckList != null)
            return TryMoveBagCardToDeck(cardListOwner, dco, cName);

        if (barListOwner != null)
        {
            if (card != null && card.isFixedInDeck)
                return GameLocale.Msg("deck_fixed_cannot_remove");

            if (barListOwner.bagList != null)
                return TryMoveDeckCardToBag(barListOwner, dco, cName);
        }

        FocusNavigator.SendPointerClick(dco.gameObject);
        return GameLocale.FmtMsg("card_view_fmt", new { label = fallbackLabel });
    }

    /// <summary>
    /// 复刻原生右键加入卡组流程（50张上限校验、拆堆克隆、TransformToBar 与列表入队）。
    /// </summary>
    private string TryMoveBagCardToDeck(DragDropList_Card cardListOwner, DeckCardObject dco, string cardName)
    {
        try
        {
            var deckList = cardListOwner.deckList;
            if (deckList == null || deckList.Content == null)
                return GameLocale.Msg("deck_move_failed");

            if (deckList.GetCardCount() >= 50)
                return PlayLimitAlert(cardListOwner.alertText, CommonDefine.Current?.DeckMaxAlertString, "deck_max_limit");

            if (dco.temporaryIDList == null || dco.temporaryIDList.Count <= 0)
                return GameLocale.Msg("deck_move_failed");

            var clone = UnityEngine.Object.Instantiate<DeckCardObject>(dco, deckList.Content.transform);
            if (clone == null)
                return GameLocale.Msg("deck_move_failed");

            clone.cardData = dco.cardData;

            int popId = dco.temporaryIDList[0];
            dco.temporaryIDList.RemoveAt(0);
            if (clone.temporaryIDList == null)
                clone.temporaryIDList = new Il2CppSystem.Collections.Generic.List<int>();
            clone.temporaryIDList.Clear();
            clone.temporaryIDList.Add(popId);

            clone.transform.localScale = UnityEngine.Vector3.one;
            if (clone.cardData != null)
                clone.cardData.isInDeck = true;

            clone.TransformToBar();
            dco.UpdateUI();
            clone.UpdateUI();

            deckList.ElementAddEvent(BuildDragDropEvent(clone.gameObject, cardListOwner, dco.gameObject, deckList));

            var deckManager = cardListOwner.deckManager != null ? cardListOwner.deckManager : deckList.deckManager;
            if (deckManager != null)
                deckManager.RefreshCount();

            return GameLocale.FmtMsg("deck_added_fmt", new { name = cardName });
        }
        catch (Exception ex)
        {
            _host.LogWarning($"TryMoveBagCardToDeck failed: {ex.Message}");
            return GameLocale.Msg("deck_move_failed");
        }
    }

    /// <summary>
    /// 复刻原生右键移回背包流程（15张下限校验、还原卡面与卡组列表出队）。
    /// </summary>
    private string TryMoveDeckCardToBag(DragDropList_Bar barListOwner, DeckCardObject dco, string cardName)
    {
        try
        {
            var bagList = barListOwner.bagList;
            if (bagList == null || bagList.Content == null)
                return GameLocale.Msg("deck_move_failed");

            if (barListOwner.GetCardCount() <= 15)
                return PlayLimitAlert(barListOwner.alertText, CommonDefine.Current?.DeckMinAlertString, "deck_min_limit");

            dco.transform.SetParent(bagList.Content.transform, false);
            if (dco.cardData != null)
                dco.cardData.isInDeck = false;

            dco.BarToCardEffect();
            dco.transform.localScale = UnityEngine.Vector3.one;
            barListOwner.cardList?.Remove(dco);

            if (barListOwner.deckDescriptionPopup != null)
                barListOwner.deckDescriptionPopup.gameObject.SetActive(false);

            bagList.ElementAddEvent(BuildDragDropEvent(dco.gameObject, barListOwner, dco.gameObject, bagList));

            var deckManager = barListOwner.deckManager != null ? barListOwner.deckManager : bagList.deckManager;
            if (deckManager != null)
                deckManager.RefreshCount();

            return GameLocale.FmtMsg("deck_removed_fmt", new { name = cardName });
        }
        catch (Exception ex)
        {
            _host.LogWarning($"TryMoveDeckCardToBag failed: {ex.Message}");
            return GameLocale.Msg("deck_move_failed");
        }
    }

    private static string ResolveDeckCardName(DeckCardObject dco, Card? card, string fallbackLabel)
    {
        string name = RichTextCleaner.StripAllTags(card?.Name);
        if (!string.IsNullOrWhiteSpace(name))
            return name;

        name = RichTextCleaner.Clean(dco.cardName_bar?.text);
        return string.IsNullOrWhiteSpace(name) ? fallbackLabel : name;
    }

    private static string PlayLimitAlert(AlertText? alertText, string? defineMessage, string fallbackKey)
    {
        string message = RichTextCleaner.Clean(defineMessage);
        if (string.IsNullOrWhiteSpace(message))
            message = GameLocale.Msg(fallbackKey);
        if (alertText != null)
            alertText.PlayAlert(message);
        return message;
    }

    private static DragDropList.ReorderableListEventStruct BuildDragDropEvent(
        UnityEngine.GameObject dropped,
        DragDropList fromList,
        UnityEngine.GameObject source,
        DragDropList toList)
    {
        return new DragDropList.ReorderableListEventStruct
        {
            DroppedObject = dropped,
            FromIndex = 0,
            FromList = fromList,
            IsAClone = false,
            SourceObject = source,
            ToIndex = 0,
            ToList = toList
        };
    }

    public string BuildMaintenanceOrGenerationSummary()
    {
        var gen = UnityEngine.Object.FindObjectOfType<GenerationCharacterSelection>();
        if (gen != null && gen.gameObject.activeInHierarchy)
        {
            string desc = RichTextCleaner.Clean(gen.characterDescription?.text);
            string ab = RichTextCleaner.Clean(gen.characterAbility?.text);
            var sb = new StringBuilder(GameLocale.Msg("gen_char_summary_header"));
            if (!string.IsNullOrWhiteSpace(desc)) sb.Append($"，{desc}");
            if (!string.IsNullOrWhiteSpace(ab)) sb.Append($"，{GameLocale.FmtMsg("gen_trait_fmt", new { ability = ab })}");
            return sb.ToString();
        }

        var mainSkill = UnityEngine.Object.FindObjectOfType<MaintenanceMainSkillInfo>();
        if (mainSkill != null && mainSkill.gameObject.activeInHierarchy)
        {
            string sk = RichTextCleaner.Clean(mainSkill.currentSkillNameText?.text);
            string cd = RichTextCleaner.Clean(mainSkill.currentSkillCooldownText?.text);
            return GameLocale.FmtMsg("maint_skill_fmt", new { name = sk, cd }).Trim();
        }

        return string.Empty;
    }

    internal static string FormatPassiveStatTotals(int hp, int str, int dex, int intl, int ap, int extraDraw)
    {
        static string FmtDelta(int v) => v > 0 ? $"+{v}" : v.ToString();
        var stats = new List<string>(6);
        if (hp != 0) stats.Add($"{GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp")}{FmtDelta(hp)}");
        if (str != 0) stats.Add($"{GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str")}{FmtDelta(str)}");
        if (dex != 0) stats.Add($"{GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex")}{FmtDelta(dex)}");
        if (intl != 0) stats.Add($"{GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int")}{FmtDelta(intl)}");
        if (ap != 0) stats.Add($"{GameLocale.CleanStatLabel(c => c.ApString, "ap_label")}{FmtDelta(ap)}");
        if (extraDraw != 0) stats.Add($"{GameLocale.CleanStatLabel(c => c.ExtraDrawString, "stat_extra_draw")}{FmtDelta(extraDraw)}");
        return string.Join(" ", stats);
    }

    internal static bool TryGetCachedPassiveSkillMeta(
        PassiveSkill? sk,
        int id,
        out (int Hp, int Str, int Dex, int Int, int Ap, int ExtraDraw) stats,
        out int[] adjIds)
    {
        if (id > 0 && _passiveSkillStatsCache.TryGetValue(id, out stats) && _passiveSkillAdjCache.TryGetValue(id, out adjIds!))
            return !_passiveSkillMissingIds.Contains(id);

        if (id > 0 && _passiveSkillMissingIds.Contains(id))
        {
            stats = default;
            adjIds = Array.Empty<int>();
            return false;
        }

        if (sk == null && id > 0)
        {
            try { sk = SkillDao.GetPassiveSkill(new Il2CppSystem.Nullable<int>(id)); } catch { }
        }

        if (sk == null)
        {
            stats = default;
            adjIds = Array.Empty<int>();
            if (id > 0)
            {
                _passiveSkillStatsCache[id] = stats;
                _passiveSkillAdjCache[id] = adjIds;
                _passiveSkillMissingIds.Add(id);
            }
            return false;
        }

        stats = (sk._hp, sk._str, sk._dex, sk._int, sk.ap, sk._extraDraw);
        var list = sk.adjacentNodeList;
        if (list != null && list.Count > 0)
        {
            adjIds = new int[list.Count];
            for (int i = 0; i < list.Count; i++)
                adjIds[i] = list[i];
        }
        else
        {
            adjIds = Array.Empty<int>();
        }

        if (id > 0)
        {
            _passiveSkillStatsCache[id] = stats;
            _passiveSkillAdjCache[id] = adjIds;
            _passiveSkillMissingIds.Remove(id);
        }
        return true;
    }

    internal static int[] GetCachedPassiveAdjIds(PassiveSkill? sk, int id)
    {
        TryGetCachedPassiveSkillMeta(sk, id, out _, out var adjIds);
        return adjIds;
    }

    internal static (int Hp, int Str, int Dex, int Int, int Ap, int ExtraDraw) GetCachedPassiveStats(PassiveSkill? sk, int id)
    {
        TryGetCachedPassiveSkillMeta(sk, id, out var res, out _);
        return res;
    }

    internal static bool TryAggregateUserPassiveSkills(UserInfo? userInfo, out int activeCount, out string formattedStats)
    {
        activeCount = 0;
        formattedStats = string.Empty;
        var list = userInfo?.latestPassiveSkillList;
        if (list == null || list.Count == 0)
            return false;

        int hp = 0, str = 0, dex = 0, intl = 0, ap = 0, extraDraw = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var st = GetCachedPassiveStats(null, list[i]);
            hp += st.Hp;
            str += st.Str;
            dex += st.Dex;
            intl += st.Int;
            ap += st.Ap;
            extraDraw += st.ExtraDraw;
        }

        activeCount = list.Count;
        formattedStats = FormatPassiveStatTotals(hp, str, dex, intl, ap, extraDraw);
        return !string.IsNullOrWhiteSpace(formattedStats);
    }

    private static string DescribePassiveSkill(PassiveSkill? sk, int id)
    {
        if (id > 0 && _passiveSkillDescCache.TryGetValue(id, out string? cachedDesc))
            return cachedDesc;

        var st = GetCachedPassiveStats(sk, id);
        string formatted = FormatPassiveStatTotals(st.Hp, st.Str, st.Dex, st.Int, st.Ap, st.ExtraDraw);
        string result = !string.IsNullOrWhiteSpace(formatted)
            ? formatted
            : GameLocale.FmtMsg("id_fallback_fmt", new { id });
        if (id > 0)
            _passiveSkillDescCache[id] = result;
        return result;
    }

    private int _lastFilteredRealCount;

    public void FilterPreparationFocusEntries(List<FocusEntry> topLayer, int maxBoost)
    {
        PrepSurface surface = DetectPrepSurface();
        if (surface == PrepSurface.None)
            return;

        if (maxBoost >= 3 || (maxBoost == 2 && surface != PrepSurface.EquipmentTree))
            return;

        if (HasOpenBlockingPrepPopup())
            return;

        for (int i = 0; i < topLayer.Count; i++)
        {
            var kind = topLayer[i].Kind;
            if (kind == FocusKind.TutorialStep || kind == FocusKind.TrailerControl)
                return;
        }

        var kept = new List<FocusEntry>(topLayer.Count);
        for (int i = 0; i < topLayer.Count; i++)
        {
            var entry = topLayer[i];
            (PrepRole Role, bool IsActionable, bool IsOwnedOrEquipped) meta;
            if (!_prepItemMeta.TryGetValue(entry.InstanceId, out meta))
            {
                PrepRole fallbackRole = entry.SortGroup switch
                {
                    >= 3 => PrepRole.Chrome,
                    2 => PrepRole.TabNav,
                    _ => PrepRole.TreeNode
                };
                meta = (fallbackRole, false, false);
            }

            if (ShouldKeepEntryForSurface(surface, meta.Role, meta.IsActionable, meta.IsOwnedOrEquipped))
                kept.Add(entry);
        }

        _lastFilteredRealCount = kept.Count;
        topLayer.Clear();
        if (kept.Count > 0)
        {
            topLayer.AddRange(kept);
            return;
        }

        GameObject? anchor = FindPrepAnchorObject(surface);
        if (anchor != null)
        {
            string modeLabel = GetCurrentZoneModeLabel(surface);
            topLayer.Add(FocusNavigator.BuildEntry(
                anchor,
                null,
                FocusKind.InfoCard,
                true,
                GameLocale.FmtMsg("prep_zone_empty_placeholder", new { mode = modeLabel }),
                customActivator: e => e.Label,
                modalBoostOverride: surface == PrepSurface.EquipmentTree ? 2 : 0,
                sortGroup: 1,
                sortOrder: 0));
        }
    }

    private bool ShouldKeepEntryForSurface(PrepSurface surface, PrepRole role, bool isActionable, bool isOwnedOrEquipped)
    {
        if (surface == PrepSurface.DeckTab)
        {
            return _deckZoneMode switch
            {
                PrepDeckZoneMode.All => role != PrepRole.Chrome,
                PrepDeckZoneMode.BagOnly => role == PrepRole.DeckBag,
                PrepDeckZoneMode.ActiveOnly => role == PrepRole.DeckFixed || role == PrepRole.DeckActive,
                PrepDeckZoneMode.ToolsOnly => role == PrepRole.DeckTool || role == PrepRole.TabNav || role == PrepRole.Chrome,
                _ => true
            };
        }

        if (surface == PrepSurface.Generation)
        {
            return _genZoneMode switch
            {
                PrepGenZoneMode.Content => role != PrepRole.Chrome,
                PrepGenZoneMode.AllWithChrome => true,
                PrepGenZoneMode.NavOnly => role == PrepRole.TabNav,
                _ => true
            };
        }

        return _treeZoneMode switch
        {
            PrepTreeZoneMode.All => role != PrepRole.Chrome,
            PrepTreeZoneMode.ActionableOnly => role == PrepRole.TreeNode && isActionable,
            PrepTreeZoneMode.OwnedOnly => role == PrepRole.TreeNode && isOwnedOrEquipped,
            PrepTreeZoneMode.ToolsOnly => role == PrepRole.TreeAction || role == PrepRole.TabNav || role == PrepRole.Chrome,
            _ => true
        };
    }

    public bool TryHandlePreparationHotkey()
    {
        if (BattleManager.Instance != null && BattleManager.Instance.gameObject.activeInHierarchy)
            return false;

        PrepSurface surface = DetectPrepSurface();
        if (surface == PrepSurface.None)
            return false;

        bool f = Input.GetKeyDown(KeyCode.F);
        bool u = Input.GetKeyDown(KeyCode.U);
        bool p = Input.GetKeyDown(KeyCode.P);
        bool prevTab = Input.GetKeyDown(KeyCode.LeftBracket);
        bool nextTab = Input.GetKeyDown(KeyCode.RightBracket);
        bool b = Input.GetKeyDown(KeyCode.B);
        bool o = Input.GetKeyDown(KeyCode.O);
        if (!f && !u && !p && !prevTab && !nextTab && !b && !o)
            return false;

        if (o)
        {
            if (HasOpenBlockingPrepPopupExceptOption())
                _host.Speak(GameLocale.Msg("prep_tab_close_popup_first"), interrupt: true, channel: "focus");
            else
                _navigator.ToggleOptionModalHotkey();
            return true;
        }

        if (HasOpenBlockingPrepPopup())
        {
            _host.Speak(GameLocale.Msg("prep_tab_close_popup_first"), interrupt: true, channel: "focus");
            return true;
        }

        if (f)
        {
            HandleCycleZoneHotkey(surface);
            return true;
        }

        if (u)
        {
            HandleFindUnlockableHotkey(surface);
            return true;
        }

        if (p)
        {
            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool doublePressed = !shiftHeld &&
                                 surface != PrepSurface.PassiveSkillTab &&
                                 (DateTime.UtcNow - _lastPassiveSummaryPressUtc).TotalSeconds <= 3.0;
            if (shiftHeld || doublePressed)
            {
                _lastPassiveSummaryPressUtc = DateTime.MinValue;
                JumpToPassiveSkillTreeHotkey(surface);
            }
            else
            {
                _lastPassiveSummaryPressUtc = DateTime.UtcNow;
                ReportPassiveSkillSummaryHotkey(surface);
            }
            return true;
        }

        if (prevTab)
        {
            HandleSwitchTabOrStepHotkey(surface, -1);
            return true;
        }

        if (nextTab)
        {
            HandleSwitchTabOrStepHotkey(surface, +1);
            return true;
        }

        if (b)
        {
            HandleSecondaryTreeOrBackHotkey(surface);
            return true;
        }

        return false;
    }

    private string BuildPassiveQuickSummaryText(PrepSurface surface)
    {
        int sp = Math.Max(0, GetAvailableSkillPointsStatic());
        int activeCount = 0;
        string passiveStats = string.Empty;
        UserInfo? userInfo = null;
        try
        {
            if (FocusNavigator.TryGetCachedUserInfo(out userInfo) && userInfo != null)
                TryAggregateUserPassiveSkills(userInfo, out activeCount, out passiveStats);
        }
        catch { }

        int prereqReadyCount = 0;
        try
        {
            var ls = FindActiveMaintenanceLayerSwitcher();
            PassiveSkillNodeObject[]? nodes = ls != null
                ? ls.GetComponentsInChildren<PassiveSkillNodeObject>(true)
                : UnityEngine.Object.FindObjectsOfType<PassiveSkillNodeObject>();
            if (nodes != null)
            {
                int fbHp = 0, fbStr = 0, fbDex = 0, fbInt = 0, fbAp = 0, fbDraw = 0, fbCount = 0;
                var unlockedSkills = GetUnlockedSkillIds();
                var runUnlockedPassives = GetCurrentRunUnlockedPassiveIds();
                foreach (var n in nodes)
                {
                    if (n == null) continue;
                    if (IsPassiveNodeActivated(n, runUnlockedPassives))
                    {
                        fbCount++;
                        var st = GetCachedPassiveStats(n.skillData, n.skillID);
                        fbHp += st.Hp; fbStr += st.Str; fbDex += st.Dex;
                        fbInt += st.Int; fbAp += st.Ap; fbDraw += st.ExtraDraw;
                    }
                    else if (!n.isLocked)
                    {
                        if (IsSkillPrereqMet(GetCachedPassiveAdjIds(n.skillData, n.skillID), n.skillID, unlockedSkills))
                            prereqReadyCount++;
                    }
                }
                if (activeCount == 0 && fbCount > 0)
                {
                    activeCount = fbCount;
                    passiveStats = FormatPassiveStatTotals(fbHp, fbStr, fbDex, fbInt, fbAp, fbDraw);
                }
            }
        }
        catch { }

        string passivePart = activeCount > 0
            ? (string.IsNullOrWhiteSpace(passiveStats)
                ? GameLocale.FmtMsg("prep_passive_active_count_only_fmt", new { count = activeCount })
                : GameLocale.FmtMsg("prep_passive_active_some_fmt", new { count = activeCount, stats = passiveStats }))
            : GameLocale.Msg("prep_passive_active_none");

        string unlockablePart = string.Empty;
        if (prereqReadyCount > 0)
        {
            unlockablePart = sp > 0
                ? GameLocale.FmtMsg("prep_passive_unlockable_part_fmt", new { count = prereqReadyCount })
                : GameLocale.FmtMsg("prep_passive_prereq_no_sp_part_fmt", new { count = prereqReadyCount });
        }

        string activeSkillPart = BuildQuickActiveSkillPart(userInfo);
        string traitPart = BuildQuickTraitPart();
        bool onSkillTreeSurface = surface == PrepSurface.PassiveSkillTab ||
                                  surface == PrepSurface.ActiveSkillTab ||
                                  (surface == PrepSurface.Generation && HasVisibleSkillTreeNodes());
        string jumpHint = onSkillTreeSurface
            ? GameLocale.Msg("prep_passive_hint_on_tab")
            : (surface == PrepSurface.EquipmentTree
                ? GameLocale.Msg("prep_passive_hint_exit_equip")
                : GameLocale.Msg("prep_passive_hint_jump_available"));

        return GameLocale.FmtMsg("prep_passive_quick_summary_fmt", new
        {
            sp,
            passivePart,
            unlockablePart,
            activeSkillPart,
            traitPart,
            jumpHint
        });
    }

    private static string BuildQuickActiveSkillPart(UserInfo? userInfo)
    {
        Skill? activeSkill = null;
        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw != null && raw.playerSkillIndex > 0)
            {
                var candidate = SkillDao.GetActiveSkillInfo(new Il2CppSystem.Nullable<int>(raw.playerSkillIndex));
                if (BattleHandler.IsValidActiveSkill(candidate))
                    activeSkill = candidate;
            }
            else if (raw == null)
            {
                var p = FocusNavigator.GetCachedPlayerInfo();
                if (p != null && BattleHandler.IsValidActiveSkill(p.playerSkill))
                    activeSkill = p.playerSkill;
            }
        }
        catch { }

        if (activeSkill == null && userInfo != null)
        {
            try
            {
                if (userInfo.latestEquipedActiveSkill != null &&
                    Il2CppNullableHelper.TryGetInt(userInfo.latestEquipedActiveSkill, out int eqId) &&
                    eqId > 0)
                {
                    var candidate = SkillDao.GetActiveSkillInfo(new Il2CppSystem.Nullable<int>(eqId));
                    if (BattleHandler.IsValidActiveSkill(candidate))
                        activeSkill = candidate;
                }
            }
            catch { }
        }

        if (activeSkill != null)
        {
            string sName = RichTextCleaner.StripAllTags(activeSkill.Name);
            string sDesc = FocusNavigator.FormatSkillDescription(activeSkill);
            string cdPart = activeSkill.cooldown > 0
                ? GameLocale.FmtMsg("skill_cd_fmt", new { cdLabel = GameLocale.CleanStatLabel(c => c.SkillCooldownString, "cooldown_label"), cd = activeSkill.cooldown })
                : string.Empty;
            string skillText = GameLocale.FmtMsg("active_skill_fmt", new { name = sName, cd = cdPart, desc = sDesc });
            return GameLocale.FmtMsg("prep_passive_active_skill_part_fmt", new { skill = skillText });
        }

        try
        {
            var mainSkill = UnityEngine.Object.FindObjectOfType<MaintenanceMainSkillInfo>();
            if (mainSkill != null && mainSkill.gameObject.activeInHierarchy)
            {
                string sk = RichTextCleaner.Clean(mainSkill.currentSkillNameText?.text);
                if (!string.IsNullOrWhiteSpace(sk))
                {
                    string cd = RichTextCleaner.Clean(mainSkill.currentSkillCooldownText?.text);
                    string formatted = string.IsNullOrWhiteSpace(cd) ? sk : $"{sk} {cd}";
                    return GameLocale.FmtMsg("prep_passive_active_skill_part_fmt", new { skill = formatted });
                }
            }
        }
        catch { }

        return GameLocale.Msg("prep_passive_active_skill_none_part");
    }

    private static string BuildQuickTraitPart()
    {
        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw != null && raw.portraitIndex != null &&
                Il2CppNullableHelper.TryGetInt(raw.portraitIndex, out int pIdx) && pIdx > 0)
            {
                EnsurePortraitMetaCached(pIdx);
                if (_portraitAbilityByIndexCache.TryGetValue(pIdx, out string? cachedAb) && !string.IsNullOrWhiteSpace(cachedAb))
                    return GameLocale.FmtMsg("prep_passive_trait_part_fmt", new { trait = cachedAb });
            }
            else if (raw == null)
            {
                var p = FocusNavigator.GetCachedPlayerInfo();
                string ab = RichTextCleaner.StripAllTags(p?.portrait?.abilityText);
                if (!string.IsNullOrWhiteSpace(ab))
                    return GameLocale.FmtMsg("prep_passive_trait_part_fmt", new { trait = ab });
            }
        }
        catch { }

        try
        {
            var gen = UnityEngine.Object.FindObjectOfType<GenerationCharacterSelection>();
            if (gen != null && gen.gameObject.activeInHierarchy)
            {
                string ab = RichTextCleaner.Clean(gen.characterAbility?.text);
                if (!string.IsNullOrWhiteSpace(ab))
                    return GameLocale.FmtMsg("prep_passive_trait_part_fmt", new { trait = ab });
            }
        }
        catch { }

        return string.Empty;
    }

    private void ReportPassiveSkillSummaryHotkey(PrepSurface surface)
    {
        _host.Speak(BuildPassiveQuickSummaryText(surface), interrupt: true, channel: "focus");
    }

    private void JumpToPassiveSkillTreeHotkey(PrepSurface surface)
    {
        if (surface == PrepSurface.PassiveSkillTab)
        {
            JumpOrReportPassiveSkills();
            return;
        }

        if (surface == PrepSurface.ActiveSkillTab)
        {
            var swBtn = FindVisibleSwitchLayerButton();
            if (swBtn != null)
            {
                _treeZoneMode = PrepTreeZoneMode.All;
                swBtn.onClick?.Invoke();
                _host.Speak(GameLocale.Msg("prep_jump_passive_tree_switching"), interrupt: true, channel: "focus");
                _navigator.ScheduleRescan(180, FocusKind.PassiveSkill);
                return;
            }
            JumpOrReportPassiveSkills();
            return;
        }

        if (surface == PrepSurface.EquipmentTree)
        {
            if (TryCloseEquipmentTreeBack())
            {
                _host.Speak(GameLocale.Msg("prep_jump_passive_close_equip_done"), interrupt: true, channel: "focus");
                return;
            }
            _host.Speak(GameLocale.Msg("prep_tab_close_popup_first"), interrupt: true, channel: "focus");
            return;
        }

        if (surface == PrepSurface.Generation)
        {
            if (HasVisibleSkillTreeNodes())
            {
                JumpOrReportPassiveSkills();
                return;
            }

            string summary = BuildPassiveQuickSummaryText(surface);
            var gs = UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>();
            if (gs != null && gs.gameObject.activeInHierarchy)
            {
                string stepName = gs.currentLayer switch
                {
                    GenerationLayerSwitcher.GenerationLayer.CharacterSelect => GameLocale.Msg("prep_gen_step_char"),
                    GenerationLayerSwitcher.GenerationLayer.Deck => GameLocale.Msg("prep_gen_step_deck"),
                    GenerationLayerSwitcher.GenerationLayer.Skill => GameLocale.Msg("prep_gen_step_skill"),
                    GenerationLayerSwitcher.GenerationLayer.Main => GameLocale.Msg("prep_gen_step_main"),
                    _ => gs.currentLayer.ToString()
                };
                string guideKey = gs.currentLayer == GenerationLayerSwitcher.GenerationLayer.Main
                    ? "prep_jump_passive_gen_prev_fmt"
                    : "prep_jump_passive_gen_next_fmt";
                _host.Speak(GameLocale.FmtMsg(guideKey, new { step = stepName, summary }), interrupt: true, channel: "focus");
                return;
            }

            _host.Speak(GameLocale.FmtMsg("prep_jump_passive_gen_step_fmt", new { summary }), interrupt: true, channel: "focus");
            return;
        }

        if (HasVisibleSkillTreeNodes())
        {
            JumpOrReportPassiveSkills();
            return;
        }

        var ls = FindActiveMaintenanceLayerSwitcher();
        if (ls != null && ls.layers != null && ls.buttons != null)
        {
            int count = Math.Min(ls.layers.Length, ls.buttons.Length);
            for (int i = 0; i < count; i++)
            {
                var layer = ls.layers[i];
                var btn = ls.buttons[i];
                if (layer == null || btn == null)
                    continue;
                if (layer.GetComponentInChildren<SkillTree>(true) != null ||
                    layer.GetComponentInChildren<PassiveSkillNodeObject>(true) != null ||
                    layer.GetComponentInChildren<SkillNodeObject>(true) != null)
                {
                    if (i == ls.currentLayer)
                    {
                        JumpOrReportPassiveSkills();
                        return;
                    }
                    if (!btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform) || !btn.IsInteractable())
                        continue;
                    _treeZoneMode = PrepTreeZoneMode.All;
                    _pendingAutoPassiveTabUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
                    btn.onClick?.Invoke();
                    _host.Speak(GameLocale.Msg("prep_jump_passive_tree_switching"), interrupt: true, channel: "focus");
                    _navigator.ScheduleRescan(200, FocusKind.PassiveSkill);
                    return;
                }
            }
        }

        _host.Speak(GameLocale.Msg("prep_jump_passive_tab_missing"), interrupt: true, channel: "focus");
    }

    private static Button? FindVisibleSwitchLayerButton()
    {
        var switches = UnityEngine.Object.FindObjectsOfType<SwitchLayer>();
        if (switches == null) return null;
        foreach (var sw in switches)
        {
            if (sw == null || !sw.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(sw.transform))
                continue;
            var btn = sw.button ?? sw.GetComponent<Button>() ?? sw.GetComponentInChildren<Button>(true);
            if (btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable())
                return btn;
        }
        return null;
    }

    private bool TryCloseEquipmentTreeBack()
    {
        var goBacks = UnityEngine.Object.FindObjectsOfType<GoBack>();
        if (goBacks != null)
        {
            foreach (var gb in goBacks)
            {
                if (gb == null || !gb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(gb.transform))
                    continue;
                if (gb.thisButton != null && gb.thisButton.IsInteractable())
                {
                    _treeZoneMode = PrepTreeZoneMode.All;
                    gb.thisButton.onClick?.Invoke();
                    _navigator.ScheduleRescan(200);
                    return true;
                }
            }
        }
        try
        {
            _treeZoneMode = PrepTreeZoneMode.All;
            GoBack.Back(true);
            _navigator.ScheduleRescan(200);
            return true;
        }
        catch { }
        return false;
    }

    private void HandleCycleZoneHotkey(PrepSurface surface)
    {
        if (surface == PrepSurface.DeckTab)
            _deckZoneMode = (PrepDeckZoneMode)(((int)_deckZoneMode + 1) % 4);
        else if (surface == PrepSurface.Generation)
            _genZoneMode = (PrepGenZoneMode)(((int)_genZoneMode + 1) % 3);
        else
            _treeZoneMode = (PrepTreeZoneMode)(((int)_treeZoneMode + 1) % 4);

        var items = _navigator.RefreshItems(keepCurrent: false);
        int count = _lastFilteredRealCount > 0 ? _lastFilteredRealCount : (items.Count > 1 ? items.Count : _lastFilteredRealCount);
        string modeLabel = GetCurrentZoneModeLabel(surface);
        _host.Speak(GameLocale.FmtMsg("prep_zone_switched_fmt", new { mode = modeLabel, count }), interrupt: true, channel: "focus");
    }

    private string GetCurrentZoneModeLabel(PrepSurface surface)
    {
        if (surface == PrepSurface.DeckTab)
        {
            return _deckZoneMode switch
            {
                PrepDeckZoneMode.BagOnly => GameLocale.Msg("prep_zone_deck_bag"),
                PrepDeckZoneMode.ActiveOnly => GameLocale.Msg("prep_zone_deck_active"),
                PrepDeckZoneMode.ToolsOnly => GameLocale.Msg("prep_zone_deck_tools"),
                _ => GameLocale.Msg("prep_zone_deck_all")
            };
        }

        if (surface == PrepSurface.Generation)
        {
            return _genZoneMode switch
            {
                PrepGenZoneMode.AllWithChrome => GameLocale.Msg("prep_zone_gen_all"),
                PrepGenZoneMode.NavOnly => GameLocale.Msg("prep_zone_gen_nav"),
                _ => GameLocale.Msg("prep_zone_gen_content")
            };
        }

        return _treeZoneMode switch
        {
            PrepTreeZoneMode.ActionableOnly => GameLocale.Msg("prep_zone_tree_actionable"),
            PrepTreeZoneMode.OwnedOnly => GameLocale.Msg("prep_zone_tree_owned"),
            PrepTreeZoneMode.ToolsOnly => GameLocale.Msg("prep_zone_tree_tools"),
            _ => GameLocale.Msg("prep_zone_tree_all")
        };
    }

    private void HandleFindUnlockableHotkey(PrepSurface surface)
    {
        switch (surface)
        {
            case PrepSurface.PassiveSkillTab:
                if (IsCurrentFocusActiveSkillNode())
                    JumpOrReportActiveSkills();
                else
                    JumpOrReportPassiveSkills();
                return;
            case PrepSurface.ActiveSkillTab:
                JumpOrReportActiveSkills();
                return;
            case PrepSurface.EquipmentTree:
                JumpOrReportEquipmentTree();
                return;
            case PrepSurface.EquipOverviewTab:
                JumpOrReportEquipOverview(reportOnlyIfAllOk: true);
                return;
            case PrepSurface.MaintOverviewTab:
                ReportMaintenanceMainOverview();
                return;
            case PrepSurface.DeckTab:
                JumpOrReportDeckStatus();
                return;
            case PrepSurface.Generation:
                if (HasVisibleSkillTreeNodes())
                {
                    if (IsCurrentFocusActiveSkillNode())
                        JumpOrReportActiveSkills();
                    else
                        JumpOrReportPassiveSkills();
                }
                else
                {
                    JumpOrReportGenerationStep();
                }
                return;
        }
    }

    private void JumpOrReportPassiveSkills()
    {
        var nodes = GetCachedPassiveNodesInScene();
        var unlockedSkills = GetUnlockedSkillIds();
        var runUnlockedPassives = GetCurrentRunUnlockedPassiveIds();
        var prereqReady = new List<(GameObject Go, float Y, float X, int Sp)>();
        int prereqLockedCount = 0;
        int shopLockedCount = 0;
        if (nodes != null)
        {
            foreach (var n in nodes)
            {
                if (n == null || !n.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(n.transform))
                    continue;
                if (IsPassiveNodeActivated(n, runUnlockedPassives)) continue;
                var btn = n.skillButton;
                if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform))
                    continue;
                if (n.isLocked)
                {
                    shopLockedCount++;
                    continue;
                }
                if (!IsSkillPrereqMet(GetCachedPassiveAdjIds(n.skillData, n.skillID), n.skillID, unlockedSkills))
                {
                    prereqLockedCount++;
                    continue;
                }
                Vector3 pos = btn.transform.position;
                prereqReady.Add((btn.gameObject, pos.y, pos.x, n.currentSkillPoint));
            }
        }

        prereqReady.Sort((a, b) =>
        {
            int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
            return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
        });

        int sp = prereqReady.Count > 0 ? Math.Max(0, prereqReady[0].Sp) : Math.Max(0, GetAvailableSkillPointsStatic());
        if (sp > 0 && prereqReady.Count > 0)
        {
            int idx = PickNextCycleIndex(prereqReady.Select(p => p.Go.GetInstanceID()).ToList());
            int targetId = prereqReady[idx].Go.GetInstanceID();
            EnsureIdVisibleInPrepFilter(targetId);
            int total = prereqReady.Count;
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => GameLocale.FmtMsg("prep_unlock_passive_jump_fmt", new { sp, count = total, idx = idx + 1, item = entry.Label }));
            return;
        }

        string activeHint = BuildCrossTabActiveSkillHint(sp);
        if (sp <= 0 && prereqReady.Count > 0)
        {
            int idx = PickNextCycleIndex(prereqReady.Select(p => p.Go.GetInstanceID()).ToList());
            int targetId = prereqReady[idx].Go.GetInstanceID();
            EnsureIdVisibleInPrepFilter(targetId);
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => $"{GameLocale.FmtMsg("prep_unlock_passive_no_sp_prereq_fmt", new { canCount = prereqReady.Count, prereqLocked = prereqLockedCount, activeHint })} {entry.Label}");
            return;
        }

        if (prereqLockedCount > 0 || shopLockedCount > 0)
            _host.Speak(GameLocale.FmtMsg("prep_unlock_passive_all_blocked_fmt", new { sp, prereqLocked = prereqLockedCount, shopLocked = shopLockedCount, activeHint }), interrupt: true, channel: "focus");
        else
            _host.Speak(GameLocale.FmtMsg("prep_unlock_passive_none_fmt", new { activeHint }), interrupt: true, channel: "focus");
    }

    private void JumpOrReportActiveSkills()
    {
        int availSp = Math.Max(0, GetAvailableSkillPointsStatic());
        int? equippedIdx = null;
        Il2CppSystem.Collections.Generic.List<int>? unlockedList = null;
        try
        {
            var u = UserInfoDao.GetUserInfo();
            if (u.latestEquipedActiveSkill != null && Il2CppNullableHelper.TryGetInt(u.latestEquipedActiveSkill, out int eqId) && eqId > 0)
                equippedIdx = eqId;
            unlockedList = u.latestActiveSkillList;
        }
        catch { }

        var unlockedSkillIds = GetUnlockedSkillIds();
        var unlockable = new List<(GameObject Go, float Y, float X)>();
        var equippable = new List<(GameObject Go, float Y, float X)>();
        int prereqLockedCount = 0;
        int shopLockedCount = 0;
        var nodes = UnityEngine.Object.FindObjectsOfType<SkillNodeObject>();
        if (nodes != null)
        {
            foreach (var n in nodes)
            {
                if (n == null || n.skillID <= 0 || !n.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(n.transform))
                    continue;
                var btn = n.skillButton;
                if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform) || !btn.IsInteractable())
                    continue;
                Skill? sk = n.skillData ?? n._skillData;
                if (sk != null && !BattleHandler.IsValidActiveSkill(sk))
                    continue;

                bool isEquipped = equippedIdx.HasValue && equippedIdx.Value == n.skillID;
                if (isEquipped) continue;

                if (n.isLocked)
                {
                    shopLockedCount++;
                    continue;
                }

                bool isUnlocked = (unlockedList != null && unlockedList.Contains(n.skillID)) || unlockedSkillIds.Contains(n.skillID);
                if (isUnlocked)
                {
                    Vector3 posEq = btn.transform.position;
                    equippable.Add((btn.gameObject, posEq.y, posEq.x));
                    continue;
                }

                if (!IsSkillPrereqMet(sk?.adjacentNodeList, n.skillID, unlockedSkillIds))
                {
                    prereqLockedCount++;
                    continue;
                }

                if (availSp > 0)
                {
                    Vector3 posUnl = btn.transform.position;
                    unlockable.Add((btn.gameObject, posUnl.y, posUnl.x));
                }
            }
        }

        static int CmpPos((GameObject Go, float Y, float X) a, (GameObject Go, float Y, float X) b)
        {
            int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
            return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
        }
        unlockable.Sort(CmpPos);
        equippable.Sort(CmpPos);

        var targets = new List<GameObject>(unlockable.Count + equippable.Count);
        foreach (var item in unlockable) targets.Add(item.Go);
        foreach (var item in equippable) targets.Add(item.Go);

        if (targets.Count > 0)
        {
            int idx = PickNextCycleIndex(targets.Select(g => g.GetInstanceID()).ToList());
            int targetId = targets[idx].GetInstanceID();
            EnsureIdVisibleInPrepFilter(targetId);
            int total = targets.Count;
            int uCnt = unlockable.Count;
            int eqCnt = equippable.Count;
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => GameLocale.FmtMsg("prep_unlock_active_jump_fmt", new { sp = availSp, unlockable = uCnt, equippable = eqCnt, idx = idx + 1, total, item = entry.Label }));
            return;
        }

        string passiveHint = BuildCrossTabPassiveSkillHint(availSp);
        if (prereqLockedCount > 0 || shopLockedCount > 0)
            _host.Speak(GameLocale.FmtMsg("prep_unlock_active_none_prereq_fmt", new { sp = availSp, prereqLocked = prereqLockedCount, shopLocked = shopLockedCount, passiveHint }), interrupt: true, channel: "focus");
        else
            _host.Speak(GameLocale.FmtMsg("prep_unlock_active_none_fmt", new { sp = availSp, passiveHint }), interrupt: true, channel: "focus");
    }

    private string BuildCrossTabActiveSkillHint(int availSp)
    {
        try
        {
            var ls = FindActiveMaintenanceLayerSwitcher();
            var st = ls == null ? UnityEngine.Object.FindObjectOfType<SkillTree>() : null;
            var activeNodes = ls != null
                ? ls.GetComponentsInChildren<SkillNodeObject>(true)
                : (st != null ? st.GetComponentsInChildren<SkillNodeObject>(true) : null);
            if (activeNodes == null || activeNodes.Length == 0) return string.Empty;

            int? equippedIdx = null;
            Il2CppSystem.Collections.Generic.List<int>? unlockedList = null;
            var u = UserInfoDao.GetUserInfo();
            if (u.latestEquipedActiveSkill != null && Il2CppNullableHelper.TryGetInt(u.latestEquipedActiveSkill, out int eqId) && eqId > 0)
                equippedIdx = eqId;
            unlockedList = u.latestActiveSkillList;

            var unlockedSkillIds = GetUnlockedSkillIds();
            int unlockable = 0;
            int equippable = 0;
            foreach (var n in activeNodes)
            {
                if (n == null || n.skillID <= 0 || n.isLocked) continue;
                Skill? sk = n.skillData ?? n._skillData;
                if (sk != null && !BattleHandler.IsValidActiveSkill(sk)) continue;
                bool isEquipped = equippedIdx.HasValue && equippedIdx.Value == n.skillID;
                if (isEquipped) continue;
                if ((unlockedList != null && unlockedList.Contains(n.skillID)) || unlockedSkillIds.Contains(n.skillID))
                    equippable++;
                else if (availSp > 0 && IsSkillPrereqMet(sk?.adjacentNodeList, n.skillID, unlockedSkillIds))
                    unlockable++;
            }

            if (unlockable > 0 || equippable > 0)
                return GameLocale.FmtMsg("prep_unlock_active_hint_fmt", new { unlockable, equippable });
        }
        catch { }
        return string.Empty;
    }

    private string BuildCrossTabPassiveSkillHint(int availSp)
    {
        if (availSp <= 0) return string.Empty;
        try
        {
            var ls = FindActiveMaintenanceLayerSwitcher();
            var st = ls == null ? UnityEngine.Object.FindObjectOfType<SkillTree>() : null;
            var passiveNodes = ls != null
                ? ls.GetComponentsInChildren<PassiveSkillNodeObject>(true)
                : (st != null ? st.GetComponentsInChildren<PassiveSkillNodeObject>(true) : null);
            if (passiveNodes == null || passiveNodes.Length == 0) return string.Empty;

            var unlockedSkillIds = GetUnlockedSkillIds();
            var runUnlockedPassives = GetCurrentRunUnlockedPassiveIds();
            int count = 0;
            foreach (var n in passiveNodes)
            {
                if (n == null || n.isLocked || IsPassiveNodeActivated(n, runUnlockedPassives)) continue;
                if (IsSkillPrereqMet(GetCachedPassiveAdjIds(n.skillData, n.skillID), n.skillID, unlockedSkillIds))
                    count++;
            }
            if (count > 0)
                return GameLocale.FmtMsg("prep_unlock_passive_hint_fmt", new { count });
        }
        catch { }
        return string.Empty;
    }

    private void JumpOrReportEquipmentTree()
    {
        var nodes = UnityEngine.Object.FindObjectsOfType<EquipmentObject>();
        var treeEquippedIds = new HashSet<int>();
        if (nodes != null)
        {
            foreach (var n in nodes)
            {
                if (n != null && n.markImage != null && n.markImage.activeInHierarchy)
                {
                    Equipment? eqMark = n.equipmentData ?? n._equipmentData;
                    int eqMarkId = eqMark != null && eqMark.Index > 0 ? eqMark.Index : n.equipmentId;
                    if (eqMarkId > 0) treeEquippedIds.Add(eqMarkId);
                }
            }
        }

        bool hasPlayer = TryGetFastEquipmentContext(out int playerGold, out int? dedicatedPartIdx, out var ownedIds, treeEquippedIds);
        var buyable = new List<(GameObject Go, float Y, float X)>();
        var owned = new List<(GameObject Go, float Y, float X)>();
        int needGold = 0;
        int prereqLocked = 0;
        int otherLocked = 0;

        if (nodes != null)
        {
            foreach (var n in nodes)
            {
                if (n == null || !n.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(n.transform))
                    continue;
                if (n.equipmentData == null && n.equipmentId <= 0)
                    continue;
                var btn = n.equipmentButton;
                if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform) || !btn.IsInteractable())
                    continue;
                bool equipped = n.markImage != null && n.markImage.activeInHierarchy;
                if (equipped) continue;

                Equipment? eq = n.equipmentData ?? n._equipmentData;
                if (n.isLocked)
                {
                    otherLocked++;
                    continue;
                }

                bool dedicatedBlocked = eq != null && dedicatedPartIdx.HasValue && dedicatedPartIdx.Value == (int)eq.partEnum;
                int eqId = eq != null && eq.Index > 0 ? eq.Index : n.equipmentId;
                bool isOwned = eqId > 0 && ownedIds.Contains(eqId);

                if (dedicatedBlocked)
                {
                    otherLocked++;
                    continue;
                }

                Vector3 pos = btn.transform.position;
                if (isOwned)
                {
                    owned.Add((btn.gameObject, pos.y, pos.x));
                    continue;
                }

                string costStr = n.costPanel != null && n.costPanel.activeInHierarchy
                    ? RichTextCleaner.Clean(n.costText?.text)
                    : string.Empty;
                int eqCost = eq != null
                    ? eq.cost
                    : (!string.IsNullOrWhiteSpace(costStr) && TryParseLastInt(costStr, out int parsedCost) ? parsedCost : 0);

                if (!IsEquipmentPrereqMet(eq, eqCost, ownedIds, out bool hasParents, out _))
                {
                    if (hasParents) prereqLocked++;
                    else otherLocked++;
                    continue;
                }

                if (eqCost <= 0 || !hasPlayer || playerGold >= eqCost)
                    buyable.Add((btn.gameObject, pos.y, pos.x));
                else
                    needGold++;
            }
        }

        static int CmpPos((GameObject Go, float Y, float X) a, (GameObject Go, float Y, float X) b)
        {
            int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
            return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
        }
        buyable.Sort(CmpPos);
        owned.Sort(CmpPos);

        var targets = new List<GameObject>(buyable.Count + owned.Count);
        foreach (var x in buyable) targets.Add(x.Go);
        foreach (var x in owned) targets.Add(x.Go);

        string needGoldPart = needGold > 0
            ? GameLocale.FmtMsg("prep_equip_tree_need_gold_part_fmt", new { needGold })
            : string.Empty;

        if (targets.Count > 0)
        {
            int idx = PickNextCycleIndex(targets.Select(g => g.GetInstanceID()).ToList());
            int targetId = targets[idx].GetInstanceID();
            EnsureIdVisibleInPrepFilter(targetId);
            int total = targets.Count;
            int bCnt = buyable.Count;
            int oCnt = owned.Count;
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => GameLocale.FmtMsg("prep_equip_tree_jump_fmt", new { gold = playerGold, buyable = bCnt, owned = oCnt, needGoldPart, idx = idx + 1, total, item = entry.Label }));
            return;
        }

        string blockedPart = (prereqLocked > 0 || otherLocked > 0)
            ? GameLocale.FmtMsg("prep_equip_tree_blocked_part_fmt", new { prereqLocked, otherLocked })
            : string.Empty;
        if (!string.IsNullOrEmpty(blockedPart))
            _host.Speak(GameLocale.FmtMsg("prep_equip_tree_none_detail_fmt", new { gold = playerGold, needGoldPart, blockedPart }), interrupt: true, channel: "focus");
        else
            _host.Speak(GameLocale.FmtMsg("prep_equip_tree_none_fmt", new { gold = playerGold, needGoldPart }), interrupt: true, channel: "focus");
    }

    private void JumpOrReportEquipOverview(bool reportOnlyIfAllOk)
    {
        PlayerRawInfo? raw = null;
        try { raw = FocusNavigator.GetCachedPlayerRawInfo(); } catch { }
        PlayerInfo? p = raw == null ? FocusNavigator.GetCachedPlayerInfo() : null;
        int gold = raw?.gold ?? p?.gold ?? 0;

        var slots = UnityEngine.Object.FindObjectsOfType<MaintenanceCurrentEquipmentButton>();
        var list = new List<(int PartOrder, GameObject Go, bool Empty, bool Unchecked)>();
        if (slots != null)
        {
            foreach (var s in slots)
            {
                if (s == null || !s.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(s.transform))
                    continue;
                var btn = s.button ?? s.GetComponent<Button>();
                if (btn == null || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                    continue;
                bool hasEq = false;
                try
                {
                    if (raw?.equipedEquipment != null)
                    {
                        int partIdx = (int)s.equipmentPart;
                        if (partIdx >= 0 && partIdx < raw.equipedEquipment.Length &&
                            Il2CppNullableHelper.TryGetInt(raw.equipedEquipment[partIdx], out int eqIdx) &&
                            eqIdx > 0)
                            hasEq = true;
                    }
                    else if (p?.equipmentStatusDict != null && p.equipmentStatusDict.ContainsKey(s.equipmentPart))
                        hasEq = p.equipmentStatusDict[s.equipmentPart] != null && !string.IsNullOrWhiteSpace(p.equipmentStatusDict[s.equipmentPart].Name);
                }
                catch { }
                bool uncheckedMark = s.uncheckedMark != null && s.uncheckedMark.activeInHierarchy;
                list.Add(((int)s.equipmentPart, btn.gameObject, !hasEq, uncheckedMark));
            }
        }

        list.Sort((a, b) => a.PartOrder.CompareTo(b.PartOrder));
        int emptyCnt = list.Count(x => x.Empty);
        int uncheckedCnt = list.Count(x => x.Unchecked);
        var targets = list.Where(x => x.Empty || x.Unchecked).Select(x => x.Go.GetInstanceID()).ToList();

        if (targets.Count > 0)
        {
            int idx = PickNextCycleIndex(targets);
            int targetId = targets[idx];
            EnsureIdVisibleInTreeFilter(targetId);
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => GameLocale.FmtMsg("prep_equip_overview_jump_fmt", new { gold, empty = emptyCnt, @unchecked = uncheckedCnt, item = entry.Label }));
            return;
        }

        if (reportOnlyIfAllOk)
            _host.Speak(GameLocale.FmtMsg("prep_equip_overview_all_ok_fmt", new { gold }), interrupt: true, channel: "focus");
    }

    private void ReportMaintenanceMainOverview()
    {
        int sp = Math.Max(0, GetAvailableSkillPointsStatic());
        int gold = 0;
        try { gold = FocusNavigator.GetCachedPlayerRawInfo()?.gold ?? 0; } catch { }

        var noticeParts = new List<string>();
        var main = UnityEngine.Object.FindObjectOfType<MaintenanceMainLayer>();
        if (main != null)
        {
            if (main.skillNotice != null && main.skillNotice.activeInHierarchy)
                noticeParts.Add(GameLocale.Msg("prep_maint_notice_skill"));
            if (main.equipNotice != null && main.equipNotice.activeInHierarchy)
                noticeParts.Add(GameLocale.Msg("prep_maint_notice_equip"));
        }
        string notices = noticeParts.Count > 0
            ? GameLocale.FmtMsg("prep_maint_notice_join_fmt", new { list = string.Join("、", noticeParts) })
            : string.Empty;

        _host.Speak(GameLocale.FmtMsg("prep_maint_main_summary_fmt", new { sp, gold, notices }), interrupt: true, channel: "focus");
    }

    private void JumpOrReportDeckStatus()
    {
        var dm = UnityEngine.Object.FindObjectOfType<DeckManager>();
        int deckCount = 0;
        int fixedCount = 0;
        int bagCount = 0;

        var bagTargets = new List<(GameObject Go, float Y, float X)>();
        var cards = UnityEngine.Object.FindObjectsOfType<DeckCardObject>();
        if (cards != null)
        {
            foreach (var dco in cards)
            {
                if (dco == null || !dco.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(dco.transform))
                    continue;
                int qty = 1;
                if (TryParseLastInt(RichTextCleaner.Clean(dco.cardCount_bar?.text), out int parsedQty) && parsedQty > 0)
                    qty = parsedQty;

                var cardListOwner = dco.GetComponentInParent<DragDropList_Card>();
                if (cardListOwner != null)
                {
                    bagCount += qty;
                    Vector3 pos = dco.transform.position;
                    bagTargets.Add((dco.gameObject, pos.y, pos.x));
                    continue;
                }

                var barListOwner = dco.GetComponentInParent<DragDropList_Bar>();
                if (barListOwner != null)
                {
                    if (dco.cardData != null && dco.cardData.isFixedInDeck)
                        fixedCount += qty;
                    deckCount += qty;
                }
            }
        }

        if (dm != null)
        {
            try
            {
                if (dm.deckCardList != null)
                    deckCount = Math.Max(deckCount, dm.deckCardList.GetCardCount());
                if (dm.bagCardList != null)
                    bagCount = Math.Max(bagCount, dm.bagCardList.GetCardCount());
                if (dm.fixedCardList != null)
                    fixedCount = Math.Max(fixedCount, dm.fixedCardList.GetCardCount());
            }
            catch { }
        }

        bagTargets.Sort((a, b) =>
        {
            int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
            return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
        });

        if (deckCount < 15 && bagTargets.Count > 0)
        {
            int diff = 15 - deckCount;
            int idx = PickNextCycleIndex(bagTargets.Select(x => x.Go.GetInstanceID()).ToList());
            int targetId = bagTargets[idx].Go.GetInstanceID();
            EnsureIdVisibleInDeckFilter(targetId);
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => GameLocale.FmtMsg("prep_deck_need_min_fmt", new { deck = deckCount, diff, item = entry.Label }));
            return;
        }

        _host.Speak(GameLocale.FmtMsg("prep_deck_ready_fmt", new { deck = deckCount, @fixed = fixedCount, bag = bagCount }), interrupt: true, channel: "focus");
    }

    private void JumpOrReportGenerationStep()
    {
        var portraits = UnityEngine.Object.FindObjectsOfType<GenerationPortraitObject>();
        var unlockedPortraits = new List<(GameObject Go, float Y, float X, bool Selected)>();
        if (portraits != null)
        {
            foreach (var po in portraits)
            {
                if (po == null || !po.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(po.transform))
                    continue;
                var btn = po.portraitButton ?? po.GetComponentInChildren<Button>(true);
                if (btn == null || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                    continue;
                Portrait? data = po.portraitData;
                if (data != null && !data.isUnlocked)
                {
                    bool unlocked = false;
                    try { unlocked = PortraitDao.GetUnlockedPortrait(data.Index); } catch { }
                    if (!unlocked) continue;
                }
                Vector3 pos = btn.transform.position;
                bool sel = po.selectedEffect != null && po.selectedEffect.activeInHierarchy;
                unlockedPortraits.Add((btn.gameObject, pos.y, pos.x, sel));
            }
        }

        if (unlockedPortraits.Count > 0)
        {
            unlockedPortraits.Sort((a, b) =>
            {
                int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
                return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
            });
            int idx = PickNextCycleIndex(unlockedPortraits.Select(x => x.Go.GetInstanceID()).ToList());
            int targetId = unlockedPortraits[idx].Go.GetInstanceID();
            EnsureIdVisibleInGenFilter(targetId);
            int unlockedCnt = unlockedPortraits.Count;
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => GameLocale.FmtMsg("prep_gen_portrait_fmt", new { unlocked = unlockedCnt, item = entry.Label }));
            return;
        }

        var startEquips = UnityEngine.Object.FindObjectsOfType<StartingEquipmentButton>();
        if (startEquips != null && startEquips.Length > 0)
        {
            var visibleSlots = new List<(int PartOrder, GameObject Go, bool Interactable, bool Empty)>();
            foreach (var sb in startEquips)
            {
                if (sb == null || !sb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(sb.transform))
                    continue;
                var btn = sb.GetComponent<Button>() ?? sb.GetComponentInChildren<Button>(true);
                bool locked = sb.lockObject != null && sb.lockObject.activeInHierarchy;
                bool interactable = !locked && btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable();
                bool empty = interactable && (sb.targetData == null || string.IsNullOrWhiteSpace(sb.targetData.Name));
                if (btn != null)
                    visibleSlots.Add(((int)sb.GetEquipmentPart(), btn.gameObject, interactable, empty));
            }

            if (visibleSlots.Count > 0)
            {
                visibleSlots.Sort((a, b) => a.PartOrder.CompareTo(b.PartOrder));
                int unlockedCnt = visibleSlots.Count(x => x.Interactable);
                var emptyTargets = visibleSlots.Where(x => x.Empty).Select(x => x.Go.GetInstanceID()).ToList();
                if (emptyTargets.Count > 0)
                {
                    int idx = PickNextCycleIndex(emptyTargets);
                    int targetId = emptyTargets[idx];
                    EnsureIdVisibleInGenFilter(targetId);
                    _navigator.FocusElementByInstanceId(
                        targetId,
                        entry => GameLocale.FmtMsg("prep_start_equip_jump_fmt", new { empty = emptyTargets.Count, unlocked = unlockedCnt, item = entry.Label }));
                }
                else
                {
                    _host.Speak(GameLocale.Msg("prep_start_equip_none"), interrupt: true, channel: "focus");
                }
                return;
            }
        }

        var genDeck = UnityEngine.Object.FindObjectOfType<GenerationDeckLayer>();
        if (genDeck != null && genDeck.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(genDeck.transform))
        {
            string name = RichTextCleaner.Clean(genDeck.deckName?.text);
            bool unlocked = genDeck.selectButton != null && genDeck.selectButton.IsInteractable();
            string state = unlocked ? GameLocale.Msg("unlocked_label") : GameLocale.Msg("option_disabled_tag");
            _host.Speak(GameLocale.FmtMsg("prep_gen_deck_status_fmt", new { name, state }), interrupt: true, channel: "focus");
            return;
        }

        string summary = BuildMaintenanceOrGenerationSummary();
        if (!string.IsNullOrWhiteSpace(summary))
            _host.Speak(summary, interrupt: true, channel: "focus");
    }

    private void HandleSwitchTabOrStepHotkey(PrepSurface surface, int delta)
    {
        if (surface == PrepSurface.EquipmentTree)
        {
            _host.Speak(GameLocale.Msg("prep_tab_close_popup_first"), interrupt: true, channel: "focus");
            return;
        }

        if (surface == PrepSurface.Generation)
        {
            var gs = UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>();
            if (gs == null || !gs.gameObject.activeInHierarchy)
            {
                _host.Speak(GameLocale.Msg("prep_no_other_tab"), interrupt: true, channel: "focus");
                return;
            }

            if (delta < 0)
            {
                if (gs.prevButton != null && gs.prevButton.gameObject.activeInHierarchy &&
                    FocusNavigator.IsStrictlyVisible(gs.prevButton.transform) && gs.prevButton.IsInteractable())
                {
                    gs.prevButton.onClick?.Invoke();
                    return;
                }
                _host.Speak(GameLocale.Msg("prep_step_prev_denied"), interrupt: true, channel: "focus");
                return;
            }
            else
            {
                if (gs.nextButton != null && gs.nextButton.gameObject.activeInHierarchy &&
                    FocusNavigator.IsStrictlyVisible(gs.nextButton.transform) && gs.nextButton.IsInteractable())
                {
                    gs.nextButton.onClick?.Invoke();
                    return;
                }
                if (gs.startButton != null && gs.startButton.gameObject.activeInHierarchy &&
                    FocusNavigator.IsStrictlyVisible(gs.startButton.transform) && gs.startButton.IsInteractable())
                {
                    gs.startButton.onClick?.Invoke();
                    return;
                }
                _host.Speak(GameLocale.Msg("prep_step_next_denied"), interrupt: true, channel: "focus");
                return;
            }
        }

        var ls = FindActiveMaintenanceLayerSwitcher();
        if (ls == null || ls.buttons == null || ls.buttons.Length == 0)
        {
            _host.Speak(GameLocale.Msg("prep_no_other_tab"), interrupt: true, channel: "focus");
            return;
        }

        var activeIndices = new List<int>();
        for (int i = 0; i < ls.buttons.Length; i++)
        {
            var b = ls.buttons[i];
            if (b != null && b.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(b.transform) &&
                (b.IsInteractable() || i == ls.currentLayer))
                activeIndices.Add(i);
        }

        if (activeIndices.Count <= 1)
        {
            _host.Speak(GameLocale.Msg("prep_no_other_tab"), interrupt: true, channel: "focus");
            return;
        }

        int curPos = activeIndices.IndexOf(ls.currentLayer);
        if (curPos < 0) curPos = 0;
        int nextPos = (curPos + delta + activeIndices.Count) % activeIndices.Count;
        int targetTabIdx = activeIndices[nextPos];
        ls.buttons[targetTabIdx]?.onClick?.Invoke();
    }

    private void HandleSecondaryTreeOrBackHotkey(PrepSurface surface)
    {
        if (surface == PrepSurface.EquipmentTree && TryCloseEquipmentTreeBack())
            return;

        if (surface == PrepSurface.PassiveSkillTab || surface == PrepSurface.ActiveSkillTab ||
            (surface == PrepSurface.Generation && HasVisibleSkillTreeNodes()))
        {
            var swBtn = FindVisibleSwitchLayerButton();
            if (swBtn != null)
            {
                _treeZoneMode = PrepTreeZoneMode.All;
                swBtn.onClick?.Invoke();
                _host.Speak(GameLocale.Msg("prep_switch_to_tree_done"), interrupt: true, channel: "focus");
                _navigator.ScheduleRescan(180);
                return;
            }

            if (TryToggleSkillTreeZoneFocus())
                return;
        }

        if (surface == PrepSurface.EquipOverviewTab)
        {
            var swBtn = FindVisibleSwitchLayerButton();
            if (swBtn != null)
            {
                _treeZoneMode = PrepTreeZoneMode.All;
                swBtn.onClick?.Invoke();
                _host.Speak(GameLocale.Msg("prep_switch_to_tree_done"), interrupt: true, channel: "focus");
                _navigator.ScheduleRescan(180);
                return;
            }

            var slots = UnityEngine.Object.FindObjectsOfType<MaintenanceCurrentEquipmentButton>();
            int? curId = _navigator.CurrentInstanceId;
            Button? firstValid = null;
            if (slots != null)
            {
                foreach (var s in slots)
                {
                    if (s == null || !s.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(s.transform))
                        continue;
                    var btn = s.button ?? s.GetComponent<Button>();
                    if (btn == null || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                        continue;
                    firstValid ??= btn;
                    if (curId.HasValue && btn.gameObject.GetInstanceID() == curId.Value)
                    {
                        btn.onClick?.Invoke();
                        return;
                    }
                }
            }
            if (firstValid != null)
            {
                firstValid.onClick?.Invoke();
                return;
            }
        }

        _host.Speak(GameLocale.Msg("prep_switch_layer_missing"), interrupt: true, channel: "focus");
    }

    private int PickNextCycleIndex(List<int> targetIds)
    {
        if (targetIds.Count <= 1) return 0;
        int? cur = _navigator.CurrentInstanceId;
        if (!cur.HasValue) return 0;
        int curIdx = targetIds.IndexOf(cur.Value);
        if (curIdx >= 0)
            return (curIdx + 1) % targetIds.Count;
        return 0;
    }

    private void EnsureIdVisibleInTreeFilter(int targetId)
    {
        if (!_navigator.CurrentItems.Any(x => x.InstanceId == targetId) && _treeZoneMode != PrepTreeZoneMode.All)
            _treeZoneMode = PrepTreeZoneMode.All;
    }

    private void EnsureIdVisibleInDeckFilter(int targetId)
    {
        if (!_navigator.CurrentItems.Any(x => x.InstanceId == targetId) && _deckZoneMode != PrepDeckZoneMode.All)
            _deckZoneMode = PrepDeckZoneMode.All;
    }

    private void EnsureIdVisibleInGenFilter(int targetId)
    {
        if (!_navigator.CurrentItems.Any(x => x.InstanceId == targetId) && _genZoneMode != PrepGenZoneMode.Content)
            _genZoneMode = PrepGenZoneMode.Content;
    }

    private static PrepSurface DetectPrepSurface()
    {
        if (!IsPossiblePreparationScene())
            return PrepSurface.None;
        if (_inPrepRefreshPass && _cachedPrepSurfaceReady)
            return _cachedPrepSurface;

        PrepSurface s = DetectPrepSurfaceUncached();
        if (_inPrepRefreshPass)
        {
            _cachedPrepSurface = s;
            _cachedPrepSurfaceReady = true;
            _cachedPrepContextActive = s != PrepSurface.None;
            _cachedPrepContextActiveReady = true;
        }
        return s;
    }

    private static PrepSurface DetectPrepSurfaceUncached()
    {
        var eqTree = UnityEngine.Object.FindObjectOfType<EquipmentTreeLayer>();
        if (eqTree != null && eqTree.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(eqTree.transform))
            return PrepSurface.EquipmentTree;

        var gen = UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>();
        if (gen != null && gen.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(gen.transform))
            return PrepSurface.Generation;

        var ls = FindActiveMaintenanceLayerSwitcher();
        if (ls == null)
            return PrepSurface.None;

        if (ls.layers != null && ls.currentLayer >= 0 && ls.currentLayer < ls.layers.Length)
        {
            var activeLayer = ls.layers[ls.currentLayer];
            if (activeLayer != null && activeLayer.activeInHierarchy)
            {
                if (HasVisibleComponentInLayer<DeckManager>(activeLayer))
                    return PrepSurface.DeckTab;
                if (HasVisibleComponentInLayer<PassiveSkillNodeObject>(activeLayer))
                    return PrepSurface.PassiveSkillTab;
                if (HasVisibleComponentInLayer<SkillNodeObject>(activeLayer))
                    return PrepSurface.ActiveSkillTab;
                if (HasVisibleComponentInLayer<MaintenanceCurrentEquipmentButton>(activeLayer))
                    return PrepSurface.EquipOverviewTab;
                if (ls.currentLayer == 0)
                    return PrepSurface.MaintOverviewTab;
            }
        }

        var dm = UnityEngine.Object.FindObjectOfType<DeckManager>();
        if (dm != null && dm.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(dm.transform))
            return PrepSurface.DeckTab;

        var passiveNodes = UnityEngine.Object.FindObjectsOfType<PassiveSkillNodeObject>();
        if (passiveNodes != null)
        {
            foreach (var n in passiveNodes)
            {
                if (n != null && n.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(n.transform))
                    return PrepSurface.PassiveSkillTab;
            }
        }

        var activeNodes = UnityEngine.Object.FindObjectsOfType<SkillNodeObject>();
        if (activeNodes != null)
        {
            foreach (var n in activeNodes)
            {
                if (n != null && n.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(n.transform))
                    return PrepSurface.ActiveSkillTab;
            }
        }

        var main = UnityEngine.Object.FindObjectOfType<MaintenanceMainLayer>();
        if (main != null && main.startButton != null &&
            main.startButton.gameObject.activeInHierarchy &&
            FocusNavigator.IsStrictlyVisible(main.startButton.transform) &&
            !FocusNavigator.IsHiddenBehindLayerSwitcher(main.startButton.transform))
            return PrepSurface.MaintOverviewTab;

        var slots = UnityEngine.Object.FindObjectsOfType<MaintenanceCurrentEquipmentButton>();
        if (slots != null)
        {
            foreach (var s in slots)
            {
                if (s != null && s.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(s.transform))
                    return PrepSurface.EquipOverviewTab;
            }
        }

        var st = UnityEngine.Object.FindObjectOfType<SkillTree>();
        if (st != null && st.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(st.transform))
            return PrepSurface.PassiveSkillTab;

        return ls.currentLayer switch
        {
            0 => PrepSurface.MaintOverviewTab,
            1 => PrepSurface.EquipOverviewTab,
            2 => PrepSurface.PassiveSkillTab,
            3 => PrepSurface.DeckTab,
            _ => PrepSurface.MaintOverviewTab
        };
    }

    private static GameObject? FindPrepAnchorObject(PrepSurface surface)
    {
        if (surface == PrepSurface.EquipmentTree)
            return UnityEngine.Object.FindObjectOfType<EquipmentTreeLayer>()?.gameObject;
        if (surface == PrepSurface.DeckTab)
            return UnityEngine.Object.FindObjectOfType<DeckManager>()?.gameObject ?? FindActiveMaintenanceLayerSwitcher()?.gameObject;
        if (surface == PrepSurface.Generation)
            return UnityEngine.Object.FindObjectOfType<GenerationLayerSwitcher>()?.gameObject;
        return FindActiveMaintenanceLayerSwitcher()?.gameObject;
    }

    private static bool HasOpenBlockingPrepPopupExceptOption()
    {
        if (IsVisibleMono<DeckFilterManager>() ||
            IsVisibleMono<EquipmentPopupObject>() ||
            IsVisibleMono<SkillPopupObject>() ||
            IsVisibleMono<PassivePopup>() ||
            IsVisibleMono<GenerationPortraitPopup>() ||
            IsVisibleMono<StartingEquipmentPopup>() ||
            IsVisibleMono<ContinueExplorePopup>() ||
            IsVisibleMono<SkillPointResetPopup>() ||
            IsVisibleMono<MaintenanceChangeStatusCautionPopupText>() ||
            IsVisibleMono<UIBarCharacterInfoUIController>() ||
            IsVisibleMono<UIBarMapController>() ||
            IsVisibleMono<EventHintManager>() ||
            IsVisibleMono<CloseAnimationPopup>() ||
            IsVisibleMono<PopupObject>())
            return true;

        var namePop = UnityEngine.Object.FindObjectOfType<NameInputPopup>();
        if (namePop != null &&
            ((namePop.nameInputPopup != null && namePop.nameInputPopup.activeInHierarchy && FocusNavigator.IsStrictlyVisible(namePop.nameInputPopup.transform)) ||
             (namePop.confirmButton != null && namePop.confirmButton.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(namePop.confirmButton.transform))))
            return true;

        return false;
    }

    private static bool HasOpenBlockingPrepPopup()
    {
        if (_inPrepRefreshPass && _cachedBlockingPopupReady)
            return _cachedBlockingPopup;

        bool result = IsVisibleMono<OptionPopup>() || HasOpenBlockingPrepPopupExceptOption();
        if (_inPrepRefreshPass)
        {
            _cachedBlockingPopup = result;
            _cachedBlockingPopupReady = true;
        }
        return result;
    }

    private static bool IsVisibleMono<T>() where T : MonoBehaviour
    {
        var arr = UnityEngine.Object.FindObjectsOfType<T>();
        if (arr == null) return false;
        foreach (var item in arr)
        {
            if (item != null && item.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(item.transform))
                return true;
        }
        return false;
    }

    private static string FormatStatusArray(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>? arr)
    {
        if (arr == null || arr.Length < 4) return string.Empty;
        string hp = GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp");
        string str = GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str");
        string dex = GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex");
        string intel = GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int");
        return $"{hp}{arr[0]} {str}{arr[1]} {dex}{arr[2]} {intel}{arr[3]}";
    }

    private static readonly Dictionary<int, string> _activeSkillNameCache = new();
    private static readonly Dictionary<int, string> _equipmentNameCache = new();

    private void EnsureIdVisibleInPrepFilter(int targetId)
    {
        EnsureIdVisibleInTreeFilter(targetId);
        EnsureIdVisibleInGenFilter(targetId);
    }

    private static bool HasVisibleComponentInLayer<T>(GameObject layer) where T : Component
    {
        var comps = layer.GetComponentsInChildren<T>(false);
        if (comps == null) return false;
        foreach (var c in comps)
        {
            if (c != null && c.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(c.transform))
                return true;
        }
        return false;
    }

    private static bool HasVisibleSkillTreeNodes()
    {
        var pNodes = UnityEngine.Object.FindObjectsOfType<PassiveSkillNodeObject>();
        if (pNodes != null)
        {
            foreach (var n in pNodes)
            {
                if (n != null && n.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(n.transform))
                    return true;
            }
        }

        var aNodes = UnityEngine.Object.FindObjectsOfType<SkillNodeObject>();
        if (aNodes != null)
        {
            foreach (var n in aNodes)
            {
                if (n != null && n.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(n.transform))
                    return true;
            }
        }
        return false;
    }

    private static bool TryResolvePassiveNodeTarget(
        PassiveSkillNodeObject node,
        bool isLit,
        out Selectable? targetSel,
        out bool btnReady)
    {
        var btn = node.skillButton;
        bool btnVisible = btn != null && btn.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(btn.transform);
        btnReady = btnVisible && btn!.IsInteractable();
        bool popReady = isLit && node.popupButton != null && node.popupButton.gameObject.activeInHierarchy && node.popupButton.IsInteractable();
        if (!btnVisible && !popReady)
        {
            targetSel = null;
            return false;
        }

        targetSel = (isLit && popReady)
            ? node.popupButton!
            : (btnReady ? btn! : (popReady ? node.popupButton! : btn!));
        return true;
    }

    private static List<int> CollectSortedPassiveNodeTargets()
    {
        var list = new List<(int Id, float Y, float X)>();
        var nodes = UnityEngine.Object.FindObjectsOfType<PassiveSkillNodeObject>();
        if (nodes != null)
        {
            var runUnlockedPassives = GetCurrentRunUnlockedPassiveIds();
            foreach (var n in nodes)
            {
                if (n == null || !n.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(n.transform))
                    continue;
                bool isLit = IsPassiveNodeActivated(n, runUnlockedPassives);
                if (!TryResolvePassiveNodeTarget(n, isLit, out var sel, out _) || sel == null)
                    continue;
                Vector3 pos = sel.transform.position;
                list.Add((sel.gameObject.GetInstanceID(), pos.y, pos.x));
            }
        }
        list.Sort((a, b) =>
        {
            int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
            return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
        });
        return list.Select(x => x.Id).ToList();
    }

    private static List<int> CollectSortedActiveSkillNodeTargets()
    {
        var list = new List<(int Id, float Y, float X)>();
        var nodes = UnityEngine.Object.FindObjectsOfType<SkillNodeObject>();
        if (nodes != null)
        {
            foreach (var n in nodes)
            {
                if (n == null || n.skillID <= 0 || !n.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(n.transform))
                    continue;
                var btn = n.skillButton;
                if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform))
                    continue;
                Skill? sk = n.skillData ?? n._skillData;
                if (sk != null && !BattleHandler.IsValidActiveSkill(sk))
                    continue;
                Vector3 pos = btn.transform.position;
                list.Add((btn.gameObject.GetInstanceID(), pos.y, pos.x));
            }
        }
        list.Sort((a, b) =>
        {
            int cmpY = MathF.Round(b.Y / 24f).CompareTo(MathF.Round(a.Y / 24f));
            return cmpY != 0 ? cmpY : a.X.CompareTo(b.X);
        });
        return list.Select(x => x.Id).ToList();
    }

    private bool IsCurrentFocusActiveSkillNode()
    {
        int? curId = _navigator.CurrentInstanceId;
        if (!curId.HasValue) return false;
        return CollectSortedActiveSkillNodeTargets().Contains(curId.Value);
    }

    private bool TryToggleSkillTreeZoneFocus()
    {
        var passives = CollectSortedPassiveNodeTargets();
        var actives = CollectSortedActiveSkillNodeTargets();
        if (passives.Count == 0 && actives.Count == 0)
            return false;

        int? curId = _navigator.CurrentInstanceId;
        bool onActive = curId.HasValue && actives.Contains(curId.Value);

        if ((onActive || actives.Count == 0) && passives.Count > 0)
        {
            int targetId = passives[0];
            EnsureIdVisibleInPrepFilter(targetId);
            int cnt = passives.Count;
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => $"{GameLocale.FmtMsg("prep_skill_switched_passive", new { count = cnt })}，{entry.Label}");
            return true;
        }

        if (actives.Count > 0)
        {
            int targetId = actives[0];
            EnsureIdVisibleInPrepFilter(targetId);
            int cnt = actives.Count;
            _navigator.FocusElementByInstanceId(
                targetId,
                entry => $"{GameLocale.FmtMsg("prep_skill_switched_active", new { count = cnt })}，{entry.Label}");
            return true;
        }

        return false;
    }

    private static string GetCachedActiveSkillName(int skillId)
    {
        if (skillId <= 0) return string.Empty;
        if (_activeSkillNameCache.TryGetValue(skillId, out var cached))
            return cached;

        string name = string.Empty;
        try
        {
            var sk = SkillDao.GetActiveSkillInfo(new Il2CppSystem.Nullable<int>(skillId));
            name = RichTextCleaner.StripAllTags(sk?.Name);
        }
        catch { }

        _activeSkillNameCache[skillId] = name;
        return name;
    }

    private static string GetCachedEquipmentName(int equipId)
    {
        if (equipId <= 0) return string.Empty;
        if (_equipmentNameCache.TryGetValue(equipId, out var cached))
            return cached;

        string name = string.Empty;
        try
        {
            var eq = EquipmentDao.GetEquipmentInfo(new Il2CppSystem.Nullable<int>(equipId));
            name = RichTextCleaner.StripAllTags(eq?.Name);
        }
        catch { }

        _equipmentNameCache[equipId] = name;
        return name;
    }

    internal static HashSet<int> GetUnlockedSkillIds()
    {
        if (_inPrepRefreshPass && _cachedUnlockedSkillIdsReady && _cachedUnlockedSkillIds != null)
            return new HashSet<int>(_cachedUnlockedSkillIds);

        var set = new HashSet<int>();
        try
        {
            var hs = PlayerUnlockListDao.GetEveryUnlockedSkillHashSet(1);
            if (hs != null)
            {
                foreach (int id in hs)
                    set.Add(id);
            }
        }
        catch { }

        try
        {
            var act = PlayerUnlockListDao.GetUnlockedActiveSkillList();
            if (act != null)
            {
                foreach (int id in act)
                    if (id > 0) set.Add(id);
            }
        }
        catch { }

        try
        {
            var pas = PlayerUnlockListDao.GetUnlockedPassiveSkillList();
            if (pas != null)
            {
                foreach (int id in pas)
                    if (id > 0) set.Add(id);
            }
        }
        catch { }

        try
        {
            if (FocusNavigator.TryGetCachedUserInfo(out var u) && u != null)
            {
                if (u.latestActiveSkillList != null)
                {
                    foreach (int id in u.latestActiveSkillList)
                        if (id > 0) set.Add(id);
                }
                if (u.latestPassiveSkillList != null)
                {
                    foreach (int id in u.latestPassiveSkillList)
                        if (id > 0) set.Add(id);
                }
                if (u.latestEquipedActiveSkill != null &&
                    Il2CppNullableHelper.TryGetInt(u.latestEquipedActiveSkill, out int eqId) && eqId > 0)
                    set.Add(eqId);
            }
        }
        catch { }

        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw?.unlockedPassiveSkillIndexList != null)
            {
                foreach (int id in raw.unlockedPassiveSkillIndexList)
                    if (id > 0) set.Add(id);
            }
        }
        catch { }

        try
        {
            var pNodes = GetCachedPassiveNodesInScene();
            if (pNodes != null)
            {
                foreach (var n in pNodes)
                {
                    if (n != null && IsPassiveNodeActivated(n, null) && n.skillID > 0)
                        set.Add(n.skillID);
                }
            }
        }
        catch { }

        if (_inPrepRefreshPass)
        {
            _cachedUnlockedSkillIds = new HashSet<int>(set);
            _cachedUnlockedSkillIdsReady = true;
        }
        return set;
    }

    private static void EnsurePortraitMetaCached(int portraitIdx)
    {
        if (portraitIdx <= 0) return;
        if (_portraitDedicatedPartByIndexCache.ContainsKey(portraitIdx))
            return;
        try
        {
            var pt = PortraitDao.GetPortraitInfo(portraitIdx);
            int? dedicatedPart = (pt?.dedicatedEquipmentIndex != null &&
                Il2CppNullableHelper.TryGetInt(pt.dedicatedEquipmentIndex, out int dedIdx))
                ? dedIdx / 100
                : null;
            _portraitDedicatedPartByIndexCache[portraitIdx] = dedicatedPart;
            _portraitAbilityByIndexCache[portraitIdx] = RichTextCleaner.StripAllTags(pt?.abilityText);
        }
        catch
        {
            _portraitDedicatedPartByIndexCache[portraitIdx] = null;
            _portraitAbilityByIndexCache[portraitIdx] = string.Empty;
        }
    }

    private static bool TryGetFastEquipmentContext(
        out int playerGold,
        out int? dedicatedPartIdx,
        out HashSet<int> ownedIds,
        IEnumerable<int>? extraOwnedIds = null)
    {
        string scene = FocusNavigator.GetActiveSceneName();
        long nowTs = Stopwatch.GetTimestamp();
        if (_fastEquipCacheValid &&
            _fastEquipOwnedIds != null &&
            string.Equals(_fastEquipCacheScene, scene, StringComparison.Ordinal) &&
            (nowTs - _fastEquipCacheTs) * 1000.0 / Stopwatch.Frequency <= FastEquipCacheTtlMs)
        {
            playerGold = _fastEquipGold;
            dedicatedPartIdx = _fastEquipDedicatedPart;
            ownedIds = new HashSet<int>(_fastEquipOwnedIds);
            if (extraOwnedIds != null)
                foreach (int id in extraOwnedIds) if (id > 0) ownedIds.Add(id);
            return true;
        }

        playerGold = 0;
        dedicatedPartIdx = null;
        var baseSet = new HashSet<int>();
        bool hasPlayer = false;

        try
        {
            var raw = FocusNavigator.GetCachedPlayerRawInfo();
            if (raw != null)
            {
                hasPlayer = true;
                playerGold = raw.gold;
                if (raw.unlockedEquipmentIndexList != null)
                {
                    foreach (int id in raw.unlockedEquipmentIndexList)
                        if (id > 0) baseSet.Add(id);
                }
                if (raw.equipedEquipment != null)
                {
                    for (int i = 0; i < raw.equipedEquipment.Length; i++)
                    {
                        if (Il2CppNullableHelper.TryGetInt(raw.equipedEquipment[i], out int eqIdx) && eqIdx > 0)
                            baseSet.Add(eqIdx);
                    }
                }
                if (raw.portraitIndex != null && Il2CppNullableHelper.TryGetInt(raw.portraitIndex, out int pIdx) && pIdx > 0)
                {
                    EnsurePortraitMetaCached(pIdx);
                    _portraitDedicatedPartByIndexCache.TryGetValue(pIdx, out dedicatedPartIdx);
                }
            }
        }
        catch { }

        try
        {
            if (_inPrepRefreshPass && _cachedBaseOwnedEquipIdsReady && _cachedBaseOwnedEquipIds != null)
            {
                foreach (int id in _cachedBaseOwnedEquipIds)
                    baseSet.Add(id);
            }
            else
            {
                var unlockSet = new HashSet<int>();
                var unlockList = PlayerUnlockListDao.GetPlayerUnlockList(1);
                if (unlockList?.unlockedEquipmentList != null)
                {
                    foreach (int id in unlockList.unlockedEquipmentList)
                    {
                        if (id > 0)
                        {
                            unlockSet.Add(id);
                            baseSet.Add(id);
                        }
                    }
                }
                if (_inPrepRefreshPass)
                {
                    _cachedBaseOwnedEquipIds = unlockSet;
                    _cachedBaseOwnedEquipIdsReady = true;
                }
            }
        }
        catch { }

        _fastEquipCacheScene = scene;
        _fastEquipCacheTs = nowTs;
        _fastEquipGold = playerGold;
        _fastEquipDedicatedPart = dedicatedPartIdx;
        _fastEquipOwnedIds = new HashSet<int>(baseSet);
        _fastEquipCacheValid = hasPlayer;

        ownedIds = baseSet;
        if (extraOwnedIds != null)
            foreach (int id in extraOwnedIds) if (id > 0) ownedIds.Add(id);
        return hasPlayer;
    }

    internal static HashSet<int> GetOwnedEquipmentIds(
        PlayerInfo? playerInfo,
        Il2CppSystem.Collections.Generic.List<int>? popupUnlockedIds = null)
    {
        TryGetFastEquipmentContext(out _, out _, out var ownedIds);
        if (playerInfo != null)
        {
            try
            {
                if (playerInfo.unlockedEquipmentList != null)
                {
                    foreach (var ue in playerInfo.unlockedEquipmentList)
                        if (ue != null && ue.Index > 0) ownedIds.Add(ue.Index);
                }
                if (playerInfo.equipmentStatusDict != null)
                {
                    foreach (var kv in playerInfo.equipmentStatusDict)
                        if (kv.Value != null && kv.Value.Index > 0) ownedIds.Add(kv.Value.Index);
                }
            }
            catch { }
        }

        if (popupUnlockedIds != null)
        {
            try
            {
                foreach (int id in popupUnlockedIds)
                    if (id > 0) ownedIds.Add(id);
            }
            catch { }
        }

        try
        {
            var nodes = UnityEngine.Object.FindObjectsOfType<EquipmentObject>();
            if (nodes != null)
            {
                foreach (var n in nodes)
                {
                    if (n == null || n.markImage == null || !n.markImage.activeInHierarchy)
                        continue;
                    Equipment? eq = n.equipmentData ?? n._equipmentData;
                    int eqId = eq != null && eq.Index > 0 ? eq.Index : n.equipmentId;
                    if (eqId > 0) ownedIds.Add(eqId);
                }
            }
        }
        catch { }

        return ownedIds;
    }

    internal static bool IsSkillPrereqMet(
        Il2CppSystem.Collections.Generic.List<int>? adjacentList,
        int skillId,
        HashSet<int> unlockedSkillIds)
    {
        if (skillId == 0 || unlockedSkillIds.Contains(skillId))
            return true;
        if (adjacentList == null || adjacentList.Count == 0)
            return false;

        foreach (int adjId in adjacentList)
        {
            if (adjId == 0 || unlockedSkillIds.Contains(adjId))
                return true;
        }
        return false;
    }

    internal static bool IsSkillPrereqMet(
        int[]? adjacentIds,
        int skillId,
        HashSet<int> unlockedSkillIds)
    {
        if (skillId == 0 || unlockedSkillIds.Contains(skillId))
            return true;
        if (adjacentIds == null || adjacentIds.Length == 0)
            return false;

        for (int i = 0; i < adjacentIds.Length; i++)
        {
            int adjId = adjacentIds[i];
            if (adjId == 0 || unlockedSkillIds.Contains(adjId))
                return true;
        }
        return false;
    }

    internal static string FormatSkillPrereqNames(Il2CppSystem.Collections.Generic.List<int>? adjacentList)
    {
        if (adjacentList == null || adjacentList.Count == 0)
            return string.Empty;
        var arr = new int[adjacentList.Count];
        for (int i = 0; i < adjacentList.Count; i++)
            arr[i] = adjacentList[i];
        return FormatSkillPrereqNames(arr);
    }

    internal static string FormatSkillPrereqNames(int[]? adjacentIds)
    {
        if (adjacentIds == null || adjacentIds.Length == 0)
            return string.Empty;

        var seen = new HashSet<int>();
        var labels = new List<string>();
        for (int i = 0; i < adjacentIds.Length; i++)
        {
            int adjId = adjacentIds[i];
            if (adjId <= 0 || !seen.Add(adjId))
                continue;

            string label = string.Empty;
            if (adjId >= 10000)
            {
                string desc = DescribePassiveSkill(null, adjId);
                if (!string.IsNullOrWhiteSpace(desc))
                    label = GameLocale.FmtMsg("passive_prereq_label_fmt", new { desc });
            }
            else
            {
                string name = GetCachedActiveSkillName(adjId);
                if (!string.IsNullOrWhiteSpace(name))
                    label = GameLocale.FmtMsg("active_skill_prereq_label_fmt", new { name });
                else if (TryGetCachedPassiveSkillMeta(null, adjId, out _, out _))
                {
                    string desc = DescribePassiveSkill(null, adjId);
                    if (!string.IsNullOrWhiteSpace(desc))
                        label = GameLocale.FmtMsg("passive_prereq_label_fmt", new { desc });
                }
            }

            if (string.IsNullOrWhiteSpace(label))
                label = GameLocale.FmtMsg("id_fallback_fmt", new { id = adjId });

            labels.Add(label);
        }

        return string.Join(GameLocale.Msg("prep_prereq_or_sep"), labels);
    }

    internal static string DescribePassiveNodeState(
        PassiveSkill? ps,
        int skillId,
        bool isProductLocked,
        int currentSkillPoint,
        HashSet<int> unlockedSkills,
        bool prereqMet,
        bool includeActionPrompt)
    {
        if (isProductLocked)
        {
            string prereqs = !prereqMet ? FormatSkillPrereqNames(GetCachedPassiveAdjIds(ps, skillId)) : string.Empty;
            return string.IsNullOrWhiteSpace(prereqs)
                ? GameLocale.Msg("passive_locked_reason")
                : GameLocale.FmtMsg("passive_locked_prereq_reason_fmt", new { prereqs });
        }

        if (!prereqMet)
        {
            string prereqs = FormatSkillPrereqNames(GetCachedPassiveAdjIds(ps, skillId));
            return !string.IsNullOrWhiteSpace(prereqs)
                ? GameLocale.FmtMsg("passive_prereq_locked_reason_fmt", new { prereqs })
                : GameLocale.Msg("passive_locked_reason");
        }

        if (currentSkillPoint > 0)
            return GameLocale.Msg(includeActionPrompt ? "passive_unlockable_click_tag" : "passive_unlockable_tag");

        return GameLocale.Msg(includeActionPrompt ? "passive_no_sp_tag" : "passive_no_sp_reason");
    }

    internal static string DescribeActiveSkillLockReason(
        Skill? sk,
        int skillId,
        bool isProductLocked,
        int availSp,
        HashSet<int> unlockedSkillIds,
        bool includeActionPrompt)
    {
        var adj = sk?.adjacentNodeList;
        bool prereqMet = IsSkillPrereqMet(adj, skillId, unlockedSkillIds);
        string prereqs = !prereqMet ? FormatSkillPrereqNames(adj) : string.Empty;

        if (isProductLocked)
        {
            return string.IsNullOrWhiteSpace(prereqs)
                ? GameLocale.Msg(includeActionPrompt ? "active_skill_locked_hint" : "passive_locked_reason")
                : GameLocale.FmtMsg("active_skill_locked_prereq_fmt", new { prereqs });
        }

        if (!prereqMet)
        {
            if (!string.IsNullOrWhiteSpace(prereqs))
            {
                return GameLocale.FmtMsg(
                    includeActionPrompt ? "active_skill_prereq_node_fmt" : "active_skill_prereq_reason_fmt",
                    new { prereqs });
            }
            return GameLocale.Msg(includeActionPrompt ? "active_skill_locked_hint" : "passive_locked_reason");
        }

        if (availSp <= 0)
            return GameLocale.Msg(includeActionPrompt ? "active_skill_prereq_no_sp_hint" : "passive_no_sp_reason");

        return string.Empty;
    }

    internal static bool IsDedicatedEquipmentSlotBlocked(Portrait? portrait, ENUM_EQUIPMENT_PART part)
    {
        if (portrait == null) return false;
        try
        {
            if (portrait.dedicatedEquipmentIndex != null &&
                Il2CppNullableHelper.TryGetInt(portrait.dedicatedEquipmentIndex, out int dedIdx))
            {
                return dedIdx / 100 == (int)part;
            }
        }
        catch { }
        return false;
    }

    internal static bool IsEquipmentPrereqMet(
        Equipment? eq,
        int eqCost,
        HashSet<int> ownedIds,
        out bool hasParents,
        out bool parentSatisfied)
    {
        hasParents = eq != null && eq.parentIndexList != null && eq.parentIndexList.Count > 0;
        parentSatisfied = false;
        if (hasParents && eq!.parentIndexList != null)
        {
            foreach (int pid in eq.parentIndexList)
            {
                if (pid == 0 || ownedIds.Contains(pid))
                {
                    parentSatisfied = true;
                    break;
                }
            }
        }
        if (eq == null) return true;
        return (!hasParents && eqCost > 0) || parentSatisfied;
    }

    internal static string FormatEquipmentPrereqNames(Il2CppSystem.Collections.Generic.List<int>? parentList)
    {
        if (parentList == null || parentList.Count == 0)
            return string.Empty;

        var seen = new HashSet<int>();
        var labels = new List<string>();
        foreach (int pid in parentList)
        {
            if (pid <= 0 || !seen.Add(pid))
                continue;
            string name = GetCachedEquipmentName(pid);
            string label = !string.IsNullOrWhiteSpace(name)
                ? GameLocale.FmtMsg("equip_prereq_label_fmt", new { name })
                : GameLocale.FmtMsg("id_fallback_fmt", new { id = pid });
            labels.Add(label);
        }
        return string.Join(GameLocale.Msg("prep_prereq_or_sep"), labels);
    }

    internal static string DescribeEquipmentLockReason(
        Equipment? eq,
        int eqCost,
        bool isProductLocked,
        bool equipped,
        bool isOwned,
        Portrait? portrait,
        int playerGold,
        HashSet<int> ownedIds,
        bool includeActionPrompt)
    {
        bool dedicatedBlocked = eq != null && IsDedicatedEquipmentSlotBlocked(portrait, eq.partEnum);
        return DescribeEquipmentLockReasonCore(eq, eqCost, isProductLocked, equipped, isOwned, dedicatedBlocked, playerGold, ownedIds, includeActionPrompt);
    }

    private static string DescribeEquipmentLockReasonCore(
        Equipment? eq,
        int eqCost,
        bool isProductLocked,
        bool equipped,
        bool isOwned,
        bool dedicatedBlocked,
        int playerGold,
        HashSet<int> ownedIds,
        bool includeActionPrompt)
    {
        if (equipped)
            return dedicatedBlocked ? GameLocale.Msg("equip_dedicated_unequip_reason") : string.Empty;

        if (isProductLocked)
        {
            IsEquipmentPrereqMet(eq, eqCost, ownedIds, out bool shopHasParents, out bool shopParentOk);
            string shopPrereqs = shopHasParents && !shopParentOk ? FormatEquipmentPrereqNames(eq!.parentIndexList) : string.Empty;
            if (!string.IsNullOrWhiteSpace(shopPrereqs))
                return GameLocale.FmtMsg("equip_locked_prereq_fmt", new { prereqs = shopPrereqs });
            return GameLocale.Msg(includeActionPrompt ? "equip_node_locked_hint" : "passive_locked_reason");
        }

        if (dedicatedBlocked)
            return GameLocale.Msg("equip_dedicated_slot_reason");

        if (isOwned)
            return string.Empty;

        bool canUnlockBranch = IsEquipmentPrereqMet(eq, eqCost, ownedIds, out bool hasPar, out _);
        if (!canUnlockBranch)
        {
            string prereqs = eq != null ? FormatEquipmentPrereqNames(eq.parentIndexList) : string.Empty;
            if (hasPar && !string.IsNullOrWhiteSpace(prereqs))
            {
                if (eq != null && eq.cost <= 0)
                    return GameLocale.FmtMsg("equip_non_shop_prereq_fmt", new { prereqs });
                return GameLocale.FmtMsg(
                    includeActionPrompt ? "equip_prereq_node_fmt" : "equip_prereq_reason_fmt",
                    new { prereqs });
            }
            return GameLocale.Msg("equip_non_shop_reason");
        }

        if (eqCost > 0 && playerGold < eqCost)
            return GameLocale.Msg("equip_gold_not_enough_hint");

        return string.Empty;
    }

    internal static string GetDisabledPassiveNodeReason(PassiveSkillNodeObject psNode)
    {
        try
        {
            var runUnlockedPassives = GetCurrentRunUnlockedPassiveIds();
            if (IsPassiveNodeActivated(psNode, runUnlockedPassives))
                return GameLocale.Msg("passive_active_tag");
            PassiveSkill? ps = psNode.skillData;
            int[] adjIds = GetCachedPassiveAdjIds(ps, psNode.skillID);
            var unlockedSkills = GetUnlockedSkillIds();
            bool prereqMet = IsSkillPrereqMet(adjIds, psNode.skillID, unlockedSkills);
            return DescribePassiveNodeState(ps, psNode.skillID, psNode.isLocked, psNode.currentSkillPoint, unlockedSkills, prereqMet, includeActionPrompt: false);
        }
        catch { return string.Empty; }
    }

    internal static string GetDisabledSkillPopupDetail(SkillPopupObject skPop)
    {
        try
        {
            Skill? sk = skPop.skillData;
            int skillId = sk != null && sk.Index > 0 ? sk.Index : skPop.currentSkillIndex;
            if (sk == null && skillId > 0)
            {
                try { sk = SkillDao.GetActiveSkillInfo(new Il2CppSystem.Nullable<int>(skillId)); } catch { }
            }
            var unlockedSkills = GetUnlockedSkillIds();
            if (skPop.characterUnlockActiveSkillList != null)
            {
                foreach (int id in skPop.characterUnlockActiveSkillList)
                    if (id > 0) unlockedSkills.Add(id);
            }
            return DescribeActiveSkillLockReason(
                sk,
                skillId,
                skPop.isItemLocked,
                Math.Max(0, skPop.currentSkillPoint),
                unlockedSkills,
                includeActionPrompt: false);
        }
        catch { return string.Empty; }
    }

    internal static string GetDisabledEquipmentPopupDetail(EquipmentPopupObject eqPop)
    {
        try
        {
            var eqObj = eqPop.equipmentObject;
            Equipment? eq = eqObj != null ? (eqObj.equipmentData ?? eqObj._equipmentData) : null;
            int eqId = eq != null && eq.Index > 0 ? eq.Index : (eqObj?.equipmentId ?? 0);
            if (eq == null && eqId > 0)
            {
                try { eq = EquipmentDao.GetEquipmentInfo(new Il2CppSystem.Nullable<int>(eqId)); } catch { }
            }
            bool isLocked = eqObj != null && eqObj.isLocked;
            bool equipped = false;
            try
            {
                if (eqObj != null && eqObj.markImage != null && eqObj.markImage.activeInHierarchy)
                    equipped = true;
                else if (eq != null && eqPop.characterEquip != null)
                    equipped = eqPop.characterEquip.IsEquiped(eq);
            }
            catch { }

            int? dedicatedPartIdx = null;
            HashSet<int> ownedIds;
            if (eqPop.characterPortrait != null)
            {
                if (eqPop.characterPortrait.dedicatedEquipmentIndex != null &&
                    Il2CppNullableHelper.TryGetInt(eqPop.characterPortrait.dedicatedEquipmentIndex, out int dedIdx))
                    dedicatedPartIdx = dedIdx / 100;
                TryGetFastEquipmentContext(out _, out _, out ownedIds);
            }
            else
            {
                TryGetFastEquipmentContext(out _, out dedicatedPartIdx, out ownedIds);
            }

            if (eqPop.unlockedEquipmentList != null)
            {
                try
                {
                    foreach (int id in eqPop.unlockedEquipmentList)
                        if (id > 0) ownedIds.Add(id);
                }
                catch { }
            }
            if (eqObj != null && equipped && eqId > 0)
                ownedIds.Add(eqId);

            bool isOwned = equipped || (eqId > 0 && ownedIds.Contains(eqId));
            int eqCost = eq?.cost ?? 0;
            bool dedicatedBlocked = eq != null && dedicatedPartIdx.HasValue && dedicatedPartIdx.Value == (int)eq.partEnum;

            return DescribeEquipmentLockReasonCore(
                eq,
                eqCost,
                isLocked,
                equipped,
                isOwned,
                dedicatedBlocked,
                eqPop.currentGold,
                ownedIds,
                includeActionPrompt: false);
        }
        catch { return string.Empty; }
    }
}
