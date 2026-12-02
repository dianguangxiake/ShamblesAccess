using System.Text;
using ShamblesAccess.Contracts;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ShamblesAccess.Module;

internal sealed class BattleHandler
{
    private readonly IModHost _host;
    private readonly FocusNavigator _navigator;

    private BattleCardInputSystem? _pendingTargetCard;
    private BattleSkillInputSystem? _pendingTargetSkill;
    private string _lastDialogue = string.Empty;
    private ENUM_BATTLE_PHASE_TARGET _lastTurn = ENUM_BATTLE_PHASE_TARGET.NONE;
    private bool _handOnlyBattleView = true;
    private int _enemyCycleIndex = -1;
    private ENUM_CARD_LIST_TYPE? _activeCardListType;
    private static readonly Dictionary<int, string> _characterBaseNameCache = new();

    public static void InvalidateStaticCaches() => _characterBaseNameCache.Clear();

    public bool IsSelectingTarget => _pendingTargetCard != null || _pendingTargetSkill != null;

    public BattleHandler(IModHost host, FocusNavigator navigator)
    {
        _host = host;
        _navigator = navigator;
    }

    public void ResetState()
    {
        _pendingTargetCard = null;
        _pendingTargetSkill = null;
        _lastDialogue = string.Empty;
        _lastTurn = ENUM_BATTLE_PHASE_TARGET.NONE;
        _enemyCycleIndex = -1;
        _activeCardListType = null;
    }

    public bool TryHandleEscape()
    {
        if (!IsSelectingTarget)
            return false;

        CancelTargetSelection(GameLocale.Msg("battle_cancel_target"));
        return true;
    }

    public void OnBattleStart(BattleManager bm)
    {
        ResetState();
        try
        {
            var sb = new StringBuilder(GameLocale.Msg("battle_enter"));
            string enemyOverview = BuildEnemiesSummaryInternal(bm);
            if (!string.IsNullOrWhiteSpace(enemyOverview))
                sb.Append($"，{enemyOverview}");
            _host.Speak(sb.ToString(), interrupt: true, channel: "battle");
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnBattleStart error: {ex.Message}");
        }
        _navigator.ScheduleRescan(450, FocusKind.BattleCard);
    }

    public void OnTurnChanged(BattleManager bm, ENUM_BATTLE_PHASE_TARGET target)
    {
        if (target == _lastTurn && target != ENUM_BATTLE_PHASE_TARGET.PLAYER)
            return;
        _lastTurn = target;

        if (target != ENUM_BATTLE_PHASE_TARGET.PLAYER)
        {
            _pendingTargetCard = null;
            _pendingTargetSkill = null;
            if (target == ENUM_BATTLE_PHASE_TARGET.ALL_ENEMIES || target == ENUM_BATTLE_PHASE_TARGET.ENEMY1)
                _host.Speak(GameLocale.Msg("battle_enemy_turn"), interrupt: false, channel: "battle");
            _navigator.ScheduleRescan(200);
            return;
        }

        try
        {
            var ps = bm.battlePlayerObject?.battlePlayerStatus;
            string stats = ps != null
                ? GameLocale.FmtMsg("battle_player_turn_stats_fmt", new
                {
                    hpLabel = GameLocale.CleanStatLabel(c => c.HpString, "hp_label"),
                    hp = ps.CurrentHp,
                    maxHp = ps.MaxHp,
                    shield = ps.CurrentShield,
                    apLabel = GameLocale.CleanStatLabel(c => c.ApString, "ap_label"),
                    ap = ps.CurrentAp,
                    maxAp = ps.MaxAp
                })
                : GameLocale.Msg("battle_player_turn");
            int handCount = bm.battleCardManager?.Hand != null ? bm.battleCardManager.Hand.Count : 0;
            _host.Speak(GameLocale.FmtMsg("battle_turn_hand_fmt", new { stats, hand = handCount }), interrupt: false, channel: "battle");
        }
        catch
        {
            _host.Speak(GameLocale.Msg("battle_player_turn"), interrupt: false, channel: "battle");
        }
        _navigator.ScheduleRescan(450, FocusKind.BattleCard);
    }

