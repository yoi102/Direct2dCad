using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Dxf;

public sealed partial class CadDxfStorage
{
    /// <summary>
    /// Writes a minimal R2004 file: handles with $HANDSEED, the nine symbol tables with the document's line types, and an
    /// OBJECTS section with the root dictionary, ACAD_GROUP, the Normal plot style and one LAYOUT per space. Without a writer it only counts and validates.
    /// </summary>
    /// <returns>The next free handle.</returns>
    private int Emit(CadDocument doc, CadRectD extents, FileStream? stream, StreamWriter? writer, int handleSeed, CancellationToken token) =>
        new DxfEmitter(Limits, doc, extents, stream, writer, token).Emit(handleSeed);

    /// <summary>
    /// One <see cref="Emit"/> pass: the group and record budgets, the handle sequence and the handles assigned before the
    /// header, shared by the steps that write each section.
    /// </summary>
    private sealed class DxfEmitter
    {
        private readonly CadDxfLimits _limits;
        private readonly CadDocument _doc;
        private readonly CadRectD _extents;
        private readonly FileStream? _stream;
        private readonly StreamWriter? _writer;
        private readonly CancellationToken _token;
        private readonly CadUnit _unit;
        private readonly double _factor;
        private readonly CadBlockDefinition[] _blocks;
        private readonly Dictionary<BlockId, string> _blockNames;
        private readonly Dictionary<LayerId, string> _layerNames;
        private readonly DxfLineTypeNames _lineTypeNames;
        private readonly CadBlockDefinition[] _spaces;
        private readonly Dictionary<BlockId, string> _blockHandles;
        private readonly Dictionary<BlockId, string> _layoutHandles;
        private readonly string _rootDictionary;
        private readonly string _groupDictionary;
        private readonly string _layoutDictionary;
        private readonly string _plotStyleDictionary;
        private readonly string _normalPlotStyle;
        private int _groups;
        private int _records;
        private int _nextHandle = 16;
        private string? _subject;
        private string _entityOwner = "";

        public DxfEmitter(CadDxfLimits limits, CadDocument doc, CadRectD extents, FileStream? stream, StreamWriter? writer, CancellationToken token)
        {
            _limits = limits;
            _doc = doc;
            _extents = extents;
            _stream = stream;
            _writer = writer;
            _token = token;
            _unit = doc.DocumentSettings.Unit;
            _factor = CadUnitConversion.FromMillimeters(1, _unit);
            _blocks = _doc.Blocks.Values.ToArray();
            _blockNames = BlockNames(_doc);
            _layerNames = LayerNames(_doc);
            _lineTypeNames = LineTypeNames(_doc);
            _spaces = _blocks.Where(b => b.Kind == CadBlockKind.SystemSpace)
                .OrderBy(b => b.Id == BlockId.ModelSpace ? 0 : b.Id == BlockId.PaperSpace ? 1 : 2)
                .ToArray();
            _blockHandles = _blocks.ToDictionary(b => b.Id, _ => Handle());
            _layoutHandles = _spaces.ToDictionary(b => b.Id, _ => Handle());
            _rootDictionary = Handle();
            _groupDictionary = Handle();
            _layoutDictionary = Handle();
            _plotStyleDictionary = Handle();
            _normalPlotStyle = Handle();
        }

        /// <returns>The next free handle.</returns>
        public int Emit(int handleSeed)
        {
            WriteHeader(handleSeed);
            WriteClasses();
            WriteTables();
            _entityOwner = _blockHandles[BlockId.ModelSpace];
            WriteBlocks();
            WriteEntities();
            WriteObjects();
            return _nextHandle;
        }

        private void Pair(int code, object value)
        {
            _token.ThrowIfCancellationRequested();
            if (++_groups > _limits.MaximumGroups || _stream?.Position > _limits.MaximumBytes)
                throw new InvalidDataException("DXF export exceeds its budget.");
            if (value is string text && text.Length > 65536)
                throw new InvalidDataException("DXF text exceeds the group budget.");
            if (value is double number && !double.IsFinite(number))
                throw new InvalidDataException($"DXF export cannot write {_subject ?? "the drawing"}: it has a non-finite coordinate or size.");
            if (code == 0 && value is string type && type is not ("SECTION" or "ENDSEC" or "EOF") && ++_records > _limits.MaximumEntities)
                throw new InvalidDataException("DXF export exceeds its record budget.");
            if (_writer is null)
                return;
            _writer.WriteLine(code.ToString(Culture));
            _writer.WriteLine(value is double d ? d.ToString("R", Culture) : Convert.ToString(value, Culture));
        }
        private void Section(string name)
        {
            Pair(0, "SECTION");
            Pair(2, name);
        }
        private void Point(CadPointD p, int x = 10)
        {
            Pair(x, p.X * _factor);
            Pair(x + 10, p.Y * _factor);
            Pair(x + 20, 0d);
        }
        private string Handle() => (_nextHandle++).ToString("X", Culture);
        private string BlockName(CadBlockDefinition b) => Encode(_blockNames[b.Id]);
        private string Table(string name, int count)
        {
            var handle = Handle();
            Pair(0, "TABLE");
            Pair(2, name);
            Pair(5, handle);
            Pair(330, "0");
            Pair(100, "AcDbSymbolTable");
            Pair(70, count);
            return handle;
        }
        private void TableRecord(string type, string subclass, string owner, string? handle = null, int handleCode = 5)
        {
            Pair(0, type);
            Pair(handleCode, handle ?? Handle());
            Pair(330, owner);
            Pair(100, "AcDbSymbolTableRecord");
            Pair(100, subclass);
        }

