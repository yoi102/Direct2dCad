using System.Globalization;
using System.IO.Compression;
using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Export;

namespace Direct2dCad.IO.Pdf;

public sealed record CadPdfExportOptions(
    LayoutId? LayoutId = null,
    bool ExportAllLayouts = false,
    bool IncludeBackground = true,
    double MarginMm = 10.0,
    bool CompressStreams = true);

/// <summary>
/// Zero-dependency, NativeAOT-safe Vector PDF 1.4 exporter supporting exact millimeter paper coordinates,
/// multi-layout sheets, clipped layout viewports, cubic Bezier curves, even-odd fills, hatch patterns,
/// alpha ExtGState, dimensions, and nested block references.
/// </summary>
public sealed class CadPdfExporter
{
    private const double PointsPerMillimeter = 72.0 / 25.4;

    public void Export(
        CadDocument document,
        Stream output,
        CadPdfExportOptions? options = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= new CadPdfExportOptions();
        token.ThrowIfCancellationRequested();

        var pages = ResolvePages(document, options);
        var writer = new PdfWriter(output);
        writer.WritePdf(document, pages, options, token);
    }

    public Task ExportToFileAsync(
        CadDocument document,
        string path,
        CadPdfExportOptions? options = null,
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

    private static List<CadLayout?> ResolvePages(CadDocument document, CadPdfExportOptions options)
    {
        if (options.ExportAllLayouts && document.Layouts.Count > 0)
            return document.Layouts.Values.Cast<CadLayout?>().ToList();
        if (options.LayoutId is { } id && document.TryGetLayout(id, out var found) && found is not null)
            return [found];
        return [null];
    }

    private sealed class PdfWriter(Stream output)
    {
        private readonly List<long> _offsets = [];
        private long _position;

        public void WritePdf(CadDocument document, List<CadLayout?> pages, CadPdfExportOptions options, CancellationToken token)
        {
            WriteAscii("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

            // Object 1: Catalog, Object 2: Pages, Object 3: Helvetica Font
            // Per page: Page object + Content stream object + optional ExtGState objects
            var pageObjectIds = new List<int>(pages.Count);
            var objectBodies = new List<byte[]>();

            // Reserve slots for 1=Catalog, 2=Pages, 3=Font
            objectBodies.Add([]);
            objectBodies.Add([]);
            objectBodies.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));

            foreach (var layout in pages)
            {
                token.ThrowIfCancellationRequested();
                var builder = new PdfPageContentBuilder(document, layout, options, token);
                builder.Build();

                var extGStateRefs = new StringBuilder();
                foreach (var (gsName, (ca, strokeCa)) in builder.ExtGStates)
                {
                    var gsId = objectBodies.Count + 1;
                    objectBodies.Add(Encoding.ASCII.GetBytes(
                        $"<< /Type /ExtGState /ca {F(ca)} /CA {F(strokeCa)} >>"));
                    extGStateRefs.Append('/').Append(gsName).Append(' ').Append(gsId).Append(" 0 R ");
                }

                var rawContent = Encoding.Latin1.GetBytes(builder.Content);
                byte[] streamData;
                string filterEntry;
                if (options.CompressStreams)
                {
                    using var ms = new MemoryStream();
                    using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                        zlib.Write(rawContent, 0, rawContent.Length);
                    streamData = ms.ToArray();
                    filterEntry = " /Filter /FlateDecode";
                }
                else
                {
                    streamData = rawContent;
                    filterEntry = "";
                }

                var contentObjId = objectBodies.Count + 1;
                var header = Encoding.ASCII.GetBytes($"<< /Length {streamData.Length}{filterEntry} >>\nstream\n");
                var footer = Encoding.ASCII.GetBytes("\nendstream");
                var contentBody = new byte[header.Length + streamData.Length + footer.Length];
                Buffer.BlockCopy(header, 0, contentBody, 0, header.Length);
                Buffer.BlockCopy(streamData, 0, contentBody, header.Length, streamData.Length);
                Buffer.BlockCopy(footer, 0, contentBody, header.Length + streamData.Length, footer.Length);
                objectBodies.Add(contentBody);

                var pageObjId = objectBodies.Count + 1;
                var resources = extGStateRefs.Length > 0
                    ? $"<< /Font << /F1 3 0 R >> /ExtGState << {extGStateRefs}>> >>"
                    : "<< /Font << /F1 3 0 R >> >>";
                var pageDict = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {F(builder.PageWidthPt)} {F(builder.PageHeightPt)}] /Resources {resources} /Contents {contentObjId} 0 R >>";
                objectBodies.Add(Encoding.ASCII.GetBytes(pageDict));
                pageObjectIds.Add(pageObjId);
            }

            objectBodies[0] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>");
            var kids = string.Join(" ", pageObjectIds.Select(static id => $"{id} 0 R"));
            objectBodies[1] = Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{kids}] /Count {pageObjectIds.Count} >>");

