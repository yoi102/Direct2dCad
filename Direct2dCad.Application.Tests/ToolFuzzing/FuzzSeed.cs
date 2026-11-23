using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Cad;
using Direct2dCad.IO;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>One seeded document: its saved template and how a reset reopens it.</summary>
internal sealed record FuzzTemplate(string Name, string TemplatePath, string? WorkingFileName, Action<CadToolDocumentSession>? PrepareSession);

/// <summary>
/// Builds the realistic drawings the fuzzer starts from, once per test run. They are created through
/// the tools themselves (every entity type, layers, styles, blocks, layouts and grid presets) and saved
/// as templates in a temporary sandbox, so resetting a workspace is a cheap file load.
/// </summary>
internal sealed class FuzzSeed : IDisposable
{
    private static readonly Lazy<FuzzSeed> SharedSeed = new(() => Create());

    public static FuzzSeed Shared => SharedSeed.Value;

    private FuzzSeed(string sandboxRoot)
    {
        SandboxRoot = sandboxRoot;
        TemplateDirectory = Directory.CreateDirectory(Path.Combine(sandboxRoot, "templates")).FullName;
        SeedWorkDirectory = Path.Combine(sandboxRoot, "seed-work");
    }

    public string SandboxRoot { get; }
    public string TemplateDirectory { get; }
    /// <summary>Only used while the templates are built (the image import reads a file there).</summary>
    public string SeedWorkDirectory { get; }
    public List<FuzzTemplate> Templates { get; } = [];

    /// <summary>Files copied into the work directory on every reset, for the file tools to find.</summary>
    public static readonly string[] WorkFiles = ["alpha.d2cad", "gamma.d2cad", "existing.d2cad", "existing.dxf", "broken.dxf", "image.png", "recovery.d2cad", "notes.txt"];

    private int _workDirectories;

    /// <summary>
    /// A fresh work directory for one workspace. Test classes run in parallel, so each workspace needs
    /// its own: one resetting a shared directory would delete files another is using.
    /// </summary>
    public string CreateWorkDirectory() =>
        Path.Combine(SandboxRoot, $"work-{Interlocked.Increment(ref _workDirectories)}");

    /// <summary>
    /// Restores a work directory to the seeded files. Most calls write no file, so the copy is skipped
    /// while the directory still matches the listing taken after the last copy.
    /// </summary>
    public string RecreateWorkDirectory(string directory, string? pristine)
    {
        if (pristine is not null && Listing(directory) == pristine) return pristine;
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        foreach (var file in WorkFiles)
            File.Copy(Path.Combine(TemplateDirectory, file), Path.Combine(directory, file));
        return Listing(directory);
    }

