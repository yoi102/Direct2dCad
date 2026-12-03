using System.Numerics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Resources;

internal sealed class Direct2DStyleResourceCache : IDisposable
{
    private const float DefaultMiterLimit = 10.0f;
    private const float LevelOfDetailMiterLimit = 2.0f;
    private readonly Dictionary<CadColor, ResourceEntry<ID2D1SolidColorBrush>> _brushes = [];
    private readonly Dictionary<StrokeStyleKey, ResourceEntry<ID2D1StrokeStyle>> _strokeStyles = [];
    private readonly Dictionary<(CadLineTypeDefinition LineType, int ScaleStep, CadStrokeStyle Ends), StrokeStyleKey> _frameLineTypeKeys = [];
    private readonly HashSet<CadColor> _usedBrushes = [];
    private readonly HashSet<StrokeStyleKey> _usedStrokeStyles = [];
    private readonly HashSet<CadColor> _unleasedBrushes = [];
    private readonly HashSet<StrokeStyleKey> _unleasedStrokeStyles = [];
    private readonly Action<CadColor> _releaseBrush;
    private readonly Action<StrokeStyleKey> _releaseStrokeStyle;
    private ID2D1DeviceContext? _deviceContext;
    private ID2D1Factory? _factory;
    private ID2D1PathGeometry? _unitDiamondGeometry;
    private readonly Dictionary<(CapStyle Start, CapStyle End), ID2D1StrokeStyle> _fixedSolidStrokeStyles = [];
    private bool _fixedStrokeStylesUnavailable;
    private int _frameDepth;

    /// <summary>
    /// Allows solid lines drawn directly to a surface to be stroked in device space. Turned off for vector
    /// print pages so their recorded strokes stay exactly as before.
    /// </summary>
    public bool DeviceSpaceLineStrokesEnabled { get; set; } = true;

    /// <summary>
    /// Set while drawing a vector page for print or XPS (see Direct2DVectorPage). The Direct2D print control
    /// rasterizes what XPS cannot express (the Copy blend, a text layout clip under a rotated or slanted
    /// transform), so those draws take an equivalent vector form there. Screen drawing never sets it.
    /// </summary>
    public bool IsVectorOutput { get; set; }

    /// <summary>The hatch line budget of the vector page being drawn (see Direct2DVectorHatchBudget), or null.</summary>
    public Direct2DVectorHatchBudget? VectorHatchBudget { get; set; }
    private bool _disposed;

    public Direct2DStyleResourceCache()
    {
        _releaseBrush = ReleaseBrush;
        _releaseStrokeStyle = ReleaseStrokeStyle;
    }

    public void Reset(ID2D1Factory? factory, ID2D1DeviceContext? deviceContext)
    {
        ThrowIfDisposed();
        Clear();
        _factory = factory;
        _deviceContext = deviceContext;
    }

    public void BeginFrame()
    {
        ThrowIfDisposed();
        if (_frameDepth++ > 0)
            return;

        _usedBrushes.Clear();
        _usedStrokeStyles.Clear();
        _frameLineTypeKeys.Clear();
    }

    public void CompleteFrame()
    {
        ThrowIfDisposed();
        if (_frameDepth == 0 || --_frameDepth > 0)
            return;

        RemoveUnusedResources();
    }

    public ID2D1SolidColorBrush GetBrush(ID2D1DeviceContext context, CadColor color)
    {
        ThrowIfDisposed();
        EnsureDeviceContext(context);
        if (_frameDepth > 0)
            _usedBrushes.Add(color);
        return GetOrCreateBrush(color).Resource;
    }

    public KeyedResourceLease<ID2D1SolidColorBrush, CadColor> AcquireBrush(CadColor color)
    {
        ThrowIfDisposed();
        if (_deviceContext is null)
            throw new InvalidOperationException("The Direct2D device context is not available.");

        var entry = GetOrCreateBrush(color);
        entry.ReferenceCount++;
        _unleasedBrushes.Remove(color);
        return new KeyedResourceLease<ID2D1SolidColorBrush, CadColor>(
            entry.Resource,
            color,
            _releaseBrush);
    }

