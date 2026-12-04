using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace SpireAdvisorHybrid.Vendor.CombatSolver;

/// <summary>无头求解器药水全局策略（对应原版 SolverSettings.cs）。</summary>
internal enum SolverPotionPolicy
{
    Disabled,
    Smart,
    RequireAtLeastOne,
}

/// <summary>无头求解器 Boss 战血量策略（对应原版 SolverSettings.cs）。</summary>
internal enum BossHpStrategy
{
    ProgressionFirst,
    MinimizeHpLoss,
}

/// <summary>无头进度状态占位，不涉及任何 UI 渲染节流。</summary>
internal sealed class SearchProgressDisplayState(long startedAtTick)
{
    public SearchProgressDisplayState() : this(Environment.TickCount64)
    {
    }

    public long StartedAtTick { get; private set; } = startedAtTick;
    public long LastRenderAtTick { get; private set; } = startedAtTick;
    public SolverProgress? RenderedProgress { get; private set; }

    public void Restart(long nowTick)
    {
        StartedAtTick = nowTick;
        LastRenderAtTick = nowTick;
        RenderedProgress = null;
    }

    public bool TryCreate(SolverProgress? progress, long nowTick, out SolverProgress displayProgress)
    {
        displayProgress = progress!;
        return false;
    }
}

/// <summary>无头空日志与模组标识占位（仅服务于内部诊断与异常归属判定）。</summary>
internal static class Entry
{
    public const string ModId = "spire_advisor_hybrid";
    public static HeadlessNullLogger Logger { get; } = new();
}

internal sealed class HeadlessNullLogger
{
    public void Info(string message) { }
    public void Debug(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
    public void Error(string message, Exception? error) { }
}

/// <summary>结束回合即时风险投影（纯数据 DTO，对应原版 LiveEndTurnRiskEvaluator.cs）。</summary>
internal readonly record struct LiveEndTurnRiskProjection(
    int HpBefore,
    int HpAfter,
    int HpLost,
    bool PlayerDead,
    string MonsterMoves)
{
    public int DeathSaveUseCount { get; init; }
    public int DeathSaveHpRestored { get; init; }
    public bool UsedDeathSave => DeathSaveUseCount > 0;
}

/// <summary>
/// 无头轻量显示名提供器：直接返回稳定字符串 ID（CardId / MonsterId / PotionId / RelicId），
/// 零 Godot、零 UI 节点、零本地化表依赖。
/// </summary>
internal sealed class SolverDisplayNames
{
    public static SolverDisplayNames Empty { get; } = new();

    public static SolverDisplayNames Capture(CombatState state) => Empty;

    public string Card(string cardId, int upgradeLevel = 0)
        => upgradeLevel > 0 ? $"{cardId}+{upgradeLevel}" : (cardId ?? string.Empty);

    public string Monster(string monsterId) => monsterId ?? string.Empty;

    public string Potion(string potionId) => potionId ?? string.Empty;

    public string Relic(string relicId) => relicId ?? string.Empty;

    public string Creature(Creature? creature)
    {
        if (creature == null)
            return string.Empty;
        string? entry = creature.Monster?.Id.Entry;
        if (!string.IsNullOrEmpty(entry))
            return entry;
        return $"Creature#{creature.CombatId}";
    }
}
