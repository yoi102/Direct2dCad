namespace Direct2dCad.ViewModels.Start;

/// <summary>What a file handed to the application (command line, drag and drop, recent list) opens as.</summary>
public enum CadStartFileKind
{
    /// <summary>Not a file the application opens.</summary>
    None,
    /// <summary>A native <c>.d2cad</c> drawing, opened in place.</summary>
    Drawing,
    /// <summary>A <c>.dxf</c> file, imported as a new unsaved drawing.</summary>
    Dxf,
}

/// <summary>
/// Decides which paths from outside the application may be opened: only fully qualified local paths of a drawing
/// or a DXF file. Relative paths (resolved against whatever directory a launcher used), UNC and device paths are
/// refused, so a shortcut, an MCP launch or a drop can never open something the user did not point at.
/// </summary>
public static class CadStartFiles
{
    public const string DrawingExtension = ".d2cad";
    public const string DxfExtension = ".dxf";

    // Launch options whose next argument is their value, never a file to open.
    private static readonly HashSet<string> OptionsWithValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "--mcp-port", "--mcp-token", "--smoke-test", "--smoke-test-headless", "--gpu-test-offscreen",
    };

    // Diagnostic and windowless runs start from the bare workspace; they never open a drawing given beside them.
    private static readonly HashSet<string> DiagnosticOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--smoke-test", "--smoke-test-headless", "--gpu-test-offscreen", "--mcp-stdio",
    };

    public static CadStartFileKind GetKind(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return CadStartFileKind.None;
        var extension = Path.GetExtension(path.AsSpan().TrimEnd());
        if (extension.Equals(DrawingExtension, StringComparison.OrdinalIgnoreCase)) return CadStartFileKind.Drawing;
        if (extension.Equals(DxfExtension, StringComparison.OrdinalIgnoreCase)) return CadStartFileKind.Dxf;
        return CadStartFileKind.None;
    }

    /// <summary>True for a fully qualified local path of a drawing or DXF file (the file need not exist).</summary>
    public static bool IsOpenablePath(string? path) =>
        GetKind(path) != CadStartFileKind.None && IsLocalFullyQualified(path!);

    /// <summary>The files a launch asks to open, in order and without duplicates. Options and their values are skipped.</summary>
    public static IReadOnlyList<string> ParseCommandLine(IReadOnlyList<string>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return [];
        if (arguments.Any(argument => argument is not null && DiagnosticOptions.Contains(argument))) return [];
        var files = new List<string>();
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (string.IsNullOrWhiteSpace(argument)) continue;
            if (argument.StartsWith('-'))
            {
                if (OptionsWithValue.Contains(argument)) index++;
                continue;
            }
            AddOpenable(files, argument);
        }
        return files;
    }

    /// <summary>The dropped files the application opens, in order and without duplicates; everything else is ignored.</summary>
    public static IReadOnlyList<string> FilterDroppedFiles(IEnumerable<string?>? paths)
    {
        if (paths is null) return [];
        var files = new List<string>();
        foreach (var path in paths)
            AddOpenable(files, path);
        return files;
    }

    private static void AddOpenable(List<string> files, string? path)
    {
        if (!IsOpenablePath(path)) return;
        var fullPath = Path.GetFullPath(path!.Trim());
        if (!files.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) files.Add(fullPath);
    }

    private static bool IsLocalFullyQualified(string path)
    {
        path = path.Trim();
        if (path.Length == 0 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        // \\server\share, \\?\ and \\.\ device paths, and their forward-slash spellings.
        if (path.Length >= 2 && path[0] is '\\' or '/' && path[1] is '\\' or '/') return false;
        if (!Path.IsPathFullyQualified(path)) return false;
        try { Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return true;
    }
}
