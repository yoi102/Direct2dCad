using System.Text;
using System.Xml;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;

namespace Direct2dCad.IO.Svg;

public sealed record CadSvgExportOptions(
    LayoutId? LayoutId = null,
    bool IncludeBackground = true,
    double MarginMm = 5.0);

/// <summary>
/// Direct vector SVG 1.1 exporter supporting model space, paper-space layouts, clipped viewports,
/// exact cubic curves, even-odd regions, hatch patterns, dimensions, and nested blocks.
/// </summary>
public sealed class CadSvgExporter
{
    public void Export(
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

        using var writer = XmlWriter.Create(output, settings);
        var state = new SvgExportState(document, writer, options, token);
        state.WriteDocument();
        writer.Flush();
    }

    public Task ExportToFileAsync(
        CadDocument document,
        string path,
        CadSvgExportOptions? options = null,
        CadFileRevision? expectedDestination = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return CadExportGeometryHelper.WriteAtomicallyAsync(
            path,
            stream => Export(document, stream, options, token),
            expectedDestination,
            token);
    }

    private sealed class SvgExportState(
        CadDocument document,
        XmlWriter writer,
        CadSvgExportOptions options,
        CancellationToken token)
    {
        private int _defCounter;
        private double _originX;
        private double _maxY;
        private double _widthMm;
        private double _heightMm;

        public void WriteDocument()
        {
            CadLayout? layout = null;
            if (options.LayoutId is { } layoutId && document.TryGetLayout(layoutId, out var foundLayout))
                layout = foundLayout;

            if (layout is not null)
            {
                _originX = 0;
                _widthMm = Math.Max(1.0, layout.PaperWidth);
                _heightMm = Math.Max(1.0, layout.PaperHeight);
                _maxY = _heightMm;
            }
            else
            {
                var bounds = CadExportGeometryHelper.ComputeContentBounds(document, BlockId.ModelSpace);
                var margin = Math.Max(0.0, options.MarginMm);
                if (bounds.IsEmpty)
                    bounds = CadRectD.FromXYWH(0, 0, 100, 100);
                _originX = bounds.MinX - margin;
                _widthMm = Math.Max(1.0, bounds.Width + margin * 2);
                _heightMm = Math.Max(1.0, bounds.Height + margin * 2);
                _maxY = bounds.MaxY + margin;
            }

            writer.WriteStartDocument();
            writer.WriteStartElement("svg", "http://www.w3.org/2000/svg");
            writer.WriteAttributeString("version", "1.1");
            writer.WriteAttributeString("width", F(_widthMm) + "mm");
            writer.WriteAttributeString("height", F(_heightMm) + "mm");
            writer.WriteAttributeString("viewBox", $"0 0 {F(_widthMm)} {F(_heightMm)}");

            if (options.IncludeBackground)
            {
                var bg = layout?.PaperColor ?? document.ViewSettings.BackgroundColor;
                writer.WriteStartElement("rect");
                writer.WriteAttributeString("x", "0");
                writer.WriteAttributeString("y", "0");
                writer.WriteAttributeString("width", F(_widthMm));
                writer.WriteAttributeString("height", F(_heightMm));
                writer.WriteAttributeString("fill", CadExportGeometryHelper.ToHexRgb(bg));
                if (bg.A < 255)
                    writer.WriteAttributeString("fill-opacity", F(bg.A / 255.0));
                writer.WriteEndElement();
            }

            if (layout is not null)
                WriteLayout(layout);
            else
                WriteBlockGroupedByLayer(BlockId.ModelSpace, CadMatrixD.Identity, null, 0);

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
                WriteSvgRect(vp.Bounds);
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("g");
                writer.WriteAttributeString("clip-path", $"url(#{clipId})");
                var vpMatrix = CadExportGeometryHelper.CreateLayoutViewportTransform(vp);
                WriteBlockFlat(BlockId.ModelSpace, vpMatrix, null, 0);
                writer.WriteEndElement();

                // Viewport frame border
                writer.WriteStartElement("rect");
                WriteRectCoords(vp.Bounds);
                writer.WriteAttributeString("fill", "none");
                writer.WriteAttributeString("stroke", "#666666");
                writer.WriteAttributeString("stroke-width", "0.2");
                writer.WriteEndElement();
            }

            WriteBlockGroupedByLayer(layout.PaperSpaceBlockId, CadMatrixD.Identity, null, 0);
        }

