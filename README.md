# FFXIV 4K MTSDF Vector Font (`MtsdfVectorFont`)

> **真 GPU MTSDF 矢量字体渲染引擎 + 零 Hook DX11 着色器 240Hz 实时热调（DailyRoutines 本地预编译模块）**

突破《最终幻想14》沿用十余年的 **4-bit 低精度位图字体（`B4G4R4A4`，仅 16 级灰阶）** 与 **非整数缩放发虚** 瓶颈。通过 **8-bit RGBA 多通道真有符号距离场（MTSDF）** + **DX11 屏幕空间自适应抗锯齿（`fwidth`）**，在 4K / 2K 高分屏（尤其是 4K QD-OLED）上实现媲美操作系统原生 TTF 矢量引擎的刀锋锐度与单采样圆润描边。

---

## 核心特性

* **零 Hook 实时 DX11 着色器热调（240Hz 所见即所得）**
  * 内置调用 Windows 系统自带 `d3dcompiler_47.dll`（无需安装 `fxc.exe` / Windows SDK），直接原子替换引擎内存中 **5 个原生文本像素着色器（`Font*PS`）+ 5 个文本顶点着色器（`Font*VS`）** 的 `DirectXObject`（`Font` / `FontEdge` / `FontEmboss` / `FontHighlight` / `FontGlare`）。
  * **零 API Hook、0.000ms 每帧 CPU 开销**，与 OptiScaler / DLSSG 帧生成 / ReShade 100% 无冲突。
  * 在游戏内拖动 **笔画粗细 / 描边厚度 / QD-OLED Gamma / 小字清晰增强** 4 根滑块及切换 **亚像素顶点对齐** 即时生效，无需重启游戏；卸载模块即刻无损还原原版着色器。
* **全字号统一 48pt GPU MTSDF（`yo = 0` + 亚像素顶点对齐）**
  * `ChnAXIS_120 / 140 / 180 / 360`（以及国际服 `AXIS`）全部共享同一套 **48pt 8-bit RGBA MTSDF 矢量图集**，仅占 **8 张 4K 贴图（512 MB）**。
  * 所有字形将垂直偏移烘焙进顶部留白并强制统一 **`yo = 0`**，同时在 5 个 `Font*VS` 顶点着色器中移除 FF14 原版强制逐顶点 `floor()` 取整（`round_ni`），彻底消除小字号（12–16px）因字形外框高度 1px 差异跨整数边界导致的**高矮不一、底边下沉与宽窄抖动**。
* **0.2 秒一键智能光学对齐中英基线**
  * 内置图形化 Windows 字体选择器（支持搜索、任意混搭中文字体 + 西文/数字字体）。
  * 点一下 **「一键智能对齐中英基线」**，0.2 秒自动探测两款字体的真实墨迹顶底与视觉中心，自动算准西文字号比、西文/括号/冒号光学偏移，以及 `《 》` / `« »` 左右对称间距。
* **1:1 无损保留原版 FF14 特色图标与符号**
  * 自动从用户本地 `sqpack` 读取并 Catmull-Rom 双三次高精保留：所有 PUA 游戏图标（豆芽/皇冠/手柄键位/HQ 等）、双层菱形书名号 **`《 》`** 与 **`« »`**、装饰符号（`■ ★ ☆ ※ ♪ ♥ ♦ ♠ ♣`）、圆圈数字与罗马数字（`①..⑳` / `❶..❾` / `Ⅰ..Ⅹ`），且支持界面内按组勾选开关。
* **防误伤魔数协议 + Penumbra IPC 全自动托管**
  * 贴图 `(0, 0)` 像素写入专用加密魔数 `BGRA(244, 93, 167, 254)`，Shader 精准认脸分流——即使同时启用其他 4K 英文字体 Mod（`Jupiter` / `Meidinger` / `TrumpGothic`）也 100% 零误伤。
  * 一键生成后自动通过 Penumbra V5 IPC 注册、刷新并启用至 `Interface` 合集，并自动扫描提醒冲突字体 Mod（**无需用户手动配置 `Default` 合集**）。
