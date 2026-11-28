using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Settings.UserSettings;

public partial class UserSettingsViewModel : ObservableObject, IUserSettingsDialogViewModel, IDisposable
{
    private readonly IUserSettingsStore _settingsStore;
    private readonly Action<CadUserSettings> _applySettings;

    public UserSettingsViewModel(
        CadUserSettings settings,
        IUserSettingsStore settingsStore,
        Action<CadUserSettings> applySettings,
        CadGraphicsDeviceMode? actualGraphicsDeviceMode = null,
        ICadMcpService? mcpService = null,
        IClipboardTextService? clipboard = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _applySettings = applySettings ?? throw new ArgumentNullException(nameof(applySettings));

        var workingCopy = settings.Clone();
        General = new GeneralUserSettingsViewModel(workingCopy.General);
        Rendering = new RenderingUserSettingsViewModel(
            workingCopy.Rendering,
            actualGraphicsDeviceMode);
        Interaction = new InteractionUserSettingsViewModel(workingCopy.Interaction);
        Shortcuts = new ShortcutsUserSettingsViewModel(workingCopy.Shortcuts);
        Mcp = new McpUserSettingsViewModel(workingCopy.Mcp, mcpService, clipboard);
        Sections = [General, Rendering, Interaction, Shortcuts, Mcp];
        SelectedSection = Sections[0];
    }

    public GeneralUserSettingsViewModel General { get; }
    public RenderingUserSettingsViewModel Rendering { get; }
    public InteractionUserSettingsViewModel Interaction { get; }
    public ShortcutsUserSettingsViewModel Shortcuts { get; }
    public McpUserSettingsViewModel Mcp { get; }
    public IReadOnlyList<UserSettingsSectionViewModel> Sections { get; }

    [ObservableProperty] public partial UserSettingsSectionViewModel SelectedSection { get; set; }
    [ObservableProperty] public partial string? ValidationError { get; private set; }

    public bool TryApply()
    {
        var settings = CadUserSettings.CreateDefault();
        foreach (var section in Sections)
        {
            if (section.TryApplyTo(settings))
                continue;

            SelectedSection = section;
            ValidationError = Direct2dCad.Lang.Strings.Strings.ResourceManager.GetString(
                "UserSettingsInvalidValues",
                System.Globalization.CultureInfo.CurrentUICulture);
            return false;
        }

        settings.Normalize();
        try
        {
            _settingsStore.Save(settings);
            _applySettings(settings);
            ValidationError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ValidationError = ex.Message;
            return false;
        }
    }

    public void ResetToDefaults()
    {
        foreach (var section in Sections)
            section.ResetToDefaults();

        ValidationError = null;
    }

    public void Dispose() => Mcp.Dispose();
}
