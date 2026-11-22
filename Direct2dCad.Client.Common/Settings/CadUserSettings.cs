using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering;

namespace Direct2dCad.Client.Common.Settings;

public sealed class CadUserSettings
{
    // 3: approximate tile scaling is on (see CadRenderingUserSettings.AllowApproximateTileScaleFallback).
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    public CadGeneralUserSettings General { get; set; } = new();
    public CadRenderingUserSettings Rendering { get; set; } = new();
    public CadInteractionUserSettings Interaction { get; set; } = new();
    public CadMcpUserSettings Mcp { get; set; } = new();

    public static CadUserSettings CreateDefault() => new();

    public void Normalize()
    {
        Rendering ??= new CadRenderingUserSettings();
        // Earlier versions saved the old default (off) without the user choosing it.
        if (Version < 3)
            Rendering.AllowApproximateTileScaleFallback = true;
        Version = CurrentVersion;
        General ??= new CadGeneralUserSettings();
        Interaction ??= new CadInteractionUserSettings();
        Mcp ??= new CadMcpUserSettings();
        General.Normalize();
        Rendering.Normalize();
        Interaction.Normalize();
        Mcp.Normalize();
    }

    public CadUserSettings Clone()
    {
        var clone = new CadUserSettings();
        clone.CopyFrom(this);
        return clone;
    }

    public void CopyFrom(CadUserSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Normalize();

        Version = CurrentVersion;
        Mcp = new CadMcpUserSettings { IsEnabled = source.Mcp.IsEnabled, Port = source.Mcp.Port, AccessToken = source.Mcp.AccessToken };
        General = new CadGeneralUserSettings
        {
            IsDarkTheme = source.General.IsDarkTheme,
            IsAutoRecoveryEnabled = source.General.IsAutoRecoveryEnabled,
            HistoryBudgetMegabytes = source.General.HistoryBudgetMegabytes,
            CultureLcid = source.General.CultureLcid,
            PrimaryColor = source.General.PrimaryColor,
            SecondaryColor = source.General.SecondaryColor
        };
        Rendering = new CadRenderingUserSettings
        {
            IsAntialiasingEnabled = source.Rendering.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = source.Rendering.IsTextAntialiasingEnabled,
            GraphicsDeviceMode = source.Rendering.GraphicsDeviceMode,
            ShowFramesPerSecond = source.Rendering.ShowFramesPerSecond,
            IsZoomSnapshotPreviewEnabled =
                source.Rendering.IsZoomSnapshotPreviewEnabled,
            IsLevelOfDetailEnabled = source.Rendering.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback =
                source.Rendering.AllowApproximateTileScaleFallback,
            IsBackgroundChunkRecordingEnabled =
                source.Rendering.IsBackgroundChunkRecordingEnabled,
            IsParallelRenderingEnabled =
                source.Rendering.IsParallelRenderingEnabled,
            ParallelRenderingMode = source.Rendering.ParallelRenderingMode,
            ParallelRenderingWorkerCount =
                source.Rendering.ParallelRenderingWorkerCount
        };
        Interaction = new CadInteractionUserSettings
        {
            SelectedEntityStrokeColor = source.Interaction.SelectedEntityStrokeColor,
            SelectedEntityStrokeWidth = source.Interaction.SelectedEntityStrokeWidth,
            GripStrokeColor = source.Interaction.GripStrokeColor,
            GripFillColor = source.Interaction.GripFillColor,
            GripSize = source.Interaction.GripSize,
            GripStrokeWidth = source.Interaction.GripStrokeWidth,
            GripPreviewStrokeColor = source.Interaction.GripPreviewStrokeColor,
            GripPreviewFillColor = source.Interaction.GripPreviewFillColor,
            GripPreviewStrokeWidth = source.Interaction.GripPreviewStrokeWidth,
            SelectionWindowStrokeColor = source.Interaction.SelectionWindowStrokeColor,
            SelectionWindowFillColor = source.Interaction.SelectionWindowFillColor,
            SelectionWindowStrokeWidth = source.Interaction.SelectionWindowStrokeWidth,
            SelectionCrossingStrokeColor = source.Interaction.SelectionCrossingStrokeColor,
            SelectionCrossingFillColor = source.Interaction.SelectionCrossingFillColor,
            SelectionCrossingStrokeWidth = source.Interaction.SelectionCrossingStrokeWidth,
            RadialMenu = new CadRadialMenuSettings
            {
                IsEnabled = source.Interaction.RadialMenu.IsEnabled,
                MiddleActions = [.. source.Interaction.RadialMenu.MiddleActions],
                ShiftMiddleActions = [.. source.Interaction.RadialMenu.ShiftMiddleActions],
                ControlMiddleActions = [.. source.Interaction.RadialMenu.ControlMiddleActions],
                AltMiddleActions = [.. source.Interaction.RadialMenu.AltMiddleActions]
            }
        };
        Normalize();
    }
}

public sealed class CadMcpUserSettings
{
    public bool IsEnabled { get; set; }
    public int Port { get; set; } = 5277;

    /// <summary>Optional bearer token MCP clients must present. Empty accepts any local client.</summary>
    public string AccessToken { get; set; } = string.Empty;