        private void WriteHeader(int handleSeed)
        {
            Section("HEADER");
            Pair(9, "$ACADVER");
            Pair(1, "AC1018");
            Pair(9, "$DWGCODEPAGE");
            Pair(3, "ANSI_1252");
            Pair(9, "$HANDSEED");
            Pair(5, handleSeed.ToString("X", Culture));
            Pair(9, "$INSUNITS");
            Pair(70, UnitCode(_unit));
            // Patterns are written at their drawn length; without these a reader keeps its template's scales.
            Pair(9, "$LTSCALE");
            Pair(40, 1d);
            Pair(9, "$CELTSCALE");
            Pair(40, 1d);
            Pair(0, "ENDSEC");
        }

        private void WriteClasses()
        {
            // LAYOUT and the plot style objects are class-based, so R2004 readers expect their CLASS entries.
            Section("CLASSES");
            foreach (var (name, cpp, count) in new[]
            {
                ("ACDBDICTIONARYWDFLT", "AcDbDictionaryWithDefault", 1),
                ("ACDBPLACEHOLDER", "AcDbPlaceHolder", 1),
                ("LAYOUT", "AcDbLayout", _spaces.Length)
            })
            {
                Pair(0, "CLASS");
                Pair(1, name);
                Pair(2, cpp);
                Pair(3, "ObjectDBX Classes");
                Pair(90, 0);
                Pair(91, count);
                Pair(280, 0);
                Pair(281, 0);
            }
            Pair(0, "ENDSEC");
        }

        private void WriteTables()
        {
            Section("TABLES");
            WriteViewportTable();
            WriteLineTypeTable();
            WriteLayerTable();
            var styleTable = Table("STYLE", 1);
            var standardStyle = Handle();
            TableRecord("STYLE", "AcDbTextStyleTableRecord", styleTable, standardStyle);
            Pair(2, "Standard");
            Pair(70, 0);
            Pair(40, 0d);
            Pair(41, 1d);
            Pair(50, 0d);
            Pair(71, 0);
            Pair(42, 2.5);
            Pair(3, "txt");
            Pair(4, "");
            Pair(0, "ENDTAB");
            Table("VIEW", 0);
            Pair(0, "ENDTAB");
            Table("UCS", 0);
            Pair(0, "ENDTAB");
            var appTable = Table("APPID", 1);
            TableRecord("APPID", "AcDbRegAppTableRecord", appTable);
            Pair(2, "ACAD");
            Pair(70, 0);
            Pair(0, "ENDTAB");
            // DIMSTYLE records carry their handle in group 105.
            var dimTable = Table("DIMSTYLE", 1);
            var standardDimension = Handle();
            Pair(100, "AcDbDimStyleTable");
            Pair(71, 1);
            Pair(340, standardDimension);
            TableRecord("DIMSTYLE", "AcDbDimStyleTableRecord", dimTable, standardDimension, 105);
            Pair(2, "Standard");
            Pair(70, 0);
            Pair(340, standardStyle);
            Pair(0, "ENDTAB");
            var blockTable = Table("BLOCK_RECORD", _blocks.Length);
            foreach (var block in _blocks)
            {
                TableRecord("BLOCK_RECORD", "AcDbBlockTableRecord", blockTable, _blockHandles[block.Id]);
                Pair(2, BlockName(block));
                Pair(340, _layoutHandles.GetValueOrDefault(block.Id, "0"));
                Pair(70, UnitCode(_unit));
                Pair(280, 1);
                Pair(281, 0);
            }
            Pair(0, "ENDTAB");
            Pair(0, "ENDSEC");
        }

