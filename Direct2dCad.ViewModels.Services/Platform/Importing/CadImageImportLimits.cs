using Direct2dCad.IO;

namespace Direct2dCad.ViewModels.Services.Platform;

/// <summary>
/// The pixel budget both desktop hosts enforce when importing a raster image. It matches the
/// document loader, so an imported image can always be saved and opened again.
/// </summary>
public static class CadImageImportLimits
{
    public static long MaximumPixels { get; } = new CadDocumentLoadLimits().MaximumImagePixels;

    /// <summary>
    /// Checks a decoder's declared size before any pixels are decoded and returns the
    /// 32-bit stride and buffer length the import will allocate.
    /// </summary>
    public static (int Stride, int ByteCount) EnsureWithinBudget(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"The image has an invalid size ({width} x {height}).");
        if ((long)width * height > MaximumPixels)
            throw new InvalidDataException(
                $"The image is too large to import ({width:N0} x {height:N0} pixels). The limit is {MaximumPixels:N0} pixels.");

        var stride = checked(width * 4);
        return (stride, checked(stride * height));
    }
}
