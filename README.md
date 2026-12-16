# FFXIV 高清矢量字体（`MtsdfVectorFont` v3.0）

> **全游戏真 GPU MTSDF 矢量字体引擎 + 零 Hook DX11 实时微调（DailyRoutines 本地预编译模块）**

彻底突破《最终幻想14》原版 **4-bit 低精度位图字库（`B4G4R4A4`，仅 16 级灰阶）** 与 **高分屏缩放发虚、描边锯齿、小字跳动** 的限制。通过 **8-bit RGBA 多通道有符号距离场（MTSDF）** 与 **DX11 实时着色器接管**，让游戏内的中文正文、西文数字、快捷栏键位、界面标题与头顶名牌在 **1080p / 2K / 4K（含 OLED/QD-OLED）** 显示器上都拥有原生矢量字体般的锐利边缘与圆润描边。

---

## v3.0 核心特性

* **全新双页签极简体验（「字库工坊」+「日常调校」）**
  * **「字库工坊」**：集中管理所有需要重新生成并重启生效的字库配置。支持搜索系统已安装字体，也支持点击 **`浏览…`** 直接选用电脑任意文件夹中的 `.ttf` / `.otf` / `.ttc` 字体文件。
  * **一键全自动构建**：点击 **`生成并应用字库`** 时，自动先完成中英基线光学校准（除非您在高级区手动微调过偏移），随后按改动范围智能执行**完整生成（约 25 秒）**或**仅快速更新战斗数字（约 3 秒）**，并自动注册启用至 Penumbra。
  * **「日常调校」**：集中管理所有即时生效的选项（`4K 锐利` / `2K 柔和` / `纤细轻量` 预设高亮、4 项直观渲染滑块、快捷栏/飘字即时开关），拖动滑块后**界面文字与头顶名牌立刻同步更新**，确认满意后点击 **`保存为启动默认`** 即可固化至 Mod。
* **全游戏字体高清覆盖与精确隔离**
  * **主字库 48pt 统一 MTSDF**：`ChnAXIS_120 / 140 / 180 / 360`（以及国际服 `AXIS`）共享同一套 4K 高清图集。
  * **统一快捷栏键位字体（即时开关）**：突破国服客户端字符回退限制，让快捷栏上的字母（`Q E R F`）、组合键（`a1`、`M4`、`M5`、`=`）与数字保持统一的矢量字体风格，中文键位（如 `空格`、`回车`）仍干净保留中文字体。
  * **原版扩展字体 100% 原生字形矢量化**：将游戏原生 `MiedingerMid`、`Meidinger`、`TrumpGothic`、`Jupiter` 通过 L2 AA-EDT 转为矢量渲染，保持原版美术字形神韵同时消除放大锯齿。
  * **独立战斗伤害数字 Mod（可选）**：单独打包至 `font2.tex`（国服 `texCount = 3` 安全分页，零崩溃），并支持勾选 **`战斗字体仅用于伤害飘字`**，将独立字体严格限定于伤害飘字，成就面板与角色面板等界面保持原版数字。
* **新一代实时 DX11 渲染与名牌实时响应**
  * **真矢量膨胀描边（`0.00–3.00 px`）**：多点 SDF 膨胀采样同时作用于 `FontEdgePS` 实心描边与 `FontGlarePS` 柔和光晕，拖到 `0.00 px` 可彻底关闭描边。
  * **头顶名牌（NamePlate）实时矢量一致绘制**：全名牌统一走实时矢量渲染并自动刷新烘焙缓存，彻底消除多人主城名牌描边粗细不一与糊边问题，拖动参数后名牌与界面同步即时更新。
  * **双向明暗对比 + 亚像素顶点对齐**：按前景色明暗双向补偿 sRGB 混合（浅字不发虚、深字不粘连），并移除原版顶点着色器 `round_ni` 强行取整，消除小字号 ±1px 跳动。
