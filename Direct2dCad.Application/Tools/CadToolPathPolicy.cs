namespace Direct2dCad.Application.Tools;

/// <summary>
/// Checks the file path arguments of the tools. A path must be absolute and local. Windows sends the user's
/// credentials to the host of a UNC path (\\host\share\file), so a prompt-injected agent could leak them with
/// any tool that merely touches a path, and the device namespaces (\\?\, \\.\) and legacy device names (CON,
/// COM1) reach devices instead of files. A drive letter mapped to a network share still passes: its path looks
/// like any other drive, and the user chose to map it.
/// </summary>
internal static class CadToolPathPolicy
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    };

    /// <summary>Returns the full path, or throws an <see cref="ArgumentException"/> that names the argument.</summary>
    public static string RequireLocalAbsolutePath(string path, string name)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException($"{name} must be an absolute path (for example C:\\Drawings\\plan.d2cad), not '{path}'.");
        if (!OperatingSystem.IsWindows())
            return Path.GetFullPath(path);
        if (!IsDriveRooted(path, out var drive))
            throw NotLocal(path, name);
        // Reject NTFS Alternate Data Streams, colon-suffixed device names, and trailing dots/spaces before normalization strips them.
        if (HasUnsafeWindowsSegments(path[2..]))
            throw NotLocal(path, name);
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"{name} is not a valid path: '{path}'.", exception);
        }
        // Normalization must not leave the drive the caller named, and must not end in a device.
        if (!IsDriveRooted(full, out var resolved) || char.ToUpperInvariant(resolved) != char.ToUpperInvariant(drive) ||
            HasUnsafeWindowsSegments(full[2..]) ||
            full[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(IsReservedDeviceName))
            throw NotLocal(path, name);
        return full;
    }

    private static bool HasUnsafeWindowsSegments(string tail)
    {
        if (tail.Contains(':'))
            return true;
        foreach (var segment in tail.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
                continue;
            if (segment.EndsWith('.') || segment.EndsWith(' ') || IsReservedDeviceName(segment))
                return true;
        }
        return false;
    }

    // Only X:\ or X:/ is a local root. Anything fully qualified without one starts with two separators:
    // a UNC share (\\host\share, //host/share) or a device namespace (\\?\, \\.\, \??\ after normalization).
    private static bool IsDriveRooted(string path, out char drive)
    {
        drive = path.Length > 0 ? path[0] : '\0';
        return path.Length >= 3 && char.IsAsciiLetter(drive) && path[1] == ':' && path[2] is '\\' or '/';
    }

    private static bool IsReservedDeviceName(string segment)
    {
        var stem = segment.Split('.')[0].TrimEnd(' ');
        return ReservedDeviceNames.Contains(stem);
    }

    private static ArgumentException NotLocal(string path, string name) => new(
        $"{name} must be a local path on a drive (for example C:\\Drawings\\plan.d2cad). " +
        $"Network paths such as \\\\server\\share\\file and device paths starting with \\\\?\\ or \\\\.\\ are not allowed: '{path}'.");
}
