using Direct2dCad.AI.Contracts;

namespace Direct2dCad.ViewModels.Agents;

internal static class CadAgentToolSelector
{
    private static readonly string[] CoreTools =
    [
        "get_agent_capabilities", "get_document_summary", "get_entity_statistics", "list_entities", "list_document_catalog",
        "get_view_settings", "list_documents", "create_document", "select_entities", "clear_selection", "undo", "redo", "undo_view", "redo_view"
    ];

    private static readonly string[] ViewSettingsTools =
    [
        "get_view_settings", "set_view_settings", "set_viewport", "manage_grid_presets"
    ];

    private static readonly string[] EditingTools =
    [
        "get_entity_geometry", "set_entity_geometry", "transform_entities",
        "duplicate_entities", "move_entities", "delete_entities", "change_entity_layer",
        "set_entity_common_properties", "set_entity_fill", "set_entity_stroke_style",
        "set_entity_specific_properties"
    ];

    private static readonly string[] LayerTools =
    [
        "list_layers", "create_layer", "rename_layer", "delete_layer",
        "set_layer_properties", "reorder_layers",
        "change_entity_layer", "set_entity_common_properties", "set_drawing_layer"
    ];

    private static readonly string[] BlockTools =
    [
        "create_block", "insert_block", "list_blocks", "rename_block", "delete_block", "edit_block", "exit_block_edit", "duplicate_entities",
        "get_entity_geometry", "transform_entities", "set_entity_specific_properties"
    ];

    private static readonly string[] StyleTools =
    [
        "list_styles", "create_graphic_style", "create_line_type", "rename_line_type", "delete_line_type",
        "create_text_style", "create_fill_style", "create_hatch_pattern", "rename_style", "delete_style",
        "delete_hatch_pattern", "list_system_fonts", "set_text_style_properties", "set_graphic_style_properties"
    ];

    private static readonly string[] DocumentTools =
    [
        "open_document", "activate_document", "rename_document",
        "save_document", "close_document"
    ];

    private static readonly (string Tool, string[] Terms)[] EntityCreationTools =
    [
        ("add_ellipse_arc", ["ellipse arc", "elliptical arc", "\u692d\u5706\u5f27", "楕円弧"]),
        ("add_shape_text", ["shape text", "stroke text", "\u5f62\u6587\u5b57", "\u5355\u7ebf\u6587\u5b57", "シェイプ文字"]),
        ("add_line", ["line", "segment", "直线", "线段", "直線", "線分"]),
        ("add_circle", ["circle", "圆形", "圆", "円"]),
        ("add_arc", ["arc", "圆弧", "弧", "円弧"]),
        ("add_ellipse", ["ellipse", "椭圆", "楕円"]),
        ("add_rectangle", ["rectangle", "rectangular", "rect", "矩形", "長方形", "四角形"]),
        ("add_polygon", ["polygon", "多边形", "多角形"]),
        ("add_polyline", ["polyline", "多段线", "ポリライン"]),
        ("add_spline", ["spline", "样条", "スプライン"]),
        ("add_text", ["text", "label", "文字", "文本", "テキスト"])
    ];

    private static readonly string[] DrawingTerms =
    [
        "draw", "sketch", "drawing", "pattern", "outline",
        "绘制", "画", "图案", "轮廓", "猫",
        // Japanese: not a bare 描, which would also match Chinese 描述 ("describe").
        "描いて", "描く", "描画", "作図", "パターン", "輪郭"
    ];

    private static readonly string[] ImageTerms =
    [
        "insert image", "import image", "raster image", "bitmap", "png", "jpg", "jpeg", "bmp",
        "\u63d2\u5165\u56fe\u7247", "\u5bfc\u5165\u56fe\u7247", "\u56fe\u50cf", "\u4f4d\u56fe",
        "画像を挿入", "画像の挿入", "画像を読み込", "ビットマップ"
    ];

    private static readonly string[] EditingTerms =
    [
        "edit", "change", "set", "move", "rotate", "scale", "mirror", "delete",
        "copy", "duplicate", "color", "fill", "stroke", "style", "property",
        "font", "opacity", "inverted", "text content",
        "修改", "设置", "移动", "旋转", "缩放", "镜像", "删除", "复制",
        "颜色", "填充", "线型", "属性",
        "変更", "設定", "移動", "回転", "拡大", "縮小", "ミラー", "削除", "コピー", "塗りつぶし", "線種", "プロパティ"
    ];

