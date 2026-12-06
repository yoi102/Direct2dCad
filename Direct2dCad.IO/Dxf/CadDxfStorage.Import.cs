using System.Globalization;
using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Dxf;

public sealed partial class CadDxfStorage
{
    public CadDxfResult Import(string path, CadUnit? sourceUnit = null, CancellationToken token = default) =>
        new DxfImporter(Limits, AfterEncodingDetected, token).Import(path, sourceUnit);

    /// <summary>
    /// One <see cref="Import"/> call: the group pairs and sections read from the file, the document being built and the
    /// budgets, layers, blocks and report shared by the steps that restore it.
    /// </summary>
    private sealed partial class DxfImporter
    {
        private readonly CadDxfLimits _limits;
        private readonly Action<string>? _afterEncodingDetected;
        private readonly CancellationToken _token;
        private Pair[] _pairs = new Pair[1024];
        private int _pairCount;
        private readonly Dictionary<string, ArraySegment<Pair>> _sections = new(StringComparer.OrdinalIgnoreCase);
        private CadDocument _document = null!;
        private double _factor;
        private readonly Dictionary<string, int> _report = [];
        private readonly Dictionary<string, LayerId> _layers = new(StringComparer.OrdinalIgnoreCase) { ["0"] = LayerId.Default };
        private int _total;
        private readonly Dictionary<LayerId, DxfLineType> _layerLineTypes = [];
        private readonly Dictionary<string, BlockId> _blocks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<Record>> _blockItems = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (int Depth, long ExpandedInstances)> _blockStats = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(CadColor Color, LineTypeId LineType), StyleId> _graphicStyles = [];
        private readonly Dictionary<(double WidthFactor, double ObliqueRadians), StyleId> _textStyles = [];
        private readonly Dictionary<CadColor, StyleId> _solidFillStyles = [];
        // Gradient styles by every value but angle and scale, then by the angle's bucket (GradientFillStyle).
        private readonly Dictionary<string, Dictionary<long, List<(double Angle, double Scale, StyleId Id)>>> _gradientFillStyles = new(StringComparer.Ordinal);
        // Angles within this many radians and scales within ten times this share are one: far below what can be seen, far
        // above the rounding noise (about 1e-11).
        private const double GradientMatchTolerance = 1e-9;
        private readonly Dictionary<string, List<HatchPatternId>> _hatchPatterns = new(StringComparer.OrdinalIgnoreCase);
        private int _imported;

        public DxfImporter(CadDxfLimits limits, Action<string>? afterEncodingDetected, CancellationToken token)
        {
            _limits = limits;
            _afterEncodingDetected = afterEncodingDetected;
            _token = token;
        }

        public CadDxfResult Import(string path, CadUnit? sourceUnit)
        {
            FileStream? sharedStream = null;
            Encoding encoding;
            var length = 0L;
            var lastWriteUtc = DateTime.MinValue;
            try
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                try
                {
                    if (stream.Length > _limits.MaximumBytes)
                        throw new InvalidDataException("DXF exceeds the file budget.");
                    length = stream.Length;
                    encoding = DetectEncoding(stream, _token);
                    if (_afterEncodingDetected is null)
                    {
                        stream.Position = 0;
                        sharedStream = stream;
                    }
                    else
                    {
                        lastWriteUtc = File.GetLastWriteTimeUtc(path);
                        stream.Dispose();
                    }
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
                if (sharedStream is null)
                {
                    _afterEncodingDetected?.Invoke(path);
                    sharedStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                    if (sharedStream.Length != length || File.GetLastWriteTimeUtc(path) != lastWriteUtc)
                        throw new InvalidDataException("The DXF file changed while it was being read.");
                }
                // The pairs are the bulk of the memory an import needs: one array, with sections and records as slices of it,
                // and the short values that repeat on every entity (types, layers, subclass markers, owners, flags) shared.
                using var reader = new StreamReader(sharedStream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16, leaveOpen: false);
                sharedStream = null;
                ReadPairs(reader, encoding);
            }
            finally
            {
                sharedStream?.Dispose();
            }
            ReadSections();
            CreateDocument(path, sourceUnit);
            var tables = Records(Section("TABLES"));
            ReadLineTypeTable(tables);
            ReadLayerTable(tables);
            ReadBlocks();
            foreach (var name in _blocks.Keys)
                CheckBlock(name, []);
            var modelEntities = MergeLegacyPolylines(Records(_sections["ENTITIES"]));
            CheckModelSpaceExpansions(modelEntities);
            foreach (var (name, id) in _blocks)
            {
                foreach (var r in _blockItems[name])
                    Restore(r, id);
            }
            // R2000+ keeps the entities of every layout except the active one in *Paper_SpaceN blocks; paper space is not imported.
            foreach (var (name, items) in _blockItems)
            {
                if (name.StartsWith("*Paper_Space", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var r in items)
                    {
                        if (r.Type != "VIEWPORT" || r.Get(69) != "1")
                            Count(_report, PaperSpaceContent);
                    }
                }
            }
            foreach (var r in modelEntities)
                Restore(r, BlockId.ModelSpace);
            _document.RefreshBlockReferenceBounds();
            return new(_document, _imported, _report);
        }

        private void ReadPairs(StreamReader reader, Encoding encoding)
        {
            string? line;
            var lineNumber = 0;
            var shared = new Dictionary<string, string>(StringComparer.Ordinal);
            string Share(int code, string value)
            {
                if (value.Length > 24 || code is not (0 or 2 or 3 or 6 or 7 or 8 or 62 or 67 or 70 or 100 or 330 or 370 or 410 or 1001) && value.Length > 3)
                    return value;
                if (shared.TryGetValue(value, out var existing))
                    return existing;
                if (shared.Count < 65536)
                    shared.Add(value, value);
                return value;
            }
            const int maxLineLength = 65536;
            var lineBuffer = new StringBuilder(256);
            var readBuffer = new char[4096];
            var bufferPos = 0;
            var bufferLen = 0;
            var pendingLfAfterCr = false;
            string? ReadBoundedLine(out bool exceeded)
            {
                exceeded = false;
                lineBuffer.Clear();
                var anyChar = false;
                while (true)
                {
                    if (bufferPos >= bufferLen)
                    {
                        bufferPos = 0;
                        bufferLen = reader.Read(readBuffer, 0, readBuffer.Length);
                        if (bufferLen == 0)
                            return anyChar ? lineBuffer.ToString() : null;
                    }
                    if (pendingLfAfterCr)
                    {
                        pendingLfAfterCr = false;
                        if (readBuffer[bufferPos] == '\n')
                        {
                            bufferPos++;
                            continue;
                        }
                    }
                    anyChar = true;
                    var start = bufferPos;
                    while (bufferPos < bufferLen)
                    {
                        var ch = readBuffer[bufferPos];
                        if (ch is '\r' or '\n')
                        {
                            var count = bufferPos - start;
                            if (lineBuffer.Length + count > maxLineLength)
                            {
                                exceeded = true;
                                return string.Empty;
                            }
                            lineBuffer.Append(readBuffer, start, count);
                            bufferPos++;
                            if (ch == '\r')
                            {
                                if (bufferPos < bufferLen)
                                {
                                    if (readBuffer[bufferPos] == '\n')
                                        bufferPos++;
                                }
                                else
                                {
                                    pendingLfAfterCr = true;
                                }
                            }
                            return lineBuffer.ToString();
                        }
                        bufferPos++;
                    }
                    var chunkCount = bufferPos - start;
                    if (lineBuffer.Length + chunkCount > maxLineLength)
                    {
                        exceeded = true;
                        return string.Empty;
                    }
                    lineBuffer.Append(readBuffer, start, chunkCount);
                }
            }
            var readGroups = 0;
            try
            {
                while ((line = ReadBoundedLine(out var codeExceeded)) is not null)
                {
                    _token.ThrowIfCancellationRequested();
                    var codeLine = ++lineNumber;
                    if (codeExceeded
                        || line.Length > maxLineLength
                        || !int.TryParse(
                            line.Trim(), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign, Culture, out var code)
                        || code is < 0 or > 1071)
                        throw new InvalidDataException($"Invalid or binary DXF group stream near line {codeLine}.");
                    var value = ReadBoundedLine(out var valueExceeded);
                    if (value is null)
                        throw new InvalidDataException("Truncated DXF group pair.");
                    lineNumber++;
                    if (valueExceeded || value.Length > maxLineLength || readGroups >= _limits.MaximumGroups)
                        throw new InvalidDataException("DXF exceeds its group/text budget.");
                    readGroups++;
                    // Group 999 is a standard DXF comment record allowed anywhere in an ASCII DXF stream.
                    if (code == 999)
                        continue;
                    if (_pairCount == _pairs.Length)
                        Array.Resize(ref _pairs, (int)Math.Min(Array.MaxLength, Math.Max(1024L, _pairs.Length + (long)_pairs.Length / 2)));
                    // Preserve trailing spaces on text chunks (group 1 and 3) so split MTEXT words do not fuse.
                    var storedValue = code is 1 or 3 ? value : value.TrimEnd();
                    _pairs[_pairCount++] = new(code, Share(code, storedValue), codeLine);
                }
            }
            catch (DecoderFallbackException ex) { throw new InvalidDataException($"DXF text is not valid {encoding.WebName}.", ex); }
        }