    internal void Normalize()
    {
        if (Port is < 1 or > 65535)
            Port = 5277;
        AccessToken = AccessToken?.Trim() ?? string.Empty;
    }
}

public sealed class CadGeneralUserSettings
{
    public int HistoryBudgetMegabytes {get;set;}=256;
    public bool IsAutoRecoveryEnabled { get; set; } = true;
    public bool IsDarkTheme { get; set; } = true;
    public int CultureLcid { get; set; } = 1033;
    public CadColor PrimaryColor { get; set; } = CadColor.FromRgb(103, 58, 183);
    public CadColor SecondaryColor { get; set; } = CadColor.FromRgb(156, 39, 176);

    internal void Normalize()
    {
        HistoryBudgetMegabytes=Math.Clamp(HistoryBudgetMegabytes,16,4096);
        if (CultureLcid is not (1033 or 1041 or 2052))
            CultureLcid = 1033;

        PrimaryColor = CadColor.FromRgb(PrimaryColor.R, PrimaryColor.G, PrimaryColor.B);
        SecondaryColor = CadColor.FromRgb(SecondaryColor.R, SecondaryColor.G, SecondaryColor.B);
    }
}

public sealed class CadRenderingUserSettings
{
    public bool IsAntialiasingEnabled { get; set; } = true;
    public bool IsTextAntialiasingEnabled { get; set; } = true;
    public CadGraphicsDeviceMode GraphicsDeviceMode { get; set; } =
        CadGraphicsDeviceMode.Automatic;
    public bool ShowFramesPerSecond { get; set; } = true;
    public bool IsZoomSnapshotPreviewEnabled { get; set; } = false;
    public bool IsLevelOfDetailEnabled { get; set; } = true;
    // While the tiles for a new zoom step are being built, scale the nearest built tiles (within 2x)
    // instead of drawing every visible entity. Off, a wheel notch on a 100k-entity drawing took a median
    // 103 ms; on, 0.3 ms, with slightly resampled lines until the exact tiles replace them.
    public bool AllowApproximateTileScaleFallback { get; set; } = true;
    public bool IsBackgroundChunkRecordingEnabled { get; set; } = false;
    public bool IsParallelRenderingEnabled { get; set; } = false;
    public CadParallelRenderingMode ParallelRenderingMode { get; set; } =
        CadParallelRenderingMode.MultipleDevices;
    public int ParallelRenderingWorkerCount { get; set; } = 2;

    internal void Normalize()
    {
        if (!Enum.IsDefined(GraphicsDeviceMode))
            GraphicsDeviceMode = CadGraphicsDeviceMode.Automatic;
        if (!Enum.IsDefined(ParallelRenderingMode))
            ParallelRenderingMode = CadParallelRenderingMode.MultipleDevices;
        ParallelRenderingWorkerCount =
            Math.Clamp(ParallelRenderingWorkerCount, 2, 4);
    }
}

public sealed class CadInteractionUserSettings
{
    public CadRadialMenuSettings RadialMenu { get; set; } = new();

    public CadColor SelectedEntityStrokeColor { get; set; } = CadColor.FromArgb(240, 255, 214, 92);
    public double SelectedEntityStrokeWidth { get; set; } = 2.0;

    public CadColor GripStrokeColor { get; set; } = CadColor.White;
    public CadColor GripFillColor { get; set; } = CadColor.FromArgb(255, 42, 130, 255);
    public double GripSize { get; set; } = 7.0;
    public double GripStrokeWidth { get; set; } = 1.0;

    public CadColor GripPreviewStrokeColor { get; set; } = CadColor.FromArgb(245, 255, 214, 92);
    public CadColor GripPreviewFillColor { get; set; } = CadColor.FromArgb(22, 255, 214, 92);
    public double GripPreviewStrokeWidth { get; set; } = 1.4;

    public CadColor SelectionWindowStrokeColor { get; set; } = CadColor.FromArgb(230, 64, 196, 255);
    public CadColor SelectionWindowFillColor { get; set; } = CadColor.FromArgb(32, 64, 196, 255);
    public double SelectionWindowStrokeWidth { get; set; } = 1.0;

    public CadColor SelectionCrossingStrokeColor { get; set; } = CadColor.FromArgb(230, 92, 220, 128);
    public CadColor SelectionCrossingFillColor { get; set; } = CadColor.FromArgb(36, 92, 220, 128);
    public double SelectionCrossingStrokeWidth { get; set; } = 1.0;

    internal void Normalize()
    {
        RadialMenu ??= new CadRadialMenuSettings();
        RadialMenu.Normalize();
        SelectedEntityStrokeWidth = GuardPositive(SelectedEntityStrokeWidth, 2.0);
        GripSize = GuardPositive(GripSize, 7.0);
        GripStrokeWidth = GuardPositive(GripStrokeWidth, 1.0);
        GripPreviewStrokeWidth = GuardPositive(GripPreviewStrokeWidth, 1.4);
        SelectionWindowStrokeWidth = GuardPositive(SelectionWindowStrokeWidth, 1.0);
        SelectionCrossingStrokeWidth = GuardPositive(SelectionCrossingStrokeWidth, 1.0);
    }

    private static double GuardPositive(double value, double fallback)
    {
        return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value)
            ? value
            : fallback;
    }
}
