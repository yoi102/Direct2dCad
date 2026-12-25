using System.Globalization;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;

namespace Direct2dCad.Server.Services;

/// <summary>
/// Bridges native <see cref="CadDocument"/> files (.d2cad) to lightweight JSON vector scenes for the
/// React + HTML5 Canvas SaaS editor and public read-only share viewer, and commits canvas edits back
/// into validated <see cref="CadDocument"/> revisions with full layer, color, and linetype fidelity.
/// </summary>
public sealed class ServerCadSceneService
{
    private const int MaxBlockRecursionDepth = 8;
    private readonly CadDocumentStorage _storage = new();

    public async Task<CadSceneDocumentDto> ExtractSceneAsync(
        byte[] d2cadBytes,
        Guid drawingId,
        Guid workspaceId,
        string name,
        int version,
        bool canEdit,
        CancellationToken ct = default)
    {
        using var ms = new MemoryStream(d2cadBytes, writable: false);
        var doc = await _storage.LoadAsync(ms, ct);
        return ExtractScene(doc, drawingId, workspaceId, name, version, canEdit);
    }

    public CadSceneDocumentDto ExtractScene(
        CadDocument doc,
        Guid drawingId,
        Guid workspaceId,
        string name,
        int version,
        bool canEdit)
    {
        var layers = doc.Layers.Values
            .OrderBy(l => l.Id.Value)
            .Select(l => new CadSceneLayerDto(
                l.Id.Value,
                l.Name,
                ToHex(l.Color),
                l.LineWeight.ExplicitMillimeters ?? CadLineWeight.DefaultMillimeters,
                l.IsVisible,
                l.IsLocked,
                l.IsFrozen))
            .ToList();

        var bounds = CadRectD.Empty;
        var entities = new List<CadSceneEntityDto>();
        long syntheticId = -100_000;

        foreach (var entity in doc.Entities.Values.OrderBy(e => e.ZIndex).ThenBy(e => e.Id.Value))
        {
            if (entity.IsErased || entity.OwnerBlockId != BlockId.ModelSpace)
                continue;

            if (entity is CadBlockReference blockRef)
            {
                ExpandBlockReference(doc, blockRef, CadMatrixD.Identity, 0, entities, ref syntheticId);
            }
            else
            {
                var dto = ConvertEntity(doc, entity);
                if (dto is not null)
                    entities.Add(dto);
            }

            var eb = entity.Bounds;
            if (!eb.IsEmpty &&
                double.IsFinite(eb.MinX) && double.IsFinite(eb.MinY) &&
                double.IsFinite(eb.MaxX) && double.IsFinite(eb.MaxY))
            {
                bounds = bounds
                    .ExpandToInclude(new CadPointD(eb.MinX, eb.MinY))
                    .ExpandToInclude(new CadPointD(eb.MaxX, eb.MaxY));
            }
        }

        if (bounds.IsEmpty)
            bounds = CadRectD.FromXYWH(-100, -75, 200, 150);

        return new CadSceneDocumentDto(
            drawingId,
            workspaceId,
            name,
            version,
            doc.DocumentSettings.Unit.ToString(),
            canEdit,
            new CadSceneBoundsDto(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY),
            layers,
            entities);
    }

