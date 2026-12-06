using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering;

namespace Direct2dCad.Client.Common.Settings;

public sealed class CadUserSettings
{
    // 3: background chunk recording, the shared-context parallel mode and the switch for approximate tile
    // scaling (now always on) were removed; files from earlier versions simply drop those fields.
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    public CadGeneralUserSettings General { get; set; } = new();
    public CadRenderingUserSettings Rendering { get; set; } = new();
    public CadInteractionUserSettings Interaction { get; set; } = new();
    public CadShortcutSettings Shortcuts { get; set; } = new();
    public CadMcpUserSettings Mcp { get; set; } = new();

    public static CadUserSettings CreateDefault() => new();

    public void Normalize()
    {
        Rendering ??= new CadRenderingUserSettings();
        Version = CurrentVersion;
        General ??= new CadGeneralUserSettings();
        Interaction ??= new CadInteractionUserSettings();
        Shortcuts ??= new CadShortcutSettings();
        Mcp ??= new CadMcpUserSettings();
        General.Normalize();
        Rendering.Normalize();
        Interaction.Normalize();
        Shortcuts.Normalize();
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
            SecondaryColor = source.General.SecondaryColor,
            IsStartupUpdateCheckEnabled = source.General.IsStartupUpdateCheckEnabled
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
            IsParallelRenderingEnabled =
                source.Rendering.IsParallelRenderingEnabled,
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
        Shortcuts = source.Shortcuts.Clone();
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
        if (AccessToken.Length > 512 || AccessToken.Any(c => c is <= ' ' or > '~'))
            AccessToken = string.Empty;
    }
}

public sealed class CadGeneralUserSettings
{
    public int HistoryBudgetMegabytes { get; set; } = 256;
    public bool IsAutoRecoveryEnabled { get; set; } = true;
    public bool IsDarkTheme { get; set; } = true;
    public int CultureLcid { get; set; } = 1033;
    public CadColor PrimaryColor { get; set; } = CadColor.FromRgb(103, 58, 183);
    public CadColor SecondaryColor { get; set; } = CadColor.FromRgb(156, 39, 176);

    /// <summary>Asks GitHub for a newer release at most once a day at startup. Checking from the Help menu always works.</summary>
    public bool IsStartupUpdateCheckEnabled { get; set; } = true;

    internal void Normalize()
    {
        HistoryBudgetMegabytes = Math.Clamp(HistoryBudgetMegabytes, 16, 4096);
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
    // A developer aid: off for new settings. A saved file always carries the user's choice.
    public bool ShowFramesPerSecond { get; set; } = false;
    public bool IsZoomSnapshotPreviewEnabled { get; set; } = false;
    public bool IsLevelOfDetailEnabled { get; set; } = true;
    public bool IsParallelRenderingEnabled { get; set; } = false;
    public int ParallelRenderingWorkerCount { get; set; } = 2;

    internal void Normalize()
    {
        if (!Enum.IsDefined(GraphicsDeviceMode))
            GraphicsDeviceMode = CadGraphicsDeviceMode.Automatic;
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
        SelectedEntityStrokeWidth = GuardPositive(SelectedEntityStrokeWidth, 64.0, 2.0);
        GripSize = GuardPositive(GripSize, 128.0, 7.0);
        GripStrokeWidth = GuardPositive(GripStrokeWidth, 64.0, 1.0);
        GripPreviewStrokeWidth = GuardPositive(GripPreviewStrokeWidth, 64.0, 1.4);
        SelectionWindowStrokeWidth = GuardPositive(SelectionWindowStrokeWidth, 64.0, 1.0);
        SelectionCrossingStrokeWidth = GuardPositive(SelectionCrossingStrokeWidth, 64.0, 1.0);
    }

    private static double GuardPositive(double value, double maximum, double fallback)
    {
        return value > 0 && value <= maximum && double.IsFinite(value)
            ? value
            : fallback;
    }
}
