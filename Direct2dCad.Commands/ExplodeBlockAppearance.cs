using System.Globalization;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

/// <summary>
/// Where a block reference puts a point of its definition: rotate(scale(p - base)) + position, as the screen renderer
/// draws it (Direct2DBlockReferenceRenderer.CreateWorldTransform). Holds the scale and turn explode applies, which
/// skips a scale within 1e-9 of 1 and a turn within 1e-12 of 0.
/// </summary>
internal readonly record struct CadBlockPlacement(
    CadPointD BasePoint,
    CadPointD Position,
    double RotationRadians,
    double ScaleX,
    double ScaleY)
{
    public static CadBlockPlacement Of(CadBlockDefinition definition, CadBlockReference reference)
    {
        var scale = Math.Abs(reference.ScaleX);
        if (Math.Abs(scale - 1.0) <= 1e-9)
            scale = 1.0;
        var rotation = Math.Abs(reference.RotationRadians) > 1e-12 ? reference.RotationRadians : 0.0;
        return new CadBlockPlacement(
            definition.BasePoint,
            reference.Position,
            rotation,
            reference.ScaleX < 0 ? -scale : scale,
            reference.ScaleY < 0 ? -scale : scale);
    }

    public bool IsMirrored => (ScaleX < 0) != (ScaleY < 0);

    public double UniformScale => Math.Abs(ScaleX);

    /// <summary>True when the reference only moves its content, which carries every fill along unchanged.</summary>
    public bool OnlyMoves => RotationRadians == 0 && ScaleX == 1 && ScaleY == 1;

    /// <summary>
    /// True when the reference moves its content and scales it by no more than rounding noise (a float32 DXF scale of
    /// 0.99999994), so a fill laid out on the child's own frame, which the geometry scale carries, is off by less
    /// than <paramref name="scaleTolerance"/> of the child's size if it keeps its style.
    /// </summary>
    public bool OnlyMovesWithin(double scaleTolerance) =>
        RotationRadians == 0 && ScaleX > 0 && ScaleY > 0 &&
        Math.Abs(UniformScale - 1.0) <= scaleTolerance * Math.Max(1.0, UniformScale);

    public CadVectorD MapVector(CadVectorD vector)
    {
        var x = vector.X * ScaleX;
        var y = vector.Y * ScaleY;
        var cosine = Math.Cos(RotationRadians);
        var sine = Math.Sin(RotationRadians);
        return new CadVectorD(x * cosine - y * sine, x * sine + y * cosine);
    }

    public CadPointD MapPoint(CadPointD point) => Position + MapVector(point - BasePoint);
}

/// <summary>
/// The frame a fill is drawn in: the entity's own turn about a centre, and the unturned bounds whose top-left corner
/// anchors a hatch (Direct2DEntityRenderer.TryGetGeometryRotation, Direct2DHatchRenderer.ResolveOrigin).
/// </summary>
internal readonly record struct CadFillFrame(StyleId FillStyleId, double RotationRadians, CadPointD Center, CadRectD Bounds)
{
    public static CadFillFrame Of(CadEntity entity, StyleId fillStyleId) => entity switch
    {
        CadEllipse ellipse => new(fillStyleId, ellipse.RotationRadians, ellipse.Center,
            CadRectD.FromCenter(ellipse.Center, ellipse.RadiusX * 2, ellipse.RadiusY * 2)),
        CadRectangle rectangle => new(fillStyleId, rectangle.RotationRadians, rectangle.FrameBounds.Center, rectangle.FrameBounds),
        CadCircle circle => new(fillStyleId, 0, circle.Center, CadRectD.FromCenter(circle.Center, circle.Radius * 2, circle.Radius * 2)),
        _ => new(fillStyleId, 0, entity.Bounds.Center, entity.Bounds)
    };

    public CadPointD ToWorld(CadPointD framePoint) => RotateAbout(framePoint, Center, RotationRadians);

    public CadPointD ToFrame(CadPointD worldPoint) => RotateAbout(worldPoint, Center, -RotationRadians);

    private static CadPointD RotateAbout(CadPointD point, CadPointD center, double angle) =>
        angle == 0 ? point : center + Rotate(point - center, angle);

    internal static CadVectorD Rotate(CadVectorD vector, double angle)
    {
        var cosine = Math.Cos(angle);
        var sine = Math.Sin(angle);
        return new CadVectorD(vector.X * cosine - vector.Y * sine, vector.X * sine + vector.Y * cosine);
    }
}

