# FFXIV 高清矢量字体（`MtsdfVectorFont` v3.1.1）

> **全游戏真 GPU MTSDF 矢量字体引擎 + 零 Hook DX11 实时微调（DailyRoutines 本地预编译模块）**

彻底突破《最终幻想14》原版 **4-bit 低精度位图字库（`B4G4R4A4`，仅 16 级灰阶）** 与 **高分屏缩放发虚、描边锯齿、小字跳动** 的限制。通过 **8-bit RGBA 多通道有符号距离场（MTSDF）** 与 **DX11 实时着色器接管**，让游戏内的中文正文、西文数字、快捷栏键位、冷却倒计时、货币状态、战斗伤害与头顶名牌在 **1080p / 2K / 4K（含 OLED/QD-OLED）** 显示器上都拥有原生矢量字体般的锐利边缘与圆润描边。

---

## v3.1.1 核心特性

* **全部 6 类游戏字体独立「替换 / 保留原版」**
  * **中文字体**（`ChnAXIS` 非拉丁 / `AXIS`）：对话、任务、聊天与头顶名牌中文正文。
  * **西文与常规数字**（`ChnAXIS` / `AXIS` 拉丁与数字）：英文字母、普通数字与半角符号。
  * **快捷栏与小号数字**（`MiedingerMid`）：快捷栏键位、蓝耗、充能层数、物品数量与等级小字。
  * **技能冷却与倒计时**（`TrumpGothic`）：技能图标冷却秒数、开场倒计时与副本标题大字。
  * **金币与状态数字**（`Meidinger`）：金币货币与部分界面状态栏数字。
  * **战斗伤害与标题**（`Jupiter`）：伤害飘字、暴击大数字与区域/章节艺术标题（全字号统一生效，不再依赖运行时隔离 Hook）。
  * 选择 **「保留原版」** 时保持 100% FF14 原版造型并通过 L2 AA-EDT 转为高清 GPU SDF（`padLeft = 0`，冷却数字严格居中），同样支持实时粗细与描边调节；**6 项全部选择「保留原版」时无需 `msdf-atlas-gen.exe` 即可直接生成**。
  * 选择 **「替换」** 时每项均可独立挑选任意 `.ttf` / `.otf` / `.ttc` 字体并自动校准字号与基线。
* **实时字体预览条与悬停对比 + DPI 自适应排版**
  * 「字库工坊」中每项字体旁实时显示预览条：**「保留原版」** 直接从游戏原始 `sqpack` 读取并渲染真实原版字体效果，**「替换」** 通过 Win32 GDI 私有加载实时渲染当前所选 `.ttf` / `.otf` / `.ttc` 效果。
  * 鼠标悬停在任意字体名称或预览条上，可弹出放大版（`1.65×`）**「游戏原版 vs 当前替换」**对比。
  * 全面改用 3 列 DPI 自适应表格排版与统一蓝/灰切换按钮，告别高缩放下文字重叠与截断。
* **统一单 Mod 架构（零优先级冲突、国服/大厅安全）**
  * 彻底移除旧版「战斗字体仅用于伤害飘字」开关及全部 FlyText / FontGroup 原生挂钩，消除由异步加载与 Hook 引发的崩溃隐患。
  * 全部 6 类字体统一打包至**单个主字库 Mod**（`FFXIV_MTSDF_4K_VectorFont`），非中文扩展字体严格控制在 **≤ 2 张贴图**上限内（`font1..2.tex` + `font_lobby1..2.tex`），并在生成时自动清理过期文件、自动停用旧版 `FFXIV_CombatNumbers_Montserrat_MTSDF`。
* **新一代实时 DX11 渲染与稳定性加固**
  * **真矢量膨胀描边（`0.00–3.00 px`）**：多点 SDF 膨胀采样同时作用于 `FontEdgePS` 实心描边与 `FontGlarePS` 柔和光晕，拖到 `0.00 px` 可彻底关闭描边。
  * **头顶名牌（NamePlate）实时矢量一致绘制**：全名牌统一走实时矢量渲染并自动刷新烘焙缓存，消除多人主城名牌描边粗细不一与糊边问题。
  * **全量防崩溃加固**：修复插件卸载/重载时 `ID3D11DeviceContext::Flush` 与同步释放着色器导致的 `DXGI_ERROR_DEVICE_REMOVED` 崩溃；完善 `MtsdfConfig.Sanitize()`、线程安全配置快照、ASCII 路径暂存、缺字原版回退及 OpenType `GPOS`/`kern` 边界保护。
