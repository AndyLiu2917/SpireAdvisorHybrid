using System;
using SpireAdvisorHybrid.Vendor.CombatSolver.HotKernel;

namespace SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;

/// <summary>
/// 严格公平口径（Fair Mode）隔离变换器（移植自 012-FIX01）：
/// 1. 使用公开确定性种子重写全部 10 条 HotRng 状态，彻底切断对实机隐藏 RNG 的访问；
/// 2. 按五段公开知识 [Top | TopUnordered | Unknown | BottomUnordered | Bottom]
///    保留 Top / Bottom 已知精确顺序，对其余隐藏区间做确定性 Fisher-Yates 重洗。
/// </summary>
internal static class FairRootIsolator
{
    public static void Apply(ref CombatHotState hot, DrawPileKnowledgeCounts knowledge, ulong fairSeed)
    {
        ResetAllRngStreams(ref hot, fairSeed);

        int drawCount = hot.DrawCount;
        if (drawCount <= 1)
            return;

        int topExact = 0;
        int topUnordered = 0;
        int bottomUnordered = 0;
        int bottomExact = 0;

        if (knowledge.TotalKnown <= drawCount)
        {
            topExact = knowledge.TopExact;
            topUnordered = knowledge.TopUnordered;
            bottomUnordered = knowledge.BottomUnordered;
            bottomExact = knowledge.BottomExact;
        }

        ShuffleHiddenDrawSegments(
            ref hot,
            topExact,
            topUnordered,
            bottomUnordered,
            bottomExact,
            fairSeed ^ 0x9E3779B97F4A7C15UL);
    }

    public static void ResetAllRngStreams(ref CombatHotState hot, ulong fairSeed)
    {
        ulong mixer = fairSeed == 0 ? 0xD1B54A32D192ED03UL : fairSeed;
        for (int i = 0; i < HotLimits.MaxRngStreams; i++)
        {
            ulong streamSeed = HotRng.Splitmix64(ref mixer) ^ ((ulong)(i + 1) * 0x9E3779B97F4A7C15UL);
            hot.Rng[i] = HotRng.CreateFromSeed(streamSeed);
        }
    }

    public static void ShuffleHiddenDrawSegments(
        ref CombatHotState hot,
        int topExact,
        int topUnordered,
        int bottomUnordered,
        int bottomExact,
        ulong shuffleSeed)
    {
        int drawStart = hot.DrawStart;
        int drawCount = hot.DrawCount;
        if (drawCount <= 1)
            return;

        topExact = Math.Clamp(topExact, 0, drawCount);
        bottomExact = Math.Clamp(bottomExact, 0, drawCount - topExact);
        topUnordered = Math.Clamp(topUnordered, 0, drawCount - topExact - bottomExact);
        bottomUnordered = Math.Clamp(bottomUnordered, 0, drawCount - topExact - bottomExact - topUnordered);

        int unknownStart = topExact + topUnordered;
        int bottomUnorderedStart = drawCount - bottomExact - bottomUnordered;
        int unknownCount = bottomUnorderedStart - unknownStart;

        HotRngState rng = HotRng.CreateFromSeed(shuffleSeed == 0 ? 0x243F6A8885A308D3UL : shuffleSeed);

        if (topUnordered > 1)
            FisherYatesSlice(ref hot, drawStart + topExact, topUnordered, ref rng);
        if (unknownCount > 1)
            FisherYatesSlice(ref hot, drawStart + unknownStart, unknownCount, ref rng);
        if (bottomUnordered > 1)
            FisherYatesSlice(ref hot, drawStart + bottomUnorderedStart, bottomUnordered, ref rng);
    }

    private static void FisherYatesSlice(ref CombatHotState hot, int startIndex, int count, ref HotRngState rng)
    {
        for (int i = count - 1; i > 0; i--)
        {
            int j = HotRng.NextInt(ref rng, i + 1);
            if (i == j)
                continue;
            int idxA = startIndex + i;
            int idxB = startIndex + j;
            HotCard tmp = hot.Cards[idxA];
            hot.Cards[idxA] = hot.Cards[idxB];
            hot.Cards[idxB] = tmp;
        }
    }

    public static ulong ComputePublicSeed(string? episodeSeed, int floor, int turn, int decisionIndex)
    {
        ulong h = 14695981039346656037UL;
        if (!string.IsNullOrEmpty(episodeSeed))
        {
            for (int i = 0; i < episodeSeed.Length; i++)
            {
                h ^= episodeSeed[i];
                h *= 1099511628211UL;
            }
        }
        h ^= (ulong)(uint)floor;
        h *= 1099511628211UL;
        h ^= (ulong)(uint)turn;
        h *= 1099511628211UL;
        h ^= (ulong)(uint)decisionIndex;
        h *= 1099511628211UL;
        return HotRng.Splitmix64(ref h);
    }
}
