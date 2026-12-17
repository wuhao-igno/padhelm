using System.Diagnostics;
using System.Text;
using DeskMouse.SteamSync;

namespace DeskMouse.SteamSync.Tests;

internal static class Program
{
    private const string LocalSteamDir = @"C:\Program Files (x86)\Steam";
    private static readonly string BaselinePath = Path.Combine(LocalSteamDir, @"controller_base\desktop_neptune.vdf");

    private static readonly (string Input, string Action, string Binding, string Source, string VdfInput)[] ExpectedDefaults =
    {
        ("R1", "MouseButton:Left", "mouse_button LEFT", "switch", "right_bumper"),
        ("L1", "MouseButton:Right", "mouse_button RIGHT", "switch", "left_bumper"),
        ("A", "Key:Return", "key_press RETURN", "button_diamond", "button_a"),
        ("B", "Key:Escape", "key_press ESCAPE", "button_diamond", "button_b"),
        ("X", "Key:RightControl", "key_press RIGHT_CONTROL", "button_diamond", "button_x"),
        ("Y", "MouseButton:Middle", "mouse_button MIDDLE", "button_diamond", "button_y"),
        ("DPadUp", "Key:Up", "key_press UP_ARROW", "dpad", "dpad_north"),
        ("DPadDown", "Key:Down", "key_press DOWN_ARROW", "dpad", "dpad_south"),
        ("DPadLeft", "Key:Left", "key_press LEFT_ARROW", "dpad", "dpad_west"),
        ("DPadRight", "Key:Right", "key_press RIGHT_ARROW", "dpad", "dpad_east")
    };

    private static string? _tempRoot;
    private static int _assertionNumber;
    private static int _passed;
    private static readonly List<string> Failures = new();

    public static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine("DeskMouse.SteamSync 离线自检程序");
        var watch = Stopwatch.StartNew();

        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskMouse.SteamSync.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        try
        {
            RunParserBasicsTests();
            RunParserErrorTests();
            RunRealBaselineTests();
            RunTokenMapTests();
            RunProfileTests();
            RunGenerateTests();
            RunBuiltinFallbackTests();
            RunSyncTests();
            RunBlankTemplateTests();
            RunInspectSyntheticTests();
            RunSerialConfigSetInspectTests();
            RunDetectAndActualInspectTests();
        }
        catch (Exception ex)
        {
            Check(false, $"未捕获异常：{ex}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
                // 临时目录清理失败不影响测试结论。
            }
        }

        Console.WriteLine();
        if (Failures.Count == 0)
        {
            Console.WriteLine($"全部通过：{_passed} 条断言，耗时 {watch.ElapsedMilliseconds} ms。");
            return 0;
        }

        Console.WriteLine($"失败 {Failures.Count} 条（共 {_assertionNumber} 条断言）：");
        foreach (var failure in Failures)
        {
            Console.WriteLine("  - " + failure);
        }

