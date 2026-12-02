using System.Text;
using ShamblesAccess.Contracts;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

internal sealed class TutorialAndOverlayHandler
{
    private readonly IModHost _host;
    private readonly FocusNavigator _navigator;

    private string _lastTutorialText = string.Empty;
    private DateTime _lastTutorialUtc = DateTime.MinValue;
    private DateTime _nextInactiveTutorialPollUtc = DateTime.MinValue;
    private bool _wasTutorialActive;
    private bool _lastClickAllowed;
    private string _lastTrailerSubtitle = string.Empty;

    public TutorialAndOverlayHandler(IModHost host, FocusNavigator navigator)
    {
        _host = host;
        _navigator = navigator;
    }

    public void OnUpdate()
    {
        DateTime now = DateTime.UtcNow;
        if (!_wasTutorialActive && now < _nextInactiveTutorialPollUtc)
            return;

        var ctrl = FindActiveTutorial();
        if (ctrl == null)
        {
            if (_wasTutorialActive)
            {
                _wasTutorialActive = false;
                _lastTutorialText = string.Empty;
                _lastClickAllowed = false;
                _navigator.ScheduleRescan(180);
            }
            _nextInactiveTutorialPollUtc = now.AddMilliseconds(250);
            return;
        }

        _nextInactiveTutorialPollUtc = DateTime.MinValue;

        if (!_wasTutorialActive)
        {
            _wasTutorialActive = true;
            _lastClickAllowed = false;
            _navigator.ScheduleRescan(120, FocusKind.TutorialStep);
        }

        string text = ExtractTutorialText(ctrl, null);
        if (!string.IsNullOrWhiteSpace(text) && text != _lastTutorialText)
        {
            _lastTutorialText = text;
            _lastTutorialUtc = now;
            _host.Speak(GameLocale.FmtMsg("tutorial_step_fmt", new { text }), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(80, FocusKind.TutorialStep);
        }

        if (ctrl.isClickAllowed != _lastClickAllowed)
        {
            _lastClickAllowed = ctrl.isClickAllowed;
            if (_lastClickAllowed)
                _navigator.ScheduleRescan(60, FocusKind.TutorialStep);
        }
    }

    public void OnTutorialStarted(TutorialController? ctrl)
    {
        _nextInactiveTutorialPollUtc = DateTime.MinValue;
        _lastTutorialText = string.Empty;
        _lastClickAllowed = false;
        if (ctrl == null || !ctrl.gameObject.activeInHierarchy) return;
        if (FindActiveTutorial() == null && (ctrl.tutorial == null || ctrl.tutorial.Count == 0)) return;
        _navigator.ScheduleRescan(220, FocusKind.TutorialStep);
    }

    public void OnTutorialStep(TutorialController? ctrl, TutorialObject? obj)
    {
        _nextInactiveTutorialPollUtc = DateTime.MinValue;
        if (ctrl == null || !ctrl.gameObject.activeInHierarchy) return;
        string text = ExtractTutorialText(ctrl, obj);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var now = DateTime.UtcNow;
            if (text != _lastTutorialText || (now - _lastTutorialUtc).TotalMilliseconds > 900)
            {
                _lastTutorialText = text;
                _lastTutorialUtc = now;
                _host.Speak(GameLocale.FmtMsg("tutorial_step_fmt", new { text }), interrupt: true, channel: "popup");
            }
        }
        _navigator.ScheduleRescan(220, FocusKind.TutorialStep);
    }

    public void OnTutorialEndPopup(TutorialEndMessagePopup? popup)
    {
        if (popup == null || !popup.gameObject.activeInHierarchy) return;
        string msg = RichTextCleaner.Clean(popup.messageText?.text);
        string btn = RichTextCleaner.Clean(popup.buttonText?.text);
        string combined = string.Join("，", new[] { msg, btn }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(combined))
            _host.Speak(GameLocale.FmtMsg("tutorial_done_fmt", new { text = combined }), interrupt: true, channel: "popup");
        _navigator.ScheduleRescan(220);
    }

