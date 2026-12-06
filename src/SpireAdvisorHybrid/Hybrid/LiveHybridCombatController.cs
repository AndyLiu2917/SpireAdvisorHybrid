using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisorHybrid.Decisions;
using SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;
using SpireAdvisorHybrid.Vendor.CombatSolver;
using SpireAdvisorHybrid.Vendor.CombatSolver.Engine.Common;
using SpireHost.Driver;

namespace SpireAdvisorHybrid.Hybrid;

/// <summary>战斗内混合求解控制器当前状态。</summary>
public enum LiveHybridState
{
    Inactive = 0,
    Solving = 1,
    Ready = 2,
    Fallback = 3,
}

/// <summary>提供给 HUD / Highlighter / Assist / AutoPlay 的统一战斗求解视图。</summary>
public sealed class LiveHybridView
{
    public LiveHybridState State { get; init; }
    public int RecommendedActionIndex { get; init; } = -1;
    public int ProjectedHpLoss { get; init; }
    public bool CombatWon { get; init; }
    public bool PlayerDead { get; init; }
    public double SolveMs { get; init; }
    public double CaptureMs { get; init; }
    public long ExpandedNodes { get; init; }
    public int RemainingPlanSteps { get; init; }
    public bool HasLastSolvedMetrics { get; init; }
    public string RouteMode { get; init; } = "all";
    public string InfoMode { get; init; } = "oracle";
    public string PotionPolicy { get; init; } = "protect_nonboss";
    public string FallbackReason { get; init; } = "";
    public string PlanSummaryLine { get; init; } = "";
    public IReadOnlyList<string> UpcomingSteps { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 实机主线程安全桥接与混合战斗求解控制器：
/// 1. 仅在 Godot 主线程（NGame.IsMainThread()）做只读状态拷贝（HotRootBuilder.BuildFromLive），绝不污染主线 CombatState / Rng；
/// 2. 将纯值请求投递到后台 Task.Run 异步求解（带 CancellationToken），回合切换或离开战斗立即取消；
/// 3. 求解完成后由主线程 PollCompleted() 安全回收结果并映射到 Decision.Actions；
/// 4. 任何未支持机制、超时无解、动作或选牌映射失配均 100% Fail-Closed：清空缓存、触发暂停回调并无缝回退 SpireNet。
/// </summary>
public sealed class LiveHybridCombatController : IDisposable
{
    private readonly Config _cfg;
    private readonly CardSelectQueueBridge _choiceBridge = new CardSelectQueueBridge();
    private readonly object _sync = new object();

    private CancellationTokenSource? _activeCts;
    private long _activeGeneration;
    private long _completedGeneration = -1;
    private ulong _pendingDecisionHash;
    private LiveSolveOutcome? _completedOutcome;

    private AbstractRoom? _trackedRoom;
    private RoomType? _trackedRoomType;
    private bool _routedToSolver;
    private int _decisionCounter;

    // 缓存路线状态
    private IReadOnlyList<PlanAction>? _cachedActions;
    private int _cachedCursor;
    private int _cachedPlanTurn = -1;
    private int _cachedProjectedHpLoss;
    private bool _cachedCombatWon;
    private bool _cachedPlayerDead;
    private double _cachedSolveMs;
    private double _cachedCaptureMs;
    private long _cachedExpandedNodes;
    private bool _hasLastSolvedMetrics;
    private bool _turnStartChoicesQueued;

    // 当前决策点解析状态
    private ulong _lastDecisionHash;
    private int _resolvedActionIndex = -1;
    private bool _isCardSelectMatched;
    private LiveHybridState _state = LiveHybridState.Inactive;
    private string _fallbackReason = "";
    private string _planSummaryLine = "";
    private IReadOnlyList<string> _upcomingSteps = Array.Empty<string>();

    /// <summary>当发生 Fail-Closed 回退时触发（用于自动暂停战斗自动推进并提示原因）。</summary>
    public Action<string>? OnFailClosedFallback;

    public LiveHybridState State => _state;
    public bool IsRoutedToSolver => _routedToSolver;
    public string FallbackReason => _fallbackReason;

    public LiveHybridCombatController(Config cfg)
    {
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    }

    public void Dispose()
    {
        CancelInFlight();
    }

    /// <summary>离开对局或配置变更时彻底重置控制器并取消在途任务。</summary>
    public void ResetAll()
    {
        CancelInFlight();
        _trackedRoom = null;
        _trackedRoomType = null;
        _routedToSolver = false;
        _hasLastSolvedMetrics = false;
        _decisionCounter = 0;
        ClearPlanCacheOnly();
        _state = LiveHybridState.Inactive;
        _fallbackReason = "";
        _lastDecisionHash = 0;
        _resolvedActionIndex = -1;
        _isCardSelectMatched = false;
    }

    /// <summary>配置项（路由模式、口径、药水策略、预算、DOP）动态修改后立即失效旧计划。</summary>
    public void OnConfigChanged()
    {
        CancelInFlight();
        ClearPlanCacheOnly();
        _lastDecisionHash = 0;
        _resolvedActionIndex = -1;
        _isCardSelectMatched = false;
        _fallbackReason = "";
        if (_trackedRoom != null)
        {
            _routedToSolver = LiveCombatSolverBridge.ShouldRouteToSolver(
                LiveSolverOptions.ParseRouteMode(_cfg.HybridRouteMode),
                _trackedRoomType);
        }
        _state = LiveHybridState.Inactive;
    }

    /// <summary>主线程每帧轮询后台求解是否完成。返回 true 表示状态有更新，需要重新渲染 HUD。</summary>
    public bool PollCompleted(Decision? currentDecision, ulong currentDecisionHash)
    {
        LiveSolveOutcome? outcome = null;
        long gen = -1;
        ulong targetHash = 0;

        lock (_sync)
        {
            if (_completedOutcome == null)
            {
                return false;
            }
            outcome = _completedOutcome;
            gen = _completedGeneration;
            targetHash = _pendingDecisionHash;
            _completedOutcome = null;
        }

        // 丢弃陈旧或已取消的后台结果
        if (outcome.Cancelled || gen != _activeGeneration || targetHash != currentDecisionHash)
        {
            return false;
        }

        if (!outcome.Succeeded || outcome.Actions.Count == 0)
        {
            string reason = string.IsNullOrEmpty(outcome.FailReason) ? outcome.FailKind : $"{outcome.FailKind}:{outcome.FailReason}";
            TriggerFailClosed(reason);
            return true;
        }

        _cachedActions = outcome.Actions;
        _cachedCursor = 0;
        _cachedPlanTurn = outcome.TurnNumber;
        _cachedProjectedHpLoss = outcome.ProjectedHpLoss;
        _cachedCombatWon = outcome.CombatWon;
        _cachedPlayerDead = outcome.PlayerDead;
        _cachedSolveMs = outcome.SolveMs;
        _cachedCaptureMs = outcome.CaptureMs;
        _cachedExpandedNodes = outcome.ExpandedNodes;
        _hasLastSolvedMetrics = true;
        _turnStartChoicesQueued = false;
        _choiceBridge.Clear();

        if (currentDecision == null || currentDecision.Kind != DecisionKind.Combat)
        {
            _state = LiveHybridState.Inactive;
            return true;
        }

        if (!BindCurrentCombatAction(currentDecision, out string mapReason))
        {
            TriggerFailClosed("map:" + mapReason);
            return true;
        }

        _fallbackReason = "";
        _state = LiveHybridState.Ready;
        RebuildPlanPreview(currentDecision);
        return true;
    }

    /// <summary>
    /// 在主线程扫描到新决策点时调用：
    /// - 战外决策或非活跃战斗：取消在途任务并保持 Inactive；
    /// - 战斗内 CardSelect：消费已排队的选牌队列，失配则 Fail-Closed 回退；
    /// - 战斗内 Combat：命中缓存路线则立即 Ready，否则在主线程捕获只读快照并投递后台异步求解。
    /// </summary>
    public void OnDecisionChanged(Decision decision, ulong decisionHash)
    {
        _lastDecisionHash = decisionHash;
        _resolvedActionIndex = -1;
        _isCardSelectMatched = false;

        if (!CombatManager.Instance.IsInProgress)
        {
            if (_trackedRoom != null || _state != LiveHybridState.Inactive)
            {
                ResetAll();
            }
            return;
        }

        RunState? run = decision.Episode?.Run ?? RunManager.Instance?.DebugOnlyGetState();
        AbstractRoom? room = run?.CurrentRoom;
        EnsureCombatTracked(room);

        if (!_routedToSolver)
        {
            CancelInFlight();
            _state = LiveHybridState.Inactive;
            _fallbackReason = "";
            return;
        }

        _decisionCounter++;

        // 战斗内选牌弹窗：尝试用当前已排队的 PlanCardChoice 精确匹配
        if (decision.Kind == DecisionKind.CardSelect)
        {
            CancelInFlight();
            if (TryPeekCardSelect(decision, out int selIdx, out string selReason))
            {
                _resolvedActionIndex = selIdx;
                _isCardSelectMatched = true;
                _state = LiveHybridState.Ready;
                _fallbackReason = "";
                RebuildPlanPreview(decision);
                return;
            }
            TriggerFailClosed("card_select:" + selReason);
            return;
        }

        if (decision.Kind != DecisionKind.Combat || decision.Context is not CombatContext combatCtx || combatCtx.State == null)
        {
            CancelInFlight();
            _state = LiveHybridState.Inactive;
            return;
        }

        CombatState state = combatCtx.State;
        Player? player = run != null && run.Players.Count > 0 ? run.Players[0] : null;
        int currentTurn = player?.PlayerCombatState?.TurnNumber ?? state.RoundNumber;
        LiveSolverOptions options = BuildOptions();

        // 优先尝试复用当前缓存路线（先跳过已执行动作再校验）
        bool canReuseCache = _cachedActions != null
            && _cachedCursor < _cachedActions.Count
            && (options.InfoMode == HybridInfoMode.Oracle
                ? (_cachedPlanTurn == currentTurn || _cachedActions[_cachedCursor].Turn == currentTurn)
                : _cachedPlanTurn == currentTurn);

        if (canReuseCache && BindCurrentCombatAction(decision, out _))
        {
            _cachedPlanTurn = currentTurn;
            _fallbackReason = "";
            _state = LiveHybridState.Ready;
            RebuildPlanPreview(decision);
            return;
        }

        // 需要重新求解：先取消旧任务，在主线程极速拷贝快照并后台异步求解
        CancelInFlight();
        ClearPlanCacheOnly();

        if (!NGame.IsMainThread())
        {
            TriggerFailClosed("non_main_thread_capture");
            return;
        }

        try
        {
            DrawPileKnowledgeCounts drawCounts = ExtractDrawKnowledgeCounts(decision.Episode, player);
            string? runSeed = run?.Rng?.StringSeed;
            LiveSolveRequest req = LiveCombatSolverBridge.CaptureSnapshot(
                state,
                _trackedRoomType,
                options,
                drawCounts,
                runSeed,
                _decisionCounter);

            StartAsyncSolve(req, decisionHash);
        }
        catch (PredictionUnsupportedException ex)
        {
            TriggerFailClosed("unsupported:" + ex.Message);
        }
        catch (IncompatibleGameplayModException ex)
        {
            TriggerFailClosed("incompatible_mod:" + ex.Message);
        }
        catch (Exception ex)
        {
            TriggerFailClosed($"capture:{ex.GetType().Name}:{ex.Message}");
        }
    }

    /// <summary>当玩家、F9 或 F10 成功执行了当前推荐动作后推进缓存游标并入队该动作触发的选牌队列。</summary>
    public void NotifyActionExecuted(Decision decision, int actionIndex)
    {
        if (_state != LiveHybridState.Ready || actionIndex != _resolvedActionIndex)
        {
            return;
        }

        if (decision.Kind == DecisionKind.CardSelect && _isCardSelectMatched)
        {
            var candidates = BuildCardSelectCandidates(decision, out int pickedCount, out int maxSelect, out bool requireConfirm);
            _choiceBridge.TryMatchAndConsume(candidates, pickedCount, maxSelect, requireConfirm, out _, out _);
            return;
        }

        if (decision.Kind == DecisionKind.Combat && _cachedActions != null && _cachedCursor < _cachedActions.Count)
        {
            PlanAction executed = _cachedActions[_cachedCursor];
            _cachedCursor++;
            _choiceBridge.Clear();
            if (!_turnStartChoicesQueued && executed.TurnStartChoices is { Count: > 0 })
            {
                _choiceBridge.EnqueueRange(executed.TurnStartChoices);
                _turnStartChoicesQueued = true;
            }
            IReadOnlyList<PlanCardChoice> choices = executed.GetActionChoicesInExecutionOrder();
            if (choices.Count > 0)
            {
                _choiceBridge.EnqueueRange(choices);
            }
        }
    }

    /// <summary>
    /// 瞬间模式同回合批量入队：在前一步不触发选牌的前提下，尝试将同回合后续连续动作
    /// 直接通过游戏原生 TryManualPlay / EnqueueManualUse / CallReleaseLogic 入队。
    /// 任意一步若需要等前序牌结算（如抽牌/加费/弹窗）则返回 false 并立即安全停止，交由下一帧 0ms 接续。
    /// </summary>
    public int TryBurstInstantFollowups(Decision decision)
    {
        if (_state != LiveHybridState.Ready
            || decision.Kind != DecisionKind.Combat
            || _choiceBridge.HasPending
            || _cachedActions == null
            || _cachedCursor >= _cachedActions.Count)
        {
            return 0;
        }

        if (decision.Context is not CombatContext combatCtx || combatCtx.State == null)
        {
            return 0;
        }

        RunState? run = decision.Episode?.Run ?? RunManager.Instance?.DebugOnlyGetState();
        Player? me = run != null && run.Players.Count > 0 ? run.Players[0] : null;
        if (me == null)
        {
            return 0;
        }

        int currentTurn = me.PlayerCombatState?.TurnNumber ?? combatCtx.State.RoundNumber;
        int queued = 0;
        HashSet<CardModel> usedCards = new HashSet<CardModel>();
        HashSet<int> usedPotionSlots = new HashSet<int>();

        // 标记刚刚已经执行的那一张牌/药水，防止重复入队同一实例
        if (_resolvedActionIndex >= 0 && _resolvedActionIndex < decision.Actions.Count)
        {
            LegalAction prev = decision.Actions[_resolvedActionIndex];
            if (prev.Verb == Verb.PlayCard && prev.Source.Kind == RefKind.Card)
            {
                usedCards.Add(prev.Source.Card);
            }
            else if (prev.Verb == Verb.UsePotion && prev.Source.Kind == RefKind.PotionSlot)
            {
                usedPotionSlots.Add(prev.Source.Index);
            }
        }

        while (_cachedCursor < _cachedActions.Count)
        {
            PlanAction next = _cachedActions[_cachedCursor];
            if (next.Turn != currentTurn)
            {
                break;
            }
            // 若下一动作需要回合初选牌则停下交给正常帧流程
            if (!_turnStartChoicesQueued && next.TurnStartChoices is { Count: > 0 })
            {
                break;
            }

            if (next.Kind == PlanActionKind.EndTurn)
            {
                var btn = MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance?.Ui?.EndTurnButton;
                if (btn == null)
                {
                    break;
                }
                btn.CallReleaseLogic();
                _cachedCursor++;
                queued++;
                break;
            }

            if (next.Kind == PlanActionKind.PlayCard)
            {
                if (!TryMapPlanAction(next, decision, out int idx, out _, excludeCards: usedCards))
                {
                    break;
                }
                LegalAction la = decision.Actions[idx];
                if (la.Verb != Verb.PlayCard || la.Source.Kind != RefKind.Card || usedCards.Contains(la.Source.Card))
                {
                    break;
                }
                var target = la.Target.IsNone ? null : la.Target.Creature;
                if (target != null && target.IsDead)
                {
                    break;
                }
                if (!la.Source.Card.TryManualPlay(target))
                {
                    break;
                }
                usedCards.Add(la.Source.Card);
                _cachedCursor++;
                queued++;

                IReadOnlyList<PlanCardChoice> choices = next.GetActionChoicesInExecutionOrder();
                if (choices.Count > 0)
                {
                    _choiceBridge.EnqueueRange(choices);
                    break;
                }
                continue;
            }

            if (next.Kind == PlanActionKind.UsePotion)
            {
                if (!TryMapPlanAction(next, decision, out int idx, out _))
                {
                    break;
                }
                LegalAction la = decision.Actions[idx];
                if (la.Verb != Verb.UsePotion || la.Source.Kind != RefKind.PotionSlot || usedPotionSlots.Contains(la.Source.Index))
                {
                    break;
                }
                int slot = la.Source.Index;
                PotionModel? potion = slot >= 0 && slot < me.PotionSlots.Count ? me.PotionSlots[slot] : null;
                if (potion == null)
                {
                    break;
                }
                var target = la.Target.IsNone ? la.Payload as MegaCrit.Sts2.Core.Entities.Creatures.Creature : la.Target.Creature;
                if (target != null && target.IsDead)
                {
                    break;
                }
                potion.EnqueueManualUse(target);
                usedPotionSlots.Add(slot);
                _cachedCursor++;
                queued++;

                IReadOnlyList<PlanCardChoice> choices = next.GetActionChoicesInExecutionOrder();
                if (choices.Count > 0)
                {
                    _choiceBridge.EnqueueRange(choices);
                    break;
                }
                continue;
            }

            break;
        }

        return queued;
    }

    /// <summary>构建当前混合求解视图快照供 HUD 展示。</summary>
    public LiveHybridView GetView() => new LiveHybridView
    {
        State = _state,
        RecommendedActionIndex = _resolvedActionIndex,
        ProjectedHpLoss = _cachedProjectedHpLoss,
        CombatWon = _cachedCombatWon,
        PlayerDead = _cachedPlayerDead,
        SolveMs = _cachedSolveMs,
        CaptureMs = _cachedCaptureMs,
        ExpandedNodes = _cachedExpandedNodes,
        RemainingPlanSteps = _cachedActions != null ? Math.Max(0, _cachedActions.Count - _cachedCursor) : 0,
        HasLastSolvedMetrics = _hasLastSolvedMetrics,
        RouteMode = _cfg.HybridRouteMode,
        InfoMode = _cfg.HybridInfoMode,
        PotionPolicy = _cfg.HybridPotionPolicy,
        FallbackReason = _fallbackReason,
        PlanSummaryLine = _planSummaryLine,
        UpcomingSteps = _upcomingSteps,
    };

    /// <summary>
    /// 构造与 SpireAdvisor 现有 HUD / Highlighter / Assist / AutoPlay 100% 兼容的合成推荐 JSON。
    /// 若尚未 Ready，返回 null（由上层继续显示求解中或回退到 SpireNet 回复）。
    /// </summary>
    public JsonObject? BuildSyntheticReply(Decision decision)
    {
        if (_state != LiveHybridState.Ready || _resolvedActionIndex < 0 || _resolvedActionIndex >= decision.Actions.Count)
        {
            return null;
        }

        JsonArray actions = new JsonArray();
        actions.Add(new JsonObject
        {
            ["row"] = _resolvedActionIndex,
            ["prob"] = 1.0,
            ["delta_logit"] = 0.0,
            ["banned"] = false,
        });

        for (int i = 0; i < decision.Actions.Count; i++)
        {
            if (i == _resolvedActionIndex)
            {
                continue;
            }
            actions.Add(new JsonObject
            {
                ["row"] = i,
                ["prob"] = 0.0,
                ["delta_logit"] = -10.0,
                ["banned"] = false,
            });
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["source"] = "combat_solver",
            ["infer_ms"] = (double)_cachedSolveMs,
            ["hp_pred"] = null,
            ["entropy"] = 0.0,
            ["entropy_norm"] = 0.0,
            ["actions"] = actions,
        };
    }

    private void StartAsyncSolve(LiveSolveRequest req, ulong decisionHash)
    {
        CancellationTokenSource cts = new CancellationTokenSource();
        long gen;
        lock (_sync)
        {
            _activeCts = cts;
            gen = ++_activeGeneration;
            _pendingDecisionHash = decisionHash;
            _completedOutcome = null;
        }

        _state = LiveHybridState.Solving;
        _fallbackReason = "";

        CancellationToken token = cts.Token;
        _ = Task.Run(() =>
        {
            LiveSolveOutcome outcome = LiveCombatSolverBridge.SolveSnapshot(req, token);
            lock (_sync)
            {
                if (gen == _activeGeneration)
                {
                    _completedGeneration = gen;
                    _completedOutcome = outcome;
                }
            }
        }, token);
    }

    private void CancelInFlight()
    {
        CancellationTokenSource? oldCts;
        lock (_sync)
        {
            oldCts = _activeCts;
            _activeCts = null;
            _activeGeneration++;
            _completedOutcome = null;
        }
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }
    }

    private void TriggerFailClosed(string reason)
    {
        CancelInFlight();
        ClearPlanCacheOnly();
        _resolvedActionIndex = -1;
        _isCardSelectMatched = false;
        _state = LiveHybridState.Fallback;
        _fallbackReason = string.IsNullOrWhiteSpace(reason) ? "unknown" : reason;
        Log.Warn($"[HybridSolver] Fail-Closed fallback to SpireNet: {_fallbackReason}");
        OnFailClosedFallback?.Invoke(_fallbackReason);
    }

    private void ClearPlanCacheOnly()
    {
        _cachedActions = null;
        _cachedCursor = 0;
        _cachedPlanTurn = -1;
        _turnStartChoicesQueued = false;
        _choiceBridge.Clear();
        _planSummaryLine = "";
        _upcomingSteps = Array.Empty<string>();
    }

    private void EnsureCombatTracked(AbstractRoom? room)
    {
        if (ReferenceEquals(room, _trackedRoom))
        {
            return;
        }
        CancelInFlight();
        ClearPlanCacheOnly();
        _trackedRoom = room;
        _trackedRoomType = room?.RoomType;
        _hasLastSolvedMetrics = false;
        _routedToSolver = LiveCombatSolverBridge.ShouldRouteToSolver(
            LiveSolverOptions.ParseRouteMode(_cfg.HybridRouteMode),
            _trackedRoomType);
        _state = LiveHybridState.Inactive;
        _fallbackReason = "";
    }

    private LiveSolverOptions BuildOptions() => new LiveSolverOptions
    {
        RouteMode = LiveSolverOptions.ParseRouteMode(_cfg.HybridRouteMode),
        InfoMode = LiveSolverOptions.ParseInfoMode(_cfg.HybridInfoMode),
        PotionPolicyMode = LiveSolverOptions.ParsePotionPolicyMode(_cfg.HybridPotionPolicy),
        SearchMode = LiveSolverOptions.ParseSearchMode(_cfg.HybridSearchMode),
        MonsterBudgetMs = _cfg.HybridMonsterBudgetMs,
        EliteBudgetMs = _cfg.HybridEliteBudgetMs,
        BossBudgetMs = _cfg.HybridBossBudgetMs,
        MaxDegreeOfParallelism = _cfg.HybridDop,
    };

    private static DrawPileKnowledgeCounts ExtractDrawKnowledgeCounts(RunContext? ctx, Player? player)
    {
        if (ctx == null || player == null)
        {
            return DrawPileKnowledgeCounts.Empty;
        }
        PlayerDrawKnowledge? dk = ctx.DrawKnowledge.TryGet(player);
        if (dk == null)
        {
            return DrawPileKnowledgeCounts.Empty;
        }
        return new DrawPileKnowledgeCounts(
            dk.Top.Count,
            dk.TopUnordered.Count,
            dk.BottomUnordered.Count,
            dk.Bottom.Count);
    }

    private bool BindCurrentCombatAction(Decision decision, out string reason)
    {
        reason = "";
        if (_cachedActions == null || _cachedCursor >= _cachedActions.Count)
        {
            reason = "empty_plan";
            return false;
        }

        PlanAction next = _cachedActions[_cachedCursor];
        if (!TryMapPlanAction(next, decision, out int idx, out reason))
        {
            return false;
        }

        _resolvedActionIndex = idx;
        return true;
    }

    private bool TryPeekCardSelect(Decision decision, out int actionIndex, out string reason)
    {
        var candidates = BuildCardSelectCandidates(decision, out int pickedCount, out int maxSelect, out bool requireConfirm);
        return _choiceBridge.TryPeekMatch(candidates, pickedCount, maxSelect, requireConfirm,
            out actionIndex, out _, out _, out reason);
    }

    private static List<CardSelectActionCandidate> BuildCardSelectCandidates(
        Decision decision,
        out int alreadyPickedCount,
        out int maxSelect,
        out bool requireManualConfirmation)
    {
        alreadyPickedCount = 0;
        maxSelect = 1;
        requireManualConfirmation = false;
        if (decision.Context is CardSelectContext csc)
        {
            alreadyPickedCount = csc.Picked.Count;
            maxSelect = csc.MaxSelect;
            requireManualConfirmation = csc.RequireManualConfirmation;
        }

        List<CardSelectActionCandidate> list = new List<CardSelectActionCandidate>(decision.Actions.Count);
        for (int i = 0; i < decision.Actions.Count; i++)
        {
            LegalAction a = decision.Actions[i];
            CardSelectActionKind kind = a.Verb switch
            {
                Verb.SelectCard => CardSelectActionKind.SelectCard,
                Verb.ConfirmSelection => CardSelectActionKind.ConfirmSelection,
                Verb.Skip => CardSelectActionKind.Skip,
                Verb.Cancel => CardSelectActionKind.Cancel,
                _ => CardSelectActionKind.Other,
            };
            if (kind == CardSelectActionKind.SelectCard && a.Source.Kind == RefKind.Card)
            {
                CardModel card = a.Source.Card;
                list.Add(new CardSelectActionCandidate(
                    kind,
                    card.Id.Entry,
                    card.CurrentUpgradeLevel,
                    LiveCombatSolverBridge.ChoiceCardKey(card)));
            }
            else
            {
                list.Add(new CardSelectActionCandidate(kind, null, 0, null));
            }
        }
        return list;
    }

    private static bool TryMapPlanAction(
        PlanAction plan,
        Decision decision,
        out int matchedIndex,
        out string reason,
        HashSet<CardModel>? excludeCards = null)
    {
        matchedIndex = -1;
        reason = "";

        switch (plan.Kind)
        {
            case PlanActionKind.EndTurn:
                for (int i = 0; i < decision.Actions.Count; i++)
                {
                    if (decision.Actions[i].Verb == Verb.EndTurn)
                    {
                        matchedIndex = i;
                        return true;
                    }
                }
                reason = "end_turn_missing";
                return false;

            case PlanActionKind.PlayCard:
            {
                int bestExact = -1;
                int bestUpgrade = -1;
                int bestId = -1;
                int occSeen = 0;

                for (int i = 0; i < decision.Actions.Count; i++)
                {
                    LegalAction a = decision.Actions[i];
                    if (a.Verb != Verb.PlayCard || a.Source.Kind != RefKind.Card)
                        continue;

                    CardModel card = a.Source.Card;
                    if (excludeCards != null && excludeCards.Contains(card))
                        continue;
                    if (!string.Equals(card.Id.Entry, plan.CardId, StringComparison.Ordinal))
                        continue;

                    if (!TargetMatches(plan.TargetCombatId, a.Target))
                        continue;

                    if (bestId < 0) bestId = i;
                    if (card.CurrentUpgradeLevel != plan.CardUpgradeLevel)
                        continue;
                    if (bestUpgrade < 0) bestUpgrade = i;

                    bool keyMatch = string.IsNullOrEmpty(plan.CardStateKey)
                        || string.Equals(LiveCombatSolverBridge.ChoiceCardKey(card), plan.CardStateKey, StringComparison.Ordinal);
                    if (keyMatch)
                    {
                        if (occSeen == plan.CardStateOccurrence || plan.CardStateOccurrence <= 0)
                        {
                            bestExact = i;
                            break;
                        }
                        occSeen++;
                        if (bestExact < 0) bestExact = i;
                    }
                }

                matchedIndex = bestExact >= 0 ? bestExact : (bestUpgrade >= 0 ? bestUpgrade : bestId);
                if (matchedIndex >= 0) return true;
                reason = $"play_card_not_found:{plan.CardId}+{plan.CardUpgradeLevel}@{plan.TargetCombatId}";
                return false;
            }

            case PlanActionKind.UsePotion:
            {
                List<PotionActionCandidate> candidates = new List<PotionActionCandidate>(decision.Actions.Count);
                for (int i = 0; i < decision.Actions.Count; i++)
                {
                    LegalAction a = decision.Actions[i];
                    if (a.Verb != Verb.UsePotion || a.Source.Kind != RefKind.PotionSlot)
                    {
                        candidates.Add(default);
                        continue;
                    }
                    Player owner = a.Source.PotionOwner;
                    int slot = a.Source.Index;
                    PotionModel? pot = (slot >= 0 && slot < owner.PotionSlots.Count) ? owner.PotionSlots[slot] : null;
                    bool isCreature = a.Target.Kind == RefKind.Creature;
                    bool isSelf = isCreature && ReferenceEquals(a.Target.Creature, owner.Creature);
                    uint? combatId = isCreature ? a.Target.Creature.CombatId : null;
                    candidates.Add(new PotionActionCandidate(
                        IsUsePotion: true,
                        Slot: slot,
                        PotionId: pot?.Id.Entry,
                        TargetIsNone: a.Target.IsNone,
                        TargetIsCreature: isCreature,
                        TargetIsSelf: isSelf,
                        TargetCombatId: combatId));
                }
                return UsePotionActionMapper.TryMapUsePotionPure(
                    plan.PotionId,
                    plan.PotionSlot,
                    plan.TargetCombatId,
                    candidates,
                    out matchedIndex,
                    out reason);
            }

            default:
                reason = $"unknown_kind:{plan.Kind}";
                return false;
        }
    }

    private static bool TargetMatches(uint? targetCombatId, GameRef liveTarget)
    {
        if (!targetCombatId.HasValue)
            return liveTarget.IsNone;
        if (liveTarget.Kind != RefKind.Creature)
            return false;
        return liveTarget.Creature.CombatId == targetCombatId.Value;
    }

    private void RebuildPlanPreview(Decision decision)
    {
        if (_cachedActions == null || _cachedCursor >= _cachedActions.Count)
        {
            _planSummaryLine = "";
            _upcomingSteps = Array.Empty<string>();
            return;
        }

        // 收集当前战斗的本地化中文名（卡牌 / 药水 / 敌方目标），并兜底查询 ModelDb
        Dictionary<string, string> cardNames = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, string> potionNames = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<uint, string> enemyNames = new Dictionary<uint, string>();

        void RegisterCard(CardModel? c)
        {
            if (c?.Id?.Entry is { Length: > 0 } id && !cardNames.ContainsKey(id))
            {
                string title = c.Title;
                if (!string.IsNullOrWhiteSpace(title))
                {
                    cardNames[id] = title;
                }
            }
        }

        for (int i = 0; i < decision.Actions.Count; i++)
        {
            LegalAction la = decision.Actions[i];
            if (la.Source.Kind == RefKind.Card)
            {
                RegisterCard(la.Source.Card);
            }
            else if (la.Source.Kind == RefKind.PotionSlot)
            {
                Player owner = la.Source.PotionOwner;
                int slot = la.Source.Index;
                if (slot >= 0 && slot < owner.PotionSlots.Count && owner.PotionSlots[slot] is PotionModel pm && pm.Id?.Entry is { Length: > 0 } pid)
                {
                    string pt = SafeLocText(pm.Title, pid);
                    if (!potionNames.ContainsKey(pid)) potionNames[pid] = pt;
                }
            }
            if (la.Target.Kind == RefKind.Creature && la.Target.Creature is { } cr && cr.CombatId.HasValue && !enemyNames.ContainsKey(cr.CombatId.Value))
            {
                string nm = cr.Name;
                if (!string.IsNullOrWhiteSpace(nm)) enemyNames[cr.CombatId.Value] = nm;
            }
        }

        RunState? run = decision.Episode?.Run ?? RunManager.Instance?.DebugOnlyGetState();
        Player? me = run != null && run.Players.Count > 0 ? run.Players[0] : null;
        if (me?.PlayerCombatState is { } pcs)
        {
            foreach (CardModel c in pcs.AllCards)
            {
                RegisterCard(c);
            }
        }
        if (me != null)
        {
            foreach (PotionModel? pm in me.PotionSlots)
            {
                if (pm?.Id?.Entry is { Length: > 0 } pid && !potionNames.ContainsKey(pid))
                {
                    potionNames[pid] = SafeLocText(pm.Title, pid);
                }
            }
        }
        if (decision.Context is CombatContext cc && cc.State != null)
        {
            foreach (var enemy in cc.State.Enemies)
            {
                if (enemy.CombatId.HasValue && !enemyNames.ContainsKey(enemy.CombatId.Value) && !string.IsNullOrWhiteSpace(enemy.Name))
                {
                    enemyNames[enemy.CombatId.Value] = enemy.Name;
                }
            }
        }

        string ResolveCardName(string? cardId, int upgradeLevel)
        {
            string id = cardId ?? "";
            string baseName = id;
            if (cardNames.TryGetValue(id, out string? found))
            {
                baseName = found;
            }
            else if (!string.IsNullOrEmpty(id))
            {
                try
                {
                    foreach (CardModel cm in ModelDb.AllCards)
                    {
                        if (string.Equals(cm.Id.Entry, id, StringComparison.Ordinal))
                        {
                            if (!string.IsNullOrWhiteSpace(cm.Title))
                            {
                                baseName = cm.Title;
                                cardNames[id] = baseName;
                            }
                            break;
                        }
                    }
                }
                catch { }
            }
            if (upgradeLevel > 0 && !baseName.EndsWith("+", StringComparison.Ordinal))
            {
                return upgradeLevel == 1 ? baseName + "+" : $"{baseName}+{upgradeLevel}";
            }
            return baseName;
        }

        string ResolvePotionName(string? potionId, int slot)
        {
            string id = potionId ?? "";
            if (potionNames.TryGetValue(id, out string? found))
            {
                return found;
            }
            if (!string.IsNullOrEmpty(id))
            {
                try
                {
                    foreach (PotionModel pm in ModelDb.AllPotions)
                    {
                        if (string.Equals(pm.Id.Entry, id, StringComparison.Ordinal))
                        {
                            string t = SafeLocText(pm.Title, id);
                            potionNames[id] = t;
                            return t;
                        }
                    }
                }
                catch { }
            }
            return !string.IsNullOrEmpty(id) ? id : $"#{slot}";
        }

        List<string> steps = new List<string>(6);
        int limit = Math.Min(_cachedActions.Count, _cachedCursor + 5);
        for (int i = _cachedCursor; i < limit; i++)
        {
            PlanAction a = _cachedActions[i];
            string desc = a.Kind switch
            {
                PlanActionKind.EndTurn => Labels.Chinese ? "结束回合" : "End Turn",
                PlanActionKind.UsePotion => (Labels.Chinese ? "药水:" : "Potion:") + ResolvePotionName(a.PotionId, a.PotionSlot),
                PlanActionKind.PlayCard => ResolveCardName(a.CardId, a.CardUpgradeLevel),
                _ => a.Kind.ToString(),
            };
            if (a.TargetCombatId.HasValue && enemyNames.TryGetValue(a.TargetCombatId.Value, out string? targetName) && !string.IsNullOrWhiteSpace(targetName))
            {
                desc += "→" + targetName;
            }
            IReadOnlyList<PlanCardChoice> choices = a.GetActionChoicesInExecutionOrder();
            if (choices.Count > 0)
            {
                List<string> picks = new List<string>(choices.Count);
                for (int c = 0; c < choices.Count; c++)
                {
                    if (choices[c].Cards.Count > 0)
                    {
                        PlanCardToken tok = choices[c].Cards[0];
                        picks.Add(ResolveCardName(tok.CardId, tok.UpgradeLevel));
                    }
                }
                if (picks.Count > 0)
                {
                    desc += $"[{string.Join(",", picks)}]";
                }
            }
            steps.Add(desc);
        }

        _upcomingSteps = steps;
        _planSummaryLine = string.Join(" → ", steps);
    }

    private static string SafeLocText(MegaCrit.Sts2.Core.Localization.LocString? loc, string fallback)
    {
        try
        {
            string? s = loc?.GetFormattedText();
            return string.IsNullOrWhiteSpace(s) ? fallback : s;
        }
        catch
        {
            return fallback;
        }
    }
}

/// <summary>
/// 异步求解取消与陈旧结果丢弃调度器（纯 CPU 无 Godot/游戏依赖，专供单元测试覆盖异步取消与 Fail-Closed 状态机）。
/// </summary>
public sealed class AsyncSolveCoordinator<TRequest, TResult> : IDisposable
{
    private readonly object _sync = new object();
    private CancellationTokenSource? _activeCts;
    private long _generation;
    private long _completedGeneration = -1;
    private TResult? _completedResult;
    private bool _hasCompleted;
    private string _fallbackReason = "";

