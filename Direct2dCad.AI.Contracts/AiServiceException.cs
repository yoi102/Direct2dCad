namespace Direct2dCad.AI.Contracts;

/// <summary>
/// An AI server answered with an error. <see cref="Exception.Message"/> stays one short line; what the server said
/// is in <see cref="ServerResponse"/>, cut to <see cref="MaximumServerResponseLength"/> characters, for a details view.
/// </summary>
public sealed class AiServiceException : HttpRequestException
{
    public const int MaximumServerResponseLength = 800;

    public AiServiceException(string message, System.Net.HttpStatusCode? statusCode, string? reasonPhrase, string? serverResponse)
        : base(message, null, statusCode)
    {
        ReasonPhrase = string.IsNullOrWhiteSpace(reasonPhrase) ? null : reasonPhrase.Trim();
        ServerResponse = Truncate(serverResponse);
    }

    public string? ReasonPhrase { get; }

    /// <summary>The server's own text, trimmed and truncated; null when it sent none.</summary>
    public string? ServerResponse { get; }

    public static string? Truncate(string? text, int maximumLength = MaximumServerResponseLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumLength, 1);
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.Length <= maximumLength) return text;
        if (maximumLength == 1) return "…";
        var cut = maximumLength - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return string.Concat(text.AsSpan(0, cut), "…");
    }
}