    public ID2D1StrokeStyle? GetStrokeStyle(ID2D1Factory? factory, CadTransientStyle style, CadViewport viewport)
    {
        // As for committed entities: a line type gives the dashes, the stroke style its caps and join.
        if (style.LineType is { IsContinuous: false } lineType)
            return GetLineTypeStrokeStyle(factory, lineType, ResolveStrokeWidth(style, viewport), style.StrokeStyle ?? default);

        if (style.StrokeStyle is { } strokeStyle)
            return GetEntityStrokeStyle(factory, strokeStyle);

        if (style.LineType is not null)
            return null;

        if (style.LinePattern == CadTransientLinePattern.Solid)
            return null;

        var dashStyle = style.LinePattern switch
        {
            CadTransientLinePattern.Dot => DashStyle.Dot,
            CadTransientLinePattern.DashDot => DashStyle.DashDot,
            _ => DashStyle.Dash
        };
        return GetStrokeStyleForFrame(factory, StrokeStyleKey.CreateDefault(dashStyle));
    }

    private ID2D1StrokeStyle? GetEntityStrokeStyle(
        ID2D1Factory? factory,
        CadStrokeStyle style)
    {
        if (factory is null || style == CadStrokeStyle.Default)
            return null;

        var key = new StrokeStyleKey(
            ToD2DCapStyle(style.StartCap),
            ToD2DCapStyle(style.EndCap),
            ToD2DCapStyle(style.DashCap),
            ToD2DLineJoin(style.LineJoin),
            ToD2DDashStyle(style.DashStyle),
            DefaultMiterLimit);
        return GetStrokeStyleForFrame(factory, key);
    }

    /// <summary>
    /// The stroke style of <paramref name="lineType"/> for a stroke <paramref name="strokeWidth"/> wide (in the units the
    /// stroke is drawn in). Line type lengths are document units, while Direct2D takes dashes in stroke widths:
    /// used as they were, dashes came out as long as their values times the line weight, unlike in print, and
    /// changed with zoom when line weights stay constant on screen. The scale is quantized to 1/64 octave so a
    /// zoom gesture does not make a style per frame. With flat dash caps, dashes shorter than the stroke width
    /// (dots, zero length) become one stroke width long, taken from the gap after them: Direct2D draws nothing for
    /// them then. Other dash caps draw them as SVG and PDF export do.
    /// <para>
    /// The line type replaces only the dash style of <paramref name="strokeStyle"/> (the entity's own): its caps and
    /// join apply to the dashes, as export writes them (CadExportGeometryHelper.TryResolveAppearance).
    /// </para>
    /// </summary>
    public ID2D1StrokeStyle? GetLineTypeStrokeStyle(
        ID2D1Factory? factory,
        CadLineTypeDefinition lineType,
        double strokeWidth,
        CadStrokeStyle strokeStyle = default)
    {
        if (factory is null || lineType.IsContinuous)
            return null;

        if (!(strokeWidth > 0) || !double.IsFinite(strokeWidth))
            strokeWidth = 1;
        var scaleStep = (int)Math.Round(Math.Log2(1 / strokeWidth) * 64);
        var ends = strokeStyle with { DashStyle = CadStrokeDashStyle.Solid };
        var cacheKey = (lineType, scaleStep, ends);
        if (!_frameLineTypeKeys.TryGetValue(cacheKey, out var styleKey))
        {
            var scale = Math.Pow(2, scaleStep / 64.0);
            var pattern = lineType.DashPattern;
            var dashes = new float[pattern.Count];
            for (var index = 0; index < dashes.Length; index++)
                dashes[index] = (float)Math.Max(Math.Abs(pattern[index]) * scale, 0.001);
            for (var index = 0; index < dashes.Length; index += 2)
            {
                if (dashes[index] >= 1 || ends.DashCap != CadStrokeCap.Flat)
                    continue;
                var added = 1 - dashes[index];
                dashes[index] = 1;
                if (index + 1 < dashes.Length)
                    dashes[index + 1] = Math.Max(dashes[index + 1] - added, 0.001f);
            }
            styleKey = StrokeStyleKey.CreateCustom(dashes, ends);
            if (_frameDepth > 0)
                _frameLineTypeKeys[cacheKey] = styleKey;
        }
        return GetStrokeStyleForFrame(factory, styleKey);
    }

    public ID2D1StrokeStyle? GetOriginStrokeStyle(
        ID2D1Factory? factory,
        CadOriginLinePattern pattern)
    {
        if (pattern == CadOriginLinePattern.Solid)
            return null;

        var dashStyle = pattern switch
        {
            CadOriginLinePattern.Dot => DashStyle.Dot,
            CadOriginLinePattern.DashDot => DashStyle.DashDot,
            _ => DashStyle.Dash
        };
        return GetStrokeStyleForFrame(factory, StrokeStyleKey.CreateDefault(dashStyle));
    }

