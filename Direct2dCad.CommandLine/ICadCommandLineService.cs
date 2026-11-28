namespace Direct2dCad.CommandLine;

public interface ICadCommandLineService
{
    IReadOnlyList<CadCommandLineDescriptor> Commands { get; }

    CadCommandLineResult Execute(string commandLine, ICadCommandLineContext? context);

    IReadOnlyList<string> Complete(string commandPrefix, int maximumCount = 12);
    string? GetInputHint(string commandText) => null;
}

/// <param name="IsHidden">A developer command: it runs, but HELP and completion do not list it.</param>
public sealed record CadCommandLineDescriptor(
    string Name,
    string Aliases,
    string Syntax,
    string Description,
    bool IsHidden = false);

public sealed record CadCommandLineResult(
    bool Success,
    string Message,
    bool ClearOutput = false);
