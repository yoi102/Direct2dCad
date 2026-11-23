using System.Globalization;

namespace Direct2dCad.Application.Tools;

/// <summary>
/// Resolves a style, hatch pattern or line type from the name or ID a tool caller supplied, and keeps
/// tool-created names unique. A document can still hold several items with one name (pasted, imported or
/// created by internal code), and taking the first match could rename or delete the wrong one, so a
/// name that matches more than one item is an error that asks for the ID.
/// </summary>
internal static class CadNamedItemLookup
{
    internal static T? Find<T>(IEnumerable<T> items, string value, Func<T, string> nameOf, Func<T, long> idOf, string kind)
        where T : class
    {
        var candidates = items.ToArray();
        var text = value.Trim();
        // An ID identifies exactly one item, so it wins over a name that happens to look like a number.
        var byId = candidates.FirstOrDefault(item =>
            idOf(item).ToString(CultureInfo.InvariantCulture).Equals(text, StringComparison.Ordinal));
        if (byId is not null)
            return byId;

        var matches = candidates.Where(item => nameOf(item).Equals(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1)
        {
            var ids = string.Join(", ", matches.Select(item => idOf(item).ToString(CultureInfo.InvariantCulture)));
            throw new ArgumentException(
                $"{kind} name '{text}' matches {matches.Length} items (IDs {ids}). Use the ID to choose one.");
        }
        return matches.SingleOrDefault();
    }

    internal static void EnsureNameIsFree<T>(IEnumerable<T> items, string name, Func<T, string> nameOf, Func<T, long> idOf, string kind)
    {
        var text = name.Trim();
        foreach (var item in items)
        {
            if (nameOf(item).Equals(text, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    $"A {kind} named '{text}' already exists (ID {idOf(item).ToString(CultureInfo.InvariantCulture)}). Choose a different name.");
        }
    }
}