    public long ActiveGeneration
    {
        get { lock (_sync) return _generation; }
    }

    public string FallbackReason
    {
        get { lock (_sync) return _fallbackReason; }
    }

    public long Start(TRequest request, Func<TRequest, CancellationToken, TResult> worker)
    {
        CancelCurrent();
        CancellationTokenSource cts = new CancellationTokenSource();
        long gen;
        lock (_sync)
        {
            _activeCts = cts;
            gen = ++_generation;
            _hasCompleted = false;
            _completedResult = default;
            _fallbackReason = "";
        }

        CancellationToken token = cts.Token;
        _ = Task.Run(() =>
        {
            try
            {
                TResult res = worker(request, token);
                if (token.IsCancellationRequested)
                {
                    return;
                }
                lock (_sync)
                {
                    if (gen == _generation)
                    {
                        _completedGeneration = gen;
                        _completedResult = res;
                        _hasCompleted = true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 被新回合或离开战斗取消，静默丢弃
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (gen == _generation)
                    {
                        _fallbackReason = $"{ex.GetType().Name}: {ex.Message}";
                    }
                }
            }
        }, token);
        return gen;
    }

    public void CancelCurrent()
    {
        CancellationTokenSource? old;
        lock (_sync)
        {
            old = _activeCts;
            _activeCts = null;
            _generation++;
            _hasCompleted = false;
            _completedResult = default;
        }
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    public bool TryTakeCompleted(out TResult? result)
    {
        lock (_sync)
        {
            if (!_hasCompleted || _completedGeneration != _generation)
            {
                result = default;
                return false;
            }
            result = _completedResult;
            _hasCompleted = false;
            return true;
        }
    }

    public void Dispose() => CancelCurrent();
}
