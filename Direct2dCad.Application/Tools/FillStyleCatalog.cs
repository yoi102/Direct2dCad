using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.Application.Tools;

public enum FillStyleOptionKind
{
    None,
    Solid,
    Hatch
}

public sealed record FillStyleOption(StyleId? Id, string Name, FillStyleOptionKind Kind, string StyleName = "")
{
    public override string ToString() => Name;
}

internal static class FillStyleCatalog
{
    private const string NoFillName = "No Fill";
    private const string SolidFillName = "Solid Fill";
    private static readonly CadColor DefaultSolidFillColor = CadColor.FromArgb(96, 255, 255, 255);
    private static readonly CadColor DefaultHatchForegroundColor = CadColor.FromArgb(96, 255, 255, 255);

    public static CadColor DefaultFillColor => DefaultSolidFillColor;

    private static readonly DefaultHatchDefinition[] DefaultHatches =
    [
        new("ANSI31", "45 degree diagonal hatch", () => CadHatchPatternLines.Diagonal45(10.0)),
        new("Horizontal", "Horizontal line hatch", () => CadHatchPatternLines.Horizontal(10.0)),
        new("Vertical", "Vertical line hatch", () => CadHatchPatternLines.Vertical(10.0)),
        new("Grid", "Square grid hatch", () => CadHatchPatternLines.Grid(10.0)),
        new("Cross 45", "45/135 degree cross hatch", () => CadHatchPatternLines.Cross45(10.0)),
        new("Dashed", "Dashed horizontal hatch", () => CadHatchPatternLines.DashedHorizontal(10.0)),
        new("Dotted", "Dotted hatch", () => CadHatchPatternLines.Dotted(8.0)),
        new("Brick", "Brick hatch", () => CadHatchPatternLines.Brick(20.0, 10.0))
    ];

    public static IReadOnlyList<FillStyleOption> BuildFillStyleOptions(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var options = new List<FillStyleOption>
        {
            new(null, Text("FillNoFill", NoFillName), FillStyleOptionKind.None),
            new(FindFillStyle(document, SolidFillName), Text("FillSolid", SolidFillName), FillStyleOptionKind.Solid, SolidFillName)
        };

        foreach (var hatch in DefaultHatches)
            options.Add(new(
                FindFillStyle(document, hatch.Name),
                Text(hatch.ResourceKey, hatch.Name),
                FillStyleOptionKind.Hatch,
                hatch.Name));

        return options;
    }

    public static FillStyleOption? FindFillStyleOption(
        CadDocument document,
        IReadOnlyList<FillStyleOption> options,
        StyleId? styleId)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (styleId is null)
            return options.FirstOrDefault(option => option.Kind == FillStyleOptionKind.None) ??
                   options.FirstOrDefault();

        var exact = options.FirstOrDefault(option => Nullable.Equals(option.Id, styleId));
        if (exact is not null)
            return exact;

        if (!document.Styles.TryGetValue(styleId.Value, out var style))
            return options.FirstOrDefault();

