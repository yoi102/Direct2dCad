namespace Direct2dCad.Application.Tools;

/// <summary>
/// The ids a tool result lists for the entities a change touched. One style can be shared by every entity of an
/// imported drawing: listing them all returned hundreds of thousands of ids, more than a model's context or an
/// MCP response holds. The result gives the count and the lowest ids up to <see cref="Maximum"/>.
/// </summary>
internal static class CadToolResultIds
{
    public const int Maximum = 1_000;

    public static (long[] Ids, int Count, bool Truncated) Limit(IEnumerable<long> ids)
    {
        var all = ids.ToArray();
        Array.Sort(all);
        return all.Length <= Maximum ? (all, all.Length, false) : (all[..Maximum], all.Length, true);
    }
}