        private void ReadSections()
        {
            var end = false;
            for (var i = 0; i < _pairCount;)
            {
                _token.ThrowIfCancellationRequested();
                var pair = _pairs[i++];
                if (pair is { Code: 0, Value: "EOF" })
                {
                    end = true;
                    if (i != _pairCount)
                        throw new InvalidDataException("Trailing data after DXF EOF.");
                    break;
                }
                if (pair.Code != 0 || pair.Value != "SECTION" || i >= _pairCount || _pairs[i].Code != 2)
                    throw new InvalidDataException("Expected a DXF SECTION.");
                var name = _pairs[i++].Value;
                var start = i;
                while (i < _pairCount && _pairs[i] is not { Code: 0, Value: "ENDSEC" })
                    i++;
                if (i == _pairCount || !_sections.TryAdd(name, new(_pairs, start, i - start)))
                    throw new InvalidDataException("Truncated or repeated DXF section.");
                i++;
            }
            if (!end || !_sections.ContainsKey("ENTITIES"))
                throw new InvalidDataException("DXF is incomplete.");
        }

        private ArraySegment<Pair> Section(string name) =>
            _sections.GetValueOrDefault(name) is { Array: not null } section ? section : ArraySegment<Pair>.Empty;

        private void CreateDocument(string path, CadUnit? sourceUnit)
        {
            var header = Section("HEADER");
            string Header(string key) => header.SkipWhile(p => p.Code != 9 || p.Value != key).Skip(1).Select(p => p.Value).FirstOrDefault() ?? "";
            var version = Header("$ACADVER").Trim();
            if (version.Length > 0 && version is not ("AC1009" or "AC1015" or "AC1018" or "AC1021" or "AC1024" or "AC1027" or "AC1032"))
                throw new InvalidDataException("Unsupported DXF version: " + version);
            var unitCode = int.TryParse(Header("$INSUNITS"), NumberStyles.Integer, Culture, out var declared) ? declared : 0;
            var unit = sourceUnit ?? UnitFromCode(unitCode) ?? throw new CadDxfUnitRequiredException(unitCode);
            if (!Enum.IsDefined(unit) || unit == CadUnit.Unitless)
                throw new CadDxfUnitRequiredException(unitCode);
            _factor = CadUnitConversion.ToMillimeters(1, unit);
            _document = CadDocument.Create(Path.GetFileNameWithoutExtension(path));
            _document.DocumentSettings.SetUnit(unit);
        }