    private static readonly string[] EntityStatisticsTerms =
    [
        "how many entities", "entity count", "entity counts", "what types", "which types",
        "type count", "type counts", "entity statistics", "drawing statistics",
        "\u591a\u5c11\u5b9e\u4f53", "\u5b9e\u4f53\u6570\u91cf", "\u5b9e\u4f53\u7c7b\u578b",
        "\u6709\u4ec0\u4e48\u7c7b\u578b", "\u54ea\u4e9b\u7c7b\u578b", "\u7c7b\u578b\u7edf\u8ba1",
        "\u30a8\u30f3\u30c6\u30a3\u30c6\u30a3\u6570", "\u7a2e\u985e\u5225"
    ];

    private static readonly string[] EntityQueryTerms =
    [
        "find entities", "search entities", "query entities", "which entities",
        "filter entities", "named", "radius", "length", "opacity", "inside bounds",
        "\u67e5\u8be2\u5b9e\u4f53", "\u67e5\u627e\u5b9e\u4f53", "\u641c\u7d22\u5b9e\u4f53",
        "\u7b5b\u9009\u5b9e\u4f53", "\u54ea\u4e9b\u5b9e\u4f53", "\u534a\u5f84",
        "\u957f\u5ea6", "\u900f\u660e\u5ea6", "\u540d\u79f0\u5305\u542b",
        "\u30a8\u30f3\u30c6\u30a3\u30c6\u30a3\u691c\u7d22", "\u534a\u5f84", "\u9577\u3055"
    ];

    internal static IReadOnlyList<AiToolDefinition> Select(
        string prompt,
        IReadOnlyList<AiToolDefinition> availableTools,
        bool aggressive = false)
    {
        if (availableTools.Count == 0)
            return [];

        var normalized = prompt?.Trim().ToLowerInvariant() ?? string.Empty;
        var isClipboardImage = ContainsAny(normalized, "clipboard image", "paste image", "剪贴板图片", "粘贴图片", "画像を貼り付け");
        var requested = new List<string>();
        var priority = new List<string>();
        var requestedSet = new HashSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<string> names)
        {
            foreach (var name in names)
                if (requestedSet.Add(name))
                    requested.Add(name);
        }

        if (ContainsAny(normalized, "template", "工程模板", "模板", "テンプレート"))
            priority.AddRange(["list_document_templates", "create_document"]);
        if (ContainsAny(normalized, "recovery", "recover drawing", "恢复", "復元"))
            priority.AddRange(["list_recovery_copies", "open_recovery_copy", "clear_recovery_copies"]);
        if (!isClipboardImage && ContainsAny(normalized, "copy", "paste", "cut", "transfer", "复制", "粘贴", "剪切", "跨图纸", "コピー", "貼り付け", "切り取り"))
            priority.AddRange(["transfer_entities", "list_documents"]);
        if (ContainsAny(normalized, "compatible copy", "compatibility copy", "兼容副本", "互換コピー"))
            priority.Add("save_compatible_copy");
        if (ContainsAny(normalized, "overwrite", "file conflict", "覆盖", "保存冲突", "上書き"))
            priority.AddRange(["get_file_revision", "save_document"]);
        if (ContainsAny(normalized, "application settings", "user settings", "theme", "language", "rendering settings", "radial menu",
                "mcp", "streamable http", "streamablehttp",
                "应用设置", "用户设置", "主题", "语言", "渲染设置", "径向菜单", "アプリ設定", "テーマ", "言語"))
            priority.AddRange(["get_application_settings", "set_application_settings"]);

        if (ContainsAny(normalized, EntityStatisticsTerms))
            Add(["get_entity_statistics"]);
        var isEntityQuery = ContainsAny(normalized, EntityQueryTerms);
        if (isEntityQuery && !ContainsAny(normalized,
                "measure", "measurement", "distance", "perimeter", "area", "angle", "length",
                "\u6d4b\u91cf", "\u8ddd\u79bb", "\u5468\u957f", "\u9762\u79ef", "\u89d2\u5ea6", "\u957f\u5ea6"))
            Add(["list_entities"]);

        if (ContainsAny(normalized, ImageTerms))
            Add(["insert_image_from_file"]);
        if (isClipboardImage)
            priority.Add("insert_image_from_clipboard");

