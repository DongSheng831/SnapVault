# SnapVault

原生 Windows 11 极速轻量截屏、矢量标注、废话一刀折叠、桌面贴图与临时存放库工具。基于 C# (.NET 11 Native AOT)、DXGI Desktop Duplication 与 Direct2D1 构建，默认后台托盘静默运行。

## 直接下载（免安装）

前往 [GitHub Releases](https://github.com/DongSheng831/SnapVault/releases/latest) 下载单文件可执行程序 `SnapVault.exe`（Windows 10/11 x64 Native AOT 编译，**无需安装 .NET 运行时**，双击即可后台运行，左键单击系统托盘图标或按 `Alt+Shift+S` 打开控制面板）。

## 效果预览

### 1. 软件控制面板 & 全链路操作提示 (HUD)
Win11 Acrylic 自绘主控台，整合 2×3 快捷工作台、快捷键冲突检测/录制、偏好开关与最近操作动态；每次截图、折叠、OCR、贴图或设置变更均会在右下角弹出不抢焦点、鼠标穿透的操作提示。

![SnapVault 控制面板与操作提示](docs/images/01-control-panel-hud.png)

### 2. 截屏矢量标注 · 智能脱敏 · 废话“一刀折叠”
标注态下自动识别手机号/邮箱/密钥并打上圆角细腻马赛克（点击可单独还原），按住 `Ctrl` 纵向拖选冗余内容即可预览并一刀裁剪吸合。

![截屏标注与一刀折叠](docs/images/02-capture-fold-redact.png)

### 3. 一刀折叠 + 极简装裱导出成品
Direct2D 离屏将选区上下两段无缝吸合，并在接缝处绘制极简波浪折痕线；配合极简装裱一键生成圆角阴影渐变底板分享图，`Ctrl+Z` 可随时撤销恢复原图。

![一刀折叠与极简装裱成品](docs/images/04-clean-share-fold.png)

### 4. 临时存放库 · 桌面贴图拉帘比对 · 毛玻璃便签
支持多选横向/纵向拼图、OCR 关键词秒搜、跨应用拖出投递，以及支持左右拉帘/差值比对、贴图内划词复制与滚轮缩放的桌面贴图和毛玻璃便签。

![临时存放库与桌面贴图便签](docs/images/03-vault-pins-notes.png)

## 默认快捷键

### 全局快捷键（默认 Alt 系）

| 功能 | 默认快捷键 | 说明 |
| --- | --- | --- |
| 开始截图 | `Alt+A` | 框选/窗口智能吸附截图 |
| 连拍上次区域 | `Alt+Shift+A` | 一键重复截取上次选区并复制 |
| 无图秒提字 | `Alt+T` | 框选后直接离线 OCR 提取文字/表格，不存图片 |
| 万物皆可钉 | `Alt+P` | 将剪贴板图片或文本钉在桌面（贴图/毛玻璃便签） |
| 临时存放库 | `Alt+Space` | 呼出/隐藏右侧滑出式截图库（默认关闭边缘悬停防误触，可在软件面板或托盘按需开启） |
| 无痕模式 | `Alt+Shift+I` | 切换无痕模式（开启后新截图仅进剪贴板，不落盘） |
| 软件控制面板 | `Alt+Shift+S` | 打开/收起软件主控面板（亦支持左键单击托盘图标直达） |

> 可通过软件控制面板或系统托盘右键「自定义快捷键」一键切换预设（**避让 QQ/微信 `F1–F4/F6/F7`**、**`Ctrl+Shift` 系**）或重新录制任意快捷键。每次截图、OCR、贴图、复制或设置变更均会在屏幕右下角弹出非抢焦点亚克力操作提示（HUD）。

### 截图选区与贴图内快捷操作

- **选区标注**：`R` / `1` 矩形、`A` / `2` 箭头、`M` / `3` 马赛克、`N` / `4` 序号气泡、`L` / `5` 聚光灯、`Ctrl+纵向拖选` 废话一刀折叠（Fold-Cut）、`S` 智能脱敏、`F` 极简装裱（`T` 或右键换色）、`C` 复制色值、`P` 贴图、`O` OCR、`G` 滚动长截图、`Ctrl+Z` / 右键撤销、`Enter` / 双击确认复制
- **桌面贴图**：`D` 切换比对模式（普通 / 差值比对 / 拉帘比对）、`T` 开关贴图内划词复制、滚轮缩放、`Ctrl+滚轮` 调透明度、`0` 还原 100%、双击或 `Esc` 关闭

## 编译与发布

环境要求：**.NET 11 SDK** 与 **Visual Studio C++ 桌面开发工具链**（Native AOT 链接需要 MSVC）。

```powershell
# 开发编译
dotnet build

# Native AOT 单文件 Release 发布
dotnet publish -c Release -r win-x64

# 发布产物路径
# bin\Release\net11.0-windows10.0.22621.0\win-x64\publish\SnapVault.exe

# 运行 Phase 6 全量体检（AOT 序列化 + GDI/USER/句柄/显存 50 次连拍压测）
.\bin\Release\net11.0-windows10.0.22621.0\win-x64\publish\SnapVault.exe --verify-phase6
```

## 缓存与数据目录

所有配置、历史原图与缓存均保存在 `%LOCALAPPDATA%\SnapVault\`：

- `settings.json`：快捷键映射、无痕模式与启动清理配置
- `index.json`：截图元数据、OCR 文本索引与矢量标注数据
- `captures\`：不可变时间戳命名原图（`yyyyMMdd_HHmmss_fff.png`）
- `thumbs\`：用于临时存放库展示的 300px 缩略图缓存
- `exports\`：带矢量标注或极简装裱效果的导出合成图缓存

> 默认清理策略：未星标截图最多保留 **50 张** 或 **72 小时**，星标截图永久保留；无痕模式下新截图不写入磁盘。

