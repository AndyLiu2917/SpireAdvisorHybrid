using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using SpireAdvisorHybrid.Vendor.CombatSolver;
using SpireAdvisorHybrid.Vendor.CombatSolver.Engine.Common;
using SpireAdvisorHybrid.Vendor.CombatSolver.HotKernel;
using SpireAdvisorHybrid.Vendor.CombatSolver.HotSearch;

namespace SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;

/// <summary>主线程只读快照打包结果，供后台线程纯 CPU 异步求解（绝不接触实机 CombatState / Rng）。</summary>
internal sealed class LiveSolveRequest
{
    internal CombatRootSnapshot Root { get; init; } = null!;
    internal BattleDamageSnapshot Damage { get; init; } = default;
    internal SearchPolicySnapshot Policy { get; init; } = null!;
    public required int TurnNumber { get; init; }
    public required int Floor { get; init; }
    public required RoomType? RoomType { get; init; }
    public required HybridInfoMode InfoMode { get; init; }
    public required HybridPotionPolicyMode PotionPolicyMode { get; init; }
    public required HybridSearchMode SearchMode { get; init; }
    public required double CaptureMs { get; init; }
    public required int BudgetMs { get; init; }
}

/// <summary>后台异步求解结果（含完整路线、预计掉血、耗时及 Fail-Closed 失败归因）。</summary>
internal sealed class LiveSolveOutcome
{
    public bool Succeeded { get; init; }
    public bool Cancelled { get; init; }
    internal IReadOnlyList<PlanAction> Actions { get; init; } = Array.Empty<PlanAction>();
    public int TurnNumber { get; init; }
    public int ProjectedHpLoss { get; init; }
    public bool PlayerDead { get; init; }
    public bool CombatWon { get; init; }
    public long ExpandedNodes { get; init; }
    public HybridSearchMode SearchMode { get; init; }
    public double CaptureMs { get; init; }
    public double SolveMs { get; init; }
    public string FailKind { get; init; } = "";
    public string FailReason { get; init; } = "";
}

/// <summary>
/// 实机主线程快照 + 后台纯 CPU 异步求解桥接器。
/// - CaptureSnapshot 必须在主线程调用，实测 &lt;2ms，100% 不污染主线 CombatState 与 Rng；
/// - SolveSnapshot 在后台线程执行，支持 CancellationToken 随时取消。
/// </summary>
internal static class LiveCombatSolverBridge
{
    public static bool ShouldRouteToSolver(HybridRouteMode mode, RoomType? roomType) => mode switch
    {
        HybridRouteMode.Off => false,
        HybridRouteMode.All => true,
        HybridRouteMode.NormalElite => roomType is RoomType.Monster or RoomType.Elite,
        _ => false,
    };

    public static string ChoiceCardKey(CardModel card) => CardChoiceSupport.ChoiceCardKey(card);

    /// <summary>
    /// 必须在主线程调用：只读捕获实机战斗快照并构造不可变求解请求。
    /// 若遇到未支持机制，直接抛出 PredictionUnsupportedException / IncompatibleGameplayModException 供上层 Fail-Closed。
    /// </summary>
    public static LiveSolveRequest CaptureSnapshot(
        CombatState state,
        RoomType? roomType,
        LiveSolverOptions options,
        DrawPileKnowledgeCounts drawKnowledge,
        string? runSeed,
        int decisionCounter)
    {
        Stopwatch sw = Stopwatch.StartNew();

        Player? player = LocalContext.GetMe(state);
        int currentTurn = player?.PlayerCombatState?.TurnNumber ?? state.RoundNumber;
        int floor = state.RunState.TotalFloor;

        HotRootBundle rawBundle = HotRootBuilder.BuildFromLive(state);
        HotRootBundle effectiveBundle = rawBundle;

        if (options.InfoMode == HybridInfoMode.Fair)
        {
            CombatHotState isolated = rawBundle.RootState;
            ulong fairSeed = FairRootIsolator.ComputePublicSeed(runSeed, floor, currentTurn, decisionCounter);
            FairRootIsolator.Apply(ref isolated, drawKnowledge, fairSeed);
            effectiveBundle = rawBundle with { RootState = isolated };
        }

        var (potionPolicy, potionStrategy, thresholds) =
            PotionPolicyFactory.BuildFromCombat(state, roomType, options.PotionPolicyMode);

        CombatHotState rootStateCopy = effectiveBundle.RootState;
        ContinuationStamp rootStamp = ContinuationStamp.CaptureFromHot(
            in rootStateCopy,
            effectiveBundle.RootCold,
            effectiveBundle.Rules);

        sw.Stop();
        double captureMs = sw.Elapsed.TotalMilliseconds;

        CapturedHotRoot prebuilt = new(effectiveBundle, rootStamp, captureMs);
        CombatRootSnapshot root = CombatRootSnapshot.Capture(
            state,
            predictPotionReward: false,
            potionThresholds: thresholds,
            prebuiltRoot: prebuilt);

        BattleDamageSnapshot damage = BattleDamageTracker.Observe(state);
        SearchPolicySnapshot policy = BuildSearchPolicy(state, roomType, options, potionPolicy, potionStrategy, out int budgetMs);

        return new LiveSolveRequest
        {
            Root = root,
            Damage = damage,
            Policy = policy,
            TurnNumber = currentTurn,
            Floor = floor,
            RoomType = roomType,
            InfoMode = options.InfoMode,
            PotionPolicyMode = options.PotionPolicyMode,
            SearchMode = options.SearchMode,
            CaptureMs = captureMs,
            BudgetMs = budgetMs,
        };
    }

