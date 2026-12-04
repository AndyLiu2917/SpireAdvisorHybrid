# Changelog

## v1.7.3-hybrid.1 (2026-12-04)

### 融合上游 SpireAdvisor v1.7.3
- 同步 `HostSrc/` 观测编码器至 Calc5 / Calc6r4，完整支持最新 1207 六角色控制模块与 Wave3Ult 模型权重。
- 同步 `server/` 推理服务（含 `fool_control_v1`、`defect_detail_v1`、`orb_control_v1` 等六角色最新模块）。
- 合入潘多拉魔盒 RNG 双重求值修复、潘多拉展示界面自动确认及商店污秽药水（`FoulPotion`）修复。

### 混合战斗求解器与实机体验优化
- 新增零 `STS2-RitsuLib` 依赖的独立求解核心 `SpireAdvisorHybrid.SolverCore.dll`，全部内核类型隔离在 `SpireAdvisorHybrid.Vendor.CombatSolver.*`。
- 新增 `ModConflictGuard` 四层防冲突互检（原版 `SpireAdvisor` 静默让权 / 原版 `CombatSolver` 锁死战斗自动出牌）。
- 支持 `满血深搜 (Portfolio)` 与 `极速单束 (SingleBeam)` 实时切换，支持 `Oracle / Fair` 双口径与 `protect_nonboss (30/20/Smart)` 护药策略。
- 新增独立求解器 HUD 卡片区（位于 SpireNet 胜率下方，彻底分离、不闪烁），路线全中文化并彩色高亮「预计扣血」。
- 新增单一 `战斗节奏` 档位（`瞬间 0ms·4x` / `极速 120ms·2x` / `快速 280ms·1.5x` / `正常 650ms·1x` / `自定义`），瞬间模式支持含同名牌在内的同回合安全批量入队。
- 全场景动作列表精简为最多前 5 项；修复选牌确认帧误报回退并实现无缝回退 SpireNet。
