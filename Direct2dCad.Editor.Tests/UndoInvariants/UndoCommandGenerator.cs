using Direct2dCad.Commands;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Editor.Tests.UndoInvariants;

/// <summary>One generated user action. Run performs it through the editor and may throw.</summary>
internal sealed record PlannedStep(string Kind, string Description, bool ExpectFailure, Action Run);

/// <summary>
/// Picks the next command from the current document state. Every random choice comes from
/// the Random passed in, so a (seed, step) pair always produces the same step for the same
/// state, which makes failures reproducible and lets the runner shrink sequences.
/// </summary>
internal sealed class UndoCommandGenerator
{
    private readonly CadEditor _editor;
    private readonly CadDocument _clipboardSource;
    private readonly List<(int Weight, string Kind, Func<Random, int, PlannedStep?> Create)> _kinds = [];
    private CadClipboardSnapshot? _lastCopy;

    public UndoCommandGenerator(CadEditor editor, CadDocument clipboardSource)
    {
        _editor = editor;
        _clipboardSource = clipboardSource;
        Register();
    }

    public IReadOnlyCollection<string> Kinds => _kinds.Select(kind => kind.Kind).ToArray();

    private CadDocument Document => _editor.Document;
    private BlockId Owner => _editor.ActiveOwnerBlockId;

