using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Rooms;
using SpireAdvisorHybrid.Hybrid;
using SpireAdvisorHybrid.Vendor.CombatSolver.Bridge;
using SpireAdvisorHybrid.Vendor.CombatSolver;
using SpireAdvisorHybrid.Vendor.CombatSolver.HotKernel;

namespace SpireAdvisorHybrid.Tests;

internal static class Program
{
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (string.Equals(name.Name, "sts2", StringComparison.OrdinalIgnoreCase))
            {
                string pub = Path.Combine(AppContext.BaseDirectory, "sts2.publicized.dll");
                if (File.Exists(pub))
                {
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(pub);
                }
            }
            string gameDataDir = Environment.GetEnvironmentVariable("STS2_GAME_DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory);
            string candidate = Path.Combine(gameDataDir, name.Name + ".dll");
            if (File.Exists(candidate))
            {
                return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
            }
            return null;
        };

        if (args.Length > 0 && string.Equals(args[0], "--audit", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length < 4)
            {
                Console.Error.WriteLine("Usage: --audit <distDir> <prodSpireAdvisorDir> <outJson>");
                return 2;
            }
            return RunBinaryAudit(args[1], args[2], args[3]);
        }

        return RunUnitTests();
    }

    // =========================================================================
    //  纯 CPU 单元测试（6 项：012-FIX01 4 项回归 + ConflictGuard + 异步取消/回退）
    // =========================================================================

    private static int RunUnitTests()
    {
        int passed = 0;
        const int total = 6;
        try
        {
            Test1_FairRootIsolator();
            passed++;
            Console.WriteLine("[PASS 1/6] FairRootIsolator: 公开 Top/Bottom 100% 保留 + 隐藏区重洗守恒 + 10 条 RNG 隔离");

            Test2_CardSelectQueueBridge();
            passed++;
            Console.WriteLine("[PASS 2/6] CardSelectQueueBridge: 单选/多选/嵌套/合并类/Confirm + 异常弹窗 Fail-Closed");

            Test3_PotionPolicyFactory();
            passed++;
            Console.WriteLine("[PASS 3/6] PotionPolicyFactory: Monster=30 / Elite=20 / Boss=Smart 及 default_smart");

            Test4_UsePotionActionMapping();
            passed++;
            Console.WriteLine("[PASS 4/6] UsePotionActionMapping: 无目标/自身目标/敌方精确目标/错目标拒收 Fail-Closed");

            Test5_ModConflictGuard();
            passed++;
            Console.WriteLine("[PASS 5/6] ModConflictGuard: 原版 SpireAdvisor 静默让权 + 原版 CombatSolver 锁死战斗自动出牌 + 独立加载放行");

            Test6_AsyncCancelStaleDiscardAndFailClosed();
            passed++;
            Console.WriteLine("[PASS 6/6] AsyncSolveCoordinator & RouteMode: 后台异步取消/陈旧结果丢弃/异常 Fail-Closed/房型路由");

            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, tests_passed = passed, tests_total = total }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] after {passed}/{total}: {ex}");
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, tests_passed = passed, tests_total = total, error = ex.Message }));
            return 4;
        }
    }

    private static void Test1_FairRootIsolator()
    {
        CombatHotState s1 = default;
        CombatHotState s2 = default;
        s1.HandCount = 2;
        s1.DrawCount = 12;
        s2.HandCount = 2;
        s2.DrawCount = 12;

        for (int i = 0; i < 12; i++)
        {
            HotCard c = default;
            c.CardDefId = (ushort)(100 + i);
            c.CardUid = (ushort)(1000 + i);
            s1.Cards[2 + i] = c;
            s2.Cards[2 + i] = c;
        }
        for (int i = 0; i < 4; i++)
        {
            HotCard tmp = s2.Cards[2 + 2 + i];
            s2.Cards[2 + 2 + i] = s2.Cards[2 + 9 - i];
            s2.Cards[2 + 9 - i] = tmp;
        }
        for (int i = 0; i < HotLimits.MaxRngStreams; i++)
        {
            s1.Rng[i] = HotRng.CreateFromSeed((ulong)(1111 + i));
            s2.Rng[i] = HotRng.CreateFromSeed((ulong)(9999 + i));
        }

        ulong publicSeed = FairRootIsolator.ComputePublicSeed("SEED_FAIR_TEST_015", floor: 3, turn: 2, decisionIndex: 7);
        FairRootIsolator.ResetAllRngStreams(ref s1, publicSeed);
        FairRootIsolator.ResetAllRngStreams(ref s2, publicSeed);

        for (int i = 0; i < HotLimits.MaxRngStreams; i++)
        {
            Assert(s1.Rng[i].S0 == s2.Rng[i].S0 && s1.Rng[i].S1 == s2.Rng[i].S1, $"RNG[{i}] 未确定性隔离");
            HotRngState orig = HotRng.CreateFromSeed((ulong)(1111 + i));
            Assert(s1.Rng[i].S0 != orig.S0, $"RNG[{i}] 仍与主线相同");
        }

        FairRootIsolator.ShuffleHiddenDrawSegments(ref s1, topExact: 2, topUnordered: 0, bottomUnordered: 0, bottomExact: 2, shuffleSeed: publicSeed);
        Assert(s1.Cards[2].CardDefId == 100 && s1.Cards[3].CardDefId == 101, "Top 公开牌顶遭到破坏");
        Assert(s1.Cards[12].CardDefId == 110 && s1.Cards[13].CardDefId == 111, "Bottom 公开牌底遭到破坏");

        HashSet<ushort> hiddenSet = new();
        bool anyMoved = false;
        for (int i = 2; i < 10; i++)
        {
            ushort def = s1.Cards[2 + i].CardDefId;
            hiddenSet.Add(def);
            if (def != (ushort)(100 + i)) anyMoved = true;
        }
        Assert(hiddenSet.Count == 8, "隐藏区洗牌后牌集数量不守恒");
        Assert(anyMoved, "隐藏区 8 张牌洗牌后完全未移动");
    }

    private static void Test2_CardSelectQueueBridge()
    {
        CardSelectQueueBridge bridge = new();
        PlanCardChoice c1 = new(
            PlanChoiceEffect.Exhaust,
            PileType.Hand,
            new[] { new PlanCardToken("STRIKE_IRONCLAD", 0, "k1", 0, 0, "Strike") });
        PlanCardChoice c2 = new(
            PlanChoiceEffect.Discard,
            PileType.Hand,
            new[]
            {
                new PlanCardToken("DEFEND_IRONCLAD", 0, "k2", 0, 0, "Defend"),
                new PlanCardToken("DEFEND_IRONCLAD", 0, "k2", 1, 0, "Defend"),
            });
        bridge.EnqueueRange(new[] { c1, c2 });

        var actions1 = new[]
        {
            new CardSelectActionCandidate(CardSelectActionKind.SelectCard, "BASH", 0, "k0"),
            new CardSelectActionCandidate(CardSelectActionKind.SelectCard, "STRIKE_IRONCLAD", 0, "k1"),
        };
        Assert(bridge.TryMatchAndConsume(actions1, alreadyPickedCount: 0, maxSelect: 1, requireManualConfirmation: false, out int idx1, out _) && idx1 == 1, "单选匹配失败");
        Assert(bridge.PendingChoiceCount == 1, "单选自动完成后未出队");

        var actions2 = new[]
        {
            new CardSelectActionCandidate(CardSelectActionKind.SelectCard, "DEFEND_IRONCLAD", 0, "k2"),
            new CardSelectActionCandidate(CardSelectActionKind.ConfirmSelection, null, 0, null),
        };
        Assert(bridge.TryMatchAndConsume(actions2, 0, 3, false, out int idx2a, out _) && idx2a == 0, "多选第 1 张失败");
        Assert(bridge.TryMatchAndConsume(actions2, 1, 3, false, out int idx2b, out _) && idx2b == 0, "多选第 2 张（合并类）失败");
        Assert(bridge.PendingChoiceCount == 1, "未达 MaxSelect 时过早出队");
        Assert(bridge.TryMatchAndConsume(actions2, 2, 3, false, out int idx2c, out _) && idx2c == 1, "多选 ConfirmSelection 失败");
        Assert(!bridge.HasPending, "Confirm 后队列应为空");

        Assert(!bridge.TryMatchAndConsume(actions1, 0, 1, false, out _, out string rEmpty) && rEmpty == "choice_queue_empty", "空队列未触发 Fail-Closed");

        bridge.EnqueueRange(new[] { c1 });
        var wrongActions = new[] { new CardSelectActionCandidate(CardSelectActionKind.SelectCard, "BASH", 0, "k0") };
        Assert(!bridge.TryMatchAndConsume(wrongActions, 0, 1, false, out _, out string rMiss) && rMiss.StartsWith("token_not_found", StringComparison.Ordinal), "候选缺失未触发 Fail-Closed");
    }

    private static void Test3_PotionPolicyFactory()
    {
        var held = new (int, string)[] { (0, "FIRE_POTION"), (1, "BLOCK_POTION") };

        var (pMon, sMon, tMon) = PotionPolicyFactory.BuildForPotions(RoomType.Monster, held, HybridPotionPolicyMode.ProtectNonBoss);
        Assert(pMon == SolverPotionPolicy.Smart, "Monster 策略应为 Smart+高阈值");
        Assert(tMon.TryGetOverride("FIRE_POTION", out int monHp) && monHp == 30, $"Monster 阈值应为 30，实为 {monHp}");
        Assert(sMon.Thresholds.TryGetOverride("BLOCK_POTION", out int monHp2) && monHp2 == 30, "Monster 第 2 槽阈值应为 30");

        var (_, _, tElite) = PotionPolicyFactory.BuildForPotions(RoomType.Elite, held, HybridPotionPolicyMode.ProtectNonBoss);
        Assert(tElite.TryGetOverride("FIRE_POTION", out int eliteHp) && eliteHp == 20, $"Elite 阈值应为 20，实为 {eliteHp}");

        var (_, _, tBoss) = PotionPolicyFactory.BuildForPotions(RoomType.Boss, held, HybridPotionPolicyMode.ProtectNonBoss);
        Assert(tBoss.IsEmpty, "Boss 战 protect_nonboss 应放开标准 Smart");

        var (_, _, tDefault) = PotionPolicyFactory.BuildForPotions(RoomType.Monster, held, HybridPotionPolicyMode.DefaultSmart);
        Assert(tDefault.IsEmpty, "default_smart 模式不应覆写高阈值");
    }

    private static void Test4_UsePotionActionMapping()
    {
        var actionsNone = new[]
        {
            new PotionActionCandidate(false, -1, null, true, false, false, null),
            new PotionActionCandidate(true, 0, "EXPLOSIVE_AMPOULE", true, false, false, null),
        };
        Assert(UsePotionActionMapper.TryMapUsePotionPure("EXPLOSIVE_AMPOULE", 0, null, actionsNone, out int idx1, out _) && idx1 == 1, "用例 1 失败：非定向药水未匹配 None");

        var actionsSelf = new[]
        {
            new PotionActionCandidate(true, 0, "ATTACK_POTION", false, true, false, 101u),
            new PotionActionCandidate(true, 0, "ATTACK_POTION", false, true, true, 1u),
        };
        Assert(UsePotionActionMapper.TryMapUsePotionPure("ATTACK_POTION", 0, null, actionsSelf, out int idx2, out _) && idx2 == 1, "用例 2 失败：自身药水未匹配自身");

        var actionsEnemy = new[]
        {
            new PotionActionCandidate(true, 1, "FIRE_POTION", true, false, false, null),
            new PotionActionCandidate(true, 1, "FIRE_POTION", false, true, true, 1u),
            new PotionActionCandidate(true, 1, "FIRE_POTION", false, true, false, 201u),
            new PotionActionCandidate(true, 1, "FIRE_POTION", false, true, false, 202u),
        };
        Assert(UsePotionActionMapper.TryMapUsePotionPure("FIRE_POTION", 1, 202u, actionsEnemy, out int idx3, out _) && idx3 == 3, "用例 3 失败：敌方定向药水未精确匹配");

        Assert(!UsePotionActionMapper.TryMapUsePotionPure("FIRE_POTION", 1, 999u, actionsEnemy, out int idx4, out string reason4)
            && idx4 == -1
            && reason4 == "use_potion_not_found:FIRE_POTION#1@999",
            $"用例 4 失败：错目标敌方药水未触发 Fail-Closed（idx={idx4}, reason={reason4}）");
    }

    private static void Test5_ModConflictGuard()
    {
        // 1. 仅加载自身与游戏程序集 -> Clean
        ModConflictReport clean = ModConflictGuard.Evaluate(new[] { "sts2", "GodotSharp", "0Harmony", "SpireAdvisorHybrid", "SpireAdvisorHybrid.SolverCore" });
        Assert(clean.Disposition == ConflictDisposition.Clean && !clean.ShouldDisableSelf && !clean.CombatAutoPlayLocked, "独立加载应为 Clean");

        // 2. 检测到原版 SpireAdvisor -> SafeDisabled 静默让权
        ModConflictReport origAdv = ModConflictGuard.Evaluate(new[] { "sts2", "SpireAdvisor", "SpireAdvisorHybrid" });
        Assert(origAdv.Disposition == ConflictDisposition.SafeDisabled && origAdv.ShouldDisableSelf && origAdv.HasOriginalSpireAdvisor, "检测到原版 SpireAdvisor 必须进入 SafeDisabled");

        // 3. 检测到原版 CombatSolver -> 战外继续、战斗自动出牌锁死
        ModConflictReport origCs = ModConflictGuard.Evaluate(new[] { "sts2", "CombatSolver", "SpireAdvisorHybrid", "SpireAdvisorHybrid.SolverCore" });
        Assert(origCs.Disposition == ConflictDisposition.CombatAutoPlayLocked && !origCs.ShouldDisableSelf && origCs.CombatAutoPlayLocked && origCs.HasOriginalCombatSolver, "检测到原版 CombatSolver 必须锁死战斗自动出牌");

        // 4. 同时检测到原版 SpireAdvisor 与原版 CombatSolver -> SafeDisabled 优先
        ModConflictReport both = ModConflictGuard.Evaluate(new[] { "SpireAdvisor", "CombatSolver", "SpireAdvisorHybrid" });
        Assert(both.Disposition == ConflictDisposition.SafeDisabled && both.HasOriginalSpireAdvisor && both.HasOriginalCombatSolver, "双冲突时应优先 SafeDisabled");
    }

    private static void Test6_AsyncCancelStaleDiscardAndFailClosed()
    {
        // 路由判定检查
        Assert(LiveCombatSolverBridge.ShouldRouteToSolver(HybridRouteMode.All, RoomType.Boss), "all 模式应路由 Boss");
        Assert(LiveCombatSolverBridge.ShouldRouteToSolver(HybridRouteMode.NormalElite, RoomType.Monster), "normal_elite 应路由 Monster");
        Assert(LiveCombatSolverBridge.ShouldRouteToSolver(HybridRouteMode.NormalElite, RoomType.Elite), "normal_elite 应路由 Elite");
        Assert(!LiveCombatSolverBridge.ShouldRouteToSolver(HybridRouteMode.NormalElite, RoomType.Boss), "normal_elite 不应路由 Boss");
        Assert(!LiveCombatSolverBridge.ShouldRouteToSolver(HybridRouteMode.Off, RoomType.Monster), "off 不应路由任何战斗");

        // 异步取消与陈旧结果丢弃检查
        using AsyncSolveCoordinator<int, string> coord = new();
        using ManualResetEventSlim job1Started = new(false);
        bool job1Cancelled = false;

        coord.Start(1, (req, ct) =>
        {
            job1Started.Set();
            try
            {
                Task.Delay(5000, ct).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                job1Cancelled = true;
                throw;
            }
            return "stale-job-1";
        });

        Assert(job1Started.Wait(2000), "后台任务 1 未能按期启动");

        // 立即启动新回合任务 2 -> 必须取消任务 1 并仅交付任务 2 的结果
        coord.Start(2, (req, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return "fresh-job-2";
        });

        string? result = null;
        for (int i = 0; i < 100 && !coord.TryTakeCompleted(out result); i++)
        {
            Thread.Sleep(10);
        }
        Assert(result == "fresh-job-2", $"未收到任务 2 结果，实为: {result}");
        // 等待取消传播
        for (int i = 0; i < 50 && !job1Cancelled; i++) Thread.Sleep(10);
        Assert(job1Cancelled, "旧回合任务 1 未被 CancellationToken 及时取消");

        // 异常 Fail-Closed 检查
        coord.Start(3, (req, ct) => throw new InvalidOperationException("simulated_unsupported_card"));
        for (int i = 0; i < 100 && string.IsNullOrEmpty(coord.FallbackReason); i++)
        {
            Thread.Sleep(10);
        }
        Assert(coord.FallbackReason.Contains("simulated_unsupported_card", StringComparison.Ordinal), $"异常未触发 Fail-Closed 原因记录: {coord.FallbackReason}");
        Assert(!coord.TryTakeCompleted(out _), "异常任务不应产出成功结果");
    }

    // =========================================================================
    //  自动化二进制防冲突静态审计（System.Reflection.Metadata 零加载反射）
    // =========================================================================

    private static int RunBinaryAudit(string distDir, string prodSpireAdvisorDir, string outJsonPath)
    {
        List<object> checks = new();
        bool allPass = true;

        void Record(string id, bool pass, string detail)
        {
            if (!pass) allPass = false;
            checks.Add(new { id, status = pass ? "PASS" : "FAIL", detail });
            Console.WriteLine($"[AUDIT {(pass ? "PASS" : "FAIL")}] {id}: {detail}");
        }

        // 1. 输出目录文件隔离检查：严禁包含 STS2-RitsuLib.dll / CombatSolver.dll / SpireAdvisor.dll
        string[] forbiddenFiles = { "STS2-RitsuLib.dll", "CombatSolver.dll", "SpireAdvisor.dll" };
        string[] actualFiles = Directory.GetFiles(distDir, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .Where(n => n != null)
            .Select(n => n!)
            .ToArray();
        string[] foundForbidden = forbiddenFiles
            .Where(f => actualFiles.Any(a => string.Equals(a, f, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        Record("dist_no_forbidden_dlls", foundForbidden.Length == 0,
            foundForbidden.Length == 0
                ? $"输出目录不含禁止 DLL（顶层文件: {string.Join(", ", actualFiles)}）"
                : $"发现禁止 DLL: {string.Join(", ", foundForbidden)}");

        string mainDll = Path.Combine(distDir, "SpireAdvisorHybrid.dll");
        string coreDll = Path.Combine(distDir, "SpireAdvisorHybrid.SolverCore.dll");
        Record("dist_required_dlls_exist", File.Exists(mainDll) && File.Exists(coreDll),
            $"SpireAdvisorHybrid.dll={File.Exists(mainDll)}, SpireAdvisorHybrid.SolverCore.dll={File.Exists(coreDll)}");

        // 2. 元数据扫描 SpireAdvisorHybrid.SolverCore.dll
        var coreMeta = InspectAssemblyMetadata(coreDll);
        string[] coreCombatSolverPublicTypes = coreMeta.PublicTypes
            .Where(t => t.Equals("CombatSolver", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("CombatSolver.", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Record("solvercore_zero_public_types", coreMeta.PublicTypes.Count == 0,
            $"SolverCore 公开类型总数={coreMeta.PublicTypes.Count}，落在 CombatSolver.* 根命名空间的公开类型数={coreCombatSolverPublicTypes.Length}");
        Record("solvercore_vendor_namespaces",
            coreMeta.TopLevelNamespaces.All(ns => ns.StartsWith("SpireAdvisorHybrid.Vendor.CombatSolver", StringComparison.Ordinal)
                || ns == "System.Runtime.CompilerServices"),
            string.Join(", ", coreMeta.TopLevelNamespaces));
        Record("solvercore_friend_assemblies",
            coreMeta.FriendAssemblies.OrderBy(s => s).SequenceEqual(new[] { "SpireAdvisorHybrid", "SpireAdvisorHybrid.Tests" }),
            string.Join(", ", coreMeta.FriendAssemblies));

        string[] coreForbiddenRefs = coreMeta.AssemblyRefs
            .Where(r => r.Contains("RitsuLib", StringComparison.OrdinalIgnoreCase)
                || r.Equals("0Harmony", StringComparison.OrdinalIgnoreCase)
                || r.Equals("GodotSharp", StringComparison.OrdinalIgnoreCase)
                || r.Equals("CombatSolver", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Record("solvercore_zero_ritsulib_harmony_godot_refs", coreForbiddenRefs.Length == 0,
            coreForbiddenRefs.Length == 0
                ? $"SolverCore 程序集引用干净: [{string.Join(", ", coreMeta.AssemblyRefs)}]"
                : $"发现禁止引用: {string.Join(", ", coreForbiddenRefs)}");

        // 3. 元数据扫描 SpireAdvisorHybrid.dll
        var mainMeta = InspectAssemblyMetadata(mainDll);
        string[] mainCombatSolverPublicTypes = mainMeta.PublicTypes
            .Where(t => t.Equals("CombatSolver", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("CombatSolver.", StringComparison.OrdinalIgnoreCase)
                || t.Equals("SpireAdvisor", StringComparison.Ordinal)
                || t.StartsWith("SpireAdvisor.", StringComparison.Ordinal))
            .ToArray();
        Record("main_zero_conflicting_public_namespaces", mainCombatSolverPublicTypes.Length == 0,
            $"主 DLL 公开类型总数={mainMeta.PublicTypes.Count}，落在 CombatSolver.* 或原版 SpireAdvisor.* 的公开类型数={mainCombatSolverPublicTypes.Length}");

        string[] mainRitsuRefs = mainMeta.AssemblyRefs
            .Where(r => r.Contains("RitsuLib", StringComparison.OrdinalIgnoreCase)
                || r.Equals("CombatSolver", StringComparison.OrdinalIgnoreCase)
                || r.Equals("SpireAdvisor", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Record("main_zero_ritsulib_or_original_mod_refs", mainRitsuRefs.Length == 0,
            mainRitsuRefs.Length == 0
                ? $"主 DLL 程序集引用干净: [{string.Join(", ", mainMeta.AssemblyRefs)}]"
                : $"发现禁止引用: {string.Join(", ", mainRitsuRefs)}");

        // 4. Mod 清单对比（与生产目录 mods\SpireAdvisor 完全隔离）
        string hybridManifestPath = Path.Combine(distDir, "spire_advisor_hybrid.manifest.json");
        string prodManifestPath = Path.Combine(prodSpireAdvisorDir, "SpireAdvisor.json");
        JsonNode? hybridJson = File.Exists(hybridManifestPath) ? JsonNode.Parse(File.ReadAllText(hybridManifestPath)) : null;
        JsonNode? prodJson = File.Exists(prodManifestPath) ? JsonNode.Parse(File.ReadAllText(prodManifestPath)) : null;
        string hybridId = (string?)hybridJson?["id"] ?? "";
        string prodId = (string?)prodJson?["id"] ?? "";
        bool manifestIsolated = !string.IsNullOrEmpty(hybridId)
            && !string.Equals(hybridId, prodId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(hybridId, "spire_advisor_hybrid", StringComparison.Ordinal)
            && (bool?)hybridJson?["has_dll"] == true
            && hybridJson?["dependencies"] is JsonArray { Count: 0 }
            && Version.TryParse(((string?)hybridJson?["min_game_version"] ?? "").TrimStart('v'), out Version? minimum)
            && minimum <= new Version(0, 114, 0);
        Record("manifest_id_and_entry_isolated", manifestIsolated,
            $"hybrid.id='{hybridId}' vs prod.id='{prodId}', has_pck={hybridJson?["has_pck"]}, has_dll={hybridJson?["has_dll"]}");

        string loaderDll = Path.Combine(distDir, "spire_advisor_hybrid.dll");
        Record("manifest_dll_matches_primary", File.Exists(loaderDll)
            && File.ReadAllBytes(loaderDll).AsSpan().SequenceEqual(File.ReadAllBytes(mainDll)),
            "STS2 discovers <id>.dll, which must match SpireAdvisorHybrid.dll byte-for-byte");

        // 5. Harmony ID 扫描（从 UserString 堆验证不含原版 yuuluo.spireadvisor 且包含 com.spirenet.advisor.hybrid）
        bool hasOldHarmonyId = mainMeta.UserStrings.Any(s => s.Contains("yuuluo.spireadvisor", StringComparison.OrdinalIgnoreCase));
        bool hasNewHarmonyId = mainMeta.UserStrings.Any(s => s.Equals("com.spirenet.advisor.hybrid", StringComparison.Ordinal));
        bool hasDrawHarmonyId = mainMeta.UserStrings.Contains("com.spirenet.advisor.hybrid.drawknowledge");
        Record("harmony_id_isolated", !hasOldHarmonyId && hasNewHarmonyId && hasDrawHarmonyId,
            $"contains_new='com.spirenet.advisor.hybrid'={hasNewHarmonyId}, contains_old='yuuluo.spireadvisor'={hasOldHarmonyId}");

        // 6. 独立配置文件名验证（不含原版 SpireAdvisor.config.json，包含 spire_advisor_hybrid.json）
        bool hasOldConfig = mainMeta.UserStrings.Any(s => s.Equals("SpireAdvisor.config.json", StringComparison.OrdinalIgnoreCase));
        bool hasNewConfig = mainMeta.UserStrings.Any(s => s.Equals("spire_advisor_hybrid.json", StringComparison.Ordinal));
        Record("config_path_isolated", !hasOldConfig && hasNewConfig,
            $"contains_new='spire_advisor_hybrid.json'={hasNewConfig}, contains_old='SpireAdvisor.config.json'={hasOldConfig}");
        string[] nodeSuffixes = { "Error", "Hud", "Highlights", "Settings", "TopBarWinRate" };
        Record("godot_node_names_isolated",
            nodeSuffixes.All(s => mainMeta.UserStrings.Contains("SpireAdvisorHybrid" + s))
            && !nodeSuffixes.Any(s => mainMeta.UserStrings.Contains("SpireAdvisor" + s)),
            string.Join(", ", nodeSuffixes.Select(s => "SpireAdvisorHybrid" + s)));
        Record("assembly_and_log_identity",
            mainMeta.AssemblyName == "SpireAdvisorHybrid" && coreMeta.AssemblyName == "SpireAdvisorHybrid.SolverCore"
            && mainMeta.UserStrings.Contains("SpireAdvisorHybrid")
            && mainMeta.UserStrings.Contains("SPIRE_ADVISOR_HYBRID_LOG_DIR"),
            $"main={mainMeta.AssemblyName}, core={coreMeta.AssemblyName}, log=LocalAppData/SpireAdvisorHybrid");

        var report = new
        {
            ok = allPass,
            audited_at = DateTime.Now.ToString("o"),
            dist_dir = distDir,
            prod_reference_dir = prodSpireAdvisorDir,
            main_assembly_refs = mainMeta.AssemblyRefs,
            solvercore_assembly_refs = coreMeta.AssemblyRefs,
            checks,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(outJsonPath)!);
        File.WriteAllText(outJsonPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return allPass ? 0 : 3;
    }

    private sealed record AssemblyMetaSummary(
        string AssemblyName,
        List<string> AssemblyRefs,
        List<string> PublicTypes,
        List<string> UserStrings,
        List<string> TopLevelNamespaces,
        List<string> FriendAssemblies);

    private static AssemblyMetaSummary InspectAssemblyMetadata(string dllPath)
    {
        List<string> refs = new();
        List<string> pubTypes = new();
        List<string> userStrings = new();
        List<string> namespaces = new();
        List<string> friends = new();

        using FileStream fs = File.OpenRead(dllPath);
        using PEReader pe = new(fs);
        MetadataReader mr = pe.GetMetadataReader();
        AssemblyDefinition assembly = mr.GetAssemblyDefinition();
        foreach (CustomAttributeHandle handle in assembly.GetCustomAttributes())
        {
            CustomAttribute attr = mr.GetCustomAttribute(handle);
            if (attr.Constructor.Kind != HandleKind.MemberReference)
                continue;
            EntityHandle parent = mr.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference
                || mr.GetString(mr.GetTypeReference((TypeReferenceHandle)parent).Name) != "InternalsVisibleToAttribute")
                continue;
            BlobReader value = mr.GetBlobReader(attr.Value);
            if (value.ReadUInt16() == 1 && value.ReadSerializedString() is string friend)
                friends.Add(friend);
        }

        foreach (AssemblyReferenceHandle handle in mr.AssemblyReferences)
        {
            AssemblyReference ar = mr.GetAssemblyReference(handle);
            refs.Add(mr.GetString(ar.Name));
        }

        foreach (TypeDefinitionHandle handle in mr.TypeDefinitions)
        {
            TypeDefinition td = mr.GetTypeDefinition(handle);
            TypeAttributes vis = td.Attributes & TypeAttributes.VisibilityMask;
            string ns = mr.GetString(td.Namespace);
            if (ns.Length != 0 && !namespaces.Contains(ns))
                namespaces.Add(ns);
            if (IsPubliclyVisible(mr, handle, vis))
            {
                string name = mr.GetString(td.Name);
                pubTypes.Add(string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}");
            }
        }

        UserStringHandle ush = MetadataTokens.UserStringHandle(1);
        while (!ush.IsNil)
        {
            try
            {
                string s = mr.GetUserString(ush);
                if (!string.IsNullOrEmpty(s))
                {
                    userStrings.Add(s);
                }
            }
            catch { }
            ush = mr.GetNextHandle(ush);
        }

        return new AssemblyMetaSummary(mr.GetString(assembly.Name), refs, pubTypes, userStrings, namespaces, friends);
    }

    private static bool IsPubliclyVisible(MetadataReader reader, TypeDefinitionHandle handle, TypeAttributes visibility)
    {
        if (visibility == TypeAttributes.Public)
            return true;
        if (visibility != TypeAttributes.NestedPublic && visibility != TypeAttributes.NestedFamily
            && visibility != TypeAttributes.NestedFamORAssem)
            return false;
        TypeDefinitionHandle parent = reader.GetTypeDefinition(handle).GetDeclaringType();
        return !parent.IsNil && IsPubliclyVisible(reader, parent,
            reader.GetTypeDefinition(parent).Attributes & TypeAttributes.VisibilityMask);
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond)
            throw new InvalidOperationException("Assertion failed: " + msg);
    }
}
