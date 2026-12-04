using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace SpireAdvisorHybrid.Hybrid;

/// <summary>运行时多 Mod 冲突互检后的处置策略。</summary>
public enum ConflictDisposition
{
    /// <summary>无冲突，全功能正常运行。</summary>
    Clean = 0,

    /// <summary>检测到原版 CombatSolver 已加载：战外与战斗只读建议照常运行，但强制锁死战斗自动出牌防止抢手牌。</summary>
    CombatAutoPlayLocked = 1,

    /// <summary>检测到原版 SpireAdvisor 已加载：自动进入静默让权模式，严禁注册 Harmony 补丁与双叠层。</summary>
    SafeDisabled = 2,
}

/// <summary>运行时冲突互检结果快照。</summary>
public sealed class ModConflictReport
{
    public ConflictDisposition Disposition { get; init; }
    public bool HasOriginalSpireAdvisor { get; init; }
    public bool HasOriginalCombatSolver { get; init; }
    public bool CombatAutoPlayLocked => Disposition != ConflictDisposition.Clean;
    public bool ShouldDisableSelf => Disposition == ConflictDisposition.SafeDisabled;
    public string[] DetectedAssemblies { get; init; } = Array.Empty<string>();
    public string MessageZh { get; init; } = "";
    public string MessageEn { get; init; } = "";
}

/// <summary>
/// 运行时多 Mod 互检与自动让权护栏：
/// 1. 检测到原版 SpireAdvisor 同时加载 -> Safe-Disabled 静默模式（零补丁、零双叠层、零后端争抢）；
/// 2. 检测到原版 CombatSolver 同时加载 -> 战外与战斗只读建议零冲突继续，强制锁死战斗自动出牌避免抢手牌。
/// </summary>
public static class ModConflictGuard
{
    public const string SelfAssemblyPrefix = "SpireAdvisorHybrid";

    public static ModConflictReport InspectLoadedAssemblies()
    {
        Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
        List<string> names = new List<string>(loaded.Length);
        for (int i = 0; i < loaded.Length; i++)
        {
            string? n = loaded[i].GetName().Name;
            if (!string.IsNullOrWhiteSpace(n))
            {
                names.Add(n);
            }
        }
        return Evaluate(names);
    }

    /// <summary>纯函数评估入口（供零游戏引擎单元测试直接覆盖所有互检分支）。</summary>
    public static ModConflictReport Evaluate(IEnumerable<string> assemblyNames)
    {
        bool hasSpireAdvisor = false;
        bool hasCombatSolver = false;
        List<string> detected = new List<string>();

        foreach (string raw in assemblyNames)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            string name = raw.Trim();
            if (name.StartsWith(SelfAssemblyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, "SpireAdvisor", StringComparison.OrdinalIgnoreCase))
            {
                hasSpireAdvisor = true;
                detected.Add(name);
            }
            else if (string.Equals(name, "CombatSolver", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "STS2-CombatSolver", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "STS2.CombatSolver", StringComparison.OrdinalIgnoreCase))
            {
                hasCombatSolver = true;
                detected.Add(name);
            }
        }

        if (hasSpireAdvisor)
        {
            return new ModConflictReport
            {
                Disposition = ConflictDisposition.SafeDisabled,
                HasOriginalSpireAdvisor = true,
                HasOriginalCombatSolver = hasCombatSolver,
                DetectedAssemblies = detected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                MessageZh = "检测到原版 SpireAdvisor 同时启用，SpireAdvisorHybrid 已自动进入静默让权模式，请在 Mod 管理器关闭其中之一",
                MessageEn = "Original SpireAdvisor detected; SpireAdvisorHybrid entered Safe-Disabled mode. Disable one of them in Mod Manager.",
            };
        }

        if (hasCombatSolver)
        {
            return new ModConflictReport
            {
                Disposition = ConflictDisposition.CombatAutoPlayLocked,
                HasOriginalSpireAdvisor = false,
                HasOriginalCombatSolver = true,
                DetectedAssemblies = detected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                MessageZh = "检测到原版 CombatSolver 同时启用：已自动锁定内嵌求解器的战斗自动出牌，避免与原版抢手牌",
                MessageEn = "Original CombatSolver detected: embedded solver combat auto-play is locked OFF to prevent hand contention.",
            };
        }

        return new ModConflictReport
        {
            Disposition = ConflictDisposition.Clean,
            HasOriginalSpireAdvisor = false,
            HasOriginalCombatSolver = false,
            DetectedAssemblies = Array.Empty<string>(),
            MessageZh = "",
            MessageEn = "",
        };
    }
}
