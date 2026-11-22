using BenchmarkDotNet.Attributes;
using Direct2dCad.Rendering;

namespace Direct2dCad.Benchmarks;

public enum ParallelRenderingBenchmarkMode
{
    Disabled,
    MultipleDevices
}

public readonly record struct ParallelRenderingBenchmarkConfiguration(
    ParallelRenderingBenchmarkMode Mode,
    int WorkerCount)
{
    public override string ToString() => Mode == ParallelRenderingBenchmarkMode.Disabled
        ? nameof(ParallelRenderingBenchmarkMode.Disabled)
        : $"{Mode}-{WorkerCount}";
}

[CadBenchmark]
public class Direct2DParallelRenderingBenchmarks
{
    private BenchmarkRenderSession _session = null!;

    [Params(20_000)]
    public int EntityCount { get; set; }

    public IEnumerable<ParallelRenderingBenchmarkConfiguration> ConfigurationOptions =>
    [
        new(ParallelRenderingBenchmarkMode.Disabled, 2),
        new(ParallelRenderingBenchmarkMode.MultipleDevices, 2),
        new(ParallelRenderingBenchmarkMode.MultipleDevices, 4)
    ];

    [ParamsSource(nameof(ConfigurationOptions))]
    public ParallelRenderingBenchmarkConfiguration Configuration { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _session = new BenchmarkRenderSession(
            BenchmarkDocumentFactory.Create(EntityCount, BenchmarkDocumentKind.Mixed),
            parallelRendering: Configuration.Mode == ParallelRenderingBenchmarkMode.MultipleDevices,
            parallelWorkerCount: Configuration.WorkerCount);
        _session.WarmUp();
    }

    [GlobalCleanup]
    public void Cleanup() => _session.Dispose();

    [Benchmark]
    [BenchmarkCategory("ParallelRendering")]
    public long FullFrameWarmCache()
    {
        _session.RenderHost.Render(
            CadRenderInvalidation.Full,
            baseSceneChanged: true);
        return _session.CaptureFrameChecksum();
    }
}