    public async Task<(byte[] Bytes, int EntityCount)> SaveSceneToD2cadAsync(
        byte[] existingD2cadBytes,
        string drawingName,
        SaveCadSceneRequest request,
        CancellationToken ct = default)
    {
        CadDocument existingDoc;
        if (existingD2cadBytes.Length > 0)
        {
            using var existingStream = new MemoryStream(existingD2cadBytes, writable: false);
            existingDoc = await _storage.LoadAsync(existingStream, ct);
        }
        else
        {
            existingDoc = CadDocument.Create(drawingName);
        }

        var nextDoc = CadDocument.Create(string.IsNullOrWhiteSpace(drawingName) ? existingDoc.Name : drawingName.Trim());
        nextDoc.DocumentSettings.SetUnit(existingDoc.DocumentSettings.Unit);

        // Register standard engineering linetypes and hatch patterns so strokes & fills round-trip natively.
        var lineTypeMap = new Dictionary<string, LineTypeId>(StringComparer.OrdinalIgnoreCase)
        {
            ["continuous"] = LineTypeId.Continuous,
            ["dashed"] = nextDoc.CreateLineType("Dashed", [8.0, 4.0], "Dashed hidden line"),
            ["center"] = nextDoc.CreateLineType("Center", [12.0, 3.0, 2.5, 3.0], "Center line"),
            ["dotted"] = nextDoc.CreateLineType("Dotted", [1.5, 3.0], "Dotted line")
        };

        var hatchPatternMap = new Dictionary<string, HatchPatternId>(StringComparer.OrdinalIgnoreCase)
        {
            ["diagonal"] = nextDoc.CreateHatchPattern("Diagonal", CadHatchPatternLines.Diagonal45(6.0), "ANSI31 45-degree hatch"),
            ["cross"] = nextDoc.CreateHatchPattern("Cross", CadHatchPatternLines.Grid(6.0), "ANSI37 crosshatch"),
            ["horizontal"] = nextDoc.CreateHatchPattern("Horizontal", CadHatchPatternLines.Horizontal(6.0), "Horizontal hatch"),
            ["vertical"] = nextDoc.CreateHatchPattern("Vertical", CadHatchPatternLines.Vertical(6.0), "Vertical hatch")
        };

        // 1. Rebuild layers and track mapping from client layer ID -> nextDoc LayerId.
        var layerMap = new Dictionary<long, LayerId>();
        var requestedLayers = request.Layers is { Count: > 0 }
            ? request.Layers
            : existingDoc.Layers.Values.Select(l => new CadSceneLayerDto(
                l.Id.Value,
                l.Name,
                ToHex(l.Color),
                l.LineWeight.ExplicitMillimeters ?? CadLineWeight.DefaultMillimeters,
                l.IsVisible,
                l.IsLocked,
                l.IsFrozen)).ToList();

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaultLayerApplied = false;

        foreach (var layerDto in requestedLayers)
        {
            var safeName = string.IsNullOrWhiteSpace(layerDto.Name) ? $"Layer-{layerDto.Id}" : layerDto.Name.Trim();
            var color = ParseHexColor(layerDto.ColorHex, CadColor.FromRgb(226, 232, 240));
            var weight = new CadLineWeight(Math.Clamp(layerDto.LineWeight > 0 ? layerDto.LineWeight : 0.25, 0.05, 5.0));

            if (!defaultLayerApplied && (layerDto.Id == LayerId.Default.Value || requestedLayers.Count == 1))
            {
                var def = nextDoc.GetLayer(LayerId.Default);
                if (!string.Equals(def.Name, safeName, StringComparison.OrdinalIgnoreCase))
                    nextDoc.RenameLayer(LayerId.Default, safeName);
                def.SetColor(color);
                def.SetLineWeight(weight);
                def.SetVisible(layerDto.IsVisible);
                def.SetLocked(layerDto.IsLocked);
                def.SetFrozen(layerDto.IsFrozen);
                layerMap[layerDto.Id] = LayerId.Default;
                usedNames.Add(def.Name);
                defaultLayerApplied = true;
                continue;
            }

            var uniqueName = MakeUniqueName(safeName, usedNames);
            var createdId = nextDoc.CreateLayer(uniqueName, color, weight);
            var created = nextDoc.GetLayer(createdId);
            created.SetVisible(layerDto.IsVisible);
            created.SetLocked(layerDto.IsLocked);
            created.SetFrozen(layerDto.IsFrozen);
            layerMap[layerDto.Id] = createdId;
            usedNames.Add(uniqueName);
        }

        var fallbackLayerId = layerMap.Values.FirstOrDefault();
        if (fallbackLayerId.Value <= 0)
            fallbackLayerId = LayerId.Default;

        // Cache explicit graphic & fill styles to avoid duplicates.
        var styleCache = new Dictionary<string, StyleId>(StringComparer.OrdinalIgnoreCase);
        var fillStyleCache = new Dictionary<string, StyleId>(StringComparer.OrdinalIgnoreCase);
        var styleCounter = 0;

        StyleId? ResolveFillStyle(CadSceneEntityDto dto, LayerId resolvedLayerId)
        {
            var pattern = dto.FillPattern?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(pattern) || pattern == "none")
                return null;

            var layer = nextDoc.GetLayer(resolvedLayerId);
            var baseColor = ParseHexColor(dto.FillColorHex ?? dto.ColorHex, layer.Color);
            var alpha = (byte)Math.Clamp((int)Math.Round((dto.FillOpacity ?? 0.25) * 255), 16, 255);
            var fillColor = CadColor.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
            var key = $"{pattern}:{fillColor.R:X2}{fillColor.G:X2}{fillColor.B:X2}{fillColor.A:X2}";
            if (fillStyleCache.TryGetValue(key, out var cachedFill))
                return cachedFill;

            StyleId createdFill;
            if (pattern == "solid")
            {
                createdFill = nextDoc.CreateSolidFillStyle($"WebSolid-{++styleCounter}", fillColor);
            }
            else if (hatchPatternMap.TryGetValue(pattern, out var patId))
            {
                createdFill = nextDoc.CreateHatchFillStyle($"WebHatch-{++styleCounter}", patId, baseColor, 1.0, 0.0);
            }
            else
            {
                return null;
            }

            fillStyleCache[key] = createdFill;
            return createdFill;
        }