    /// <summary>在后台线程纯 CPU 执行束搜索求解（绝不触碰 Godot 或实机 CombatState）。</summary>
    public static LiveSolveOutcome SolveSnapshot(LiveSolveRequest request, CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            ct.ThrowIfCancellationRequested();

            using CancellationTokenSource hardTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hardTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(request.BudgetMs + 800));

            SolverResult result = request.SearchMode == HybridSearchMode.Portfolio
                ? HotSearchCoordinator.Solve(
                    request.Root,
                    SolverDisplayNames.Empty,
                    request.Damage,
                    request.Policy,
                    hardTimeoutCts.Token)
                : HotSearchCoordinator.SolveSingleBeam(
                    request.Root,
                    SolverDisplayNames.Empty,
                    request.Damage,
                    request.Policy,
                    hardTimeoutCts.Token);

            sw.Stop();

            if (ct.IsCancellationRequested)
            {
                return new LiveSolveOutcome
                {
                    Succeeded = false,
                    Cancelled = true,
                    TurnNumber = request.TurnNumber,
                    CaptureMs = request.CaptureMs,
                    SolveMs = sw.Elapsed.TotalMilliseconds,
                    FailKind = "cancelled",
                    FailReason = "superseded",
                };
            }

            IReadOnlyList<PlanAction>? actions = result.BestNode?.Actions;
            if (actions == null || actions.Count == 0)
            {
                bool isTimeout = result.StopReason == SearchStopReason.TimeLimit
                    || result.RequestBudget?.LimitReason == SearchBoundaryReason.TimeLimit;
                return new LiveSolveOutcome
                {
                    Succeeded = false,
                    TurnNumber = request.TurnNumber,
                    CaptureMs = request.CaptureMs,
                    SolveMs = sw.Elapsed.TotalMilliseconds,
                    FailKind = isTimeout ? "timeout" : "empty_plan",
                    FailReason = isTimeout
                        ? $"time_limit({sw.Elapsed.TotalMilliseconds:F0}ms)"
                        : $"empty_plan({result.StopReason})",
                };
            }