        private void WriteViewportTable()
        {
            var vportTable = Table("VPORT", 1);
            TableRecord("VPORT", "AcDbViewportTableRecord", vportTable);
            Pair(2, "*Active");
            Pair(70, 0);
            Pair(10, 0d);
            Pair(20, 0d);
            Pair(11, 1d);
            Pair(21, 1d);
            Pair(12, _extents.Center.X * _factor);
            Pair(22, _extents.Center.Y * _factor);
            Pair(13, 0d);
            Pair(23, 0d);
            Pair(14, 10d);
            Pair(24, 10d);
            Pair(15, 10d);
            Pair(25, 10d);
            Pair(16, 0d);
            Pair(26, 0d);
            Pair(36, 1d);
            Pair(17, 0d);
            Pair(27, 0d);
            Pair(37, 0d);
            Pair(40, Math.Max(Math.Max(_extents.Height, _extents.Width / 1.5) * 1.1, 1e-6) * _factor);
            Pair(41, 1.5);
            Pair(42, 50d);
            Pair(43, 0d);
            Pair(44, 0d);
            Pair(50, 0d);
            Pair(51, 0d);
            Pair(71, 0);
            Pair(72, 100);
            Pair(73, 1);
            Pair(74, 3);
            Pair(75, 0);
            Pair(76, 0);
            Pair(77, 0);
            Pair(78, 0);
            Pair(281, 0);
            Pair(65, 1);
            Pair(110, 0d);
            Pair(120, 0d);
            Pair(130, 0d);
            Pair(111, 1d);
            Pair(121, 0d);
            Pair(131, 0d);
            Pair(112, 0d);
            Pair(122, 1d);
            Pair(132, 0d);
            Pair(79, 0);
            Pair(146, 0d);
            Pair(0, "ENDTAB");
        }

        // Every document line type with a pattern is written, used or not, as AutoCAD writes its loaded ones.
        private void WriteLineTypeTable()
        {
            var lineTypes = _doc.LineTypes.Values.Where(l => _lineTypeNames.Document.ContainsKey(l.Id)).OrderBy(l => l.Id.Value).ToArray();
            var ltypeTable = Table("LTYPE", 3 + StrokeDashLineTypes.Length + lineTypes.Length);
            LineTypeRecord(ltypeTable, "ByBlock", "", []);
            LineTypeRecord(ltypeTable, "ByLayer", "", []);
            LineTypeRecord(ltypeTable, "Continuous", "Solid line", []);
            for (var i = 0; i < StrokeDashLineTypes.Length; i++)
                LineTypeRecord(ltypeTable, _lineTypeNames.StrokeDash[i], StrokeDashLineTypes[i].Description, StrokeDashLineTypes[i].Elements);
            foreach (var lineType in lineTypes)
            {
                _subject = "line type " + lineType.Name;
                LineTypeRecord(ltypeTable, _lineTypeNames.Document[lineType.Id], lineType.Description, LineTypeElements(lineType.DashPattern, _factor));
            }
            _subject = null;
            Pair(0, "ENDTAB");
        }

        private void LineTypeRecord(string table, string name, string description, double[] elements)
        {
            TableRecord("LTYPE", "AcDbLinetypeTableRecord", table);
            Pair(2, Encode(name));
            Pair(70, 0);
            Pair(3, Encode(description));
            Pair(72, 65);
            Pair(73, elements.Length);
            Pair(40, elements.Sum(Math.Abs));
            foreach (var element in elements)
            {
                Pair(49, element);
                Pair(74, 0);
            }
        }

        private CadGraphicStyle? GraphicStyle(StyleId? id) => id is { } styleId && _doc.TryGetStyle(styleId, out var style) ? style as CadGraphicStyle : null;

        private string? DocumentLineTypeName(LineTypeId? id) => id is { } lineType && _lineTypeNames.Document.TryGetValue(lineType, out var name) ? name : null;

        private string LayerLineTypeName(CadLayer layer) => DocumentLineTypeName(GraphicStyle(layer.DefaultGraphicStyleId)?.LineTypeId) ?? "Continuous";

        /// <summary>
        /// The line type the entity is drawn with (CadExportGeometryHelper.TryResolveAppearance): its own graphic style's,
        /// else its layer's, and a continuous one leaves its stroke dash style. Without a style of its own it follows its
        /// layer as ByLayer, which on layer 0 in a block is the reference's layer for AutoCAD and the renderer alike.
        /// </summary>
        private string EntityLineTypeName(CadEntity e)
        {
            if (e is CadDimension)
                return "Continuous";
            var own = e.GetGraphicStyleId();
            if (own is null && _doc.TryGetLayer(e.LayerId, out var layer) && layer is not null &&
                DocumentLineTypeName(GraphicStyle(layer.DefaultGraphicStyleId)?.LineTypeId) is not null)
                return "ByLayer";
            if (own is not null && DocumentLineTypeName(GraphicStyle(own)?.LineTypeId) is { } name)
                return name;
            return e.StrokeStyle.DashStyle switch
            {
                CadStrokeDashStyle.Dash => _lineTypeNames.StrokeDash[0],
                CadStrokeDashStyle.Dot => _lineTypeNames.StrokeDash[1],
                CadStrokeDashStyle.DashDot => _lineTypeNames.StrokeDash[2],
                _ => own is null ? "ByLayer" : "Continuous"
            };
        }