    public void OnEventHintOpened(EventHintManager? mgr)
    {
        if (mgr == null || !mgr.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(mgr.transform))
            return;

        var titles = CollectVisibleEventHintSummaries(mgr);
        if (titles.Count == 0)
        {
            _host.Speak(GameLocale.Msg("hint_empty"), interrupt: true, channel: "popup");
        }
        else
        {
            int previewCount = Math.Min(3, titles.Count);
            string preview = string.Join("；", titles.Take(previewCount));
            string tail = titles.Count > previewCount
                ? GameLocale.FmtMsg("hint_preview_tail_fmt", new { count = titles.Count }).Trim()
                : GameLocale.FmtMsg("hint_count_tail_fmt", new { count = titles.Count }).Trim();
            _host.Speak(GameLocale.FmtMsg("hint_summary_fmt", new { tail, preview }), interrupt: true, channel: "popup");
        }

        _navigator.ScheduleRescan(220, FocusKind.EventHintItem);
    }

    public void OnUIBarPopupOpened(string label, GameObject? targetObj)
    {
        bool isMap = (targetObj != null && targetObj.GetComponent<UIBarMapController>() != null) ||
                     label == GameLocale.PopupName("UIBarMap") ||
                     label == GameLocale.IconTooltip(3, "map");
        _navigator.ScheduleRescan(260, isMap ? FocusKind.AreaNodeItem : FocusKind.EventHintItem);
        if (targetObj == null || targetObj.activeInHierarchy)
            _host.Speak(GameLocale.FmtMsg("uibar_opened_fmt", new { label = GameLocale.PopupName(label) }), interrupt: true, channel: "popup");
    }

    public void OnUIBarMapOpened(UIBarMapController? map)
    {
        if (map == null || !map.gameObject.activeInHierarchy) return;
        _host.Speak(GameLocale.Msg("uibar_map_opened"), interrupt: true, channel: "popup");
        _navigator.ScheduleRescan(280, FocusKind.AreaNodeItem);
    }

    public void OnTrailerStarted(TrailerVideo? tv)
    {
        if (tv == null || !tv.gameObject.activeInHierarchy || tv.skipped) return;
        string kindName = GameLocale.EnumLabel("trailer_type", tv.type.ToString());
        string sub = tv.tmp != null && FocusNavigator.IsStrictlyVisible(tv.tmp.transform)
            ? RichTextCleaner.Clean(tv.tmp.text)
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(sub))
            _lastTrailerSubtitle = sub;

