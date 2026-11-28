using AvalonDock.Core;
using AvalonDock.Mvvm.CommunityToolkit;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Toolboxes;

public abstract class CadToolboxViewModelBase : ObservableToolboxBase
{
    protected CadToolboxViewModelBase(
        IToolboxLayoutSettingsStore layoutSettingsStore,
        string contentId,
        DockZone defaultZone,
        bool isOpenByDefault)
    {
        ArgumentNullException.ThrowIfNull(layoutSettingsStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);

        ContentId = Id = contentId;
        var savedState = layoutSettingsStore.Load(contentId);
        Zone = savedState is not null &&
               TryParseDockZone(savedState.Zone, out var savedZone)
            ? savedZone
            : defaultZone;
        IsOpenByDefault = savedState?.IsOpen ?? isOpenByDefault;
        Direct2dCad.Lang.CadUiText.Track(this, static toolbox => toolbox.OnLanguageChanged());
    }

    public string ContentId { get; }

    private string? _titleKey;

    /// <summary>The resource key of <c>Title</c>; set it instead of the title so a language change retitles the panel.</summary>
    protected string? TitleKey
    {
        get => _titleKey;
        set
        {
            _titleKey = value;
            if (value is not null) Title = Direct2dCad.Lang.CadUiText.Get(value);
        }
    }

    /// <summary>Runs after the UI language changes. Overrides refresh the text they built from resources.</summary>
    protected virtual void OnLanguageChanged()
    {
        if (_titleKey is not null) Title = Direct2dCad.Lang.CadUiText.Get(_titleKey);
    }

    private static bool TryParseDockZone(string? value, out DockZone zone)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            Enum.TryParse(value, ignoreCase: true, out zone) &&
            Enum.IsDefined(zone))
        {
            return true;
        }

        zone = default;
        return false;
    }
}