    public void OnBattleDialogueShown(BattleDialogueManager? dm)
    {
        if (dm == null) return;
        try
        {
            string txt = RichTextCleaner.Clean(dm.dialogueText?.text);
            if (string.IsNullOrWhiteSpace(txt))
                txt = RichTextCleaner.Clean(dm.currentDialogue?.ToString());
            if (!string.IsNullOrWhiteSpace(txt) && txt != _lastDialogue)
            {
                _lastDialogue = txt;
                _host.Speak(GameLocale.FmtMsg("battle_dialogue_fmt", new { text = txt }), interrupt: true, channel: "story");
            }
            _navigator.ScheduleRescan(180, FocusKind.BattleDialogue);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"OnBattleDialogueShown error: {ex.Message}");
        }
    }

    public void OnBattleResult(bool victory, BattleStartEndAnimator? anim)
    {
        ResetState();
        string title = victory
            ? GameLocale.Term(c => c.BattleVictoryString, "battle_victory")
            : GameLocale.Term(c => c.BattleLoseString, "battle_lose");
        try
        {
            var extra = new List<string> { title };
            if (anim != null && anim.goldData != null && anim.goldData.Count > 0)
                extra.Add(GameLocale.Msg("battle_rewards_leave"));
            else
                extra.Add(GameLocale.Msg("battle_continue_hint"));
            _host.Speak(string.Join("，", extra), interrupt: true, channel: "battle");
        }
        catch
        {
            _host.Speak(title, interrupt: true, channel: "battle");
        }
        _navigator.ScheduleRescan(350, FocusKind.BattleVictoryContinue);
    }

    public void OnCurseSelectStarted(BattleCursePopupObject? popup)
    {
        _host.Speak(GameLocale.Msg("battle_curse_prompt"), interrupt: true, channel: "popup");
        _navigator.ScheduleRescan(280, FocusKind.BattleCurseOption);
    }

    public void OnBattleCardListPopupOpened(BattleCardListPopup? popup)
    {
        if (popup == null) return;
        try
        {
            var sp = popup.popupBackgroundImage?.sprite;
            if (sp != null)
            {
                if (popup.graveyardBackground != null && sp == popup.graveyardBackground)
                    _activeCardListType = ENUM_CARD_LIST_TYPE.GRAVEYARD;
                else if (popup.deckBackground != null && sp == popup.deckBackground)
                    _activeCardListType = ENUM_CARD_LIST_TYPE.DECK;
            }
        }
        catch { }

        string title = GameLocale.LiveOrMsg(popup.popupTitle?.text, "battle_card_list_default");
        int cnt = popup.cardList != null ? popup.cardList.Count : 0;
        _host.Speak(GameLocale.FmtMsg("battle_card_list_fmt", new { title, count = cnt }), interrupt: true, channel: "popup");
        _navigator.ScheduleRescan(260);
    }

    public void OnBattleCardListUpdated(BattleCardListPopup? popup)
    {
        if (popup == null || !popup.gameObject.activeInHierarchy)
            return;
        _navigator.ScheduleRescan(140);
    }

    public void OnBattleHandUpdated()
    {
        var bm = BattleManager.Instance;
        if (bm == null || !bm.gameObject.activeInHierarchy || bm.IsBattleEnd)
            return;
        _navigator.ScheduleRescan(280);
    }

    internal static bool CanReuseBattleSnapshot(IReadOnlyList<FocusEntry> items)
    {
        try
        {
            var bm = BattleManager.Instance;
            if (bm == null || !bm.gameObject.activeInHierarchy)
                return true;

            var listPop = UnityEngine.Object.FindObjectOfType<BattleCardListPopup>();
            if (listPop != null && listPop.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(listPop.transform))
            {
                int expected = CountPopupCardObjects(listPop);
                int actual = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i].Kind == FocusKind.InfoCard)
                        actual++;
                }
                return actual == expected;
            }

            if (bm.IsBattleEnd || bm.CurrentTurn != ENUM_BATTLE_PHASE_TARGET.PLAYER)
                return true;
            if (bm.battleEnemyManager != null && bm.battleEnemyManager.isEnemyPlaying)
                return true;
            if (HasBlockingBattleInterrupt(bm) || HasAnyBattlePopupOpen())
                return true;

            for (int i = 0; i < items.Count; i++)
            {
                if (IsBattleOverlayKind(items[i].Kind))
                    return true;
            }

            var cardMgr = bm.battleCardManager;
            if (cardMgr == null || !cardMgr.IsHandEnabled)
                return true;

            var liveHand = new Dictionary<int, bool>();
            var ps = bm.battlePlayerObject?.battlePlayerStatus;
            foreach (var ci in EnumerateActiveHandCards(cardMgr))
            {
                Card? card = ci.thisCard;
                if (card == null) continue;
                bool usable = ComputeHandCardUsable(ci, card, cardMgr, ps, out _);
                liveHand[ci.gameObject.GetInstanceID()] = usable;
            }

            int itemCardCount = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Kind != FocusKind.BattleCard)
                    continue;
                itemCardCount++;
                if (!liveHand.TryGetValue(items[i].InstanceId, out bool liveUsable) ||
                    liveUsable != items[i].IsInteractable)
                    return false;
            }
            return itemCardCount == liveHand.Count;
        }
        catch
        {
            return true;
        }
    }

    public void FilterBattleFocusEntries(List<FocusEntry> topLayer, int maxBoost)
    {
        var bm = BattleManager.Instance;
        if (bm == null || !bm.gameObject.activeInHierarchy)
            return;

        if (maxBoost > 0 || !_handOnlyBattleView || IsSelectingTarget)
            return;
        if (bm.IsBattleEnd || bm.CurrentTurn != ENUM_BATTLE_PHASE_TARGET.PLAYER)
            return;
        if (bm.battleEnemyManager != null && bm.battleEnemyManager.isEnemyPlaying)
            return;

        for (int i = 0; i < topLayer.Count; i++)
        {
            if (IsBattleOverlayKind(topLayer[i].Kind))
                return;
        }

        var handCards = topLayer.Where(e => e.Kind == FocusKind.BattleCard).ToList();
        if (handCards.Count > 0)
        {
            topLayer.Clear();
            topLayer.AddRange(handCards);
            return;
        }

        var turnEndOnly = topLayer.Where(e => e.Kind == FocusKind.BattleTurnEnd).ToList();
        if (turnEndOnly.Count > 0)
        {
            topLayer.Clear();
            topLayer.AddRange(turnEndOnly);
        }
    }

    private static bool IsBattleOverlayKind(FocusKind kind) =>
        kind == FocusKind.BattleDialogue ||
        kind == FocusKind.BattleVictoryContinue ||
        kind == FocusKind.BattleCurseOption ||
        kind == FocusKind.BattleTargetEnemy ||
        kind == FocusKind.StoryChoice ||
        kind == FocusKind.Encounter ||
        kind == FocusKind.NextStory ||
        kind == FocusKind.ShopItem ||
        kind == FocusKind.DeleteCard ||
        kind == FocusKind.TutorialStep ||
        kind == FocusKind.TrailerControl;

    public bool TryHandleBattleHotkey()
    {
        var bm = BattleManager.Instance;
        if (bm == null || !bm.gameObject.activeInHierarchy)
            return false;

        bool d = Input.GetKeyDown(KeyCode.D);
        bool g = Input.GetKeyDown(KeyCode.G);
        bool i = Input.GetKeyDown(KeyCode.I);
        bool o = Input.GetKeyDown(KeyCode.O);
        bool k = Input.GetKeyDown(KeyCode.K);
        bool e = Input.GetKeyDown(KeyCode.E);
        bool t = Input.GetKeyDown(KeyCode.T);
        bool v = Input.GetKeyDown(KeyCode.V);
        if (!d && !g && !i && !o && !k && !e && !t && !v)
            return false;

        if (o)
        {
            if (HasBlockingBattleInterrupt(bm) || HasOpenNonOptionBattlePopup())
                _host.Speak(GameLocale.Msg("battle_shortcut_unavailable"), interrupt: true, channel: "focus");
            else
                _navigator.ToggleOptionModalHotkey();
            return true;
        }

        if (d)
        {
            ToggleBattleCardList(bm, ENUM_CARD_LIST_TYPE.DECK, "battle_deck_closed", "battle_deck_btn_missing");
            return true;
        }

        if (g)
        {
            ToggleBattleCardList(bm, ENUM_CARD_LIST_TYPE.GRAVEYARD, "battle_graveyard_closed", "battle_graveyard_btn_missing");
            return true;
        }

        if (i)
        {
            ToggleBattleCharacterInfo(bm);
            return true;
        }

        if (e)
        {
            ReadNextEnemyDetailedHotkey(bm);
            return true;
        }

        if (HasBlockingBattleInterrupt(bm) || HasAnyBattlePopupOpen() || IsSelectingTarget ||
            bm.IsBattleEnd || bm.CurrentTurn != ENUM_BATTLE_PHASE_TARGET.PLAYER ||
            (bm.battleEnemyManager != null && bm.battleEnemyManager.isEnemyPlaying))
        {
            _host.Speak(GameLocale.Msg("battle_shortcut_unavailable"), interrupt: true, channel: "focus");
            return true;
        }

        if (k)
        {
            TriggerActiveSkillHotkey(bm);
            return true;
        }

        if (t)
        {
            TriggerTurnEndHotkey(bm);
            return true;
        }

        if (v)
        {
            _handOnlyBattleView = !_handOnlyBattleView;
            _navigator.RefreshItems(keepCurrent: true);
            _host.Speak(
                GameLocale.Msg(_handOnlyBattleView ? "battle_view_hand_only_fmt" : "battle_view_full_fmt"),
                interrupt: true,
                channel: "focus");
            return true;
        }

        return false;
    }

    private void ToggleBattleCardList(BattleManager bm, ENUM_CARD_LIST_TYPE targetType, string closedKey, string missingKey)
    {
        var listPop = UnityEngine.Object.FindObjectOfType<BattleCardListPopup>();
        if (listPop != null && listPop.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(listPop.transform))
        {
            ENUM_CARD_LIST_TYPE currentType = ResolveOpenCardListType(listPop);
            if (currentType == targetType)
            {
                CloseBattleCardListPopup(listPop);
                _activeCardListType = null;
                _host.Speak(GameLocale.Msg(closedKey), interrupt: true, channel: "popup");
                _navigator.ScheduleRescan(200);
                return;
            }
        }

        if (HasBlockingBattleInterrupt(bm) || HasAnyPopupExceptCardList() || IsSelectingTarget ||
            bm.IsBattleEnd || (bm.battleEnemyManager != null && bm.battleEnemyManager.isEnemyPlaying))
        {
            _host.Speak(GameLocale.Msg("battle_shortcut_unavailable"), interrupt: true, channel: "focus");
            return;
        }

        var btns = UnityEngine.Object.FindObjectsOfType<BattleCardListPopupButton>();
        if (btns != null)
        {
            foreach (var b in btns)
            {
                if (b == null || b.listType != targetType || !b.gameObject.activeInHierarchy)
                    continue;
                var uiBtn = b.GetComponent<Button>() ?? b.GetComponentInChildren<Button>(true);
                if (uiBtn != null && uiBtn.gameObject.activeInHierarchy && uiBtn.IsInteractable())
                {
                    _activeCardListType = targetType;
                    uiBtn.onClick?.Invoke();
                    return;
                }
            }
        }

        _host.Speak(GameLocale.Msg(missingKey), interrupt: true, channel: "focus");
    }

    private ENUM_CARD_LIST_TYPE ResolveOpenCardListType(BattleCardListPopup listPop)
    {
        try
        {
            var sp = listPop.popupBackgroundImage?.sprite;
            if (sp != null)
            {
                if (listPop.graveyardBackground != null && sp == listPop.graveyardBackground)
                    return ENUM_CARD_LIST_TYPE.GRAVEYARD;
                if (listPop.deckBackground != null && sp == listPop.deckBackground)
                    return ENUM_CARD_LIST_TYPE.DECK;
            }
        }
        catch { }
        return _activeCardListType ?? ENUM_CARD_LIST_TYPE.DECK;
    }

    private void CloseBattleCardListPopup(BattleCardListPopup listPop)
    {
        try
        {
            var popClose = listPop.GetComponentInChildren<PopupClose>(true);
            if (popClose != null && popClose.closeButtons != null)
            {
                foreach (var cb in popClose.closeButtons)
                {
                    if (cb != null && cb.gameObject.activeInHierarchy && cb.IsInteractable())
                    {
                        cb.onClick?.Invoke();
                        return;
                    }
                }
            }
        }
        catch { }

        _navigator.TryEscapeOrCloseTop();
        if (listPop != null && listPop.gameObject.activeInHierarchy)
            listPop.gameObject.SetActive(false);
    }

    private void ToggleBattleCharacterInfo(BattleManager bm)
    {
        var charInfo = UnityEngine.Object.FindObjectOfType<UIBarCharacterInfoUIController>();
        if (charInfo != null && charInfo.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(charInfo.transform))
        {
            if (charInfo.closeButton != null && charInfo.closeButton.IsInteractable())
                charInfo.closeButton.onClick?.Invoke();
            else
                charInfo.gameObject.SetActive(false);
            _host.Speak(GameLocale.Msg("battle_char_info_closed"), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(200);
            return;
        }

        var insideChar = UnityEngine.Object.FindObjectOfType<InsideAreaCharacterInfoController>();
        if (insideChar != null && insideChar.IsOpened && insideChar.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(insideChar.transform))
        {
            if (insideChar.characterInfoButton != null && insideChar.characterInfoButton.IsInteractable())
                insideChar.characterInfoButton.onClick?.Invoke();
            else
                insideChar.OnDragRight();
            _host.Speak(GameLocale.Msg("battle_char_info_closed"), interrupt: true, channel: "popup");
            _navigator.ScheduleRescan(220);
            return;
        }

        if (HasBlockingBattleInterrupt(bm) || HasAnyBattlePopupOpen() || IsSelectingTarget ||
            bm.IsBattleEnd || (bm.battleEnemyManager != null && bm.battleEnemyManager.isEnemyPlaying))
        {
            _host.Speak(GameLocale.Msg("battle_shortcut_unavailable"), interrupt: true, channel: "focus");
            return;
        }

        var bar = UnityEngine.Object.FindObjectOfType<UIBarController>();
        if (bar != null && bar.gameObject.activeInHierarchy)
        {
            if (bar.characterInfoButton != null && bar.characterInfoButton.gameObject.activeInHierarchy && bar.characterInfoButton.IsInteractable())
            {
                bar.characterInfoButton.onClick?.Invoke();
                return;
            }
            try
            {
                bar.OpenCharacterInfoPopup();
                return;
            }
            catch { }
        }

        if (insideChar != null && insideChar.gameObject.activeInHierarchy && insideChar.characterInfoButton != null && insideChar.characterInfoButton.IsInteractable())
        {
            insideChar.characterInfoButton.onClick?.Invoke();
            return;
        }

        _host.Speak(GameLocale.Msg("battle_char_info_missing"), interrupt: true, channel: "focus");
    }

    private void TriggerActiveSkillHotkey(BattleManager bm)
    {
        var si = bm.battleSkill ?? UnityEngine.Object.FindObjectOfType<BattleSkillInputSystem>();
        var ps = bm.battlePlayerObject?.battlePlayerStatus;
        if (ps == null || !IsValidActiveSkill(ps.PlayerSkill) || si == null)
        {
            _host.Speak(GameLocale.Msg("battle_skill_none_short"), interrupt: true, channel: "focus");
            return;
        }

        Skill skill = ps.PlayerSkill!;
        string name = RichTextCleaner.StripAllTags(skill.Name);
        bool scriptUsable = si.skillScript == null || si.skillScript.IsUsable;
        bool ready = si.isClickable && si.isSkillReady && ps.SkillCoolDown <= 0 && scriptUsable;
        if (!ready)
        {
            string reasonText = ps.SkillCoolDown > 0
                ? GameLocale.FmtMsg("battle_skill_disabled_cd_fmt", new { name, cd = ps.SkillCoolDown })
                : GameLocale.FmtMsg("battle_skill_disabled_unready_fmt", new { name });
            _host.Speak(reasonText, interrupt: true, channel: "focus");
            return;
        }

        if (SkillRequiresTarget(si, skill))
        {
            _pendingTargetCard = null;
            _pendingTargetSkill = si;
            _navigator.ScheduleRescan(40, FocusKind.BattleTargetEnemy);
            _host.Speak(GameLocale.FmtMsg("battle_select_skill_target_fmt", new { name }), interrupt: true, channel: "focus");
            return;
        }

        string msg = ExecuteBattleSkill(bm, si, null, null);
        _host.Speak(msg, interrupt: true, channel: "focus");
        _navigator.ScheduleRescan(120);
    }

    private void ReadNextEnemyDetailedHotkey(BattleManager bm)
    {
        if (HasBlockingBattleInterrupt(bm) || HasAnyBattlePopupOpen() || bm.IsBattleEnd)
        {
            _host.Speak(GameLocale.Msg("battle_shortcut_unavailable"), interrupt: true, channel: "focus");
            return;
        }

        var living = new List<(BattleEnemyObject Enemy, int Slot)>();
        var enemies = bm.battleEnemyManager?.BattleEnemyObjectList;
        if (enemies != null)
        {
            for (int i = 0; i < enemies.Count; i++)
            {
                var enemy = enemies[i];
                if (enemy == null || !enemy.gameObject.activeInHierarchy || enemy.enemyStatus == null || enemy.enemyStatus.CurrentHp <= 0)
                    continue;
                living.Add((enemy, i + 1));
            }
        }

        if (living.Count == 0)
        {
            _enemyCycleIndex = -1;
            _host.Speak(GameLocale.Msg("battle_no_enemies"), interrupt: true, channel: "focus");
            return;
        }

        _enemyCycleIndex = (_enemyCycleIndex + 1) % living.Count;
        var target = living[_enemyCycleIndex];
        string detail = DescribeEnemyDetailed(bm, target.Enemy, target.Slot);
        _host.Speak(detail, interrupt: true, channel: "focus");
    }

    private void TriggerTurnEndHotkey(BattleManager bm)
    {
        Button? btn = null;
        var teb = UnityEngine.Object.FindObjectOfType<TurnEndButton>();
        if (teb != null && teb.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(teb.transform))
            btn = teb.turnEndButton ?? bm.turnEndButton;
        else
            btn = bm.turnEndButton;

        if (btn != null && btn.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(btn.transform) && btn.IsInteractable())
        {
            btn.onClick?.Invoke();
            _host.Speak(GameLocale.Msg("battle_turn_end_requested"), interrupt: true, channel: "focus");
            _navigator.ScheduleRescan(180);
            return;
        }

        _host.Speak(GameLocale.Msg("battle_turn_end_not_ready"), interrupt: true, channel: "focus");
    }

    private static bool HasBlockingBattleInterrupt(BattleManager bm)
    {
        var dm = bm.battleDialogueManager;
        if (dm != null && dm.dialoguePanel != null && FocusNavigator.IsStrictlyVisible(dm.dialoguePanel.transform))
            return true;

        var anim = bm.battleStartEndAnimator;
        if (anim != null && anim.moveSceneButton != null && anim.moveSceneButton.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(anim.moveSceneButton.transform))
            return true;

        var curseBtns = UnityEngine.Object.FindObjectsOfType<BattleCursePopupButtonObject>();
        if (curseBtns != null)
        {
            foreach (var cb in curseBtns)
            {
                if (cb != null && cb.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(cb.transform))
                    return true;
            }
        }

        return false;
    }

    private static bool HasOpenNonOptionBattlePopup()
    {
        return IsVisibleMono<BattleCardListPopup>() ||
               IsVisibleMono<BattleEquipmentPopup>() ||
               IsVisibleMono<UIBarCharacterInfoUIController>() ||
               IsVisibleMono<InsideAreaRewardPopupController>() ||
               IsVisibleMono<UIBarMapController>() ||
               IsVisibleMono<EventHintManager>() ||
               IsVisibleMono<CloseAnimationPopup>() ||
               IsVisibleMono<PopupObject>();
    }

    private static bool HasAnyPopupExceptCardList()
    {
        return IsVisibleMono<OptionPopup>() ||
               IsVisibleMono<BattleEquipmentPopup>() ||
               IsVisibleMono<UIBarCharacterInfoUIController>() ||
               IsVisibleMono<InsideAreaRewardPopupController>() ||
               IsVisibleMono<UIBarMapController>() ||
               IsVisibleMono<EventHintManager>() ||
               IsVisibleMono<CloseAnimationPopup>() ||
               IsVisibleMono<PopupObject>();
    }

    private static bool HasAnyBattlePopupOpen()
    {
        return IsVisibleMono<BattleCardListPopup>() || HasAnyPopupExceptCardList();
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

    public bool CollectBattleControls(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var bm = BattleManager.Instance;
        if (bm == null || !bm.gameObject.activeInHierarchy)
        {
            _pendingTargetCard = null;
            _pendingTargetSkill = null;
            return false;
        }

        // 1. Target Selection Sub-Mode (exclusive keyboard replacement for card/skill drag)
        if (IsSelectingTarget)
        {
            if (TryCollectTargetSelectionEntries(bm, candidates))
                return true;
        }

        int overlayStart = candidates.Count;

        // 2. Battle Dialogue overlay
        var dm = bm.battleDialogueManager;
        if (dm != null && dm.dialoguePanel != null && FocusNavigator.IsStrictlyVisible(dm.dialoguePanel.transform))
        {
            var sBtn = dm.screenButton;
            if (sBtn != null && sBtn.gameObject.activeInHierarchy && sBtn.IsInteractable())
            {
                coveredGoIds.Add(sBtn.gameObject.GetInstanceID());
                string line = RichTextCleaner.Clean(dm.dialogueText?.text);
                string label = string.IsNullOrWhiteSpace(line)
                    ? GameLocale.Msg("battle_dialogue_next")
                    : GameLocale.FmtMsg("battle_dialogue_line_fmt", new { line });
                candidates.Add(FocusNavigator.BuildEntry(
                    sBtn.gameObject,
                    sBtn,
                    FocusKind.BattleDialogue,
                    true,
                    label,
                    customActivator: e =>
                    {
                        try { dm.ShowNextDialogue(); }
                        catch { sBtn.onClick?.Invoke(); }
                        return null;
                    }));
            }
        }

        // 3. Battle Victory / Lose End Screen
        var anim = bm.battleStartEndAnimator;
        if (anim != null && anim.moveSceneButton != null &&
            anim.moveSceneButton.gameObject.activeInHierarchy &&
            FocusNavigator.IsStrictlyVisible(anim.moveSceneButton.transform) &&
            anim.moveSceneButton.IsInteractable())
        {
            coveredGoIds.Add(anim.moveSceneButton.gameObject.GetInstanceID());
            bool win = anim.battleVictory != null && anim.battleVictory.activeInHierarchy;
            string resultTitle = win
                ? GameLocale.Term(c => c.BattleVictoryString, "battle_victory")
                : GameLocale.Term(c => c.BattleLoseString, "battle_lose");
            string btnText = RichTextCleaner.Clean(anim.moveSceneButton.GetComponentInChildren<TMP_Text>()?.text);
            string label = string.IsNullOrWhiteSpace(btnText)
                ? GameLocale.Msg(win ? "battle_victory_continue" : "battle_end_continue")
                : $"{resultTitle}，{btnText}";
            candidates.Add(FocusNavigator.BuildEntry(
                anim.moveSceneButton.gameObject,
                anim.moveSceneButton,
                FocusKind.BattleVictoryContinue,
                true,
                label));
        }

        // 4. Battle Curse selection options
        var curseBtns = UnityEngine.Object.FindObjectsOfType<BattleCursePopupButtonObject>();
        if (curseBtns != null)
        {
            foreach (var cb in curseBtns)
            {
                if (cb == null) continue;
                var btn = cb.button ?? cb.GetComponentInChildren<Button>(true);
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());
                if (!cb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(cb.transform))
                    continue;
                if (btn == null || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                    continue;

                string cType = GameLocale.EnumLabel("curse_type", cb.curseType.ToString());
                string cName = RichTextCleaner.Clean(cb.nameText?.text);
                string cDesc = RichTextCleaner.Clean(cb.descText?.text);
                string label = string.Join("，", new[] { cType, cName, cDesc }.Where(s => !string.IsNullOrWhiteSpace(s)));
                candidates.Add(FocusNavigator.BuildEntry(
                    btn.gameObject,
                    btn,
                    FocusKind.BattleCurseOption,
                    true,
                    string.IsNullOrWhiteSpace(label) ? cType : label));
            }
        }

        bool hasOverlay = candidates.Count > overlayStart;

        // 5. Inspectable Battle Equipment popup slots & Card list popup cards
        CollectBattlePopupInspectables(candidates, coveredGoIds);

        // 6. Combat turn controls (only during Player turn while not finished & not animating enemy actions)
        if (bm.IsBattleEnd || bm.CurrentTurn != ENUM_BATTLE_PHASE_TARGET.PLAYER)
            return false;
        if (bm.battleEnemyManager != null && bm.battleEnemyManager.isEnemyPlaying)
            return false;

        int preBaseControls = candidates.Count;
        CollectHandCards(bm, candidates, coveredGoIds);
        CollectTurnEndButton(bm, candidates, coveredGoIds);
        bool skipExtraDetails = _handOnlyBattleView && !hasOverlay && candidates.Count > preBaseControls;

        CollectActiveSkill(bm, candidates, coveredGoIds, markCoveredOnly: skipExtraDetails);
        CollectLivingEnemies(bm, candidates, coveredGoIds, markCoveredOnly: skipExtraDetails);
        CollectActiveBattleCurses(bm, candidates, coveredGoIds, markCoveredOnly: skipExtraDetails);
        CollectBattleEquipmentButtons(bm, candidates, coveredGoIds, markCoveredOnly: skipExtraDetails);
        return false;
    }

    private bool TryCollectTargetSelectionEntries(BattleManager bm, List<FocusEntry> candidates)
    {
        if (bm.IsBattleEnd || bm.CurrentTurn != ENUM_BATTLE_PHASE_TARGET.PLAYER)
        {
            _pendingTargetCard = null;
            _pendingTargetSkill = null;
            return false;
        }

        var enemies = bm.battleEnemyManager?.BattleEnemyObjectList;
        if (enemies == null)
        {
            _pendingTargetCard = null;
            _pendingTargetSkill = null;
            return false;
        }

        string actionName = _pendingTargetCard != null
            ? RichTextCleaner.StripAllTags(_pendingTargetCard.thisCard?.Name)
            : RichTextCleaner.StripAllTags(bm.battlePlayerObject?.battlePlayerStatus?.PlayerSkill?.Name);

        var enemyNameMap = BuildEnemyDisplayNameMap(bm);
        for (int i = 0; i < enemies.Count; i++)
        {
            var enemy = enemies[i];
            if (!IsEnemyTargetable(enemy, _pendingTargetCard))
                continue;

            int slot = i + 1;
            string eDesc = DescribeEnemy(bm, enemy, slot, enemyNameMap);
            candidates.Add(FocusNavigator.BuildEntry(
                enemy.gameObject,
                null,
                FocusKind.BattleTargetEnemy,
                true,
                GameLocale.FmtMsg("battle_target_fmt", new { enemy = eDesc }),
                customActivator: e =>
                {
                    if (_pendingTargetCard != null)
                    {
                        var card = _pendingTargetCard;
                        _pendingTargetCard = null;
                        string cName = RichTextCleaner.StripAllTags(card.thisCard?.Name);
                        string targetName = GetEnemyDisplayName(bm, enemy, slot, enemyNameMap);
                        try
                        {
                            card.UseCard(enemy);
                            return GameLocale.FmtMsg("battle_card_used_on_fmt", new { enemy = targetName, card = cName });
                        }
                        catch (Exception ex)
                        {
                            _host.LogWarning($"UseCard failed: {ex.Message}");
                            return GameLocale.FmtMsg("battle_card_fail_fmt", new { card = cName });
                        }
                    }

                    if (_pendingTargetSkill != null)
                    {
                        var sk = _pendingTargetSkill;
                        _pendingTargetSkill = null;
                        string targetName = GetEnemyDisplayName(bm, enemy, slot, enemyNameMap);
                        return ExecuteBattleSkill(bm, sk, enemy, targetName);
                    }

                    return null;
                },
                modalBoostOverride: 0));
        }

        if (candidates.Count == 0)
        {
            CancelTargetSelection(GameLocale.Msg("battle_no_valid_target"));
            return false;
        }

        // Also provide an explicit accessible cancel option at the end of target list.
        var hostGo = bm.gameObject;
        candidates.Add(FocusNavigator.BuildEntry(
            hostGo,
            null,
            FocusKind.BattleTargetEnemy,
            true,
            GameLocale.FmtMsg("battle_cancel_action_fmt", new { action = actionName }),
            customActivator: _ =>
            {
                _pendingTargetCard = null;
                _pendingTargetSkill = null;
                return GameLocale.Msg("battle_cancel_hand");
            },
            modalBoostOverride: 0));

        return true;
    }

    private static bool TryGetLiveCardCost(BattleCardInputSystem ci, Card card, out int liveCost)
    {
        liveCost = card.cost;
        try
        {
            var ui = ci.GetComponent<CardObjectUI>() ?? ci.GetComponentInChildren<CardObjectUI>(true);
            if (ui != null && ui.cardCost != null && !string.IsNullOrWhiteSpace(ui.cardCost.text))
            {
                string raw = RichTextCleaner.Clean(ui.cardCost.text);
                if (int.TryParse(raw, out int parsed) && parsed >= 0)
                {
                    liveCost = parsed;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool ComputeHandCardUsable(
        BattleCardInputSystem ci,
        Card card,
        BattleCardManager cardMgr,
        BattlePlayerStatus? ps,
        out bool apEnough)
    {
        int effectiveCost = TryGetLiveCardCost(ci, card, out int liveCost) ? liveCost : card.cost;
        apEnough = ps == null || ps.IsApEnough(effectiveCost);
        bool scriptUsable;
        try { scriptUsable = ci.IsUsableCard(); }
        catch { scriptUsable = false; }
        return scriptUsable && ci.isUsable && cardMgr.IsHandUsable && apEnough;
    }

    private static List<BattleCardInputSystem> EnumerateActiveHandCards(BattleCardManager cardMgr, HashSet<int>? coveredGoIds = null)
    {
        var result = new List<BattleCardInputSystem>();
        var seenIds = new HashSet<int>();

        var allHand = cardMgr.AllHand;
        if (allHand != null)
        {
            for (int i = 0; i < allHand.Count; i++)
            {
                var go = allHand[i];
                if (go == null) continue;
                int id = go.GetInstanceID();
                coveredGoIds?.Add(id);
                if (!seenIds.Add(id)) continue;

                var ci = go.GetComponent<BattleCardInputSystem>();
                if (ci == null || ci.thisCard == null) continue;
                if (!go.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(go.transform)) continue;
                result.Add(ci);
            }
        }

        // Cover any BattleCardInputSystem scene instances so StandardSelectables never picks up hand children,
        // and fall back when AllHand itself is unavailable.
        var sceneCards = UnityEngine.Object.FindObjectsOfType<BattleCardInputSystem>();
        if (sceneCards != null)
        {
            bool useFallback = allHand == null;
            foreach (var ci in sceneCards)
            {
                if (ci == null) continue;
                int id = ci.gameObject.GetInstanceID();
                coveredGoIds?.Add(id);
                if (!useFallback || !seenIds.Add(id) || ci.thisCard == null) continue;
                if (!ci.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(ci.transform)) continue;
                result.Add(ci);
            }
        }

        return result;
    }

    private void CollectHandCards(BattleManager bm, List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var cardMgr = bm.battleCardManager;
        if (cardMgr == null || !cardMgr.IsHandEnabled)
            return;

        var ps = bm.battlePlayerObject?.battlePlayerStatus;
        var visibleCards = new List<(BattleCardInputSystem Ci, Card Card, bool Usable, bool ApEnough)>();
        foreach (var ci in EnumerateActiveHandCards(cardMgr, coveredGoIds))
        {
            Card? card = ci.thisCard;
            if (card == null) continue;

            bool usable = ComputeHandCardUsable(ci, card, cardMgr, ps, out bool apEnough);
            visibleCards.Add((ci, card, usable, apEnough));
        }

        visibleCards.Sort((a, b) => a.Ci.transform.position.x.CompareTo(b.Ci.transform.position.x));
        for (int idx = 0; idx < visibleCards.Count; idx++)
        {
            var (ci, card, usable, apEnough) = visibleCards[idx];
            string cardDesc = DescribeBattleCard(ci, card);
            string label;
            string? disabledReason;
            if (usable)
            {
                label = cardDesc;
                disabledReason = null;
            }
            else if (!apEnough)
            {
                label = GameLocale.FmtNav("suffix_ap", new { label = cardDesc, tag = GameLocale.Nav("disabled_ap") });
                disabledReason = GameLocale.Nav("disabled_ap_reason");
            }
            else
            {
                label = GameLocale.FmtNav("suffix_ap", new { label = cardDesc, tag = GameLocale.Nav("disabled_unusable") });
                disabledReason = GameLocale.Nav("disabled_card_unusable_reason");
            }

            candidates.Add(FocusNavigator.BuildEntry(
                ci.gameObject,
                null,
                FocusKind.BattleCard,
                usable,
                label,
                disabledReason: disabledReason,
                customActivator: _ =>
                {
                    if (RequiresTarget(ci, card))
                    {
                        _pendingTargetSkill = null;
                        _pendingTargetCard = ci;
                        _navigator.ScheduleRescan(40, FocusKind.BattleTargetEnemy);
                        return GameLocale.FmtMsg("battle_select_card_target_fmt", new { card = RichTextCleaner.StripAllTags(card.Name) });
                    }

                    string cName = RichTextCleaner.StripAllTags(card.Name);
                    try
                    {
                        ci.UseCard(null);
                        return GameLocale.FmtMsg("battle_play_card_fmt", new { card = cName });
                    }
                    catch (Exception ex)
                    {
                        _host.LogWarning($"UseCard(null) failed: {ex.Message}");
                        return GameLocale.FmtMsg("battle_play_card_fail_fmt", new { card = cName });
                    }
                },
                sortGroup: 1,
                sortOrder: idx,
                modalBoostOverride: 0));
        }
    }

    private void CollectActiveSkill(BattleManager bm, List<FocusEntry> candidates, HashSet<int> coveredGoIds, bool markCoveredOnly = false)
    {
        var si = bm.battleSkill ?? UnityEngine.Object.FindObjectOfType<BattleSkillInputSystem>();
        var ps = bm.battlePlayerObject?.battlePlayerStatus;
        if (si == null) return;

        coveredGoIds.Add(si.gameObject.GetInstanceID());
        var childSelectables = si.GetComponentsInChildren<Selectable>(true);
        if (childSelectables != null)
        {
            foreach (var cs in childSelectables)
            {
                if (cs != null)
                    coveredGoIds.Add(cs.gameObject.GetInstanceID());
            }
        }

        if (markCoveredOnly)
            return;

        if (!IsValidActiveSkill(ps?.PlayerSkill)) return;
        if (!si.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(si.transform))
            return;

        Skill skill = ps!.PlayerSkill!;
        string name = RichTextCleaner.StripAllTags(skill.Name);
        string desc = FocusNavigator.FormatSkillDescription(skill);
        bool requiresTarget = SkillRequiresTarget(si, skill);
        string targetHint = GameLocale.Msg(requiresTarget ? "battle_skill_need_target" : "battle_skill_none_target");
        bool scriptUsable = si.skillScript == null || si.skillScript.IsUsable;
        bool ready = si.isClickable && si.isSkillReady && ps.SkillCoolDown <= 0 && scriptUsable;

        if (!ready)
        {
            string statusText;
            string reasonText;
            if (ps.SkillCoolDown > 0)
            {
                statusText = GameLocale.FmtMsg("battle_skill_cd_fmt", new { cd = ps.SkillCoolDown });
                reasonText = GameLocale.FmtMsg("battle_skill_disabled_cd_fmt", new { name, cd = ps.SkillCoolDown });
            }
            else
            {
                statusText = GameLocale.Msg("battle_skill_unready_short");
                reasonText = GameLocale.FmtMsg("battle_skill_disabled_unready_fmt", new { name });
            }

            string notReadyLabel = GameLocale.FmtMsg("battle_skill_not_ready_fmt", new { name, state = statusText, hint = targetHint, desc });
            candidates.Add(FocusNavigator.BuildEntry(
                si.gameObject,
                null,
                FocusKind.BattleSkill,
                false,
                notReadyLabel,
                disabledReason: reasonText,
                sortGroup: 2,
                sortOrder: 0,
                modalBoostOverride: 0));
            return;
        }

        string label = GameLocale.FmtMsg("battle_skill_ready_fmt", new { name, hint = targetHint, desc });
        candidates.Add(FocusNavigator.BuildEntry(
            si.gameObject,
            null,
            FocusKind.BattleSkill,
            true,
            label,
            customActivator: _ =>
            {
                if (SkillRequiresTarget(si, skill))
                {
                    _pendingTargetCard = null;
                    _pendingTargetSkill = si;
                    _navigator.ScheduleRescan(40, FocusKind.BattleTargetEnemy);
                    return GameLocale.FmtMsg("battle_select_skill_target_fmt", new { name });
                }
                return ExecuteBattleSkill(bm, si, null, null);
            },
            sortGroup: 2,
            sortOrder: 0,
            modalBoostOverride: 0));
    }

    private void CollectLivingEnemies(BattleManager bm, List<FocusEntry> candidates, HashSet<int> coveredGoIds, bool markCoveredOnly = false)
    {
        var enemies = bm.battleEnemyManager?.BattleEnemyObjectList;
        if (enemies == null) return;

        Dictionary<int, string>? enemyNameMap = markCoveredOnly ? null : BuildEnemyDisplayNameMap(bm);
        for (int i = 0; i < enemies.Count; i++)
        {
            var enemy = enemies[i];
            if (enemy == null) continue;
            coveredGoIds.Add(enemy.gameObject.GetInstanceID());
            if (enemy.enemyStatusUI?.nextActionButton?.button != null)
                coveredGoIds.Add(enemy.enemyStatusUI.nextActionButton.button.gameObject.GetInstanceID());

            if (markCoveredOnly) continue;
            if (!enemy.gameObject.activeInHierarchy || enemy.enemyStatus == null || enemy.enemyStatus.CurrentHp <= 0)
                continue;

            string eDesc = DescribeEnemy(bm, enemy, i + 1, enemyNameMap);
            int idxCopy = i + 1;
            candidates.Add(FocusNavigator.BuildEntry(
                enemy.gameObject,
                null,
                FocusKind.BattleEnemy,
                true,
                GameLocale.FmtMsg("enemy_prefix_fmt", new { detail = eDesc }),
                customActivator: _ => DescribeEnemyDetailed(bm, enemy, idxCopy),
                sortGroup: 3,
                sortOrder: i,
                modalBoostOverride: 0));
        }
    }

    private static void CollectBattleEquipmentButtons(BattleManager bm, List<FocusEntry> candidates, HashSet<int> coveredGoIds, bool markCoveredOnly = false)
    {
        var arr = UnityEngine.Object.FindObjectsOfType<BattleEquipmentButton>();
        if (arr == null || arr.Length == 0) return;

        if (markCoveredOnly)
        {
            foreach (var eb in arr)
            {
                if (eb == null) continue;
                coveredGoIds.Add(eb.gameObject.GetInstanceID());
                var btn = eb.equipmentButton ?? eb.GetComponentInChildren<Button>(true);
                if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());
            }
            return;
        }

        var eqDict = bm.battlePlayerObject?.battlePlayerStatus?.PlayerEquipments;
        if (eqDict == null)
        {
            try { eqDict = FocusNavigator.GetCachedPlayerInfo()?.equipmentStatusDict; } catch { }
        }

        foreach (var eb in arr)
        {
            if (eb == null) continue;
            coveredGoIds.Add(eb.gameObject.GetInstanceID());
            var btn = eb.equipmentButton ?? eb.GetComponentInChildren<Button>(true);
            if (btn != null) coveredGoIds.Add(btn.gameObject.GetInstanceID());

            if (!eb.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(eb.transform))
                continue;
            if (btn == null || !btn.gameObject.activeInHierarchy || !btn.IsInteractable())
                continue;

            string partName = GameLocale.EquipmentPartName(eb.part);
            Equipment? eq = null;
            try
            {
                if (eqDict != null && eqDict.ContainsKey(eb.part))
                    eq = eqDict[eb.part];
            }
            catch { }

            string label;
            if (eq != null && !string.IsNullOrWhiteSpace(eq.Name))
            {
                string detail = FocusNavigator.FormatEquipmentSlotDetail(eq);
                label = GameLocale.FmtMsg("battle_equip_slot_fmt", new { part = partName, detail });
            }
            else
            {
                label = GameLocale.FmtMsg("battle_equip_empty_fmt", new { part = partName });
            }

            candidates.Add(FocusNavigator.BuildEntry(
                btn.gameObject,
                btn,
                FocusKind.Selectable,
                true,
                label,
                sortGroup: 4,
                sortOrder: 100 + (int)eb.part,
                modalBoostOverride: 0));
        }
    }

    private static void CollectTurnEndButton(BattleManager bm, List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        string fallbackTurnEnd = GameLocale.Term(c => c.TurnEndString, "battle_turn_end");
        var teb = UnityEngine.Object.FindObjectOfType<TurnEndButton>();
        if (teb != null)
        {
            coveredGoIds.Add(teb.gameObject.GetInstanceID());
            if (teb.turnEndButton != null)
                coveredGoIds.Add(teb.turnEndButton.gameObject.GetInstanceID());

            if (teb.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(teb.transform))
            {
                var btn = teb.turnEndButton ?? bm.turnEndButton;
                if (btn != null && btn.gameObject.activeInHierarchy && btn.IsInteractable())
                {
                    string txt = RichTextCleaner.Clean(teb.turnEndButtonText?.text);
                    string label = string.IsNullOrWhiteSpace(txt) ? fallbackTurnEnd : txt;
                    candidates.Add(FocusNavigator.BuildEntry(
                        btn.gameObject,
                        btn,
                        FocusKind.BattleTurnEnd,
                        true,
                        label,
                        customActivator: _ =>
                        {
                            btn.onClick?.Invoke();
                            return GameLocale.Msg("battle_turn_end_requested");
                        },
                        sortGroup: 5,
                        sortOrder: 0,
                        modalBoostOverride: 0));
                }
            }
            return;
        }

        if (bm.turnEndButton != null && bm.turnEndButton.gameObject.activeInHierarchy &&
            FocusNavigator.IsStrictlyVisible(bm.turnEndButton.transform) && bm.turnEndButton.IsInteractable())
        {
            coveredGoIds.Add(bm.turnEndButton.gameObject.GetInstanceID());
            candidates.Add(FocusNavigator.BuildEntry(
                bm.turnEndButton.gameObject,
                bm.turnEndButton,
                FocusKind.BattleTurnEnd,
                true,
                fallbackTurnEnd,
                sortGroup: 5,
                sortOrder: 0,
                modalBoostOverride: 0));
        }
    }

    private static int CountPopupCardObjects(BattleCardListPopup listPop) =>
        CollectPopupCardObjects(listPop).Count;

    private static List<CardObjectUI> CollectPopupCardObjects(BattleCardListPopup listPop)
    {
        var result = new List<CardObjectUI>();
        var seenIds = new HashSet<int>();

        void ScanRoot(Transform? root)
        {
            if (root == null) return;
            var cardUis = root.GetComponentsInChildren<CardObjectUI>(false);
            if (cardUis == null) return;
            foreach (var cui in cardUis)
            {
                if (cui == null || !cui.gameObject.activeInHierarchy || cui.cardData == null)
                    continue;
                if (cui.GetComponentInParent<CardListPopupCardInfoController>() != null)
                    continue;
                if (seenIds.Add(cui.gameObject.GetInstanceID()))
                    result.Add(cui);
            }
        }

        ScanRoot(listPop.transform);
        if (listPop.cardArrangeArea != null && !listPop.cardArrangeArea.IsChildOf(listPop.transform))
            ScanRoot(listPop.cardArrangeArea);

        return result;
    }

    private static void CollectBattlePopupInspectables(List<FocusEntry> candidates, HashSet<int> coveredGoIds)
    {
        var eqPop = UnityEngine.Object.FindObjectOfType<BattleEquipmentPopup>();
        if (eqPop != null && eqPop.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(eqPop.transform) && eqPop.slots != null)
        {
            foreach (var slot in eqPop.slots)
            {
                if (slot == null || !slot.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(slot.transform))
                    continue;
                string eqName = RichTextCleaner.Clean(slot.equipmentNameText?.text);
                if (string.IsNullOrWhiteSpace(eqName)) continue;
                string part = RichTextCleaner.Clean(slot.equipmentPartText?.text);
                string desc = RichTextCleaner.Clean(slot.equipmentDescribeText?.text);
                string label = string.Join("，", new[] { part, eqName, desc }.Where(s => !string.IsNullOrWhiteSpace(s)));
                coveredGoIds.Add(slot.gameObject.GetInstanceID());
                candidates.Add(FocusNavigator.BuildEntry(
                    slot.gameObject,
                    null,
                    FocusKind.InfoCard,
                    true,
                    GameLocale.FmtMsg("battle_equipped_fmt", new { label }),
                    customActivator: e => e.Label,
                    modalBoostOverride: 3));
            }
        }

        var listPop = UnityEngine.Object.FindObjectOfType<BattleCardListPopup>();
        if (listPop != null && listPop.gameObject.activeInHierarchy && FocusNavigator.IsStrictlyVisible(listPop.transform))
        {
            foreach (var cui in CollectPopupCardObjects(listPop))
            {
                coveredGoIds.Add(cui.gameObject.GetInstanceID());
                string desc = FocusNavigator.DescribeCardData(cui.cardData);
                candidates.Add(FocusNavigator.BuildEntry(
                    cui.gameObject,
                    null,
                    FocusKind.InfoCard,
                    true,
                    desc,
                    customActivator: e => e.Label,
                    modalBoostOverride: 3));
            }
        }

        var buffRows = UnityEngine.Object.FindObjectsOfType<BattleBuffPopupRow>();
        if (buffRows != null)
        {
            foreach (var row in buffRows)
            {
                if (row == null) continue;
                AppendBattleDetailRow(candidates, coveredGoIds, row.gameObject, row.buffName?.text, row.buffDescribe?.text);
            }
        }

        var descPopups = UnityEngine.Object.FindObjectsOfType<BattleDescriptionPopup>();
        if (descPopups != null)
        {
            foreach (var dp in descPopups)
            {
                if (dp == null || !dp.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(dp.transform))
                    continue;
                if (dp.canvas != null && !dp.canvas.enabled)
                    continue;
                if (dp.rightPanel != null && !dp.rightPanel.activeInHierarchy)
                    continue;

                if (dp.buffRows != null)
                {
                    for (int i = 0; i < dp.buffRows.Count; i++)
                    {
                        var br = dp.buffRows[i];
                        if (br != null)
                            AppendBattleDetailRow(candidates, coveredGoIds, br.gameObject, br.titleText?.text, br.descriptionText?.text);
                    }
                }

                if (dp.equipmentRows != null)
                {
                    for (int i = 0; i < dp.equipmentRows.Count; i++)
                    {
                        var er = dp.equipmentRows[i];
                        if (er != null)
                            AppendBattleDetailRow(candidates, coveredGoIds, er.gameObject, er.titleText?.text, er.descriptionText?.text);
                    }
                }
            }
        }
    }

    private static void AppendBattleDetailRow(
        List<FocusEntry> candidates,
        HashSet<int> coveredGoIds,
        GameObject rowGo,
        string? rawTitle,
        string? rawDesc)
    {
        if (rowGo == null || !rowGo.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(rowGo.transform))
            return;
        if (coveredGoIds.Contains(rowGo.GetInstanceID()))
            return;

        string bName = RichTextCleaner.Clean(rawTitle);
        string bDesc = RichTextCleaner.Clean(rawDesc);
        if (string.IsNullOrWhiteSpace(bName) && string.IsNullOrWhiteSpace(bDesc))
            return;

        coveredGoIds.Add(rowGo.GetInstanceID());
        candidates.Add(FocusNavigator.BuildEntry(
            rowGo,
            null,
            FocusKind.InfoCard,
            true,
            GameLocale.FmtMsg("battle_buff_row_fmt", new { name = bName, desc = bDesc }),
            customActivator: e => e.Label,
            modalBoostOverride: 0,
            sortGroup: 5));
    }

    private static void CollectActiveBattleCurses(BattleManager bm, List<FocusEntry> candidates, HashSet<int> coveredGoIds, bool markCoveredOnly = false)
    {
        var icons = bm.curseManager?.curseBuffIconList;
        if (icons == null) return;

        int curseIdx = 0;
        foreach (var icon in icons)
        {
            if (icon == null) continue;
            coveredGoIds.Add(icon.gameObject.GetInstanceID());
            if (markCoveredOnly) continue;
            if (!icon.gameObject.activeInHierarchy || !FocusNavigator.IsStrictlyVisible(icon.transform) || icon.thisBuff == null)
                continue;
            string cName = RichTextCleaner.StripAllTags(icon.thisBuff.Name);
            string cDesc = FocusNavigator.ParsePlainDescriptionText(icon.thisBuff.Description);
            if (string.IsNullOrWhiteSpace(cName)) continue;
            candidates.Add(FocusNavigator.BuildEntry(
                icon.gameObject,
                null,
                FocusKind.InfoCard,
                true,
                GameLocale.FmtMsg("battle_curse_active_fmt", new { name = cName, desc = cDesc }),
                customActivator: e => e.Label,
                modalBoostOverride: 0,
                sortGroup: 4,
                sortOrder: curseIdx++));
        }
    }

    public string BuildBattlePlayerSummary()
    {
        var bm = BattleManager.Instance;
        if (bm == null) return string.Empty;

        try
        {
            var sb = new StringBuilder();
            var ps = bm.battlePlayerObject?.battlePlayerStatus;
            string hpLabel = GameLocale.CleanStatLabel(c => c.HpString, "hp_label");
            string apLabel = GameLocale.CleanStatLabel(c => c.ApString, "ap_label");
            if (ps != null)
            {
                sb.Append(GameLocale.FmtMsg("battle_player_summary_fmt", new
                {
                    hpLabel,
                    hp = ps.CurrentHp,
                    maxHp = ps.MaxHp,
                    shield = ps.CurrentShield,
                    apLabel,
                    ap = ps.CurrentAp,
                    maxAp = ps.MaxAp
                }));
                if (IsValidActiveSkill(ps.PlayerSkill))
                {
                    string cd = ps.SkillCoolDown > 0
                        ? GameLocale.FmtMsg("battle_skill_cd_fmt", new { cd = ps.SkillCoolDown })
                        : GameLocale.Msg("battle_skill_ready_short");
                    sb.Append(GameLocale.FmtMsg("battle_skill_status_fmt", new
                    {
                        skillLabel = GameLocale.CleanStatLabel(c => c.SkillString, "skill_label"),
                        name = RichTextCleaner.StripAllTags(ps.PlayerSkill!.Name),
                        state = cd
                    }));
                }
                string buffs = DescribeBuffCounter(ps.BuffCounter);
                if (!string.IsNullOrWhiteSpace(buffs))
                    sb.Append(GameLocale.FmtMsg("battle_self_buffs_fmt", new { buffs }));
            }

            if (bm.battleCardManager != null)
            {
                int hand = bm.battleCardManager.Hand != null ? bm.battleCardManager.Hand.Count : 0;
                int deck = bm.battleCardManager.Deck != null ? bm.battleCardManager.Deck.Count : 0;
                int grav = bm.battleCardManager.Graveyard != null ? bm.battleCardManager.Graveyard.Count : 0;
                sb.Append(GameLocale.FmtMsg("battle_piles_fmt", new
                {
                    hand,
                    deckLabel = GameLocale.CleanStatLabel(c => c.DeckString, "deck_label"),
                    deck,
                    gravLabel = GameLocale.CleanStatLabel(c => c.GraveyardString, "graveyard_label"),
                    grav
                }));
            }

            return sb.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    public string BuildEnemiesOverview()
    {
        var bm = BattleManager.Instance;
        if (bm == null) return GameLocale.Msg("battle_not_in_battle");
        string text = BuildEnemiesSummaryInternal(bm);
        return string.IsNullOrWhiteSpace(text) ? GameLocale.Msg("battle_no_enemies") : text;
    }

    public string BuildBattleVitalsMetric()
    {
        var bm = BattleManager.Instance;
        if (bm == null || bm.battlePlayerObject?.battlePlayerStatus == null)
            return string.Empty;

        try
        {
            var ps = bm.battlePlayerObject.battlePlayerStatus;
            int turn = bm.battleArchive != null ? Math.Max(1, bm.battleArchive.TurnCount) : 1;
            string phase = bm.CurrentTurn == ENUM_BATTLE_PHASE_TARGET.PLAYER
                ? GameLocale.Msg("battle_player_turn")
                : GameLocale.Msg("battle_enemy_turn");
            string extraDraw = ps.ExtraDraw != 0
                ? $"，{GameLocale.Msg("stat_extra_draw")} {ps.ExtraDraw}"
                : string.Empty;

            return GameLocale.FmtMsg("metric_vitals_battle_fmt", new
            {
                turn,
                phase,
                hpLabel = GameLocale.CleanStatLabel(c => c.HpString, "hp_label"),
                hp = ps.CurrentHp,
                maxHp = ps.MaxHp,
                shield = ps.CurrentShield,
                apLabel = GameLocale.CleanStatLabel(c => c.ApString, "ap_label"),
                ap = ps.CurrentAp,
                maxAp = ps.MaxAp,
                extraDraw
            });
        }
        catch
        {
            return BuildBattlePlayerSummary();
        }
    }

    public string BuildBattleBuffsAndCursesMetric()
    {
        var bm = BattleManager.Instance;
        if (bm == null) return GameLocale.Msg("metric_buffs_curses_none");

        try
        {
            var parts = new List<string>();
            var ps = bm.battlePlayerObject?.battlePlayerStatus;
            string buffs = DescribeBuffCounter(ps?.BuffCounter, includeDescription: true);
            if (!string.IsNullOrWhiteSpace(buffs))
                parts.Add(GameLocale.FmtMsg("metric_self_buffs_part_fmt", new { buffs }));

            var curseParts = new List<string>();
            var icons = bm.curseManager?.curseBuffIconList;
            if (icons != null)
            {
                foreach (var icon in icons)
                {
                    if (icon == null || !icon.gameObject.activeInHierarchy || icon.thisBuff == null) continue;
                    string cName = RichTextCleaner.StripAllTags(icon.thisBuff.Name);
                    string cDesc = FocusNavigator.ParsePlainDescriptionText(icon.thisBuff.Description);
                    if (!string.IsNullOrWhiteSpace(cName))
                        curseParts.Add(string.IsNullOrWhiteSpace(cDesc) ? cName : $"{cName}({cDesc})");
                }
            }
            if (curseParts.Count > 0)
            {
                parts.Add(GameLocale.FmtMsg("metric_curses_part_fmt", new
                {
                    count = curseParts.Count,
                    curses = string.Join("、", curseParts)
                }));
            }

            return parts.Count > 0 ? string.Join("；", parts) : GameLocale.Msg("metric_buffs_curses_none");
        }
        catch
        {
            return GameLocale.Msg("metric_buffs_curses_none");
        }
    }

    public string BuildBattlePilesMetric()
    {
        var bm = BattleManager.Instance;
        if (bm == null || bm.battleCardManager == null)
            return string.Empty;

        try
        {
            var cm = bm.battleCardManager;
            var ar = bm.battleArchive;
            int handCount = cm.Hand != null ? cm.Hand.Count : 0;
            int maxHand = BattleCardManager.maxHandCardCount > 0 ? BattleCardManager.maxHandCardCount : 10;
            int deckCount = cm.deck != null ? cm.deck.Count : 0;
            int gravCount = cm.graveyard != null ? cm.graveyard.Count : 0;
            int usedThisTurn = ar != null ? ar.NumberOfUsedCardsThisTurn : 0;
            int drawnThisTurn = ar != null ? ar.NumberOfDrawnCardsThisTurn : 0;
            int hpDamaged = ar != null ? ar.HP_DAMAGED : 0;

            var handNames = new List<string>();
            if (cm.Hand != null)
            {
                for (int i = 0; i < cm.Hand.Count; i++)
                {
                    var go = cm.Hand[i];
                    if (go == null || !go.activeInHierarchy) continue;
                    var ci = go.GetComponent<BattleCardInputSystem>();
                    if (ci?.thisCard == null) continue;
                    string cName = RichTextCleaner.StripAllTags(ci.thisCard.Name);
                    var ui = go.GetComponent<CardObjectUI>() ?? go.GetComponentInChildren<CardObjectUI>(true);
                    string costStr = ui != null && ui.cardCost != null && !string.IsNullOrWhiteSpace(ui.cardCost.text)
                        ? RichTextCleaner.Clean(ui.cardCost.text)
                        : ci.thisCard.cost.ToString();
                    handNames.Add($"{cName}({GameLocale.Msg("card_cost_label")}{costStr})");
                }
            }

            string deckSummary = SummarizeCardListCounts(cm.deck);
            string gravSummary = SummarizeCardListCounts(cm.graveyard);
            string deckLabel = GameLocale.CleanStatLabel(c => c.DeckString, "deck_label");
            string gravLabel = GameLocale.CleanStatLabel(c => c.GraveyardString, "graveyard_label");

            string handDetail = handNames.Count > 0
                ? GameLocale.FmtMsg("metric_piles_hand_detail_fmt", new { cards = string.Join("、", handNames) })
                : string.Empty;
            string deckDetail = !string.IsNullOrWhiteSpace(deckSummary)
                ? GameLocale.FmtMsg("metric_piles_deck_detail_fmt", new { deckLabel, cards = deckSummary })
                : string.Empty;
            string gravDetail = !string.IsNullOrWhiteSpace(gravSummary)
                ? GameLocale.FmtMsg("metric_piles_grav_detail_fmt", new { gravLabel, cards = gravSummary })
                : string.Empty;

            return GameLocale.FmtMsg("metric_piles_battle_fmt", new
            {
                hand = handCount,
                maxHand,
                deckLabel,
                deck = deckCount,
                gravLabel,
                grav = gravCount,
                used = usedThisTurn,
                drawn = drawnThisTurn,
                damaged = hpDamaged,
                handDetail,
                deckDetail,
                gravDetail
            });
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string SummarizeCardListCounts(Il2CppSystem.Collections.Generic.List<Card>? list)
    {
        if (list == null || list.Count == 0) return string.Empty;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            if (c == null) continue;
            string name = RichTextCleaner.StripAllTags(c.Name);
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!counts.TryGetValue(name, out int cur))
            {
                counts[name] = 1;
                order.Add(name);
            }
            else
            {
                counts[name] = cur + 1;
            }
        }
        return string.Join("、", order.Select(n => counts[n] > 1 ? $"{n}×{counts[n]}" : n));
    }

    private string ExecuteBattleSkill(BattleManager bm, BattleSkillInputSystem sk, BattleEnemyObject? enemy, string? enemyName)
    {
        var ps = bm.battlePlayerObject?.battlePlayerStatus;
        if (ps?.PlayerSkill == null || bm.battleCardManager == null)
            return GameLocale.Msg("battle_skill_none_avail");

        string skillName = RichTextCleaner.StripAllTags(ps.PlayerSkill.Name);
        int cdBefore = ps.SkillCoolDown;
        try
        {
            sk.currentTargetEnemy = enemy;
            bm.battleCardManager.UseSkill(ps.PlayerSkill, enemy);
            if (ps.SkillCoolDown == cdBefore && ps.PlayerSkill.cooldown > 0 && sk.isSkillReady)
                sk.FinalizeSkill();
            else
                sk.UpdateUI();

            return enemyName != null
                ? GameLocale.FmtMsg("battle_skill_used_on_fmt", new { enemy = enemyName, skill = skillName })
                : GameLocale.FmtMsg("battle_skill_used_fmt", new { skill = skillName });
        }
        catch (Exception ex)
        {
            _host.LogWarning($"ExecuteBattleSkill error: {ex.Message}");
            return GameLocale.FmtMsg("battle_skill_fail_fmt", new { skill = skillName });
        }
    }

    private void CancelTargetSelection(string speech)
    {
        _pendingTargetCard = null;
        _pendingTargetSkill = null;
        _host.Speak(speech, interrupt: true, channel: "focus");
        _navigator.ScheduleRescan(80, FocusKind.BattleCard);
    }

    private static bool IsEnemyTargetable(BattleEnemyObject? enemy, BattleCardInputSystem? card)
    {
        if (enemy == null || !enemy.gameObject.activeInHierarchy || enemy.enemyStatus == null || enemy.enemyStatus.CurrentHp <= 0)
            return false;
        if (card != null)
        {
            try { return card.IsCardTargetable(enemy); }
            catch { return true; }
        }
        return true;
    }

    private static bool RequiresTarget(BattleCardInputSystem ci, Card card) =>
        ci.isTargetingCard || (card.battleCardScript?.TryCast<IBattleCard>()?.IsTargeting ?? false);

    internal static bool IsValidActiveSkill(Skill? skill) =>
        skill != null && skill.Index > 0 && !string.IsNullOrWhiteSpace(RichTextCleaner.StripAllTags(skill.Name));

    private static bool SkillRequiresTarget(BattleSkillInputSystem si, Skill skill)
    {
        try
        {
            var script = si.skillScript?.TryCast<IBattleCard>() ?? skill.skillScript?.TryCast<IBattleCard>();
            if (script != null)
                return script.IsTargeting;
        }
        catch { }

        try
        {
            return !Il2CppNullableHelper.TryGetEnum<ENUM_BATTLE_PHASE_TARGET>(si.nonetargetStatus, out _);
        }
        catch
        {
            return true;
        }
    }

    private static string DescribeBattleCard(BattleCardInputSystem ci, Card card)
    {
        var ui = ci.GetComponent<CardObjectUI>() ?? ci.GetComponentInChildren<CardObjectUI>(true);
        string name = RichTextCleaner.StripAllTags(card.Name);
        string type = GameLocale.CardTypeName(card);
        string faction = RichTextCleaner.StripAllTags(card.cardFactionString);
        string statType = GameLocale.CardStatTypeName(card);
        string costStr = ui != null && ui.cardCost != null && !string.IsNullOrWhiteSpace(ui.cardCost.text)
            ? RichTextCleaner.Clean(ui.cardCost.text)
            : card.cost.ToString();
        string powerStr = ui != null && ui.cardPower != null && !string.IsNullOrWhiteSpace(ui.cardPower.text)
            ? RichTextCleaner.Clean(ui.cardPower.text)
            : string.Empty;
        string desc = FocusNavigator.FormatCardDescription(card, battleContext: true);
        string buffs = FocusNavigator.FormatBuffListDescriptions(card.buffIndexList);
        string target = GameLocale.Msg(RequiresTarget(ci, card) ? "battle_hand_need_target" : "battle_hand_no_target");

        string displayName = string.IsNullOrWhiteSpace(name) ? GameLocale.Msg("card_label") : name;
        var parts = new List<string>
        {
            displayName,
            GameLocale.FmtMsg("card_cost_fmt", new { label = GameLocale.Msg("card_cost_label"), cost = costStr })
        };
        if (!string.IsNullOrWhiteSpace(type)) parts.Add(type);
        if (!string.IsNullOrWhiteSpace(faction)) parts.Add(faction);
        if (!string.IsNullOrWhiteSpace(statType) && !string.Equals(statType, faction, StringComparison.Ordinal))
            parts.Add(statType);
        if (!string.IsNullOrWhiteSpace(powerStr)) parts.Add(GameLocale.FmtMsg("battle_power_fmt", new { power = powerStr }));
        parts.Add(target);
        if (!string.IsNullOrWhiteSpace(desc)) parts.Add(desc);
        if (!string.IsNullOrWhiteSpace(buffs)) parts.Add(buffs);
        return string.Join("，", parts);
    }

    private static string BuildEnemiesSummaryInternal(BattleManager bm)
    {
        var enemies = bm.battleEnemyManager?.BattleEnemyObjectList;
        if (enemies == null || enemies.Count == 0) return string.Empty;

        var enemyNameMap = BuildEnemyDisplayNameMap(bm);
        var parts = new List<string>();
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            if (e == null || !e.gameObject.activeInHierarchy || e.enemyStatus == null || e.enemyStatus.CurrentHp <= 0)
                continue;
            parts.Add(DescribeEnemy(bm, e, i + 1, enemyNameMap));
        }
        return string.Join("；", parts);
    }

    private static string GetRawEnemyBaseName(BattleEnemyObject? enemy)
    {
        try
        {
            if (enemy?.enemyData != null && Il2CppNullableHelper.TryGetInt(enemy.enemyData.characterIndex, out int charIdx))
            {
                if (_characterBaseNameCache.TryGetValue(charIdx, out string? cached))
                    return cached;
                var ch = CharacterDao.GetCharacter(charIdx);
                string cName = RichTextCleaner.StripAllTags(ch?.Name);
                _characterBaseNameCache[charIdx] = cName;
                return cName;
            }
        }
        catch { }

        return string.Empty;
    }

    private static Dictionary<int, string>? BuildEnemyDisplayNameMap(BattleManager? bm)
    {
        var enemies = bm?.battleEnemyManager?.BattleEnemyObjectList;
        if (enemies == null || enemies.Count == 0)
            return null;

        var rawNames = new List<(int InstanceId, string BaseName)>(enemies.Count);
        var baseCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            if (e == null || !e.gameObject.activeInHierarchy || e.enemyStatus == null || e.enemyStatus.CurrentHp <= 0)
                continue;
            string baseName = GetRawEnemyBaseName(e);
            rawNames.Add((e.gameObject.GetInstanceID(), baseName));
            if (!string.IsNullOrWhiteSpace(baseName))
            {
                baseCounts.TryGetValue(baseName, out int c);
                baseCounts[baseName] = c + 1;
            }
        }

        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var map = new Dictionary<int, string>(rawNames.Count);
        for (int i = 0; i < rawNames.Count; i++)
        {
            var (id, baseName) = rawNames[i];
            if (string.IsNullOrWhiteSpace(baseName))
                continue;
            if (baseCounts.TryGetValue(baseName, out int total) && total > 1)
            {
                ordinals.TryGetValue(baseName, out int ord);
                ord++;
                ordinals[baseName] = ord;
                map[id] = $"{baseName} {ord}";
            }
            else
            {
                map[id] = baseName;
            }
        }
        return map;
    }

    private static string GetEnemyDisplayName(BattleManager? bm, BattleEnemyObject enemy, int fallbackSlot, Dictionary<int, string>? enemyNameMap = null)
    {
        if (enemyNameMap != null)
        {
            return enemyNameMap.TryGetValue(enemy.gameObject.GetInstanceID(), out string? mapped) && !string.IsNullOrWhiteSpace(mapped)
                ? mapped
                : GameLocale.FmtMsg("battle_enemy_fallback_fmt", new { slot = fallbackSlot });
        }

        string baseName = GetRawEnemyBaseName(enemy);
        if (string.IsNullOrWhiteSpace(baseName))
            return GameLocale.FmtMsg("battle_enemy_fallback_fmt", new { slot = fallbackSlot });

        try
        {
            var enemies = bm?.battleEnemyManager?.BattleEnemyObjectList;
            if (enemies != null)
            {
                int enemyId = enemy.gameObject.GetInstanceID();
                int totalSame = 0;
                int myOrdinal = 0;
                for (int i = 0; i < enemies.Count; i++)
                {
                    var e = enemies[i];
                    if (e == null || !e.gameObject.activeInHierarchy || e.enemyStatus == null || e.enemyStatus.CurrentHp <= 0)
                        continue;
                    if (!string.Equals(GetRawEnemyBaseName(e), baseName, StringComparison.Ordinal))
                        continue;
                    totalSame++;
                    if (e.gameObject.GetInstanceID() == enemyId)
                        myOrdinal = totalSame;
                }
                if (totalSame > 1 && myOrdinal > 0)
                    return $"{baseName} {myOrdinal}";
            }
        }
        catch { }

        return baseName;
    }

    private static string DescribeEnemy(BattleManager? bm, BattleEnemyObject enemy, int slot, Dictionary<int, string>? enemyNameMap = null)
    {
        string name = GetEnemyDisplayName(bm, enemy, slot, enemyNameMap);
        var st = enemy.enemyStatus;
        var ui = enemy.enemyStatusUI;

        var parts = new List<string>
        {
            GameLocale.FmtMsg("battle_enemy_hp_fmt", new
            {
                name,
                hpLabel = GameLocale.CleanStatLabel(c => c.HpString, "hp_label"),
                hp = st.CurrentHp,
                maxHp = st.MaxHp
            })
        };
        if (st.CurrentShield > 0)
            parts.Add(GameLocale.FmtMsg("battle_shield_fmt", new { shield = st.CurrentShield }));

        string intentVal = RichTextCleaner.Clean(ui?.nextActionText?.text);
        string intentType = GameLocale.EnemyNextAction(enemy.enemyScript?.NextPatternTypeEnum);
        if (!string.IsNullOrWhiteSpace(intentType))
            parts.Add(string.IsNullOrWhiteSpace(intentVal) ? intentType : $"{intentType} {intentVal}".Trim());
        else if (!string.IsNullOrWhiteSpace(intentVal))
            parts.Add(GameLocale.FmtMsg("battle_intent_fmt", new { intent = intentVal }));

        string buffs = DescribeBuffCounter(st.BuffCounter);
        if (!string.IsNullOrWhiteSpace(buffs))
            parts.Add(GameLocale.FmtMsg("battle_status_fmt", new { buffs }));

        return string.Join("，", parts);
    }

    private static string DescribeEnemyDetailed(BattleManager? bm, BattleEnemyObject enemy, int slot)
    {
        string baseInfo = DescribeEnemy(bm, enemy, slot);
        try
        {
            var nextBtn = enemy.enemyStatusUI?.nextActionButton;
            if (nextBtn != null)
            {
                nextBtn.OpenPopup();
                string popTxt = RichTextCleaner.Clean(nextBtn.popupText?.text);
                if (!string.IsNullOrWhiteSpace(popTxt))
                    baseInfo = GameLocale.FmtMsg("battle_intent_detail_fmt", new { @base = baseInfo, detail = popTxt });
            }
        }
        catch { }

        string fullBuffs = DescribeBuffCounter(enemy.enemyStatus?.BuffCounter, includeDescription: true);
        if (!string.IsNullOrWhiteSpace(fullBuffs))
            baseInfo = GameLocale.FmtMsg("battle_status_detail_fmt", new { @base = baseInfo, detail = fullBuffs });

        return baseInfo;
    }

    internal static string DescribeBuffCounter(CharacterBuffCounter? counter, bool includeDescription = false)
    {
        if (counter == null) return string.Empty;
        try
        {
            var list = counter.GetAllBuffList();
            if (list == null || list.Count == 0) return string.Empty;

            var parts = new List<string>();
            var node = list.First;
            while (node != null)
            {
                Buff? b = node.Value;
                if (b != null)
                {
                    string bName = RichTextCleaner.StripAllTags(b.Name);
                    int stacks = 0;
                    try { stacks = counter.GetBuffCount((ENUM_BUFF_INDEX)b.Index); } catch { }
                    string entry = stacks > 0 ? $"{bName}×{stacks}" : bName;
                    if (includeDescription)
                    {
                        string d = FocusNavigator.ParsePlainDescriptionText(b.Description);
                        if (!string.IsNullOrWhiteSpace(d))
                            entry = $"{entry}({d})";
                    }
                    if (!string.IsNullOrWhiteSpace(entry))
                        parts.Add(entry);
                }
                node = node.Next;
            }
            return string.Join("、", parts);
        }
        catch
        {
            return string.Empty;
        }
    }
}