        if (ContainsAny(normalized, "boolean", "union", "intersect", "subtract", "difference", "布尔", "合并", "并集", "交集", "差集", "相减"))
            Add(["boolean_regions", "get_entity_geometry", "select_entities"]);
        if (ContainsAny(normalized, "dimension", "annotation", "leader", "标注", "尺寸", "引线", "寸法"))
        {
            if (ContainsAny(normalized, "detach", "解除关联", "取消关联", "断开关联"))
                Add(["detach_dimension", "get_entity_geometry", "set_dimension", "add_dimension"]);
            else if (ContainsAny(normalized, "edit", "change", "set", "修改", "更换", "设置", "字体", "箭头"))
                Add(["set_dimension", "get_entity_geometry", "add_dimension", "detach_dimension"]);
            else Add(["add_dimension", "get_entity_geometry", "set_dimension", "detach_dimension"]);
        }
        if (ContainsAny(normalized, "offset", "trim", "extend", "fillet", "chamfer", "join", "break", "偏移", "修剪", "延伸", "圆角", "倒角", "打断"))
            Add(["edit_curves", "get_entity_geometry"]);
        if (ContainsAny(normalized, "array", "阵列", "配列"))
            Add(["array_entities", "get_entity_geometry"]);
        if (ContainsAny(normalized, "dxf"))
            Add(["open_dxf", "export_dxf"]);
        if (ContainsAny(normalized, "svg"))
            Add(["export_svg"]);
        if (ContainsAny(normalized, "pdf"))
            Add(["export_pdf"]);
        if (ContainsAny(normalized, "export png", "export to png", "export as png", "png export", "save as png", "导出png", "导出 png", "导出图片", "png画像", "png で書き出") ||
            (ContainsAny(normalized, "png") && ContainsAny(normalized, "export", "save", "导出", "書き出")))
            priority.Add("export_png");
        if (ContainsAny(normalized, "explode", "分解", "炸开"))
            priority.Add("explode_entities");
        if (ContainsAny(normalized, "purge", "清理", "未使用", "パージ"))
            priority.Add("purge_unused");
        if (ContainsAny(normalized, "match properties", "matchprop", "特性匹配", "匹配属性", "格式刷", "プロパティコピー", "プロパティの一致"))
            Add(["match_properties", "get_entity_geometry"]);

        var isMeasurement = ContainsAny(normalized,
            "measure", "measurement", "distance", "perimeter", "area", "angle", "length",
            "\u6d4b\u91cf", "\u8ddd\u79bb", "\u5468\u957f", "\u9762\u79ef", "\u89d2\u5ea6", "\u957f\u5ea6",
            "测量", "距离", "周长", "面积", "角度", "长度");
        if (isMeasurement)
            Add(["measure_geometry"]);

        if (ContainsAny(normalized, "grid preset", "grid presets", "spacing preset", "网格预设", "网格间距预设"))
            Add(["manage_grid_presets"]);

        var isSelection = ContainsAny(normalized,
            "select", "selection", "window select", "crossing select", "框选", "选择", "选中", "多边形选择");
        if (isSelection)
        {
            if (ContainsAny(normalized, "clear selection", "deselect", "cancel selection", "清空选择", "取消选择", "取消选中"))
                Add(["clear_selection"]);
            var isFilterSelection = ContainsAny(normalized,
                "select all", "select every", "select by type", "select by layer", "select named", "按类型选择", "按图层选择", "按名称选择", "选择所有");
            if (isFilterSelection)
                Add(["select_by_filter"]);
            if (ContainsAny(normalized, "window", "box", "框", "矩形"))
                Add(["select_by_bounds"]);
            if (ContainsAny(normalized, "polygon", "多边形"))
                Add(["select_by_polygon"]);
            if (!isFilterSelection && !requestedSet.Contains("select_by_bounds") && !requestedSet.Contains("select_by_polygon") &&
                !requestedSet.Contains("clear_selection"))
            {
                Add(["select_entities"]);
            }
        }

        if (ContainsAny(normalized, "undo view", "undo viewport", "undo zoom", "undo selection", "撤销视图", "撤销缩放", "撤销选择"))
            Add(["undo_view"]);
        if (ContainsAny(normalized, "redo view", "redo viewport", "redo zoom", "redo selection", "重做视图", "重做缩放", "重做选择"))
            Add(["redo_view"]);

        var isViewSettings = ContainsAny(normalized,
            "unit", "units", "millimeter", "centimeter", "inch", "foot", "grid", "snap", "origin", "background",
            "zoom", "pan", "viewport", "fit to window", "center view",
            "单位", "网格", "捕捉", "原点", "背景", "英寸", "毫米", "厘米", "缩放", "平移", "视口", "适合窗口", "居中");
        if (isViewSettings)
        {
            var isViewport = ContainsAny(normalized,
                "zoom", "pan", "viewport", "fit to window", "center view", "缩放", "平移", "视口", "适合窗口", "居中");
            Add(isViewport
                ? ["set_viewport", "get_view_settings", "set_view_settings"]
                : ViewSettingsTools);
        }

