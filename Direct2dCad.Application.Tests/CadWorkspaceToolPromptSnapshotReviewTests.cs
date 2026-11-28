using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Cad;

namespace Direct2dCad.Application.Tests;

// The system prompt and tool definitions the workspace executor hands to AI agents and MCP clients, compared
// with snapshots recorded before the long prompt and description strings moved into CadWorkspaceToolPrompts.
// Set D2CAD_UPDATE_TOOL_SNAPSHOTS=1 to rewrite the files after an intended change.
public sealed class CadWorkspaceToolPromptSnapshotReviewTests
{
    [Fact]
    public void TheToolUsageInstructionsMatchTheirSnapshot()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var withDocument = new CadWorkspaceToolExecutor(workspace).CreateToolUsageInstructions();
        var withoutDocuments = new CadWorkspaceToolExecutor(new EmptyWorkspace()).CreateToolUsageInstructions();

        AssertSnapshot("instructions-with-document",
            withDocument.Replace(workspace.Document.Id.Value.ToString(), "<cad-document-id>", StringComparison.Ordinal));
        AssertSnapshot("instructions-without-documents", withoutDocuments);
        // The paragraphs are still separated by one blank line in the source's own line endings.
        Assert.Equal(5, withoutDocuments.Split(Environment.NewLine + Environment.NewLine).Length - 1);
    }

    [Fact]
    public void TheToolDefinitionsMatchTheirSnapshot()
    {
        var text = new StringBuilder();
        foreach (var tool in CadWorkspaceToolExecutor.ToolDefinitions)
        {
            text.Append("## ").AppendLine(tool.Name)
                .AppendLine(tool.Description)
                // A hash keeps the file small; the tool name says which schema changed.
                .Append("parameters sha256: ").AppendLine(Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(tool.Parameters.GetRawText()))));
        }
        AssertSnapshot("tool-definitions", text.ToString());
    }

    private static void AssertSnapshot(string name, string actual)
    {
        actual = actual.ReplaceLineEndings("\n");
        var path = Path.Combine(Root(), "Direct2dCad.Application.Tests", "Snapshots", "WorkspaceTools", name + ".txt");
        if (Environment.GetEnvironmentVariable("D2CAD_UPDATE_TOOL_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual.ReplaceLineEndings("\r\n"));
            return;
        }
        Assert.True(File.Exists(path), "Missing snapshot " + path);
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
    }

    private static string Root()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("DIRECT2DCAD_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot) && File.Exists(Path.Combine(configuredRoot, "Direct2dCad.slnx")))
            return Path.GetFullPath(configuredRoot);
        // CI maps source paths to /_/, so locate the checkout from the test assembly instead of CallerFilePath.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Direct2dCad.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Direct2dCad checkout for tool snapshots.");
    }

    private sealed class EmptyWorkspace : ICadToolWorkspace
    {
        public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments() => [];
        public CadToolWorkspaceDocument? GetActiveDocument() => null;
        public CadToolWorkspaceDocument GetRequiredDocument(string id) => throw new ArgumentException("Document missing");
        public CadToolWorkspaceDocument CreateDocument(string? name) => throw new NotSupportedException();
        public bool ActivateDocument(string id) => throw new NotSupportedException();
        public Task<CadToolWorkspaceDocument> OpenDocumentAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public bool RenameDocument(string id, string name) => throw new NotSupportedException();
        public Task<bool> SaveDocumentAsync(string id, string? path, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> CloseDocumentAsync(string id) => throw new NotSupportedException();
        public void Load(CadDocument document, string path) => throw new NotSupportedException();
        public Task<T> RunAsync<T>(string message, Func<CancellationToken, Task<T>> operation, CancellationToken token = default) =>
            operation(token);
    }
}
