using System.Windows.Threading;
using Direct2dCad.wpf;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class WpfCompositionTests
{
    [Fact]
    public void EveryRegistrationOfTheWpfHostCanBeConstructed()
    {
        // ValidateOnBuild checks each service's constructor dependencies without creating windows or reading settings,
        // so a registration dropped from the shared Direct2dCad.Desktop composition fails here instead of at startup.
        var services = new ServiceCollection();
        App.ConfigureServices(services, Dispatcher.CurrentDispatcher);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(MainWindow));
    }

    [Fact]
    public void LogsAreKeptOnThisMachineRatherThanRoamingWithTheSettings()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(Path.Combine(local, "Direct2dCad", "logs"),
            Direct2dCad.wpf.Services.Application.ApplicationSettingsPathResolver.DefaultLogsDirectory);
    }

    [Fact]
    public void TheRoamingLogsFolderIsPrunedOnlyWhenTheSettingsDirectoryIsNotOverridden()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        Assert.Equal(Path.Combine(roaming, "Direct2dCad", "logs"),
            Direct2dCad.wpf.Services.Application.ApplicationSettingsPathResolver.RetiredLogsDirectoryFor(null));
        Assert.Equal(Path.Combine(roaming, "Direct2dCad", "logs"),
            Direct2dCad.wpf.Services.Application.ApplicationSettingsPathResolver.RetiredLogsDirectoryFor(" "));
        // An isolated run's logs are beside its settings, where they are still written.
        Assert.Null(Direct2dCad.wpf.Services.Application.ApplicationSettingsPathResolver.RetiredLogsDirectoryFor(
            Path.Combine(Path.GetTempPath(), "oat-profile", "settings")));
    }
}
