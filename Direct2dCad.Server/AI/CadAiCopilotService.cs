using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.AI;

/// <summary>
/// Commercial SaaS AI CAD engine powering:
/// 1) Multi-round OpenAI-compatible Tool Calling (Gemini, OpenAI, DeepSeek, Qwen, Ollama, LM Studio) with Vision-to-CAD support,
/// 2) Zero-key Built-in Parametric Engineering Assistant (flanges, mounting plates, bolt patterns, arrays, BOM Q&amp;A),
/// 3) Deterministic DRC Design Audit (pinpointed review issues + auto-fix suggestions),
/// 4) Engineering BOM &amp; Quantity Take-Off (per-layer lengths, areas, circular hole schedules, CSV/Markdown exports).
/// </summary>
public sealed partial class CadAiCopilotService(
    IOptions<CloudServerOptions> options,
    ILogger<CadAiCopilotService> logger)
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    public static (string Endpoint, string Model, bool Vision) GetProviderPreset(string provider) =>
        (provider ?? "builtin").Trim().ToLowerInvariant() switch
        {
            "gemini" => ("https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash", true),
            "openai" => ("https://api.openai.com/v1", "gpt-4o-mini", true),
            "deepseek" => ("https://api.deepseek.com/v1", "deepseek-chat", false),
            "qwen" => ("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", true),
            "ollama" => ("http://127.0.0.1:11434/v1", "qwen2.5-coder:7b", false),
            "lmstudio" => ("http://127.0.0.1:1234/v1", "local-model", false),
            _ => ("", "Direct2dCad-Parametric-v1", false)
        };

    public async Task<WorkspaceAiSettingsDto> GetSettingsAsync(
        CadCloudDbContext db,
        CloudWorkspaceEntity workspace,
        CancellationToken ct)
    {
        var cfg = await db.WorkspaceAiConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.WorkspaceId == workspace.Id, ct);
        var opts = options.Value;
        var provider = string.IsNullOrWhiteSpace(cfg?.Provider) ? opts.DefaultAiProvider : cfg.Provider;
        var preset = GetProviderPreset(provider);
        var endpoint = !string.IsNullOrWhiteSpace(cfg?.Endpoint)
            ? cfg.Endpoint
            : (!string.IsNullOrWhiteSpace(opts.DefaultAiEndpoint) ? opts.DefaultAiEndpoint! : preset.Endpoint);
        var model = !string.IsNullOrWhiteSpace(cfg?.Model)
            ? cfg.Model
            : (!string.IsNullOrWhiteSpace(opts.DefaultAiModel) ? opts.DefaultAiModel! : preset.Model);
        var apiKey = !string.IsNullOrWhiteSpace(cfg?.ApiKey) ? cfg.ApiKey : opts.DefaultAiApiKey;

        var dailyUsed = await CountTodayUsageAsync(db, workspace.Id, ct);
        var dailyLimit = opts.GetDailyAiLimitForPlan(workspace.PlanTier);

        return new WorkspaceAiSettingsDto(
            provider,
            endpoint,
            model,
            !string.IsNullOrWhiteSpace(apiKey),
            MaskKey(apiKey),
            dailyUsed,
            dailyLimit,
            preset.Vision);
    }

    public async Task<(CadAiChatResponse? Response, string? ErrorCode, string? ErrorMessage, int ErrorStatus)> ChatAsync(
        CadCloudDbContext db,
        CloudWorkspaceEntity workspace,
        Guid userId,
        Guid drawingId,
        bool canEdit,
        CadAiChatRequest request,
        CancellationToken ct)
    {
        var opts = options.Value;
        var dailyUsed = await CountTodayUsageAsync(db, workspace.Id, ct);
        var dailyLimit = opts.GetDailyAiLimitForPlan(workspace.PlanTier);
        if (dailyUsed >= dailyLimit)
        {
            return (null, "ai_quota_exceeded", $"Daily AI quota ({dailyLimit} requests/day on {workspace.PlanTier} plan) reached. Upgrade your plan or wait until tomorrow UTC.", StatusCodes.Status402PaymentRequired);
        }

        var cfg = await db.WorkspaceAiConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.WorkspaceId == workspace.Id, ct);
        var provider = (cfg?.Provider ?? opts.DefaultAiProvider ?? "builtin").Trim().ToLowerInvariant();
        var preset = GetProviderPreset(provider);
        var endpoint = !string.IsNullOrWhiteSpace(cfg?.Endpoint)
            ? cfg.Endpoint
            : (!string.IsNullOrWhiteSpace(opts.DefaultAiEndpoint) ? opts.DefaultAiEndpoint! : preset.Endpoint);
        var model = !string.IsNullOrWhiteSpace(cfg?.Model)
            ? cfg.Model
            : (!string.IsNullOrWhiteSpace(opts.DefaultAiModel) ? opts.DefaultAiModel! : preset.Model);
        var apiKey = !string.IsNullOrWhiteSpace(cfg?.ApiKey) ? cfg.ApiKey : opts.DefaultAiApiKey;

        var sandbox = new AiSceneSandbox(request.Layers, request.Entities, request.SelectedEntityIds ?? [], canEdit);
        string reply;
        string providerUsed;
        string modelUsed;

        var useExternalLlm = provider != "builtin" &&
                             !string.IsNullOrWhiteSpace(endpoint) &&
                             (provider is "ollama" or "lmstudio" || !string.IsNullOrWhiteSpace(apiKey));

        if (useExternalLlm)
        {
            try
            {
                reply = await RunExternalOpenAiToolLoopAsync(endpoint, model, apiKey, request, sandbox, ct);
                providerUsed = provider;
                modelUsed = model;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "External AI provider '{Provider}' failed; falling back to built-in CAD parametric engine.", provider);
                reply = RunBuiltInParametricAssistant(request, sandbox) +
                        $"\n\n(Note: External provider `{provider}` was unreachable: {ex.Message}; executed with built-in CAD engine.)";
                providerUsed = "builtin-fallback";
                modelUsed = "Direct2dCad-Parametric-v1";
            }
        }
        else
        {
            reply = RunBuiltInParametricAssistant(request, sandbox);
            providerUsed = "builtin";
            modelUsed = "Direct2dCad-Parametric-v1";
        }

        db.AiUsageLogs.Add(new AiUsageLogEntity
        {
            WorkspaceId = workspace.Id,
            UserId = userId,
            DrawingId = drawingId,
            Provider = providerUsed,
            Model = modelUsed,
            Operation = !string.IsNullOrWhiteSpace(request.SketchImageDataUrl) ? "vision" : "chat",
            ToolCallCount = sandbox.Receipts.Count,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);

        var resp = new CadAiChatResponse(
            reply,
            providerUsed,
            modelUsed,
            sandbox.Receipts,
            sandbox.AddedLayers,
            sandbox.AddedEntities,
            sandbox.UpdatedEntities,
            sandbox.DeletedIds.ToList(),
            dailyUsed + 1,
            dailyLimit);
        return (resp, null, null, StatusCodes.Status200OK);
    }

    public CadAuditResponse RunAudit(CadAuditRequest request)
    {
        var issues = new List<CadAuditIssueDto>();
        var entities = request.Entities ?? [];
        var layers = request.Layers ?? [];
        var idx = 0;

        // 1. Micro / degenerate line segments (< 0.5mm)
        foreach (var e in entities)
        {
            if (e.Kind == "line" && e.X1 is { } x1 && e.Y1 is { } y1 && e.X2 is { } x2 && e.Y2 is { } y2)
            {
                var len = double.Hypot(x2 - x1, y2 - y1);
                if (len < 0.5)
                {
                    issues.Add(new CadAuditIssueDto(
                        $"drc-{++idx}", "MICRO_SEGMENT", "warning",
                        "Degenerate / Micro Segment",
                        $"Line #{Math.Abs(e.Id)} has length {len:F3} mm (< 0.5 mm) and may cause CNC/export glitches.",
                        (x1 + x2) * 0.5, (y1 + y2) * 0.5, [e.Id], AutoFixable: true));
                }
            }
            if (e.Kind == "text" && (e.TextHeight ?? 10) < 2.0)
            {
                issues.Add(new CadAuditIssueDto(
                    $"drc-{++idx}", "SMALL_TEXT", "info",
                    "Small Annotation Text",
                    $"Text '{e.Text}' height {(e.TextHeight ?? 0):F1} mm may be unreadable when plotted.",
                    e.X, e.Y, [e.Id], AutoFixable: false));
            }
            if (e.Kind == "polyline" && e.Closed != true && e.Points is { Count: >= 3 } pts)
            {
                var gap = double.Hypot(pts[0].X - pts[^1].X, pts[0].Y - pts[^1].Y);
                if (gap > 0.01 && gap < 3.0)
                {
                    issues.Add(new CadAuditIssueDto(
                        $"drc-{++idx}", "NEAR_CLOSED_POLYLINE", "warning",
                        "Nearly-Closed Contour Gap",
                        $"Polyline #{Math.Abs(e.Id)} has an unclosed gap of {gap:F2} mm; close it for clean hatching/CAM.",
                        pts[0].X, pts[0].Y, [e.Id], AutoFixable: true));
                }
            }
        }

        // 2. Coincident duplicate lines or circles
        var seenLines = new List<(CadSceneEntityDto Ent, double X1, double Y1, double X2, double Y2)>();
        var seenCircles = new List<(CadSceneEntityDto Ent, double Cx, double Cy, double R)>();
        foreach (var e in entities)
        {
            if (e.Kind == "line" && e.X1 is { } x1 && e.Y1 is { } y1 && e.X2 is { } x2 && e.Y2 is { } y2)
            {
                var dup = seenLines.FirstOrDefault(s =>
                    (double.Hypot(s.X1 - x1, s.Y1 - y1) < 0.05 && double.Hypot(s.X2 - x2, s.Y2 - y2) < 0.05) ||
                    (double.Hypot(s.X1 - x2, s.Y1 - y2) < 0.05 && double.Hypot(s.X2 - x1, s.Y2 - y1) < 0.05));
                if (dup.Ent is not null)
                {
                    issues.Add(new CadAuditIssueDto(
                        $"drc-{++idx}", "DUPLICATE_GEOMETRY", "warning",
                        "Overlapping Duplicate Line",
                        $"Line #{Math.Abs(e.Id)} completely overlaps Line #{Math.Abs(dup.Ent.Id)}.",
                        (x1 + x2) * 0.5, (y1 + y2) * 0.5, [e.Id], AutoFixable: true));
                }
                else
                {
                    seenLines.Add((e, x1, y1, x2, y2));
                }
            }
            else if (e.Kind == "circle" && e.Cx is { } cx && e.Cy is { } cy && e.Radius is { } r)
            {
                var dup = seenCircles.FirstOrDefault(s => double.Hypot(s.Cx - cx, s.Cy - cy) < 0.05 && Math.Abs(s.R - r) < 0.05);
                if (dup.Ent is not null)
                {
                    issues.Add(new CadAuditIssueDto(
                        $"drc-{++idx}", "DUPLICATE_GEOMETRY", "warning",
                        "Overlapping Duplicate Circle",
                        $"Circle #{Math.Abs(e.Id)} (Ø{r * 2:F1}) duplicates Circle #{Math.Abs(dup.Ent.Id)}.",
                        cx, cy, [e.Id], AutoFixable: true));
                }
                else
                {
                    seenCircles.Add((e, cx, cy, r));
                }
            }
        }

        // 3. Missing dimensions & single-layer best-practice hints
        if (entities.Count >= 3 && !entities.Any(e => e.Kind == "dimension"))
        {
            issues.Add(new CadAuditIssueDto(
                $"drc-{++idx}", "NO_DIMENSIONS", "info",
                "Missing Dimension Annotations",
                "Drawing contains geometry without any dimension annotations.",
                null, null, [], AutoFixable: false));
        }

        if (entities.Count >= 6 && layers.Count <= 1)
        {
            issues.Add(new CadAuditIssueDto(
                $"drc-{++idx}", "SINGLE_LAYER_DRAWING", "info",
                "Single-Layer Organization",
                "All entities reside on one layer. Consider separating geometry, centerlines, and dimensions.",
                null, null, [], AutoFixable: false));
        }

        var penalty = issues.Sum(i => i.Severity == "error" ? 20 : i.Severity == "warning" ? 12 : 5);
        var score = Math.Clamp(100 - penalty, 10, 100);
        var summary = issues.Count == 0
            ? $"Design audit passed cleanly ({entities.Count} entities checked, score 100/100)."
            : $"Found {issues.Count} review item(s) across {entities.Count} entities (Quality Score: {score}/100).";

        return new CadAuditResponse(score, issues.Count, issues, summary);
    }

    public CadBomResponse ComputeBom(CadAuditRequest request)
    {
        var entities = request.Entities ?? [];
        var layerNames = (request.Layers ?? []).ToDictionary(l => l.Id, l => l.Name);

        var layerTotals = new Dictionary<string, (int Count, double Length, double Area)>(StringComparer.OrdinalIgnoreCase);
        var holeGroups = new Dictionary<(double Dia, string Layer), int>();

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        void Include(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y)) return;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }

        double grandLength = 0;
        double grandArea = 0;

        foreach (var e in entities)
        {
            var lname = layerNames.GetValueOrDefault(e.LayerId, $"Layer-{e.LayerId}");
            var len = 0.0;
            var area = 0.0;

            switch (e.Kind)
            {
                case "line":
                    if (e.X1 is { } x1 && e.Y1 is { } y1 && e.X2 is { } x2 && e.Y2 is { } y2)
                    {
                        len = double.Hypot(x2 - x1, y2 - y1);
                        Include(x1, y1);
                        Include(x2, y2);
                    }
                    break;
                case "circle":
                    if (e.Cx is { } cx && e.Cy is { } cy && e.Radius is { } r)
                    {
                        len = 2 * Math.PI * r;
                        area = Math.PI * r * r;
                        Include(cx - r, cy - r);
                        Include(cx + r, cy + r);
                        var diaKey = (Math.Round(r * 2, 1), lname);
                        holeGroups[diaKey] = holeGroups.GetValueOrDefault(diaKey) + 1;
                    }
                    break;
                case "arc":
                    if (e.Cx is { } acx && e.Cy is { } acy && e.Radius is { } ar && e.SweepAngle is { } sw)
                    {
                        len = Math.Abs(sw) * ar;
                        Include(acx - ar, acy - ar);
                        Include(acx + ar, acy + ar);
                    }
                    break;
                case "rectangle":
                    if (e.X is { } rx && e.Y is { } ry && e.Width is { } rw && e.Height is { } rh)
                    {
                        len = 2 * (Math.Abs(rw) + Math.Abs(rh));
                        area = Math.Abs(rw * rh);
                        Include(rx, ry);
                        Include(rx + rw, ry + rh);
                    }
                    break;
                case "ellipse":
                    if (e.Cx is { } ecx && e.Cy is { } ecy && e.RadiusX is { } erx && e.RadiusY is { } ery)
                    {
                        var h = Math.Pow(erx - ery, 2) / Math.Pow(erx + ery, 2);
                        len = Math.PI * (erx + ery) * (1 + 3 * h / (10 + Math.Sqrt(4 - 3 * h)));
                        area = Math.PI * erx * ery;
                        Include(ecx - erx, ecy - ery);
                        Include(ecx + erx, ecy + ery);
                    }
                    break;
                case "polyline":
                case "spline":
                case "curve":
                    if (e.Points is { Count: >= 2 } pts)
                    {
                        for (var i = 0; i < pts.Count; i++)
                        {
                            Include(pts[i].X, pts[i].Y);
                            if (i + 1 < pts.Count)
                                len += double.Hypot(pts[i + 1].X - pts[i].X, pts[i + 1].Y - pts[i].Y);
                        }
                        if (e.Closed == true && pts.Count >= 3)
                        {
                            len += double.Hypot(pts[0].X - pts[^1].X, pts[0].Y - pts[^1].Y);
                            double shoelace = 0;
                            for (var i = 0; i < pts.Count; i++)
                            {
                                var next = pts[(i + 1) % pts.Count];
                                shoelace += pts[i].X * next.Y - next.X * pts[i].Y;
                            }
                            area = Math.Abs(shoelace) * 0.5;
                        }
                    }
                    break;
            }

            grandLength += len;
            grandArea += area;
            var prev = layerTotals.GetValueOrDefault(lname);
            layerTotals[lname] = (prev.Count + 1, prev.Length + len, prev.Area + area);
        }

        var envW = double.IsFinite(minX) ? Math.Round(maxX - minX, 2) : 0;
        var envH = double.IsFinite(minY) ? Math.Round(maxY - minY, 2) : 0;

        var byLayer = layerTotals
            .OrderByDescending(kv => kv.Value.Count)
            .Select(kv => new CadBomLayerRowDto(kv.Key, kv.Value.Count, Math.Round(kv.Value.Length, 2), Math.Round(kv.Value.Area, 2)))
            .ToList();

        var holeSchedule = holeGroups
            .OrderBy(kv => kv.Key.Dia)
            .Select(kv => new CadBomHoleGroupDto(kv.Key.Dia, kv.Value, kv.Key.Layer))
            .ToList();

        var csv = new StringBuilder();
        csv.AppendLine("Layer,Entities,TotalLength_mm,TotalArea_mm2");
        foreach (var row in byLayer)
            csv.AppendLine(CultureInfo.InvariantCulture, $"\"{row.LayerName}\",{row.EntityCount},{row.TotalLength:F2},{row.TotalArea:F2}");
        if (holeSchedule.Count > 0)
        {
            csv.AppendLine();
            csv.AppendLine("HoleDiameter_mm,Count,Layer");
            foreach (var h in holeSchedule)
                csv.AppendLine(CultureInfo.InvariantCulture, $"{h.Diameter:F1},{h.Count},\"{h.LayerName}\"");
        }

        var md = new StringBuilder();
        md.AppendLine("## CAD Quantity Take-Off (BOM)");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Entities**: {entities.Count} | **Envelope**: {envW:F1} × {envH:F1} mm | **Total Length**: {grandLength:F1} mm | **Total Area**: {grandArea:F1} mm²");
        md.AppendLine();
        md.AppendLine("| Layer | Count | Length (mm) | Area (mm²) |");
        md.AppendLine("| --- | ---: | ---: | ---: |");
        foreach (var row in byLayer)
            md.AppendLine(CultureInfo.InvariantCulture, $"| {row.LayerName} | {row.EntityCount} | {row.TotalLength:F2} | {row.TotalArea:F2} |");
        if (holeSchedule.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("### Circular Hole Schedule");
            md.AppendLine("| Diameter (mm) | Qty | Layer |");
            md.AppendLine("| ---: | ---: | --- |");
            foreach (var h in holeSchedule)
                md.AppendLine(CultureInfo.InvariantCulture, $"| Ø{h.Diameter:F1} | {h.Count} | {h.LayerName} |");
        }

        return new CadBomResponse(
            entities.Count,
            Math.Round(grandLength, 2),
            Math.Round(grandArea, 2),
            envW,
            envH,
            byLayer,
            holeSchedule,
            csv.ToString(),
            md.ToString());
    }

    // --- Built-in Zero-Key Parametric CAD Assistant ---

    private string RunBuiltInParametricAssistant(CadAiChatRequest request, AiSceneSandbox sandbox)
    {
        var prompt = (request.Prompt ?? string.Empty).Trim();
        var lower = prompt.ToLowerInvariant();
        var nums = NumberRegex().Matches(prompt)
            .Select(m => double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(double.IsFinite)
            .ToList();

        // 1. Engineering BOM / Q&A
        if (ContainsAny(lower, "bom", "统计", "清单", "几个孔", "孔径", "总长", "面积", "count", "summary", "how many"))
        {
            var bom = ComputeBom(new CadAuditRequest(request.Layers, request.Entities));
            var holes = bom.HoleSchedule.Count > 0
                ? string.Join(", ", bom.HoleSchedule.Select(h => $"Ø{h.Diameter:F1}×{h.Count}"))
                : "无圆孔";
            return $"当前图纸共 **{bom.TotalEntities}** 个图元，包络尺寸 **{bom.EnvelopeWidth:F1} × {bom.EnvelopeHeight:F1} mm**，总路径长度 **{bom.TotalLength:F1} mm**，闭合面积 **{bom.TotalArea:F1} mm²**。\n圆孔统计：{holes}。";
        }

        // 2. Design Audit
        if (ContainsAny(lower, "审图", "检查", "audit", "drc", "缺陷", "问题"))
        {
            var audit = RunAudit(new CadAuditRequest(request.Layers, request.Entities));
            if (audit.Issues.Count == 0)
                return $"✅ {audit.Summary}";
            var lines = audit.Issues.Take(6).Select(i => $"- [{i.Severity.ToUpperInvariant()}] {i.Title}: {i.Description}");
            return $"{audit.Summary}\n" + string.Join('\n', lines);
        }

        if (!sandbox.CanEdit)
            return "当前图纸处于只读权限，我可以帮你统计 BOM 或做审图检查，但无法直接修改图元。";

        // 3. Flange parametric generator ("法兰" / "flange")
        if (ContainsAny(lower, "法兰", "flange"))
        {
            var outerDia = ExtractNamedValue(prompt, ["外径", "od", "outer", "diameter", "直径"], nums.ElementAtOrDefault(0) is > 10 ? nums[0] : 120);
            var boreDia = ExtractNamedValue(prompt, ["中心孔", "内孔", "内径", "id", "bore"], outerDia * 0.38);
            var pcd = ExtractNamedValue(prompt, ["节圆", "分度圆", "pcd", "pitch"], (outerDia + boreDia) * 0.54);
            var boltCount = (int)Math.Clamp(Math.Round(ExtractNamedValue(prompt, ["个孔", "螺栓孔", "bolts", "holes", "孔数"], 6)), 3, 24);
            var boltDia = ExtractNamedValue(prompt, ["孔径", "m", "bolt"], Math.Max(6, outerDia * 0.085));

            sandbox.GenerateFlange(0, 0, outerDia, boreDia, pcd, boltCount, boltDia);
            return $"已为你生成参数化法兰盘：外径 **Ø{outerDia:F1}**、中心孔 **Ø{boreDia:F1}**、节圆 **Ø{pcd:F1}**，均布 **{boltCount}×Ø{boltDia:F1}** 螺栓孔，并自动创建了中心线与标注图层。可按 `Ctrl+Z` 一键撤销。";
        }

        // 4. Mounting plate / bracket ("底板" / "板" / "plate" / "矩形")
        if (ContainsAny(lower, "底板", "盖板", "plate", "bracket", "支架", "矩形", "rect"))
        {
            var w = nums.Count >= 1 && nums[0] > 5 ? nums[0] : 180;
            var h = nums.Count >= 2 && nums[1] > 5 ? nums[1] : 110;
            var holeDia = ExtractNamedValue(prompt, ["孔径", "hole", "直径", "m"], 10);
            var withHoles = ContainsAny(lower, "孔", "hole", "底板", "plate", "支架", "bracket");
            sandbox.GeneratePlate(0, 0, w, h, withHoles ? 4 : 0, holeDia, ContainsAny(lower, "填充", "剖面", "hatch") ? "diagonal" : null);
            return $"已为你生成 **{w:F1} × {h:F1} mm** {(withHoles ? $"带 4×Ø{holeDia:F1} 安装孔的" : "")}工程板件，含中心线与尺寸标注。";
        }

        // 5. Polygon ("多边形" / "polygon" / "六边形")
        if (ContainsAny(lower, "多边形", "polygon", "六边形", "八边形", "五边形"))
        {
            var sides = lower.Contains("八") ? 8 : lower.Contains("五") ? 5 : (int)Math.Clamp(nums.FirstOrDefault(n => n is >= 3 and <= 24), 6, 24);
            if (sides < 3) sides = 6;
            var radius = nums.LastOrDefault(n => n >= 5 && Math.Abs(n - sides) > 0.1);
            if (radius <= 0) radius = 45;
            sandbox.AddPolygon(0, 0, radius, sides);
            return $"已在原点绘制正 **{sides}** 边形（外接圆半径 **R{radius:F1}**）。";
        }

        // 6. Array selected ("阵列" / "array")
        if (ContainsAny(lower, "阵列", "array") && sandbox.SelectedIds.Count > 0)
        {
            var isPolar = ContainsAny(lower, "环形", "圆周", "polar", "radial");
            if (isPolar)
            {
                var count = (int)Math.Clamp(nums.FirstOrDefault(n => n >= 2), 6, 36);
                if (count < 2) count = 6;
                var added = sandbox.ArraySelectedPolar(0, 0, count, 360);
                return $"已对选中图元执行 **{count} 项环形阵列**，新增 {added} 个图元。";
            }
            var rows = (int)Math.Clamp(nums.ElementAtOrDefault(0), 2, 12);
            var cols = (int)Math.Clamp(nums.ElementAtOrDefault(1), 2, 12);
            if (rows < 1) rows = 2;
            if (cols < 1) cols = 3;
            var spacing = nums.Count >= 3 && nums[2] > 1 ? nums[2] : 60;
            var rectAdded = sandbox.ArraySelectedRectangular(rows, cols, spacing, spacing);
            return $"已对选中图元执行 **{rows}×{cols} 矩形阵列**（间距 {spacing:F1}mm），新增 {rectAdded} 个图元。";
        }

        // 7. Scale or move circles / selected entities
        if (ContainsAny(lower, "放大", "缩小", "scale") && sandbox.SelectedIds.Count > 0)
        {
            var factor = nums.FirstOrDefault(n => n > 0.05 && n < 20);
            if (factor <= 0) factor = lower.Contains("缩小") ? 0.5 : 1.5;
            var count = sandbox.ScaleSelected(factor);
            return $"已将选中的 **{count}** 个图元按比例 **×{factor:F2}** 缩放。";
        }

        if (ContainsAny(lower, "圆", "circle") && !ContainsAny(lower, "移到", "改"))
        {
            var r = nums.FirstOrDefault(n => n > 1);
            if (r <= 0) r = 35;
            if (ContainsAny(lower, "直径", "dia", "ø")) r *= 0.5;
            sandbox.AddCircle(0, 0, r, null, "AI-Circle");
            return $"已在原点绘制圆（半径 **R{r:F1}** / 直径 **Ø{r * 2:F1}**）。";
        }

        if (!string.IsNullOrWhiteSpace(request.SketchImageDataUrl))
        {
            sandbox.GeneratePlate(0, 0, 160, 100, 4, 10, null);
            return "已收到你上传的草图。当前工作空间使用内置离线参数化引擎，已先为你生成标准轮廓参考框架（160×100 + 4 孔）。如需直接用多模态视觉模型精确识别手绘草图，请在「工作空间 → AI 模型配置」中填入 Gemini / OpenAI / Qwen-VL 的 API Key。";
        }

        // Default helpful response
        return "我已准备好协助你绘图与审图！你可以这样对我说：\n" +
               "- 「画一个外径 120 中心孔 44 节圆 85 的 6 孔法兰」\n" +
               "- 「画一个 200x120 带 4 个安装孔和剖面填充的底板」\n" +
               "- 「画一个 8 边形 半径 50」\n" +
               "- 「把选中图元做 2x3 矩形阵列 间距 60」\n" +
               "- 「统计图元和孔径」 或 「全面审图」\n" +
               "（在工作空间 **AI 模型配置** 中接入 Gemini / OpenAI / DeepSeek / Ollama 后可解锁完整多轮大模型自由建模与草图识图。）";
    }

    // --- External OpenAI-Compatible Multi-Round Tool-Calling + Vision Loop ---

    private static async Task<string> RunExternalOpenAiToolLoopAsync(
        string endpoint,
        string model,
        string? apiKey,
        CadAiChatRequest request,
        AiSceneSandbox sandbox,
        CancellationToken ct)
    {
        var url = endpoint.TrimEnd('/') + "/chat/completions";
        var messages = new List<object>
        {
            new
            {
                role = "system",
                content =
                    "You are Direct2dCad AI CAD Copilot, an expert 2D mechanical & architectural CAD drafter. " +
                    "Use the provided CAD tools to create or modify exact 2D vector geometry (coordinates in mm, Y-up). " +
                    "Be concise, precise, and summarize the geometry created or modified." +
                    $" Current scene: {request.Entities.Count} entities across {request.Layers.Count} layers. " +
                    $"Selected entity IDs: [{string.Join(",", request.SelectedEntityIds ?? [])}]."
            }
        };

        if (request.History is { Count: > 0 })
        {
            foreach (var turn in request.History.TakeLast(10))
            {
                messages.Add(new { role = turn.Role, content = turn.Content });
            }
        }

        if (!string.IsNullOrWhiteSpace(request.SketchImageDataUrl))
        {
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = string.IsNullOrWhiteSpace(request.Prompt) ? "Convert this CAD sketch image into clean 2D vector CAD entities using the CAD tools." : request.Prompt },
                    new { type = "image_url", image_url = new { url = request.SketchImageDataUrl } }
                }
            });
        }
        else
        {
            messages.Add(new { role = "user", content = request.Prompt });
        }

        var tools = BuildOpenAiToolSchemas();
        var finalReply = string.Empty;

        for (var round = 0; round < 5; round++)
        {
            var body = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = messages,
                ["temperature"] = 0.2,
                ["tools"] = sandbox.CanEdit ? tools : null,
                ["tool_choice"] = sandbox.CanEdit ? "auto" : null
            };

            using var reqMsg = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await SharedHttp.SendAsync(reqMsg, ct);
            var rawJson = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {rawJson[..Math.Min(rawJson.Length, 240)]}");

            using var doc = JsonDocument.Parse(rawJson);
            var choiceMsg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
            var content = choiceMsg.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String
                ? cProp.GetString() ?? string.Empty
                : string.Empty;

            if (!choiceMsg.TryGetProperty("tool_calls", out var toolCalls) ||
                toolCalls.ValueKind != JsonValueKind.Array ||
                toolCalls.GetArrayLength() == 0)
            {
                finalReply = content;
                break;
            }

            messages.Add(JsonSerializer.Deserialize<JsonElement>(choiceMsg.GetRawText()));

            foreach (var call in toolCalls.EnumerateArray())
            {
                var callId = call.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
                var fn = call.GetProperty("function");
                var fnName = fn.GetProperty("name").GetString() ?? string.Empty;
                var argsRaw = fn.TryGetProperty("arguments", out var argProp) && argProp.ValueKind == JsonValueKind.String
                    ? argProp.GetString() ?? "{}"
                    : "{}";

                var toolResult = sandbox.ExecuteToolJson(fnName, argsRaw);
                messages.Add(new { role = "tool", tool_call_id = callId, content = toolResult });
            }
        }

        return string.IsNullOrWhiteSpace(finalReply)
            ? $"已完成 {sandbox.Receipts.Count} 项 CAD 工具操作。"
            : finalReply;
    }

    private static object[] BuildOpenAiToolSchemas() =>
    [
        MakeTool("add_line", "Add a 2D CAD line segment", new { x1 = Num(), y1 = Num(), x2 = Num(), y2 = Num(), lineType = Str("continuous|dashed|center|dotted") }, ["x1", "y1", "x2", "y2"]),
        MakeTool("add_circle", "Add a 2D CAD circle", new { cx = Num(), cy = Num(), radius = Num(), lineType = Str("continuous|dashed|center|dotted"), fillPattern = Str("none|solid|diagonal|cross") }, ["cx", "cy", "radius"]),
        MakeTool("add_rectangle", "Add a 2D CAD rectangle", new { x = Num(), y = Num(), width = Num(), height = Num(), fillPattern = Str("none|solid|diagonal|cross") }, ["x", "y", "width", "height"]),
        MakeTool("add_polygon", "Add a regular N-sided polygon", new { cx = Num(), cy = Num(), radius = Num(), sides = Num() }, ["cx", "cy", "radius", "sides"]),
        MakeTool("add_text", "Add text annotation", new { x = Num(), y = Num(), text = Str("Label text"), height = Num() }, ["x", "y", "text"]),
        MakeTool("add_dimension", "Add aligned dimension between two points", new { x1 = Num(), y1 = Num(), x2 = Num(), y2 = Num(), offset = Num() }, ["x1", "y1", "x2", "y2"]),
        MakeTool("generate_flange", "Generate a complete engineering flange with bolt pattern and centerlines", new { cx = Num(), cy = Num(), outerDiameter = Num(), boreDiameter = Num(), pitchCircleDiameter = Num(), boltCount = Num(), boltDiameter = Num() }, ["outerDiameter", "boreDiameter"]),
        MakeTool("generate_plate", "Generate a mounting plate with optional corner bolt holes and dimensions", new { cx = Num(), cy = Num(), width = Num(), height = Num(), holeCount = Num(), holeDiameter = Num() }, ["width", "height"]),
        MakeTool("create_layer", "Create a new CAD layer", new { name = Str("Layer name"), colorHex = Str("#38BDF8") }, ["name"])
    ];

    private static object Num() => new { type = "number" };
    private static object Str(string desc) => new { type = "string", description = desc };
    private static object MakeTool(string name, string description, object properties, string[] required) => new
    {
        type = "function",
        function = new
        {
            name,
            description,
            parameters = new { type = "object", properties, required }
        }
    };

    private static async Task<int> CountTodayUsageAsync(CadCloudDbContext db, Guid workspaceId, CancellationToken ct)
    {
        var startOfDay = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        // Load timestamps and filter in memory to remain 100% compatible with both SQLite DateTimeOffset text and PostgreSQL.
        var recent = await db.AiUsageLogs.AsNoTracking()
            .Where(u => u.WorkspaceId == workspaceId)
            .Select(u => u.CreatedAtUtc)
            .ToListAsync(ct);
        return recent.Count(ts => ts >= startOfDay);
    }

    private static string? MaskKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var k = key.Trim();
        return k.Length <= 8 ? "****" : $"{k[..4]}••••{k[^4..]}";
    }

    private static bool ContainsAny(string text, params string[] keywords) =>
        keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static double ExtractNamedValue(string prompt, string[] labels, double fallback)
    {
        foreach (var label in labels)
        {
            var match = Regex.Match(prompt, Regex.Escape(label) + @"\s*[:=：为]?\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
            if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                return val;
        }
        return fallback;
    }

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex NumberRegex();

    private sealed class AiSceneSandbox
    {
        private readonly List<CadSceneLayerDto> _layers;
        private readonly List<CadSceneEntityDto> _entities;
        private long _nextEntityId;
        private long _nextLayerId;

        public bool CanEdit { get; }
        public HashSet<long> SelectedIds { get; }
        public List<CadAiToolReceiptDto> Receipts { get; } = [];
        public List<CadSceneLayerDto> AddedLayers { get; } = [];
        public List<CadSceneEntityDto> AddedEntities { get; } = [];
        public List<CadSceneEntityDto> UpdatedEntities { get; } = [];
        public HashSet<long> DeletedIds { get; } = [];

        public AiSceneSandbox(
            IReadOnlyList<CadSceneLayerDto> layers,
            IReadOnlyList<CadSceneEntityDto> entities,
            IReadOnlyList<long> selectedIds,
            bool canEdit)
        {
            CanEdit = canEdit;
            _layers = layers.ToList();
            if (_layers.Count == 0)
                _layers.Add(new CadSceneLayerDto(1, "DefaultLayer", "#4ADE80", 0.25, true, false));
            _entities = entities.ToList();
            SelectedIds = selectedIds.ToHashSet();
            _nextLayerId = _layers.Max(l => l.Id) + 1;
            _nextEntityId = Math.Min(-1000, _entities.Count == 0 ? -1000 : _entities.Min(e => e.Id) - 10);
        }

        private long DefaultLayerId => _layers[0].Id;

        public long EnsureLayer(string name, string colorHex, double lineWeight = 0.25)
        {
            var existing = _layers.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing.Id;
            var created = new CadSceneLayerDto(_nextLayerId++, name, colorHex, lineWeight, true, false, false);
            _layers.Add(created);
            AddedLayers.Add(created);
            Receipts.Add(new CadAiToolReceiptDto("create_layer", $"Created layer '{name}' ({colorHex})", true));
            return created.Id;
        }

        public void AddLine(double x1, double y1, double x2, double y2, long? layerId = null, string lineType = "continuous", string name = "AI-Line")
        {
            var lid = layerId ?? DefaultLayerId;
            var color = _layers.First(l => l.Id == lid).ColorHex;
            var ent = new CadSceneEntityDto(_nextEntityId--, "line", lid, name, color, true, 0.25, true, false, X1: x1, Y1: y1, X2: x2, Y2: y2, LineType: lineType);
            AddedEntities.Add(ent);
            _entities.Add(ent);
        }

        public void AddCircle(double cx, double cy, double r, long? layerId = null, string name = "AI-Circle", string lineType = "continuous", string? fillPattern = null)
        {
            var lid = layerId ?? DefaultLayerId;
            var color = _layers.First(l => l.Id == lid).ColorHex;
            var ent = new CadSceneEntityDto(_nextEntityId--, "circle", lid, name, color, true, 0.25, true, false, Cx: cx, Cy: cy, Radius: r, LineType: lineType, FillPattern: fillPattern);
            AddedEntities.Add(ent);
            _entities.Add(ent);
        }

        public void AddRect(double x, double y, double w, double h, long? layerId = null, string name = "AI-Rect", string? fillPattern = null)
        {
            var lid = layerId ?? DefaultLayerId;
            var color = _layers.First(l => l.Id == lid).ColorHex;
            var ent = new CadSceneEntityDto(_nextEntityId--, "rectangle", lid, name, color, true, 0.25, true, false, X: x, Y: y, Width: w, Height: h, FillPattern: fillPattern);
            AddedEntities.Add(ent);
            _entities.Add(ent);
        }

        public void AddPolygon(double cx, double cy, double radius, int sides)
        {
            var n = Math.Clamp(sides, 3, 64);
            var pts = new List<CadScenePointDto>(n);
            for (var i = 0; i < n; i++)
            {
                var a = i * Math.PI * 2 / n;
                pts.Add(new CadScenePointDto(cx + Math.Cos(a) * radius, cy + Math.Sin(a) * radius));
            }
            var color = _layers[0].ColorHex;
            var ent = new CadSceneEntityDto(_nextEntityId--, "polyline", DefaultLayerId, $"AI-Polygon-{n}", color, true, 0.25, true, false, Points: pts, Closed: true);
            AddedEntities.Add(ent);
            _entities.Add(ent);
            Receipts.Add(new CadAiToolReceiptDto("add_polygon", $"Added {n}-sided polygon R={radius:F1}", true));
        }

        public void AddText(double x, double y, string text, double height = 7, long? layerId = null)
        {
            var lid = layerId ?? DefaultLayerId;
            var color = _layers.First(l => l.Id == lid).ColorHex;
            var ent = new CadSceneEntityDto(_nextEntityId--, "text", lid, "AI-Label", color, true, 0.18, true, false, X: x, Y: y, Text: text, TextHeight: height);
            AddedEntities.Add(ent);
            _entities.Add(ent);
        }

        public void AddDimension(double x1, double y1, double x2, double y2, double px, double py, long? layerId = null)
        {
            var lid = layerId ?? DefaultLayerId;
            var color = _layers.First(l => l.Id == lid).ColorHex;
            var dist = double.Hypot(x2 - x1, y2 - y1);
            var ent = new CadSceneEntityDto(
                _nextEntityId--, "dimension", lid, "AI-Dim", color, true, 0.18, true, false,
                X1: x1, Y1: y1, X2: x2, Y2: y2, DimKind: "aligned", Px: px, Py: py,
                Measurement: dist, DisplayText: dist.ToFixed2());
            AddedEntities.Add(ent);
            _entities.Add(ent);
        }

        public void GenerateFlange(double cx, double cy, double od, double id, double pcd, int bolts, double boltDia)
        {
            var axisLayer = EnsureLayer("Centerlines", "#38BDF8", 0.18);
            var dimLayer = EnsureLayer("Dimensions", "#FBBF24", 0.18);

            var rOut = od * 0.5;
            var rIn = Math.Min(id * 0.5, rOut * 0.8);
            var rPitch = Math.Clamp(pcd * 0.5, rIn + 4, rOut - 4);
            var rBolt = Math.Max(1.5, boltDia * 0.5);

            AddCircle(cx, cy, rOut, DefaultLayerId, "FlangeOuter");
            AddCircle(cx, cy, rIn, DefaultLayerId, "FlangeBore");
            AddCircle(cx, cy, rPitch, axisLayer, "PitchCircle", "dashed");
            for (var i = 0; i < bolts; i++)
            {
                var ang = i * Math.PI * 2 / bolts;
                AddCircle(cx + Math.Cos(ang) * rPitch, cy + Math.Sin(ang) * rPitch, rBolt, DefaultLayerId, $"BoltHole-{i + 1}");
            }
            AddLine(cx - rOut - 14, cy, cx + rOut + 14, cy, axisLayer, "center", "Axis-X");
            AddLine(cx, cy - rOut - 14, cx, cy + rOut + 14, axisLayer, "center", "Axis-Y");
            AddDimension(cx - rOut, cy, cx + rOut, cy, cx, cy + rOut + 16, dimLayer);
            AddText(cx - rOut, cy - rOut - 20, $"FLANGE OD {od:F0} / ID {id:F0} · {bolts}xØ{boltDia:F0}", Math.Max(5, od * 0.05), dimLayer);
            Receipts.Add(new CadAiToolReceiptDto("generate_flange", $"Generated flange OD={od:F0}, ID={id:F0}, {bolts}xØ{boltDia:F0}", true));
        }

        public void GeneratePlate(double cx, double cy, double w, double h, int holeCount, double holeDia, string? fillPattern)
        {
            var axisLayer = EnsureLayer("Centerlines", "#38BDF8", 0.18);
            var dimLayer = EnsureLayer("Dimensions", "#FBBF24", 0.18);
            var x0 = cx - w * 0.5;
            var y0 = cy - h * 0.5;

            AddRect(x0, y0, w, h, DefaultLayerId, "MountingPlate", fillPattern);
            if (holeCount >= 4)
            {
                var insetX = Math.Min(w * 0.14, 18);
                var insetY = Math.Min(h * 0.16, 18);
                var r = Math.Max(1.5, holeDia * 0.5);
                AddCircle(x0 + insetX, y0 + insetY, r, DefaultLayerId, "MountHole-1");
                AddCircle(x0 + w - insetX, y0 + insetY, r, DefaultLayerId, "MountHole-2");
                AddCircle(x0 + w - insetX, y0 + h - insetY, r, DefaultLayerId, "MountHole-3");
                AddCircle(x0 + insetX, y0 + h - insetY, r, DefaultLayerId, "MountHole-4");
            }
            AddLine(x0 - 12, cy, x0 + w + 12, cy, axisLayer, "center", "PlateAxis-X");
            AddLine(cx, y0 - 12, cx, y0 + h + 12, axisLayer, "center", "PlateAxis-Y");
            AddDimension(x0, y0, x0 + w, y0, cx, y0 - 18, dimLayer);
            AddDimension(x0 + w, y0, x0 + w, y0 + h, x0 + w + 18, cy, dimLayer);
            Receipts.Add(new CadAiToolReceiptDto("generate_plate", $"Generated plate {w:F0}×{h:F0}mm ({holeCount} holes)", true));
        }

        public int ArraySelectedRectangular(int rows, int cols, double sx, double sy)
        {
            var sources = _entities.Where(e => SelectedIds.Contains(e.Id)).ToList();
            var added = 0;
            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < cols; c++)
                {
                    if (r == 0 && c == 0) continue;
                    foreach (var s in sources)
                    {
                        AddedEntities.Add(ShiftEntity(s, _nextEntityId--, c * sx, r * sy));
                        added++;
                    }
                }
            }
            Receipts.Add(new CadAiToolReceiptDto("array_rectangular", $"Created {added} rectangular array copies ({rows}×{cols})", true));
            return added;
        }

        public int ArraySelectedPolar(double cx, double cy, int count, double angleDeg)
        {
            var sources = _entities.Where(e => SelectedIds.Contains(e.Id)).ToList();
            var radStep = (angleDeg * Math.PI / 180.0) / Math.Max(1, count);
            var added = 0;
            for (var i = 1; i < count; i++)
            {
                var rad = radStep * i;
                foreach (var s in sources)
                {
                    AddedEntities.Add(RotateEntityAround(s, _nextEntityId--, cx, cy, rad));
                    added++;
                }
            }
            Receipts.Add(new CadAiToolReceiptDto("array_polar", $"Created {added} polar array copies ({count} items)", true));
            return added;
        }

        public int ScaleSelected(double factor)
        {
            var count = 0;
            foreach (var s in _entities.Where(e => SelectedIds.Contains(e.Id)))
            {
                var scaled = s with
                {
                    Radius = s.Radius is { } r ? r * factor : null,
                    Width = s.Width is { } w ? w * factor : null,
                    Height = s.Height is { } h ? h * factor : null,
                    X2 = s.X1 is { } x1 && s.X2 is { } x2 ? x1 + (x2 - x1) * factor : s.X2,
                    Y2 = s.Y1 is { } y1 && s.Y2 is { } y2 ? y1 + (y2 - y1) * factor : s.Y2
                };
                UpdatedEntities.Add(scaled);
                count++;
            }
            Receipts.Add(new CadAiToolReceiptDto("scale_entities", $"Scaled {count} entity(s) by ×{factor:F2}", true));
            return count;
        }

        public string ExecuteToolJson(string fnName, string argsJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
                var root = doc.RootElement;
                double D(string k, double def = 0) => root.TryGetProperty(k, out var p) && p.TryGetDouble(out var v) ? v : def;
                string S(string k, string def = "") => root.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? def) : def;

                switch (fnName)
                {
                    case "add_line":
                        AddLine(D("x1"), D("y1"), D("x2"), D("y2"), DefaultLayerId, S("lineType", "continuous"));
                        Receipts.Add(new CadAiToolReceiptDto(fnName, $"Line ({D("x1"):F1},{D("y1"):F1})→({D("x2"):F1},{D("y2"):F1})", true));
                        return "{\"ok\":true}";
                    case "add_circle":
                        AddCircle(D("cx"), D("cy"), Math.Max(0.5, D("radius", 10)), DefaultLayerId, "AI-Circle", S("lineType", "continuous"), S("fillPattern", "none"));
                        Receipts.Add(new CadAiToolReceiptDto(fnName, $"Circle ({D("cx"):F1},{D("cy"):F1}) R={D("radius", 10):F1}", true));
                        return "{\"ok\":true}";
                    case "add_rectangle":
                        AddRect(D("x"), D("y"), Math.Max(1, D("width", 50)), Math.Max(1, D("height", 30)), DefaultLayerId, "AI-Rect", S("fillPattern", "none"));
                        Receipts.Add(new CadAiToolReceiptDto(fnName, $"Rect {D("width", 50):F1}×{D("height", 30):F1}", true));
                        return "{\"ok\":true}";
                    case "add_polygon":
                        AddPolygon(D("cx"), D("cy"), Math.Max(1, D("radius", 30)), (int)D("sides", 6));
                        return "{\"ok\":true}";
                    case "add_text":
                        AddText(D("x"), D("y"), S("text", "Note"), Math.Max(2, D("height", 8)));
                        Receipts.Add(new CadAiToolReceiptDto(fnName, $"Text '{S("text", "Note")}'", true));
                        return "{\"ok\":true}";
                    case "add_dimension":
                        {
                            var x1 = D("x1");
                            var y1 = D("y1");
                            var x2 = D("x2");
                            var y2 = D("y2");
                            var off = D("offset", 15);
                            AddDimension(x1, y1, x2, y2, (x1 + x2) * 0.5, (y1 + y2) * 0.5 + off);
                            Receipts.Add(new CadAiToolReceiptDto(fnName, "Added aligned dimension", true));
                            return "{\"ok\":true}";
                        }
                    case "generate_flange":
                        GenerateFlange(D("cx"), D("cy"), D("outerDiameter", 120), D("boreDiameter", 44), D("pitchCircleDiameter", 85), (int)D("boltCount", 6), D("boltDiameter", 10));
                        return "{\"ok\":true}";
                    case "generate_plate":
                        GeneratePlate(D("cx"), D("cy"), D("width", 180), D("height", 110), (int)D("holeCount", 4), D("holeDiameter", 10), null);
                        return "{\"ok\":true}";
                    case "create_layer":
                        EnsureLayer(S("name", "AI-Layer"), S("colorHex", "#38BDF8"));
                        return "{\"ok\":true}";
                    default:
                        return $"{{\"ok\":false,\"error\":\"Unknown tool {fnName}\"}}";
                }
            }
            catch (Exception ex)
            {
                Receipts.Add(new CadAiToolReceiptDto(fnName, ex.Message, false));
                return $"{{\"ok\":false,\"error\":{JsonSerializer.Serialize(ex.Message)}}}";
            }
        }

        private static CadSceneEntityDto ShiftEntity(CadSceneEntityDto s, long newId, double dx, double dy) => s with
        {
            Id = newId,
            X1 = s.X1 + dx,
            Y1 = s.Y1 + dy,
            X2 = s.X2 + dx,
            Y2 = s.Y2 + dy,
            Cx = s.Cx + dx,
            Cy = s.Cy + dy,
            X = s.X + dx,
            Y = s.Y + dy,
            Px = s.Px + dx,
            Py = s.Py + dy,
            Points = s.Points?.Select(p => new CadScenePointDto(p.X + dx, p.Y + dy)).ToList()
        };

        private static CadSceneEntityDto RotateEntityAround(CadSceneEntityDto s, long newId, double cx, double cy, double rad)
        {
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            (double X, double Y) Rot(double x, double y) => (cx + (x - cx) * cos - (y - cy) * sin, cy + (x - cx) * sin + (y - cy) * cos);

            if (s.Kind == "line" && s.X1 is { } x1 && s.Y1 is { } y1 && s.X2 is { } x2 && s.Y2 is { } y2)
            {
                var p1 = Rot(x1, y1);
                var p2 = Rot(x2, y2);
                return s with { Id = newId, X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y };
            }
            if ((s.Kind == "circle" || s.Kind == "arc") && s.Cx is { } ccx && s.Cy is { } ccy)
            {
                var p = Rot(ccx, ccy);
                return s with { Id = newId, Cx = p.X, Cy = p.Y, StartAngle = s.StartAngle + rad };
            }
            if (s.Points is { Count: > 0 } pts)
            {
                return s with { Id = newId, Points = pts.Select(p => { var r = Rot(p.X, p.Y); return new CadScenePointDto(r.X, r.Y); }).ToList() };
            }
            return ShiftEntity(s, newId, 0, 0);
        }
    }
}

internal static class CadAiNumberExtensions
{
    public static string ToFixed2(this double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