        StyleId? ResolveGraphicStyle(CadSceneEntityDto dto, LayerId resolvedLayerId)
        {
            var lineTypeKey = NormalizeLineType(dto.LineType);
            var hasExplicitLineType = !string.Equals(lineTypeKey, "continuous", StringComparison.OrdinalIgnoreCase);
            var layer = nextDoc.GetLayer(resolvedLayerId);
            var layerWeight = layer.LineWeight.ExplicitMillimeters ?? CadLineWeight.DefaultMillimeters;
            var desiredWeight = Math.Clamp(dto.LineWeight > 0 ? dto.LineWeight : layerWeight, 0.05, 5.0);
            var hasExplicitWeight = Math.Abs(desiredWeight - layerWeight) > 1e-4;

            if (dto.UseLayerColor && !hasExplicitLineType && !hasExplicitWeight)
                return null;

            var color = dto.UseLayerColor ? layer.Color : ParseHexColor(dto.ColorHex, layer.Color);
            var ltId = lineTypeMap.GetValueOrDefault(lineTypeKey, LineTypeId.Continuous);
            var key = $"{ToHex(color)}:{desiredWeight:0.###}:{lineTypeKey}";
            if (styleCache.TryGetValue(key, out var cached))
                return cached;

            var styleId = nextDoc.CreateGraphicStyle(
                $"WebStyle-{++styleCounter}",
                color,
                new CadLineWeight(desiredWeight),
                ltId);
            styleCache[key] = styleId;
            return styleId;
        }

        // 2. Materialize editable & preserved entities into the native CadDocument (ordered by ZIndex when provided).
        var orderedEntities = request.Entities
            .Select((dto, idx) => (Dto: dto, Order: dto.ZIndex ?? idx, Index: idx))
            .OrderBy(x => x.Order)
            .ThenBy(x => x.Index);

