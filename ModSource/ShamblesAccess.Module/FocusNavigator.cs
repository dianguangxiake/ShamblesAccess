using System.Diagnostics;
using ShamblesAccess.Contracts;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

internal enum FocusKind
{
    Selectable,
    StoryChoice,
    Encounter,
    EncounterReroll,
    NextStory,
    ShopItem,
    DeleteCard,
    InfoCard,
    DlcItem,
    CollectionSort,
    PassiveSkill,
    MainMenuPrimary,
    LoadingStart,
    // Battle
    BattleCard,
    BattleTargetEnemy,
    BattleEnemy,
    BattleSkill,
    BattleTurnEnd,
    BattleCurseOption,
    BattleDialogue,
    BattleVictoryContinue,
    // Generation & Maintenance
    PortraitItem,
    StarterPackNav,
    ActiveSkillNode,
    EquipmentNode,
    DeckCardItem,
    // Map, Collection, Shop, Ending & MiniGames
    AreaNodeItem,
    CollectionItem,
    AchievementShopItem,
    EndingPrimary,
    MiniGameItem,
    // Tutorials, Overlays & Trailers
    TutorialStep,
    EventHintItem,
    TrailerControl,
}

internal sealed class FocusEntry
{
    public int InstanceId { get; init; }
    public GameObject GameObject { get; init; } = null!;
    public Selectable? Selectable { get; init; }
    public FocusKind Kind { get; init; }
    public int LayerPriority { get; init; }
    public int SortGroup { get; init; } = 1;
    public int SortOrder { get; init; } = 0;
    public float ScreenY { get; init; }
    public float ScreenX { get; init; }
    public bool IsInteractable { get; init; }
    public string Label { get; init; } = string.Empty;
    public string? DisabledReason { get; init; }
    public Func<FocusEntry, string?>? CustomActivator { get; init; }
}

internal sealed class FocusNavigator
{
    private readonly IModHost _host;
    private readonly List<FocusEntry> _items = new();
    private readonly List<Func<List<FocusEntry>, HashSet<int>, bool>> _specialCollectors = new();
    private readonly List<Func<bool>> _escapeInterceptors = new();
    private readonly List<Action<List<FocusEntry>, int>> _postLayerFilters = new();
    private int _index = -1;
    private int _lastHoverInstanceId;
    private DateTime _lastHoverUtc;
    private Vector3 _lastTrackedMousePos;
    private bool _mousePosInitialized;
    private DateTime _lastRealMouseMoveUtc = DateTime.MinValue;
    private DateTime _lastKeyboardNavUtc = DateTime.MinValue;
    private static DateTime _lastProgrammaticScrollUtc = DateTime.MinValue;
    private DateTime _pendingRescanAtUtc = DateTime.MinValue;
    private FocusKind? _pendingPreferredKind;
    private bool _suppressedNextActionEcho;
    private bool _inActivateCurrent;
    private readonly double[] _perfCollectorMs = new double[16];

    public int ItemCount => _items.Count;
    public int CurrentIndex => _index;
    public int? CurrentInstanceId => (_index >= 0 && _index < _items.Count) ? _items[_index].InstanceId : null;
    public IReadOnlyList<FocusEntry> CurrentItems => _items;

    public FocusNavigator(IModHost host)
    {
        _host = host;
    }

    public void RegisterSpecialCollector(Func<List<FocusEntry>, HashSet<int>, bool> collector)
    {
        _specialCollectors.Add(collector);
    }

    public void RegisterEscapeInterceptor(Func<bool> interceptor)
    {
        _escapeInterceptors.Add(interceptor);
    }

    public void RegisterPostLayerFilter(Action<List<FocusEntry>, int> filter)
    {
        _postLayerFilters.Add(filter);
    }

    public void SuppressNextActionEcho()
    {
        _suppressedNextActionEcho = true;
    }

    public void SuppressNextActionEchoIfActivating()
    {
        if (_inActivateCurrent)
            _suppressedNextActionEcho = true;
    }

    private static int _lastGamePopupChangeFrame = -100;
    private static int _focusHandledEscapeFrame = -100;
    private static bool _callingClosePopupFromMod;
    private static TMP_InputField? _editingInputField;
    private static int _editingStartedFrame = -100;
    private static int _editingFinishedFrame = -100;
    private static int _navTopologyVersion;
    private long _lastRefreshCompletedTs;
    private int _lastRefreshTopologyVersion = -1;
    private int _lastRefreshSelectableCount = -1;
    private string _lastRefreshScene = string.Empty;

    internal static void BumpTopologyVersion() => _navTopologyVersion++;

    internal static void NotifyGamePopupChangedFrame()
    {
        _lastGamePopupChangeFrame = Time.frameCount;
        BumpTopologyVersion();
        InvalidateRuntimeDataCache();
    }

    internal static bool ShouldSuppressNativeClosePopup() =>
        IsEditingTextField() || (!_callingClosePopupFromMod && _focusHandledEscapeFrame == Time.frameCount);

    public void ScheduleRescan(int delayMs = 200, FocusKind? preferredKind = null)
    {
        BumpTopologyVersion();
        InvalidateRuntimeDataCache();
        var target = DateTime.UtcNow.AddMilliseconds(delayMs);
        if (target > _pendingRescanAtUtc)
            _pendingRescanAtUtc = target;
        if (preferredKind.HasValue)
            _pendingPreferredKind = preferredKind;
    }

    private void UpdateMouseMoveTracker()
    {
        Vector3 mpos = Input.mousePosition;
        if (!_mousePosInitialized)
        {
            _lastTrackedMousePos = mpos;
            _mousePosInitialized = true;
            return;
        }
        if ((mpos - _lastTrackedMousePos).sqrMagnitude >= 9f)
        {
            _lastTrackedMousePos = mpos;
            _lastRealMouseMoveUtc = DateTime.UtcNow;
        }
    }

    public void OnUpdate()
    {
        UpdateMouseMoveTracker();
        if (Input.GetMouseButtonUp(0))
        {
            BumpTopologyVersion();
            InvalidateRuntimeDataCache();
        }

        if (_pendingRescanAtUtc != DateTime.MinValue && DateTime.UtcNow >= _pendingRescanAtUtc)
        {
            var pref = _pendingPreferredKind;
            _pendingRescanAtUtc = DateTime.MinValue;
            _pendingPreferredKind = null;
            RefreshItems(keepCurrent: !pref.HasValue, preferredKind: pref);
        }

        if (TryFinishOrCancelEditingTextField())
            return;

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            if (Time.frameCount - _lastGamePopupChangeFrame <= 1)
                return;
            _focusHandledEscapeFrame = Time.frameCount;
            TryEscapeOrCloseTop();
            return;
        }

        bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (Input.GetKeyDown(KeyCode.DownArrow) || (!shift && Input.GetKeyDown(KeyCode.Tab)))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            MoveFocus(+1);
            return;
        }

        if (Input.GetKeyDown(KeyCode.UpArrow) || (shift && Input.GetKeyDown(KeyCode.Tab)))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            MoveFocus(-1);
            return;
        }

        if (Input.GetKeyDown(KeyCode.LeftArrow))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            if (!TryAdjustSlider(-0.05f) && !TryStepHorizontalContext(-1))
                MoveFocus(-1);
            return;
        }

        if (Input.GetKeyDown(KeyCode.RightArrow))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            if (!TryAdjustSlider(+0.05f) && !TryStepHorizontalContext(+1))
                MoveFocus(+1);
            return;
        }

        if (Input.GetKeyDown(KeyCode.Home))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            MoveFocusToEdge(toEnd: false);
            return;
        }

        if (Input.GetKeyDown(KeyCode.End))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            MoveFocusToEdge(toEnd: true);
            return;
        }

        if (Input.GetKeyDown(KeyCode.PageUp))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            MoveFocusByPage(-10);
            return;
        }

        if (Input.GetKeyDown(KeyCode.PageDown))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            MoveFocusByPage(+10);
            return;
        }

        if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKeyDown(KeyCode.Space))
        {
            _lastKeyboardNavUtc = DateTime.UtcNow;
            if (Time.frameCount == _editingFinishedFrame)
                return;
            ActivateCurrent();
            return;
        }
    }

    public void NotifyHovered(Selectable? sel)
    {
        if (sel == null || !sel.isActiveAndEnabled) return;
        NotifyHoverObject(sel.gameObject);
    }

    public void NotifyHoverObject(GameObject? go, string? overrideLabel = null)
    {
        if (go == null || !go.activeInHierarchy) return;
        UpdateMouseMoveTracker();

        if (IsEditingTextField())
        {
            ModDebugLog.Write("HOVER", $"IGNORED(editing) go={go.name}");
            return;
        }

        int id = go.GetInstanceID();
        var now = DateTime.UtcNow;
        double msSinceMouse = _lastRealMouseMoveUtc == DateTime.MinValue
            ? double.MaxValue
            : (now - _lastRealMouseMoveUtc).TotalMilliseconds;
        double msSinceScroll = _lastProgrammaticScrollUtc == DateTime.MinValue
            ? double.MaxValue
            : (now - _lastProgrammaticScrollUtc).TotalMilliseconds;
        double msSinceKey = _lastKeyboardNavUtc == DateTime.MinValue
            ? double.MaxValue
            : (now - _lastKeyboardNavUtc).TotalMilliseconds;

        // Ignore spurious OnPointerEnter caused by ScrollRect/map/magnet/animation sliding UI under a stationary cursor.
        if (msSinceMouse > 450.0 || msSinceScroll < 350.0 || msSinceKey < 250.0)
        {
            ModDebugLog.Write("HOVER", $"IGNORED(mouse={msSinceMouse:F0}ms,scroll={msSinceScroll:F0}ms,key={msSinceKey:F0}ms) go={go.name} id={id}");
            return;
        }

        if (id == _lastHoverInstanceId && (now - _lastHoverUtc).TotalMilliseconds < 320)
            return;

        DateTime prevHoverUtc = _lastHoverUtc;
        _lastHoverInstanceId = id;
        _lastHoverUtc = now;

        RefreshItems(keepCurrent: true);
        int found = _items.FindIndex(x => x.GameObject != null && x.GameObject.GetInstanceID() == id);
        if (found >= 0)
        {
            if (found == _index && (now - prevHoverUtc).TotalMilliseconds < 800)
                return;
            _index = found;
            ModDebugLog.Write("HOVER", $"ACCEPTED idx={found + 1}/{_items.Count} kind={_items[found].Kind} go={go.name} label={_items[found].Label}");
            string msg = GameLocale.FmtNav("move_fmt", new
            {
                label = FormatEntrySpeech(_items[found]),
                index = found + 1,
                total = _items.Count
            });
            _host.Speak(msg, interrupt: true, channel: "focus");
            return;
        }

        if (!string.IsNullOrWhiteSpace(overrideLabel))
        {
            ModDebugLog.Write("HOVER", $"ACCEPTED_OVERRIDE go={go.name} label={overrideLabel}");
            _host.Speak(overrideLabel, interrupt: true, channel: "focus");
        }
    }

    public string GetCurrentSummary()
    {
        RefreshItems(keepCurrent: true);
        if (_items.Count == 0)
            return GameLocale.Nav("no_focus_summary");
        if (_index < 0 || _index >= _items.Count)
            _index = 0;

        var entry = _items[_index];
        return GameLocale.FmtNav("focus_summary_fmt", new
        {
            index = _index + 1,
            total = _items.Count,
            label = FormatEntrySpeech(entry)
        });
    }

    public List<FocusEntry> RefreshItems(bool keepCurrent, FocusKind? preferredKind = null)
    {
        long totalStartTs = Stopwatch.GetTimestamp();
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        int collectorCount = _specialCollectors.Count;
        double specialMs = 0;
        double stdMs = 0;
        double sortMs = 0;
        int candidateCount = 0;
        bool exclusive = false;
        int prevId = 0;

        BeginRefreshCaches();
        try
        {
            prevId = (keepCurrent && _index >= 0 && _index < _items.Count)
                ? _items[_index].InstanceId
                : 0;

            _items.Clear();

            var candidates = new List<FocusEntry>();
            var coveredGoIds = new HashSet<int>();

            for (int i = 0; i < collectorCount; i++)
            {
                long cStartTs = Stopwatch.GetTimestamp();
                bool isExclusive = _specialCollectors[i](candidates, coveredGoIds);
                if (i < _perfCollectorMs.Length)
                    _perfCollectorMs[i] = (Stopwatch.GetTimestamp() - cStartTs) * ticksToMs;
                if (isExclusive)
                {
                    exclusive = true;
                    collectorCount = i + 1;
                    break;
                }
            }

            if (!exclusive)
            {
                long sStartTs = Stopwatch.GetTimestamp();
                CollectSpecialControls(candidates, coveredGoIds);
                long stdStartTs = Stopwatch.GetTimestamp();
                specialMs = (stdStartTs - sStartTs) * ticksToMs;
                CollectStandardSelectables(candidates, coveredGoIds);
                stdMs = (Stopwatch.GetTimestamp() - stdStartTs) * ticksToMs;
            }

            candidateCount = candidates.Count;
            if (candidateCount == 0)
            {
                _index = -1;
                return _items;
            }

            long sortStartTs = Stopwatch.GetTimestamp();
            int maxPriority = candidates.Max(c => c.LayerPriority);
            int maxBoost = maxPriority / 10000;
            // Never let permanent higher-sorting HUD bars (e.g. UIBar at sortingOrder 11) hide base-scene controls
            // when no modal overlay is active (maxBoost == 0).
            var topLayer = (maxBoost == 0
                    ? candidates.Where(c => c.LayerPriority < 10000)
                    : candidates.Where(c => c.LayerPriority / 10000 == maxBoost))
                .OrderBy(c => c.SortGroup)
                .ThenBy(c => c.SortOrder)
                .ThenByDescending(c => MathF.Round(c.ScreenY / 24f))
                .ThenBy(c => c.ScreenX)
                .ToList();

            foreach (var postFilter in _postLayerFilters)
                postFilter(topLayer, maxBoost);

            _items.AddRange(topLayer);
            if (_items.Count == 0)
            {
                _index = -1;
                sortMs = (Stopwatch.GetTimestamp() - sortStartTs) * ticksToMs;
                return _items;
            }

            if (preferredKind.HasValue)
            {
                int prefIdx = _items.FindIndex(x => x.Kind == preferredKind.Value && x.IsInteractable);
                if (prefIdx < 0)
                    prefIdx = _items.FindIndex(x => x.Kind == preferredKind.Value);
                if (prefIdx >= 0)
                {
                    _index = prefIdx;
                    sortMs = (Stopwatch.GetTimestamp() - sortStartTs) * ticksToMs;
                    return _items;
                }
            }

            if (prevId != 0)
            {
                int newIdx = _items.FindIndex(x => x.InstanceId == prevId);
                if (newIdx >= 0)
                {
                    _index = newIdx;
                    sortMs = (Stopwatch.GetTimestamp() - sortStartTs) * ticksToMs;
                    return _items;
                }
            }

            // Default initial cursor lands on story choice / encounter / story next / interactable control first.
            _index = PickDefaultFocusIndex(_items);
            sortMs = (Stopwatch.GetTimestamp() - sortStartTs) * ticksToMs;
            return _items;
        }
        finally
        {
            _lastRefreshCompletedTs = Stopwatch.GetTimestamp();
            _lastRefreshTopologyVersion = _navTopologyVersion;
            _lastRefreshSelectableCount = Selectable.allSelectableCount;
            _lastRefreshScene = GetActiveSceneName();
            EndRefreshCaches();
            double totalMs = (Stopwatch.GetTimestamp() - totalStartTs) * ticksToMs;
            if (ModDebugLog.Enabled)
            {
                ModDebugLog.Write(
                    "REFRESH",
                    $"scene={_lastRefreshScene} keep={keepCurrent} prevId={prevId} idx={_index + 1}/{_items.Count} cands={candidateCount} excl={exclusive} ms={totalMs:F1}");
            }
            if (totalMs >= 150.0)
            {
                string scene = _lastRefreshScene;
                var parts = new List<string>(collectorCount);
                int n = Math.Min(collectorCount, _perfCollectorMs.Length);
                for (int i = 0; i < n; i++)
                {
                    string name = i < _specialCollectors.Count ? _specialCollectors[i].Method.Name : $"#{i}";
                    parts.Add($"{name}={_perfCollectorMs[i]:F1}ms");
                }
                _host.LogWarning(
                    $"[perf] RefreshItems={totalMs:F0}ms scene={scene} excl={exclusive} cands={candidateCount} items={_items.Count} " +
                    $"collectors=[{string.Join(", ", parts)}] special={specialMs:F1}ms std={stdMs:F1}ms sort={sortMs:F1}ms");
            }
        }
    }

    public void DumpDebugSnapshot(string reason)
    {
        RefreshItems(keepCurrent: true);
        string scene = GetActiveSceneName();
        ModDebugLog.Write("SNAP", $"=== Snapshot({reason}) scene={scene} idx={_index + 1}/{_items.Count} mouse={Input.mousePosition} ===");
        for (int i = 0; i < _items.Count; i++)
        {
            var e = _items[i];
            string goName = e.GameObject != null ? e.GameObject.name : "<null>";
            bool act = e.GameObject != null && e.GameObject.activeInHierarchy;
            ModDebugLog.Write(
                "SNAP",
                $"  [{i + 1}/{_items.Count}] {(i == _index ? "*" : " ")} kind={e.Kind} boost={e.LayerPriority} sg={e.SortGroup} so={e.SortOrder} pos=({e.ScreenX:F0},{e.ScreenY:F0}) act={act} inter={e.IsInteractable} go={goName} label={e.Label}");
        }
        if (string.Equals(scene, "AreaSelection", StringComparison.Ordinal))
            MetaMenusAndMapHandler.DumpAreaNodesDebug();
    }

    private static int PickDefaultFocusIndex(List<FocusEntry> list)
    {
        if (list.Count == 0) return -1;

        var priorityKinds = new[]
        {
            FocusKind.TutorialStep,
            FocusKind.TrailerControl,
            FocusKind.BattleCurseOption,
            FocusKind.BattleVictoryContinue,
            FocusKind.BattleDialogue,
            FocusKind.BattleTargetEnemy,
            FocusKind.StoryChoice,
            FocusKind.Encounter,
            FocusKind.BattleCard,
            FocusKind.AreaNodeItem,
            FocusKind.EventHintItem,
            FocusKind.NextStory,
            FocusKind.ShopItem,
            FocusKind.DeleteCard,
            FocusKind.AchievementShopItem,
            FocusKind.DlcItem,
            FocusKind.PortraitItem,
            FocusKind.EndingPrimary,
            FocusKind.MainMenuPrimary,
            FocusKind.LoadingStart,
        };

        foreach (var k in priorityKinds)
        {
            int idx = list.FindIndex(e => e.Kind == k && e.IsInteractable);
            if (idx >= 0) return idx;
        }

        int nonCloseNonOption = list.FindIndex(e =>
            e.IsInteractable &&
            !GameLocale.IsCloseLabel(e.Label) &&
            (e.Selectable == null || e.Selectable.GetComponentInParent<OptionButton>() == null));
        if (nonCloseNonOption >= 0) return nonCloseNonOption;

        int nonCloseInteractive = list.FindIndex(e => e.IsInteractable && !GameLocale.IsCloseLabel(e.Label));
        if (nonCloseInteractive >= 0) return nonCloseInteractive;

        int firstInteractive = list.FindIndex(e => e.IsInteractable);
        return firstInteractive >= 0 ? firstInteractive : 0;
    }

    private bool CanReuseItemsForTarget(Func<int, int> computeTargetIndex, out int nextIdx)
    {
        nextIdx = -1;
        if (_items.Count == 0 || _pendingRescanAtUtc != DateTime.MinValue)
            return false;
        if (_navTopologyVersion != _lastRefreshTopologyVersion)
            return false;
        if (Selectable.allSelectableCount != _lastRefreshSelectableCount)
            return false;

        string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
        if (!string.Equals(scene, _lastRefreshScene, StringComparison.Ordinal))
            return false;
        // Generation's CharacterSelect portraits can finish fading in without changing Selectable.allSelectableCount;
        // never reuse a Generation snapshot that missed portraits on the CharacterSelect step.
        if (string.Equals(scene, "Generation", StringComparison.Ordinal) &&
            !GenerationAndMaintenanceHandler.CanReuseGenerationSnapshot(_items))
            return false;
        if (string.Equals(scene, "Battle", StringComparison.Ordinal) &&
            !BattleHandler.CanReuseBattleSnapshot(_items))
            return false;

        double elapsedMs = (Stopwatch.GetTimestamp() - _lastRefreshCompletedTs) * 1000.0 / Stopwatch.Frequency;
        double maxReuseMs = IsStableListReuseScene(scene) ? 12000.0 : 1800.0;
        if (elapsedMs < 0 || elapsedMs > maxReuseMs)
            return false;

        int candIdx = computeTargetIndex(_items.Count);
        if (candIdx < 0 || candIdx >= _items.Count)
            return false;

        var cand = _items[candIdx];
        if (cand.GameObject == null)
            return false;

        if (cand.Kind == FocusKind.AreaNodeItem)
        {
            if (!MetaMenusAndMapHandler.IsAreaNodeNavigable(cand.GameObject))
                return false;
            nextIdx = candIdx;
            return true;
        }

        if (!cand.GameObject.activeInHierarchy || !IsStrictlyVisible(cand.GameObject.transform))
            return false;
        if (cand.Selectable != null &&
            (!cand.Selectable.isActiveAndEnabled || cand.Selectable.IsInteractable() != cand.IsInteractable))
            return false;

        nextIdx = candIdx;
        return true;
    }

    private void MoveFocus(int delta) =>
        MoveFocusToTarget(count => (_index < 0 || _index >= count)
            ? (delta > 0 ? 0 : count - 1)
            : (_index + delta + count) % count);

    private void MoveFocusToEdge(bool toEnd) =>
        MoveFocusToTarget(count => toEnd ? count - 1 : 0);

    private void MoveFocusByPage(int step) =>
        MoveFocusToTarget(count =>
        {
            if (_index < 0 || _index >= count)
                return step > 0 ? Math.Min(step - 1, count - 1) : 0;
            return Math.Clamp(_index + step, 0, count - 1);
        });

    private void MoveFocusToTarget(Func<int, int> computeTargetIndex)
    {
        bool reused = CanReuseItemsForTarget(computeTargetIndex, out int fastNextIdx);
        if (reused)
        {
            _index = fastNextIdx;
        }
        else
        {
            RefreshItems(keepCurrent: true);
            if (_items.Count == 0)
            {
                ModDebugLog.Write("NAV", "no_controls after RefreshItems");
                _host.Speak(GameLocale.Nav("no_controls"), interrupt: true, channel: "focus");
                return;
            }

            _index = Math.Clamp(computeTargetIndex(_items.Count), 0, _items.Count - 1);
        }

        var entry = _items[_index];
        if (entry.GameObject == null) return;

        EnsureVisibleInScrollRect(entry.GameObject);

        try
        {
            // Keep Unity EventSystem selection detached from Buttons/Toggles so Space/Enter never double-fires Submit.
            if (!IsEditingTextField())
                EventSystem.current?.SetSelectedGameObject(null);
        }
        catch { }

        ModDebugLog.Write(
            "NAV",
            $"reused={reused} idx={_index + 1}/{_items.Count} kind={entry.Kind} go={entry.GameObject.name} act={entry.GameObject.activeInHierarchy} label={entry.Label}");

        string msg = GameLocale.FmtNav("move_fmt", new
        {
            label = FormatEntrySpeech(entry),
            index = _index + 1,
            total = _items.Count
        });
        _host.Speak(msg, interrupt: true, channel: "focus");
    }

    public bool FocusElementByInstanceId(int instanceId, Func<FocusEntry, string>? customSpeech = null, string channel = "focus")
    {
        RefreshItems(keepCurrent: false);
        int found = _items.FindIndex(x =>
            x.InstanceId == instanceId ||
            (x.GameObject != null && x.GameObject.GetInstanceID() == instanceId));
        if (found < 0)
            return false;

        _index = found;
        var entry = _items[found];
        EnsureVisibleInScrollRect(entry.GameObject);
        try
        {
            if (!IsEditingTextField())
                EventSystem.current?.SetSelectedGameObject(null);
        }
        catch { }

        string msg = customSpeech != null
            ? customSpeech(entry)
            : GameLocale.FmtNav("move_fmt", new
            {
                label = FormatEntrySpeech(entry),
                index = _index + 1,
                total = _items.Count
            });
        if (!string.IsNullOrWhiteSpace(msg))
            _host.Speak(msg, interrupt: true, channel: channel);
        return true;
    }

    public bool ToggleOptionModalHotkey()
    {
        var optRouter = UnityEngine.Object.FindObjectOfType<OptionSceneRouter>();
        if (optRouter != null && optRouter.gameObject.activeInHierarchy && IsStrictlyVisible(optRouter.transform))
        {
            BumpTopologyVersion();
            try { optRouter.ClosePopupRequest(); } catch { }
            ScheduleRescan(240);
            var afterOpt = UnityEngine.Object.FindObjectOfType<OptionPopup>();
            if (afterOpt == null || !afterOpt.gameObject.activeInHierarchy)
                _host.Speak(GameLocale.Msg("option_closed"), interrupt: true, channel: "popup");
            return true;
        }

        var optPopup = UnityEngine.Object.FindObjectOfType<OptionPopup>();
        if (optPopup != null && optPopup.gameObject.activeInHierarchy && IsStrictlyVisible(optPopup.transform))
        {
            BumpTopologyVersion();
            TryEscapeOrCloseTop();
            _host.Speak(GameLocale.Msg("option_closed"), interrupt: true, channel: "popup");
            return true;
        }

        var optBtns = UnityEngine.Object.FindObjectsOfType<OptionButton>();
        if (optBtns != null)
        {
            foreach (var ob in optBtns)
            {
                if (ob == null || !ob.gameObject.activeInHierarchy || !IsStrictlyVisible(ob.transform))
                    continue;
                var btn = ob.GetComponent<Button>() ?? ob.GetComponentInChildren<Button>(true);
                if (btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable())
                {
                    BumpTopologyVersion();
                    try { btn.onClick?.Invoke(); } catch { ob.OpenPopup(); }
                    _host.Speak(GameLocale.Msg("option_opened"), interrupt: true, channel: "popup");
                    ScheduleRescan(240);
                    return true;
                }
            }
        }

        _host.Speak(GameLocale.Msg("option_unavailable"), interrupt: true, channel: "focus");
        return true;
    }

    internal static void EnsureVisibleInScrollRect(GameObject? go)
    {
        if (go == null || !go.activeInHierarchy) return;
        try
        {
            // AreaSelection runs AreaSelectionNodeMagnetController in FixedUpdate; scrolling mapScrollRect while browsing fights magnet snap.
            if (go.GetComponentInParent<AreaSelectionController>() != null)
                return;

            var sr = go.GetComponentInParent<ScrollRect>();
            if (sr == null || !sr.isActiveAndEnabled || sr.content == null)
                return;

            var targetRt = go.GetComponent<RectTransform>();
            var content = sr.content;
            if (targetRt == null || !targetRt.IsChildOf(content))
                return;

            var viewport = sr.viewport != null ? sr.viewport : sr.GetComponent<RectTransform>();
            if (viewport == null)
                return;

            Vector3 worldCenter = targetRt.TransformPoint(targetRt.rect.center);
            Vector3 localInView = viewport.InverseTransformPoint(worldCenter);
            var viewRect = viewport.rect;
            var contentRect = content.rect;

            if (sr.horizontal && contentRect.width > viewRect.width + 1f)
            {
                if (localInView.x < viewRect.xMin + 12f || localInView.x > viewRect.xMax - 12f)
                {
                    Vector3 localInContent = content.InverseTransformPoint(worldCenter);
                    float denom = contentRect.width - viewRect.width;
                    float num = localInContent.x - contentRect.xMin - viewRect.width * 0.5f;
                    sr.horizontalNormalizedPosition = Mathf.Clamp01(num / denom);
                    _lastProgrammaticScrollUtc = DateTime.UtcNow;
                }
            }

            if (sr.vertical && contentRect.height > viewRect.height + 1f)
            {
                if (localInView.y < viewRect.yMin + 12f || localInView.y > viewRect.yMax - 12f)
                {
                    Vector3 localInContent = content.InverseTransformPoint(worldCenter);
                    float denom = contentRect.height - viewRect.height;
                    float num = localInContent.y - contentRect.yMin - viewRect.height * 0.5f;
                    sr.verticalNormalizedPosition = Mathf.Clamp01(num / denom);
                    _lastProgrammaticScrollUtc = DateTime.UtcNow;
                }
            }
        }
        catch { }
    }

    private bool TryAdjustSlider(float stepRatio)
    {
        if (_index < 0 || _index >= _items.Count) return false;
        var sel = _items[_index].Selectable;
        if (sel == null) return false;

        var slider = sel.TryCast<Slider>();
        if (slider == null) return false;

        var mgGold = slider.GetComponentInParent<MiniGame_3101408>();
        if (mgGold != null && slider.wholeNumbers && slider.maxValue > slider.minValue)
        {
            float delta = MathF.Max(1f, MathF.Round((slider.maxValue - slider.minValue) * MathF.Abs(stepRatio)));
            slider.value = Math.Clamp(slider.value + (stepRatio >= 0 ? delta : -delta), slider.minValue, slider.maxValue);
            string goldStr = RichTextCleaner.Clean(mgGold.goldAmountText?.text);
            if (string.IsNullOrWhiteSpace(goldStr))
                goldStr = Mathf.RoundToInt(slider.value).ToString();
            _host.Speak($"{GameLocale.Msg("minigame_3101408_slider")} {goldStr}", interrupt: true, channel: "focus");
            return true;
        }

        float next = Math.Clamp(slider.normalizedValue + stepRatio, 0f, 1f);
        slider.normalizedValue = next;
        int pct = Mathf.RoundToInt(slider.normalizedValue * 100f);
        _host.Speak(GameLocale.FmtNav("slider_step_fmt", new { label = ExtractSliderLabel(slider), pct }), interrupt: true, channel: "focus");
        return true;
    }

    private bool TryStepHorizontalContext(int dir)
    {
        if (_index < 0 || _index >= _items.Count) return false;
        var entry = _items[_index];
        if (entry.GameObject == null) return false;

        var genDeck = entry.GameObject.GetComponentInParent<GenerationDeckLayer>();
        if (genDeck != null && genDeck.gameObject.activeInHierarchy && IsStrictlyVisible(genDeck.transform))
        {
            var btn = dir < 0 ? genDeck.leftButton : genDeck.rightButton;
            if (btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable())
            {
                btn.onClick?.Invoke();
                ScheduleRescan(150, FocusKind.StarterPackNav);
                return true;
            }
        }
        return false;
    }

    private void ActivateCurrent()
    {
        bool prevInActivate = _inActivateCurrent;
        _inActivateCurrent = true;
        try
        {
            ActivateCurrentCore();
        }
        finally
        {
            _inActivateCurrent = prevInActivate;
            _suppressedNextActionEcho = false;
        }
    }

    private void ActivateCurrentCore()
    {
        BumpTopologyVersion();
        RefreshItems(keepCurrent: true);
        if (_items.Count == 0) return;

        if (_index < 0 || _index >= _items.Count)
            _index = 0;

        var entry = _items[_index];
        if (entry.GameObject == null || (!entry.GameObject.activeInHierarchy && entry.Kind != FocusKind.AreaNodeItem))
        {
            RefreshItems(keepCurrent: false);
            return;
        }

        ModDebugLog.Write("ACTIVATE", $"idx={_index + 1}/{_items.Count} kind={entry.Kind} go={entry.GameObject.name} inter={entry.IsInteractable} label={entry.Label}");

        if (!entry.IsInteractable)
        {
            _host.Speak(entry.DisabledReason ?? GameLocale.Nav("disabled_default"), interrupt: true, channel: "focus");
            return;
        }

        if (entry.CustomActivator != null)
        {
            EventSystem.current?.SetSelectedGameObject(null);
            string? feedback = entry.CustomActivator(entry);
            bool silent = _suppressedNextActionEcho;
            _suppressedNextActionEcho = false;
            if (!silent && !string.IsNullOrWhiteSpace(feedback))
                _host.Speak(feedback, interrupt: true, channel: "action");
            ScheduleRescan(240);
            return;
        }

        var sel = entry.Selectable;
        if (sel == null)
        {
            EventSystem.current?.SetSelectedGameObject(null);
            SendPointerClick(entry.GameObject);
            ScheduleRescan(240);
            return;
        }

        var btn = sel.TryCast<Button>();
        if (btn != null)
        {
            EventSystem.current?.SetSelectedGameObject(null);
            btn.onClick?.Invoke();
            if (!_suppressedNextActionEcho)
                _host.Speak(GameLocale.FmtNav("selected_fmt", new { label = entry.Label }), interrupt: true, channel: "action");
            _suppressedNextActionEcho = false;
            ScheduleRescan(250);
            return;
        }

        var toggle = sel.TryCast<Toggle>();
        if (toggle != null)
        {
            EventSystem.current?.SetSelectedGameObject(null);
            toggle.isOn = !toggle.isOn;
            string state = GameLocale.Nav(toggle.isOn ? "toggle_on" : "toggle_off");
            _host.Speak(GameLocale.FmtNav("checkbox_fmt", new { label = entry.Label, state }), interrupt: true, channel: "action");
            ScheduleRescan(150);
            return;
        }

        var input = sel.TryCast<TMP_InputField>();
        if (input != null)
        {
            BeginEditingTextField(input, entry.Label);
            return;
        }

        var dd = sel.TryCast<TMP_Dropdown>();
        if (dd != null)
        {
            EventSystem.current?.SetSelectedGameObject(null);
            dd.Show();
            _host.Speak(GameLocale.FmtNav("dropdown_open_fmt", new { label = entry.Label }), interrupt: true, channel: "action");
            ScheduleRescan(150);
            return;
        }

        EventSystem.current?.SetSelectedGameObject(null);
        SendPointerClick(sel.gameObject);
        ScheduleRescan(250);
    }

    internal void TryEscapeOrCloseTop()
    {
        foreach (var interceptor in _escapeInterceptors)
        {
            if (interceptor())
                return;
        }

        RefreshItems(keepCurrent: true);
        if (_items.Count > 0 && _items[0].LayerPriority >= 30000)
        {
            // Confirm/alert/warning/detail dialogs (tier 3-4) take priority over tier-2 panels below them.
            var topClose = _items.FirstOrDefault(e => e.IsInteractable && GameLocale.IsCloseLabel(e.Label));
            if (topClose != null)
            {
                _index = _items.IndexOf(topClose);
                SuppressNextActionEcho();
                ActivateCurrent();
                return;
            }
        }

        // Handle OptionSceneRouter explicitly so dirty settings prompt before closing.
        var optRouter = UnityEngine.Object.FindObjectOfType<OptionSceneRouter>();
        if (optRouter != null && optRouter.gameObject.activeInHierarchy && IsStrictlyVisible(optRouter.transform))
        {
            optRouter.ClosePopupRequest();
            ScheduleRescan(250);
            return;
        }

        var endAnim = UnityEngine.Object.FindObjectOfType<EndingPanelAnimation>();
        if (endAnim != null && endAnim.isPanelActive)
        {
            if (endAnim.isAnimationPlaying)
            {
                _host.Speak(GameLocale.Msg("ending_anim_wait"), interrupt: true, channel: "focus");
                return;
            }
            if (endAnim.backButton != null && endAnim.backButton.gameObject.activeInHierarchy &&
                endAnim.backButton.IsInteractable())
            {
                endAnim.backButton.onClick?.Invoke();
                ScheduleRescan(350);
                return;
            }
            return;
        }

        if (_items.Count > 0 && _items[0].LayerPriority >= 20000)
        {
            // Look for explicit close / cancel / no / return button inside the active top modal layer.
            var closeCandidate = _items.FirstOrDefault(e =>
                e.IsInteractable && GameLocale.IsCloseLabel(e.Label));

            if (closeCandidate != null)
            {
                _index = _items.IndexOf(closeCandidate);
                SuppressNextActionEcho();
                ActivateCurrent();
                return;
            }
        }

        try
        {
            var gm = GameManager.Instance;
            if (gm != null && gm.PopupCount > 0)
            {
                _callingClosePopupFromMod = true;
                try
                {
                    gm.ClosePopup();
                }
                finally
                {
                    _callingClosePopupFromMod = false;
                }
                ScheduleRescan(200);
                return;
            }
        }
        catch { }

        if (TryCloseActiveModalWithoutStack())
            return;

        var opt = UnityEngine.Object.FindObjectOfType<OptionButton>();
        if (opt != null && opt.gameObject.activeInHierarchy)
        {
            var btn = opt.GetComponent<Button>();
            if (btn != null && btn.IsInteractable())
            {
                btn.onClick?.Invoke();
                ScheduleRescan(250);
            }
        }
    }

    private bool TryCloseActiveModalWithoutStack()
    {
        var charInfo = UnityEngine.Object.FindObjectOfType<UIBarCharacterInfoUIController>();
        if (charInfo != null && charInfo.gameObject.activeInHierarchy && IsStrictlyVisible(charInfo.transform))
        {
            if (charInfo.closeButton != null && charInfo.closeButton.IsInteractable())
                charInfo.closeButton.onClick?.Invoke();
            else
                charInfo.gameObject.SetActive(false);
            ScheduleRescan(200);
            return true;
        }

        var unlockPops = UnityEngine.Object.FindObjectsOfType<UnlockContentsPopupObject>();
        if (unlockPops != null)
        {
            foreach (var up in unlockPops)
            {
                if (up == null || !up.gameObject.activeInHierarchy || !up.isActivated || up.isClosed || !IsStrictlyVisible(up.transform))
                    continue;
                up.ClosePopup();
                ScheduleRescan(220);
                return true;
            }
        }

        var animPopups = UnityEngine.Object.FindObjectsOfType<CloseAnimationPopup>();
        if (animPopups != null)
        {
            CloseAnimationPopup? topAnim = null;
            int topBoost = int.MinValue;
            foreach (var p in animPopups)
            {
                if (p == null || !p.gameObject.activeInHierarchy || !IsStrictlyVisible(p.transform))
                    continue;
                int boost = GetPopupPriorityBoost(p.transform);
                if (topAnim == null || boost >= topBoost)
                {
                    topAnim = p;
                    topBoost = boost;
                }
            }
            if (topAnim != null)
            {
                topAnim.ClosePopupRequest();
                ScheduleRescan(220);
                return true;
            }
        }

        var popupObjs = UnityEngine.Object.FindObjectsOfType<PopupObject>();
        if (popupObjs != null)
        {
            PopupObject? topPop = null;
            int topBoost = int.MinValue;
            foreach (var p in popupObjs)
            {
                if (p == null || !p.gameObject.activeInHierarchy || !IsStrictlyVisible(p.transform))
                    continue;
                int boost = GetPopupPriorityBoost(p.transform);
                if (topPop == null || boost >= topBoost)
                {
                    topPop = p;
                    topBoost = boost;
                }
            }
            if (topPop != null)
            {
                topPop.ClosePopup();
                ScheduleRescan(200);
                return true;
            }
        }

        var passivePop = UnityEngine.Object.FindObjectOfType<PassivePopup>();
        if (passivePop != null && passivePop.gameObject.activeInHierarchy && IsStrictlyVisible(passivePop.transform))
        {
            GenerationAndMaintenanceHandler.ClosePassivePopup(passivePop);
            ScheduleRescan(180);
            return true;
        }

        var effPop = UnityEngine.Object.FindObjectOfType<EquipmentEffectPopup>();
        if (effPop != null && effPop.gameObject.activeInHierarchy && IsStrictlyVisible(effPop.transform))
        {
            GenerationAndMaintenanceHandler.CloseEquipmentEffectPopup(effPop);
            ScheduleRescan(180);
            return true;
        }

        var equipTreeLayer = UnityEngine.Object.FindObjectOfType<EquipmentTreeLayer>();
        if (equipTreeLayer != null && equipTreeLayer.gameObject.activeInHierarchy && IsStrictlyVisible(equipTreeLayer.transform))
        {
            var goBacks = UnityEngine.Object.FindObjectsOfType<GoBack>();
            if (goBacks != null)
            {
                foreach (var gb in goBacks)
                {
                    if (gb == null || !gb.gameObject.activeInHierarchy || !IsStrictlyVisible(gb.transform))
                        continue;
                    if (gb.thisButton != null && gb.thisButton.IsInteractable())
                        gb.thisButton.onClick?.Invoke();
                    else
                        GoBack.Back(true);
                    ScheduleRescan(200);
                    return true;
                }
            }
        }

        var startEquip = UnityEngine.Object.FindObjectOfType<StartingEquipmentPopup>();
        if (startEquip != null && startEquip.gameObject.activeInHierarchy && IsStrictlyVisible(startEquip.transform))
        {
            startEquip.gameObject.SetActive(false);
            ScheduleRescan(200);
            return true;
        }

        var insideCharDrawer = UnityEngine.Object.FindObjectOfType<InsideAreaCharacterInfoController>();
        if (insideCharDrawer != null && insideCharDrawer.IsOpened && insideCharDrawer.gameObject.activeInHierarchy && IsStrictlyVisible(insideCharDrawer.transform))
        {
            if (insideCharDrawer.characterInfoButton != null && insideCharDrawer.characterInfoButton.IsInteractable())
                insideCharDrawer.characterInfoButton.onClick?.Invoke();
            else
                insideCharDrawer.OnDragRight();
            ScheduleRescan(220);
            return true;
        }

        GetActiveDlcModalRoots(out var dlcTermsPanel, out var dlcAgreePanel);
        if (dlcAgreePanel != null)
        {
            var dlcPanel = GetCachedDlcShopItemPanel();
            int buyId = dlcPanel?.dlcShopNationalChangeSetter?.agreePanelBuyButton?.GetInstanceID() ?? 0;
            if (!InvokeOtherPanelButton(dlcAgreePanel, buyId))
                dlcAgreePanel.SetActive(false);
            ScheduleRescan(200);
            return true;
        }

        if (dlcTermsPanel != null)
        {
            var dlcPanel = GetCachedDlcShopItemPanel();
            int okId = dlcPanel?.termsOkButton != null ? dlcPanel.termsOkButton.GetInstanceID() : 0;
            int linkId = dlcPanel?.termsHyperLink != null
                ? (dlcPanel.termsHyperLink.GetComponent<Button>()?.GetInstanceID() ?? 0)
                : 0;
            if (!InvokeOtherPanelButton(dlcTermsPanel, okId, linkId))
                dlcTermsPanel.SetActive(false);
            ScheduleRescan(200);
            return true;
        }

        if (StoryAndExplorationHandler.IsInsideAreaShopActive(out var activeShop) && activeShop != null &&
            activeShop.endButton != null && activeShop.endButton.gameObject.activeInHierarchy && activeShop.endButton.IsInteractable())
        {
            activeShop.endButton.onClick?.Invoke();
            return true;
        }

        var namePop = GetCachedNameInputPopup();
        if (namePop != null && namePop.nameInputPopup != null && namePop.nameInputPopup.activeInHierarchy && IsStrictlyVisible(namePop.nameInputPopup.transform))
        {
            namePop.nameInputPopup.SetActive(false);
            if (namePop.popupOpenbutton != null && namePop.popupOpenbutton.gameObject.activeInHierarchy)
                FocusElementByInstanceId(namePop.popupOpenbutton.gameObject.GetInstanceID(), _ => string.Empty);
            else
                ScheduleRescan(200);
            return true;
        }

        return false;
    }

    private static bool InvokeOtherPanelButton(GameObject root, params int[] excludeButtonIds)
    {
        var btns = root.GetComponentsInChildren<Button>(false);
        if (btns == null) return false;
        foreach (var b in btns)
        {
            if (b == null || !b.gameObject.activeInHierarchy || !b.IsInteractable())
                continue;
            int bid = b.GetInstanceID();
            bool excluded = false;
            for (int i = 0; i < excludeButtonIds.Length; i++)
            {
                if (excludeButtonIds[i] != 0 && bid == excludeButtonIds[i])
                {
                    excluded = true;
                    break;
                }
            }
            if (excluded) continue;
            b.onClick?.Invoke();
            return true;
        }
        return false;
    }

    private void CollectSpecialControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        string scene = GetActiveSceneName();
        bool anyScene = string.IsNullOrEmpty(scene);
        bool isInside = anyScene || string.Equals(scene, "InsideArea", StringComparison.Ordinal);
        bool isBattle = anyScene || string.Equals(scene, "Battle", StringComparison.Ordinal);
        bool isDifficultyScene = anyScene ||
            string.Equals(scene, "MainMenu", StringComparison.Ordinal) ||
            string.Equals(scene, "AreaSelection", StringComparison.Ordinal);
        bool isPrepScene = anyScene ||
            string.Equals(scene, "Generation", StringComparison.Ordinal) ||
            string.Equals(scene, "Maintenance", StringComparison.Ordinal);
        bool allowStoryControls = anyScene ||
            (!string.Equals(scene, "MainMenu", StringComparison.Ordinal) &&
             !string.Equals(scene, "LoadingScene", StringComparison.Ordinal) &&
             !string.Equals(scene, "Collection", StringComparison.Ordinal) &&
             !string.Equals(scene, "AchievementShop", StringComparison.Ordinal) &&
             !string.Equals(scene, "DlcShop", StringComparison.Ordinal) &&
             !string.Equals(scene, "AreaSelection", StringComparison.Ordinal) &&
             !string.Equals(scene, "Generation", StringComparison.Ordinal) &&
             !string.Equals(scene, "Maintenance", StringComparison.Ordinal));

        if (allowStoryControls)
        {
            CollectSelectionButtons(candidates, coveredGoIds);
            CollectStoryProgressionControl(candidates, coveredGoIds);
        }
        if (isInside)
        {
            CollectEncounterControls(candidates, coveredGoIds);
            CollectInsideAreaShopItems(candidates, coveredGoIds);
            CollectDeleteCardObjects(candidates, coveredGoIds);
            CollectInfoCardObjects(candidates, coveredGoIds);
        }
        if (isDifficultyScene)
            CollectDifficultyCards(candidates, coveredGoIds);
        CollectCheckBoxesAndToggleSwitches(candidates, coveredGoIds);
        CollectLongClickButtons(candidates, coveredGoIds);
        if (isInside || isBattle || isPrepScene)
            CollectCharacterInfoInspectables(candidates, coveredGoIds);
    }

    private static void CollectCharacterInfoInspectables(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var charInfo = UnityEngine.Object.FindObjectOfType<UIBarCharacterInfoUIController>();
        if (charInfo != null && charInfo.gameObject.activeInHierarchy && IsStrictlyVisible(charInfo.transform))
        {
            var dc = charInfo.GetComponentInChildren<UIBarCharacterInfoDataController>(true)
                     ?? UnityEngine.Object.FindObjectOfType<UIBarCharacterInfoDataController>();
            if (dc != null && dc.gameObject.activeInHierarchy && IsStrictlyVisible(dc.transform))
            {
                var summaryAnchor = dc.characterInfoText?.gameObject
                                    ?? dc.characterNameText?.gameObject
                                    ?? dc.statusHealthText?.gameObject
                                    ?? dc.gameObject;
                var summaryParts = new List<string>();
                string cName = RichTextCleaner.Clean(dc.characterNameText?.text);
                string cLv = RichTextCleaner.Clean(dc.characterLevelText?.text);
                string cExp = RichTextCleaner.Clean(dc.characterExpText?.text);
                string cHp = RichTextCleaner.Clean(dc.characterCurrentHealthPointText?.text);
                string cHpLabel = RichTextCleaner.Clean(dc.characterHealthPointText?.text);
                string cAp = RichTextCleaner.Clean(dc.characterCurrentActionPointText?.text);
                string cApLabel = RichTextCleaner.Clean(dc.characterActionPointText?.text);
                string cGold = RichTextCleaner.Clean(dc.characterCurrentGoldText?.text);
                string cAch = RichTextCleaner.Clean(dc.characterCurrentAchievementPointText?.text);
                string sHp = RichTextCleaner.Clean(dc.statusHealthText?.text);
                string sStr = RichTextCleaner.Clean(dc.statusStrengthText?.text);
                string sDex = RichTextCleaner.Clean(dc.statusAgilityText?.text);
                string sInt = RichTextCleaner.Clean(dc.statusIntellectText?.text);

                if (!string.IsNullOrWhiteSpace(cName)) summaryParts.Add(cName);
                if (!string.IsNullOrWhiteSpace(cLv))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.LevelString, "lv_label")} {cLv}");
                if (!string.IsNullOrWhiteSpace(cExp))
                    summaryParts.Add($"{GameLocale.Msg("exp_label")} {cExp}");
                if (!string.IsNullOrWhiteSpace(cHp))
                    summaryParts.Add($"{(string.IsNullOrWhiteSpace(cHpLabel) ? GameLocale.CleanStatLabel(c => c.HpString, "hp_label") : cHpLabel)} {cHp}");
                if (!string.IsNullOrWhiteSpace(cAp))
                    summaryParts.Add($"{(string.IsNullOrWhiteSpace(cApLabel) ? GameLocale.CleanStatLabel(c => c.ApString, "ap_label") : cApLabel)} {cAp}");
                if (!string.IsNullOrWhiteSpace(cGold))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.GoldString, "gold_label")} {cGold}");
                if (!string.IsNullOrWhiteSpace(cAch))
                    summaryParts.Add($"{GameLocale.Msg("ach_pt_label")} {cAch}");
                if (!string.IsNullOrWhiteSpace(sHp))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp")} {sHp}");
                if (!string.IsNullOrWhiteSpace(sStr))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str")} {sStr}");
                if (!string.IsNullOrWhiteSpace(sDex))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex")} {sDex}");
                if (!string.IsNullOrWhiteSpace(sInt))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int")} {sInt}");

                if (summaryParts.Count > 0)
                {
                    AppendInfoInspectable(
                        candidates,
                        coveredGoIds,
                        summaryAnchor,
                        GameLocale.FmtMsg("char_info_summary_fmt", new { detail = string.Join("，", summaryParts) }),
                        modalBoostOverride: 2);
                }

                AppendSkillInspectable(
                    candidates,
                    coveredGoIds,
                    dc.skillTitleText?.text,
                    dc.skillCooltimeText?.text,
                    dc.skillDescriptionText?.text,
                    dc.skillTitleText?.gameObject ?? dc.skillDescriptionText?.gameObject ?? dc.skillText?.gameObject,
                    modalBoostOverride: 2);

                AppendCharacterEquipmentSlots(
                    candidates,
                    coveredGoIds,
                    new[]
                    {
                        (ENUM_EQUIPMENT_PART.HEAD, (TMP_Text?)dc.equipmentHeadPartsText, (TMP_Text?)dc.equipmentHeadTitleText, (TMP_Text?)dc.equipmentHeadDescriptionText),
                        (ENUM_EQUIPMENT_PART.SHIRT, (TMP_Text?)dc.equipmentShirtPartsText, (TMP_Text?)dc.equipmentShirtTitleText, (TMP_Text?)dc.equipmentShirtDescriptionText),
                        (ENUM_EQUIPMENT_PART.PANTS, (TMP_Text?)dc.equipmentPantsPartsText, (TMP_Text?)dc.equipmentPantsTitleText, (TMP_Text?)dc.equipmentPantsDescriptionText),
                        (ENUM_EQUIPMENT_PART.WEAPON, (TMP_Text?)dc.equipmentWeaponPartsText, (TMP_Text?)dc.equipmentWeaponTitleText, (TMP_Text?)dc.equipmentWeaponDescriptionText),
                        (ENUM_EQUIPMENT_PART.TRINKET, (TMP_Text?)dc.equipmentTrinketPartsText, (TMP_Text?)dc.equipmentTrinketTitleText, (TMP_Text?)dc.equipmentTrinketDescriptionText),
                        (ENUM_EQUIPMENT_PART.ETC, (TMP_Text?)dc.equipmentEtcPartsText, (TMP_Text?)dc.equipmentEtcTitleText, (TMP_Text?)dc.equipmentEtcDescriptionText),
                    },
                    modalBoostOverride: 2);
            }
        }

        var insideDrawer = UnityEngine.Object.FindObjectOfType<InsideAreaCharacterInfoController>();
        if (insideDrawer != null && insideDrawer.IsOpened && insideDrawer.gameObject.activeInHierarchy && IsStrictlyVisible(insideDrawer.transform))
        {
            var idc = insideDrawer.insideAreaCharacterInfoDataController
                      ?? insideDrawer.GetComponentInChildren<InsideAreaCharacterInfoDataController>(true);
            if (idc != null && idc.gameObject.activeInHierarchy && IsStrictlyVisible(idc.transform))
            {
                var summaryAnchor = idc.characterNameText?.gameObject
                                    ?? idc.statusHealthText?.gameObject
                                    ?? idc.gameObject;
                var summaryParts = new List<string>();
                string cName = RichTextCleaner.Clean(idc.characterNameText?.text);
                string cLv = RichTextCleaner.Clean(idc.characterLevelText?.text);
                string cHp = RichTextCleaner.Clean(idc.characterHealthPointText?.text);
                string cAp = RichTextCleaner.Clean(idc.characterManaPointText?.text);
                string sHp = RichTextCleaner.Clean(idc.statusHealthText?.text);
                string sStr = RichTextCleaner.Clean(idc.statusStrengthText?.text);
                string sDex = RichTextCleaner.Clean(idc.statusAgilityText?.text);
                string sInt = RichTextCleaner.Clean(idc.statusIntellectText?.text);

                if (!string.IsNullOrWhiteSpace(cName)) summaryParts.Add(cName);
                if (!string.IsNullOrWhiteSpace(cLv))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.LevelString, "lv_label")} {cLv}");
                if (!string.IsNullOrWhiteSpace(cHp))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.HpString, "hp_label")} {cHp}");
                if (!string.IsNullOrWhiteSpace(cAp))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.ApString, "ap_label")} {cAp}");
                if (!string.IsNullOrWhiteSpace(sHp))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp")} {sHp}");
                if (!string.IsNullOrWhiteSpace(sStr))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str")} {sStr}");
                if (!string.IsNullOrWhiteSpace(sDex))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex")} {sDex}");
                if (!string.IsNullOrWhiteSpace(sInt))
                    summaryParts.Add($"{GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int")} {sInt}");

                if (summaryParts.Count > 0)
                {
                    AppendInfoInspectable(
                        candidates,
                        coveredGoIds,
                        summaryAnchor,
                        GameLocale.FmtMsg("char_info_summary_fmt", new { detail = string.Join("，", summaryParts) }),
                        modalBoostOverride: 1);
                }

                AppendSkillInspectable(
                    candidates,
                    coveredGoIds,
                    idc.skillTitleText?.text,
                    idc.skillCooltimeText?.text,
                    idc.skillDescriptionText?.text,
                    idc.skillTitleText?.gameObject ?? idc.skillDescriptionText?.gameObject ?? idc.skillText?.gameObject,
                    modalBoostOverride: 1);

                AppendCharacterEquipmentSlots(
                    candidates,
                    coveredGoIds,
                    new[]
                    {
                        (ENUM_EQUIPMENT_PART.HEAD, (TMP_Text?)idc.equipmentHeadPartsText, (TMP_Text?)idc.equipmentHeadTitleText, (TMP_Text?)idc.equipmentHeadDescriptionText),
                        (ENUM_EQUIPMENT_PART.SHIRT, (TMP_Text?)idc.equipmentShirtPartsText, (TMP_Text?)idc.equipmentShirtTitleText, (TMP_Text?)idc.equipmentShirtDescriptionText),
                        (ENUM_EQUIPMENT_PART.PANTS, (TMP_Text?)idc.equipmentPantsPartsText, (TMP_Text?)idc.equipmentPantsTitleText, (TMP_Text?)idc.equipmentPantsDescriptionText),
                        (ENUM_EQUIPMENT_PART.WEAPON, (TMP_Text?)idc.equipmentWeaponPartsText, (TMP_Text?)idc.equipmentWeaponTitleText, (TMP_Text?)idc.equipmentWeaponDescriptionText),
                        (ENUM_EQUIPMENT_PART.TRINKET, (TMP_Text?)idc.equipmentTrinketPartsText, (TMP_Text?)idc.equipmentTrinketTitleText, (TMP_Text?)idc.equipmentTrinketDescriptionText),
                        (ENUM_EQUIPMENT_PART.ETC, (TMP_Text?)idc.equipmentEtcPartsText, (TMP_Text?)idc.equipmentEtcTitleText, (TMP_Text?)idc.equipmentEtcDescriptionText),
                    },
                    modalBoostOverride: 1);
            }
        }

        var insideEquipCtrls = UnityEngine.Object.FindObjectsOfType<InsideAreaEquipmentInfoController>();
        if (insideEquipCtrls != null)
        {
            StoryAndExplorationHandler.IsInsideAreaShopActive(out var activeShopForEquip);
            foreach (var eqCtrl in insideEquipCtrls)
            {
                if (eqCtrl == null)
                    continue;
                var ownerShop = eqCtrl.GetComponentInParent<InsideAreaShopController>();
                bool inActiveShop = ownerShop != null && activeShopForEquip != null && ownerShop.GetInstanceID() == activeShopForEquip.GetInstanceID();
                bool isVisible = inActiveShop
                    ? IsShopNodeReachable(eqCtrl.transform, activeShopForEquip)
                    : (eqCtrl.gameObject.activeInHierarchy && IsStrictlyVisible(eqCtrl.transform));
                if (!isVisible)
                    continue;

                string detail = eqCtrl.equipmentData != null && !string.IsNullOrWhiteSpace(eqCtrl.equipmentData.Name)
                    ? DescribeEquipmentData(eqCtrl.equipmentData)
                    : string.Join("，", new[]
                    {
                        RichTextCleaner.Clean(eqCtrl.equipmentNameText?.text),
                        RichTextCleaner.Clean(eqCtrl.equipmentRarity?.text),
                        RichTextCleaner.Clean(eqCtrl.equipmentEffectDescription?.text),
                        RichTextCleaner.Clean(eqCtrl.equipmentDescription?.text)
                    }.Where(s => !string.IsNullOrWhiteSpace(s)));

                if (!string.IsNullOrWhiteSpace(detail))
                {
                    AppendInfoInspectable(
                        candidates,
                        coveredGoIds,
                        eqCtrl.equipmentNameText?.gameObject ?? eqCtrl.equipmentEffectDescription?.gameObject ?? eqCtrl.gameObject,
                        GameLocale.FmtMsg("inside_equip_detail_fmt", new { detail }),
                        modalBoostOverride: inActiveShop ? 2 : null,
                        sortGroup: inActiveShop ? 2 : 1,
                        sortOrder: inActiveShop ? 10 : 0);
                }
            }
        }

        var insideCardPops = UnityEngine.Object.FindObjectsOfType<InsideAreaInfoCardPopupObject>();
        if (insideCardPops != null)
        {
            foreach (var cip in insideCardPops)
            {
                if (cip == null || !cip.gameObject.activeInHierarchy || !IsStrictlyVisible(cip.transform))
                    continue;
                string detail = cip.cardData != null
                    ? DescribeCardData(cip.cardData)
                    : string.Join("，", new[] { RichTextCleaner.Clean(cip.name_?.text), RichTextCleaner.Clean(cip.describe?.text) }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    AppendInfoInspectable(
                        candidates,
                        coveredGoIds,
                        cip.name_?.gameObject ?? cip.describe?.gameObject ?? cip.gameObject,
                        detail,
                        modalBoostOverride: 0);
                }
            }
        }

        var describePopups = UnityEngine.Object.FindObjectsOfType<DescribePopup>();
        if (describePopups != null)
        {
            foreach (var dp in describePopups)
            {
                if (dp == null || !dp.gameObject.activeInHierarchy || !IsStrictlyVisible(dp.transform))
                    continue;
                if (dp.background != null && !dp.background.enabled)
                    continue;
                string detail = string.Join("，", new[]
                {
                    RichTextCleaner.Clean(dp.title?.text),
                    RichTextCleaner.Clean(dp.describe?.text)
                }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    AppendInfoInspectable(
                        candidates,
                        coveredGoIds,
                        dp.title?.gameObject ?? dp.describe?.gameObject ?? dp.gameObject,
                        GameLocale.FmtMsg("describe_popup_fmt", new { detail }),
                        modalBoostOverride: 0);
                }
            }
        }

        var currentEquips = UnityEngine.Object.FindObjectsOfType<CurrentEquipments>();
        if (currentEquips != null)
        {
            foreach (var ce in currentEquips)
            {
                if (ce == null || !ce.gameObject.activeInHierarchy || !IsStrictlyVisible(ce.transform))
                    continue;
                if (ce.GetComponentInParent<UIBarCharacterInfoUIController>() != null)
                    continue;
                if (ce.equipments == null) continue;

                foreach (var ceo in ce.equipments)
                {
                    if (ceo == null) continue;
                    coveredGoIds.Add(ceo.gameObject.GetInstanceID());
                    var childSels = ceo.GetComponentsInChildren<Selectable>(true);
                    if (childSels != null)
                    {
                        foreach (var cs in childSels)
                            if (cs != null) coveredGoIds.Add(cs.gameObject.GetInstanceID());
                    }

                    if (!ceo.gameObject.activeInHierarchy || !IsStrictlyVisible(ceo.transform))
                        continue;

                    string partLabel = RichTextCleaner.Clean(ceo.typeText?.text);
                    if (string.IsNullOrWhiteSpace(partLabel))
                        partLabel = GameLocale.EquipmentPartName(ceo.part);

                    string detail = string.Empty;
                    Equipment? eq = ceo.targetData;
                    if (eq != null && !string.IsNullOrWhiteSpace(eq.Name))
                    {
                        detail = FormatEquipmentSlotDetail(eq);
                    }
                    else
                    {
                        string n = RichTextCleaner.Clean(ceo.nameText?.text);
                        string d = RichTextCleaner.Clean(ceo.describeText?.text);
                        detail = string.Join("，", new[] { n, d }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    }

                    if (string.IsNullOrWhiteSpace(detail))
                        detail = GameLocale.Msg("metric_equip_empty");

                    candidates.Add(BuildEntry(
                        ceo.gameObject,
                        null,
                        FocusKind.InfoCard,
                        true,
                        GameLocale.FmtMsg("equip_slot_fmt", new { part = partLabel, detail }),
                        customActivator: e =>
                        {
                            if (eq != null && ce.popup != null)
                            {
                                try { ce.popup.OpenPopupRequest(eq); } catch { }
                            }
                            return e.Label;
                        }));
                }
            }
        }

        var buffBoxes = UnityEngine.Object.FindObjectsOfType<BuffDescriptionBox>();
        if (buffBoxes != null)
        {
            foreach (var box in buffBoxes)
            {
                if (box == null || !box.gameObject.activeInHierarchy || !IsStrictlyVisible(box.transform))
                    continue;
                string bName = RichTextCleaner.Clean(box.nameText?.text);
                string bDesc = RichTextCleaner.Clean(box.descriptionText?.text);
                if (string.IsNullOrWhiteSpace(bName) && string.IsNullOrWhiteSpace(bDesc))
                    continue;
                if (coveredGoIds.Contains(box.gameObject.GetInstanceID()))
                    continue;
                coveredGoIds.Add(box.gameObject.GetInstanceID());
                candidates.Add(BuildEntry(
                    box.gameObject,
                    null,
                    FocusKind.InfoCard,
                    true,
                    GameLocale.FmtMsg("battle_buff_row_fmt", new { name = bName, desc = bDesc }),
                    customActivator: e => e.Label));
            }
        }
    }

    private static void CollectSelectionButtons(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<SelectionButton>();
        if (arr == null) return;

        foreach (var sb in arr)
        {
            if (sb == null) continue;
            var btn = sb.button ?? sb.GetComponentInChildren<Button>(true);
            GameObject targetGo = btn != null ? btn.gameObject : sb.gameObject;
            coveredGoIds.Add(sb.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!sb.gameObject.activeInHierarchy || !IsStrictlyVisible(sb.transform))
                continue;
            if (sb.componentContainer != null && !sb.componentContainer.activeInHierarchy &&
                (sb.duplicatedComponentContainer == null || !sb.duplicatedComponentContainer.activeInHierarchy))
                continue;

            bool canClick = sb.interactable && (btn == null || (btn.isActiveAndEnabled && btn.IsInteractable()));
            if (!canClick)
                continue;

            string choiceText = RichTextCleaner.Clean(sb.buttonText != null ? sb.buttonText.text : null);
            if (string.IsNullOrWhiteSpace(choiceText))
                choiceText = RichTextCleaner.Clean(sb.storySelectionData?.text);
            if (string.IsNullOrWhiteSpace(choiceText))
                choiceText = RichTextCleaner.Clean(sb.duplicatedButtonText != null ? sb.duplicatedButtonText.text : null);
            if (string.IsNullOrWhiteSpace(choiceText))
                continue;

            string reqText = RichTextCleaner.Clean(sb.requirementText != null ? sb.requirementText.text : null);
            if (string.IsNullOrWhiteSpace(reqText))
                reqText = RichTextCleaner.Clean(sb.storySelectionData?.requirementText);

            string label = !string.IsNullOrWhiteSpace(reqText)
                ? GameLocale.FmtMsg("story_choice_req_fmt", new { choice = choiceText, req = reqText })
                : GameLocale.FmtMsg("story_choice_fmt", new { choice = choiceText });

            candidates.Add(BuildEntry(
                targetGo,
                btn,
                FocusKind.StoryChoice,
                true,
                label,
                modalBoostOverride: 0));
        }
    }

    private static void CollectEncounterControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var encArr = UnityEngine.Object.FindObjectsOfType<EventEncounterButtonObject>();
        if (encArr != null)
        {
            foreach (var eb in encArr)
            {
                if (eb == null) continue;
                coveredGoIds.Add(eb.gameObject.GetInstanceID());
                if (!eb.gameObject.activeInHierarchy || !IsStrictlyVisible(eb.transform))
                    continue;
                if (!eb.IsActive && !eb.isActive)
                    continue;

                string label = DescribeEncounterButton(eb);
                candidates.Add(BuildEntry(
                    eb.gameObject,
                    null,
                    FocusKind.Encounter,
                    true,
                    label,
                    customActivator: e =>
                    {
                        SendPointerClick(e.GameObject);
                        return GameLocale.FmtMsg("encounter_selected_fmt", new { label = e.Label });
                    },
                    modalBoostOverride: 0));
            }
        }

        var rerollArr = UnityEngine.Object.FindObjectsOfType<EventEncounterRerollButtonObject>();
        if (rerollArr != null)
        {
            foreach (var rb in rerollArr)
            {
                if (rb == null) continue;
                coveredGoIds.Add(rb.gameObject.GetInstanceID());
                if (!rb.gameObject.activeInHierarchy || !IsStrictlyVisible(rb.transform) || !rb.interactable)
                    continue;

                string cnt = RichTextCleaner.Clean(rb.rerollCountText != null ? rb.rerollCountText.text : null);
                string label = string.IsNullOrWhiteSpace(cnt)
                    ? GameLocale.Msg("story_reroll")
                    : GameLocale.FmtMsg("story_reroll_cnt_fmt", new { count = cnt });
                candidates.Add(BuildEntry(
                    rb.gameObject,
                    null,
                    FocusKind.EncounterReroll,
                    true,
                    label,
                    customActivator: e =>
                    {
                        SendPointerClick(e.GameObject);
                        return GameLocale.Msg("story_reroll");
                    },
                    modalBoostOverride: 0));
            }
        }
    }

    private void CollectStoryProgressionControl(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        // Only expose "Continue Story" if choices & encounter cards are not currently active.
        if (candidates.Any(c => c.Kind is FocusKind.StoryChoice or FocusKind.Encounter))
            return;

        var sc = UnityEngine.Object.FindObjectOfType<SentenceController>();
        if (sc == null || !sc.gameObject.activeInHierarchy) return;

        var nextArr = UnityEngine.Object.FindObjectsOfType<NextStoryScroll>();
        if (nextArr != null)
        {
            foreach (var ns in nextArr)
            {
                if (ns == null || !ns.gameObject.activeInHierarchy || !IsStrictlyVisible(ns.transform))
                    continue;
                if (ns.isEventLoading)
                    continue;

                if (ns.isInteractable)
                {
                    coveredGoIds.Add(ns.gameObject.GetInstanceID());
                    candidates.Add(BuildEntry(
                        ns.gameObject,
                        null,
                        FocusKind.NextStory,
                        true,
                        GameLocale.LiveOrTerm(null, c => c.MoveToNextAreaString, "story_move_next_event"),
                        customActivator: e =>
                        {
                            SuppressNextActionEcho();
                            SendPointerClick(e.GameObject);
                            return null;
                        },
                        modalBoostOverride: 0));
                    return;
                }
            }
        }

        if (sc.sentenceRectPointerController != null && sc.sentenceRectPointerController.gameObject.activeInHierarchy)
        {
            var tsc = sc.sentenceRectPointerController;
            coveredGoIds.Add(tsc.gameObject.GetInstanceID());
            candidates.Add(BuildEntry(
                tsc.gameObject,
                null,
                FocusKind.NextStory,
                true,
                sc.isTyping ? GameLocale.Msg("story_skip_typing") : GameLocale.Msg("story_next"),
                customActivator: e =>
                {
                    SuppressNextActionEcho();
                    try
                    {
                        if (sc.isTyping) sc.TextSkip();
                        else SendPointerClick(e.GameObject);
                    }
                    catch
                    {
                        SendPointerClick(e.GameObject);
                    }
                    return null;
                },
                modalBoostOverride: 0));
        }
    }

    private static bool IsShopNodeReachable(Transform t, InsideAreaShopController? shop)
    {
        if (shop == null || !t.IsChildOf(shop.transform))
            return IsStrictlyVisible(t);

        Transform? popupRoot = shop.shopPopup != null ? shop.shopPopup.transform : null;
        Transform? cur = t;
        while (cur != null)
        {
            if (!cur.gameObject.activeSelf)
                return false;

            var canvasComp = cur.GetComponent<Canvas>();
            if (canvasComp != null && !canvasComp.enabled)
                return false;

            bool isTweeningPopup = popupRoot != null && cur.GetInstanceID() == popupRoot.GetInstanceID();
            if (!isTweeningPopup)
            {
                Vector3 localScale = cur.localScale;
                if (Mathf.Abs(localScale.x) <= 0.0005f || Mathf.Abs(localScale.y) <= 0.0005f)
                    return false;
            }

            var cg = cur.GetComponent<CanvasGroup>();
            if (cg != null && (cg.alpha <= 0.05f || !cg.interactable))
                return false;

            cur = cur.parent;
        }
        return true;
    }

    private static void CollectInsideAreaShopItems(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        if (!StoryAndExplorationHandler.IsInsideAreaShopActive(out var activeShop) || activeShop == null)
            return;

        var items = StoryAndExplorationHandler.CollectShopItemsOrdered(activeShop);
        int playerGold = StoryAndExplorationHandler.GetShopPlayerGold(activeShop);
        int order = 0;
        foreach (var item in items)
        {
            if (item == null) continue;
            var btn = item.itemButton ?? item.GetComponentInChildren<Button>(true);
            GameObject targetGo = btn != null ? btn.gameObject : item.gameObject;
            coveredGoIds.Add(item.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());
            var childSels = item.GetComponentsInChildren<Selectable>(true);
            if (childSels != null)
            {
                foreach (var cs in childSels)
                {
                    if (cs != null)
                        coveredGoIds.Add(cs.gameObject.GetInstanceID());
                }
            }

            if (!item.gameObject.activeSelf || !IsShopNodeReachable(item.transform, activeShop))
                continue;

            bool isSoldOut = item.is_purchased;
            bool isInteractable = !isSoldOut && (btn == null || btn.IsInteractable());
            string label = DescribeShopItem(item, activeShop, playerGold: playerGold);
            candidates.Add(BuildEntry(
                targetGo,
                btn,
                FocusKind.ShopItem,
                isInteractable,
                label,
                disabledReason: isSoldOut ? GameLocale.Msg("shop_sold_out") : null,
                modalBoostOverride: 2,
                sortGroup: 0,
                sortOrder: order++));
        }

        var cardInfo = activeShop.cardListPopupCardInfoController;
        if (cardInfo != null && cardInfo.gameObject.activeSelf && cardInfo.selectedCard != null &&
            IsShopNodeReachable(cardInfo.transform, activeShop))
        {
            string cardDetail = DescribeCardData(cardInfo.selectedCard);
            if (!string.IsNullOrWhiteSpace(cardDetail))
            {
                AppendInfoInspectable(
                    candidates,
                    coveredGoIds,
                    cardInfo.cardNameText?.gameObject ?? cardInfo.cardDescriptionText?.gameObject ?? cardInfo.gameObject,
                    GameLocale.FmtMsg("shop_card_detail_fmt", new { detail = cardDetail }),
                    modalBoostOverride: 2,
                    sortGroup: 2,
                    sortOrder: 10);
            }
        }
    }

    private static void CollectDeleteCardObjects(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<InsideAreaCardObject>();
        if (arr == null) return;

        foreach (var co in arr)
        {
            if (co == null) continue;
            coveredGoIds.Add(co.gameObject.GetInstanceID());
            if (!co.gameObject.activeInHierarchy || !IsStrictlyVisible(co.transform))
                continue;

            string cardDesc = DescribeCardData(co.card);
            string state = GameLocale.Msg(co.isSelected ? "delete_card_selected" : "delete_card_unselected");
            candidates.Add(BuildEntry(
                co.gameObject,
                null,
                FocusKind.DeleteCard,
                true,
                $"{cardDesc}，{state}",
                customActivator: e =>
                {
                    SendPointerClick(e.GameObject);
                    bool nowSelected = co.isSelected;
                    string s = GameLocale.Msg(nowSelected ? "delete_card_selected" : "delete_card_canceled");
                    return GameLocale.FmtMsg("delete_card_toggle_fmt", new { state = s, name = RichTextCleaner.StripAllTags(co.card?.Name) });
                }));
        }
    }

    private static void CollectInfoCardObjects(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<InsideAreaInfoCardObject>();
        if (arr == null) return;

        foreach (var ico in arr)
        {
            if (ico == null) continue;
            coveredGoIds.Add(ico.gameObject.GetInstanceID());
            if (!ico.gameObject.activeInHierarchy || !IsStrictlyVisible(ico.transform))
                continue;

            Card? card = ico.cardObjectUI != null ? ico.cardObjectUI.cardData : null;
            string label = DescribeCardData(card);
            if (string.IsNullOrWhiteSpace(label)) label = GameLocale.Msg("card_detail_default");

            candidates.Add(BuildEntry(
                ico.gameObject,
                null,
                FocusKind.InfoCard,
                true,
                label,
                customActivator: e =>
                {
                    SendPointerClick(e.GameObject);
                    return GameLocale.FmtMsg("card_view_fmt", new { label = e.Label });
                }));
        }
    }

    internal static string GetDisabledDifficultyCardReason(SelectedDifficultyPopup? sd)
    {
        if (sd == null) return string.Empty;
        if (sd.difficultyChangeWarningText != null && sd.difficultyChangeWarningText.gameObject.activeInHierarchy)
        {
            string warn = RichTextCleaner.Clean(sd.difficultyChangeWarningText.text);
            if (!string.IsNullOrWhiteSpace(warn))
                return warn;
        }

        var locker = sd.GetComponent<DifficultyPopupButtonLocker>();
        if (locker != null && locker.warningText != null && locker.warningText.gameObject.activeInHierarchy)
        {
            string lockWarn = RichTextCleaner.Clean(locker.warningText.text);
            if (!string.IsNullOrWhiteSpace(lockWarn))
                return lockWarn;
        }

        return string.Empty;
    }

    private static void CollectDifficultyCards(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<SelectedDifficultyPopup>();
        if (arr == null) return;

        ENUM_DIFFICULTY curDiff = default;
        bool hasCurrentDiff = false;
        try
        {
            curDiff = SettingManager.CurrentDifficulty;
            hasCurrentDiff = true;
        }
        catch { }

        foreach (var sd in arr)
        {
            if (sd == null) continue;
            var btn = sd.button ?? sd.GetComponentInChildren<Button>(true);
            coveredGoIds.Add(sd.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!sd.gameObject.activeInHierarchy || !IsStrictlyVisible(sd.transform))
                continue;
            if (btn == null || !btn.gameObject.activeInHierarchy)
                continue;

            bool isInteractable = btn.IsInteractable();
            string title = RichTextCleaner.Clean(sd.titleText?.text);
            if (string.IsNullOrWhiteSpace(title))
                title = GameLocale.DifficultyName(sd.difficulty);
            if (hasCurrentDiff && sd.difficulty == curDiff)
                title = GameLocale.FmtMsg("difficulty_card_selected_fmt", new { title });

            string desc = RichTextCleaner.Clean(sd.DescriptionText?.text);
            if (string.IsNullOrWhiteSpace(desc))
                desc = GameLocale.DifficultySummaryDescription(sd.difficulty);

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
            if (!string.IsNullOrWhiteSpace(desc)) parts.Add(desc);

            var helpOpener = sd.GetComponentInChildren<DifficultyPopupButtonHelpPopupOpener>(false);
            if (helpOpener != null && helpOpener.gameObject.activeInHierarchy)
            {
                string ruleDesc = GameLocale.DifficultyRuleDescription(helpOpener.targetDifficulty);
                if (!string.IsNullOrWhiteSpace(ruleDesc) &&
                    !parts.Any(p => p.Contains(ruleDesc, StringComparison.Ordinal)))
                    parts.Add(ruleDesc);
            }

            string warn = GetDisabledDifficultyCardReason(sd);
            if (isInteractable && !string.IsNullOrWhiteSpace(warn))
                parts.Add(warn);

            string? disabledReason = !isInteractable
                ? (string.IsNullOrWhiteSpace(warn) ? GameLocale.Nav("disabled_default") : warn)
                : null;

            string label = parts.Count > 0 ? string.Join("，", parts) : GameLocale.DifficultyName(sd.difficulty);
            candidates.Add(BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.Selectable,
                isInteractable,
                label,
                disabledReason: disabledReason,
                sortGroup: 0,
                sortOrder: (int)sd.difficulty));
        }
    }

    private static void CollectCheckBoxesAndToggleSwitches(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var checks = UnityEngine.Object.FindObjectsOfType<CheckBoxButton>();
        if (checks != null)
        {
            foreach (var cb in checks)
            {
                if (cb == null) continue;
                coveredGoIds.Add(cb.gameObject.GetInstanceID());
                if (!cb.gameObject.activeInHierarchy || !IsStrictlyVisible(cb.transform) || !cb.Interactable)
                    continue;
                string label = ExtractGameObjectLabel(cb.gameObject);
                string initState = GameLocale.Nav(cb.IsChecked ? "toggle_on" : "toggle_off");
                candidates.Add(BuildEntry(
                    cb.gameObject,
                    null,
                    FocusKind.Selectable,
                    true,
                    GameLocale.FmtNav("checkbox_fmt", new { label, state = initState }),
                    customActivator: e =>
                    {
                        SendPointerDownAndClick(e.GameObject);
                        string newState = GameLocale.Nav(cb.IsChecked ? "toggle_on" : "toggle_off");
                        return GameLocale.FmtNav("checkbox_fmt", new { label, state = newState });
                    }));
            }
        }

        var switches = UnityEngine.Object.FindObjectsOfType<Christina.UI.ToggleSwitch>();
        if (switches != null)
        {
            foreach (var ts in switches)
            {
                if (ts == null) continue;
                coveredGoIds.Add(ts.gameObject.GetInstanceID());
                if (!ts.gameObject.activeInHierarchy || !IsStrictlyVisible(ts.transform))
                    continue;
                string label = ExtractGameObjectLabel(ts.gameObject);
                if (string.IsNullOrWhiteSpace(label))
                    label = GameLocale.HumanizeObjectName(ts.gameObject.name);
                string initState = GameLocale.Nav(ts.CurrentValue ? "state_on" : "state_off");
                candidates.Add(BuildEntry(
                    ts.gameObject,
                    null,
                    FocusKind.Selectable,
                    true,
                    GameLocale.FmtNav("checkbox_fmt", new { label, state = initState }),
                    customActivator: e =>
                    {
                        SendPointerClick(e.GameObject);
                        string newState = GameLocale.Nav(ts.CurrentValue ? "state_on" : "state_off");
                        return GameLocale.FmtNav("checkbox_fmt", new { label, state = newState });
                    }));
            }
        }
    }

    internal static void AppendInfoInspectable(
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        GameObject? anchor,
        string label,
        int? modalBoostOverride = null,
        int sortGroup = 1,
        int sortOrder = 0)
    {
        if (anchor == null || string.IsNullOrWhiteSpace(label) || coveredGoIds.Contains(anchor.GetInstanceID()))
            return;
        coveredGoIds.Add(anchor.GetInstanceID());
        candidates.Add(BuildEntry(
            anchor,
            null,
            FocusKind.InfoCard,
            true,
            label,
            customActivator: e => e.Label,
            modalBoostOverride: modalBoostOverride,
            sortGroup: sortGroup,
            sortOrder: sortOrder));
    }

    private static void AppendSkillInspectable(
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        string? rawTitle,
        string? rawCooldown,
        string? rawDesc,
        GameObject? anchor,
        int modalBoostOverride)
    {
        string skTitle = RichTextCleaner.Clean(rawTitle);
        if (string.IsNullOrWhiteSpace(skTitle) || anchor == null)
            return;
        string skCd = RichTextCleaner.Clean(rawCooldown);
        string skDesc = RichTextCleaner.Clean(rawDesc);
        string skDetail = string.Join("，", new[] { skTitle, skCd, skDesc }.Where(s => !string.IsNullOrWhiteSpace(s)));
        AppendInfoInspectable(
            candidates,
            coveredGoIds,
            anchor,
            GameLocale.FmtMsg("char_info_skill_fmt", new { detail = skDetail }),
            modalBoostOverride);
    }

    private static void AppendCharacterEquipmentSlots(
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        (ENUM_EQUIPMENT_PART Part, TMP_Text? PartTxt, TMP_Text? TitleTxt, TMP_Text? DescTxt)[] slotDefs,
        int modalBoostOverride)
    {
        PlayerInfo? p = GetCachedPlayerInfo();

        foreach (var slot in slotDefs)
        {
            var anchor = slot.TitleTxt?.gameObject ?? slot.PartTxt?.gameObject ?? slot.DescTxt?.gameObject;
            if (anchor == null || coveredGoIds.Contains(anchor.GetInstanceID()))
                continue;

            string partLabel = RichTextCleaner.Clean(slot.PartTxt?.text);
            if (string.IsNullOrWhiteSpace(partLabel))
                partLabel = GameLocale.EquipmentPartName(slot.Part);

            string detail = string.Empty;
            try
            {
                if (p?.equipmentStatusDict != null && p.equipmentStatusDict.ContainsKey(slot.Part))
                {
                    var eq = p.equipmentStatusDict[slot.Part];
                    if (eq != null && !string.IsNullOrWhiteSpace(eq.Name))
                    {
                        detail = FormatEquipmentSlotDetail(eq);
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(detail))
            {
                string t = RichTextCleaner.Clean(slot.TitleTxt?.text);
                string d = RichTextCleaner.Clean(slot.DescTxt?.text);
                detail = string.Join("，", new[] { t, d }.Where(s => !string.IsNullOrWhiteSpace(s)));
            }

            if (string.IsNullOrWhiteSpace(detail))
                detail = GameLocale.Msg("metric_equip_empty");

            AppendInfoInspectable(
                candidates,
                coveredGoIds,
                anchor,
                GameLocale.FmtMsg("equip_slot_fmt", new { part = partLabel, detail }),
                modalBoostOverride);
        }
    }

    private static void CollectLongClickButtons(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<LongClickButton>();
        if (arr == null) return;

        foreach (var lcb in arr)
        {
            if (lcb == null) continue;
            if (coveredGoIds.Contains(lcb.gameObject.GetInstanceID())) continue;
            coveredGoIds.Add(lcb.gameObject.GetInstanceID());
            if (!lcb.gameObject.activeInHierarchy || !IsStrictlyVisible(lcb.transform) || !lcb.Interactable || !lcb.interactable)
                continue;

            string label = ExtractGameObjectLabel(lcb.gameObject);
            if (string.IsNullOrWhiteSpace(label))
                label = GameLocale.HumanizeObjectName(lcb.gameObject.name);

            var capturedLcb = lcb;
            candidates.Add(BuildEntry(
                lcb.gameObject,
                null,
                FocusKind.Selectable,
                true,
                label,
                customActivator: e =>
                {
                    try { capturedLcb.OnClick?.Invoke(); } catch { }
                    try { capturedLcb.onClick?.Invoke(); } catch { }
                    return GameLocale.FmtNav("selected_fmt", new { label = e.Label });
                }));
        }
    }

    private static void CollectStandardSelectables(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var rawArr = Selectable.allSelectablesArray;
        int rawCount = Selectable.allSelectableCount;
        if (rawArr == null || rawCount <= 0) return;

        string scene = GetActiveSceneName();
        var loadingMgr = string.Equals(scene, "LoadingScene", StringComparison.Ordinal) || string.IsNullOrEmpty(scene)
            ? UnityEngine.Object.FindObjectOfType<LoadingSceneManager>()
            : null;
        int? loadingStartBtnId = loadingMgr != null && loadingMgr.gameStartButton != null
            ? loadingMgr.gameStartButton.gameObject.GetInstanceID()
            : null;

        HashSet<int>? mainMenuPrimaryIds = null;
        var mainMenuText = string.Equals(scene, "MainMenu", StringComparison.Ordinal) || string.IsNullOrEmpty(scene)
            ? UnityEngine.Object.FindObjectOfType<MainMenuUIText>()
            : null;
        if (mainMenuText != null)
        {
            mainMenuPrimaryIds = new HashSet<int>();
            AddOwnerSelectableId(mainMenuPrimaryIds, mainMenuText.newGameText);
            AddOwnerSelectableId(mainMenuPrimaryIds, mainMenuText.savedGameText);
            AddOwnerSelectableId(mainMenuPrimaryIds, mainMenuText.abandonGameText);
        }

        StoryAndExplorationHandler.IsInsideAreaShopActive(out var activeShop);
        int limit = Math.Min(rawArr.Length, rawCount);
        for (int i = 0; i < limit; i++)
        {
            Selectable? sel = rawArr[i];
            if (sel == null || !sel.isActiveAndEnabled || !sel.gameObject.activeInHierarchy)
                continue;
            int selId = sel.gameObject.GetInstanceID();
            if (coveredGoIds.Contains(selId))
                continue;
            bool inActiveShop = activeShop != null && sel.transform.IsChildOf(activeShop.transform);
            bool isLoadingStart = loadingStartBtnId.HasValue && selId == loadingStartBtnId.Value;
            if (!isLoadingStart && !(inActiveShop ? IsShopNodeReachable(sel.transform, activeShop) : IsStrictlyVisible(sel.transform)))
                continue;

            var rt = sel.GetComponent<RectTransform>();
            if (rt == null) continue;

            bool isInteractable = sel.IsInteractable();
            if (!isInteractable && !ShouldIncludeDisabledSelectable(sel))
                continue;

            bool isMainPrimary = mainMenuPrimaryIds != null && mainMenuPrimaryIds.Contains(selId);
            bool isNotice = sel.GetComponent<NoticeObject>() != null || sel.GetComponentInParent<NoticeObject>() != null;
            bool isOptionButton = sel.GetComponent<OptionButton>() != null || sel.GetComponentInParent<OptionButton>() != null;
            bool isLayerTab = TryGetLayerSwitcherButtonInfo(sel, out _, out _, out int tabIdx, out _);
            if (!isLoadingStart && !isNotice && IsContainerOrHistorySelectable(sel))
                continue;

            string label = isLoadingStart ? GameLocale.LoadingReadyText(loadingMgr) : ExtractSelectableName(sel);
            if (!isLoadingStart && !isNotice && IsBackdropButton(sel, rt, label))
                continue;

            string fullDesc = DescribeSelectableCore(sel, label);
            FocusKind kind = isLoadingStart
                ? FocusKind.LoadingStart
                : (isMainPrimary ? FocusKind.MainMenuPrimary : FocusKind.Selectable);
            int sortGroup = (isMainPrimary || isLayerTab) ? 0 : ((isNotice || isOptionButton) ? 2 : 1);
            int sortOrder = 0;
            if (inActiveShop && activeShop != null)
            {
                int instId = sel.GetInstanceID();
                if (activeShop.buyButton != null && activeShop.buyButton.GetInstanceID() == instId)
                {
                    sortGroup = 1;
                    sortOrder = 0;
                }
                else if (activeShop.endButton != null && activeShop.endButton.GetInstanceID() == instId)
                {
                    sortGroup = 1;
                    sortOrder = 1;
                }
                else if ((activeShop.cardListPopupCardInfoController?.buffBoxButton != null &&
                          activeShop.cardListPopupCardInfoController.buffBoxButton.GetInstanceID() == instId) ||
                         (activeShop.insideAreaEquipmentInfoController?.buffBoxButton != null &&
                          activeShop.insideAreaEquipmentInfoController.buffBoxButton.GetInstanceID() == instId))
                {
                    sortGroup = 2;
                    sortOrder = 5;
                }
                else
                {
                    sortGroup = 2;
                    sortOrder = 20;
                }
            }
            else if (GenerationAndMaintenanceHandler.TryClassifyStandardPrepControl(sel, isLayerTab, tabIdx, isOptionButton, isNotice, out int prepGroup, out int prepOrder))
            {
                sortGroup = prepGroup;
                sortOrder = prepOrder;
            }
            else
            {
                var namePop = sel.GetComponentInParent<NameInputPopup>();
                if (namePop != null && namePop.nameInputPopup != null && namePop.nameInputPopup.activeInHierarchy &&
                    sel.transform.IsChildOf(namePop.nameInputPopup.transform))
                {
                    int instId = sel.GetInstanceID();
                    if (namePop.nameInputField != null && namePop.nameInputField.GetInstanceID() == instId)
                    {
                        sortGroup = 0;
                        sortOrder = 0;
                    }
                    else if (namePop.confirmButton != null && namePop.confirmButton.GetInstanceID() == instId)
                    {
                        sortGroup = 1;
                        sortOrder = 0;
                    }
                    else if (namePop.randomNameButton != null && namePop.randomNameButton.GetInstanceID() == instId)
                    {
                        sortGroup = 1;
                        sortOrder = 1;
                    }
                }
                else
                {
                    var portraitPop = sel.GetComponentInParent<GenerationPortraitPopup>();
                    if (portraitPop != null)
                    {
                        int instId = sel.GetInstanceID();
                        if (portraitPop.characterSelectionButton != null &&
                            portraitPop.characterSelectionButton.GetInstanceID() == instId)
                        {
                            sortGroup = 1;
                            sortOrder = 0;
                        }
                        else if (GameLocale.IsCloseLabel(label))
                        {
                            sortGroup = 2;
                            sortOrder = 0;
                        }
                    }
                }
            }

            candidates.Add(BuildEntry(
                sel.gameObject,
                sel,
                kind,
                isInteractable,
                fullDesc,
                disabledReason: !isInteractable
                    ? GetDisabledSelectableReason(sel)
                    : null,
                sortGroup: sortGroup,
                sortOrder: sortOrder));
        }
    }

    private static bool IsOptionRadioButton(Selectable? sel)
    {
        if (sel == null) return false;
        var opt = sel.GetComponentInParent<OptionPopup>();
        if (opt == null) return false;

        int id = sel.GetInstanceID();
        if ((opt.textSizeButton_Small != null && opt.textSizeButton_Small.GetInstanceID() == id) ||
            (opt.textSizeButton_Medium != null && opt.textSizeButton_Medium.GetInstanceID() == id) ||
            (opt.textSizeButton_Large != null && opt.textSizeButton_Large.GetInstanceID() == id) ||
            (opt.textSpeedButton_Slow != null && opt.textSpeedButton_Slow.GetInstanceID() == id) ||
            (opt.textSpeedButton_Average != null && opt.textSpeedButton_Average.GetInstanceID() == id) ||
            (opt.textSpeedButton_Fast != null && opt.textSpeedButton_Fast.GetInstanceID() == id) ||
            (opt.postprocessingOnButton != null && opt.postprocessingOnButton.GetInstanceID() == id) ||
            (opt.postprocessingOffButton != null && opt.postprocessingOffButton.GetInstanceID() == id))
            return true;

        var pc = opt.TryCast<OptionPopup_PC>();
        if (pc != null &&
            ((pc.vsyncOnButton != null && pc.vsyncOnButton.GetInstanceID() == id) ||
             (pc.vsyncOffButton != null && pc.vsyncOffButton.GetInstanceID() == id)))
            return true;

        return false;
    }

    private static void AddOwnerSelectableId(HashSet<int> set, Component? comp)
    {
        if (comp == null) return;
        Transform? cur = comp.transform;
        while (cur != null)
        {
            var owner = cur.GetComponent<Selectable>();
            if (owner != null)
            {
                set.Add(owner.gameObject.GetInstanceID());
                return;
            }
            cur = cur.parent;
        }
    }

    private static bool ShouldIncludeDisabledSelectable(Selectable sel)
    {
        // User A1: only currently-selected setting buttons in OptionPopup remain readable when non-interactable.
        if (sel.GetComponentInParent<OptionPopup>() != null)
            return true;
        if (sel.GetComponent<GenerationPortraitButton>() != null || sel.GetComponentInParent<GenerationPortraitButton>() != null)
            return true;
        if (TryGetLayerSwitcherButtonInfo(sel, out _, out bool isCurTab) && isCurTab)
            return true;
        return TryGetDisabledPopupButtonReason(sel, out _);
    }

    private static string GetDisabledSelectableReason(Selectable sel)
    {
        if (IsOptionRadioButton(sel) || (TryGetLayerSwitcherButtonInfo(sel, out _, out bool isCurTab) && isCurTab))
            return GameLocale.Nav("disabled_selected");
        if (sel.GetComponentInParent<OptionPopup>() != null)
            return GameLocale.Msg("option_ending_disabled");
        if (TryGetDisabledPopupButtonReason(sel, out string popupReason))
            return popupReason;
        return GameLocale.Nav("disabled_default");
    }

    private static bool TryGetDisabledPopupButtonReason(Selectable? sel, out string reason)
    {
        reason = string.Empty;
        if (sel == null)
            return false;

        int id = sel.GetInstanceID();

        static bool TryMatch(
            int targetId,
            Button? btn,
            TMP_Text? primary,
            TMP_Text? secondary,
            out string r)
        {
            if (btn == null || btn.GetInstanceID() != targetId)
            {
                r = string.Empty;
                return false;
            }
            r = FirstNonEmptyCleanText(primary, secondary, "purchase_disabled_fallback");
            return true;
        }

        static bool TryMatchAchAlert(
            int targetId,
            Button? btn,
            TMP_Text? primary,
            out string r)
        {
            if (!TryMatch(targetId, btn, primary, null, out r))
                return false;
            r = MetaMenusAndMapHandler.NormalizeAchievementAlertText(r);
            return true;
        }

        var psNode = sel.GetComponentInParent<PassiveSkillNodeObject>();
        if (psNode != null && psNode.skillButton != null && psNode.skillButton.gameObject.GetInstanceID() == id)
        {
            string passiveReason = GenerationAndMaintenanceHandler.GetDisabledPassiveNodeReason(psNode);
            if (!string.IsNullOrWhiteSpace(passiveReason))
            {
                reason = passiveReason;
                return true;
            }
        }

        var eqPop = sel.GetComponentInParent<EquipmentPopupObject>();
        if (eqPop != null && TryMatch(id, eqPop.equipButton, eqPop.alarmText, eqPop.equipButtonText, out reason))
        {
            string extra = GenerationAndMaintenanceHandler.GetDisabledEquipmentPopupDetail(eqPop);
            if (!string.IsNullOrWhiteSpace(extra) && !reason.Contains(extra, StringComparison.Ordinal))
                reason = GameLocale.FmtMsg("prep_popup_reason_detail_fmt", new { @base = reason, detail = extra });
            return true;
        }

        var skPop = sel.GetComponentInParent<SkillPopupObject>();
        if (skPop != null && TryMatch(id, skPop.skillActivationButton, skPop.alarmText, skPop.skillButtonText, out reason))
        {
            string extra = GenerationAndMaintenanceHandler.GetDisabledSkillPopupDetail(skPop);
            if (!string.IsNullOrWhiteSpace(extra) && !reason.Contains(extra, StringComparison.Ordinal))
                reason = GameLocale.FmtMsg("prep_popup_reason_detail_fmt", new { @base = reason, detail = extra });
            return true;
        }

        var achEq = sel.GetComponentInParent<AchievementShopEquipmentPopup>();
        if (achEq != null && TryMatchAchAlert(id, achEq.purchaseButton, achEq.alertText, out reason))
            return true;

        var startEqPop = sel.GetComponentInParent<StartingEquipmentPopup>();
        if (startEqPop != null)
        {
            if (TryMatch(id, startEqPop.openBoxButton, startEqPop.alertText, startEqPop.openBoxButtonText, out reason))
                return true;
            if (TryMatch(id, startEqPop.equipButton, startEqPop.alertText, startEqPop.equipButtonText, out reason))
                return true;
        }

        var genPortPop = sel.GetComponentInParent<GenerationPortraitPopup>();
        if (genPortPop != null && genPortPop.characterSelectionButton != null &&
            genPortPop.characterSelectionButton.GetInstanceID() == id)
        {
            string? req = RichTextCleaner.Clean(genPortPop.characterNotUnlockedText?.text);
            if (string.IsNullOrWhiteSpace(req))
                req = RichTextCleaner.StripAllTags(genPortPop.clickedPortrait?.unlockRequirementText);
            reason = string.IsNullOrWhiteSpace(req)
                ? FirstNonEmptyCleanText(genPortPop.characterNotUnlockedText, genPortPop.characterSelectionButtonText, "meta_shop_status_locked")
                : req;
            return true;
        }

        var achLocker = sel.GetComponent<AchievementShopButtonLocker>() ?? sel.GetComponentInParent<AchievementShopButtonLocker>();
        if (achLocker != null && achLocker.warnigText != null && achLocker.warnigText.gameObject.activeInHierarchy)
        {
            string warn = RichTextCleaner.Clean(achLocker.warnigText.text);
            if (!string.IsNullOrWhiteSpace(warn))
            {
                reason = warn;
                return true;
            }
        }

        var achSk = sel.GetComponentInParent<AchievementShopSkillPopup>();
        if (achSk != null && TryMatchAchAlert(id, achSk.purchaseButton, achSk.alertText, out reason))
            return true;

        var achPo = sel.GetComponentInParent<AchievementShopPortraitPopup>();
        if (achPo != null && TryMatchAchAlert(id, achPo.purchaseButton, achPo.alertText, out reason))
            return true;

        var achPk = sel.GetComponentInParent<AchievementShopStarterPackPopup>();
        if (achPk != null && TryMatchAchAlert(id, achPk.purchaseButton, achPk.alertText, out reason))
            return true;

        var insideShop = sel.GetComponentInParent<InsideAreaShopController>();
        if (insideShop != null && insideShop.buyButton != null && insideShop.buyButton.GetInstanceID() == id)
        {
            if (insideShop.currentItem == null)
            {
                reason = GameLocale.Msg("shop_buy_disabled_no_selection");
                return true;
            }
            if (insideShop.currentItem.is_purchased)
            {
                reason = GameLocale.Msg("shop_sold_out");
                return true;
            }
            int cost = StoryAndExplorationHandler.GetShopItemCost(insideShop.currentItem);
            int gold = StoryAndExplorationHandler.GetShopPlayerGold(insideShop);
            reason = (cost > 0 && gold < cost)
                ? GameLocale.FmtMsg("shop_buy_disabled_no_gold_fmt", new { cost, gold })
                : GameLocale.Msg("shop_buy_disabled_fallback");
            return true;
        }

        var diffCard = sel.GetComponent<SelectedDifficultyPopup>() ?? sel.GetComponentInParent<SelectedDifficultyPopup>();
        if (diffCard != null)
        {
            string diffWarn = GetDisabledDifficultyCardReason(diffCard);
            reason = string.IsNullOrWhiteSpace(diffWarn) ? GameLocale.Nav("disabled_default") : diffWarn;
            return true;
        }

        return false;
    }

    private static string FirstNonEmptyCleanText(TMP_Text? primary, TMP_Text? secondary, string fallbackMsgKey)
    {
        if (primary != null && primary.gameObject.activeInHierarchy)
        {
            string s = RichTextCleaner.Clean(primary.text);
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        }
        if (secondary != null && secondary.gameObject.activeInHierarchy)
        {
            string s = RichTextCleaner.Clean(secondary.text);
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        }
        return GameLocale.Msg(fallbackMsgKey);
    }

    internal static FocusEntry BuildEntry(
        GameObject go,
        Selectable? sel,
        FocusKind kind,
        bool isInteractable,
        string label,
        string? disabledReason = null,
        Func<FocusEntry, string?>? customActivator = null,
        int? modalBoostOverride = null,
        int sortGroup = 1,
        int sortOrder = 0)
    {
        Canvas? canvas = go.GetComponentInParent<Canvas>();
        int sortOrderCanvas = EffectiveSortingOrder(canvas);
        int modalBoost = modalBoostOverride ?? GetPopupPriorityBoost(go.transform);
        int priority = modalBoost * 10000 + sortOrderCanvas;

        var rt = go.GetComponent<RectTransform>();
        Vector3 screenPos = rt != null ? GetScreenPosition(rt, canvas) : go.transform.position;

        return new FocusEntry
        {
            InstanceId = go.GetInstanceID(),
            GameObject = go,
            Selectable = sel,
            Kind = kind,
            LayerPriority = priority,
            SortGroup = sortGroup,
            SortOrder = sortOrder,
            ScreenY = screenPos.y,
            ScreenX = screenPos.x,
            IsInteractable = isInteractable,
            Label = label,
            DisabledReason = disabledReason,
            CustomActivator = customActivator
        };
    }

    private static int EffectiveSortingOrder(Canvas? canvas)
    {
        Canvas? cur = canvas;
        while (cur != null)
        {
            if (cur.isRootCanvas || cur.overrideSorting)
                return cur.sortingOrder;
            cur = cur.transform.parent != null ? cur.transform.parent.GetComponentInParent<Canvas>() : null;
        }
        return canvas != null ? canvas.sortingOrder : 0;
    }

    private static string FormatEntrySpeech(FocusEntry entry)
    {
        if (!entry.IsInteractable)
        {
            if (entry.Kind == FocusKind.BattleSkill || entry.Kind == FocusKind.PortraitItem)
                return entry.Label;
            if (!string.IsNullOrWhiteSpace(entry.DisabledReason) &&
                entry.DisabledReason == GameLocale.Msg("start_equip_slot_locked_reason"))
                return entry.Label;

            string apTag = GameLocale.Nav("disabled_ap");
            string unusableTag = GameLocale.Nav("disabled_unusable");
            string selTag = GameLocale.Nav("disabled_selected");
            string unavailTag = GameLocale.Msg("option_disabled_tag");
            if (entry.Label.Contains(apTag, StringComparison.Ordinal) ||
                entry.Label.Contains(unusableTag, StringComparison.Ordinal) ||
                entry.Label.Contains(selTag, StringComparison.Ordinal) ||
                entry.Label.Contains(unavailTag, StringComparison.Ordinal))
                return entry.Label;

            if (entry.Kind == FocusKind.BattleCard)
                return GameLocale.FmtNav("suffix_ap", new { label = entry.Label, tag = apTag });

            if (TryGetLayerSwitcherButtonInfo(entry.Selectable, out _, out _))
                return entry.Label;

            if (TryGetDisabledPopupButtonReason(entry.Selectable, out string popupReason))
            {
                if (!string.IsNullOrWhiteSpace(popupReason) &&
                    !entry.Label.Contains(popupReason, StringComparison.Ordinal))
                    return GameLocale.FmtMsg("suffix_disabled_reason_fmt", new { label = entry.Label, reason = popupReason });
                return GameLocale.FmtMsg("suffix_disabled_only_fmt", new { label = entry.Label });
            }

            if (entry.Selectable != null && !IsOptionRadioButton(entry.Selectable) &&
                entry.Selectable.GetComponentInParent<OptionPopup>() != null)
                return GameLocale.FmtNav("suffix_selected", new { label = entry.Label, tag = unavailTag });

            return GameLocale.FmtNav("suffix_selected", new { label = entry.Label, tag = selTag });
        }
        return entry.Label;
    }

    private static bool HasVisibleParent<T>(Transform t) where T : Component
    {
        var comp = t.GetComponentInParent<T>();
        return comp != null && IsStrictlyVisible(comp.transform);
    }

    internal static int GetPopupPriorityBoost(Transform t)
    {
        if (t == null) return 0;
        if (_inRefreshCaches && _refreshBoostByTransformId.TryGetValue(t.GetInstanceID(), out int cached))
            return cached;

        int boost = ComputePopupPriorityBoost(t);
        if (_inRefreshCaches)
            _refreshBoostByTransformId[t.GetInstanceID()] = boost;
        return boost;
    }

    private static int ComputePopupPriorityBoost(Transform t)
    {
        string scene = GetActiveSceneName();
        bool anyScene = string.IsNullOrEmpty(scene);
        bool isMainMenu = anyScene || string.Equals(scene, "MainMenu", StringComparison.Ordinal);
        bool isStartupOrMain = isMainMenu || string.Equals(scene, "LoadingScene", StringComparison.Ordinal);
        bool isBattle = anyScene || string.Equals(scene, "Battle", StringComparison.Ordinal);
        bool isInsideArea = anyScene || string.Equals(scene, "InsideArea", StringComparison.Ordinal);
        bool isAreaSel = anyScene || string.Equals(scene, "AreaSelection", StringComparison.Ordinal);
        bool isCollection = anyScene || string.Equals(scene, "Collection", StringComparison.Ordinal);
        bool isAchShop = anyScene || string.Equals(scene, "AchievementShop", StringComparison.Ordinal);
        bool isDlcShop = anyScene || string.Equals(scene, "DlcShop", StringComparison.Ordinal);
        bool isGeneration = anyScene || string.Equals(scene, "Generation", StringComparison.Ordinal);
        bool isMaintenance = anyScene || string.Equals(scene, "Maintenance", StringComparison.Ordinal);
        bool isPrepOrInside = isGeneration || isMaintenance || isInsideArea;

        // Tier 4: Top confirm / alert / consent / warning / battle end & curse dialogs
        if (HasVisibleParent<ButtonPopup>(t)) return 4;
        if (HasVisibleParent<AlertPopup>(t)) return 4;
        if (HasVisibleParent<ErrorPopupController>(t)) return 4;
        if (isPrepOrInside && HasVisibleParent<CharacterInfoErrorPopup>(t)) return 4;
        if (isStartupOrMain)
        {
            if (HasVisibleParent<MainMenuTutorialSkipPopup>(t)) return 4;
            if (HasVisibleParent<DataCollectingWarningPopup>(t)) return 4;
            if (HasVisibleParent<JPWarningPopup>(t)) return 4;
            if (HasVisibleParent<LocalePopup>(t)) return 4;
            if (HasVisibleParent<MainMenuInformationCollectionPopup>(t)) return 4;
        }
        if (HasVisibleParent<ReloadWarningPopup>(t)) return 4;
        if (HasVisibleParent<RestartWarningPopup>(t)) return 4;
        if (HasVisibleParent<RestartAskPopup>(t)) return 4;
        if (HasVisibleParent<ResetGameDataPopup>(t)) return 4;
        if (HasVisibleParent<ContinueExplorePopup>(t)) return 4;
        if (isAreaSel && HasVisibleParent<AreaSelectionReturnToBunkerPopup>(t)) return 4;
        if (HasVisibleParent<TutorialEndMessagePopup>(t)) return 4;
        if (isBattle && HasVisibleParent<BattleCursePopupObject>(t)) return 4;
        if (isDlcShop && HasVisibleParent<DlcShopPurchaseProductPopupManager>(t)) return 4;
        if (isMaintenance && HasVisibleParent<MaintenanceChangeStatusCautionPopupText>(t)) return 4;

        // Tier 3: Sub-confirmations and detail popups over panels
        if (isMainMenu)
        {
            if (HasVisibleParent<MainMenuNewGamePopupUIText>(t)) return 3;
            if (HasVisibleParent<MainMenuNoDataPopupText>(t)) return 3;
        }
        if (isDlcShop)
        {
            GetActiveDlcModalRoots(out var dlcTerms, out var dlcAgree);
            if ((dlcTerms != null && t.IsChildOf(dlcTerms.transform)) ||
                (dlcAgree != null && t.IsChildOf(dlcAgree.transform)))
                return 3;
        }
        var popupClose = t.GetComponentInParent<PopupClose>();
        bool popupCloseVisible = popupClose != null && IsStrictlyVisible(popupClose.transform);
        if (isGeneration)
        {
            var nip = GetCachedNameInputPopup();
            if (nip != null && nip.nameInputPopup != null && nip.nameInputPopup.activeInHierarchy &&
                IsStrictlyVisible(nip.nameInputPopup.transform) && t.IsChildOf(nip.nameInputPopup.transform))
                return 3;
        }
        if (isPrepOrInside && HasVisibleParent<SkillPointResetPopup>(t)) return 3;
        var unlockPop = t.GetComponentInParent<UnlockContentsPopupObject>();
        if (unlockPop != null && unlockPop.isActivated && !unlockPop.isClosed && IsStrictlyVisible(unlockPop.transform))
            return 3;
        if (isCollection)
        {
            if (HasVisibleParent<CharacterCollectionPopup>(t)) return 3;
            if (HasVisibleParent<EndingCollectionPopup>(t)) return 3;
            if (HasVisibleParent<JournalCollectionPopup>(t)) return 3;
        }
        if (isInsideArea && HasVisibleParent<InsideAreaSentenceImagePopup>(t)) return 3;
        if (!isBattle || anyScene)
        {
            if (HasVisibleParent<CurrentDeckPopupController>(t)) return 3;
            if (HasVisibleParent<EquipmentEffectPopup>(t)) return 3;
            if (HasVisibleParent<ExplorerInfoLoader>(t)) return 3;
            if (HasVisibleParent<SelectedStarterPackLoader>(t)) return 3;
        }
        if (isBattle)
        {
            if (HasVisibleParent<BattleDialogueManager>(t)) return 3;
            if (HasVisibleParent<BattleCardListPopup>(t)) return 3;
            if (HasVisibleParent<BattleEquipmentPopup>(t)) return 3;
        }
        if (isPrepOrInside)
        {
            if (HasVisibleParent<PassivePopup>(t)) return 3;
            if (HasVisibleParent<EquipmentPopupObject>(t)) return 3;
            if (HasVisibleParent<SkillPopupObject>(t)) return 3;
        }

        // Tier 2: Screen-covering modals & overlay controllers
        if (isPrepOrInside)
        {
            if (HasVisibleParent<EquipmentNodeStatViewerManager>(t) || HasVisibleParent<EquipmentTreeLayer>(t)) return 2;
            if (isGeneration && HasVisibleParent<GenerationPortraitPopup>(t)) return 2;
            if (isGeneration && HasVisibleParent<StartingEquipmentPopup>(t)) return 2;
            if (HasVisibleParent<DeckFilterManager>(t)) return 2;
        }
        if (HasVisibleParent<OptionPopup>(t)) return 2;
        if (HasVisibleParent<DifficultyPopup>(t)) return 2;
        if (!isBattle && HasVisibleParent<DlcPopupPanel>(t)) return 2;
        if (isInsideArea)
        {
            if (HasVisibleParent<InsideAreaRewardPopupController>(t)) return 2;
            if (StoryAndExplorationHandler.IsInsideAreaShopActive(out var activeShop) &&
                activeShop != null && t.IsChildOf(activeShop.transform))
                return 2;
            if (HasVisibleParent<InsideAreaDeleteCardPopup>(t)) return 2;
            if (HasVisibleParent<AchieveCardLayerController>(t)) return 2;
            if (HasVisibleParent<InteratableSelection_100001_BunkerPanel>(t)) return 2;
            if (HasVisibleParent<InsideAreaInteractableSelectionPrefabController>(t)) return 2;
            if (HasVisibleParent<MiniGame_PopupController>(t)) return 2;
        }
        if (!isBattle && HasVisibleParent<ExplorerDirectoryLoader>(t)) return 2;
        if (isAreaSel && HasVisibleParent<AreaSelectionPopup>(t)) return 2;
        if (HasVisibleParent<UIBarCharacterInfoUIController>(t)) return 2;
        if (HasVisibleParent<UIBarMapController>(t)) return 2;
        if (HasVisibleParent<EventHintManager>(t)) return 2;
        if (isAchShop)
        {
            if (HasVisibleParent<AchievementShopPortraitPopup>(t)) return 2;
            if (HasVisibleParent<AchievementShopSkillPopup>(t)) return 2;
            if (HasVisibleParent<AchievementShopStarterPackPopup>(t)) return 2;
            if (HasVisibleParent<AchievementShopEquipmentPopup>(t)) return 2;
            if (HasVisibleParent<StartingEquipmentPopup>(t)) return 2;
        }
        if (HasVisibleParent<PopupObject>(t)) return 2;
        if (popupCloseVisible) return 2;

        // Tier 1: Expanded drawers when open
        if (isInsideArea)
        {
            var charDrawer = t.GetComponentInParent<InsideAreaCharacterInfoController>();
            if (charDrawer != null && charDrawer.IsOpened && IsStrictlyVisible(charDrawer.transform)) return 1;
        }

        return 0;
    }

    private void BeginEditingTextField(TMP_InputField input, string label)
    {
        _editingInputField = input;
        _editingStartedFrame = Time.frameCount;
        // Preserve typed text if the user presses Escape to exit editing before pressing Confirm or Esc again to discard.
        input.restoreOriginalTextOnEscape = false;
        EventSystem.current?.SetSelectedGameObject(input.gameObject);
        input.Select();
        input.ActivateInputField();
        _host.Speak(GameLocale.FmtNav("input_edit_fmt", new { label }), interrupt: true, channel: "action");
    }

    private static void ClearEditingTextField(bool markFinishedFrame)
    {
        _editingInputField = null;
        _editingStartedFrame = -100;
        if (markFinishedFrame)
            _editingFinishedFrame = Time.frameCount;
    }

    private static bool IsNameInputPopupField(TMP_InputField input)
    {
        var namePop = input.GetComponentInParent<NameInputPopup>() ?? GetCachedNameInputPopup();
        return namePop != null && namePop.nameInputField != null && namePop.nameInputField.GetInstanceID() == input.GetInstanceID();
    }

    private void CompleteEditingTextField(TMP_InputField tmpInput, bool canceled)
    {
        if (canceled)
            _focusHandledEscapeFrame = Time.frameCount;

        bool isNameField = IsNameInputPopupField(tmpInput);
        tmpInput.DeactivateInputField();
        EventSystem.current?.SetSelectedGameObject(null);
        // Force onEndEdit immediately when exiting NameInputPopup's box because TMPro defers ReleaseSelection to LateUpdate.
        if (isNameField)
        {
            try { tmpInput.ReleaseSelection(); } catch { }
        }

        string val = RichTextCleaner.Clean(tmpInput.text);
        ClearEditingTextField(markFinishedFrame: true);

        string feedback;
        if (canceled || string.IsNullOrWhiteSpace(val))
            feedback = GameLocale.Nav("input_exit");
        else if (isNameField)
            feedback = GameLocale.FmtNav("input_name_done_fmt", new { value = val });
        else
            feedback = GameLocale.FmtNav("input_done_fmt", new { value = val });

        _host.Speak(feedback, interrupt: true, channel: "focus");
        ScheduleRescan(100);
    }

    private bool TryFinishOrCancelEditingTextField()
    {
        var selectedInput = EventSystem.current?.currentSelectedGameObject?.GetComponent<TMP_InputField>();
        var tmpInput = _editingInputField;
        if (tmpInput == null && selectedInput != null && selectedInput.isFocused)
        {
            tmpInput = selectedInput;
            _editingInputField = selectedInput;
            _editingStartedFrame = Time.frameCount;
            selectedInput.restoreOriginalTextOnEscape = false;
        }

        if (tmpInput == null)
            return false;

        if (!tmpInput.gameObject.activeInHierarchy || !tmpInput.isActiveAndEnabled)
        {
            ClearEditingTextField(markFinishedFrame: false);
            return false;
        }

        if (selectedInput != null && selectedInput.GetInstanceID() != tmpInput.GetInstanceID() && selectedInput.isFocused)
        {
            tmpInput = selectedInput;
            _editingInputField = selectedInput;
            _editingStartedFrame = Time.frameCount;
            selectedInput.restoreOriginalTextOnEscape = false;
        }

        bool imeActiveNow = !string.IsNullOrEmpty(Input.compositionString);
        bool pressedEscape = Input.GetKeyDown(KeyCode.Escape);
        bool pressedEnter = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);

        // TMPro's OnUpdateSelected deactivates isFocused earlier on the same frame; handle Enter/Escape via _editingInputField.
        if (tmpInput.isFocused && imeActiveNow)
        {
            if (pressedEscape)
                _focusHandledEscapeFrame = Time.frameCount;
            return true;
        }

        if (pressedEscape)
        {
            CompleteEditingTextField(tmpInput, canceled: true);
            return true;
        }

        if (pressedEnter && Time.frameCount > _editingStartedFrame)
        {
            CompleteEditingTextField(tmpInput, canceled: false);
            return true;
        }

        if (!tmpInput.isFocused && Time.frameCount > _editingStartedFrame + 2)
        {
            ClearEditingTextField(markFinishedFrame: false);
            return false;
        }

        return true;
    }

    internal static bool IsEditingTextField()
    {
        if (Time.frameCount == _editingFinishedFrame)
            return true;

        if (_editingInputField != null && _editingInputField.gameObject.activeInHierarchy && _editingInputField.isActiveAndEnabled)
        {
            if (_editingInputField.isFocused ||
                Time.frameCount <= _editingStartedFrame + 2 ||
                Input.GetKeyDown(KeyCode.Return) ||
                Input.GetKeyDown(KeyCode.KeypadEnter) ||
                Input.GetKeyDown(KeyCode.Escape))
            {
                return true;
            }
        }

        var cur = EventSystem.current?.currentSelectedGameObject;
        if (cur == null) return false;
        var tmpInput = cur.GetComponent<TMP_InputField>();
        return tmpInput != null && tmpInput.isFocused;
    }

    private static bool _inRefreshCaches;
    private static bool _cachedActiveSceneChecked;
    private static string _cachedActiveScene = string.Empty;
    private static bool _cachedNameInputPopupChecked;
    private static NameInputPopup? _cachedNameInputPopup;
    private static bool _cachedEndingPanelChecked;
    private static EndingPanelController? _cachedEndingPanel;
    private static bool _cachedPlayerInfoChecked;
    private static PlayerInfo? _cachedPlayerInfo;
    private static bool _cachedPlayerRawInfoChecked;
    private static PlayerRawInfo? _cachedPlayerRawInfo;
    private static bool _cachedUserInfoChecked;
    private static bool _cachedUserInfoValid;
    private static UserInfo? _cachedUserInfo;
    private static bool _cachedDlcPanelChecked;
    private static DlcShopItemPanel? _cachedDlcPanel;
    private static readonly Dictionary<int, int> _refreshBoostByTransformId = new();
    private static readonly Dictionary<(int Id, int Cost, string Name, string Desc), string> _staticCardDescCache = new();
    private static readonly Dictionary<(int Id, int Cost, int Part, string Name, string Desc), string> _staticEquipDescCache = new();
    private static readonly Dictionary<(int Id, string Name, string Desc), string> _staticEquipSlotDetailCache = new();
    private static readonly Dictionary<int, string> _staticBuffItemCache = new();

    private const double RuntimeSnapshotTtlMs = 6000.0;
    private static bool _rtSnapActive;
    private static string _rtSnapScene = string.Empty;
    private static long _rtSnapTimestamp;
    private static bool _rtSnapPlayerInfoChecked;
    private static PlayerInfo? _rtSnapPlayerInfo;
    private static bool _rtSnapPlayerRawInfoChecked;
    private static PlayerRawInfo? _rtSnapPlayerRawInfo;
    private static bool _rtSnapUserInfoChecked;
    private static bool _rtSnapUserInfoValid;
    private static UserInfo? _rtSnapUserInfo;

    internal static bool IsStableListReuseScene(string scene)
    {
        if (string.Equals(scene, "Maintenance", StringComparison.Ordinal) ||
            string.Equals(scene, "AchievementShop", StringComparison.Ordinal) ||
            string.Equals(scene, "Collection", StringComparison.Ordinal) ||
            string.Equals(scene, "AreaSelection", StringComparison.Ordinal))
        {
            return true;
        }
        if (string.Equals(scene, "InsideArea", StringComparison.Ordinal) &&
            StoryAndExplorationHandler.IsInsideAreaShopActive(out _))
        {
            return true;
        }
        return false;
    }

    internal static void InvalidateRuntimeDataCache()
    {
        _rtSnapActive = false;
        _rtSnapScene = string.Empty;
        _rtSnapPlayerInfoChecked = false;
        _rtSnapPlayerInfo = null;
        _rtSnapPlayerRawInfoChecked = false;
        _rtSnapPlayerRawInfo = null;
        _rtSnapUserInfoChecked = false;
        _rtSnapUserInfoValid = false;
        _rtSnapUserInfo = null;
    }

    public static void InvalidateStaticCaches()
    {
        _staticCardDescCache.Clear();
        _staticEquipDescCache.Clear();
        _staticEquipSlotDetailCache.Clear();
        _staticBuffItemCache.Clear();
        InvalidateRuntimeDataCache();
        BumpTopologyVersion();
    }

    internal static string GetActiveSceneName()
    {
        if (_inRefreshCaches && _cachedActiveSceneChecked)
            return _cachedActiveScene;
        string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
        if (_inRefreshCaches)
        {
            _cachedActiveScene = scene;
            _cachedActiveSceneChecked = true;
        }
        return scene;
    }

    private static void BeginRefreshCaches()
    {
        _inRefreshCaches = true;
        _cachedActiveSceneChecked = true;
        _cachedActiveScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
        _cachedLayerSwitcherFrame = -1;
        _cachedNameInputPopupChecked = false;
        _cachedNameInputPopup = null;
        _cachedEndingPanelChecked = false;
        _cachedEndingPanel = null;
        _cachedPlayerInfoChecked = false;
        _cachedPlayerInfo = null;
        _cachedPlayerRawInfoChecked = false;
        _cachedPlayerRawInfo = null;
        _cachedUserInfoChecked = false;
        _cachedUserInfoValid = false;
        _cachedUserInfo = null;
        _cachedDlcPanelChecked = false;
        _cachedDlcPanel = null;
        _refreshBoostByTransformId.Clear();

        long nowTs = Stopwatch.GetTimestamp();
        bool allowSnapshot = IsStableListReuseScene(_cachedActiveScene);
        if (allowSnapshot &&
            _rtSnapActive &&
            string.Equals(_rtSnapScene, _cachedActiveScene, StringComparison.Ordinal) &&
            (nowTs - _rtSnapTimestamp) * 1000.0 / Stopwatch.Frequency <= RuntimeSnapshotTtlMs)
        {
            if (_rtSnapPlayerInfoChecked)
            {
                _cachedPlayerInfoChecked = true;
                _cachedPlayerInfo = _rtSnapPlayerInfo;
            }
            if (_rtSnapPlayerRawInfoChecked)
            {
                _cachedPlayerRawInfoChecked = true;
                _cachedPlayerRawInfo = _rtSnapPlayerRawInfo;
            }
            if (_rtSnapUserInfoChecked)
            {
                _cachedUserInfoChecked = true;
                _cachedUserInfoValid = _rtSnapUserInfoValid;
                _cachedUserInfo = _rtSnapUserInfo;
            }
        }
        else if (allowSnapshot)
        {
            InvalidateRuntimeDataCache();
            _rtSnapActive = true;
            _rtSnapScene = _cachedActiveScene;
            _rtSnapTimestamp = nowTs;
        }
        else
        {
            InvalidateRuntimeDataCache();
        }

        GenerationAndMaintenanceHandler.BeginPrepRefreshPass();
    }

    private static void EndRefreshCaches()
    {
        _inRefreshCaches = false;
        _cachedActiveSceneChecked = false;
        _cachedActiveScene = string.Empty;
        _cachedNameInputPopup = null;
        _cachedEndingPanel = null;
        _cachedPlayerInfo = null;
        _cachedPlayerRawInfo = null;
        _cachedPlayerRawInfoChecked = false;
        _cachedUserInfo = null;
        _cachedUserInfoValid = false;
        _cachedDlcPanel = null;
        _refreshBoostByTransformId.Clear();
        GenerationAndMaintenanceHandler.EndPrepRefreshPass();
    }

    internal static DlcShopItemPanel? GetCachedDlcShopItemPanel()
    {
        if (_inRefreshCaches)
        {
            if (!_cachedDlcPanelChecked)
            {
                _cachedDlcPanelChecked = true;
                _cachedDlcPanel = UnityEngine.Object.FindObjectOfType<DlcShopItemPanel>();
            }
            return _cachedDlcPanel;
        }
        return UnityEngine.Object.FindObjectOfType<DlcShopItemPanel>();
    }

    internal static bool IsDlcModalPanelActive(GameObject? panelGo)
    {
        if (panelGo == null || !panelGo.activeInHierarchy)
            return false;
        var cg = panelGo.GetComponent<CanvasGroup>();
        if (cg != null && (cg.alpha <= 0.05f || !cg.interactable))
            return false;
        return IsStrictlyVisible(panelGo.transform);
    }

    internal static void GetActiveDlcModalRoots(out GameObject? termsPanel, out GameObject? agreePanel)
    {
        termsPanel = null;
        agreePanel = null;
        var dlcPanel = GetCachedDlcShopItemPanel();
        if (dlcPanel == null) return;

        if (dlcPanel.TermsPanel != null && IsDlcModalPanelActive(dlcPanel.TermsPanel))
            termsPanel = dlcPanel.TermsPanel;

        var nat = dlcPanel.dlcShopNationalChangeSetter;
        if (nat?.agreePanel != null && IsDlcModalPanelActive(nat.agreePanel.gameObject))
            agreePanel = nat.agreePanel.gameObject;
    }

    private static NameInputPopup? GetCachedNameInputPopup()
    {
        if (_inRefreshCaches)
        {
            if (_cachedNameInputPopupChecked)
                return _cachedNameInputPopup;
            _cachedNameInputPopupChecked = true;
            _cachedNameInputPopup = UnityEngine.Object.FindObjectOfType<NameInputPopup>();
            return _cachedNameInputPopup;
        }
        return UnityEngine.Object.FindObjectOfType<NameInputPopup>();
    }

    private static EndingPanelController? GetCachedEndingPanelController()
    {
        string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (!string.Equals(scene, "Ending", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(scene, "EndingTrailer", StringComparison.OrdinalIgnoreCase))
            return null;

        if (_inRefreshCaches)
        {
            if (_cachedEndingPanelChecked)
                return _cachedEndingPanel;
            _cachedEndingPanelChecked = true;
            _cachedEndingPanel = UnityEngine.Object.FindObjectOfType<EndingPanelController>(true);
            return _cachedEndingPanel;
        }
        return UnityEngine.Object.FindObjectOfType<EndingPanelController>(true);
    }

    internal static PlayerInfo? GetCachedPlayerInfo()
    {
        if (_inRefreshCaches)
        {
            if (_cachedPlayerInfoChecked)
                return _cachedPlayerInfo;
            _cachedPlayerInfoChecked = true;
            try { _cachedPlayerInfo = PlayerInfoDao.GetPlayerInfo(); } catch { }
            if (_rtSnapActive)
            {
                _rtSnapPlayerInfoChecked = true;
                _rtSnapPlayerInfo = _cachedPlayerInfo;
            }
            return _cachedPlayerInfo;
        }
        try { return PlayerInfoDao.GetPlayerInfo(); } catch { return null; }
    }

    internal static PlayerRawInfo? GetCachedPlayerRawInfo()
    {
        if (_inRefreshCaches)
        {
            if (_cachedPlayerRawInfoChecked)
                return _cachedPlayerRawInfo;
            _cachedPlayerRawInfoChecked = true;
            try { _cachedPlayerRawInfo = PlayerInfoDao.GetPlayerRawInfo(); } catch { }
            if (_rtSnapActive)
            {
                _rtSnapPlayerRawInfoChecked = true;
                _rtSnapPlayerRawInfo = _cachedPlayerRawInfo;
            }
            return _cachedPlayerRawInfo;
        }
        try { return PlayerInfoDao.GetPlayerRawInfo(); } catch { return null; }
    }

    internal static bool TryGetCachedUserInfo(out UserInfo? info)
    {
        if (_inRefreshCaches)
        {
            if (!_cachedUserInfoChecked)
            {
                _cachedUserInfoChecked = true;
                try
                {
                    _cachedUserInfo = UserInfoDao.GetUserInfo();
                    _cachedUserInfoValid = _cachedUserInfo != null;
                }
                catch
                {
                    _cachedUserInfo = null;
                    _cachedUserInfoValid = false;
                }
                if (_rtSnapActive)
                {
                    _rtSnapUserInfoChecked = true;
                    _rtSnapUserInfoValid = _cachedUserInfoValid;
                    _rtSnapUserInfo = _cachedUserInfo;
                }
            }
            info = _cachedUserInfo;
            return _cachedUserInfoValid;
        }
        try
        {
            info = UserInfoDao.GetUserInfo();
            return info != null;
        }
        catch
        {
            info = null;
            return false;
        }
    }

    private static int _cachedLayerSwitcherFrame = -1;
    private static readonly List<(Transform Active, List<Transform> Hidden, HashSet<int> ButtonIds)> _cachedLayerSwitcherEntries = new();
    private static readonly Dictionary<int, (GameObject ButtonGo, bool IsCurrent, int TabIndex, GameObject? LayerGo)> _cachedLayerSwitcherButtons = new();

    private static void EnsureLayerSwitcherFrameCache()
    {
        int frame = Time.frameCount;
        if (frame == _cachedLayerSwitcherFrame)
            return;

        _cachedLayerSwitcherFrame = frame;
        _cachedLayerSwitcherEntries.Clear();
        _cachedLayerSwitcherButtons.Clear();

        var switchers = UnityEngine.Object.FindObjectsOfType<LayerSwitcher>();
        if (switchers != null && switchers.Length > 0)
        {
            foreach (var ls in switchers)
            {
                if (ls == null || !ls.gameObject.activeInHierarchy)
                    continue;

                var layers = ls.layers;
                if (ls.buttons != null && ls.buttons.Length > 0)
                {
                    int btnActiveIdx = ls.GetCurrentLayer();
                    if (btnActiveIdx < 0 || btnActiveIdx >= ls.buttons.Length)
                        btnActiveIdx = ls.startLayerIndex;
                    for (int i = 0; i < ls.buttons.Length; i++)
                    {
                        var btn = ls.buttons[i];
                        if (btn == null) continue;
                        GameObject? layerForBtn = (layers != null && i >= 0 && i < layers.Length) ? layers[i] : null;
                        _cachedLayerSwitcherButtons.TryAdd(btn.gameObject.GetInstanceID(), (btn.gameObject, i == btnActiveIdx, i, layerForBtn));
                    }
                }

                if (layers == null || layers.Length <= 1)
                    continue;

                int activeIdx = ls.GetCurrentLayer();
                if (activeIdx < 0 || activeIdx >= layers.Length)
                    activeIdx = ls.startLayerIndex;
                if (activeIdx < 0 || activeIdx >= layers.Length)
                    continue;

                var activeGo = layers[activeIdx];
                if (activeGo == null || !activeGo.activeInHierarchy)
                    continue;

                var distinctIds = new HashSet<int> { activeGo.GetInstanceID() };
                var hidden = new List<Transform>();
                for (int i = 0; i < layers.Length; i++)
                {
                    var layerGo = layers[i];
                    if (layerGo == null) continue;
                    int lid = layerGo.GetInstanceID();
                    if (!distinctIds.Add(lid)) continue;
                    if (layerGo.activeInHierarchy)
                        hidden.Add(layerGo.transform);
                }

                if (distinctIds.Count < 2 || hidden.Count == 0)
                    continue;

                var btnIds = new HashSet<int>();
                if (ls.buttons != null)
                {
                    for (int i = 0; i < ls.buttons.Length; i++)
                    {
                        var b = ls.buttons[i];
                        if (b != null) btnIds.Add(b.gameObject.GetInstanceID());
                    }
                }

                _cachedLayerSwitcherEntries.Add((activeGo.transform, hidden, btnIds));
            }
        }

        // Also mask fading/inactive GenerationLayerSwitcher steps so dissolving layers never leak controls.
        var genSwitchers = UnityEngine.Object.FindObjectsOfType<GenerationLayerSwitcher>();
        if (genSwitchers != null && genSwitchers.Length > 0)
        {
            foreach (var gs in genSwitchers)
            {
                if (gs == null || !gs.gameObject.activeInHierarchy || gs.layers == null || gs.layers.Count <= 1)
                    continue;

                int curIdx = (int)gs.currentLayer;
                if (curIdx < 0 || curIdx >= gs.layers.Count)
                    continue;

                var activeGo = gs.layers[curIdx];
                if (activeGo == null || !activeGo.activeInHierarchy)
                    continue;

                var distinctIds = new HashSet<int> { activeGo.GetInstanceID() };
                var hidden = new List<Transform>();
                for (int i = 0; i < gs.layers.Count; i++)
                {
                    var lgo = gs.layers[i];
                    if (lgo == null) continue;
                    int lid = lgo.GetInstanceID();
                    if (!distinctIds.Add(lid)) continue;
                    if (lgo.activeInHierarchy)
                        hidden.Add(lgo.transform);
                }

                if (hidden.Count == 0)
                    continue;

                var navIds = new HashSet<int>();
                if (gs.prevButton != null) navIds.Add(gs.prevButton.gameObject.GetInstanceID());
                if (gs.nextButton != null) navIds.Add(gs.nextButton.gameObject.GetInstanceID());
                if (gs.startButton != null) navIds.Add(gs.startButton.gameObject.GetInstanceID());
                _cachedLayerSwitcherEntries.Add((activeGo.transform, hidden, navIds));
            }
        }
    }

    private static List<(Transform Active, List<Transform> Hidden, HashSet<int> ButtonIds)> GetActiveLayerSwitchers()
    {
        EnsureLayerSwitcherFrameCache();
        return _cachedLayerSwitcherEntries;
    }

    internal static bool IsHiddenBehindLayerSwitcher(Transform? t)
    {
        if (t == null) return false;
        var entries = GetActiveLayerSwitchers();
        if (entries.Count == 0) return false;

        int id = t.gameObject.GetInstanceID();
        foreach (var entry in entries)
        {
            if (entry.ButtonIds.Contains(id))
                continue;
            if (t.IsChildOf(entry.Active))
                continue;
            foreach (var h in entry.Hidden)
            {
                if (h != null && t.IsChildOf(h))
                    return true;
            }
        }
        return false;
    }

    internal static bool TryGetLayerSwitcherButtonInfo(Selectable? sel, out string? label, out bool isCurrent)
        => TryGetLayerSwitcherButtonInfo(sel, out label, out isCurrent, out _, out _);

    internal static bool TryGetLayerSwitcherButtonInfo(
        Selectable? sel,
        out string? label,
        out bool isCurrent,
        out int tabIndex,
        out GameObject? layerGo)
    {
        label = null;
        isCurrent = false;
        tabIndex = -1;
        layerGo = null;
        if (sel == null) return false;

        EnsureLayerSwitcherFrameCache();
        if (_cachedLayerSwitcherButtons.Count == 0)
            return false;

        int id = sel.gameObject.GetInstanceID();
        if (!_cachedLayerSwitcherButtons.TryGetValue(id, out var info) || info.ButtonGo == null)
            return false;

        isCurrent = info.IsCurrent;
        tabIndex = info.TabIndex;
        layerGo = info.LayerGo;
        label = ExtractDirectChildrenText(info.ButtonGo);
        if (string.IsNullOrWhiteSpace(label))
            label = ResolveLayerSwitcherFallbackLabel(info.LayerGo, info.TabIndex);
        if (string.IsNullOrWhiteSpace(label))
            label = ExtractGameObjectLabel(info.ButtonGo);
        if (string.IsNullOrWhiteSpace(label))
            label = GameLocale.HumanizeObjectName(info.ButtonGo.name);
        return true;
    }

    private static string? ResolveLayerSwitcherFallbackLabel(GameObject? layerGo, int tabIndex)
    {
        var main = UnityEngine.Object.FindObjectOfType<MaintenanceMainLayer>(true);
        if (layerGo != null)
        {
            if (layerGo.GetComponentInChildren<MaintenanceMainLayer>(true) != null)
                return GameLocale.LiveOrMsg(main?.startButtonTabText?.text, "maint_tab_overview_fallback");
            if (layerGo.GetComponentInChildren<DeckManager>(true) != null)
                return GameLocale.LiveOrMsg(main?.deckButtonText?.text, "maint_tab_deck_fallback");
            if (layerGo.GetComponentInChildren<MaintenanceCurrentEquipmentButton>(true) != null)
                return GameLocale.LiveOrMsg(main?.equipmentButtonText?.text, "maint_tab_equip_fallback");
            if (layerGo.GetComponentInChildren<PassiveSkillNodeObject>(true) != null ||
                layerGo.GetComponentInChildren<SkillNodeObject>(true) != null)
                return GameLocale.LiveOrMsg(main?.skillButtonText?.text, "maint_tab_skill_fallback");
        }
        return tabIndex switch
        {
            0 => GameLocale.LiveOrMsg(main?.startButtonTabText?.text, "maint_tab_overview_fallback"),
            1 => GameLocale.LiveOrMsg(main?.equipmentButtonText?.text, "maint_tab_equip_fallback"),
            2 => GameLocale.LiveOrMsg(main?.skillButtonText?.text, "maint_tab_skill_fallback"),
            3 => GameLocale.LiveOrMsg(main?.deckButtonText?.text, "maint_tab_deck_fallback"),
            _ => null
        };
    }

    internal static string ExtractDirectChildrenText(GameObject go)
    {
        var texts = new List<string>();
        bool hasOwnSelectable = go.GetComponent<Selectable>() != null;
        int selfId = go.GetInstanceID();

        var tmpList = go.GetComponentsInChildren<TMP_Text>(false);
        if (tmpList != null)
        {
            foreach (var t in tmpList)
            {
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                if (hasOwnSelectable)
                {
                    var ownerSel = t.GetComponentInParent<Selectable>();
                    if (ownerSel != null && ownerSel.gameObject.GetInstanceID() != selfId)
                        continue;
                }
                string cleaned = RichTextCleaner.Clean(t.text);
                if (!string.IsNullOrWhiteSpace(cleaned) && !texts.Contains(cleaned))
                    texts.Add(cleaned);
            }
        }
        if (texts.Count > 0)
            return string.Join("，", texts);

        var uiTexts = go.GetComponentsInChildren<Text>(false);
        if (uiTexts != null)
        {
            foreach (var t in uiTexts)
            {
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                if (hasOwnSelectable)
                {
                    var ownerSel = t.GetComponentInParent<Selectable>();
                    if (ownerSel != null && ownerSel.gameObject.GetInstanceID() != selfId)
                        continue;
                }
                string cleaned = RichTextCleaner.Clean(t.text);
                if (!string.IsNullOrWhiteSpace(cleaned) && !texts.Contains(cleaned))
                    texts.Add(cleaned);
            }
        }
        return string.Join("，", texts);
    }

    internal static bool IsStrictlyVisible(Transform? t)
    {
        if (t == null || !t.gameObject.activeInHierarchy)
            return false;
        if (IsHiddenBehindLayerSwitcher(t))
            return false;

        Vector3 scale = t.lossyScale;
        if (Mathf.Abs(scale.x) <= 1e-5f || Mathf.Abs(scale.y) <= 1e-5f)
            return false;

        var rt = t.GetComponent<RectTransform>();
        if (rt != null)
        {
            var rect = rt.rect;
            if (rect.width <= 0.5f || rect.height <= 0.5f)
                return false;
        }

        // ScreenSpace-Camera / WorldSpace canvases carry CanvasScaler / in-world scale (often ~0.002-0.01),
        // so validate collapsed UI scale (< 0.0005) rather than rejecting normal WorldSpace UI controls.
        float relScaleX = 1f;
        float relScaleY = 1f;
        Transform? cur = t;
        while (cur != null)
        {
            if (!cur.gameObject.activeSelf)
                return false;

            Vector3 localScale = cur.localScale;
            var canvasComp = cur.GetComponent<Canvas>();
            if (canvasComp != null)
            {
                if (!canvasComp.enabled || Mathf.Abs(localScale.x) <= 1e-5f || Mathf.Abs(localScale.y) <= 1e-5f)
                    return false;
            }
            else
            {
                if (Mathf.Abs(localScale.x) <= 0.0005f || Mathf.Abs(localScale.y) <= 0.0005f)
                    return false;
                relScaleX *= localScale.x;
                relScaleY *= localScale.y;
            }

            var cg = cur.GetComponent<CanvasGroup>();
            if (cg != null && (cg.alpha <= 0.05f || !cg.interactable))
                return false;

            cur = cur.parent;
        }

        return Mathf.Abs(relScaleX) > 0.0005f && Mathf.Abs(relScaleY) > 0.0005f;
    }

    internal static bool IsPopupContainerOrBackdropSelectable(Selectable? sel)
    {
        if (sel == null) return false;
        if (IsExplicitBackdropObject(sel) || IsContainerOrHistorySelectable(sel))
            return true;

        var rt = sel.GetComponent<RectTransform>();
        if (rt != null)
        {
            var rect = rt.rect;
            if (rect.width >= Screen.width * 0.65f && rect.height >= Screen.height * 0.65f)
                return true;
        }
        return false;
    }

    private static bool IsExplicitBackdropObject(Selectable sel)
    {
        string goLower = sel.gameObject.name.ToLowerInvariant();
        if (goLower.Contains("backgroundclose") || goLower.Contains("backgroundbutton") ||
            goLower == "background button" || goLower == "popup background button" ||
            goLower.Contains("passivepopupclosebutton") || goLower.Contains("nameclosebutton") ||
            goLower.Contains("popbubackground") || goLower == "popupclosebutton" ||
            goLower.Contains("blocker") || goLower.Contains("dim"))
            return true;

        int id = sel.gameObject.GetInstanceID();
        var animPopup = sel.GetComponentInParent<CloseAnimationPopup>();
        if (animPopup != null && animPopup.backgoundButtonObject != null &&
            animPopup.backgoundButtonObject.GetInstanceID() == id)
            return true;

        var charInfo = sel.GetComponentInParent<UIBarCharacterInfoUIController>();
        if (charInfo != null && charInfo.backgroundCloseButton != null &&
            charInfo.backgroundCloseButton.gameObject.GetInstanceID() == id)
            return true;

        var btnPopup = sel.GetComponentInParent<ButtonPopup>();
        if (btnPopup != null && btnPopup.backgroundButton != null &&
            btnPopup.backgroundButton.gameObject.GetInstanceID() == id)
            return true;

        return false;
    }

    internal static bool IsContainerOrHistorySelectable(Selectable sel)
    {
        if (sel.GetComponent<Scrollbar>() != null)
            return true;

        if (sel.GetComponent<TMP_Dropdown>() != null || sel.GetComponent<Dropdown>() != null)
            return false;

        if (sel.GetComponent<NameInputPopup>() != null)
            return false;

        if (sel.GetComponent<SentenceExtensionRectPointerController>() != null ||
            sel.GetComponentInParent<SentenceExtensionRectPointerController>() != null)
            return true;

        if (sel.GetComponentInChildren<SentenceGenerator>(true) != null ||
            sel.GetComponentInChildren<SentenceController>(true) != null ||
            sel.GetComponentInChildren<ScrollRect>(false) != null)
            return true;

        var childSels = sel.GetComponentsInChildren<Selectable>(false);
        if (childSels != null)
        {
            int selfId = sel.gameObject.GetInstanceID();
            foreach (var cs in childSels)
            {
                if (cs == null || !cs.isActiveAndEnabled || !cs.gameObject.activeInHierarchy) continue;
                if (cs.gameObject.GetInstanceID() == selfId) continue;
                if (cs.GetComponent<Scrollbar>() != null) continue;
                return true;
            }
        }

        return false;
    }

    internal static bool IsBackdropButton(Selectable sel, RectTransform rt, string label)
    {
        if (IsExplicitBackdropObject(sel))
            return true;

        // Always keep explicit non-backdrop close buttons if they are bound to close controllers.
        if (GameLocale.IsCloseLabel(label)) return false;

        var rect = rt.rect;
        if (rect.width >= Screen.width * 0.65f && rect.height >= Screen.height * 0.65f)
            return true;

        if (!string.IsNullOrWhiteSpace(label) && label != sel.gameObject.name)
            return false;

        string goName = sel.gameObject.name.ToLowerInvariant();
        if (goName.Contains("background") || goName.Contains("blocker") || goName.Contains("dim"))
            return true;

        return false;
    }

    private static Vector3 GetScreenPosition(RectTransform rt, Canvas? canvas)
    {
        if (canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay)
            return rt.position;
        Camera? cam = canvas.worldCamera != null ? canvas.worldCamera : Camera.main;
        return cam != null ? cam.WorldToScreenPoint(rt.position) : rt.position;
    }

    private static string DescribeEncounterButton(EventEncounterButtonObject eb)
    {
        var tags = new List<string>();
        var ev = eb.storyEventData;
        if (ev != null)
        {
            string typeStr = GameLocale.EnumLabel("event_type", ev.eventType.ToString());
            if (!string.IsNullOrEmpty(typeStr)) tags.Add(typeStr);
        }

        if (eb.newEventIcon != null && eb.newEventIcon.gameObject.activeInHierarchy) tags.Add(GameLocale.Msg("encounter_tag_new"));
        if (eb.dangerIcon != null && eb.dangerIcon.gameObject.activeInHierarchy) tags.Add(GameLocale.Msg("encounter_tag_danger"));
        if (eb.shopIcon != null && eb.shopIcon.gameObject.activeInHierarchy) tags.Add(GameLocale.Msg("encounter_tag_shop"));
        if (eb.restIcon != null && eb.restIcon.gameObject.activeInHierarchy) tags.Add(GameLocale.Msg("encounter_tag_rest"));

        string title = RichTextCleaner.Clean(eb.titleText != null ? eb.titleText.text : null);
        if (string.IsNullOrWhiteSpace(title)) title = GameLocale.FmtMsg("encounter_title_fallback_fmt", new { index = eb.ButtonIndex + 1 });

        return tags.Count > 0
            ? GameLocale.FmtMsg("encounter_tags_label_fmt", new { tags = string.Join("，", tags), title })
            : GameLocale.FmtMsg("encounter_label_fmt", new { title });
    }

    internal static string DescribeShopItem(
        InsideAreaShopItemObject item,
        InsideAreaShopController? shop = null,
        bool includeSelectionMarker = true,
        int playerGold = -1)
    {
        var parts = new List<string>();

        StoryAndExplorationHandler.TryResolveShopItemKind(item, out bool isCard, out bool isEquip);
        if (isCard && StoryAndExplorationHandler.IsNonEmptyShopCard(item.cardData))
            parts.Add(DescribeCardData(item.cardData));
        else if (isEquip && StoryAndExplorationHandler.IsNonEmptyShopEquipment(item.equipmentData))
            parts.Add(DescribeEquipmentData(item.equipmentData));
        else
        {
            string n = RichTextCleaner.Clean(item.itemName?.text);
            string t = RichTextCleaner.Clean(item.itemType?.text);
            if (!string.IsNullOrWhiteSpace(n)) parts.Add(n);
            if (!string.IsNullOrWhiteSpace(t)) parts.Add(t);
        }

        if (item.discountGrade == ENUM_DISCOUNT_GRADE.DISCOUNT)
            parts.Add(GameLocale.Msg("shop_discount_sale"));
        else if (item.discountGrade == ENUM_DISCOUNT_GRADE.SPECIAL)
            parts.Add(GameLocale.Msg("shop_discount_special"));

        int cost = StoryAndExplorationHandler.GetShopItemCost(item);
        string costStr = cost > 0
            ? cost.ToString()
            : RichTextCleaner.Clean(item.itemCost != null && item.itemCost.gameObject.activeInHierarchy ? item.itemCost.text : null);
        if (string.IsNullOrWhiteSpace(costStr))
            costStr = RichTextCleaner.Clean(item.itemCost_Card != null ? item.itemCost_Card.text : null);
        if (!string.IsNullOrWhiteSpace(costStr))
            parts.Add(GameLocale.FmtMsg("shop_price_fmt", new { cost = costStr }));

        if (!item.is_purchased && cost > 0 && shop != null)
        {
            int gold = playerGold >= 0 ? playerGold : StoryAndExplorationHandler.GetShopPlayerGold(shop);
            if (cost > gold)
                parts.Add(GameLocale.Msg("shop_tag_unaffordable"));
        }

        if (includeSelectionMarker && shop?.currentItem != null && shop.currentItem.GetInstanceID() == item.GetInstanceID())
            parts.Add(GameLocale.Msg("shop_tag_selected"));
        if (item.is_purchased)
            parts.Add(GameLocale.Msg("shop_sold_out"));

        return parts.Count > 0 ? string.Join("，", parts) : GameLocale.Msg("shop_item_default");
    }

    internal static string ParsePlainDescriptionText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string parsed = raw;
        try
        {
            parsed = TextParser.ParseCardDescriptionText(raw) ?? raw;
            parsed = TextParser.EndParse(parsed) ?? parsed;
        }
        catch { }
        return RichTextCleaner.StripAllTags(parsed);
    }

    internal static string FormatBuffListDescriptions(Il2CppSystem.Collections.Generic.List<int>? buffIndexList)
    {
        if (buffIndexList == null) return string.Empty;
        int count;
        try { count = buffIndexList.Count; }
        catch { return string.Empty; }
        if (count <= 0) return string.Empty;

        var items = new List<string>();
        var seen = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int buffIdx;
            try { buffIdx = buffIndexList[i]; }
            catch { continue; }
            if (buffIdx <= 0 || !seen.Add(buffIdx))
                continue;

            if (!_staticBuffItemCache.TryGetValue(buffIdx, out string? formatted))
            {
                formatted = string.Empty;
                try
                {
                    var buff = BuffDao.GetBuff(buffIdx);
                    if (buff != null)
                    {
                        string bName = RichTextCleaner.StripAllTags(buff.Name);
                        string bDesc = ParsePlainDescriptionText(buff.Description);
                        if (!string.IsNullOrWhiteSpace(bName) && !string.IsNullOrWhiteSpace(bDesc))
                            formatted = GameLocale.FmtMsg("card_buff_item_fmt", new { name = bName, desc = bDesc });
                        else if (!string.IsNullOrWhiteSpace(bName))
                            formatted = bName;
                        else if (!string.IsNullOrWhiteSpace(bDesc))
                            formatted = bDesc;
                    }
                }
                catch { }
                _staticBuffItemCache[buffIdx] = formatted;
            }

            if (!string.IsNullOrWhiteSpace(formatted))
                items.Add(formatted);
        }

        return items.Count > 0
            ? GameLocale.FmtMsg("card_buffs_fmt", new { buffs = string.Join("；", items) })
            : string.Empty;
    }

    private static string FormatKeywordToggleButtonLabel(
        GameObject? boxContainer,
        Il2CppSystem.Collections.Generic.List<int>? buffIndexList,
        bool useOptionState = false,
        bool requireContainer = true)
    {
        string buffs = FormatBuffListDescriptions(buffIndexList);
        if (boxContainer == null && requireContainer)
            return string.IsNullOrWhiteSpace(buffs) ? GameLocale.Msg("equip_skill_keyword_desc_btn") : buffs;

        bool isOn = boxContainer != null && boxContainer.activeSelf;
        string state = useOptionState
            ? GameLocale.Msg(isOn ? "option_on" : "option_off")
            : GameLocale.Nav(isOn ? "state_on" : "state_off");
        string baseState = GameLocale.FmtMsg("equip_skill_keyword_desc_state_fmt", new { state });
        return string.IsNullOrWhiteSpace(buffs) ? baseState : $"{baseState}，{buffs}";
    }

    internal static string FormatSkillDescription(Skill? skill)
    {
        if (skill == null) return string.Empty;
        string desc = ParsePlainDescriptionText(skill.Description);
        string buffs = FormatBuffListDescriptions(skill.buffIndexList);
        if (string.IsNullOrWhiteSpace(buffs)) return desc;
        return string.IsNullOrWhiteSpace(desc) ? buffs : $"{desc}，{buffs}";
    }

    internal static string FormatCardDescription(Card? card, bool battleContext = false)
    {
        if (card == null) return string.Empty;
        string raw = card.Description ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string parsed = raw;
        try
        {
            var battleCard = battleContext ? card.battleCardScript?.TryCast<IBattleCard>() : null;
            if (battleCard != null)
                parsed = TextParser.ParseBattleCardDescriptionText(raw, battleCard, true) ?? raw;
            else
                parsed = TextParser.ParseCardDescriptionText(raw) ?? raw;

            parsed = TextParser.EndParse(parsed) ?? parsed;
        }
        catch { }

        return RichTextCleaner.StripAllTags(parsed);
    }

    internal static string DescribeCardData(Card? card)
    {
        if (card == null) return string.Empty;
        int cardIdx = card.Index;
        int cost = card.cost;
        string rawName = card.Name ?? string.Empty;
        string rawDesc = card.Description ?? string.Empty;
        var key = (cardIdx, cost, rawName, rawDesc);
        if (cardIdx > 0 && _staticCardDescCache.TryGetValue(key, out string? cached))
            return cached;

        string name = RichTextCleaner.StripAllTags(rawName);
        string type = GameLocale.CardTypeName(card);
        string faction = RichTextCleaner.StripAllTags(card.cardFactionString);
        string statType = GameLocale.CardStatTypeName(card);
        string desc = FormatCardDescription(card, battleContext: false);
        string buffs = FormatBuffListDescriptions(card.buffIndexList);
        string displayName = string.IsNullOrWhiteSpace(name) ? GameLocale.Msg("card_label") : name;
        var parts = new List<string> { displayName };
        if (!string.IsNullOrWhiteSpace(type)) parts.Add(type);
        if (!string.IsNullOrWhiteSpace(faction)) parts.Add(faction);
        if (!string.IsNullOrWhiteSpace(statType) && !string.Equals(statType, faction, StringComparison.Ordinal))
            parts.Add(statType);
        parts.Add(GameLocale.FmtMsg("card_cost_fmt", new { label = GameLocale.Msg("card_cost_label"), cost }));
        if (!string.IsNullOrWhiteSpace(desc)) parts.Add(desc);
        if (!string.IsNullOrWhiteSpace(buffs)) parts.Add(buffs);
        string result = string.Join("，", parts);
        if (cardIdx > 0)
            _staticCardDescCache[key] = result;
        return result;
    }

    internal static string FormatEquipmentStats(EquipmentStat? st)
    {
        if (st == null) return string.Empty;
        var bonuses = new List<string>();
        try
        {
            if (st.statHp != 0) bonuses.Add($"{GameLocale.CleanStatLabel(c => c.HealthString, "stat_hp")}{(st.statHp > 0 ? "+" : "")}{st.statHp}");
            if (st.statStr != 0) bonuses.Add($"{GameLocale.CleanStatLabel(c => c.StrengthString, "stat_str")}{(st.statStr > 0 ? "+" : "")}{st.statStr}");
            if (st.statDex != 0) bonuses.Add($"{GameLocale.CleanStatLabel(c => c.AgilityString, "stat_dex")}{(st.statDex > 0 ? "+" : "")}{st.statDex}");
            if (st.statInt != 0) bonuses.Add($"{GameLocale.CleanStatLabel(c => c.IntelligenceString, "stat_int")}{(st.statInt > 0 ? "+" : "")}{st.statInt}");
            if (st.statAp != 0) bonuses.Add($"{GameLocale.CleanStatLabel(c => c.ApString, "ap_label")}{(st.statAp > 0 ? "+" : "")}{st.statAp}");
            if (st.statExtraDraw != 0) bonuses.Add($"{GameLocale.Msg("stat_extra_draw")}{(st.statExtraDraw > 0 ? "+" : "")}{st.statExtraDraw}");
        }
        catch { }
        return bonuses.Count > 0 ? string.Join("/", bonuses) : string.Empty;
    }

    private static void AppendEquipmentEffectParts(List<string> parts, Equipment eq)
    {
        string stats = FormatEquipmentStats(eq.stat);
        string eff = ParsePlainDescriptionText(eq.effectDescription);
        string buffs = FormatBuffListDescriptions(eq.buffIndexList);
        if (!string.IsNullOrWhiteSpace(stats)) parts.Add(stats);
        if (!string.IsNullOrWhiteSpace(eff)) parts.Add(eff);
        if (!string.IsNullOrWhiteSpace(buffs)) parts.Add(buffs);
    }

    internal static string FormatEquipmentSlotDetail(Equipment? eq)
    {
        if (eq == null) return string.Empty;
        int eqIdx = eq.Index;
        string rawName = eq.Name ?? string.Empty;
        string rawDesc = eq.effectDescription ?? string.Empty;
        var cacheKey = (eqIdx, rawName, rawDesc);
        if (eqIdx > 0 && _staticEquipSlotDetailCache.TryGetValue(cacheKey, out string? cached))
            return cached;

        var parts = new List<string>();
        string eqName = RichTextCleaner.StripAllTags(rawName);
        if (!string.IsNullOrWhiteSpace(eqName)) parts.Add(eqName);
        AppendEquipmentEffectParts(parts, eq);
        string result = string.Join("，", parts);
        if (eqIdx > 0)
            _staticEquipSlotDetailCache[cacheKey] = result;
        return result;
    }

    internal static string DescribeEquipmentData(Equipment? eq)
    {
        if (eq == null) return string.Empty;
        int eqIdx = eq.Index;
        int cost = eq.cost;
        int partInt = (int)eq.partEnum;
        string rawName = eq.Name ?? string.Empty;
        string rawDesc = eq.effectDescription ?? string.Empty;
        var cacheKey = (eqIdx, cost, partInt, rawName, rawDesc);
        if (eqIdx > 0 && _staticEquipDescCache.TryGetValue(cacheKey, out string? cached))
            return cached;

        string name = RichTextCleaner.StripAllTags(rawName);
        string part = RichTextCleaner.StripAllTags(eq.partName);
        if (string.IsNullOrWhiteSpace(part))
            part = GameLocale.EquipmentPartName(eq.partEnum);
        var parts = new List<string> { GameLocale.FmtMsg("equip_fmt", new { label = GameLocale.Msg("equip_label"), name }) };
        if (!string.IsNullOrWhiteSpace(part)) parts.Add(GameLocale.FmtMsg("equip_part_fmt", new { part }));
        AppendEquipmentEffectParts(parts, eq);
        string result = string.Join("，", parts);
        if (eqIdx > 0)
            _staticEquipDescCache[cacheKey] = result;
        return result;
    }

    internal static string DescribeSelectablePublic(Selectable sel, string name) => DescribeSelectableCore(sel, name);

    private static string DescribeSelectableCore(Selectable sel, string name)
    {
        var slider = sel.TryCast<Slider>();
        if (slider != null)
        {
            int pct = Mathf.RoundToInt(slider.normalizedValue * 100f);
            return GameLocale.FmtNav("slider_fmt", new { label = ExtractSliderLabel(slider), pct });
        }

        var toggle = sel.TryCast<Toggle>();
        if (toggle != null)
            return GameLocale.FmtNav("toggle_fmt", new { name, state = GameLocale.Nav(toggle.isOn ? "toggle_on" : "toggle_off") });

        var dd = sel.TryCast<TMP_Dropdown>();
        if (dd != null)
        {
            string cur = dd.captionText != null ? RichTextCleaner.Clean(dd.captionText.text) : "";
            return string.IsNullOrEmpty(cur)
                ? GameLocale.FmtNav("dropdown_fmt", new { name })
                : GameLocale.FmtNav("dropdown_cur_fmt", new { name, value = cur });
        }

        var input = sel.TryCast<TMP_InputField>();
        if (input != null)
        {
            string val = RichTextCleaner.Clean(input.text);
            return string.IsNullOrEmpty(val)
                ? GameLocale.FmtNav("input_empty_fmt", new { name })
                : GameLocale.FmtNav("input_val_fmt", new { name, value = val });
        }

        return GameLocale.FmtNav("button_fmt", new { name });
    }

    private static string ExtractSliderLabel(Slider slider)
    {
        var opt = slider.GetComponentInParent<OptionPopup>();
        if (opt != null)
        {
            int id = slider.GetInstanceID();
            if (opt.masterVolumeSlider != null && opt.masterVolumeSlider.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(opt.masterVolumeText?.text, "option_slider_master");
            if (opt.musicVolumeSlider != null && opt.musicVolumeSlider.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(opt.musicText?.text, "option_slider_music");
            if (opt.effectVolumeSlider != null && opt.effectVolumeSlider.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(opt.effectText?.text, "option_slider_sfx");
        }
        var mgGold = slider.GetComponentInParent<MiniGame_3101408>();
        if (mgGold != null)
        {
            string curGold = RichTextCleaner.Clean(mgGold.goldAmountText?.text);
            string baseLabel = GameLocale.Msg("minigame_3101408_slider");
            return string.IsNullOrWhiteSpace(curGold) ? baseLabel : $"{baseLabel}（{curGold}）";
        }
        return ExtractSelectableName(slider);
    }

    internal static string ExtractSelectableName(Selectable sel)
    {
        string? semantic = TryGetSemanticControlName(sel);
        if (!string.IsNullOrWhiteSpace(semantic))
            return semantic;

        string text = ExtractGameObjectLabel(sel.gameObject);
        if (!string.IsNullOrWhiteSpace(text))
            return text;

        return GameLocale.HumanizeObjectName(sel.gameObject.name);
    }

    private static string? TryGetSemanticControlName(Selectable sel)
    {
        int id = sel.GetInstanceID();

        // OptionPopup explicit fields (including PC screenMode/resolution/vsync/tabs)
        var opt = sel.GetComponentInParent<OptionPopup>();
        if (opt != null)
        {
            if (opt.optionButton != null && opt.optionButtonText != null)
            {
                int tabCount = Math.Min(opt.optionButton.Count, opt.optionButtonText.Count);
                for (int i = 0; i < tabCount; i++)
                {
                    var ob = opt.optionButton[i];
                    if (ob != null && ob.GetInstanceID() == id)
                        return CleanOr(opt.optionButtonText[i]?.text, GameLocale.FmtMsg("option_tab_default_fmt", new { index = i + 1 }));
                }
            }
            if (opt.languageButton != null && opt.languageButton.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.languageText?.text, "option_language")}：{GameLocale.LiveOrMsg(opt.currentLanguageText?.text, "option_switch")}";
            if (opt.textSizeButton_Small != null && opt.textSizeButton_Small.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.textSizeText?.text, "option_font_size")}：{GameLocale.LiveOrMsg(opt.textSizeText_Small?.text, "option_size_small")}";
            if (opt.textSizeButton_Medium != null && opt.textSizeButton_Medium.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.textSizeText?.text, "option_font_size")}：{GameLocale.LiveOrMsg(opt.textSizeText_Mediun?.text, "option_size_medium")}";
            if (opt.textSizeButton_Large != null && opt.textSizeButton_Large.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.textSizeText?.text, "option_font_size")}：{GameLocale.LiveOrMsg(opt.textSizeText_Large?.text, "option_size_large")}";
            if (opt.textSpeedButton_Slow != null && opt.textSpeedButton_Slow.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.textSpeedText?.text, "option_text_speed")}：{GameLocale.LiveOrMsg(opt.textSpeedText_Slow?.text, "option_speed_slow")}";
            if (opt.textSpeedButton_Average != null && opt.textSpeedButton_Average.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.textSpeedText?.text, "option_text_speed")}：{GameLocale.LiveOrMsg(opt.textSpeedText_Average?.text, "option_speed_avg")}";
            if (opt.textSpeedButton_Fast != null && opt.textSpeedButton_Fast.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.textSpeedText?.text, "option_text_speed")}：{GameLocale.LiveOrMsg(opt.textSpeedText_Fast?.text, "option_speed_fast")}";
            if (opt.postprocessingOnButton != null && opt.postprocessingOnButton.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.postprocessingText?.text, "option_postproc")}：{GameLocale.LiveOrMsg(opt.postprocessingOnText?.text, "option_on")}";
            if (opt.postprocessingOffButton != null && opt.postprocessingOffButton.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.postprocessingText?.text, "option_postproc")}：{GameLocale.LiveOrMsg(opt.postprocessingOffText?.text, "option_off")}";
            if (opt.collectDataButton != null && opt.collectDataButton.GetInstanceID() == id)
                return $"{GameLocale.LiveOrMsg(opt.collectDataText?.text, "option_collect_data")}：{GameLocale.LiveOrMsg(opt.collectDataButtonText?.text, "option_change")}";
            if (opt.privacyPolicyButton != null && opt.privacyPolicyButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(opt.privacyPolicyButtonText?.text, "option_privacy");
            if (opt.mainMenuButton != null && opt.mainMenuButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(opt.mainMenuText?.text, "option_main_menu");
            if (opt.exitGameButton != null && opt.exitGameButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(opt.exitGameText?.text, "option_exit_game");

            var pc = opt.TryCast<OptionPopup_PC>();
            if (pc != null)
            {
                if (pc.screenModeDropdown != null && pc.screenModeDropdown.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(pc.screenModeText?.text, "option_screen_mode");
                if (pc.resolutionDropdown != null && pc.resolutionDropdown.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(pc.resolutionText?.text, "option_resolution");
                if (pc.vsyncOnButton != null && pc.vsyncOnButton.GetInstanceID() == id)
                    return $"{GameLocale.LiveOrMsg(pc.vsyncText?.text, "option_vsync")}：{GameLocale.LiveOrMsg(pc.vsyncOnText?.text, "option_on")}";
                if (pc.vsyncOffButton != null && pc.vsyncOffButton.GetInstanceID() == id)
                    return $"{GameLocale.LiveOrMsg(pc.vsyncText?.text, "option_vsync")}：{GameLocale.LiveOrMsg(pc.vsyncOffText?.text, "option_off")}";
            }
        }

        // Icon-only UIBarController buttons
        var bar = sel.GetComponentInParent<UIBarController>();
        if (bar != null)
        {
            if (bar.characterInfoButton != null && bar.characterInfoButton.GetInstanceID() == id)
                return GameLocale.IconTooltip(1, "char_info");
            if (bar.mapButton != null && bar.mapButton.GetInstanceID() == id)
                return GameLocale.IconTooltip(3, "map");
            if (bar.eventHintButton != null && bar.eventHintButton.GetInstanceID() == id)
                return GameLocale.Msg("event_hint");
            if (bar.collectionButton != null && bar.collectionButton.GetInstanceID() == id)
                return GameLocale.Term(c => c.CollectionString, "collection_tab");
            if (bar.dlcItemShopButton != null && bar.dlcItemShopButton.GetInstanceID() == id)
                return GameLocale.IconTooltip(6, "dlc_item_fallback");
        }

        string scene = GetActiveSceneName();
        bool anyScene = string.IsNullOrEmpty(scene);
        bool isCollection = anyScene || string.Equals(scene, "Collection", StringComparison.Ordinal);
        bool isAchShop = anyScene || string.Equals(scene, "AchievementShop", StringComparison.Ordinal);
        bool isMainMenu = anyScene || string.Equals(scene, "MainMenu", StringComparison.Ordinal);
        bool isInsideArea = anyScene || string.Equals(scene, "InsideArea", StringComparison.Ordinal);
        bool isAreaSel = anyScene || string.Equals(scene, "AreaSelection", StringComparison.Ordinal);
        bool isBattle = anyScene || string.Equals(scene, "Battle", StringComparison.Ordinal);
        bool isGeneration = anyScene || string.Equals(scene, "Generation", StringComparison.Ordinal);
        bool isPrepOrInside = isGeneration || isInsideArea || string.Equals(scene, "Maintenance", StringComparison.Ordinal);
        bool isEnding = anyScene || string.Equals(scene, "Ending", StringComparison.OrdinalIgnoreCase) || string.Equals(scene, "EndingTrailer", StringComparison.OrdinalIgnoreCase);
        bool isDlcShop = anyScene || string.Equals(scene, "DlcShop", StringComparison.Ordinal);

        // Collection tabs
        if (isCollection)
        {
            var col = sel.GetComponentInParent<CollectionSceneController>();
            if (col != null)
            {
                if (col.journalPanelButton != null && col.journalPanelButton.GetInstanceID() == id) return GameLocale.Msg("collection_journal");
                if (col.cardPanelButton != null && col.cardPanelButton.GetInstanceID() == id) return GameLocale.Msg("collection_card");
                if (col.characterPanelButton != null && col.characterPanelButton.GetInstanceID() == id) return GameLocale.Msg("collection_character");
                if (col.endingPanelButton != null && col.endingPanelButton.GetInstanceID() == id) return GameLocale.Msg("collection_ending");
                if (col.achievementPanelButton != null && col.achievementPanelButton.GetInstanceID() == id) return GameLocale.Msg("collection_achievement");
                if (col.statisticsPanelButton != null && col.statisticsPanelButton.GetInstanceID() == id) return GameLocale.Msg("collection_statistics");
            }
        }

        // AchievementShop category tabs
        if (isAchShop)
        {
            var achGen = sel.GetComponentInParent<AchievementShopItemGenerator>();
            if (achGen != null && achGen.shopCategoryButtons != null && achGen.shopCategoryButtonTexts != null)
            {
                int cnt = Math.Min(achGen.shopCategoryButtons.Length, achGen.shopCategoryButtonTexts.Length);
                for (int i = 0; i < cnt; i++)
                {
                    var sb = achGen.shopCategoryButtons[i];
                    if (sb != null && sb.GetInstanceID() == id)
                        return CleanOr(achGen.shopCategoryButtonTexts[i]?.text, GameLocale.EnumLabel("shop_categories", ((ENUM_SHOP_CATEGORIES)i).ToString()));
                }
            }
        }

        // Difficulty popup trigger & Notice banner on MainMenu
        if (isMainMenu)
        {
            if (sel.GetComponent<DifficultyPopupButton>() != null || sel.GetComponentInParent<DifficultyPopupButton>() != null)
            {
                string baseLabel = GameLocale.IconTooltip(5, "difficulty_choice");
                try
                {
                    string curName = GameLocale.DifficultyName(SettingManager.CurrentDifficulty);
                    if (!string.IsNullOrWhiteSpace(curName))
                        return GameLocale.FmtMsg("difficulty_choice_current_fmt", new { label = baseLabel, difficulty = curName });
                }
                catch { }
                return baseLabel;
            }

            var noticeObj = sel.GetComponent<NoticeObject>() ?? sel.GetComponentInParent<NoticeObject>();
            if (noticeObj != null)
            {
                if (!string.IsNullOrWhiteSpace(noticeObj.shop))
                    return GameLocale.FmtMsg("notice_banner_shop_fmt", new { shop = noticeObj.shop.Trim() });
                if (!string.IsNullOrWhiteSpace(noticeObj.url))
                    return GameLocale.FmtMsg("notice_banner_url_fmt", new { url = noticeObj.url.Trim() });
                return GameLocale.Msg("notice_banner");
            }
        }

        // Exploration side character info drawer toggle & equipment buff-box toggle
        if (isInsideArea)
        {
            var insideCharCtrl = sel.GetComponentInParent<InsideAreaCharacterInfoController>();
            if (insideCharCtrl != null && insideCharCtrl.characterInfoButton != null &&
                insideCharCtrl.characterInfoButton.GetInstanceID() == id)
            {
                return GameLocale.Msg(insideCharCtrl.IsOpened ? "char_drawer_btn_open" : "char_drawer_btn_closed");
            }

            var insideEqCtrl = sel.GetComponentInParent<InsideAreaEquipmentInfoController>();
            if (insideEqCtrl != null && insideEqCtrl.buffBoxButton != null &&
                insideEqCtrl.buffBoxButton.GetInstanceID() == id)
            {
                return FormatKeywordToggleButtonLabel(insideEqCtrl.buffBoxContainer, insideEqCtrl.equipmentData?.buffIndexList);
            }
        }

        var cardListInfo = sel.GetComponentInParent<CardListPopupCardInfoController>();
        if (cardListInfo != null && cardListInfo.buffBoxButton != null &&
            cardListInfo.buffBoxButton.GetInstanceID() == id)
        {
            return FormatKeywordToggleButtonLabel(cardListInfo.buffBoxContainer, cardListInfo.selectedCard?.buffIndexList);
        }

        var cardDescBox = sel.GetComponentInParent<CardDescriptionBox>();
        if (cardDescBox != null && cardDescBox.buffBoxButton != null &&
            cardDescBox.buffBoxButton.GetInstanceID() == id)
        {
            GameObject? boxGo = cardDescBox.buffDescriptionBox != null ? cardDescBox.buffDescriptionBox.gameObject : null;
            var cardObj = cardDescBox.selectedCardObject;
            var buffList = cardObj != null && cardObj.cardData != null ? cardObj.cardData.buffIndexList : null;
            return FormatKeywordToggleButtonLabel(boxGo, buffList);
        }

        // Scene navigation & icon-only buttons
        var optBtn = sel.GetComponent<OptionButton>() ?? sel.GetComponentInParent<OptionButton>();
        if (optBtn != null && sel.gameObject.GetComponentInParent<OptionPopup>() == null)
            return GameLocale.Term(c => c.OptionString, "option_label");

        var moveScene = sel.GetComponent<MoveScene>() ?? sel.GetComponentInParent<MoveScene>();
        if (moveScene != null && moveScene.button != null && moveScene.button.GetInstanceID() == id)
        {
            string? existing = ExtractGameObjectLabel(sel.gameObject);
            return !string.IsNullOrWhiteSpace(existing)
                ? existing
                : GameLocale.SceneName(moveScene.targetScene);
        }

        if (isAreaSel && (sel.GetComponent<AreaSelectionReturnToBunkerButton>() != null ||
            sel.GetComponentInParent<AreaSelectionReturnToBunkerButton>() != null))
            return GameLocale.Msg("return_bunker");

        bool isBackdrop = IsExplicitBackdropObject(sel);
        var popupClose = sel.GetComponentInParent<PopupClose>();
        if (!isBackdrop && popupClose != null && popupClose.closeButtons != null)
        {
            foreach (var cb in popupClose.closeButtons)
            {
                if (cb != null && cb.GetInstanceID() == id)
                {
                    if (isInsideArea && popupClose.TryCast<InsideAreaRewardPopupClose>() != null)
                        return GameLocale.Msg("close_reward_popup");
                    return HasOwnVisibleButtonText(sel) ? null : GameLocale.Msg("close_popup");
                }
            }
        }

        var popupObj = sel.GetComponentInParent<PopupObject>();
        if (!isBackdrop && popupObj != null && popupObj.closeButtons != null)
        {
            foreach (var cb in popupObj.closeButtons)
            {
                if (cb != null && cb.GetInstanceID() == id)
                    return HasOwnVisibleButtonText(sel) ? null : GameLocale.Msg("close_popup");
            }
        }

        var charClose = sel.GetComponentInParent<UIBarCharacterInfoUIController>();
        if (charClose != null && charClose.closeButton != null && charClose.closeButton.GetInstanceID() == id)
            return GameLocale.Msg("close_char_info");

        var animPopup = sel.GetComponentInParent<CloseAnimationPopup>();
        if (!isBackdrop && animPopup != null &&
            ((animPopup.closePopupObject != null && animPopup.closePopupObject.GetInstanceID() == id) ||
             string.Equals(sel.gameObject.name, "CloseButton", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(sel.gameObject.name, "Close", StringComparison.OrdinalIgnoreCase)))
            return GameLocale.Msg("close_popup");

        if (isInsideArea)
        {
            var shopCtrl = sel.GetComponentInParent<InsideAreaShopController>();
            if (shopCtrl != null)
            {
                if (shopCtrl.buyButton != null && shopCtrl.buyButton.GetInstanceID() == id)
                {
                    string actionLabel = GameLocale.LiveOrMsg(shopCtrl.buyButtonText?.text, "shop_buy");
                    var cur = shopCtrl.currentItem;
                    if (cur == null)
                        return GameLocale.FmtMsg("shop_buy_no_selection_fmt", new { action = actionLabel, hint = GameLocale.Msg("shop_buy_disabled_no_selection") });
                    if (cur.is_purchased)
                        return GameLocale.FmtMsg("shop_buy_sold_out_fmt", new { action = actionLabel, hint = GameLocale.Msg("shop_sold_out") });

                    string itemName = StoryAndExplorationHandler.GetShopItemShortName(cur);
                    int itemCost = StoryAndExplorationHandler.GetShopItemCost(cur);
                    int gold = StoryAndExplorationHandler.GetShopPlayerGold(shopCtrl);
                    if (itemCost > 0)
                    {
                        if (itemCost > gold)
                            return GameLocale.FmtMsg("shop_buy_target_unaffordable_fmt", new { action = actionLabel, name = itemName, cost = itemCost, gold });
                        return GameLocale.FmtMsg("shop_buy_target_fmt", new { action = actionLabel, name = itemName, cost = itemCost });
                    }
                    return GameLocale.FmtMsg("shop_buy_target_free_fmt", new { action = actionLabel, name = itemName });
                }
                if (shopCtrl.endButton != null && shopCtrl.endButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(shopCtrl.endButtonText?.text, "shop_end");
            }

            var delPopup = sel.GetComponentInParent<InsideAreaDeleteCardPopup>();
            if (delPopup != null && delPopup.cardDeleteButton != null && delPopup.cardDeleteButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(delPopup.deleteButtonText?.text, "delete_card_btn_default");
        }

        // Generation / Maintenance / Area / Battle / Shops icon or composite buttons
        if (isGeneration)
        {
            var genSwitch = sel.GetComponentInParent<GenerationLayerSwitcher>();
            if (genSwitch != null)
            {
                if (genSwitch.prevButton != null && genSwitch.prevButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(genSwitch.prevButtonText?.text, "gen_prev");
                if (genSwitch.nextButton != null && genSwitch.nextButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(genSwitch.nextButtonText?.text, "gen_next");
                if (genSwitch.startButton != null && genSwitch.startButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(genSwitch.startButtonText?.text, "gen_start");
            }

            var genDeck = sel.GetComponentInParent<GenerationDeckLayer>();
            if (genDeck != null)
            {
                if (genDeck.leftButton != null && genDeck.leftButton.GetInstanceID() == id) return GameLocale.Msg("gen_deck_prev");
                if (genDeck.rightButton != null && genDeck.rightButton.GetInstanceID() == id) return GameLocale.Msg("gen_deck_next");
                if (genDeck.deckButton != null && genDeck.deckButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(genDeck.deckInfoButtonText?.text, "gen_deck_info");
                if (genDeck.selectButton != null && genDeck.selectButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(genDeck.selectButtonText?.text, "gen_deck_select");
            }

            var namePop = sel.GetComponentInParent<NameInputPopup>() ?? GetCachedNameInputPopup();
            if (namePop != null)
            {
                if (namePop.popupOpenbutton != null && namePop.popupOpenbutton.GetInstanceID() == id)
                    return GameLocale.FmtMsg("name_change_fmt", new { name = GameLocale.LiveOrMsg(namePop.currentNameText?.text, "name_input_hint") });
                if (namePop.confirmButton != null && namePop.confirmButton.GetInstanceID() == id) return GameLocale.Msg("name_confirm");
                if (namePop.randomNameButton != null && namePop.randomNameButton.GetInstanceID() == id) return GameLocale.Msg("name_random");
                if (namePop.nameInputField != null && namePop.nameInputField.GetInstanceID() == id) return GameLocale.Msg("name_input_field");
            }

            if (sel.GetComponent<GenerationPortraitButton>() != null || sel.GetComponentInParent<GenerationPortraitButton>() != null)
                return GameLocale.Msg("gen_portrait_open");

            var portraitPop = sel.GetComponentInParent<GenerationPortraitPopup>();
            if (portraitPop != null && portraitPop.characterSelectionButton != null && portraitPop.characterSelectionButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(portraitPop.characterSelectionButtonText?.text, "gen_portrait_confirm");
        }

        var startEquip = sel.GetComponentInParent<StartingEquipmentPopup>();
        if (startEquip != null)
        {
            if (startEquip.openBoxButton != null && startEquip.openBoxButton.GetInstanceID() == id)
            {
                string openLabel = GameLocale.LiveOrMsg(startEquip.openBoxButtonText?.text, "equip_open_box");
                string cost = RichTextCleaner.Clean(startEquip.costText?.text);
                return string.IsNullOrWhiteSpace(cost)
                    ? openLabel
                    : GameLocale.FmtMsg("equip_open_box_cost_fmt", new { label = openLabel, cost = GameLocale.FmtMsg("equip_consume_fmt", new { label = GameLocale.Msg("consume_label"), val = cost }) });
            }
            if (startEquip.equipButton != null && startEquip.equipButton.GetInstanceID() == id)
            {
                string equipLabel = GameLocale.LiveOrMsg(startEquip.equipButtonText?.text, "equip_wear");
                string eqName = RichTextCleaner.StripAllTags(startEquip.currentTargetedEquipment?.Name);
                if (string.IsNullOrWhiteSpace(eqName))
                    eqName = RichTextCleaner.Clean(startEquip.equipmentNameText?.text);
                return string.IsNullOrWhiteSpace(eqName) ? equipLabel : GameLocale.FmtMsg("equip_wear_target_fmt", new { action = equipLabel, name = eqName });
            }
        }

        if (isAreaSel)
        {
            var areaPop = sel.GetComponentInParent<AreaSelectionPopup>();
            if (areaPop != null && areaPop.enterButton != null && areaPop.enterButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(areaPop.enterButtonText?.text, "area_enter");

            var bunkerPop = sel.GetComponentInParent<AreaSelectionReturnToBunkerPopup>();
            if (bunkerPop != null && bunkerPop.returnButton != null && bunkerPop.returnButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(bunkerPop.returnText?.text, "return_bunker");
        }

        var contPop = sel.GetComponentInParent<ContinueExplorePopup>();
        if (contPop != null && contPop.yesButton != null && contPop.yesButton.GetInstanceID() == id)
            return GameLocale.LiveOrMsg(contPop.yesButtonText?.text, "continue_explore");

        if (isPrepOrInside)
        {
            var maintMain = sel.GetComponentInParent<MaintenanceMainLayer>();
            if (maintMain != null && maintMain.startButton != null && maintMain.startButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(maintMain.startButtonText?.text, "maint_start_btn");

            var eqInfoBtn = sel.GetComponent<MaintenanceCurrentEquipmentInfo>() ?? sel.GetComponentInParent<MaintenanceCurrentEquipmentInfo>();
            if (eqInfoBtn != null)
            {
                string partLabel = GameLocale.LiveOrMsg(eqInfoBtn.equipmentPartText?.text, GameLocale.EquipmentPartName(eqInfoBtn.equipmentPart));
                string eqTitle = RichTextCleaner.Clean(eqInfoBtn.equipmentName?.text);
                string eqDesc = RichTextCleaner.Clean(eqInfoBtn.equipmentDescription?.text);
                string detail = string.Join("，", new[] { eqTitle, eqDesc }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (string.IsNullOrWhiteSpace(detail)) detail = GameLocale.Msg("equip_slot_unequipped");
                return GameLocale.FmtMsg("equip_slot_fmt", new { part = partLabel, detail });
            }
        }

        if (TryGetLayerSwitcherButtonInfo(sel, out string? tabLabel, out bool isCurrentTab) && !string.IsNullOrWhiteSpace(tabLabel))
            return isCurrentTab ? GameLocale.FmtMsg("maint_tab_current_fmt", new { label = tabLabel }) : tabLabel;

        if (isBattle)
        {
            var cardListBtn = sel.GetComponent<BattleCardListPopupButton>() ?? sel.GetComponentInParent<BattleCardListPopupButton>();
            if (cardListBtn != null)
                return GameLocale.EnumLabel("card_list_type", cardListBtn.listType.ToString());
        }

        if (isEnding)
        {
            var endPanel = sel.GetComponentInParent<EndingPanelController>()
                ?? GetCachedEndingPanelController();
            if (endPanel != null)
            {
                if (endPanel.endingPanelButton != null && endPanel.endingPanelButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(endPanel.adventureResultText?.text, "ending_result");
                if (endPanel.statisticsPanelButton != null && endPanel.statisticsPanelButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(endPanel.statisticsText?.text, "ending_stats");
                if (endPanel.finishPanelButton != null && endPanel.finishPanelButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(endPanel.endGameText?.text, "ending_finish");
            }

            var endAnim = sel.GetComponentInParent<EndingPanelAnimation>();
            if (endAnim != null)
            {
                if (endAnim.getPointButton != null && endAnim.getPointButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(endAnim.getPointButtonText?.text, "ending_claim_points");
                if (endAnim.backButton != null && endAnim.backButton.GetInstanceID() == id)
                    return GameLocale.Msg("ending_back_to_summary");
                if (endAnim.closeMainPanelButton != null && endAnim.closeMainPanelButton.GetInstanceID() == id)
                    return GameLocale.Msg("ending_close_summary");
            }
        }

        if (isDlcShop)
        {
            var dlcPanel = sel.GetComponentInParent<DlcShopItemPanel>() ?? GetCachedDlcShopItemPanel();
            if (dlcPanel != null)
            {
                if (dlcPanel.activateButton != null && dlcPanel.activateButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dlcPanel.activateButtonText?.text, "dlc_toggle");
                if (dlcPanel.buyProductButton != null && dlcPanel.buyProductButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dlcPanel.buyProductButtonText?.text, "dlc_buy");
                if (dlcPanel.downloadProductButton != null && dlcPanel.downloadProductButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dlcPanel.downloadProductButtonText?.text, "dlc_download");
                if (dlcPanel.termsOkButton != null && dlcPanel.termsOkButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dlcPanel.okButtonText?.text, "dlc_terms_ok");

                int hyperId = dlcPanel.termsHyperLink != null
                    ? (dlcPanel.termsHyperLink.GetComponent<Selectable>()?.GetInstanceID() ?? dlcPanel.termsHyperLink.gameObject.GetInstanceID())
                    : 0;
                if (hyperId != 0 && hyperId == id)
                    return GameLocale.LiveOrMsg(dlcPanel.termsCheckText?.text, "dlc_terms_hyperlink");

                if (dlcPanel.TermsPanel != null && sel.transform.IsChildOf(dlcPanel.TermsPanel.transform))
                {
                    if ((dlcPanel.termsOkButton == null || dlcPanel.termsOkButton.GetInstanceID() != id) && hyperId != id)
                        return GameLocale.LiveOrMsg(dlcPanel.cancelButtonText?.text, "dlc_cancel");
                }

                var nat = dlcPanel.dlcShopNationalChangeSetter;
                if (nat != null)
                {
                    if (nat.agreeToBuyButton != null && nat.agreeToBuyButton.GetInstanceID() == id)
                        return GameLocale.LiveOrMsg(dlcPanel.buyProductButtonText?.text, "dlc_buy");
                    if (nat.agreePanelBuyButton != null && nat.agreePanelBuyButton.GetInstanceID() == id)
                        return GameLocale.LiveOrMsg(nat.agreeText?.text, "dlc_terms_ok");
                    if (nat.japanTermsButtonCase != null && sel.transform.IsChildOf(nat.japanTermsButtonCase))
                    {
                        if (nat.japanTerms1ButtonText != null && nat.japanTerms1ButtonText.transform.IsChildOf(sel.transform))
                            return GameLocale.LiveOrMsg(nat.japanTerms1ButtonText.text, "dlc_japan_terms_1");
                        if (nat.japanTerms2ButtonText != null && nat.japanTerms2ButtonText.transform.IsChildOf(sel.transform))
                            return GameLocale.LiveOrMsg(nat.japanTerms2ButtonText.text, "dlc_japan_terms_2");
                    }
                    if (nat.agreePanel != null && sel.transform.IsChildOf(nat.agreePanel.transform))
                    {
                        if (nat.agreePanelBuyButton == null || nat.agreePanelBuyButton.GetInstanceID() != id)
                            return GameLocale.LiveOrMsg(nat.cancelText?.text, "dlc_cancel");
                    }
                }
            }

            var bellaPanel = sel.GetComponentInParent<DlcShopBellaText>();
            if (bellaPanel != null)
            {
                string quote = RichTextCleaner.Clean(bellaPanel.bellaCommentText?.text);
                return string.IsNullOrWhiteSpace(quote)
                    ? GameLocale.Msg("dlc_bella_btn_fallback")
                    : GameLocale.FmtMsg("dlc_bella_btn_fmt", new { quote });
            }
        }

        if (!isBattle)
        {
            var dlcPopPanel = sel.GetComponentInParent<DlcPopupPanel>();
            if (dlcPopPanel != null)
            {
                if (dlcPopPanel.activateButton != null && dlcPopPanel.activateButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dlcPopPanel.activateButtonText?.text, "dlc_toggle");
                if (dlcPopPanel.openStoreButton != null && dlcPopPanel.openStoreButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dlcPopPanel.openStoreButtonText?.text, "dlc_buy");
            }
        }

        if (isInsideArea)
        {
            var achieveLayer = sel.GetComponentInParent<AchieveCardLayerController>();
            if (achieveLayer != null)
            {
                if (achieveLayer.deckButton != null && achieveLayer.deckButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(achieveLayer.openCurrentDeckButtonText?.text, "achieve_card_deck_btn");
                if (achieveLayer.endAchieveCardButton != null && achieveLayer.endAchieveCardButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(achieveLayer.endAchieveButtonText?.text, "achieve_card_end_btn");
            }
        }

        if (isPrepOrInside)
        {
            var dfm = sel.GetComponentInParent<DeckFilterManager>();
            if (dfm != null)
            {
                if (dfm.filterDeleteButton != null && dfm.filterDeleteButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dfm.deleteFilterText?.text, "deck_filter_reset");
                if (dfm.filterAdmitButton != null && dfm.filterAdmitButton.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dfm.applyFilterText?.text, "deck_filter_apply");
                if (dfm.searchInputField != null && dfm.searchInputField.GetInstanceID() == id)
                    return GameLocale.LiveOrMsg(dfm.searchInputField.placeholder?.TryCast<TMP_Text>()?.text, "deck_filter_search");
            }

            var alignDd = sel.GetComponent<AlignDropDown>() ?? sel.GetComponentInParent<AlignDropDown>();
            if (alignDd != null)
                return GameLocale.Term(c => c.SortString, "deck_sort_label");

            var deckMgr = sel.GetComponentInParent<DeckManager>();
            if (deckMgr != null && dfm == null)
            {
                if ((deckMgr.filterText != null && deckMgr.filterText.transform.IsChildOf(sel.transform)) ||
                    sel.gameObject.name.Contains("Filter", StringComparison.OrdinalIgnoreCase))
                {
                    string direct = ExtractDirectChildrenText(sel.gameObject);
                    return !string.IsNullOrWhiteSpace(direct)
                        ? direct
                        : GameLocale.LiveOrMsg(deckMgr.filterText?.text, "deck_filter_btn");
                }
            }

            var swLayer = sel.GetComponent<SwitchLayer>() ?? sel.GetComponentInParent<SwitchLayer>();
            if (swLayer != null)
            {
                string direct = ExtractDirectChildrenText(sel.gameObject);
                if (!string.IsNullOrWhiteSpace(direct))
                    return direct;
                if (swLayer.targetLayer != null)
                {
                    if (swLayer.targetLayer.GetComponentInChildren<EquipmentTreeLayer>(true) != null)
                        return GameLocale.Msg("open_equip_tree_btn");
                    if (swLayer.targetLayer.GetComponentInChildren<PassiveSkillNodeObject>(true) != null)
                        return GameLocale.Msg("switch_to_passive_btn");
                    if (swLayer.targetLayer.GetComponentInChildren<SkillNodeObject>(true) != null)
                        return GameLocale.Msg("switch_to_active_btn");
                }
                return GameLocale.Msg("switch_layer_default_btn");
            }

            var resetSp = sel.GetComponent<ResetSkillPoint>() ?? sel.GetComponentInParent<ResetSkillPoint>();
            if (resetSp != null)
            {
                string direct = ExtractDirectChildrenText(sel.gameObject);
                var st = sel.GetComponentInParent<SkillTree>() ?? UnityEngine.Object.FindObjectOfType<SkillTree>();
                string baseLbl = !string.IsNullOrWhiteSpace(direct)
                    ? direct
                    : GameLocale.LiveOrMsg(st?.resetPointText?.text, "reset_skill_point_btn");
                int sp = GenerationAndMaintenanceHandler.GetAvailableSkillPointsStatic();
                return sp >= 0
                    ? GameLocale.FmtMsg("reset_skill_point_fmt", new { sp })
                    : baseLbl;
            }

            var tagToggle = sel.GetComponent<TagToggleObject>() ?? sel.GetComponentInParent<TagToggleObject>();
            if (tagToggle != null && tagToggle.toggle != null && tagToggle.toggle.GetInstanceID() == id)
                return GameLocale.FmtMsg("deck_filter_tag_fmt", new { tag = CleanOr(tagToggle.tagText?.text, tagToggle.gameObject.name) });
        }

        var goBack = sel.GetComponent<GoBack>() ?? sel.GetComponentInParent<GoBack>();
        if (goBack != null && (goBack.thisButton == null || goBack.thisButton.GetInstanceID() == id))
        {
            string direct = ExtractDirectChildrenText(sel.gameObject);
            return !string.IsNullOrWhiteSpace(direct) ? direct : GameLocale.Msg("go_back_btn");
        }

        if (isCollection)
        {
            var ccfb = sel.GetComponent<CardCollectionFilterButton>() ?? sel.GetComponentInParent<CardCollectionFilterButton>();
            if (ccfb != null && ccfb.thisButton != null && ccfb.thisButton.GetInstanceID() == id)
                return CleanOr(ccfb.buttonText?.text, ccfb.filterType.ToString());

            var crb = sel.GetComponent<CollectionRearrangeButton>() ?? sel.GetComponentInParent<CollectionRearrangeButton>();
            if (crb != null && sel.gameObject.GetInstanceID() == crb.gameObject.GetInstanceID())
            {
                string s1 = RichTextCleaner.Clean(crb.sortText?.text);
                string s2 = RichTextCleaner.Clean(crb.sortByText?.text);
                string combined = string.Join("：", new[] { s1, s2 }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(combined))
                    return combined;
            }
        }

        var esvm = sel.GetComponent<EquipmentNodeStatViewerManager>() ?? sel.GetComponentInParent<EquipmentNodeStatViewerManager>();
        if (esvm != null)
            return GameLocale.LiveOrMsg(esvm.viewStatText?.text, "equip_stat_viewer_btn");

        var eqPop = sel.GetComponentInParent<EquipmentPopupObject>();
        if (eqPop != null)
        {
            if (eqPop.equipButton != null && eqPop.equipButton.GetInstanceID() == id)
            {
                bool hasCost = eqPop.costPanel != null && eqPop.costPanel.activeInHierarchy;
                string cost = hasCost ? RichTextCleaner.Clean(eqPop.cost?.text) : string.Empty;
                string btnFallbackKey = !string.IsNullOrWhiteSpace(cost) ? "equip_popup_buy_fallback" : "equip_wear";
                string eqBtn = (eqPop.equipButtonText != null && eqPop.equipButtonText.gameObject.activeInHierarchy)
                    ? GameLocale.LiveOrMsg(eqPop.equipButtonText.text, btnFallbackKey)
                    : GameLocale.Msg(btnFallbackKey);
                string eqName = RichTextCleaner.Clean(eqPop.title?.text);
                var parts = new List<string> { eqBtn };
                if (!string.IsNullOrWhiteSpace(eqName)) parts.Add(eqName);
                if (!string.IsNullOrWhiteSpace(cost)) parts.Add(GameLocale.FmtMsg("equip_gold_fmt", new { cost }));
                return string.Join("，", parts);
            }
            if (eqPop.descriptionButton != null && eqPop.descriptionButton.GetInstanceID() == id)
            {
                GameObject? boxGo = eqPop.buffDescriptionBox != null ? eqPop.buffDescriptionBox.gameObject : null;
                return FormatKeywordToggleButtonLabel(boxGo, eqPop.equipmentData?.buffIndexList, useOptionState: true, requireContainer: false);
            }
        }

        var skPop = sel.GetComponentInParent<SkillPopupObject>();
        if (skPop != null)
        {
            if (skPop.skillActivationButton != null && skPop.skillActivationButton.GetInstanceID() == id)
            {
                string skBtn = (skPop.skillButtonText != null && skPop.skillButtonText.gameObject.activeInHierarchy)
                    ? GameLocale.LiveOrMsg(skPop.skillButtonText.text, "skill_label")
                    : GameLocale.Msg("skill_label");
                string skName = RichTextCleaner.Clean(skPop.title?.text);
                return string.IsNullOrWhiteSpace(skName) ? skBtn : $"{skBtn}，{skName}";
            }
            if (skPop.descriptionButton != null && skPop.descriptionButton.GetInstanceID() == id)
            {
                GameObject? boxGo = skPop.buffDescriptionBox != null ? skPop.buffDescriptionBox.gameObject : null;
                return FormatKeywordToggleButtonLabel(boxGo, skPop.skillData?.buffIndexList, useOptionState: true, requireContainer: false);
            }
        }

        var achPortraitPop = sel.GetComponentInParent<AchievementShopPortraitPopup>();
        if (achPortraitPop != null && achPortraitPop.purchaseButton != null && achPortraitPop.purchaseButton.GetInstanceID() == id)
        {
            string cost = RichTextCleaner.Clean(achPortraitPop.costText?.text);
            return string.IsNullOrWhiteSpace(cost) ? GameLocale.Msg("shop_buy") : $"{GameLocale.Msg("shop_buy")}（{cost}）";
        }

        var achSkillPop = sel.GetComponentInParent<AchievementShopSkillPopup>();
        if (achSkillPop != null && achSkillPop.purchaseButton != null && achSkillPop.purchaseButton.GetInstanceID() == id)
        {
            string cost = RichTextCleaner.Clean(achSkillPop.costText?.text);
            return string.IsNullOrWhiteSpace(cost) ? GameLocale.Msg("shop_buy") : $"{GameLocale.Msg("shop_buy")}（{cost}）";
        }

        var achPackPop = sel.GetComponentInParent<AchievementShopStarterPackPopup>();
        if (achPackPop != null)
        {
            if (achPackPop.purchaseButton != null && achPackPop.purchaseButton.GetInstanceID() == id)
            {
                string cost = RichTextCleaner.Clean(achPackPop.costText?.text);
                return string.IsNullOrWhiteSpace(cost) ? GameLocale.Msg("shop_buy") : $"{GameLocale.Msg("shop_buy")}（{cost}）";
            }
            if (achPackPop.deckInfoButton != null && achPackPop.deckInfoButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(achPackPop.deckInfoText?.text, "shop_pack_cards_btn");
        }

        var achEquipPop = sel.GetComponentInParent<AchievementShopEquipmentPopup>();
        if (achEquipPop != null && achEquipPop.purchaseButton != null && achEquipPop.purchaseButton.GetInstanceID() == id)
        {
            string cost = RichTextCleaner.Clean(achEquipPop.costText?.text);
            return string.IsNullOrWhiteSpace(cost) ? GameLocale.Msg("shop_buy") : $"{GameLocale.Msg("shop_buy")}（{cost}）";
        }

        var endFinish = sel.GetComponentInParent<EndingFinishPanelController>();
        if (endFinish != null && endFinish.acquisitionButton != null && endFinish.acquisitionButton.GetInstanceID() == id)
            return GameLocale.LiveOrMsg(endFinish.acquisitionButtonText?.text, "ending_claim_points");

        var evSub = sel.GetComponentInParent<MiniGame_EvidenceSubmit_Controller>();
        if (evSub != null)
        {
            if (evSub.confirmButton != null && evSub.confirmButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(evSub.confirmButtonText?.text, "OkButton");
            if (evSub.resetButton != null && evSub.resetButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(evSub.resetButtonText?.text, "ResetButton");
        }

        var hmSub = sel.GetComponentInParent<MiniGame_HerbMix_Controller>();
        if (hmSub != null)
        {
            if (hmSub.confirmButton != null && hmSub.confirmButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(hmSub.confirmButtonText?.text, "OkButton");
            if (hmSub.resetButton != null && hmSub.resetButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(hmSub.resetButtonText?.text, "ResetButton");
        }

        var mg310 = sel.GetComponentInParent<MiniGame_3101408>();
        if (mg310 != null && mg310.donateButton != null && mg310.donateButton.GetInstanceID() == id)
            return GameLocale.LiveOrMsg(mg310.donateButtonText?.text, "minigame_3101408_donate");

        var mg1003 = sel.GetComponentInParent<MiniGame_1003009>();
        if (mg1003 != null)
        {
            if (mg1003.OpenButton != null && mg1003.OpenButton.GetInstanceID() == id) return GameLocale.Msg("minigame_1003009_open");
            if (mg1003.AlertButton != null && mg1003.AlertButton.GetInstanceID() == id) return GameLocale.Msg("minigame_1003009_alert");
            if (mg1003.RadioButton != null && mg1003.RadioButton.GetInstanceID() == id) return GameLocale.Msg("minigame_1003009_radio");
        }

        var mg151 = sel.GetComponentInParent<MiniGame_1510199>();
        if (mg151 != null)
        {
            if (mg151.selectLucyButton != null && mg151.selectLucyButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(mg151.selectLucyText?.text, "minigame_companion_lucy");
            if (mg151.selectMKButton != null && mg151.selectMKButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(mg151.selectMKText?.text, "minigame_companion_mk");
        }

        var mg152 = sel.GetComponentInParent<MiniGame_1520115>();
        if (mg152 != null)
        {
            if (mg152.selectGarethButton != null && mg152.selectGarethButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(mg152.selectGarethText?.text, "minigame_companion_gareth");
            if (mg152.selectMKButton != null && mg152.selectMKButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(mg152.selectMKText?.text, "minigame_companion_mk");
        }

        var mg159 = sel.GetComponentInParent<MiniGame_1590310>();
        if (mg159 != null)
        {
            if (mg159.selectRavinaButton != null && mg159.selectRavinaButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(mg159.selectRavinaText?.text, "minigame_companion_ravina");
            if (mg159.selectMKButton != null && mg159.selectMKButton.GetInstanceID() == id)
                return GameLocale.LiveOrMsg(mg159.selectMKText?.text, "minigame_companion_mk");
        }

        var iaSel = sel.GetComponentInParent<InsideAreaInteractableSelectionPrefabController>();
        if (iaSel != null)
        {
            if (iaSel.revealButton != null && iaSel.revealButton.GetInstanceID() == id) return GameLocale.ObjectFallback("RevealButton");
            if (iaSel.closeButton != null && iaSel.closeButton.GetInstanceID() == id) return GameLocale.Msg("close_popup");
        }

        var bunkerKeypad = sel.GetComponentInParent<InteratableSelection_100001_BunkerPanel>();
        if (bunkerKeypad != null)
        {
            string bName = sel.gameObject.name ?? string.Empty;
            if (bName.Contains("Delete", StringComparison.OrdinalIgnoreCase) || bName.Contains("Back", StringComparison.OrdinalIgnoreCase))
                return GameLocale.Msg("bunker_keypad_del_btn");
            for (int d = 0; d <= 9; d++)
            {
                if (bName.EndsWith(d.ToString(), StringComparison.Ordinal))
                    return GameLocale.FmtMsg("bunker_keypad_btn_fmt", new { digit = d });
            }
        }

        var reopenReward = sel.GetComponent<InsideAreaRewardPopupOpenButton>() ?? sel.GetComponentInParent<InsideAreaRewardPopupOpenButton>();
        if (reopenReward != null && reopenReward.popupOpenButton != null && reopenReward.popupOpenButton.GetInstanceID() == id)
            return GameLocale.LiveOrMsg(reopenReward.popupOpenText?.text, "reopen_reward_btn");

        var reopenDel = sel.GetComponentInChildren<InsideAreaDeleteCardPopupReopentext>(true) ?? sel.GetComponentInParent<InsideAreaDeleteCardPopupReopentext>();
        if (reopenDel != null)
            return GameLocale.LiveOrMsg(reopenDel.reopenButtonText?.text, "reopen_delete_card_btn");

        var sentImg = sel.GetComponent<InsideAreaSentenceImage>() ?? sel.GetComponentInParent<InsideAreaSentenceImage>();
        if (sentImg != null && sentImg.imageButton != null && sentImg.imageButton.GetInstanceID() == id)
            return GameLocale.Msg("story_image_btn");

        return null;
    }

    private static bool HasOwnVisibleButtonText(Selectable sel)
    {
        var tmps = sel.GetComponentsInChildren<TMP_Text>(false);
        if (tmps != null)
        {
            foreach (var t in tmps)
            {
                if (t != null && t.gameObject.activeInHierarchy && !string.IsNullOrWhiteSpace(RichTextCleaner.Clean(t.text)))
                    return true;
            }
        }
        var uis = sel.GetComponentsInChildren<Text>(false);
        if (uis != null)
        {
            foreach (var t in uis)
            {
                if (t != null && t.gameObject.activeInHierarchy && !string.IsNullOrWhiteSpace(RichTextCleaner.Clean(t.text)))
                    return true;
            }
        }
        return false;
    }

    internal static string ExtractGameObjectLabel(GameObject go)
    {
        var texts = new List<string>();
        bool hasOwnSelectable = go.GetComponent<Selectable>() != null;
        int selfId = go.GetInstanceID();

        var tmpList = go.GetComponentsInChildren<TMP_Text>(false);
        if (tmpList != null)
        {
            foreach (var t in tmpList)
            {
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                if (hasOwnSelectable)
                {
                    var ownerSel = t.GetComponentInParent<Selectable>();
                    if (ownerSel != null && ownerSel.gameObject.GetInstanceID() != selfId)
                        continue;
                }
                string cleaned = RichTextCleaner.Clean(t.text);
                if (!string.IsNullOrWhiteSpace(cleaned) && !texts.Contains(cleaned))
                    texts.Add(cleaned);
            }
        }

        if (texts.Count == 0)
        {
            var uiTexts = go.GetComponentsInChildren<Text>(false);
            if (uiTexts != null)
            {
                foreach (var t in uiTexts)
                {
                    if (t == null || !t.gameObject.activeInHierarchy) continue;
                    if (hasOwnSelectable)
                    {
                        var ownerSel = t.GetComponentInParent<Selectable>();
                        if (ownerSel != null && ownerSel.gameObject.GetInstanceID() != selfId)
                            continue;
                    }
                    string cleaned = RichTextCleaner.Clean(t.text);
                    if (!string.IsNullOrWhiteSpace(cleaned) && !texts.Contains(cleaned))
                        texts.Add(cleaned);
                }
            }
        }

        if (texts.Count > 0)
            return string.Join("，", texts);

        if (go.transform.parent != null)
        {
            // Only pull sibling labels from parent when parent wraps a single interactive control row.
            int siblingSelectableCount = 0;
            var parentSels = go.transform.parent.GetComponentsInChildren<Selectable>(false);
            if (parentSels != null)
            {
                foreach (var ps in parentSels)
                {
                    if (ps == null || !ps.isActiveAndEnabled || !ps.gameObject.activeInHierarchy) continue;
                    if (ps.GetComponent<Scrollbar>() != null) continue;
                    siblingSelectableCount++;
                    if (siblingSelectableCount > 1) break;
                }
            }

            if (siblingSelectableCount <= 1)
            {
                var parentTmps = go.transform.parent.GetComponentsInChildren<TMP_Text>(false);
                if (parentTmps != null)
                {
                    var nearby = new List<string>();
                    foreach (var pt in parentTmps)
                    {
                        if (pt == null || !pt.gameObject.activeInHierarchy) continue;
                        var ownerSel = pt.GetComponentInParent<Selectable>();
                        if (ownerSel != null && ownerSel.gameObject.GetInstanceID() != selfId)
                            continue;
                        string cleaned = RichTextCleaner.Clean(pt.text);
                        if (!string.IsNullOrWhiteSpace(cleaned) && !nearby.Contains(cleaned))
                            nearby.Add(cleaned);
                    }
                    if (nearby.Count > 0)
                        return string.Join("，", nearby);
                }
            }
        }

        return string.Empty;
    }

    internal static string CleanOr(string? raw, string fallback)
    {
        string c = RichTextCleaner.Clean(raw);
        return string.IsNullOrWhiteSpace(c) ? fallback : c;
    }

    internal static void SendPointerClick(GameObject go)
    {
        var ped = new PointerEventData(EventSystem.current);
        ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerClickHandler);
    }

    internal static void SendPointerDownAndClick(GameObject go)
    {
        var ped = new PointerEventData(EventSystem.current);
        ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerDownHandler);
        ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerClickHandler);
        ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerUpHandler);
    }
}
