# 致谢 / Acknowledgements

本仓库是 [goatcorp/FFXIVQuickLauncher](https://github.com/goatcorp/FFXIVQuickLauncher)（XIVLauncher，GPL-3.0）的国服分支（NativeAOT 内核），在其基础上：

- **[AtmoOmen/FFXIVQuickLauncher](https://github.com/AtmoOmen/FFXIVQuickLauncher)**（CN 分支）—— 国服登录协议（2026-12 合服后无大区形态）、设备指纹、V3 CDN 签名（fileKey / URL 签名算法）与全量下载机制的移植来源。
- **[ottercorp](https://github.com/ottercorp)** —— 国服协议先行者（Soil / FFXIVQuickLauncher 6.8.1 等），本项目演进全程的对照系。
- **[ottercorp/Dalamud](https://github.com/ottercorp/Dalamud)**（[aonyx.ffxiv.wang](https://aonyx.ffxiv.wang) 分发）—— 国服 Dalamud 与 .NET 运行时的实际分发源（AGPL-3.0）。
- **[goatcorp/FFXIVQuickLauncher](https://github.com/goatcorp/FFXIVQuickLauncher)** 的 GamePatch / V3 增量更新架构（版本图 BFS → 增量 zip → vcdiff）—— 本分支的 V3 更新与修复系统在其骨架上完成国服适配。
- **[3Shain/dxmt](https://github.com/3Shain/dxmt)**（DXMT）—— D3D11→Metal 转换层（许可证随版本演变，以随附文本为准）。
- **xdelta3**（Apache-2.0）、**Serilog**、**SharpCompress** 等第三方库以各包随附许可为准。

本分支的改动（国服 V3 全量下载/修复/增量更新、SDO 登录导出）由 [XIV on Mac CN](https://github.com/morikumappa/XIV-on-Mac-CN) 项目维护，仅用于连接国服（盛趣游戏运营）。

FINAL FANTASY XIV © SQUARE ENIX CO., LTD. 本作与 Square Enix 及盛趣游戏无隶属关系；游戏内容、商标归其权利人所有。
