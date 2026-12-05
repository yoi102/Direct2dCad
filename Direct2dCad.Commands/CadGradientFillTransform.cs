using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

/// <summary>
/// Moves gradient fills with their shapes under ROTATE, SCALE and MIRROR, as EXPLODE moves a block's fills with its
/// reference (ExplodeBlockAppearance.TransformGradient). A gradient is placed on its shape's fill frame
/// (CadGradientFillLayout): its scale is a share of the frame, its centre offset is in millimetres along the frame's
/// axes and a linear gradient's angle is read in the frame. Those only follow the shape where the frame does: a
/// rotated rectangle's or ellipse's frame turns with it, but a scale left the offset at its old length, a mirror
/// turns such a frame instead of reflecting it, and a circle's, polyline's, region's or path's frame stays upright.
/// Each entity whose gradient would then be drawn elsewhere is pointed at a gradient style placed so it draws as the
/// old one moved by the same transform: an existing equal style, else one new style for every entity needing the
/// same values. Styles themselves never change, as other entities share them; undo points the entities back and
/// removes the new styles, redo adds the same instances back.
/// </summary>
/// <remarks>
/// That is exact wherever the new frame is the old one moved by the transform: always for rectangles, ellipses and
/// circles, and for bounding-box frames under a scale, a quarter turn or a mirror about an axis at a multiple of
/// 45 degrees. Turned or mirrored at another angle, a bounding-box frame is the upright box of the moved shape rather
/// than the moved box. A linear gradient is still exact there (its direction and spread are solved for, so its colour
/// bands turn with the shape) and an off-centre gradient's centre stays on the same point of the shape, but a radial
/// gradient keeps its size as a share of the frame (an upright frame cannot hold its turned ellipse) and a centred
/// one stays centred on the new frame, as a centred radial gradient is never touched.
/// </remarks>
internal sealed class CadGradientFillTransform
{
    private const double Tolerance = 1e-9;
    // Styles are looked up by one value in cells this wide, then compared within the tolerance.
    private const double CellSize = 1e-3;

    // Read before the geometry changed; dropped once the first run has used it.
    private List<Captured>? _captured;
    private List<CapturedHatch>? _capturedHatches;
    private Retarget[] _changes = [];
    private CadStyle[] _createdStyles = [];
    private CadHatchPatternDefinition[] _createdHatchPatterns = [];
    private bool _applied;

    private CadGradientFillTransform(List<Captured>? captured, List<CapturedHatch>? capturedHatches)
    {
        _captured = captured;
        _capturedHatches = capturedHatches;
    }

    /// <summary>
    /// A transform command's changes to <paramref name="entityIds"/>, <paramref name="kind"/> for each, with their fill
    /// for those <paramref name="fills"/> pointed at another style, and the style table when it made styles.
    /// </summary>
    public static CadDocumentChangeSet ResolveChanges(
        CadDocument document, IReadOnlyList<EntityId> entityIds, CadEntityChangeKind kind, CadGradientFillTransform? fills)
    {
        if (fills is null || fills._changes.Length == 0)
            return CadCommandGeometryChanges.Resolve(document, entityIds, kind);

        var retargeted = fills._changes.Select(change => change.EntityId).ToHashSet();
        const CadEntityChangeKind fill = CadEntityChangeKind.Fill | CadEntityChangeKind.Appearance;
        var changes = CadCommandGeometryChanges.Resolve(document, entityIds
            .Select(id => new CadEntityChange(id, retargeted.Contains(id) ? kind | fill : kind))
            .ToArray());
        return fills.CreatedStyles ? changes.WithTableChanges(CadDocumentTableChangeKind.Styles) : changes;
    }

    /// <summary>True when the transform made styles or hatch patterns, which its undo removes and its redo adds back.</summary>
    public bool CreatedStyles => _createdStyles.Length > 0 || _createdHatchPatterns.Length > 0;

