using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SnapVault.Core;

namespace SnapVault.Capture;

internal enum AnnotationTool
{
    None = 0,
    Rectangle = 1,
    Arrow = 2,
    Mosaic = 3,
    NumberBubble = 4,
    Spotlight = 5,
    FoldCut = 6
}

[JsonConverter(typeof(JsonStringEnumConverter<AnnotationKind>))]
internal enum AnnotationKind
{
    Rectangle = 0,
    Arrow = 1,
    Mosaic = 2,
    NumberBubble = 3,
    Spotlight = 4,
    RedactMask = 5,
    FoldCut = 6
}

[JsonConverter(typeof(JsonStringEnumConverter<SensitiveCategory>))]
internal enum SensitiveCategory
{
    None = 0,
    Phone = 1,
    Email = 2,
    IpAddress = 3,
    ApiKey = 4,
    Amount = 5
}

[JsonConverter(typeof(JsonStringEnumConverter<VaultSourceKind>))]
internal enum VaultSourceKind
{
    Capture = 0,
    Clipboard = 1,
    Stitch = 2
}

/// <summary>
/// Vector annotation persisted in index.json in selection-relative coordinates [0..Width, 0..Height].
/// </summary>
internal sealed class VectorAnnotation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public AnnotationKind Kind { get; set; }
    public float X1 { get; set; }
    public float Y1 { get; set; }
    public float X2 { get; set; }
    public float Y2 { get; set; }
    public string ColorHex { get; set; } = "#EF4444";
    public float StrokeWidth { get; set; } = 2.5f;
    public int BlockSize { get; set; } = 10;
    public float CornerRadius { get; set; } = 4.0f;
    public int Number { get; set; }
    public float DimOpacity { get; set; } = 0.58f;
    public bool IsActive { get; set; } = true;
    public SensitiveCategory SensitiveKind { get; set; } = SensitiveCategory.None;

    internal void GetNormalizedBounds(out float left, out float top, out float right, out float bottom)
    {
        left = Math.Min(X1, X2);
        top = Math.Min(Y1, Y2);
        right = Math.Max(X1, X2);
        bottom = Math.Max(Y1, Y2);
    }

    internal bool ContainsPoint(float x, float y, float pad = 2f)
    {
        GetNormalizedBounds(out float l, out float t, out float r, out float b);
        return x >= l - pad && x <= r + pad && y >= t - pad && y <= b + pad;
    }

    internal VectorAnnotation Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        X1 = X1,
        Y1 = Y1,
        X2 = X2,
        Y2 = Y2,
        ColorHex = ColorHex,
        StrokeWidth = StrokeWidth,
        BlockSize = BlockSize,
        CornerRadius = CornerRadius,
        Number = Number,
        DimOpacity = DimOpacity,
        IsActive = IsActive,
        SensitiveKind = SensitiveKind
    };
}

internal sealed class CleanShareStyle
{
    public bool Enabled { get; set; }
    public float Padding { get; set; } = 48f;
    public float CornerRadius { get; set; } = 14f;
    public float ShadowBlurRadius { get; set; } = 22f;
    public float ShadowOffsetY { get; set; } = 12f;
    public float ShadowOpacity { get; set; } = 0.28f;
    public int ThemeIndex { get; set; }

    internal CleanShareStyle Clone() => new()
    {
        Enabled = Enabled,
        Padding = Padding,
        CornerRadius = CornerRadius,
        ShadowBlurRadius = ShadowBlurRadius,
        ShadowOffsetY = ShadowOffsetY,
        ShadowOpacity = ShadowOpacity,
        ThemeIndex = ThemeIndex
    };
}

internal sealed class CaptureIndexEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string RawImageFileName { get; set; } = string.Empty;
    public string ThumbnailFileName { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public int Width { get; set; }
    public int Height { get; set; }
    public int ThumbWidth { get; set; }
    public int ThumbHeight { get; set; }
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public string PickedHexColor { get; set; } = "#000000";
    public string SourceApp { get; set; } = string.Empty;
    public string SourceWindowTitle { get; set; } = string.Empty;
    public string OcrText { get; set; } = string.Empty;
    public bool OcrCompleted { get; set; }
    public bool IsStarred { get; set; }
    public VaultSourceKind SourceKind { get; set; } = VaultSourceKind.Capture;
    public bool CleanShareEnabled { get; set; }
    public CleanShareStyle? CleanShare { get; set; }
    public List<VectorAnnotation> Annotations { get; set; } = [];
}

internal sealed class CaptureIndex
{
    public int Version { get; set; } = 1;
    public List<CaptureIndexEntry> Entries { get; set; } = [];
}

internal static class CaptureIndexStore
{
    internal static CaptureIndex Load() => Vault.IndexSerializer.Load();

    internal static void Save(CaptureIndex index) => Vault.IndexSerializer.Save(index);

    internal static void AppendEntry(CaptureIndexEntry entry)
    {
        CaptureIndex index = Load();
        index.Entries.Insert(0, entry);
        Save(index);
    }

    internal static string SerializeAnnotations(List<VectorAnnotation> annotations) =>
        JsonSerializer.Serialize(annotations, AppJsonContext.Default.ListVectorAnnotation);

    internal static List<VectorAnnotation> DeserializeAnnotations(string json) =>
        JsonSerializer.Deserialize(json, AppJsonContext.Default.ListVectorAnnotation) ?? [];
}
