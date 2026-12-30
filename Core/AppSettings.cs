using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SnapVault.Capture;
using SnapVault.Native;

namespace SnapVault.Core;

internal enum HotkeyAction
{
    Capture = 1,
    QuickOcr = 2,
    PinAnything = 3,
    TempVault = 4,
    ToggleIncognito = 5,
    RepeatLastCapture = 6,
    OpenPanel = 7
}

internal enum HotkeyPreset
{
    AltDefault,
    FunctionKeys,
    CtrlShift,
    Custom
}

internal sealed class HotkeyBinding : IEquatable<HotkeyBinding>
{
    public uint Modifiers { get; set; }
    public uint VirtualKey { get; set; }

    public HotkeyBinding()
    {
    }

    public HotkeyBinding(uint modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public HotkeyBinding Clone() => new(Modifiers, VirtualKey);

    public bool Equals(HotkeyBinding? other)
    {
        if (other is null) return false;
        return Modifiers == other.Modifiers && VirtualKey == other.VirtualKey;
    }

    public override bool Equals(object? obj) => Equals(obj as HotkeyBinding);

    public override int GetHashCode() => HashCode.Combine(Modifiers, VirtualKey);

    public string FormatDisplay()
    {
        var sb = new StringBuilder(24);
        if ((Modifiers & Win32.MOD_CONTROL) != 0) sb.Append("Ctrl+");
        if ((Modifiers & Win32.MOD_ALT) != 0) sb.Append("Alt+");
        if ((Modifiers & Win32.MOD_SHIFT) != 0) sb.Append("Shift+");
        if ((Modifiers & Win32.MOD_WIN) != 0) sb.Append("Win+");
        sb.Append(FormatVirtualKey(VirtualKey));
        return sb.ToString();
    }

    private static string FormatVirtualKey(uint vk)
    {
        if (vk is >= 0x41 and <= 0x5A)
        {
            return ((char)vk).ToString();
        }
        if (vk is >= 0x30 and <= 0x39)
        {
            return ((char)vk).ToString();
        }
        if (vk is >= 0x70 and <= 0x7B)
        {
            return $"F{vk - 0x70 + 1}";
        }
        return vk switch
        {
            0x2C => "PrtSc",
            0x20 => "Space",
            0x09 => "Tab",
            0x0D => "Enter",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PgUp",
            0x22 => "PgDn",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0xC0 => "`",
            0xBD => "-",
            0xBB => "=",
            0xDB => "[",
            0xDD => "]",
            0xDC => "\\",
            0xBA => ";",
            0xDE => "'",
            0xBC => ",",
            0xBE => ".",
            0xBF => "/",
            _ => $"0x{vk:X2}"
        };
    }
}

internal sealed class HotkeyMap
{
    public HotkeyBinding Capture { get; set; } = new(Win32.MOD_ALT, 0x41);                      // Alt+A
    public HotkeyBinding QuickOcr { get; set; } = new(Win32.MOD_ALT, 0x54);                     // Alt+T
    public HotkeyBinding PinAnything { get; set; } = new(Win32.MOD_ALT, 0x50);                  // Alt+P
    public HotkeyBinding TempVault { get; set; } = new(Win32.MOD_ALT, 0x20);                    // Alt+Space
    public HotkeyBinding ToggleIncognito { get; set; } = new(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x49); // Alt+Shift+I
    public HotkeyBinding RepeatLastCapture { get; set; } = new(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x41); // Alt+Shift+A
    public HotkeyBinding OpenPanel { get; set; } = new(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x53); // Alt+Shift+S

    public HotkeyBinding Get(HotkeyAction action) => action switch
    {
        HotkeyAction.Capture => Capture,
        HotkeyAction.QuickOcr => QuickOcr,
        HotkeyAction.PinAnything => PinAnything,
        HotkeyAction.TempVault => TempVault,
        HotkeyAction.ToggleIncognito => ToggleIncognito,
        HotkeyAction.RepeatLastCapture => RepeatLastCapture,
        HotkeyAction.OpenPanel => OpenPanel,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null)
    };

