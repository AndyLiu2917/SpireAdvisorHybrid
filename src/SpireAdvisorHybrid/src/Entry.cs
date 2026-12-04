using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using SpireAdvisorHybrid.Advisor;
using SpireAdvisorHybrid.Decisions;
using SpireAdvisorHybrid.Game;
using SpireAdvisorHybrid.Hybrid;
using SpireAdvisorHybrid.Net;

namespace SpireAdvisorHybrid;

/// <summary>
/// Mod entry point (ModManager calls Init once on the main thread during game startup).
/// Installs read-only Harmony prefixes (selection prompt capture, intent tracker, input log, optional background guard),
/// starts the optional managed local Python inference server in the background (auto-exits when the game closes),
/// then attaches the HUD overlay, Top-K highlighter, and advisor loop after game startup completes.
/// Never modifies game rules, saves, or RNG; auto-play and single-step assist are disabled by default.
/// </summary>
[ModInitializer("Init")]
public static class Entry
{
    public const string Version = "1.7.3-hybrid.1";
    public const string HarmonyId = "com.spirenet.advisor.hybrid";

    public static string ModDir = "";
    public static string DataDir = "";
    public static Config Config = null!;
    public static ModConflictReport ConflictReport = new ModConflictReport();
    public static ManagedServer? Server;
    public static AdvisorLoop? Loop;

    public static void Init()
    {
        try
        {
            ModDir = Path.GetDirectoryName(typeof(Entry).Assembly.Location) ?? "";
            RegisterModDirAssemblyResolver(ModDir);
            // 独立数据与日志目录，绝不读写原版 SpireAdvisor 或 CombatSolver 目录
            string? envLogDir = System.Environment.GetEnvironmentVariable("SPIRE_ADVISOR_HYBRID_LOG_DIR");
            string dataDir = string.IsNullOrEmpty(envLogDir)
                ? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "SpireAdvisorHybrid")
                : envLogDir;
            DataDir = dataDir;
            Log.Open(dataDir);

            // 运行时多 Mod 互检与自动让权护栏
            ConflictReport = ModConflictGuard.InspectLoadedAssemblies();
            if (ConflictReport.ShouldDisableSelf)
            {
                Log.Warn($"[ConflictGuard] {ConflictReport.MessageZh} (detected: {string.Join(", ", ConflictReport.DetectedAssemblies)})");
                Callable.From(() => { _ = ShowSafeDisabledNoticeAsync(); }).CallDeferred();
                return;
            }
            if (ConflictReport.CombatAutoPlayLocked)
            {
                Log.Warn($"[ConflictGuard] {ConflictReport.MessageZh} (detected: {string.Join(", ", ConflictReport.DetectedAssemblies)})");
            }

            string configPath = ResolveConfigPath(ModDir, dataDir);
            try
            {
                Config = Config.Load(configPath);
            }
            catch (Exception ce)
            {
                Log.Warn($"config load failed ({configPath}), using defaults: {ce.Message}");
                Config = new Config();
            }
            Log.Info($"SpireAdvisorHybrid {Version} init: mod dir {ModDir}, data dir {dataDir}, config {configPath}, server {Config.ServerHost}:{Config.ServerPort}, autoManage={Config.AutoManageServer}, hybrid={Config.HybridRouteMode}/{Config.HybridInfoMode}/{Config.HybridPotionPolicy}/dop={Config.HybridDop}");

            // 启动托管本地 Python 推理服务（或复用已有只读服务）
            Server = new ManagedServer(Config, ModDir, dataDir);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            Server.Start();

            Harmony h = new Harmony(HarmonyId);
            TryInstallPatch("SelectionCapture", () => SelectionCapture.Install(h));
            TryInstallPatch("IntentTracker", () => IntentTracker.Install(h));
            TryInstallPatch("DrawKnowledgeTracker", () => DrawKnowledgeTracker.Install(h));
            TryInstallPatch("InputLog", () => InputLog.Install(h));
            TryInstallPatch("BackgroundGuard", () => BackgroundGuard.Install(h));
            string drawStatus = DrawKnowledgeTracker.IsFullyInstalled
                ? $"{DrawKnowledgeTracker.PatchCount} draw knowledge"
                : $"0/{DrawKnowledgeTracker.ExpectedPatchCount} draw knowledge (DISABLED - KnownDrawPositions masked off)";
            Log.Info("read-only patches installed: " + SelectionCapture.PatchCount + " selection captures, intent tracker, " + drawStatus + ", " + InputLog.PatchCount + " input log, " + BackgroundGuard.PatchCount + " background guards");
            Callable.From(() => { _ = Start(configPath); }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Error("init failed: " + e);
        }
    }

