# SnapVault 架构与代码规范（严格遵守）

## 1. 技术栈红线（禁止偏离）
- 必须使用 C# (.NET 11, `net11.0-windows10.0.22621.0`) 并开启 `<PublishAot>true</PublishAot>`。
- 严禁引入 Electron、WebView2、WinUI 3、WPF 或 SQLite 数据库。
- UI 窗口一律使用原生 Win32 窗口 + `DwmSetWindowAttribute`（Win11 Acrylic 材质与圆角）+ `Vortice.Direct2D1` 自绘渲染。
- 截屏底层必须使用 `Vortice.DXGI`（Desktop Duplication），严禁使用慢速 GDI `BitBlt` 作为主抓屏通道。
- JSON 序列化必须使用 `System.Text.Json` 源生成器（`[JsonSerializable]`），确保 Native AOT 零裁剪警告。

## 2. 性能与内存约束
- 默认无可见主窗口，仅保留 `HWND_MESSAGE` 后台消息窗口与系统托盘图标。
- 窗口隐藏后延迟 2 秒释放非必要解码位图，并调用 `K32EmptyWorkingSet` 裁剪物理工作集内存。
- 所有 Win32 回调委托（`WndProc`、`SetWinEventHook` 窗口焦点钩子等）必须保存为静态或实例强引用，防止被 GC 回收导致崩溃。
- 涉及鼠标拖动（贴图、便签、拉帘）必须校验左键状态并监听窗口失焦，杜绝拖动粘连。

## 3. 产品与视觉约束
- 保持极简克制：不显示常驻桌面悬浮胶囊，常驻入口仅保留系统托盘与全局快捷键。
- 智能脱敏遮罩仅使用干净的圆角细腻马赛克，严禁在遮罩上叠加“已脱敏”文字或亮色边框。
- 存储目录固定为 `%LOCALAPPDATA%\SnapVault\`，原图文件名不可变（时间戳命名），元数据统一存入轻量 `index.json`。
- 临时库的「连拍自动叠卡」仅在内存渲染层按时间与来源应用分组，严禁修改或移动磁盘上的原始图片文件。

## 4. 每次修改后的验证要求
- 每完成一个模块必须运行 `dotnet build` 验证零编译错误。
- 每个阶段结束必须运行 `dotnet publish -c Release -r win-x64` 验证 Native AOT 编译通过且无 AOT 裁剪错误。

## 5. 增量创新约束
- 所有新增 Win32 事件钩子（如 `SetWinEventHook`）的委托必须静态/强引用防 GC 回收，窗口关闭时必须 `UnhookWinEvent`。
- 「连拍自动叠卡」仅在内存渲染层对 `index.json` 做分组展示，严禁改动或移动磁盘上的原图文件。