        private void WriteLayerTable()
        {
            var needsLayerZero = !_doc.Layers.ContainsKey(LayerId.Default) &&
                                 !_doc.Layers.Keys.Any(id => string.Equals(LayerName(id), "0", StringComparison.OrdinalIgnoreCase));
            var layerTable = Table("LAYER", _doc.Layers.Count + (needsLayerZero ? 1 : 0));
            if (needsLayerZero)
            {
                TableRecord("LAYER", "AcDbLayerTableRecord", layerTable);
                Pair(2, "0");
                Pair(70, 0);
                Pair(62, 7);
                Pair(420, (CadColor.White.R << 16) | (CadColor.White.G << 8) | CadColor.White.B);
                Pair(6, "Continuous");
                Pair(370, -3);
                Pair(390, _normalPlotStyle);
            }
            foreach (var layer in _doc.Layers.Values)
            {
                var layerColor = GraphicStyle(layer.DefaultGraphicStyleId)?.StrokeColor ?? layer.Color;
                TableRecord("LAYER", "AcDbLayerTableRecord", layerTable);
                Pair(2, LayerName(layer.Id));
                Pair(70, (layer.IsFrozen ? 1 : 0) | (layer.IsLocked ? 4 : 0));
                Pair(62, layer.IsVisible ? 7 : -7);
                Pair(420, (layerColor.R << 16) | (layerColor.G << 8) | layerColor.B);
                Pair(6, Encode(LayerLineTypeName(layer)));
                Pair(370, layer.LineWeight.IsByLayer ? -3 : LineWeightCode(layer.LineWeight.Value));
                Pair(390, _normalPlotStyle);
            }
            Pair(0, "ENDTAB");
        }

