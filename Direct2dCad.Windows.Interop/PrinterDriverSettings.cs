using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Direct2dCad.Windows.Interop;

/// <summary>
/// A printer driver's own settings (DocumentProperties): its printing preferences dialog, where the user picks what
/// the print previews do not offer (tray, duplex, colour, quality and the driver's private options), and its check
/// of a DEVMODE. Both desktop hosts open the dialog from their print previews.
/// </summary>
public static partial class PrinterDriverSettings
{
    private const int OutBuffer = 2, InPrompt = 4, InBuffer = 8; // DM_OUT_BUFFER, DM_IN_PROMPT, DM_IN_BUFFER
    private const int Ok = 1, Cancel = 2; // IDOK, IDCANCEL

    /// <summary>The size in bytes of the driver's full DEVMODE (public fields and private bytes).</summary>
    public static int GetDevModeSize(string printer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(printer);
        var handle = Open(printer);
        try { return DocumentPropertiesW(0, handle, printer, 0, 0, 0); }
        finally { ClosePrinter(handle); }
    }

    /// <summary>
    /// Shows the driver's printing preferences, owned by <paramref name="owner"/> and starting from
    /// <paramref name="input"/>, and writes the DEVMODE the user confirmed to <paramref name="output"/> (at least
    /// <see cref="GetDevModeSize"/> bytes). Returns false when the user cancels the dialog.
    /// </summary>
    public static bool Edit(nint owner, string printer, nint input, nint output) => Run(owner, printer, input, output, prompt: true);

    /// <summary>Has the driver check <paramref name="input"/> and write the DEVMODE it will print with to <paramref name="output"/>.</summary>
    public static void Validate(string printer, nint input, nint output) => Run(0, printer, input, output, prompt: false);

    /// <summary>
    /// <see cref="Edit(nint, string, nint, nint)"/> for a DEVMODE held in managed memory (as PrintTicketConverter
    /// gives it): the confirmed DEVMODE, or null when the user cancels the dialog.
    /// </summary>
    public static byte[]? Edit(nint owner, string printer, byte[] devMode)
    {
        ArgumentNullException.ThrowIfNull(devMode);
        var size = Math.Max(GetDevModeSize(printer), devMode.Length);
        if (size < 220)
            throw new IOException("The printer returned an invalid DEVMODE.");
        nint input = 0, output = 0;
        try
        {
            input = Marshal.AllocHGlobal(size);
            output = Marshal.AllocHGlobal(size);
            var padded = new byte[size];
            devMode.CopyTo(padded, 0);
            Marshal.Copy(padded, 0, input, size);
            if (!Edit(owner, printer, input, output))
                return null;
            // dmSize and dmDriverExtra: the public fields and the driver's private bytes after them.
            var length = (ushort)Marshal.ReadInt16(output, 68) + (ushort)Marshal.ReadInt16(output, 70);
            if (length < 220 || length > size)
                throw new IOException("The printer returned an invalid DEVMODE.");
            var edited = new byte[length];
            Marshal.Copy(output, edited, 0, length);
            return edited;
        }
        finally
        {
            if (input != 0) Marshal.FreeHGlobal(input);
            if (output != 0) Marshal.FreeHGlobal(output);
        }
    }

    private static bool Run(nint owner, string printer, nint input, nint output, bool prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(printer);
        if (input == 0 || output == 0)
            throw new ArgumentNullException(input == 0 ? nameof(input) : nameof(output));
        var handle = Open(printer);
        try
        {
            var result = DocumentPropertiesW(owner, handle, printer, output, input, OutBuffer | InBuffer | (prompt ? InPrompt : 0));
            if (prompt && result == Cancel)
                return false;
            if (result != Ok)
                throw new IOException("The printer rejected the selected settings.");
            return true;
        }
        finally { ClosePrinter(handle); }
    }

    private static nint Open(string printer) =>
        OpenPrinterW(printer, out var handle, 0) ? handle : throw new Win32Exception();

    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenPrinterW(string name, out nint printer, nint defaults);

    [LibraryImport("winspool.drv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClosePrinter(nint printer);

    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DocumentPropertiesW(nint owner, nint printer, string name, nint output, nint input, int flags);
}