/// <summary>
/// Gives the entities exploded out of a block reference the look the block drew them with: the colour the screen
/// renderer gave them through the reference (Direct2DBlockReferenceStyleResolver: ByBlock, and ByLayer on layer 0),
/// line-type dashes scaled with the reference, and fills turned, scaled and mirrored with it. Styles, line types and
/// hatch patterns it has to add are recorded, so the command removes them on undo and adds the same instances back on
/// redo.
/// <para>
/// One instance serves a whole EXPLODE, which can add a line type and a style for every distinct reference scale:
/// the styles and line types it looks equal ones up in, and their names, are indexed once (and kept up to date as it
/// adds to them) instead of scanned for each new one, which grew with the square of the count (5,000 references at
/// distinct scales took 19 s).
/// </para>
/// </summary>
internal sealed class ExplodeBlockAppearance(
    CadDocument document,
    List<CadStyle> createdStyles,
    List<CadHatchPatternDefinition> createdHatchPatterns,
    List<CadLineTypeDefinition> createdLineTypes)
{
    private const double Tolerance = 1e-9;
    // As the uniform-scale check of ExplodeEntitiesCommand: a scale this close to 1 is rounding noise (a float32 DXF
    // scale such as 0.99999994), which must not detach a child from its line type.
    private const double ScaleTolerance = 1e-6;
    private readonly Dictionary<HatchPatternId, HatchPatternId> _mirroredPatterns = [];
    private readonly Dictionary<(LineTypeId LineType, double Scale), LineTypeId> _scaledLineTypes = [];
    private readonly Dictionary<string, int> _styleNameSuffixes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lineTypeNameSuffixes = new(StringComparer.OrdinalIgnoreCase);
    private StyleTables? _styleTables;
    private LineTypeTables? _lineTypeTables;

    /// <summary>
    /// What the renderer hands the children of <paramref name="reference"/>, and what the block it sits in hands the
    /// exploded children in its place: nothing in model or paper space, else whatever the reference that draws that
    /// block gives. A block is shown through its references; the block editor's own view of ByBlock children is only
    /// a placeholder colour, as in other CAD programs.
    /// </summary>
    public (BlockStyle Reference, BlockStyle? Owner) ResolveStyles(CadBlockReference reference)
    {
        BlockStyle? owner = document.TryGetBlock(reference.OwnerBlockId, out var block) && block is { IsSystem: false }
            ? BlockStyle.Outer
            : null;
        return (ResolveBlockStyle(reference, owner), owner);
    }

    /// <summary>
    /// The colour the block drew the child in and the style it drew it with, read before it moves or changes layer. A
    /// layer-0 child without a style of its own was drawn with the default style of the layer the block handed on
    /// (Direct2DBlockReferenceStyleResolver.ResolveChildStroke); inside another block that layer is only known when
    /// the outer block is drawn, and the child keeps layer 0's there.
    /// </summary>
    public DrawnAppearance CaptureColor(CadEntity child, BlockStyle referenceStyle)
    {
        var takesBlockLayerStroke = child.LayerId.Equals(LayerId.Default) && child.GetGraphicStyleId() is null;
        return new DrawnAppearance(
            Drawn(child, child.ColorSource, referenceStyle),
            takesBlockLayerStroke && referenceStyle.EffectiveLayer is { } effectiveLayer
                ? GraphicStyle(document.TryGetLayer(effectiveLayer, out var layer) ? layer?.DefaultGraphicStyleId : null)
                : ResolveDrawnGraphicStyle(child),
            takesBlockLayerStroke && referenceStyle.EffectiveLayer is null);
    }

    /// <summary>
    /// Gives the exploded child the stroke the block drew it with, now that it sits where the reference was
    /// (<paramref name="owner"/>), maybe on the reference's layer, and is scaled by <paramref name="scale"/>.
    /// <para>
    /// Colour: a ByLayer or explicit child keeps its source, as the layer it moves to is the one the block gave it.
    /// A ByBlock child (and a ByBlock nested reference, whose colour its own ByBlock children take) stays ByBlock when
    /// that gives the same colour, which only happens inside another block; else it becomes ByLayer when its layer
    /// gives that colour, else explicit with its drawn weight and line type. Inside another block one case has no
    /// exact form: a ByBlock child on a layer other than 0 of a layer-0 reference that is not explicitly coloured
    /// takes the colour of the layer of whatever references the outer block. It stays ByBlock, which is exact
    /// whenever that outer reference is not explicitly coloured either.
    /// </para>
    /// <para>
    /// Line type: dashes are drawing lengths. The renderer draws a block child's dashes in the definition's units and
    /// the reference scales them with its geometry (Direct2DBlockStrokeTransform, Direct2DStyleResourceCache
    /// .GetLineTypeStrokeStyle), as print and SVG/PDF export do, while line weights stay as they are. There is no
    /// line type scale, so the child's line type is replaced by one with its dashes multiplied by the scale (an
    /// existing equal line type, else a new "Name x2") in a copy of its graphic style; its colour and weight sources
    /// stay, so a ByLayer colour still follows the layer. The scale is taken to 6 significant digits, so nearly equal
    /// scales share one line type and its name stays short, and one within about 1e-6 of 1 keeps the line type, as
    /// does one whose dashes would not be finite. Only the kinds the screen dashes are changed
    /// (Direct2DResourceCache.UsesStrokeStyle: not text). Explode refuses non-uniform scales, which the renderer
    /// draws with dashes stretched differently along each axis (a Direct2D pen in world space is stretched by the
    /// transform) and no line type can express. Under a mirror the absolute scale applies; MIRROR keeps where an
    /// open curve starts, so its dashes start where the block drew them. Nested references keep their line type:
    /// their own scale takes on the reference's and scales their children's dashes.
    /// </para>
    /// <para>
    /// A layer-0 child without a style of its own inside a layer-0 reference that sits in another block takes the
    /// line type (and colour) of the layer of whatever references that outer block. It keeps having no style: a
    /// scaled copy of layer 0's default style would tie it to layer 0's colour and line type instead. Its dashes are
    /// then no longer scaled by the exploded reference, as no line type is known there to scale.
    /// </para>
    /// </summary>
    public void ResolveStroke(CadEntity child, DrawnAppearance drawn, BlockStyle? owner, double scale)
    {
        if (!ResolveColor(child, drawn, owner, scale) && !drawn.TakesOuterLayerStroke)
            ScaleLineType(child, scale);
    }

    // True when it gave the child a style, with its line type already scaled.
    private bool ResolveColor(CadEntity child, DrawnAppearance drawn, BlockStyle? owner, double scale)
    {
        if (Drawn(child, child.ColorSource, owner) == drawn.Color)
            return false;

        if (child.ColorSource == CadColorSource.ByBlock)
        {
            if (owner is not null && Drawn(child, CadColorSource.ByBlock, owner) == drawn.Color)
                return false;
            if (Drawn(child, CadColorSource.ByLayer, owner) == drawn.Color)
            {
                child.SetColorSource(CadColorSource.ByLayer);
                return false;
            }
        }

        if (drawn.Color.Origin != ColorOrigin.Fixed)
        {
            child.SetColorSource(CadColorSource.ByBlock);
            return false;
        }

        if (child is not ICadGraphicStyledEntity)
        {
            child.SetColorSource(CadColorSource.ByLayer);
            return false;
        }

        // Only the colour came from the reference: the weight and line type stay those the child was drawn with.
        var color = drawn.Color.Color;
        child.SetGraphicStyleId(FindOrCreateGraphicStyle(
            color,
            drawn.Style?.LineWeight ?? CadLineWeight.ByLayer,
            ScaleLineType(child, drawn.Style?.LineTypeId ?? LineTypeId.Continuous, scale),
            drawn.Style,
            $"Entity stroke {color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}"));
        child.SetColorSource(CadColorSource.Explicit);
        return true;
    }

    private void ScaleLineType(CadEntity child, double scale)
    {
        if (DashScale(scale) is not { } dashScale || !IsDashedOnScreen(child) || ResolveDrawnGraphicStyle(child) is not { } style)
            return;
        var lineType = ScaleLineType(style.LineTypeId, dashScale);
        if (lineType != style.LineTypeId)
        {
            child.SetGraphicStyleId(FindOrCreateGraphicStyle(
                style.StrokeColor,
                style.LineWeight,
                lineType,
                style,
                $"{style.Name} x{FormatScale(dashScale)}"));
        }
    }

    private LineTypeId ScaleLineType(CadEntity child, LineTypeId lineTypeId, double scale) =>
        DashScale(scale) is { } dashScale && IsDashedOnScreen(child) ? ScaleLineType(lineTypeId, dashScale) : lineTypeId;

    private LineTypeId ScaleLineType(LineTypeId lineTypeId, double dashScale) =>
        document.LineTypes.TryGetValue(lineTypeId, out var lineType) && !lineType.IsContinuous
            ? GetScaledLineType(lineType, dashScale)
            : lineTypeId;

    /// <summary>
    /// The factor dashes are multiplied by, taken to 6 significant digits so nearly equal scales share a line type,
    /// or null to keep the line type: a scale within <see cref="ScaleTolerance"/> of 1 (relative, as the
    /// uniform-scale check), or that rounds to 1.
    /// </summary>
    private static double? DashScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0 || Math.Abs(scale - 1.0) <= ScaleTolerance * Math.Max(1.0, scale))
            return null;
        var snapped = double.Parse(FormatScale(scale), NumberStyles.Float, CultureInfo.InvariantCulture);
        return snapped == 1.0 || !double.IsFinite(snapped) || snapped <= 0 ? null : snapped;
    }

    // Direct2DResourceCache.UsesStrokeStyle: the kinds the screen strokes with a line type's dashes. Text is drawn
    // solid, and a nested reference's own scale already scales its children's dashes.
    private static bool IsDashedOnScreen(CadEntity entity) =>
        entity is CadLine or CadCircle or CadEllipse or CadEllipseArc or CadRectangle or CadArc or CadPolyline or
            CadSpline or CadCompositePath or CadRegion or CadShapeText;

    /// <summary>
    /// Where the child's hatch, linear gradient or off-centre gradient is anchored before the reference's transform
    /// moves it.
    /// </summary>
    public CadFillFrame? CaptureFill(CadEntity child)
    {
        if (child.GetFillStyleId() is not { } fillStyleId ||
            !document.TryGetStyle(fillStyleId, out var style) ||
            style is not (CadHatchFillStyle
                or CadGradientFillStyle { IsSolid: false, GradientKind: CadGradientKind.Linear }
                or CadGradientFillStyle { IsSolid: false, IsCentered: false }))
        {
            return null;
        }

        return CadFillFrame.Of(child, fillStyleId);
    }

    /// <summary>
    /// The block drew the child's fill under its transform: turned, scaled and, on one axis, mirrored. Gives the
    /// exploded child a fill style (an existing equal one, or a new one) that draws the same in world space.
    /// </summary>
    public void TransformFill(CadEntity child, CadFillFrame before, CadBlockPlacement placement)
    {
        // A scale within rounding noise of 1 keeps the fill, as it keeps the line type, rather than making a copy of
        // its style that differs in the seventh digit.
        if (placement.OnlyMoves || placement.OnlyMovesWithin(ScaleTolerance) || !document.TryGetStyle(before.FillStyleId, out var style))
            return;

        var after = CadFillFrame.Of(child, before.FillStyleId);
        // A direction of the old fill frame, carried through the reference into the exploded child's fill frame.
        CadVectorD Carry(double angle) => CadFillFrame.Rotate(
            placement.MapVector(CadFillFrame.Rotate(new CadVectorD(Math.Cos(angle), Math.Sin(angle)), before.RotationRadians)),
            -after.RotationRadians);

        var replacement = style switch
        {
            CadHatchFillStyle hatch => TransformHatch(hatch, Carry(hatch.HatchAngle), before, after, placement),
            CadGradientFillStyle { GradientKind: CadGradientKind.Linear } linear => TransformLinearGradient(linear, before, after, placement),
            CadGradientFillStyle gradient => TransformGradient(gradient, Carry(gradient.GradientAngle), before, after, placement),
            _ => null
        };
        if (replacement is { } styleId && styleId != before.FillStyleId)
            child.SetFillStyleId(styleId);
    }

    private StyleId? TransformHatch(
        CadHatchFillStyle hatch,
        CadVectorD direction,
        CadFillFrame before,
        CadFillFrame after,
        CadBlockPlacement placement)
    {
        var angle = Math.Atan2(direction.Y, direction.X);
        var patternId = hatch.PatternId;
        if (placement.IsMirrored)
        {
            // A mirror is a turn plus a reflection of the pattern itself. Solid line families that the reflection
            // only turns (single families, grids, cross hatches through the origin) keep their pattern.
            if (!document.TryGetHatchPattern(patternId, out var pattern) || pattern is null)
                return null;
            if (TryGetMirrorTurn(pattern.Lines, out var turn))
                angle += turn;
            else
                patternId = GetMirroredPattern(pattern);
        }

        // The pattern starts at the fill frame's top-left bounds corner plus the style's origin; that point moves
        // with the reference and is measured again from the exploded child's own corner.
        var anchor = placement.MapPoint(before.ToWorld(new CadPointD(
            before.Bounds.MinX + hatch.HatchOrigin.X,
            before.Bounds.MaxY + hatch.HatchOrigin.Y)));
        var anchorInFrame = after.ToFrame(anchor);
        var origin = new CadPointD(anchorInFrame.X - after.Bounds.MinX, anchorInFrame.Y - after.Bounds.MaxY);
        var scale = hatch.HatchScale * placement.UniformScale;
        if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y))
            return null;
        angle = NormalizeRadians(angle);

        bool Matches(CadHatchFillStyle candidate) =>
            candidate.PatternId == patternId &&
            candidate.ForegroundColor == hatch.ForegroundColor &&
            candidate.IsAnnotative == hatch.IsAnnotative &&
            Near(candidate.HatchScale, scale) &&
            NearAngle(candidate.HatchAngle, angle) &&
            Near(candidate.HatchOrigin.X, origin.X) &&
            Near(candidate.HatchOrigin.Y, origin.Y);

        if (Matches(hatch))
            return hatch.Id;
        if (GetStyleTables().Hatches.TryGetValue(HatchKey.Of(patternId, hatch.ForegroundColor, hatch.IsAnnotative, scale, angle), out var similar) &&
            similar.Where(Matches).MinBy(candidate => candidate.Id.Value) is { } existing)
        {
            return existing.Id;
        }

        return Track(document.CreateHatchFillStyle(
            UniqueStyleName(hatch.Name),
            patternId,
            hatch.ForegroundColor,
            scale,
            angle,
            origin,
            hatch.IsAnnotative));
    }

    private StyleId? TransformGradient(
        CadGradientFillStyle gradient,
        CadVectorD direction,
        CadFillFrame before,
        CadFillFrame after,
        CadBlockPlacement placement)
    {
        // An off-centre gradient's centre is the fill frame's centre plus GradientOrigin (CadGradientFillLayout); that
        // point moves with the reference and is measured again from the exploded child's own frame centre.
        var origin = gradient.IsCentered
            ? CadGradientFillLayout.ClampOrigin(gradient.GradientOrigin)
            : CadGradientFillLayout.ClampOrigin(MeasureGradientOrigin(DrawnGradientCentre(gradient, before, placement), after));
        return FindOrCreateGradient(gradient, Math.Atan2(direction.Y, direction.X), CadGradientFillLayout.ClampScale(gradient.GradientScale), origin, gradient.IsCentered);
    }

    /// <summary>
    /// A linear gradient's angle is not a direction in the drawing: its stops lie on lines perpendicular to its axis in
    /// gradient space, the unit square stretched over the fill frame (CadGradientFillLayout, drawn by
    /// Direct2DGradientFillBrush under the reference's transform). Where the block turns a frame that is not square
    /// against the exploded child's frame (a polyline, polygon or region, whose frame is its bounds), carrying the
    /// angle as a direction turned the colour bands and spread them over the wrong length. Instead the colour's
    /// gradient in the drawing (normal to the bands, its length how fast the colour changes) is kept: the exploded
    /// frame's angle and scale that give the same one, and a centre on the band the block drew at the old centre.
    /// </summary>
    private StyleId? TransformLinearGradient(
        CadGradientFillStyle gradient,
        CadFillFrame before,
        CadFillFrame after,
        CadBlockPlacement placement)
    {
        // Gradient space's axes as the block drew them: the frame's sides times the style's scale, turned with the
        // child's frame and carried through the reference.
        var gradientToFrame = CadGradientFillLayout.GetGradientToFrame(before.Bounds, gradient);
        var xAxis = placement.MapVector(CadFillFrame.Rotate(new CadVectorD(gradientToFrame.M11, 0), before.RotationRadians));
        var yAxis = placement.MapVector(CadFillFrame.Rotate(new CadVectorD(0, gradientToFrame.M22), before.RotationRadians));
        var (start, end) = CadGradientFillLayout.GetLinearAxis(gradient);
        var axis = end - start;
        // The stop position at gradient-space point u is dot(u - centre, axis) + 0.5, the axis being a unit vector. In
        // the drawing that changes along g, where dot(xAxis, g) = axis.X and dot(yAxis, g) = axis.Y.
        var determinant = xAxis.X * yAxis.Y - xAxis.Y * yAxis.X;
        if (!double.IsFinite(determinant) || Math.Abs(determinant) <= double.Epsilon)
            return null;
        var colourGradient = new CadVectorD(
            (axis.X * yAxis.Y - axis.Y * xAxis.Y) / determinant,
            (xAxis.X * axis.Y - yAxis.X * axis.X) / determinant);

        // In the exploded child's frame the same holds with its sides times the new scale k: the axis is k times g
        // stretched by the sides, whose length 1 sets k.
        var inFrame = CadFillFrame.Rotate(colourGradient, -after.RotationRadians);
        var unitSquare = CadGradientFillLayout.GetUnitSquareTo(after.Bounds);
        var stretched = new CadVectorD(unitSquare.M11 * inFrame.X, unitSquare.M22 * inFrame.Y);
        var length = stretched.Length;
        if (!double.IsFinite(length) || length <= double.Epsilon)
            return null;
        var inverseLength = 1.0 / length;
        if (!double.IsFinite(inverseLength) || inverseLength <= 0)
            return null;
        var newScale = CadGradientFillLayout.ClampScale(inverseLength);

        // A centred gradient stays centred while the exploded frame's centre lies on the band drawn at the old one;
        // a polyline's bounds turned by the block do not keep their centre, so its centre is then given as an offset.
        var drawnCentre = DrawnGradientCentre(gradient, before, placement);
        var isCentered = gradient.IsCentered &&
                         Math.Abs((after.ToWorld(GradientFrameCentre(after)) - drawnCentre).Dot(colourGradient)) <= Tolerance;
        var origin = isCentered
            ? CadGradientFillLayout.ClampOrigin(gradient.GradientOrigin)
            : CadGradientFillLayout.ClampOrigin(MeasureGradientOrigin(drawnCentre, after));
        return FindOrCreateGradient(gradient, Math.Atan2(stretched.Y, stretched.X), newScale, origin, isCentered);
    }

    private static CadPointD DrawnGradientCentre(CadGradientFillStyle gradient, CadFillFrame before, CadBlockPlacement placement) =>
        placement.MapPoint(before.ToWorld(CadGradientFillLayout.GetCenter(before.Bounds, gradient.IsCentered, gradient.GradientOrigin)));

    private static CadPointD GradientFrameCentre(CadFillFrame frame) =>
        CadGradientFillLayout.GetCenter(frame.Bounds, isCentered: true, CadPointD.Origin);

    private static CadPointD MeasureGradientOrigin(CadPointD centre, CadFillFrame after)
    {
        var centreInFrame = after.ToFrame(centre);
        var frameCentre = GradientFrameCentre(after);
        return new CadPointD(centreInFrame.X - frameCentre.X, centreInFrame.Y - frameCentre.Y);
    }

    private StyleId FindOrCreateGradient(CadGradientFillStyle gradient, double angle, double scale, CadPointD origin, bool isCentered)
    {
        angle = NormalizeRadians(angle);
        bool Matches(CadGradientFillStyle candidate) =>
            candidate.GradientKind == gradient.GradientKind &&
            candidate.IsCentered == isCentered &&
            Near(candidate.GradientScale, scale) &&
            NearAngle(candidate.GradientAngle, angle) &&
            Near(candidate.GradientOrigin.X, origin.X) &&
            Near(candidate.GradientOrigin.Y, origin.Y) &&
            candidate.Stops.SequenceEqual(gradient.Stops);

        if (Matches(gradient))
            return gradient.Id;
        if (GetStyleTables().Gradients.TryGetValue(GradientKey.Of(gradient.GradientKind, isCentered, scale, angle), out var similar) &&
            similar.Where(Matches).MinBy(candidate => candidate.Id.Value) is { } existing)
        {
            return existing.Id;
        }

        return Track(document.CreateGradientFillStyle(
            UniqueStyleName(gradient.Name),
            gradient.GradientKind,
            gradient.Stops,
            angle,
            scale,
            origin,
            isCentered));
    }

    /// <summary>The graphic style the renderer draws the entity with: its own, else its layer's default.</summary>
    private CadGraphicStyle? ResolveDrawnGraphicStyle(CadEntity entity) =>
        GraphicStyle(entity.GetGraphicStyleId() ??
                     (document.TryGetLayer(entity.LayerId, out var layer) ? layer?.DefaultGraphicStyleId : null));

    // Direct2DBlockReferenceStyleResolver.TryResolve: a layer-0 reference inside a block takes that block's layer,
    // and its colour is its explicit style's, the containing reference's when ByBlock, else its layer's.
    private BlockStyle ResolveBlockStyle(CadBlockReference reference, BlockStyle? context, CadColorSource? source = null)
    {
        var inherited = reference.LayerId.Equals(LayerId.Default) && context is not null;
        var layerColor = inherited
            ? context!.Value.LayerColor
            : DrawnColor.Of(ResolveLayerStrokeColor(reference.LayerId));
        var referenceColor = (source ?? reference.ColorSource) switch
        {
            CadColorSource.Explicit when GraphicStyle(reference.GraphicStyleId) is { } style => DrawnColor.Of(style.StrokeColor),
            CadColorSource.ByBlock when context is { } containing => containing.ReferenceColor,
            _ => layerColor
        };
        return new BlockStyle(layerColor, referenceColor, inherited ? context!.Value.EffectiveLayer : reference.LayerId);
    }

    /// <summary>
    /// The colour <paramref name="entity"/> is drawn in with <paramref name="source"/> inside a block of
    /// <paramref name="context"/> (none at the top level). An entity's colour is its stroke colour
    /// (Direct2DBlockReferenceStyleResolver.ResolveChildStrokeColor, else Direct2DResourceCache.ResolveStrokeColor);
    /// a nested reference's is the colour it hands its own ByBlock children. Its layer-0 children's layer is the same
    /// before and after: they move to the exploded reference's layer, which is the one the block gave them. On layer 0
    /// in a block, an explicitly coloured entity without a graphic style of its own takes its layer's colour from the
    /// block's effective layer, as a ByLayer one does (and as SVG/PDF export colours it).
    /// </summary>
    private DrawnColor Drawn(CadEntity entity, CadColorSource source, BlockStyle? context)
    {
        if (entity is CadBlockReference reference)
            return ResolveBlockStyle(reference, context, source).ReferenceColor;

        return source switch
        {
            CadColorSource.ByBlock when context is { } block => block.ReferenceColor,
            CadColorSource.ByLayer when entity.LayerId.Equals(LayerId.Default) && context is { } block => block.LayerColor,
            CadColorSource.Explicit when GraphicStyle(entity.GetGraphicStyleId()) is { } style => DrawnColor.Of(style.StrokeColor),
            CadColorSource.Explicit when entity.LayerId.Equals(LayerId.Default) && context is { } block => block.LayerColor,
            CadColorSource.Explicit when ResolveDrawnGraphicStyle(entity) is { } style => DrawnColor.Of(style.StrokeColor),
            _ => DrawnColor.Of(ResolveLayerStrokeColor(entity.LayerId))
        };
    }

    private StyleId FindOrCreateGraphicStyle(
        CadColor color,
        CadLineWeight weight,
        LineTypeId lineType,
        CadGraphicStyle? drawnStyle,
        string name)
    {
        if (drawnStyle is not null &&
            drawnStyle.StrokeColor == color && drawnStyle.LineWeight == weight && drawnStyle.LineTypeId == lineType)
        {
            return drawnStyle.Id;
        }
        if (GetStyleTables().Graphic.TryGetValue((color, weight, lineType), out var existing))
            return existing;

        return Track(document.CreateGraphicStyle(UniqueStyleName(name), color, weight, lineType));
    }

    /// <summary>
    /// A line type with <paramref name="source"/>'s dashes times <paramref name="scale"/>: an existing one with equal
    /// dashes, else a new one. The source itself when a scaled dash would not be a finite length a line type can hold
    /// (a reference scaled by 5e307), so such an explode keeps the source's dashes rather than failing.
    /// </summary>
    private LineTypeId GetScaledLineType(CadLineTypeDefinition source, double scale)
    {
        var key = (source.Id, scale);
        if (_scaledLineTypes.TryGetValue(key, out var cached) && document.LineTypes.ContainsKey(cached))
            return cached;

        var pattern = new double[source.DashPattern.Count];
        for (var index = 0; index < pattern.Length; index++)
        {
            pattern[index] = source.DashPattern[index] * scale;
            // CadLineTypeDefinition's own rule for a dash.
            if (!double.IsFinite(pattern[index]) || Math.Abs(pattern[index]) <= double.Epsilon)
                return _scaledLineTypes[key] = source.Id;
        }

        var lineTypes = GetLineTypeTables();
        if (!lineTypes.ByPattern.TryGetValue(PatternKey(pattern), out var lineTypeId))
            lineTypeId = CreateLineType(source, pattern, scale);
        _scaledLineTypes[key] = lineTypeId;
        return lineTypeId;
    }

    private LineTypeId CreateLineType(CadLineTypeDefinition source, double[] pattern, double scale)
    {
        var tables = GetLineTypeTables();
        var name = UniqueName($"{source.Name} x{FormatScale(scale)}", tables.Names, _lineTypeNameSuffixes);
        var lineType = document.CreateLineTypeWithCheckedName(name, pattern, source.Description);
        createdLineTypes.Add(lineType);
        tables.Add(lineType);
        return lineType.Id;
    }

    // At most 6 significant digits: a scale of 1e300 is named "x1E+300", not with 300 digits.
    private static string FormatScale(double scale) => scale.ToString("G6", CultureInfo.InvariantCulture);

    internal static CadHatchLineDefinition[] ReflectPatternLines(CadHatchPatternDefinition pattern) =>
        pattern.Lines.Select(line => new CadHatchLineDefinition(
                NormalizeDegrees(-line.Angle),
                new CadPointD(line.Origin.X, Negate(line.Origin.Y)),
                new CadVectorD(line.Offset.X, Negate(line.Offset.Y)),
                line.DashPattern))
            .ToArray();

    private HatchPatternId GetMirroredPattern(CadHatchPatternDefinition pattern)
    {
        if (_mirroredPatterns.TryGetValue(pattern.Id, out var cached) && document.HatchPatterns.ContainsKey(cached))
            return cached;

        // Reflected across the pattern's x axis; the dashes keep their order along the reflected direction.
        var lines = ReflectPatternLines(pattern);
        var patternId = document.HatchPatterns.Values
                            .Where(candidate => candidate.Lines.SequenceEqual(lines))
                            .MinBy(candidate => candidate.Id.Value)?.Id ??
                        CreateHatchPattern(pattern, lines);
        _mirroredPatterns[pattern.Id] = patternId;
        return patternId;
    }

    private HatchPatternId CreateHatchPattern(CadHatchPatternDefinition source, CadHatchLineDefinition[] lines)
    {
        // Once per mirrored source pattern, so the names are gathered each time.
        var name = UniqueName(
            $"{source.Name} mirrored",
            document.HatchPatterns.Values.Select(pattern => pattern.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        var patternId = document.CreateHatchPattern(name, lines, source.Description);
        createdHatchPatterns.Add(document.GetHatchPattern(patternId));
        return patternId;
    }

    /// <summary>
    /// True when reflecting the pattern across its x axis gives the same lines as turning it, by the returned angle.
    /// Only solid families are compared, as sets of parallel lines: direction, spacing and where they cross a normal.
    /// </summary>
    internal static bool TryGetMirrorTurn(IReadOnlyList<CadHatchLineDefinition> lines, out double turnRadians)
    {
        turnRadians = 0;
        if (lines.Count == 0 || lines.Any(line => !line.IsSolidLine))
            return false;

        foreach (var turnDegrees in new[] { -2 * lines[0].Angle, 180 - 2 * lines[0].Angle })
        {
            if (lines.All(line => SameSolidFamily(Turn(line, turnDegrees), Reflect(line))))
            {
                turnRadians = turnDegrees * Math.PI / 180;
                return true;
            }
        }

        return false;
    }

    private static LineFamily Turn(CadHatchLineDefinition line, double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new LineFamily(
            line.Angle + degrees,
            CadFillFrame.Rotate(line.Origin - CadPointD.Origin, radians),
            CadFillFrame.Rotate(line.Offset, radians));
    }

    private static LineFamily Reflect(CadHatchLineDefinition line) =>
        new(-line.Angle, new CadVectorD(line.Origin.X, -line.Origin.Y), new CadVectorD(line.Offset.X, -line.Offset.Y));

    private static bool SameSolidFamily(LineFamily first, LineFamily second)
    {
        var difference = PositiveModulo(first.AngleDegrees - second.AngleDegrees, 180);
        if (Math.Min(difference, 180 - difference) > Tolerance)
            return false;

        // Parallel families share a normal (up to sign); each is the set of lines whose normal coordinate is
        // origin + k * spacing.
        var radians = first.AngleDegrees * Math.PI / 180;
        var normal = new CadVectorD(-Math.Sin(radians), Math.Cos(radians));
        var spacing = Math.Abs(first.Offset.Dot(normal));
        var tolerance = Tolerance * Math.Max(1, spacing);
        if (spacing <= Tolerance || Math.Abs(spacing - Math.Abs(second.Offset.Dot(normal))) > tolerance)
            return false;
        var phase = PositiveModulo(first.Origin.Dot(normal) - second.Origin.Dot(normal), spacing);
        return Math.Min(phase, spacing - phase) <= tolerance;
    }

    // As Direct2DBlockReferenceStyleResolver.TryResolve: the layer's default style colour, else its colour.
    private CadColor ResolveLayerStrokeColor(LayerId layerId) =>
        document.TryGetLayer(layerId, out var layer) && layer is not null
            ? GraphicStyle(layer.DefaultGraphicStyleId)?.StrokeColor ?? layer.Color
            : default;

    private CadGraphicStyle? GraphicStyle(StyleId? styleId) =>
        styleId is { } id && document.TryGetStyle(id, out var style) ? style as CadGraphicStyle : null;

    private StyleId Track(StyleId styleId)
    {
        var style = document.Styles[styleId];
        createdStyles.Add(style);
        if (_styleTables is { } tables && tables.Count == document.Styles.Count - 1)
            tables.Add(style);
        else
            _styleTables = null;
        return styleId;
    }

    private string UniqueStyleName(string baseName) =>
        UniqueName(string.IsNullOrWhiteSpace(baseName) ? "Exploded style" : baseName.Trim(), GetStyleTables().Names, _styleNameSuffixes);

    /// <summary>
    /// <paramref name="baseName"/>, else the first free "baseName 2", "baseName 3"... Names are only added while an
    /// explode runs, so the search goes on from the last number it gave each base name: one style colour shared by
    /// thousands of scaled styles would otherwise try every number again each time.
    /// </summary>
    private static string UniqueName(string baseName, HashSet<string> names, Dictionary<string, int> nextSuffixes)
    {
        if (!names.Contains(baseName))
            return baseName;
        var index = nextSuffixes.TryGetValue(baseName, out var next) ? next : 2;
        while (names.Contains($"{baseName} {index}"))
            index++;
        nextSuffixes[baseName] = index + 1;
        return $"{baseName} {index}";
    }

    /// <summary>
    /// The document's styles, indexed once for the whole explode and kept up to date as it adds styles. Rebuilt if
    /// the count shows that something else added or removed one.
    /// </summary>
    private StyleTables GetStyleTables()
    {
        if (_styleTables is { } tables && tables.Count == document.Styles.Count)
            return tables;
        tables = new StyleTables();
        foreach (var style in document.Styles.Values)
            tables.Add(style);
        return _styleTables = tables;
    }

    private LineTypeTables GetLineTypeTables()
    {
        if (_lineTypeTables is { } tables && tables.Count == document.LineTypes.Count)
            return tables;
        tables = new LineTypeTables();
        foreach (var lineType in document.LineTypes.Values)
            tables.Add(lineType);
        return _lineTypeTables = tables;
    }

    // Near-equal dash patterns share a key unless a dash straddles a rounding boundary, which only misses a reuse.
    private static string PatternKey(IReadOnlyList<double> pattern) =>
        string.Join(';', pattern.Select(length => length.ToString("G9", CultureInfo.InvariantCulture)));

    // Keys that put near-equal fill values together, as PatternKey does: a bucket is then searched with the exact
    // comparisons, so fills at thousands of distinct scales or turns are not each compared with all the others.
    private static double ScaleKey(double value) =>
        value == 0 || !double.IsFinite(value)
            ? value
            : double.Parse(value.ToString("G8", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static double AngleKey(double radians) => Math.Round(NormalizeRadians(radians), 7);

    private readonly record struct HatchKey(HatchPatternId Pattern, CadColor Color, bool IsAnnotative, double Scale, double Angle)
    {
        public static HatchKey Of(HatchPatternId pattern, CadColor color, bool isAnnotative, double scale, double angle) =>
            new(pattern, color, isAnnotative, ScaleKey(scale), AngleKey(angle));
    }

    private readonly record struct GradientKey(CadGradientKind Kind, bool IsCentered, double Scale, double Angle)
    {
        public static GradientKey Of(CadGradientKind kind, bool isCentered, double scale, double angle) =>
            new(kind, isCentered, ScaleKey(scale), AngleKey(angle));
    }

    private sealed class StyleTables
    {
        /// <summary>The number of document styles these describe.</summary>
        public int Count { get; private set; }

        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The first graphic style (lowest id) with each colour, weight and line type.</summary>
        public Dictionary<(CadColor Color, CadLineWeight Weight, LineTypeId LineType), StyleId> Graphic { get; } = [];

        public Dictionary<HatchKey, List<CadHatchFillStyle>> Hatches { get; } = [];

        public Dictionary<GradientKey, List<CadGradientFillStyle>> Gradients { get; } = [];

        public void Add(CadStyle style)
        {
            Count++;
            Names.Add(style.Name);
            switch (style)
            {
                case CadGraphicStyle graphic:
                    var key = (graphic.StrokeColor, graphic.LineWeight, graphic.LineTypeId);
                    if (!Graphic.TryGetValue(key, out var first) || graphic.Id.Value < first.Value)
                        Graphic[key] = graphic.Id;
                    break;
                case CadHatchFillStyle hatch:
                    AddTo(Hatches, HatchKey.Of(hatch.PatternId, hatch.ForegroundColor, hatch.IsAnnotative, hatch.HatchScale, hatch.HatchAngle), hatch);
                    break;
                case CadGradientFillStyle gradient:
                    AddTo(Gradients, GradientKey.Of(gradient.GradientKind, gradient.IsCentered, gradient.GradientScale, gradient.GradientAngle), gradient);
                    break;
            }
        }

        private static void AddTo<TKey, TStyle>(Dictionary<TKey, List<TStyle>> buckets, TKey key, TStyle style)
            where TKey : notnull
        {
            if (!buckets.TryGetValue(key, out var bucket))
                buckets[key] = bucket = [];
            bucket.Add(style);
        }
    }

    private sealed class LineTypeTables
    {
        /// <summary>The number of document line types these describe.</summary>
        public int Count { get; private set; }

        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The first dashed line type (lowest id) with each dash pattern.</summary>
        public Dictionary<string, LineTypeId> ByPattern { get; } = new(StringComparer.Ordinal);

        public void Add(CadLineTypeDefinition lineType)
        {
            Count++;
            Names.Add(lineType.Name);
            if (lineType.IsContinuous)
                return;
            var key = PatternKey(lineType.DashPattern);
            if (!ByPattern.TryGetValue(key, out var first) || lineType.Id.Value < first.Value)
                ByPattern[key] = lineType.Id;
        }
    }

    private static bool Near(double first, double second) =>
        Math.Abs(first - second) <= Tolerance * Math.Max(1, Math.Max(Math.Abs(first), Math.Abs(second)));

    private static bool NearAngle(double first, double second) =>
        Math.Abs(Math.IEEERemainder(first - second, Math.PI * 2)) <= Tolerance;

    private static double NormalizeRadians(double angle)
    {
        var normalized = PositiveModulo(angle, Math.PI * 2);
        return normalized >= Math.PI * 2 - Tolerance ? 0 : normalized;
    }

    private static double NormalizeDegrees(double angle)
    {
        var normalized = PositiveModulo(angle, 360);
        return normalized == 0 || normalized >= 360 ? 0 : normalized;
    }

    private static double PositiveModulo(double value, double divisor)
    {
        var result = value % divisor;
        return result < 0 ? result + divisor : result + 0.0;
    }

    private static double Negate(double value) => value == 0 ? 0 : -value;

    private readonly record struct LineFamily(double AngleDegrees, CadVectorD Origin, CadVectorD Offset);

    /// <summary>
    /// Where a colour drawn inside a block comes from. Inside another block it can come from the reference that draws
    /// that block, which is only known when it is drawn (once per reference of it).
    /// </summary>
    internal enum ColorOrigin
    {
        Fixed,
        /// <summary>The colour of the reference drawing the outer block (what ByBlock gives there).</summary>
        OuterReference,
        /// <summary>The colour of that reference's effective layer (what ByLayer on layer 0 gives there).</summary>
        OuterLayer
    }

    internal readonly record struct DrawnColor(ColorOrigin Origin, CadColor Color)
    {
        public static DrawnColor Of(CadColor color) => new(ColorOrigin.Fixed, color);
    }

    /// <summary>
    /// Direct2DBlockRenderStyle: what a reference hands its children, the colour of its effective layer (for layer-0
    /// children), its reference colour (for ByBlock children) and that effective layer, whose default style layer-0
    /// children without a style of their own are drawn with (null when it is the outer reference's, unknown here).
    /// </summary>
    internal readonly record struct BlockStyle(DrawnColor LayerColor, DrawnColor ReferenceColor, LayerId? EffectiveLayer)
    {
        public static BlockStyle Outer { get; } =
            new(new DrawnColor(ColorOrigin.OuterLayer, default), new DrawnColor(ColorOrigin.OuterReference, default), null);
    }

    /// <param name="TakesOuterLayerStroke">
    /// A layer-0 child without a style of its own whose block hands it the line type of a layer only known when an
    /// outer block is drawn.
    /// </param>
    internal readonly record struct DrawnAppearance(DrawnColor Color, CadGraphicStyle? Style, bool TakesOuterLayerStroke);
}