        private string LayerName(LayerId id) => id == LayerId.Default ? "0" : Encode(_layerNames[id]);
        private void Common(CadEntity e, string type, CadColor? fillColor = null)
        {
            Pair(0, type);
            Pair(5, Handle());
            Pair(330, _entityOwner);
            Pair(100, "AcDbEntity");
            Pair(8, LayerName(e.LayerId));
            Pair(60, e.IsVisible ? 0 : 1);
            if (fillColor is { } fill)
            {
                Pair(420, (fill.R << 16) | (fill.G << 8) | fill.B);
                if (fill.A != 255)
                    Pair(440, 0x02000000 | fill.A); // the low byte is the opacity, as the import reads it
            }
            else if (e.ColorSource == CadColorSource.Explicit)
            {
                var style = e.GetGraphicStyleId();
                var layer = _doc.GetLayer(e.LayerId);
                var color = GraphicStyle(style)?.StrokeColor
                            ?? GraphicStyle(layer.DefaultGraphicStyleId)?.StrokeColor
                            ?? layer.Color;
                Pair(420, (color.R << 16) | (color.G << 8) | color.B);
            }
            else
                Pair(62, e.ColorSource == CadColorSource.ByBlock ? 0 : 256);
            int lineWeightCode;
            if (e.UseLayerLineWeight || e.LineWeight is { IsByLayer: true })
                lineWeightCode = -1;
            else if (e.LineWeight is { IsByLayer: false } explicitWeight)
                lineWeightCode = LineWeightCode(explicitWeight.Value);
            else if (GraphicStyle(e.GetGraphicStyleId()) is { LineWeight.IsByLayer: false } ownStyle)
                lineWeightCode = LineWeightCode(ownStyle.LineWeight.Value);
            else
                lineWeightCode = -1;
            Pair(370, lineWeightCode);
            Pair(6, Encode(EntityLineTypeName(e)));
            Pair(
                100,
                type switch
                {
                    "SPLINE" => "AcDbSpline",
                    "LINE" => "AcDbLine",
                    "CIRCLE" or "ARC" => "AcDbCircle",
                    "ELLIPSE" => "AcDbEllipse",
                    "LWPOLYLINE" => "AcDbPolyline",
                    "TEXT" => "AcDbText",
                    "MTEXT" => "AcDbMText",
                    "INSERT" => "AcDbBlockReference",
                    "HATCH" => "AcDbHatch",
                    _ => throw new InvalidOperationException("Unsupported DXF class.")
                });
        }
        private void Polyline(CadEntity e, IReadOnlyList<(CadPointD Point, double Bulge)> points, bool closed)
        {
            Common(e, "LWPOLYLINE");
            Pair(90, points.Count);
            Pair(70, closed ? 1 : 0);
            foreach (var v in points)
            {
                Pair(10, v.Point.X * _factor);
                Pair(20, v.Point.Y * _factor);
                if (v.Bulge != 0)
                    Pair(42, v.Bulge);
            }
        }
        private void Spline(
            CadEntity e,
            int degree,
            IEnumerable<double> knots,
            IEnumerable<double> weights,
            IReadOnlyList<CadPointD> controls,
            bool closed,
            bool periodic,
            bool rational)
        {
            var knotValues = knots.ToArray();
            Common(e, "SPLINE");
            Pair(210, 0);
            Pair(220, 0);
            Pair(230, 1);
            Pair(70, 8 | (closed ? 1 : 0) | (periodic ? 2 : 0) | (rational ? 4 : 0));
            Pair(71, degree);
            Pair(72, knotValues.Length);
            Pair(73, controls.Count);
            Pair(74, 0);
            foreach (var knot in knotValues)
                Pair(40, knot);
            foreach (var weight in weights)
                Pair(41, weight);
            foreach (var control in controls)
                Point(control);
        }
        private void Rectangle(CadRectangle r)
        {
            var b = r.FrameBounds;
            var rx = r.CornerRadiusX;
            var ry = r.CornerRadiusY;
            var transform = r.GeometryTransform;
            CadPointD At(double x, double y) => transform.TransformPoint(new(x, y));
            if (!r.HasRoundedCorners)
            {
                Polyline(r, [(At(b.MinX, b.MinY), 0), (At(b.MaxX, b.MinY), 0), (At(b.MaxX, b.MaxY), 0), (At(b.MinX, b.MaxY), 0)], true);
                return;
            }
            // Counter-clockwise from the bottom edge, each corner is (arc start, frame corner, arc end); straight edges join them.
            var corners = new[]
            {
                (At(b.MaxX - rx, b.MinY), At(b.MaxX, b.MinY), At(b.MaxX, b.MinY + ry)),
                (At(b.MaxX, b.MaxY - ry), At(b.MaxX, b.MaxY), At(b.MaxX - rx, b.MaxY)),
                (At(b.MinX + rx, b.MaxY), At(b.MinX, b.MaxY), At(b.MinX, b.MaxY - ry)),
                (At(b.MinX, b.MinY + ry), At(b.MinX, b.MinY), At(b.MinX + rx, b.MinY))
            };
            bool Edge(int i) => !CadGeometryTolerance.Coincident(corners[i].Item3, corners[(i + 1) % 4].Item1);
            if (Math.Abs(rx - ry) <= CadGeometryTolerance.For(Math.Max(rx, ry)))
            {
                var vertices = new List<(CadPointD, double)>();
                for (var i = 0; i < 4; i++)
                {
                    vertices.Add((corners[i].Item1, Math.Tan(Math.PI / 8)));
                    if (Edge(i))
                        vertices.Add((corners[i].Item3, 0));
                }
                Polyline(r, vertices, true);
                return;
            }
            // Bulges are circular, so elliptical corners become an exact closed rational quadratic spline:
            // each quarter ellipse is the affine image of a quarter circle (middle weight cos 45 degrees).
            var controls = new List<CadPointD> { corners[0].Item1 };
            var weights = new List<double> { 1 };
            for (var i = 0; i < 4; i++)
            {
                controls.Add(corners[i].Item2);
                weights.Add(Math.Sqrt(.5));
                controls.Add(corners[i].Item3);
                weights.Add(1);
                var next = corners[(i + 1) % 4].Item1;
                if (Edge(i))
                {
                    controls.Add(new((corners[i].Item3.X + next.X) / 2, (corners[i].Item3.Y + next.Y) / 2));
                    weights.Add(1);
                    controls.Add(next);
                    weights.Add(1);
                }
            }
            var segments = (controls.Count - 1) / 2;
            Spline(
                r,
                2,
                new double[] { 0, 0, 0 }.Concat(Enumerable.Range(1, segments - 1).SelectMany(k => new double[] { k, k }))
                    .Concat([segments, segments, segments]),
                weights,
                controls,
                true,
                false,
                true);
        }
        private void Region(CadRegion region)
        {
            var fill = TryRegionFill(_doc, region, _factor, out var regionFill) ? regionFill : null;
            if (region.Contours.Any(c => c.Edges.Any(p => p.IsEllipse)))
            {
                WriteEllipticalRegion(region, _factor, fill, Pair, Common, _token);
                return;
            }
            var boundaries = region.Contours.Select(c => RegionVertices(c, _token)).ToArray();
            if (fill is not null)
            {
                // A non-associative HATCH, written first so the independent stroked boundaries remain above it.
                Common(region, "HATCH", fill.Color);
                WriteHatchStart(fill, Pair);
                Pair(91, boundaries.Length);
                foreach (var boundary in boundaries)
                {
                    // Bulges follow the vertices only when group 72 says so; AutoCAD rejects the file otherwise.
                    var hasBulges = boundary.Any(v => v.Bulge != 0);
                    Pair(92, 2);
                    Pair(72, hasBulges ? 1 : 0);
                    Pair(73, 1);
                    Pair(93, boundary.Count);
                    foreach (var v in boundary)
                    {
                        Pair(10, v.Point.X * _factor);
                        Pair(20, v.Point.Y * _factor);
                        if (hasBulges)
                            Pair(42, v.Bulge);
                    }
                    Pair(97, 0);
                }
                WriteHatchEnd(fill, Pair);
            }
            foreach (var boundary in boundaries)
                Polyline(region, boundary, true);
        }
        private void Write(CadEntity e)
        {
            _token.ThrowIfCancellationRequested();
            if (e.IsErased)
                return;
            _subject = $"the {Describe(e).ToLowerInvariant()} with id {e.Id.Value}";
            switch (e)
            {
                case CadSpline spline:
                    Spline(
                        e, spline.Degree, spline.Knots, spline.Weights, spline.ControlPoints, spline.Closed, spline.Nurbs.IsPeriodic, spline.Nurbs.IsRational);
                    break;
                case CadLine l:
                    Common(e, "LINE");
                    Point(l.Start);
                    Point(l.End, 11);
                    break;
                case CadCircle c:
                    Common(e, "CIRCLE");
                    Point(c.Center);
                    Pair(40, c.Radius * _factor);
                    break;
                case CadArc a:
                    if (a.IsFullCircle)
                    {
                        Common(e, "CIRCLE");
                        Point(a.Center);
                        Pair(40, a.Radius * _factor);
                        break;
                    }
                    Common(e, "ARC");
                    Point(a.Center);
                    Pair(40, a.Radius * _factor);
                    var start = a.SweepAngleRadians < 0 ? a.StartAngleRadians + a.SweepAngleRadians : a.StartAngleRadians;
                    Pair(100, "AcDbArc");
                    Pair(50, (start * 180 / Math.PI % 360 + 360) % 360);
                    Pair(51, ((start + Math.Abs(a.SweepAngleRadians)) * 180 / Math.PI % 360 + 360) % 360);
                    break;
                case CadEllipse ellipse:
                    Common(e, "ELLIPSE");
                    WriteEllipseCurve(
                        CadPlanarPrimitive.EllipseArc(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, ellipse.RotationRadians, 0, Math.PI * 2),
                        _factor,
                        Pair);
                    break;
                case CadEllipseArc arc:
                    Common(e, "ELLIPSE");
                    WriteEllipseCurve(
                        CadPlanarPrimitive.EllipseArc(arc.Center, arc.RadiusX, arc.RadiusY, arc.RotationRadians, arc.StartAngleRadians, arc.SweepAngleRadians),
                        _factor,
                        Pair);
                    break;
                case CadRectangle rectangle:
                    Rectangle(rectangle);
                    break;
                case CadPolyline p:
                    Polyline(e, p.Points.Select(p => (p, 0d)).ToArray(), p.Closed);
                    break;
                case CadCompositePath p when p.Segments.All(s => s is not CadCompositeSplineSegment):
                    var vertices = new List<(CadPointD, double)>();
                    var current = p.StartPoint;
                    foreach (var segment in p.Segments)
                    {
                        if (segment is CadCompositeLineSegment l)
                        {
                            vertices.Add((current, 0));
                            current = l.End;
                        }
                        else if (segment is CadCompositeArcSegment arc)
                        {
                            // Split arcs wider than pi so DXF LWPOLYLINE bulge stays finite and endpoints stay distinct.
                            var pieces = Math.Max(1, (int)Math.Ceiling(Math.Abs(arc.SweepAngleRadians) / Math.PI));
                            var step = arc.SweepAngleRadians / pieces;
                            var bulge = Math.Tan(step / 4);
                            for (var piece = 0; piece < pieces; piece++)
                            {
                                vertices.Add((current, bulge));
                                current = CadMatrixD.CreateRotation(step, arc.Center).TransformPoint(current);
                            }
                        }
                    }
                    if (!p.Closed || !current.NearEquals(p.StartPoint))
                        vertices.Add((current, 0));
                    Polyline(e, vertices, p.Closed);
                    break;
                case CadText t:
                    var escapedText = EscapeControlCodes(t.Text);
                    var isMultiLine = t.Text.Contains('\n') || t.Text.Contains('\r');
                    var encodedSingleLine = isMultiLine ? null : Encode(escapedText);
                    if (isMultiLine || encodedSingleLine!.Length > 65536)
                    {
                        Common(e, "MTEXT");
                        Point(t.Position);
                        Pair(40, t.Height * _factor);
                        Pair(41, 0);
                        Pair(71, 7); // Bottom-left attachment matches CadText.Position.
                        Pair(72, 1);
                        var formatted = EncodeMText(escapedText);
                        if (formatted.Length == 0)
                        {
                            Pair(1, "");
                        }
                        else
                        {
                            for (var offset = 0; offset < formatted.Length; offset += 250)
                            {
                                var remaining = formatted.Length - offset;
                                if (remaining > 250)
                                    Pair(3, formatted.Substring(offset, 250));
                                else
                                    Pair(1, formatted.Substring(offset, remaining));
                            }
                        }
                        Pair(7, "Standard");
                        Pair(50, t.RotationRadians * 180 / Math.PI);
                    }
                    else
                    {
                        Common(e, "TEXT");
                        Point(t.Position);
                        Pair(40, t.Height * _factor);
                        Pair(1, encodedSingleLine!);
                        Pair(50, t.RotationRadians * 180 / Math.PI);
                        if (t.TextStyleId is { } textStyleId &&
                            _doc.TryGetStyle(textStyleId, out var ts) &&
                            ts is CadTextStyle textStyle)
                        {
                            if (double.IsFinite(textStyle.WidthFactor) &&
                                textStyle.WidthFactor > 0 &&
                                Math.Abs(textStyle.WidthFactor - 1.0) > 1e-9)
                            {
                                Pair(41, textStyle.WidthFactor);
                            }
                            if (double.IsFinite(textStyle.ObliqueAngle) && Math.Abs(textStyle.ObliqueAngle) > 1e-9)
                            {
                                var obliqueDegrees = Math.Clamp(textStyle.ObliqueAngle * 180.0 / Math.PI, -84.999, 84.999);
                                Pair(51, obliqueDegrees);
                            }
                        }
                        Pair(7, "Standard");
                        Pair(100, "AcDbText");
                    }
                    break;
                case CadBlockReference b:
                    Common(e, "INSERT");
                    Pair(2, BlockName(_doc.GetBlock(b.DefinitionBlockId)));
                    Point(b.Position);
                    Pair(41, b.ScaleX);
                    Pair(42, b.ScaleY);
                    Pair(43, 1);
                    Pair(50, b.RotationRadians * 180 / Math.PI);
                    break;
                case CadDimension d:
                    foreach (var s in d.Strokes)
                    {
                        Common(e, "LINE");
                        Point(s.Start);
                        Point(s.End, 11);
                    }
                    break;
                case CadRegion region:
                    Region(region);
                    break;
            }
            _subject = null;
        }

