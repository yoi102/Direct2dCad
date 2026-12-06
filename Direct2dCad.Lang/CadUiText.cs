using System.Globalization;

namespace Direct2dCad.Lang;

public static class CadUiText
{
    private static readonly Lock Gate = new();
    private static readonly List<Subscriber> Subscribers = [];
    private static int _pruneAt = 64;

    public static string Get(string key) => Strings.Strings.ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;

    /// <summary>The UI languages the settings offer: English (the neutral resources), Japanese and Chinese.</summary>
    public static IReadOnlyList<CultureInfo> Languages { get; } =
        [CultureInfo.GetCultureInfo(1033), CultureInfo.GetCultureInfo(1041), CultureInfo.GetCultureInfo(2052)];

    /// <summary>
    /// The text for <paramref name="key"/> in each of <see cref="Languages"/>, to recognize text the program wrote into
    /// a drawing under a language other than the current one.
    /// </summary>
    public static IReadOnlyList<string> GetInEveryLanguage(string key) =>
        Languages.Select(culture => Strings.Strings.ResourceManager.GetString(key, culture) ?? key).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The text for <paramref name="key"/>, or <paramref name="fallback"/> when the resources have no such key.</summary>
    public static string GetOrDefault(string key, string fallback) =>
        Strings.Strings.ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? fallback;

    /// <summary>Formats a resource with the current culture. A missing key formats the key itself.</summary>
    public static string Format(string key, params object?[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), arguments);

    /// <summary>
    /// Calls <paramref name="refresh"/> after each <see cref="NotifyLanguageChanged"/> on the thread that tracked
    /// <paramref name="owner"/>, for as long as the owner is alive. Text that view models build once (titles,
    /// option names, computed labels) re-reads its resources there. The callback receives the owner, so it must not
    /// capture it: pass a static lambda, or the owner stays alive.
    /// </summary>
    public static void Track<T>(T owner, Action<T> refresh) where T : class
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(refresh);
        lock (Gate)
        {
            if (Subscribers.Count >= _pruneAt)
            {
                Subscribers.RemoveAll(subscriber => !subscriber.Owner.TryGetTarget(out _));
                _pruneAt = Math.Max(64, Subscribers.Count * 2);
            }
            Subscribers.Add(new(new(owner), target => refresh((T)target), Environment.CurrentManagedThreadId));
        }
    }

    /// <summary>
    /// Tells tracked owners that the UI language changed. Hosts change the culture first. Only owners tracked on the
    /// calling thread refresh: view models belong to the UI thread that created them.
    /// </summary>
    public static void NotifyLanguageChanged()
    {
        var thread = Environment.CurrentManagedThreadId;
        List<(object Owner, Action<object> Refresh)> due = [];
        lock (Gate)
        {
            Subscribers.RemoveAll(subscriber => !subscriber.Owner.TryGetTarget(out _));
            foreach (var subscriber in Subscribers)
                if (subscriber.ThreadId == thread && subscriber.Owner.TryGetTarget(out var owner))
                    due.Add((owner, subscriber.Refresh));
        }
        foreach (var (owner, refresh) in due)
            refresh(owner);
    }

    private sealed record Subscriber(WeakReference<object> Owner, Action<object> Refresh, int ThreadId);
}