        // Units can describe geometry; they must not exclude drawing or editing tools.
        var isDrawing = ContainsAny(normalized, DrawingTerms) ||
                        EntityCreationTools.Any(item => ContainsAny(normalized, item.Terms));
        if (isDrawing)
        {
            // Remove longer entity phrases before looking for their substrings. This
            // avoids treating "圆弧" as "圆", while preserving "圆和圆弧".
            var remaining = normalized;
            var specificTools = new List<string>();
            foreach (var item in EntityCreationTools.SelectMany(item => item.Terms.Select(term => (item.Tool, Term: term)))
                         .OrderByDescending(item => item.Term.Length))
            {
                if (!Matches(remaining, item.Term)) continue;
                if (!specificTools.Contains(item.Tool, StringComparer.Ordinal)) specificTools.Add(item.Tool);
                remaining = RemoveTerm(remaining, item.Term);
            }
            var needsBulk = specificTools.Count == 0 || ContainsAny(normalized,
                "multiple", "many", "batch", "pattern", "outline", "drawing",
                "多个", "批量", "图案", "轮廓", "猫");
            if (needsBulk)
                Add(["add_entities"]);
            else
                Add(specificTools);
            if ((ContainsAny(normalized, "绘制", "画一个", "画一条", "画一段", "创建", "添加", "新建") ||
                 System.Text.RegularExpressions.Regex.IsMatch(normalized, @"\b(draw|sketch|add|create)\b")) &&
                !ContainsAny(normalized, "style", "font", "样式", "字体"))
                priority.AddRange(needsBulk ? ["add_entities"] : specificTools);

            if (ContainsAny(normalized, "composite", "mixed path", "closed contour", "复合路径", "混合路径", "闭合轮廓"))
                Add(["add_composite_path"]);
            Add(["create_layer"]);
        }

        if (ContainsAny(normalized, "layer", "图层", "层级", "レイヤー"))
        {
            if (ContainsAny(normalized, "delete", "remove", "删除", "移除", "削除"))
                Add(["delete_layer"]);
            if (ContainsAny(normalized, "rename", "重命名", "改名", "名前変更"))
                Add(["rename_layer"]);
            if (ContainsAny(normalized,
                    "lock", "freeze", "visible", "color", "line weight", "priority",
                    "锁定", "冻结", "显示", "隐藏", "颜色", "线宽", "优先级",
                    "ロック", "フリーズ", "表示", "非表示", "色", "線幅", "優先度"))
            {
                Add(["set_layer_properties"]);
            }
            if (ContainsAny(normalized,
                    "reorder", "layer order", "move up", "move down",
                    "排序", "顺序", "上移", "下移", "並べ替え", "順序"))
            {
                Add(["reorder_layers"]);
            }
            if (ContainsAny(normalized, "create", "new layer", "add layer", "创建", "新建", "添加", "作成", "追加"))
                Add(["create_layer"]);
            Add(LayerTools);
        }
        if (ContainsAny(normalized, EditingTerms))
            Add(EditingTools);
        if (!ContainsAny(normalized, "viewport", "zoom", "pan", "视图", "视口"))
        {
            if (ContainsAny(normalized, "move", "移动")) priority.Add("move_entities");
            if (ContainsAny(normalized, "rotate", "scale", "mirror", "旋转", "缩放", "镜像")) priority.Add("transform_entities");
        }
        if (ContainsAny(normalized, "block", "块", "块定义", "块引用"))
            Add(BlockTools);
        if (ContainsAny(normalized, "style", "font", "hatch", "line type", "linetype", "pattern", "样式", "字体", "填充图案", "线型"))
        {
            Add(StyleTools);
            if (ContainsAny(normalized, "create", "add", "创建", "新建", "添加"))
            {
                if (ContainsAny(normalized, "text", "font", "文字", "文本", "字体")) priority.Add("create_text_style");
                else if (ContainsAny(normalized, "fill", "填充")) priority.Add("create_fill_style");
                else if (ContainsAny(normalized, "line type", "linetype", "线型")) priority.Add("create_line_type");
                else if (ContainsAny(normalized, "hatch", "pattern", "图案")) priority.Add("create_hatch_pattern");
                else priority.Add("create_graphic_style");
            }
            else if (ContainsAny(normalized, "rename", "重命名", "改名"))
                priority.Add(ContainsAny(normalized, "line type", "linetype", "线型") ? "rename_line_type" : "rename_style");
            else if (ContainsAny(normalized, "delete", "remove", "删除", "移除"))
                priority.Add(ContainsAny(normalized, "line type", "linetype", "线型") ? "delete_line_type" : "delete_style");
            else if (ContainsAny(normalized, "edit", "change", "set", "修改", "更改", "设置"))
            {
                if (ContainsAny(normalized, "text style", "文字样式", "文本样式")) priority.Add("set_text_style_properties");
                else if (ContainsAny(normalized, "graphic style", "图形样式", "图元样式")) priority.Add("set_graphic_style_properties");
            }
            else if (ContainsAny(normalized, "list", "show", "列出", "查看")) priority.Add("list_styles");
        }
        if (ContainsAny(normalized, "ole", "embedded object", "嵌入对象"))
        {
            Add(["add_ole_object", "set_ole_object_data", "get_entity_geometry", "set_entity_specific_properties"]);
            priority.Add(ContainsAny(normalized, "edit", "replace", "修改", "替换") ? "set_ole_object_data" : "add_ole_object");
        }
        if (ContainsAny(normalized, "layout", "paper space", "布局", "图纸空间", "视口"))
            Add(
                availableTools.Where(tool => tool.Name.Contains("layout", StringComparison.Ordinal) || tool.Name == "activate_space")
                    .Select(tool => tool.Name));
        if (ContainsAny(normalized, "reassociate", "重新关联", "重关联")) priority.Add("reassociate_dimension");
        if (ContainsAny(normalized, "capture", "screenshot", "render", "截图", "画面", "看图")) priority.Add("capture_view");
        if (ContainsAny(normalized, "print", "打印")) priority.Add("print_document");
        // Explicit tool names remain reachable as the registry grows.
        priority.AddRange(availableTools.Where(tool => normalized.Equals(tool.Name, StringComparison.OrdinalIgnoreCase) ||
            tool.Name.Contains('_') && normalized.Contains(tool.Name, StringComparison.OrdinalIgnoreCase)).Select(tool => tool.Name));
        if (ContainsAny(normalized,
                "document", "file", "open", "save", "close", "rename",
                "文档", "文件", "打开", "保存", "关闭", "重命名", "新建"))
        {
            Add(DocumentTools);
        }

