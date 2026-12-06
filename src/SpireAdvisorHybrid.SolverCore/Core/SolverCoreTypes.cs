using System;
using System.Collections.Generic;
using SpireAdvisorHybrid.Vendor.CombatSolver;
using SpireAdvisorHybrid.Vendor.CombatSolver.HotKernel;

namespace SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;

/// <summary>混合战斗路由模式。</summary>
internal enum HybridRouteMode
{
    Off = 0,
    NormalElite = 1,
    All = 2,
}

/// <summary>信息口径模式（Oracle 实机等效 / Fair 公平去天眼）。</summary>
internal enum HybridInfoMode
{
    Oracle = 0,
    Fair = 1,
}

/// <summary>按房型动态药水策略预设。</summary>
internal enum HybridPotionPolicyMode
{
    ProtectNonBoss = 0,
    DefaultSmart = 1,
}

/// <summary>求解搜索模式：SingleBeam=极速单束，Portfolio=原版满血多路组合深搜（Anytime Portfolio + 自适应加宽 + LNS）。</summary>
internal enum HybridSearchMode
{
    SingleBeam = 0,
    Portfolio = 1,
}

/// <summary>抽牌堆五段公开知识计数（供 Fair 模式在不依赖 SpireHost.Driver 的情况下复用）。</summary>
internal readonly record struct DrawPileKnowledgeCounts(
    int TopExact,
    int TopUnordered,
    int BottomUnordered,
    int BottomExact)
{
    public static DrawPileKnowledgeCounts Empty => default;

    public int TotalKnown => TopExact + TopUnordered + BottomUnordered + BottomExact;
}

/// <summary>实机求解器配置参数。</summary>
internal sealed class LiveSolverOptions
{
    public HybridRouteMode RouteMode { get; init; } = HybridRouteMode.All;
    public HybridInfoMode InfoMode { get; init; } = HybridInfoMode.Oracle;
    public HybridPotionPolicyMode PotionPolicyMode { get; init; } = HybridPotionPolicyMode.ProtectNonBoss;
    public HybridSearchMode SearchMode { get; init; } = HybridSearchMode.Portfolio;

    /// <summary>实机按房型软时间预算（毫秒）：默认普通 1000ms / 精英 2000ms / Boss 3500ms。</summary>
    public int MonsterBudgetMs { get; init; } = 1000;
    public int EliteBudgetMs { get; init; } = 2000;
    public int BossBudgetMs { get; init; } = 3500;

    /// <summary>束搜索宽度与展开节点上限。</summary>
    public int MonsterBeamWidth { get; init; } = 64;
    public int EliteBeamWidth { get; init; } = 96;
    public int BossBeamWidth { get; init; } = 128;
    public int MaxExpandedNodes { get; init; } = 80_000;

    /// <summary>求解并发线程数（默认 2，安全范围 1..4）。</summary>
    public int MaxDegreeOfParallelism { get; init; } = 2;

    public bool IsEnabled => RouteMode != HybridRouteMode.Off;

    public static HybridRouteMode ParseRouteMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "off" or "none" or "false" or "0" => HybridRouteMode.Off,
        "normal_elite" or "normal-elite" or "nonboss" => HybridRouteMode.NormalElite,
        "" or "all" or "full" => HybridRouteMode.All,
        _ => HybridRouteMode.All,
    };

    public static HybridInfoMode ParseInfoMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "fair" => HybridInfoMode.Fair,
        _ => HybridInfoMode.Oracle,
    };

    public static HybridPotionPolicyMode ParsePotionPolicyMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "default_smart" or "default-smart" or "smart" => HybridPotionPolicyMode.DefaultSmart,
        _ => HybridPotionPolicyMode.ProtectNonBoss,
    };

    public static HybridSearchMode ParseSearchMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "single_beam" or "single-beam" or "single" or "fast" => HybridSearchMode.SingleBeam,
        _ => HybridSearchMode.Portfolio,
    };
}

/// <summary>纯值化的药水动作候选，用于零游戏依赖的映射与单测验证。</summary>
internal readonly record struct PotionActionCandidate(
    bool IsUsePotion,
    int Slot,
    string? PotionId,
    bool TargetIsNone,
    bool TargetIsCreature,
    bool TargetIsSelf,
    uint? TargetCombatId);

/// <summary>012-FIX01 药水动作目标精确映射器（支持无目标 / 自身目标 / 敌方精确 CombatId，错目标 Fail-Closed）。</summary>
internal static class UsePotionActionMapper
{
    public static bool PotionTargetMatchesCore(
        uint? planTargetCombatId,
        bool liveTargetIsNone,
        bool liveTargetIsCreature,
        bool liveTargetIsSelf,
        uint? liveTargetCombatId)
    {
        if (!planTargetCombatId.HasValue)
            return liveTargetIsNone || (liveTargetIsCreature && liveTargetIsSelf);

        return liveTargetIsCreature
            && liveTargetCombatId.HasValue
            && liveTargetCombatId.Value == planTargetCombatId.Value;
    }

    public static bool TryMapUsePotionPure(
        string? planPotionId,
        int planPotionSlot,
        uint? planTargetCombatId,
        IReadOnlyList<PotionActionCandidate> actions,
        out int matchedIndex,
        out string reason)
    {
        matchedIndex = -1;
        reason = string.Empty;
        int slotMatch = -1;
        int idMatch = -1;

        for (int i = 0; i < actions.Count; i++)
        {
            PotionActionCandidate a = actions[i];
            if (!a.IsUsePotion)
                continue;
            if (!PotionTargetMatchesCore(planTargetCombatId, a.TargetIsNone, a.TargetIsCreature, a.TargetIsSelf, a.TargetCombatId))
                continue;
            if (string.IsNullOrEmpty(a.PotionId))
                continue;

            if (a.Slot == planPotionSlot && string.Equals(a.PotionId, planPotionId, StringComparison.Ordinal))
            {
                slotMatch = i;
                break;
            }
            if (idMatch < 0 && string.Equals(a.PotionId, planPotionId, StringComparison.Ordinal))
                idMatch = i;
        }

        matchedIndex = slotMatch >= 0 ? slotMatch : idMatch;
        if (matchedIndex >= 0)
            return true;

        reason = $"use_potion_not_found:{planPotionId}#{planPotionSlot}@{planTargetCombatId}";
        return false;
    }
}