            for (var i = 0; i < objectBodies.Count; i++)
            {
                _offsets.Add(_position);
                WriteAscii($"{i + 1} 0 obj\n");
                WriteBytes(objectBodies[i]);
                WriteAscii("\nendobj\n");
            }

            var xrefOffset = _position;
            WriteAscii($"xref\n0 {objectBodies.Count + 1}\n");
            WriteAscii("0000000000 65535 f \n");
            foreach (var offset in _offsets)
                WriteAscii(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");

            WriteAscii($"trailer\n<< /Size {objectBodies.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        }

        private void WriteAscii(string text)
        {
            var bytes = Encoding.Latin1.GetBytes(text);
            WriteBytes(bytes);
        }

        private void WriteBytes(byte[] bytes)
        {
            output.Write(bytes, 0, bytes.Length);
            _position += bytes.Length;
        }
    }

    private sealed class PdfPageContentBuilder(
        CadDocument document,
        CadLayout? layout,
        CadPdfExportOptions options,
        CancellationToken token)
    {
        private readonly StringBuilder _sb = new(4096);
        private readonly Dictionary<(int FillA, int StrokeA), string> _gsLookup = [];
        public Dictionary<string, (double FillAlpha, double StrokeAlpha)> ExtGStates { get; } = [];
        public double PageWidthPt { get; private set; }
        public double PageHeightPt { get; private set; }
        public string Content => _sb.ToString();

        private double _originX;
        private double _originY;

        public void Build()
        {
            double widthMm;
            double heightMm;
            if (layout is not null)
            {
                _originX = 0;
                _originY = 0;
                widthMm = Math.Max(1.0, layout.PaperWidth);
                heightMm = Math.Max(1.0, layout.PaperHeight);
            }
            else
            {
                var bounds = CadExportGeometryHelper.ComputeContentBounds(document, BlockId.ModelSpace);
                var margin = Math.Max(0.0, options.MarginMm);
                if (bounds.IsEmpty)
                    bounds = CadRectD.FromXYWH(0, 0, 100, 100);
                _originX = bounds.MinX - margin;
                _originY = bounds.MinY - margin;
                widthMm = Math.Max(1.0, bounds.Width + margin * 2);
                heightMm = Math.Max(1.0, bounds.Height + margin * 2);
            }

            PageWidthPt = widthMm * PointsPerMillimeter;
            PageHeightPt = heightMm * PointsPerMillimeter;

            if (options.IncludeBackground)
            {
                var bg = layout?.PaperColor ?? document.ViewSettings.BackgroundColor;
                _sb.Append("q ");
                AppendFillColor(bg);
                _sb.Append("0 0 ").Append(F(PageWidthPt)).Append(' ').Append(F(PageHeightPt)).Append(" re f Q\n");
            }

            if (layout is not null)
                EmitLayout(layout);
            else
                EmitBlock(BlockId.ModelSpace, CadMatrixD.Identity, null, 0);
        }

        private void EmitLayout(CadLayout targetLayout)
        {
            foreach (var vp in targetLayout.Viewports)
            {
                token.ThrowIfCancellationRequested();
                if (!vp.IsVisible)
                    continue;
                _sb.Append("q ");
                AppendRect(vp.Bounds);
                _sb.Append(" W n\n");
                var vpMatrix = CadExportGeometryHelper.CreateLayoutViewportTransform(vp);
                EmitBlock(BlockId.ModelSpace, vpMatrix, null, 0);
                _sb.Append("Q\n");

                // Viewport frame
                _sb.Append("q 0.4 0.4 0.4 RG ").Append(F(0.2 * PointsPerMillimeter)).Append(" w ");
                AppendRect(vp.Bounds);
                _sb.Append(" S Q\n");
            }

            EmitBlock(targetLayout.PaperSpaceBlockId, CadMatrixD.Identity, null, 0);
        }

        private void EmitBlock(BlockId blockId, CadMatrixD transform, CadColor? byBlockColor, int depth)
        {
            foreach (var entity in CadExportGeometryHelper.OrderEntities(document, blockId))
            {
                token.ThrowIfCancellationRequested();
                EmitEntity(entity, transform, byBlockColor, depth);
            }
        }

        private void EmitEntity(CadEntity entity, CadMatrixD transform, CadColor? byBlockColor, int depth)
        {
            if (entity is CadBlockReference blockRef)
            {
                if (depth >= CadExportGeometryHelper.MaxBlockDepth)
                    return;
                if (!document.TryGetBlock(blockRef.DefinitionBlockId, out var def) || def is null)
                    return;
                var refApp = CadExportGeometryHelper.ResolveAppearance(document, blockRef, byBlockColor, 1.0);
                var childMatrix = CadBlockTransform.Create(def, blockRef) * transform;
                EmitBlock(def.Id, childMatrix, refApp.StrokeColor, depth + 1);
                return;
            }

            var scaleHint = CadExportGeometryHelper.EstimateMatrixScale(transform);
            var app = CadExportGeometryHelper.ResolveAppearance(document, entity, byBlockColor, scaleHint);

            switch (entity)
            {
                case CadLine line:
                    EmitLine(transform.TransformPoint(line.Start), transform.TransformPoint(line.End), app);
                    break;
                case CadCircle circle:
                    EmitPrimitives([CadPlanarPrimitive.Arc(circle.Center, circle.Radius, 0, Math.PI * 2)], true, transform, app, circle.Bounds);
                    break;
                case CadArc arc:
                    EmitPrimitives([CadPlanarPrimitive.Arc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians)], false, transform, app, arc.Bounds);
                    break;
                case CadEllipse ellipse:
                    EmitPrimitives([CadPlanarPrimitive.EllipseArc(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, Math.PI * 2)], true, transform, app, ellipse.Bounds);
                    break;
                case CadEllipseArc eArc:
                    EmitPrimitives([CadPlanarPrimitive.EllipseArc(eArc.Center, eArc.RadiusX, eArc.RadiusY, eArc.RotationRadians, eArc.StartAngleRadians, eArc.SweepAngleRadians)], false, transform, app, eArc.Bounds);
                    break;
                case CadRectangle rect:
                    EmitPrimitives(CadPlanarCurves.GetExplodablePrimitives(rect), true, transform, app, rect.Bounds);
                    break;
                case CadPolyline poly:
                    EmitPolyline(poly, transform, app);
                    break;
                case CadCompositePath path:
                    EmitPrimitives(CadPlanarCurves.Get(path), path.Closed, transform, app, path.Bounds);
                    break;
                case CadRegion region:
                    EmitRegion(region, transform, app);
                    break;
                case CadSpline spline:
                    EmitSpline(spline, transform, app);
                    break;
                case CadText text:
                    EmitText(text, transform, app);
                    break;
                case CadShapeText shapeText:
                    EmitStrokeSegments(shapeText.CreateStrokeSegments(), transform, app);
                    break;
                case CadDimension dim:
                    EmitStrokeSegments(dim.Strokes, transform, app);
                    break;
            }
        }

        private void EmitLine(CadPointD a, CadPointD b, CadExportAppearance app)
        {
            _sb.Append("q ");
            AppendStrokeState(app);
            AppendMoveTo(a);
            AppendLineTo(b);
            _sb.Append("S Q\n");
        }

        private void EmitPolyline(CadPolyline poly, CadMatrixD transform, CadExportAppearance app)
        {
            if (poly.Points.Count < 2)
                return;
            var pathBuf = new StringBuilder();
            for (var i = 0; i < poly.Points.Count; i++)
            {
                var pt = transform.TransformPoint(poly.Points[i]);
                pathBuf.Append(F(PtX(pt.X))).Append(' ').Append(F(PtY(pt.Y))).Append(i == 0 ? " m " : " l ");
            }
            if (poly.Closed)
                pathBuf.Append("h ");
            EmitClosedOrOpenPath(pathBuf.ToString(), poly.Closed, poly.Bounds, transform, app, evenOdd: false);
        }

        private void EmitSpline(CadSpline spline, CadMatrixD transform, CadExportAppearance app)
        {
            var beziers = spline.GetBezierSegments();
            if (beziers.Count == 0)
                return;
            var pathBuf = new StringBuilder();
            var start = transform.TransformPoint(beziers[0].Start);
            pathBuf.Append(F(PtX(start.X))).Append(' ').Append(F(PtY(start.Y))).Append(" m ");
            foreach (var seg in beziers)
            {
                var p1 = transform.TransformPoint(seg.Control1);
                var p2 = transform.TransformPoint(seg.Control2);
                var p3 = transform.TransformPoint(seg.End);
                pathBuf.Append(F(PtX(p1.X))).Append(' ').Append(F(PtY(p1.Y))).Append(' ')
                    .Append(F(PtX(p2.X))).Append(' ').Append(F(PtY(p2.Y))).Append(' ')
                    .Append(F(PtX(p3.X))).Append(' ').Append(F(PtY(p3.Y))).Append(" c ");
            }
            if (spline.Closed)
                pathBuf.Append("h ");
            EmitClosedOrOpenPath(pathBuf.ToString(), spline.Closed, spline.Bounds, transform, app, evenOdd: false);
        }

        private void EmitPrimitives(
            IReadOnlyList<CadPlanarPrimitive> primitives,
            bool closed,
            CadMatrixD transform,
            CadExportAppearance app,
            CadRectD localBounds)
        {
            if (primitives.Count == 0)
                return;
            var pathBuf = new StringBuilder();
            AppendPrimitivesPath(pathBuf, primitives, closed, transform);
            EmitClosedOrOpenPath(pathBuf.ToString(), closed, localBounds, transform, app, evenOdd: false);
        }

        private void EmitRegion(CadRegion region, CadMatrixD transform, CadExportAppearance app)
        {
            if (region.Contours.Count == 0)
                return;
            var pathBuf = new StringBuilder();
            foreach (var contour in region.Contours)
                AppendPrimitivesPath(pathBuf, contour.Edges, closed: true, transform);
            EmitClosedOrOpenPath(pathBuf.ToString(), closed: true, region.Bounds, transform, app, evenOdd: true);
        }

        private void AppendPrimitivesPath(
            StringBuilder pathBuf,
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
                        pathBuf.Append(F(PtX(p0.X))).Append(' ').Append(F(PtY(p0.Y))).Append(" m ");
                        first = false;
                    }
                    pathBuf.Append(F(PtX(p1.X))).Append(' ').Append(F(PtY(p1.Y))).Append(" l ");
                }
                else
                {
                    var cubics = CadExportGeometryHelper.ApproximatePrimitiveAsCubics(prim, transform);
                    foreach (var c in cubics)
                    {
                        if (first)
                        {
                            pathBuf.Append(F(PtX(c.P0.X))).Append(' ').Append(F(PtY(c.P0.Y))).Append(" m ");
                            first = false;
                        }
                        pathBuf.Append(F(PtX(c.P1.X))).Append(' ').Append(F(PtY(c.P1.Y))).Append(' ')
                            .Append(F(PtX(c.P2.X))).Append(' ').Append(F(PtY(c.P2.Y))).Append(' ')
                            .Append(F(PtX(c.P3.X))).Append(' ').Append(F(PtY(c.P3.Y))).Append(" c ");
                    }
                }
            }
            if (closed)
                pathBuf.Append("h ");
        }

        private void EmitClosedOrOpenPath(
            string pathOps,
            bool closed,
            CadRectD localBounds,
            CadMatrixD transform,
            CadExportAppearance app,
            bool evenOdd)
        {
            if (string.IsNullOrEmpty(pathOps))
                return;

            // Optional hatch fill clipped to path
            if (closed && app.HatchFill is { } hatch &&
                document.TryGetHatchPattern(hatch.PatternId, out var pattern) && pattern is not null)
            {
                var segments = CadExportGeometryHelper.BuildHatchPatternSegments(
                    localBounds, pattern, hatch.HatchScale, hatch.HatchAngle);
                if (segments.Count > 0)
                {
                    _sb.Append("q ").Append(pathOps).Append(evenOdd ? "W* n " : "W n ");
                    AppendStrokeColor(hatch.ForegroundColor);
                    AppendAlphaState(1.0, hatch.ForegroundColor.A / 255.0);
                    _sb.Append(F(Math.Max(0.08, app.StrokeWidthMm * 0.75) * PointsPerMillimeter)).Append(" w ");
                    foreach (var (s, e) in segments)
                    {
                        AppendMoveTo(transform.TransformPoint(s));
                        AppendLineTo(transform.TransformPoint(e));
                    }
                    _sb.Append("S Q\n");
                }
            }

            // Solid fill (or fallback average gradient stop color for PDF vector fill)
            CadColor? fillColor = null;
            if (closed)
            {
                if (app.SolidFillColor is { } solid)
                    fillColor = solid;
                else if (app.GradientFill is { Stops.Count: > 0 } grad)
                    fillColor = grad.Stops[0].Color;
            }

            _sb.Append("q ");
            AppendStrokeState(app, fillColor);
            _sb.Append(pathOps);
            if (fillColor is not null)
                _sb.Append(evenOdd ? "B* Q\n" : "B Q\n");
            else
                _sb.Append("S Q\n");
        }

        private void EmitText(CadText text, CadMatrixD transform, CadExportAppearance app)
        {
            if (string.IsNullOrEmpty(text.Text))
                return;
            var pos = transform.TransformPoint(text.Position);
            var scale = CadExportGeometryHelper.EstimateMatrixScale(transform);
            var fontSizePt = Math.Max(0.5, text.Height * scale * PointsPerMillimeter);
            var xAxis = transform.TransformPoint(new CadPointD(text.Position.X + Math.Cos(text.RotationRadians), text.Position.Y + Math.Sin(text.RotationRadians))) - pos;
            var angle = Math.Atan2(xAxis.Y, xAxis.X);
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            var lines = text.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

            _sb.Append("q ");
            AppendFillColor(app.StrokeColor);
            AppendAlphaState(app.StrokeColor.A / 255.0 * app.Opacity, 1.0);
            for (var i = 0; i < lines.Length; i++)
            {
                var lineY = -i * fontSizePt * 1.25;
                var tx = PtX(pos.X) - lineY * sin;
                var ty = PtY(pos.Y) + lineY * cos;
                _sb.Append("BT /F1 ").Append(F(fontSizePt)).Append(" Tf ")
                    .Append(F(cos)).Append(' ').Append(F(sin)).Append(' ')
                    .Append(F(-sin)).Append(' ').Append(F(cos)).Append(' ')
                    .Append(F(tx)).Append(' ').Append(F(ty)).Append(" Tm (")
                    .Append(EscapePdfString(lines[i])).Append(") Tj ET\n");
            }
            _sb.Append("Q\n");
        }

        private void EmitStrokeSegments(
            IReadOnlyList<Direct2dCad.Db.Data.Text.CadStrokeTextSegment> segments,
            CadMatrixD transform,
            CadExportAppearance app)
        {
            if (segments.Count == 0)
                return;
            _sb.Append("q ");
            AppendStrokeState(app);
            foreach (var seg in segments)
            {
                AppendMoveTo(transform.TransformPoint(seg.Start));
                AppendLineTo(transform.TransformPoint(seg.End));
            }
            _sb.Append("S Q\n");
        }

        private void AppendStrokeState(CadExportAppearance app, CadColor? fillColor = null)
        {
            AppendStrokeColor(app.StrokeColor);
            if (fillColor is { } fc)
                AppendFillColor(fc);
            var strokeAlpha = (app.StrokeColor.A / 255.0) * app.Opacity;
            var fillAlpha = fillColor is { } f ? (f.A / 255.0) * app.Opacity : 1.0;
            AppendAlphaState(fillAlpha, strokeAlpha);

            _sb.Append(F(app.StrokeWidthMm * PointsPerMillimeter)).Append(" w ");
            _sb.Append(app.StrokeCap switch
            {
                CadStrokeCap.Round => "1 J ",
                CadStrokeCap.Square => "2 J ",
                _ => "0 J "
            });
            _sb.Append(app.StrokeJoin switch
            {
                CadStrokeLineJoin.Round => "1 j ",
                CadStrokeLineJoin.Bevel => "2 j ",
                _ => "0 j "
            });
            if (app.DashPatternMm.Length > 0)
            {
                _sb.Append('[');
                for (var i = 0; i < app.DashPatternMm.Length; i++)
                {
                    if (i > 0)
                        _sb.Append(' ');
                    _sb.Append(F(app.DashPatternMm[i] * PointsPerMillimeter));
                }
                _sb.Append("] 0 d ");
            }
        }

        private void AppendAlphaState(double fillAlpha, double strokeAlpha)
        {
            var fa = Math.Clamp((int)Math.Round(fillAlpha * 255), 0, 255);
            var sa = Math.Clamp((int)Math.Round(strokeAlpha * 255), 0, 255);
            if (fa == 255 && sa == 255)
                return;
            if (!_gsLookup.TryGetValue((fa, sa), out var name))
            {
                name = $"GS{ExtGStates.Count + 1}";
                _gsLookup[(fa, sa)] = name;
                ExtGStates[name] = (fa / 255.0, sa / 255.0);
            }
            _sb.Append('/').Append(name).Append(" gs ");
        }

        private void AppendStrokeColor(CadColor c) =>
            _sb.Append(F(c.R / 255.0)).Append(' ').Append(F(c.G / 255.0)).Append(' ').Append(F(c.B / 255.0)).Append(" RG ");

        private void AppendFillColor(CadColor c) =>
            _sb.Append(F(c.R / 255.0)).Append(' ').Append(F(c.G / 255.0)).Append(' ').Append(F(c.B / 255.0)).Append(" rg ");

        private void AppendRect(CadRectD r) =>
            _sb.Append(F(PtX(r.MinX))).Append(' ').Append(F(PtY(r.MinY))).Append(' ')
                .Append(F(r.Width * PointsPerMillimeter)).Append(' ').Append(F(r.Height * PointsPerMillimeter)).Append(" re");

        private void AppendMoveTo(CadPointD p) =>
            _sb.Append(F(PtX(p.X))).Append(' ').Append(F(PtY(p.Y))).Append(" m ");

        private void AppendLineTo(CadPointD p) =>
            _sb.Append(F(PtX(p.X))).Append(' ').Append(F(PtY(p.Y))).Append(" l ");

        private double PtX(double worldX) => (worldX - _originX) * PointsPerMillimeter;
        private double PtY(double worldY) => (worldY - _originY) * PointsPerMillimeter;

        private static string EscapePdfString(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (ch is '(' or ')' or '\\')
                    sb.Append('\\').Append(ch);
                else if (ch >= 32 && ch <= 126)
                    sb.Append(ch);
                else
                    sb.Append('?');
            }
            return sb.ToString();
        }
    }

    private static string F(double value) => CadExportGeometryHelper.FormatNumber(value);
}