* **100% 还原原生 TTF / OTF 排版**
  * 完整提取 OpenType `GPOS`（含 `ValueFormat2` 与 `ZHS`/`CHN`/`JAN` 语言表）及 `kern` 字偶距表，按游戏原生 64 位二分格式精确排序写入 `.fdt`。
  * 自动计算所选中文字体墨迹光学中心以适配游戏行盒垂直居中，放宽负左侧留白（负 LSB）保留，并 1:1 无损保留原版豆芽/皇冠图标、《》书名号、装饰符号与圆圈/罗马数字。

---

## 从 v2.2.2 升级到 v3.0 使用说明

### 升级前必读
* **配置无缝保留**：v3.0 在 DailyRoutines 列表中的显示名称已调整为 **「高清矢量字体」**（原「4K 矢量字体引擎」），底层模块标识仍为 `MtsdfVectorFont`，您原有的配置文件 `MtsdfVectorFont.json` **无需删除**。首次启动会自动把 v2.2.2 的旧渲染参数（`Gamma` / `SmallBoost` / `EdgeThreshold` / `OriginShiftX`）平滑迁移到 v3.0 新曲线。
* **为何建议重新生成一次字库**：v2.2.2 仅构建了中文主字库（`ChnAXIS`）；v3.0 新增了快捷栏/界面扩展字体矢量化、独立战斗数字 Mod 分页隔离、`GPOS` 字偶距增强与全新静态启动着色器。重新生成一次即可解锁全部 v3.0 特性。

### 4 步完成升级
1. **覆盖模块文件**
   * 前往 **[Releases](../../releases)** 下载最新的 `MtsdfVectorFont_DR_LocalModule_v3.0.1.zip`。
   * 解压并覆盖原目录下的 `MtsdfVectorFont.dll`（确认同一文件夹内仍保留 `msdf-atlas-gen.exe`）。
2. **重载 DailyRoutines 插件**
   * 如果游戏正在运行，请在游戏聊天框输入 **`/xlplugins`**，找到 **DailyRoutines** 并点击**重新加载（Reload）**（或重启一次游戏）。
   * > ⚠️ 注意：`DailyRoutines` 本地模块是从内存加载的，仅在插件内勾选/取消模块复选框**不会**从磁盘重新读取新版 `MtsdfVectorFont.dll`。
3. **打开「高清矢量字体」重建字库**
   * 打开 DailyRoutines → **界面（Interface）** → **「高清矢量字体」**。
   * 如果顶部显示检测到旧版冲突 Mod，点击 **`一键禁用冲突 Mod`**。
   * 在第一页 **「字库工坊」** 中确认您的中文字体、西文字体（及可选的战斗数字字体），直接点击 **`生成并应用字库`**（约 25 秒，会自动完成中英基线校准、全套字库生成并自动启用至 Penumbra）。
4. **重启一次游戏生效**
   * 生成完成后重启一次游戏即可生效。之后随时切到第二页 **「日常调校」** 实时微调画面，调好后点一次 **`保存为启动默认`** 即可在下次启动游戏时直接生效。

### v2.2.2 → v3.0 主要变化速查

| 项目 | v2.2.2 | v3.0 |
| :--- | :--- | :--- |
| 模块显示名 | `4K 矢量字体引擎` | **`高清矢量字体`**（保留原 `MtsdfVectorFont` 配置） |
| 界面结构 | 混合布局（实时参数与字库设置交叉） | **双页签**：第一页「字库工坊」/ 第二页「日常调校」 |
| 字体选择 | 仅系统已安装字体下拉框 | 系统字体搜索下拉框 + **`浏览…`** 任意本地字体文件 |
| 校准与构建 | 手动先点校准，再自选构建方式 | **一键全自动**：自动基线校准 + 智能决定完整/快速构建 |
| 覆盖范围 | 仅 `ChnAXIS` 主字库 | `ChnAXIS` + 快捷栏键位统一 + 原版界面字体 + 独立战斗数字 |
| 实时调校 | 仅作用于普通 2D 界面，描边范围受限 | `0.00–3.00 px` 真膨胀描边 + **头顶名牌实时同步更新** + `保存为启动默认` |

