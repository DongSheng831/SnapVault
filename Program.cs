using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SnapVault.Capture;
using SnapVault.Core;
using SnapVault.Native;
using SnapVault.UI;
using SnapVault.Vault;

namespace SnapVault;

internal static unsafe class Program
{
    private const string MessageWindowClassName = "SnapVault_MessageHost";
    private const string BroadcastListenerClassName = "SnapVault_BroadcastListener";
    private const string SingleInstanceMutexName = @"Local\SnapVault_SingleInstance_Mutex_v1";

    private const uint WM_APP_TRAY = Win32.WM_APP + 1;
    private const uint WM_APP_HOTKEY_RECORD_COMPLETE = Win32.WM_APP + 2;
    private const uint WM_APP_UI_DISPATCH = Win32.WM_APP + 3;
    private const nuint EdgeTriggerTimerId = 0x7F10;

    // Strong static references so GC never collects WndProc / EnumWindows delegates.
    private static readonly Win32.WndProcDelegate s_wndProc = WndProc;
    private static readonly Win32.WndProcDelegate s_broadcastWndProc = BroadcastWndProc;
    private static readonly Win32.EnumWindowsProc s_enumWindowsProc = EnumWindowsCallback;
    private static readonly ConcurrentQueue<Action> s_uiDispatchQueue = new();
    private static readonly List<nint> s_enumMatchedHwnds = new();
    private static uint s_enumTargetPid;
    private static string s_enumTargetClassName = string.Empty;

    private static nint s_messageHwnd;
    private static uint s_msgTaskbarCreated;
    private static uint s_msgActivateExisting;

    private static HotkeyManager? s_hotkeyManager;
    private static TrayManager? s_trayManager;
    private static DxgiCapturer? s_capturer;
    private static WindowDetector? s_windowDetector;
    private static VaultStore? s_vaultStore;
    private static OcrBackgroundQueue? s_ocrQueue;
    private static ClipboardDragHelper? s_clipboardHelper;
    private static FloatingVaultWindow? s_floatingVault;
    private static FeedbackToastWindow? s_feedbackToast;
    private static ControlPanelWindow? s_controlPanel;
    private static CaptureOverlayWindow? s_activeOverlay;
    private static ScrollCaptureSession? s_activeScrollSession;
    private static CapturedScreen? s_activeCapturedScreen;
    private static AppSettings? s_settings;

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                DiagnosticsLog.Error("AppDomain", $"UnhandledException(terminating={e.IsTerminating})", ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            DiagnosticsLog.Error("TaskScheduler", "UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        // Force Per-Monitor V2 DPI awareness before creating any window or querying monitor metrics.
        Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        if (args.Length > 0)
        {
            if (string.Equals(args[0], "--verify-phase2", StringComparison.OrdinalIgnoreCase))
            {
                return RunPhase2Verification();
            }
            if (string.Equals(args[0], "--verify-phase3", StringComparison.OrdinalIgnoreCase))
            {
                return RunPhase3Verification();
            }
            if (string.Equals(args[0], "--verify-phase4", StringComparison.OrdinalIgnoreCase))
            {
                return RunPhase4Verification();
            }
            if (string.Equals(args[0], "--verify-phase5", StringComparison.OrdinalIgnoreCase))
            {
                return RunPhase5Verification();
            }
            if (string.Equals(args[0], "--verify-phase6", StringComparison.OrdinalIgnoreCase))
            {
                return RunPhase6Verification();
            }
            if (string.Equals(args[0], "--capture-ui", StringComparison.OrdinalIgnoreCase))
            {
                return RunStandaloneCaptureUi();
            }
        }

        using var singleInstance = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            uint activateMsg = Win32.RegisterWindowMessageW("SnapVault_ActivateExisting_v1");
            if (activateMsg != 0)
            {
                Win32.PostMessageW((nint)0xFFFF, activateMsg, 0, 0);
            }
            return 0;
        }

        AppPaths.EnsureDirectories();
        AppSettings settings = AppSettings.Load();

        s_msgTaskbarCreated = Win32.RegisterWindowMessageW("TaskbarCreated");
        s_msgActivateExisting = Win32.RegisterWindowMessageW("SnapVault_ActivateExisting_v1");

        nint hInstance = Win32.GetModuleHandleW(null);
        nint hwnd = CreateMessageWindow(hInstance);
        if (hwnd == 0)
        {
            return 1;
        }
        s_messageHwnd = hwnd;
        nint broadcastHwnd = CreateBroadcastListenerWindow(hInstance);

        int oleHr = Win32.OleInitialize(0);
        try
        {
            using var hotkeyManager = new HotkeyManager(hwnd, settings);
            using var trayManager = new TrayManager(hwnd, WM_APP_TRAY, settings);
            using var capturer = new DxgiCapturer();
            var windowDetector = new WindowDetector();
            using var vaultStore = new VaultStore(settings.ClearUnstarredOnStartup);
            using var ocrQueue = new OcrBackgroundQueue(vaultStore);
            vaultStore.AttachOcrQueue(ocrQueue);
            using var clipboardHelper = new ClipboardDragHelper(hwnd, vaultStore, settings);
            using var floatingVault = new FloatingVaultWindow(vaultStore, clipboardHelper, settings);
            using var feedbackToast = new FeedbackToastWindow(() => s_floatingVault is { IsVisible: true });
            ActionFeedbackHub.Initialize(PostToUiThread, feedbackToast, trayManager, settings);
            using var controlPanel = new ControlPanelWindow(vaultStore, hotkeyManager, settings);

            DiagnosticsLog.Info(
                "Startup",
                $"pid={Environment.ProcessId}, uiThread={Environment.CurrentManagedThreadId}, hwnd=0x{hwnd:X}, isElevated={AutoStartScheduler.IsCurrentProcessElevated()}, oleInitializeHr=0x{oleHr:X8}");

            if (oleHr < 0)
            {
                trayManager.ShowNotification(
                    "OLE 初始化失败",
                    $"OleInitialize 返回 0x{oleHr:X8}，跨应用拖拽可能不可用。",
                    isWarning: true);
            }

            s_hotkeyManager = hotkeyManager;
            s_trayManager = trayManager;
            s_capturer = capturer;
            s_windowDetector = windowDetector;
            s_vaultStore = vaultStore;
            s_ocrQueue = ocrQueue;
            s_clipboardHelper = clipboardHelper;
            s_floatingVault = floatingVault;
            s_feedbackToast = feedbackToast;
            s_controlPanel = controlPanel;
            s_settings = settings;

            // Backfill OCR text for any historical captures in index.json on a low-priority background thread.
            ocrQueue.EnqueueMissingHistoryEntries();

            // Pre-warm DXGI Desktop Duplication sessions so hotkey capture stays under 10ms.
            try
            {
                capturer.WarmUp();
            }
            catch
            {
                // Lazy warm-up will retry on first capture if desktop wasn't ready yet.
            }

            BindEvents(hotkeyManager, trayManager, floatingVault, controlPanel, clipboardHelper, settings);
            Win32.SetTimer(hwnd, EdgeTriggerTimerId, 50, 0);

            IReadOnlyList<HotkeyConflictInfo> startupConflicts = hotkeyManager.RegisterAll();
            if (startupConflicts.Count > 0)
            {
                string summary = string.Join("；", startupConflicts.Select(c => c.Description));
                ActionFeedbackHub.Notify(
                    FeedbackLevel.Warning,
                    "快捷键冲突提醒",
                    $"{summary}。可在软件面板「快捷键管理」中切换预设或重新录制。",
                    durationMs: 5500,
                    key: "hotkey-conflict",
                    forceTrayBalloon: true);
            }
            else
            {
                ActionFeedbackHub.Notify(
                    FeedbackLevel.Info,
                    "SnapVault 已在后台就绪",
                    $"按 {settings.Hotkeys.Capture.FormatDisplay()} 截图 · {settings.Hotkeys.OpenPanel.FormatDisplay()} 打开软件面板 · 单击托盘直达",
                    durationMs: 3600,
                    key: "startup");
            }

            // Trim idle working set after startup initialization.
            MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);

            while (Win32.GetMessageW(out Win32.MSG msg, 0, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessageW(ref msg);
            }

            return 0;
        }
        finally
        {
            ActionFeedbackHub.Shutdown();
            Win32.KillTimer(hwnd, EdgeTriggerTimerId);
            MemoryTrimmer.CancelScheduledTrim();
            s_activeScrollSession?.Dispose();
            s_activeScrollSession = null;
            PinWindow.DisposeAll();
            TextNotePinWindow.DisposeAll();
            s_activeOverlay?.Dispose();
            s_activeOverlay = null;
            s_activeCapturedScreen?.Dispose();
            s_activeCapturedScreen = null;
            s_controlPanel = null;
            s_feedbackToast = null;
            s_floatingVault = null;
            s_clipboardHelper = null;
            s_ocrQueue = null;
            s_vaultStore = null;
            s_settings = null;
            s_capturer = null;
            s_windowDetector = null;
            s_hotkeyManager = null;
            s_trayManager = null;
            s_messageHwnd = 0;
            if (broadcastHwnd != 0)
            {
                Win32.DestroyWindow(broadcastHwnd);
                Win32.UnregisterClassW(BroadcastListenerClassName, hInstance);
            }
            Win32.DestroyWindow(hwnd);
            Win32.UnregisterClassW(MessageWindowClassName, hInstance);
            if (oleHr >= 0)
            {
                Win32.OleUninitialize();
            }
            GC.KeepAlive(singleInstance);
        }
    }

