using System.Globalization;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.Application.Tools;

public enum FillStyleOptionKind
{
    None,
    Solid,
    Hatch,
    Gradient
}

public sealed record FillStyleOption(StyleId? Id, string Name, FillStyleOptionKind Kind, string StyleName = "")
{
    public override string ToString() => Name;
}

/// <summary>
/// A fill picked in the panel but not looked up or created in the document: the option and its colour. The drawing
/// defaults keep one, so choosing them leaves the document alone; the style is found or created when an entity is
/// drawn with it, in that entity's undo step. Null stands for No Fill.
/// </summary>
public sealed record FillStyleChoice(FillStyleOption Option, CadColor Color);

/// <summary>How a <see cref="FillStyleChoice"/> looks, worked out without finding or creating any style.</summary>
internal abstract record FillStyleAppearance
{
    private FillStyleAppearance()
    {
    }

    public sealed record Solid(CadColor Color) : FillStyleAppearance;

    public sealed record Gradient(CadGradientFillStyle Style) : FillStyleAppearance;

    public sealed record Hatch(
        CadColor Color,
        double Scale,
        double Angle,
        CadPointD Origin,
        IReadOnlyList<CadHatchLineDefinition> Lines) : FillStyleAppearance;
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

    /// <summary>
    /// The built-in options, plus one for the hatch pattern of <paramref name="shownStyleId"/> when no built-in option
    /// stands for it (a pattern imported from DXF, for example), so that fill shows its own pattern instead of No Fill.
    /// </summary>
    public static IReadOnlyList<FillStyleOption> BuildFillStyleOptions(CadDocument document, StyleId? shownStyleId)
    {
        var options = new List<FillStyleOption>(BuildFillStyleOptions(document));
        AddPatternOption(document, options, shownStyleId);
        return options;
    }