---

## 全新安装快速上手（3 步开箱即用）

> 本项目**不包含**任何商用字体文件或 SE 游戏原版资产，所有矢量图集均在本地由您自己的字体与游戏本地资源即时生成。

### 前置环境
* **XIVLauncherCN / Dalamud** + **Penumbra** + **DailyRoutines**

### 安装步骤
1. 前往 **[Releases](../../releases)** 下载最新 `MtsdfVectorFont_DR_LocalModule_v3.0.1.zip`，解压到任意固定目录（确保 `MtsdfVectorFont.dll` 和 `msdf-atlas-gen.exe` 位于同一文件夹）。
2. 在游戏内打开 **DailyRoutines** → **本地模块（LocalModules）** → 添加 `MtsdfVectorFont.dll` 并启用，随后进入 **界面（Interface）** → **「高清矢量字体」**。
3. 在 **「字库工坊」** 中选择喜欢的 **中文字体**、**西文与数字字体**（可选开启 **独立战斗伤害数字**），点击 **`生成并应用字库`**（约 25 秒自动完成校准、构建并启用至 Penumbra），然后**重启一次游戏**即可生效！

---

## 常见问题（FAQ）

* **Q：更新 DLL 后界面没变化、还是旧面板？**
  * 请在游戏内使用 `/xlplugins` **重新加载 DailyRoutines 插件**（仅在 DR 列表里取消再勾选模块不会从磁盘重新加载新版本 DLL）。
* **Q：拖动「日常调校」滑块时，普通界面变了但头顶名牌没变化？**
  * v3.0 已在拖动滑块及开关实时渲染时自动刷新头顶名牌缓存；如遇到特定状态未即时重绘，可点击「日常调校」中的 **`刷新头顶名牌`** 或 **`重新接管渲染`**。
* **Q：想彻底去掉文字外框描边怎么办？**
  * 在「日常调校」中将 **`描边厚度`** 滑到 **`0.00 px`** 即可完全关闭文字描边与光晕，确认满意后点击 **`保存为启动默认`**。
* **Q：提示找不到 `msdf-atlas-gen.exe`？**
  * 请确认 `msdf-atlas-gen.exe` 与 `MtsdfVectorFont.dll` 放在同一目录；也可以直接在提示行右侧点击 **`浏览选择工具…`** 手动指定路径。
* **Q：如何避免和其他字体 Mod 冲突？**
  * 模块会自动扫描当前 Penumbra 合集中的冲突字体 Mod，并在面板顶部提示，点击 **`一键禁用冲突 Mod`** 并重启游戏即可。

---

## 技术原理简述

| 对比项 | FFXIV 原版 / 传统字体替换 | 本项目 (`MtsdfVectorFont` v3.0) |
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

编译产物位于 `src/MtsdfVectorFont/bin/Release/net10.0-windows/MtsdfVectorFont.dll`，运行时需将 [msdf-atlas-gen](https://github.com/Chlumsky/msdf-atlas-gen)（MIT License）的 `msdf-atlas-gen.exe` 放在 DLL 同级目录。

---

## 致谢与许可

* 源码基于 **MIT License** 开源（详见 [LICENSE](LICENSE)）。
* 距离场图集生成基于 Viktor Chlumský 开源的 [msdf-atlas-gen](https://github.com/Chlumsky/msdf-atlas-gen)（MIT License）。
* 感谢 [Dalamud](https://github.com/goatcorp/Dalamud)、[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs)、[Penumbra](https://github.com/xivdev/Penumbra) 与 [DailyRoutines](https://github.com/Dalamud-DailyRoutines/DailyRoutines.ModulesLocal) 开源社区。
