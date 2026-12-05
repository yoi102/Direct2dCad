using System.Text;
using System.Xml;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Imaging;

namespace Direct2dCad.IO.Svg;

public sealed record CadSvgExportOptions(
    LayoutId? LayoutId = null,
    bool IncludeBackground = true,
    double MarginMm = 5.0)
{
    /// <summary>The space exported when <see cref="LayoutId"/> is null: model space, or a block being edited.</summary>
    public BlockId OwnerBlockId { get; init; } = BlockId.ModelSpace;

    /// <summary>Draws OLE content; without it, or when it fails, OLE objects are exported as their frame.</summary>
    public CadExportOleRasterizer? OleRasterizer { get; init; }

    /// <summary>Total hatch lines allowed in the exported document; extra hatches are omitted and reported.</summary>
    public int MaximumHatchLines { get; init; } = CadExportGeometryHelper.MaximumExportHatchLines;

    /// <summary>Maximum expanded block references in the exported document; excess instances are skipped and reported.</summary>
    public long MaximumExpandedBlockInstances { get; init; } = CadExportGeometryHelper.MaximumExpandedBlockInstances;
}

/// <summary>
/// Direct vector SVG 1.1 exporter supporting model space, paper-space layouts, clipped viewports,
/// exact cubic curves, even-odd regions, hatch patterns, text, raster images, dimensions, and nested blocks.
/// </summary>
public sealed class CadSvgExporter
{
    public CadExportReport Export(
        CadDocument document,
        Stream output,
        CadSvgExportOptions? options = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= new CadSvgExportOptions();
        token.ThrowIfCancellationRequested();

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            CloseOutput = false
        };