            int hpLoss = Math.Max(0, result.Snapshot.CumulativePlayerHpLost);
            long expanded = result.TotalExpandedNodes > 0 ? result.TotalExpandedNodes : result.ExpandedNodes;
            return new LiveSolveOutcome
            {
                Succeeded = true,
                Actions = actions,
                TurnNumber = request.TurnNumber,
                ProjectedHpLoss = hpLoss,
                PlayerDead = result.Snapshot.PlayerDead,
                CombatWon = result.Snapshot.AllEnemiesDead && !result.Snapshot.PlayerDead,
                ExpandedNodes = expanded,
                SearchMode = request.SearchMode,
                CaptureMs = request.CaptureMs,
                SolveMs = sw.Elapsed.TotalMilliseconds,
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (ct.IsCancellationRequested)
            {
                return new LiveSolveOutcome
                {
                    Succeeded = false,
                    Cancelled = true,
                    TurnNumber = request.TurnNumber,
                    CaptureMs = request.CaptureMs,
                    SolveMs = sw.Elapsed.TotalMilliseconds,
                    FailKind = "cancelled",
                    FailReason = "cancelled",
                };
            }
            return new LiveSolveOutcome
            {
                Succeeded = false,
                TurnNumber = request.TurnNumber,
                CaptureMs = request.CaptureMs,
                SolveMs = sw.Elapsed.TotalMilliseconds,
                FailKind = "timeout",
                FailReason = $"hard_timeout({sw.Elapsed.TotalMilliseconds:F0}ms)",
            };
        }
        catch (PredictionUnsupportedException ex)
        {
            sw.Stop();
            return new LiveSolveOutcome
            {
                Succeeded = false,
                TurnNumber = request.TurnNumber,
                CaptureMs = request.CaptureMs,
                SolveMs = sw.Elapsed.TotalMilliseconds,
                FailKind = "unsupported",
                FailReason = ex.Message,
            };
        }
        catch (IncompatibleGameplayModException ex)
        {
            sw.Stop();
            return new LiveSolveOutcome
            {
                Succeeded = false,
                TurnNumber = request.TurnNumber,
                CaptureMs = request.CaptureMs,
                SolveMs = sw.Elapsed.TotalMilliseconds,
                FailKind = "incompatible_mod",
                FailReason = ex.Message,
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new LiveSolveOutcome
            {
                Succeeded = false,
                TurnNumber = request.TurnNumber,
                CaptureMs = request.CaptureMs,
                SolveMs = sw.Elapsed.TotalMilliseconds,
                FailKind = "exception",
                FailReason = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    private static SearchPolicySnapshot BuildSearchPolicy(
        CombatState state,
        RoomType? roomType,
        LiveSolverOptions options,
        SolverPotionPolicy potionPolicy,
        PotionStrategySnapshot potionStrategy,
        out int budgetMs)
    {
        bool portfolio = options.SearchMode == HybridSearchMode.Portfolio;
        budgetMs = roomType switch
        {
            RoomType.Boss => Math.Clamp(options.BossBudgetMs, 100, 30_000),
            RoomType.Elite => Math.Clamp(options.EliteBudgetMs, 100, 30_000),
            _ => Math.Clamp(options.MonsterBudgetMs, 100, 30_000),
        };
        int beamWidth = portfolio
            ? roomType switch
            {
                RoomType.Boss => Math.Clamp(Math.Max(options.BossBeamWidth, 192), 32, 384),
                RoomType.Elite => Math.Clamp(Math.Max(options.EliteBeamWidth, 128), 32, 384),
                _ => Math.Clamp(Math.Max(options.MonsterBeamWidth, 96), 32, 384),
            }
            : roomType switch
            {
                RoomType.Boss => Math.Clamp(options.BossBeamWidth, 16, 256),
                RoomType.Elite => Math.Clamp(options.EliteBeamWidth, 16, 256),
                _ => Math.Clamp(options.MonsterBeamWidth, 16, 256),
            };
        int dop = Math.Clamp(options.MaxDegreeOfParallelism, 1, 8);
        int maxNodes = portfolio
            ? Math.Clamp(Math.Max(options.MaxExpandedNodes, 300_000), 10_000, 1_000_000)
            : Math.Clamp(options.MaxExpandedNodes, 2_000, 300_000);

        SolverSearchProfile profile = new(
            BeamWidth: beamWidth,
            MaxExpandedNodes: maxNodes,
            MaxCardBranchesPerNode: portfolio ? 64 : 48,
            MaxPileChoiceBranchesPerAction: portfolio ? 20 : 14,
            MaxHandChoiceBranchesPerAction: portfolio ? 24 : 18,
            SoftTimeBudgetMilliseconds: budgetMs);

        string? encounterId = state.Encounter?.Id.Entry;
        int actIndex = state.RunState.CurrentActIndex;

        return new SearchPolicySnapshot(
            Profile: profile,
            PotionPolicy: potionPolicy,
            PotionStrategy: potionStrategy,
            DetailedDiagnostics: false,
            VerifyIncrementalSearch: false,
            FixedBudget: !portfolio,
            MeasurePhasePerformance: false,
            MaxDegreeOfParallelism: dop,
            BudgetOverrideMilliseconds: budgetMs,
            IncludeTurnSetup: false,
            TheftPolicy: null,
            ActTransitionBossHpStrategy: BossHpStrategy.ProgressionFirst,
            FinalBossHpStrategy: BossHpStrategy.ProgressionFirst,
            AcceptableBattleHpLoss: 0,
            Diagnostics: new SearchDiagnosticsSink(_ => { }, _ => { }))
        {
            PredictPotionReward = false,
            Act3BossStrategy = SearchPolicySnapshot.IsAct3BossEncounter(actIndex, encounterId),
            AdaptiveEscalationEnabled = portfolio,
            EnableAnytimePortfolio = portfolio,
            MaxCombatSolveSeconds = Math.Max(0.5, budgetMs / 1000.0),
            EnableTurnBoundaryRollouts = true,
            StopAtAcceptableBattleHpLoss = true,
            TranspositionEntryLimit = portfolio ? 500_000 : 250_000,
        };
    }
}