    public void Set(HotkeyAction action, HotkeyBinding binding)
    {
        switch (action)
        {
            case HotkeyAction.Capture:
                Capture = binding;
                break;
            case HotkeyAction.QuickOcr:
                QuickOcr = binding;
                break;
            case HotkeyAction.PinAnything:
                PinAnything = binding;
                break;
            case HotkeyAction.TempVault:
                TempVault = binding;
                break;
            case HotkeyAction.ToggleIncognito:
                ToggleIncognito = binding;
                break;
            case HotkeyAction.RepeatLastCapture:
                RepeatLastCapture = binding;
                break;
            case HotkeyAction.OpenPanel:
                OpenPanel = binding;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    public HotkeyMap Clone() => new()
    {
        Capture = Capture.Clone(),
        QuickOcr = QuickOcr.Clone(),
        PinAnything = PinAnything.Clone(),
        TempVault = TempVault.Clone(),
        ToggleIncognito = ToggleIncognito.Clone(),
        RepeatLastCapture = RepeatLastCapture.Clone(),
        OpenPanel = OpenPanel.Clone()
    };
}

internal sealed class AppSettings
{
    public bool StealthMode { get; set; }
    public bool ClearUnstarredOnStartup { get; set; }
    public bool EdgeTriggerEnabled { get; set; } = false;
    public bool ClipboardAutoCapture { get; set; } = true;
    public bool EnableActionHud { get; set; } = true;
    public bool EnableTrayBalloon { get; set; } = false;
    public string ActivePreset { get; set; } = nameof(HotkeyPreset.AltDefault);
    public HotkeyMap Hotkeys { get; set; } = new();
    public int LastCaptureLeft { get; set; }
    public int LastCaptureTop { get; set; }
    public int LastCaptureWidth { get; set; }
    public int LastCaptureHeight { get; set; }

    internal bool TryGetLastCaptureRect(out Win32.RECT rect)
    {
        if (LastCaptureWidth >= 4 && LastCaptureHeight >= 4)
        {
            rect = new Win32.RECT(
                LastCaptureLeft,
                LastCaptureTop,
                LastCaptureLeft + LastCaptureWidth,
                LastCaptureTop + LastCaptureHeight);
            return true;
        }
        rect = default;
        return false;
    }

    internal void SetLastCaptureRect(Win32.RECT rect)
    {
        if (rect.Width < 4 || rect.Height < 4) return;
        LastCaptureLeft = rect.Left;
        LastCaptureTop = rect.Top;
        LastCaptureWidth = rect.Width;
        LastCaptureHeight = rect.Height;
    }

    public HotkeyPreset GetPresetEnum() => ActivePreset switch
    {
        nameof(HotkeyPreset.AltDefault) => HotkeyPreset.AltDefault,
        nameof(HotkeyPreset.FunctionKeys) => HotkeyPreset.FunctionKeys,
        nameof(HotkeyPreset.CtrlShift) => HotkeyPreset.CtrlShift,
        _ => HotkeyPreset.Custom
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFilePath))
            {
                string json = File.ReadAllText(AppPaths.SettingsFilePath, Encoding.UTF8);
                AppSettings? loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings);
                if (loaded is not null)
                {
                    loaded.Hotkeys ??= new HotkeyMap();
                    loaded.Hotkeys.Capture ??= new HotkeyBinding(Win32.MOD_ALT, 0x41);
                    loaded.Hotkeys.QuickOcr ??= new HotkeyBinding(Win32.MOD_ALT, 0x54);
                    loaded.Hotkeys.PinAnything ??= new HotkeyBinding(Win32.MOD_ALT, 0x50);
                    loaded.Hotkeys.TempVault ??= new HotkeyBinding(Win32.MOD_ALT, 0x20);
                    loaded.Hotkeys.ToggleIncognito ??= new HotkeyBinding(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x49);
                    loaded.Hotkeys.RepeatLastCapture ??= new HotkeyBinding(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x41);
                    loaded.Hotkeys.OpenPanel ??= new HotkeyBinding(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x53);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if settings file is corrupted or unreadable.
        }

        var defaults = new AppSettings();
        Save(defaults);
        return defaults;
    }

    public static void Save(AppSettings settings)
    {
        AppPaths.EnsureDirectories();
        string json = JsonSerializer.Serialize(settings, AppJsonContext.Default.AppSettings);
        string tempPath = AppPaths.SettingsFilePath + ".tmp";
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, AppPaths.SettingsFilePath, overwrite: true);
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(HotkeyMap))]
[JsonSerializable(typeof(HotkeyBinding))]
[JsonSerializable(typeof(CaptureIndex))]
[JsonSerializable(typeof(CaptureIndexEntry))]
[JsonSerializable(typeof(List<CaptureIndexEntry>))]
[JsonSerializable(typeof(VectorAnnotation))]
[JsonSerializable(typeof(List<VectorAnnotation>))]
[JsonSerializable(typeof(CleanShareStyle))]
[JsonSerializable(typeof(AnnotationKind))]
[JsonSerializable(typeof(SensitiveCategory))]
[JsonSerializable(typeof(VaultSourceKind))]
internal partial class AppJsonContext : JsonSerializerContext;