        foreach (var (dto, _, _) in orderedEntities)
        {
            var layerId = layerMap.TryGetValue(dto.LayerId, out var mapped) ? mapped : fallbackLayerId;
            var styleId = ResolveGraphicStyle(dto, layerId);
            var fillStyleId = ResolveFillStyle(dto, layerId);
            var entityName = dto.Name ?? string.Empty;

            // Preserve unmodified native desktop CadImage entities when kept in the scene.
            if (dto.ReadOnlyGeometry && dto.Id > 0 &&
                existingDoc.TryGetEntity(new EntityId(dto.Id), out var origEntity) &&
                origEntity is CadImage origImg)
            {
                nextDoc.AddImage(
                    origImg.Bounds,
                    origImg.PixelWidth,
                    origImg.PixelHeight,
                    origImg.Stride,
                    origImg.Pixels.ToArray(),
                    layerId,
                    origImg.ContentType,
                    origImg.SourceName,
                    origImg.Name);
                continue;
            }

            switch (dto.Kind.Trim().ToLowerInvariant())
            {
                case "line":
                    if (dto.X1 is { } lx1 && dto.Y1 is { } ly1 && dto.X2 is { } lx2 && dto.Y2 is { } ly2 &&
                        IsFinite(lx1, ly1, lx2, ly2))
                    {
                        nextDoc.AddLine(new CadPointD(lx1, ly1), new CadPointD(lx2, ly2), layerId, styleId, entityName);
                    }
                    break;

                case "circle":
                    if (dto.Cx is { } ccx && dto.Cy is { } ccy && dto.Radius is { } cr &&
                        IsFinite(ccx, ccy, cr) && cr > 1e-6)
                    {
                        nextDoc.AddCircle(new CadPointD(ccx, ccy), cr, layerId, styleId, fillStyleId, entityName);
                    }
                    break;

                case "arc":
                    if (dto.Cx is { } acx && dto.Cy is { } acy && dto.Radius is { } ar &&
                        dto.StartAngle is { } start && dto.SweepAngle is { } sweep &&
                        IsFinite(acx, acy, ar, start, sweep) && ar > 1e-6 && Math.Abs(sweep) > 1e-6)
                    {
                        var clampedSweep = Math.Clamp(sweep, -Math.PI * 2 + 1e-6, Math.PI * 2 - 1e-6);
                        nextDoc.AddArc(new CadPointD(acx, acy), ar, start, clampedSweep, layerId, styleId, entityName);
                    }
                    break;

                case "rectangle":
                    if (dto.X is { } rx0 && dto.Y is { } ry0 && dto.Width is { } rw && dto.Height is { } rh &&
                        IsFinite(rx0, ry0, rw, rh) && Math.Abs(rw) > 1e-6 && Math.Abs(rh) > 1e-6)
                    {
                        var minX = Math.Min(rx0, rx0 + rw);
                        var minY = Math.Min(ry0, ry0 + rh);
                        var absW = Math.Abs(rw);
                        var absH = Math.Abs(rh);
                        var rot = dto.Rotation is { } rr && double.IsFinite(rr) ? rr : 0.0;
                        if (Math.Abs(rot) > 1e-5)
                        {
                            var cx = minX + absW * 0.5;
                            var cy = minY + absH * 0.5;
                            var cos = Math.Cos(rot);
                            var sin = Math.Sin(rot);
                            CadPointD Rot(double px, double py) => new(
                                cx + (px - cx) * cos - (py - cy) * sin,
                                cy + (px - cx) * sin + (py - cy) * cos);
                            nextDoc.AddPolyline(
                                [Rot(minX, minY), Rot(minX + absW, minY), Rot(minX + absW, minY + absH), Rot(minX, minY + absH)],
                                true,
                                layerId,
                                styleId,
                                fillStyleId,
                                entityName);
                        }
                        else
                        {
                            var rect = CadRectD.FromXYWH(minX, minY, absW, absH);
                            var cornerX = Math.Max(0, dto.CornerRadiusX ?? 0);
                            var cornerY = Math.Max(0, dto.CornerRadiusY ?? 0);
                            nextDoc.AddRectangle(rect, cornerX, cornerY, layerId, styleId, fillStyleId, entityName);
                        }
                    }
                    break;

                case "polyline":
                case "curve":
                    if (dto.Points is { Count: >= 2 } pts)
                    {
                        var valid = pts.Where(p => IsFinite(p.X, p.Y)).Select(p => new CadPointD(p.X, p.Y)).ToList();
                        if (valid.Count >= 2)
                            nextDoc.AddPolyline(valid, dto.Closed ?? false, layerId, styleId, fillStyleId, entityName);
                    }
                    break;

                case "spline":
                    if (dto.Points is { Count: >= 2 } spts)
                    {
                        var valid = spts.Where(p => IsFinite(p.X, p.Y)).Select(p => new CadPointD(p.X, p.Y)).ToList();
                        if (valid.Count >= 2)
                            nextDoc.AddSpline(valid, dto.Closed ?? false, layerId, styleId, fillStyleId, entityName);
                    }
                    break;

                case "ellipse":
                    if (dto.Cx is { } ecx && dto.Cy is { } ecy && dto.RadiusX is { } erx && dto.RadiusY is { } ery &&
                        IsFinite(ecx, ecy, erx, ery) && erx > 1e-6 && ery > 1e-6)
                    {
                        var rot = dto.Rotation is { } er && double.IsFinite(er) ? er : 0.0;
                        if (Math.Abs(rot) > 1e-5)
                        {
                            const int steps = 48;
                            var cos = Math.Cos(rot);
                            var sin = Math.Sin(rot);
                            var ring = new List<CadPointD>(steps);
                            for (var i = 0; i < steps; i++)
                            {
                                var a = i * Math.PI * 2 / steps;
                                var lx = Math.Cos(a) * erx;
                                var ly = Math.Sin(a) * ery;
                                ring.Add(new CadPointD(ecx + lx * cos - ly * sin, ecy + lx * sin + ly * cos));
                            }
                            nextDoc.AddPolyline(ring, true, layerId, styleId, fillStyleId, entityName);
                        }
                        else
                        {
                            nextDoc.AddEllipse(new CadPointD(ecx, ecy), erx, ery, layerId, styleId, fillStyleId, entityName);
                        }
                    }
                    break;

                case "text":
                    if (!string.IsNullOrEmpty(dto.Text) &&
                        dto.X is { } tx && dto.Y is { } ty &&
                        IsFinite(tx, ty))
                    {
                        var height = dto.TextHeight is { } th && double.IsFinite(th) && th > 0.1 ? th : 10.0;
                        var rot = dto.Rotation is { } r && double.IsFinite(r) ? r : 0.0;
                        nextDoc.AddText(dto.Text, new CadPointD(tx, ty), height, rot, layerId, styleId, null, entityName);
                    }
                    break;

                case "dimension":
                    if (dto.X1 is { } dx1 && dto.Y1 is { } dy1 && dto.X2 is { } dx2 && dto.Y2 is { } dy2 &&
                        IsFinite(dx1, dy1, dx2, dy2))
                    {
                        var p1 = new CadPointD(dx1, dy1);
                        var p2 = new CadPointD(dx2, dy2);
                        if (p1.DistanceTo(p2) > 1e-6)
                        {
                            var placement = dto.Px is { } px && dto.Py is { } py && IsFinite(px, py)
                                ? new CadPointD(px, py)
                                : new CadPointD((dx1 + dx2) * 0.5, (dy1 + dy2) * 0.5 + 12);
                            var kind = ParseDimKind(dto.DimKind);
                            var textH = dto.TextHeight is { } th && double.IsFinite(th) && th > 0.1 ? th : 3.5;
                            var dimStyle = new CadDimensionStyle(
                                TextHeight: textH,
                                ArrowSize: Math.Max(1.0, textH * 0.9),
                                Unit: nextDoc.DocumentSettings.Unit);
                            var def = new CadDimensionDefinition(
                                kind,
                                [new CadDimensionAnchor(p1), new CadDimensionAnchor(p2)],
                                placement,
                                dimStyle);
                            nextDoc.AddDimension(def, layerId);
                        }
                    }
                    break;
            }
        }

