# 编译期引用程序集 (`refs/`)

游戏二进制文件受版权保护，**严禁提交到 Git 仓库**（已通过 `.gitignore` 屏蔽 `refs/*.dll`）。

如需从源码自行编译，请从本机《杀戮尖塔 2》（`v0.114.0`）安装目录 `data_sts2_windows_x86_64/` 准备以下 3 个文件放入本目录（或在编译时通过 `-p:Sts2RefsDir=<路径>` 指定）：

1. `GodotSharp.dll` — 直接从游戏目录复制
2. `0Harmony.dll` — 直接从游戏目录复制
3. `sts2.publicized.dll` — 对游戏 `sts2.dll` 执行 publicize 后的编译期引用副本（运行时仍使用游戏自带的 `sts2.dll`，通过 `IgnoresAccessChecksTo("sts2")` 访问）