    /// <summary>Adds an option for a non-built-in hatch pattern or non-solid gradient of <paramref name="styleId"/>.</summary>
    public static void AddPatternOption(CadDocument document, List<FillStyleOption> options, StyleId? styleId)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);
        if (styleId is not { } id || !document.Styles.TryGetValue(id, out var style))
            return;

        if (style is CadGradientFillStyle { IsSolid: false } gradient)
        {
            if (options.Any(option => option.Kind == FillStyleOptionKind.Gradient && Nullable.Equals(option.Id, id)))
                return;
            var prefix = Text("FillGradient", "Gradient");
            var label = string.IsNullOrWhiteSpace(gradient.Name)
                ? prefix
                : $"{prefix}: {gradient.Name}";
            options.Add(new(id, label, FillStyleOptionKind.Gradient, gradient.Name));
            return;
        }

        if (style is not CadHatchFillStyle hatch ||
            !document.HatchPatterns.TryGetValue(hatch.PatternId, out var pattern) ||
            FindHatchOption(document, options, hatch) is not null)
        {
            return;
        }

        options.Add(new(id, pattern.Name, FillStyleOptionKind.Hatch, pattern.Name));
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
            CadGradientFillStyle { IsSolid: false } => options.FirstOrDefault(option => option.Kind == FillStyleOptionKind.Gradient && Nullable.Equals(option.Id, styleId)) ??
                                                       options.FirstOrDefault(option => option.Kind == FillStyleOptionKind.Gradient) ??
                                                       options.FirstOrDefault(),
            CadHatchFillStyle hatch => FindHatchOption(document, options, hatch) ?? options.FirstOrDefault(),
            _ => options.FirstOrDefault()
        };
    }

    /// <summary>The option a fill choice was made from, among options built afresh for the document.</summary>
    public static FillStyleOption? FindFillStyleOption(
        CadDocument document,
        IReadOnlyList<FillStyleOption> options,
        FillStyleChoice? fill)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (fill is null || fill.Option.Kind == FillStyleOptionKind.None)
            return FindFillStyleOption(document, options, (StyleId?)null);

        if (fill.Option.Id is { } styleId && document.Styles.ContainsKey(styleId))
            return FindFillStyleOption(document, options, styleId);

        // Made before its style existed (or after it was undone): the option of the same kind and pattern.
        return options.FirstOrDefault(option =>
                   option.Kind == fill.Option.Kind &&
                   string.Equals(option.StyleName, fill.Option.StyleName, StringComparison.OrdinalIgnoreCase)) ??
               FindFillStyleOption(document, options, (StyleId?)null);
    }

    /// <summary>The fill an option and colour stand for; null for No Fill.</summary>
    public static FillStyleChoice? Choose(FillStyleOption? option, CadColor fillColor) =>
        option is null || option.Kind == FillStyleOptionKind.None ? null : new FillStyleChoice(option, fillColor);

    /// <summary>
    /// Finds the style a fill choice stands for, or creates it (and its hatch pattern) by commands in
    /// <paramref name="batchId"/>, the batch that adds the entity drawn with it, so one undo removes both and redo
    /// restores both. An equal style is reused.
    /// </summary>
    public static StyleId? FindOrCreateFillStyle(CadEditor editor, Guid batchId, FillStyleChoice? fill)
    {
        ArgumentNullException.ThrowIfNull(editor);
        return fill is null
            ? null
            : ResolveFillStyleId(editor.Document, fill.Option, fill.Color, new CommandFillStyleFactory(editor, batchId));
    }

    /// <summary>
    /// What <see cref="FindOrCreateFillStyle"/> would give, as a look rather than a style, so a drawing preview shows
    /// the fill without anything being created.
    /// </summary>
    public static FillStyleAppearance? DescribeFill(CadDocument document, FillStyleChoice? fill)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (fill is null || fill.Option.Kind == FillStyleOptionKind.None)
            return null;

        if (fill.Option.Id is { } styleId &&
            document.Styles.TryGetValue(styleId, out var existingStyle) &&
            existingStyle is CadFillStyle existingFillStyle)
        {
            return existingFillStyle switch
            {
                CadGradientFillStyle { IsSolid: true } => new FillStyleAppearance.Solid(fill.Color),
                CadGradientFillStyle gradient => new FillStyleAppearance.Gradient(gradient),
                CadHatchFillStyle hatch when document.HatchPatterns.TryGetValue(hatch.PatternId, out var pattern) =>
                    new FillStyleAppearance.Hatch(fill.Color, hatch.HatchScale, hatch.HatchAngle, hatch.HatchOrigin, pattern.Lines),
                _ => null
            };
        }

        if (fill.Option.Kind == FillStyleOptionKind.Solid)
            return new FillStyleAppearance.Solid(fill.Color);

        if (fill.Option.Kind == FillStyleOptionKind.Hatch && FindDefaultHatch(fill.Option) is { } definition)
        {
            var lines = FindHatchPattern(document, definition.Name) is { } patternId
                ? document.HatchPatterns[patternId].Lines
                : definition.CreateLines();
            return new FillStyleAppearance.Hatch(fill.Color, 1.0, 0.0, CadPointD.Origin, lines);
        }

        return null;
    }

    /// <summary>
    /// Gives entities the fill style an option stands for. A hatch keeps each entity's own scale, angle and origin
    /// when only its colour or pattern changes. A missing shared style or hatch pattern is created by commands in the
    /// same undo batch as the assignment, so one undo removes both and redo restores both; a derived style the change
    /// leaves unused is removed in that batch too (see <see cref="AssignFillStylesCommand"/>). Nothing runs when every
    /// entity already has the resolved style.
    /// </summary>
    /// <param name="protectedStyleIds">Styles to keep although nothing uses them, such as the drawing defaults.</param>
    public static void ApplyFillStyle(
        CadEditor editor,
        IReadOnlyCollection<EntityId> entityIds,
        FillStyleOption? option,
        CadColor fillColor,
        IEnumerable<StyleId> protectedStyleIds)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(entityIds);
        ArgumentNullException.ThrowIfNull(protectedStyleIds);
        if (entityIds.Count == 0)
            return;

        var batchId = Guid.NewGuid();
        editor.DocumentCommands.ExecuteAtomicBatch(batchId, () =>
        {
            var document = editor.Document;
            var factory = new CommandFillStyleFactory(editor, batchId);
            // Resolved once per current style: entities sharing a style share its hatch parameters.
            var resolved = new Dictionary<StyleId, StyleId?>();
            StyleId? unfilledTarget = null;
            var unfilledResolved = false;
            return AssignFillStyles(editor, batchId, entityIds, protectedStyleIds, current =>
            {
                if (current is not { } currentId)
                {
                    if (!unfilledResolved)
                    {
                        unfilledTarget = ResolveFillStyleId(document, option, fillColor, factory, template: null);
                        unfilledResolved = true;
                    }
                    return unfilledTarget;
                }
                if (!resolved.TryGetValue(currentId, out var target))
                {
                    var template = document.Styles.TryGetValue(currentId, out var style) ? style as CadHatchFillStyle : null;
                    target = ResolveFillStyleId(document, option, fillColor, factory, template);
                    resolved[currentId] = target;
                }
                return target;
            });
        });
    }

    /// <summary>
    /// Sets the hatch scale and angle of the entities' hatch fills, keeping pattern, colour and origin. An equal style
    /// is reused; a derived style the change leaves unused is removed in the same undo step, so stepping a spinner
    /// does not leave one style behind per value.
    /// </summary>
    /// <param name="protectedStyleIds">Styles to keep although nothing uses them, such as the drawing defaults.</param>
    public static void ApplyHatchParameters(
        CadEditor editor,
        IReadOnlyCollection<EntityId> entityIds,
        double hatchScale,
        double hatchAngleRadians,
        IEnumerable<StyleId> protectedStyleIds)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(entityIds);
        ArgumentNullException.ThrowIfNull(protectedStyleIds);
        if (entityIds.Count == 0 || !double.IsFinite(hatchScale) || hatchScale <= 0 || !double.IsFinite(hatchAngleRadians))
            return;

        var batchId = Guid.NewGuid();
        editor.DocumentCommands.ExecuteAtomicBatch(batchId, () =>
        {
            var document = editor.Document;
            var factory = new CommandFillStyleFactory(editor, batchId);
            var resolved = new Dictionary<StyleId, StyleId?>();
            return AssignFillStyles(editor, batchId, entityIds, protectedStyleIds, current =>
            {
                if (current is not { } currentId ||
                    !document.Styles.TryGetValue(currentId, out var style) ||
                    style is not CadHatchFillStyle hatch)
                {
                    return current;
                }
                if (!resolved.TryGetValue(currentId, out var target))
                {
                    target = SameHatchParameters(hatch.HatchScale, hatch.HatchAngle, hatchScale, hatchAngleRadians)
                        ? currentId
                        : FindOrCreateHatchFillStyle(document, factory, hatch.PatternId, hatch.ForegroundColor,
                            hatchScale, hatchAngleRadians, hatch.HatchOrigin, hatch.IsAnnotative);
                    resolved[currentId] = target;
                }
                return target;
            });
        });
    }

    // Groups the entities by the style they should get and assigns each group with one command, together with the
    // removal of the derived styles left unused. Entities that keep their style are left alone.
    private static CadDocumentChangeSet AssignFillStyles(
        CadEditor editor,
        Guid batchId,
        IReadOnlyCollection<EntityId> entityIds,
        IEnumerable<StyleId> protectedStyleIds,
        Func<StyleId?, StyleId?> resolveTarget)
    {
        var document = editor.Document;
        var assignments = new Dictionary<StyleId, List<EntityId>>();
        List<EntityId>? cleared = null;
        var replaced = new HashSet<StyleId>();
        foreach (var entityId in entityIds)
        {
            var current = document.GetEntity(entityId).GetFillStyleId();
            var target = resolveTarget(current);
            if (Nullable.Equals(current, target))
                continue;
            if (current is { } currentId)
                replaced.Add(currentId);
            if (target is { } targetId)
            {
                if (!assignments.TryGetValue(targetId, out var group))
                    assignments[targetId] = group = [];
                group.Add(entityId);
            }
            else
            {
                (cleared ??= []).Add(entityId);
            }
        }

        if (assignments.Count == 0 && cleared is null)
            return CadDocumentChangeSet.Empty;

        var commands = new List<SetEntityFillStyleCommand>(assignments.Count + 1);
        foreach (var (targetId, group) in assignments)
            commands.Add(new SetEntityFillStyleCommand(group, targetId));
        if (cleared is not null)
            commands.Add(new SetEntityFillStyleCommand(cleared, null));
        return editor.ExecuteInBatch(new AssignFillStylesCommand(commands, replaced, [.. protectedStyleIds]), batchId);
    }

    private static StyleId FindOrCreateHatchFillStyle(
        CadDocument document,
        IFillStyleFactory factory,
        HatchPatternId patternId,
        CadColor color,
        double hatchScale,
        double hatchAngle,
        CadPointD hatchOrigin,
        bool isAnnotative)
    {
        return FindHatchFillStyle(document, patternId, color, hatchScale, hatchAngle, hatchOrigin, isAnnotative) ??
               factory.CreateHatchFillStyle(
                   CreateHatchFillStyleName(PatternName(document, patternId), color, hatchScale, hatchAngle),
                   patternId,
                   color,
                   hatchScale,
                   hatchAngle,
                   hatchOrigin,
                   isAnnotative);
    }

    // The template is the entity's current hatch: a new colour or pattern keeps its scale, angle and origin.
    private static StyleId? ResolveFillStyleId(
        CadDocument document,
        FillStyleOption? option,
        CadColor fillColor,
        IFillStyleFactory factory,
        CadHatchFillStyle? template = null)
    {
        if (option is null || option.Kind == FillStyleOptionKind.None)
            return null;

        if (option.Id is { } styleId &&
            document.Styles.TryGetValue(styleId, out var existingStyle) &&
            existingStyle is CadFillStyle existingFillStyle)
        {
            return ResolveFillStyleId(document, existingFillStyle, fillColor, factory, template);
        }

        if (option.Kind == FillStyleOptionKind.Solid)
            return FindSolidFillStyle(document, fillColor) ??
                   factory.CreateSolidFillStyle(CreateSolidFillStyleName(fillColor), fillColor);

        if (option.Kind == FillStyleOptionKind.Hatch)
        {
            var hatch = FindDefaultHatch(option);
            if (hatch is null)
                return null;

            var patternId = FindHatchPattern(document, hatch.Name) ??
                factory.CreateHatchPattern(hatch.Name, hatch.CreateLines(), hatch.Description);
            return FindOrCreateHatchFillStyle(
                document,
                factory,
                patternId,
                fillColor,
                template?.HatchScale ?? 1.0,
                template?.HatchAngle ?? 0.0,
                template?.HatchOrigin ?? CadPointD.Origin,
                template?.IsAnnotative ?? false);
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

    private static DefaultHatchDefinition? FindDefaultHatch(FillStyleOption option)
    {
        var styleName = string.IsNullOrWhiteSpace(option.StyleName)
            ? option.Name
            : option.StyleName;
        return DefaultHatches.FirstOrDefault(x => string.Equals(x.Name, styleName, StringComparison.OrdinalIgnoreCase));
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
        => option is not null && option.Kind is FillStyleOptionKind.Solid or FillStyleOptionKind.Hatch;

    private static StyleId? ResolveFillStyleId(
        CadDocument document,
        CadFillStyle fillStyle,
        CadColor fillColor,
        IFillStyleFactory factory,
        CadHatchFillStyle? template)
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
            var parameters = template ?? hatch;
            return FindOrCreateHatchFillStyle(
                document,
                factory,
                hatch.PatternId,
                fillColor,
                parameters.HatchScale,
                parameters.HatchAngle,
                parameters.HatchOrigin,
                parameters.IsAnnotative);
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
                SameHatchParameters(style.HatchScale, style.HatchAngle, hatchScale, hatchAngle) &&
                style.HatchOrigin == hatchOrigin &&
                style.IsAnnotative == isAnnotative)
            ?.Id;
    }

    // Degrees typed or stepped in the panel come back through radians, so equal values may differ in the last bits.
    private static bool SameHatchParameters(double scale, double angle, double otherScale, double otherAngle) =>
        Math.Abs(scale - otherScale) <= 1e-9 * Math.Max(1.0, Math.Abs(scale)) &&
        Math.Abs(angle - otherAngle) <= 1e-9;

    private static string PatternName(CadDocument document, HatchPatternId patternId) =>
        document.HatchPatterns.TryGetValue(patternId, out var pattern) ? pattern.Name : "Hatch";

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

    private static string CreateHatchFillStyleName(string hatchName, CadColor color, double hatchScale, double hatchAngle)
    {
        var name = string.Equals(ToColorKey(color), ToColorKey(DefaultHatchForegroundColor), StringComparison.Ordinal)
            ? hatchName
            : $"{hatchName} {ToColorKey(color)}";
        return SameHatchParameters(hatchScale, hatchAngle, 1.0, 0.0)
            ? name
            : string.Create(CultureInfo.InvariantCulture, $"{name} ({hatchScale:G4}x {hatchAngle * 180.0 / Math.PI:G4}°)");
    }

    // A style named the way this catalog names the styles it derives from an option, a colour, a scale and an angle.
    // Styles named otherwise were made on purpose (by a DXF import, a tool or the user) and stay until PURGE.
    private static bool IsDerivedFillStyle(CadDocument document, CadStyle style) => style switch
    {
        CadHatchFillStyle hatch => string.Equals(
            hatch.Name,
            CreateHatchFillStyleName(PatternName(document, hatch.PatternId), hatch.ForegroundColor, hatch.HatchScale, hatch.HatchAngle),
            StringComparison.Ordinal),
        CadGradientFillStyle { IsSolid: true, Stops.Count: > 0 } solid => string.Equals(
            solid.Name, CreateSolidFillStyleName(solid.Stops[0].Color), StringComparison.Ordinal),
        _ => false
    };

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

    /// <summary>
    /// Assigns fill styles, then removes the derived styles the assignment left without any user (erased entities
    /// count), one undo step named after the assignment. Undo puts the removed styles back before the old styles are
    /// reassigned; redo repeats the same removals.
    /// </summary>
    private sealed class AssignFillStylesCommand(
        IReadOnlyList<SetEntityFillStyleCommand> assignments,
        IReadOnlyCollection<StyleId> replacedStyleIds,
        HashSet<StyleId> protectedStyleIds) : ICadCommand
    {
        private readonly List<ICadCommand> _executed = [];
        private List<DeleteStyleCommand>? _removals;

        public string Name => "Set Entity Fill Style";

        public CadDocumentChangeSet Execute(CadDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);
            _executed.Clear();
            var changes = new List<CadDocumentChangeSet>(assignments.Count + 1);
            try
            {
                foreach (var assignment in assignments)
                    changes.Add(Run(document, assignment));
                _removals ??= FindUnusedDerivedStyles(document);
                foreach (var removal in _removals)
                    changes.Add(Run(document, removal));
            }
            catch
            {
                for (var i = _executed.Count - 1; i >= 0; i--)
                    _executed[i].Undo(document);
                _executed.Clear();
                throw;
            }
            return CadDocumentChangeSet.Combine(changes);
        }

        public CadDocumentChangeSet Undo(CadDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);
            var changes = new List<CadDocumentChangeSet>(_executed.Count);
            for (var i = _executed.Count - 1; i >= 0; i--)
                changes.Add(_executed[i].Undo(document));
            _executed.Clear();
            return CadDocumentChangeSet.Combine(changes);
        }

        private CadDocumentChangeSet Run(CadDocument document, ICadCommand command)
        {
            var result = command.Execute(document);
            _executed.Add(command);
            return result;
        }

        private List<DeleteStyleCommand> FindUnusedDerivedStyles(CadDocument document)
        {
            var removals = new List<DeleteStyleCommand>();
            foreach (var styleId in replacedStyleIds)
            {
                if (!protectedStyleIds.Contains(styleId) &&
                    document.TryGetStyle(styleId, out var style) && style is not null &&
                    IsDerivedFillStyle(document, style) &&
                    document.GetStyleReferenceCount(styleId) == 0)
                {
                    removals.Add(new DeleteStyleCommand(styleId));
                }
            }
            return removals;
        }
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
