using Antelcat.I18N.WPF;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.wpf.Services.Application;

internal sealed class ApplicationCultureService : IApplicationCultureService
{
    public void ChangeCulture(string language)
    {
        Apply(new System.Globalization.CultureInfo(language));
    }

    public void ChangeCulture(int lcid) => Apply(new System.Globalization.CultureInfo(lcid));

    // Text built on pool threads (tool and terminal results, async continuations) uses the default thread
    // culture, so it follows the UI language as well, as in the Avalonia host.
    private static void Apply(System.Globalization.CultureInfo culture)
    {
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        I18NExtension.Culture = culture;
    }

    public int GetCurrentCultureLCID()
    {
        return Thread.CurrentThread.CurrentUICulture.LCID;
    }

}