    public PlannedStep Next(Random random, int step)
    {
        var total = _kinds.Sum(kind => kind.Weight);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var pick = random.Next(total);
            foreach (var (weight, _, create) in _kinds)
            {
                if ((pick -= weight) >= 0)
                    continue;
                if (create(random, step) is { } planned)
                    return planned;
                break;
            }
        }
        return AddLine(random, step)!;
    }

    private void Register()
    {
        // Creation in the active owner (model space, a block being edited, or a paper space).
        Add(3, "AddLine", AddLine);
        Add(2, "AddCircle", (r, _) => Step("AddCircle", $"circle", () =>
            _editor.AddCircle(Point(r), Length(r), LayerForCreate(r), fillStyleId: Maybe(r, FillStyle(r)))));
        Add(1, "AddArc", (r, _) => Step("AddArc", "arc", () =>
            _editor.AddArc(Point(r), Length(r), Angle(r), (r.NextDouble() - 0.5) * 6, LayerForCreate(r))));
        Add(1, "AddEllipse", (r, _) => Step("AddEllipse", "ellipse", () =>
            _editor.AddEllipse(Point(r), Length(r), Length(r), LayerForCreate(r), Maybe(r, GraphicStyle(r)))));
        Add(1, "AddEllipseArc", (r, _) => Step("AddEllipseArc", "ellipse arc", () =>
            _editor.AddEllipseArc(Point(r), Length(r), Length(r), Angle(r), 1 + r.NextDouble() * 3, LayerForCreate(r))));
        Add(2, "AddPolyline", (r, _) =>
        {
            var points = Points(r, r.Next(2, 6));
            var closed = r.Next(2) == 0 && points.Length > 2;
            return Step("AddPolyline", $"polyline closed={closed}", () =>
                _editor.AddPolyline(points, closed, LayerForCreate(r), fillStyleId: closed ? Maybe(r, FillStyle(r)) : null));
        });
        Add(1, "AddPolygon", (r, _) => Step("AddPolygon", "polygon", () =>
            _editor.AddPolygon(Points(r, r.Next(3, 6)), LayerForCreate(r), fillStyleId: Maybe(r, FillStyle(r)))));
        Add(1, "AddSpline", (r, _) => Step("AddSpline", "spline", () =>
            _editor.AddSpline(Points(r, r.Next(3, 6)), r.Next(3) == 0, LayerForCreate(r))));
        Add(2, "AddRectangle", (r, _) => Step("AddRectangle", "rectangle", () =>
            _editor.AddRectangle(Rect(r), r.Next(2) * 0.5, r.Next(2) * 0.5, LayerForCreate(r),
                fillStyleId: Maybe(r, FillStyle(r)))));
        Add(2, "AddText", (r, step) => Step("AddText", "text", () =>
            _editor.AddText($"Text {step}", Point(r), 1 + r.Next(5), Maybe(r, Angle(r)), LayerForCreate(r),
                textStyleId: Maybe(r, TextStyle(r)), isInverted: r.Next(4) == 0)));
        Add(1, "AddShapeText", (r, step) => Step("AddShapeText", "shape text", () =>
            _editor.AddShapeText($"SHP{step}", Point(r), 1 + r.Next(4), Maybe(r, Angle(r)), layerId: LayerForCreate(r))));
        Add(1, "AddImage", (r, _) => Step("AddImage", "image", () =>
            _editor.AddImage(Rect(r), 1, 2, 4, [1, 2, 3, 255, 4, 5, 6, 255], LayerForCreate(r),
                opacity: 0.5 + r.Next(2) * 0.5, rotationRadians: Maybe(r, Angle(r)))));
        Add(1, "AddCompositePath", (r, _) =>
        {
            var start = Point(r);
            var segments = new CadCompositePathSegment[]
            {
                new CadCompositeLineSegment(start + new CadVectorD(10, 0)),
                new CadCompositeLineSegment(start + new CadVectorD(10, 7.5)),
            };
            var closed = r.Next(2) == 0;
            // The editor has no AddCompositePath helper; a one-command batch pins it to the active owner.
            return Step("AddCompositePath", "composite path", () =>
                _editor.ExecuteCreationInBatch(new AddCompositePathCommand(start, segments, closed, LayerForCreate(r)),
                    Guid.NewGuid()));
        });
        Add(1, "AddDimension", AddDimension);
        Add(1, "SetDimension", (r, _) =>
        {
            var dimension = Pick(r, LiveEditable().OfType<CadDimension>());
            if (dimension is null) return null;
            var definition = dimension.Definition with { Placement = Point(r), TextOverride = r.Next(3) == 0 ? "Override" : null };
            return Step("SetDimension", $"#{dimension.Id.Value}", () => _editor.Execute(new SetDimensionCommand(dimension.Id, definition)));
        });
        Add(1, "AddOleObject", (r, _) => Step("AddOleObject", "ole", () =>
            _editor.AddOleObject(Rect(r), [0xD0, 0xCF, 0x11, 0xE0, 1, 2, 3], LayerForCreate(r), opacity: 0.75)));

        // Editing existing entities.
        Add(4, "Delete", (r, _) => WithTargets(r, "Delete", 1, 3, ids => _editor.DeleteEntities(ids)));
        Add(4, "Move", (r, _) =>
        {
            var delta = Vector(r);
            return WithTargets(r, "Move", 1, 4, ids => _editor.MoveEntities(ids, delta), $"by {delta}");
        });
        Add(3, "Rotate", (r, _) =>
        {
            var (pivot, angle) = (Point(r), Angle(r));
            return WithTargets(r, "Rotate", 1, 4, ids => _editor.Execute(new RotateEntitiesCommand(ids, pivot, angle)));
        });
        Add(3, "Scale", (r, _) =>
        {
            var (pivot, factor) = (Point(r), new[] { 0.5, 2, 1.0 / 3, 3, 0.1, 1.7 }[r.Next(6)]);
            return WithTargets(r, "Scale", 1, 4, ids => _editor.Execute(new ScaleEntitiesCommand(ids, pivot, factor)),
                $"x{factor}");
        });
        Add(2, "Mirror", (r, _) =>
        {
            var (axis, angle) = (Point(r), Angle(r));
            return WithTargets(r, "Mirror", 1, 4, ids => _editor.Execute(new MirrorEntitiesCommand(ids, axis, angle)));
        });
        Add(2, "MirrorKeepSource", (r, _) =>
        {
            var (axis, angle) = (Point(r), Angle(r));
            return WithTargets(r, "MirrorKeepSource", 1, 3, ids =>
                _editor.Execute(new MirrorEntitiesCommand(ids, axis, angle, keepSource: true, ownerBlockId: Owner)));
        });
        // Block references (nested, turned, scaled, mirrored) and curves; non-uniform and mirrored text blocks fail.
        Add(3, "Explode", (r, _) =>
            WithTargets(r, "Explode", 1, 3, ids => _editor.ExplodeEntities(ids), filter: ExplodeEntitiesCommand.CanExplode));
        Add(2, "MatchProperties", (r, _) =>
        {
            // Any live source in the active space, also one on a locked or frozen layer.
            var source = Pick(r, Document.GetEntitiesInBlock(Owner).Where(e => !e.IsErased));
            return source is null ? null : WithTargets(r, "MatchProperties", 1, 3, ids =>
                _editor.MatchProperties(source.Id, ids), $"from #{source.Id.Value}");
        });
        Add(3, "Duplicate", (r, _) =>
        {
            var delta = Vector(r);
            return WithTargets(r, "Duplicate", 1, 3, ids => _editor.DuplicateEntities(ids, delta));
        });
        Add(1, "ArrayRectangular", (r, _) =>
        {
            var (rows, columns) = (r.Next(1, 3), r.Next(2, 4));
            return WithTargets(r, "ArrayRectangular", 1, 2, ids =>
                _editor.Execute(new ArrayEntitiesCommand(ids, rows, columns, 25.5, 17.25)), $"{rows}x{columns}");
        });
        Add(1, "ArrayPolar", (r, _) =>
        {
            var (center, count) = (Point(r), r.Next(2, 5));
            return WithTargets(r, "ArrayPolar", 1, 2, ids =>
                _editor.Execute(new ArrayEntitiesCommand(ids, center, count, Math.PI * 2, r.Next(2) == 0)), $"n={count}");
        });
        Add(3, "PasteSameDocument", PasteSameDocument);
        Add(3, "PasteCrossDocument", PasteCrossDocument);

        // Blocks.
        Add(3, "CreateBlock", (r, step) =>
        {
            var basePoint = Point(r);
            var layer = LayerForCreate(r);
            return WithTargets(r, "CreateBlock", 1, 3, ids =>
                _editor.CreateBlock(ids, $"Block {step}", basePoint, layer));
        });
        Add(3, "InsertBlock", InsertBlock);
        // Uniformly scaled, often mirrored or turned: the references Explode accepts.
        Add(2, "InsertUniformBlock", (r, _) =>
        {
            var block = Pick(r, UserBlocks());
            if (block is null) return null;
            var (position, angle, scale) = (Point(r), Maybe(r, Angle(r)), Math.Abs(Scale(r)));
            var (sx, sy) = (r.Next(3) == 0 ? -scale : scale, r.Next(3) == 0 ? -scale : scale);
            var layer = LayerForCreate(r);
            return Step("InsertUniformBlock", $"{block.Name} into {Owner.Value} x({sx},{sy})", () =>
                _editor.InsertBlockReference(block.Id, position, layer, angle, sx, sy, block.Name));
        });
        Add(1, "SetBlockReferenceTransform", (r, _) =>
        {
            var reference = Pick(r, LiveEditable().OfType<CadBlockReference>());
            if (reference is null) return null;
            var (position, angle, sx, sy) = (Point(r), Angle(r), Scale(r), Scale(r));
            return Step("SetBlockReferenceTransform", $"#{reference.Id.Value}", () =>
                _editor.SetBlockReferenceTransform(reference.Id, position, angle, sx, sy));
        });
        Add(1, "SetBlockReferenceDefinition", (r, _) =>
        {
            var reference = Pick(r, LiveEditable().OfType<CadBlockReference>());
            var block = Pick(r, UserBlocks());
            if (reference is null || block is null) return null;
            return Step("SetBlockReferenceDefinition", $"#{reference.Id.Value} -> {block.Name}", () =>
                _editor.SetBlockReferenceDefinition(reference.Id, block.Id));
        });
        Add(1, "SetBlockBasePoint", (r, _) =>
        {
            var block = Pick(r, UserBlocks());
            var point = Point(r);
            return block is null ? null : Step("SetBlockBasePoint", block.Name, () =>
                _editor.SetBlockDefinitionBasePoint(block.Id, point));
        });
        Add(1, "RenameBlock", (r, step) =>
        {
            var block = Pick(r, UserBlocks());
            var name = r.Next(4) == 0 && Pick(r, UserBlocks()) is { } other ? other.Name : $"Renamed block {step}";
            return block is null ? null : Step("RenameBlock", $"{block.Name} -> {name}", () => _editor.RenameBlock(block.Id, name));
        });
        Add(1, "DeleteBlock", (r, _) =>
        {
            var block = Mostly(r, UserBlocks(), x => !Document.IsBlockReferenced(x.Id));
            return block is null ? null : Step("DeleteBlock", block.Name, () => _editor.DeleteBlock(block.Id));
        });
        Add(2, "EditBlock", (r, _) =>
        {
            var block = Pick(r, UserBlocks().Where(block => !block.IsReadOnly));
            return block is null ? null : Step("EditBlock", block.Name, () => _editor.ActiveOwnerBlockId = block.Id);
        });
        Add(2, "ExitToModel", (_, _) => Step("ExitToModel", "", () => _editor.ActiveOwnerBlockId = BlockId.ModelSpace));
        Add(1, "EditPaperSpace", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values);
            return layout is null ? null : Step("EditPaperSpace", layout.Name, () =>
                _editor.ActiveOwnerBlockId = layout.PaperSpaceBlockId);
        });

        // Layers.
        Add(2, "ChangeLayer", (r, _) =>
        {
            var layer = AnyLayer(r);
            return WithTargets(r, "ChangeLayer", 1, 3, ids => _editor.ChangeEntitiesLayer(ids, layer), $"-> {layer.Value}");
        });
        Add(1, "CreateLayer", (r, step) =>
        {
            var name = r.Next(5) == 0 ? AnyLayerName(r) : $"Layer {step}";
            var style = Maybe(r, GraphicStyle(r));
            int? priority = r.Next(2) == 0 ? r.Next(-3, 4) : null;
            return Step("CreateLayer", name, () => _editor.CreateLayer(name, Color(r), new CadLineWeight(0.25), style, priority));
        });
        Add(1, "RenameLayer", (r, step) =>
        {
            var layer = AnyLayer(r);
            var name = r.Next(4) == 0 ? AnyLayerName(r) : $"Layer renamed {step}";
            return Step("RenameLayer", $"{layer.Value} -> {name}", () => _editor.RenameLayer(layer, name));
        });
        Add(1, "DeleteLayer", (r, _) =>
        {
            var layer = AnyLayer(r);
            return Step("DeleteLayer", $"{layer.Value}", () => _editor.DeleteLayer(layer));
        });
        Add(1, "SetLayerState", (r, _) =>
        {
            var layer = AnyLayer(r);
            var (visible, locked, frozen) = (r.Next(4) != 0, r.Next(4) == 0, r.Next(6) == 0);
            return Step("SetLayerState", $"{layer.Value} v={visible} l={locked} f={frozen}", () =>
                _editor.SetLayerState(layer, visible, locked, frozen));
        });
        Add(1, "SetLayerAppearance", (r, _) =>
        {
            var layer = AnyLayer(r);
            var weight = new CadLineWeight(new[] { 0.13, 0.25, 0.7 }[r.Next(3)]);
            return Step("SetLayerAppearance", $"{layer.Value}", () => _editor.SetLayerAppearance(layer, Color(r), weight));
        });
        Add(1, "SetLayerPriorities", (r, _) =>
        {
            var priorities = Document.Layers.Keys.Where(_ => r.Next(2) == 0).ToDictionary(id => id, _ => r.Next(-5, 6));
            return Step("SetLayerPriorities", $"{priorities.Count} layers", () => _editor.SetLayerDrawingPriorities(priorities));
        });

        // Appearance.
        Add(1, "SetGraphicStyle", (r, _) =>
        {
            var style = Maybe(r, GraphicStyle(r));
            return WithTargets(r, "SetGraphicStyle", 1, 3, ids => _editor.SetEntityGraphicStyle(ids, style));
        });
        Add(1, "SetFillStyle", (r, _) =>
        {
            var style = Maybe(r, FillStyle(r));
            return WithTargets(r, "SetFillStyle", 1, 3, ids => _editor.SetEntityFillStyle(ids, style),
                filter: CadEntityCapabilities.SupportsFill);
        });
        Add(1, "SetColor", (r, _) =>
        {
            var color = Color(r);
            return WithTargets(r, "SetColor", 1, 3, ids => _editor.SetEntityColor(ids, color));
        });
        Add(1, "SetColorSource", (r, _) =>
        {
            var source = (CadColorSource)r.Next(Enum.GetValues<CadColorSource>().Length);
            return WithTargets(r, "SetColorSource", 1, 3, ids => _editor.SetEntityColorSource(ids, source));
        });
        Add(1, "SetLineWeight", (r, _) =>
        {
            CadLineWeight? weight = r.Next(3) == 0 ? null : new CadLineWeight(0.18 * (1 + r.Next(3)));
            return WithTargets(r, "SetLineWeight", 1, 3, ids => _editor.SetEntityLineWeight(ids, weight));
        });
        Add(1, "SetStrokeStyle", (r, _) =>
        {
            var stroke = new CadStrokeStyle(CadStrokeCap.Round, CadStrokeCap.Square, CadStrokeCap.Flat,
                (CadStrokeDashStyle)r.Next(3), CadStrokeLineJoin.Round);
            return WithTargets(r, "SetStrokeStyle", 1, 3, ids => _editor.SetEntityStrokeStyle(ids, stroke));
        });
        Add(1, "SetZIndex", (r, _) =>
        {
            var z = r.Next(-3, 4);
            return WithTargets(r, "SetZIndex", 1, 3, ids => _editor.SetEntityZIndex(ids, z));
        });
        Add(1, "SetVisibility", (r, _) =>
        {
            var visible = r.Next(3) != 0;
            return WithTargets(r, "SetVisibility", 1, 3, ids => _editor.SetEntityVisibility(ids, visible));
        });
        Add(1, "SetLocked", (r, _) =>
        {
            var locked = r.Next(2) == 0;
            return WithTargets(r, "SetLocked", 1, 2, ids => _editor.Execute(new SetEntityLockedCommand(ids, locked)));
        });
        Add(1, "SetOpacity", (r, _) =>
        {
            var opacity = 0.25 + r.Next(4) * 0.25;
            return WithTargets(r, "SetOpacity", 1, 3, ids => _editor.SetEntityOpacity(ids, opacity),
                filter: CadEntityCapabilities.SupportsOpacity);
        });
        Add(1, "RenameEntity", (r, step) =>
            WithTargets(r, "RenameEntity", 1, 1, ids => _editor.RenameEntity(ids[0], $"Entity {step}")));

        // Styles and tables.
        Add(1, "CreateGraphicStyle", (r, step) =>
        {
            var name = r.Next(5) == 0 ? AnyStyleName(r) : $"Graphic {step}";
            var lineType = Pick(r, Document.LineTypes.Keys.ToArray());
            return Step("CreateGraphicStyle", name, () =>
                _editor.Execute(new CreateGraphicStyleCommand(name, Color(r), new CadLineWeight(0.3), lineType)));
        });
        Add(1, "CreateTextStyle", (r, step) => Step("CreateTextStyle", $"Text style {step}", () =>
            _editor.Execute(new CreateTextStyleCommand($"Text style {step}", "Arial", 1 + r.Next(4), 0.8 + r.Next(3) * 0.1))));
        Add(1, "CreateFillStyle", (r, step) =>
        {
            var pattern = Pick(r, Document.HatchPatterns.Keys.ToArray());
            ICadCommand command = r.Next(3) switch
            {
                0 => CreateFillStyleCommand.Solid($"Solid {step}", Color(r)),
                1 => CreateFillStyleCommand.Hatch($"Hatch {step}", pattern, Color(r), 2, 0.3),
                _ => CreateFillStyleCommand.Gradient($"Gradient {step}", CadGradientKind.Radial,
                    [new CadGradientStop(0, Color(r)), new CadGradientStop(0.6, Color(r))]),
            };
            return Step("CreateFillStyle", command.Name, () => _editor.Execute(command));
        });
        Add(1, "CreateHatchPattern", (r, step) => Step("CreateHatchPattern", $"Pattern {step}", () =>
            _editor.Execute(new CreateHatchPatternCommand($"Pattern {step}",
                [new CadHatchLineDefinition(Angle(r), CadPointD.Origin, new CadVectorD(0, 1 + r.Next(3)), [1, -0.5])]))));
        Add(1, "CreateLineType", (r, step) => Step("CreateLineType", $"Line type {step}", () =>
            _editor.Execute(new CreateLineTypeCommand($"Line type {step}", [2 + r.Next(3), -1]))));
        Add(1, "RenameStyle", (r, step) =>
        {
            var style = Pick(r, Document.Styles.Values);
            var name = r.Next(4) == 0 ? AnyStyleName(r) : $"Style {step}";
            return style is null ? null : Step("RenameStyle", $"{style.Name} -> {name}", () =>
                _editor.Execute(new RenameStyleCommand(style.Id, name)));
        });
        Add(1, "RenameLineType", (r, step) =>
        {
            var lineType = Pick(r, Document.LineTypes.Values);
            return lineType is null ? null : Step("RenameLineType", lineType.Name, () =>
                _editor.Execute(new RenameLineTypeCommand(lineType.Id, $"Line type renamed {step}")));
        });
        Add(1, "DeleteStyle", (r, _) =>
        {
            var style = Mostly(r, Document.Styles.Values, x => Document.GetStyleReferenceCount(x.Id) == 0);
            return style is null ? null : Step("DeleteStyle", style.Name, () => _editor.Execute(new DeleteStyleCommand(style.Id)));
        });
        Add(1, "DeleteHatchPattern", (r, _) =>
        {
            var pattern = Mostly(r, Document.HatchPatterns.Values, x => Document.GetHatchPatternReferenceCount(x.Id) == 0);
            return pattern is null ? null : Step("DeleteHatchPattern", pattern.Name, () =>
                _editor.Execute(new DeleteHatchPatternCommand(pattern.Id)));
        });
        Add(1, "DeleteLineType", (r, _) =>
        {
            var lineType = Mostly(r, Document.LineTypes.Values, x => Document.GetLineTypeReferenceCount(x.Id) == 0);
            return lineType is null ? null : Step("DeleteLineType", lineType.Name, () =>
                _editor.Execute(new DeleteLineTypeCommand(lineType.Id)));
        });
        Add(1, "SetGraphicStyleProperties", (r, _) =>
        {
            var style = Pick(r, Document.Styles.Values.OfType<CadGraphicStyle>());
            var lineType = Pick(r, Document.LineTypes.Keys.ToArray());
            return style is null ? null : Step("SetGraphicStyleProperties", style.Name, () =>
                _editor.Execute(new SetGraphicStylePropertiesCommand(style.Id, Color(r), new CadLineWeight(0.4), lineType)));
        });
        // Unused blocks, layers, styles, patterns and line types are there from the start and keep being made.
        Add(2, "Purge", (r, _) =>
        {
            var block = r.Next(3) == 0 ? Pick(r, UserBlocks())?.Id : null;
            LayerId? layer = r.Next(3) == 0 ? AnyLayer(r) : null;
            var styles = PickSome(r, Document.Styles.Keys.ToArray(), 0, 2);
            return Step("Purge", $"keep block={block?.Value} layer={layer?.Value} styles={styles.Length}", () =>
                _editor.PurgeUnused(block, layer, styles));
        });
        Add(1, "SetTextStyleProperties", (r, _) =>
        {
            var style = Pick(r, Document.Styles.Values.OfType<CadTextStyle>());
            return style is null ? null : Step("SetTextStyleProperties", style.Name, () =>
                _editor.Execute(new SetTextStylePropertiesCommand(style.Id, "Consolas", 1.5 + r.Next(3), 0.7 + r.Next(4) * 0.1,
                    isBold: r.Next(2) == 0)));
        });

        // Text.
        Add(2, "SetTextContent", (r, step) =>
            WithTargets(r, "SetTextContent", 1, 1, ids => _editor.SetTextContent(ids[0], $"Edited {step}"),
                filter: entity => entity is CadText));
        Add(1, "SetTextGeometry", (r, _) =>
        {
            var (position, height, angle) = (Point(r), 0.5 + r.Next(6), Angle(r));
            return WithTargets(r, "SetTextGeometry", 1, 1, ids => _editor.SetTextGeometry(ids[0], position, height, angle),
                filter: entity => entity is CadText);
        });
        Add(1, "SetTextStyle", (r, _) =>
        {
            var style = Maybe(r, TextStyle(r));
            return WithTargets(r, "SetTextStyle", 1, 1, ids => _editor.SetTextStyle(ids[0], style),
                filter: entity => entity is CadText);
        });
        Add(1, "SetTextInverted", (r, _) =>
        {
            var inverted = r.Next(2) == 0;
            return WithTargets(r, "SetTextInverted", 1, 2, ids => _editor.SetTextInverted(ids, inverted),
                filter: entity => entity is CadText or CadShapeText);
        });
        Add(1, "SetTextMargin", (r, _) =>
        {
            var margin = 0.05 * r.Next(1, 6);
            return WithTargets(r, "SetTextMargin", 1, 2, ids => _editor.SetTextInvertedMarginFactor(ids, margin),
                filter: entity => entity is CadText or CadShapeText);
        });
        Add(1, "SetShapeTextContent", (r, step) =>
            WithTargets(r, "SetShapeTextContent", 1, 1, ids => _editor.SetShapeTextContent(ids[0], $"S{step}"),
                filter: entity => entity is CadShapeText));
        Add(1, "SetShapeTextFont", (r, _) =>
        {
            var font = CadShapeFontRegistry.Defaults[r.Next(CadShapeFontRegistry.Defaults.Count)].Id;
            return WithTargets(r, "SetShapeTextFont", 1, 2, ids => _editor.SetShapeTextFont(ids, font),
                filter: entity => entity is CadShapeText);
        });

        // Geometry edits.
        Add(6, "SetGeometry", SetGeometry);
        Add(2, "Boolean", Boolean);
        Add(1, "Offset", (r, _) =>
        {
            var target = Pick(r, LiveEditable().Where(e => e is CadLine or CadPolyline or CadArc or CadCircle or CadRectangle));
            if (target is null) return null;
            var (distance, side) = (0.5 + r.Next(3), Point(r));
            return Step("Offset", $"#{target.Id.Value}", () =>
                _editor.Execute(new EditCurvesCommand("Offset", CadCurveEditing.Offset(target, distance, side))));
        });
        Add(1, "Break", (r, _) =>
        {
            var target = Pick(r, LiveEditable().Where(e => e is CadLine or CadPolyline or CadArc or CadSpline));
            if (target is null) return null;
            var t = 0.2 + r.NextDouble() * 0.6;
            var bounds = target.Bounds;
            var point = new CadPointD(bounds.MinX + bounds.Width * t, bounds.MinY + bounds.Height * t);
            return Step("Break", $"#{target.Id.Value}", () =>
                _editor.Execute(new EditCurvesCommand("Break", CadCurveEditing.Break(target, point))));
        });
        Add(1, "Join", (r, _) =>
        {
            var lines = LiveEditable().Where(e => e is CadLine or CadPolyline { Closed: false } or CadArc).ToArray();
            if (lines.Length < 2) return null;
            var first = lines[r.Next(lines.Length)];
            var second = lines[r.Next(lines.Length)];
            return Step("Join", $"#{first.Id.Value} + #{second.Id.Value}", () =>
                _editor.Execute(new EditCurvesCommand("Join", CadCurveEditing.Join([first, second]))));
        });

        // Layouts.
        Add(1, "CreateLayout", (r, step) =>
        {
            var name = r.Next(5) == 0 ? Document.Layouts.Values.First().Name : $"Sheet {step}";
            return Step("CreateLayout", name, () => _editor.CreateLayout(name, 297 + r.Next(3) * 100, 210));
        });
        Add(1, "DeleteLayout", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values);
            return layout is null ? null : Step("DeleteLayout", layout.Name, () => _editor.DeleteLayout(layout.Id));
        });
        Add(1, "RenameLayout", (r, step) =>
        {
            var layout = Pick(r, Document.Layouts.Values);
            return layout is null ? null : Step("RenameLayout", layout.Name, () => _editor.RenameLayout(layout.Id, $"Sheet renamed {step}"));
        });
        Add(1, "SetLayoutPaper", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values);
            var paper = new CadLayoutPaperSnapshot(300 + r.Next(200), 200 + r.Next(100), 5, 7.5, 5, 7.5);
            return layout is null ? null : Step("SetLayoutPaper", layout.Name, () => _editor.SetLayoutPaper(layout.Id, paper));
        });
        Add(1, "AddViewport", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values);
            var bounds = CadRectD.FromLTRB(15 + r.Next(50), 15 + r.Next(50), 120 + r.Next(50), 110 + r.Next(50));
            return layout is null ? null : Step("AddViewport", layout.Name, () =>
                _editor.AddLayoutViewport(layout.Id, bounds, Point(r), Scale(r), Maybe(r, Angle(r))));
        });
        Add(1, "RemoveViewport", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values.Where(layout => layout.Viewports.Count > 0));
            var viewport = layout is null ? null : Pick(r, layout.Viewports);
            return viewport is null ? null : Step("RemoveViewport", layout!.Name, () =>
                _editor.RemoveLayoutViewport(layout.Id, viewport.Id));
        });
        Add(1, "SetViewport", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values.Where(layout => layout.Viewports.Count > 0));
            var viewport = layout is null ? null : Pick(r, layout.Viewports);
            if (viewport is null) return null;
            var target = new CadLayoutViewportSnapshot(viewport.Bounds.Translate(Vector(r) * 0.1), Point(r), Scale(r),
                Angle(r), r.Next(4) != 0, r.Next(4) == 0);
            return Step("SetViewport", layout!.Name, () => _editor.SetLayoutViewport(layout.Id, viewport.Id, target));
        });
        Add(1, "SetPaperColor", (r, _) =>
        {
            var layout = Pick(r, Document.Layouts.Values);
            return layout is null ? null : Step("SetPaperColor", layout.Name, () => _editor.SetLayoutPaperColor(layout.Id, Color(r)));
        });

        // Document settings.
        Add(1, "SetBackground", (r, _) => Step("SetBackground", "", () => _editor.SetBackgroundColor(Color(r))));
        Add(1, "SetDocumentSettings", (r, _) => Step("SetDocumentSettings", "", () =>
            _editor.SetDocumentSettings((CadUnit)r.Next(7), r.Next(0, 6), r.Next(0, 4))));
        Add(1, "SetOrigin", (r, _) => Step("SetOrigin", "", () => _editor.SetOriginPosition(Point(r))));
        Add(1, "SetGridType", (r, _) => Step("SetGridType", "", () =>
            _editor.SetGridType((CadGridType)r.Next(Enum.GetValues<CadGridType>().Length))));

        // Multi-command transactions and commands that are meant to fail.
        Add(2, "AtomicBatch", AtomicBatch);
        Add(1, "CommandRange", CommandRange);
        Add(5, "ExpectedFailure", ExpectedFailure);

        // The user undoes or redoes in the middle of the work, then carries on.
        Add(2, "UndoStep", (_, _) => _editor.DocumentCommands.CanUndo ? Step("UndoStep", "", () => _editor.Undo()) : null);
        // Several undos, then some of them redone; whatever is left stays on the redo stack.
        Add(2, "UndoThenRedo", (r, _) =>
        {
            if (!_editor.DocumentCommands.CanUndo) return null;
            var (undos, redos) = (r.Next(1, 4), r.Next(0, 4));
            return Step("UndoThenRedo", $"undo {undos}, redo {redos}", () =>
            {
                for (var i = 0; i < undos && _editor.DocumentCommands.CanUndo; i++) _editor.Undo();
                for (var i = 0; i < redos && _editor.DocumentCommands.CanRedo; i++) _editor.Redo();
            });
        });
        // A tool previews edits in a batch and the user cancels it.
        Add(1, "CancelledToolBatch", (r, _) =>
        {
            var targets = PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 2);
            if (targets.Length == 0) return null;
            var delta = Vector(r);
            return Step("CancelledToolBatch", Ids(targets), () =>
            {
                var batch = Guid.NewGuid();
                try
                {
                    _editor.ExecuteInBatch(new MoveEntitiesCommand(targets, delta), batch);
                    _editor.ExecuteCreationInBatch(new AddLineCommand(Point(r), Point(r)), batch);
                }
                catch (Exception)
                {
                    // A preview edit the tool cannot make is reported and the preview cancelled.
                }
                _editor.UndoBatch(batch);
            });
        });
    }

    private void Add(int weight, string kind, Func<Random, int, PlannedStep?> create) => _kinds.Add((weight, kind, create));

    private PlannedStep? AddLine(Random r, int step) => Step("AddLine", "line", () =>
        _editor.AddLine(Point(r), Point(r), LayerForCreate(r), Maybe(r, GraphicStyle(r))));

    private PlannedStep? AddDimension(Random r, int step)
    {
        var line = Pick(r, LiveEditable().OfType<CadLine>());
        if (line is null) return null;
        var definition = new CadDimensionDefinition(CadDimensionKind.Aligned,
        [
            new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineStart)),
            new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineEnd)),
        ], line.Start + new CadVectorD(0, 5), new CadDimensionStyle());
        return Step("AddDimension", $"on #{line.Id.Value}", () =>
            _editor.Execute(new AddDimensionCommand(definition, line.LayerId, line.OwnerBlockId)));
    }

    private PlannedStep? PasteSameDocument(Random r, int step)
    {
        var sources = PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 3);
        if (sources.Length == 0) return null;
        var delta = Vector(r);
        LayerId? layer = r.Next(3) == 0 ? AnyLayer(r) : null;
        return Step("PasteSameDocument", Ids(sources) + $" layer={layer?.Value}", () =>
        {
            // Copying happens at the time of the step, as the clipboard would capture it.
            var snapshot = CadClipboardSnapshotFactory.Create(Document, sources)
                           ?? throw new InvalidOperationException("Nothing to copy.");
            _lastCopy = snapshot;
            _editor.PasteEntities(snapshot, delta, layer);
        });
    }

    private PlannedStep? PasteCrossDocument(Random r, int step)
    {
        var candidates = _clipboardSource.GetEntitiesInBlock(BlockId.ModelSpace).Select(e => e.Id).ToArray();
        var sources = PickSome(r, candidates, 1, 3);
        var delta = Vector(r);
        LayerId? layer = r.Next(4) == 0 ? AnyLayer(r) : null;
        var reuseLast = r.Next(4) == 0 && _lastCopy is not null;
        return Step("PasteCrossDocument", (reuseLast ? "previous copy" : Ids(sources)) + $" layer={layer?.Value}", () =>
        {
            var snapshot = reuseLast
                ? _lastCopy!
                : CadClipboardSnapshotFactory.Create(_clipboardSource, sources)
                  ?? throw new InvalidOperationException("Nothing to copy.");
            _editor.PasteEntities(snapshot, delta, layer);
        });
    }

    private PlannedStep? InsertBlock(Random r, int step)
    {
        var block = Pick(r, UserBlocks());
        if (block is null) return null;
        var (position, angle, sx, sy) = (Point(r), Maybe(r, Angle(r)), Scale(r), Scale(r));
        var layer = LayerForCreate(r);
        return Step("InsertBlock", $"{block.Name} into {Owner.Value}", () =>
            _editor.InsertBlockReference(block.Id, position, layer, angle, sx, sy, block.Name));
    }

    private PlannedStep? SetGeometry(Random r, int step)
    {
        var target = Pick(r, LiveEditable());
        if (target is null) return null;
        var id = target.Id;
        Action? run = target switch
        {
            CadLine => () => _editor.SetLineGeometry(id, Point(r), Point(r)),
            CadCircle => () => _editor.SetCircleGeometry(id, Point(r), SometimesInvalid(r, Length(r))),
            CadArc => () => _editor.SetArcGeometry(id, Point(r), SometimesInvalid(r, Length(r)), Angle(r), 0.5 + r.NextDouble() * 4),
            CadEllipse => r.Next(2) == 0
                ? () => _editor.SetEllipseGeometry(id, Point(r), Length(r), SometimesInvalid(r, Length(r)))
                : () => _editor.Execute(new SetEntityOrientationCommand(id, Angle(r))),
            CadEllipseArc => () => _editor.Execute(new SetEllipseArcGeometryCommand(id, Point(r), Length(r), SometimesInvalid(r, Length(r)), Angle(r), 2)),
            CadRectangle => r.Next(3) switch
            {
                0 => () => _editor.SetRectangleGeometry(id, Rect(r)),
                1 => () => _editor.SetRectangleCornerRadius(id, r.Next(3), r.Next(3)),
                _ => () => _editor.Execute(new SetEntityOrientationCommand(id, Angle(r))),
            },
            CadPolyline polyline => () => _editor.SetPolylineGeometry(id, Points(r, r.Next(2, 6)), polyline.Closed),
            CadSpline spline => () => _editor.SetSplineGeometry(id, Points(r, r.Next(3, 6)), spline.Closed),
            CadImage => r.Next(2) == 0
                ? () => _editor.SetImageBounds(id, Rect(r))
                : () => _editor.SetImageRotation(id, Angle(r)),
            CadText => () => _editor.SetTextGeometry(id, Point(r), SometimesInvalid(r, 1 + r.Next(4)), Angle(r)),
            CadShapeText shape => () => _editor.SetShapeTextGeometry(id, Point(r), SometimesInvalid(r, 1 + r.Next(4)), Angle(r),
                shape.WidthFactor, shape.CharacterSpacingFactor, shape.ObliqueAngleRadians),
            CadCompositePath path => () => _editor.Execute(new SetCompositePathGeometryCommand(id, Point(r),
                [new CadCompositeLineSegment(Point(r)), new CadCompositeLineSegment(Point(r))], path.Closed)),
            _ => null,
        };
        return run is null ? null : Step("SetGeometry", $"{target.GetType().Name} #{id.Value}", run);
    }

    private PlannedStep? Boolean(Random r, int step)
    {
        var closed = LiveEditable()
            .Where(e => e is CadCircle or CadRectangle or CadEllipse or CadPolyline { Closed: true } or CadRegion)
            .ToArray();
        if (closed.Length < 2) return null;
        var a = closed[r.Next(closed.Length)];
        var b = closed[r.Next(closed.Length)];
        var operation = (CadBooleanOperation)r.Next(3);
        return Step("Boolean", $"{operation} #{a.Id.Value} #{b.Id.Value}", () =>
            _editor.Execute(new BooleanRegionsCommand([a.Id, b.Id], operation, a.Id)));
    }

    private PlannedStep AtomicBatch(Random r, int step)
    {
        var targets = PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 2);
        var fail = r.Next(2) == 0;
        var delta = Vector(r);
        return new PlannedStep("AtomicBatch", $"move+add {Ids(targets)} fail={fail}", fail, () =>
        {
            var batch = Guid.NewGuid();
            _editor.DocumentCommands.ExecuteAtomicBatch(batch, () =>
            {
                if (targets.Length > 0)
                    _editor.ExecuteInBatch(new MoveEntitiesCommand(targets, delta), batch);
                _editor.ExecuteCreationInBatch(new AddLineCommand(Point(r), Point(r)), batch);
                if (fail)
                    throw new InvalidOperationException("Tool operation failed after its edits.");
                return true;
            });
        });
    }

    private PlannedStep CommandRange(Random r, int step)
    {
        var targets = PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 2);
        var fail = r.Next(2) == 0;
        var commands = new List<ICadCommand> { new AddCircleCommand(Point(r), Length(r)) };
        if (targets.Length > 0)
            commands.Add(new MoveEntitiesCommand(targets, Vector(r)));
        if (fail)
            commands.Add(new SetCircleGeometryCommand(new EntityId(987654321), CadPointD.Origin, 1));
        return new PlannedStep("CommandRange", $"{commands.Count} commands fail={fail}", fail, () =>
            _editor.ExecuteRange(commands));
    }

    private PlannedStep ExpectedFailure(Random r, int step)
    {
        var all = Document.Entities.Values.ToArray();
        var notEditable = all.Where(e => !CadEntityAccessPolicy.IsEditable(Document, e)).ToArray();
        var locked = Document.Layers.Values.FirstOrDefault(layer => layer.IsLocked || layer.IsFrozen);
        var someLayer = Document.Layers.Values.First();
        var cases = new List<(string Name, Action Run)>
        {
            ("delete missing entity", () => _editor.DeleteEntities([new EntityId(999999)])),
            ("rename layer to existing name", () => _editor.RenameLayer(LayerId.Default, AnyOtherLayerName(LayerId.Default))),
            ("circle with negative radius", () => _editor.AddCircle(Point(r), -5)),
            ("text with zero height", () => _editor.AddText("bad", Point(r), 0)),
            ("graphic style on missing style", () => _editor.SetEntityGraphicStyle(
                PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 2), new StyleId(424242))),
            ("delete default style", () => _editor.Execute(new DeleteStyleCommand(StyleId.DefaultGraphic))),
            ("insert missing block", () => _editor.InsertBlockReference(new BlockId(77777), Point(r), LayerId.Default)),
            ("layer for missing layer", () => _editor.ChangeEntitiesLayer(
                PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 2), new LayerId(55555))),
            ("paste to missing layer", () => _editor.PasteEntities(
                CadClipboardSnapshotFactory.Create(_clipboardSource,
                    _clipboardSource.GetEntitiesInBlock(BlockId.ModelSpace).Select(e => e.Id)) ?? throw new InvalidOperationException(),
                Vector(r), new LayerId(55555))),
            ("create layer with existing name", () => _editor.CreateLayer(someLayer.Name, CadColor.Red, CadLineWeight.Default)),
        };
        if (notEditable.Length > 0)
        {
            var target = notEditable[r.Next(notEditable.Length)].Id;
            cases.Add(("move non-editable entity", () => _editor.MoveEntities([target], new CadVectorD(1, 1))));
            cases.Add(("rotate non-editable with editable", () => _editor.Execute(new RotateEntitiesCommand(
                PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 0, 2).Append(target), Point(r), 1))));
            cases.Add(("scale non-editable with editable", () => _editor.Execute(new ScaleEntitiesCommand(
                PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 0, 2).Append(target), Point(r), 2))));
            cases.Add(("color non-editable with editable", () => _editor.SetEntityColor(
                PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 0, 2).Append(target), CadColor.Red)));
        }
        if (locked is not null)
        {
            cases.Add(("add to locked layer", () => _editor.AddLine(Point(r), Point(r), locked.Id)));
            cases.Add(("paste onto locked layer", () => _editor.PasteEntities(
                CadClipboardSnapshotFactory.Create(_clipboardSource,
                    _clipboardSource.GetEntitiesInBlock(BlockId.ModelSpace).Select(e => e.Id)) ?? throw new InvalidOperationException(),
                Vector(r), locked.Id)));
            cases.Add(("duplicate onto locked layer", () =>
            {
                var ids = PickSome(r, LiveEditable().Select(e => e.Id).ToArray(), 1, 2);
                _editor.ExecuteRange([new ChangeLayerCommand(ids, locked.Id), new MoveEntitiesCommand(ids, new(1, 1))]);
            }));
        }
        if (UserBlocks().FirstOrDefault(block => Document.IsBlockReferenced(block.Id)) is { } referenced)
            cases.Add(("delete referenced block", () => _editor.DeleteBlock(referenced.Id)));
        if (UserBlocks().FirstOrDefault(block => block.EntityIds.Any(id =>
                Document.GetEntity(id) is CadBlockReference { IsErased: false })) is { } outer)
        {
            // Inserting a block inside one of its own children would make the reference graph cyclic.
            var child = Document.GetEntity(outer.EntityIds.First(id => Document.GetEntity(id) is CadBlockReference { IsErased: false }));
            var childBlock = ((CadBlockReference)child).DefinitionBlockId;
            cases.Add(("cyclic block insert", () => _editor.Execute(new InsertBlockReferenceCommand(
                outer.Id, childBlock, Point(r), LayerId.Default))));
        }
        if (Document.Layouts.Count == 1)
            cases.Add(("delete last layout", () => _editor.DeleteLayout(Document.Layouts.Keys.First())));

        var (name, run) = cases[r.Next(cases.Count)];
        return new PlannedStep("ExpectedFailure", name, true, run);
    }

    private PlannedStep? WithTargets(
        Random r,
        string kind,
        int min,
        int max,
        Action<EntityId[]> run,
        string detail = "",
        Func<CadEntity, bool>? filter = null)
    {
        // Mostly suitable editable entities in the active space; occasionally anything at all
        // (erased, locked, other spaces, unsupported types), which may fail.
        var pool = r.Next(12) == 0
            ? Document.Entities.Values.ToArray()
            : LiveEditable().Where(e => filter?.Invoke(e) ?? true).ToArray();
        var ids = PickSome(r, pool.Select(e => e.Id).ToArray(), min, max);
        if (ids.Length < min) return null;
        return Step(kind, $"{Ids(ids)} {detail}".Trim(), () => run(ids));
    }

    private static PlannedStep Step(string kind, string description, Action run) => new(kind, description, false, run);

    private static PlannedStep Step<T>(string kind, string description, Func<T> run) => new(kind, description, false, () => run());

    private IEnumerable<CadEntity> LiveEditable() =>
        Document.GetEntitiesInBlock(Owner).Where(e => CadEntityAccessPolicy.IsEditable(Document, e));

    private IEnumerable<CadBlockDefinition> UserBlocks() =>
        Document.Blocks.Values.Where(block => !block.IsSystem).OrderBy(block => block.Id.Value);

    private LayerId LayerForCreate(Random r) =>
        r.Next(10) == 0 ? AnyLayer(r) : Pick(r, Document.Layers.Values.Where(layer => !layer.IsLocked && !layer.IsFrozen))?.Id ?? LayerId.Default;

    private LayerId AnyLayer(Random r) => Pick(r, Document.Layers.Values)?.Id ?? LayerId.Default;

    private string AnyLayerName(Random r) => Pick(r, Document.Layers.Values)?.Name ?? "DefaultLayer";

    private string AnyOtherLayerName(LayerId layer) =>
        Document.Layers.Values.FirstOrDefault(other => other.Id != layer)?.Name ?? "x";

    private string AnyStyleName(Random r) => Pick(r, Document.Styles.Values)?.Name ?? "Default Graphic";

    private StyleId? GraphicStyle(Random r) => Pick(r, Document.Styles.Values.OfType<CadGraphicStyle>())?.Id;

    private StyleId? FillStyle(Random r) => Pick(r, Document.Styles.Values.OfType<CadFillStyle>())?.Id;

    private StyleId? TextStyle(Random r) => Pick(r, Document.Styles.Values.OfType<CadTextStyle>())?.Id;

    private static T? Maybe<T>(Random r, T? value) where T : struct => r.Next(2) == 0 ? value : null;

    private static double Maybe(Random r, double value) => r.Next(2) == 0 ? value : 0;

    private static T? Pick<T>(Random r, IEnumerable<T> source) where T : class
    {
        var items = source as IReadOnlyList<T> ?? source.ToArray();
        return items.Count == 0 ? null : items[r.Next(items.Count)];
    }

    // Usually a target the command accepts; now and then any target, which may fail.
    private static T? Mostly<T>(Random r, IEnumerable<T> source, Func<T, bool> accepted) where T : class
    {
        var items = source.ToArray();
        var preferred = items.Where(accepted).ToArray();
        return r.Next(5) == 0 || preferred.Length == 0 ? Pick(r, items) : Pick(r, preferred);
    }

    private static T Pick<T>(Random r, T[] source) where T : struct => source[r.Next(source.Length)];

    private static T[] PickSome<T>(Random r, T[] source, int min, int max)
    {
        if (source.Length == 0) return [];
        var count = Math.Min(source.Length, r.Next(min, max + 1));
        return source.OrderBy(_ => r.Next()).Take(count).ToArray();
    }

    private static string Ids(IEnumerable<EntityId> ids) => string.Join(",", ids.Select(id => "#" + id.Value));

    // Coordinates with fractional parts that are not exactly representable, so any
    // transform that does not restore exact values on undo shows up as bit drift.
    private static CadPointD Point(Random r) => new(Math.Round(r.NextDouble() * 300 - 50, 3), Math.Round(r.NextDouble() * 250 - 50, 3));

    private static CadVectorD Vector(Random r) => new(Math.Round(r.NextDouble() * 60 - 30, 2) + 0.1, Math.Round(r.NextDouble() * 60 - 30, 2) + 0.3);

    private static CadPointD[] Points(Random r, int count)
    {
        var start = Point(r);
        return Enumerable.Range(0, count)
            .Select(index => start + new CadVectorD(index * 7.3 + r.Next(3), (index % 2) * 5.1 + r.Next(4)))
            .ToArray();
    }

    private static CadRectD Rect(Random r)
    {
        var origin = Point(r);
        return CadRectD.FromLTRB(origin.X, origin.Y, origin.X + 3.7 + r.Next(30), origin.Y + 2.9 + r.Next(20));
    }

    // Now and then a value the entity must reject, to check that a failed edit changes nothing.
    private static double SometimesInvalid(Random r, double value) => r.Next(5) == 0 ? -value : value;

    private static double Length(Random r) => Math.Round(1 + r.NextDouble() * 20, 4);

    private static double Angle(Random r) => r.NextDouble() * Math.PI * 2 - Math.PI;

    private static double Scale(Random r) => new[] { 1, 0.5, 2, -1, 1.25, 1.0 / 3 }[r.Next(6)];

    private static CadColor Color(Random r) => CadColor.FromArgb((byte)(128 + r.Next(128)), (byte)r.Next(256), (byte)r.Next(256), (byte)r.Next(256));
}