        string msg = string.IsNullOrWhiteSpace(sub)
            ? GameLocale.FmtMsg("trailer_playing_fmt", new { kind = kindName })
            : GameLocale.FmtMsg("trailer_sub_playing_fmt", new { kind = kindName, sub });
        _host.Speak(msg, interrupt: true, channel: "scene");
        _navigator.ScheduleRescan(200, FocusKind.TrailerControl);
    }

    public void OnEndingThanksShown(EndingTrailerThanksString? thanks)
    {
        if (thanks == null || !thanks.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(thanks.transform))
            return;
        string text = RichTextCleaner.Clean(thanks.thanksText?.text);
        if (!string.IsNullOrWhiteSpace(text))
            _host.Speak(text, interrupt: false, channel: "scene");
    }

    public bool TryHandleEscape()
    {
        var tvs = UnityEngine.Object.FindObjectsOfType<TrailerVideo>();
        if (tvs != null)
        {
            foreach (var tv in tvs)
            {
                if (tv == null || tv.skipped || !tv.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(tv.transform))
                    continue;
                tv.Skip();
                _host.Speak(GameLocale.Msg("trailer_skipped"), interrupt: true, channel: "action");
                _navigator.ScheduleRescan(240);
                return true;
            }
        }
        return false;
    }

    public bool CollectOverlayControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        bool tutorialExclusive = CollectTutorialControls(candidates, coveredGoIds);
        if (tutorialExclusive)
            return true;

        CollectEventHintControls(candidates, coveredGoIds);
        CollectTrailerControls(candidates, coveredGoIds);
        return false;
    }

    public string BuildOverlaySummary()
    {
        var tv = FindActiveTrailer();
        if (tv != null)
        {
            string sub = tv.tmp != null && FocusNavigator.IsStrictlyVisible(tv.tmp.transform)
                ? RichTextCleaner.Clean(tv.tmp.text)
                : _lastTrailerSubtitle;
            return string.IsNullOrWhiteSpace(sub)
                ? GameLocale.Msg("trailer_overlay")
                : GameLocale.FmtMsg("trailer_overlay_sub_fmt", new { sub });
        }

        var tut = FindActiveTutorial();
        if (tut != null)
        {
            string text = ExtractTutorialText(tut, null);
            return string.IsNullOrWhiteSpace(text)
                ? GameLocale.Msg("tutorial_ongoing")
                : GameLocale.FmtMsg("tutorial_wait_fmt", new { text });
        }

        var mgr = FindActiveEventHintManager();
        if (mgr != null)
        {
            var list = CollectVisibleEventHintSummaries(mgr);
            return list.Count == 0
                ? GameLocale.Msg("hint_empty")
                : GameLocale.FmtMsg("hint_full_fmt", new { count = list.Count, items = string.Join(GameLocale.SemicolonSep, list) });
        }

        return string.Empty;
    }

    private bool CollectTutorialControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var ctrl = FindActiveTutorial();
        if (ctrl == null) return false;

        string tutText = ExtractTutorialText(ctrl, null);
        bool hasVisibleText = !string.IsNullOrWhiteSpace(tutText);
        bool blackActive = IsOverlayGraphicActive(ctrl.blackImage, requireVisibleAlpha: true);
        bool clickBlockActive = IsOverlayGraphicActive(ctrl.clickBlockImage, requireVisibleAlpha: false);
        bool overlayBlocking = blackActive || clickBlockActive || hasVisibleText;

        var targetGo = clickBlockActive && ctrl.clickBlockImage != null
            ? ctrl.clickBlockImage
            : (blackActive && ctrl.blackImage != null ? ctrl.blackImage : ctrl.gameObject);

        coveredGoIds.Add(ctrl.gameObject.GetInstanceID());
        if (ctrl.blackImage != null) coveredGoIds.Add(ctrl.blackImage.GetInstanceID());
        if (ctrl.clickBlockImage != null) coveredGoIds.Add(ctrl.clickBlockImage.GetInstanceID());
        if (ctrl.inputBlockImage != null) coveredGoIds.Add(ctrl.inputBlockImage.GetInstanceID());

        // Also elevate the highlighted target control if it is visible and interactable.
        bool addedTarget = false;
        var found = ctrl.currentFoundObject;
        if (found != null && found.activeInHierarchy && FocusNavigator.IsStrictlyVisible(found.transform))
        {
            var sel = found.GetComponent<Selectable>() ?? found.GetComponentInChildren<Selectable>();
            if (sel != null && sel.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(sel.transform) && sel.IsInteractable())
            {
                coveredGoIds.Add(sel.gameObject.GetInstanceID());
                string targetLabel = FocusNavigator.ExtractSelectableName(sel);
                candidates.Add(FocusNavigator.BuildEntry(
                    sel.gameObject,
                    sel,
                    FocusKind.TutorialStep,
                    true,
                    GameLocale.FmtMsg("tutorial_target_fmt", new { label = targetLabel }),
                    modalBoostOverride: 5));
                addedTarget = true;
            }
        }

        if (ctrl.isClickAllowed)
        {
            string display = hasVisibleText ? tutText : GameLocale.Msg("tutorial_click_continue");
            candidates.Add(FocusNavigator.BuildEntry(
                targetGo,
                null,
                FocusKind.TutorialStep,
                true,
                GameLocale.FmtMsg("tutorial_entry_fmt", new { text = display }),
                modalBoostOverride: 5,
                customActivator: _ => ActivateTutorialStep(ctrl)));
        }
        else if (hasVisibleText && !addedTarget)
        {
            candidates.Add(FocusNavigator.BuildEntry(
                targetGo,
                null,
                FocusKind.TutorialStep,
                true,
                GameLocale.FmtMsg("tutorial_wait_fmt", new { text = tutText }),
                modalBoostOverride: 5,
                customActivator: _ => ActivateTutorialStep(ctrl)));
        }

        return overlayBlocking && (hasVisibleText || addedTarget || ctrl.isClickAllowed || (ctrl.tutorial != null && ctrl.tutorial.Count > 0));
    }

    private string ActivateTutorialStep(TutorialController ctrl)
    {
        if (ctrl == null || !ctrl.gameObject.activeInHierarchy || FindActiveTutorial() == null)
            return GameLocale.Msg("tutorial_ended");

        if (ctrl.isClickAllowed)
        {
            ctrl.clicked = true;
            TryInvokeChildButton(ctrl.clickBlockImage);
            TryInvokePooledTutorialButton(ctrl.pooledUITextBoxObjects);
            TryInvokePooledTutorialButton(ctrl.pooledTextBoxObjects);
            _navigator.ScheduleRescan(260);
            return GameLocale.Msg("tutorial_continue");
        }

        var found = ctrl.currentFoundObject;
        if (found != null && found.activeInHierarchy)
        {
            var btn = found.GetComponent<Button>() ?? found.GetComponentInChildren<Button>();
            if (btn != null && btn.IsInteractable())
            {
                btn.onClick?.Invoke();
                _navigator.ScheduleRescan(260);
                return GameLocale.Msg("tutorial_target_activated");
            }
        }

        return GameLocale.Msg("tutorial_wait");
    }

    private static void TryInvokeChildButton(GameObject? go)
    {
        if (go == null || !go.activeInHierarchy) return;
        var btn = go.GetComponent<Button>() ?? go.GetComponentInChildren<Button>();
        if (btn != null && btn.IsInteractable())
            btn.onClick?.Invoke();
    }

    private static void TryInvokePooledTutorialButton(Il2CppSystem.Collections.Generic.List<GameObject>? list)
    {
        if (list == null) return;
        foreach (var go in list)
        {
            if (go == null || !go.activeInHierarchy) continue;
            var btn = go.GetComponentInChildren<Button>();
            if (btn != null && btn.IsInteractable())
            {
                btn.onClick?.Invoke();
                return;
            }
        }
    }

    private static void CollectEventHintControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<EventHintObject>();
        if (arr == null) return;

        foreach (var eh in arr)
        {
            if (eh == null) continue;
            var btn = eh.targetTrackButton;
            coveredGoIds.Add(eh.gameObject.GetInstanceID());
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!eh.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(eh.transform))
                continue;
            if (btn == null || !btn.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(btn.transform) || !btn.IsInteractable())
                continue;

            string title = RichTextCleaner.Clean(eh.eventHintTitle?.text);
            if (string.IsNullOrWhiteSpace(title) && eh.currentEventHint != null)
                title = RichTextCleaner.Clean(eh.currentEventHint.titleText);

            string desc = RichTextCleaner.Clean(eh.eventHintDescribe?.text);
            if (string.IsNullOrWhiteSpace(desc) && eh.currentEventHint != null)
                desc = RichTextCleaner.Clean(eh.currentEventHint.descriptionText);

            bool isNew = (eh.newAlarmObject != null && eh.newAlarmObject.activeInHierarchy) ||
                         (eh.currentEventHint != null && eh.currentEventHint.isNew);
            string trackLabel = RichTextCleaner.Clean(eh.targetTrackButtonText?.text);
            if (string.IsNullOrWhiteSpace(trackLabel)) trackLabel = GameLocale.Msg("hint_track_default");

            string body = string.Join("，", new[] { title, desc }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(body)) body = GameLocale.Msg("event_hint");
            if (isNew) body += GameLocale.Msg("hint_new_suffix");
            body += $"（{trackLabel}）";

            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.EventHintItem,
                true,
                GameLocale.FmtMsg("hint_entry_fmt", new { body })));
        }
    }

    private void CollectTrailerControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var tv = FindActiveTrailer();
        if (tv == null) return;

        coveredGoIds.Add(tv.gameObject.GetInstanceID());
        candidates.Add(FocusNavigator.BuildEntry(
            tv.gameObject,
            null,
            FocusKind.TrailerControl,
            true,
            GameLocale.Msg("trailer_skip_entry"),
            modalBoostOverride: 5,
            customActivator: _ =>
            {
                if (!tv.skipped)
                {
                    tv.Skip();
                    _navigator.ScheduleRescan(240);
                }
                return GameLocale.Msg("trailer_skip_done");
            }));
    }

    internal static bool IsTutorialOverlayActive() => FindActiveTutorial() != null;

    internal static bool IsTrailerOverlayActive() => FindActiveTrailer() != null;

    private static TutorialController? FindActiveTutorial()
    {
        var all = UnityEngine.Object.FindObjectsOfType<TutorialController>();
        if (all == null) return null;
        foreach (var ctrl in all)
        {
            if (ctrl == null || !ctrl.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ctrl.transform))
                continue;
            if (ctrl.canvas != null && !ctrl.canvas.enabled)
                continue;

            bool hasPrompt = HasVisibleTextBox(ctrl.pooledUITextBoxObjects) ||
                             HasVisibleTextBox(ctrl.pooledTextBoxObjects) ||
                             HasVisibleNonEmptyText(ctrl.uiText);
            if (hasPrompt)
                return ctrl;

            // TutorialController.Awake unconditionally launches BlockInputUI(), which activates
            // inputBlockImage briefly even outside any tutorial. Never treat inputBlockImage alone
            // as an active tutorial, and require an active tutorial queue or highlighted target
            // alongside clickBlockImage / visible blackImage so transition fades do not hijack Enter.
            bool hasBlockingOverlay = IsOverlayGraphicActive(ctrl.clickBlockImage, requireVisibleAlpha: false) ||
                                      IsOverlayGraphicActive(ctrl.blackImage, requireVisibleAlpha: true);
            if (!hasBlockingOverlay)
                continue;

            bool hasTutorialSequence = ctrl.tutorial != null && ctrl.tutorial.Count > 0;
            bool hasTarget = HasVisibleTutorialTarget(ctrl);
            if (hasTutorialSequence || hasTarget)
                return ctrl;
        }
        return null;
    }

    private static bool IsOverlayGraphicActive(GameObject? go, bool requireVisibleAlpha)
    {
        if (go == null || !go.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(go.transform))
            return false;
        if (!requireVisibleAlpha)
            return true;

        var g = go.GetComponent<Graphic>();
        return g == null || g.color.a > 0.05f;
    }

    private static bool HasVisibleTutorialTarget(TutorialController ctrl)
    {
        var found = ctrl.currentFoundObject;
        if (found == null || !found.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(found.transform))
            return false;
        var sel = found.GetComponent<Selectable>() ?? found.GetComponentInChildren<Selectable>();
        return sel != null && sel.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(sel.transform) && sel.IsInteractable();
    }

    private static bool HasVisibleTextBox(Il2CppSystem.Collections.Generic.List<GameObject>? list)
    {
        if (list == null) return false;
        foreach (var go in list)
        {
            if (HasVisibleNonEmptyText(go))
                return true;
        }
        return false;
    }

    private static bool HasVisibleNonEmptyText(GameObject? root)
    {
        if (root == null || !root.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(root.transform))
            return false;

        var tmps = root.GetComponentsInChildren<TMP_Text>(false);
        if (tmps != null)
        {
            foreach (var t in tmps)
            {
                if (t != null && !string.IsNullOrWhiteSpace(t.text) && FocusNavigator.IsStrictlyVisible(t.transform) && !string.IsNullOrWhiteSpace(RichTextCleaner.Clean(t.text)))
                    return true;
            }
        }

        var legacy = root.GetComponentsInChildren<Text>(false);
        if (legacy != null)
        {
            foreach (var t in legacy)
            {
                if (t != null && !string.IsNullOrWhiteSpace(t.text) && FocusNavigator.IsStrictlyVisible(t.transform) && !string.IsNullOrWhiteSpace(RichTextCleaner.Clean(t.text)))
                    return true;
            }
        }

        return false;
    }

    private static string ExtractTutorialText(TutorialController ctrl, TutorialObject? obj)
    {
        var parts = new List<string>();
        if (obj?.description != null)
        {
            foreach (var raw in obj.description)
            {
                string cleaned = RichTextCleaner.Clean(raw);
                if (!string.IsNullOrWhiteSpace(cleaned) && !parts.Contains(cleaned))
                    parts.Add(cleaned);
            }
        }

        if (parts.Count == 0)
            CollectPoolTexts(ctrl.pooledUITextBoxObjects, parts);
        if (parts.Count == 0)
            CollectPoolTexts(ctrl.pooledTextBoxObjects, parts);
        if (parts.Count == 0 && ctrl.uiText != null && ctrl.uiText.activeInHierarchy && FocusNavigator.IsStrictlyVisible(ctrl.uiText.transform))
            CollectChildTexts(ctrl.uiText, parts);

        return string.Join(" ", parts);
    }

    private static void CollectPoolTexts(Il2CppSystem.Collections.Generic.List<GameObject>? pool, List<string> parts)
    {
        if (pool == null) return;
        foreach (var go in pool)
        {
            if (go == null || !go.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(go.transform))
                continue;
            CollectChildTexts(go, parts);
        }
    }

    private static void CollectChildTexts(GameObject go, List<string> parts)
    {
        var tmps = go.GetComponentsInChildren<TMP_Text>(false);
        if (tmps != null)
        {
            foreach (var t in tmps)
            {
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                string cleaned = RichTextCleaner.Clean(t.text);
                if (!string.IsNullOrWhiteSpace(cleaned) && !parts.Contains(cleaned))
                    parts.Add(cleaned);
            }
        }

        var legacy = go.GetComponentsInChildren<Text>(false);
        if (legacy != null)
        {
            foreach (var t in legacy)
            {
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                string cleaned = RichTextCleaner.Clean(t.text);
                if (!string.IsNullOrWhiteSpace(cleaned) && !parts.Contains(cleaned))
                    parts.Add(cleaned);
            }
        }
    }

    private static EventHintManager? FindActiveEventHintManager()
    {
        var all = UnityEngine.Object.FindObjectsOfType<EventHintManager>();
        if (all == null) return null;
        foreach (var m in all)
        {
            if (m != null && m.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(m.transform))
                return m;
        }
        return null;
    }

    private static List<string> CollectVisibleEventHintSummaries(EventHintManager mgr)
    {
        var res = new List<string>();
        var list = mgr.currentEventHintObjectList;
        if (list == null) return res;

        foreach (var go in list)
        {
            if (go == null || !go.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(go.transform))
                continue;
            var eh = go.GetComponent<EventHintObject>();
            if (eh == null) continue;

            string title = RichTextCleaner.Clean(eh.eventHintTitle?.text);
            if (string.IsNullOrWhiteSpace(title) && eh.currentEventHint != null)
                title = RichTextCleaner.Clean(eh.currentEventHint.titleText);

            string desc = RichTextCleaner.Clean(eh.eventHintDescribe?.text);
            if (string.IsNullOrWhiteSpace(desc) && eh.currentEventHint != null)
                desc = RichTextCleaner.Clean(eh.currentEventHint.descriptionText);

            bool isNew = (eh.newAlarmObject != null && eh.newAlarmObject.activeInHierarchy) ||
                         (eh.currentEventHint != null && eh.currentEventHint.isNew);
            string line = string.Join("：", new[] { title, desc }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrWhiteSpace(line))
                res.Add(isNew ? $"{GameLocale.Msg("hint_new_prefix")}{line}" : line);
        }
        return res;
    }

    private static TrailerVideo? FindActiveTrailer()
    {
        var all = UnityEngine.Object.FindObjectsOfType<TrailerVideo>();
        if (all == null) return null;
        foreach (var tv in all)
        {
            if (tv != null && !tv.skipped && tv.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(tv.transform))
                return tv;
        }
        return null;
    }
}