        if (!isViewSettings && !isDrawing && !isMeasurement && !isSelection && !ContainsAny(normalized, EditingTerms) && !isEntityQuery && !aggressive)
            Add(["get_entity_geometry", "set_entity_common_properties"]);

        // Intent-specific tools are deliberately first so budget fitting never
        // discards the operation the user actually requested in favor of helpers.
        Add(CoreTools);

        var definitions = availableTools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        return priority.Concat(requested).Distinct(StringComparer.Ordinal)
            .Where(definitions.ContainsKey)
            .Select(name => definitions[name])
            .ToArray();
    }

    private static bool ContainsAny(string text, params string[] terms) => terms.Any(term => Matches(text, term));

    // English keywords match whole words (with common inflections), so "hole" is not "ole",
    // "context" is not "text" and "reset" is not "set". CJK keywords have no word separators
    // and keep substring matching.
    private static readonly string[] Inflections = ["", "s", "es", "d", "ed", "ing"];

    internal static bool Matches(string text, string term) =>
        IsAscii(term) ? FindWord(text, term).Index >= 0 : text.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static string RemoveTerm(string text, string term)
    {
        if (!IsAscii(term)) return text.Replace(term, " ", StringComparison.OrdinalIgnoreCase);
        for (var match = FindWord(text, term); match.Index >= 0; match = FindWord(text, term))
            text = string.Concat(text.AsSpan(0, match.Index), " ", text.AsSpan(match.Index + match.Length));
        return text;
    }

    private static (int Index, int Length) FindWord(string text, string term)
    {
        if (term.Length == 0) return (-1, 0);
        for (var index = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); index >= 0;
             index = text.IndexOf(term, index + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (index > 0 && IsWordCharacter(text[index - 1])) continue;
            var end = index + term.Length;
            foreach (var inflection in Inflections)
            {
                if (end + inflection.Length > text.Length ||
                    string.Compare(text, end, inflection, 0, inflection.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                var next = end + inflection.Length;
                if (next == text.Length || !IsWordCharacter(text[next])) return (index, term.Length + inflection.Length);
            }
        }
        return (-1, 0);
    }

    private static bool IsAscii(string value) => value.All(character => character < 128);

    private static bool IsWordCharacter(char character) => character < 128 && (char.IsLetterOrDigit(character) || character == '_');
}
