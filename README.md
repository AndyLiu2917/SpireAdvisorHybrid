# SpireAdvisorHybrid

> 《杀戮尖塔 2》（Slay the Spire 2 `v0.114.0`）**零冲突单 Mod 深度一体化混合 AI 助手**：  
> **战外宏观决策（SpireNet v1.7.3 / Calc6r4 / 1207 六角色权重） + 战内精确求解（内嵌零 `RitsuLib` 依赖的 CombatSolver v1.0.8 异步求解内核）**。

---

## 核心特性

1. **战外 + 战内最强组合**：
   - **战外（抓牌、删牌、商店、营火、选路、事件）**：完整保留 `SpireAdvisor v1.7.3` 的 SpireNet 神经网络宏观推荐，兼容最新 Wave3Ult / 1207 六角色模型权重（含潘多拉魔盒与污秽药水修复）。
   - **战内（出牌、喝药、选牌队列、结束回合）**：直接调用内嵌的 `CombatSolver` 求解内核（含 `UsePotion` 精确目标映射、`protect_nonboss` 按房型护药策略、选牌队列桥接与 Fail-Closed 无缝回退 SpireNet）。
2. **主线程只读快照 + 后台异步求解**：
   - 主线程只读捕获快照（`< 2 ms`，绝不污染主线 `CombatState` / `Rng`），后台并发求解并支持随时取消；
   - 支持 **`满血深搜 (Portfolio)`**（多路组合 + 自适应逐轮加宽 + 后缀 LNS）与 **`极速单束 (SingleBeam)`** 一键切换。
3. **清爽分离式中文 HUD**：
   - 上方指标栏始终保留 SpireNet 胜率/层数/战后 HP；
   - 胜率正下方提供**独立求解器卡片区**：彩色高亮「预计扣血」、斩杀标记、展开节点数、耗时与全中文路线预览（离开战斗自动隐藏，绝不闪烁）；
   - 下方动作列表全场景统一精简展示前 5 项。
4. **一键战斗节奏联动倍速**：
   - 默认开机为**安全只读建议模式**（`自动爬塔 = OFF`、`单步辅助 = OFF`）；
   - 开启自动推进后，可在 `F11` 一键切换 **`瞬间 (0ms·4x)` / `极速 (120ms·2x)` / `快速 (280ms·1.5x)` / `正常 (650ms·1x)` / `自定义`**，瞬间模式支持同回合多张牌（含同名牌）1ms 批量入队。
5. **四层绝对防冲突隔离（零 `STS2-RitsuLib` 依赖）**：
   - 独立 Mod ID（`SpireAdvisorHybrid`）、独立程序集名、独立 Harmony ID（`com.spirenet.advisor.hybrid`）、独立配置与日志目录；
   - 内嵌求解内核全部隔离于 `SpireAdvisorHybrid.Vendor.CombatSolver.*` 且不对外暴露任何 `CombatSolver.*` 公开类型；
   - 内置 `ModConflictGuard` 运行时互检：检测到原版 `SpireAdvisor` 自动静默让权，检测到原版 `CombatSolver` 自动锁死战斗自动出牌防止抢手牌。

---

## 玩家安装（推荐下载 Release 成品包）

1. 前往本仓库 **Releases** 页面下载最新 `SpireAdvisorHybrid-v1.7.3-hybrid.1-STS2-v0.114.0.zip`；
2. 解压得到 `SpireAdvisorHybrid/` 文件夹，直接放入游戏目录：
   `<Slay the Spire 2>/mods/SpireAdvisorHybrid/`
3. 启动游戏，进入 Mod 管理器：
   - **关闭** 原版 `SpireAdvisor`（以及创意工坊 `CombatSolver`）；
   - **启用** `SpireAdvisorHybrid — SpireNet + CombatSolver` 并重启游戏；
4. **下载模型权重（必需，不含在压缩包内）**：
   - 前往上游 [YuuLuo/spirenet Releases](https://github.com/YuuLuo/spirenet/releases) 下载对应角色的 `.pt` 模型权重文件；
   - 在游戏内按 `F11` 打开设置面板，点击「📂 模型目录」将 `.pt` 文件放入即可（数秒内自动识别并启动，无需重启游戏）；
5. **首次启动环境准备**：首次检测到模型后，Mod 会自动准备便携版 Python 环境并安装 `torch` / `numpy`（国内网络可能需要等待几分钟，请勿强行关闭游戏；完成后后续启动即秒开）。

---

## 游戏内快捷键

| 快捷键 | 功能 |
| --- | --- |
| `F6` | 开关画面 Top-3 动作高亮 |
| `F7` | 切换 HUD 详略视图 |
| `F8` | 显示 / 隐藏 HUD 面板 |
| `F9` | 单步执行当前推荐动作（需先在 `F11` 开启「单步辅助」） |
| `F10` | 开关自动推进（默认关闭） |
| `F11` | 打开 / 关闭完整可视化设置面板 |
| `F12` | 循环切换战斗求解器路由模式（`all` → `normal_elite` → `off`） |

---

## 开发、打包与更新原则（唯一真相源）

> **维护原则**：自 `v1.7.3-hybrid.1` 起，本仓库（`SpireAdvisorHybrid`）即为实机 Mod 的**唯一主代码仓与发布源（Single Source of Truth）**。
> - 后续所有功能开发、上游同步、Bug 修复、版本打包（`Build-Release.ps1`）及本机更新安装（`Install-HybridMod.ps1`）**一律在本仓库内进行**；
> - 历史实验目录（如 `experiments/CODEX-SPIRENET-LIVE-MOD-015`）仅作归档留痕，不再作为后续打包或更新来源；
> - 每次更新必须通过 `Build-Release.ps1` 完成 **0 错误编译 + 9 项二进制防冲突静态审计 + 6 项纯 CPU 单元测试** 后再执行安装或推送 Release。

---

## 从源码编译与打包

环境要求：`.NET 9 SDK` + 按 [`refs/README.md`](refs/README.md) 准备好 3 个游戏编译期引用 DLL。

```powershell
# 一键编译 + 运行 6 项纯 CPU 单元测试 + 9 项二进制防冲突静态审计 + 生成 Release Zip
powershell -ExecutionPolicy Bypass -File .\scripts\Build-Release.ps1

# 安装到本机游戏目录（自动探测 Steam 路径，绝不触碰原版 mods\SpireAdvisor）
powershell -ExecutionPolicy Bypass -File .\scripts\Install-HybridMod.ps1 -PreserveExistingConfig

# 一键卸载
powershell -ExecutionPolicy Bypass -File .\scripts\Uninstall-HybridMod.ps1
```

---

## 致谢与许可证

本项目基于 MIT 协议开源，完整保留上游项目署名与协议声明，详见 [`LICENSE`](LICENSE) 与 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)：
- [YuuLuo/spire-advisor](https://github.com/YuuLuo/spire-advisor)（`v1.7.3`，MIT）
- CombatSolver `v1.0.8` 求解内核（MIT）