        var report = new CadExportReport();
        using var writer = XmlWriter.Create(output, settings);
        var state = new SvgExportState(document, writer, options, report, token);
        state.WriteDocument();
        writer.Flush();
        return report;
    }

    public async Task<CadExportReport> ExportToFileAsync(
        CadDocument document,
        string path,
        CadSvgExportOptions? options = null,
        CadFileRevision? expectedDestination = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        CadExportReport? report = null;
        await CadExportGeometryHelper.WriteAtomicallyAsync(
            path,
            stream => report = Export(document, stream, options, token),
            expectedDestination,
            token).ConfigureAwait(false);
        return report ?? new CadExportReport();
    }

    private sealed class SvgExportState(
        CadDocument document,
        XmlWriter writer,
        CadSvgExportOptions options,
        CadExportReport report,
        CancellationToken token)
    {
        private const string XlinkNamespace = "http://www.w3.org/1999/xlink";
        private const int PathChunkLength = 16 * 1024;
        private const double OleDotsPerInch = 200.0;
        private const int MaximumOlePixels = 4096;

        private readonly char[] _number = new char[CadExportGeometryHelper.NumberBufferLength];
        private readonly PathBuffer _path = new();
        private readonly PathBuffer _hatchPath = new();
        private readonly Dictionary<BlockId, CadEntity[]> _orderedBlocks = [];
        private readonly HashSet<BlockId> _activeBlocks = [];
        private int _defCounter;
        private int _remainingHatchLines = Math.Max(0, options.MaximumHatchLines);
        private long _expandedBlockInstances;
        private CadMatrixD _toSvg = CadMatrixD.Identity;
        private CadColor _paperColor = CadColor.White;

        public void WriteDocument()
        {
            CadLayout? layout = null;
            if (options.LayoutId is { } layoutId && document.TryGetLayout(layoutId, out var foundLayout))
                layout = foundLayout;

            double widthMm;
            double heightMm;
            if (layout is not null)
            {
                widthMm = Math.Max(1.0, layout.PaperWidth);
                heightMm = Math.Max(1.0, layout.PaperHeight);
                _toSvg = new CadMatrixD(1, 0, 0, -1, 0, heightMm);
                _paperColor = layout.PaperColor;
            }
            else
            {
                var bounds = CadExportGeometryHelper.ComputeContentBounds(document, options.OwnerBlockId);
                var margin = double.IsFinite(options.MarginMm) ? Math.Max(0.0, options.MarginMm) : 10.0;
                if (bounds.IsEmpty)
                    bounds = CadRectD.FromXYWH(0, 0, 100, 100);
                widthMm = Math.Max(1.0, bounds.Width + margin * 2);
                heightMm = Math.Max(1.0, bounds.Height + margin * 2);
                _toSvg = new CadMatrixD(1, 0, 0, -1, -(bounds.MinX - margin), bounds.MaxY + margin);
                _paperColor = document.ViewSettings.BackgroundColor;
            }

            writer.WriteStartDocument();
            writer.WriteStartElement("svg", "http://www.w3.org/2000/svg");
            writer.WriteAttributeString("xmlns", "xlink", null, XlinkNamespace);
            writer.WriteAttributeString("version", "1.1");
            WriteNumberAttribute("width", widthMm, "mm");
            WriteNumberAttribute("height", heightMm, "mm");
            writer.WriteStartAttribute("viewBox");
            writer.WriteString("0 0 ");
            WriteNumber(widthMm);
            writer.WriteString(" ");
            WriteNumber(heightMm);
            writer.WriteEndAttribute();

            if (options.IncludeBackground)
            {
                writer.WriteStartElement("rect");
                writer.WriteAttributeString("x", "0");
                writer.WriteAttributeString("y", "0");
                WriteNumberAttribute("width", widthMm);
                WriteNumberAttribute("height", heightMm);
                WriteColorAttributes("fill", "fill-opacity", _paperColor, 1.0);
                writer.WriteEndElement();
            }

            if (layout is not null)
                WriteLayout(layout);
            else
                WriteBlock(options.OwnerBlockId, CadMatrixD.Identity, null, 0, groupByLayer: true);

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        private void WriteLayout(CadLayout layout)
        {
            foreach (var vp in layout.Viewports)
            {
                token.ThrowIfCancellationRequested();
                if (!vp.IsVisible)
                    continue;
                var clipId = NextDefId("vp");
                writer.WriteStartElement("defs");
                writer.WriteStartElement("clipPath");
                writer.WriteAttributeString("id", clipId);
                writer.WriteStartElement("rect");
                WriteRectCoords(vp.Bounds);
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("g");
                writer.WriteAttributeString("clip-path", $"url(#{clipId})");
                var vpMatrix = CadExportGeometryHelper.CreateLayoutViewportTransform(vp);
                WriteBlock(BlockId.ModelSpace, vpMatrix, null, 0, groupByLayer: false);
                writer.WriteEndElement();

                // Viewport frame border
                writer.WriteStartElement("rect");
                WriteRectCoords(vp.Bounds);
                writer.WriteAttributeString("fill", "none");
                writer.WriteAttributeString("stroke", "#666666");
                writer.WriteAttributeString("stroke-width", "0.2");
                writer.WriteEndElement();
            }

            WriteBlock(layout.PaperSpaceBlockId, CadMatrixD.Identity, null, 0, groupByLayer: true);
        }

        private CadEntity[] GetOrderedEntities(BlockId blockId)
        {
            if (!_orderedBlocks.TryGetValue(blockId, out var entities))
            {
                entities = CadExportGeometryHelper.OrderEntities(document, blockId);
                _orderedBlocks[blockId] = entities;
            }
            return entities;
        }

        private void WriteBlock(BlockId blockId, CadMatrixD transform, CadExportBlockStyle? blockStyle, int depth, bool groupByLayer)
        {
            // A block that contains itself (directly or through others) is drawn once, as print does.
            if (!_activeBlocks.Add(blockId))
                return;
            try
            {
                LayerId? activeLayer = null;
                foreach (var entity in GetOrderedEntities(blockId))
                {
                    token.ThrowIfCancellationRequested();
                    if (groupByLayer)
                    {
                        if (!entity.IsVisible ||
                            !document.TryGetLayer(entity.LayerId, out var layer) || layer is null ||
                            !CadExportGeometryHelper.IsShown(layer))
                        {
                            continue;
                        }
                        if (activeLayer is null || !activeLayer.Value.Equals(entity.LayerId))
                        {
                            if (activeLayer is not null)
                                writer.WriteEndElement();
                            activeLayer = entity.LayerId;
                            writer.WriteStartElement("g");
                            writer.WriteAttributeString("data-layer", CadExportGeometryHelper.SanitizeXml(layer.Name));
                        }
                    }
                    WriteEntity(entity, transform, blockStyle, depth);
                }
                if (activeLayer is not null)
                    writer.WriteEndElement();
            }
            finally
            {
                _activeBlocks.Remove(blockId);
            }
        }

        private void WriteEntity(CadEntity entity, CadMatrixD transform, CadExportBlockStyle? blockStyle, int depth)
        {
            if (entity is CadBlockReference blockRef)
            {
                if (depth >= CadExportGeometryHelper.MaxBlockDepth ||
                    !CadExportGeometryHelper.TryResolveBlockStyle(document, blockRef, blockStyle, out var referenceStyle) ||
                    !document.TryGetBlock(blockRef.DefinitionBlockId, out var def) || def is null)
                {
                    return;
                }
                if (_expandedBlockInstances >= Math.Max(0L, options.MaximumExpandedBlockInstances))
                {
                    report.Add(CadExportReport.BlockExpansionLimitKey);
                    return;
                }
                _expandedBlockInstances++;
                var childMatrix = CadBlockTransform.Create(def, blockRef) * transform;
                WriteBlock(def.Id, childMatrix, referenceStyle, depth + 1, groupByLayer: false);
                return;
            }

            if (!CadExportGeometryHelper.TryResolveAppearance(document, entity, blockStyle, transform, out var appearance))
                return;

            switch (entity)
            {
                case CadLine line:
                    WriteLine(transform.TransformPoint(line.Start), transform.TransformPoint(line.End), appearance);
                    break;
                case CadText text:
                    WriteText(text, transform, appearance);
                    break;
                case CadShapeText shapeText:
                    WriteShapeText(shapeText, transform, appearance);
                    break;
                case CadDimension dim:
                    WriteStrokeSegments(dim.Strokes, transform, appearance.StrokeColor, appearance);
                    break;
                case CadImage image:
                    WriteImage(image, transform, appearance);
                    break;
                case CadOleObject ole:
                    WriteOle(ole, transform, appearance);
                    break;
                default:
                    _path.Clear();
                    if (AppendEntityPath(entity, transform, out var closed))
                        WriteFilledStrokedPath(closed, entity, transform, appearance, evenOdd: entity is CadRegion);
                    break;
            }
        }

        private bool AppendEntityPath(CadEntity entity, CadMatrixD transform, out bool closed)
        {
            closed = false;
            switch (entity)
            {
                case CadCircle circle:
                    closed = true;
                    AppendPrimitives([CadPlanarPrimitive.Arc(circle.Center, circle.Radius, 0, Math.PI * 2)], true, transform);
                    return true;
                case CadArc arc:
                    AppendPrimitives([CadPlanarPrimitive.Arc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians)], false, transform);
                    return true;
                case CadEllipse ellipse:
                    closed = true;
                    AppendPrimitives([CadPlanarPrimitive.EllipseArc(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, Math.PI * 2)], true, transform);
                    return true;
                case CadEllipseArc eArc:
                    AppendPrimitives([CadPlanarPrimitive.EllipseArc(eArc.Center, eArc.RadiusX, eArc.RadiusY, eArc.RotationRadians, eArc.StartAngleRadians, eArc.SweepAngleRadians)], false, transform);
                    return true;
                case CadRectangle rect:
                    closed = true;
                    return AppendPrimitives(CadPlanarCurves.GetExplodablePrimitives(rect), true, transform);
                case CadPolyline poly:
                    if (poly.Points.Count < 2)
                        return false;
                    closed = poly.Closed;
                    for (var i = 0; i < poly.Points.Count; i++)
                        AppendPoint(i == 0 ? 'M' : 'L', transform.TransformPoint(poly.Points[i]));
                    if (poly.Closed)
                        _path.Append('Z');
                    return true;
                case CadCompositePath path:
                    closed = path.Closed;
                    return AppendPrimitives(CadPlanarCurves.Get(path), path.Closed, transform);
                case CadRegion region:
                    closed = true;
                    if (region.Contours.Count == 0)
                        return false;
                    foreach (var contour in region.Contours)
                        AppendPrimitives(contour.Edges, closed: true, transform);
                    return true;
                case CadSpline spline:
                    var beziers = spline.GetBezierSegments();
                    if (beziers.Count == 0)
                        return false;
                    closed = spline.Closed;
                    AppendPoint('M', transform.TransformPoint(beziers[0].Start));
                    foreach (var seg in beziers)
                    {
                        AppendPoint('C', transform.TransformPoint(seg.Control1));
                        AppendPoint(' ', transform.TransformPoint(seg.Control2));
                        AppendPoint(' ', transform.TransformPoint(seg.End));
                    }
                    if (spline.Closed)
                        _path.Append('Z');
                    return true;
                default:
                    return false;
            }
        }

        private bool AppendPrimitives(IReadOnlyList<CadPlanarPrimitive> primitives, bool closed, CadMatrixD transform)
        {
            if (primitives.Count == 0)
                return false;
            var first = true;
            foreach (var prim in primitives)
            {
                if (prim.IsLine)
                {
                    if (first)
                        AppendPoint('M', transform.TransformPoint(prim.Start));
                    first = false;
                    AppendPoint('L', transform.TransformPoint(prim.End));
                    continue;
                }
                foreach (var c in CadExportGeometryHelper.ApproximatePrimitiveAsCubics(prim, transform))
                {
                    if (first)
                        AppendPoint('M', c.P0);
                    first = false;
                    AppendPoint('C', c.P1);
                    AppendPoint(' ', c.P2);
                    AppendPoint(' ', c.P3);
                }
            }
            if (closed)
                _path.Append('Z');
            return true;
        }

        private void AppendPoint(char command, CadPointD point)
        {
            var svg = _toSvg.TransformPoint(point);
            if (command != ' ' || _path.Length > 0)
                _path.Append(command == ' ' ? ' ' : command);
            _path.AppendNumber(svg.X);
            _path.Append(' ');
            _path.AppendNumber(svg.Y);
        }

        private void WriteLine(CadPointD a, CadPointD b, CadExportAppearance appearance)
        {
            var sa = _toSvg.TransformPoint(a);
            var sb = _toSvg.TransformPoint(b);
            writer.WriteStartElement("line");
            WriteNumberAttribute("x1", sa.X);
            WriteNumberAttribute("y1", sa.Y);
            WriteNumberAttribute("x2", sb.X);
            WriteNumberAttribute("y2", sb.Y);
            WriteStrokeAttributes(appearance, appearance.StrokeColor);
            writer.WriteEndElement();
        }

        private void WriteFilledStrokedPath(
            bool closed,
            CadEntity entity,
            CadMatrixD transform,
            CadExportAppearance appearance,
            bool evenOdd)
        {
            if (_path.Length == 0)
                return;

            // A placement that cannot be inverted draws no gradient, as in PDF; a singular gradientTransform drew one
            // made of zeros.
            string? gradientDefId = null;
            if (closed && appearance.GradientFill is { } gradient && gradient.Stops.Count > 0 &&
                CadGradientFillLayout.GetGradientToOwner(entity, gradient) * transform * _toSvg is var gradientToSvg &&
                CadExportGeometryHelper.IsFiniteAndInvertible(gradientToSvg))
            {
                gradientDefId = WriteGradientDef(gradient, gradientToSvg);
            }

            if (closed && appearance.HatchFill is { } hatch &&
                document.TryGetHatchPattern(hatch.PatternId, out var pattern) && pattern is not null)
            {
                // In the entity's frame, as the screen and print lay it out: a rotated rectangle's or ellipse's
                // pattern turns with it and is anchored at its own top-left corner.
                WriteHatch(hatch, pattern, CadGradientFillLayout.GetFrameBounds(entity),
                    CadGradientFillLayout.GetFrameToOwner(entity) * transform, evenOdd);
            }

            writer.WriteStartElement("path");
            WritePathAttribute();
            if (closed && appearance.SolidFillColor is { } solid)
            {
                WriteColorAttributes("fill", "fill-opacity", solid, 1.0);
                if (evenOdd)
                    writer.WriteAttributeString("fill-rule", "evenodd");
            }
            else if (gradientDefId is not null)
            {
                writer.WriteAttributeString("fill", $"url(#{gradientDefId})");
                if (evenOdd)
                    writer.WriteAttributeString("fill-rule", "evenodd");
            }
            else
            {
                writer.WriteAttributeString("fill", "none");
            }

            WriteStrokeAttributes(appearance, appearance.StrokeColor);
            writer.WriteEndElement();
        }

        private void WriteHatch(
            CadHatchFillStyle hatch,
            CadHatchPatternDefinition pattern,
            CadRectD frameBounds,
            CadMatrixD frameTransform,
            bool evenOdd)
        {
            if (_remainingHatchLines <= 0)
            {
                report.Add(CadExportReport.FillOmittedKey);
                return;
            }
            // Built as it would be with the whole budget left: a fill that no longer fits is left out and reported,
            // not drawn with fewer lines, which looked like another pattern and depended on the draw order.
            var families = CadExportGeometryHelper.BuildHatchFamilies(frameBounds, pattern, hatch, CadExportGeometryHelper.MaximumLinesPerHatchFamily);
            if (families.Count == 0)
                return;

            var totalSegments = 0;
            foreach (var family in families)
                totalSegments += family.Segments.Count;
            if (totalSegments > _remainingHatchLines)
            {
                report.Add(CadExportReport.FillOmittedKey);
                return;
            }
            _remainingHatchLines -= totalSegments;

            var clipId = NextDefId("hatch");
            writer.WriteStartElement("defs");
            writer.WriteStartElement("clipPath");
            writer.WriteAttributeString("id", clipId);
            writer.WriteStartElement("path");
            WritePathAttribute();
            if (evenOdd)
                writer.WriteAttributeString("clip-rule", "evenodd");
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();

            writer.WriteStartElement("g");
            writer.WriteAttributeString("clip-path", $"url(#{clipId})");
            var segments = _hatchPath;
            foreach (var family in families)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteStartElement("path");
                writer.WriteStartAttribute("d");
                segments.Clear();
                foreach (var (s, e) in family.Segments)
                {
                    var ts = _toSvg.TransformPoint(frameTransform.TransformPoint(s));
                    var te = _toSvg.TransformPoint(frameTransform.TransformPoint(e));
                    if (segments.Length > 0)
                        segments.Append(' ');
                    segments.Append('M');
                    segments.AppendNumber(ts.X);
                    segments.Append(' ');
                    segments.AppendNumber(ts.Y);
                    segments.Append('L');
                    segments.AppendNumber(te.X);
                    segments.Append(' ');
                    segments.AppendNumber(te.Y);
                    if (segments.Length > PathChunkLength)
                    {
                        writer.WriteChars(segments.Data, 0, segments.Length);
                        segments.Clear();
                        segments.Append(' ');
                    }
                }
                if (segments.Length > 0)
                    writer.WriteChars(segments.Data, 0, segments.Length);
                writer.WriteEndAttribute();
                writer.WriteAttributeString("fill", "none");
                WriteColorAttributes("stroke", "stroke-opacity", hatch.ForegroundColor, 1.0);
                WriteNumberAttribute("stroke-width", CadExportGeometryHelper.HatchStrokeWidthMm);
                if (family.Dashes.Length > 0)
                {
                    var scaleAlong = TransformedLength(frameTransform, family.Direction);
                    var dashes = CadExportGeometryHelper.ScaleHatchDashes(
                        family.Dashes, scaleAlong, CadExportGeometryHelper.HatchStrokeWidthMm);
                    WriteDashArray(dashes);
                    if (family.Phase * scaleAlong > 1e-9)
                        WriteNumberAttribute("stroke-dashoffset", family.Phase * scaleAlong);
                }
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }

        private static double TransformedLength(CadMatrixD transform, CadVectorD direction)
        {
            var v = transform.TransformVector(direction);
            return Math.Sqrt(v.X * v.X + v.Y * v.Y);
        }

        // Laid out in the gradient space of CadGradientFillLayout, as the screen lays it out, and placed (scale and
        // centre offset included) by gradientToSvg; SVG's default spread, pad, continues the end colours as the screen
        // does. objectBoundingBox used the bounding box of the transformed path, which did not turn with a rotated
        // rectangle, ellipse or block reference. The transform keeps seven significant digits however small the
        // gradient is (8 decimals made a finely scaled gradient on a small shape singular).
        private string WriteGradientDef(CadGradientFillStyle gradient, CadMatrixD gradientToSvg)
        {
            var id = NextDefId("grad");
            writer.WriteStartElement("defs");
            if (gradient.GradientKind == CadGradientKind.Radial)
            {
                writer.WriteStartElement("radialGradient");
                writer.WriteAttributeString("id", id);
                writer.WriteAttributeString("gradientUnits", "userSpaceOnUse");
                WriteNumberAttribute("cx", CadGradientFillLayout.RadialCenter.X);
                WriteNumberAttribute("cy", CadGradientFillLayout.RadialCenter.Y);
                WriteNumberAttribute("r", CadGradientFillLayout.RadialRadius);
            }
            else
            {
                writer.WriteStartElement("linearGradient");
                writer.WriteAttributeString("id", id);
                writer.WriteAttributeString("gradientUnits", "userSpaceOnUse");
                var (start, end) = CadGradientFillLayout.GetLinearAxis(gradient);
                WriteNumberAttribute("x1", start.X);
                WriteNumberAttribute("y1", start.Y);
                WriteNumberAttribute("x2", end.X);
                WriteNumberAttribute("y2", end.Y);
            }
            WriteMatrixAttribute("gradientTransform", gradientToSvg, Math.Max(8, CadExportGeometryHelper.MatrixDecimals(gradientToSvg)));
            foreach (var stop in gradient.Stops)
            {
                writer.WriteStartElement("stop");
                WriteNumberAttribute("offset", stop.Offset * 100, "%");
                WriteColorAttributes("stop-color", "stop-opacity", stop.Color, 1.0);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            writer.WriteEndElement();
            return id;
        }

        private void WriteText(CadText text, CadMatrixD transform, CadExportAppearance appearance)
        {
            var color = appearance.StrokeColor;
            if (text.IsInverted)
            {
                WriteFilledPolygon(text.InvertedBackgroundBounds, CadExportGeometryHelper.InvertedTextBackgroundToOwner(text) * transform, color);
                color = _paperColor;
            }
            if (string.IsNullOrEmpty(text.Text))
                return;

            var layout = CadExportGeometryHelper.LayoutText(document, text);
            var fontFamily = FormatFontFamily(layout.FontFamily);
            // SVG glyphs point down (y grows downwards); the layout's glyph space points up.
            var flip = CadMatrixD.CreateScale(1, -1);
            foreach (var line in layout.Lines)
            {
                if (line.Text.Length == 0)
                    continue;
                var matrix = flip * line.GlyphToOwner * transform * _toSvg;
                writer.WriteStartElement("text");
                writer.WriteAttributeString("xml", "space", null, "preserve");
                WriteMatrixAttribute("transform", matrix);
                writer.WriteAttributeString("font-family", fontFamily);
                WriteNumberAttribute("font-size", layout.FontSize);
                if (layout.IsBold)
                    writer.WriteAttributeString("font-weight", "bold");
                if (layout.IsItalic)
                    writer.WriteAttributeString("font-style", "italic");
                WriteColorAttributes("fill", "fill-opacity", color, 1.0);
                writer.WriteString(CadExportGeometryHelper.SanitizeXml(line.Text));
                writer.WriteEndElement();
            }
        }

        private static string FormatFontFamily(string family)
        {
            var name = CadExportGeometryHelper.SanitizeXml(family)
                .Replace("\\", "", StringComparison.Ordinal)
                .Replace("'", "", StringComparison.Ordinal)
                .Replace("\"", "", StringComparison.Ordinal)
                .Trim();
            return name.Length == 0 ? "sans-serif" : $"'{name}', sans-serif";
        }

        private void WriteShapeText(CadShapeText shapeText, CadMatrixD transform, CadExportAppearance appearance)
        {
            var color = appearance.StrokeColor;
            if (shapeText.IsInverted)
            {
                WriteFilledPolygon(shapeText.InvertedBackgroundBounds, transform, color);
                color = _paperColor;
            }
            WriteStrokeSegments(shapeText.CreateStrokeSegments(), transform, color, appearance);
        }

        private void WriteFilledPolygon(CadRectD bounds, CadMatrixD transform, CadColor color)
        {
            if (bounds.IsEmpty)
                return;
            _path.Clear();
            AppendPoint('M', transform.TransformPoint(new CadPointD(bounds.MinX, bounds.MinY)));
            AppendPoint('L', transform.TransformPoint(new CadPointD(bounds.MaxX, bounds.MinY)));
            AppendPoint('L', transform.TransformPoint(new CadPointD(bounds.MaxX, bounds.MaxY)));
            AppendPoint('L', transform.TransformPoint(new CadPointD(bounds.MinX, bounds.MaxY)));
            _path.Append('Z');
            writer.WriteStartElement("path");
            WritePathAttribute();
            WriteColorAttributes("fill", "fill-opacity", color, 1.0);
            writer.WriteEndElement();
        }

        private void WriteImage(CadImage image, CadMatrixD transform, CadExportAppearance appearance)
        {
            byte[] png;
            try
            {
                // Image pixels are stored premultiplied BGRA32 bottom row first (as Direct2D draws them).
                png = CadPngWriter.EncodeBgra32(
                    image.PixelMemory.Span, image.PixelWidth, image.PixelHeight, image.Stride,
                    premultipliedAlpha: true, bottomUp: true);
            }
            catch (ArgumentException)
            {
                return;
            }
            WriteRaster(png, CadExportGeometryHelper.ImageUnitSquareToOwner(image.FrameBounds, image.RotationRadians) * transform, appearance.Opacity);
        }

        private void WriteOle(CadOleObject ole, CadMatrixD transform, CadExportAppearance appearance)
        {
            var unitToOwner = CadExportGeometryHelper.ImageUnitSquareToOwner(ole.Bounds, 0);
            var raster = RasterizeOle(ole, unitToOwner * transform);
            if (raster is not null)
            {
                var png = CadPngWriter.EncodeBgra32(
                    raster.Pixels, raster.PixelWidth, raster.PixelHeight, raster.Stride, premultipliedAlpha: false);
                WriteRaster(png, unitToOwner * transform, appearance.Opacity);
                return;
            }

            // Without its content the frame keeps the object's place, and the report says what was replaced.
            report.Add(CadExportReport.OleObjectKey);
            _path.Clear();
            AppendPrimitives(
            [
                CadPlanarPrimitive.Line(new(ole.Bounds.MinX, ole.Bounds.MinY), new(ole.Bounds.MaxX, ole.Bounds.MinY)),
                CadPlanarPrimitive.Line(new(ole.Bounds.MaxX, ole.Bounds.MinY), new(ole.Bounds.MaxX, ole.Bounds.MaxY)),
                CadPlanarPrimitive.Line(new(ole.Bounds.MaxX, ole.Bounds.MaxY), new(ole.Bounds.MinX, ole.Bounds.MaxY)),
                CadPlanarPrimitive.Line(new(ole.Bounds.MinX, ole.Bounds.MaxY), new(ole.Bounds.MinX, ole.Bounds.MinY))
            ], closed: true, transform);
            writer.WriteStartElement("path");
            WritePathAttribute();
            writer.WriteAttributeString("fill", "none");
            WriteStrokeAttributes(appearance, appearance.StrokeColor);
            writer.WriteEndElement();
        }

        private CadExportRaster? RasterizeOle(CadOleObject ole, CadMatrixD unitToOutput)
        {
            if (options.OleRasterizer is not { } rasterize)
                return null;
            var widthMm = TransformedLength(unitToOutput, new CadVectorD(1, 0));
            var heightMm = TransformedLength(unitToOutput, new CadVectorD(0, 1));
            var pixelWidth = OlePixels(widthMm);
            var pixelHeight = OlePixels(heightMm);
            CadExportRaster? raster;
            try
            {
                raster = rasterize(ole, pixelWidth, pixelHeight);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return null;
            }
            return raster is { IsValid: true } ? raster : null;
        }

        private static int OlePixels(double lengthMm)
        {
            var pixels = lengthMm / 25.4 * OleDotsPerInch;
            return double.IsFinite(pixels) ? (int)Math.Clamp(Math.Ceiling(pixels), 1, MaximumOlePixels) : 1;
        }

        private void WriteRaster(byte[] png, CadMatrixD unitToOwner, double opacity)
        {
            writer.WriteStartElement("image");
            writer.WriteAttributeString("x", "0");
            writer.WriteAttributeString("y", "0");
            writer.WriteAttributeString("width", "1");
            writer.WriteAttributeString("height", "1");
            writer.WriteAttributeString("preserveAspectRatio", "none");
            WriteMatrixAttribute("transform", unitToOwner * _toSvg);
            if (opacity < 0.999)
                WriteNumberAttribute("opacity", opacity);
            writer.WriteStartAttribute("xlink", "href", XlinkNamespace);
            writer.WriteString("data:image/png;base64,");
            writer.WriteBase64(png, 0, png.Length);
            writer.WriteEndAttribute();
            writer.WriteEndElement();
        }

        private void WriteStrokeSegments(
            IReadOnlyList<CadStrokeTextSegment> segments,
            CadMatrixD transform,
            CadColor color,
            CadExportAppearance appearance)
        {
            if (segments.Count == 0)
                return;
            _path.Clear();
            foreach (var seg in segments)
            {
                AppendPoint('M', transform.TransformPoint(seg.Start));
                AppendPoint('L', transform.TransformPoint(seg.End));
            }
            writer.WriteStartElement("path");
            WritePathAttribute();
            writer.WriteAttributeString("fill", "none");
            WriteStrokeAttributes(appearance, color);
            writer.WriteEndElement();
        }

        private void WriteStrokeAttributes(CadExportAppearance appearance, CadColor color)
        {
            WriteColorAttributes("stroke", "stroke-opacity", color, appearance.Opacity);
            WriteNumberAttribute("stroke-width", appearance.StrokeWidthMm);
            writer.WriteAttributeString("stroke-linecap", appearance.StrokeCap switch
            {
                CadStrokeCap.Round => "round",
                CadStrokeCap.Square => "square",
                _ => "butt"
            });
            writer.WriteAttributeString("stroke-linejoin", appearance.StrokeJoin switch
            {
                CadStrokeLineJoin.Round => "round",
                CadStrokeLineJoin.Bevel => "bevel",
                _ => "miter"
            });
            if (appearance.DashPatternMm.Length > 0)
                WriteDashArray(appearance.DashPatternMm);
        }

        private void WriteDashArray(double[] dashes)
        {
            var maxDash = 0.0;
            foreach (var dash in dashes)
            {
                if (double.IsFinite(dash) && dash > maxDash)
                    maxDash = dash;
            }
            if (!(maxDash > 0))
                return;
            var decimals = maxDash < 0.001
                ? Math.Clamp(4 - (int)Math.Floor(Math.Log10(maxDash)), 4, CadExportGeometryHelper.MaximumDecimals)
                : 4;
            // Avoid emitting an all-zero dasharray when a sub-precision dash rounds to 0 at MaximumDecimals.
            if (maxDash < 0.5 * Math.Pow(10.0, -decimals))
                return;
            writer.WriteStartAttribute("stroke-dasharray");
            for (var i = 0; i < dashes.Length; i++)
            {
                if (i > 0)
                    writer.WriteString(" ");
                var safe = double.IsFinite(dashes[i]) && dashes[i] > 0 ? dashes[i] : 0.0;
                if (decimals > 4)
                    WriteFactor(safe, decimals);
                else
                    WriteNumber(safe);
            }
            writer.WriteEndAttribute();
        }

        private void WriteColorAttributes(string colorName, string opacityName, CadColor color, double opacity)
        {
            Span<char> hex = stackalloc char[7];
            hex[0] = '#';
            color.R.TryFormat(hex[1..3], out _, "X2");
            color.G.TryFormat(hex[3..5], out _, "X2");
            color.B.TryFormat(hex[5..7], out _, "X2");
            hex.CopyTo(_number);
            writer.WriteStartAttribute(colorName);
            writer.WriteChars(_number, 0, 7);
            writer.WriteEndAttribute();
            var alpha = color.A / 255.0 * opacity;
            if (alpha < 0.999)
                WriteNumberAttribute(opacityName, alpha);
        }

        /// <param name="factorDecimals">Decimals of the four factors, if more than the 8 they get by default.</param>
        private void WriteMatrixAttribute(string name, CadMatrixD m, int? factorDecimals = null)
        {
            writer.WriteStartAttribute(name);
            writer.WriteString("matrix(");
            WriteFactor(m.M11, factorDecimals);
            writer.WriteString(" ");
            WriteFactor(m.M12, factorDecimals);
            writer.WriteString(" ");
            WriteFactor(m.M21, factorDecimals);
            writer.WriteString(" ");
            WriteFactor(m.M22, factorDecimals);
            writer.WriteString(" ");
            WriteNumber(m.OffsetX);
            writer.WriteString(" ");
            WriteNumber(m.OffsetY);
            writer.WriteString(")");
            writer.WriteEndAttribute();
        }

        private void WritePathAttribute()
        {
            writer.WriteStartAttribute("d");
            writer.WriteChars(_path.Data, 0, _path.Length);
            writer.WriteEndAttribute();
        }

        private void WriteNumberAttribute(string name, double value, string? suffix = null)
        {
            writer.WriteStartAttribute(name);
            WriteNumber(value);
            if (suffix is not null)
                writer.WriteString(suffix);
            writer.WriteEndAttribute();
        }

        private void WriteFactor(double value, int? decimals)
        {
            if (decimals is not { } count)
            {
                WriteNumber(value, precise: true);
                return;
            }
            var length = CadExportGeometryHelper.FormatNumber(value, count, _number);
            writer.WriteChars(_number, 0, length);
        }

        private void WriteNumber(double value, bool precise = false)
        {
            // Matrix factors keep more digits: 4 decimals of a cosine move long text by 1/10000 of its length.
            if (precise && double.IsFinite(value) && Math.Abs(value) < 1e6)
            {
                value.TryFormat(_number, out var preciseLength, "0.########", System.Globalization.CultureInfo.InvariantCulture);
                writer.WriteChars(_number, 0, preciseLength);
                return;
            }
            var length = CadExportGeometryHelper.FormatNumber(value, _number);
            writer.WriteChars(_number, 0, length);
        }

        private void WriteRectCoords(CadRectD bounds)
        {
            var topLeft = _toSvg.TransformPoint(new CadPointD(bounds.MinX, bounds.MaxY));
            WriteNumberAttribute("x", topLeft.X);
            WriteNumberAttribute("y", topLeft.Y);
            WriteNumberAttribute("width", bounds.Width);
            WriteNumberAttribute("height", bounds.Height);
        }

        private string NextDefId(string prefix) => $"{prefix}{++_defCounter}";
    }

    /// <summary>Path data built in place, so coordinates are formatted without a string each.</summary>
    private sealed class PathBuffer
    {
        public char[] Data { get; private set; } = new char[1024];
        public int Length { get; private set; }

        public void Clear() => Length = 0;

        public void Append(char c)
        {
            Ensure(1);
            Data[Length++] = c;
        }

        public void AppendNumber(double value)
        {
            Ensure(CadExportGeometryHelper.NumberBufferLength);
            Length += CadExportGeometryHelper.FormatNumber(value, Data.AsSpan(Length));
        }

        private void Ensure(int extra)
        {
            if (Length + extra <= Data.Length)
                return;
            var grown = new char[Math.Max(Data.Length * 2, Length + extra)];
            Array.Copy(Data, grown, Length);
            Data = grown;
        }
    }
}
