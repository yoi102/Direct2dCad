using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Indexing;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Skia;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Benchmarks;

/// <summary>
/// Deterministic Release-mode benchmark for <see cref="SkiaCadRenderSession"/> measuring full-scene redraws,
/// transient hover/preview frames (mouse move), and interactive pan/zoom preview frames across 1k–50k mixed entities
/// at 1920x1080 (1280x720 @ 1.5x HiDPI).
/// </summary>
internal static class SkiaRenderingBenchRunner
{
    private const double LogicalWidth = 1280.0;
    private const double LogicalHeight = 720.0;
    private const double DpiScale = 1.5;
    private const int PixelWidth = 1920;
    private const int PixelHeight = 1080;

    private sealed record ScenarioMetric(
        string Scenario,
        int Entities,
        string FrameType,
        double MeanMs,
        double P95Ms,
        double EstimatedFps,
        double AllocKbPerFrame,
        int LastVisibleEntities,
        int LastSubmissions);

    public static void Run(string? jsonOutputPath)
    {
        var results = new List<ScenarioMetric>();

        foreach (var count in new[] { 1_000, 10_000, 50_000 })
        {
            var data = BenchmarkDocumentFactory.Create(count, BenchmarkDocumentKind.Mixed);
            var index = new CadSpatialIndex();
            index.Rebuild(data.Document);

            var viewport = CreateFitViewport(data.Bounds, zoomMultiplier: 1.0);
            RunSceneBenchmarks($"Mixed-{count / 1000}k-FullView", count, data, index, viewport, layoutId: null, results);
        }

        // Zoomed-in 50k scenario (spatial index culling active, ~10% of entities visible).
        {
            var data = BenchmarkDocumentFactory.Create(50_000, BenchmarkDocumentKind.Mixed);
            var index = new CadSpatialIndex();
            index.Rebuild(data.Document);
            var zoomedViewport = CreateFitViewport(data.Bounds, zoomMultiplier: 3.5);
            RunSceneBenchmarks("Mixed-50k-Zoomed3.5x", 50_000, data, index, zoomedViewport, layoutId: null, results);
        }

        Console.WriteLine();
        Console.WriteLine("==============================================================================================================");
        Console.WriteLine("Direct2dCad Skia Rendering Benchmark (1280x720 @ 1.5x HiDPI = 1920x1080 px, Release)");
        Console.WriteLine("==============================================================================================================");
        Console.WriteLine($"{"Scenario",-22} {"FrameType",-20} {"Mean ms",9} {"P95 ms",9} {"FPS",8} {"Alloc KB",10} {"Visible",8} {"Submits",8}");
        Console.WriteLine(new string('-', 110));
        foreach (var m in results)
        {
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{m.Scenario,-22} {m.FrameType,-20} {m.MeanMs,9:F3} {m.P95Ms,9:F3} {m.EstimatedFps,8:F1} {m.AllocKbPerFrame,10:F1} {m.LastVisibleEntities,8:N0} {m.LastSubmissions,8:N0}"));
        }
        Console.WriteLine("==============================================================================================================");

        if (!string.IsNullOrWhiteSpace(jsonOutputPath))
        {
            var full = Path.GetFullPath(jsonOutputPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(full, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Saved JSON metrics to: {full}");
        }
    }

    private static void RunSceneBenchmarks(
        string scenarioName,
        int entityCount,
        BenchmarkDocumentData data,
        CadSpatialIndex index,
        CadViewport baseViewport,
        Direct2dCad.Db.LayoutId? layoutId,
        List<ScenarioMetric> results)
    {
        using var surface = SKSurface.Create(new SKImageInfo(PixelWidth, PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Failed to create Skia benchmark surface.");

        var canvas = surface.Canvas;
        var transient = new CadTransientScene();
        var options = new CadRenderOptions
        {
            DrawGrid = true,
            DrawOrigin = true,
            IsAntialiasingEnabled = true,
            ActiveLayoutId = layoutId,
            EntityBoundsQueryInto = (ownerBlockId, worldBounds, target) => index.Query(ownerBlockId, worldBounds, target)
        };

        using var session = new SkiaCadRenderSession();
        session.SetSize(LogicalWidth, LogicalHeight, DpiScale);
        session.SetScene(data.Document, baseViewport);
        session.SetTransientScene(transient);
        session.SetRenderOptions(options);

        // Warmup path cache and JIT.
        for (var i = 0; i < 3; i++)
        {
            session.Render(baseSceneChanged: true);
            RenderHostFrame(canvas, session);
        }

        var fullIterations = entityCount >= 50_000 ? 12 : 25;
        var fastIterations = 30;

        // 1. Full base scene render (document changed).
        results.Add(Measure(scenarioName, entityCount, "FullBaseRender", fullIterations, session, _ =>
        {
            session.Render(baseSceneChanged: true);
            RenderHostFrame(canvas, session);
        }));

        // 2. Transient hover/preview frame (mouse moves, circle preview updates, base scene unchanged).
        var previewStyle = new CadTransientStyle(CadColor.FromRgb(0, 255, 64), 1.5, CadTransientLinePattern.Dash, null, true, 0.5);
        var center = data.Bounds.Center;
        results.Add(Measure(scenarioName, entityCount, "TransientHoverFrame", fastIterations, session, step =>
        {
            transient.Replace([
                new CadTransientCircle(center, 15.0 + step * 2.5, previewStyle),
                new CadTransientLine(center, new CadPointD(center.X + 15.0 + step * 2.5, center.Y + step), previewStyle)
            ]);
            session.Render(baseSceneChanged: false);
            RenderHostFrame(canvas, session);
        }));
        transient.Clear();

        // 3. Viewport pan interaction preview (right-drag pan).
        var savedZoom = baseViewport.Zoom;
        var savedOffset = baseViewport.Offset;
        session.Render(baseSceneChanged: true);
        RenderHostFrame(canvas, session);
        session.BeginViewportInteraction();
        results.Add(Measure(scenarioName, entityCount, "ViewportPanPreview", fastIterations, session, step =>
        {
            baseViewport.SetView(savedZoom, new CadPointD(savedOffset.X + step * 4.0, savedOffset.Y + step * 2.0));
            session.RenderViewportInteractionPreview();
            RenderHostFrame(canvas, session);
        }));
        baseViewport.SetView(savedZoom, savedOffset);
        session.EndViewportInteraction();
        RenderHostFrame(canvas, session);

        // 4. Viewport zoom interaction preview (mouse wheel zoom).
        session.BeginViewportInteraction();
        results.Add(Measure(scenarioName, entityCount, "ViewportZoomPreview", fastIterations, session, step =>
        {
            var z = savedZoom * (1.0 + (step - 10) * 0.02);
            baseViewport.SetView(z, savedOffset);
            session.RenderViewportInteractionPreview();
            RenderHostFrame(canvas, session);
        }));
        baseViewport.SetView(savedZoom, savedOffset);
        session.EndViewportInteraction();
    }

    private static void RenderHostFrame(SKCanvas canvas, SkiaCadRenderSession session)
    {
        canvas.Save();
        canvas.SetMatrix(SKMatrix.CreateScale((float)DpiScale, (float)DpiScale));
        session.RenderToCanvas(canvas, PixelWidth, PixelHeight, coordinateScale: 1.0, resolutionScale: DpiScale);
        canvas.Restore();
        canvas.Flush();
    }

    private static ScenarioMetric Measure(
        string scenario,
        int entityCount,
        string frameType,
        int iterations,
        SkiaCadRenderSession session,
        Action<int> step)
    {
        // Warm one step before measuring.
        step(0);

        var samples = new double[iterations];
        var allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            step(i + 1);
            samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        var allocBytes = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocStart);
        Array.Sort(samples);
        var mean = samples.Average();
        var p95 = samples[Math.Min(samples.Length - 1, (int)Math.Ceiling(samples.Length * 0.95) - 1)];
        var fps = mean > 1e-6 ? 1000.0 / mean : 0.0;
        var stats = session.RenderStatistics;

        return new ScenarioMetric(
            scenario,
            entityCount,
            frameType,
            mean,
            p95,
            fps,
            allocBytes / (double)iterations / 1024.0,
            stats.VisibleEntityCount,
            stats.EntitySubmissionCount);
    }

    private static CadViewport CreateFitViewport(CadRectD bounds, double zoomMultiplier)
    {
        var viewport = new CadViewport();
        viewport.SetSize(LogicalWidth, LogicalHeight);
        var scaleX = (LogicalWidth * 0.9) / Math.Max(1.0, bounds.Width);
        var scaleY = (LogicalHeight * 0.9) / Math.Max(1.0, bounds.Height);
        var zoom = Math.Min(scaleX, scaleY) * zoomMultiplier;
        var center = bounds.Center;
        var offset = new CadPointD(
            LogicalWidth * 0.5 - center.X * zoom,
            LogicalHeight * 0.5 + center.Y * zoom);
        viewport.SetView(zoom, offset);
        return viewport;
    }
}