        using var outMs = new MemoryStream();
        await _storage.SaveAsync(nextDoc, outMs, ct);
        var liveCount = nextDoc.Entities.Values.Count(e => !e.IsErased);
        return (outMs.ToArray(), liveCount);
    }

    private static void ExpandBlockReference(
        CadDocument doc,
        CadBlockReference blockRef,
        CadMatrixD parentTransform,
        int depth,
        List<CadSceneEntityDto> output,
        ref long syntheticId)
    {
        if (depth >= MaxBlockRecursionDepth)
            return;
        if (!doc.Blocks.TryGetValue(blockRef.DefinitionBlockId, out var def))
            return;

        var combined = CadBlockTransform.Create(def, blockRef) * parentTransform;
        foreach (var childId in def.EntityIds)
        {
            if (!doc.TryGetEntity(childId, out var child) || child is null || child.IsErased)
                continue;

            if (child is CadBlockReference nested)
            {
                ExpandBlockReference(doc, nested, combined, depth + 1, output, ref syntheticId);
                continue;
            }

            var transformed = ConvertTransformedBlockChild(doc, child, blockRef.LayerId, combined, ref syntheticId);
            if (transformed is not null)
                output.Add(transformed);
        }
    }

    private static CadSceneEntityDto? ConvertTransformedBlockChild(
        CadDocument doc,
        CadEntity entity,
        LayerId fallbackLayerId,
        CadMatrixD matrix,
        ref long syntheticId)
    {
        var (colorHex, lineWeight, lineType) = ResolveAppearance(doc, entity);
        var layerId = entity.LayerId.Value > 0 ? entity.LayerId.Value : fallbackLayerId.Value;

        switch (entity)
        {
            case CadLine line:
                {
                    var p1 = matrix.TransformPoint(line.Start);
                    var p2 = matrix.TransformPoint(line.End);
                    return new CadSceneEntityDto(
                        syntheticId--, "line", layerId, line.Name, colorHex, entity.UseLayerColor, lineWeight,
                        entity.IsVisible, entity.IsLocked,
                        X1: p1.X, Y1: p1.Y, X2: p2.X, Y2: p2.Y, ReadOnlyGeometry: true, LineType: lineType);
                }
            case CadCircle circle:
                {
                    const int steps = 48;
                    var pts = new CadScenePointDto[steps];
                    for (var i = 0; i < steps; i++)
                    {
                        var ang = i * Math.PI * 2 / steps;
                        var p = matrix.TransformPoint(new CadPointD(
                            circle.Center.X + Math.Cos(ang) * circle.Radius,
                            circle.Center.Y + Math.Sin(ang) * circle.Radius));
                        pts[i] = new CadScenePointDto(p.X, p.Y);
                    }
                    return new CadSceneEntityDto(
                        syntheticId--, "curve", layerId, circle.Name, colorHex, entity.UseLayerColor, lineWeight,
                        entity.IsVisible, entity.IsLocked, Points: pts, Closed: true, ReadOnlyGeometry: true, LineType: lineType);
                }
            case CadPolyline poly:
                {
                    var pts = poly.Points.Select(p => matrix.TransformPoint(p))
                        .Select(p => new CadScenePointDto(p.X, p.Y)).ToArray();
                    return pts.Length >= 2
                        ? new CadSceneEntityDto(
                            syntheticId--, "curve", layerId, poly.Name, colorHex, entity.UseLayerColor, lineWeight,
                            entity.IsVisible, entity.IsLocked, Points: pts, Closed: poly.Closed, ReadOnlyGeometry: true, LineType: lineType)
                        : null;
                }
            case CadRectangle rect:
                {
                    var b = rect.FrameBounds;
                    var corners = new[]
                    {
                    matrix.TransformPoint(new CadPointD(b.MinX, b.MinY)),
                    matrix.TransformPoint(new CadPointD(b.MaxX, b.MinY)),
                    matrix.TransformPoint(new CadPointD(b.MaxX, b.MaxY)),
                    matrix.TransformPoint(new CadPointD(b.MinX, b.MaxY))
                }.Select(p => new CadScenePointDto(p.X, p.Y)).ToArray();
                    return new CadSceneEntityDto(
                        syntheticId--, "curve", layerId, rect.Name, colorHex, entity.UseLayerColor, lineWeight,
                        entity.IsVisible, entity.IsLocked, Points: corners, Closed: true, ReadOnlyGeometry: true, LineType: lineType);
                }
            case CadArc arc:
                {
                    var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(arc.SweepAngleRadians) / (Math.PI / 18)), 8, 64);
                    var pts = new CadScenePointDto[steps + 1];
                    for (var i = 0; i <= steps; i++)
                    {
                        var p = matrix.TransformPoint(arc.GetPointAtAngle(arc.StartAngleRadians + arc.SweepAngleRadians * i / steps));
                        pts[i] = new CadScenePointDto(p.X, p.Y);
                    }
                    return new CadSceneEntityDto(
                        syntheticId--, "curve", layerId, arc.Name, colorHex, entity.UseLayerColor, lineWeight,
                        entity.IsVisible, entity.IsLocked, Points: pts, Closed: false, ReadOnlyGeometry: true, LineType: lineType);
                }
            case CadText text:
                {
                    var pos = matrix.TransformPoint(text.Position);
                    return new CadSceneEntityDto(
                        syntheticId--, "text", layerId, text.Name, colorHex, entity.UseLayerColor, lineWeight,
                        entity.IsVisible, entity.IsLocked, X: pos.X, Y: pos.Y, Text: text.Text, TextHeight: text.Height,
                        Rotation: text.RotationRadians, ReadOnlyGeometry: true, LineType: lineType);
                }
            default:
                return null;
        }
    }

    private static CadSceneEntityDto? ConvertEntity(CadDocument doc, CadEntity entity)
    {
        var (colorHex, lineWeight, lineType) = ResolveAppearance(doc, entity);
        var (fillPattern, fillColorHex, fillOpacity) = ResolveFill(doc, entity);
        var useLayerColor = entity.UseLayerColor;

        switch (entity)
        {
            case CadLine line:
                return new CadSceneEntityDto(
                    line.Id.Value, "line", line.LayerId.Value, line.Name, colorHex, useLayerColor, lineWeight,
                    line.IsVisible, line.IsLocked,
                    X1: line.Start.X, Y1: line.Start.Y, X2: line.End.X, Y2: line.End.Y, LineType: lineType, ZIndex: line.ZIndex);

            case CadCircle circle:
                return new CadSceneEntityDto(
                    circle.Id.Value, "circle", circle.LayerId.Value, circle.Name, colorHex, useLayerColor, lineWeight,
                    circle.IsVisible, circle.IsLocked,
                    Cx: circle.Center.X, Cy: circle.Center.Y, Radius: circle.Radius, LineType: lineType,
                    FillPattern: fillPattern, FillColorHex: fillColorHex, FillOpacity: fillOpacity, ZIndex: circle.ZIndex);

            case CadArc arc:
                return new CadSceneEntityDto(
                    arc.Id.Value, "arc", arc.LayerId.Value, arc.Name, colorHex, useLayerColor, lineWeight,
                    arc.IsVisible, arc.IsLocked,
                    Cx: arc.Center.X, Cy: arc.Center.Y, Radius: arc.Radius,
                    StartAngle: arc.StartAngleRadians, SweepAngle: arc.SweepAngleRadians, LineType: lineType, ZIndex: arc.ZIndex);

            case CadRectangle rect:
                return new CadSceneEntityDto(
                    rect.Id.Value, "rectangle", rect.LayerId.Value, rect.Name, colorHex, useLayerColor, lineWeight,
                    rect.IsVisible, rect.IsLocked,
                    X: rect.FrameBounds.MinX, Y: rect.FrameBounds.MinY,
                    Width: rect.FrameBounds.Width, Height: rect.FrameBounds.Height,
                    CornerRadiusX: rect.CornerRadiusX, CornerRadiusY: rect.CornerRadiusY,
                    Rotation: rect.RotationRadians, LineType: lineType,
                    FillPattern: fillPattern, FillColorHex: fillColorHex, FillOpacity: fillOpacity, ZIndex: rect.ZIndex);

            case CadPolyline poly:
                return new CadSceneEntityDto(
                    poly.Id.Value, "polyline", poly.LayerId.Value, poly.Name, colorHex, useLayerColor, lineWeight,
                    poly.IsVisible, poly.IsLocked,
                    Points: poly.Points.Select(p => new CadScenePointDto(p.X, p.Y)).ToArray(),
                    Closed: poly.Closed, LineType: lineType,
                    FillPattern: fillPattern, FillColorHex: fillColorHex, FillOpacity: fillOpacity, ZIndex: poly.ZIndex);

            case CadEllipse ellipse:
                return new CadSceneEntityDto(
                    ellipse.Id.Value, "ellipse", ellipse.LayerId.Value, ellipse.Name, colorHex, useLayerColor, lineWeight,
                    ellipse.IsVisible, ellipse.IsLocked,
                    Cx: ellipse.Center.X, Cy: ellipse.Center.Y,
                    RadiusX: ellipse.RadiusX, RadiusY: ellipse.RadiusY,
                    Rotation: ellipse.RotationRadians, LineType: lineType,
                    FillPattern: fillPattern, FillColorHex: fillColorHex, FillOpacity: fillOpacity, ZIndex: ellipse.ZIndex);

            case CadEllipseArc earc:
                {
                    var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(earc.SweepAngleRadians) / (Math.PI / 18)), 8, 96);
                    var pts = new CadScenePointDto[steps + 1];
                    for (var i = 0; i <= steps; i++)
                    {
                        var p = earc.GetPointAtAngle(earc.StartAngleRadians + earc.SweepAngleRadians * i / steps);
                        pts[i] = new CadScenePointDto(p.X, p.Y);
                    }
                    return new CadSceneEntityDto(
                        earc.Id.Value, "curve", earc.LayerId.Value, earc.Name, colorHex, useLayerColor, lineWeight,
                        earc.IsVisible, earc.IsLocked,
                        Points: pts, Closed: false, ReadOnlyGeometry: true, LineType: lineType);
                }

            case CadSpline spline:
                {
                    var pts = (spline.FitPoints.Count >= 2 ? spline.FitPoints : spline.EnumerateFlattenedPoints(16))
                        .Select(p => new CadScenePointDto(p.X, p.Y))
                        .ToArray();
                    if (pts.Length < 2)
                        return null;
                    return new CadSceneEntityDto(
                        spline.Id.Value, "spline", spline.LayerId.Value, spline.Name, colorHex, useLayerColor, lineWeight,
                        spline.IsVisible, spline.IsLocked,
                        Points: pts, Closed: spline.Closed, ReadOnlyGeometry: false, LineType: lineType,
                        FillPattern: fillPattern, FillColorHex: fillColorHex, FillOpacity: fillOpacity, ZIndex: spline.ZIndex);
                }

            case CadCompositePath composite:
                {
                    var pts = composite.EnumerateFlattenedPoints()
                        .Select(p => new CadScenePointDto(p.X, p.Y))
                        .ToArray();
                    if (pts.Length < 2)
                        return null;
                    return new CadSceneEntityDto(
                        composite.Id.Value, "curve", composite.LayerId.Value, composite.Name, colorHex, useLayerColor, lineWeight,
                        composite.IsVisible, composite.IsLocked,
                        Points: pts, Closed: composite.Closed, ReadOnlyGeometry: true, LineType: lineType);
                }

            case CadText text:
                return new CadSceneEntityDto(
                    text.Id.Value, "text", text.LayerId.Value, text.Name, colorHex, useLayerColor, lineWeight,
                    text.IsVisible, text.IsLocked,
                    X: text.Position.X, Y: text.Position.Y,
                    Text: text.Text, TextHeight: text.Height, Rotation: text.RotationRadians, LineType: lineType);

            case CadShapeText shapeText:
                return new CadSceneEntityDto(
                    shapeText.Id.Value, "text", shapeText.LayerId.Value, shapeText.Name, colorHex, useLayerColor, lineWeight,
                    shapeText.IsVisible, shapeText.IsLocked,
                    X: shapeText.Position.X, Y: shapeText.Position.Y,
                    Text: shapeText.Text, TextHeight: shapeText.Height, Rotation: shapeText.RotationRadians, LineType: lineType);

            case CadDimension dim:
                {
                    var anchors = dim.Definition.Anchors;
                    var a0 = anchors.Length > 0 ? anchors[0].Point : CadPointD.Origin;
                    var a1 = anchors.Length > 1 ? anchors[1].Point : a0;
                    var segments = dim.Strokes
                        .Select(s => new CadSceneSegmentDto(s.Start.X, s.Start.Y, s.End.X, s.End.Y))
                        .ToArray();
                    return new CadSceneEntityDto(
                        dim.Id.Value, "dimension", dim.LayerId.Value, dim.Name, colorHex, useLayerColor, lineWeight,
                        dim.IsVisible, dim.IsLocked,
                        X1: a0.X, Y1: a0.Y, X2: a1.X, Y2: a1.Y,
                        Px: dim.Definition.Placement.X, Py: dim.Definition.Placement.Y,
                        DimKind: dim.Definition.Kind.ToString().ToLowerInvariant(),
                        DisplayText: dim.DisplayText,
                        Measurement: dim.Measurement,
                        TextHeight: dim.Definition.Style.TextHeight,
                        Segments: segments, LineType: lineType);
                }

            default:
                {
                    var eb = entity.Bounds;
                    if (eb.IsEmpty || !IsFinite(eb.MinX, eb.MinY, eb.MaxX, eb.MaxY))
                        return null;
                    var boxPts = new[]
                    {
                    new CadScenePointDto(eb.MinX, eb.MinY),
                    new CadScenePointDto(eb.MaxX, eb.MinY),
                    new CadScenePointDto(eb.MaxX, eb.MaxY),
                    new CadScenePointDto(eb.MinX, eb.MaxY)
                };
                    return new CadSceneEntityDto(
                        entity.Id.Value, "curve", entity.LayerId.Value, entity.Name, colorHex, useLayerColor, lineWeight,
                        entity.IsVisible, entity.IsLocked,
                        Points: boxPts, Closed: true, ReadOnlyGeometry: true, LineType: lineType);
                }
        }
    }

    private static (string ColorHex, double LineWeight, string LineType) ResolveAppearance(CadDocument doc, CadEntity entity)
    {
        var layer = doc.TryGetLayer(entity.LayerId, out var foundLayer) && foundLayer is not null
            ? foundLayer
            : doc.GetLayer(LayerId.Default);

        var color = layer.Color;
        var weight = layer.LineWeight.ExplicitMillimeters ?? CadLineWeight.DefaultMillimeters;
        var lineType = "continuous";

        if (entity is ICadGraphicStyledEntity { GraphicStyleId: { } styleId } &&
            doc.TryGetStyle(styleId, out var style) &&
            style is CadGraphicStyle graphicStyle)
        {
            if (!entity.UseLayerColor)
                color = graphicStyle.StrokeColor;
            if (!entity.UseLayerLineWeight && graphicStyle.LineWeight.ExplicitMillimeters is { } sw)
                weight = sw;
            if (doc.LineTypes.TryGetValue(graphicStyle.LineTypeId, out var lt))
                lineType = ClassifyLineType(lt.Name);
        }

        if (!entity.UseLayerLineWeight && entity.LineWeight?.ExplicitMillimeters is { } ew)
            weight = ew;

        return (ToHex(color), weight, lineType);
    }

    private static (string? FillPattern, string? FillColorHex, double? FillOpacity) ResolveFill(CadDocument doc, CadEntity entity)
    {
        if (entity is not ICadFillStyledEntity { FillStyleId: { } fillId } ||
            !doc.TryGetStyle(fillId, out var style))
        {
            return (null, null, null);
        }

        if (style is CadGradientFillStyle grad && grad.Stops.Count > 0)
        {
            var c = grad.Stops[0].Color;
            return ("solid", ToHex(c), Math.Round(c.A / 255.0, 2));
        }

        if (style is CadHatchFillStyle hatch)
        {
            var patternName = doc.HatchPatterns.TryGetValue(hatch.PatternId, out var pat)
                ? pat.Name.ToLowerInvariant()
                : "diagonal";
            var normalized = patternName.Contains("cross") || patternName.Contains("grid")
                ? "cross"
                : patternName.Contains("horiz")
                    ? "horizontal"
                    : patternName.Contains("vert")
                        ? "vertical"
                        : "diagonal";
            return (normalized, ToHex(hatch.ForegroundColor), 0.35);
        }

        return (null, null, null);
    }

    private static string ClassifyLineType(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "continuous";
        var lower = name.Trim().ToLowerInvariant();
        if (lower.Contains("center") || lower.Contains("dashdot"))
            return "center";
        if (lower.Contains("dot"))
            return "dotted";
        if (lower.Contains("dash") || lower.Contains("hidden"))
            return "dashed";
        return "continuous";
    }

    private static string NormalizeLineType(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "dashed" => "dashed",
        "center" => "center",
        "dotted" => "dotted",
        _ => "continuous"
    };

    private static string ToHex(CadColor c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static CadColor ParseHexColor(string? hex, CadColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return CadColor.FromRgb(r, g, b);
        }
        return fallback;
    }

    private static CadDimensionKind ParseDimKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "linearx" => CadDimensionKind.LinearX,
        "lineary" => CadDimensionKind.LinearY,
        "radius" => CadDimensionKind.Radius,
        "diameter" => CadDimensionKind.Diameter,
        _ => CadDimensionKind.Aligned
    };

    private static string MakeUniqueName(string desired, HashSet<string> used)
    {
        if (!used.Contains(desired))
            return desired;
        for (var i = 2; ; i++)
        {
            var candidate = $"{desired} ({i})";
            if (!used.Contains(candidate))
                return candidate;
        }
    }

    private static bool IsFinite(params double[] values)
    {
        foreach (var v in values)
        {
            if (!double.IsFinite(v))
                return false;
        }
        return true;
    }
}