    public static void Shutdown()
    {
        try
        {
            Loop?.Dispose();
        }
        catch { }
        try
        {
            Server?.Stop();
        }
        catch { }
    }

    private static bool _resolverRegistered;
    private static Assembly? _solverCoreAssembly;

    private static void RegisterModDirAssemblyResolver(string modDir)
    {
        if (_resolverRegistered || string.IsNullOrEmpty(modDir))
        {
            return;
        }
        _resolverRegistered = true;

        // 必须加载到与 sts2.dll 相同的 AssemblyLoadContext，确保 CombatState / RoomType 等游戏类型身份 100% 一致
        AssemblyLoadContext targetCtx = AssemblyLoadContext.GetLoadContext(typeof(MegaCrit.Sts2.Core.Combat.CombatState).Assembly)
            ?? AssemblyLoadContext.GetLoadContext(typeof(Entry).Assembly)
            ?? AssemblyLoadContext.Default;
        AssemblyLoadContext selfCtx = AssemblyLoadContext.GetLoadContext(typeof(Entry).Assembly) ?? targetCtx;

        Assembly? LoadSolverCore()
        {
            if (_solverCoreAssembly != null)
            {
                return _solverCoreAssembly;
            }
            string dllPath = Path.Combine(modDir, "SpireAdvisorHybrid.SolverCore.dll");
            if (!File.Exists(dllPath))
            {
                return null;
            }
            _solverCoreAssembly = targetCtx.LoadFromAssemblyPath(dllPath);
            Log.Info($"[Resolver] Loaded SpireAdvisorHybrid.SolverCore into ALC='{targetCtx.Name}' (self='{selfCtx.Name}')");
            return _solverCoreAssembly;
        }

        Assembly? ResolveFromModDir(AssemblyLoadContext _, AssemblyName name)
        {
            if (string.Equals(name.Name, "SpireAdvisorHybrid.SolverCore", StringComparison.OrdinalIgnoreCase))
            {
                return LoadSolverCore();
            }
            return null;
        }

        selfCtx.Resolving += ResolveFromModDir;
        if (!ReferenceEquals(targetCtx, selfCtx))
        {
            targetCtx.Resolving += ResolveFromModDir;
        }
        if (!ReferenceEquals(AssemblyLoadContext.Default, selfCtx) && !ReferenceEquals(AssemblyLoadContext.Default, targetCtx))
        {
            AssemblyLoadContext.Default.Resolving += ResolveFromModDir;
        }
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            AssemblyName requested = new AssemblyName(args.Name);
            if (string.Equals(requested.Name, "SpireAdvisorHybrid.SolverCore", StringComparison.OrdinalIgnoreCase))
            {
                return LoadSolverCore();
            }
            return null;
        };
    }

    private static void TryInstallPatch(string name, Action install)
    {
        try
        {
            install();
        }
        catch (Exception e)
        {
            Log.Error($"patch group '{name}' failed (continuing for multi-mod compatibility): {e}");
        }
    }

    private static string ResolveConfigPath(string modDir, string dataDir)
    {
        string localCfg = Path.Combine(modDir, "spire_advisor_hybrid.json");
        if (File.Exists(localCfg))
        {
            return localCfg;
        }
        string normalized = modDir.Replace('\\', '/');
        bool isWorkshop = normalized.Contains("/workshop/content/2868840/", StringComparison.OrdinalIgnoreCase);
        if (isWorkshop)
        {
            return Path.Combine(dataDir, "spire_advisor_hybrid.json");
        }
        return localCfg;
    }

    private static async Task ShowSafeDisabledNoticeAsync()
    {
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            for (int wait = 0; NGame.Instance == null && wait < 60 && tree != null; wait++)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            if (NGame.Instance != null)
            {
                await NGame.Instance.GameStartupComplete;
            }
            tree ??= Engine.GetMainLoop() as SceneTree;
            if (tree?.Root == null)
            {
                return;
            }
            CanvasLayer layer = new CanvasLayer { Layer = 90, Name = "SpireAdvisorHybridNotice" };
            tree.Root.AddChild(layer);
            PanelContainer panel = new PanelContainer
            {
                Position = new Vector2(24, 24),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            StyleBoxFlat box = new StyleBoxFlat
            {
                BgColor = new Color(0.12f, 0.10f, 0.05f, 0.92f),
                BorderColor = new Color(0.90f, 0.72f, 0.36f, 0.95f),
            };
            box.SetBorderWidthAll(2);
            box.SetCornerRadiusAll(8);
            box.SetContentMarginAll(12);
            panel.AddThemeStyleboxOverride("panel", box);
            Label lbl = new Label
            {
                Text = ConflictReport.MessageZh + "\n" + ConflictReport.MessageEn,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            lbl.AddThemeColorOverride("font_color", new Color(0.98f, 0.94f, 0.85f));
            lbl.AddThemeFontSizeOverride("font_size", 14);
            panel.AddChild(lbl);
            layer.AddChild(panel);
        }
        catch { }
    }

    private static async Task Start(string configPath)
    {
        SceneTree? tree = null;
        try
        {
            tree = Engine.GetMainLoop() as SceneTree;
            // Wait briefly if another mod's initialization delayed NGame.Instance creation.
            for (int wait = 0; NGame.Instance == null && wait < 60 && tree != null; wait++)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            NGame game = NGame.Instance ?? throw new InvalidOperationException("NGame missing");
            await game.GameStartupComplete;
            string version = ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "unknown";
            Labels.Detect(Config.Language);
            FrameSource frames = new FrameSource(Path.Combine(ModDir, "vocab"), version);
            Log.Info($"vocabulary 0x{frames.VocabHash:X8} catalog 0x{unchecked((uint)frames.CatalogHash):X8} for game {version}; language {(Labels.Chinese ? "zh" : "en")}; moddedModels={frames.ModdedModelCount}");
            tree ??= (SceneTree)Engine.GetMainLoop();
            string lang = LocManager.Instance?.Language ?? "";
            TryLoadFonts(game, lang);
            Log.Info($"fonts: game language {lang}, hud body {Ui.Hud.BodyFont?.ResourcePath ?? "-"}, bold {Ui.Hud.BoldFont?.ResourcePath ?? "-"}");
            Loop = new AdvisorLoop(Config, configPath, frames, tree.Root, Server, ConflictReport);
            Loop.Assist = Assist.Apply;
            tree.Root.TreeExiting += Shutdown;
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(Loop.OnFrame));
            Log.Info("advisor started");
        }
        catch (Exception e)
        {
            Log.Error("start failed: " + e);
            ShowStartupErrorBanner(tree ?? Engine.GetMainLoop() as SceneTree, e);
        }
    }

    private static void TryLoadFonts(NGame game, string lang)
    {
        try
        {
            if (Labels.Chinese || FontManager.NeedsFontSubstitution(lang))
            {
                string set = FontManager.NeedsFontSubstitution(lang) ? lang : "zhs";
                Ui.Hud.BodyFont = set == "zhs" ? ResourceLoader.Load<Font>("res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres") : FontManager.GetSubstituteFont(set, FontType.Regular);
                Ui.Hud.BoldFont = FontManager.GetSubstituteFont(set, FontType.Bold);
            }
            else
            {
                Label? sample = Game.Assist.FindAll<Label>(game).Find(l => l.GetThemeFont("font")?.ResourcePath is { Length: > 0 });
                Ui.Hud.BodyFont = sample?.GetThemeFont("font");
            }
        }
        catch (Exception fe)
        {
            Log.Warn("font load failed (falling back to default font): " + fe.Message);
        }
    }

    private static void ShowStartupErrorBanner(SceneTree? tree, Exception e)
    {
        try
        {
            if (tree?.Root == null)
            {
                return;
            }
            CanvasLayer layer = new CanvasLayer { Layer = 90, Name = "SpireAdvisorHybridError" };
            tree.Root.AddChild(layer);
            PanelContainer panel = new PanelContainer
            {
                Position = new Vector2(24, 24),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            StyleBoxFlat box = new StyleBoxFlat
            {
                BgColor = new Color(0.14f, 0.05f, 0.05f, 0.92f),
                BorderColor = new Color(0.92f, 0.43f, 0.35f, 0.95f),
            };
            box.SetBorderWidthAll(2);
            box.SetCornerRadiusAll(8);
            box.SetContentMarginAll(12);
            panel.AddThemeStyleboxOverride("panel", box);
            Label lbl = new Label
            {
                Text = $"SpireAdvisorHybrid startup error: {e.Message}\nLog: {Path.Combine(Log.Dir, "advisor.log")}",
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            lbl.AddThemeColorOverride("font_color", new Color(0.98f, 0.90f, 0.85f));
            lbl.AddThemeFontSizeOverride("font_size", 14);
            panel.AddChild(lbl);
            layer.AddChild(panel);
        }
        catch
        {
            // Never throw from fallback UI.
        }
    }
}