    public KeyedResourceLease<ID2D1StrokeStyle, StrokeStyleKey>? AcquireStrokeStyle(CadStrokeStyle style)
    {
        ThrowIfDisposed();
        if (style == CadStrokeStyle.Default || _factory is null)
            return null;

        var key = new StrokeStyleKey(
            ToD2DCapStyle(style.StartCap),
            ToD2DCapStyle(style.EndCap),
            ToD2DCapStyle(style.DashCap),
            ToD2DLineJoin(style.LineJoin),
            ToD2DDashStyle(style.DashStyle),
            DefaultMiterLimit);
        var entry = GetOrCreateStrokeStyle(key);
        entry.ReferenceCount++;
        _unleasedStrokeStyles.Remove(key);
        return new KeyedResourceLease<ID2D1StrokeStyle, StrokeStyleKey>(
            entry.Resource,
            key,
            _releaseStrokeStyle);
    }

    /// <summary>
    /// The line type an entity holds, with its own caps and join (see <see cref="GetLineTypeStrokeStyle"/>, which
    /// gives the stroke style it is drawn with at a given width).
    /// </summary>
    public KeyedResourceLease<ID2D1StrokeStyle, StrokeStyleKey>? AcquireLineTypeStrokeStyle(
        CadLineTypeDefinition lineType,
        CadStrokeStyle strokeStyle)
    {
        ThrowIfDisposed();
        if (lineType.IsContinuous || _factory is null)
            return null;

        var dashes = lineType.DashPattern.Select(value => (float)Math.Max(Math.Abs(value), 0.001)).ToArray();
        var key = StrokeStyleKey.CreateCustom(dashes, strokeStyle);
        var entry = GetOrCreateStrokeStyle(key);
        entry.ReferenceCount++;
        _unleasedStrokeStyles.Remove(key);
        return new KeyedResourceLease<ID2D1StrokeStyle, StrokeStyleKey>(
            entry.Resource,
            key,
            _releaseStrokeStyle);
    }

    public ID2D1StrokeStyle? GetLevelOfDetailStrokeStyle(
        ID2D1Factory? factory,
        CadStrokeStyle style)
    {
        if (factory is null)
            return null;

        var lineJoin = ToD2DLineJoin(style.LineJoin);
        if (lineJoin == LineJoin.Miter)
            lineJoin = LineJoin.MiterOrBevel;

        var key = new StrokeStyleKey(
            ToD2DCapStyle(style.StartCap),
            ToD2DCapStyle(style.EndCap),
            CapStyle.Flat,
            lineJoin,
            DashStyle.Solid,
            LevelOfDetailMiterLimit);
        return GetStrokeStyleForFrame(factory, key);
    }

    /// <summary>
    /// Device-space strokes are only right when the current transform is the final one, i.e. drawing
    /// straight to a surface. A command list is replayed under a transform unknown while recording, and a
    /// mirrored block transform inside it would otherwise be mistaken for the mirrored view.
    /// </summary>
    public bool CanStrokeInDeviceSpace => DeviceSpaceLineStrokesEnabled && _transformedRecordingDepth == 0;

    /// <summary>
    /// True while recording a command list that is replayed after the view moves. Content recorded now must
    /// not be trimmed to the current view, since the part outside it is what a later pan reveals.
    /// </summary>
    public bool IsRecordingCommandList => _recordingDepth > 0;

    /// <summary>
    /// How far past the view, in pixels, view-trimmed content (hatch lines) must reach: 0 when drawing to a
    /// surface, the pan a recording allows before it is recorded again, or infinity (keep everything) for a
    /// recording replayed under a transform unknown now.
    /// </summary>
    public double ViewMarginPixels => _recordingDepth > 0 ? _recordingViewMargin : 0;

    private int _recordingDepth;
    private int _transformedRecordingDepth;
    private double _recordingViewMargin;

