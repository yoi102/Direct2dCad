using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Direct2dCad.Avalonia;

/// <summary>
/// Whether this process is the NativeAOT-compiled executable. <see cref="RuntimeFeature.IsDynamicCodeSupported"/> alone
/// is not enough: the project sets PublishAot, so the SDK writes IsDynamicCodeSupported=false into the runtimeconfig of
/// every build, and a managed Debug build reported itself as NativeAOT. A NativeAOT executable links its runtime in, so
/// CoreCLR's coreclr.dll is loaded only in a managed run.
/// </summary>
internal static class NativeAotRuntime
{
    private static readonly Lazy<bool> Active = new(static () =>
    {
        if (RuntimeFeature.IsDynamicCodeSupported)
            return false;
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
        {
            using (module)
            {
                if (string.Equals(module.ModuleName, "coreclr.dll", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    });

    public static bool IsActive => Active.Value;
}
