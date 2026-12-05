using System.Numerics;
using System.Runtime.InteropServices;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Transient;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using DXGIFormat = Vortice.DXGI.Format;

namespace Direct2dCad.Rendering.Direct2D.Resources;

internal sealed class Direct2DHatchTileCache : IDisposable
{
    internal const long CacheBudgetBytes = 32L * 1024 * 1024;
    private const int MaximumTilePixelSide = 512;
    private const int MaximumPeriodMultiple = 16;
    private const double AxisTolerance = 1e-6;

    private readonly Dictionary<HatchTileKey, Entry> _entries = [];
    private readonly Direct2DRenderStatisticsCollector _statistics;
    private ID2D1DeviceContext? _deviceContext;
    private long _usageStamp;
    private long _frameStartStamp;
    private long _estimatedBytes;
    private bool _disposed;

    public Direct2DHatchTileCache(
        Direct2DRenderStatisticsCollector statistics,
        ID2D1DeviceContext? deviceContext = null)
    {
        _statistics = statistics;
        _deviceContext = deviceContext;
    }

    public long EstimatedBytes => Math.Max(0, _estimatedBytes);

    public void Reset(ID2D1DeviceContext? deviceContext)
    {
        ThrowIfDisposed();
        Clear();
        _deviceContext = deviceContext;
    }

    /// <summary>
    /// Off for vector output (print, XPS): a pattern tile is a bitmap at screen resolution, so hatches printed
    /// as blurred grey lines instead of vector lines.
    /// </summary>
    internal bool IsEnabled { get; set; } = true;

    public bool TryFill(
        ID2D1DeviceContext context,
        ID2D1Geometry geometry,
        CadRectD geometryBounds,
        CadTransientHatchFill hatchFill,
        double transformScaleMultiplier,
        bool isLevelOfDetailEnabled = false)
    {
        ThrowIfDisposed();
        if (!IsEnabled ||
            _deviceContext is null ||
            !ReferenceEquals(_deviceContext, context) ||
            geometryBounds.IsEmpty ||
            hatchFill.Lines.Count == 0 ||
            !TryResolveTilePeriod(hatchFill, out var period))
        {
            return false;
        }

        // Tile pixels are physical pixels; lines stay one DIP wide, like the line-drawing path.
        var pixelDensity = Hosting.ImageSourceDirect2DResource.GetPixelScale(context);
        var screenScale = pixelDensity * Direct2DEntityLevelOfDetail.ResolveMaximumScreenScale(context.Transform) *
                          ResolveScaleMultiplier(transformScaleMultiplier);
        var scaleBucket = Direct2DRenderScaleBucket.Quantize(
            Math.Max(screenScale, double.Epsilon));
        var pixelWidth = (int)Math.Ceiling(period.X * scaleBucket);
        var pixelHeight = (int)Math.Ceiling(period.Y * scaleBucket);
        if (pixelWidth <= 0 ||
            pixelHeight <= 0 ||
            pixelWidth > MaximumTilePixelSide * pixelDensity ||
            pixelHeight > MaximumTilePixelSide * pixelDensity)
        {
            return false;
        }

        pixelWidth = Math.Max(pixelWidth, 2);
        pixelHeight = Math.Max(pixelHeight, 2);
        var key = new HatchTileKey(
            hatchFill.Lines,
            hatchFill.ForegroundColor,
            BitConverter.DoubleToInt64Bits(hatchFill.HatchScale),
            BitConverter.DoubleToInt64Bits(NormalizeRadians(hatchFill.HatchAngle)),
            BitConverter.DoubleToInt64Bits(scaleBucket),
            pixelWidth,
            pixelHeight,
            BitConverter.DoubleToInt64Bits(pixelDensity),
            isLevelOfDetailEnabled);
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = CreateEntry(context, hatchFill, period, scaleBucket, pixelWidth, pixelHeight, pixelDensity,
                isLevelOfDetailEnabled);
            if (entry is null)
                return false;
            _entries.Add(key, entry);
            _estimatedBytes += entry.EstimatedBytes;
            TrimEntries(key);
        }