        return 1;
    }

    // -----------------------------------------------------------------
    // 断言小工具
    // -----------------------------------------------------------------

    private static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine($"=== {title} ===");
    }

    private static void Check(bool condition, string description)
    {
        _assertionNumber++;
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  [通过 {_assertionNumber:D3}] {description}");
        }
        else
        {
            Failures.Add($"#{_assertionNumber:D3} {description}");
            Console.WriteLine($"  [失败 {_assertionNumber:D3}] {description}");
        }
    }

    private static void Equal<T>(T actual, T expected, string description)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected))
        {
            Check(true, description);
        }
        else
        {
            Check(false, $"{description}（期望 {FormatValue(expected)}，实际 {FormatValue(actual)}）");
        }
    }

    private static void Throws<TException>(Action action, string description)
        where TException : Exception
    {
        try
        {
            action();
            Check(false, $"{description}（但没有抛出 {typeof(TException).Name}）");
        }
        catch (TException)
        {
            Check(true, description);
        }
        catch (Exception ex)
        {
            Check(false, $"{description}（抛出 {ex.GetType().Name}：{ex.Message}）");
        }
    }

    private static string FormatValue<T>(T value) => value is null ? "null" : value.ToString() ?? "";

    // -----------------------------------------------------------------
    // 解析器
    // -----------------------------------------------------------------

    private static void RunParserBasicsTests()
    {
        Section("VdfParser：重复键、顺序、空块、转义、BOM 与注释");

        const string sample = """
// 文件头注释：解析时必须忽略
"controller_mappings"
{
	"title"		"重复键与转义测试 // 引号内不是注释"
	"binding"		"first"
	"group"
	{
		"id"		"0"
		"inputs"
		{
			"binding"		"a"
			"binding"		"b"
		}
	}
	"group"
	{
		"id"		"1"
	}
	"group"
	{
		"id"		"2"
	}
	"binding"		"second"
	"binding"		"third"
	"empty_block"
	{
	}
	"one_line_empty_block" { }
}
""";

        var root = VdfParser.Parse(sample);
        Equal(root.Key, "controller_mappings", "根节点键名为 controller_mappings");
        Equal(root.Children.Count, 9, "注释不产生节点，根下直接子节点为 9 个");
        Equal(root.GetScalar("title"), "重复键与转义测试 // 引号内不是注释", "引号内的 // 不被当成注释");

        var groups = root.FindAll("group").ToList();
        Equal(groups.Count, 3, "三个同名 group 全部保留（不是 Dictionary 覆盖）");
        Equal(
            string.Join(",", groups.Select(group => group.GetScalar("id"))),
            "0,1,2",
            "重复 group 的原始顺序为 0,1,2");

        Equal(
            string.Join("|", root.FindAll("binding").Select(node => node.Value)),
            "first|second|third",
            "根下三个同名 binding 的值与顺序完整保留");
        Equal(
            string.Join(",", groups[0].FindBlock("inputs")!.FindAll("binding").Select(node => node.Value)),
            "a,b",
            "嵌套块中同名 binding 也按顺序全部保留");

        var emptyBlock = root.Find("empty_block");
        Check(emptyBlock is not null && emptyBlock.IsBlock && emptyBlock.Children.Count == 0, "多行空块解析为空块");
        var oneLineEmpty = root.Find("one_line_empty_block");
        Check(oneLineEmpty is not null && oneLineEmpty.IsBlock && oneLineEmpty.Children.Count == 0, "单行空块解析为空块");
        Equal(root.GetScalar("empty_block"), null, "块节点的 GetScalar 返回 null（不会与空字符串标量混淆）");

        var serialized = VdfParser.Serialize(root);
        Check(serialized.Contains("\"empty_block\"\n\t{\n\t}"), "空块序列化为标准缩进的空花括号");
        Equal(CountOccurrences(serialized, "\"group\""), 3, "序列化结果仍写出三个 group");
        Equal(CountOccurrences(serialized, "\"binding\""), 5, "序列化结果写出全部五个 binding（3 个根级 + 2 个嵌套）");
        Check(
            serialized.IndexOf("\"first\"", StringComparison.Ordinal) <
            serialized.IndexOf("\"second\"", StringComparison.Ordinal) &&
            serialized.IndexOf("\"second\"", StringComparison.Ordinal) <
            serialized.IndexOf("\"third\"", StringComparison.Ordinal),
            "序列化结果保持 binding 的原始先后顺序");

        var reparsed = VdfParser.Parse(serialized);
        Check(reparsed.DeepEquals(root), "解析 → 序列化 → 再解析的 AST 深度等价（DeepEquals）");
        Equal(VdfParser.Serialize(reparsed), serialized, "再次序列化与第一次完全一致（幂等）");

        var clone = root.Clone();
        clone.FindAll("binding").First().Value = "changed";
        Equal(root.FindAll("binding").First().Value, "first", "Clone 与原 AST 相互独立");
        Check(!clone.DeepEquals(root), "修改克隆后 DeepEquals 为 false");

        const string escapedSample = """
"root"
{
	"quoted"		"say \"hi\" and \\ slash"
	"empty"		""
	"commented"		"http://example/a // not comment"
	"unquoted"		hello-world
	"slashy"		"a\\b"
	// 这一行是注释，应该被忽略
	"multi"		"line1\nline2"
	"block_comment_target"		"ok" /* 块注释 */
}
""";
        var escapedRoot = VdfParser.Parse(escapedSample);
        Equal(escapedRoot.GetScalar("quoted"), "say \"hi\" and \\ slash", "\\\" 与 \\\\ 转义解析正确");
        Equal(escapedRoot.GetScalar("empty"), "", "空字符串值仍是标量");
        Equal(escapedRoot.GetScalar("commented"), "http://example/a // not comment", "含 // 的引号值原样保留");
        Equal(escapedRoot.GetScalar("unquoted"), "hello-world", "未加引号的 token 可解析");
        Equal(escapedRoot.GetScalar("slashy"), "a\\b", "值为单个反斜杠的转义解析正确");
        Equal(escapedRoot.GetScalar("multi"), "line1\nline2", "\\n 转义解析为换行");
        Equal(escapedRoot.GetScalar("block_comment_target"), "ok", "行尾块注释被忽略且不污染值");

        var escapedSerialized = VdfParser.Serialize(escapedRoot);
        Check(escapedSerialized.Contains("\\\"hi\\\""), "序列化把值里的双引号重新转义为 \\\"");
        Check(VdfParser.Parse(escapedSerialized).DeepEquals(escapedRoot), "含转义字符的 AST 往返 DeepEquals");

        var bomRoot = VdfParser.Parse("\uFEFF" + "\"root\" { \"k\" \"v\" }");
        Equal(bomRoot.GetScalar("k"), "v", "Parse 对字符串开头的 U+FEFF BOM 容错");

        var bomFile = Path.Combine(_tempRoot!, "bom-test.vdf");
        File.WriteAllText(bomFile, "\"root\"\n{\n\t\"k\"\t\t\"v\"\n}\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var bomBytes = File.ReadAllBytes(bomFile);
        Check(
            bomBytes.Length >= 3 && bomBytes[0] == 0xEF && bomBytes[1] == 0xBB && bomBytes[2] == 0xBF,
            "测试用 BOM 文件确实带 UTF-8 BOM 字节");
        Equal(VdfParser.ParseFile(bomFile).GetScalar("k"), "v", "ParseFile 读取带 BOM 的 UTF-8 文件成功");

        var commentOnly = VdfParser.ParseDocument("// 只有注释\n/* 还有块注释 */\n");
        Equal(commentOnly.Roots.Count, 0, "只有注释的文档解析为 0 个根节点");
        var multiRootDoc = VdfParser.ParseDocument("\"a\" { \"x\" \"1\" }\n\"b\" {}\n");
        Equal(multiRootDoc.Roots.Count, 2, "ParseDocument 支持多个根节点");
        Equal(
            VdfParser.ParseDocument(VdfParser.SerializeDocument(multiRootDoc)).Roots.Count,
            2,
            "多根文档的序列化往返仍是两个根节点");
    }

    private static void RunParserErrorTests()
    {
        Section("VdfParser：错误处理");

        try
        {
            VdfParser.Parse("\"root\" {\n\t\"a\" \"b\"\n");
            Check(false, "缺少右花括号应抛出 VdfParseException");
        }
        catch (VdfParseException ex)
        {
            Check(ex.Line == 1 && ex.Column == 1, $"缺少右花括号的异常带 1 起始行列号（{ex.Message}）");
            Check(ex.Message.Contains("缺少对应的右花括号"), "缺少右花括号的错误消息为中文且说明原因");
        }

        try
        {
            VdfParser.Parse("\"root\" { \"a\" \"未闭合 }");
            Check(false, "未闭合引号应抛出 VdfParseException");
        }
        catch (VdfParseException ex)
        {
            Check(ex.Message.Contains("未闭合"), "未闭合引号的错误消息说明字符串未闭合");
        }

        Throws<VdfParseException>(
            () => VdfParser.Parse("\"root\" { \"a\" \"b\" \"c\" }"),
            "键缺少值或块时抛出 VdfParseException");
        Throws<VdfParseException>(() => VdfParser.Parse("   // 只有注释\n"), "空文档 Parse 抛出 VdfParseException");
        Throws<VdfParseException>(
            () => VdfParser.Parse("\"a\" {}\n\"b\" {}"),
            "多根文档用 Parse 会抛出 VdfParseException（提示改用 ParseDocument）");
        Throws<VdfParseException>(() => VdfParser.Parse("\"root\" { } }"), "根层级多余右花括号抛出 VdfParseException");
        Throws<VdfParseException>(() => VdfParser.Parse("/* 未闭合的块注释"), "未闭合块注释抛出 VdfParseException");
    }

    private static void RunRealBaselineTests()
    {
        Section("本机真实 desktop_neptune.vdf 只读解析");

        if (!File.Exists(BaselinePath))
        {
            Console.WriteLine($"  [跳过] 本机不存在 {BaselinePath}");
            return;
        }

        var root = VdfParser.ParseFile(BaselinePath);
        Equal(root.Key, "controller_mappings", "desktop_neptune.vdf 根节点为 controller_mappings");

        var groups = root.FindAll("group").ToList();
        Check(groups.Count > 10, $"真实基线零报错解析且 group 数 > 10（实际 {groups.Count}）");
        Equal(groups.Count, 27, "真实基线的 group 数保持 27");
        Equal(root.FindAll("preset").Count(), 2, "真实基线的 preset 数保持 2");
        Equal(root.Descendants().Count(node => node.Key == "binding"), 58, "真实基线含 58 个 binding 节点（含重复键）");
        Equal(root.Descendants().Count(node => node.Key == "Full_Press"), 45, "真实基线含 45 个 Full_Press 块");
        Equal(root.GetScalar("controller_type"), "controller_neptune", "真实基线 controller_type 为 controller_neptune");
        Equal(groups.Select(group => group.GetScalar("id")).Distinct().Count(), 27, "真实基线 27 个 group id 互不重复");

        var roundtripped = VdfParser.Parse(VdfParser.Serialize(root));
        Check(roundtripped.DeepEquals(root), "真实基线全量 AST 往返序列化完全等价（重复键与顺序保留）");

        var baseDir = Path.GetDirectoryName(BaselinePath)!;
        var files = Directory.GetFiles(baseDir, "*.vdf", SearchOption.AllDirectories);
        Check(files.Length >= 50, $"controller_base 下有足量真实 VDF 样本（{files.Length} 个）");

        var parseFailures = new List<string>();
        foreach (var file in files)
        {
            try
            {
                var parsed = VdfParser.ParseFile(file);
                if (string.IsNullOrEmpty(parsed.Key))
                {
                    parseFailures.Add(Path.GetFileName(file) + "：根节点为空");
                }
            }
            catch (Exception ex)
            {
                parseFailures.Add(Path.GetFileName(file) + "：" + ex.Message);
            }
        }

        Check(parseFailures.Count == 0, $"controller_base 下全部 {files.Length} 个真实 VDF 均只读解析成功");
        if (parseFailures.Count > 0)
        {
            foreach (var failure in parseFailures.Take(10))
            {
                Console.WriteLine("    [解析失败] " + failure);
            }
        }
    }

    // -----------------------------------------------------------------
    // Token 表与 DTO
    // -----------------------------------------------------------------

    private static void RunTokenMapTests()
    {
        Section("SteamKeyTokenMap：规范动作 ↔ VDF binding");

        Check(
            SteamKeyTokenMap.TryGetKeyPressToken("RightControl", out var rightControlToken),
            "规范键名 RightControl 可查询 key_press token");
        Equal(rightControlToken, "RIGHT_CONTROL", "右 Ctrl 的准确 token 是 RIGHT_CONTROL");
        Equal(SteamKeyTokenMap.KeyNameToToken["RightControl"], "RIGHT_CONTROL", "KeyNameToToken[RightControl]");
        Check(
            !SteamKeyTokenMap.KeyNameToToken.ContainsKey("RightCtrl") &&
            !SteamKeyTokenMap.KeyNameToToken.ContainsKey("RCTRL"),
            "RIGHT_CTRL / RCTRL 不是本库接受的规范键名");
        Check(
            !SteamKeyTokenMap.TokenToKeyName.ContainsKey("RIGHT_CTRL") &&
            !SteamKeyTokenMap.TokenToKeyName.ContainsKey("RCTRL"),
            "RIGHT_CTRL / RCTRL 不是 Steam 键表 token");
        Equal(SteamKeyTokenMap.MapAction("Key:RightControl"), "key_press RIGHT_CONTROL", "Key:RightControl → key_press RIGHT_CONTROL");
        Check(
            SteamKeyTokenMap.TryMapAction("key:rightcontrol", out var caseInsensitiveBinding) &&
            caseInsensitiveBinding == "key_press RIGHT_CONTROL",
            "规范动作查表忽略大小写且返回标准 binding");
        Equal(SteamKeyTokenMap.MapAction("Key:Return"), "key_press RETURN", "Key:Return → key_press RETURN");
        Equal(SteamKeyTokenMap.MapAction("Key:Escape"), "key_press ESCAPE", "Key:Escape → key_press ESCAPE");
        Equal(SteamKeyTokenMap.MapAction("Key:Up"), "key_press UP_ARROW", "Key:Up → key_press UP_ARROW");
        Equal(SteamKeyTokenMap.MapAction("Key:Down"), "key_press DOWN_ARROW", "Key:Down → key_press DOWN_ARROW");
        Equal(SteamKeyTokenMap.MapAction("Key:Left"), "key_press LEFT_ARROW", "Key:Left → key_press LEFT_ARROW");
        Equal(SteamKeyTokenMap.MapAction("Key:Right"), "key_press RIGHT_ARROW", "Key:Right → key_press RIGHT_ARROW");
        Equal(SteamKeyTokenMap.MapAction("MouseButton:Left"), "mouse_button LEFT", "MouseButton:Left → mouse_button LEFT");
        Equal(SteamKeyTokenMap.MapAction("MouseButton:Right"), "mouse_button RIGHT", "MouseButton:Right → mouse_button RIGHT");
        Equal(SteamKeyTokenMap.MapAction("MouseButton:Middle"), "mouse_button MIDDLE", "MouseButton:Middle → mouse_button MIDDLE");
        Equal(SteamKeyTokenMap.MapAction("MouseButton:Back"), "mouse_button BACK", "MouseButton:Back → mouse_button BACK（真实 413080 布局实查）");
        Equal(SteamKeyTokenMap.MapAction("MouseButton:Forward"), "mouse_button FORWARD", "MouseButton:Forward → mouse_button FORWARD（真实 413080 布局实查）");
        Equal(SteamKeyTokenMap.MapAction("MouseWheel:ScrollUp"), "mouse_wheel SCROLL_UP", "MouseWheel:ScrollUp → mouse_wheel SCROLL_UP");
        Equal(SteamKeyTokenMap.MapAction("MouseWheel:ScrollDown"), "mouse_wheel SCROLL_DOWN", "MouseWheel:ScrollDown → mouse_wheel SCROLL_DOWN");

        foreach (var (input, action, binding, _, _) in ExpectedDefaults)
        {
            Equal(SteamKeyTokenMap.MapAction(action), binding, $"默认槽位 {input} 的规范动作 {action} → {binding}");
        }

        Check(
            SteamKeyTokenMap.TryMapBinding("key_press RIGHT_CONTROL", out var canonicalRightCtrl) &&
            canonicalRightCtrl == "Key:RightControl",
            "反向查表 key_press RIGHT_CONTROL → Key:RightControl");
        Check(
            SteamKeyTokenMap.TryMapBinding("mouse_button LEFT", out var canonicalLeft) &&
            canonicalLeft == "MouseButton:Left",
            "反向查表 mouse_button LEFT → MouseButton:Left");
        Check(
            SteamKeyTokenMap.TryMapBinding("mouse_wheel SCROLL_DOWN", out var canonicalScroll) &&
            canonicalScroll == "MouseWheel:ScrollDown",
            "反向查表 mouse_wheel SCROLL_DOWN → MouseWheel:ScrollDown");
        Check(
            SteamKeyTokenMap.TryMapBinding("key_press LEFT_ALT, Alt-Tab", out var labeled) &&
            labeled == "Key:LeftAlt",
            "反向查表允许 VDF 的逗号显示标签（LEFT_ALT, Alt-Tab）");
        Check(
            SteamKeyTokenMap.TryMapBinding("  key_press   RETURN  ", out var whitespaceTolerant) &&
            whitespaceTolerant == "Key:Return",
            "反向查表容忍多余空白");
        Check(
            SteamKeyTokenMap.TryMapBinding("key_press LEFT_ALT #232323 #E4E4E4", out var colorLabeled) &&
            colorLabeled == "Key:LeftAlt",
            "反向查表允许真实 413080 布局里的 #RRGGBB 颜色标注后缀");

        var roundtripMismatches = 0;
        foreach (var pair in SteamKeyTokenMap.CanonicalActionToBinding)
        {
            if (!SteamKeyTokenMap.TryMapBinding(pair.Value, out var back) || back != pair.Key)
            {
                roundtripMismatches++;
            }
        }

        Equal(roundtripMismatches, 0, $"全部 {SteamKeyTokenMap.CanonicalActionToBinding.Count} 条 Exact 映射双向往返一致");
        Check(SteamKeyTokenMap.CanonicalActionToBinding.Count >= 50, "Exact 映射表规模 >= 50");
        Equal(
            SteamKeyTokenMap.BindingToCanonicalAction.Count,
            SteamKeyTokenMap.CanonicalActionToBinding.Count,
            "Exact 正反表条目数一致");
        Check(
            SteamKeyTokenMap.NonExactMappings.Count >= 4 &&
            SteamKeyTokenMap.NonExactMappings.All(mapping => mapping.Kind != SteamKeyMappingKind.Exact),
            $"NonExactMappings 列出 {SteamKeyTokenMap.NonExactMappings.Count} 个有损 / 不支持项");

        Check(
            SteamKeyTokenMap.TryDescribe("Key:Enter", out var enterMapping) &&
            enterMapping.Kind == SteamKeyMappingKind.Lossy &&
            enterMapping.VdfBinding == "key_press RETURN",
            "Key:Enter 被明确标记为有损项（归一到 RETURN）");
        Check(
            SteamKeyTokenMap.TryDescribe("Key:Esc", out var escMapping) &&
            escMapping.Kind == SteamKeyMappingKind.Lossy,
            "Key:Esc 被明确标记为有损项");
        Check(
            SteamKeyTokenMap.TryDescribe("Key:Pause", out var pauseMapping) &&
            pauseMapping.Kind == SteamKeyMappingKind.Unsupported &&
            pauseMapping.VdfBinding is null,
            "Key:Pause 被明确标记为不支持项");
        Check(
            SteamKeyTokenMap.TryDescribe("MouseButton:Back", out var backMapping) &&
            backMapping.Kind == SteamKeyMappingKind.Exact,
            "MouseButton:Back 是 Exact 项（本机 413080 真实布局已证实 mouse_button BACK）");
        Check(
            SteamKeyTokenMap.TryDescribe("Key:ContextMenu", out var contextMenuMapping) &&
            contextMenuMapping.Kind == SteamKeyMappingKind.Unsupported,
            "Key:ContextMenu 被明确标记为不支持项");
        Check(!SteamKeyTokenMap.TryMapAction("Key:Enter", out _), "有损项不会被 TryMapAction 接受写入");
        Check(!SteamKeyTokenMap.TryMapAction("Key:Pause", out _), "不支持项不会被 TryMapAction 接受写入");
        Check(!SteamKeyTokenMap.TryMapAction("mouse_button LEFT", out _), "VDF binding 字符串不能当规范动作写入");
        Check(!SteamKeyTokenMap.TryMapBinding("key_press FOO", out _), "未知 VDF binding 反向查表返回 false");
        Throws<ArgumentException>(() => SteamKeyTokenMap.MapAction("Key:Enter"), "对 Key:Enter 调用 MapAction 抛出 ArgumentException");
        Throws<ArgumentException>(() => SteamKeyTokenMap.MapAction("Key:不存在的键"), "未知规范动作 MapAction 抛出 ArgumentException");
        Throws<ArgumentException>(() => SteamKeyTokenMap.MapBinding("key_press FOO"), "未知 binding MapBinding 抛出 ArgumentException");
    }

    private static void RunProfileTests()
    {
        Section("SteamSyncProfile：默认配置 DTO");

        var profile = SteamSyncProfile.CreateDefault();
        Equal(profile.TemplateTitle, SteamSyncProfile.DefaultTemplateTitle, "默认 TemplateTitle 使用 DTO 常量");
        Equal(profile.ControllerType, "controller_triton", "默认 ControllerType 为 controller_triton");
        Equal(profile.Bindings.Count, 10, "默认 Bindings 恰好包含 10 个槽位");
        Equal(
            string.Join(",", SteamSyncProfile.BindingInputNames),
            "R1,L1,A,B,X,Y,DPadUp,DPadDown,DPadLeft,DPadRight",
            "BindingInputNames 的槽位顺序与约定一致");

        foreach (var (input, action, _, _, _) in ExpectedDefaults)
        {
            Equal(profile.Bindings[input], action, $"默认 Bindings[{input}] = {action}");
        }

        Equal(profile.LeftTrackpadMode, SteamTrackpadMode.ScrollWheel2D, "默认 LeftTrackpadMode 为 2D 滚轮");
        Equal(profile.RightTrackpadMode, SteamTrackpadMode.Mouse, "默认 RightTrackpadMode 为鼠标");

        var other = SteamSyncProfile.CreateDefault();
        other.Bindings["A"] = "Key:Tab";
        Equal(profile.Bindings["A"], "Key:Return", "两个默认实例的 Bindings 字典互不共享");

        var clone = profile.Clone();
        clone.Bindings["A"] = "Key:Tab";
        Equal(profile.Bindings["A"], "Key:Return", "Clone 的 Bindings 字典与原对象相互独立");
        Equal(profile.TemplateTitle, clone.TemplateTitle, "Clone 保留 TemplateTitle");
    }

    // -----------------------------------------------------------------
    // 生成
    // -----------------------------------------------------------------

    private static void RunGenerateTests()
    {
        Section("GenerateTritonTemplateVdf：一期默认配置 + 本机真实基线");

        var profile = SteamSyncProfile.CreateDefault();
        var baselineExists = File.Exists(BaselinePath);
        var baselineArg = baselineExists ? BaselinePath : Path.Combine(_tempRoot!, "不存在的基线.vdf");
        var baselineRoot = baselineExists ? VdfParser.ParseFile(BaselinePath) : null;

        var generatedText = SteamVdfSyncService.GenerateTritonTemplateVdf(profile, baselineArg);
        var root = VdfParser.Parse(generatedText);

        Equal(root.Key, "controller_mappings", "生成结果根节点为 controller_mappings");
        Equal(root.GetScalar("controller_type"), "controller_triton", "生成结果 controller_type = controller_triton");
        Equal(root.GetScalar("title"), profile.TemplateTitle, "生成结果 title 等于 profile.TemplateTitle");

        foreach (var (input, _, binding, source, vdfInput) in ExpectedDefaults)
        {
            Equal(
                ReadFullPressBinding(root, source, vdfInput),
                binding,
                $"生成后 Default 的 {input}（{vdfInput}）Full_Press binding = {binding}");
        }

        Equal(ReadTrackpadMode(root, "left_trackpad"), "scrollwheel", "Default 左触摸板 mode = scrollwheel（2D 滚轮）");
        Equal(ReadTrackpadMode(root, "right_trackpad"), "absolute_mouse", "Default 右触摸板 mode = absolute_mouse（鼠标）");
        Check(
            root.FindAll("preset").Any(preset => preset.GetScalar("name") == "Default"),
            "生成结果仍有 Default 预设");
        Check(
            root.FindAll("preset").Any(preset => preset.GetScalar("name") == "Preset_1000001"),
            "生成结果仍保留 Gamepad 预设（Preset_1000001）");
        Check(
            root.FindBlock("actions")?.FindBlock("Preset_1000001")?.GetScalar("title") == "Gamepad",
            "生成结果 actions 中的 Gamepad 动作集仍在");
        Check(generatedText.EndsWith("}\n", StringComparison.Ordinal), "生成文本以标准缩进闭合花括号结束");

        if (baselineExists)
        {
            Equal(
                SteamVdfSyncService.GenerateTritonTemplateVdf(profile, null),
                generatedText,
                "baselineVdfPath 为 null 时自动优先读取本机 desktop_neptune.vdf");
        }

        Equal(
            SteamVdfSyncService.GenerateTritonTemplateVdf(profile, baselineArg),
            generatedText,
            "同一配置重复生成的文本确定性一致");

        if (baselineRoot is not null)
        {
            Equal(
                root.FindAll("group").Count(),
                baselineRoot.FindAll("group").Count(),
                "生成后 group 总数与基线一致（未新增/丢失 group）");
            Equal(
                root.FindAll("preset").Count(),
                baselineRoot.FindAll("preset").Count(),
                "生成后 preset 总数与基线一致");
            Equal(
                string.Join(",", root.FindAll("group").Select(group => group.GetScalar("id"))),
                string.Join(",", baselineRoot.FindAll("group").Select(group => group.GetScalar("id"))),
                "生成后全部 group id 及其顺序与基线一致");
            Equal(
                string.Join(",", root.FindAll("preset").Select(preset => preset.GetScalar("name"))),
                string.Join(",", baselineRoot.FindAll("preset").Select(preset => preset.GetScalar("name"))),
                "生成后 preset 名称与顺序与基线一致");
            Equal(
                root.Descendants().Count(node => node.Key == "binding"),
                baselineRoot.Descendants().Count(node => node.Key == "binding"),
                "生成后 binding 节点总数与基线一致（58 个重复键未丢失）");
            Equal(
                root.Descendants().Count(node => node.Key == "Full_Press"),
                baselineRoot.Descendants().Count(node => node.Key == "Full_Press"),
                "生成后 Full_Press 块总数与基线一致（45 个）");

            Check(
                root.FindBlock("actions")!.DeepEquals(baselineRoot.FindBlock("actions")),
                "actions 块（Desktop 与 Gamepad 动作集定义）与基线 DeepEquals");
            Check(
                root.FindBlock("settings")!.DeepEquals(baselineRoot.FindBlock("settings")),
                "根 settings 块与基线 DeepEquals");
            Check(
                FindDefaultPreset(root).FindBlock("group_source_bindings")!
                    .DeepEquals(FindDefaultPreset(baselineRoot).FindBlock("group_source_bindings")),
                "Default 预设的 group_source_bindings 与基线 DeepEquals");

            var baselineGamepad = GetPresetGroups(baselineRoot, "Preset_1000001");
            var generatedGamepad = GetPresetGroups(root, "Preset_1000001");
            var gamepadEqual = baselineGamepad.Count == generatedGamepad.Count &&
                               baselineGamepad.Zip(generatedGamepad).All(pair => pair.First.DeepEquals(pair.Second));
            Check(gamepadEqual, $"Gamepad 预设的 {baselineGamepad.Count} 个 group 与基线逐节点 DeepEquals");

            Equal(
                ReadFullPressBinding(root, "switch", "button_escape"),
                ReadFullPressBinding(baselineRoot, "switch", "button_escape"),
                "Default switches 的 button_escape 绑定未被改动");
            Equal(ReadFullPressBinding(root, "switch", "button_escape"), "key_press ESCAPE", "button_escape 仍为 key_press ESCAPE");
            Equal(ReadFullPressBinding(root, "switch", "button_menu"), "key_press TAB", "button_menu 仍为 key_press TAB");

            Check(
                FindGroupById(root, "4").DeepEquals(FindGroupById(baselineRoot, "4")),
                "Default 的 left_trigger group（id 4）与基线 DeepEquals");
            Check(
                FindGroupById(root, "5").DeepEquals(FindGroupById(baselineRoot, "5")),
                "Default 的 right_trigger group（id 5）与基线 DeepEquals");
            Check(
                FindGroupById(root, "26").DeepEquals(FindGroupById(baselineRoot, "26")),
                "Default 左触摸板 group（id 26）未变化时与基线 DeepEquals");
            Check(
                FindGroupById(root, "14").DeepEquals(FindGroupById(baselineRoot, "14")),
                "Default 右触摸板 group（id 14）未变化时与基线 DeepEquals");
        }

        Section("GenerateTritonTemplateVdf：非默认触摸板模式与非法配置");

        var swapped = profile.Clone();
        swapped.LeftTrackpadMode = SteamTrackpadMode.Mouse;
        swapped.RightTrackpadMode = SteamTrackpadMode.ScrollWheel2D;
        var swappedRoot = VdfParser.Parse(SteamVdfSyncService.GenerateTritonTemplateVdf(swapped, baselineArg));
        var leftMouseGroup = GetActiveGroup(swappedRoot, "left_trackpad");
        var rightScrollGroup = GetActiveGroup(swappedRoot, "right_trackpad");
        Equal(leftMouseGroup.GetScalar("mode"), "absolute_mouse", "LeftTrackpadMode=Mouse → VDF mode absolute_mouse");
        Equal(rightScrollGroup.GetScalar("mode"), "scrollwheel", "RightTrackpadMode=ScrollWheel2D → VDF mode scrollwheel");
        Check(
            leftMouseGroup.FindBlock("inputs")?.FindBlock("click")?.FindBlock("activators") is not null,
            "切换为鼠标后左触摸板 group 有 click 输入");
        Equal(
            ReadFullPressOrSoftBinding(leftMouseGroup.FindBlock("inputs")!, "click"),
            "mouse_button LEFT",
            "切换为鼠标后左触摸板 click 绑定为 mouse_button LEFT");
        Check(
            rightScrollGroup.FindBlock("inputs")?.Find("scroll_clockwise") is not null &&
            rightScrollGroup.FindBlock("inputs")?.Find("scroll_counterclockwise") is not null,
            "切换为滚动轮后右触摸板 group 重建了 scroll_clockwise / scroll_counterclockwise 输入");
        Equal(
            rightScrollGroup.FindBlock("inputs")!.Find("scroll_clockwise")!
                .FindBlock("activators")!.FindBlock("Full_Press")!.FindBlock("bindings")!.GetScalar("binding"),
            "mouse_wheel SCROLL_DOWN",
            "切换为滚动轮后 scroll_clockwise 绑定为 mouse_wheel SCROLL_DOWN");

        var disabled = profile.Clone();
        disabled.LeftTrackpadMode = SteamTrackpadMode.Disabled;
        disabled.RightTrackpadMode = SteamTrackpadMode.Disabled;
        var disabledRoot = VdfParser.Parse(SteamVdfSyncService.GenerateTritonTemplateVdf(disabled, baselineArg));
        Equal(GetActiveGroup(disabledRoot, "left_trackpad").GetScalar("mode"), "disabled", "LeftTrackpadMode=Disabled → VDF mode disabled");
        Equal(GetActiveGroup(disabledRoot, "right_trackpad").GetScalar("mode"), "disabled", "RightTrackpadMode=Disabled → VDF mode disabled");

        var guessedRightCtrl = profile.Clone();
        guessedRightCtrl.Bindings["X"] = "Key:RightCtrl";
        Throws<ArgumentException>(
            () => SteamVdfSyncService.GenerateTritonTemplateVdf(guessedRightCtrl, baselineArg),
            "猜测的 Key:RightCtrl 会被拒绝（避免写坏右 Ctrl）");

        var missingSlot = profile.Clone();
        missingSlot.Bindings.Remove("Y");
        Throws<ArgumentException>(
            () => SteamVdfSyncService.GenerateTritonTemplateVdf(missingSlot, baselineArg),
            "Bindings 缺少槽位时生成抛出 ArgumentException");

        var unknownSlot = profile.Clone();
        unknownSlot.Bindings["R2"] = "Key:F1";
        Throws<ArgumentException>(
            () => SteamVdfSyncService.GenerateTritonTemplateVdf(unknownSlot, baselineArg),
            "Bindings 含未知槽位时生成抛出 ArgumentException");

        var emptyTitle = profile.Clone();
        emptyTitle.TemplateTitle = " ";
        Throws<ArgumentException>(
            () => SteamVdfSyncService.GenerateTritonTemplateVdf(emptyTitle, baselineArg),
            "TemplateTitle 为空时生成抛出 ArgumentException");

        var wrongController = profile.Clone();
        wrongController.ControllerType = "controller_neptune";
        Throws<ArgumentException>(
            () => SteamVdfSyncService.GenerateTritonTemplateVdf(wrongController, baselineArg),
            "ControllerType 不是 controller_triton 时生成抛出 ArgumentException");
    }

    private static void RunBuiltinFallbackTests()
    {
        Section("GenerateTritonTemplateVdf：无 baseline 时回退内置最小合法基线");

        var profile = SteamSyncProfile.CreateDefault();
        var missingPath = Path.Combine(_tempRoot!, "missing-baseline.vdf");
        var text = SteamVdfSyncService.GenerateTritonTemplateVdf(profile, missingPath);
        Check(!File.Exists(missingPath), "baselineVdfPath 不存在时不会创建该文件");
        Check(text.Length > 1000, "内置基线生成的 VDF 文本非空且足够完整");
        var root = VdfParser.Parse(text);

        Equal(root.GetScalar("controller_type"), "controller_triton", "内置回退生成 controller_type = controller_triton");
        Equal(root.GetScalar("title"), profile.TemplateTitle, "内置回退生成 title = profile.TemplateTitle");
        Equal(root.FindAll("group").Count(), 10, "内置最小基线含 10 个 group");
        Equal(root.FindAll("preset").Count(), 2, "内置最小基线含 Default 与 Gamepad 两个 preset");
        Equal(FindDefaultPreset(root).GetScalar("name"), "Default", "内置基线 Default 预设存在");

        foreach (var (input, _, binding, source, vdfInput) in ExpectedDefaults)
        {
            Equal(
                ReadFullPressBinding(root, source, vdfInput),
                binding,
                $"内置回退生成的 {input}（{vdfInput}）= {binding}");
        }

        Equal(ReadTrackpadMode(root, "left_trackpad"), "scrollwheel", "内置回退左触摸板 mode = scrollwheel");
        Equal(ReadTrackpadMode(root, "right_trackpad"), "absolute_mouse", "内置回退右触摸板 mode = absolute_mouse");

        var gamepadGroups = GetPresetGroups(root, "Preset_1000001");
        Equal(gamepadGroups.Count, 5, "内置回退保留 Gamepad 的 5 个 group");
        Check(
            gamepadGroups.Any(group =>
                group.FindBlock("inputs")?.FindBlock("button_a")?
                    .FindBlock("activators")!.FindBlock("Full_Press")!
                    .FindBlock("bindings")!.GetScalar("binding") == "xinput_button A"),
            "内置回退的 Gamepad button_a 仍为 xinput_button A");
        Check(VdfParser.Parse(VdfParser.Serialize(root)).DeepEquals(root), "内置回退生成的 AST 往返 DeepEquals");
    }

    // -----------------------------------------------------------------
    // 同步（临时目录）
    // -----------------------------------------------------------------

    private static void RunSyncTests()
    {
        Section("SyncTemplateToSteam：临时目录 dryRun=true / 原子写入");

        var profile = SteamSyncProfile.CreateDefault();
        var steamRoot = Path.Combine(_tempRoot!, "sync-steam");
        Directory.CreateDirectory(steamRoot);
        var templateDir = Path.Combine(steamRoot, "controller_base", "templates");
        var expectedTarget = Path.GetFullPath(Path.Combine(templateDir, SteamVdfSyncService.DefaultTemplateFileName));

        Check(!Directory.Exists(Path.Combine(steamRoot, "controller_base")), "同步前临时 Steam 目录没有 controller_base（将走内置基线）");

        var dry = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: steamRoot);
        Check(dry.DryRun, "dryRun=true 的返回 DryRun=true");
        Check(!dry.Written, "dryRun=true 的返回 Written=false");
        Check(dry.Verified, "dryRun=true 也会在内存中校验生成文本，Verified=true");
        Equal(dry.TargetPath, expectedTarget, "TargetPath = <Steam>\\controller_base\\templates\\controller_triton_desk_mouse.vdf");
        Check(dry.GeneratedVdf.Contains("controller_mappings"), "dryRun 返回完整 GeneratedVdf 预览");
        Check(dry.DiffSummary.Contains("controller_type") && dry.DiffSummary.Contains("title"), "dryRun 的 DiffSummary 含字段差异");
        Check(
            dry.DiffSummary.Contains("[绑定]") &&
            dry.DiffSummary.Contains("RIGHT_CONTROL") &&
            dry.DiffSummary.Contains("mouse_button LEFT"),
            "DiffSummary 逐项列出绑定差异及其前后值");
        Check(dry.BaselineSource.Contains("内置最小合法基线"), "临时目录无基线时 BaselineSource 标明内置基线");
        Check(dry.Warnings.Any(warning => warning.Contains("内置最小合法基线")), "回退内置基线时 Warnings 明确告知");
        Check(dry.NextStepGuide.Count >= 3, "NextStepGuide 提供至少 3 步 Steam UI 操作指引");
        Check(dry.NextStepGuide.Any(step => step.Contains(profile.TemplateTitle)), "NextStepGuide 提到要选择的模板标题");
        Check(dry.NextStepGuide.Any(step => step.Contains("413080")), "NextStepGuide 说明不碰 413080 autosave");
        Check(!File.Exists(dry.TargetPath), "dryRun=true 后目标文件不存在");
        Check(!Directory.Exists(Path.Combine(steamRoot, "controller_base")), "dryRun=true 不创建 controller_base / templates 目录");

        Equal(dry.AppliedBindings.Count, 10, "dryRun 返回 10 个 AppliedBindings");
        var dryApplied = dry.AppliedBindings.ToDictionary(binding => binding.Input, StringComparer.Ordinal);
        foreach (var (input, action, binding, source, vdfInput) in ExpectedDefaults)
        {
            var ok = dryApplied.TryGetValue(input, out var applied) &&
                     applied.BindingText == binding &&
                     applied.CanonicalAction == action &&
                     applied.Source == source &&
                     applied.VdfInput == vdfInput;
            Check(ok, $"AppliedBindings[{input}] 记录 source/vdfInput/canonical/binding 完整正确");
        }

        Equal(dry.AppliedTrackpadModes.Count, 2, "返回两个 AppliedTrackpadModes");
        Equal(
            dry.AppliedTrackpadModes.First(mode => mode.Trackpad == "LeftTrackpad").VdfMode,
            "scrollwheel",
            "左触摸板 AppliedTrackpadMode = scrollwheel");
        Equal(
            dry.AppliedTrackpadModes.First(mode => mode.Trackpad == "RightTrackpad").VdfMode,
            "absolute_mouse",
            "右触摸板 AppliedTrackpadMode = absolute_mouse");

        var write = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: false, steamDir: steamRoot);
        Check(write.Written, "dryRun=false 成功写入时 Written=true");
        Check(!write.DryRun, "正式写入返回 DryRun=false");
        Check(write.Verified, "正式写入重新解析校验通过，Verified=true");
        Equal(write.TargetPath, expectedTarget, "正式写入 TargetPath 与 dryRun 一致");
        Check(File.Exists(write.TargetPath), "正式写入后目标文件存在");
        Check(
            write.TargetPath.StartsWith(Path.GetFullPath(steamRoot), StringComparison.OrdinalIgnoreCase),
            "TargetPath 只在传入的临时 Steam 目录内");

        var filesAfterWrite = Directory.GetFiles(templateDir);
        Equal(filesAfterWrite.Length, 1, "templates 目录仅有一个输出文件，没有遗留临时文件");
        Equal(Path.GetFileName(filesAfterWrite[0]), SteamVdfSyncService.DefaultTemplateFileName, "输出文件名为 controller_triton_desk_mouse.vdf");

        var bytes = File.ReadAllBytes(write.TargetPath);
        Check(
            !(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF),
            "原子写入输出为无 BOM 的 UTF-8");

        var diskText = File.ReadAllText(write.TargetPath, new UTF8Encoding(false));
        Equal(diskText, write.GeneratedVdf, "落盘文本与返回的 GeneratedVdf 完全一致");

        var diskRoot = VdfParser.ParseFile(write.TargetPath);
        Check(diskRoot.DeepEquals(VdfParser.Parse(write.GeneratedVdf)), "重新解析落盘文件的 AST 与生成文本 DeepEquals");
        Equal(diskRoot.GetScalar("controller_type"), "controller_triton", "落盘文件 controller_type = controller_triton");
        Equal(diskRoot.GetScalar("title"), profile.TemplateTitle, "落盘文件 title 已写入");

        foreach (var (input, _, binding, source, vdfInput) in ExpectedDefaults)
        {
            Equal(ReadFullPressBinding(diskRoot, source, vdfInput), binding, $"落盘后 {input} 绑定正确：{binding}");
        }

        Equal(ReadTrackpadMode(diskRoot, "left_trackpad"), "scrollwheel", "落盘后左触摸板 mode = scrollwheel");
        Equal(ReadTrackpadMode(diskRoot, "right_trackpad"), "absolute_mouse", "落盘后右触摸板 mode = absolute_mouse");
        Check(
            Directory.GetFiles(templateDir).All(path => !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)),
            "原子写入后没有 .tmp 临时文件残留");

        Section("SyncTemplateToSteam：dryRun 不覆盖既有文件 / 正式写入可安全覆盖");

        var previewOnly = profile.Clone();
        previewOnly.TemplateTitle = "不得写入的预览标题";
        var beforeBytes = File.ReadAllBytes(write.TargetPath);
        var dryWithExisting = SteamVdfSyncService.SyncTemplateToSteam(previewOnly, dryRun: true, steamDir: steamRoot);
        Check(dryWithExisting.GeneratedVdf.Contains("不得写入的预览标题"), "目标已存在时 dryRun 生成的是新预览内容");
        Check(!dryWithExisting.Written, "目标已存在时 dryRun 仍返回 Written=false");
        Check(beforeBytes.SequenceEqual(File.ReadAllBytes(write.TargetPath)), "目标已存在时 dryRun=true 绝不改写文件");

        var overwriteProfile = profile.Clone();
        overwriteProfile.TemplateTitle = "Steam Controller 桌面鼠标（二次写入）";
        var overwrite = SteamVdfSyncService.SyncTemplateToSteam(overwriteProfile, dryRun: false, steamDir: steamRoot);
        Check(overwrite.Written && overwrite.Verified, "二次正式写入成功并通过校验");
        Equal(VdfParser.ParseFile(write.TargetPath).GetScalar("title"), overwriteProfile.TemplateTitle, "二次写入原子替换了 title");
        Check(VdfParser.ParseFile(write.TargetPath).DeepEquals(VdfParser.Parse(overwrite.GeneratedVdf)), "二次写入落盘 AST 与生成文本一致");
        Equal(Directory.GetFiles(templateDir).Length, 1, "二次覆盖后仍只有一个目标文件，无临时残留");

        var customDry = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: steamRoot, outputFileName: "custom_alt.vdf");
        Equal(Path.GetFileName(customDry.TargetPath), "custom_alt.vdf", "outputFileName 参数生效（custom_alt.vdf）");
        Check(!File.Exists(customDry.TargetPath), "自定义文件名的 dryRun 不创建文件");
        var customWrite = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: false, steamDir: steamRoot, outputFileName: "custom_alt.vdf");
        Check(customWrite.Written && File.Exists(customWrite.TargetPath), "自定义文件名正式写入成功");
        Check(File.Exists(write.TargetPath), "写入自定义文件名不会影响默认模板文件");
        Equal(Directory.GetFiles(templateDir).Length, 2, "默认模板与自定义模板共存，无临时残留");

        var noExt = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: steamRoot, outputFileName: "no_ext_name");
        Equal(Path.GetFileName(noExt.TargetPath), "no_ext_name.vdf", "outputFileName 不含扩展名时自动补 .vdf");

        Throws<ArgumentException>(
            () => SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: steamRoot, outputFileName: @"..\escape.vdf"),
            "outputFileName 含路径分隔符会被拒绝");
        Throws<ArgumentException>(
            () => SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: steamRoot, outputFileName: "sub/evil.vdf"),
            "outputFileName 含子目录会被拒绝");
        Check(!File.Exists(Path.Combine(steamRoot, "controller_base", "escape.vdf")), "被拒绝的输出名没有写出任何文件");
        Throws<DirectoryNotFoundException>(
            () => SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: Path.Combine(_tempRoot!, "不存在-steam")),
            "传入不存在的 steamDir 抛出 DirectoryNotFoundException");

        if (File.Exists(BaselinePath))
        {
            Section("SyncTemplateToSteam：优先使用 <Steam>\\controller_base\\desktop_neptune.vdf");

            var baselineCopy = Path.Combine(steamRoot, "controller_base", "desktop_neptune.vdf");
            File.Copy(BaselinePath, baselineCopy, overwrite: true);

            var withRealBaseline = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: steamRoot);
            Equal(withRealBaseline.BaselineSource, Path.GetFullPath(baselineCopy), "复制 desktop_neptune.vdf 后 BaselineSource 指向该基线");
            Check(
                !withRealBaseline.Warnings.Any(warning => warning.Contains("内置最小合法基线")),
                "存在 desktop_neptune.vdf 时不再回退内置基线");
            var realBaselineRoot = VdfParser.Parse(withRealBaseline.GeneratedVdf);
            Equal(realBaselineRoot.FindAll("group").Count(), 27, "使用复制的真实基线生成时保留 27 个 group");
            Equal(ReadFullPressBinding(realBaselineRoot, "switch", "right_bumper"), "mouse_button LEFT", "真实基线路径下 R1 仍写为 mouse_button LEFT");
            Check(withRealBaseline.Written == false, "使用真实基线的 dryRun 仍不写盘");
        }
    }

    // -----------------------------------------------------------------
    // 巡检
    // -----------------------------------------------------------------

    // -----------------------------------------------------------------
    // v1.2.0：BlankPassthrough 全清零模板
    // -----------------------------------------------------------------

    private static void RunBlankTemplateTests()
    {
        Section("BlankPassthrough：模板模式常量与缺基线报错");

        var profile = SteamSyncProfile.CreateDefault();
        Equal((int)SteamTemplateMode.Mapped, 0, "SteamTemplateMode.Mapped = 0");
        Equal((int)SteamTemplateMode.BlankPassthrough, 1, "SteamTemplateMode.BlankPassthrough = 1");
        Equal(SteamVdfSyncService.BlankTemplateFileName, "controller_triton_desk_mouse_blank.vdf", "清零模板默认文件名");
        Equal(SteamVdfSyncService.BlankTemplateTitle, "Steam Controller 桌面清零 (DeskMouse 接管)", "清零模板标题");
        Equal(SteamSyncProfile.BlankTemplateTitle, SteamVdfSyncService.BlankTemplateTitle, "清零模板标题常量两处一致");

        Throws<FileNotFoundException>(
            () => SteamVdfSyncService.GenerateBlankTemplateVdf(Path.Combine(_tempRoot!, "不存在的-desktop_neptune.vdf")),
            "显式传入不存在的基线：清零模板抛 FileNotFoundException（不回退内置骨架）");

        var noBaselineSteam = Path.Combine(_tempRoot!, "blank-no-baseline");
        Directory.CreateDirectory(noBaselineSteam);
        Throws<InvalidOperationException>(
            () => SteamVdfSyncService.SyncTemplateToSteam(
                profile, dryRun: true, steamDir: noBaselineSteam, mode: SteamTemplateMode.BlankPassthrough),
            "Steam 目录没有 desktop_neptune.vdf：清零模板直接报错，绝不用残缺的内置骨架");
        Check(Directory.GetFiles(noBaselineSteam, "*", SearchOption.AllDirectories).Length == 0,
            "清零缺基线报错后没有写入任何文件");

        if (!File.Exists(BaselinePath))
        {
            Check(false, "本机缺少真实 desktop_neptune.vdf，无法继续清零模板断言");
            return;
        }

        Section("BlankPassthrough：克隆真实 desktop_neptune.vdf，27 个 group 全 disabled");

        var blankText = SteamVdfSyncService.GenerateBlankTemplateVdf(BaselinePath);
        var root = VdfParser.Parse(blankText);
        Equal(root.Key, "controller_mappings", "清零模板根节点 controller_mappings");
        Equal(root.GetScalar("title"), SteamSyncProfile.BlankTemplateTitle, "清零模板 title 已写入");
        Equal(root.GetScalar("controller_type"), "controller_triton", "清零模板 controller_type = controller_triton");

        var baselineRoot = VdfParser.ParseFile(BaselinePath);
        var groups = root.FindAll("group").Where(node => node.IsBlock).ToList();
        var baselineGroups = baselineRoot.FindAll("group").Where(node => node.IsBlock).ToList();
        Equal(groups.Count, 27, "清零模板保留真实基线的全部 27 个 group");
        Check(
            groups.Select(group => group.GetScalar("id")).SequenceEqual(
                baselineGroups.Select(group => group.GetScalar("id"))),
            "清零模板的 group id 与顺序与基线一致");
        Check(groups.All(group => group.GetScalar("mode") == "disabled"), "27 个 group 全部 mode=disabled");
        Check(
            groups.All(group => group.FindBlock("inputs") is null
                                && group.FindBlock("settings") is null
                                && group.FindBlock("gameactions") is null),
            "27 个 group 的 inputs / settings / gameactions 全部被彻底删除");
        Check(!groups.Any(group => group.Children.Any(child => child.Key is "inputs" or "settings" or "gameactions")),
            "group 下不再有任何 inputs / settings / gameactions 子节点");
        Check(groups.All(group => group.Children.Count == 4), "每个 group 只剩 id / mode / name / description 骨架");

        var descendants = root.Descendants().ToList();
        Check(descendants.All(node => node.Key != "binding"), "全树零 binding 产出节点");
        Check(!descendants.Any(node => node.IsScalar && node.Value is not null &&
                                       node.Value.Contains("binding", StringComparison.OrdinalIgnoreCase)),
            "全树标量值里也不再出现 binding");
        var tokens = new[] { "key_press", "mouse_button", "mouse_wheel", "xinput_button", "controller_action" };
        foreach (var token in tokens)
        {
            Check(!descendants.Any(node => node.IsScalar && node.Value is not null &&
                                           node.Value.Contains(token, StringComparison.OrdinalIgnoreCase)),
                $"全树零 {token} 输出 token");
            Check(!blankText.Contains(token, StringComparison.OrdinalIgnoreCase),
                $"清零模板文本里不含 {token}");
        }

        var actionLayers = root.FindBlock("action_layers");
        Check(actionLayers is not null && actionLayers.Children.Count == 0, "action_layers 块保留但已清空");
        Check(root.FindBlock("actions") is not null, "actions 块保留");
        Check(root.FindBlock("actions")!.DeepEquals(baselineRoot.FindBlock("actions")), "actions 与基线 DeepEquals");
        var presets = root.FindAll("preset").Where(node => node.IsBlock).ToList();
        var baselinePresets = baselineRoot.FindAll("preset").Where(node => node.IsBlock).ToList();
        Equal(presets.Count, baselinePresets.Count, "preset 数量与基线一致");
        Check(presets.All(preset => preset.FindBlock("group_source_bindings") is not null),
            "每个 preset 的 group_source_bindings 骨架仍在");
        Check(presets.Zip(baselinePresets).All(pair => pair.First.DeepEquals(pair.Second)),
            "preset / group_source_bindings 与基线 DeepEquals");

        var settings = root.FindBlock("settings");
        Check(settings is not null, "根 settings 块存在");
        Equal(settings?.GetScalar("left_trackpad_mode"), "0", "settings.left_trackpad_mode = 0");
        Equal(settings?.GetScalar("right_trackpad_mode"), "0", "settings.right_trackpad_mode = 0");
        Check(root.DeepEquals(VdfParser.Parse(VdfParser.Serialize(root))), "清零模板 AST 往返 DeepEquals");
        Equal(SteamVdfSyncService.GenerateBlankTemplateVdf(BaselinePath), blankText, "同一基线重复生成结果确定一致");

        Section("BlankPassthrough：SyncTemplateToSteam dry-run / 原子写入 / 默认文件名");

        var blankSteam = Path.Combine(_tempRoot!, "blank-steam");
        var controllerBase = Path.Combine(blankSteam, "controller_base");
        Directory.CreateDirectory(controllerBase);
        var baselineCopy = Path.Combine(controllerBase, "desktop_neptune.vdf");
        File.Copy(BaselinePath, baselineCopy);

        var dry = SteamVdfSyncService.SyncTemplateToSteam(
            profile, dryRun: true, steamDir: blankSteam, mode: SteamTemplateMode.BlankPassthrough);
        Check(dry.DryRun && !dry.Written && dry.Verified, "清零 dry-run：DryRun=true / Written=false / Verified=true");
        Equal(dry.TemplateMode, SteamTemplateMode.BlankPassthrough, "结果 TemplateMode = BlankPassthrough");
        Equal(dry.TargetPath, Path.GetFullPath(Path.Combine(blankSteam, "controller_base", "templates", SteamVdfSyncService.BlankTemplateFileName)),
            "清零模板默认输出 controller_triton_desk_mouse_blank.vdf");
        Equal(dry.BaselineSource, Path.GetFullPath(baselineCopy), "清零模板 BaselineSource 指向真实基线");
        Equal(dry.Warnings.Count, 0, "清零模板有真实基线时不产生回退 warning");
        Equal(dry.AppliedBindings.Count, 0, "清零模板不应用任何逐项 binding");
        Equal(dry.AppliedTrackpadModes.Count, 0, "清零模板不应用任何触摸板 mode");
        Check(dry.GeneratedVdf.Contains(SteamSyncProfile.BlankTemplateTitle), "清零预览含清零模板标题");
        Check(dry.DiffSummary.Contains("disabled") && dry.DiffSummary.Contains("27"), "DiffSummary 说明 27 个 group 全 disabled");
        Check(dry.NextStepGuide.Any(step => step.Contains(SteamSyncProfile.BlankTemplateTitle)), "NextStepGuide 提到清零模板标题");
        Check(dry.NextStepGuide.Any(step => step.Contains("OffOnlyInGame")), "NextStepGuide 引导使用 OffOnlyInGame");
        Check(!File.Exists(dry.TargetPath) && !Directory.Exists(Path.Combine(blankSteam, "controller_base", "templates")),
            "清零 dry-run 不创建 templates 目录、不写文件");

        var write = SteamVdfSyncService.SyncTemplateToSteam(
            profile, dryRun: false, steamDir: blankSteam, mode: SteamTemplateMode.BlankPassthrough);
        Check(write.Written && write.Verified, "清零模板正式写入并校验通过");
        Equal(write.TemplateMode, SteamTemplateMode.BlankPassthrough, "写入结果 TemplateMode 仍为 BlankPassthrough");
        Equal(Path.GetFileName(write.TargetPath), SteamVdfSyncService.BlankTemplateFileName, "正式写入默认文件名正确");
        Check(File.Exists(write.TargetPath), "清零模板已落盘");
        Equal(File.ReadAllText(write.TargetPath, new UTF8Encoding(false)), dry.GeneratedVdf, "落盘文本与 dry-run 预览一致");
        Check(Directory.GetFiles(Path.GetDirectoryName(write.TargetPath)!).All(path => !path.EndsWith(".tmp")),
            "清零模板写入后无 .tmp 残留");
        var diskRoot = VdfParser.ParseFile(write.TargetPath);
        Check(diskRoot.FindAll("group").Where(node => node.IsBlock).All(group => group.GetScalar("mode") == "disabled"),
            "落盘文件再次解析后 27 个 group 仍全 disabled");
        Check(!diskRoot.Descendants().Any(node => node.Key == "binding"), "落盘文件再次解析后仍零 binding");

        // 默认 mapped 模式行为完全兼容：文件名与生成内容都不变。
        var mappedDry = SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, steamDir: blankSteam);
        Equal(mappedDry.TemplateMode, SteamTemplateMode.Mapped, "未传 mode 时默认 Mapped");
        Equal(Path.GetFileName(mappedDry.TargetPath), SteamVdfSyncService.DefaultTemplateFileName, "默认 mapped 文件名保持不变");
        Equal(mappedDry.GeneratedVdf, SteamVdfSyncService.GenerateTritonTemplateVdf(profile, baselineCopy), "默认 mapped 生成内容与旧行为一致");
        Check(File.Exists(write.TargetPath), "mapped dry-run 不影响已写入的清零模板");

        var customBlank = SteamVdfSyncService.SyncTemplateToSteam(
            profile, dryRun: true, steamDir: blankSteam, outputFileName: "custom_blank.vdf", mode: SteamTemplateMode.BlankPassthrough);
        Equal(Path.GetFileName(customBlank.TargetPath), "custom_blank.vdf", "清零模式也支持显式 outputFileName");
        Equal(customBlank.TemplateMode, SteamTemplateMode.BlankPassthrough, "显式 outputFileName 下仍为 Blank 模式");

        Section("Inspect：IsEffectivelyBlank / EnabledGroupCount / NonDisabledGroups");

        var inspectRoot = Path.Combine(_tempRoot!, "blank-inspect");
        const string accountId = "39734272"; // 76561198000000000 - 76561197960265728
        var configDir = Path.Combine(inspectRoot, "steamapps", "common", "Steam Controller Configs", accountId, "config");
        var appDir = Path.Combine(configDir, "413080");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(Path.Combine(inspectRoot, "config"));
        File.WriteAllText(
            Path.Combine(inspectRoot, "config", "loginusers.vdf"),
            "\"users\"\n{\n\t\"76561198000000000\"\n\t{\n\t\t\"MostRecent\"\t\t\"1\"\n\t\t\"AccountName\"\t\t\"BlankTester\"\n\t}\n}\n");
        var layoutPath = Path.Combine(appDir, "controller_triton.vdf");
        File.WriteAllText(layoutPath, blankText, new UTF8Encoding(true));

        var blankReport = SteamVdfSyncService.InspectCurrentDesktopLayouts(inspectRoot);
        Check(blankReport.SteamDirectoryExists, "清零检查：临时 Steam 目录被识别");
        Check(blankReport.EffectiveLayoutIsTriton, "清零检查：生效布局 controller_triton");
        Check(blankReport.EffectiveLayoutIsBlank, "清零检查：EffectiveLayoutIsBlank=true");
        Equal(blankReport.Layouts.Count, 1, "清零检查扫描到 1 个布局");
        var blankScan = blankReport.Layouts[0];
        Check(blankScan.IsEffectivelyBlank, "清零扫描 IsEffectivelyBlank=true");
        Equal(blankScan.EnabledGroupCount, 0, "清零扫描 EnabledGroupCount=0");
        Equal(blankScan.NonDisabledGroups.Count, 0, "清零扫描 NonDisabledGroups 为空");
        Equal(blankScan.GroupCount, 27, "清零扫描 GroupCount=27");
        Equal(blankScan.LeftTrackpadMode, "disabled", "清零扫描左板 mode=disabled");
        Equal(blankScan.RightTrackpadMode, "disabled", "清零扫描右板 mode=disabled");

        // 普通 mapped 布局不是 blank：EnabledGroupCount / NonDisabledGroups / IsEffectivelyBlank 均正确。
        var mappedText = SteamVdfSyncService.GenerateTritonTemplateVdf(profile, baselineCopy);
        File.WriteAllText(layoutPath, mappedText, new UTF8Encoding(false));
        var mappedReport = SteamVdfSyncService.InspectCurrentDesktopLayouts(inspectRoot);
        Check(!mappedReport.EffectiveLayoutIsBlank, "mapped 布局 EffectiveLayoutIsBlank=false");
        var mappedScan = mappedReport.Layouts[0];
        Check(!mappedScan.IsEffectivelyBlank, "mapped 扫描 IsEffectivelyBlank=false");
        Check(mappedScan.EnabledGroupCount > 0, "mapped 扫描 EnabledGroupCount>0");
        Equal(mappedScan.EnabledGroupCount, mappedScan.NonDisabledGroups.Count, "mapped 扫描 EnabledGroupCount 与 NonDisabledGroups 数量一致");
        Check(mappedScan.NonDisabledGroups.Contains("0"), "mapped 扫描 NonDisabledGroups 列出非 disabled 的 group 0");
        Check(mappedScan.NonDisabledGroups.Contains("26"), "mapped 扫描 NonDisabledGroups 也列出 scrollwheel 的 group 26");

        // 即使全部 group disabled，只要树里还残留 binding 输出 token 就不是“事实上清零”。
        var leftoverRoot = VdfParser.Parse(blankText);
        leftoverRoot.Add("binding", "key_press A");
        File.WriteAllText(layoutPath, VdfParser.Serialize(leftoverRoot), new UTF8Encoding(false));
        var leftoverReport = SteamVdfSyncService.InspectCurrentDesktopLayouts(inspectRoot);
        var leftoverScan = leftoverReport.Layouts[0];
        Equal(leftoverScan.EnabledGroupCount, 0, "残留绑定布局：group 仍全 disabled，EnabledGroupCount=0");
        Check(!leftoverScan.IsEffectivelyBlank, "残留 binding/token 的布局 IsEffectivelyBlank 必须为 false");
        Check(!leftoverReport.EffectiveLayoutIsBlank, "残留绑定布局的 EffectiveLayoutIsBlank=false");
    }

    private static void RunInspectSyntheticTests()
    {
        Section("InspectCurrentDesktopLayouts：构造的临时 Steam 目录");

        var profile = SteamSyncProfile.CreateDefault();
        var inspectSteam = Path.Combine(_tempRoot!, "inspect-steam");
        var accountRoot = Path.Combine(inspectSteam, "steamapps", "common", "Steam Controller Configs", "42");
        var configDir = Path.Combine(accountRoot, "config");
        var appDir = Path.Combine(configDir, "413080");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(Path.Combine(inspectSteam, "config"));

        // 用内置基线的生成结果改造出一个 controller_neptune 布局，并故意放入一个无法映射的 binding。
        var layoutText = SteamVdfSyncService.GenerateTritonTemplateVdf(
            profile, Path.Combine(_tempRoot!, "not-there-for-inspect.vdf"));
        var layoutRoot = VdfParser.Parse(layoutText);
        layoutRoot.SetScalar("controller_type", "controller_neptune");
        layoutRoot.SetScalar("title", "旧 Neptune 桌面（诊断用）");
        var buttonGroup = GetActiveGroup(layoutRoot, "button_diamond");
        var buttonX = buttonGroup.FindBlock("inputs")!.FindBlock("button_x")!;
        var fullPressBindings = buttonX.FindBlock("activators")!.FindBlock("Full_Press")!.FindBlock("bindings")!;
        fullPressBindings.Children.Clear();
        fullPressBindings.Add("binding", "controller_action SHOW_KEYBOARD");
        layoutText = VdfParser.Serialize(layoutRoot);

        var layoutPath = Path.Combine(appDir, "controller_neptune.vdf");
        File.WriteAllText(layoutPath, layoutText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var layoutBytes = File.ReadAllBytes(layoutPath);
        Check(
            layoutBytes.Length >= 3 && layoutBytes[0] == 0xEF && layoutBytes[1] == 0xBB && layoutBytes[2] == 0xBF,
            "构造的临时布局文件带 UTF-8 BOM（验证巡检读取 BOM）");

        const string tritonConfigSet = """
"controller_config"
{
	"1145350"
	{
		"autosave"		"1"
	}
	"413080"
	{
		"autosave"		"1"
	}
}
""";
        const string neptuneConfigSet = """
"controller_config"
{
	"413080"
	{
		"autosave"		"1"
	}
}
""";
        const string loginUsers = """
"users"
{
	"76561197960265770"
	{
		"AccountName"		"tester"
		"PersonaName"		"ExamplePlayer"
		"AutoLogin"		"1"
		"Timestamp"		"1700000000"
	}
	"76561198000000000"
	{
		"AccountName"		"other"
		"MostRecent"		"0"
		"AutoLogin"		"0"
	}
}
""";

        var tritonConfigSetPath = Path.Combine(configDir, "configset_controller_triton.vdf");
        var neptuneConfigSetPath = Path.Combine(configDir, "configset_controller_neptune.vdf");
        var loginUsersPath = Path.Combine(inspectSteam, "config", "loginusers.vdf");
        File.WriteAllText(tritonConfigSetPath, tritonConfigSet);
        File.WriteAllText(neptuneConfigSetPath, neptuneConfigSet);
        File.WriteAllText(loginUsersPath, loginUsers);

        var report = SteamVdfSyncService.InspectCurrentDesktopLayouts(inspectSteam);

        Check(report.SteamDirectoryExists, "临时 Steam 目录存在时报告 SteamDirectoryExists=true");
        Check(report.AccountIds.SequenceEqual(new[] { "42" }), "扫描到账号目录 42");
        Equal(report.CurrentAccountId, "42", "由 loginusers.vdf 的 SteamID64 换算出当前账号 42");
        Equal(report.CurrentAccountName, "tester", "当前账号名取自 loginusers.vdf 的 AccountName");
        Equal(report.CurrentAccountDirectory, Path.GetFullPath(accountRoot), "CurrentAccountDirectory 指向账号目录");
        Equal(report.ConfigDirectory, Path.GetFullPath(configDir), "ConfigDirectory 指向账号 config 目录");
        Equal(report.TritonConfigSetPath, Path.GetFullPath(tritonConfigSetPath), "TritonConfigSetPath 指向 configset_controller_triton.vdf");
        Check(report.TritonConfigSetPresent, "configset_controller_triton.vdf 存在");
        Equal(report.TritonConfigSetEntryCount, 2, "triton configset 解析出 2 个 appid 条目");
        Check(report.TritonConfigSetHas413080Entry, "triton configset 标记了 413080 条目");
        Equal(report.ConfigSets.Count, 2, "扫描到两个 configset_*.vdf");
        Equal(report.Layouts.Count, 1, "扫描 413080 目录得到 1 个布局");
        Equal(report.EffectiveLayoutPath, Path.GetFullPath(layoutPath), "EffectiveLayoutPath 指向 413080\\controller_neptune.vdf（无 triton 文件时的回退）");
        Equal(report.ActualControllerType, "controller_neptune", "ActualControllerType 来自文件内容（controller_neptune）");
        Check(!report.EffectiveLayoutIsTriton, "报告明确 EffectiveLayoutIsTriton=false");

        var tritonScan = report.ConfigSets.First(scan => scan.FileName == "configset_controller_triton.vdf");
        Equal(tritonScan.ControllerTypeHint, "controller_triton", "configset 文件名推断控制器类型为 controller_triton");
        Equal(tritonScan.EntryCount, 2, "triton configset EntryCount=2");
        Equal(tritonScan.Entry413080Summary, "autosave=1", "413080 条目概要为 autosave=1");
        Equal(string.Join(",", tritonScan.AppIds), "1145350,413080", "configset 的 AppIds 保留文件顺序");
        Check(tritonScan.Has413080Entry && tritonScan.Error is null, "triton configset 扫描成功且包含 413080");
        Check(report.ConfigSets.All(scan => scan.Error is null), "两个 configset 均无解析错误");

        var layout = report.Layouts[0];
        Check(layout.Error is null, "布局解析无错误");
        Equal(layout.FileName, "controller_neptune.vdf", "布局扫描记录文件名");
        Equal(layout.Title, "旧 Neptune 桌面（诊断用）", "布局扫描解析 title");
        Equal(layout.ControllerType, "controller_neptune", "布局扫描的 ControllerType 是文件内实际值");
        Equal(layout.GroupCount, 10, "布局扫描的 GroupCount=10");
        Equal(layout.PresetCount, 2, "布局扫描的 PresetCount=2");
        Equal(layout.DefaultPresetName, "Default", "布局扫描定位 Default 预设");
        Check(
            layout.PresetNames.SequenceEqual(new[] { "Default", "Preset_1000001" }),
            "布局扫描保留 preset 名称及顺序");
        Equal(layout.LeftTrackpadMode, "scrollwheel", "布局扫描左触摸板 mode = scrollwheel");
        Equal(layout.RightTrackpadMode, "absolute_mouse", "布局扫描右触摸板 mode = absolute_mouse");

        Equal(report.KeySummaries.Count, 10, "顶层 KeySummaries 有 10 条 Default 键位摘要");
        Equal(layout.KeySummaries.Count, 10, "布局 KeySummaries 有 10 条");
        var r1Summary = report.KeySummaries.First(item => item.Input == "R1");
        Equal(r1Summary.VdfInput, "right_bumper", "R1 摘要的 VDF 输入为 right_bumper");
        Equal(r1Summary.Source, "switch", "R1 摘要的来源为 switch");
        Equal(r1Summary.BindingText, "mouse_button LEFT", "R1 摘要绑定文本 mouse_button LEFT");
        Equal(r1Summary.CanonicalAction, "MouseButton:Left", "R1 摘要可映射为规范动作 MouseButton:Left");
        Check(r1Summary.IsMapped, "R1 摘要 IsMapped=true");
        var xSummary = report.KeySummaries.First(item => item.Input == "X");
        Check(xSummary.CanonicalAction is null && !xSummary.IsMapped, "X 摘要无法映射（CanonicalAction=null, IsMapped=false）");
        Equal(xSummary.BindingText, "controller_action SHOW_KEYBOARD", "X 摘要保留原始不支持绑定文本");
        Check(report.UnsupportedItems.Any(item => item.Contains("button_x")), "UnsupportedItems 指出 button_x 的不支持绑定");
        Check(report.UnsupportedItems.Any(item => item.Contains("controller_type 不匹配") && item.Contains("controller_neptune")), "UnsupportedItems 指出 controller_type 不匹配");
        Check(report.UnsupportedItems.Any(item => item.Contains("未找到 controller_triton")), "UnsupportedItems 指出未找到 controller_triton 布局");
        Check(report.Warnings.Any(warning => warning.Contains("没有 controller_triton 桌面布局")), "Warnings 说明 413080 没有 controller_triton 布局");
        Check(layout.UnsupportedItems.Any(item => item.Contains("button_x")), "布局级 UnsupportedItems 也列出 button_x");

        Equal(File.ReadAllText(layoutPath), layoutText, "Inspect 全程只读：临时布局文件内容未被修改");
        Equal(File.ReadAllText(tritonConfigSetPath), tritonConfigSet, "Inspect 全程只读：triton configset 内容未被修改");
        Equal(File.ReadAllText(loginUsersPath), loginUsers, "Inspect 全程只读：loginusers.vdf 内容未被修改");

        var missingReport = SteamVdfSyncService.InspectCurrentDesktopLayouts(Path.Combine(_tempRoot!, "不存在-steam-dir"));
        Check(!missingReport.SteamDirectoryExists, "不存在的 steamDir 返回 SteamDirectoryExists=false 而不抛异常");
        Check(missingReport.Warnings.Count > 0, "不存在的 steamDir 在 Warnings 里给出中文说明");
        Check(missingReport.Layouts.Count == 0 && missingReport.ConfigSets.Count == 0, "不存在的 steamDir 报告无布局 / 无 configset");
    }

    private static void RunSerialConfigSetInspectTests()
    {
        Section("InspectCurrentDesktopLayouts：按序列号 configset_<serial>.vdf 识别与缺失告警");

        var profile = SteamSyncProfile.CreateDefault();
        var serialSteam = Path.Combine(_tempRoot!, "serial-steam");
        var configDir = Path.Combine(serialSteam, "steamapps", "common", "Steam Controller Configs", "42", "config");
        var appDir = Path.Combine(configDir, "413080");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(Path.Combine(serialSteam, "config"));

        File.WriteAllText(Path.Combine(serialSteam, "config", "loginusers.vdf"), """
"users"
{
	"76561197960265770"
	{
		"AccountName"		"tester"
		"AutoLogin"		"1"
	}
}
""");
        File.WriteAllText(Path.Combine(configDir, "configset_TST0000000001.vdf"), """
"controller_config"
{
	"413080"
	{
		"autosave"		"1"
	}
}
""");

        // 构造一个通用 controller_triton.vdf（即便它存在，只要缺少 413080\TST0000000001.vdf，Steam 仍会回退 steamdesktop.vdf）。
        var mappedVdf = SteamVdfSyncService.GenerateTritonTemplateVdf(
            profile, Path.Combine(_tempRoot!, "missing-baseline.vdf"));
        File.WriteAllText(Path.Combine(appDir, "controller_triton.vdf"), mappedVdf, new UTF8Encoding(false));

        // 1) 缺少 413080\TST0000000001.vdf：必须给出明确中文告警指出会回退 steamdesktop.vdf。
        var missingSerialReport = SteamVdfSyncService.InspectCurrentDesktopLayouts(serialSteam);
        var serialScan = missingSerialReport.ConfigSets.FirstOrDefault(s => s.FileName == "configset_TST0000000001.vdf");
        Check(serialScan is not null, "扫描到序列号配置集 configset_TST0000000001.vdf");
        Equal(serialScan!.SerialNumberHint, "TST0000000001", "SerialNumberHint 识别为 TST0000000001");
        Check(serialScan.ControllerTypeHint is null, "序列号配置集的 ControllerTypeHint 为 null");
        Check(serialScan.Has413080Entry, "序列号配置集标记 Has413080Entry=true");
        Check(
            missingSerialReport.Warnings.Any(w =>
                w.Contains("configset_TST0000000001.vdf", StringComparison.Ordinal)
                && w.Contains("413080\\TST0000000001.vdf", StringComparison.Ordinal)
                && w.Contains("steamdesktop.vdf", StringComparison.Ordinal)),
            "缺少 413080\\<serial>.vdf 时在 Warnings 给出回退 steamdesktop.vdf 的明确中文冲突警告");

        // 2) 补齐 413080\TST0000000001.vdf（controller_triton）：优先纳入有效布局识别，且不再报缺失警告。
        var serialLayoutPath = Path.Combine(appDir, "TST0000000001.vdf");
        File.WriteAllText(serialLayoutPath, mappedVdf, new UTF8Encoding(false));
        var matchedReport = SteamVdfSyncService.InspectCurrentDesktopLayouts(serialSteam);
        Equal(matchedReport.EffectiveLayoutPath, Path.GetFullPath(serialLayoutPath), "存在 413080\\<serial>.vdf 时优先将其作为 EffectiveLayoutPath");
        Check(matchedReport.EffectiveLayoutIsTriton, "序列号布局命中后 EffectiveLayoutIsTriton=true");
        Equal(matchedReport.ActualControllerType, "controller_triton", "序列号布局 ActualControllerType=controller_triton");
        Check(
            !matchedReport.Warnings.Any(w => w.Contains("steamdesktop.vdf", StringComparison.Ordinal)),
            "序列号布局存在时不再报 steamdesktop.vdf 回退警告");
        Check(
            !matchedReport.Warnings.Any(w => w.Contains("未找到 configset_controller_triton.vdf", StringComparison.Ordinal)),
            "序列号 Triton 布局已命中时不误报缺少 configset_controller_triton.vdf");
    }

    private static void RunDetectAndActualInspectTests()
    {
        Section("DetectSteamInstallDir 与本机真实 Steam 目录只读巡检");

        var detected = SteamVdfSyncService.DetectSteamInstallDir();
        Check(detected is not null && Directory.Exists(detected), "DetectSteamInstallDir 探测到有效的 Steam 根目录");
        Check(detected is not null && Path.IsPathFullyQualified(detected), "DetectSteamInstallDir 返回完整路径");
        if (Directory.Exists(LocalSteamDir))
        {
            Check(
                detected is not null && string.Equals(detected, Path.GetFullPath(LocalSteamDir), StringComparison.OrdinalIgnoreCase),
                "注册表 SteamPath（正斜杠）被规范化为本机 C:\\Program Files (x86)\\Steam");
        }

        if (detected is null)
        {
            return;
        }

        var configRoot = Path.Combine(
            detected, "steamapps", "common", "Steam Controller Configs");
        if (!Directory.Exists(configRoot))
        {
            Console.WriteLine("  [跳过] 本机没有 Steam Controller Configs 目录");
            return;
        }

        var beforeSnapshot = SnapshotFiles(configRoot);
        var report = SteamVdfSyncService.InspectCurrentDesktopLayouts(detected);
        var afterSnapshot = SnapshotFiles(configRoot);

        Check(report.SteamDirectoryExists, "真实 Steam 目录的 Inspect 报告 SteamDirectoryExists=true");
        Check(!string.IsNullOrWhiteSpace(report.CurrentAccountId), $"真实环境识别到当前账号 {report.CurrentAccountId}");
        Check(!string.IsNullOrWhiteSpace(report.CurrentAccountName), $"真实环境识别到账号名 {report.CurrentAccountName}");
        Check(
            report.CurrentAccountDirectory is not null && Directory.Exists(report.CurrentAccountDirectory),
            "真实环境当前账号目录存在");
        Check(report.ConfigSets.Count > 0, $"真实环境扫描到 {report.ConfigSets.Count} 个 configset_*.vdf");
        Check(report.Layouts.Count > 0, $"真实环境 413080 下扫描到 {report.Layouts.Count} 个布局");
        Check(report.ActualControllerType is not null, $"真实环境选中的布局实际 controller_type = {report.ActualControllerType}");
        Check(
            report.EffectiveLayoutIsBlank ? report.KeySummaries.Count == 0 : report.KeySummaries.Count > 0,
            report.EffectiveLayoutIsBlank
                ? "真实环境当前为全清零布局，Default 键位摘要为 0 条"
                : $"真实环境解析出 {report.KeySummaries.Count} 条 Default 键位摘要");
        Check(beforeSnapshot.SequenceEqual(afterSnapshot), "InspectCurrentDesktopLayouts 对真实 Steam 目录全程只读（文件快照未变化）");

        Console.WriteLine($"  [诊断] SteamDirectory = {report.SteamDirectory}");
        Console.WriteLine($"  [诊断] CurrentAccountId = {report.CurrentAccountId} / {report.CurrentAccountName}");
        Console.WriteLine($"  [诊断] ConfigDirectory = {report.ConfigDirectory}");
        Console.WriteLine($"  [诊断] EffectiveLayoutPath = {report.EffectiveLayoutPath}");
        Console.WriteLine($"  [诊断] ActualControllerType = {report.ActualControllerType}, EffectiveLayoutIsTriton = {report.EffectiveLayoutIsTriton}");
        Console.WriteLine($"  [诊断] TritonConfigSetEntryCount = {report.TritonConfigSetEntryCount}, Has413080Entry = {report.TritonConfigSetHas413080Entry}");
        Console.WriteLine($"  [诊断] Layouts = {string.Join(", ", report.Layouts.Select(layout => $"{layout.FileName}={layout.ControllerType ?? "(null)"}"))}");
        Console.WriteLine($"  [诊断] UnsupportedItems 数量 = {report.UnsupportedItems.Count}");
        foreach (var item in report.UnsupportedItems.Take(6))
        {
            Console.WriteLine("  [诊断]   不支持项：" + item);
        }

        Console.WriteLine($"  [诊断] Warnings 数量 = {report.Warnings.Count}");
        foreach (var warning in report.Warnings.Take(6))
        {
            Console.WriteLine("  [诊断]   警告：" + warning);
        }
    }

    // -----------------------------------------------------------------
    // 测试辅助
    // -----------------------------------------------------------------

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static List<string> SnapshotFiles(string root)
    {
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => $"{path}|{new FileInfo(path).Length}|{File.GetLastWriteTimeUtc(path).Ticks}")
            .ToList();
    }

    private static VdfNode FindDefaultPreset(VdfNode root)
    {
        var presets = root.FindAll("preset").Where(node => node.IsBlock).ToList();
        return presets.FirstOrDefault(preset => preset.GetScalar("name") == "Default")
               ?? presets.First(preset => preset.GetScalar("id") == "0");
    }

    private static Dictionary<string, List<string>> GetActiveSources(VdfNode root)
    {
        var preset = FindDefaultPreset(root);
        var groupSourceBindings = preset.FindBlock("group_source_bindings")
                                  ?? throw new InvalidOperationException("Default 预设缺少 group_source_bindings");
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var child in groupSourceBindings.Children.Where(node => node.IsScalar))
        {
            var tokens = (child.Value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2 ||
                !string.Equals(tokens[^1], "active", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!result.TryGetValue(tokens[0], out var groupIds))
            {
                groupIds = new List<string>();
                result[tokens[0]] = groupIds;
            }

            groupIds.Add(child.Key);
        }

        return result;
    }

    private static VdfNode FindGroupById(VdfNode root, string id) =>
        root.FindAll("group").First(group => group.IsBlock && group.GetScalar("id") == id);

    private static VdfNode GetActiveGroup(VdfNode root, string source)
    {
        var sources = GetActiveSources(root);
        if (!sources.TryGetValue(source, out var groupIds) || groupIds.Count == 0)
        {
            throw new InvalidOperationException($"Default 预设没有激活的 {source} group");
        }

        return FindGroupById(root, groupIds[0]);
    }

    private static List<VdfNode> GetPresetGroups(VdfNode root, string presetName)
    {
        var preset = root.FindAll("preset").First(node => node.IsBlock && node.GetScalar("name") == presetName);
        var groupIds = preset.FindBlock("group_source_bindings")!.Children
            .Where(node => node.IsScalar)
            .Select(node => node.Key)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return groupIds.Select(id => FindGroupById(root, id)).ToList();
    }

    private static string ReadFullPressBinding(VdfNode root, string source, string vdfInput)
    {
        var inputs = GetActiveGroup(root, source).FindBlock("inputs")
                     ?? throw new InvalidOperationException($"{source} group 缺少 inputs");
        var input = inputs.Children.FirstOrDefault(node =>
            node.IsBlock && string.Equals(node.Key, vdfInput, StringComparison.Ordinal));
        if (input is null)
        {
            throw new InvalidOperationException($"{source} group 缺少输入 {vdfInput}");
        }

        var fullPress = input.FindBlock("activators")?.Children.FirstOrDefault(node =>
            node.IsBlock && string.Equals(node.Key, "Full_Press", StringComparison.OrdinalIgnoreCase));
        if (fullPress is null)
        {
            throw new InvalidOperationException($"{vdfInput} 缺少 Full_Press");
        }

        var bindings = fullPress.FindBlock("bindings")?.FindAll("binding").Where(node => node.IsScalar).ToList();
        return bindings is null || bindings.Count == 0
            ? string.Empty
            : string.Join("|", bindings.Select(node => node.Value));
    }

    private static string ReadFullPressOrSoftBinding(VdfNode inputs, string inputName)
    {
        var input = inputs.Children.First(node => node.IsBlock && node.Key == inputName);
        var activators = input.FindBlock("activators")!;
        var activator = activators.Children.First(node => node.IsBlock);
        return activator.FindBlock("bindings")!.GetScalar("binding") ?? string.Empty;
    }

    private static string? ReadTrackpadMode(VdfNode root, string source) =>
        GetActiveGroup(root, source).GetScalar("mode");
}
