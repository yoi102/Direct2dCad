using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Direct2dCad.Browser.Services;

[SupportedOSPlatform("browser")]
internal static partial class BrowserInterop
{
    [JSImport("downloadFile", "cad-interop.js")]
    public static partial void DownloadFile(string fileName, string mimeType, byte[] bytes);

    [JSImport("openPdfInTab", "cad-interop.js")]
    public static partial bool OpenPdfInTab(byte[] bytes, string fileName);

    [JSImport("storageGet", "cad-interop.js")]
    public static partial string? StorageGet(string key);

    [JSImport("storageSet", "cad-interop.js")]
    public static partial bool StorageSet(string key, string value);

    [JSImport("openUrl", "cad-interop.js")]
    public static partial bool OpenUrl(string url);

    [JSImport("hideSplash", "cad-interop.js")]
    public static partial void HideSplash();

    [JSImport("getOrigin", "cad-interop.js")]
    public static partial string GetOrigin();

    [JSImport("getCjkFontBytes", "cad-interop.js")]
    public static partial byte[]? GetCjkFontBytes();

    [JSImport("awaitCjkFontReady", "cad-interop.js")]
    public static partial Task<bool> AwaitCjkFontReadyAsync();

    [JSImport("clearCjkFontBytes", "cad-interop.js")]
    public static partial void ClearCjkFontBytes();
}
