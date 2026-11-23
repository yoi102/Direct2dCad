// Stands in for the desktop app in the MCP launcher tests, so the real launch path runs without
// opening Direct2dCad. The launcher always passes "--mcp-port <port>", so a launched copy picks its
// behaviour from its own file name: "...-exit-<code>" ends at once with that code, and "...-linger"
// stays alive without listening. Started directly with "--hold-mutex <name>", it takes that named
// mutex and keeps it until it is killed.
using System.Text.RegularExpressions;

// Never outlive a test that forgot to stop us.
var limit = TimeSpan.FromSeconds(60);

if (args is ["--hold-mutex", var mutexName])
{
    using var mutex = new Mutex(false, mutexName);
    mutex.WaitOne();
    Console.WriteLine("held");
    Console.Out.Flush();
    Thread.Sleep(limit);
    return 0;
}

var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? string.Empty;
var exit = Regex.Match(name, @"-exit-(\d+)$");
if (exit.Success)
    return int.Parse(exit.Groups[1].Value);

if (name.EndsWith("-linger", StringComparison.Ordinal))
    Thread.Sleep(limit);

return 0;