    /// <summary>
    /// Reads, before their geometry changes, the frames of the entities whose gradient or hatch fill a transform can
    /// move: every linear gradient, every off-centre gradient, and every hatch fill. A centred radial gradient stays
    /// centred on its frame and the same share of it under any transform, so it is left as it is.
    /// </summary>
    public static CadGradientFillTransform Capture(CadDocument document, IEnumerable<EntityId> entityIds)
    {
        ArgumentNullException.ThrowIfNull(document);
        List<Captured>? captured = null;
        List<CapturedHatch>? capturedHatches = null;
        foreach (var id in entityIds)
        {
            var entity = document.GetEntity(id);
            if (entity.GetFillStyleId() is not { } styleId ||
                !document.TryGetStyle(styleId, out var style))
            {
                continue;
            }

            if (style is CadHatchFillStyle hatch)
            {
                (capturedHatches ??= []).Add(new CapturedHatch(id, hatch, CadFillFrame.Of(entity, hatch.Id)));
                continue;
            }

            if (style is not CadGradientFillStyle gradient ||
                gradient is { GradientKind: CadGradientKind.Radial, IsCentered: true } ||
                gradient.IsSolid)
            {
                continue;
            }

            (captured ??= []).Add(new Captured(
                id, gradient, CadGradientFillLayout.GetFrameBounds(entity), CadGradientFillLayout.GetFrameToOwner(entity)));
        }
        return new CadGradientFillTransform(captured, capturedHatches);
    }

