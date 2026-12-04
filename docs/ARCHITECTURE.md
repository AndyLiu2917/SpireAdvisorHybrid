# 架构与四层防冲突隔离说明

## 1. 模块划分
- `SpireAdvisorHybrid.SolverCore.dll`：纯 CPU 求解内核类库（零 `STS2-RitsuLib`、零 `0Harmony`、零 `GodotSharp`），仅在编译期引用 `sts2.publicized.dll`。
- `SpireAdvisorHybrid.dll`：主 Mod 程序集，负责与《杀戮尖塔 2》Godot UI 交互、SpireNet TCP 通信、主线程快照捕获、后台异步求解调度、独立 HUD 卡片与 `F11` 设置面板渲染。
- `SpireAdvisorHybrid.Tests`：纯 CPU 单元测试集（6 项核心回归）与基于 `System.Reflection.Metadata` 的二进制防冲突静态审计器（9 项断言）。

## 2. 四层防冲突隔离
1. **文件与清单隔离**：独立目录 `mods/SpireAdvisorHybrid/`、独立清单 ID `SpireAdvisorHybrid`、独立配置文件 `spire_advisor_hybrid.json` 与独立数据日志目录 `%LOCALAPPDATA%\SpireAdvisorHybrid`。
2. **CLR 命名空间与可见性隔离**：内嵌求解内核全量迁入 `SpireAdvisorHybrid.Vendor.CombatSolver.*` 且降级为 `internal`，对外零暴露 `CombatSolver.*` 或原版 `SpireAdvisor.*` 公开类型。
3. **补丁与 UI 节点隔离**：Harmony ID 隔离为 `com.spirenet.advisor.hybrid` 与 `com.spirenet.advisor.hybrid.drawknowledge`，全部 Godot `CanvasLayer` 独立命名。
4. **运行时互检护栏（`ModConflictGuard`）**：入口初始化时扫描已加载程序集——检测到原版 `SpireAdvisor` 进入 `SafeDisabled` 静默让权模式；检测到原版 `CombatSolver` 自动锁死战斗内自动出牌防止抢手牌。

## 3. 主线程安全与异步求解流
1. `AdvisorLoop.Step()` 在主线程扫描到战斗决策后，断言 `NGame.IsMainThread()` 并调用 `LiveCombatSolverBridge.CaptureSnapshot()` 生成纯值不可变请求（`< 2 ms`）。
2. 请求投递至 `Task.Run` 后台执行 `HotSearchCoordinator.Solve`（Portfolio 满血深搜）或 `SolveSingleBeam`（极速单束），带 `CancellationToken` 与代际号防止陈旧结果覆盖。
3. `AdvisorLoop.OnFrame()` 在主线程安全回收求解结果并刷新独立求解器 HUD 卡片区；任何未支持机制、超时或映射失配 100% Fail-Closed 无缝回退 SpireNet。

## 4. 源码维护与发布唯一真相源原则
- 本仓库（`SpireAdvisorHybrid`）是后续所有代码修改、编译打包与实机安装更新的**唯一维护目录**；
- 历史实验目录（如 `experiments/CODEX-SPIRENET-LIVE-MOD-015`）保持冻结归档，严禁双边修改导致代码分叉；
- 标准更新流程：修改 `src/` / `server/` / `vocab/` → 运行 `scripts/Build-Release.ps1`（自动编译 + 审计 + 单测 + 生成 `dist/` 与 Release Zip）→ 运行 `scripts/Install-HybridMod.ps1 -PreserveExistingConfig` 更新本机游戏并按需推送 Git / GitHub Releases。

