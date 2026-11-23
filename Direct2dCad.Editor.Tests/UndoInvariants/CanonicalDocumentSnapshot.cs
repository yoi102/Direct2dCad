using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Editor.Tests.UndoInvariants;

/// <summary>
/// A canonical, line-based picture of everything a user can see or save in a document.
/// Undo must restore exact values, so doubles are written as their bit patterns.
/// Values are read through public properties by reflection, so new entity fields are
/// covered without updating this class.
/// </summary>
internal sealed class CanonicalDocumentSnapshot
{
    // Caches and values the editor recomputes on its own. Block reference bounds are
    // refreshed lazily from the definition, so they are not part of the document state.
    private static readonly HashSet<(Type Type, string Property)> ExcludedProperties =
    [
        (typeof(CadBlockReference), nameof(CadBlockReference.Bounds)),
        (typeof(CadImage), nameof(CadImage.PixelMemory)),
        (typeof(CadOleObject), nameof(CadOleObject.OleMemory)),
        // Computed from the other members on every read; the members themselves are compared.
        (typeof(CadEllipseArc), nameof(CadEllipseArc.Length)),
    ];

    private static readonly Dictionary<Type, PropertyInfo[]> PropertyCache = [];
    private const int MaxDepth = 8;

    private CanonicalDocumentSnapshot(IReadOnlyList<string> lines) => Lines = lines;

    public IReadOnlyList<string> Lines { get; }

    /// <param name="document">The document to capture.</param>
    /// <param name="ignoredEntityIds">
    /// Entities to leave out entirely, including from block order. Undoing a creation
    /// erases the new entity instead of removing it, so redo can bring back the same id;
    /// such tombstones are excluded when comparing with a state from before they existed.
    /// </param>
    /// <param name="includeErased">
    /// False gives the saved view used for file round trips: no erased entities, and no paper
    /// space of a deleted layout (kept in memory only so undo can restore the layout).
    /// </param>
    public static CanonicalDocumentSnapshot Capture(
        CadDocument document,
        IReadOnlySet<EntityId>? ignoredEntityIds = null,
        bool includeErased = true,
        bool includeName = true)
    {
        bool Include(EntityId id) =>
            (ignoredEntityIds is null || !ignoredEntityIds.Contains(id)) &&
            (includeErased || document.Entities.TryGetValue(id, out var entity) && !entity.IsErased);

        var lines = new List<string>(1024);
        if (includeName)
            lines.Add($"document name={document.Name}");
        Append(lines, "settings", document.DocumentSettings, 0);
        Append(lines, "view", document.ViewSettings, 0);

        foreach (var layer in document.Layers.Values.OrderBy(x => x.Id.Value))
            Append(lines, $"layer[{layer.Id.Value}]", layer, 0);
        foreach (var style in document.Styles.Values.OrderBy(x => x.Id.Value))
            Append(lines, $"style[{style.Id.Value}]:{style.GetType().Name}", style, 0);
        foreach (var lineType in document.LineTypes.Values.OrderBy(x => x.Id.Value))
            Append(lines, $"linetype[{lineType.Id.Value}]", lineType, 0);
        foreach (var pattern in document.HatchPatterns.Values.OrderBy(x => x.Id.Value))
            Append(lines, $"hatch[{pattern.Id.Value}]", pattern, 0);

        // Each entity's z-order position: its index among the captured entities of its owner.
        var positions = new Dictionary<EntityId, int>();
        var skippedBlocks = new HashSet<BlockId>();
        foreach (var block in document.Blocks.Values.OrderBy(x => x.Id.Value))
        {
            if (!includeErased && block.IsSystem && block.Id != BlockId.ModelSpace && block.Id != BlockId.PaperSpace &&
                document.Layouts.Values.All(layout => layout.PaperSpaceBlockId != block.Id))
            {
                skippedBlocks.Add(block.Id);
                continue;
            }
            var prefix = $"block[{block.Id.Value}]";
            lines.Add($"{prefix} name={block.Name} kind={block.Kind} readonly={block.IsReadOnly}");
            lines.Add($"{prefix} base={Format(block.BasePoint)}");
            // The list order is the draw order inside the block.
            var order = block.EntityIds.Where(Include).ToArray();
            for (var index = 0; index < order.Length; index++)
                positions[order[index]] = index;
            lines.Add($"{prefix} order=" + string.Join(",", order.Select(id => id.Value.ToString(CultureInfo.InvariantCulture))));
        }

        // Layouts are kept in the order the document lists them: that is the tab order.
        var layoutIndex = 0;
        foreach (var layout in document.Layouts.Values)
            Append(lines, $"layout#{layoutIndex++}[{layout.Id.Value}]", layout, 0);

        foreach (var entity in document.Entities.Values.OrderBy(x => x.Id.Value))
        {
            // Entities of a skipped (unsaved) owner block are not part of the captured view.
            if (!Include(entity.Id) || skippedBlocks.Contains(entity.OwnerBlockId))
                continue;
            var prefix = $"entity[{entity.Id.Value}]:{entity.GetType().Name}";
            var position = positions.TryGetValue(entity.Id, out var index) ? index.ToString(CultureInfo.InvariantCulture) : "missing";
            lines.Add($"{prefix} owner={entity.OwnerBlockId.Value} index={position}");
            Append(lines, prefix, entity, 0);
        }

        return new CanonicalDocumentSnapshot(lines);
    }