* **100% 还原原生 TTF / OTF 排版**
  * 完整提取 OpenType `GPOS`（含 `ValueFormat2` 与 `ZHS`/`CHN`/`JAN` 语言表）及 `kern` 字偶距表，按游戏原生 64 位二分格式精确排序写入 `.fdt`，并 1:1 无损保留原版豆芽/皇冠图标、《》书名号、装饰符号与圆圈/罗马数字。

---

## 旧版本升级迁移说明

### 零、从 v3.1.0 升级到 v3.1.1（DailyRoutines 2.3.4+ 兼容必更）

DailyRoutines `2.3.4.1` 重构了 `OmenTools` 服务访问接口（改为 C# 14 静态扩展方法 `I*.Instance()`）、调整了 `ModuleBase.LoadConfig` 签名，并将配置文件迁至 `DailyRoutines\PluginConfig.json`。旧版 `v3.1.0` 在 `2.3.4.1+` 下会因找不到旧方法而失效。

1. 前往 **[Releases](../../releases)** 下载 `MtsdfVectorFont_DR_LocalModule_v3.1.1.zip`，解压并覆盖原目录中的 `MtsdfVectorFont.dll`（同目录保留 `msdf-atlas-gen.exe`）。
2. 如游戏正在运行，在游戏内 **`/xlplugins`** 中**重新加载 DailyRoutines 插件**（仅取消再勾选模块开关不会从磁盘重新读取新 DLL）。
3. 现有 Penumbra 字库 Mod 与 `MtsdfVectorFont.json` **无需重建或删除**，直接沿用即可。

### 一、从 v3.0.0–v3.0.3 升级到 v3.1.1

> [!IMPORTANT]
> 旧版 `v3.0.x` 在游戏内 `/xlplugins` 卸载/重载 DailyRoutines 时存在触发 DX11 设备移除（`DXGI_ERROR_DEVICE_REMOVED`）的隐患，**本次升级强烈建议先关闭游戏再覆盖 DLL**。升级到 `v3.1.1` 后该卸载崩溃已彻底修复。

1. **关闭游戏**。
2. 前往 **[Releases](../../releases)** 下载 `MtsdfVectorFont_DR_LocalModule_v3.1.1.zip`，解压并覆盖原目录中的 `MtsdfVectorFont.dll`（同一文件夹内保留 `msdf-atlas-gen.exe`）。
3. **启动游戏**，打开 DailyRoutines → **界面（Interface）** → **「高清矢量字体」**。
   * 原配置文件 `MtsdfVectorFont.json` **无需删除**，会自动从 Schema v2 迁移至 v3（若原配置启用了独立战斗数字且字体文件存在，会自动将「战斗伤害与标题」切换为「替换」并保留原选字体；其余扩展字体默认「保留原版（高清矢量化）」）。
4. 在第一页 **「字库工坊」** 中确认 6 项字体的「替换 / 保留原版」设置（右侧可直接看实时预览），点击一次 **`生成并应用字库`**：
   * 模块会自动把全部字体统一打包至主字库 Mod（`FFXIV_MTSDF_4K_VectorFont`）；
   * 自动清理多余旧文件，并自动在 Penumbra 中**停用**旧版独立战斗数字 Mod `FFXIV_CombatNumbers_Montserrat_MTSDF`（停用后可在 Penumbra 列表里按需手动删除旧文件夹）。
5. **重启一次游戏**即可生效。

> ℹ️ **关于旧选项「战斗字体仅用于伤害飘字」**：`v3.1.0+` 已彻底移除该选项及全部 FlyText/FontGroup 隔离挂钩。现在「战斗伤害与标题」将统一应用于所有 `Jupiter` 字号（伤害飘字、暴击大数字与艺术标题）；如希望标题保持原版风格，可将该项切换为 **「保留原版」**。