        return style switch
        {
            CadGradientFillStyle { IsSolid: true } => options.FirstOrDefault(option => option.Kind == FillStyleOptionKind.Solid) ??
                                                      options.FirstOrDefault(),
            CadHatchFillStyle hatch => FindHatchOption(document, options, hatch) ?? options.FirstOrDefault(),
            _ => options.FirstOrDefault()
        };
    }

    public static StyleId? ResolveFillStyleId(CadDocument document, FillStyleOption? option)
        => ResolveFillStyleId(document, option, ResolveFillColor(document, option?.Id, DefaultFillColor));

    /// <summary>
    /// Resolves the fill style an option stands for, creating a missing shared style or hatch pattern
    /// directly in the document (outside the command history). Entity edits use <see cref="ApplyFillStyle"/>.
    /// </summary>
    public static StyleId? ResolveFillStyleId(CadDocument document, FillStyleOption? option, CadColor fillColor)
    {
        ArgumentNullException.ThrowIfNull(document);
        return ResolveFillStyleId(document, option, fillColor, new DocumentFillStyleFactory(document));
    }

    /// <summary>
    /// Gives entities the fill style an option stands for. A missing shared style or hatch pattern is created
    /// by commands in the same undo batch as the assignment, so one undo removes both and redo restores both.
    /// Nothing runs when no style had to be created and <paramref name="isUnchanged"/> accepts the resolved one.
    /// </summary>
    public static void ApplyFillStyle(
        CadEditor editor,
        IReadOnlyCollection<EntityId> entityIds,
        FillStyleOption? option,
        CadColor fillColor,
        Func<StyleId?, bool>? isUnchanged = null)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(entityIds);
        var batchId = Guid.NewGuid();
        editor.DocumentCommands.ExecuteAtomicBatch(batchId, () =>
        {
            var factory = new CommandFillStyleFactory(editor, batchId);
            var fillStyleId = ResolveFillStyleId(editor.Document, option, fillColor, factory);
            if (!factory.CreatedAny && isUnchanged?.Invoke(fillStyleId) == true)
                return CadDocumentChangeSet.Empty;
            return editor.ExecuteInBatch(new SetEntityFillStyleCommand(entityIds, fillStyleId), batchId);
        });
    }

    public static void ApplyHatchParameters(
        CadEditor editor,
        IReadOnlyCollection<EntityId> entityIds,
        double hatchScale,
        double hatchAngleRadians)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(entityIds);
        if (entityIds.Count == 0 || !double.IsFinite(hatchScale) || hatchScale <= 0 || !double.IsFinite(hatchAngleRadians))
            return;

        var firstId = entityIds.First();
        if (!editor.Document.TryGetEntity(firstId, out var firstEntity) || firstEntity is null ||
            firstEntity.GetFillStyleId() is not { } currentStyleId ||
            !editor.Document.Styles.TryGetValue(currentStyleId, out var style) ||
            style is not CadHatchFillStyle hatch)
        {
            return;
        }

        if (Math.Abs(hatch.HatchScale - hatchScale) <= 1e-9 && Math.Abs(hatch.HatchAngle - hatchAngleRadians) <= 1e-9)
            return;

        var batchId = Guid.NewGuid();
        editor.DocumentCommands.ExecuteAtomicBatch(batchId, () =>
        {
            var factory = new CommandFillStyleFactory(editor, batchId);
            var patternName = editor.Document.HatchPatterns.TryGetValue(hatch.PatternId, out var pattern)
                ? pattern.Name
                : "Hatch";
            var targetId = FindHatchFillStyle(
                               editor.Document,
                               hatch.PatternId,
                               hatch.ForegroundColor,
                               hatchScale,
                               hatchAngleRadians,
                               hatch.HatchOrigin,
                               hatch.IsAnnotative) ??
                           factory.CreateHatchFillStyle(
                               $"{CreateHatchFillStyleName(patternName, hatch.ForegroundColor)} ({hatchScale:G4}x {hatchAngleRadians * 180.0 / Math.PI:G4}°)",
                               hatch.PatternId,
                               hatch.ForegroundColor,
                               hatchScale,
                               hatchAngleRadians,
                               hatch.HatchOrigin,
                               hatch.IsAnnotative);
            return editor.ExecuteInBatch(new SetEntityFillStyleCommand(entityIds, targetId), batchId);
        });
    }

    private static StyleId? ResolveFillStyleId(
        CadDocument document,
        FillStyleOption? option,
        CadColor fillColor,
        IFillStyleFactory factory)
    {
        if (option is null || option.Kind == FillStyleOptionKind.None)
            return null;

        if (option.Id is { } styleId &&
            document.Styles.TryGetValue(styleId, out var existingStyle) &&
            existingStyle is CadFillStyle existingFillStyle)
        {
            return ResolveFillStyleId(document, existingFillStyle, fillColor, factory);
        }

        if (option.Kind == FillStyleOptionKind.Solid)
            return FindSolidFillStyle(document, fillColor) ??
                   factory.CreateSolidFillStyle(CreateSolidFillStyleName(fillColor), fillColor);

        if (option.Kind == FillStyleOptionKind.Hatch)
        {
            var styleName = string.IsNullOrWhiteSpace(option.StyleName)
                ? option.Name
                : option.StyleName;
            var hatch = DefaultHatches.FirstOrDefault(x => string.Equals(x.Name, styleName, StringComparison.OrdinalIgnoreCase));
            if (hatch is null)
                return null;

            var patternId = FindHatchPattern(document, hatch.Name) ??
                factory.CreateHatchPattern(hatch.Name, hatch.CreateLines(), hatch.Description);
            return FindHatchFillStyle(
                       document,
                       patternId,
                       fillColor,
                       hatchScale: 1.0,
                       hatchAngle: 0.0,
                       hatchOrigin: CadPointD.Origin,
                       isAnnotative: false) ??
                factory.CreateHatchFillStyle(
                    CreateHatchFillStyleName(hatch.Name, fillColor),
                    patternId,
                    fillColor,
                    hatchScale: 1.0);
        }

        return null;
    }

    internal static (string Name, IReadOnlyList<CadHatchLineDefinition> Lines, string Description)?
        GetDefaultHatchDefinition(string name)
    {
        var definition = DefaultHatches.FirstOrDefault(hatch =>
            string.Equals(hatch.Name, name, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
            return null;

        return (definition.Name, definition.CreateLines(), definition.Description);
    }

    public static CadColor ResolveFillColor(CadDocument document, StyleId? styleId, CadColor fallback)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (styleId is null ||
            !document.Styles.TryGetValue(styleId.Value, out var style))
        {
            return fallback;
        }

        return style switch
        {
            CadGradientFillStyle gradient when gradient.IsSolid && gradient.Stops.Count > 0 => gradient.Stops[0].Color,
            CadHatchFillStyle hatch => hatch.ForegroundColor,
            _ => fallback
        };
    }

    public static bool SupportsFillColor(FillStyleOption? option)
        => option is not null && option.Kind != FillStyleOptionKind.None;

    private static StyleId? ResolveFillStyleId(CadDocument document, CadFillStyle fillStyle, CadColor fillColor, IFillStyleFactory factory)
    {
        if (fillStyle is CadGradientFillStyle gradient)
        {
            return gradient.IsSolid
                ? FindSolidFillStyle(document, fillColor) ??
                  factory.CreateSolidFillStyle(CreateSolidFillStyleName(fillColor), fillColor)
                : gradient.Id;
        }

        if (fillStyle is CadHatchFillStyle hatch)
        {
            var patternName = document.HatchPatterns.TryGetValue(hatch.PatternId, out var pattern)
                ? pattern.Name
                : "Hatch";

            return FindHatchFillStyle(
                       document,
                       hatch.PatternId,
                       fillColor,
                       hatch.HatchScale,
                       hatch.HatchAngle,
                       hatch.HatchOrigin,
                       hatch.IsAnnotative) ??
                   factory.CreateHatchFillStyle(
                       CreateHatchFillStyleName(patternName, fillColor),
                       hatch.PatternId,
                       fillColor,
                       hatch.HatchScale,
                       hatch.HatchAngle,
                       hatch.HatchOrigin,
                       hatch.IsAnnotative);
        }

        return fillStyle.Id;
    }

    private static StyleId? FindFillStyle(CadDocument document, string name)
    {
        return document.Styles.Values
            .OfType<CadFillStyle>()
            .FirstOrDefault(style => string.Equals(style.Name, name, StringComparison.OrdinalIgnoreCase))
            ?.Id;
    }

    private static StyleId? FindSolidFillStyle(CadDocument document, CadColor color)
    {
        return document.Styles.Values
            .OfType<CadGradientFillStyle>()
            .FirstOrDefault(style =>
                style.IsSolid &&
                style.Stops.Count > 0 &&
                style.Stops[0].Color == color)
            ?.Id;
    }

    private static StyleId? FindHatchFillStyle(
        CadDocument document,
        HatchPatternId patternId,
        CadColor foregroundColor,
        double hatchScale,
        double hatchAngle,
        CadPointD hatchOrigin,
        bool isAnnotative)
    {
        return document.Styles.Values
            .OfType<CadHatchFillStyle>()
            .FirstOrDefault(style =>
                style.PatternId.Equals(patternId) &&
                style.ForegroundColor == foregroundColor &&
                style.HatchScale.Equals(hatchScale) &&
                style.HatchAngle.Equals(hatchAngle) &&
                style.HatchOrigin == hatchOrigin &&
                style.IsAnnotative == isAnnotative)
            ?.Id;
    }

    private static FillStyleOption? FindHatchOption(
        CadDocument document,
        IReadOnlyList<FillStyleOption> options,
        CadHatchFillStyle hatch)
    {
        if (!document.HatchPatterns.TryGetValue(hatch.PatternId, out var pattern))
            return null;

        return options.FirstOrDefault(option =>
            option.Kind == FillStyleOptionKind.Hatch &&
            string.Equals(option.StyleName, pattern.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static HatchPatternId? FindHatchPattern(CadDocument document, string name)
    {
        return document.HatchPatterns.Values
            .FirstOrDefault(pattern => string.Equals(pattern.Name, name, StringComparison.OrdinalIgnoreCase))
            ?.Id;
    }

    private static string Text(string key, string fallback)
    {
        return Strings.ResourceManager.GetString(key) ?? fallback;
    }

    private static string CreateSolidFillStyleName(CadColor color)
    {
        return string.Equals(ToColorKey(color), ToColorKey(DefaultSolidFillColor), StringComparison.Ordinal)
            ? SolidFillName
            : $"{SolidFillName} {ToColorKey(color)}";
    }

    private static string CreateHatchFillStyleName(string hatchName, CadColor color)
    {
        return string.Equals(ToColorKey(color), ToColorKey(DefaultHatchForegroundColor), StringComparison.Ordinal)
            ? hatchName
            : $"{hatchName} {ToColorKey(color)}";
    }

    private static string ToColorKey(CadColor color)
    {
        return $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private interface IFillStyleFactory
    {
        StyleId CreateSolidFillStyle(string name, CadColor color);

        HatchPatternId CreateHatchPattern(string name, IReadOnlyList<CadHatchLineDefinition> lines, string description);

        StyleId CreateHatchFillStyle(
            string name,
            HatchPatternId patternId,
            CadColor foregroundColor,
            double hatchScale = 1.0,
            double hatchAngle = 0.0,
            CadPointD? hatchOrigin = null,
            bool isAnnotative = false);
    }

    private sealed class DocumentFillStyleFactory(CadDocument document) : IFillStyleFactory
    {
        public StyleId CreateSolidFillStyle(string name, CadColor color) => document.CreateSolidFillStyle(name, color);

        public HatchPatternId CreateHatchPattern(string name, IReadOnlyList<CadHatchLineDefinition> lines, string description) =>
            document.CreateHatchPattern(name, lines, description);

        public StyleId CreateHatchFillStyle(string name, HatchPatternId patternId, CadColor foregroundColor,
            double hatchScale = 1.0, double hatchAngle = 0.0, CadPointD? hatchOrigin = null, bool isAnnotative = false) =>
            document.CreateHatchFillStyle(name, patternId, foregroundColor, hatchScale, hatchAngle, hatchOrigin, isAnnotative);
    }

    // Creates through commands in the caller's batch, so the creation is undone and redone with the assignment.
    private sealed class CommandFillStyleFactory(CadEditor editor, Guid batchId) : IFillStyleFactory
    {
        public bool CreatedAny { get; private set; }

        public StyleId CreateSolidFillStyle(string name, CadColor color) =>
            Created(Execute(CreateFillStyleCommand.Solid(name, color)).CreatedStyleId);

        public HatchPatternId CreateHatchPattern(string name, IReadOnlyList<CadHatchLineDefinition> lines, string description) =>
            Created(Execute(new CreateHatchPatternCommand(name, lines, description)).CreatedPatternId);

        public StyleId CreateHatchFillStyle(string name, HatchPatternId patternId, CadColor foregroundColor,
            double hatchScale = 1.0, double hatchAngle = 0.0, CadPointD? hatchOrigin = null, bool isAnnotative = false) =>
            Created(Execute(CreateFillStyleCommand.Hatch(
                name, patternId, foregroundColor, hatchScale, hatchAngle, hatchOrigin, isAnnotative)).CreatedStyleId);

        private TCommand Execute<TCommand>(TCommand command) where TCommand : ICadCommand
        {
            editor.ExecuteInBatch(command, batchId);
            return command;
        }

        private T Created<T>(T? id) where T : struct
        {
            CreatedAny = true;
            return id ?? throw new InvalidOperationException("The fill style command created nothing.");
        }
    }

    private sealed record DefaultHatchDefinition(
        string Name,
        string Description,
        Func<IReadOnlyList<CadHatchLineDefinition>> CreateLines)
    {
        public string ResourceKey => Name switch
        {
            "ANSI31" => "FillHatchAnsi31",
            "Horizontal" => "FillHatchHorizontal",
            "Vertical" => "FillHatchVertical",
            "Grid" => "FillHatchGrid",
            "Cross 45" => "FillHatchCross45",
            "Dashed" => "FillHatchDashed",
            "Dotted" => "FillHatchDotted",
            "Brick" => "FillHatchBrick",
            _ => Name
        };
    }
}