    /// <summary>
    /// Marks the start of a command-list recording; dispose the scope when it ends. Pass
    /// <paramref name="replayedUnderFinalTransform"/> when the recording is made under the final view
    /// transform and replayed with at most a translation, which keeps device-space strokes valid, and
    /// <paramref name="viewMarginPixels"/> as the largest pan it is replayed at; anything else is replayed
    /// anywhere and keeps its whole content.
    /// </summary>
    public CommandListRecordingScope BeginCommandListRecording(
        bool replayedUnderFinalTransform = false,
        double viewMarginPixels = double.PositiveInfinity)
    {
        _recordingDepth++;
        if (!replayedUnderFinalTransform)
            _transformedRecordingDepth++;
        var previousMargin = _recordingViewMargin;
        _recordingViewMargin = replayedUnderFinalTransform ? viewMarginPixels : double.PositiveInfinity;
        return new CommandListRecordingScope(this, !replayedUnderFinalTransform, previousMargin);
    }

    public readonly struct CommandListRecordingScope(
        Direct2DStyleResourceCache owner,
        bool transformed,
        double previousViewMargin) : IDisposable
    {
        public void Dispose()
        {
            if (owner is null)
                return;
            owner._recordingDepth--;
            if (transformed)
                owner._transformedRecordingDepth--;
            owner._recordingViewMargin = previousViewMargin;
        }
    }

    public ID2D1StrokeStyle? GetDeviceSpaceSolidLineStyle(ID2D1StrokeStyle? source)
    {
        ThrowIfDisposed();
        if (!CanStrokeInDeviceSpace || _factory is null || _fixedStrokeStylesUnavailable)
            return null;

        var start = CapStyle.Flat;
        var end = CapStyle.Flat;
        if (source is not null)
        {
            // Joins, miter limits and dash caps do not affect one solid segment; dashes do.
            if (source.DashStyle != DashStyle.Solid)
                return null;
            start = source.StartCap;
            end = source.EndCap;
        }

        if (_fixedSolidStrokeStyles.TryGetValue((start, end), out var existing))
            return existing;

        using var factory = _factory.QueryInterfaceOrNull<ID2D1Factory1>();
        if (factory is null)
        {
            _fixedStrokeStylesUnavailable = true;
            return null;
        }

        var created = factory.CreateStrokeStyle(new StrokeStyleProperties1
        {
            StartCap = start,
            EndCap = end,
            DashCap = CapStyle.Flat,
            LineJoin = LineJoin.Miter,
            MiterLimit = DefaultMiterLimit,
            DashStyle = DashStyle.Solid,
            DashOffset = 0,
            TransformType = StrokeTransformType.Fixed
        }, []);
        _fixedSolidStrokeStyles.Add((start, end), created);
        return created;
    }

