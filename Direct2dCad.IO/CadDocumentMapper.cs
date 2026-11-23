using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.FileFormat.Common;
using Direct2dCad.IO.FileFormat.Entities;
using Direct2dCad.IO.FileFormat.Layers;
using Direct2dCad.IO.FileFormat.Sections;
using Direct2dCad.IO.FileFormat.Styles;

namespace Direct2dCad.IO;

internal static class CadDocumentMapper
{
    internal static ILookup<Type, CadEntity> IndexEntities(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Entities.Values
            .Where(entity => IsSaved(document, entity))
            .ToLookup(static entity => entity.GetType());
    }

    /// <summary>
    /// Erased entities are saved as undo payloads, except ones that point at a layer, style
    /// or block that undo has removed: those would make the whole file fail to load, and
    /// only the in-memory redo that adds the table entry back could ever restore them.
    /// </summary>
    internal static bool IsSaved(CadDocument document, CadEntity entity)
    {
        return CadDocumentReferenceValidation.IsOwnerSaved(document, entity) &&
               (!entity.IsErased || CadDocumentReferenceValidation.HasResolvableReferences(document, entity));
    }

    internal static CadDocumentSection ToDocumentSection(CadDocument document)
    {
        return new CadDocumentSection
        {
            Id = document.Id.Value,
            Name = document.Name
        };
    }

    internal static CadSettingsSection ToSettingsSection(CadDocument document)
    {
        return new CadSettingsSection
        {
            Unit = document.DocumentSettings.Unit,
            GridSnapEnabled = document.ViewSettings.Snap.GridEnabled,
            ObjectSnapEnabled = document.ViewSettings.Snap.ObjectsEnabled,
            OrthoEnabled = document.ViewSettings.Snap.OrthoEnabled,
            PolarEnabled = document.ViewSettings.Snap.PolarEnabled,
            PolarIncrementDegrees = document.ViewSettings.Snap.PolarIncrementDegrees,
            SnapScreenTolerance = document.ViewSettings.Snap.ScreenTolerance,
            ObjectSnapModes = document.ViewSettings.Snap.Modes,
            LengthPrecision = document.DocumentSettings.LengthPrecision,
            AnglePrecision = document.DocumentSettings.AnglePrecision,
            BackgroundColor = ToData(document.ViewSettings.BackgroundColor),
            GridType = document.ViewSettings.Grid.Type,
            GridSpacingX = document.ViewSettings.Grid.SpacingX,
            GridSpacingY = document.ViewSettings.Grid.SpacingY,
            GridMinorSpacingX = document.ViewSettings.Grid.MinorSpacingX,
            GridMinorSpacingY = document.ViewSettings.Grid.MinorSpacingY,
            GridSpacingPresets = document.ViewSettings.Grid.SpacingPresets
                .Select(preset => new CadGridSpacingPresetData
                {
                    Id = preset.Id,
                    Name = preset.Name,
                    SpacingX = preset.SpacingX,
                    SpacingY = preset.SpacingY,
                    LinkAxes = preset.LinkAxes
                })
                .ToList(),
            GridMajorSpacingPresetId = document.ViewSettings.Grid.MajorSpacingPresetId,
            GridMinorSpacingPresetId = document.ViewSettings.Grid.MinorSpacingPresetId,
            GridSubdivision = document.ViewSettings.Grid.Subdivision,
            GridSnapSpacingX = document.ViewSettings.Grid.SnapSpacingX,
            GridSnapSpacingY = document.ViewSettings.Grid.SnapSpacingY,
            GridMinimumScreenSpacing = document.ViewSettings.Grid.MinimumScreenSpacing,
            GridMinimumWorldSpacing = document.ViewSettings.Grid.MinimumWorldSpacing,
            GridMinorLineColor = ToData(document.ViewSettings.Grid.MinorLineColor),
            GridMajorLineColor = ToData(document.ViewSettings.Grid.MajorLineColor),
            GridMinorLineWidth = document.ViewSettings.Grid.MinorLineWidth,
            GridMajorLineWidth = document.ViewSettings.Grid.MajorLineWidth,
            GridSnapMarkerColor = ToData(document.ViewSettings.Grid.SnapMarkerColor),
            GridSnapMarkerLength = document.ViewSettings.Grid.SnapMarkerLength,
            GridSnapMarkerStrokeWidth = document.ViewSettings.Grid.SnapMarkerStrokeWidth,
            GridSnapMarkerType = document.ViewSettings.Grid.SnapMarkerType,
            OriginPosition = ToData(document.ViewSettings.Origin.Position),
            OriginColor = ToData(document.ViewSettings.Origin.Color),
            OriginStrokeWidth = document.ViewSettings.Origin.StrokeWidth,
            OriginDisplayType = document.ViewSettings.Origin.DisplayType,
            OriginMarkerType = document.ViewSettings.Origin.MarkerType,
            OriginLinePattern = document.ViewSettings.Origin.LinePattern,
            OriginSize = document.ViewSettings.Origin.Size,
            DefaultLayerDrawingPriority = document.DocumentSettings.LayerDrawingPriority.DefaultPriority,
            LayerDrawingPriorities = document.DocumentSettings.LayerDrawingPriority.Priorities
                .Select(x => new CadLayerDrawingPriorityData
                {
                    LayerId = x.Key.Value,
                    Priority = x.Value
                })
                .ToList()
        };
    }