---

### 二、从 v2.2.2 升级到 v3.1.1

1. **关闭游戏**。
2. 下载 `MtsdfVectorFont_DR_LocalModule_v3.1.1.zip`，解压并覆盖原目录中的 `MtsdfVectorFont.dll`（确认同一文件夹内保留 `msdf-atlas-gen.exe`）。
3. **启动游戏**，打开 DailyRoutines → **界面（Interface）** → **「高清矢量字体」**（原名「4K 矢量字体引擎」，底层标识仍为 `MtsdfVectorFont`，原 `MtsdfVectorFont.json` 会自动平滑迁移至 v3）。
4. 若顶部提示检测到旧版冲突 Mod，点击 **`一键禁用冲突 Mod`**。
5. 在 **「字库工坊」** 中确认 6 项字体搭配并点击 **`生成并应用字库`**，完成后**重启一次游戏**即可解锁全部 `v3.1.1` 特性。

---

### 版本变化速查表

| 项目 | v2.2.2 | v3.0.x | v3.1.1 |
| :--- | :--- | :--- | :--- |
| 模块显示名 | `4K 矢量字体引擎` | `高清矢量字体` | **`高清矢量字体`**（保留原配置自动迁移） |
| 字体定制粒度 | 仅 `ChnAXIS` 主字库 | `ChnAXIS` + 独立战斗数字 | **全部 6 类字体独立「替换 / 保留原版」** |
| 字体预览 | 无 | 无 | **真实原版 `sqpack` + 自定义字体实时预览 & 悬停放大对比** |
| 界面排版 | 混合单页 | 双页签（固定像素宽度） | **双页签 + 3 列 DPI 自适应表格 + 蓝/灰状态按钮** |
| Mod 打包方式 | 单主字库 | 主字库 + 独立战斗 Mod（双 Mod） | **统一单主字库 Mod**（自动停用旧独立战斗 Mod） |
| 战斗字体隔离 | 无 | 运行时 FlyText/FontGroup Hook | **已移除全部隔离 Hook**（零异步崩溃隐患） |
| 卸载安全性 | 未保护 | 卸载时 `Flush` 可能触发设备移除 | **无上下文触碰 + 双门限延迟释放**（安全热重载） |

---

## 全新安装快速上手（3 步开箱即用）

> 本项目**不包含**任何商用字体文件或 SE 游戏原版资产，所有矢量图集均在本地由您自己的字体与游戏本地资源即时生成。

### 前置环境
* **XIVLauncherCN / Dalamud** + **Penumbra** + **DailyRoutines**

### 安装步骤
1. 前往 **[Releases](../../releases)** 下载 `MtsdfVectorFont_DR_LocalModule_v3.1.1.zip`，解压到任意固定目录（确保 `MtsdfVectorFont.dll` 和 `msdf-atlas-gen.exe` 位于同一文件夹）。
2. 在游戏内打开 **DailyRoutines** → **本地模块（LocalModules）** → 添加 `MtsdfVectorFont.dll` 并启用，随后进入 **界面（Interface）** → **「高清矢量字体」**。
3. 在 **「字库工坊」** 中为 6 项字体选择 **「替换」** 或 **「保留原版」**，点击 **`生成并应用字库`**（完成后自动启用至 Penumbra），然后**重启一次游戏**即可生效！

---

## 常见问题（FAQ）

* **Q：升级后为什么界面还是旧版本？**
  * 请确认已覆盖 `MtsdfVectorFont.dll` 并**重启游戏**（或在已运行 `v3.1.0+` 的情况下使用 `/xlplugins` 重载 DailyRoutines；仅在 DR 内取消再勾选模块开关不会从磁盘重新读取新 DLL）。
* **Q：旧版独立战斗数字 Mod `FFXIV_CombatNumbers_Montserrat_MTSDF` 需要手动处理吗？**
  * 点击一次「生成并应用字库」后会自动在 Penumbra 中将其停用。停用后您可以放心在 Penumbra 中删除该旧 Mod 文件夹以释放空间。