        entry.LastUsed = ++_usageStamp;
        var origin = new CadPointD(
            geometryBounds.MinX + hatchFill.HatchOrigin.X,
            geometryBounds.MaxY + hatchFill.HatchOrigin.Y);
        entry.Brush.Transform =
            Matrix3x2.CreateScale(
                (float)(period.X / pixelWidth),
                (float)(period.Y / pixelHeight)) *
            Matrix3x2.CreateTranslation((float)origin.X, (float)origin.Y);
        context.FillGeometry(geometry, entry.Brush);
        return true;
    }

    public void Clear()
    {
        ThrowIfDisposed();
        foreach (var entry in _entries.Values)
            entry.Dispose();
        _entries.Clear();
        _estimatedBytes = 0;
    }

    private static Entry? CreateEntry(
        ID2D1DeviceContext context,
        CadTransientHatchFill hatchFill,
        Period period,
        double pixelScale,
        int pixelWidth,
        int pixelHeight,
        double lineWidthPixels = 1.0,
        bool isLevelOfDetailEnabled = false)
    {
        var pixels = Rasterize(hatchFill, period, pixelScale, pixelWidth, pixelHeight, lineWidthPixels,
            isLevelOfDetailEnabled);
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var bitmap = context.CreateBitmap(
                new SizeI(pixelWidth, pixelHeight),
                handle.AddrOfPinnedObject(),
                (uint)(pixelWidth * 4),
                new BitmapProperties1
                {
                    PixelFormat = new PixelFormat(
                        DXGIFormat.B8G8R8A8_UNorm,
                        AlphaMode.Premultiplied),
                    DpiX = 96.0f,
                    DpiY = 96.0f,
                    BitmapOptions = BitmapOptions.None
                });
            try
            {
                var brush = context.CreateBitmapBrush(
                    bitmap,
                    new BitmapBrushProperties1(
                        ExtendMode.Wrap,
                        ExtendMode.Wrap,
                        InterpolationMode.Linear),
                    new BrushProperties(1.0f, Matrix3x2.Identity));
                return new Entry(bitmap, brush, checked(pixelWidth * pixelHeight * 4L));
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private static byte[] Rasterize(
        CadTransientHatchFill hatchFill,
        Period period,
        double pixelScale,
        int pixelWidth,
        int pixelHeight,
        double lineWidthPixels = 1.0,
        bool isLevelOfDetailEnabled = false)
    {
        var pixels = new byte[checked(pixelWidth * pixelHeight * 4)];
        var rotation = hatchFill.HatchAngle; // radians; the line angles are degrees
        // Everything about a line family is fixed for the tile; only the sample point varies per pixel.
        var families = new LineFamily[hatchFill.Lines.Count];
        for (var index = 0; index < families.Length; index++)
            families[index] = new LineFamily(hatchFill.Lines[index], hatchFill.HatchScale, rotation,
                // As on the line path, level of detail draws a dash pattern of a DIP or less as a solid line.
                isLevelOfDetailEnabled ? lineWidthPixels / pixelScale : 0);

        for (var y = 0; y < pixelHeight; y++)
        {
            var worldY = (y + 0.5) * period.Y / pixelHeight;
            for (var x = 0; x < pixelWidth; x++)
            {
                var worldX = (x + 0.5) * period.X / pixelWidth;
                var point = new CadPointD(worldX, worldY);
                var coverage = 0.0;
                for (var index = 0; index < families.Length && coverage < 1.0; index++)
                    coverage = Math.Max(coverage, families[index].Coverage(point, pixelScale, lineWidthPixels));

                if (coverage <= 0)
                    continue;
                WritePremultipliedPixel(
                    pixels,
                    (y * pixelWidth + x) * 4,
                    hatchFill.ForegroundColor,
                    coverage);
            }
        }

        return pixels;
    }

    /// <summary>One hatch line family, resolved once per tile.</summary>
    private readonly struct LineFamily
    {
        private readonly CadVectorD _direction;
        private readonly CadVectorD _normal;
        private readonly CadVectorD _offset;
        private readonly CadPointD _origin;
        private readonly double _normalStep;
        private readonly double _patternLength;
        private readonly double[] _dashes;

        /// <param name="solidBelowLength">Dash patterns no longer than this are drawn as solid lines.</param>
        public LineFamily(CadHatchLineDefinition line, double hatchScale, double rotation, double solidBelowLength)
        {
            var angle = DegreesToRadians(line.Angle) + rotation;
            _direction = new CadVectorD(Math.Cos(angle), Math.Sin(angle)).Normalize();
            _normal = new CadVectorD(-_direction.Y, _direction.X);
            _offset = Rotate(line.Offset, rotation) * hatchScale;
            _normalStep = _offset.Dot(_normal);
            _origin = CadPointD.Origin + Rotate(line.Origin - CadPointD.Origin, rotation) * hatchScale;
            _dashes = line.IsSolidLine ? [] : line.DashPattern.Select(dash => dash * hatchScale).ToArray();
            _patternLength = 0;
            foreach (var dash in _dashes)
                _patternLength += Math.Abs(dash);
            if (_patternLength <= solidBelowLength)
            {
                _dashes = [];
                _patternLength = 0;
            }
        }

        public double Coverage(CadPointD point, double pixelScale, double lineWidthPixels)
        {
            if (Math.Abs(_normalStep) <= 1e-9)
                return 0;

            var lineIndex = Math.Round((point - _origin).Dot(_normal) / _normalStep);
            var fromLine = point - (_origin + _offset * lineIndex);
            var coverage = Math.Clamp(1.0 - Math.Abs(fromLine.Dot(_normal)) * pixelScale / lineWidthPixels, 0.0, 1.0);
            if (coverage <= 0 || _dashes.Length == 0)
                return coverage;
            if (_patternLength <= 1e-9)
                return 0;

            // Along the line the pixel is a one-pixel window: it takes the share of that window the dashes (and
            // dots, a line width long from where they sit, as the line path draws them) cover. Testing only the
            // pixel centre put whole pixels in or out at every dash end, and since the tile repeats exactly that
            // error repeated too: short diagonal dashes came out up to a third too heavy or too light.
            var phase = PositiveModulo(fromLine.Dot(_direction), _patternLength);
            var half = 0.5 / pixelScale;
            var dotLength = lineWidthPixels / pixelScale;
            // When the one-pixel window spans many pattern cycles (e.g., LOD disabled at extreme zoom-out),
            // collapse analytically to the cycle's ink duty cycle instead of looping millions of times or overflowing int.
            if (half >= _patternLength * 4)
            {
                var totalInk = 0.0;
                foreach (var dash in _dashes)
                {
                    var segmentLength = Math.Abs(dash);
                    if (dash > 0)
                        totalInk += segmentLength;
                    else if (segmentLength <= 1e-9 && dash >= 0)
                        totalInk += dotLength;
                }
                return coverage * Math.Clamp(totalInk / _patternLength, 0.0, 1.0);
            }

            var covered = 0.0;
            var consumed = 0.0;
            foreach (var dash in _dashes)
            {
                var segmentLength = Math.Abs(dash);
                if (dash > 0 || segmentLength <= 1e-9 && dash >= 0)
                {
                    var end = consumed + (segmentLength <= 1e-9 ? dotLength : segmentLength);
                    // The window may wrap past either end of the pattern, over several repeats of a short one.
                    var repeats = (int)Math.Ceiling(half / _patternLength) + 1;
                    for (var copy = -repeats; copy <= repeats; copy++)
                        covered += Math.Max(0, Math.Min(end + copy * _patternLength, phase + half) -
                            Math.Max(consumed + copy * _patternLength, phase - half));
                }
                consumed += segmentLength;
            }

            return coverage * Math.Clamp(covered / (2 * half), 0.0, 1.0);
        }
    }

    private static void WritePremultipliedPixel(
        byte[] pixels,
        int offset,
        CadColor color,
        double coverage)
    {
        var alpha = (byte)Math.Clamp(
            (int)Math.Round(color.A * coverage),
            0,
            byte.MaxValue);
        pixels[offset] = (byte)(color.B * alpha / byte.MaxValue);
        pixels[offset + 1] = (byte)(color.G * alpha / byte.MaxValue);
        pixels[offset + 2] = (byte)(color.R * alpha / byte.MaxValue);
        pixels[offset + 3] = alpha;
    }

    private static bool TryResolveTilePeriod(
        CadTransientHatchFill hatchFill,
        out Period period)
    {
        var width = 0.0;
        var height = 0.0;
        var rotation = hatchFill.HatchAngle; // radians; the line angles are degrees
        foreach (var line in hatchFill.Lines)
        {
            var angle = DegreesToRadians(line.Angle) + rotation;
            var direction = new CadVectorD(Math.Cos(angle), Math.Sin(angle)).Normalize();
            var offset = Rotate(line.Offset, rotation) * hatchFill.HatchScale;
            var dashPeriod = line.IsSolidLine
                ? 0.0
                : ResolveDashPatternLength(line.DashPattern, hatchFill.HatchScale);

            if (Math.Abs(direction.Y) <= AxisTolerance)
            {
                if (!TryMergePeriod(ref height, Math.Abs(offset.Y)) ||
                    dashPeriod > 1e-9 &&
                    (!IsPeriodMultiple(offset.X, dashPeriod) ||
                     !TryMergePeriod(ref width, dashPeriod)))
                {
                    period = default;
                    return false;
                }
            }
            else if (Math.Abs(direction.X) <= AxisTolerance)
            {
                if (!TryMergePeriod(ref width, Math.Abs(offset.X)) ||
                    dashPeriod > 1e-9 &&
                    (!IsPeriodMultiple(offset.Y, dashPeriod) ||
                     !TryMergePeriod(ref height, dashPeriod)))
                {
                    period = default;
                    return false;
                }
            }
            else if (line.IsSolidLine)
            {
                // A solid family at any angle repeats horizontally every spacing / |normal.X| and vertically
                // every spacing / |normal.Y|: each such shift moves exactly one line spacing across the
                // family. This covers diagonal patterns such as ANSI31 (45 degrees) and ANSI37.
                var normal = new CadVectorD(-direction.Y, direction.X);
                var spacing = Math.Abs(offset.Dot(normal));
                if (spacing <= 1e-9 ||
                    !TryMergePeriod(ref width, spacing / Math.Abs(normal.X)) ||
                    !TryMergePeriod(ref height, spacing / Math.Abs(normal.Y)))
                {
                    period = default;
                    return false;
                }
            }
            else
            {
                // A dashed family repeats on the lattice spanned by one dash pattern along its lines and the
                // offset to the next line. A tile needs a horizontal and a vertical vector of that lattice; the
                // usual diagonal patterns (ANSI33, dashed 45-degree families) have short ones.
                var along = direction * dashPeriod;
                if (dashPeriod <= 1e-9 ||
                    !TryFindAxisLatticeVector(along, offset, horizontal: true, out var latticeWidth) ||
                    !TryFindAxisLatticeVector(along, offset, horizontal: false, out var latticeHeight) ||
                    !TryMergePeriod(ref width, latticeWidth) ||
                    !TryMergePeriod(ref height, latticeHeight))
                {
                    period = default;
                    return false;
                }
            }
        }

        if (width <= 1e-9)
            width = height;
        if (height <= 1e-9)
            height = width;
        if (!double.IsFinite(width) ||
            !double.IsFinite(height) ||
            width <= 1e-9 ||
            height <= 1e-9)
        {
            period = default;
            return false;
        }

        period = new Period(width, height);
        return true;
    }

    /// <summary>
    /// The shortest vector a * <paramref name="u"/> + b * <paramref name="v"/> (small integers a, b) along one axis,
    /// its other component zero to within a millionth: a translation the pattern is invariant under.
    /// </summary>
    private static bool TryFindAxisLatticeVector(CadVectorD u, CadVectorD v, bool horizontal, out double length)
    {
        length = double.PositiveInfinity;
        var uAcross = horizontal ? u.Y : u.X;
        var vAcross = horizontal ? v.Y : v.X;
        var uAlong = horizontal ? u.X : u.Y;
        var vAlong = horizontal ? v.X : v.Y;
        var scale = Math.Max(u.Length, v.Length);
        if (Math.Abs(uAcross) <= 1e-12 * scale)
            return false;
        for (var b = 1; b <= MaximumPeriodMultiple; b++)
        {
            var a = Math.Round(-b * vAcross / uAcross);
            if (Math.Abs(a) > MaximumLatticeMultiple ||
                Math.Abs(a * uAcross + b * vAcross) > 1e-6 * scale * (Math.Abs(a) + b))
                continue;
            var candidate = Math.Abs(a * uAlong + b * vAlong);
            if (candidate > 1e-9 && candidate < length)
                length = candidate;
        }
        return double.IsFinite(length);
    }

    private const int MaximumLatticeMultiple = 64;

    private static bool TryMergePeriod(ref double current, double next)
    {
        if (!double.IsFinite(next) || next <= 1e-9)
            return false;
        if (current <= 1e-9)
        {
            current = next;
            return true;
        }

        var best = double.PositiveInfinity;
        for (var currentMultiple = 1; currentMultiple <= MaximumPeriodMultiple; currentMultiple++)
        {
            var currentValue = current * currentMultiple;
            for (var nextMultiple = 1; nextMultiple <= MaximumPeriodMultiple; nextMultiple++)
            {
                var nextValue = next * nextMultiple;
                var tolerance = Math.Max(currentValue, nextValue) * 1e-6;
                if (Math.Abs(currentValue - nextValue) <= tolerance)
                    best = Math.Min(best, (currentValue + nextValue) * 0.5);
            }
        }

        if (!double.IsFinite(best))
            return false;
        current = best;
        return true;
    }

    private static bool IsPeriodMultiple(double value, double period)
    {
        if (Math.Abs(value) <= 1e-9)
            return true;
        var quotient = value / period;
        return Math.Abs(quotient - Math.Round(quotient)) <= 1e-6;
    }

    private static double ResolveDashPatternLength(
        IReadOnlyList<double> dashPattern,
        double scale)
    {
        var length = 0.0;
        foreach (var dash in dashPattern)
            length += Math.Abs(dash * scale);
        return length;
    }

    private void TrimEntries(HatchTileKey protectedKey)
    {
        while (EstimatedBytes > CacheBudgetBytes &&
               RemoveLeastRecentlyUsed(key => !key.Equals(protectedKey), long.MaxValue) > 0)
        {
        }
    }

    internal void MarkFrameStart() => _frameStartStamp = _usageStamp;

    /// <summary>
    /// Removes least recently used pattern tiles until <paramref name="bytesToFree"/> bytes are freed. Unless
    /// <paramref name="includeCurrentFrame"/> is set, tiles used since the frame began are kept.
    /// </summary>
    internal long TrimLeastRecentlyUsed(long bytesToFree, bool includeCurrentFrame)
    {
        var freed = 0L;
        while (freed < bytesToFree)
        {
            var removed = RemoveLeastRecentlyUsed(static _ => true, includeCurrentFrame ? long.MaxValue : _frameStartStamp);
            if (removed == 0)
                break;
            freed += removed;
        }

        return freed;
    }

    private long RemoveLeastRecentlyUsed(Func<HatchTileKey, bool> canRemove, long maximumLastUsed)
    {
        var found = false;
        var oldestKey = default(HatchTileKey);
        Entry? oldest = null;
        foreach (var pair in _entries)
        {
            if (pair.Value.LastUsed > maximumLastUsed || !canRemove(pair.Key) ||
                oldest is not null && pair.Value.LastUsed >= oldest.LastUsed)
                continue;
            found = true;
            oldestKey = pair.Key;
            oldest = pair.Value;
        }

        if (!found || oldest is null)
            return 0;
        _estimatedBytes -= oldest.EstimatedBytes;
        oldest.Dispose();
        _entries.Remove(oldestKey);
        _statistics.RecordGpuCacheEviction();
        return Math.Max(1, oldest.EstimatedBytes);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Clear();
        _deviceContext = null;
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DHatchTileCache));
    }

    private static double ResolveScaleMultiplier(double multiplier) =>
        double.IsFinite(multiplier) && multiplier > double.Epsilon ? multiplier : 1.0;

    private static double NormalizeRadians(double radians)
    {
        var normalized = radians % (2 * Math.PI);
        return normalized < 0 ? normalized + 2 * Math.PI : normalized;
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;

    private static CadVectorD Rotate(CadVectorD vector, double angle)
    {
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        return new CadVectorD(
            vector.X * cos - vector.Y * sin,
            vector.X * sin + vector.Y * cos);
    }

    private static double PositiveModulo(double value, double divisor)
    {
        var result = value % divisor;
        return result < 0 ? result + divisor : result;
    }

    private readonly record struct Period(double X, double Y);

    private readonly record struct HatchTileKey(
        IReadOnlyList<CadHatchLineDefinition> Lines,
        CadColor Color,
        long HatchScaleBits,
        long HatchAngleBits,
        long ScreenScaleBits,
        int PixelWidth,
        int PixelHeight,
        long PixelDensityBits,
        bool IsLevelOfDetailEnabled);

    private sealed class Entry(
        ID2D1Bitmap bitmap,
        ID2D1BitmapBrush brush,
        long estimatedBytes) : IDisposable
    {
        public ID2D1Bitmap Bitmap { get; } = bitmap;
        public ID2D1BitmapBrush Brush { get; } = brush;
        public long EstimatedBytes { get; } = estimatedBytes;
        public long LastUsed { get; set; }

        public void Dispose()
        {
            Brush.Dispose();
            Bitmap.Dispose();
        }
    }
}