    private static string Listing(string directory) => !Directory.Exists(directory) ? "" : string.Join("\n",
        new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories)
            .OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(file => $"{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}"));

    public void Dispose()
    {
        try { Directory.Delete(SandboxRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static FuzzSeed Create()
    {
        var root = Directory.CreateTempSubdirectory("d2cad-tool-fuzz-").FullName;
        var seed = new FuzzSeed(root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => seed.Dispose();
        seed.Build();
        return seed;
    }

    private void Build()
    {
        File.WriteAllText(Path.Combine(TemplateDirectory, "notes.txt"), "not a drawing");
        File.WriteAllText(Path.Combine(TemplateDirectory, "broken.dxf"), "0\nSECTION\nbroken");
        File.WriteAllBytes(Path.Combine(TemplateDirectory, "image.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        // Seeding needs files in the work directory too (the image import reads one).
        Directory.CreateDirectory(SeedWorkDirectory);
        File.Copy(Path.Combine(TemplateDirectory, "image.png"), Path.Combine(SeedWorkDirectory, "image.png"), overwrite: true);

        using var workspace = new SeedWorkspace();
        var executor = new CadWorkspaceToolExecutor(workspace, new SeedImages(SeedWorkDirectory));
        var alpha = workspace.Create("Alpha");
        SeedAlpha(executor, alpha.DocumentId);
        var beta = workspace.Create("Beta");
        SeedBeta(executor, beta.DocumentId);
        var gamma = workspace.Create("Gamma");
        Run(executor, "add_rectangle", new { document_id = gamma.DocumentId, min_x = -20, min_y = -10, max_x = 20, max_y = 10 });

        var storage = new CadDocumentStorage();
        string Save(SeedDocument document, string file)
        {
            var path = Path.Combine(TemplateDirectory, file);
            storage.Save(document.Session.CadEditor.Document, path);
            return path;
        }
        var alphaPath = Save(alpha, "alpha-template.d2cad");
        var betaPath = Save(beta, "beta-template.d2cad");
        var gammaPath = Save(gamma, "gamma-template.d2cad");
        File.Copy(alphaPath, Path.Combine(TemplateDirectory, "alpha.d2cad"));
        File.Copy(gammaPath, Path.Combine(TemplateDirectory, "gamma.d2cad"));
        File.Copy(betaPath, Path.Combine(TemplateDirectory, "existing.d2cad"));
        File.Copy(gammaPath, Path.Combine(TemplateDirectory, "recovery.d2cad"));
        new Direct2dCad.IO.Dxf.CadDxfStorage().ExportAsync(gamma.Session.CadEditor.Document,
            Path.Combine(TemplateDirectory, "existing.dxf"), true, null, CancellationToken.None).GetAwaiter().GetResult();

        var betaLayout = beta.Session.CadEditor.Document.Layouts.Values.First(layout => layout.Name == "Plot").Id;
        Templates.Add(new("Alpha", alphaPath, "alpha.d2cad", null));
        // Beta starts in paper space, so active-space rules are exercised as well as model space.
        Templates.Add(new("Beta", betaPath, null, session => session.ActivateLayout(betaLayout)));
        Templates.Add(new("Gamma", gammaPath, "gamma.d2cad", null));
    }

    private void SeedAlpha(CadWorkspaceToolExecutor executor, string id)
    {
        Run(executor, "create_layer", new { document_id = id, name = "Walls", color = "#C04040", line_weight = 0.5 });
        Run(executor, "create_layer", new { document_id = id, name = "Hidden" });
        Run(executor, "create_layer", new { document_id = id, name = "Locked" });
        Run(executor, "create_layer", new { document_id = id, name = "Frozen" });
        Run(executor, "create_layer", new { document_id = id, name = "Notes Ünïcødé" });
        Run(executor, "create_line_type", new { document_id = id, name = "Dashed", dash_pattern = new[] { 5.0, -2.0 } });
        Run(executor, "create_graphic_style", new { document_id = id, name = "Thin", color = "#000000", line_weight = 0.1 });
        Run(executor, "create_graphic_style", new { document_id = id, name = "Bold", color = "#203080", line_weight = 1.0 });
        Run(executor, "create_text_style", new { document_id = id, name = "Notes", font_family = "Arial", text_height = 3.5 });
        Run(executor, "create_hatch_pattern", new
        {
            document_id = id, name = "Grid",
            lines = new object[]
            {
                new { angle_degrees = 0, origin = new { x = 0, y = 0 }, offset = new { x = 0, y = 5 } },
                new { angle_degrees = 90, origin = new { x = 0, y = 0 }, offset = new { x = 0, y = 5 }, dash_pattern = new[] { 3.0, -1.0 } }
            }
        });
        Run(executor, "create_fill_style", new { document_id = id, name = "Red fill", mode = "solid", color = "#FF0000" });
        Run(executor, "create_fill_style", new { document_id = id, name = "Grid fill", mode = "hatch", color = "#404040", pattern = "Grid" });
        Run(executor, "create_fill_style", new
        {
            document_id = id, name = "Fade", mode = "gradient",
            stops = new[] { new { offset = 0.0, color = "#000000" }, new { offset = 1.0, color = "#FFFFFF" } }
        });

        Run(executor, "add_line", new { document_id = id, x1 = 0, y1 = 0, x2 = 100, y2 = 0, layer = "Walls", name = "Base line" });
        Run(executor, "add_line", new { document_id = id, x1 = 0, y1 = 0, x2 = 0, y2 = 80, name = "Side line" });
        var hub = Created(Run(executor, "add_circle", new { document_id = id, center_x = 50, center_y = 50, radius = 10, name = "Hub", fill = new { mode = "solid", color = "#80FF8000" } }));
        Run(executor, "add_arc", new { document_id = id, center_x = 120, center_y = 20, radius = 15, start_angle_degrees = 0, sweep_angle_degrees = 120 });
        Run(executor, "add_ellipse", new { document_id = id, center_x = -50, center_y = 30, radius_x = 20, radius_y = 8 });
        Run(executor, "add_ellipse_arc", new { document_id = id, center_x = -50, center_y = -30, radius_x = 12, radius_y = 6, start_angle_degrees = 10, sweep_angle_degrees = 200 });
        Run(executor, "add_rectangle", new { document_id = id, min_x = 10, min_y = -40, max_x = 40, max_y = -20, graphic_style = "Bold", fill = new { mode = "style", style = "Grid fill" } });
        Run(executor, "add_polygon", new { document_id = id, points = new[] { new { x = 60, y = -40 }, new { x = 80, y = -40 }, new { x = 70, y = -25 } } });
        Run(executor, "add_polyline", new { document_id = id, points = new[] { new { x = 0, y = 100 }, new { x = 20, y = 110 }, new { x = 40, y = 100 } }, stroke_style = new { start_cap = "round" } });
        Run(executor, "add_polyline", new { document_id = id, closed = true, points = new[] { new { x = 100, y = 100 }, new { x = 130, y = 100 }, new { x = 130, y = 130 }, new { x = 100, y = 130 } }, fill = new { mode = "gradient", stops = new[] { new { offset = 0.0, color = "red" }, new { offset = 1.0, color = "blue" } } } });
        Run(executor, "add_spline", new { document_id = id, fit_points = new[] { new { x = -100, y = 0 }, new { x = -80, y = 20 }, new { x = -60, y = 0 }, new { x = -40, y = 15 } } });
        Run(executor, "add_spline", new { document_id = id, closed = true, fit_points = new[] { new { x = -100, y = 60 }, new { x = -80, y = 80 }, new { x = -60, y = 60 } } });
        Run(executor, "add_composite_path", new
        {
            document_id = id, start = new { x = 150, y = 0 }, closed = false,
            segments = new object[]
            {
                new { type = "line", end = new { x = 170, y = 0 } },
                new { type = "arc", center = new { x = 170, y = 10 }, sweep_angle_degrees = 180 },
                new { type = "line", end = new { x = 150, y = 20 } }
            }
        });
        Run(executor, "add_text", new { document_id = id, text = "Fuzz note", x = 0, y = -60, height = 4, text_style = "Notes", layer = "Notes Ünïcødé" });
        Run(executor, "add_shape_text", new { document_id = id, text = "SHAPE", x = 0, y = -70, height = 5 });
        Run(executor, "insert_image_from_file", new { document_id = id, file_path = "image.png", bounds = new { min_x = 200, min_y = 0, max_x = 220, max_y = 20 } });
        Run(executor, "add_ole_object", new { document_id = id, ole_base64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }), bounds = new { min_x = 230, min_y = 0, max_x = 250, max_y = 15 } });
        Run(executor, "add_dimension", new { document_id = id, kind = "LinearX", anchors = new[] { new { x = 0, y = 0 }, new { x = 100, y = 0 } }, x = 50, y = -10 });
        Run(executor, "add_dimension", new { document_id = id, kind = "Radius", source_entity_id = hub, x = 65, y = 55 });

        // Two overlapping circles become one Region.
        var first = Created(Run(executor, "add_circle", new { document_id = id, center_x = 300, center_y = 0, radius = 10 }));
        var second = Created(Run(executor, "add_circle", new { document_id = id, center_x = 310, center_y = 0, radius = 10 }));
        Run(executor, "boolean_regions", new { document_id = id, operation = "union", entity_ids = new[] { first, second } });

        // A block from two fresh lines, plus a second reference to it.
        var boltA = Created(Run(executor, "add_line", new { document_id = id, x1 = 400, y1 = 0, x2 = 410, y2 = 0 }));
        var boltB = Created(Run(executor, "add_line", new { document_id = id, x1 = 405, y1 = -5, x2 = 405, y2 = 5 }));
        Run(executor, "create_block", new { document_id = id, entity_ids = new[] { boltA, boltB }, name = "Bolt", base_x = 405, base_y = 0, reference_name = "Bolt ref" });
        Run(executor, "insert_block", new { document_id = id, block = "Bolt", x = 450, y = 0, rotation_degrees = 45, scale_x = 2, scale_y = 2 });
        var spareA = Created(Run(executor, "add_circle", new { document_id = id, center_x = 500, center_y = 0, radius = 3 }));
        Run(executor, "create_block", new { document_id = id, entity_ids = new[] { spareA }, name = "Washer", base_x = 500, base_y = 0 });

        var layout = Run(executor, "create_layout", new { document_id = id, name = "Sheet 1", width = 297, height = 210 });
        var layoutId = layout.GetProperty("result").GetProperty("result").GetProperty("layout_id").GetInt64();
        Run(executor, "add_layout_viewport", new { document_id = id, layout_id = layoutId, x = 10, y = 10, width = 150, height = 100, model_center_x = 50, model_center_y = 0, scale = 0.5 });
        Run(executor, "manage_grid_presets", new { document_id = id, operation = "create", name = "Fine grid", spacing_x_millimeters = 2.5, spacing_y_millimeters = 2.5 });

        // Entities on hidden, locked and frozen layers, and one locked entity, then lock the layers.
        Run(executor, "add_line", new { document_id = id, x1 = 0, y1 = 200, x2 = 50, y2 = 200, layer = "Hidden", name = "Hidden line" });
        Run(executor, "add_line", new { document_id = id, x1 = 0, y1 = 210, x2 = 50, y2 = 210, layer = "Locked", name = "Locked layer line" });
        Run(executor, "add_line", new { document_id = id, x1 = 0, y1 = 220, x2 = 50, y2 = 220, layer = "Frozen", name = "Frozen line" });
        Run(executor, "add_circle", new { document_id = id, center_x = 80, center_y = 210, radius = 5, name = "Locked circle", locked = true });
        Run(executor, "set_layer_properties", new { document_id = id, layer = "Hidden", visible = false });
        Run(executor, "set_layer_properties", new { document_id = id, layer = "Locked", locked = true });
        Run(executor, "set_layer_properties", new { document_id = id, layer = "Frozen", frozen = true });
    }

    private void SeedBeta(CadWorkspaceToolExecutor executor, string id)
    {
        Run(executor, "create_layer", new { document_id = id, name = "Walls", color = "blue" });
        Run(executor, "add_line", new { document_id = id, x1 = -10, y1 = -10, x2 = 10, y2 = 10, layer = "Walls" });
        Run(executor, "add_circle", new { document_id = id, center_x = 0, center_y = 0, radius = 25 });
        Run(executor, "add_text", new { document_id = id, text = "Beta", x = 5, y = 5, height = 2.5 });
        var layout = Run(executor, "create_layout", new { document_id = id, name = "Plot" });
        var layoutId = layout.GetProperty("result").GetProperty("result").GetProperty("layout_id").GetInt64();
        Run(executor, "add_layout_viewport", new { document_id = id, layout_id = layoutId, x = 20, y = 20, width = 100, height = 80, model_center_x = 0, model_center_y = 0, scale = 1 });
        Run(executor, "activate_space", new { document_id = id, space = "paper", layout_id = layoutId });
        Run(executor, "add_rectangle", new { document_id = id, min_x = 5, min_y = 5, max_x = 292, max_y = 205, name = "Title frame" });
        Run(executor, "activate_space", new { document_id = id, space = "model" });
    }

    private long FindEntity(CadWorkspaceToolExecutor executor, string documentId, string name)
    {
        var page = Run(executor, "list_entities", new { document_id = documentId, limit = 500 });
        foreach (var entity in page.GetProperty("result").GetProperty("entities").EnumerateArray())
            if (entity.TryGetProperty("name", out var value) && value.GetString() == name)
                return entity.GetProperty("id").GetInt64();
        throw new InvalidOperationException($"Seed entity not found: {name}");
    }

    private static long Created(JsonElement result)
    {
        var body = result.GetProperty("result");
        if (body.TryGetProperty("created_entity_id", out var id)) return id.GetInt64();
        return body.GetProperty("result").GetProperty("created_entity_id").GetInt64();
    }

    private JsonElement Run(CadWorkspaceToolExecutor executor, string tool, object arguments)
    {
        var json = CadJson.Serialize(arguments);
        // Seed paths are relative to the work directory for readability; tools need absolute ones.
        json = json.Replace("\"image.png\"", JsonSerializer.Serialize(Path.Combine(SeedWorkDirectory, "image.png")), StringComparison.Ordinal);
        var text = executor.ExecuteAsync(new(Guid.NewGuid().ToString("N"), tool, json), CancellationToken.None).GetAwaiter().GetResult();
        using var document = JsonDocument.Parse(text);
        if (!document.RootElement.GetProperty("success").GetBoolean())
            throw new InvalidOperationException($"Seeding {tool} failed: {text}");
        return document.RootElement.Clone();
    }


    private sealed class SeedImages(string workDirectory) : Direct2dCad.Application.Platform.IImageImportService
    {
        public Direct2dCad.Application.Platform.CadImageImportData LoadFromFile(string filePath) =>
            new(2, 2, 8, [.. Enumerable.Range(0, 16).Select(value => (byte)(value * 16))], "image/png", Path.GetFileName(filePath));
        public Direct2dCad.Application.Platform.CadImageImportData? LoadFromClipboard() => null;
        public string CreatePngDataUrl(Direct2dCad.Application.Platform.CadImageImportData image) => "";
        public string WorkDirectory => workDirectory;
    }

    private sealed record SeedDocument(string DocumentId, CadToolDocumentSession Session) : ICadWorkspaceDocument
    {
        ICadToolDocumentSession ICadWorkspaceDocument.Session => Session;
        public void Load(CadDocument document, string filePath) => throw new NotSupportedException();
        public Task<T> RunAsync<T>(string message, Func<CancellationToken, Task<T>> operation, CancellationToken token = default) => operation(token);
    }

    /// <summary>A minimal workspace used only while the templates are built.</summary>
    private sealed class SeedWorkspace : ICadToolWorkspace, IDisposable
    {
        private readonly List<(SeedDocument Document, string Name)> _documents = [];
        private string? _active;
        public SeedDocument Create(string name)
        {
            var document = new SeedDocument($"seed-{_documents.Count + 1}", new CadToolDocumentSession(CadDocument.Create(name)));
            _documents.Add((document, name));
            _active = document.DocumentId;
            return document;
        }
        public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments() => _documents.Select(item => new CadToolWorkspaceDocument(
            item.Document.DocumentId, item.Document.Session.CadEditor.Document.Id.Value, item.Name, "", false,
            item.Document.DocumentId == _active, item.Document)).ToArray();
        public CadToolWorkspaceDocument? GetActiveDocument() => GetDocuments().FirstOrDefault(document => document.IsActive);
        public CadToolWorkspaceDocument GetRequiredDocument(string documentId) => GetDocuments().Single(document => document.DocumentId == documentId);
        public CadToolWorkspaceDocument CreateDocument(string? name) => throw new NotSupportedException();
        public Task<CadToolWorkspaceDocument> OpenDocumentAsync(string filePath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public bool ActivateDocument(string documentId) => throw new NotSupportedException();
        public bool RenameDocument(string documentId, string name) => throw new NotSupportedException();
        public Task<bool> SaveDocumentAsync(string documentId, string? filePath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> CloseDocumentAsync(string documentId) => throw new NotSupportedException();
        public void Dispose() { foreach (var item in _documents) item.Document.Session.Dispose(); }
    }
}