        private static string EncodeMText(string text)
        {
            if (text.Length > 65536)
                throw new InvalidDataException("DXF text exceeds the group budget.");
            var sb = new StringBuilder(text.Length + 16);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                switch (c)
                {
                    case '\r':
                        if (i + 1 < text.Length && text[i + 1] == '\n')
                            i++;
                        sb.Append("\\P");
                        break;
                    case '\n':
                        sb.Append("\\P");
                        break;
                    case '{':
                    case '}':
                        sb.Append('\\').Append(c);
                        break;
                    case '\\':
                        sb.Append(@"\\");
                        break;
                    default:
                        if (c is < ' ' or > '~')
                            sb.Append("\\U+").Append(((int)c).ToString("X4", Culture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private void WriteBlocks()
        {
            Section("BLOCKS");
            foreach (var block in _blocks)
            {
                var paper = block.Kind == CadBlockKind.SystemSpace && block.Id != BlockId.ModelSpace;
                var name = BlockName(block);
                _entityOwner = _blockHandles[block.Id];
                _subject = "block " + name;
                Pair(0, "BLOCK");
                Pair(5, Handle());
                Pair(330, _entityOwner);
                Pair(100, "AcDbEntity");
                if (paper)
                    Pair(67, 1);
                Pair(8, "0");
                Pair(100, "AcDbBlockBegin");
                Pair(2, name);
                Pair(70, IsAnonymousBlock(_blockNames[block.Id]) ? 1 : 0);
                Point(block.BasePoint);
                Pair(3, name);
                Pair(1, "");
                _subject = null;
                if (block.Kind != CadBlockKind.SystemSpace)
                {
                    foreach (var e in _doc.GetEntitiesInBlock(block.Id))
                        Write(e);
                }
                Pair(0, "ENDBLK");
                Pair(5, Handle());
                Pair(330, _entityOwner);
                Pair(100, "AcDbEntity");
                if (paper)
                    Pair(67, 1);
                Pair(8, "0");
                Pair(100, "AcDbBlockEnd");
            }
            Pair(0, "ENDSEC");
        }

        private void WriteEntities()
        {
            Section("ENTITIES");
            _entityOwner = _blockHandles[BlockId.ModelSpace];
            foreach (var e in _doc.GetEntitiesInBlock(BlockId.ModelSpace))
                Write(e);
            Pair(0, "ENDSEC");
        }

        private void WriteObjects()
        {
            // Paper space content is reported and omitted, but each space still needs the LAYOUT its block record points to.
            var layoutNames = SymbolNames(
                _spaces.Where(b => b.Id != BlockId.ModelSpace)
                    .Select(b => (b.Id, _doc.Layouts.Values.FirstOrDefault(l => l.PaperSpaceBlockId == b.Id)?.Name ?? "Layout")),
                false,
                "Model");
            layoutNames[BlockId.ModelSpace] = "Model";
            Section("OBJECTS");
            Pair(0, "DICTIONARY");
            Pair(5, _rootDictionary);
            Pair(330, "0");
            Pair(100, "AcDbDictionary");
            Pair(281, 1);
            Pair(3, "ACAD_GROUP");
            Pair(350, _groupDictionary);
            Pair(3, "ACAD_LAYOUT");
            Pair(350, _layoutDictionary);
            Pair(3, "ACAD_PLOTSTYLENAME");
            Pair(350, _plotStyleDictionary);
            Pair(0, "DICTIONARY");
            Pair(5, _groupDictionary);
            Pair(330, _rootDictionary);
            Pair(100, "AcDbDictionary");
            Pair(281, 1);
            // AutoCAD rejects an R2000+ layer without a plot style name (group 390).
            Pair(0, "ACDBDICTIONARYWDFLT");
            Pair(5, _plotStyleDictionary);
            Pair(330, _rootDictionary);
            Pair(100, "AcDbDictionary");
            Pair(281, 1);
            Pair(3, "Normal");
            Pair(350, _normalPlotStyle);
            Pair(100, "AcDbDictionaryWithDefault");
            Pair(340, _normalPlotStyle);
            Pair(0, "ACDBPLACEHOLDER");
            Pair(5, _normalPlotStyle);
            Pair(330, _plotStyleDictionary);
            Pair(0, "DICTIONARY");
            Pair(5, _layoutDictionary);
            Pair(330, _rootDictionary);
            Pair(100, "AcDbDictionary");
            Pair(281, 1);
            foreach (var space in _spaces)
            {
                Pair(3, Encode(layoutNames[space.Id]));
                Pair(350, _layoutHandles[space.Id]);
            }
            for (var order = 0; order < _spaces.Length; order++)
                WriteLayout(order, layoutNames);
            _subject = null;
            Pair(0, "ENDSEC");
            Pair(0, "EOF");
        }

        private void WriteLayout(int order, Dictionary<BlockId, string> layoutNames)
        {
            var space = _spaces[order];
            var model = space.Id == BlockId.ModelSpace;
            var layout = _doc.Layouts.Values.FirstOrDefault(l => l.PaperSpaceBlockId == space.Id);
            var (width, height) = layout is null ? (420d, 297d) : (layout.PaperWidth, layout.PaperHeight);
            _subject = "layout " + layoutNames[space.Id];
            Pair(0, "LAYOUT");
            Pair(5, _layoutHandles[space.Id]);
            Pair(330, _layoutDictionary);
            Pair(100, "AcDbPlotSettings");
            Pair(1, "");
            Pair(2, "none_device");
            Pair(4, "");
            Pair(6, "");
            Pair(40, 0d);
            Pair(41, 0d);
            Pair(42, 0d);
            Pair(43, 0d);
            Pair(44, width);
            Pair(45, height);
            Pair(46, 0d);
            Pair(47, 0d);
            Pair(48, 0d);
            Pair(49, 0d);
            Pair(140, 0d);
            Pair(141, 0d);
            Pair(142, 1d);
            Pair(143, 1d);
            Pair(70, model ? 1712 : 688);
            Pair(72, 1);
            Pair(73, 0);
            Pair(74, model ? 0 : 5);
            Pair(7, "");
            Pair(75, model ? 0 : 16);
            Pair(76, 0);
            Pair(77, 2);
            Pair(78, 300);
            Pair(147, 1d);
            Pair(148, 0d);
            Pair(149, 0d);
            Pair(100, "AcDbLayout");
            Pair(1, Encode(layoutNames[space.Id]));
            Pair(70, 1);
            Pair(71, order);
            Pair(10, 0d);
            Pair(20, 0d);
            Pair(11, width);
            Pair(21, height);
            Pair(12, 0d);
            Pair(22, 0d);
            Pair(32, 0d);
            Pair(14, 1e20);
            Pair(24, 1e20);
            Pair(34, 1e20);
            Pair(15, -1e20);
            Pair(25, -1e20);
            Pair(35, -1e20);
            Pair(146, 0d);
            Pair(13, 0d);
            Pair(23, 0d);
            Pair(33, 0d);
            Pair(16, 1d);
            Pair(26, 0d);
            Pair(36, 0d);
            Pair(17, 0d);
            Pair(27, 1d);
            Pair(37, 0d);
            Pair(76, 0);
            Pair(330, _blockHandles[space.Id]);
        }
    }
}