    /// <summary>
    /// Once the captured entities' geometry has moved by <paramref name="transform"/> (a turn, uniform scale or
    /// mirror, as a point maps through <see cref="CadMatrixD.TransformPoint"/>), points each at the style that draws its
    /// gradient or hatch moved the same way. A redo points them at the same styles again, adding back those it made. A
    /// failure leaves every fill as it was.
    /// </summary>
    public void Apply(CadDocument document, CadMatrixD transform)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_applied)
        {
            foreach (var pattern in _createdHatchPatterns)
            {
                if (!document.HatchPatterns.ContainsKey(pattern.Id))
                    document.AddHatchPatternCore(pattern);
            }
            foreach (var style in _createdStyles)
            {
                if (!document.Styles.ContainsKey(style.Id))
                    document.AddStyleCore(style);
            }
            foreach (var change in _changes)
                document.GetEntity(change.EntityId).SetFillStyleId(change.After);
            return;
        }

        if (_captured is null && _capturedHatches is null)
        {
            _applied = true;
            return;
        }

        var styles = new StyleFinder(document);
        var hatches = _capturedHatches is null ? null : new HatchStyleFinder(document);
        var changes = new List<Retarget>();
        try
        {
            if (_captured is { } captured)
            {
                foreach (var item in captured)
                {
                    var entity = document.GetEntity(item.EntityId);
                    var styleId = styles.FindOrCreate(item.Gradient, Solve(item, entity, transform));
                    if (styleId == item.Gradient.Id)
                        continue;
                    entity.SetFillStyleId(styleId);
                    changes.Add(new Retarget(item.EntityId, item.Gradient.Id, styleId));
                }
            }

            if (_capturedHatches is { } capturedHatches && hatches is not null)
            {
                var linear = Linear(transform);
                var det = linear.M11 * linear.M22 - linear.M12 * linear.M21;
                var isMirrored = det < 0;
                var uniformScale = Math.Sqrt(Math.Abs(det));
                if (Math.Abs(uniformScale - 1.0) <= 1e-12)
                    uniformScale = 1.0;

                foreach (var item in capturedHatches)
                {
                    var entity = document.GetEntity(item.EntityId);
                    var styleId = SolveHatch(document, hatches, item, entity, transform, linear, isMirrored, uniformScale);
                    if (styleId is null || styleId.Value == item.Hatch.Id)
                        continue;
                    entity.SetFillStyleId(styleId.Value);
                    changes.Add(new Retarget(item.EntityId, item.Hatch.Id, styleId.Value));
                }
            }
        }
        catch
        {
            for (var i = changes.Count - 1; i >= 0; i--)
                document.GetEntity(changes[i].EntityId).SetFillStyleId(changes[i].Before);
            if (hatches is not null)
            {
                for (var i = hatches.CreatedStyles.Count - 1; i >= 0; i--)
                    document.RemoveStyleCore(hatches.CreatedStyles[i].Id);
                for (var i = hatches.CreatedPatterns.Count - 1; i >= 0; i--)
                    document.RemoveHatchPatternCore(hatches.CreatedPatterns[i].Id);
            }
            for (var i = styles.Created.Count - 1; i >= 0; i--)
                document.RemoveStyleCore(styles.Created[i].Id);
            throw;
        }

        _changes = changes.ToArray();
        _createdStyles = hatches is null
            ? styles.Created.Cast<CadStyle>().ToArray()
            : styles.Created.Cast<CadStyle>().Concat(hatches.CreatedStyles).ToArray();
        _createdHatchPatterns = hatches?.CreatedPatterns.ToArray() ?? [];
        _captured = null;
        _capturedHatches = null;
        _applied = true;
    }

    /// <summary>
    /// Points the entities back at their old styles and removes the styles and hatch patterns the transform made,
    /// unless something live uses them. Erased entities only wait for a redo, which adds them back first.
    /// </summary>
    public void Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        for (var i = _changes.Length - 1; i >= 0; i--)
            document.GetEntity(_changes[i].EntityId).SetFillStyleId(_changes[i].Before);

        if (_deferred is { } deferred && ReferenceEquals(deferred.Document, document))
        {
            deferred.Styles.AddRange(_createdStyles);
            deferred.Patterns.AddRange(_createdHatchPatterns);
            return;
        }
        RemoveUnused(document, _createdStyles, _createdHatchPatterns);
    }

    [ThreadStatic]
    private static DeferredCleanup? _deferred;

    /// <summary>
    /// Until the returned scope is disposed, undone transforms of <paramref name="document"/> on this thread leave the
    /// styles and patterns they made in place; the scope then removes those nothing uses, with one look at what is
    /// in use. A polar array undoes one transform per copy: each looking for itself read every entity of the drawing
    /// once per copy.
    /// </summary>
    internal static IDisposable DeferCleanup(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return _deferred = new DeferredCleanup(document, _deferred);
    }

    private sealed class DeferredCleanup(CadDocument document, DeferredCleanup? outer) : IDisposable
    {
        public CadDocument Document => document;
        public List<CadStyle> Styles { get; } = [];
        public List<CadHatchPatternDefinition> Patterns { get; } = [];

        public void Dispose()
        {
            if (!ReferenceEquals(_deferred, this))
                return;
            _deferred = outer;
            RemoveUnused(document, Styles, Patterns);
        }
    }

    // One pass over the document however many styles were made: asking per style scans every entity each time.
    private static void RemoveUnused(
        CadDocument document, IReadOnlyList<CadStyle> styles, IReadOnlyList<CadHatchPatternDefinition> patterns)
    {
        if (styles.Count > 0)
        {
            var used = document.GetLiveStyleIdsInUse();
            for (var i = styles.Count - 1; i >= 0; i--)
            {
                var styleId = styles[i].Id;
                if (!used.Contains(styleId) && document.Styles.ContainsKey(styleId))
                    document.RemoveStyleCore(styleId);
            }
        }
        if (patterns.Count > 0)
        {
            var patternsInUse = document.GetHatchPatternIdsInUse();
            for (var i = patterns.Count - 1; i >= 0; i--)
            {
                var patternId = patterns[i].Id;
                if (!patternsInUse.Contains(patternId) && document.HatchPatterns.ContainsKey(patternId))
                    document.RemoveHatchPatternCore(patternId);
            }
        }
    }

    /// <summary>
    /// The placement that draws <paramref name="item"/>'s gradient moved by <paramref name="transform"/> on the frame
    /// the moved <paramref name="entity"/> now has.
    /// </summary>
    internal static Placement Solve(Captured item, CadEntity entity, CadMatrixD transform)
    {
        var gradient = item.Gradient;
        var scale = CadGradientFillLayout.ClampScale(gradient.GradientScale);
        var frame = CadGradientFillLayout.GetFrameBounds(entity);
        var frameToOwner = CadGradientFillLayout.GetFrameToOwner(entity);
        var square = CadGradientFillLayout.GetUnitSquareTo(item.Frame);
        var newSquare = CadGradientFillLayout.GetUnitSquareTo(frame);
        var ownerToFrame = Linear(frameToOwner).TryInvert(out var inverse) ? inverse : CadMatrixD.Identity;
        // How the transform carries a direction of the old frame into the new one. Only directions are mapped here, so
        // shapes far from the origin lose no precision.
        var frameToFrame = Linear(item.FrameToOwner) * Linear(transform) * ownerToFrame;

        var origin = gradient.GradientOrigin;
        if (!gradient.IsCentered)
        {
            // The old centre is the old frame's centre plus the offset. The frame's centre moves to the new frame's
            // centre, except for a bounding box turned by an angle other than a quarter, whose shape's box moves on it.
            var oldCenter = CadGradientFillLayout.GetCenter(item.Frame, true, default);
            var newCenter = CadGradientFillLayout.GetCenter(frame, true, default);
            var shift = transform.TransformPoint(item.FrameToOwner.TransformPoint(oldCenter)) -
                        frameToOwner.TransformPoint(newCenter);
            var reach = Math.Max(1.0, Math.Max(Math.Abs(newCenter.X), Math.Abs(newCenter.Y)));
            if (Math.Abs(shift.X) <= 1e-12 * reach && Math.Abs(shift.Y) <= 1e-12 * reach)
                shift = CadVectorD.Zero;
            var offset = CadGradientFillLayout.ClampOrigin(gradient.GradientOrigin) - CadPointD.Origin;
            var moved = frameToFrame.TransformVector(offset) + ownerToFrame.TransformVector(shift);
            origin = CadGradientFillLayout.ClampOrigin(CleanOffset(moved));
        }

        if (gradient.GradientKind != CadGradientKind.Linear)
            return new Placement(gradient.GradientAngle, scale, origin, gradient.IsCentered);

        // The old gradient space mapped into the new frame's unit square, without its translation. A linear gradient is
        // a function of one direction: the colour at u is (u - centre) . d + 0.5, d at the gradient angle. Carried by
        // the map, it becomes (v - centre') . (M^-1 d), a gradient whose direction is that of M^-1 d (a column) and
        // whose stops spread over 1 / |M^-1 d| of the new frame. A turn or mirror of a frame that moves with its shape
        // keeps the angle's relation and the scale; a bounding box turned by an odd angle gets both solved.
        var map = CadMatrixD.CreateScale(square.M11 * scale, square.M22 * scale) * frameToFrame *
                  CadMatrixD.CreateScale(1.0 / newSquare.M11, 1.0 / newSquare.M22);
        if (!map.TryInvert(out var unmap))
            return new Placement(gradient.GradientAngle, scale, origin, gradient.IsCentered);
        var angle = double.IsFinite(gradient.GradientAngle) ? gradient.GradientAngle : 0.0;
        var (dx, dy) = (Math.Cos(angle), Math.Sin(angle));
        var normalX = unmap.M11 * dx + unmap.M12 * dy;
        var normalY = unmap.M21 * dx + unmap.M22 * dy;
        var length = Math.Sqrt(normalX * normalX + normalY * normalY);
        if (!(length > 0) || !double.IsFinite(length))
            return new Placement(gradient.GradientAngle, scale, origin, gradient.IsCentered);
        var newScale = Math.Abs(scale * length - 1.0) <= Tolerance ? scale : CadGradientFillLayout.ClampScale(1.0 / length);
        var isCentered = gradient.IsCentered;
        if (isCentered)
        {
            var oldCenter = CadGradientFillLayout.GetCenter(item.Frame, true, default);
            var newCenter = CadGradientFillLayout.GetCenter(frame, true, default);
            var shift = transform.TransformPoint(item.FrameToOwner.TransformPoint(oldCenter)) -
                        frameToOwner.TransformPoint(newCenter);
            var shiftFrame = ownerToFrame.TransformVector(shift);
            var bandShift = (shiftFrame.X / newSquare.M11) * normalX + (shiftFrame.Y / newSquare.M22) * normalY;
            if (Math.Abs(bandShift) > Tolerance)
            {
                isCentered = false;
                origin = CadGradientFillLayout.ClampOrigin(CleanOffset(shiftFrame));
            }
        }
        return new Placement(NormalizeRadians(Math.Atan2(normalY, normalX)), newScale, origin, isCentered);
    }

    private static StyleId? SolveHatch(
        CadDocument document,
        HatchStyleFinder hatches,
        CapturedHatch item,
        CadEntity entity,
        CadMatrixD transform,
        CadMatrixD linear,
        bool isMirrored,
        double uniformScale)
    {
        var hatch = item.Hatch;
        var after = CadFillFrame.Of(entity, hatch.Id);
        var dirBefore = CadFillFrame.Rotate(
            new CadVectorD(Math.Cos(hatch.HatchAngle), Math.Sin(hatch.HatchAngle)),
            item.Before.RotationRadians);
        var dirAfter = CadFillFrame.Rotate(linear.TransformVector(dirBefore), -after.RotationRadians);
        var angle = Math.Atan2(dirAfter.Y, dirAfter.X);
        var patternId = hatch.PatternId;
        if (isMirrored)
        {
            if (!document.TryGetHatchPattern(patternId, out var pattern) || pattern is null)
                return null;
            if (ExplodeBlockAppearance.TryGetMirrorTurn(pattern.Lines, out var turn))
                angle += turn;
            else
                patternId = hatches.FindOrCreateMirroredPattern(pattern);
        }

        var anchor = transform.TransformPoint(item.Before.ToWorld(new CadPointD(
            item.Before.Bounds.MinX + hatch.HatchOrigin.X,
            item.Before.Bounds.MaxY + hatch.HatchOrigin.Y)));
        var anchorInFrame = after.ToFrame(anchor);
        var rawOrigin = new CadVectorD(anchorInFrame.X - after.Bounds.MinX, anchorInFrame.Y - after.Bounds.MaxY);
        var reach = Math.Max(1.0, Math.Max(
            Math.Max(Math.Abs(anchorInFrame.X), Math.Abs(anchorInFrame.Y)),
            Math.Max(Math.Abs(after.Bounds.MinX), Math.Abs(after.Bounds.MaxY))));
        var origin = new CadPointD(
            Math.Abs(rawOrigin.X) <= 1e-12 * reach ? 0.0 : rawOrigin.X,
            Math.Abs(rawOrigin.Y) <= 1e-12 * reach ? 0.0 : rawOrigin.Y);
        var scale = hatch.HatchScale * uniformScale;
        if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y))
            return null;
        angle = NormalizeRadians(angle);
        return hatches.FindOrCreate(hatch, patternId, scale, angle, origin);
    }

    private static CadMatrixD Linear(CadMatrixD matrix) => new(matrix.M11, matrix.M12, matrix.M21, matrix.M22, 0, 0);

    // Rounding of the turn leaves parts like 1e-15 where there are none.
    private static CadPointD CleanOffset(CadVectorD offset)
    {
        var reach = Math.Max(1.0, Math.Max(Math.Abs(offset.X), Math.Abs(offset.Y)));
        return new CadPointD(
            Math.Abs(offset.X) <= 1e-12 * reach ? 0.0 : offset.X,
            Math.Abs(offset.Y) <= 1e-12 * reach ? 0.0 : offset.Y);
    }

    private static bool Near(double first, double second) =>
        Math.Abs(first - second) <= Tolerance * Math.Max(1, Math.Max(Math.Abs(first), Math.Abs(second)));

    private static bool NearAngle(double first, double second) =>
        Math.Abs(Math.IEEERemainder(first - second, Math.PI * 2)) <= Tolerance;

    private static double NormalizeRadians(double angle)
    {
        var normalized = angle % (Math.PI * 2);
        if (normalized < 0)
            normalized += Math.PI * 2;
        return normalized >= Math.PI * 2 - Tolerance || normalized <= Tolerance ? 0.0 : normalized;
    }

    internal readonly record struct Captured(EntityId EntityId, CadGradientFillStyle Gradient, CadRectD Frame, CadMatrixD FrameToOwner);

    private readonly record struct CapturedHatch(EntityId EntityId, CadHatchFillStyle Hatch, CadFillFrame Before);

    /// <summary>Where a gradient lies on its frame; the angle only matters to a linear gradient, the origin only off centre.</summary>
    internal readonly record struct Placement(double Angle, double Scale, CadPointD Origin, bool IsCentered);

    private readonly record struct Retarget(EntityId EntityId, StyleId Before, StyleId After);

    /// <summary>
    /// Finds the gradient style equal to a placement, or makes it. Equal means the same kind, stops and centring and
    /// values within 1e-9 (relative), as EXPLODE matches them; the source style wins, then the oldest. Styles are
    /// indexed once by one value (the centre offset's x, or a centred gradient's angle), so moving thousands of shapes
    /// that each need their own placement does not compare every pair, and names are made from a set.
    /// </summary>
    private sealed class StyleFinder(CadDocument document)
    {
        // Keyed by both coordinates of an off-centre origin: shapes turned together often differ in one of them only.
        private Dictionary<(CadGradientKind Kind, bool IsCentered, long Cell, long Second), List<CadGradientFillStyle>>? _cells;
        private HashSet<string>? _names;
        private readonly Dictionary<string, int> _nextSuffix = new(StringComparer.OrdinalIgnoreCase);

        public List<CadGradientFillStyle> Created { get; } = [];

        public StyleId FindOrCreate(CadGradientFillStyle source, Placement placement)
        {
            if (Matches(source, placement, CadGradientFillLayout.ClampScale(source.GradientScale),
                    CadGradientFillLayout.ClampOrigin(source.GradientOrigin)))
            {
                return source.Id;
            }

            _cells ??= IndexStyles();
            var (value, second) = KeyValues(placement.IsCentered, placement.Angle, placement.Origin);
            CadGradientFillStyle? found = null;
            var keys =
                from cell in Cells(value)
                from secondCell in Cells(second)
                select (source.GradientKind, placement.IsCentered, cell, secondCell);
            foreach (var key in keys)
            {
                if (!_cells.TryGetValue(key, out var candidates))
                    continue;
                foreach (var candidate in candidates)
                {
                    if ((found is null || candidate.Id.Value < found.Id.Value) &&
                        document.Styles.ContainsKey(candidate.Id) &&
                        candidate.Stops.SequenceEqual(source.Stops) &&
                        Matches(candidate, placement, candidate.GradientScale, candidate.GradientOrigin))
                    {
                        found = candidate;
                    }
                }
            }
            if (found is not null)
                return found.Id;

            var styleId = document.CreateGradientFillStyle(
                UniqueName(source.Name),
                source.GradientKind,
                source.Stops,
                placement.Angle,
                placement.Scale,
                placement.Origin,
                placement.IsCentered);
            var created = (CadGradientFillStyle)document.Styles[styleId];
            Created.Add(created);
            Add(created);
            return styleId;
        }

        // The kind and stops are the source's: the cells hold one kind, and the stops are compared by the caller.
        private static bool Matches(CadGradientFillStyle candidate, Placement placement, double scale, CadPointD origin) =>
            candidate.IsCentered == placement.IsCentered &&
            Near(scale, placement.Scale) &&
            NearAngle(candidate.GradientAngle, placement.Angle) &&
            (placement.IsCentered || Near(origin.X, placement.Origin.X) && Near(origin.Y, placement.Origin.Y));

        private Dictionary<(CadGradientKind, bool, long, long), List<CadGradientFillStyle>> IndexStyles()
        {
            _cells = [];
            foreach (var style in document.Styles.Values)
            {
                if (style is CadGradientFillStyle gradient)
                    Add(gradient);
            }
            return _cells;
        }

        private void Add(CadGradientFillStyle style)
        {
            var (value, second) = KeyValues(style.IsCentered, style.GradientAngle, style.GradientOrigin);
            var key = (style.GradientKind, style.IsCentered, Cell(value), Cell(second));
            if (!_cells!.TryGetValue(key, out var list))
                _cells[key] = list = [];
            list.Add(style);
        }

        private static (double Value, double Second) KeyValues(bool isCentered, double angle, CadPointD origin)
        {
            if (isCentered)
                return (NormalizeRadians(double.IsFinite(angle) ? angle : 0.0), 0.0);
            var clamped = CadGradientFillLayout.ClampOrigin(origin);
            return (clamped.X, clamped.Y);
        }

        // The cells a value within the tolerance of this one can be filed under.
        private static long[] Cells(double value)
        {
            var reach = 2 * Tolerance * Math.Max(1, Math.Abs(value));
            var low = Cell(value - reach);
            var high = Cell(value + reach);
            return low == high ? [low] : [low, high];
        }

        private static long Cell(double value) => (long)Math.Floor(value / CellSize);

        private string UniqueName(string baseName)
        {
            baseName = string.IsNullOrWhiteSpace(baseName) ? "Gradient" : baseName.Trim();
            _names ??= new HashSet<string>(document.Styles.Values.Select(style => style.Name), StringComparer.OrdinalIgnoreCase);
            var name = baseName;
            if (_names.Contains(name))
            {
                var suffix = _nextSuffix.GetValueOrDefault(baseName, 2);
                while (_names.Contains(name = $"{baseName} {suffix}"))
                    suffix++;
                _nextSuffix[baseName] = suffix + 1;
            }
            _names.Add(name);
            return name;
        }
    }

    private sealed class HatchStyleFinder(CadDocument document)
    {
        // The origin is part of the key: frames rotated or mirrored together share their angle and differ in their origin
        // (often in one coordinate only), and with the angle alone each new style was compared with every one made
        // before it.
        private Dictionary<(HatchPatternId Pattern, CadColor Color, bool IsAnnotative, long AngleCell, long OriginX, long OriginY), List<CadHatchFillStyle>>? _cells;
        private readonly Dictionary<HatchPatternId, HatchPatternId> _mirroredPatterns = [];
        private HashSet<string>? _styleNames;
        private HashSet<string>? _patternNames;
        private readonly Dictionary<string, int> _nextStyleSuffix = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _nextPatternSuffix = new(StringComparer.OrdinalIgnoreCase);

        public List<CadHatchFillStyle> CreatedStyles { get; } = [];
        public List<CadHatchPatternDefinition> CreatedPatterns { get; } = [];

        public HatchPatternId FindOrCreateMirroredPattern(CadHatchPatternDefinition pattern)
        {
            if (_mirroredPatterns.TryGetValue(pattern.Id, out var cached) && document.HatchPatterns.ContainsKey(cached))
                return cached;

            var lines = ExplodeBlockAppearance.ReflectPatternLines(pattern);
            var existing = document.HatchPatterns.Values
                .Where(candidate => candidate.Lines.SequenceEqual(lines))
                .MinBy(candidate => candidate.Id.Value);
            if (existing is not null)
                return _mirroredPatterns[pattern.Id] = existing.Id;

            var name = UniqueName($"{pattern.Name} mirrored", ref _patternNames, _nextPatternSuffix,
                () => document.HatchPatterns.Values.Select(p => p.Name));
            var patternId = document.CreateHatchPattern(name, lines, pattern.Description);
            CreatedPatterns.Add(document.GetHatchPattern(patternId));
            return _mirroredPatterns[pattern.Id] = patternId;
        }

        public StyleId FindOrCreate(CadHatchFillStyle source, HatchPatternId patternId, double scale, double angle, CadPointD origin)
        {
            if (Matches(source, patternId, source.ForegroundColor, source.IsAnnotative, scale, angle, origin))
                return source.Id;

            _cells ??= IndexStyles();
            var reach = 2 * Tolerance;
            CadHatchFillStyle? found = null;
            var angleCells = new[]
            {
                Cell(NormalizeRadians(angle - reach)),
                Cell(angle),
                Cell(NormalizeRadians(angle + reach))
            }.Distinct().ToArray();
            var keys =
                from angleCell in angleCells
                from xCell in OriginCells(origin.X)
                from yCell in OriginCells(origin.Y)
                select (patternId, source.ForegroundColor, source.IsAnnotative, angleCell, xCell, yCell);
            foreach (var key in keys)
            {
                if (!_cells.TryGetValue(key, out var candidates))
                    continue;
                foreach (var candidate in candidates)
                {
                    if ((found is null || candidate.Id.Value < found.Id.Value) &&
                        document.Styles.ContainsKey(candidate.Id) &&
                        Matches(candidate, patternId, source.ForegroundColor, source.IsAnnotative, scale, angle, origin))
                    {
                        found = candidate;
                    }
                }
            }
            if (found is not null)
                return found.Id;

            var styleId = document.CreateHatchFillStyle(
                UniqueName(string.IsNullOrWhiteSpace(source.Name) ? "Hatch" : source.Name.Trim(),
                    ref _styleNames, _nextStyleSuffix, () => document.Styles.Values.Select(s => s.Name)),
                patternId,
                source.ForegroundColor,
                scale,
                angle,
                origin,
                source.IsAnnotative);
            var created = (CadHatchFillStyle)document.Styles[styleId];
            CreatedStyles.Add(created);
            Add(created);
            return styleId;
        }

        private static bool Matches(
            CadHatchFillStyle candidate,
            HatchPatternId patternId,
            CadColor color,
            bool isAnnotative,
            double scale,
            double angle,
            CadPointD origin) =>
            candidate.PatternId == patternId &&
            candidate.ForegroundColor == color &&
            candidate.IsAnnotative == isAnnotative &&
            Near(candidate.HatchScale, scale) &&
            NearAngle(candidate.HatchAngle, angle) &&
            Near(candidate.HatchOrigin.X, origin.X) &&
            Near(candidate.HatchOrigin.Y, origin.Y);

        private Dictionary<(HatchPatternId, CadColor, bool, long, long, long), List<CadHatchFillStyle>> IndexStyles()
        {
            _cells = [];
            foreach (var style in document.Styles.Values)
            {
                if (style is CadHatchFillStyle hatch)
                    Add(hatch);
            }
            return _cells;
        }

        private void Add(CadHatchFillStyle style)
        {
            var angle = NormalizeRadians(double.IsFinite(style.HatchAngle) ? style.HatchAngle : 0.0);
            var key = (style.PatternId, style.ForegroundColor, style.IsAnnotative, Cell(angle),
                Cell(OriginKey(style.HatchOrigin.X)), Cell(OriginKey(style.HatchOrigin.Y)));
            if (!_cells!.TryGetValue(key, out var list))
                _cells[key] = list = [];
            list.Add(style);
        }

        private static double OriginKey(double coordinate) => double.IsFinite(coordinate) ? coordinate : 0.0;

        // The cells a coordinate within the tolerance of this one can be filed under.
        private static long[] OriginCells(double coordinate)
        {
            var key = OriginKey(coordinate);
            var reach = 2 * Tolerance * Math.Max(1, Math.Abs(key));
            var low = Cell(key - reach);
            var high = Cell(key + reach);
            return low == high ? [low] : [low, high];
        }

        private static long Cell(double value) => (long)Math.Floor(value / CellSize);

        private static string UniqueName(
            string baseName,
            ref HashSet<string>? names,
            Dictionary<string, int> nextSuffix,
            Func<IEnumerable<string>> existingNames)
        {
            names ??= new HashSet<string>(existingNames(), StringComparer.OrdinalIgnoreCase);
            var name = baseName;
            if (names.Contains(name))
            {
                var suffix = nextSuffix.GetValueOrDefault(baseName, 2);
                while (names.Contains(name = $"{baseName} {suffix}"))
                    suffix++;
                nextSuffix[baseName] = suffix + 1;
            }
            names.Add(name);
            return name;
        }
    }
}
