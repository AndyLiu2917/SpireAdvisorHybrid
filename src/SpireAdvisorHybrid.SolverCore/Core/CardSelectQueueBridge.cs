using System;
using System.Collections.Generic;
using SpireAdvisorHybrid.Vendor.CombatSolver;

namespace SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;

/// <summary>纯值化的选牌动作条目（与 SpireHost.Driver 解耦）。</summary>
internal enum CardSelectActionKind
{
    Other = 0,
    SelectCard = 1,
    ConfirmSelection = 2,
    Skip = 3,
    Cancel = 4,
}

internal readonly record struct CardSelectActionCandidate(
    CardSelectActionKind Kind,
    string? CardId,
    int UpgradeLevel,
    string? StateKey);

/// <summary>
/// 选牌队列桥接器（移植自 012-FIX01）：
/// 支持单选、多选、嵌套选牌、合并类重复卡与 Confirm/Skip/Cancel，任意失配返回 false 触发 Fail-Closed。
/// </summary>
internal sealed class CardSelectQueueBridge
{
    private sealed class PendingChoiceItem
    {
        public required PlanCardChoice Choice { get; init; }
        public int NextTokenIndex { get; set; }
    }

    private readonly Queue<PendingChoiceItem> _queue = new(4);

    public bool HasPending => _queue.Count > 0;

    public int PendingChoiceCount => _queue.Count;

    public void Clear() => _queue.Clear();

    public void EnqueueRange(IReadOnlyList<PlanCardChoice>? choices)
    {
        if (choices == null || choices.Count == 0)
            return;
        for (int i = 0; i < choices.Count; i++)
        {
            _queue.Enqueue(new PendingChoiceItem
            {
                Choice = choices[i],
                NextTokenIndex = 0,
            });
        }
    }

    /// <summary>预览下一步要选的卡牌或确认动作（不消耗队列，供 HUD 叠层展示，点击执行成功后再调用 Advance）。</summary>
    public bool TryPeekMatch(
        IReadOnlyList<CardSelectActionCandidate> actions,
        int alreadyPickedCount,
        int maxSelect,
        bool requireManualConfirmation,
        out int actionIndex,
        out bool willDequeue,
        out bool isSelectCard,
        out string reason)
    {
        actionIndex = -1;
        willDequeue = false;
        isSelectCard = false;
        reason = string.Empty;

        if (_queue.Count == 0)
        {
            reason = "choice_queue_empty";
            return false;
        }

        PendingChoiceItem head = _queue.Peek();
        IReadOnlyList<PlanCardToken> tokens = head.Choice.Cards;

        if (head.NextTokenIndex < tokens.Count)
        {
            PlanCardToken wanted = tokens[head.NextTokenIndex];
            int exactIdx = -1;
            int idUpgradeIdx = -1;
            int idOnlyIdx = -1;

            for (int i = 0; i < actions.Count; i++)
            {
                CardSelectActionCandidate a = actions[i];
                if (a.Kind != CardSelectActionKind.SelectCard)
                    continue;
                if (!string.Equals(a.CardId, wanted.CardId, StringComparison.Ordinal))
                    continue;
                if (idOnlyIdx < 0)
                    idOnlyIdx = i;
                if (a.UpgradeLevel != wanted.UpgradeLevel)
                    continue;
                if (idUpgradeIdx < 0)
                    idUpgradeIdx = i;
                if (string.IsNullOrEmpty(wanted.StateKey) || string.Equals(a.StateKey, wanted.StateKey, StringComparison.Ordinal))
                {
                    exactIdx = i;
                    break;
                }
            }

            int picked = exactIdx >= 0 ? exactIdx : (idUpgradeIdx >= 0 ? idUpgradeIdx : idOnlyIdx);
            if (picked < 0)
            {
                reason = $"token_not_found:{wanted.CardId}+{wanted.UpgradeLevel}";
                return false;
            }

            actionIndex = picked;
            isSelectCard = true;
            willDequeue = (head.NextTokenIndex + 1 >= tokens.Count)
                && (alreadyPickedCount + 1 >= maxSelect)
                && !requireManualConfirmation;
            return true;
        }

        for (int i = 0; i < actions.Count; i++)
        {
            if (actions[i].Kind is CardSelectActionKind.ConfirmSelection or CardSelectActionKind.Skip or CardSelectActionKind.Cancel)
            {
                actionIndex = i;
                willDequeue = true;
                isSelectCard = false;
                return true;
            }
        }

        reason = "confirm_or_skip_not_available";
        return false;
    }

    /// <summary>消耗当前队头的一步匹配（供单测及动作推进时调用）。</summary>
    public bool TryMatchAndConsume(
        IReadOnlyList<CardSelectActionCandidate> actions,
        int alreadyPickedCount,
        int maxSelect,
        bool requireManualConfirmation,
        out int actionIndex,
        out string reason)
    {
        if (!TryPeekMatch(actions, alreadyPickedCount, maxSelect, requireManualConfirmation,
            out actionIndex, out bool willDequeue, out bool isSelectCard, out reason))
        {
            return false;
        }

        if (isSelectCard)
        {
            _queue.Peek().NextTokenIndex++;
            if (willDequeue)
                _queue.Dequeue();
        }
        else if (willDequeue)
        {
            _queue.Dequeue();
        }

        return true;
    }
}
