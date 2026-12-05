using System.Globalization;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.IO.Dxf;

// Line types: the LTYPE table, group 6 on entities and layers, and the group 48, $LTSCALE and $CELTSCALE scales.
// Model patterns are millimetres that alternate dash and gap by position (the renderer reads lengths, not signs);
// DXF elements are drawing units where the sign tells a dash (positive) from a gap (negative) and zero is a dot.
public sealed partial class CadDxfStorage
{
    private const string LineTypeNameReplaced = "Line type name changed to a valid DXF name";
    private const string LineTypeShortened = "Line type shortened to 12 dashes and gaps";
    private const string LineTypeSubstituted = "Custom line type substituted";
    private const string ComplexLineTypeSimplified = "Complex line type simplified";
    private const string InvalidLineType = "Invalid line type replaced by Continuous";
    private const string LineTypeScaleOmitted = "Line type scale omitted";
    private const string ByBlockLineTypeApproximated = "ByBlock line type approximated";

    /// <summary>
    /// A DXF dot in the model, whose dashes cannot be zero. Any dash shorter than the pen is drawn as a dot of pen
    /// width (Direct2DStyleResourceCache.GetLineTypeStrokeStyle), and export writes one this short as 0 again.
    /// </summary>
    private const double DotLength = 1e-6;
    // AutoCAD 2026's DXFIN discards the whole drawing when an LTYPE has more elements than this.
    private const int MaximumDxfLineTypeElements = 12;
    // Import bounds, far above what AutoCAD writes: they only keep a hostile file from building huge patterns, absurd
    // lengths or an endless list of line types (the document checks each new name against every other one).
    private const int MaximumLineTypeElements = 256;
    private const int MaximumImportedLineTypes = 4096;
    private const double MaximumDashLength = 1e9;
    // DXF scales are often float32 values: 0.99999994 is 1.
    private const double LineTypeScaleTolerance = 1e-6;

    /// <summary>
    /// The stroke dash styles are multiples of the pen width, which DXF cannot express; export writes them as these fixed
    /// line types and import reads exactly these back as the dash styles.
    /// </summary>
    private static readonly (string Name, string Description, double[] Elements, CadStrokeDashStyle Style)[] StrokeDashLineTypes =
    [
        ("DASHED", "Dashed", [4, -2], CadStrokeDashStyle.Dash),
        ("DOTTED", "Dotted", [0, -2], CadStrokeDashStyle.Dot),
        ("DASHDOT", "Dash dot", [4, -2, 0, -2], CadStrokeDashStyle.DashDot)
    ];

    /// <summary>
    /// The LTYPE names export writes: <see cref="Document"/> for each document line type with a pattern, in id order
    /// (continuous ones are all written as Continuous), and <see cref="StrokeDash"/> for <see cref="StrokeDashLineTypes"/>,
    /// which give way to document names, as "DASHED_1".
    /// </summary>
    private sealed record DxfLineTypeNames(Dictionary<LineTypeId, string> Document, string[] StrokeDash);

    private static DxfLineTypeNames LineTypeNames(CadDocument doc)
    {
        string[] reserved = ["ByBlock", "ByLayer", "Continuous"];
        var names = SymbolNames(
            doc.LineTypes.Values.Where(l => !l.IsContinuous).OrderBy(l => l.Id.Value).Select(l => (l.Id, l.Name)), false, reserved);
        var used = new HashSet<string>(names.Values.Concat(reserved), StringComparer.OrdinalIgnoreCase);
        var strokeDash = StrokeDashLineTypes.Select(lineType =>
        {
            var name = lineType.Name;
            for (var i = 1; !used.Add(name); i++)
                name = lineType.Name + "_" + i.ToString(Culture);
            return name;
        }).ToArray();
        return new(names, strokeDash);
    }

    // An odd model list repeats to make it even, as SVG, PDF and print draw it, so the dashes and gaps keep their places.
    private static int LineTypeElementCount(IReadOnlyList<double> pattern) => pattern.Count % 2 == 0 ? pattern.Count : pattern.Count * 2;

    /// <summary>
    /// The LTYPE elements of a model pattern, in drawing units. Past AutoCAD's limit only the first elements are kept,
    /// which still run from a dash to a gap; <see cref="CadDxfStorage.AnalyzeExport"/> reports it.
    /// </summary>
    private static double[] LineTypeElements(IReadOnlyList<double> pattern, double factor)
    {
        var elements = new double[Math.Min(LineTypeElementCount(pattern), MaximumDxfLineTypeElements)];
        for (var i = 0; i < elements.Length; i++)
        {
            var length = Math.Abs(pattern[i % pattern.Count]);
            elements[i] = i % 2 != 0 ? -length * factor : length <= DotLength ? 0 : length * factor;
        }
        return elements;
    }