    internal static CadLayerSection ToLayerSection(CadDocument document)
    {
        return new CadLayerSection
        {
            Layers = document.Layers.Values
                .Select(x => new CadLayerData
                {
                    Id = x.Id.Value,
                    Name = x.Name,
                    IsVisible = x.IsVisible,
                    IsLocked = x.IsLocked,
                    IsFrozen = x.IsFrozen,
                    Color = ToData(x.Color),
                    LineWeight = x.LineWeight.Value,
                    DefaultGraphicStyleId = x.DefaultGraphicStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadStylesSection ToStylesSection(CadDocument document)
    {
        return new CadStylesSection
        {
            Styles = document.Styles.Values.Select(ToData).ToList(),
            HatchPatterns = document.HatchPatterns.Values.Select(ToData).ToList(),
            LineTypes = document.LineTypes.Values.Select(ToData).ToList()
        };
    }

    internal static CadLayoutsSection ToLayoutsSection(CadDocument document)
    {
        return new CadLayoutsSection
        {
            Layouts = document.Layouts.Values
                .OrderBy(layout => layout.Id.Value)
                .Select(layout => new CadLayoutData
                {
                    Id = layout.Id.Value,
                    Name = layout.Name,
                    PaperSpaceBlockId = layout.PaperSpaceBlockId.Value,
                    PaperWidth = layout.PaperWidth,
                    PaperHeight = layout.PaperHeight,
                    MarginLeft = layout.MarginLeft,
                    MarginTop = layout.MarginTop,
                    MarginRight = layout.MarginRight,
                    MarginBottom = layout.MarginBottom,
                    PaperColorArgb = PackColor(layout.PaperColor),
                    Viewports = layout.Viewports.Select(viewport => new CadLayoutViewportData
                    {
                        Id = viewport.Id.Value,
                        MinX = viewport.Bounds.MinX,
                        MinY = viewport.Bounds.MinY,
                        MaxX = viewport.Bounds.MaxX,
                        MaxY = viewport.Bounds.MaxY,
                        ModelCenterX = viewport.ModelCenter.X,
                        ModelCenterY = viewport.ModelCenter.Y,
                        Scale = viewport.Scale,
                        RotationRadians = viewport.RotationRadians,
                        IsVisible = viewport.IsVisible,
                        IsLocked = viewport.IsLocked
                    }).ToList()
                })
                .ToList()
        };
    }

    internal static CadBlocksSection ToBlocksSection(CadDocument document)
    {
        return new CadBlocksSection
        {
            Blocks = document.Blocks.Values
                .Where(block => !block.IsSystem)
                .OrderBy(block => block.Id.Value)
                .Select(block => new CadBlockDefinitionData
                {
                    Id = block.Id.Value,
                    Name = block.Name,
                    BasePoint = ToData(block.BasePoint),
                    Kind = block.Kind,
                    IsReadOnly = block.IsReadOnly
                })
                .ToList(),
            EntityOrders = document.Blocks.Values
                .Where(block => block.EntityIds.Count > 1)
                .OrderBy(block => block.Id.Value)
                .Select(block => new CadBlockEntityOrderData
                {
                    BlockId = block.Id.Value,
                    EntityIds = block.EntityIds.Select(id => id.Value).ToArray()
                })
                .ToList()
        };
    }

    /// <summary>Puts every block's entities back in the saved draw order once all are loaded.</summary>
    internal static void ApplyBlockEntityOrders(CadDocument document, CadBlocksSection section)
    {
        foreach (var order in section.EntityOrders ?? [])
            document.RestoreBlockEntityOrderForStorage(
                new BlockId(order.BlockId),
                order.EntityIds.Select(id => new EntityId(id)));
    }

    internal static CadLinesSection ToLinesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadLinesSection
        {
            Lines = entities[typeof(CadLine)]
                .Cast<CadLine>()
                .Select(x => new CadLineData
                {
                    Entity = ToEntityData(x),
                    Start = ToData(x.Start),
                    End = ToData(x.End),
                    GraphicStyleId = x.GraphicStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadCirclesSection ToCirclesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadCirclesSection
        {
            Circles = entities[typeof(CadCircle)]
                .Cast<CadCircle>()
                .Select(x => new CadCircleData
                {
                    Entity = ToEntityData(x),
                    Center = ToData(x.Center),
                    Radius = x.Radius,
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    FillStyleId = x.FillStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadEllipsesSection ToEllipsesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadEllipsesSection
        {
            Ellipses = entities[typeof(CadEllipse)]
                .Cast<CadEllipse>()
                .Select(x => new CadEllipseData
                {
                    RotationRadians = x.RotationRadians,
                    Entity = ToEntityData(x),
                    Center = ToData(x.Center),
                    RadiusX = x.RadiusX,
                    RadiusY = x.RadiusY,
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    FillStyleId = x.FillStyleId?.Value
                })
                .ToList(),
            EllipseArcs = entities[typeof(CadEllipseArc)]
                .Cast<CadEllipseArc>()
                .Select(x => new CadEllipseArcData
                {
                    RotationRadians = x.RotationRadians,
                    Entity = ToEntityData(x),
                    Center = ToData(x.Center),
                    RadiusX = x.RadiusX,
                    RadiusY = x.RadiusY,
                    StartAngleRadians = x.StartAngleRadians,
                    SweepAngleRadians = x.SweepAngleRadians,
                    GraphicStyleId = x.GraphicStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadArcsSection ToArcsSection(ILookup<Type, CadEntity> entities)
    {
        return new CadArcsSection
        {
            Arcs = entities[typeof(CadArc)]
                .Cast<CadArc>()
                .Select(x => new CadArcData
                {
                    Entity = ToEntityData(x),
                    Center = ToData(x.Center),
                    Radius = x.Radius,
                    StartAngleRadians = x.StartAngleRadians,
                    SweepAngleRadians = x.SweepAngleRadians,
                    GraphicStyleId = x.GraphicStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadRectanglesSection ToRectanglesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadRectanglesSection
        {
            Rectangles = entities[typeof(CadRectangle)]
                .Cast<CadRectangle>()
                .Select(x => new CadRectangleData
                {
                    RotationRadians = x.RotationRadians,
                    Entity = ToEntityData(x),
                    Min = ToData(new CadPointD(x.FrameBounds.MinX, x.FrameBounds.MinY)),
                    Max = ToData(new CadPointD(x.FrameBounds.MaxX, x.FrameBounds.MaxY)),
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    FillStyleId = x.FillStyleId?.Value,
                    CornerRadiusX = x.CornerRadiusX,
                    CornerRadiusY = x.CornerRadiusY
                })
                .ToList()
        };
    }

    internal static CadPolylinesSection ToPolylinesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadPolylinesSection
        {
            Polylines = entities[typeof(CadPolyline)]
                .Cast<CadPolyline>()
                .Select(x => new CadPolylineData
                {
                    Entity = ToEntityData(x),
                    Points = x.Points.Select(ToData).ToList(),
                    Closed = x.Closed,
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    FillStyleId = x.FillStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadSplinesSection ToSplinesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadSplinesSection
        {
            Splines = entities[typeof(CadSpline)]
                .Cast<CadSpline>()
                .Select(x => new CadSplineData
                {
                    Entity = ToEntityData(x),
                    FitPoints = x.FitPoints.Select(ToData).ToList(),
                    Nurbs = new CadNurbsData
                    {
                        Degree = x.Degree, ControlPoints = x.ControlPoints.Select(ToData).ToList(),
                        Knots = x.Knots.ToList(), Weights = x.Weights.ToList(), Periodic = x.Nurbs.IsPeriodic
                    },
                    Closed = x.Closed,
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    FillStyleId = x.FillStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadTextsSection ToTextsSection(ILookup<Type, CadEntity> entities)
    {
        return new CadTextsSection
        {
            Texts = entities[typeof(CadText)]
                .Cast<CadText>()
                .Select(x => new CadTextData
                {
                    Entity = ToEntityData(x),
                    Text = x.Text,
                    Position = ToData(x.Position),
                    Height = x.Height,
                    RotationRadians = x.RotationRadians,
                    TextStyleId = x.TextStyleId?.Value,
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    IsInverted = x.IsInverted,
                    InvertedMarginFactor = x.InvertedMarginFactor,
                    LocalBoundsMin = x.RequiresBoundsMeasurement
                        ? null
                        : ToData(new CadPointD(x.LocalBounds.MinX, x.LocalBounds.MinY)),
                    LocalBoundsMax = x.RequiresBoundsMeasurement
                        ? null
                        : ToData(new CadPointD(x.LocalBounds.MaxX, x.LocalBounds.MaxY))
                })
                .ToList()
        };
    }

    internal static CadShapeTextsSection ToShapeTextsSection(ILookup<Type, CadEntity> entities)
    {
        return new CadShapeTextsSection
        {
            ShapeTexts = entities[typeof(CadShapeText)]
                .Cast<CadShapeText>()
                .Select(x => new CadShapeTextData
                {
                    Entity = ToEntityData(x),
                    Text = x.Text,
                    Position = ToData(x.Position),
                    Height = x.Height,
                    RotationRadians = x.RotationRadians,
                    WidthFactor = x.WidthFactor,
                    CharacterSpacingFactor = x.CharacterSpacingFactor,
                    ObliqueAngleRadians = x.ObliqueAngleRadians,
                    GraphicStyleId = x.GraphicStyleId?.Value,
                    IsInverted = x.IsInverted,
                    InvertedMarginFactor = x.InvertedMarginFactor,
                    ShapeFontId = x.ShapeFontId.Value
                })
                .ToList()
        };
    }

    internal static CadImagesSection ToImagesSection(ILookup<Type, CadEntity> entities)
    {
        return new CadImagesSection
        {
            Images = entities[typeof(CadImage)]
                .Cast<CadImage>()
                .Select(x => new CadImageData
                {
                    Entity = ToEntityData(x),
                    Min = ToData(new CadPointD(x.FrameBounds.MinX, x.FrameBounds.MinY)),
                    Max = ToData(new CadPointD(x.FrameBounds.MaxX, x.FrameBounds.MaxY)),
                    PixelWidth = x.PixelWidth,
                    PixelHeight = x.PixelHeight,
                    Stride = x.Stride,
                    Pixels = x.PixelMemory,
                    ContentType = x.ContentType,
                    SourceName = x.SourceName,
                    Opacity = x.Opacity,
                    RotationRadians = x.RotationRadians
                })
                .ToList()
        };
    }

    internal static CadOleObjectsSection ToOleObjectsSection(ILookup<Type, CadEntity> entities)
    {
        return new CadOleObjectsSection
        {
            OleObjects = entities[typeof(CadOleObject)]
                .Cast<CadOleObject>()
                .Select(x => new CadOleObjectData
                {
                    Entity = ToEntityData(x),
                    Min = ToData(new CadPointD(x.Bounds.MinX, x.Bounds.MinY)),
                    Max = ToData(new CadPointD(x.Bounds.MaxX, x.Bounds.MaxY)),
                    OleBytes = x.OleMemory,
                    ContentType = x.ContentType,
                    SourceName = x.SourceName,
                    Opacity = x.Opacity
                })
                .ToList()
        };
    }

    internal static CadCompositePathsSection ToCompositePathsSection(ILookup<Type, CadEntity> entities)
    {
        return new CadCompositePathsSection
        {
            CompositePaths = entities[typeof(CadCompositePath)]
                .Cast<CadCompositePath>()
                .Select(path => new CadCompositePathData
                {
                    Entity = ToEntityData(path),
                    StartPoint = ToData(path.StartPoint),
                    Segments = path.Segments.Select(ToCompositePathSegmentData).ToList(),
                    Closed = path.Closed,
                    GraphicStyleId = path.GraphicStyleId?.Value,
                    FillStyleId = path.FillStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadBlockReferencesSection ToBlockReferencesSection(
        CadDocument document,
        ILookup<Type, CadEntity> entities)
    {
        return new CadBlockReferencesSection
        {
            BlockReferences = entities[typeof(CadBlockReference)]
                .Cast<CadBlockReference>()
                .Where(reference => document.Blocks.ContainsKey(reference.DefinitionBlockId))
                .Select(reference => new CadBlockReferenceData
                {
                    Entity = ToEntityData(reference),
                    DefinitionBlockId = reference.DefinitionBlockId.Value,
                    Position = ToData(reference.Position),
                    RotationRadians = reference.RotationRadians,
                    ScaleX = reference.ScaleX,
                    ScaleY = reference.ScaleY,
                    GraphicStyleId = reference.GraphicStyleId?.Value
                })
                .ToList()
        };
    }

    internal static CadDocument FromSections(
        CadDocumentSection documentInfo,
        CadSettingsSection settings,
        CadLayerSection layers,
        CadStylesSection styles,
        CadLayoutsSection layouts,
        CadBlocksSection blocks,
        CadLinesSection lines,
        CadCirclesSection circles,
        CadEllipsesSection ellipses,
        CadArcsSection arcs,
        CadRectanglesSection rectangles,
        CadPolylinesSection polylines,
        CadSplinesSection splines,
        CadCompositePathsSection compositePaths,
        CadTextsSection texts,
        CadShapeTextsSection shapeTexts,
        CadImagesSection images,
        CadOleObjectsSection oleObjects,
        CadBlockReferencesSection blockReferences, CancellationToken cancellationToken = default)
    {
        var document = new CadDocument(
            new DocumentId(documentInfo.Id),
            documentInfo.Name,
            new CadIdGenerator());

        var entityCount = checked(
            lines.Lines.Count +
            circles.Circles.Count +
            ellipses.Ellipses.Count +
            (ellipses.EllipseArcs?.Count ?? 0) +
            arcs.Arcs.Count +
            rectangles.Rectangles.Count +
            polylines.Polylines.Count +
            splines.Splines.Count +
            compositePaths.CompositePaths.Count +
            texts.Texts.Count +
            shapeTexts.ShapeTexts.Count +
            images.Images.Count +
            oleObjects.OleObjects.Count +
            blockReferences.BlockReferences.Count);
        document.EnsureCapacityForImport(
            layers.Layers.Count + 1,
            blocks.Blocks.Count + layouts.Layouts.Count + 2,
            entityCount,
            styles.Styles.Count + 1,
            (styles.HatchPatterns?.Count ?? 0),
            layouts.Layouts.Count + 1,
            blockReferences.BlockReferences.Count);

        ApplySettings(document, settings,cancellationToken);
        ApplyStyles(document, styles,cancellationToken);
        ApplyLayers(document, layers,cancellationToken);
        ApplyLayouts(document, layouts,cancellationToken);
        ApplyBlocks(document, blocks,cancellationToken);
        ApplyEntities(document, lines, circles, ellipses, arcs, rectangles, polylines, splines, compositePaths, texts, shapeTexts, images, oleObjects, cancellationToken);
        ApplyBlockReferences(document, blockReferences, cancellationToken);
        CadDocumentReferenceValidation.ValidateKnownReferences(document,cancellationToken);
        document.RefreshBlockReferenceBounds(cancellationToken);

        return document;
    }

    private static void ApplyBlocks(CadDocument document, CadBlocksSection section,CancellationToken cancellationToken=default)
    {
        foreach (var block in section.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blockId = new BlockId(block.Id);
            if (document.Blocks.ContainsKey(blockId))
                continue;
            document.RestoreBlockDefinition(
                blockId,
                block.Name,
                FromData(block.BasePoint),
                block.Kind,
                block.IsReadOnly);
        }
    }

    private static void ApplyBlockReferences(CadDocument document, CadBlockReferencesSection section, CancellationToken cancellationToken = default)
    {
        foreach (var data in section.BlockReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = new CadBlockReference(
                new EntityId(data.Entity.Id),
                new LayerId(data.Entity.LayerId),
                new BlockId(data.Entity.OwnerBlockId),
                new BlockId(data.DefinitionBlockId),
                FromData(data.Position),
                data.RotationRadians,
                data.ScaleX,
                data.ScaleY,
                data.Entity.Name);
            reference.SetGraphicStyleInternal(ToStyleId(data.GraphicStyleId));
            ApplyEntityState(document, reference, data.Entity);
            document.AddEntityCore(reference);
        }
    }

    private static void ApplySettings(CadDocument document, CadSettingsSection settings,CancellationToken cancellationToken=default)
    {
        document.ViewSettings.Snap = new CadSnapSettings
        {
            GridEnabled = settings.GridSnapEnabled, ObjectsEnabled = settings.ObjectSnapEnabled,
            OrthoEnabled = settings.OrthoEnabled, PolarEnabled = settings.PolarEnabled,
            PolarIncrementDegrees = settings.PolarIncrementDegrees, ScreenTolerance = settings.SnapScreenTolerance,
            Modes = settings.ObjectSnapModes
        };
        document.ViewSettings.Snap.Validate();
        document.DocumentSettings.SetUnit(settings.Unit);
        document.DocumentSettings.SetLengthPrecision(settings.LengthPrecision);
        document.DocumentSettings.SetAnglePrecision(settings.AnglePrecision);
        document.ViewSettings.BackgroundColor = FromData(settings.BackgroundColor);
        document.ViewSettings.Grid.Type = settings.GridType;
        document.ViewSettings.Grid.SpacingX = settings.GridSpacingX;
        document.ViewSettings.Grid.SpacingY = settings.GridSpacingY;
        document.ViewSettings.Grid.Subdivision = settings.GridSubdivision;
        document.ViewSettings.Grid.MinorSpacingX = settings.GridMinorSpacingX is > 0
            ? settings.GridMinorSpacingX.Value
            : ResolveLegacyMinorSpacing(settings.GridSpacingX, settings.GridSubdivision, settings.GridSnapSpacingX);
        document.ViewSettings.Grid.MinorSpacingY = settings.GridMinorSpacingY is > 0
            ? settings.GridMinorSpacingY.Value
            : ResolveLegacyMinorSpacing(settings.GridSpacingY, settings.GridSubdivision, settings.GridSnapSpacingY);
        document.ViewSettings.Grid.SnapSpacingX = settings.GridSnapSpacingX;
        document.ViewSettings.Grid.SnapSpacingY = settings.GridSnapSpacingY;
        if (settings.GridSpacingPresets is { Count: > 0 })
        {
            document.ViewSettings.Grid.ReplaceSpacingPresets(
                settings.GridSpacingPresets.Select(preset => new CadGridSpacingPreset(
                    preset.Id,
                    preset.Name,
                    preset.SpacingX,
                    preset.SpacingY,
                    preset.LinkAxes)),
                settings.GridMajorSpacingPresetId,
                settings.GridMinorSpacingPresetId);
        }
        else
        {
            document.ViewSettings.Grid.EnsurePresetSelections();
        }
        document.ViewSettings.Grid.MinimumScreenSpacing = settings.GridMinimumScreenSpacing > 0
            ? settings.GridMinimumScreenSpacing
            : document.ViewSettings.Grid.MinimumScreenSpacing;
        document.ViewSettings.Grid.MinimumWorldSpacing = settings.GridMinimumWorldSpacing is > 0
            ? settings.GridMinimumWorldSpacing.Value
            : document.ViewSettings.Grid.MinimumWorldSpacing;
        document.ViewSettings.Grid.MinorLineColor = settings.GridMinorLineColor.HasValue
            ? FromData(settings.GridMinorLineColor.Value)
            : document.ViewSettings.Grid.MinorLineColor;
        document.ViewSettings.Grid.MajorLineColor = settings.GridMajorLineColor.HasValue
            ? FromData(settings.GridMajorLineColor.Value)
            : document.ViewSettings.Grid.MajorLineColor;
        document.ViewSettings.Grid.MinorLineWidth = settings.GridMinorLineWidth is > 0
            ? settings.GridMinorLineWidth.Value
            : document.ViewSettings.Grid.MinorLineWidth;
        document.ViewSettings.Grid.MajorLineWidth = settings.GridMajorLineWidth is > 0
            ? settings.GridMajorLineWidth.Value
            : document.ViewSettings.Grid.MajorLineWidth;
        document.ViewSettings.Grid.SnapMarkerColor = settings.GridSnapMarkerColor.HasValue
            ? FromData(settings.GridSnapMarkerColor.Value)
            : document.ViewSettings.Grid.SnapMarkerColor;
        document.ViewSettings.Grid.SnapMarkerLength = settings.GridSnapMarkerLength is > 0
            ? settings.GridSnapMarkerLength.Value
            : document.ViewSettings.Grid.SnapMarkerLength;
        document.ViewSettings.Grid.SnapMarkerStrokeWidth = settings.GridSnapMarkerStrokeWidth is > 0
            ? settings.GridSnapMarkerStrokeWidth.Value
            : document.ViewSettings.Grid.SnapMarkerStrokeWidth;
        document.ViewSettings.Grid.SnapMarkerType = settings.GridSnapMarkerType
            ?? document.ViewSettings.Grid.SnapMarkerType;
        document.ViewSettings.Origin.Position = settings.OriginPosition.HasValue
            ? FromData(settings.OriginPosition.Value)
            : document.ViewSettings.Origin.Position;
        document.ViewSettings.Origin.Color = settings.OriginColor.HasValue
            ? FromData(settings.OriginColor.Value)
            : document.ViewSettings.Origin.Color;
        document.ViewSettings.Origin.StrokeWidth = settings.OriginStrokeWidth is > 0
            ? settings.OriginStrokeWidth.Value
            : document.ViewSettings.Origin.StrokeWidth;
        document.ViewSettings.Origin.DisplayType = settings.OriginDisplayType
            ?? document.ViewSettings.Origin.DisplayType;
        document.ViewSettings.Origin.MarkerType = settings.OriginMarkerType
            ?? document.ViewSettings.Origin.MarkerType;
        document.ViewSettings.Origin.LinePattern = settings.OriginLinePattern
            ?? document.ViewSettings.Origin.LinePattern;
        document.ViewSettings.Origin.Size = settings.OriginSize is > 0
            ? settings.OriginSize.Value
            : document.ViewSettings.Origin.Size;
        document.DocumentSettings.LayerDrawingPriority.SetDefaultPriority(settings.DefaultLayerDrawingPriority);
        document.DocumentSettings.LayerDrawingPriority.Clear();

        foreach (var priority in settings.LayerDrawingPriorities)
            document.DocumentSettings.LayerDrawingPriority.SetPriority(
                new LayerId(priority.LayerId),
                priority.Priority);
    }

    private static double ResolveLegacyMinorSpacing(double majorSpacing, int subdivision, double snapSpacing)
    {
        if (double.IsFinite(snapSpacing) && snapSpacing > 0)
        {
            return Math.Clamp(
                snapSpacing,
                CadGridSettings.MinimumSpacingMillimeters,
                CadGridSettings.MaximumSpacingMillimeters);
        }

        var ratio = Math.Clamp(
            subdivision,
            CadGridSettings.MinimumSubdivision,
            CadGridSettings.MaximumSubdivision);
        var spacing = majorSpacing / ratio;
        return double.IsFinite(spacing) && spacing > 0
            ? Math.Clamp(
                spacing,
                CadGridSettings.MinimumSpacingMillimeters,
                CadGridSettings.MaximumSpacingMillimeters)
            : 1.0;
    }

    private static void ApplyLayers(CadDocument document, CadLayerSection section,CancellationToken cancellationToken=default)
    {
        // The default layer may be deleted while another layer remains; it must stay deleted.
        if (section.Layers.Count > 0 && section.Layers.All(layer => layer.Id != LayerId.Default.Value))
            document.RemoveDefaultLayerForStorage();

        foreach (var layerData in section.Layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var layerId = new LayerId(layerData.Id);
            var layer = layerId.Equals(LayerId.Default)
                ? document.GetLayer(LayerId.Default)
                : new CadLayer(
                    layerId,
                    layerData.Name,
                    FromData(layerData.Color),
                    new CadLineWeight(layerData.LineWeight),
                    ToStyleId(layerData.DefaultGraphicStyleId));

            if (layerId.Equals(LayerId.Default))
            {
                document.RenameLayer(layerId, layerData.Name);
                layer.SetColor(FromData(layerData.Color));
                layer.SetLineWeight(new CadLineWeight(layerData.LineWeight));
                document.SetLayerDefaultGraphicStyle(layerId, ToStyleId(layerData.DefaultGraphicStyleId));
            }
            else
            {
                document.AddLayerCore(layer);
            }

            layer.SetVisible(layerData.IsVisible);
            layer.SetLocked(layerData.IsLocked);
            layer.SetFrozen(layerData.IsFrozen);
        }
    }

    private static void ApplyStyles(CadDocument document, CadStylesSection section,CancellationToken cancellationToken=default)
    {
        foreach (var lineTypeData in section.LineTypes ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lineType = FromData(lineTypeData);
            if (document.LineTypes.TryGetValue(lineType.Id, out var builtIn))
            {
                // Every new document already has the built-in Continuous line type; keep the
                // name and description the drawing saved for it, as for the default style.
                builtIn.Rename(lineType.Name);
                builtIn.SetDescription(lineType.Description);
                continue;
            }
            document.AddLineTypeCore(lineType);
        }

        // Files written before custom line types were persisted may still carry
        // a non-continuous ID. Keep those files loadable with a named placeholder.
        foreach (var graphicData in section.Styles.Where(style => style.Graphic is not null).Select(style => style.Graphic!))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = new LineTypeId(graphicData.LineTypeId);
            if (!document.LineTypes.ContainsKey(id))
                document.AddLineTypeCore(new CadLineTypeDefinition(id, $"LineType {id.Value}"));
        }

        foreach (var patternData in section.HatchPatterns ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pattern = FromData(patternData);
            if (!document.HatchPatterns.ContainsKey(pattern.Id))
                document.AddHatchPatternCore(pattern);
        }

        foreach (var styleData in section.Styles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var style = FromData(styleData);
            if (style.Id.Equals(StyleId.DefaultGraphic) &&
                document.TryGetStyle(StyleId.DefaultGraphic, out var existing) &&
                existing is CadGraphicStyle existingGraphic &&
                style is CadGraphicStyle graphic)
            {
                existingGraphic.Rename(style.Name);
                existingGraphic.SetStrokeColor(graphic.StrokeColor);
                existingGraphic.SetLineWeight(graphic.LineWeight);
                existingGraphic.SetLineType(graphic.LineTypeId);
                continue;
            }

            if (!document.Styles.ContainsKey(style.Id))
                document.AddStyleCore(style);
        }
    }

    private static bool HasWidthOrOblique(CadDocument document, StyleId? textStyleId) =>
        textStyleId is { } id &&
        document.TryGetStyle(id, out var style) &&
        style is CadTextStyle { } textStyle &&
        (textStyle.WidthFactor != 1.0 || textStyle.ObliqueAngle != 0.0);

    private static void ApplyEntities(
        CadDocument document,
        CadLinesSection lines,
        CadCirclesSection circles,
        CadEllipsesSection ellipses,
        CadArcsSection arcs,
        CadRectanglesSection rectangles,
        CadPolylinesSection polylines,
        CadSplinesSection splines,
        CadCompositePathsSection compositePaths,
        CadTextsSection texts,
        CadShapeTextsSection shapeTexts,
        CadImagesSection images,
        CadOleObjectsSection oleObjects, CancellationToken cancellationToken = default)
    {
        foreach (var lineData in lines.Lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = new CadLine(
                new EntityId(lineData.Entity.Id),
                new LayerId(lineData.Entity.LayerId),
                new BlockId(lineData.Entity.OwnerBlockId),
                FromData(lineData.Start),
                FromData(lineData.End),
                lineData.Entity.Name);
            line.SetGraphicStyleInternal(ToStyleId(lineData.GraphicStyleId));
            ApplyEntityState(document, line, lineData.Entity);
            document.AddEntityCore(line);
        }

        foreach (var circleData in circles.Circles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var circle = new CadCircle(
                new EntityId(circleData.Entity.Id),
                new LayerId(circleData.Entity.LayerId),
                new BlockId(circleData.Entity.OwnerBlockId),
                FromData(circleData.Center),
                circleData.Radius,
                circleData.Entity.Name);
            circle.SetGraphicStyleInternal(ToStyleId(circleData.GraphicStyleId));
            circle.SetFillStyleInternal(ToStyleId(circleData.FillStyleId));
            ApplyEntityState(document, circle, circleData.Entity);
            document.AddEntityCore(circle);
        }

        foreach (var ellipseData in ellipses.Ellipses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ellipse = new CadEllipse(
                new EntityId(ellipseData.Entity.Id),
                new LayerId(ellipseData.Entity.LayerId),
                new BlockId(ellipseData.Entity.OwnerBlockId),
                FromData(ellipseData.Center),
                ellipseData.RadiusX,
                ellipseData.RadiusY,
                ellipseData.Entity.Name);
            ellipse.SetGraphicStyleInternal(ToStyleId(ellipseData.GraphicStyleId));
            ellipse.SetRotation(ellipseData.RotationRadians);
            ellipse.SetFillStyleInternal(ToStyleId(ellipseData.FillStyleId));
            ApplyEntityState(document, ellipse, ellipseData.Entity);
            document.AddEntityCore(ellipse);
        }

        foreach (var ellipseArcData in ellipses.EllipseArcs ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ellipseArc = new CadEllipseArc(
                new EntityId(ellipseArcData.Entity.Id),
                new LayerId(ellipseArcData.Entity.LayerId),
                new BlockId(ellipseArcData.Entity.OwnerBlockId),
                FromData(ellipseArcData.Center),
                ellipseArcData.RadiusX,
                ellipseArcData.RadiusY,
                ellipseArcData.StartAngleRadians,
                ellipseArcData.SweepAngleRadians,
                ellipseArcData.Entity.Name);
            ellipseArc.SetGraphicStyleInternal(ToStyleId(ellipseArcData.GraphicStyleId));
            ellipseArc.SetRotation(ellipseArcData.RotationRadians);
            ApplyEntityState(document, ellipseArc, ellipseArcData.Entity);
            document.AddEntityCore(ellipseArc);
        }

        foreach (var arcData in arcs.Arcs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var arc = new CadArc(
                new EntityId(arcData.Entity.Id),
                new LayerId(arcData.Entity.LayerId),
                new BlockId(arcData.Entity.OwnerBlockId),
                FromData(arcData.Center),
                arcData.Radius,
                arcData.StartAngleRadians,
                arcData.SweepAngleRadians,
                arcData.Entity.Name);
            arc.SetGraphicStyleInternal(ToStyleId(arcData.GraphicStyleId));
            ApplyEntityState(document, arc, arcData.Entity);
            document.AddEntityCore(arc);
        }

        foreach (var rectangleData in rectangles.Rectangles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rectangle = new CadRectangle(
                new EntityId(rectangleData.Entity.Id),
                new LayerId(rectangleData.Entity.LayerId),
                new BlockId(rectangleData.Entity.OwnerBlockId),
                CadRectD.FromLTRB(
                    rectangleData.Min.X,
                    rectangleData.Min.Y,
                    rectangleData.Max.X,
                    rectangleData.Max.Y),
                rectangleData.CornerRadiusX,
                rectangleData.CornerRadiusY,
                rectangleData.Entity.Name);
            rectangle.SetGraphicStyleInternal(ToStyleId(rectangleData.GraphicStyleId));
            rectangle.SetRotation(rectangleData.RotationRadians);
            rectangle.SetFillStyleInternal(ToStyleId(rectangleData.FillStyleId));
            ApplyEntityState(document, rectangle, rectangleData.Entity);
            document.AddEntityCore(rectangle);
        }

        foreach (var polylineData in polylines.Polylines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var polyline = new CadPolyline(
                new EntityId(polylineData.Entity.Id),
                new LayerId(polylineData.Entity.LayerId),
                new BlockId(polylineData.Entity.OwnerBlockId),
                polylineData.Points.Select(FromData),
                polylineData.Closed,
                polylineData.Entity.Name);
            polyline.SetGraphicStyleInternal(ToStyleId(polylineData.GraphicStyleId));
            polyline.SetFillStyleInternal(ToStyleId(polylineData.FillStyleId));
            ApplyEntityState(document, polyline, polylineData.Entity);
            document.AddEntityCore(polyline);
        }

        foreach (var splineData in splines.Splines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var spline = new CadSpline(
                new EntityId(splineData.Entity.Id),
                new LayerId(splineData.Entity.LayerId),
                new BlockId(splineData.Entity.OwnerBlockId),
                splineData.Nurbs is { } nurbs
                    ? new CadSplineGeometry(new CadNurbsCurve(nurbs.Degree, nurbs.ControlPoints.Select(FromData), nurbs.Knots,
                        nurbs.Weights, nurbs.Periodic), splineData.Closed, splineData.FitPoints.Select(FromData))
                    : CadSplineGeometry.FromFitPoints(splineData.FitPoints.Select(FromData), splineData.Closed),
                splineData.Entity.Name);
            spline.SetGraphicStyleInternal(ToStyleId(splineData.GraphicStyleId));
            spline.SetFillStyleInternal(ToStyleId(splineData.FillStyleId));
            ApplyEntityState(document, spline, splineData.Entity);
            document.AddEntityCore(spline);
        }

        foreach (var pathData in compositePaths.CompositePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = new CadCompositePath(
                new EntityId(pathData.Entity.Id),
                new LayerId(pathData.Entity.LayerId),
                new BlockId(pathData.Entity.OwnerBlockId),
                FromData(pathData.StartPoint),
                pathData.Segments.Select(FromCompositePathSegmentData),
                pathData.Closed,
                pathData.Entity.Name);
            path.SetGraphicStyleInternal(ToStyleId(pathData.GraphicStyleId));
            path.SetFillStyleInternal(ToStyleId(pathData.FillStyleId));
            ApplyEntityState(document, path, pathData.Entity);
            document.AddEntityCore(path);
        }

        foreach (var textData in texts.Texts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = new CadText(
                new EntityId(textData.Entity.Id),
                new LayerId(textData.Entity.LayerId),
                new BlockId(textData.Entity.OwnerBlockId),
                textData.Text,
                FromData(textData.Position),
                textData.Height,
                textData.RotationRadians,
                ToStyleId(textData.TextStyleId),
                textData.Entity.Name,
                textData.IsInverted,
                textData.InvertedMarginFactor ?? CadText.DefaultInvertedMarginFactor);
            // Files written before TrueType text applied its style's width factor and oblique angle saved bounds
            // without them, which would now clip the text; text in such a style is measured again instead.
            if (textData.LocalBoundsMin is { } localBoundsMin &&
                textData.LocalBoundsMax is { } localBoundsMax &&
                !HasWidthOrOblique(document, text.TextStyleId))
            {
                text.SetLocalBounds(CadRectD.FromLTRB(
                    localBoundsMin.X,
                    localBoundsMin.Y,
                    localBoundsMax.X,
                    localBoundsMax.Y));
            }
            text.SetGraphicStyleInternal(ToStyleId(textData.GraphicStyleId));
            ApplyEntityState(document, text, textData.Entity);
            document.AddEntityCore(text);
        }

        foreach (var textData in shapeTexts.ShapeTexts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = new CadShapeText(
                new EntityId(textData.Entity.Id),
                new LayerId(textData.Entity.LayerId),
                new BlockId(textData.Entity.OwnerBlockId),
                textData.Text,
                FromData(textData.Position),
                textData.Height,
                textData.RotationRadians,
                textData.WidthFactor,
                textData.CharacterSpacingFactor,
                textData.ObliqueAngleRadians,
                textData.Entity.Name,
                textData.IsInverted,
                textData.InvertedMarginFactor ?? CadShapeText.DefaultInvertedMarginFactor,
                CadShapeFontRegistry.FromStoredValue(textData.ShapeFontId));
            text.SetGraphicStyleInternal(ToStyleId(textData.GraphicStyleId));
            ApplyEntityState(document, text, textData.Entity);
            document.AddEntityCore(text);
        }

        foreach (var imageData in images.Images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var image = new CadImage(
                new EntityId(imageData.Entity.Id),
                new LayerId(imageData.Entity.LayerId),
                new BlockId(imageData.Entity.OwnerBlockId),
                CadRectD.FromLTRB(
                    imageData.Min.X,
                    imageData.Min.Y,
                    imageData.Max.X,
                    imageData.Max.Y),
                imageData.PixelWidth,
                imageData.PixelHeight,
                imageData.Stride,
                imageData.Pixels.Span,
                imageData.ContentType,
                imageData.SourceName,
                imageData.Entity.Name,
                imageData.Opacity,
                imageData.RotationRadians);
            ApplyEntityState(document, image, imageData.Entity);
            document.AddEntityCore(image);
        }

        foreach (var oleObjectData in oleObjects.OleObjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var oleObject = new CadOleObject(
                new EntityId(oleObjectData.Entity.Id),
                new LayerId(oleObjectData.Entity.LayerId),
                new BlockId(oleObjectData.Entity.OwnerBlockId),
                CadRectD.FromLTRB(
                    oleObjectData.Min.X,
                    oleObjectData.Min.Y,
                    oleObjectData.Max.X,
                    oleObjectData.Max.Y),
                oleObjectData.OleBytes.Span,
                oleObjectData.ContentType,
                oleObjectData.SourceName,
                oleObjectData.Entity.Name,
                oleObjectData.Opacity);
            ApplyEntityState(document, oleObject, oleObjectData.Entity);
            document.AddEntityCore(oleObject);
        }
    }

    private static void ApplyLayouts(CadDocument document, CadLayoutsSection section,CancellationToken cancellationToken=default)
    {
        if (section.Layouts.Count == 0)
            return;

        document.ResetLayoutsForStorage();
        foreach (var data in section.Layouts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var layoutId = new LayoutId(data.Id);
            var paperSpaceBlockId = new BlockId(data.PaperSpaceBlockId);
            document.EnsurePaperSpaceBlockForStorage(
                paperSpaceBlockId,
                $"*PaperSpace_{layoutId.Value}");
            var layout = new CadLayout(
                layoutId,
                data.Name,
                paperSpaceBlockId,
                data.PaperWidth,
                data.PaperHeight);
            layout.SetPaper(
                data.PaperWidth,
                data.PaperHeight,
                data.MarginLeft,
                data.MarginTop,
                data.MarginRight,
                data.MarginBottom);
            layout.SetPaperColor(UnpackColor(data.PaperColorArgb));
            foreach (var viewportData in data.Viewports)
            {
            cancellationToken.ThrowIfCancellationRequested();
                var viewport = new CadLayoutViewport(
                    new LayoutViewportId(viewportData.Id),
                    CadRectD.FromLTRB(
                        viewportData.MinX,
                        viewportData.MinY,
                        viewportData.MaxX,
                        viewportData.MaxY),
                    new CadPointD(viewportData.ModelCenterX, viewportData.ModelCenterY),
                    viewportData.Scale,
                    viewportData.RotationRadians);
                viewport.SetVisible(viewportData.IsVisible);
                viewport.SetLocked(viewportData.IsLocked);
                layout.AddViewport(viewport);
            }
            document.AddLayoutCore(layout);
        }
    }

    private static uint PackColor(CadColor color) =>
        ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    private static CadColor UnpackColor(uint value) => CadColor.FromArgb(
        (byte)(value >> 24),
        (byte)(value >> 16),
        (byte)(value >> 8),
        (byte)value);

    private static CadStyleData ToData(CadStyle style)
    {
        return style switch
        {
            CadGraphicStyle graphic => new CadStyleData
            {
                Id = graphic.Id.Value,
                Name = graphic.Name,
                Kind = graphic.Kind,
                Graphic = new CadGraphicStyleData
                {
                    StrokeColor = ToData(graphic.StrokeColor),
                    LineWeight = graphic.LineWeight.Value,
                    LineTypeId = graphic.LineTypeId.Value
                }
            },
            CadTextStyle text => new CadStyleData
            {
                Id = text.Id.Value,
                Name = text.Name,
                Kind = text.Kind,
                Text = new CadTextStyleData
                {
                    FontFamily = text.FontFamily,
                    TextHeight = text.TextHeight,
                    WidthFactor = text.WidthFactor,
                    ObliqueAngle = text.ObliqueAngle,
                    IsBold = text.IsBold,
                    IsItalic = text.IsItalic
                }
            },
            CadGradientFillStyle gradient => new CadStyleData
            {
                Id = gradient.Id.Value,
                Name = gradient.Name,
                Kind = gradient.Kind,
                GradientFill = new CadGradientFillStyleData
                {
                    GradientKind = gradient.GradientKind,
                    Stops = gradient.Stops.Select(ToData).ToList(),
                    GradientAngle = gradient.GradientAngle,
                    GradientScale = gradient.GradientScale,
                    GradientOrigin = ToData(gradient.GradientOrigin),
                    IsCentered = gradient.IsCentered
                }
            },
            CadHatchFillStyle hatch => new CadStyleData
            {
                Id = hatch.Id.Value,
                Name = hatch.Name,
                Kind = hatch.Kind,
                HatchFill = new CadHatchFillStyleData
                {
                    PatternId = hatch.PatternId.Value,
                    ForegroundColor = ToData(hatch.ForegroundColor),
                    ReservedBackgroundColor = null,
                    HatchScale = hatch.HatchScale,
                    HatchAngle = hatch.HatchAngle,
                    HatchOrigin = ToData(hatch.HatchOrigin),
                    IsAnnotative = hatch.IsAnnotative
                }
            },
            _ => throw new NotSupportedException($"Unsupported style type: {style.GetType().Name}")
        };
    }

    private static CadStyle FromData(CadStyleData data)
    {
        return data.Kind switch
        {
            CadStyleKind.Graphic when data.Graphic is not null => new CadGraphicStyle(
                new StyleId(data.Id),
                data.Name,
                FromData(data.Graphic.StrokeColor),
                new CadLineWeight(data.Graphic.LineWeight),
                new LineTypeId(data.Graphic.LineTypeId)),

            CadStyleKind.Text when data.Text is not null => new CadTextStyle(
                new StyleId(data.Id),
                data.Name,
                data.Text.FontFamily,
                data.Text.TextHeight,
                data.Text.WidthFactor,
                data.Text.ObliqueAngle,
                data.Text.IsBold,
                data.Text.IsItalic),

            CadStyleKind.Fill when data.GradientFill is not null => new CadGradientFillStyle(
                new StyleId(data.Id),
                data.Name,
                data.GradientFill.GradientKind,
                data.GradientFill.Stops.Select(FromData),
                data.GradientFill.GradientAngle,
                data.GradientFill.GradientScale,
                FromData(data.GradientFill.GradientOrigin),
                data.GradientFill.IsCentered),

            CadStyleKind.Fill when data.HatchFill is not null => new CadHatchFillStyle(
                new StyleId(data.Id),
                data.Name,
                new HatchPatternId(data.HatchFill.PatternId),
                FromData(data.HatchFill.ForegroundColor),
                data.HatchFill.HatchScale,
                data.HatchFill.HatchAngle,
                FromData(data.HatchFill.HatchOrigin),
                data.HatchFill.IsAnnotative),

            _ => throw new InvalidDataException($"Invalid style data: {data.Id}")
        };
    }

    private static CadHatchPatternData ToData(CadHatchPatternDefinition pattern)
    {
        return new CadHatchPatternData
        {
            Id = pattern.Id.Value,
            Name = pattern.Name,
            Description = pattern.Description,
            Lines = pattern.Lines.Select(ToData).ToList()
        };
    }

    private static CadHatchPatternDefinition FromData(CadHatchPatternData data)
    {
        return new CadHatchPatternDefinition(
            new HatchPatternId(data.Id),
            data.Name,
            data.Lines.Select(FromData),
            data.Description);
    }

    private static CadLineTypeData ToData(CadLineTypeDefinition lineType) => new()
    {
        Id = lineType.Id.Value,
        Name = lineType.Name,
        Description = lineType.Description,
        DashPattern = lineType.DashPattern.ToList()
    };

    private static CadLineTypeDefinition FromData(CadLineTypeData data) =>
        new(new LineTypeId(data.Id), data.Name, data.DashPattern, data.Description);

    private static CadHatchLineData ToData(CadHatchLineDefinition line)
    {
        return new CadHatchLineData
        {
            Angle = line.Angle,
            Origin = ToData(line.Origin),
            Offset = ToData(line.Offset),
            DashPattern = line.DashPattern.ToList()
        };
    }

    private static CadHatchLineDefinition FromData(CadHatchLineData data)
    {
        return new CadHatchLineDefinition(
            data.Angle,
            FromData(data.Origin),
            ToVector(data.Offset),
            data.DashPattern);
    }

    internal static CadEntityData ToEntityData(CadEntity entity)
    {
        return new CadEntityData
        {
            Id = entity.Id.Value,
            Name = entity.Name,
            LayerId = entity.LayerId.Value,
            OwnerBlockId = entity.OwnerBlockId.Value,
            IsLocked = entity.IsLocked,
            IsErased = entity.IsErased,
            IsVisible = entity.IsVisible,
            LineWeight = entity.LineWeight?.Value,
            ZIndex = entity.ZIndex,
            UseLayerColor = entity.UseLayerColor,
            ColorSource = (int)entity.ColorSource,
            UseLayerLineWeight = entity.UseLayerLineWeight,
            StrokeStartCap = (int)entity.StrokeStyle.StartCap,
            StrokeEndCap = (int)entity.StrokeStyle.EndCap,
            StrokeDashCap = (int)entity.StrokeStyle.DashCap,
            StrokeDashStyle = (int)entity.StrokeStyle.DashStyle,
            StrokeLineJoin = (int)entity.StrokeStyle.LineJoin
        };
    }

    internal static void ApplyEntityState(CadDocument document, CadEntity entity, CadEntityData data)
    {
        entity.SetLocked(data.IsLocked);
        entity.SetVisible(data.IsVisible);
        var storedLineWeight = ToStoredLineWeight(data.LineWeight);
        var hasStoredByLayerLineWeight = data.LineWeight is { } rawLineWeight && rawLineWeight < 0;
        var hasGraphicLineWeight = HasExplicitGraphicLineWeight(document, GetGraphicStyleId(entity));
        var useLayerLineWeight = data.UseLayerLineWeight ??
                                 (hasStoredByLayerLineWeight ||
                                  storedLineWeight is null && !hasGraphicLineWeight);

        entity.SetLineWeightState(storedLineWeight, useLayerLineWeight);
        entity.SetColorSource(ToColorSource(
            data.ColorSource,
            data.UseLayerColor ?? (GetGraphicStyleId(entity) is null)));
        entity.SetStrokeStyle(ToStrokeStyle(data));
        entity.SetZIndex(data.ZIndex);

        if (data.IsErased)
            entity.Erase();
        else
            entity.Restore();
    }

    private static CadStrokeStyle ToStrokeStyle(CadEntityData data)
    {
        var defaults = CadStrokeStyle.Default;
        return new CadStrokeStyle(
            ToEnum(data.StrokeStartCap, defaults.StartCap),
            ToEnum(data.StrokeEndCap, defaults.EndCap),
            ToEnum(data.StrokeDashCap, defaults.DashCap),
            ToEnum(data.StrokeDashStyle, defaults.DashStyle),
            ToEnum(data.StrokeLineJoin, defaults.LineJoin));
    }

    private static TEnum ToEnum<TEnum>(int? value, TEnum fallback)
        where TEnum : struct, Enum
    {
        return value is { } raw && Enum.IsDefined(typeof(TEnum), raw)
            ? (TEnum)Enum.ToObject(typeof(TEnum), raw)
            : fallback;
    }

    private static CadColorSource ToColorSource(int? value, bool legacyUseLayerColor)
    {
        return value is { } raw && Enum.IsDefined(typeof(CadColorSource), raw)
            ? (CadColorSource)raw
            : legacyUseLayerColor
                ? CadColorSource.ByLayer
                : CadColorSource.Explicit;
    }

    private static CadLineWeight? ToStoredLineWeight(double? value)
    {
        if (value is null)
            return null;

        var lineWeight = new CadLineWeight(value.Value);
        return lineWeight.IsByLayer ? null : lineWeight;
    }

    private static StyleId? GetGraphicStyleId(CadEntity entity)
    {
        return entity switch
        {
            CadLine line => line.GraphicStyleId,
            CadCircle circle => circle.GraphicStyleId,
            CadEllipse ellipse => ellipse.GraphicStyleId,
            CadEllipseArc ellipseArc => ellipseArc.GraphicStyleId,
            CadRectangle rectangle => rectangle.GraphicStyleId,
            CadArc arc => arc.GraphicStyleId,
            CadPolyline polyline => polyline.GraphicStyleId,
            CadSpline spline => spline.GraphicStyleId,
            CadCompositePath path => path.GraphicStyleId,
            CadRegion path => path.GraphicStyleId,
            CadText text => text.GraphicStyleId,
            CadShapeText shapeText => shapeText.GraphicStyleId,
            CadBlockReference blockReference => blockReference.GraphicStyleId,
            _ => null
        };
    }

    private static bool HasExplicitGraphicLineWeight(CadDocument document, StyleId? styleId)
    {
        return styleId is { } graphicStyleId &&
               document.TryGetStyle(graphicStyleId, out var style) &&
               style is CadGraphicStyle graphic &&
               graphic.LineWeight is { IsByLayer: false };
    }

    private static StyleId? ToStyleId(long? value) => value is null ? null : new StyleId(value.Value);

    private static CadCompositePathSegmentData ToCompositePathSegmentData(CadCompositePathSegment segment) =>
        segment switch
        {
            CadCompositeLineSegment line => new CadCompositePathSegmentData
            {
                Kind = CadCompositePathSegmentKindData.Line,
                Point = ToData(line.End)
            },
            CadCompositeArcSegment arc => new CadCompositePathSegmentData
            {
                Kind = CadCompositePathSegmentKindData.Arc,
                Point = ToData(arc.Center),
                SweepAngleRadians = arc.SweepAngleRadians
            },
            CadCompositeSplineSegment spline => new CadCompositePathSegmentData
            {
                Kind = CadCompositePathSegmentKindData.Spline,
                FitPoints = spline.FitPoints.Select(ToData).ToList()
            },
            _ => throw new NotSupportedException($"Unsupported composite path segment: {segment.GetType().Name}")
        };

    private static CadCompositePathSegment FromCompositePathSegmentData(CadCompositePathSegmentData data) =>
        data.Kind switch
        {
            CadCompositePathSegmentKindData.Line => new CadCompositeLineSegment(FromData(data.Point)),
            CadCompositePathSegmentKindData.Arc => new CadCompositeArcSegment(
                FromData(data.Point),
                data.SweepAngleRadians),
            CadCompositePathSegmentKindData.Spline => new CadCompositeSplineSegment(data.FitPoints.Select(FromData)),
            _ => throw new InvalidDataException($"Unsupported composite path segment kind: {data.Kind}")
        };

    private static CadPointData ToData(CadPointD point) => new(point.X, point.Y);

    private static CadPointD FromData(CadPointData point) => new(point.X, point.Y);

    private static CadPointData ToData(CadVectorD vector) => new(vector.X, vector.Y);

    private static CadVectorD ToVector(CadPointData point) => new(point.X, point.Y);

    private static CadColorData ToData(CadColor color) => new(color.A, color.R, color.G, color.B);

    private static CadColor FromData(CadColorData color) => new(color.A, color.R, color.G, color.B);

    private static CadGradientStopData ToData(CadGradientStop stop)
    {
        return new CadGradientStopData(stop.Offset, ToData(stop.Color));
    }

    private static CadGradientStop FromData(CadGradientStopData stop)
    {
        return new CadGradientStop(stop.Offset, FromData(stop.Color));
    }
}