        private void WriteBlockGroupedByLayer(BlockId blockId, CadMatrixD transform, CadColor? byBlockColor, int depth)
        {
            var entities = CadExportGeometryHelper.OrderEntities(document, blockId);
            if (entities.Count == 0)
                return;

            LayerId? activeLayer = null;
            foreach (var entity in entities)
            {
                token.ThrowIfCancellationRequested();
                if (activeLayer is null || !activeLayer.Value.Equals(entity.LayerId))
                {
                    if (activeLayer is not null)
                        writer.WriteEndElement();
                    activeLayer = entity.LayerId;
                    var layerName = document.TryGetLayer(entity.LayerId, out var layer) && layer is not null
                        ? layer.Name
                        : "0";
                    writer.WriteStartElement("g");
                    writer.WriteAttributeString("data-layer", layerName);
                }
                WriteEntity(entity, transform, byBlockColor, depth);
            }
            if (activeLayer is not null)
                writer.WriteEndElement();
        }

        private void WriteBlockFlat(BlockId blockId, CadMatrixD transform, CadColor? byBlockColor, int depth)
        {
            foreach (var entity in CadExportGeometryHelper.OrderEntities(document, blockId))
            {
                token.ThrowIfCancellationRequested();
                WriteEntity(entity, transform, byBlockColor, depth);
            }
        }