    private static bool IsBuiltInLineType(string name) =>
        name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Continuous", StringComparison.OrdinalIgnoreCase);

    // "DASHED" or a numbered "DASHED_1" (see LineTypeNames).
    private static bool IsStrokeDashName(string name, string strokeDash) =>
        name.StartsWith(strokeDash, StringComparison.OrdinalIgnoreCase) &&
        (name.Length == strokeDash.Length ||
         name.Length > strokeDash.Length + 1 && name[strokeDash.Length] == '_' && !name.AsSpan(strokeDash.Length + 1).ContainsAnyExceptInRange('0', '9'));

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, Culture, out value) && double.IsFinite(value);

    /// <summary>
    /// The 49 elements of an LTYPE record in order, whatever its 73 count says. A 74 after an element flags a shape or
    /// text drawn in it (2 text, 4 shape), which the model cannot draw: the element's length is kept as its dash or gap.
    /// </summary>
    private static bool TryReadLineTypeElements(Record record, out List<double> elements, out bool complex)
    {
        elements = [];
        complex = false;
        foreach (var pair in record.Values)
        {
            if (pair.Code == 74)
                complex |= int.TryParse(pair.Value, NumberStyles.Integer, Culture, out var flags) && (flags & 6) != 0;
            else if (pair.Code == 49)
            {
                if (elements.Count == MaximumLineTypeElements || !TryNumber(pair.Value, out var element))
                    return false;
                elements.Add(element);
            }
        }
        return true;
    }

    /// <summary>
    /// The model pattern of DXF elements scaled to millimetres: neighbouring dashes (dots included) join, as do
    /// neighbouring gaps, and a pattern that starts with a gap starts at its first dash, which only moves where the
    /// cycle starts. A dot becomes <see cref="DotLength"/>. Without a gap the line is continuous (an empty pattern);
    /// only gaps, or a length out of range, is invalid.
    /// </summary>
    private static bool TryNormalizeLineType(List<double> elements, double scale, out double[] pattern)
    {
        pattern = [];
        var runs = new List<(bool Dash, double Length)>(elements.Count);
        foreach (var element in elements)
        {
            var dash = element >= 0;
            var length = Math.Abs(element) * scale;
            if (!(length <= MaximumDashLength))
                return false;
            if (runs.Count > 0 && runs[^1].Dash == dash)
                runs[^1] = (dash, runs[^1].Length + length);
            else
                runs.Add((dash, length));
        }
        if (!runs.Exists(run => !run.Dash))
            return true;
        if (!runs.Exists(run => run.Dash))
            return false;
        if (runs[0].Dash == runs[^1].Dash)
        {
            runs[0] = (runs[0].Dash, runs[0].Length + runs[^1].Length);
            runs.RemoveAt(runs.Count - 1);
        }
        if (!runs[0].Dash)
        {
            runs.Add(runs[0]);
            runs.RemoveAt(0);
        }
        pattern = runs.Select(run => Math.Max(run.Length, DotLength) * (run.Dash ? 1 : -1)).ToArray();
        return true;
    }

    // Patterns that agree to six digits are the same line type, so float32 noise does not make another.
    private static string PatternKey(IEnumerable<double> pattern) =>
        string.Join(";", pattern.Select(length => length.ToString("G6", Culture)));

    /// <summary>What a DXF line type name draws in the model: a document line type, or a stroke dash style on Continuous.</summary>
    private readonly record struct DxfLineType(LineTypeId Id, CadStrokeDashStyle DashStyle);

    private sealed partial class DxfImporter
    {
        private static readonly DxfLineType ContinuousLineType = new(LineTypeId.Continuous, CadStrokeDashStyle.Solid);
        // By DXF name, without case, as AutoCAD compares them.
        private readonly Dictionary<string, DxfLineType> _lineTypes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _lineTypeNames = new(StringComparer.OrdinalIgnoreCase) { "Continuous" };
        private readonly Dictionary<string, LineTypeId> _lineTypePatterns = new(StringComparer.Ordinal);
        private readonly Dictionary<(LineTypeId LineType, double Scale), LineTypeId?> _scaledLineTypes = [];
        private readonly Dictionary<string, bool> _byBlockLineTypeBlocks = new(StringComparer.OrdinalIgnoreCase);
        private double _lineTypeScale = 1;

        /// <summary>
        /// Every LTYPE record becomes a document line type, used or not, as AutoCAD keeps them. The model has no global
        /// scale, so $LTSCALE is applied to each pattern; $CELTSCALE only scales objects drawn later and is reported.
        /// Unlike entity groups, a bad number here only spoils that line type: it is reported and drawn continuous.
        /// </summary>
        private void ReadLineTypeTable(List<Record> tables)
        {
            _lineTypeScale = HeaderNumber("$LTSCALE") is > 0 and var scale ? scale : 1;
            if (HeaderNumber("$CELTSCALE") is > 0 and var current && Math.Abs(current - 1) > LineTypeScaleTolerance)
                Count(_report, LineTypeScaleOmitted);
            foreach (var record in tables)
            {
                if (record.Type != "LTYPE")
                    continue;
                _token.ThrowIfCancellationRequested();
                // A repeated name keeps its first definition.
                var name = Decode(record.Get(2)).Trim();
                if (name.Length > 0 && !IsBuiltInLineType(name) && !_lineTypes.ContainsKey(name))
                    _lineTypes[name] = ReadLineType(record, name);
            }
        }

        private DxfLineType ReadLineType(Record record, string name)
        {
            if (!TryReadLineTypeElements(record, out var elements, out var complex))
            {
                Count(_report, InvalidLineType);
                return ContinuousLineType;
            }
            // The description too, so that a drawing's own "Dashed" line type of 4 and -2 units stays a line type.
            foreach (var (strokeDash, description, strokeElements, style) in StrokeDashLineTypes)
            {
                if (IsStrokeDashName(name, strokeDash) && elements.SequenceEqual(strokeElements) && record.Get(3).TrimEnd() == description)
                    return new(LineTypeId.Continuous, style);
            }
            if (!TryNormalizeLineType(elements, _factor * _lineTypeScale, out var pattern) ||
                pattern.Length > 0 && _document.LineTypes.Count > MaximumImportedLineTypes)
            {
                Count(_report, InvalidLineType);
                return ContinuousLineType;
            }
            if (complex)
                Count(_report, ComplexLineTypeSimplified);
            return pattern.Length == 0
                ? ContinuousLineType
                : new(CreateLineType(name, pattern, Decode(record.Get(3))), CadStrokeDashStyle.Solid);
        }

        private LineTypeId CreateLineType(string name, double[] pattern, string description)
        {
            var unique = name;
            for (var i = 2; !_lineTypeNames.Add(unique); i++)
                unique = name + " " + i.ToString(Culture);
            var id = _document.CreateLineType(unique, pattern, description);
            _lineTypePatterns.TryAdd(PatternKey(pattern), id);
            return id;
        }

        private double? HeaderNumber(string name)
        {
            var header = Section("HEADER");
            for (var i = 0; i + 1 < header.Count; i++)
            {
                if (header[i].Code == 9 && header[i].Value == name)
                    return TryNumber(header[i + 1].Value, out var value) ? value : null;
            }
            return null;
        }

        /// <summary>
        /// A layer's line type lives in its default graphic style. That style's colour stands for the layer's wherever
        /// the layer colour is read (Direct2DResourceCache, CadExportGeometryHelper.ResolveLayerColor), so it is the layer's.
        /// </summary>
        private void ReadLayerLineType(CadLayer layer, Record record)
        {
            var lineType = ResolveLineType(Decode(record.Get(6)).Trim());
            _layerLineTypes[layer.Id] = lineType;
            _document.SetLayerDefaultGraphicStyle(
                layer.Id, lineType.Id == LineTypeId.Continuous ? null : GraphicStyle(layer.Color, lineType.Id));
        }

        private DxfLineType ResolveLineType(string name)
        {
            if (name.Length == 0 || IsBuiltInLineType(name))
                return ContinuousLineType;
            if (_lineTypes.TryGetValue(name, out var lineType))
                return lineType;
            // Files without an LTYPE table, such as old exports, name the stroke dash approximations alone.
            foreach (var (strokeDash, _, _, style) in StrokeDashLineTypes)
            {
                if (name.Equals(strokeDash, StringComparison.OrdinalIgnoreCase))
                    return new(LineTypeId.Continuous, style);
            }
            Count(_report, LineTypeSubstituted);
            return ContinuousLineType;
        }

        /// <summary>
        /// The line type an entity record is drawn with: its group 6 name (ByLayer when it has none) at its group 48
        /// scale. <c>FollowsLayer</c> is true when it has no line type of its own and keeps following its layer's.
        /// </summary>
        private (DxfLineType LineType, bool FollowsLayer) EntityLineType(Record r, LayerId layer, BlockId owner)
        {
            var layerLineType = _layerLineTypes.GetValueOrDefault(layer, ContinuousLineType);
            var name = Decode(r.Get(6)).Trim();
            var lineType = layerLineType;
            var followsLayer = true;
            if (name.Length > 0 && !name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase))
            {
                if (!name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase))
                    (lineType, followsLayer) = (ResolveLineType(name), false);
                else if (owner == BlockId.ModelSpace)
                    (lineType, followsLayer) = (ContinuousLineType, false); // AutoCAD draws ByBlock outside a block continuous.
                // In a block AutoCAD draws ByBlock with the reference's line type. On layer 0 the child inherits the
                // reference's layer, so keep its stroke dash solid rather than contaminating it with layer 0's line type.
                else if (layer == LayerId.Default)
                    (lineType, followsLayer) = (ContinuousLineType, true);
                else
                    Count(_report, ByBlockLineTypeApproximated);
            }
            var scale = r.Number(48, 1);
            if (lineType.Id != LineTypeId.Continuous && scale > 0 && Math.Abs(scale - 1) > LineTypeScaleTolerance &&
                ScaledLineType(lineType.Id, scale) is var scaled && scaled != lineType.Id)
            {
                (lineType, followsLayer) = (lineType with { Id = scaled }, false);
            }
            // A reference's own line type only reaches its ByBlock children, which follow their layers instead.
            if (r.Type == "INSERT" && !followsLayer && lineType != layerLineType && HasByBlockLineTypes(Decode(r.Get(2)).Trim()))
                Count(_report, ByBlockLineTypeApproximated);
            return (lineType, followsLayer);
        }

        private bool HasByBlockLineTypes(string block) => HasByBlockLineTypes(block, []);

        private bool HasByBlockLineTypes(string block, HashSet<string> visiting)
        {
            if (_byBlockLineTypeBlocks.TryGetValue(block, out var has))
                return has;
            if (!visiting.Add(block))
                return false;
            try
            {
                has = false;
                if (_blockItems.TryGetValue(block, out var items))
                {
                    foreach (var item in items)
                    {
                        if (Decode(item.Get(6)).Trim().Equals("ByBlock", StringComparison.OrdinalIgnoreCase) ||
                            item.Type == "INSERT" && HasByBlockLineTypes(Decode(item.Get(2)).Trim(), visiting))
                        {
                            has = true;
                            break;
                        }
                    }
                }
                _byBlockLineTypeBlocks[block] = has;
                return has;
            }
            finally
            {
                visiting.Remove(block);
            }
        }

        /// <summary>
        /// The model has no line type scale per entity, so a group 48 scale makes a scaled copy, named as EXPLODE names
        /// one ("HIDDEN x0.5"), or reuses a line type with that pattern. Dots stay dots. Past the line type budget, or
        /// for a scale that puts a length out of range, the scale is left out and reported.
        /// </summary>
        private LineTypeId ScaledLineType(LineTypeId id, double scale)
        {
            if (!_scaledLineTypes.TryGetValue((id, scale), out var scaled))
            {
                var source = _document.GetLineType(id);
                var pattern = new double[source.DashPattern.Count];
                for (var i = 0; i < pattern.Length; i++)
                {
                    var length = Math.Abs(source.DashPattern[i]);
                    pattern[i] = Math.CopySign(length <= DotLength ? length : Math.Max(length * scale, DotLength), source.DashPattern[i]);
                }
                scaled = pattern.Any(length => !(Math.Abs(length) <= MaximumDashLength)) ? null
                    : _lineTypePatterns.TryGetValue(PatternKey(pattern), out var same) ? same
                    : _document.LineTypes.Count > MaximumImportedLineTypes ? null
                    : CreateLineType($"{source.Name} x{scale.ToString("0.######", Culture)}", pattern, source.Description);
                _scaledLineTypes[(id, scale)] = scaled;
            }
            if (scaled is null)
                Count(_report, LineTypeScaleOmitted);
            return scaled ?? id;
        }

        /// <summary>
        /// The graphic style of a colour and line type, shared by every imported entity and layer with the pair. Its
        /// line weight is not drawn: imported entities use their layer's weight or one of their own.
        /// </summary>
        private StyleId GraphicStyle(CadColor color, LineTypeId lineType)
        {
            if (!_graphicStyles.TryGetValue((color, lineType), out var style))
            {
                var name = $"DXF-{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
                if (lineType != LineTypeId.Continuous)
                    name += "-" + _document.GetLineType(lineType).Name;
                _graphicStyles[(color, lineType)] = style = _document.CreateGraphicStyle(name, color, CadLineWeight.Default, lineType);
            }
            return style;
        }
    }
}