    private static void BindEvents(
        HotkeyManager hotkeyManager,
        TrayManager trayManager,
        FloatingVaultWindow floatingVault,
        ControlPanelWindow controlPanel,
        ClipboardDragHelper clipboardHelper,
        AppSettings settings)
    {
        void HandleActionTriggered(HotkeyAction action)
        {
            switch (action)
            {
                case HotkeyAction.Capture:
                    StartCaptureSession(trayManager, settings, CaptureMode.Standard);
                    return;

                case HotkeyAction.QuickOcr:
                    StartCaptureSession(trayManager, settings, CaptureMode.SilentOcr);
                    return;

                case HotkeyAction.PinAnything:
                    HandlePinAnything(trayManager);
                    return;

                case HotkeyAction.RepeatLastCapture:
                    RunRepeatLastCapture(trayManager, settings);
                    return;

                case HotkeyAction.TempVault:
                    floatingVault.ToggleVisibility();
                    return;

                case HotkeyAction.ToggleIncognito:
                    settings.StealthMode = !settings.StealthMode;
                    AppSettings.Save(settings);
                    trayManager.SetStealthMode(settings.StealthMode);
                    floatingVault.InvalidateIfVisible();
                    controlPanel.InvalidateIfVisible();
                    ActionFeedbackHub.Notify(
                        settings.StealthMode ? FeedbackLevel.Stealth : FeedbackLevel.Info,
                        settings.StealthMode ? "已开启无痕模式" : "已退出无痕模式",
                        settings.StealthMode ? "新截图仅进剪贴板不落盘" : "新截图将正常归档",
                        key: "stealth");
                    return;

                case HotkeyAction.OpenPanel:
                    controlPanel.ToggleVisibility();
                    return;
            }
        }

        void ApplyHotkeyPreset(HotkeyPreset preset)
        {
            IReadOnlyList<HotkeyConflictInfo> conflicts = hotkeyManager.ApplyPreset(preset);
            string presetTitle = preset switch
            {
                HotkeyPreset.AltDefault => "默认 Alt 系",
                HotkeyPreset.FunctionKeys => "避让 QQ/微信 (F1–F7)",
                HotkeyPreset.CtrlShift => "Ctrl+Shift 系",
                _ => preset.ToString()
            };
            if (conflicts.Count == 0)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Success, "快捷键预设已切换", $"已切换至「{presetTitle}」并保存配置", key: "hotkey-preset");
            }
            else
            {
                string detail = string.Join("；", conflicts.Select(c => c.Description));
                ActionFeedbackHub.Notify(FeedbackLevel.Warning, "预设切换存在冲突", detail, durationMs: 4500, key: "hotkey-preset");
            }
            controlPanel.InvalidateIfVisible();
        }

        void StartHotkeyRecording(HotkeyAction action)
        {
            string name = HotkeyManager.GetActionDisplayName(action);
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                $"正在录制「{name}」快捷键",
                "请直接按下目标组合键，按 Esc 取消（15 秒超时）",
                durationMs: -1,
                key: "hotkey-record");
            if (!hotkeyManager.StartRecording(action, WM_APP_HOTKEY_RECORD_COMPLETE))
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Error, "录制失败", "无法安装全局键盘钩子", key: "hotkey-record");
            }
            controlPanel.InvalidateIfVisible();
        }

        void CheckAllHotkeyConflicts()
        {
            IReadOnlyList<HotkeyConflictInfo> conflicts = hotkeyManager.CheckAllConflicts();
            if (conflicts.Count == 0)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Success, "快捷键检测通过", "当前全部 7 组快捷键均已成功注册，无任何冲突", key: "hotkey-check");
            }
            else
            {
                string detail = string.Join("；", conflicts.Select(c => c.Description));
                ActionFeedbackHub.Notify(FeedbackLevel.Warning, $"发现 {conflicts.Count} 处快捷键冲突", detail, durationMs: 4800, key: "hotkey-check");
            }
            controlPanel.InvalidateIfVisible();
        }

        void SetStealthMode(bool enabled)
        {
            settings.StealthMode = enabled;
            AppSettings.Save(settings);
            trayManager.SetStealthMode(enabled);
            floatingVault.InvalidateIfVisible();
            controlPanel.InvalidateIfVisible();
            ActionFeedbackHub.Notify(
                enabled ? FeedbackLevel.Stealth : FeedbackLevel.Info,
                enabled ? "已开启无痕模式" : "已关闭无痕模式",
                enabled ? "托盘图标已标记紫点，新截图不落盘" : "新截图将正常归档",
                key: "stealth");
        }

        void SetClearUnstarredOnStartup(bool enabled)
        {
            settings.ClearUnstarredOnStartup = enabled;
            AppSettings.Save(settings);
            controlPanel.InvalidateIfVisible();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                "启动清理策略已更新",
                enabled ? "已开启：重启时自动清空未星标截图" : "已关闭：重启时保留未星标截图",
                key: "pref-startup-clear");
        }

        void SetAutoStart(bool enable)
        {
            AutoStartResult result = AutoStartScheduler.SetEnabled(enable);
            if (result.CancelledByUser)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Warning, "已取消开机自启设置", "用户取消了 UAC 授权", key: "pref-autostart");
                controlPanel.RefreshAutoStartState();
                return;
            }

            ActionFeedbackHub.Notify(
                result.Success ? FeedbackLevel.Success : FeedbackLevel.Error,
                "开机自启",
                result.Message,
                key: "pref-autostart");
            controlPanel.RefreshAutoStartState();
        }

        hotkeyManager.HotkeyPressed += HandleActionTriggered;
        trayManager.ActionRequested += HandleActionTriggered;
        controlPanel.ActionRequested += HandleActionTriggered;

        trayManager.PresetSelected += ApplyHotkeyPreset;
        controlPanel.PresetSelected += ApplyHotkeyPreset;

        trayManager.RecordHotkeyRequested += StartHotkeyRecording;
        controlPanel.RecordHotkeyRequested += StartHotkeyRecording;

        controlPanel.CancelRecordRequested += () =>
        {
            hotkeyManager.CancelRecording();
            ActionFeedbackHub.Notify(FeedbackLevel.Info, "已取消快捷键录制", "保留原有快捷键配置", key: "hotkey-record");
            controlPanel.InvalidateIfVisible();
        };

        hotkeyManager.RecordingCompleted += result =>
        {
            ActionFeedbackHub.Notify(
                result.Success ? FeedbackLevel.Success : (result.Cancelled ? FeedbackLevel.Info : FeedbackLevel.Warning),
                result.Success ? "快捷键已更新" : (result.Cancelled ? "已取消录制" : "快捷键冲突"),
                result.Message,
                key: "hotkey-record");
            controlPanel.InvalidateIfVisible();
        };

        trayManager.CheckConflictsRequested += CheckAllHotkeyConflicts;
        controlPanel.CheckConflictsRequested += CheckAllHotkeyConflicts;
        controlPanel.ResetDefaultHotkeysRequested += () => ApplyHotkeyPreset(HotkeyPreset.AltDefault);

        trayManager.StealthModeToggled += SetStealthMode;
        controlPanel.StealthModeToggled += SetStealthMode;
        floatingVault.StealthModeChanged += enabled =>
        {
            trayManager.SetStealthMode(enabled);
            controlPanel.InvalidateIfVisible();
        };

        floatingVault.OpenControlPanelRequested += () => controlPanel.Show();

        floatingVault.SecondaryEditRequested += entry =>
        {
            StartSecondaryEditSession(entry, trayManager, floatingVault);
        };

        floatingVault.PinCardRequested += entry =>
        {
            if (s_vaultStore is not null &&
                s_vaultStore.EnsureComposedExport(entry, out byte[] bgra, out int w, out int h, out string filePath))
            {
                s_clipboardHelper?.CopyImageToClipboard(bgra, w, h, filePath);
                var pin = new PinWindow(bgra, w, h, capturer: s_capturer, ocrQueue: s_ocrQueue, clipboardHelper: s_clipboardHelper);
                pin.Show();
                ActionFeedbackHub.Notify(
                    FeedbackLevel.Success,
                    "已生成桌面贴图",
                    $"{w}×{h} 已钉在桌面并复制 · 滚轮缩放 / D 切换比对",
                    key: "pin-create");
            }
        };

        floatingVault.OcrCopyRequested += entry =>
        {
            if (!string.IsNullOrWhiteSpace(entry.OcrText))
            {
                bool ok = CaptureOverlayWindow.CopyUnicodeTextToClipboard(entry.OcrText);
                string msg = ok ? $"已复制 {entry.OcrText.Length} 字到剪贴板" : "剪贴板写入失败";
                ActionFeedbackHub.Notify(ok ? FeedbackLevel.Success : FeedbackLevel.Error, "离线 OCR 提取", msg, key: "ocr-status");
                floatingVault.ShowExternalToast(msg);
                return;
            }

            if (s_vaultStore is not null &&
                s_vaultStore.EnsureComposedExport(entry, out byte[] bgra, out int w, out int h, out _))
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Info, "正在离线识别文字…", $"{w}×{h} 图像识别中", durationMs: -1, key: "ocr-status");

                void HandleVaultOcrResult(bool ocrAvailable, string text)
                {
                    if (!ocrAvailable || string.IsNullOrWhiteSpace(text))
                    {
                        ActionFeedbackHub.Notify(FeedbackLevel.Info, "离线 OCR 完成", "未识别到文字", key: "ocr-status");
                        floatingVault.ShowExternalToast("未识别到文字");
                        return;
                    }

                    bool copied = CaptureOverlayWindow.CopyUnicodeTextToClipboard(text);
                    s_vaultStore?.UpdateOcrText(entry.Id, text, markCompleted: true);
                    ActionFeedbackHub.Notify(
                        copied ? FeedbackLevel.Success : FeedbackLevel.Error,
                        "离线 OCR 提取",
                        copied ? $"已提取 {text.Length} 字并复制剪贴板" : "剪贴板写入失败",
                        key: "ocr-status");
                    floatingVault.ShowExternalToast(copied ? $"已提取 {text.Length} 字并复制" : "剪贴板写入失败");
                }

                void HandleVaultOcrError(Exception ex)
                {
                    ActionFeedbackHub.Notify(FeedbackLevel.Error, "OCR 失败", ex.Message, key: "ocr-status");
                    floatingVault.ShowExternalToast($"OCR 失败: {ex.Message}");
                }

                if (s_ocrQueue is not null)
                {
                    s_ocrQueue.EnqueueSilentOcr(
                        bgra,
                        w,
                        h,
                        ocr => PostToUiThread(() => HandleVaultOcrResult(ocr.OcrAvailable, ocr.Text)),
                        ex => PostToUiThread(() => HandleVaultOcrError(ex)),
                        copyToClipboard: false);
                }
                else
                {
                    SmartRedactor.RunBackgroundExtractText(
                        bgra,
                        w,
                        h,
                        ocr => PostToUiThread(() => HandleVaultOcrResult(ocr.OcrAvailable, ocr.Text)),
                        ex => PostToUiThread(() => HandleVaultOcrError(ex)));
                }
            }
        };

        clipboardHelper.AutoCaptured += entry =>
        {
            string src = string.IsNullOrWhiteSpace(entry.SourceApp) ? "剪贴板" : entry.SourceApp;
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                "剪贴板图片已自动入库",
                $"{entry.Width}×{entry.Height} · 来源 {src}",
                key: "clip-autocap");
            controlPanel.InvalidateIfVisible();
        };

        trayManager.ClearUnstarredOnStartupToggled += SetClearUnstarredOnStartup;
        controlPanel.ClearUnstarredOnStartupToggled += SetClearUnstarredOnStartup;

        trayManager.AutoStartToggled += SetAutoStart;
        controlPanel.AutoStartToggled += SetAutoStart;

        controlPanel.ActionHudToggled += enabled =>
        {
            settings.EnableActionHud = enabled;
            AppSettings.Save(settings);
            controlPanel.InvalidateIfVisible();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                enabled ? "已开启操作浮窗提示 (HUD)" : "已关闭操作浮窗提示 (HUD)",
                enabled ? "所有操作将在右下角实时提示" : "仅在控制面板动态列表与托盘告警中记录",
                key: "pref-hud",
                forceHud: true);
        };

        controlPanel.TrayBalloonToggled += enabled =>
        {
            settings.EnableTrayBalloon = enabled;
            AppSettings.Save(settings);
            controlPanel.InvalidateIfVisible();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                enabled ? "已开启系统托盘气泡通知" : "已关闭系统托盘气泡通知",
                enabled ? "操作提示将同步推送至 Windows 通知中心" : "保持仅由 HUD 与面板记录提示",
                key: "pref-tray-balloon");
        };

        void SetEdgeTriggerEnabled(bool enabled)
        {
            settings.EdgeTriggerEnabled = enabled;
            AppSettings.Save(settings);
            controlPanel.InvalidateIfVisible();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                enabled ? "已开启右边缘悬停呼出" : "已关闭右边缘悬停呼出",
                enabled ? "鼠标停靠屏幕右侧中部 300ms 呼出临时库" : $"仍可通过 {settings.Hotkeys.TempVault.FormatDisplay()} 打开",
                key: "pref-edge");
        }

        trayManager.EdgeTriggerToggled += SetEdgeTriggerEnabled;
        controlPanel.EdgeTriggerToggled += SetEdgeTriggerEnabled;

        controlPanel.ClipboardAutoCaptureToggled += enabled =>
        {
            settings.ClipboardAutoCapture = enabled;
            AppSettings.Save(settings);
            controlPanel.InvalidateIfVisible();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                enabled ? "已开启剪贴板图片自动收录" : "已暂停剪贴板图片自动收录",
                enabled ? "复制其他应用图片时自动进入临时库" : "仅主动截图会进入临时库",
                key: "pref-autocap");
        };

        controlPanel.OpenDataDirRequested += () =>
        {
            try
            {
                AppPaths.EnsureDirectories();
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{AppPaths.RootDir}\"",
                    UseShellExecute = true
                });
                ActionFeedbackHub.Notify(FeedbackLevel.Info, "已打开数据目录", AppPaths.RootDir, key: "open-dir");
            }
            catch (Exception ex)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Error, "打开目录失败", ex.Message, key: "open-dir");
            }
        };

        controlPanel.ClearUnstarredRequested += () =>
        {
            if (s_vaultStore is null) return;
            int removed = s_vaultStore.ClearAllUnstarredWithUndo(3500);
            if (removed == 0)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Info, "无需清理", "当前没有可清理的未星标截图", key: "vault-clear");
            }
            else
            {
                ActionFeedbackHub.Notify(
                    FeedbackLevel.Warning,
                    $"已清理 {removed} 张未星标截图",
                    "如需恢复请打开临时存放库按 Ctrl+Z（3.5 秒内有效）",
                    durationMs: 3500,
                    key: "vault-clear");
            }
        };

        controlPanel.CloseAllPinsRequested += () =>
        {
            int pins = PinWindow.ActiveCount;
            int notes = TextNotePinWindow.ActiveCount;
            PinWindow.DisposeAll();
            TextNotePinWindow.DisposeAll();
            MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 500);
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                pins + notes > 0 ? $"已关闭 {pins} 张贴图与 {notes} 个便签" : "当前无桌面贴图或便签",
                pins + notes > 0 ? "已调度内存裁剪" : "使用 Alt+P 可随时将剪贴板内容钉在桌面",
                key: "close-pins");
        };

        controlPanel.TrimMemoryRequested += () =>
        {
            MemoryTrimmer.TrimNow();
            using Process cur = Process.GetCurrentProcess();
            double mb = cur.WorkingSet64 / 1024.0 / 1024.0;
            ActionFeedbackHub.Notify(FeedbackLevel.Success, "内存工作集已整理", $"当前物理内存占用 {mb:F1} MB", key: "trim-mem");
        };

        controlPanel.TestToastRequested += () =>
        {
            ActionFeedbackHub.Notify(
                FeedbackLevel.Success,
                "操作提示工作正常",
                "顶部居中轻提示 · 鼠标点击穿透 · 悬停自动透明不挡操作",
                key: "test-hud",
                forceHud: true);
        };

        controlPanel.PanelHiddenByUser += () =>
        {
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                "控制面板已收起至后台",
                $"按 {settings.Hotkeys.OpenPanel.FormatDisplay()} 或单击托盘图标随时打开",
                key: "panel-hide");
        };

        trayManager.ExitRequested += () => Win32.PostQuitMessage(0);
        controlPanel.ExitRequested += () => Win32.PostQuitMessage(0);
    }

    private static void StartCaptureSession(
        TrayManager trayManager,
        AppSettings settings,
        CaptureMode mode = CaptureMode.Standard)
    {
        if (s_activeOverlay is { IsOpen: true } || s_activeScrollSession is { IsActive: true } || s_capturer is null || s_windowDetector is null)
        {
            return;
        }

        bool hidAny = false;
        if (s_floatingVault is { IsVisible: true })
        {
            s_floatingVault.Hide();
            hidAny = true;
        }
        if (s_controlPanel is { IsVisible: true })
        {
            s_controlPanel.Hide(notifyUser: false);
            hidAny = true;
        }
        if (hidAny)
        {
            Win32.DwmFlush();
        }

        MemoryTrimmer.CancelScheduledTrim();

        try
        {
            DiagnosticsLog.Info("Capture", $"StartCaptureSession: mode={mode}");
            ClipboardDragHelper.GetForegroundAppInfo(out string sourceApp, out string sourceTitle);
            CapturedScreen screen = s_capturer.CaptureAllMonitors();
            Win32.RECT[] monitorRects = screen.Monitors.Select(m => m.DesktopBounds).ToArray();
            s_windowDetector.CaptureSnapshot(
                screen.VirtualBounds,
                monitorRects,
                Win32.GetCurrentProcessId(),
                uiaBudgetMs: 40,
                waitForUia: false);

            s_activeCapturedScreen?.Dispose();
            s_activeCapturedScreen = screen;

            var overlay = new CaptureOverlayWindow(
                screen,
                s_windowDetector,
                result =>
                {
                    if (result.Confirmed && result.Action == CaptureCompletionAction.ScrollCapture)
                    {
                        Win32.RECT scrollRegion = result.SelectionBoundsScreen;
                        s_activeOverlay?.Dispose();
                        s_activeOverlay = null;
                        s_activeCapturedScreen?.Dispose();
                        s_activeCapturedScreen = null;
                        StartScrollCaptureSession(scrollRegion, trayManager, settings);
                        return;
                    }

                    if (result.Confirmed && result.CroppedBgraPixels is { Length: > 0 })
                    {
                        if (result.Action is CaptureCompletionAction.SilentOcr or CaptureCompletionAction.Ocr)
                        {
                            byte[] ocrPixels = result.RawCroppedBgraPixels ?? result.CroppedBgraPixels;
                            int ocrW = result.RawWidth > 0 ? result.RawWidth : result.CropWidth;
                            int ocrH = result.RawHeight > 0 ? result.RawHeight : result.CropHeight;
                            bool isSilent = result.Action == CaptureCompletionAction.SilentOcr;

                            void OnOcrDone(bool ocrAvailable, string text, bool isTable, int lineCount)
                            {
                                if (!ocrAvailable)
                                {
                                    ActionFeedbackHub.Notify(FeedbackLevel.Warning, "OCR 不可用", "未检测到 Windows 离线 OCR 语言包", key: "ocr-status");
                                    s_floatingVault?.ShowExternalToast("OCR 不可用：未检测到语言包");
                                    return;
                                }
                                if (string.IsNullOrWhiteSpace(text))
                                {
                                    ActionFeedbackHub.Notify(FeedbackLevel.Info, "OCR 完成", "选区内未识别到文字", key: "ocr-status");
                                    s_floatingVault?.ShowExternalToast("选区内未识别到文字");
                                    return;
                                }

                                bool copied = CaptureOverlayWindow.CopyUnicodeTextToClipboard(text);
                                string msg = !copied
                                    ? "剪贴板写入失败"
                                    : isTable
                                        ? $"已提取表格 (TSV 可直接粘进 Excel) · {lineCount} 行"
                                        : (isSilent
                                            ? $"已秒提 {text.Length} 字进剪贴板（不存废图）"
                                            : $"已提取 {text.Length} 字并复制剪贴板");
                                ActionFeedbackHub.Notify(copied ? FeedbackLevel.Success : FeedbackLevel.Error, "离线 OCR 提取", msg, key: "ocr-status");
                                s_floatingVault?.ShowExternalToast(msg);
                            }

                            void OnOcrError(Exception ex)
                            {
                                ActionFeedbackHub.Notify(FeedbackLevel.Error, "OCR 失败", ex.Message, key: "ocr-status");
                                s_floatingVault?.ShowExternalToast($"OCR 失败: {ex.Message}");
                            }

                            ActionFeedbackHub.Notify(FeedbackLevel.Info, "正在离线识别文字…", $"{ocrW}×{ocrH} 选区处理中", durationMs: -1, key: "ocr-status");

                            if (s_ocrQueue is not null)
                            {
                                s_ocrQueue.EnqueueSilentOcr(
                                    ocrPixels,
                                    ocrW,
                                    ocrH,
                                    ocr => PostToUiThread(() => OnOcrDone(ocr.OcrAvailable, ocr.Text, ocr.IsTable, ocr.LineCount)),
                                    ex => PostToUiThread(() => OnOcrError(ex)),
                                    copyToClipboard: false);
                            }
                            else
                            {
                                SmartRedactor.RunBackgroundExtractText(
                                    ocrPixels,
                                    ocrW,
                                    ocrH,
                                    ocr => PostToUiThread(() => OnOcrDone(ocr.OcrAvailable, ocr.Text, ocr.IsTable, ocr.LineCount)),
                                    ex => PostToUiThread(() => OnOcrError(ex)));
                            }
                        }
                        else
                        {
                            settings.SetLastCaptureRect(result.SelectionBoundsScreen);
                            AppSettings.Save(settings);

                            bool savedToVault = false;
                            string? exportPath = null;
                            if (!settings.StealthMode &&
                                s_vaultStore is not null &&
                                result.RawCroppedBgraPixels is { Length: > 0 } &&
                                result.RawWidth > 0 &&
                                result.RawHeight > 0)
                            {
                                try
                                {
                                    CaptureIndexEntry entry = s_vaultStore.AddItem(
                                        result.RawCroppedBgraPixels,
                                        result.RawWidth,
                                        result.RawHeight,
                                        result.CroppedBgraPixels,
                                        result.CropWidth,
                                        result.CropHeight,
                                        VaultSourceKind.Capture,
                                        sourceApp,
                                        sourceTitle,
                                        result.PickedHexColor,
                                        result.SelectionBoundsScreen.Left,
                                        result.SelectionBoundsScreen.Top,
                                        result.CleanShareEnabled,
                                        result.CleanShareStyle,
                                        result.Annotations,
                                        deduplicateByHash: false,
                                        runAsyncOcr: true,
                                        runAsyncPrune: true);

                                    if (s_vaultStore.EnsureComposedExport(entry, out _, out _, out _, out string resolvedPath))
                                    {
                                        exportPath = resolvedPath;
                                    }
                                    else
                                    {
                                        exportPath = s_vaultStore.GetRawImagePath(entry);
                                    }
                                    savedToVault = true;
                                }
                                catch
                                {
                                    savedToVault = false;
                                }
                            }

                            bool copied = s_clipboardHelper is not null
                                ? s_clipboardHelper.CopyImageToClipboard(
                                    result.CroppedBgraPixels,
                                    result.CropWidth,
                                    result.CropHeight,
                                    exportPath)
                                : CaptureOverlayWindow.CopyBgraAsDibToClipboard(
                                    result.CroppedBgraPixels,
                                    result.CropWidth,
                                    result.CropHeight);

                            if (result.Action == CaptureCompletionAction.Pin)
                            {
                                var pin = new PinWindow(
                                    result.CroppedBgraPixels,
                                    result.CropWidth,
                                    result.CropHeight,
                                    result.SelectionBoundsScreen,
                                    s_capturer,
                                    s_ocrQueue,
                                    s_clipboardHelper);
                                pin.Show();
                            }

                            int annCount = result.Annotations?.Count ?? 0;
                            string annTag = annCount > 0 ? $" · 标注×{annCount}" : string.Empty;
                            string shareTag = result.CleanShareEnabled ? " · 极简装裱" : string.Empty;
                            string hdrTag = screen.AnyHdrMonitor ? " · HDR→SDR" : string.Empty;
                            string stealthTag = settings.StealthMode ? " · 无痕" : (savedToVault ? " · 已归档" : string.Empty);
                            string pinTag = result.Action == CaptureCompletionAction.Pin ? " · 已钉桌面" : string.Empty;
                            string status = copied ? "已复制剪贴板，可直接 Ctrl+V" : "剪贴板写入失败";
                            ActionFeedbackHub.Notify(
                                copied ? FeedbackLevel.Success : FeedbackLevel.Error,
                                result.Action == CaptureCompletionAction.Pin ? "贴图已生成" : "截图完成",
                                $"{result.CropWidth}×{result.CropHeight} · {screen.ElapsedMilliseconds:F2}ms{annTag}{shareTag}{pinTag}{hdrTag}{stealthTag} ({status})",
                                key: "capture-done");
                        }
                    }
                    else if (!result.Confirmed)
                    {
                        ActionFeedbackHub.Notify(FeedbackLevel.Info, "已取消截图", "未保存任何内容", durationMs: 1800, key: "capture-cancel");
                    }

                    s_activeOverlay?.Dispose();
                    s_activeOverlay = null;
                    s_activeCapturedScreen?.Dispose();
                    s_activeCapturedScreen = null;
                    MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
                },
                mode,
                settings.StealthMode);

            s_activeOverlay = overlay;
            overlay.Show();
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Info("Capture", $"StartCaptureSession failed: {ex.Message}");
            s_activeOverlay?.Dispose();
            s_activeOverlay = null;
            s_activeCapturedScreen?.Dispose();
            s_activeCapturedScreen = null;
            ActionFeedbackHub.Notify(FeedbackLevel.Error, "抓屏失败", ex.Message, key: "capture-error");
            MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
        }
    }

    private static void StartSecondaryEditSession(
        CaptureIndexEntry entry,
        TrayManager trayManager,
        FloatingVaultWindow floatingVault)
    {
        if (s_activeOverlay is { IsOpen: true } || s_vaultStore is null)
        {
            return;
        }

        string rawPath = s_vaultStore.GetRawImagePath(entry);
        if (!VaultStore.DecodePngToBgra(rawPath, out byte[] rawBgra, out int rawW, out int rawH))
        {
            ActionFeedbackHub.Notify(FeedbackLevel.Error, "二次编辑失败", "无法读取原始截图文件", key: "secondary-edit");
            return;
        }

        MemoryTrimmer.CancelScheduledTrim();
        floatingVault.Hide();

        var overlay = CaptureOverlayWindow.CreateForSecondaryEdit(entry, rawBgra, rawW, rawH, result =>
        {
            if (result.Confirmed && result.CroppedBgraPixels is { Length: > 0 })
            {
                s_vaultStore.UpdateItemAnnotations(
                    entry.Id,
                    result.Annotations ?? [],
                    result.CleanShareEnabled,
                    result.CleanShareStyle,
                    result.CroppedBgraPixels,
                    result.CropWidth,
                    result.CropHeight);
                floatingVault.InvalidateThumbnail(entry.Id);

                string? exportPath = null;
                if (s_vaultStore.EnsureComposedExport(entry, out _, out _, out _, out string resolvedPath))
                {
                    exportPath = resolvedPath;
                }

                bool copied = s_clipboardHelper is not null
                    ? s_clipboardHelper.CopyImageToClipboard(
                        result.CroppedBgraPixels,
                        result.CropWidth,
                        result.CropHeight,
                        exportPath)
                    : CaptureOverlayWindow.CopyBgraAsDibToClipboard(
                        result.CroppedBgraPixels,
                        result.CropWidth,
                        result.CropHeight);
                ActionFeedbackHub.Notify(
                    copied ? FeedbackLevel.Success : FeedbackLevel.Warning,
                    "二次编辑已保存",
                    $"{result.CropWidth}×{result.CropHeight} · {(copied ? "已更新导出并复制剪贴板" : "导出已更新")}",
                    key: "secondary-edit");
            }
            else
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Info, "已取消二次编辑", "保留原有标注内容", durationMs: 1800, key: "secondary-edit");
            }

            s_activeOverlay?.Dispose();
            s_activeOverlay = null;
            floatingVault.Show();
        });

        s_activeOverlay = overlay;
        overlay.Show();
    }

    private static void HandlePinAnything(TrayManager trayManager)
    {
        if (s_clipboardHelper is null)
        {
            return;
        }

        if (s_clipboardHelper.TryReadClipboardImage(out byte[] bgra, out int w, out int h))
        {
            var pin = new PinWindow(bgra, w, h, capturer: s_capturer, ocrQueue: s_ocrQueue, clipboardHelper: s_clipboardHelper);
            pin.Show();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Success,
                "已钉住剪贴板图片",
                $"{w}×{h} · 滚轮缩放 / Ctrl+滚轮透明度 / D 比对模式",
                key: "pin-anything");
            return;
        }

        if (s_clipboardHelper.TryReadClipboardText(out string text))
        {
            var note = new TextNotePinWindow(text);
            note.Show();
            ActionFeedbackHub.Notify(
                FeedbackLevel.Success,
                "已生成毛玻璃便签",
                $"共 {text.Length} 字 · 点顶部圆点换色 / 滚轮调字号",
                key: "pin-anything");
            return;
        }

        ActionFeedbackHub.Notify(FeedbackLevel.Info, "万物皆可钉", "剪贴板为空（请先复制图片或纯文本）", key: "pin-anything");
    }

    private static void RunRepeatLastCapture(TrayManager trayManager, AppSettings settings)
    {
        if (s_capturer is null)
        {
            return;
        }

        if (!settings.TryGetLastCaptureRect(out Win32.RECT lastRect))
        {
            ActionFeedbackHub.Notify(FeedbackLevel.Warning, "连拍上次区域", "尚无上次选区，请先使用框选截图", key: "repeat-capture");
            return;
        }

        MemoryTrimmer.CancelScheduledTrim();
        try
        {
            DiagnosticsLog.Info("Capture", "RunRepeatLastCapture");
            ClipboardDragHelper.GetForegroundAppInfo(out string sourceApp, out string sourceTitle);
            using CapturedScreen screen = s_capturer.CaptureAllMonitors();
            byte[] crop = screen.CropBgra(lastRect, out int w, out int h);
            if (w <= 0 || h <= 0 || crop.Length == 0)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Warning, "连拍上次区域", "上次区域超出当前屏幕范围", key: "repeat-capture");
                return;
            }

            string? exportPath = null;
            if (!settings.StealthMode && s_vaultStore is not null)
            {
                CaptureIndexEntry entry = s_vaultStore.AddItem(
                    crop, w, h,
                    sourceKind: VaultSourceKind.Capture,
                    sourceApp: sourceApp,
                    sourceWindowTitle: sourceTitle,
                    screenX: lastRect.Left,
                    screenY: lastRect.Top,
                    deduplicateByHash: false,
                    runAsyncOcr: true,
                    runAsyncPrune: true);
                exportPath = s_vaultStore.GetRawImagePath(entry);
            }

            bool copied = s_clipboardHelper is not null
                ? s_clipboardHelper.CopyImageToClipboard(crop, w, h, exportPath)
                : CaptureOverlayWindow.CopyBgraAsDibToClipboard(crop, w, h);

            ActionFeedbackHub.Notify(
                copied ? FeedbackLevel.Success : FeedbackLevel.Error,
                "连拍上次区域完成",
                $"{w}×{h} · {screen.ElapsedMilliseconds:F2}ms{(settings.StealthMode ? " · 无痕" : " · 已归档")} ({(copied ? "已复制" : "复制失败")})",
                key: "repeat-capture");
        }
        catch (Exception ex)
        {
            ActionFeedbackHub.Notify(FeedbackLevel.Error, "连拍失败", ex.Message, key: "repeat-capture");
        }
        finally
        {
            MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
        }
    }

    private static void StartScrollCaptureSession(Win32.RECT region, TrayManager trayManager, AppSettings settings)
    {
        if (s_capturer is null || s_activeScrollSession is { IsActive: true })
        {
            return;
        }

        if (region.Width < 16 || region.Height < 24)
        {
            ActionFeedbackHub.Notify(FeedbackLevel.Warning, "滚动长截图", "选区过小，请选择可滚动区域", key: "scroll-capture");
            return;
        }

        MemoryTrimmer.CancelScheduledTrim();
        ClipboardDragHelper.GetForegroundAppInfo(out string sourceApp, out string sourceTitle);

        var session = new ScrollCaptureSession(s_capturer, region, scrollResult =>
        {
            s_activeScrollSession = null;

            if (scrollResult.Confirmed && scrollResult.BgraPixels is { Length: > 0 } && scrollResult.Width > 0 && scrollResult.Height > 0)
            {
                settings.SetLastCaptureRect(region);
                AppSettings.Save(settings);

                var previewOverlay = CaptureOverlayWindow.CreateForScrollCapturePreview(
                    scrollResult.BgraPixels,
                    scrollResult.Width,
                    scrollResult.Height,
                    region,
                    settings.StealthMode,
                    result =>
                    {
                        if (result.Confirmed && result.CroppedBgraPixels is { Length: > 0 })
                        {
                            if (result.Action == CaptureCompletionAction.Ocr)
                            {
                                byte[] ocrPixels = result.RawCroppedBgraPixels ?? result.CroppedBgraPixels;
                                int ocrW = result.RawWidth > 0 ? result.RawWidth : result.CropWidth;
                                int ocrH = result.RawHeight > 0 ? result.RawHeight : result.CropHeight;
                                if (s_ocrQueue is not null)
                                {
                                    s_ocrQueue.EnqueueSilentOcr(
                                        ocrPixels,
                                        ocrW,
                                        ocrH,
                                        ocr => PostToUiThread(() =>
                                        {
                                            bool ok = !string.IsNullOrWhiteSpace(ocr.Text) && CaptureOverlayWindow.CopyUnicodeTextToClipboard(ocr.Text);
                                            ActionFeedbackHub.Notify(
                                                ok ? FeedbackLevel.Success : FeedbackLevel.Info,
                                                "长截图 OCR",
                                                ok ? $"已提取 {ocr.Text.Length} 字并复制剪贴板" : "未识别到文字",
                                                key: "scroll-ocr");
                                        }),
                                        ex => PostToUiThread(() => ActionFeedbackHub.Notify(FeedbackLevel.Error, "OCR 失败", ex.Message, key: "scroll-ocr")),
                                        copyToClipboard: false);
                                }
                            }
                            else
                            {
                                string? exportPath = null;
                                if (!settings.StealthMode && s_vaultStore is not null)
                                {
                                    CaptureIndexEntry entry = s_vaultStore.AddItem(
                                        result.RawCroppedBgraPixels ?? scrollResult.BgraPixels,
                                        result.RawWidth > 0 ? result.RawWidth : scrollResult.Width,
                                        result.RawHeight > 0 ? result.RawHeight : scrollResult.Height,
                                        result.CroppedBgraPixels,
                                        result.CropWidth,
                                        result.CropHeight,
                                        VaultSourceKind.Capture,
                                        sourceApp,
                                        string.IsNullOrEmpty(sourceTitle) ? "滚动长截图" : sourceTitle,
                                        result.PickedHexColor,
                                        region.Left,
                                        region.Top,
                                        result.CleanShareEnabled,
                                        result.CleanShareStyle,
                                        result.Annotations,
                                        deduplicateByHash: false,
                                        runAsyncOcr: true,
                                        runAsyncPrune: true);

                                    if (s_vaultStore.EnsureComposedExport(entry, out _, out _, out _, out string resolvedPath))
                                    {
                                        exportPath = resolvedPath;
                                    }
                                    else
                                    {
                                        exportPath = s_vaultStore.GetRawImagePath(entry);
                                    }
                                }

                                bool copied = s_clipboardHelper is not null
                                    ? s_clipboardHelper.CopyImageToClipboard(result.CroppedBgraPixels, result.CropWidth, result.CropHeight, exportPath)
                                    : CaptureOverlayWindow.CopyBgraAsDibToClipboard(result.CroppedBgraPixels, result.CropWidth, result.CropHeight);

                                if (result.Action == CaptureCompletionAction.Pin)
                                {
                                    var pin = new PinWindow(
                                        result.CroppedBgraPixels,
                                        result.CropWidth,
                                        result.CropHeight,
                                        region,
                                        s_capturer,
                                        s_ocrQueue,
                                        s_clipboardHelper);
                                    pin.Show();
                                }

                                ActionFeedbackHub.Notify(
                                    copied ? FeedbackLevel.Success : FeedbackLevel.Error,
                                    result.Action == CaptureCompletionAction.Pin ? "长截图已贴图" : "滚动长截图完成",
                                    $"{result.CropWidth}×{result.CropHeight} · {scrollResult.FrameCount} 帧 ({(copied ? "已复制" : "复制失败")})",
                                    key: "scroll-capture");
                            }
                        }
                        else
                        {
                            ActionFeedbackHub.Notify(FeedbackLevel.Info, "已取消滚动长截图", "未保存拼接图片", durationMs: 1800, key: "scroll-capture");
                        }

                        s_activeOverlay?.Dispose();
                        s_activeOverlay = null;
                        MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
                    });

                s_activeOverlay = previewOverlay;
                previewOverlay.Show();
            }
            else
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Info, "已取消滚动长截图", "未生成拼接图片", durationMs: 1800, key: "scroll-capture");
                MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
            }
        });

        s_activeScrollSession = session;
        try
        {
            session.Start();
        }
        catch (Exception ex)
        {
            session.Dispose();
            s_activeScrollSession = null;
            ActionFeedbackHub.Notify(FeedbackLevel.Error, "滚动长截图失败", ex.Message, key: "scroll-capture");
            MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
        }
    }

    private static int RunPhase2Verification()
    {
        Win32.AttachConsole(Win32.ATTACH_PARENT_PROCESS);
        AppPaths.EnsureDirectories();

        var log = new StringBuilder();
        void Log(string line)
        {
            log.AppendLine(line);
            Console.WriteLine(line);
        }

        Log("=== SnapVault Phase 2 Verification ===");
        bool allPassed = true;

        using var capturer = new DxgiCapturer();
        var detector = new WindowDetector();
        CapturedScreen? captured = null;

        try
        {
            // 1. DXGI Multi-Monitor Capture (<10ms hot path)
            try
            {
                var warmSw = Stopwatch.StartNew();
                capturer.WarmUp();
                warmSw.Stop();

                captured = capturer.CaptureAllMonitors();

                bool anyNonZero = false;
                byte[] pixels = captured.BgraPixels;
                for (int i = 0; i < pixels.Length; i += 4096)
                {
                    if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0)
                    {
                        anyNonZero = true;
                        break;
                    }
                }

                bool dxgiOk = captured.Width > 0 && captured.Height > 0 && captured.Monitors.Count > 0 && anyNonZero;
                allPassed &= dxgiOk;

                Log($"[1/4] DxgiCapturer: {(dxgiOk ? "PASS" : "FAIL")} | WarmUp={warmSw.Elapsed.TotalMilliseconds:F2}ms | HotCapture={captured.ElapsedMilliseconds:F2}ms | Virtual={captured.VirtualBounds.Left},{captured.VirtualBounds.Top} {captured.Width}x{captured.Height} | Monitors={captured.Monitors.Count}");
                foreach (MonitorCaptureInfo m in captured.Monitors)
                {
                    Log($"      Monitor {m.DeviceName}: Bounds=({m.DesktopBounds.Left},{m.DesktopBounds.Top},{m.DesktopBounds.Right},{m.DesktopBounds.Bottom}) Format={m.SourceFormat} HDR={m.IsHdr} SdrWhiteScale={m.SdrWhiteScale:F2} MaxLum={m.MaxLuminanceNits:F0} Rot={m.Rotation}");
                }
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[1/4] DxgiCapturer: FAIL | {ex.Message} | Diag: {capturer.LastDiagnostics}");
            }

            // 2. HDR -> SDR Tone Mapper GPU Self-Test
            HdrSelfTestResult hdrResult = HdrToneMapper.RunGpuSelfTest();
            allPassed &= hdrResult.Passed;
            Log($"[2/4] HdrToneMapper: {(hdrResult.Passed ? "PASS" : "FAIL")} | Driver={hdrResult.DriverKind} | Samples={hdrResult.PixelSummary} | {hdrResult.Message}");

            // 3. WindowDetector + UIA Pre-Cache + In-Memory HitTest
            Win32.RECT vBounds = captured?.VirtualBounds ?? new Win32.RECT(
                Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN),
                Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
                Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN) + Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN)),
                Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN) + Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN)));
            if (vBounds.IsEmpty)
            {
                vBounds = new Win32.RECT(0, 0, 1920, 1080);
            }

            Win32.RECT[] monitorRects = captured is not null
                ? captured.Monitors.Select(m => m.DesktopBounds).ToArray()
                : [vBounds];
            WindowSnapSnapshot snap = detector.CaptureSnapshot(
                vBounds,
                monitorRects,
                Win32.GetCurrentProcessId(),
                uiaBudgetMs: 60,
                waitForUia: true);

            int cx = vBounds.Left + vBounds.Width / 2;
            int cy = vBounds.Top + vBounds.Height / 2;
            var hitSw = Stopwatch.StartNew();
            Win32.RECT hitRect = default;
            for (int i = 0; i < 1000; i++)
            {
                hitRect = detector.HitTest(cx + (i % 17) - 8, cy + (i % 13) - 6);
            }
            hitSw.Stop();

            bool detectorOk = !hitRect.IsEmpty;
            allPassed &= detectorOk;
            Log($"[3/4] WindowDetector: {(detectorOk ? "PASS" : "FAIL")} | Windows={snap.Windows.Count} | TotalControls={snap.TotalControlRects} (UIA={snap.UiaControlRects}) | Sync={snap.SyncElapsedMs:F2}ms | UIA={snap.UiaElapsedMs:F2}ms | 1000x HitTest={hitSw.Elapsed.TotalMilliseconds:F3}ms | SampleHit={hitRect.Width}x{hitRect.Height}");

            // 4. Direct2D CaptureOverlayWindow Render Smoke Test
            CapturedScreen smokeScreen = captured ?? new CapturedScreen(
                vBounds,
                new byte[vBounds.Width * vBounds.Height * 4],
                [new MonitorCaptureInfo("Synthetic", vBounds, Vortice.DXGI.Format.B8G8R8A8_UNorm, false, 1.0f, 1000f, Vortice.DXGI.ModeRotation.Identity)],
                0);
            bool overlayOk = CaptureOverlayWindow.RunRenderSmokeTest(smokeScreen, detector, out string overlayDetail);
            allPassed &= overlayOk;
            Log($"[4/4] CaptureOverlayWindow: {(overlayOk ? "PASS" : "FAIL")} | {overlayDetail}");
            if (captured is null)
            {
                smokeScreen.Dispose();
            }
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[ERROR] Verification exception: {ex}");
        }
        finally
        {
            captured?.Dispose();
        }

        string logPath = Path.Combine(AppPaths.RootDir, "phase2_verify.log");
        File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
        Log($"Report saved to: {logPath}");
        Log($"Result: {(allPassed ? "ALL CHECKS PASSED" : "FAILED")}");

        return allPassed ? 0 : 1;
    }

    private static int RunPhase3Verification()
    {
        Win32.AttachConsole(Win32.ATTACH_PARENT_PROCESS);
        AppPaths.EnsureDirectories();

        var log = new StringBuilder();
        void Log(string line)
        {
            log.AppendLine(line);
            Console.WriteLine(line);
        }

        Log("=== SnapVault Phase 3 Verification ===");
        bool allPassed = true;

        // [1/4] Vector Annotation + CaptureIndex AOT JSON Round-Trip
        try
        {
            var sampleAnnotations = new List<VectorAnnotation>
            {
                new() { Kind = AnnotationKind.Rectangle, X1 = 10, Y1 = 20, X2 = 120, Y2 = 90, ColorHex = "#EF4444" },
                new() { Kind = AnnotationKind.Arrow, X1 = 140, Y1 = 30, X2 = 240, Y2 = 110, ColorHex = "#38BDF8" },
                new() { Kind = AnnotationKind.Mosaic, X1 = 20, Y1 = 120, X2 = 100, Y2 = 160, BlockSize = 10 },
                new() { Kind = AnnotationKind.NumberBubble, X1 = 60, Y1 = 50, Number = 1, ColorHex = "#EF4444" },
                new() { Kind = AnnotationKind.Spotlight, X1 = 50, Y1 = 50, X2 = 200, Y2 = 150, DimOpacity = 0.58f },
                new() { Kind = AnnotationKind.RedactMask, X1 = 15, Y1 = 15, X2 = 110, Y2 = 35, BlockSize = 6, IsActive = false, SensitiveKind = SensitiveCategory.Email }
            };

            var entry = new CaptureIndexEntry
            {
                RawImageFileName = "20261227_235000_001.png",
                Width = 640,
                Height = 360,
                PickedHexColor = "#38BDF8",
                CleanShareEnabled = true,
                CleanShare = new CleanShareStyle { Enabled = true, ThemeIndex = 0 },
                Annotations = sampleAnnotations
            };

            string json = System.Text.Json.JsonSerializer.Serialize(entry, AppJsonContext.Default.CaptureIndexEntry);
            CaptureIndexEntry? decoded = System.Text.Json.JsonSerializer.Deserialize(json, AppJsonContext.Default.CaptureIndexEntry);
            bool jsonOk = decoded is not null &&
                          decoded.Annotations.Count == 6 &&
                          decoded.Annotations[4].Kind == AnnotationKind.Spotlight &&
                          Math.Abs(decoded.Annotations[4].DimOpacity - 0.58f) < 0.001f &&
                          decoded.Annotations[5].Kind == AnnotationKind.RedactMask &&
                          !decoded.Annotations[5].IsActive &&
                          decoded.CleanShare is { Enabled: true };

            allPassed &= jsonOk;
            Log($"[1/4] VectorJsonAot: {(jsonOk ? "PASS" : "FAIL")} | Annotations={decoded?.Annotations.Count ?? 0} | CleanShare={decoded?.CleanShareEnabled}");
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[1/4] VectorJsonAot: FAIL | {ex.Message}");
        }

        // [2/4] Smart Redaction (Regex + Windows.Media.Ocr End-to-End)
        try
        {
            var syntheticWords = new List<OcrWordBox>
            {
                new("Phone:", 10, 10, 60, 28),
                new("13812345678", 68, 10, 175, 28),
                new("Mail:", 10, 40, 50, 58),
                new("alice@example.com", 58, 40, 220, 58),
                new("IP:", 10, 70, 35, 88),
                new("192.168.10.42", 42, 70, 165, 88),
                new("sk-proj-abc1234567890xyz", 10, 100, 240, 118),
                new("¥1,288.50", 10, 130, 105, 148)
            };

            var lineMatches = new List<RedactionMatch>();
            lineMatches.AddRange(SmartRedactor.DetectSensitiveInLine([syntheticWords[0], syntheticWords[1]], 400, 200));
            lineMatches.AddRange(SmartRedactor.DetectSensitiveInLine([syntheticWords[2], syntheticWords[3]], 400, 200));
            lineMatches.AddRange(SmartRedactor.DetectSensitiveInLine([syntheticWords[4], syntheticWords[5]], 400, 200));
            lineMatches.AddRange(SmartRedactor.DetectSensitiveInLine([syntheticWords[6]], 400, 200));
            lineMatches.AddRange(SmartRedactor.DetectSensitiveInLine([syntheticWords[7]], 400, 200));

            bool regexOk = lineMatches.Any(m => m.Category == SensitiveCategory.Phone) &&
                           lineMatches.Any(m => m.Category == SensitiveCategory.Email) &&
                           lineMatches.Any(m => m.Category == SensitiveCategory.IpAddress) &&
                           lineMatches.Any(m => m.Category == SensitiveCategory.ApiKey) &&
                           lineMatches.Any(m => m.Category == SensitiveCategory.Amount);

            byte[] ocrBanner = CleanShareComposer.RenderTestOcrBannerBgra(
            [
                "Phone 13812345678",
                "Email alice@example.com",
                "Host 192.168.10.42",
                "Key sk-proj-abc1234567890xyz",
                "Total ¥1288.50"
            ], 720, 300);

            SmartRedactionScanResult ocrResult = SmartRedactor.ScanBgraAsync(ocrBanner, 720, 300).GetAwaiter().GetResult();
            OcrExtractResult extractResult = SmartRedactor.ExtractTextAsync(ocrBanner, 720, 300).GetAwaiter().GetResult();
            bool ocrOk = regexOk && (!ocrResult.OcrAvailable || (ocrResult.Matches.Count >= 3 && extractResult.LineCount >= 4));
            allPassed &= ocrOk;
            string cats = string.Join(",", ocrResult.Matches.Select(m => m.Category.ToString()));
            Log($"[2/4] SmartRedactor: {(ocrOk ? "PASS" : "FAIL")} | RegexCategories={lineMatches.Count}/5 | WinOcrAvailable={ocrResult.OcrAvailable} | ExtractLines={extractResult.LineCount} | Cats=[{cats}]");
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[2/4] SmartRedactor: FAIL | {ex.Message}");
        }

        // [3/4] Offscreen Direct2D Annotation + Clean Share Composition + PNG Export
        try
        {
            const int srcW = 320;
            const int srcH = 200;
            byte[] src = new byte[srcW * srcH * 4];
            for (int y = 0; y < srcH; y++)
            {
                for (int x = 0; x < srcW; x++)
                {
                    int idx = (y * srcW + x) * 4;
                    src[idx + 0] = 240;
                    src[idx + 1] = 240;
                    src[idx + 2] = 240;
                    src[idx + 3] = 255;
                }
            }

            var anns = new List<VectorAnnotation>
            {
                new() { Kind = AnnotationKind.Spotlight, X1 = 60, Y1 = 40, X2 = 180, Y2 = 120, DimOpacity = 0.58f },
                new() { Kind = AnnotationKind.Rectangle, X1 = 60, Y1 = 40, X2 = 180, Y2 = 120, ColorHex = "#EF4444" },
                new() { Kind = AnnotationKind.Arrow, X1 = 20, Y1 = 20, X2 = 55, Y2 = 45, ColorHex = "#EF4444" },
                new() { Kind = AnnotationKind.NumberBubble, X1 = 200, Y1 = 60, Number = 1, ColorHex = "#EF4444" },
                new() { Kind = AnnotationKind.RedactMask, X1 = 70, Y1 = 55, X2 = 150, Y2 = 80, BlockSize = 6, IsActive = true }
            };

            CompositeImageResult annotatedOnly = CleanShareComposer.Compose(src, srcW, srcH, anns, null);
            // Check spotlight 58% dim outside hole at pixel (10, 10) vs inside hole at (120, 80)
            int outIdx = (10 * srcW + 10) * 4;
            int inIdx = (80 * srcW + 120) * 4;
            byte dimmedVal = annotatedOnly.BgraPixels[outIdx];
            byte litVal = annotatedOnly.BgraPixels[inIdx];
            bool spotlightOk = dimmedVal < 130 && litVal > 210;

            var style = new CleanShareStyle { Enabled = true, Padding = 28f, ThemeIndex = 0 };
            CompositeImageResult cleanShared = CleanShareComposer.Compose(src, srcW, srcH, anns, style);

            string pngPath = Path.Combine(AppPaths.RootDir, "phase3_cleanshare_verify.png");
            CleanShareComposer.SaveBgraAsPng(pngPath, cleanShared.BgraPixels, cleanShared.Width, cleanShared.Height);
            bool pngExists = File.Exists(pngPath) && new FileInfo(pngPath).Length > 512;

            bool compOk = spotlightOk &&
                          cleanShared.Width == srcW + 56 &&
                          cleanShared.Height == srcH + 62 &&
                          pngExists;
            allPassed &= compOk;
            Log($"[3/4] CleanShareComposer: {(compOk ? "PASS" : "FAIL")} | Spotlight(out={dimmedVal},in={litVal}) | Framed={cleanShared.Width}x{cleanShared.Height} | PNG={pngPath}");
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[3/4] CleanShareComposer: FAIL | {ex.GetType().Name}: {ex.Message} @ {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
        }

        // [4/4] CaptureOverlayWindow Phase 3 Live Render Smoke Test
        try
        {
            var detector = new WindowDetector();
            var vBounds = new Win32.RECT(0, 0, 800, 600);
            byte[] bgra = new byte[vBounds.Width * vBounds.Height * 4];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i + 0] = 48;
                bgra[i + 1] = 56;
                bgra[i + 2] = 72;
                bgra[i + 3] = 255;
            }

            using var smokeScreen = new CapturedScreen(
                vBounds,
                bgra,
                [new MonitorCaptureInfo("Synthetic", vBounds, Vortice.DXGI.Format.B8G8R8A8_UNorm, false, 1.0f, 1000f, Vortice.DXGI.ModeRotation.Identity)],
                0);

            bool overlayOk = CaptureOverlayWindow.RunPhase3RenderSmokeTest(smokeScreen, detector, out string detail);
            allPassed &= overlayOk;
            Log($"[4/4] CaptureOverlayPhase3: {(overlayOk ? "PASS" : "FAIL")} | {detail}");
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[4/4] CaptureOverlayPhase3: FAIL | {ex.Message}");
        }

        string logPath = Path.Combine(AppPaths.RootDir, "phase3_verify.log");
        File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
        Log($"Report saved to: {logPath}");
        Log($"Result: {(allPassed ? "ALL CHECKS PASSED" : "FAILED")}");

        return allPassed ? 0 : 1;
    }

    private static int RunPhase4Verification()
    {
        Win32.AttachConsole(Win32.ATTACH_PARENT_PROCESS);
        AppPaths.EnsureDirectories();

        var log = new StringBuilder();
        void Log(string line)
        {
            log.AppendLine(line);
            Console.WriteLine(line);
        }

        Log("=== SnapVault Phase 4 Verification ===");
        bool allPassed = true;
        string tempRoot = Path.Combine(AppPaths.RootDir, "phase4_verify_tmp");
        try
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
        catch { }

        try
        {
            Win32.OleInitialize(0);

            // [1/4] IndexSerializer + VaultStore (Immutable Raw PNG, 300px Thumb, >50 / >72h Prune, ClearUnstarred, 3s Undo)
            try
            {
                using var store = new VaultStore(clearUnstarredOnStartup: false, customRootDir: tempRoot);

                // Create a 640x400 test image
                byte[] sample640 = new byte[640 * 400 * 4];
                for (int i = 0; i < sample640.Length; i += 4)
                {
                    sample640[i + 0] = 0x90;
                    sample640[i + 1] = 0x55;
                    sample640[i + 2] = 0x28;
                    sample640[i + 3] = 0xFF;
                }

                CaptureIndexEntry first = store.AddItem(
                    sample640, 640, 400,
                    sourceKind: VaultSourceKind.Capture,
                    sourceApp: "Chrome",
                    sourceWindowTitle: "Docs",
                    runAsyncOcr: false,
                    runAsyncPrune: false);
                first.OcrText = "Order #9921 invoice";
                store.ToggleStar(first.Id);

                // Add 52 unstarred items + 1 expired (>72h) unstarred item
                byte[] small = new byte[40 * 30 * 4];
                for (int i = 0; i < small.Length; i += 4)
                {
                    small[i + 0] = (byte)(i % 250);
                    small[i + 1] = 0x80;
                    small[i + 2] = 0xC0;
                    small[i + 3] = 0xFF;
                }

                for (int i = 0; i < 52; i++)
                {
                    small[0] = (byte)i;
                    store.AddItem(
                        small, 40, 30,
                        sourceKind: VaultSourceKind.Clipboard,
                        sourceApp: i == 0 ? "微信" : "VS Code",
                        runAsyncOcr: false,
                        runAsyncPrune: false);
                }

                small[0] = 250;
                store.AddItem(
                    small, 40, 30,
                    sourceKind: VaultSourceKind.Capture,
                    sourceApp: "OldApp",
                    runAsyncOcr: false,
                    runAsyncPrune: false,
                    createdAtOverride: DateTimeOffset.Now.AddHours(-73));

                int pruned = store.PruneUnstarred(VaultStore.MaxUnstarredCount, VaultStore.MaxUnstarredAge);
                bool thumbOk = first.ThumbWidth == 300 && first.ThumbHeight < 300 && File.Exists(store.GetThumbnailPath(first));
                bool rawOk = File.Exists(store.GetRawImagePath(first));
                bool pruneOk = pruned == 3 && store.Count == 51 && store.GetById(first.Id) is { IsStarred: true };

                // 3s soft delete + undo
                var target = store.GetAllEntries().First(e => !e.IsStarred);
                bool deleted = store.SoftDelete(target.Id, 3000);
                bool pendingUndo = store.HasPendingUndo(out _, out _);
                bool undone = store.UndoLastDelete();
                bool restored = store.GetById(target.Id) is not null;

                // Batch clear unstarred + 3.5s undo + Clean Share copy
                int batchCleared = store.ClearAllUnstarredWithUndo(3500);
                bool batchUndone = store.UndoLastDelete();
                bool batchRestored = store.GetUnstarredCount() == 50;
                var cleanCopy = store.CreateCleanShareCopy(first.Id, out _, out int csW, out int csH);
                bool cleanCopyOk = cleanCopy is not null && csW > first.Width && csH > first.Height;

                // ClearUnstarredOnStartup test
                using var reloadClear = new VaultStore(clearUnstarredOnStartup: true, customRootDir: tempRoot);
                bool startupClearOk = reloadClear.Count == 1 && reloadClear.GetById(first.Id) is not null;

                bool step1Ok = thumbOk && rawOk && pruneOk && deleted && pendingUndo && undone && restored &&
                               batchCleared == 50 && batchUndone && batchRestored && cleanCopyOk && startupClearOk;
                allPassed &= step1Ok;
                Log($"[1/4] VaultStore & IndexSerializer: {(step1Ok ? "PASS" : "FAIL")} | Thumb={first.ThumbWidth}x{first.ThumbHeight} | Pruned={pruned} | Undo={undone}/{restored} | BatchUndo={batchUndone}/{batchRestored} | CleanShare={csW}x{csH} | StartupClear={startupClearOk}");
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[1/4] VaultStore & IndexSerializer: FAIL | {ex.Message}");
            }

            // [2/4] ClipboardDragHelper (Hash Dedup + DIB/PNG Round-Trip + Manual COM IDataObject/IDropSource)
            try
            {
                using var store = new VaultStore(clearUnstarredOnStartup: false, customRootDir: tempRoot);
                byte[] img = new byte[120 * 80 * 4];
                for (int i = 0; i < img.Length; i += 4)
                {
                    img[i + 0] = 0x33;
                    img[i + 1] = 0xAA;
                    img[i + 2] = 0xEE;
                    img[i + 3] = 0xFF;
                }

                var e1 = store.AddItem(img, 120, 80, sourceKind: VaultSourceKind.Clipboard, deduplicateByHash: true, runAsyncOcr: false, runAsyncPrune: false);
                var e2 = store.AddItem(img, 120, 80, sourceKind: VaultSourceKind.Clipboard, deduplicateByHash: true, runAsyncOcr: false, runAsyncPrune: false);
                bool dedupOk = string.Equals(e1.Id, e2.Id, StringComparison.Ordinal);

                byte[] pngBytes = VaultStore.EncodeBgraToPngBytes(img, 120, 80);
                bool pngRoundTrip = VaultStore.DecodePngBytesToBgra(pngBytes, out byte[] decPng, out int pw, out int ph) &&
                                    pw == 120 && ph == 80 && decPng[0] == 0x33 && decPng[1] == 0xAA && decPng[2] == 0xEE;

                byte[] dibBytes = ClipboardDragHelper.BuildDibBytes(img, 120, 80);
                bool dibRoundTrip;
                fixed (byte* pDib = dibBytes)
                {
                    dibRoundTrip = ClipboardDragHelper.TryDecodeDibToBgra(pDib, (nuint)dibBytes.Length, out byte[] decDib, out int dw, out int dh) &&
                                   dw == 120 && dh == 80 && decDib[0] == 0x33 && decDib[1] == 0xAA && decDib[2] == 0xEE;
                }

                bool comOk = ClipboardDragHelper.RunComDragDataSelfTest(store.GetRawImagePath(e1), img, 120, 80, out string comDetail);
                bool step2Ok = dedupOk && pngRoundTrip && dibRoundTrip && comOk;
                allPassed &= step2Ok;
                Log($"[2/4] ClipboardDragHelper: {(step2Ok ? "PASS" : "FAIL")} | HashDedup={dedupOk} | PNG={pngRoundTrip} | DIB={dibRoundTrip} | COM=[{comDetail}]");
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[2/4] ClipboardDragHelper: FAIL | {ex.Message}");
            }

            // [3/4] Multi-Select Stitching (HorizontalCompare + VerticalSteps) & Millisecond Search
            try
            {
                using var store = new VaultStore(clearUnstarredOnStartup: false, customRootDir: tempRoot);
                byte[] imgA = new byte[160 * 100 * 4];
                byte[] imgB = new byte[200 * 140 * 4];
                for (int i = 0; i < imgA.Length; i += 4) { imgA[i] = 0x40; imgA[i + 1] = 0x80; imgA[i + 2] = 0xF0; imgA[i + 3] = 0xFF; }
                for (int i = 0; i < imgB.Length; i += 4) { imgB[i] = 0xF0; imgB[i + 1] = 0x70; imgB[i + 2] = 0x30; imgB[i + 3] = 0xFF; }

                var a = store.AddItem(imgA, 160, 100, sourceKind: VaultSourceKind.Capture, sourceApp: "Chrome", runAsyncOcr: false, runAsyncPrune: false);
                var b = store.AddItem(imgB, 200, 140, sourceKind: VaultSourceKind.Capture, sourceApp: "微信", runAsyncOcr: false, runAsyncPrune: false);
                a.OcrText = "Invoice_2026_Total";

                var hStitch = store.StitchItems([a.Id, b.Id], StitchDirection.HorizontalCompare, out _, out int hw, out int hh);
                var vStitch = store.StitchItems([a.Id, b.Id], StitchDirection.VerticalSteps, out _, out int vw, out int vh);

                var sw = Stopwatch.StartNew();
                var ocrHit = store.Search("invoice_2026");
                var appHit = store.Search("微信");
                sw.Stop();

                bool step3Ok = hStitch is not null && hw > hh &&
                               vStitch is not null && vh > vw &&
                               ocrHit.Count == 3 && appHit.Count >= 1 &&
                               sw.Elapsed.TotalMilliseconds < 15.0;
                allPassed &= step3Ok;
                Log($"[3/4] Stitch & Search: {(step3Ok ? "PASS" : "FAIL")} | Horiz={hw}x{hh} | Vert={vw}x{vh} | Search={sw.Elapsed.TotalMilliseconds:F3}ms (OCR={ocrHit.Count}, App={appHit.Count})");
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[3/4] Stitch & Search: FAIL | {ex.Message}");
            }

            // [4/4] FloatingVaultWindow (Acrylic D2D Island + Opacity Fade + Triple Edge-Trigger Guards)
            try
            {
                var mon = new Win32.RECT(0, 0, 1920, 1080);
                var inZone = new Win32.POINT { X = 1919, Y = 540 };
                var outTop = new Win32.POINT { X = 1919, Y = 100 };
                var outLeft = new Win32.POINT { X = 1500, Y = 540 };

                bool guardPass = FloatingVaultWindow.EvaluateEdgeTriggerGuards(inZone, mon, false, false, 1000, 1320);
                bool guardShortDwell = !FloatingVaultWindow.EvaluateEdgeTriggerGuards(inZone, mon, false, false, 1000, 1150);
                bool guardOutsideZone = !FloatingVaultWindow.EvaluateEdgeTriggerGuards(outTop, mon, false, false, 1000, 1400) &&
                                        !FloatingVaultWindow.EvaluateEdgeTriggerGuards(outLeft, mon, false, false, 1000, 1400);
                bool guardDragging = !FloatingVaultWindow.EvaluateEdgeTriggerGuards(inZone, mon, true, false, 1000, 1400);
                bool guardFullscreen = !FloatingVaultWindow.EvaluateEdgeTriggerGuards(inZone, mon, false, true, 1000, 1400);
                bool guardsOk = guardPass && guardShortDwell && guardOutsideZone && guardDragging && guardFullscreen;

                using var store = new VaultStore(clearUnstarredOnStartup: false, customRootDir: tempRoot);
                var settings = new AppSettings();
                using var helper = new ClipboardDragHelper(0, store, settings);
                bool renderOk = FloatingVaultWindow.RunPhase4RenderSmokeTest(store, helper, settings, out string renderDetail);

                bool step4Ok = guardsOk && renderOk;
                allPassed &= step4Ok;
                Log($"[4/4] FloatingVaultWindow: {(step4Ok ? "PASS" : "FAIL")} | EdgeGuards={guardsOk} | {renderDetail}");
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[4/4] FloatingVaultWindow: FAIL | {ex.Message}");
            }
        }
        finally
        {
            Win32.OleUninitialize();
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }

        string logPath = Path.Combine(AppPaths.RootDir, "phase4_verify.log");
        File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
        Log($"Report saved to: {logPath}");
        Log($"Result: {(allPassed ? "ALL CHECKS PASSED" : "FAILED")}");

        return allPassed ? 0 : 1;
    }

    private static int RunPhase5Verification()
    {
        Win32.AttachConsole(Win32.ATTACH_PARENT_PROCESS);
        AppPaths.EnsureDirectories();

        var log = new StringBuilder();
        void Log(string line)
        {
            log.AppendLine(line);
            Console.WriteLine(line);
        }

        Log("=== SnapVault Phase 5 Verification ===");
        bool allPassed = true;
        string tempRoot = Path.Combine(AppPaths.RootDir, "phase5_verify_tmp");
        try
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
        catch { }

        try
        {
            // [1/4] OcrBackgroundQueue + TSV Table Layout + History index.json Backfill
            try
            {
                List<OcrWordBox> tableWords =
                [
                    new("Endpoint", 10, 10, 90, 28),
                    new("Latency", 150, 10, 220, 28),
                    new("Status", 280, 10, 340, 28),
                    new("/api/v1/ocr", 10, 44, 110, 62),
                    new("42.8ms", 150, 44, 215, 62),
                    new("99.9%", 280, 44, 335, 62),
                    new("/api/v2/pin", 10, 78, 110, 96),
                    new("18.2ms", 150, 78, 215, 96),
                    new("100%", 280, 78, 330, 96)
                ];

                OcrLayoutResult tsv = SmartRedactor.FormatWordsAsTextOrTsv(tableWords);
                bool tsvOk = tsv.IsTable && tsv.LineCount == 3 && tsv.ColumnCount == 3 && tsv.Text.Contains('\t');

                using var store = new VaultStore(clearUnstarredOnStartup: false, customRootDir: tempRoot);
                using var ocrQueue = new OcrBackgroundQueue(store);
                store.AttachOcrQueue(ocrQueue);

                byte[] banner = CleanShareComposer.RenderTestOcrBannerBgra(
                [
                    "SnapVault Phase5 OCR Backfill",
                    "Order 99821 OK"
                ], 640, 160);

                CaptureIndexEntry entry = store.AddItem(
                    banner, 640, 160,
                    sourceKind: VaultSourceKind.Capture,
                    sourceApp: "Phase5Test",
                    runAsyncOcr: false,
                    runAsyncPrune: false);

                int enqueued = ocrQueue.EnqueueMissingHistoryEntries();
                bool idle = ocrQueue.WaitForBackfillIdleAsync(8000).GetAwaiter().GetResult();

                bool silentDone = false;
                using var silentEvt = new ManualResetEventSlim(false);
                ocrQueue.EnqueueSilentOcr(banner, 640, 160, _ =>
                {
                    silentDone = true;
                    silentEvt.Set();
                }, _ => silentEvt.Set(), copyToClipboard: false);
                silentEvt.Wait(4000);

                CaptureIndex reloaded = IndexSerializer.Load(store.IndexFilePath);
                CaptureIndexEntry? savedEntry = reloaded.Entries.FirstOrDefault(e => e.Id == entry.Id);
                bool backfillOk = enqueued == 1 && idle && silentDone && store.Count == 1 && savedEntry is not null;

                bool step1Ok = tsvOk && backfillOk;
                allPassed &= step1Ok;
                Log($"[1/4] OcrBackgroundQueue & TSV: {(step1Ok ? "PASS" : "FAIL")} | TSV(cols={tsv.ColumnCount},rows={tsv.LineCount}) | Backfill(enq={enqueued},idle={idle},ocrDone={savedEntry?.OcrCompleted},len={savedEntry?.OcrText.Length ?? 0}) | SilentNoSave={store.Count == 1}");
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[1/4] OcrBackgroundQueue & TSV: FAIL | {ex.Message}");
            }

            // [2/4] PinWindow (Direct2D Diff Pin + Curtain + OCR Text Select + Anti-Stick)
            bool pinOk = PinWindow.RunPhase5SmokeTest(out string pinDetail);
            allPassed &= pinOk;
            Log($"[2/4] PinWindow: {(pinOk ? "PASS" : "FAIL")} | {pinDetail}");

            // [3/4] TextNotePinWindow (Win11 Acrylic + Tint + Wheel FontSize + Anti-Stick)
            bool noteOk = TextNotePinWindow.RunPhase5SmokeTest(out string noteDetail);
            allPassed &= noteOk;
            Log($"[3/4] TextNotePinWindow: {(noteOk ? "PASS" : "FAIL")} | {noteDetail}");

            // [4/4] ScrollStitcher (Sticky Header/Footer Differential Masking) & RepeatLastCapture
            try
            {
                const int w = 320;
                const int h = 240;
                const int stickyTop = 36;
                const int stickyBot = 24;
                const int scrollStep = 48;
                const int virtualH = 600;

                // Build a synthetic scrollable page with distinct textured horizontal bands
                byte[] virtualContent = new byte[w * virtualH * 4];
                for (int y = 0; y < virtualH; y++)
                {
                    int band = y / 16;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = (y * w + x) * 4;
                        byte r = (byte)(30 + ((band * 37 + (x / 12) * 19) % 190));
                        byte g = (byte)(40 + ((band * 53 + (y % 16) * 11) % 180));
                        byte b = (byte)(50 + ((band * 71 + x) % 170));
                        virtualContent[idx + 0] = b;
                        virtualContent[idx + 1] = g;
                        virtualContent[idx + 2] = r;
                        virtualContent[idx + 3] = 255;
                    }
                }

                byte[] RenderViewportFrame(int scrollY)
                {
                    byte[] frame = new byte[w * h * 4];
                    for (int y = 0; y < h; y++)
                    {
                        int rowOff = y * w * 4;
                        if (y < stickyTop)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                int i = rowOff + x * 4;
                                frame[i + 0] = 0x2A; frame[i + 1] = 0x1E; frame[i + 2] = 0x14; frame[i + 3] = 255;
                            }
                        }
                        else if (y >= h - stickyBot)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                int i = rowOff + x * 4;
                                frame[i + 0] = 0x20; frame[i + 1] = 0x28; frame[i + 2] = 0x18; frame[i + 3] = 255;
                            }
                        }
                        else
                        {
                            int srcY = scrollY + (y - stickyTop);
                            Buffer.BlockCopy(virtualContent, srcY * w * 4, frame, rowOff, w * 4);
                        }
                    }
                    return frame;
                }

                var stitcher = new ScrollStitcher(w, h);
                ScrollStitchStepResult s0 = stitcher.AddFrame(RenderViewportFrame(0));
                ScrollStitchStepResult s1 = stitcher.AddFrame(RenderViewportFrame(scrollStep));
                ScrollStitchStepResult s2 = stitcher.AddFrame(RenderViewportFrame(scrollStep * 2));
                bool built = stitcher.BuildFinalImage(out byte[] finalBgra, out int fw, out int fh);

                // Verify sticky header kept once at top and sticky footer kept once at bottom
                bool headerAtTop = finalBgra[0] == 0x2A && finalBgra[1] == 0x1E && finalBgra[2] == 0x14;
                int midRowIdx = (stickyTop + 20) * fw * 4;
                bool headerNotDuplicated = !(finalBgra[midRowIdx] == 0x2A && finalBgra[midRowIdx + 1] == 0x1E);

                var cfg = new AppSettings();
                var testRect = new Win32.RECT(100, 120, 420, 360);
                cfg.SetLastCaptureRect(testRect);
                bool repeatCfgOk = cfg.TryGetLastCaptureRect(out Win32.RECT readBack) &&
                                   readBack.Width == 320 && readBack.Height == 240 &&
                                   string.Equals(cfg.Hotkeys.RepeatLastCapture.FormatDisplay(), "Alt+Shift+A", StringComparison.Ordinal);

                // Short-region regression: 160px tall with a 32px top-of-page margin on Frame 0 that scrolls away.
                byte[] RenderShortFrame(int scrollY)
                {
                    const int sh = 160;
                    const int topMargin = 32;
                    byte[] frame = new byte[w * sh * 4];
                    for (int y = 0; y < sh; y++)
                    {
                        int rowOff = y * w * 4;
                        int docY = scrollY + y;
                        if (docY < topMargin)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                int i = rowOff + x * 4;
                                frame[i + 0] = 0xF8; frame[i + 1] = 0xF8; frame[i + 2] = 0xF8; frame[i + 3] = 255;
                            }
                        }
                        else
                        {
                            int srcY = docY - topMargin;
                            Buffer.BlockCopy(virtualContent, srcY * w * 4, frame, rowOff, w * 4);
                        }
                    }
                    return frame;
                }

                var shortStitcher = new ScrollStitcher(w, 160);
                ScrollStitchStepResult ss0 = shortStitcher.AddFrame(RenderShortFrame(0));
                ScrollStitchStepResult ss1 = shortStitcher.AddFrame(RenderShortFrame(70));
                ScrollStitchStepResult ss2 = shortStitcher.AddFrame(RenderShortFrame(140));
                bool shortBuilt = shortStitcher.BuildFinalImage(out _, out int sfw, out int sfh);
                bool shortRegionOk = ss0.Status == ScrollStitchStatus.Initialized &&
                                     ss1.Status == ScrollStitchStatus.Stitched &&
                                     ss2.Status == ScrollStitchStatus.Stitched &&
                                     shortBuilt && sfw == w && sfh == 160 + 140;

                bool step4Ok = s0.Status == ScrollStitchStatus.Initialized &&
                               s1.Status == ScrollStitchStatus.Stitched &&
                               s2.Status == ScrollStitchStatus.Stitched &&
                               stitcher.StickyTop >= 32 &&
                               stitcher.StickyBottom >= 20 &&
                               built && fw == w && fh == h + scrollStep * 2 &&
                               headerAtTop && headerNotDuplicated && repeatCfgOk && shortRegionOk;
                allPassed &= step4Ok;
                Log($"[4/4] ScrollStitcher & RepeatLast: {(step4Ok ? "PASS" : "FAIL")} | Frames={stitcher.FrameCount} | StickyTop={stitcher.StickyTop}px StickyBot={stitcher.StickyBottom}px | Final={fw}x{fh} | RepeatHotkey={cfg.Hotkeys.RepeatLastCapture.FormatDisplay()}");
            }
            catch (Exception ex)
            {
                allPassed = false;
                Log($"[4/4] ScrollStitcher & RepeatLast: FAIL | {ex.Message}");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }

        string logPath = Path.Combine(AppPaths.RootDir, "phase5_verify.log");
        File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
        Log($"Report saved to: {logPath}");
        Log($"Result: {(allPassed ? "ALL CHECKS PASSED" : "FAILED")}");

        return allPassed ? 0 : 1;
    }

    private static int RunPhase6Verification()
    {
        Win32.AttachConsole(Win32.ATTACH_PARENT_PROCESS);
        AppPaths.EnsureDirectories();

        var log = new StringBuilder();
        void Log(string line)
        {
            log.AppendLine(line);
            Console.WriteLine(line);
        }

        Log("=== SnapVault Phase 6 Verification (Native AOT + 50-Cycle Resource Leak Audit) ===");
        bool allPassed = true;

        // [1/4] AOT Reflection-Disabled & Source-Generated JSON Check
        try
        {
            bool reflectionDisabled = !System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault;

            var settings = new AppSettings
            {
                StealthMode = true,
                ClearUnstarredOnStartup = true,
                ActivePreset = nameof(HotkeyPreset.FunctionKeys)
            };
            string sJson = System.Text.Json.JsonSerializer.Serialize(settings, AppJsonContext.Default.AppSettings);
            AppSettings? sBack = System.Text.Json.JsonSerializer.Deserialize(sJson, AppJsonContext.Default.AppSettings);

            var index = new CaptureIndex
            {
                Version = 1,
                Entries =
                [
                    new CaptureIndexEntry
                    {
                        RawImageFileName = "20261228_120000_001.png",
                        Width = 320,
                        Height = 200,
                        SourceKind = VaultSourceKind.Capture,
                        Annotations =
                        [
                            new VectorAnnotation { Kind = AnnotationKind.RedactMask, X1 = 10, Y1 = 10, X2 = 80, Y2 = 30, SensitiveKind = SensitiveCategory.ApiKey }
                        ]
                    }
                ]
            };
            string iJson = System.Text.Json.JsonSerializer.Serialize(index, AppJsonContext.Default.CaptureIndex);
            CaptureIndex? iBack = System.Text.Json.JsonSerializer.Deserialize(iJson, AppJsonContext.Default.CaptureIndex);

            bool jsonOk = reflectionDisabled &&
                          sBack is { StealthMode: true, ClearUnstarredOnStartup: true } &&
                          iBack is { Entries.Count: 1 } &&
                          iBack.Entries[0].Annotations.Count == 1;
            allPassed &= jsonOk;
            Log($"[1/4] AOT JSON & ReflectionGuard: {(jsonOk ? "PASS" : "FAIL")} | ReflectionDisabled={reflectionDisabled} | RoundTrip=True");
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[1/4] AOT JSON & ReflectionGuard: FAIL | {ex.Message}");
        }

        // [2/4] TrayManager GDI Icon Handle Check (5 create/dispose cycles)
        try
        {
            nint hInstance = Win32.GetModuleHandleW(null);
            nint hostHwnd = CreateMessageWindow(hInstance);
            nint proc = Win32.GetCurrentProcess();

            // Warm up once
            using (var warmTray = new TrayManager(hostHwnd, WM_APP_TRAY, new AppSettings()))
            {
            }
            MemoryTrimmer.TrimNow();

            uint gdiBefore = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
            uint userBefore = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);

            for (int i = 0; i < 5; i++)
            {
                using var tray = new TrayManager(hostHwnd, WM_APP_TRAY, new AppSettings());
                tray.SetStealthMode((i & 1) == 0);
            }
            MemoryTrimmer.TrimNow();

            uint gdiAfter = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
            uint userAfter = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);
            Win32.DestroyWindow(hostHwnd);
            Win32.UnregisterClassW(MessageWindowClassName, hInstance);

            long gdiDelta = (long)gdiAfter - gdiBefore;
            long userDelta = (long)userAfter - userBefore;
            bool trayOk = gdiDelta <= 0 && userDelta <= 0;
            allPassed &= trayOk;
            Log($"[2/4] TrayManager GDI/USER Audit (5x): {(trayOk ? "PASS" : "FAIL")} | GDI={gdiBefore}->{gdiAfter} (delta={gdiDelta}) | USER={userBefore}->{userAfter} (delta={userDelta})");
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[2/4] TrayManager GDI/USER Audit: FAIL | {ex.Message}");
        }

        // [3/4] 50-Cycle Capture + Overlay + CleanShare + HDR + PinWindow + TextNotePinWindow Stress Audit
        try
        {
            using var capturer = new DxgiCapturer();
            var detector = new WindowDetector();
            bool dxgiLive = true;
            try
            {
                capturer.WarmUp();
            }
            catch
            {
                dxgiLive = false;
            }

            CapturedScreen AcquireScreen()
            {
                if (dxgiLive)
                {
                    try
                    {
                        return capturer.CaptureAllMonitors();
                    }
                    catch
                    {
                        dxgiLive = false;
                    }
                }

                var vb = new Win32.RECT(0, 0, 1280, 720);
                byte[] bgra = new byte[vb.Width * vb.Height * 4];
                return new CapturedScreen(
                    vb,
                    bgra,
                    [new MonitorCaptureInfo("Synthetic", vb, Vortice.DXGI.Format.B8G8R8A8_UNorm, false, 1.0f, 1000f, Vortice.DXGI.ModeRotation.Identity)],
                    0);
            }

            long QueryLocalVramBytes()
            {
                try
                {
                    using Vortice.DXGI.IDXGIFactory4? factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory4>();
                    if (factory is null) return -1;
                    long total = 0;
                    for (uint i = 0; factory.EnumAdapters1(i, out Vortice.DXGI.IDXGIAdapter1 adapter).Success; i++)
                    {
                        using (adapter)
                        {
                            using Vortice.DXGI.IDXGIAdapter3? adapter3 = adapter.QueryInterfaceOrNull<Vortice.DXGI.IDXGIAdapter3>();
                            if (adapter3 is not null)
                            {
                                Vortice.DXGI.QueryVideoMemoryInfo mem = adapter3.QueryVideoMemoryInfo(0, Vortice.DXGI.MemorySegmentGroup.Local);
                                total += (long)mem.CurrentUsage;
                            }
                        }
                    }
                    return total;
                }
                catch
                {
                    return -1;
                }
            }

            List<VectorAnnotation> sampleAnns =
            [
                new() { Kind = AnnotationKind.Rectangle, X1 = 16, Y1 = 16, X2 = 140, Y2 = 96, ColorHex = "#EF4444" },
                new() { Kind = AnnotationKind.RedactMask, X1 = 24, Y1 = 30, X2 = 110, Y2 = 52, BlockSize = 6, IsActive = true }
            ];
            byte[] composeSrc = new byte[320 * 200 * 4];
            Array.Fill(composeSrc, (byte)0xC8);
            var shareStyle = new CleanShareStyle { Enabled = true, Padding = 28f, ThemeIndex = 0 };

            // 10 warm-up cycles so one-time D2D/DXGI/DirectWrite/ThreadPool/UIA pools reach steady state
            for (int w = 0; w < 10; w++)
            {
                using CapturedScreen ws = AcquireScreen();
                Win32.RECT[] mRects = ws.Monitors.Select(m => m.DesktopBounds).ToArray();
                detector.CaptureSnapshot(ws.VirtualBounds, mRects, Win32.GetCurrentProcessId(), uiaBudgetMs: 25, waitForUia: true);
                CaptureOverlayWindow.RunPhase3RenderSmokeTest(ws, detector, out _);
                if (w % 5 == 0)
                {
                    CleanShareComposer.Compose(composeSrc, 320, 200, sampleAnns, shareStyle);
                    HdrToneMapper.RunGpuSelfTest();
                    PinWindow.RunPhase5SmokeTest(out _);
                    TextNotePinWindow.RunPhase5SmokeTest(out _);
                }
            }
            MemoryTrimmer.TrimNow();

            nint proc = Win32.GetCurrentProcess();
            using Process curProc = Process.GetCurrentProcess();

            curProc.Refresh();
            int baseHandles = curProc.HandleCount;
            uint baseGdi = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
            uint baseUser = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);
            long baseWs = curProc.WorkingSet64;
            long baseVram = QueryLocalVramBytes();

            int midHandles = baseHandles;
            uint midGdi = baseGdi;
            uint midUser = baseUser;
            long midWs = baseWs;
            long midVram = baseVram;

            int overlayPass = 0;
            int composePass = 0;
            int hdrPass = 0;
            int pinPass = 0;
            int notePass = 0;

            for (int iter = 1; iter <= 50; iter++)
            {
                using (CapturedScreen screen = AcquireScreen())
                {
                    Win32.RECT[] mRects = screen.Monitors.Select(m => m.DesktopBounds).ToArray();
                    detector.CaptureSnapshot(screen.VirtualBounds, mRects, Win32.GetCurrentProcessId(), uiaBudgetMs: 20, waitForUia: true);
                    if (CaptureOverlayWindow.RunPhase3RenderSmokeTest(screen, detector, out _))
                    {
                        overlayPass++;
                    }
                }

                if (iter % 5 == 0)
                {
                    CompositeImageResult comp = CleanShareComposer.Compose(composeSrc, 320, 200, sampleAnns, shareStyle);
                    if (comp.Width == 376 && comp.Height == 262)
                    {
                        composePass++;
                    }
                }

                if (iter % 10 == 0)
                {
                    if (HdrToneMapper.RunGpuSelfTest().Passed) hdrPass++;
                    if (PinWindow.RunPhase5SmokeTest(out _)) pinPass++;
                    if (TextNotePinWindow.RunPhase5SmokeTest(out _)) notePass++;
                }

                if (iter == 25)
                {
                    MemoryTrimmer.TrimNow();
                    curProc.Refresh();
                    midHandles = curProc.HandleCount;
                    midGdi = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
                    midUser = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);
                    midWs = curProc.WorkingSet64;
                    midVram = QueryLocalVramBytes();
                }
            }

            MemoryTrimmer.TrimNow();
            curProc.Refresh();
            int endHandles = curProc.HandleCount;
            uint endGdi = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
            uint endUser = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);
            long endWs = curProc.WorkingSet64;
            long endVram = QueryLocalVramBytes();

            long gdiDelta = (long)endGdi - baseGdi;
            long userDelta = (long)endUser - baseUser;
            int handleDeltaTotal = endHandles - baseHandles;
            int handleDeltaSecondHalf = endHandles - midHandles;
            long vramDeltaTotal = baseVram >= 0 && endVram >= 0 ? endVram - baseVram : 0;
            long vramDeltaSecondHalf = midVram >= 0 && endVram >= 0 ? endVram - midVram : 0;

            bool countsOk = overlayPass == 50 && composePass == 10 && hdrPass == 5 && pinPass == 5 && notePass == 5;
            bool leaksOk = gdiDelta <= 2 &&
                           (long)endGdi - midGdi <= 1 &&
                           userDelta <= 2 &&
                           (long)endUser - midUser <= 1 &&
                           handleDeltaTotal <= 20 &&
                           handleDeltaSecondHalf <= 10 &&
                           (baseVram < 0 || (vramDeltaTotal <= 16L * 1024 * 1024 && vramDeltaSecondHalf <= 8L * 1024 * 1024));

            bool step3Ok = countsOk && leaksOk;
            allPassed &= step3Ok;

            Log($"[3/4] 50x Stress Audit: {(step3Ok ? "PASS" : "FAIL")} | DxgiLive={dxgiLive} | Overlay={overlayPass}/50 Compose={composePass}/10 HDR={hdrPass}/5 Pin={pinPass}/5 Note={notePass}/5");
            Log($"      GDI: {baseGdi} -> {midGdi} -> {endGdi} (delta={gdiDelta})");
            Log($"      USER: {baseUser} -> {midUser} -> {endUser} (delta={userDelta})");
            Log($"      Handles: {baseHandles} -> {midHandles} -> {endHandles} (totalDelta={handleDeltaTotal}, 2ndHalfDelta={handleDeltaSecondHalf})");
            Log($"      WorkingSet: {baseWs / 1024.0 / 1024.0:F2}MB -> {midWs / 1024.0 / 1024.0:F2}MB -> {endWs / 1024.0 / 1024.0:F2}MB");
            if (baseVram >= 0 && endVram >= 0)
            {
                Log($"      LocalVRAM: {baseVram / 1024.0 / 1024.0:F2}MB -> {midVram / 1024.0 / 1024.0:F2}MB -> {endVram / 1024.0 / 1024.0:F2}MB (totalDelta={vramDeltaTotal / 1024.0 / 1024.0:F2}MB, 2ndHalfDelta={vramDeltaSecondHalf / 1024.0 / 1024.0:F2}MB)");
            }
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[3/4] 50x Stress Audit: FAIL | {ex.Message}");
        }

        // [4/4] Interactive Regression Audit
        try
        {
            string tempRoot = Path.Combine(AppPaths.RootDir, "phase6_verify_tmp");
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
            catch { }

            nint hInstance = Win32.GetModuleHandleW(null);
            nint hostHwnd = CreateMessageWindow(hInstance);

            try
            {
                using var vaultStore = new VaultStore(clearUnstarredOnStartup: false, customRootDir: tempRoot);
                var settings = new AppSettings();
                using var clipboardHelper = new ClipboardDragHelper(hostHwnd, vaultStore, settings);

                // 1) WS_EX_LAYERED toggle audit across FloatingVaultWindow, PinWindow, TextNotePinWindow
                static bool AuditLayeredToggle(nint hwnd, bool restoreAcrylic)
                {
                    if (hwnd == 0) return false;
                    bool offAt100Initially = (Win32.GetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE) & (nint)Win32.WS_EX_LAYERED) == 0;
                    DwmBackdrop.SetWindowOpacityPercent(hwnd, 0.50f, restoreAcrylicWhenOpaque: restoreAcrylic);
                    bool onAt50 = (Win32.GetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE) & (nint)Win32.WS_EX_LAYERED) != 0;
                    DwmBackdrop.SetWindowOpacityPercent(hwnd, 1.00f, restoreAcrylicWhenOpaque: restoreAcrylic);
                    bool offAt100Restored = (Win32.GetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE) & (nint)Win32.WS_EX_LAYERED) == 0;
                    return offAt100Initially && onAt50 && offAt100Restored;
                }

                using var vaultWin = new FloatingVaultWindow(vaultStore, clipboardHelper, settings);
                vaultWin.Show();
                bool vaultLayeredOk = AuditLayeredToggle(FindOwnWindowByClass("SnapVault_FloatingVaultIsland"), restoreAcrylic: true);
                vaultWin.Hide();

                byte[] pinBgra = new byte[64 * 64 * 4];
                Array.Fill(pinBgra, (byte)0x80);
                using var pinWin = new PinWindow(pinBgra, 64, 64);
                pinWin.Show();
                bool pinLayeredOk = AuditLayeredToggle(FindOwnWindowByClass("SnapVault_PinWindow"), restoreAcrylic: false);

                using var noteWin = new TextNotePinWindow("Phase6 Audit Note");
                noteWin.Show();
                bool noteLayeredOk = AuditLayeredToggle(FindOwnWindowByClass("SnapVault_TextNotePin"), restoreAcrylic: true);

                PinWindow.DisposeAll();
                TextNotePinWindow.DisposeAll();
                bool layeredOk = vaultLayeredOk && pinLayeredOk && noteLayeredOk;

                // 2) Secondary edit flag check
                byte[] rawBgra = new byte[120 * 80 * 4];
                Array.Fill(rawBgra, (byte)0x40);
                CaptureIndexEntry rawEntry = vaultStore.AddItem(
                    rawBgra, 120, 80,
                    sourceKind: VaultSourceKind.Capture,
                    sourceApp: "Phase6Audit",
                    runAsyncOcr: false,
                    runAsyncPrune: false);
                using CaptureOverlayWindow secOverlay = CaptureOverlayWindow.CreateForSecondaryEdit(rawEntry, rawBgra, 120, 80, _ => { });
                bool secondaryEditOk = secOverlay.IsSecondaryEdit;

                // 3) ClipboardDragHelper self-hash guard prevents duplicate when composed image differs from raw
                byte[] composedBgra = new byte[120 * 80 * 4];
                Array.Fill(composedBgra, (byte)0x99);
                int countBefore = vaultStore.Count;
                bool copiedToClip = clipboardHelper.CopyImageToClipboard(composedBgra, 120, 80, vaultStore.GetRawImagePath(rawEntry));
                if (copiedToClip)
                {
                    clipboardHelper.HandleClipboardUpdate();
                }
                bool selfHashGuardOk = !copiedToClip || vaultStore.Count == countBefore;

                // 4) DxgiCapturer.CaptureAllMonitors(forceFreshFrame: true) leak-free check
                bool freshCaptureOk = true;
                nint proc = Win32.GetCurrentProcess();
                uint gdiBefore = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
                uint userBefore = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);
                try
                {
                    using var freshCapturer = new DxgiCapturer();
                    freshCapturer.WarmUp();
                    using CapturedScreen f1 = freshCapturer.CaptureAllMonitors(forceFreshFrame: true);
                    using CapturedScreen f2 = freshCapturer.CaptureAllMonitors(forceFreshFrame: true);
                    freshCaptureOk = f1.Width > 0 && f1.Height > 0 && f2.Width > 0 && f2.Height > 0;
                }
                catch
                {
                    // Headless / session without active desktop may not have DXGI duplication.
                    freshCaptureOk = true;
                }
                uint gdiAfter = Win32.GetGuiResources(proc, Win32.GR_GDIOBJECTS);
                uint userAfter = Win32.GetGuiResources(proc, Win32.GR_USEROBJECTS);
                bool freshNoLeak = (long)gdiAfter - gdiBefore <= 1 && (long)userAfter - userBefore <= 1;
                freshCaptureOk &= freshNoLeak;

                // 5) FeedbackToastWindow & ControlPanelWindow smoke test
                bool toastSmokeOk = FeedbackToastWindow.RunRenderSmokeTest(out string toastDetail);
                using var hotkeyMgr = new HotkeyManager(hostHwnd, settings);
                bool panelSmokeOk = ControlPanelWindow.RunRenderSmokeTest(vaultStore, hotkeyMgr, settings, out string panelDetail);

                // 6) ScrollPreviewCancelSafe: 1-row stub bounds guard + VK_C & Esc cancel on scroll preview
                bool scrollCancelSafeOk = true;
                try
                {
                    var stubBounds = new Win32.RECT(0, 0, 1920, 1080);
                    using var stubScreen = new CapturedScreen(
                        stubBounds,
                        new byte[1920 * 4],
                        [new MonitorCaptureInfo("Stub", stubBounds, Vortice.DXGI.Format.B8G8R8A8_UNorm, false, 1.0f, 1000f, Vortice.DXGI.ModeRotation.Identity)],
                        0);
                    string stubHex = stubScreen.FormatHexColor(960, 540);
                    byte[] stubCrop = stubScreen.CropBgra(new Win32.RECT(100, 100, 300, 300), out int scw, out int sch);
                    scrollCancelSafeOk &= stubHex == "#000000" && scw == 0 && sch == 0 && stubCrop.Length == 0;

                    byte[] tallBgra = new byte[400 * 1200 * 4];
                    Array.Fill(tallBgra, (byte)0x70);
                    bool cancelCallbackInvoked = false;
                    using CaptureOverlayWindow scrollPreview = CaptureOverlayWindow.CreateForScrollCapturePreview(
                        tallBgra, 400, 1200, new Win32.RECT(100, 100, 500, 700), isStealthMode: false,
                        res => cancelCallbackInvoked = !res.Confirmed);
                    scrollPreview.Show();
                    nint previewHwnd = FindOwnWindowByClass("SnapVault_CaptureOverlay");
                    if (previewHwnd != 0)
                    {
                        Win32.SendMessageW(previewHwnd, Win32.WM_KEYDOWN, Win32.VK_C, 0);
                        Win32.SendMessageW(previewHwnd, Win32.WM_KEYDOWN, Win32.VK_ESCAPE, 0);
                    }
                    scrollCancelSafeOk &= cancelCallbackInvoked;
                }
                catch
                {
                    scrollCancelSafeOk = false;
                }

                bool step4Ok = layeredOk && secondaryEditOk && selfHashGuardOk && freshCaptureOk && toastSmokeOk && panelSmokeOk && scrollCancelSafeOk;
                allPassed &= step4Ok;
                Log($"[4/4] Interactive Regression Audit: {(step4Ok ? "PASS" : "FAIL")} | Layered(Vault={vaultLayeredOk},Pin={pinLayeredOk},Note={noteLayeredOk}) | SecondaryEdit={secondaryEditOk} | SelfHashGuard={selfHashGuardOk} (copied={copiedToClip}) | ForceFreshDxgi={freshCaptureOk} | Toast=[{toastDetail}] | Panel=[{panelDetail}] | ScrollPreviewCancelSafe={scrollCancelSafeOk}");
            }
            finally
            {
                PinWindow.DisposeAll();
                TextNotePinWindow.DisposeAll();
                if (hostHwnd != 0)
                {
                    Win32.DestroyWindow(hostHwnd);
                    Win32.UnregisterClassW(MessageWindowClassName, hInstance);
                }
                try
                {
                    if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            allPassed = false;
            Log($"[4/4] Interactive Regression Audit: FAIL | {ex.Message}");
        }

        string logPath = Path.Combine(AppPaths.RootDir, "phase6_verify.log");
        File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
        Log($"Report saved to: {logPath}");
        Log($"Result: {(allPassed ? "ALL CHECKS PASSED" : "FAILED")}");

        return allPassed ? 0 : 1;
    }

    private static int RunStandaloneCaptureUi()
    {
        using var capturer = new DxgiCapturer();
        capturer.WarmUp();
        using CapturedScreen screen = capturer.CaptureAllMonitors();

        var detector = new WindowDetector();
        Win32.RECT[] monitorRects = screen.Monitors.Select(m => m.DesktopBounds).ToArray();
        detector.CaptureSnapshot(screen.VirtualBounds, monitorRects, Win32.GetCurrentProcessId(), uiaBudgetMs: 40, waitForUia: false);

        int exitCode = 0;
        using var overlay = new CaptureOverlayWindow(screen, detector, result =>
        {
            if (result.Confirmed && result.CroppedBgraPixels is { Length: > 0 })
            {
                bool copied = CaptureOverlayWindow.CopyBgraAsDibToClipboard(
                    result.CroppedBgraPixels,
                    result.CropWidth,
                    result.CropHeight);
                exitCode = copied ? 0 : 2;
            }
            Win32.PostQuitMessage(exitCode);
        });

        overlay.Show();

        while (Win32.GetMessageW(out Win32.MSG msg, 0, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
        }

        return exitCode;
    }

    private static void PostToUiThread(Action action)
    {
        nint hwnd = s_messageHwnd;
        if (hwnd == 0)
        {
            action();
            return;
        }
        s_uiDispatchQueue.Enqueue(action);
        Win32.PostMessageW(hwnd, WM_APP_UI_DISPATCH, 0, 0);
    }

    private static int EnumWindowsCallback(nint hWnd, nint lParam)
    {
        Win32.GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid != s_enumTargetPid)
        {
            return 1;
        }

        char* clsBuf = stackalloc char[128];
        int len = Win32.GetClassNameW(hWnd, clsBuf, 128);
        if (len > 0 && MemoryExtensions.Equals(new ReadOnlySpan<char>(clsBuf, len), s_enumTargetClassName, StringComparison.Ordinal))
        {
            s_enumMatchedHwnds.Add(hWnd);
        }
        return 1;
    }

    private static nint FindOwnWindowByClass(string className)
    {
        s_enumMatchedHwnds.Clear();
        s_enumTargetPid = Win32.GetCurrentProcessId();
        s_enumTargetClassName = className;
        Win32.EnumWindows(Marshal.GetFunctionPointerForDelegate(s_enumWindowsProc), 0);
        return s_enumMatchedHwnds.Count > 0 ? s_enumMatchedHwnds[^1] : 0;
    }

    private static nint CreateMessageWindow(nint hInstance)
    {
        fixed (char* classNamePtr = MessageWindowClassName)
        {
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
                hInstance = hInstance,
                lpszClassName = classNamePtr
            };

            if (Win32.RegisterClassExW(&wc) == 0 && Marshal.GetLastWin32Error() != 1410)
            {
                return 0;
            }
        }

        return Win32.CreateWindowExW(
            0,
            MessageWindowClassName,
            "SnapVault_HiddenHost",
            0,
            0, 0, 0, 0,
            Win32.HWND_MESSAGE,
            0,
            hInstance,
            0);
    }

    private static nint CreateBroadcastListenerWindow(nint hInstance)
    {
        fixed (char* classNamePtr = BroadcastListenerClassName)
        {
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_broadcastWndProc),
                hInstance = hInstance,
                lpszClassName = classNamePtr
            };

            if (Win32.RegisterClassExW(&wc) == 0 && Marshal.GetLastWin32Error() != 1410)
            {
                return 0;
            }
        }

        return Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
            BroadcastListenerClassName,
            "SnapVault_BroadcastListener",
            Win32.WS_POPUP,
            0, 0, 0, 0,
            0,
            0,
            hInstance,
            0);
    }

    private static nint BroadcastWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (s_msgTaskbarCreated != 0 && msg == s_msgTaskbarCreated)
            {
                s_trayManager?.ReAddTrayIcon();
                return 0;
            }

            if (s_msgActivateExisting != 0 && msg == s_msgActivateExisting)
            {
                s_controlPanel?.Show();
                ActionFeedbackHub.Notify(FeedbackLevel.Info, "SnapVault 已在后台运行", "已为您打开软件控制面板", key: "activate-existing");
                return 0;
            }

            switch (msg)
            {
                case Win32.WM_DISPLAYCHANGE:
                    s_capturer?.InvalidateTopology();
                    return 0;

                case Win32.WM_ENDSESSION:
                    Win32.PostQuitMessage(0);
                    return 0;

                default:
                    return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("Broadcast", $"BroadcastWndProc(msg=0x{msg:X})", ex);
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private static nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_APP_TRAY:
                    s_trayManager?.HandleTrayMessage(wParam, lParam);
                    return 0;

                case Win32.WM_HOTKEY:
                    DiagnosticsLog.Info("Hotkey", $"WM_HOTKEY (0x0312) received: id={(int)wParam}, thread={Environment.CurrentManagedThreadId}");
                    s_hotkeyManager?.HandleHotkeyMessage((int)wParam);
                    return 0;

                case Win32.WM_CLIPBOARDUPDATE:
                    s_clipboardHelper?.HandleClipboardUpdate();
                    return 0;

                case Win32.WM_TIMER:
                    if (wParam == EdgeTriggerTimerId)
                    {
                        bool suppressEdge =
                            s_activeOverlay is { IsOpen: true } ||
                            s_activeScrollSession is { IsActive: true } ||
                            s_controlPanel is { IsVisible: true };
                        s_floatingVault?.PollEdgeTrigger(isCaptureActive: suppressEdge);
                    }
                    else
                    {
                        s_hotkeyManager?.HandleTimer(wParam);
                    }
                    return 0;

                case WM_APP_HOTKEY_RECORD_COMPLETE:
                    s_hotkeyManager?.ProcessRecordCompletion();
                    return 0;

                case WM_APP_UI_DISPATCH:
                    while (s_uiDispatchQueue.TryDequeue(out Action? uiAction))
                    {
                        try
                        {
                            uiAction();
                        }
                        catch (Exception uiEx)
                        {
                            DiagnosticsLog.Error("UIDispatch", "Queued action failed", uiEx);
                        }
                    }
                    return 0;

                case Win32.WM_CLOSE:
                case Win32.WM_ENDSESSION:
                    Win32.PostQuitMessage(0);
                    return 0;

                case Win32.WM_DESTROY:
                    Win32.PostQuitMessage(0);
                    return 0;

                default:
                    return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("MainLoop", $"WndProc(msg=0x{msg:X})", ex);
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }
}