        private void WriteEntity(CadEntity entity, CadMatrixD transform, CadColor? byBlockColor, int depth)
        {
            if (entity is CadBlockReference blockRef)
            {
                if (depth >= CadExportGeometryHelper.MaxBlockDepth)
                    return;
                if (!document.TryGetBlock(blockRef.DefinitionBlockId, out var def) || def is null)
                    return;
                var refAppearance = CadExportGeometryHelper.ResolveAppearance(document, blockRef, byBlockColor, 1.0);
                var childMatrix = CadBlockTransform.Create(def, blockRef) * transform;
                WriteBlockFlat(def.Id, childMatrix, refAppearance.StrokeColor, depth + 1);
                return;
            }

            var scaleHint = CadExportGeometryHelper.EstimateMatrixScale(transform);
            var appearance = CadExportGeometryHelper.ResolveAppearance(document, entity, byBlockColor, scaleHint);

            switch (entity)
            {
                case CadLine line:
                    WriteLine(transform.TransformPoint(line.Start), transform.TransformPoint(line.End), appearance);
                    break;
                case CadCircle circle:
                    WritePathFromPrimitives([CadPlanarPrimitive.Arc(circle.Center, circle.Radius, 0, Math.PI * 2)], true, transform, appearance, circle.Bounds);
                    break;
                case CadArc arc:
                    WritePathFromPrimitives([CadPlanarPrimitive.Arc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians)], false, transform, appearance, arc.Bounds);
                    break;
                case CadEllipse ellipse:
                    WritePathFromPrimitives([CadPlanarPrimitive.EllipseArc(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, Math.PI * 2)], true, transform, appearance, ellipse.Bounds);
                    break;
                case CadEllipseArc eArc:
                    WritePathFromPrimitives([CadPlanarPrimitive.EllipseArc(eArc.Center, eArc.RadiusX, eArc.RadiusY, eArc.RotationRadians, eArc.StartAngleRadians, eArc.SweepAngleRadians)], false, transform, appearance, eArc.Bounds);
                    break;
                case CadRectangle rect:
                    WritePathFromPrimitives(CadPlanarCurves.GetExplodablePrimitives(rect), true, transform, appearance, rect.Bounds);
                    break;
                case CadPolyline poly:
                    WritePolyline(poly, transform, appearance);
                    break;
                case CadCompositePath path:
                    WritePathFromPrimitives(CadPlanarCurves.Get(path), path.Closed, transform, appearance, path.Bounds);
                    break;
                case CadRegion region:
                    WriteRegion(region, transform, appearance);
                    break;
                case CadSpline spline:
                    WriteSpline(spline, transform, appearance);
                    break;
                case CadText text:
                    WriteText(text, transform, appearance);
                    break;
                case CadShapeText shapeText:
                    WriteStrokeSegments(shapeText.CreateStrokeSegments(), transform, appearance);
                    break;
                case CadDimension dim:
                    WriteStrokeSegments(dim.Strokes, transform, appearance);
                    break;
            }
        }

        private void WriteLine(CadPointD a, CadPointD b, CadExportAppearance appearance)
        {
            writer.WriteStartElement("line");
            writer.WriteAttributeString("x1", F(SvgX(a.X)));
            writer.WriteAttributeString("y1", F(SvgY(a.Y)));
            writer.WriteAttributeString("x2", F(SvgX(b.X)));
            writer.WriteAttributeString("y2", F(SvgY(b.Y)));
            WriteStrokeAttributes(appearance);
            writer.WriteEndElement();
        }

        private void WritePolyline(CadPolyline poly, CadMatrixD transform, CadExportAppearance appearance)
        {
            if (poly.Points.Count < 2)
                return;
            var d = new StringBuilder();
            for (var i = 0; i < poly.Points.Count; i++)
            {
                var pt = transform.TransformPoint(poly.Points[i]);
                d.Append(i == 0 ? 'M' : 'L');
                d.Append(F(SvgX(pt.X))).Append(' ').Append(F(SvgY(pt.Y))).Append(' ');
            }
            if (poly.Closed)
                d.Append('Z');
            WriteFilledStrokedPath(d.ToString().TrimEnd(), poly.Closed, poly.Bounds, transform, appearance, evenOdd: false);
        }

        private void WriteSpline(CadSpline spline, CadMatrixD transform, CadExportAppearance appearance)
        {
            var beziers = spline.GetBezierSegments();
            if (beziers.Count == 0)
                return;
            var d = new StringBuilder();
            var start = transform.TransformPoint(beziers[0].Start);
            d.Append('M').Append(F(SvgX(start.X))).Append(' ').Append(F(SvgY(start.Y)));
            foreach (var seg in beziers)
            {
                var p1 = transform.TransformPoint(seg.Control1);
                var p2 = transform.TransformPoint(seg.Control2);
                var p3 = transform.TransformPoint(seg.End);
                d.Append(" C").Append(F(SvgX(p1.X))).Append(' ').Append(F(SvgY(p1.Y)))
                    .Append(' ').Append(F(SvgX(p2.X))).Append(' ').Append(F(SvgY(p2.Y)))
                    .Append(' ').Append(F(SvgX(p3.X))).Append(' ').Append(F(SvgY(p3.Y)));
            }
            if (spline.Closed)
                d.Append('Z');
            WriteFilledStrokedPath(d.ToString(), spline.Closed, spline.Bounds, transform, appearance, evenOdd: false);
        }

        private void WritePathFromPrimitives(
            IReadOnlyList<CadPlanarPrimitive> primitives,
            bool closed,
            CadMatrixD transform,
            CadExportAppearance appearance,
            CadRectD localBounds)
        {
            if (primitives.Count == 0)
                return;
            var d = new StringBuilder();
            AppendPrimitivesPathData(d, primitives, closed, transform);
            WriteFilledStrokedPath(d.ToString(), closed, localBounds, transform, appearance, evenOdd: false);
        }

        private void WriteRegion(CadRegion region, CadMatrixD transform, CadExportAppearance appearance)
        {
            if (region.Contours.Count == 0)
                return;
            var d = new StringBuilder();
            foreach (var contour in region.Contours)
            {
                if (d.Length > 0)
                    d.Append(' ');
                AppendPrimitivesPathData(d, contour.Edges, closed: true, transform);
            }
            WriteFilledStrokedPath(d.ToString(), closed: true, region.Bounds, transform, appearance, evenOdd: true);
        }

        private void AppendPrimitivesPathData(
            StringBuilder d,
            IReadOnlyList<CadPlanarPrimitive> primitives,
            bool closed,
            CadMatrixD transform)
        {
            var first = true;
            foreach (var prim in primitives)
            {
                if (prim.IsLine)
                {
                    var p0 = transform.TransformPoint(prim.Start);
                    var p1 = transform.TransformPoint(prim.End);
                    if (first)
                    {
                        d.Append('M').Append(F(SvgX(p0.X))).Append(' ').Append(F(SvgY(p0.Y)));
                        first = false;
                    }
                    d.Append(" L").Append(F(SvgX(p1.X))).Append(' ').Append(F(SvgY(p1.Y)));
                }
                else
                {
                    var cubics = CadExportGeometryHelper.ApproximatePrimitiveAsCubics(prim, transform);
                    foreach (var c in cubics)
                    {
                        if (first)
                        {
                            d.Append('M').Append(F(SvgX(c.P0.X))).Append(' ').Append(F(SvgY(c.P0.Y)));
                            first = false;
                        }
                        d.Append(" C").Append(F(SvgX(c.P1.X))).Append(' ').Append(F(SvgY(c.P1.Y)))
                            .Append(' ').Append(F(SvgX(c.P2.X))).Append(' ').Append(F(SvgY(c.P2.Y)))
                            .Append(' ').Append(F(SvgX(c.P3.X))).Append(' ').Append(F(SvgY(c.P3.Y)));
                    }
                }
            }
            if (closed)
                d.Append('Z');
        }

        private void WriteFilledStrokedPath(
            string pathData,
            bool closed,
            CadRectD localBounds,
            CadMatrixD transform,
            CadExportAppearance appearance,
            bool evenOdd)
        {
            if (string.IsNullOrEmpty(pathData))
                return;

            string? gradientDefId = null;
            if (closed && appearance.GradientFill is { } gradient && gradient.Stops.Count > 0)
                gradientDefId = WriteGradientDef(gradient);

            // Clipped hatch fill lines (if hatch fill is active)
            if (closed && appearance.HatchFill is { } hatch &&
                document.TryGetHatchPattern(hatch.PatternId, out var pattern) && pattern is not null)
            {
                var clipId = NextDefId("hatch");
                writer.WriteStartElement("defs");
                writer.WriteStartElement("clipPath");
                writer.WriteAttributeString("id", clipId);
                writer.WriteStartElement("path");
                writer.WriteAttributeString("d", pathData);
                if (evenOdd)
                    writer.WriteAttributeString("clip-rule", "evenodd");
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();

                var hatchSegments = CadExportGeometryHelper.BuildHatchPatternSegments(
                    localBounds, pattern, hatch.HatchScale, hatch.HatchAngle);
                if (hatchSegments.Count > 0)
                {
                    writer.WriteStartElement("g");
                    writer.WriteAttributeString("clip-path", $"url(#{clipId})");
                    var hatchPath = new StringBuilder();
                    foreach (var (s, e) in hatchSegments)
                    {
                        var ts = transform.TransformPoint(s);
                        var te = transform.TransformPoint(e);
                        hatchPath.Append('M').Append(F(SvgX(ts.X))).Append(' ').Append(F(SvgY(ts.Y)))
                            .Append(" L").Append(F(SvgX(te.X))).Append(' ').Append(F(SvgY(te.Y))).Append(' ');
                    }
                    writer.WriteStartElement("path");
                    writer.WriteAttributeString("d", hatchPath.ToString().TrimEnd());
                    writer.WriteAttributeString("fill", "none");
                    writer.WriteAttributeString("stroke", CadExportGeometryHelper.ToHexRgb(hatch.ForegroundColor));
                    writer.WriteAttributeString("stroke-width", F(Math.Max(0.08, appearance.StrokeWidthMm * 0.75)));
                    if (hatch.ForegroundColor.A < 255)
                        writer.WriteAttributeString("stroke-opacity", F(hatch.ForegroundColor.A / 255.0));
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                }
            }

            writer.WriteStartElement("path");
            writer.WriteAttributeString("d", pathData);
            if (closed && appearance.SolidFillColor is { } solid)
            {
                writer.WriteAttributeString("fill", CadExportGeometryHelper.ToHexRgb(solid));
                if (solid.A < 255)
                    writer.WriteAttributeString("fill-opacity", F(solid.A / 255.0));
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

            WriteStrokeAttributes(appearance);
            writer.WriteEndElement();
        }

        private string WriteGradientDef(CadGradientFillStyle gradient)
        {
            var id = NextDefId("grad");
            writer.WriteStartElement("defs");
            if (gradient.GradientKind == CadGradientKind.Radial)
            {
                writer.WriteStartElement("radialGradient");
                writer.WriteAttributeString("id", id);
            }
            else
            {
                writer.WriteStartElement("linearGradient");
                writer.WriteAttributeString("id", id);
                var rad = gradient.GradientAngle;
                var dx = Math.Cos(rad) * 0.5;
                var dy = -Math.Sin(rad) * 0.5;
                writer.WriteAttributeString("x1", F((0.5 - dx) * 100) + "%");
                writer.WriteAttributeString("y1", F((0.5 - dy) * 100) + "%");
                writer.WriteAttributeString("x2", F((0.5 + dx) * 100) + "%");
                writer.WriteAttributeString("y2", F((0.5 + dy) * 100) + "%");
            }
            foreach (var stop in gradient.Stops)
            {
                writer.WriteStartElement("stop");
                writer.WriteAttributeString("offset", F(stop.Offset * 100) + "%");
                writer.WriteAttributeString("stop-color", CadExportGeometryHelper.ToHexRgb(stop.Color));
                if (stop.Color.A < 255)
                    writer.WriteAttributeString("stop-opacity", F(stop.Color.A / 255.0));
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            writer.WriteEndElement();
            return id;
        }

        private void WriteText(CadText text, CadMatrixD transform, CadExportAppearance appearance)
        {
            if (string.IsNullOrEmpty(text.Text))
                return;
            var pos = transform.TransformPoint(text.Position);
            var scale = CadExportGeometryHelper.EstimateMatrixScale(transform);
            var fontSize = Math.Max(0.1, text.Height * scale);
            var fontFamily = "sans-serif";
            if (text.TextStyleId is { } tsId && document.TryGetStyle(tsId, out var styleObj) && styleObj is CadTextStyle ts)
                fontFamily = ts.FontFamily;

            var xAxis = transform.TransformPoint(new CadPointD(text.Position.X + Math.Cos(text.RotationRadians), text.Position.Y + Math.Sin(text.RotationRadians))) - pos;
            var totalAngleDeg = -Math.Atan2(xAxis.Y, xAxis.X) * 180.0 / Math.PI;
            var sx = SvgX(pos.X);
            var sy = SvgY(pos.Y);

            var lines = text.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            writer.WriteStartElement("text");
            writer.WriteAttributeString("x", F(sx));
            writer.WriteAttributeString("y", F(sy));
            writer.WriteAttributeString("font-family", fontFamily);
            writer.WriteAttributeString("font-size", F(fontSize));
            writer.WriteAttributeString("fill", CadExportGeometryHelper.ToHexRgb(appearance.StrokeColor));
            if (appearance.StrokeColor.A < 255)
                writer.WriteAttributeString("fill-opacity", F(appearance.StrokeColor.A / 255.0));
            if (Math.Abs(totalAngleDeg) > 1e-4)
                writer.WriteAttributeString("transform", $"rotate({F(totalAngleDeg)} {F(sx)} {F(sy)})");

            if (lines.Length == 1)
            {
                writer.WriteString(lines[0]);
            }
            else
            {
                for (var i = 0; i < lines.Length; i++)
                {
                    writer.WriteStartElement("tspan");
                    writer.WriteAttributeString("x", F(sx));
                    if (i > 0)
                        writer.WriteAttributeString("dy", F(fontSize * 1.25));
                    writer.WriteString(lines[i]);
                    writer.WriteEndElement();
                }
            }
            writer.WriteEndElement();
        }

        private void WriteStrokeSegments(
            IReadOnlyList<Direct2dCad.Db.Data.Text.CadStrokeTextSegment> segments,
            CadMatrixD transform,
            CadExportAppearance appearance)
        {
            if (segments.Count == 0)
                return;
            var d = new StringBuilder(segments.Count * 24);
            foreach (var seg in segments)
            {
                var p0 = transform.TransformPoint(seg.Start);
                var p1 = transform.TransformPoint(seg.End);
                d.Append('M').Append(F(SvgX(p0.X))).Append(' ').Append(F(SvgY(p0.Y)))
                    .Append(" L").Append(F(SvgX(p1.X))).Append(' ').Append(F(SvgY(p1.Y))).Append(' ');
            }
            writer.WriteStartElement("path");
            writer.WriteAttributeString("d", d.ToString().TrimEnd());
            writer.WriteAttributeString("fill", "none");
            WriteStrokeAttributes(appearance);
            writer.WriteEndElement();
        }

        private void WriteStrokeAttributes(CadExportAppearance appearance)
        {
            writer.WriteAttributeString("stroke", CadExportGeometryHelper.ToHexRgb(appearance.StrokeColor));
            writer.WriteAttributeString("stroke-width", F(appearance.StrokeWidthMm));
            var strokeAlpha = (appearance.StrokeColor.A / 255.0) * appearance.Opacity;
            if (strokeAlpha < 0.999)
                writer.WriteAttributeString("stroke-opacity", F(strokeAlpha));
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
            {
                writer.WriteAttributeString(
                    "stroke-dasharray",
                    string.Join(" ", appearance.DashPatternMm.Select(static v => F(v))));
            }
        }

        private void WriteSvgRect(CadRectD bounds)
        {
            writer.WriteStartElement("rect");
            WriteRectCoords(bounds);
            writer.WriteEndElement();
        }

        private void WriteRectCoords(CadRectD bounds)
        {
            writer.WriteAttributeString("x", F(SvgX(bounds.MinX)));
            writer.WriteAttributeString("y", F(SvgY(bounds.MaxY)));
            writer.WriteAttributeString("width", F(bounds.Width));
            writer.WriteAttributeString("height", F(bounds.Height));
        }

        private double SvgX(double worldX) => worldX - _originX;
        private double SvgY(double worldY) => _maxY - worldY;
        private string NextDefId(string prefix) => $"{prefix}{++_defCounter}";
        private static string F(double value) => CadExportGeometryHelper.FormatNumber(value);
    }
}