* **Q：拖动「日常调校」滑块时，普通界面变了但头顶名牌没变化？**
  * 已在拖动滑块及开关实时渲染时自动刷新头顶名牌缓存；如遇特定状态未即时重绘，可点击「日常调校」中的 **`刷新头顶名牌`** 或 **`重新接管渲染`**。
* **Q：想彻底去掉文字外框描边怎么办？**
  * 在「日常调校」中将 **`描边厚度`** 滑到 **`0.00 px`** 即可完全关闭文字描边与光晕，确认满意后点击 **`保存为启动默认`**。
* **Q：6 项字体全部选择「保留原版」还需要 `msdf-atlas-gen.exe` 吗？**
  * 不需要。仅当至少有一项字体选择「替换」为自定义字体时才需要 `msdf-atlas-gen.exe`。
* **Q：如何避免和其他字体 Mod 冲突？**
  * 模块会自动扫描当前 Penumbra 合集中的全部 6 类字体冲突 Mod，并在面板顶部提示，点击 **`一键禁用冲突 Mod`** 并重启游戏即可。

---

## 技术原理简述

| 对比项 | FFXIV 原版 / 传统字体替换 | 本项目 (`MtsdfVectorFont` v3.1) |
| :--- | :--- | :--- |
| 贴图精度 | `1024×1024 B4G4R4A4`（4-bit / 16 级灰阶） | `4096×4096 B8G8R8A8`（8-bit / 256 级多通道真距离场） |
| 缩放与锐度 | 位图双线性插值，放大发虚、小字糊成一团 | GPU `median3` + 屏幕像素级导数抗锯齿 + 双向明暗对比 |
| 描边与光晕 | 低精度位图偏移采样，放大易出锯齿脏边 | 多点 SDF 膨胀采样 + 盒内安全裁剪，`0.00–3.00 px` 无损连续调节 |
| 小字基线稳定性 | 位图无统一对齐 + 顶点着色器强制 `floor` 取整 | 全字号统一 48pt MTSDF + 亚像素顶点着色器，彻底消除 ±1px 跳动 |
| 排版还原度 | 替换字体常丢失字偶距或上下偏位 | 完整解析 OpenType `GPOS`/`kern` 字偶距 + 动态光学垂直居中 |
| 参数调优 | 每次微调都需重做字库并重启游戏 | DX11 着色器原子热替换 + 名牌缓存自动失效，所见即所得 |

完整参考着色器源码见 [`shaders/ffxiv_mtsdf_font.hlsl`](shaders/ffxiv_mtsdf_font.hlsl)。

---

## 从源码编译

需要 **.NET 10 SDK** 及本机已安装的 XIVLauncher / DailyRoutines：

```powershell
dotnet build -c Release src/MtsdfVectorFont/MtsdfVectorFont.csproj
```

如需自定义 Dalamud 或 DailyRoutines 依赖目录，可通过 MSBuild 属性传入：

```powershell
dotnet build -c Release src/MtsdfVectorFont/MtsdfVectorFont.csproj `
  -p:DalamudHooksDir="C:\path\to\Hooks\dev" `
  -p:DailyRoutinesDevDir="C:\path\to\DailyRoutines\Dev"
```

编译产物位于 `src/MtsdfVectorFont/bin/Release/net10.0-windows/MtsdfVectorFont.dll`，如需使用自定义字体替换功能，需将 [msdf-atlas-gen](https://github.com/Chlumsky/msdf-atlas-gen)（MIT License）的 `msdf-atlas-gen.exe` 放在 DLL 同级目录。

---

## 致谢与许可

* 源码基于 **MIT License** 开源（详见 [LICENSE](LICENSE)）。
* 距离场图集生成基于 Viktor Chlumský 开源的 [msdf-atlas-gen](https://github.com/Chlumsky/msdf-atlas-gen)（MIT License）。
* 感谢 [Dalamud](https://github.com/goatcorp/Dalamud)、[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs)、[Penumbra](https://github.com/xivdev/Penumbra) 与 [DailyRoutines](https://github.com/Dalamud-DailyRoutines/DailyRoutines.ModulesLocal) 开源社区。
