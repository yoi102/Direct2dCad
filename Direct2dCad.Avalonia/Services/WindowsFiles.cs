using System.Diagnostics;
using System.Runtime.InteropServices;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.Windows.Interop;
using global::Avalonia.Input.Platform;

namespace Direct2dCad.Avalonia.Services;

internal sealed partial class FileDialogs(IMainWindowAccessor windows, CloudWorkspaceService cloud) : IFileDialogService
{
    public string? SaveAsD2cad(string name) => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Drawing, CadFileDialogFilters.AllFiles), name, true, "d2cad");
    public string? ChooseCompatibleCopyPath(string name) => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Drawing), name, true, "d2cad", overwritePrompt: false);
    public string? OpenD2cadFile() => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Drawing, CadFileDialogFilters.AllFiles), "", false);
    public string? OpenFile() => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.AllFiles), "", false);
    public string? OpenImageFile() => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Images, CadFileDialogFilters.AllFiles), "", false);
    public string? OpenDxfFile() => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Dxf), "", false);
    public string? ExportDxfFile(string name) => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Dxf), name, true, "dxf", overwritePrompt: false);
    public string? ExportSvgFile(string name) => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Svg), name, true, "svg", overwritePrompt: false);
    public string? ExportPdfFile(string name) => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Pdf), name, true, "pdf", overwritePrompt: false);
    public string? ExportPngFile(string name) => Choose(CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.Png), name, true, "png", overwritePrompt: false);

    public Task NotifyFileWrittenAsync(
        string filePath,
        string suggestedFileName,
        string mimeType,
        CancellationToken cancellationToken = default) =>
        cloud.TrySyncSavedFileAsync(filePath, cancellationToken);
    private string? Choose(string filter, string name, bool save, string extension = "", bool overwritePrompt = true)
    {
        const int maxFileChars = 32768;
        if (name.Length >= maxFileChars)
            throw new ArgumentException("Initial file name exceeds the Windows file dialog buffer limit.", nameof(name));
        nint file = 0, filterPointer = 0, extensionPointer = 0;
        try
        {
            file = Marshal.AllocHGlobal(maxFileChars * 2);
            filterPointer = Marshal.StringToHGlobalUni(filter + "\0");
            extensionPointer = Marshal.StringToHGlobalUni(extension);
            Marshal.WriteInt16(file, 0);
            var chars = (name + '\0').ToCharArray();
            Marshal.Copy(chars, 0, file, chars.Length);
            var options = new OpenFileName
            {
                Size = Marshal.SizeOf<OpenFileName>(),
                Owner = windows.OwnerHandle,
                Filter = filterPointer,
                File = file,
                MaximumFile = maxFileChars,
                Flags = 0x00080000 | 0x00000008 | (save ? (overwritePrompt ? 0x2 : 0) : 0x1000),
                DefaultExtension = extensionPointer
            };
            var success = save ? GetSaveFileNameW(ref options) : GetOpenFileNameW(ref options);
            if (success) return Marshal.PtrToStringUni(file);
            var error = CommDlgExtendedError(); if (error != 0) throw new IOException($"Windows file dialog failed: 0x{error:X}");
            return null;
        }
        finally
        {
            if (file != 0) Marshal.FreeHGlobal(file);
            if (filterPointer != 0) Marshal.FreeHGlobal(filterPointer);
            if (extensionPointer != 0) Marshal.FreeHGlobal(extensionPointer);
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct OpenFileName
    {
        public int Size;
        public nint Owner, Instance, Filter, CustomFilter;
        public int MaximumCustomFilter, FilterIndex;
        public nint File;
        public int MaximumFile;
        public nint FileTitle;
        public int MaximumFileTitle;
        public nint InitialDirectory, Title;
        public int Flags;
        public short FileOffset, FileExtension;
        public nint DefaultExtension, CustomData, Hook, TemplateName, Reserved;
        public int Reserved2, FlagsEx;
    }
    [LibraryImport("comdlg32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetOpenFileNameW(
        ref OpenFileName options);
    [LibraryImport("comdlg32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSaveFileNameW(
        ref OpenFileName options);
    [LibraryImport("comdlg32.dll")]
    private static partial int CommDlgExtendedError();
}
internal sealed partial class ClipboardTextService(IMainWindowAccessor windows) : IClipboardTextService
{
    public Task SetTextAsync(string text) => windows.Window?.Clipboard?.SetTextAsync(text)
        ?? throw new InvalidOperationException("Clipboard is unavailable.");

    internal static bool HasAttachment() => IsClipboardFormatAvailable(8) || IsClipboardFormatAvailable(15);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);
    public string? LoadFromClipboard()
    {
        if (!Open(windows.OwnerHandle)) return null;
        try { var data = GetClipboardData(13); return data == 0 ? null : ReadLocked(data, ClipboardPayloads.DecodeUnicodeText); }
        finally { CloseClipboard(); }
    }
    internal static bool Open(nint owner) => ClipboardPayloads.TryOpen(() => OpenClipboard(owner));
    internal delegate T LockedReader<T>(ReadOnlySpan<byte> memory);
    /// <summary>Exposes only the bytes GlobalSize reports, so a lying header cannot read past the block.</summary>
    internal static unsafe T? ReadLocked<T>(nint handle, LockedReader<T> read) where T : class
    {
        var size = GlobalSize(handle); if (size == 0 || size > int.MaxValue) return null;
        var pointer = GlobalLock(handle); if (pointer == 0) return null;
        try { return read(new ReadOnlySpan<byte>((void*)pointer, (int)size)); }
        finally { GlobalUnlock(handle); }
    }
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenClipboard(nint owner);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseClipboard();
    [LibraryImport("user32.dll")]
    internal static partial nint GetClipboardData(uint format);
    [LibraryImport("kernel32.dll")]
    internal static partial nint GlobalLock(nint handle);
    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint handle);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GlobalUnlock(nint handle);
}
internal sealed class FileLocationService : IFileLocationService
{
    public bool CanOpenContainingFolder(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)));
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return false; }
    }
    public void OpenContainingFolder(string path)
    {
        if (!CanOpenContainingFolder(path))
            return;
        var fullPath = Path.GetFullPath(path);
        var arguments = File.Exists(fullPath)
            ? $"/select,\"{fullPath}\""
            : $"\"{Path.GetDirectoryName(fullPath)}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
    }
}