* **一键分享预设串（Discord 友好）**
  * 支持将字重、描边、Gamma、中英字号比及偏移参数一键导出为 `MTSDF1:...` 短配置串，发到 Discord 供他人一键导入复刻。

---

## 快速上手（3 步开箱即用）

> 本项目**不包含**任何商用字体文件或 SE 游戏原版资产，全部在本地由你自己的系统字体与 `sqpack` 即时生成。

### 前置依赖
* **XIVLauncherCN / Dalamud** + **Penumbra** + **DailyRoutines**

### 安装步骤
1. 前往右侧 **[Releases](../../releases)** 下载最新 `MtsdfVectorFont_DR_LocalModule_v*.zip`（不到 1 MB），解压到任意固定目录（确保 `MtsdfVectorFont.dll` 和 `msdf-atlas-gen.exe` 在同一文件夹）。
2. 在游戏内打开 **DailyRoutines** → **本地模块（LocalModules）** → 添加 `MtsdfVectorFont.dll` 并启用。
3. 在 DailyRoutines 的 **界面（Interface）** 分类中打开 **「4K MTSDF 矢量字体引擎」**：
   * 确认顶部显示 **`● 生成器已定位`**（若把 `msdf-atlas-gen.exe` 放在其他路径，也可直接点右侧 **`浏览选择 exe...`** 手动指定）；
   * 下拉选择你喜欢的 **中文主字体** 和 **西文/数字副字体**（推荐搭配：`HONOR Sans CN DemiBold` + `Google Sans SemiBold TNum`）；
   * 点击 **「一键智能对齐中英基线 (0.2秒)」**；
   * 点击 **「一键生成 4K MTSDF 字库并自动配置 Penumbra」**（约 50 秒，自动同时启用至 Penumbra `Interface` 与非空 `Default` 合集）；
   * **重启一次游戏**生效；之后随时在游戏内实时拉动 4 根滑块微调字重、描边和 Gamma！

### 常见问题（FAQ）
* **Q：重启游戏后文字糊成红色/灰色发光方块？**
  * 说明当前加载了 MTSDF 图集但未运行 MTSDF 着色器。请更新至 **`v2.2.1+`**（已修复 `ResourceGraph` 大小写哈希导致的实时 Shader 挂接失效，并自动同步配置 Penumbra `Default` 合集）。如果仍异常，请确认模块已启用且顶部显示 `实时 MTSDF 生效中 (PS 5/5 · 亚像素VS(5/5))`，或点击 **`重新挂接 Shader`**。
* **Q：提示找不到 `msdf-atlas-gen.exe`？**
  * DailyRoutines 通过 `LoadFromStream` 加载本地 DLL，`v2.2.1+` 已改为自动解析 `DailyRoutines.json` 中的 `ModuleLocal` 路径定位同目录 `.exe`，也支持在界面里直接点击 **`浏览选择 exe...`** 手动选择。

---

## 技术原理简述

| 对比项 | FFXIV 原版 / 传统 FontChanger | 本项目 (`MtsdfVectorFont`) |
| :--- | :--- | :--- |
| 贴图格式与精度 | `1024×1024 B4G4R4A4`（仅 4-bit / 16 级灰阶） | `4096×4096 B8G8R8A8`（8-bit / 256 级多通道距离场） |
| 缩放算法 | 位图双线性插值（放大发虚、锐角融化） | GPU `median3` + `fwidth` 屏幕物理像素级实时重建 |
| 文字描边 | 多次偏移位图采样（放大毛刺/脏边） | 单次采样真欧氏距离场（TSDF）+ `sd=0` 零底噪门控 |
| 小字基线稳定性 | 位图无对齐 + `Font*VS` 强制 `floor` 易跳动 | 全字号统一 48pt MTSDF + `yo = 0` + 亚像素 `Font*VS` 零跳变 |
| 参数调优 | 改字重/描边需重做整套图集并重启 | DX11 `DirectXObject` 原子热替换，10ms 实时预览 |

完整参考着色器源码见 [`shaders/ffxiv_mtsdf_font.hlsl`](shaders/ffxiv_mtsdf_font.hlsl)。

---

## 从源码编译

需要 **.NET 10 SDK** 及本机已安装的 XIVLauncherCN / DailyRoutines：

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
