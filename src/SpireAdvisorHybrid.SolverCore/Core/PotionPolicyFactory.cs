using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using SpireAdvisorHybrid.Vendor.CombatSolver;

namespace SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;

/// <summary>
/// 按房间类型与策略模式动态构造内嵌 CombatSolver 的药水策略与省血阈值（移植自 012-FIX01）。
/// protect_nonboss：普通战 30 HP / 精英战 20 HP / Boss 战放开标准 Smart。
/// default_smart：全战默认 Smart。
/// </summary>
internal static class PotionPolicyFactory
{
    public const int MonsterProtectedThresholdHp = 30;
    public const int EliteProtectedThresholdHp = 20;

    public static (SolverPotionPolicy Policy, PotionStrategySnapshot Strategy, PotionHpThresholds Thresholds) BuildFromCombat(
        CombatState state,
        RoomType? roomType,
        HybridPotionPolicyMode mode)
    {
        Player? player = LocalContext.GetMe(state);
        List<(int Slot, string PotionId)> held = new(5);
        if (player != null)
        {
            IReadOnlyList<PotionModel?> slots = player.PotionSlots;
            for (int i = 0; i < slots.Count; i++)
            {
                PotionModel? p = slots[i];
                if (p != null && !string.IsNullOrEmpty(p.Id.Entry))
                    held.Add((i, p.Id.Entry));
            }
        }
        return BuildForPotions(roomType, held, mode);
    }

    public static (SolverPotionPolicy Policy, PotionStrategySnapshot Strategy, PotionHpThresholds Thresholds) BuildForPotions(
        RoomType? roomType,
        IReadOnlyList<(int Slot, string PotionId)> heldPotions,
        HybridPotionPolicyMode mode)
    {
        PotionHpThresholds thresholds = PotionHpThresholds.Default;
        SolverPotionPolicy globalPolicy = SolverPotionPolicy.Smart;
        List<PotionSlotDirective> directives = new(heldPotions.Count);

        int? overrideHp = null;
        if (mode == HybridPotionPolicyMode.ProtectNonBoss)
        {
            if (roomType == RoomType.Monster)
                overrideHp = MonsterProtectedThresholdHp;
            else if (roomType == RoomType.Elite)
                overrideHp = EliteProtectedThresholdHp;
        }

        if (overrideHp.HasValue)
        {
            Dictionary<string, int> map = new(StringComparer.Ordinal);
            for (int i = 0; i < heldPotions.Count; i++)
            {
                string id = heldPotions[i].PotionId;
                if (!string.IsNullOrEmpty(id))
                    map[id] = overrideHp.Value;
                directives.Add(new PotionSlotDirective(heldPotions[i].Slot, id, SolverPotionDirective.Smart));
            }
            thresholds = PotionHpThresholds.FromDictionary(map);
        }
        else
        {
            for (int i = 0; i < heldPotions.Count; i++)
                directives.Add(new PotionSlotDirective(heldPotions[i].Slot, heldPotions[i].PotionId, SolverPotionDirective.Smart));
        }

        PotionStrategySnapshot snapshot = new(globalPolicy, directives)
        {
            Thresholds = thresholds,
        };
        return (globalPolicy, snapshot, thresholds);
    }
}
