using System.Text.Json;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;


namespace Direct2dCad.Application.Tools;

public sealed partial class CadWorkspaceToolExecutor
{
    private static StyleId? ResolveGraphicStyle(CadDocument document, string value)
    {
        if (IsNone(value))
            return null;
        var style = CadNamedItemLookup.Find(document.Styles.Values.OfType<CadGraphicStyle>(), value,
            candidate => candidate.Name, candidate => candidate.Id.Value, "Graphic style");
        return style?.Id ?? throw new ArgumentException($"Graphic style not found: {value}");
    }

    private static string FillMode(JsonElement arguments) =>
        RequiredString(arguments, "mode").Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant();

    /// <param name="entity">
    /// The entity the hatch is for: hatch arguments left out keep its current hatch values (and its current fill
    /// colour) instead of the defaults, as changing one hatch property in the UI keeps the others.
    /// </param>
    private static StyleId? ResolveFillStyle(CadDocumentToolExecutor executor, JsonElement arguments, CadEntity? entity = null)
    {
        var document = executor.Session.CadEditor.Document;
        var mode = FillMode(arguments);
        if (mode is "none" or "no_fill")
            return null;
        if (mode == "style")
            return ResolveExistingFillStyle(document, RequiredString(arguments, "style"));

        var currentStyleId = mode == "hatch" ? entity?.GetFillStyleId() : null;
        var color = HasValue(arguments, "color")
            ? ParseColor(RequiredString(arguments, "color"))
            : FillStyleCatalog.ResolveFillColor(document, currentStyleId, FillStyleCatalog.DefaultFillColor);
        var options = FillStyleCatalog.BuildFillStyleOptions(document);
        if (mode == "solid")
        {
            var option = options.First(candidate => candidate.Kind == FillStyleOptionKind.Solid);
            var solidStyle = document.Styles.Values.OfType<CadGradientFillStyle>().FirstOrDefault(style =>
                style.IsSolid && style.Stops.Count > 0 && style.Stops[0].Color == color);
            if (solidStyle is not null)
                return solidStyle.Id;

            var baseName = option.StyleName.Length == 0 ? option.Name : option.StyleName;
            var command = CreateFillStyleCommand.Solid(
                CreateUniqueFillStyleName(document, $"{baseName} {ColorText(color)}"),
                color);
            executor.ExecuteCommand(command);
            return command.CreatedStyleId;
        }
        if (mode == "gradient")
        {
            var kind = ParseGradientKind(arguments);
            var stops = ParseGradientStops(arguments);
            var gradientScale = OptionalGradientScale(arguments, "gradient_scale");
            var gradientAngle = CadAngles.ToRadians(OptionalFinite(arguments, "gradient_angle_degrees", 0.0));
            var gradientOrigin = new CadPointD(
                OptionalGradientOrigin(arguments, "gradient_origin_x"),
                OptionalGradientOrigin(arguments, "gradient_origin_y"));
            var centered = OptionalBool(arguments, "gradient_centered", true);
            var existingGradient = document.Styles.Values.OfType<CadGradientFillStyle>().FirstOrDefault(style =>
                style.GradientKind == kind &&
                style.GradientAngle.Equals(gradientAngle) &&
                style.GradientScale.Equals(gradientScale) &&
                style.GradientOrigin.Equals(gradientOrigin) &&
                style.IsCentered == centered &&
                style.Stops.SequenceEqual(stops));
            if (existingGradient is not null)
                return existingGradient.Id;

            var command = CreateFillStyleCommand.Gradient(
                CreateUniqueFillStyleName(
                    document,
                    FormattableString.Invariant($"{kind} gradient scale {gradientScale:0.###} angle {gradientAngle:0.###}")),
                kind,
                stops,
                gradientAngle,
                gradientScale,
                gradientOrigin,
                centered);
            executor.ExecuteCommand(command);
            return command.CreatedStyleId;
        }
        if (mode != "hatch")
            throw new ArgumentException($"Unsupported fill mode: {mode}");

        var current = currentStyleId is { } styleId && document.TryGetStyle(styleId, out var currentStyle)
            ? currentStyle as CadHatchFillStyle
            : null;
        var pattern = OptionalString(arguments, "pattern") is { } requestedPattern
            ? ResolveHatchPattern(executor, document, options, requestedPattern, color)
            : current is not null && document.HatchPatterns.TryGetValue(current.PatternId, out var currentPattern)
                ? currentPattern
                : ResolveHatchPattern(executor, document, options, "ANSI31", color);
        var scale = OptionalPositive(arguments, "scale", current?.HatchScale ?? 1.0);
        var angle = HasValue(arguments, "angle_degrees")
            ? CadAngles.ToRadians(OptionalFinite(arguments, "angle_degrees", 0.0))
            : current?.HatchAngle ?? 0.0;
        var origin = new CadPointD(
            OptionalFinite(arguments, "origin_x", current?.HatchOrigin.X ?? 0.0),
            OptionalFinite(arguments, "origin_y", current?.HatchOrigin.Y ?? 0.0));
        // There is no annotative argument, so a hatch keeps its annotative scaling.
        var annotative = current?.IsAnnotative ?? false;

        bool Matches(CadHatchFillStyle style) =>
            style.PatternId.Equals(pattern.Id) &&
            style.ForegroundColor.Equals(color) &&
            style.HatchScale.Equals(scale) &&
            style.HatchAngle.Equals(angle) &&
            style.HatchOrigin.Equals(origin) &&
            style.IsAnnotative == annotative;
        // The entity's own style first: an identical copy elsewhere is no reason to switch styles.
        if (current is not null && Matches(current))
            return current.Id;
        var hatchStyle = document.Styles.Values.OfType<CadHatchFillStyle>().FirstOrDefault(Matches);
        if (hatchStyle is not null)
            return hatchStyle.Id;

        var hatchCommand = CreateFillStyleCommand.Hatch(
            CreateUniqueFillStyleName(
                document,
                FormattableString.Invariant($"{pattern.Name} {ColorText(color)} scale {scale:0.###} angle {angle:0.###}{(annotative ? " annotative" : "")}")),
            pattern.Id,
            color,
            scale,
            angle,
            origin,
            annotative);
        executor.ExecuteCommand(hatchCommand);
        return hatchCommand.CreatedStyleId;
    }

