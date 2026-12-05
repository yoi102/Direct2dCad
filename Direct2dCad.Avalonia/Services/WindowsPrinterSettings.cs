using System.Runtime.InteropServices;

namespace Direct2dCad.Avalonia.Services;

internal sealed record WindowsPaper(short Id, string Name, double WidthMm, double HeightMm)
{
    public override string ToString() => $"{Name} · {WidthMm:0.#} × {HeightMm:0.#} mm";
}

/// <summary>Owns a full driver DEVMODE, including private bytes. No System.Printing or runtime type generation.</summary>
internal sealed partial class WindowsPrinterSettings : IDisposable
{
    public string Name { get; }
    public nint Mode { get; private set; }
    private readonly int _size;
    public IReadOnlyList<WindowsPaper> Papers { get; }
    public short PaperId
    {
        get
        {
            ThrowIfDisposed();
            return Marshal.ReadInt16(Mode, 78);
        }
    }
    public bool Landscape
    {
        get
        {
            ThrowIfDisposed();
            return Marshal.ReadInt16(Mode, 76) == 2;
        }
    }
    public int Copies
    {
        get
        {
            ThrowIfDisposed();
            return Math.Clamp((int)Marshal.ReadInt16(Mode, 86), 1, 999);
        }
    }
    public int? Dpi
    {
        get
        {
            ThrowIfDisposed();
            var quality = (int)Marshal.ReadInt16(Mode, 90);
            return quality > 0 ? Math.Clamp(quality, 72, 1200) : null;
        }
    }
    public byte[] CopyDevModeBytes()
    {
        ThrowIfDisposed();
        var length = (ushort)Marshal.ReadInt16(Mode, 68) + (ushort)Marshal.ReadInt16(Mode, 70);
        if (length < 220 || length > _size)
            throw new IOException("The printer returned an invalid DEVMODE.");
        var bytes = new byte[length];
        Marshal.Copy(Mode, bytes, 0, length);
        return bytes;
    }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Mode == 0, this);
    public static IReadOnlyList<string> Printers()
    {
        EnumPrintersW(6, null, 4, 0, 0, out var bytes, out _);
        if (bytes == 0)
            return [];
        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (!EnumPrintersW(6, null, 4, buffer, bytes, out _, out var count))
                throw new System.ComponentModel.Win32Exception();
            var result = new List<string>();
            var stride = IntPtr.Size == 8 ? 24 : 12;
            for (var i = 0; i < count; i++)
            {
                if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * stride)) is { Length: > 0 } name)
                    result.Add(name);
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    public static unsafe string? DefaultPrinter()
    {
        uint size = 0;
        GetDefaultPrinterW(null, ref size);
        if (size == 0)
            return null;
        var buffer = new char[checked((int)size)];
        fixed (char* ptr = buffer)
        {
            if (!GetDefaultPrinterW(ptr, ref size))
                return null;
            var length = Array.IndexOf(buffer, '\0');
            return new string(buffer, 0, length >= 0 ? length : buffer.Length);
        }
    }
    public WindowsPrinterSettings(string name)
    {
        Name = name;
        if (!OpenPrinterW(name, out var printer, 0))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            _size = DocumentPropertiesW(0, printer, name, 0, 0, 0);
            if (_size < 220)
                throw new IOException("The printer returned an invalid DEVMODE.");
            Mode = Marshal.AllocHGlobal(_size);
            if (DocumentPropertiesW(0, printer, name, Mode, 0, 2) != 1)
                throw new IOException("The printer configuration could not be read.");
            Papers = ReadPapers();
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { ClosePrinter(printer); }
    }
    private IReadOnlyList<WindowsPaper> ReadPapers()
    {
        var count = DeviceCapabilitiesW(Name, null, 2, 0, Mode);
        if (count <= 0 || count > 4096)
            throw new IOException("The printer returned no paper sizes.");
        nint ids = 0, names = 0, sizes = 0;
        try
        {
            ids = Marshal.AllocHGlobal(count * 2);
            names = Marshal.AllocHGlobal(count * 128);
            sizes = Marshal.AllocHGlobal(count * 8);
            if (DeviceCapabilitiesW(Name, null, 2, ids, Mode) != count
                || DeviceCapabilitiesW(Name, null, 16, names, Mode) != count
                || DeviceCapabilitiesW(Name, null, 3, sizes, Mode) != count)
                throw new IOException("The printer paper capabilities changed during enumeration.");
            var papers = new List<WindowsPaper>();
            for (var i = 0; i < count; i++)
            {
                var title = Marshal.PtrToStringUni(names + i * 128, 64)!.Split('\0')[0].Trim();
                var width = Marshal.ReadInt32(sizes, i * 8) / 10d;
                var height = Marshal.ReadInt32(sizes, i * 8 + 4) / 10d;
                if (width > 0 && height > 0)
                    papers.Add(new(Marshal.ReadInt16(ids, i * 2), title, width, height));
            }
            return papers;
        }
        finally
        {
            if (ids != 0) Marshal.FreeHGlobal(ids);
            if (names != 0) Marshal.FreeHGlobal(names);
            if (sizes != 0) Marshal.FreeHGlobal(sizes);
        }
    }
    public void Apply(short? paper, bool landscape, int copies, int? dpi)
    {
        ThrowIfDisposed();
        if (paper is { } paperId && !Papers.Any(p => p.Id == paperId))
            throw new ArgumentOutOfRangeException(nameof(paper));

        nint candidate = 0;
        try
        {
            candidate = Marshal.AllocHGlobal(_size);
            unsafe
            {
                Buffer.MemoryCopy((void*)Mode, (void*)candidate, _size, _size);
            }

            var fields = Marshal.ReadInt32(candidate, 72) | 0x1 | 0x100;
            if (paper is { } selectedPaper)
            {
                // Clear DM_PAPERLENGTH (0x4), DM_PAPERWIDTH (0x8) and DM_FORMNAME (0x10000) so the chosen dmPaperSize takes effect.
                fields = (fields & ~(0x4 | 0x8 | 0x10000)) | 0x2;
                Marshal.WriteInt16(candidate, 78, selectedPaper);
            }
            if (dpi is { } selectedDpi)
            {
                var clampedDpi = (short)Math.Clamp(selectedDpi, 72, 1200);
                fields |= 0x400 | 0x2000;
                Marshal.WriteInt16(candidate, 90, clampedDpi);
                Marshal.WriteInt16(candidate, 96, clampedDpi);
            }
            Marshal.WriteInt32(candidate, 72, fields);
            Marshal.WriteInt16(candidate, 76, (short)(landscape ? 2 : 1));
            Marshal.WriteInt16(candidate, 86, (short)Math.Clamp(copies, 1, 999));

            Validate(0, false, candidate);
        }
        finally
        {
            if (candidate != 0)
                Marshal.FreeHGlobal(candidate);
        }
    }
    public bool ShowDriverSettings(nint owner) => Validate(owner, true, Mode);
    // The driver's dialog and its check are the shared Interop helper the WPF preview opens too.
    private bool Validate(nint owner, bool prompt, nint source)
    {
        ThrowIfDisposed();
        nint next = 0;
        try
        {
            next = Marshal.AllocHGlobal(_size);
            if (prompt)
            {
                if (!Direct2dCad.Windows.Interop.PrinterDriverSettings.Edit(owner, Name, source, next))
                    return false;
            }
            else
                Direct2dCad.Windows.Interop.PrinterDriverSettings.Validate(Name, source, next);
            var old = Mode;
            Mode = next;
            next = old;
            return true;
        }
        finally
        {
            if (next != 0) Marshal.FreeHGlobal(next);
        }
    }
    public nint CreateContext()
    {
        ThrowIfDisposed();
        var dc = CreateDCW("WINSPOOL", Name, null, Mode);
        if (dc == 0)
            throw new System.ComponentModel.Win32Exception();
        return dc;
    }
    public void Dispose()
    {
        if (Mode != 0)
        {
            Marshal.FreeHGlobal(Mode);
            Mode = 0;
        }
    }
    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumPrintersW(uint flags, string? name, uint level, nint buffer, uint bytes, out uint needed, out uint count);
    [LibraryImport("winspool.drv", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetDefaultPrinterW(char* name, ref uint size);
    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenPrinterW(
        string name, out nint printer, nint defaults);
    [LibraryImport("winspool.drv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClosePrinter(nint printer);
    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DocumentPropertiesW(
        nint owner, nint printer, string name, nint output, nint input, int flags);
    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeviceCapabilitiesW(
        string device, string? port, short capability, nint output, nint mode);
    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateDCW(
        string driver, string device, string? output, nint mode);
}