    public ID2D1PathGeometry? GetUnitDiamondGeometry(ID2D1Factory? factory)
    {
        ThrowIfDisposed();
        if (factory is null)
            return null;

        EnsureFactory(factory);
        if (_unitDiamondGeometry is not null)
            return _unitDiamondGeometry;

        var geometry = factory.CreatePathGeometry();
        using (var sink = geometry.Open())
        {
            sink.BeginFigure(new Vector2(0, -1), FigureBegin.Filled);
            sink.AddLine(new Vector2(1, 0));
            sink.AddLine(new Vector2(0, 1));
            sink.AddLine(new Vector2(-1, 0));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        _unitDiamondGeometry = geometry;
        return geometry;
    }

    public float ResolveStrokeWidth(CadTransientStyle style, CadViewport viewport)
    {
        var zoom = Math.Max(viewport.Zoom, double.Epsilon);
        var width = Math.Max(style.StrokeWidth, 0.1);
        var strokeWidth = style.KeepStrokeWidthScreenConstant
            ? (float)(width / zoom)
            : (float)width;
        var minimumStrokeWidth = (float)(Math.Max(style.MinimumScreenStrokeWidth, 0.0) / zoom);
        return Math.Max(strokeWidth, minimumStrokeWidth);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Clear();
        _disposed = true;
    }

    private ID2D1StrokeStyle? GetStrokeStyleForFrame(ID2D1Factory? factory, StrokeStyleKey key)
    {
        ThrowIfDisposed();
        if (factory is null)
            return null;

        EnsureFactory(factory);
        if (_frameDepth > 0)
            _usedStrokeStyles.Add(key);
        return GetOrCreateStrokeStyle(key).Resource;
    }

    private ResourceEntry<ID2D1SolidColorBrush> GetOrCreateBrush(CadColor color)
    {
        if (_brushes.TryGetValue(color, out var entry))
            return entry;

        var brush = _deviceContext!.CreateSolidColorBrush(new Color4(
            color.R / 255.0f,
            color.G / 255.0f,
            color.B / 255.0f,
            color.A / 255.0f));
        entry = new ResourceEntry<ID2D1SolidColorBrush>(brush);
        _brushes.Add(color, entry);
        _unleasedBrushes.Add(color);
        return entry;
    }

    private ResourceEntry<ID2D1StrokeStyle> GetOrCreateStrokeStyle(StrokeStyleKey key)
    {
        if (_strokeStyles.TryGetValue(key, out var entry))
            return entry;

        // Direct2D's dots are zero-length dashes, which a flat dash cap does not draw: DXF DOTTED lines, dotted
        // origin axes and dotted previews were invisible. They become one stroke width long, in the same period.
        var dashStyle = key.DashStyle;
        var dashes = key.Dashes ?? [];
        if (key.DashCap == CapStyle.Flat && dashStyle is DashStyle.Dot or DashStyle.DashDot or DashStyle.DashDotDot)
        {
            dashes = dashStyle switch
            {
                DashStyle.Dot => [1f, 1f],
                DashStyle.DashDot => [2f, 2f, 1f, 1f],
                _ => [2f, 2f, 1f, 1f, 1f, 1f]
            };
            dashStyle = DashStyle.Custom;
        }
        var properties = new StrokeStyleProperties
        {
            StartCap = key.StartCap,
            EndCap = key.EndCap,
            DashCap = key.DashCap,
            LineJoin = key.LineJoin,
            MiterLimit = key.MiterLimit,
            DashStyle = dashStyle
        };
        var strokeStyle = _factory!.CreateStrokeStyle(properties, dashes);
        entry = new ResourceEntry<ID2D1StrokeStyle>(strokeStyle);
        _strokeStyles.Add(key, entry);
        _unleasedStrokeStyles.Add(key);
        return entry;
    }

    private void ReleaseBrush(CadColor color)
    {
        if (!_brushes.TryGetValue(color, out var entry))
            return;

        if (entry.ReferenceCount > 0)
            entry.ReferenceCount--;
        if (entry.ReferenceCount != 0)
            return;

        if (_frameDepth == 0)
            RemoveBrush(color);
        else
            _unleasedBrushes.Add(color);
    }

    private void ReleaseStrokeStyle(StrokeStyleKey key)
    {
        if (!_strokeStyles.TryGetValue(key, out var entry))
            return;

        if (entry.ReferenceCount > 0)
            entry.ReferenceCount--;
        if (entry.ReferenceCount != 0)
            return;

        if (_frameDepth == 0)
            RemoveStrokeStyle(key);
        else
            _unleasedStrokeStyles.Add(key);
    }

    private void RemoveUnusedResources()
    {
        _unleasedBrushes.RemoveWhere(color =>
        {
            if (_usedBrushes.Contains(color))
                return false;

            if (_brushes.Remove(color, out var entry))
                entry.Resource.Dispose();
            return true;
        });

        _unleasedStrokeStyles.RemoveWhere(key =>
        {
            if (_usedStrokeStyles.Contains(key))
                return false;

            if (_strokeStyles.Remove(key, out var entry))
                entry.Resource.Dispose();
            return true;
        });
    }

    private void RemoveBrush(CadColor color)
    {
        _unleasedBrushes.Remove(color);
        _usedBrushes.Remove(color);
        if (_brushes.Remove(color, out var entry))
            entry.Resource.Dispose();
    }

    private void RemoveStrokeStyle(StrokeStyleKey key)
    {
        _unleasedStrokeStyles.Remove(key);
        _usedStrokeStyles.Remove(key);
        if (_strokeStyles.Remove(key, out var entry))
            entry.Resource.Dispose();
    }

    private void EnsureDeviceContext(ID2D1DeviceContext context)
    {
        if (ReferenceEquals(_deviceContext, context))
            return;

        ClearBrushes();
        _deviceContext = context;
    }

    private void EnsureFactory(ID2D1Factory factory)
    {
        if (ReferenceEquals(_factory, factory))
            return;

        ClearFactoryResources();
        _factory = factory;
    }

    private void Clear()
    {
        ClearBrushes();
        ClearFactoryResources();
        _usedBrushes.Clear();
        _usedStrokeStyles.Clear();
        _frameLineTypeKeys.Clear();
        _unleasedBrushes.Clear();
        _unleasedStrokeStyles.Clear();
        _deviceContext = null;
        _factory = null;
        _frameDepth = 0;
    }

    private void ClearBrushes()
    {
        foreach (var entry in _brushes.Values)
            entry.Resource.Dispose();
        _brushes.Clear();
        _unleasedBrushes.Clear();
    }

    private void ClearFactoryResources()
    {
        foreach (var entry in _strokeStyles.Values)
            entry.Resource.Dispose();
        _strokeStyles.Clear();
        _unleasedStrokeStyles.Clear();
        _unitDiamondGeometry?.Dispose();
        _unitDiamondGeometry = null;
        foreach (var style in _fixedSolidStrokeStyles.Values)
            style.Dispose();
        _fixedSolidStrokeStyles.Clear();
        _fixedStrokeStylesUnavailable = false;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DStyleResourceCache));
    }

    private static CapStyle ToD2DCapStyle(CadStrokeCap cap)
    {
        return cap switch
        {
            CadStrokeCap.Square => CapStyle.Square,
            CadStrokeCap.Round => CapStyle.Round,
            CadStrokeCap.Triangle => CapStyle.Triangle,
            _ => CapStyle.Flat
        };
    }

    private static DashStyle ToD2DDashStyle(CadStrokeDashStyle dashStyle)
    {
        return dashStyle switch
        {
            CadStrokeDashStyle.Dash => DashStyle.Dash,
            CadStrokeDashStyle.Dot => DashStyle.Dot,
            CadStrokeDashStyle.DashDot => DashStyle.DashDot,
            CadStrokeDashStyle.DashDotDot => DashStyle.DashDotDot,
            _ => DashStyle.Solid
        };
    }

    private static LineJoin ToD2DLineJoin(CadStrokeLineJoin lineJoin)
    {
        return lineJoin switch
        {
            CadStrokeLineJoin.Bevel => LineJoin.Bevel,
            CadStrokeLineJoin.Round => LineJoin.Round,
            CadStrokeLineJoin.MiterOrBevel => LineJoin.MiterOrBevel,
            _ => LineJoin.Miter
        };
    }

    internal readonly struct StrokeStyleKey : IEquatable<StrokeStyleKey>
    {
        public CapStyle StartCap { get; }
        public CapStyle EndCap { get; }
        public CapStyle DashCap { get; }
        public LineJoin LineJoin { get; }
        public DashStyle DashStyle { get; }
        public float MiterLimit { get; }
        public float[]? Dashes { get; }

        public StrokeStyleKey(
            CapStyle startCap,
            CapStyle endCap,
            CapStyle dashCap,
            LineJoin lineJoin,
            DashStyle dashStyle,
            float miterLimit,
            float[]? dashes = null)
        {
            StartCap = startCap;
            EndCap = endCap;
            DashCap = dashCap;
            LineJoin = lineJoin;
            DashStyle = dashStyle;
            MiterLimit = miterLimit;
            Dashes = dashes;
        }

        public static StrokeStyleKey CreateDefault(DashStyle dashStyle) => new(
            CapStyle.Flat,
            CapStyle.Flat,
            CapStyle.Flat,
            LineJoin.Miter,
            dashStyle,
            DefaultMiterLimit);

        /// <summary>Custom dashes with the caps and join of <paramref name="ends"/>; its dash style is left out.</summary>
        public static StrokeStyleKey CreateCustom(float[] dashes, CadStrokeStyle ends) => new(
            ToD2DCapStyle(ends.StartCap),
            ToD2DCapStyle(ends.EndCap),
            ToD2DCapStyle(ends.DashCap),
            ToD2DLineJoin(ends.LineJoin),
            DashStyle.Custom,
            DefaultMiterLimit,
            dashes);

        public bool Equals(StrokeStyleKey other) =>
            StartCap == other.StartCap &&
            EndCap == other.EndCap &&
            DashCap == other.DashCap &&
            LineJoin == other.LineJoin &&
            DashStyle == other.DashStyle &&
            MiterLimit.Equals(other.MiterLimit) &&
            Dashes.AsSpan().SequenceEqual(other.Dashes);

        public override bool Equals(object? obj) => obj is StrokeStyleKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = HashCode.Combine(StartCap, EndCap, DashCap, LineJoin, DashStyle, MiterLimit);
            foreach (var dash in Dashes ?? [])
                hash = HashCode.Combine(hash, dash);
            return hash;
        }
    }

    private sealed class ResourceEntry<T>(T resource) where T : IDisposable
    {
        public T Resource { get; } = resource;
        public int ReferenceCount { get; set; }
    }
}