    private static string CreateUniqueFillStyleName(CadDocument document, string baseName)
    {
        if (!document.Styles.Values.Any(style => string.Equals(style.Name, baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;

        for (var index = 2; ; index++)
        {
            var candidate = FormattableString.Invariant($"{baseName} ({index})");
            if (!document.Styles.Values.Any(style => string.Equals(style.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
    }

    private static StyleId ResolveExistingFillStyle(CadDocument document, string value)
    {
        var style = CadNamedItemLookup.Find(document.Styles.Values.OfType<CadFillStyle>(), value,
            candidate => candidate.Name, candidate => candidate.Id.Value, "Fill style");
        return style?.Id ?? throw new ArgumentException($"Fill style not found: {value}");
    }

    private static CadHatchPatternDefinition ResolveHatchPattern(
        CadDocumentToolExecutor executor,
        CadDocument document,
        IReadOnlyList<FillStyleOption> options,
        string requestedPattern,
        CadColor color)
    {
        var existing = CadStyleManagementTools.FindPattern(document, requestedPattern);
        if (existing is not null)
            return existing;

        var option = options.FirstOrDefault(candidate =>
            candidate.Kind == FillStyleOptionKind.Hatch &&
            (string.Equals(candidate.StyleName, requestedPattern, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(candidate.Name, requestedPattern, StringComparison.OrdinalIgnoreCase)));
        if (option is null)
            throw new ArgumentException($"Hatch pattern not found: {requestedPattern}");

        var definition = FillStyleCatalog.GetDefaultHatchDefinition(option.StyleName)
            ?? throw new InvalidOperationException($"Hatch pattern could not be created: {requestedPattern}");
        var command = new CreateHatchPatternCommand(
            definition.Name,
            definition.Lines,
            definition.Description);
        executor.ExecuteCommand(command);
        var patternId = command.CreatedPatternId
            ?? throw new InvalidOperationException($"Hatch pattern could not be created: {requestedPattern}");
        return document.HatchPatterns[patternId];
    }

    private static CadGradientKind ParseGradientKind(JsonElement arguments)
    {
        var value = OptionalString(arguments, "gradient_kind") ?? "linear";
        return value.Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "linear" => CadGradientKind.Linear,
            "radial" => CadGradientKind.Radial,
            _ => throw new ArgumentException("gradient_kind must be linear or radial.")
        };
    }
}
