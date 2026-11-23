using System.Text.Json;
using Direct2dCad.Application.Tools;
using Xunit.Abstractions;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>
/// Schema-driven fuzzing of every CAD tool, directly and through MCP tools/call. The default run is
/// a fixed sample per tool; set D2CAD_TOOL_FUZZ=long for eight times as many cases and three seeds,
/// D2CAD_TOOL_FUZZ_SEED to explore another seed, and D2CAD_TOOL_FUZZ_MCP=0 to skip the MCP pass.
/// </summary>
[Collection(ToolFuzzCollection.Name)]
public sealed class ToolFuzzTests(ToolFuzzFixture fixture, ITestOutputHelper output) : IClassFixture<ToolFuzzFixture>
{
    public static TheoryData<string> ToolNames()
    {
        var data = new TheoryData<string>();
        foreach (var tool in CadWorkspaceToolExecutor.ToolDefinitions) data.Add(tool.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public async Task ToolKeepsItsInvariantsUnderFuzzing(string tool)
    {
        var definition = CadWorkspaceToolExecutor.ToolDefinitions.Single(item => item.Name == tool);
        var seeds = ToolFuzzFixture.LongRun ? new[] { 0, 1, 2 } : [0];
        var budget = ToolFuzzFixture.LongRun ? FuzzBudget.Default.Times(8) : FuzzBudget.Default;
        var runner = new ToolFuzzRunner(fixture.Workspace, fixture.Mcp, TimeSpan.FromSeconds(30));
        var violations = new List<FuzzViolation>();
        var calls = 0;
        var mcpCalls = 0;
        foreach (var offset in seeds)
        {
            fixture.Workspace.Reset();
            var world = FuzzWorld.Observe(fixture.Workspace);
            var cases = new ToolArgumentGenerator(definition, world, ToolArgumentGenerator.SeedFor(tool, ToolFuzzFixture.RunSeed + offset)).Generate(budget);
            var report = await runner.RunAsync(tool, cases);
            violations.AddRange(report.Violations);
            calls += report.Calls;
            mcpCalls += report.McpCalls;
            output.WriteLine($"{tool}: {cases.Count} cases, {report.Calls} calls ({report.Successes} succeeded, {report.Errors} failed), {report.McpCalls} MCP calls");
        }
        Assert.True(calls > 0, $"{tool}: no call was made.");
        Assert.True(violations.Count == 0,
            $"{tool}: {violations.Count} invariant violation(s) in {calls} calls and {mcpCalls} MCP calls:\n" +
            string.Join("\n", violations.Take(25)));
    }

    [Fact]
    public void GeneratorIsDeterministicForASeed()
    {
        fixture.Workspace.Reset();
        var world = FuzzWorld.Observe(fixture.Workspace);
        foreach (var tool in CadWorkspaceToolExecutor.ToolDefinitions.Take(40))
        {
            var first = new ToolArgumentGenerator(tool, world, 7).Generate(FuzzBudget.Default);
            var second = new ToolArgumentGenerator(tool, world, 7).Generate(FuzzBudget.Default);
            Assert.Equal(first.Select(item => item.Arguments), second.Select(item => item.Arguments));
        }
    }

    [Fact]
    public void GeneratorProducesSchemaValidCallsAndEveryCaseFamily()
    {
        fixture.Workspace.Reset();
        var world = FuzzWorld.Observe(fixture.Workspace);
        var withoutValid = new List<string>();
        var kinds = new HashSet<string>();
        foreach (var tool in CadWorkspaceToolExecutor.ToolDefinitions)
        {
            var cases = new ToolArgumentGenerator(tool, world, ToolArgumentGenerator.SeedFor(tool.Name, ToolFuzzFixture.RunSeed)).Generate(FuzzBudget.Default);
            kinds.UnionWith(cases.Select(item => item.Kind));
            var valid = cases.Where(item => item.Kind.StartsWith("valid", StringComparison.Ordinal) || item.Kind == "example").ToList();
            if (valid.Count == 0) withoutValid.Add(tool.Name);
            foreach (var item in valid)
            {
                using var arguments = JsonDocument.Parse(item.Arguments);
                CadToolSchemaValidator.NormalizeAndValidate(tool.Name, arguments.RootElement, CadWorkspaceToolExecutor.ToolDefinitions);
            }
        }
        Assert.Empty(withoutValid);
        foreach (var kind in new[] { "boundary-number", "boundary-string", "boundary-empty-array", "invalid-nonfinite-string", "invalid-wrong-type",
                     "invalid-missing-required", "invalid-unknown-property", "invalid-below-minimum", "invalid-fractional-integer",
                     "invalid-missing-reference", "invalid-duplicate-ids", "invalid-duplicate-name", "equivalent-enum-spelling",
                     "equivalent-integer-as-decimal" })
            Assert.Contains(kind, kinds);
    }
}