        // Keys are normalized the way CreateLayer stores names, so " A" and "A" are one layer and a blank name is layer 0.
        private LayerId Layer(string name)
        {
            name = Decode(name).Trim();
            if (name.Length == 0)
                name = "0";
            if (_layers.TryGetValue(name, out var id))
                return id;
            return _layers[name] = _document.Layers.Values.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase))?.Id
                ?? _document.CreateLayer(name, CadColor.White, CadLineWeight.Default);
        }

        private List<Record> Records(ArraySegment<Pair> contents)
        {
            var result = new List<Record>();
            for (var i = 0; i < contents.Count;)
            {
                _token.ThrowIfCancellationRequested();
                if (contents[i].Code != 0)
                {
                    i++;
                    continue;
                } // Groups before the first object belong to none.
                if (++_total > _limits.MaximumEntities)
                    throw new InvalidDataException("DXF exceeds its object budget.");
                var start = i + 1;
                i = start;
                while (i < contents.Count && contents[i].Code != 0)
                    i++;
                result.Add(new(contents[start - 1].Value, contents.Slice(start, i - start)));
            }
            return result;
        }

        private void ReadLayerTable(List<Record> tables)
        {
            foreach (var record in tables)
            {
                if (record.Type != "LAYER")
                    continue;
                var layer = _document.GetLayer(Layer(record.Get(2, "0")));
                var flags = record.Integer(70);
                layer.SetVisible(record.Number(62, 7) >= 0);
                layer.SetFrozen((flags & 1) != 0);
                layer.SetLocked((flags & 4) != 0);
                layer.SetColor(ReadColor(record));
                ReportColor(record, _report);
                ReadLayerLineType(layer, record);
                if (record.Find(370) is not null && record.Number(370) >= 0)
                    layer.SetLineWeight(new(record.Number(370) / 100));
            }
        }

        private static double FiniteScaled(double value, double factor)
        {
            var scaled = value * factor;
            return double.IsFinite(scaled) ? scaled : throw new ArgumentException("Scaled DXF coordinate is not finite.");
        }

        private CadPointD Point(Record r, int x = 10) => new(FiniteScaled(r.Number(x), _factor), FiniteScaled(r.Number(x + 10), _factor));

        private void ReadBlocks()
        {
            var blockRecords = Records(Section("BLOCKS"));
            string? active = null;
            foreach (var r in blockRecords)
            {
                if (r.Type == "BLOCK")
                {
                    active = Decode(r.Get(2)).Trim();
                    if (active.Length == 0 || _blockItems.ContainsKey(active))
                        throw new InvalidDataException("Invalid or duplicate block name.");
                    _blockItems[active] = [];
                    // *U blocks are anonymous copies (dynamic blocks, arrays) placed by ordinary INSERTs. Other * blocks are
                    // spaces or belong to DIMENSION/HATCH/TABLE objects, which are reported themselves.
                    if (!active.StartsWith('*') || IsAnonymousBlock(active))
                    {
                        CadPointD basePoint;
                        try { basePoint = Point(r); }
                        catch (ArgumentException) { throw new InvalidDataException("DXF block base point is out of finite range."); }
                        _blocks[active] = _document.CreateBlockDefinition(active, basePoint);
                    }
                }
                else if (r.Type == "ENDBLK")
                    active = null;
                else if (active is not null)
                    _blockItems[active].Add(r);
            }
            if (active is not null)
                throw new InvalidDataException("Unterminated DXF block.");
            foreach (var name in _blockItems.Keys.ToArray())
                _blockItems[name] = MergeLegacyPolylines(_blockItems[name]);
        }

        private (int Depth, long ExpandedInstances) CheckBlock(string name, HashSet<string> visiting)
        {
            _token.ThrowIfCancellationRequested();
            if (_blockStats.TryGetValue(name, out var completed))
                return completed;
            if (visiting.Count >= _limits.MaximumBlockDepth || !visiting.Add(name))
                throw new InvalidDataException("DXF block graph is cyclic or too deep.");
            var depth = 1;
            var expanded = 0L;
            foreach (var insert in _blockItems[name].Where(r => r.Type == "INSERT"))
            {
                var child = Decode(insert.Get(2)).Trim();
                if (_blockItems.ContainsKey(child))
                {
                    var childStats = CheckBlock(child, visiting);
                    depth = Math.Max(depth, 1 + childStats.Depth);
                    if (childStats.ExpandedInstances >= _limits.MaximumExpandedBlockInstances ||
                        expanded > _limits.MaximumExpandedBlockInstances - 1 - childStats.ExpandedInstances)
                    {
                        throw new InvalidDataException("DXF block graph exceeds the expanded block instance budget.");
                    }
                    expanded += 1 + childStats.ExpandedInstances;
                }
            }
            visiting.Remove(name);
            if (depth > _limits.MaximumBlockDepth)
                throw new InvalidDataException("DXF block graph is too deep.");
            return _blockStats[name] = (depth, expanded);
        }

        private void CheckModelSpaceExpansions(List<Record> modelEntities)
        {
            var expanded = 0L;
            foreach (var record in modelEntities)
            {
                if (record.Type != "INSERT")
                    continue;
                var name = Decode(record.Get(2)).Trim();
                if (!_blockStats.TryGetValue(name, out var stats))
                    continue;
                if (stats.ExpandedInstances >= _limits.MaximumExpandedBlockInstances ||
                    expanded > _limits.MaximumExpandedBlockInstances - 1 - stats.ExpandedInstances)
                {
                    throw new InvalidDataException("DXF block graph exceeds the expanded block instance budget.");
                }
                expanded += 1 + stats.ExpandedInstances;
            }
        }

        private void Restore(Record r, BlockId owner)
        {
            _token.ThrowIfCancellationRequested();
            if (r.Number(67) != 0)
            {
                // Viewport 1 is the paper sheet itself, which every initialized layout has; it is not content.
                if (r.Type != "VIEWPORT" || r.Get(69) != "1")
                    Count(_report, PaperSpaceContent);
                return;
            }
            // A 2D entity drawn with extrusion (0,0,-1) is a mirrored copy: AutoCAD's MIRROR produces it routinely.
            // Its OCS maps (x,y) to world (-x,y). LINE and SPLINE coordinates are already in world space.
            var normalX = r.Number(210);
            var normalY = r.Number(220);
            var normalZ = r.Number(230, 1);
            var planar = Math.Abs(normalX) < 1e-9 && Math.Abs(normalY) < 1e-9 && Math.Abs(Math.Abs(normalZ) - 1) < 1e-9;
            var mirrored = planar && normalZ < 0;
            if (r.Number(30) != 0 || r.Number(31) != 0 || r.Number(38) != 0 || r.Number(39) != 0 || !planar ||
               mirrored && r.Type is not ("LINE" or "SPLINE" or "CIRCLE" or "ARC" or "ELLIPSE" or "LWPOLYLINE"))
            {
                Count(_report, "3D/extrusion");
                return;
            }
            var ocsX = mirrored ? -1d : 1d;
            var layer = Layer(r.Get(8, "0"));
            CadEntity? entity = null;
            // An entity the model rejects is skipped and reported; only malformed numbers and file structure abort the import.
            // The Read* steps report and return null for an entity they skip.
            try
            {
                switch (r.Type)
                {
                    case "SPLINE":
                        entity = ReadSpline(r, layer);
                        break;
                    case "LINE":
                        entity = _document.AddLine(Point(r), Point(r, 11), layer);
                        break;
                    case "CIRCLE" or "ARC" when !(r.Number(40) > 0):
                        Count(_report, r.Type + " with zero or negative radius");
                        return;
                    case "CIRCLE":
                        entity = _document.AddCircle(Ocs(r, ocsX), r.Number(40) * _factor, layer);
                        break;
                    case "ELLIPSE":
                        entity = ReadEllipse(r, layer, mirrored);
                        break;
                    case "ARC":
                        entity = ReadArc(r, layer, mirrored, ocsX);
                        break;
                    case "LWPOLYLINE":
                        entity = ReadPolyline(r, layer, ocsX);
                        break;
                    case "TEXT":
                        entity = ReadText(r, layer);
                        break;
                    case "MTEXT":
                        entity = ReadMText(r, layer);
                        break;
                    case "HATCH":
                        entity = ReadHatch(r, layer);
                        break;
                    case "INSERT":
                        entity = ReadInsert(r, layer, owner);
                        break;
                    default:
                        Count(_report, r.Type);
                        return;
                }
            }
            catch (ArgumentException)
            {
                if (entity is not null)
                    _document.RemoveEntity(entity.Id);
                Count(_report, "Invalid " + r.Type);
                return;
            }
            if (entity is null)
                return;
            ApplyProperties(r, entity, layer, owner);
            _imported++;
        }

        private CadPointD Ocs(Record source, double ocsX) => new(FiniteScaled(ocsX * source.Number(10), _factor), FiniteScaled(source.Number(20), _factor));

        private CadEntity? ReadSpline(Record r, LayerId layer)
        {
            if (r.Values.Any(v => v.Code is 30 or 31 && Parse(v, r.Type) != 0))
            {
                Count(_report, "3D/extrusion");
                return null;
            }
            double[] Values(int code) => r.Values.Where(v => v.Code == code).Select(v => Parse(v, r.Type)).ToArray();
            var xs = Values(10);
            var ys = Values(20);
            var zs = Values(30);
            var knots = Values(40);
            var weights = Values(41);
            if (xs.Length != r.Integer(73) || ys.Length != xs.Length || zs.Length != 0 && zs.Length != xs.Length ||
                knots.Length != r.Integer(72) || weights.Length != 0 && weights.Length != xs.Length ||
                Values(11).Length != r.Integer(74) || Values(21).Length != r.Integer(74))
            {
                Count(_report, "Invalid SPLINE");
                return null;
            }
            var flags = r.Integer(70);
            var nurbs = new CadNurbsCurve(r.Integer(71), xs.Select((x, i) => new CadPointD(x * _factor, ys[i] * _factor)),
                knots, weights.Length == 0 ? null : weights, (flags & 2) != 0);
            return _document.AddSpline(new CadSplineGeometry(nurbs, (flags & 3) != 0), layer);
        }

        private CadEntity? ReadEllipse(Record r, LayerId layer, bool mirrored)
        {
            var major = Point(r, 11);
            var majorLength = major.DistanceTo(default);
            var ratio = r.Number(40);
            var ellipseStart = r.Number(41);
            var ellipseEnd = r.Number(42, Math.PI * 2);
            if (!double.IsFinite(majorLength) || majorLength <= CadGeometryTolerance.Absolute || ratio <= 0 || ratio > 1 ||
                ellipseEnd - ellipseStart > Math.PI * 2 + 1e-10 || ellipseEnd - ellipseStart < -Math.PI * 2 - 1e-10)
            {
                Count(_report, "Invalid ELLIPSE");
                return null;
            }
            var ellipseSweep = Math.Abs(ellipseEnd - ellipseStart) >= Math.PI * 2 - 1e-10
                ? Math.PI * 2
                : CadPlanarPrimitive.PositiveAngle(ellipseEnd - ellipseStart);
            // With a -Z normal the minor axis points the other way, so parameter t sits at world parameter -t.
            if (mirrored)
                ellipseStart = -(ellipseStart + ellipseSweep);
            if (ellipseSweep < 1e-12)
            {
                Count(_report, "Degenerate ELLIPSE");
                return null;
            }
            var ellipseRotation = Math.Atan2(major.Y, major.X);
            if (ellipseSweep >= Math.PI * 2 - 1e-10)
            {
                var ellipse = _document.AddEllipse(Point(r), majorLength, majorLength * ratio, layer);
                ellipse.SetRotation(ellipseRotation);
                return ellipse;
            }
            var ellipseArc = _document.AddEllipseArc(Point(r), majorLength, majorLength * ratio, ellipseStart, ellipseSweep, layer);
            ellipseArc.SetRotation(ellipseRotation);
            return ellipseArc;
        }

        private CadEntity? ReadArc(Record r, LayerId layer, bool mirrored, double ocsX)
        {
            var start = r.Number(50) * Math.PI / 180;
            var sweep = (((r.Number(51) - r.Number(50)) % 360 + 360) % 360) * Math.PI / 180;
            if (sweep < 1e-12)
            {
                Count(_report, "Degenerate ARC");
                return null;
            }
            // Mirroring maps OCS angle a to world angle pi-a, so the swept interval is reflected.
            if (mirrored)
                start = Math.PI - start - sweep;
            return _document.AddArc(Ocs(r, ocsX), r.Number(40) * _factor, start, sweep, layer);
        }

        private CadEntity? ReadPolyline(Record r, LayerId layer, double ocsX)
        {
            // Width is a display property; dropping the whole polyline lost board outlines and traces.
            // Import the centre line and report that the width was not kept.
            var wide = r.Values.Any(p => p.Code is 40 or 41 or 43 && Math.Abs(Parse(p, r.Type)) > 1e-12);
            var vertices = new List<(CadPointD Point, double Bulge)>();
            for (var i = 0; i < r.Values.Count; i++)
            {
                if (r.Values[i].Code != 10)
                    continue;
                var x = ocsX * Parse(r.Values[i], r.Type) * _factor;
                double? y = null;
                var bulge = 0d;
                for (var j = i + 1; j < r.Values.Count && r.Values[j].Code != 10; j++)
                {
                    if (r.Values[j].Code == 20)
                        y = Parse(r.Values[j], r.Type) * _factor;
                    if (r.Values[j].Code == 42)
                        bulge = ocsX * Parse(r.Values[j], r.Type);
                }
                if (y is null || !double.IsFinite(x) || !double.IsFinite(y.Value) || !double.IsFinite(bulge))
                {
                    Count(_report, "Invalid polyline");
                    return null;
                }
                vertices.Add((new(x, y.Value), bulge));
            }
            if (vertices.Count != r.Integer(90) || vertices.Count < 2)
            {
                Count(_report, "Invalid polyline");
                return null;
            }
            var closed = (r.Integer(70) & 1) != 0;
            CadEntity entity;
            if (vertices.All(v => Math.Abs(v.Bulge) < 1e-12))
                entity = _document.AddPolyline(vertices.Select(v => v.Point), closed, layer);
            else
            {
                var segments = new List<CadCompositePathSegment>();
                for (var i = 0; i < (closed ? vertices.Count : vertices.Count - 1); i++)
                {
                    var a = vertices[i];
                    var b = vertices[(i + 1) % vertices.Count].Point;
                    if (a.Point.DistanceTo(b) <= CadGeometryTolerance.Absolute)
                        continue;
                    if (Math.Abs(a.Bulge) < 1e-12)
                        segments.Add(new CadCompositeLineSegment(b));
                    else
                    {
                        var chord = b - a.Point;
                        var offset = (1 - a.Bulge * a.Bulge) / (4 * a.Bulge);
                        var center = new CadPointD((a.Point.X + b.X) / 2 - chord.Y * offset, (a.Point.Y + b.Y) / 2 + chord.X * offset);
                        segments.Add(new CadCompositeArcSegment(center, 4 * Math.Atan(a.Bulge)));
                    }
                }
                if (segments.Count == 0)
                {
                    Count(_report, "Invalid polyline");
                    return null;
                }
                entity = _document.AddCompositePath(vertices[0].Point, segments, closed, layer);
            }
            if (wide)
                Count(_report, "Polyline width omitted");
            return entity;
        }

        private CadEntity? ReadText(Record r, LayerId layer)
        {
            var widthFactor = r.Number(41, 1);
            var obliqueDegrees = r.Number(51);
            if (r.Integer(71) != 0 || !(widthFactor > 0) || Math.Abs(obliqueDegrees) >= 85)
            {
                Count(_report, "TEXT alignment/shape");
                return null;
            }
            if (!(r.Number(40) > 0))
            {
                Count(_report, "TEXT with zero or negative height");
                return null;
            }
            var hAlign = r.Integer(72);
            var vAlign = r.Integer(73);
            var content = TranslateControlCodes(Decode(r.Get(1)), _token);
            var height = r.Number(40) * _factor;
            var rotation = r.Number(50) * Math.PI / 180;
            var position = Point(r);
            if (hAlign != 0 || vAlign != 0)
            {
                var hasAlignPoint = r.Find(11) is not null || r.Find(21) is not null;
                if (hAlign is 3 or 5 && hasAlignPoint)
                {
                    var p2 = Point(r, 11);
                    var span = p2 - position;
                    if (r.Find(50) is null && span.Length > CadGeometryTolerance.Absolute)
                        rotation = Math.Atan2(span.Y, span.X);
                }
                else if (hasAlignPoint)
                {
                    var alignPoint = Point(r, 11);
                    var width = EstimateTextWidth(content, height) * widthFactor;
                    var dx = hAlign switch { 1 or 4 => -width * 0.5, 2 => -width, _ => 0.0 };
                    var dy = (hAlign == 4 || vAlign == 2) ? -height * 0.5 : (vAlign == 3 ? -height : 0.0);
                    position = OffsetRotated(alignPoint, dx, dy, rotation);
                }
            }
            StyleId? textStyleId = null;
            if (Math.Abs(widthFactor - 1.0) > 1e-9 || Math.Abs(obliqueDegrees) > 1e-9)
            {
                var obliqueRadians = obliqueDegrees * Math.PI / 180.0;
                var key = (Math.Round(widthFactor, 9), Math.Round(obliqueRadians, 9));
                if (!_textStyles.TryGetValue(key, out var styleId))
                {
                    styleId = _document.CreateTextStyle(
                        $"DXF Text {_textStyles.Count + 1}",
                        "Meiryo",
                        height,
                        widthFactor,
                        obliqueRadians);
                    _textStyles[key] = styleId;
                }
                textStyleId = styleId;
            }
            var text = _document.AddText(content, position, height, rotation, layer, textStyleId: textStyleId);
            Count(_report, "TEXT font substituted");
            return text;
        }

        private CadEntity? ReadMText(Record r, LayerId layer)
        {
            var rawHeight = r.Number(40, 2.5);
            if (!(rawHeight > 0))
            {
                Count(_report, "MTEXT with zero or negative height");
                return null;
            }
            var raw = new StringBuilder();
            foreach (var p in r.Values)
            {
                if (p.Code == 3)
                {
                    _token.ThrowIfCancellationRequested();
                    raw.Append(p.Value);
                }
            }
            raw.Append(r.Get(1));
            var content = TranslateControlCodes(StripMTextFormatting(raw.ToString(), _token), _token);
            if (string.IsNullOrEmpty(content))
                return null;

            var height = rawHeight * _factor;
            // Group 50 and the direction vector 11/21 both give the rotation; the DXF reference says the last one wins.
            var rotationGroup = -1;
            var directionGroup = -1;
            for (var i = 0; i < r.Values.Count; i++)
            {
                if (r.Values[i].Code == 50)
                    rotationGroup = i;
                else if (r.Values[i].Code is 11 or 21)
                    directionGroup = i;
            }
            double rotation;
            if (rotationGroup > directionGroup)
                rotation = r.Number(50) * Math.PI / 180;
            else if (directionGroup >= 0)
            {
                var dxVec = r.Number(11);
                var dyVec = r.Number(21);
                rotation = (Math.Abs(dxVec) > 1e-12 || Math.Abs(dyVec) > 1e-12) ? Math.Atan2(dyVec, dxVec) : 0;
            }
            else
                rotation = 0;

            // Attachment 1-9 runs from top left to bottom right; any other value is read as the default, top left.
            var attachment = r.Integer(71, 1) is var a and >= 1 and <= 9 ? a : 1;
            var lines = content.Split('\n');
            // Group 42 is the width the writing application laid the text out at; without it the width is estimated as
            // the renderer will draw it. Group 41, the reference rectangle, moves nothing: each line is justified inside
            // it by the attachment point, so a centred line is centred on the insertion point and a right-aligned one
            // ends there, however wide the rectangle.
            var measuredWidth = r.Number(42) * _factor;
            var blockWidth = double.IsFinite(measuredWidth) && measuredWidth > 0
                ? measuredWidth
                : lines.Max(line => EstimateTextWidth(line, height));
            // The model anchors text at the bottom left of the whole block and stacks its lines upwards (CadText.TextBounds),
            // so the attachment point is moved to that corner: a top row sits the whole block above it, a middle row half.
            var blockHeight = height * TextLinePitch * lines.Length;
            var dx = ((attachment - 1) % 3) switch
            {
                1 => -blockWidth * 0.5,
                2 => -blockWidth,
                _ => 0.0
            };
            var dy = ((attachment - 1) / 3) switch
            {
                0 => -blockHeight,
                1 => -blockHeight * 0.5,
                _ => 0.0
            };
            var position = OffsetRotated(Point(r), dx, dy, rotation);
            var text = _document.AddText(content, position, height, rotation, layer);
            Count(_report, "TEXT font substituted");
            return text;
        }

        // Line pitch of imported text, in text heights. It has no text style, so the renderer lays it out in Meiryo
        // (Direct2DTextServices), whose lines are 1.5 em apart at an em of CadText.FontSizeScale heights.
        private const double TextLinePitch = 1.5 * CadText.FontSizeScale;

        private static CadPointD OffsetRotated(CadPointD origin, double dx, double dy, double rotation)
        {
            if (dx == 0 && dy == 0)
                return origin;
            var cos = Math.Cos(rotation);
            var sin = Math.Sin(rotation);
            return new CadPointD(origin.X + dx * cos - dy * sin, origin.Y + dx * sin + dy * cos);
        }

        private CadEntity? ReadHatch(Record r, LayerId layer)
        {
            var values = r.Values;
            var count = values.Count;
            var idx = -1;
            var loopCount = 0;
            for (var i = 0; i < count; i++)
            {
                if (values[i].Code == 91)
                {
                    loopCount = (int)Math.Truncate(Parse(values[i], r.Type));
                    idx = i + 1;
                    break;
                }
            }
            if (idx < 0 || loopCount <= 0)
            {
                Count(_report, "HATCH");
                return null;
            }

            // Counts come from the file: never reserve more entries than there are groups left to fill them.
            var contours = new List<CadRegionContour>(Math.Min(loopCount, count - idx));
            for (var loop = 0; loop < loopCount; loop++)
            {
                while (idx < count && values[idx].Code != 92)
                    idx++;
                if (idx >= count)
                {
                    Count(_report, "HATCH");
                    return null;
                }
                var flags = (int)Math.Truncate(Parse(values[idx++], r.Type));
                var edges = new List<CadPlanarPrimitive>();
                if ((flags & 2) != 0)
                {
                    // Polyline boundary path
                    var vertexCount = 0;
                    while (idx < count && values[idx].Code is 72 or 73 or 93)
                    {
                        if (values[idx].Code == 93)
                            vertexCount = (int)Math.Truncate(Parse(values[idx], r.Type));
                        idx++;
                    }
                    if (vertexCount < 2)
                    {
                        Count(_report, "HATCH");
                        return null;
                    }
                    var verts = new List<(CadPointD Point, double Bulge)>(Math.Min(vertexCount, count - idx));
                    for (var v = 0; v < vertexCount; v++)
                    {
                        while (idx < count && values[idx].Code != 10 && values[idx].Code is not (97 or 92 or 75 or 76 or 98 or 450 or 470))
                            idx++;
                        if (idx >= count || values[idx].Code != 10)
                            break;
                        var x = FiniteScaled(Parse(values[idx++], r.Type), _factor);
                        var y = 0d;
                        var bulge = 0d;
                        if (idx < count && values[idx].Code == 20)
                            y = FiniteScaled(Parse(values[idx++], r.Type), _factor);
                        if (idx < count && values[idx].Code == 42)
                            bulge = Parse(values[idx++], r.Type);
                        verts.Add((new CadPointD(x, y), bulge));
                    }
                    if (verts.Count < 2)
                    {
                        Count(_report, "HATCH");
                        return null;
                    }
                    for (var v = 0; v < verts.Count; v++)
                    {
                        var a = verts[v];
                        var b = verts[(v + 1) % verts.Count].Point;
                        if (a.Point.DistanceTo(b) <= CadGeometryTolerance.Absolute)
                            continue;
                        if (Math.Abs(a.Bulge) < 1e-12)
                            edges.Add(CadPlanarPrimitive.Line(a.Point, b));
                        else
                        {
                            var chord = b - a.Point;
                            var offset = (1 - a.Bulge * a.Bulge) / (4 * a.Bulge);
                            var center = new CadPointD(
                                (a.Point.X + b.X) * 0.5 - chord.Y * offset,
                                (a.Point.Y + b.Y) * 0.5 + chord.X * offset);
                            var radius = center.DistanceTo(a.Point);
                            var startAngle = Math.Atan2(a.Point.Y - center.Y, a.Point.X - center.X);
                            edges.Add(CadPlanarPrimitive.Arc(center, radius, startAngle, 4 * Math.Atan(a.Bulge)));
                        }
                    }
                }
                else
                {
                    // Edge boundary path
                    if (idx >= count || values[idx].Code != 93)
                    {
                        Count(_report, "HATCH");
                        return null;
                    }
                    var edgeCount = (int)Math.Truncate(Parse(values[idx++], r.Type));
                    for (var e = 0; e < edgeCount; e++)
                    {
                        while (idx < count && values[idx].Code != 72 && values[idx].Code is not (97 or 92 or 75 or 76 or 98 or 450 or 470))
                            idx++;
                        if (idx >= count || values[idx].Code != 72)
                        {
                            Count(_report, "HATCH");
                            return null;
                        }
                        var edgeType = (int)Math.Truncate(Parse(values[idx++], r.Type));
                        var edgeStartIdx = idx;
                        while (idx < count && values[idx].Code is not (72 or 97 or 92 or 75 or 76 or 98 or 450 or 470))
                            idx++;
                        var slice = values.Slice(edgeStartIdx, idx - edgeStartIdx);
                        var edgeRec = new Record("HATCH", slice);
                        switch (edgeType)
                        {
                            case 1:
                                var p0 = new CadPointD(FiniteScaled(edgeRec.Number(10), _factor), FiniteScaled(edgeRec.Number(20), _factor));
                                var p1 = new CadPointD(FiniteScaled(edgeRec.Number(11), _factor), FiniteScaled(edgeRec.Number(21), _factor));
                                if (p0.DistanceTo(p1) > CadGeometryTolerance.Absolute)
                                    edges.Add(CadPlanarPrimitive.Line(p0, p1));
                                break;
                            case 2:
                                if (!TryReadHatchCircularArcEdge(edgeRec, edges))
                                {
                                    Count(_report, "HATCH");
                                    return null;
                                }
                                break;
                            case 3:
                                if (!TryReadHatchEllipseArcEdge(edgeRec, edges))
                                {
                                    Count(_report, "HATCH");
                                    return null;
                                }
                                break;
                            default:
                                Count(_report, "HATCH");
                                return null;
                        }
                    }
                }

                // Skip source boundary object references (code 97 + handles 330)
                if (idx < count && values[idx].Code == 97)
                {
                    idx++;
                    while (idx < count && values[idx].Code == 330)
                        idx++;
                }

                if (edges.Count > 0)
                    contours.Add(new CadRegionContour(edges));
            }

            if (contours.Count == 0)
            {
                Count(_report, "HATCH");
                return null;
            }

            var hasExplicitColor = r.Get(420).Length > 0 || r.Integer(62, 256) is not (0 or 256);
            var fillColor = hasExplicitColor ? ReadColor(r) : _document.GetLayer(layer).Color;
            if (r.Find(440) is not null)
            {
                var tr = r.Integer(440);
                if ((tr & unchecked((int)0xFF000000)) == 0x02000000)
                {
                    // 0x020000TT: TT is the opacity, 0 fully transparent and 255 opaque (AutoCAD, ODA, ezdxf).
                    var alpha = (byte)(tr & 0xFF);
                    fillColor = CadColor.FromArgb(alpha, fillColor.R, fillColor.G, fillColor.B);
                }
            }

            var patternName = Decode(r.Get(2, "SOLID")).Trim();
            var isSolid = r.Integer(70, 1) == 1 || patternName.Equals("SOLID", StringComparison.OrdinalIgnoreCase);
            // The pattern and gradient are read in full first: a bad value then skips the hatch before anything is added
            // to the document. A gradient is a solid hatch with gradient groups (450 = 1) at the end of AcDbHatch.
            var tail = new Record(r.Type, values.Slice(idx));
            var gradient = isSolid ? ReadHatchGradient(tail, fillColor) : null;
            var pattern = isSolid ? null : ReadHatchPattern(tail, patternName);
            var region = _document.AddRegion(contours, layer);
            try
            {
                region.SetFillStyleInternal(
                    gradient is not null ? GradientFillStyle(gradient, CadGradientFillLayout.GetFrameBounds(region)) :
                    pattern is null ? SolidFillStyle(fillColor) :
                    HatchFillStyle(pattern, fillColor, region.Bounds));
            }
            catch
            {
                _document.RemoveEntity(region.Id);
                throw;
            }
            return region;
        }

        /// <summary>
        /// The gradient groups of a HATCH tail, or null when there are none or they say solid (450 = 0). Each colour is a
        /// 463 value followed by its ACI (63) and true colour (421); the true colour wins, and colours past the second
        /// are ignored. A missing second colour (a one-colour gradient, 452 = 1, may leave it out) blends the first
        /// towards black or white by the tint (462), as AutoCAD's GFCLRLUM: 0 is black, 0.5 the colour itself, 1 white.
        /// Both colours take the hatch's opacity (440). A colour value out of range is substituted and reported, as a bad
        /// ACI elsewhere is, so it cannot stop the import.
        /// </summary>
        private DxfGradient? ReadHatchGradient(Record tail, CadColor fillColor)
        {
            var values = tail.Values;
            var start = 0;
            while (start < values.Count && values[start].Code != 450)
                start++;
            if (start == values.Count || Parse(values[start], tail.Type) != 1)
                return null;
            double angle = 0, shift = 0, tint = 1;
            var name = "LINEAR";
            var colors = new (double? Aci, double? Rgb)[2];
            var color = -1;
            for (var i = start + 1; i < values.Count && values[i].Code < 1000; i++)
            {
                var pair = values[i];
                switch (pair.Code)
                {
                    case 460: angle = Parse(pair, tail.Type); break;
                    case 461: shift = Parse(pair, tail.Type); break;
                    case 462: tint = Parse(pair, tail.Type); break;
                    case 463: color++; break;
                    case 63 or 421:
                        // A writer that leaves out 463 starts the next colour with its first repeated group.
                        if (color < 0 || color < colors.Length && (pair.Code == 63 ? colors[color].Aci : colors[color].Rgb) is not null)
                            color++;
                        var value = Math.Truncate(Parse(pair, tail.Type));
                        if (color < colors.Length)
                            colors[color] = pair.Code == 63 ? colors[color] with { Aci = value } : colors[color] with { Rgb = value };
                        break;
                    case 470: name = Decode(pair.Value).Trim(); break;
                }
            }
            CadColor? Color((double? Aci, double? Rgb) entry)
            {
                // A true colour is a 32-bit value whose low 24 bits are the colour (writers may set the high byte); the sign
                // of an ACI only turns its layer off. A value out of those ranges is substituted.
                var rgb = entry.Rgb is >= int.MinValue and <= uint.MaxValue ? (long?)entry.Rgb.Value : null;
                var aci = entry.Aci is { } index && Math.Abs(index) is >= 1 and <= 255 ? (int?)Math.Abs(index) : null;
                if (entry.Rgb is not null && rgb is null || rgb is null && entry.Aci is not null && aci is null)
                    Count(_report, "ACI color substituted");
                return rgb is { } value ? CadColor.FromArgb(fillColor.A, (byte)(value >> 16), (byte)(value >> 8), (byte)value)
                    : aci is { } valid ? WithAlpha(CadDxfAciPalette.ToColor(valid), fillColor.A)
                    : null;
            }
            var color1 = Color(colors[0]) ?? fillColor;
            // 452 (one colour) and 462 (its tint) only tell the dialog how the second colour was chosen; the colour
            // drawn is the one stored, as AutoCAD writes it for one-colour gradients too. The tint stands in for a
            // second colour the writer left out.
            var color2 = Color(colors[1]) ?? Tint(color1, double.IsFinite(tint) ? Math.Clamp(tint, 0, 1) : 1);
            return new DxfGradient(name.Length == 0 ? "LINEAR" : name, angle, shift, color1, color2);
        }

        private static CadColor WithAlpha(CadColor color, byte alpha) => CadColor.FromArgb(alpha, color.R, color.G, color.B);

        private static CadColor Tint(CadColor color, double tint)
        {
            var (target, amount) = tint < 0.5 ? (0.0, 1 - tint * 2) : (255.0, tint * 2 - 1);
            byte Blend(byte channel) => (byte)Math.Round(channel + (target - channel) * amount);
            return CadColor.FromArgb(color.A, Blend(color.R), Blend(color.G), Blend(color.B));
        }

        private StyleId GradientFillStyle(DxfGradient gradient, CadRectD frame)
        {
            var (kind, stops, angle, scale, isCentered, origin, isExact) = ImportedGradient(gradient, frame);
            if (!isExact)
                Count(_report, GradientApproximated);
            // Hatches of one gradient share its style. The angle and scale are matched within a tolerance far below what
            // can be seen: a linear gradient's angle in its frame comes from the drawing's angle through that frame's
            // proportions, which leaves each frame different last digits, and this app's export rounds the drawing angle.
            // The key holds every other value, and the angle's bucket of that tolerance, so lookups stay constant time.
            var key = string.Create(Culture,
                $"{kind}|{isCentered}|{origin.X:R}|{origin.Y:R}|{string.Join(";", stops.Select(stop => stop.Offset.ToString("R", Culture) + ":" + stop.Color))}");
            if (!_gradientFillStyles.TryGetValue(key, out var buckets))
                _gradientFillStyles[key] = buckets = [];
            var bucket = (long)Math.Floor(angle / GradientMatchTolerance);
            for (var near = bucket - 1; near <= bucket + 1; near++)
            {
                if (!buckets.TryGetValue(near, out var styles))
                    continue;
                foreach (var style in styles)
                {
                    if (Math.Abs(style.Angle - angle) <= GradientMatchTolerance && Math.Abs(style.Scale - scale) <= GradientMatchTolerance * 10 * scale)
                        return style.Id;
                }
            }
            var id = _document.CreateGradientFillStyle($"DXF-Gradient-{gradient.Name}-{_imported}", kind, stops, angle, scale, origin, isCentered);
            if (!buckets.TryGetValue(bucket, out var list))
                buckets[bucket] = list = [];
            list.Add((angle, scale, id));
            return id;
        }

        private StyleId SolidFillStyle(CadColor color)
        {
            if (!_solidFillStyles.TryGetValue(color, out var id))
            {
                id = _document.CreateSolidFillStyle($"DXF-Fill-{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}", color);
                _solidFillStyles[color] = id;
            }
            return id;
        }

        /// <summary>A HATCH pattern in the model's terms: lines in the pattern's own frame, and where and how they are placed.</summary>
        private sealed record ImportedHatchPattern(string Name, IReadOnlyList<CadHatchLineDefinition> Lines, double Scale, double Angle, CadPointD Origin);

        /// <summary>
        /// HATCH stores its pattern lines as drawn: in drawing units, already multiplied by the scale (group 41), turned by
        /// the angle (group 52, degrees) and laid through the hatch origin. They are taken back to the pattern's own frame,
        /// in millimetres, with the first line's base point as the origin, so that the fill style applies scale, angle and
        /// origin once, as the renderer does. A HATCH without definition lines gets a pattern chosen by its name.
        /// </summary>
        private ImportedHatchPattern ReadHatchPattern(Record tail, string name)
        {
            name = name.Length == 0 ? "ANSI31" : name;
            var scale = tail.Number(41, 1);
            if (!(scale > 0))
                scale = 1;
            var angle = tail.Number(52) * Math.PI / 180;
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            double Local(double value) => double.IsFinite(value) ? value : throw new ArgumentException("HATCH pattern value is not finite.");
            CadVectorD Unturn(CadVectorD v) => new(Local((v.X * cos + v.Y * sin) / scale), Local((v.Y * cos - v.X * sin) / scale));
            var values = tail.Values;
            var i = 0;
            while (i < values.Count && values[i].Code != 78)
                i++;
            var count = i < values.Count ? tail.Integer(78) : 0;
            var lines = new List<CadHatchLineDefinition>();
            CadPointD? origin = null;
            for (var read = 0; read < count && ++i < values.Count && values[i].Code == 53; read++)
            {
                _token.ThrowIfCancellationRequested();
                var start = i;
                while (i + 1 < values.Count && values[i + 1].Code is 43 or 44 or 45 or 46 or 79 or 49)
                    i++;
                var line = new Record(tail.Type, values.Slice(start, i + 1 - start));
                var basePoint = new CadPointD(FiniteScaled(line.Number(43), _factor), FiniteScaled(line.Number(44), _factor));
                origin ??= basePoint;
                var offset = Unturn(new CadVectorD(FiniteScaled(line.Number(45), _factor), FiniteScaled(line.Number(46), _factor)));
                // A line with no offset is a single line, which a repeating pattern cannot hold.
                if (offset.Length <= CadGeometryTolerance.Absolute)
                    continue;
                var dashes = line.Values.Where(p => p.Code == 49).Select(p => Local(FiniteScaled(Parse(p, tail.Type), _factor) / scale)).ToArray();
                lines.Add(new(
                    // AutoCAD writes 75 for 45 + 30 as 74.99999999999999; the pattern keeps the angle it was defined with.
                    Math.Round(line.Number(53) - tail.Number(52), 9),
                    CadPointD.Origin + Unturn(basePoint - origin.Value),
                    offset,
                    dashes));
            }
            if (lines.Count > 0)
                return new(name, lines, scale, angle, origin!.Value);
            // Without definition lines the pattern is guessed from its name, in drawing units like real ones, through the origin.
            var spacing = 5 * _factor;
            var guessed = name.ToUpperInvariant() switch
            {
                "ANSI37" or "CROSS" or "NET" => CadHatchPatternLines.Grid(spacing),
                "HORIZ" or "LINE" => CadHatchPatternLines.Horizontal(spacing),
                "VERT" => CadHatchPatternLines.Vertical(spacing),
                _ => CadHatchPatternLines.Diagonal45(spacing)
            };
            return new(name, guessed, scale, angle, CadPointD.Origin);
        }

        private StyleId HatchFillStyle(ImportedHatchPattern pattern, CadColor color, CadRectD bounds)
        {
            if (!_hatchPatterns.TryGetValue(pattern.Name, out var candidates))
                _hatchPatterns[pattern.Name] = candidates = [];
            var existing = candidates.Where(id => SameLines(_document.HatchPatterns[id].Lines, pattern.Lines)).Select(id => (HatchPatternId?)id);
            if (existing.FirstOrDefault() is not { } patternId)
            {
                // One name can carry other lines, as user-defined (_USER) hatches of other spacings do; the names stay
                // distinct so that tools picking a pattern by name are not left with an ambiguous one.
                var name = candidates.Count == 0 ? $"DXF-{pattern.Name}" : $"DXF-{pattern.Name}-{candidates.Count + 1}";
                patternId = _document.CreateHatchPattern(name, pattern.Lines);
                candidates.Add(patternId);
            }
            // The renderer lays the pattern origin at the top left of the bounds plus HatchOrigin (Direct2DHatchRenderer.ResolveOrigin).
            var origin = new CadPointD(pattern.Origin.X - bounds.MinX, pattern.Origin.Y - bounds.MaxY);
            return _document.CreateHatchFillStyle(
                $"DXF-Hatch-{pattern.Name}-{_imported}",
                patternId,
                color,
                hatchScale: pattern.Scale,
                hatchAngle: pattern.Angle,
                hatchOrigin: double.IsFinite(origin.X) && double.IsFinite(origin.Y) ? origin : null);
        }

        // Hatches of one pattern at other scales or angles give back its lines up to rounding.
        private static bool SameLines(IReadOnlyList<CadHatchLineDefinition> a, IReadOnlyList<CadHatchLineDefinition> b)
        {
            if (a.Count != b.Count)
                return false;
            for (var i = 0; i < a.Count; i++)
            {
                var tolerance = 1e-9 * Math.Max(1, a[i].Offset.Length);
                // A file gives a line angle only as the difference of two angles, each of which a writer may wrap.
                if (Math.Abs(Math.IEEERemainder(a[i].Angle - b[i].Angle, 360)) > 1e-9 ||
                    a[i].Origin.DistanceTo(b[i].Origin) > tolerance ||
                    (a[i].Offset - b[i].Offset).Length > tolerance ||
                    a[i].DashPattern.Count != b[i].DashPattern.Count ||
                    a[i].DashPattern.Where((dash, j) => Math.Abs(dash - b[i].DashPattern[j]) > tolerance).Any())
                    return false;
            }
            return true;
        }

        private bool TryReadHatchCircularArcEdge(Record edgeRec, List<CadPlanarPrimitive> edges)
        {
            var center = new CadPointD(FiniteScaled(edgeRec.Number(10), _factor), FiniteScaled(edgeRec.Number(20), _factor));
            var radius = edgeRec.Number(40) * _factor;
            if (!(radius > 0))
                return false;
            var ccw = edgeRec.Integer(73, 1) != 0;
            var rawStart = edgeRec.Number(50);
            var rawEnd = edgeRec.Number(51, 360);
            var aDeg = ccw ? rawStart : 360 - rawEnd;
            var bDeg = ccw ? rawEnd : 360 - rawStart;
            var deltaDeg = WrapSweepDegrees(bDeg - aDeg);
            if (deltaDeg > 360)
                deltaDeg %= 360;
            if (deltaDeg <= 1e-6)
                deltaDeg = 360;
            var sweepRad = deltaDeg * Math.PI / 180;
            // The remainder is exact and leaves angles within one turn unchanged; it only keeps a huge one in range.
            var startRad = (ccw ? aDeg : bDeg) % 360 * Math.PI / 180;
            edges.Add(CadPlanarPrimitive.Arc(center, radius, startRad, ccw ? sweepRad : -sweepRad));
            return true;
        }

        private bool TryReadHatchEllipseArcEdge(Record edgeRec, List<CadPlanarPrimitive> edges)
        {
            var center = new CadPointD(FiniteScaled(edgeRec.Number(10), _factor), FiniteScaled(edgeRec.Number(20), _factor));
            var major = new CadVectorD(FiniteScaled(edgeRec.Number(11), _factor), FiniteScaled(edgeRec.Number(21), _factor));
            var rx = major.Length;
            var ratio = edgeRec.Number(40);
            var ry = rx * ratio;
            if (!(rx > 0) || !(ry > 0))
                return false;
            var rotation = Math.Atan2(major.Y, major.X);
            var ccw = edgeRec.Integer(73, 1) != 0;
            var rawStart = edgeRec.Number(50);
            var rawEnd = edgeRec.Number(51, 360);
            var aDeg = ccw ? rawStart : 360 - rawEnd;
            var bDeg = ccw ? rawEnd : 360 - rawStart;
            var deltaDeg = WrapSweepDegrees(bDeg - aDeg);
            var isFull = deltaDeg >= 360 - 1e-6;
            var aPol = aDeg % 360 * Math.PI / 180;
            var bPol = bDeg % 360 * Math.PI / 180;
            var aParam = Math.Atan2(Math.Sin(aPol) / ratio, Math.Cos(aPol));
            var bParam = Math.Atan2(Math.Sin(bPol) / ratio, Math.Cos(bPol));
            var sweep = isFull ? Math.PI * 2 : CadPlanarPrimitive.PositiveAngle(bParam - aParam);
            if (sweep <= 1e-9)
                sweep = Math.PI * 2;
            var startParam = ccw ? aParam : bParam;
            edges.Add(CadPlanarPrimitive.EllipseArc(center, rx, ry, rotation, startParam, ccw ? sweep : -sweep));
            return true;
        }

        /// <summary>
        /// Wraps a non-positive sweep into (0, 360] in one step, as adding 360 until it is positive would. The angles
        /// come from the file, and a loop never ends for a huge finite one (-1e20 + 360 == -1e20).
        /// </summary>
        private static double WrapSweepDegrees(double deltaDeg) => deltaDeg > 0 ? deltaDeg : deltaDeg % 360 + 360;

        private CadEntity? ReadInsert(Record r, LayerId layer, BlockId owner)
        {
            if (r.Integer(70, 1) != 1 || r.Integer(71, 1) != 1)
            {
                Count(_report, "INSERT array (MINSERT)");
                return null;
            }
            var blockName = Decode(r.Get(2)).Trim();
            if (!_blocks.TryGetValue(blockName, out var definition))
            {
                Count(_report, blockName.StartsWith('*') ? "INSERT of a special anonymous block" : "INSERT of a missing block");
                return null;
            }
            return _document.AddBlockReference(
                definition,
                Point(r),
                layer,
                rotationRadians: r.Number(50) * Math.PI / 180,
                scaleX: r.Number(41, 1),
                scaleY: r.Number(42, 1),
                ownerBlockId: owner,
                refreshBounds: false);
        }

        private void ApplyProperties(Record r, CadEntity entity, LayerId layer, BlockId owner)
        {
            if (entity.OwnerBlockId != owner)
                _document.MoveEntityToBlock(entity.Id, owner);
            entity.SetVisible(r.Integer(60) == 0);
            ReportColor(r, _report);
            // A graphic style holds both the colour and the line type, so an explicit colour also fixes the line type.
            var (lineType, followsLayer) = EntityLineType(r, layer, owner);
            var color62 = Math.Truncate(r.Number(62, 256));
            if (r.Get(420).Length > 0 || color62 is not (0 or 256))
            {
                (entity as ICadGraphicStyledEntity)?.SetGraphicStyleInternal(GraphicStyle(ReadColor(r), lineType.Id));
                entity.SetColorSource(CadColorSource.Explicit);
            }
            else
            {
                if (color62 == 0)
                    entity.SetColorSource(CadColorSource.ByBlock);
                // Its own line type needs a style unless the layer gives the same one; on layer 0 in a block the layer is
                // the reference's (Direct2DBlockReferenceStyleResolver.ResolveChildStroke), so it always does. The style's
                // colour is not drawn for a ByLayer or ByBlock entity; it is the layer's in case that changes.
                if (!followsLayer && (lineType.Id != _layerLineTypes.GetValueOrDefault(layer, ContinuousLineType).Id ||
                                      layer == LayerId.Default && owner != BlockId.ModelSpace))
                    (entity as ICadGraphicStyledEntity)?.SetGraphicStyleInternal(GraphicStyle(_document.GetLayer(layer).Color, lineType.Id));
            }
            if (r.Find(370) is not null && r.Number(370) >= 0)
                entity.SetLineWeight(new(r.Number(370) / 100));
            entity.SetStrokeStyle(entity.StrokeStyle with { DashStyle = lineType.DashStyle });
        }
    }

    // Meiryo's average advance over printable ASCII, in em; its East Asian wide characters advance a whole em.
    private const double NarrowAdvanceEm = 0.6;

    /// <summary>
    /// The width one line of imported text will be drawn at, which the import cannot measure: it has no text style, so
    /// the renderer uses Meiryo at an em of <see cref="CadText.FontSizeScale"/> heights. A surrogate pair is one character
    /// and combining marks and format characters take no room.
    /// </summary>
    internal static double EstimateTextWidth(string line, double height)
    {
        var ems = 0.0;
        foreach (var rune in line.EnumerateRunes())
        {
            ems += Rune.GetUnicodeCategory(rune) switch
            {
                UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format => 0.0,
                _ => IsEastAsianWide(rune.Value) ? 1.0 : NarrowAdvanceEm
            };
        }
        return ems * height * CadText.FontSizeScale;
    }

    // East Asian Width W and F (UAX #11) for the blocks CAD text uses: hangul, CJK punctuation and ideographs (with
    // the supplementary planes), kana, fullwidth forms and the emoji blocks. Halfwidth katakana stays narrow.
    private static bool IsEastAsianWide(int c) => c is
        >= 0x1100 and <= 0x115F or
        >= 0x2E80 and <= 0x303E or
        >= 0x3041 and <= 0x33FF or
        >= 0x3400 and <= 0x4DBF or
        >= 0x4E00 and <= 0x9FFF or
        >= 0xA000 and <= 0xA4CF or
        >= 0xA960 and <= 0xA97F or
        >= 0xAC00 and <= 0xD7A3 or
        >= 0xF900 and <= 0xFAFF or
        >= 0xFE10 and <= 0xFE19 or
        >= 0xFE30 and <= 0xFE6F or
        >= 0xFF00 and <= 0xFF60 or
        >= 0xFFE0 and <= 0xFFE6 or
        >= 0x1F300 and <= 0x1F64F or
        >= 0x1F900 and <= 0x1F9FF or
        >= 0x20000 and <= 0x3FFFD;

    internal static string StripMTextFormatting(string input, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;
        var sb = new StringBuilder(input.Length);
        // The next ';' at or after a position, remembered so that codes missing their ';' do not each search to the end
        // of the text again: chained codes made that quadratic. -1 once none is left, -2 before the first search.
        var semicolon = -2;
        int NextSemicolon(int from)
        {
            if (semicolon != -1 && semicolon < from)
                semicolon = input.IndexOf(';', from);
            return semicolon;
        }
        var steps = 0;
        for (var i = 0; i < input.Length; i++)
        {
            if ((++steps & 0xFFF) == 0)
                token.ThrowIfCancellationRequested();
            var c = input[i];
            if (c is '{' or '}')
                continue;
            if (c == '\\' && i + 1 < input.Length)
            {
                var next = input[++i];
                switch (next)
                {
                    case '\\':
                    case '{':
                    case '}':
                        sb.Append(next);
                        break;
                    case 'P':
                        sb.Append('\n');
                        break;
                    case '~':
                        sb.Append(' ');
                        break;
                    case 'L':
                    case 'l':
                    case 'O':
                    case 'o':
                    case 'K':
                    case 'k':
                        break;
                    case 'S':
                        var stackEnd = NextSemicolon(i + 1);
                        if (stackEnd >= 0)
                        {
                            sb.Append(input.Substring(i + 1, stackEnd - i - 1).Replace('^', '/').Replace('#', '/'));
                            i = stackEnd;
                        }
                        break;
                    case 'f':
                    case 'F':
                    case 'H':
                    case 'C':
                    case 'c':
                    case 'W':
                    case 'Q':
                    case 'T':
                    case 'A':
                    case 'p':
                        var codeEnd = NextSemicolon(i + 1);
                        if (codeEnd >= 0)
                            i = codeEnd;
                        break;
                    case 'U':
                    case 'u':
                        if (i + 5 < input.Length && input[i + 1] == '+' &&
                            int.TryParse(input.AsSpan(i + 2, 4), NumberStyles.HexNumber, Culture, out var codeUnit))
                        {
                            sb.Append((char)codeUnit);
                            i += 5;
                            break;
                        }
                        sb.Append(next);
                        break;
                    case 'M':
                    case 'm':
                        if (i + 6 < input.Length && input[i + 1] == '+' &&
                            input[i + 2] is >= '1' and <= '5' &&
                            int.TryParse(input.AsSpan(i + 3, 4), NumberStyles.HexNumber, Culture, out var mbcsValue))
                        {
                            var decoded = TryDecodeMbcs(input[i + 2], mbcsValue);
                            if (decoded is not null)
                                sb.Append(decoded);
                            else
                                sb.Append(input, i - 1, 8);
                            i += 6;
                            break;
                        }
                        sb.Append(next);
                        break;
                    default:
                        sb.Append(next);
                        break;
                }
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Replaces the AutoCAD %% control codes TEXT and MTEXT store: %%c, %%d and %%p are the diameter, degree and
    /// plus-minus signs, %%% a percent sign and %%nnn the character with that decimal code. The %%o, %%u and %%k
    /// overline, underline and strike-through toggles have no counterpart and are dropped; any other %% is kept.
    /// </summary>
    internal static string TranslateControlCodes(string input, CancellationToken token = default)
    {
        var first = input.IndexOf("%%", StringComparison.Ordinal);
        if (first < 0)
            return input;
        var sb = new StringBuilder(input.Length);
        sb.Append(input, 0, first);
        for (var i = first; i < input.Length; i++)
        {
            if ((i & 0xFFF) == 0)
                token.ThrowIfCancellationRequested();
            var c = input[i];
            if (c != '%' || i + 2 >= input.Length || input[i + 1] != '%')
            {
                sb.Append(c);
                continue;
            }
            var code = input[i + 2];
            switch (code)
            {
                case 'c' or 'C':
                    sb.Append('\u00D8');
                    break;
                case 'd' or 'D':
                    sb.Append('\u00B0');
                    break;
                case 'p' or 'P':
                    sb.Append('\u00B1');
                    break;
                case '%':
                    sb.Append('%');
                    break;
                case 'o' or 'O' or 'u' or 'U' or 'k' or 'K':
                    break;
                case >= '0' and <= '9' when i + 4 < input.Length && char.IsAsciiDigit(input[i + 3]) && char.IsAsciiDigit(input[i + 4]):
                    sb.Append((char)((code - '0') * 100 + (input[i + 3] - '0') * 10 + (input[i + 4] - '0')));
                    i += 2;
                    break;
                default:
                    sb.Append(c);
                    continue;
            }
            i += 2;
        }
        return sb.ToString();
    }
}