    public static string Describe(CanonicalDocumentSnapshot expected, CanonicalDocumentSnapshot actual, int maxLines = 30)
    {
        var expectedSet = expected.Lines.ToHashSet();
        var actualSet = actual.Lines.ToHashSet();
        var builder = new StringBuilder();
        var count = 0;
        foreach (var line in expected.Lines.Where(line => !actualSet.Contains(line)))
        {
            if (count++ >= maxLines) break;
            builder.Append("  - ").AppendLine(line);
        }
        count = 0;
        foreach (var line in actual.Lines.Where(line => !expectedSet.Contains(line)))
        {
            if (count++ >= maxLines) break;
            builder.Append("  + ").AppendLine(line);
        }
        return builder.ToString();
    }

    public bool ContentEquals(CanonicalDocumentSnapshot other) => Lines.SequenceEqual(other.Lines, StringComparer.Ordinal);

    private static void Append(List<string> lines, string path, object? value, int depth)
    {
        if (depth > MaxDepth)
        {
            lines.Add($"{path}=<depth>");
            return;
        }

        switch (value)
        {
            case null:
                lines.Add($"{path}=null");
                return;
            case double number:
                lines.Add($"{path}={FormatDouble(number)}");
                return;
            case float single:
                lines.Add($"{path}=f{BitConverter.SingleToInt32Bits(single):X8}");
                return;
            case string text:
                lines.Add($"{path}=\"{text}\"");
                return;
            case Enum or bool or char or Guid or decimal:
                lines.Add($"{path}={Convert.ToString(value, CultureInfo.InvariantCulture)}");
                return;
            case IEnumerable<byte> bytes:
                lines.Add($"{path}=bytes:{Convert.ToHexString(SHA256.HashData(bytes.ToArray()))}");
                return;
        }

        var type = value.GetType();
        if (type.IsPrimitive)
        {
            lines.Add($"{path}={Convert.ToString(value, CultureInfo.InvariantCulture)}");
            return;
        }

        if (value is IEnumerable sequence)
        {
            var items = sequence.Cast<object?>().ToList();
            if (items.Count > 0 && items[0] is { } first && first.GetType().IsGenericType &&
                first.GetType().GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                // Dictionary enumeration order is an implementation detail: sort by key.
                var entries = items
                    .Select(item => (Key: Flatten(item!.GetType().GetProperty("Key")!.GetValue(item)),
                        Value: item.GetType().GetProperty("Value")!.GetValue(item)))
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal);
                lines.Add($"{path}.count={items.Count}");
                foreach (var (key, entryValue) in entries)
                    Append(lines, $"{path}[{key}]", entryValue, depth + 1);
                return;
            }

            lines.Add($"{path}.count={items.Count}");
            for (var index = 0; index < items.Count; index++)
                Append(lines, $"{path}[{index}]", items[index], depth + 1);
            return;
        }

        foreach (var property in GetProperties(type))
        {
            object? propertyValue;
            try
            {
                propertyValue = property.GetValue(value);
            }
            catch (TargetInvocationException exception)
            {
                lines.Add($"{path}.{property.Name}=<throws {exception.InnerException?.GetType().Name}>");
                continue;
            }
            Append(lines, $"{path}.{property.Name}", propertyValue, depth + 1);
        }
    }

    private static string Flatten(object? value)
    {
        var lines = new List<string>();
        Append(lines, "", value, MaxDepth - 2);
        return string.Join(";", lines);
    }

    private static PropertyInfo[] GetProperties(Type type)
    {
        lock (PropertyCache)
        {
            if (PropertyCache.TryGetValue(type, out var cached))
                return cached;
            var properties = type
                .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.GetIndexParameters().Length == 0 &&
                                   property.GetMethod is { IsPublic: true } &&
                                   property.PropertyType != type &&
                                   !IsExcluded(type, property.Name))
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .ToArray();
            PropertyCache[type] = properties;
            return properties;
        }
    }

    private static bool IsExcluded(Type type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (ExcludedProperties.Contains((current, name)))
                return true;
        }
        return false;
    }

    private static string Format(Db.Geometry.CadPointD point) => $"({FormatDouble(point.X)},{FormatDouble(point.Y)})";

    private static string FormatDouble(double value) =>
        $"{BitConverter.DoubleToInt64Bits(value):X16}({value.ToString("R", CultureInfo.InvariantCulture)})";
}
