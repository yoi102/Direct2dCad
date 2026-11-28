using Direct2dCad.Agent;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Direct2dCad.ViewModels;

public static class ServiceCollectionExtension
{
    public static IServiceCollection AddViewModels(this IServiceCollection services)
    {
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<WelcomeViewModel>();
        services.TryAddSingleton<ICadDocumentWriter, CadDocumentStorage>();
        services.AddSingleton<IEditorTabFactory, EditorTabFactory>();
        services.AddScoped<EditorTabViewModel>();
        services.AddScoped<CadDocumentViewModel>();
        services.AddSingleton<ICadClipboardStore, CadClipboardStore>();
        services.AddSingleton<IActiveEditorContext, ActiveEditorContext>();
        services.AddSingleton<ICadToolWorkspace, CadToolWorkspace>();
        services.AddSingleton<ICadToolCommandLineService, CadToolCommandLineService>();
        services.AddSingleton<IAgentRunner, AgentRunner>();

        return services;
    }
}
