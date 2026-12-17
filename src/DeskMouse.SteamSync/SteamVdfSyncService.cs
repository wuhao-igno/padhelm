using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace DeskMouse.SteamSync;

/// <summary>
/// Steam Desktop Layout VDF 同步服务：只读巡检、基于基线生成 triton 模板、原子写入并校验。
/// 所有 Steam 目录操作在 dryRun 模式下均为纯只读；正式写入只落在
/// &lt;Steam&gt;\controller_base\templates\ 下，绝不触碰 413080 的云同步 autosave。
/// </summary>
public static class SteamVdfSyncService
{
    /// <summary>默认输出文件名：&lt;Steam&gt;\controller_base\templates\controller_triton_desk_mouse.vdf。</summary>
    public const string DefaultTemplateFileName = "controller_triton_desk_mouse.vdf";

    /// <summary>清零模板的默认输出文件名：&lt;Steam&gt;\controller_base\templates\controller_triton_desk_mouse_blank.vdf。</summary>
    public const string BlankTemplateFileName = "controller_triton_desk_mouse_blank.vdf";

    /// <summary>清零模板标题。</summary>
    public const string BlankTemplateTitle = SteamSyncProfile.BlankTemplateTitle;

    /// <summary>Steam Controller 桌面配置的 appid。</summary>
    public const string DesktopAppId = "413080";

    private const long SteamId64Base = 76561197960265728L;

    private sealed record BindingTarget(string Input, string VdfInput, string Source);

    private static readonly BindingTarget[] BindingTargets =
    {
        new("R1", "right_bumper", "switch"),
        new("L1", "left_bumper", "switch"),
        new("A", "button_a", "button_diamond"),
        new("B", "button_b", "button_diamond"),
        new("X", "button_x", "button_diamond"),
        new("Y", "button_y", "button_diamond"),
        new("DPadUp", "dpad_north", "dpad"),
        new("DPadDown", "dpad_south", "dpad"),
        new("DPadLeft", "dpad_west", "dpad"),
        new("DPadRight", "dpad_east", "dpad")
    };

    private sealed record ResolvedAction(string CanonicalAction, string BindingText);

    private sealed record SourceBindingEntry(string GroupId, string Source, bool IsActive);

    private sealed class DefaultLayoutContext
    {
        public required VdfNode Preset { get; init; }
        public required List<SourceBindingEntry> SourceBindings { get; init; }
        public required Dictionary<string, VdfNode> GroupsById { get; init; }
    }

    private sealed class TemplateBuild
    {
        public required VdfNode Root { get; init; }
        public required string VdfText { get; init; }
        public required Dictionary<string, ResolvedAction> ResolvedActions { get; init; }
        public required List<AppliedBinding> AppliedBindings { get; init; }
        public required List<AppliedTrackpadMode> TrackpadModes { get; init; }
        public required List<string> Warnings { get; init; }
        public required string BaselineSource { get; init; }
        public required string DiffSummary { get; init; }
    }

    /// <summary>
    /// 探测 Steam 根目录：优先 HKCU\Software\Valve\Steam 的 SteamPath / SteamExe，再回退
    /// Program Files (x86)\Steam 与 Program Files\Steam。均不存在时返回 null。
    /// </summary>
    public static string? DetectSteamInstallDir()
    {
        var candidates = new List<string?>();

        if (OperatingSystem.IsWindows())
        {
            var registrySteamPath = ReadRegistryString(@"Software\Valve\Steam", "SteamPath");
            candidates.Add(registrySteamPath);

            var registrySteamExe = ReadRegistryString(@"Software\Valve\Steam", "SteamExe");
            if (!string.IsNullOrWhiteSpace(registrySteamExe))
            {
                candidates.Add(Path.GetDirectoryName(registrySteamExe.Replace('/', '\\')));
            }
        }

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            candidates.Add(Path.Combine(programFilesX86, "Steam"));
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(Path.Combine(programFiles, "Steam"));
        }

        foreach (var candidate in candidates)
        {
            var normalized = NormalizeSteamPath(candidate);
            if (normalized is not null && Directory.Exists(normalized))
            {
                return normalized;
            }
        }

        return null;
    }

    /// <summary>
    /// 克隆基线 VDF 并生成 triton 桌面模板文本。
    /// baselineVdfPath 为 null 时自动读取 &lt;Steam&gt;\controller_base\desktop_neptune.vdf；
    /// 该文件或显式传入的路径不可用时使用内置最小合法基线。
    /// 只修改 controller_type、title、Default 预设的 10 个绑定与两只触摸板 mode，其余结构原样保留。
    /// </summary>
    public static string GenerateTritonTemplateVdf(SteamSyncProfile profile, string? baselineVdfPath = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var resolvedBaseline = baselineVdfPath;
        if (resolvedBaseline is null)
        {
            var steamRoot = DetectSteamInstallDir();
            if (steamRoot is not null)
            {
                var candidate = Path.Combine(steamRoot, "controller_base", "desktop_neptune.vdf");
                if (File.Exists(candidate))
                {
                    resolvedBaseline = candidate;
                }
            }
        }

        return BuildTemplate(profile, resolvedBaseline).VdfText;
    }

    /// <summary>
    /// 生成“全清零透传”模板：必须克隆完整的真实 desktop_neptune.vdf 基线（绝不用内置最小骨架），
    /// 遍历全部 group 把 mode 改为 disabled 并彻底删除 inputs / settings / gameactions，
    /// 清空 action_layers，保留 actions、preset / group_source_bindings 骨架以及
    /// settings.left_trackpad_mode=0、right_trackpad_mode=0。
    /// </summary>
    /// <param name="baselineVdfPath">显式基线路径；null 时自动找 &lt;Steam&gt;\controller_base\desktop_neptune.vdf。找不到真实基线会抛异常。</param>
    public static string GenerateBlankTemplateVdf(string? baselineVdfPath = null)
    {
        return BuildBlankTemplate(baselineVdfPath).VdfText;
    }

    /// <summary>
    /// 将生成好的 triton 桌面模板同步到 Steam 的全局模板目录。
    /// dryRun=true 时不创建目录、不写任何文件，只返回预览文本与差异摘要；
    /// dryRun=false 时在 templates 目录内用同目录临时文件 + 覆盖重命名做原子写入，
    /// 然后重新读取并校验所有字段。目标仅限 &lt;Steam&gt;\controller_base\templates\&lt;outputFileName&gt;。
    /// </summary>
    public static SteamSyncResult SyncTemplateToSteam(
        SteamSyncProfile profile,
        bool dryRun,
        string? steamDir = null,
        string? outputFileName = null,
        SteamTemplateMode mode = SteamTemplateMode.Mapped)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知的 Steam 模板模式。");
        }

        var root = ResolveExistingSteamDir(steamDir ?? DetectSteamInstallDir());
        var fileName = NormalizeOutputFileName(outputFileName, mode);
        var templateDir = Path.Combine(root, "controller_base", "templates");
        var targetPath = Path.GetFullPath(Path.Combine(templateDir, fileName));

        var baselineCandidate = Path.Combine(root, "controller_base", "desktop_neptune.vdf");
        var baselinePath = File.Exists(baselineCandidate) ? baselineCandidate : null;

        TemplateBuild build;
        if (mode == SteamTemplateMode.BlankPassthrough)
        {
            // 清零模板只认传入 Steam 目录里的真实基线；找不到就报错，绝不回退内置骨架，
            // 也不去误用另一套 Steam 安装目录的基线。
            if (baselinePath is null)
            {
                throw new InvalidOperationException(
                    "Steam 目录缺少 controller_base\\desktop_neptune.vdf 真实基线，无法生成清零模板（不会使用内置最小骨架）。");
            }

            build = BuildBlankTemplate(baselinePath);
        }
        else
        {
            build = BuildTemplate(profile, baselinePath);
        }

        var verified = true;

        if (!dryRun)
        {
            Directory.CreateDirectory(templateDir);
            AtomicWriteAllText(targetPath, build.VdfText);

            VdfNode readBack;
            try
            {
                readBack = VdfParser.ParseFile(targetPath);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(
                    $"原子写入后的模板无法重新解析：{targetPath}：{ex.Message}", ex);
            }

            if (!readBack.DeepEquals(build.Root))
            {
                throw new InvalidDataException("原子写入后的模板重新解析结果与生成 AST 不一致，已中止。");
            }

            if (mode == SteamTemplateMode.BlankPassthrough)
            {
                VerifyBlankTemplate(readBack);
            }
            else
            {
                VerifyTemplateAgainstProfile(readBack, profile, build.ResolvedActions);
            }
        }

        return new SteamSyncResult
        {
            TemplateMode = mode,
            TargetPath = targetPath,
            Written = !dryRun,
            DryRun = dryRun,
            Verified = verified,
            GeneratedVdf = build.VdfText,
            DiffSummary = build.DiffSummary,
            BaselineSource = build.BaselineSource,
            AppliedBindings = build.AppliedBindings.AsReadOnly(),
            AppliedTrackpadModes = build.TrackpadModes.AsReadOnly(),
            Warnings = build.Warnings.AsReadOnly(),
            NextStepGuide = mode == SteamTemplateMode.BlankPassthrough
                ? BuildBlankNextStepGuide(targetPath).AsReadOnly()
                : BuildNextStepGuide(targetPath, profile.TemplateTitle).AsReadOnly()
        };
    }

    /// <summary>
    /// 只读扫描当前账号的 Steam Controller Configs 配置并返回结构化诊断报告。
    /// 不创建、不修改任何文件或目录；解析失败等信息进入 Warnings / Error，不会抛出。
    /// </summary>
    public static SteamDesktopLayoutReport InspectCurrentDesktopLayouts(string? steamDir = null)
    {
        var warnings = new List<string>();
        var accountIds = new List<string>();
        var configSets = new List<SteamConfigSetScan>();
        var layouts = new List<SteamDesktopLayoutScan>();

        var requestedDir = steamDir ?? DetectSteamInstallDir();
        var normalizedSteamDir = NormalizeSteamPath(requestedDir);
        if (normalizedSteamDir is null || !Directory.Exists(normalizedSteamDir))
        {
            warnings.Add(normalizedSteamDir is null
                ? "未找到 Steam 安装目录：注册表 SteamPath 与默认路径均不可用。"
                : $"Steam 安装目录不存在：{normalizedSteamDir}。");

            return new SteamDesktopLayoutReport
            {
                SteamDirectory = normalizedSteamDir,
                SteamDirectoryExists = false,
                Warnings = warnings.AsReadOnly()
            };
        }

        var configsRoot = Path.Combine(
            normalizedSteamDir, "steamapps", "common", "Steam Controller Configs");

        if (Directory.Exists(configsRoot))
        {
            try
            {
                accountIds = Directory.EnumerateDirectories(configsRoot)
                    .Select(dir => Path.GetFileName(dir))
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                warnings.Add($"无法枚举 Steam Controller Configs 账号目录：{ex.Message}");
            }
        }
        else
        {
            warnings.Add($"未找到 Steam Controller Configs 目录：{configsRoot}。");
        }

        var account = DetectCurrentAccount(normalizedSteamDir);
        var currentAccountId = account.AccountId;
        var currentAccountName = account.AccountName;

        if (currentAccountId is null && accountIds.Count == 1)
        {
            currentAccountId = accountIds[0];
            warnings.Add("loginusers.vdf 无法确定当前账号，已按唯一账号目录推测。");
        }

        string? accountDir = null;
        if (currentAccountId is not null)
        {
            var candidate = Path.Combine(configsRoot, currentAccountId);
            if (Directory.Exists(candidate))
            {
                accountDir = Path.GetFullPath(candidate);
            }
            else
            {
                warnings.Add($"当前账号 {currentAccountId} 没有对应的 Steam Controller Configs 目录。");
            }
        }
        else
        {
            warnings.Add("无法确定当前 Steam 账号（loginusers.vdf 缺失或无法解析，且账号目录不唯一）。");
        }

        string? configDir = null;
        if (accountDir is not null)
        {
            var candidate = Path.Combine(accountDir, "config");
            if (Directory.Exists(candidate))
            {
                configDir = candidate;
            }
            else
            {
                warnings.Add($"当前账号缺少 config 目录：{candidate}。");
            }
        }

        string? tritonConfigSetPath = null;
        var tritonConfigSetPresent = false;
        var tritonEntryCount = 0;
        var tritonHas413080 = false;

        if (configDir is not null)
        {
            string[] configSetFiles;
            try
            {
                configSetFiles = Directory.EnumerateFiles(configDir, "configset_*.vdf")
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex)
            {
                warnings.Add($"无法枚举 configset_*.vdf：{ex.Message}");
                configSetFiles = Array.Empty<string>();
            }

            foreach (var file in configSetFiles)
            {
                var scan = ScanConfigSetFile(file);
                configSets.Add(scan);
                if (!string.IsNullOrEmpty(scan.Error))
                {
                    warnings.Add($"configset 解析失败：{scan.FileName}：{scan.Error}");
                }
            }

            tritonConfigSetPath = Path.Combine(configDir, "configset_controller_triton.vdf");
            tritonConfigSetPresent = File.Exists(tritonConfigSetPath);
            var tritonScan = configSets.FirstOrDefault(scan =>
                string.Equals(scan.FileName, "configset_controller_triton.vdf", StringComparison.OrdinalIgnoreCase));

            if (tritonScan is not null)
            {
                tritonEntryCount = tritonScan.EntryCount;
                tritonHas413080 = tritonScan.Has413080Entry;
            }
            else if (!tritonConfigSetPresent)
            {
                tritonConfigSetPath = null;
            }
        }

        var desktopConfigDir = configDir is null ? null : Path.Combine(configDir, DesktopAppId);
        if (desktopConfigDir is not null)
        {
            if (Directory.Exists(desktopConfigDir))
            {
                string[] layoutFiles;
                try
                {
                    layoutFiles = Directory.EnumerateFiles(desktopConfigDir, "*.vdf")
                        .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                catch (Exception ex)
                {
                    warnings.Add($"无法枚举 413080 布局文件：{ex.Message}");
                    layoutFiles = Array.Empty<string>();
                }

                foreach (var file in layoutFiles)
                {
                    var scan = ScanDesktopLayoutFile(file);
                    layouts.Add(scan);
                    if (!string.IsNullOrEmpty(scan.Error))
                    {
                        warnings.Add($"布局文件解析失败：{scan.FileName}：{scan.Error}");
                    }
                }

                if (layouts.Count == 0)
                {
                    warnings.Add("413080 目录中没有可解析的 *.vdf 布局文件。");
                }
            }
            else if (configDir is not null)
            {
                warnings.Add($"未找到 413080 桌面配置目录：{desktopConfigDir}。");
            }
        }

        // 识别按序列号生效的 configset_<serial>.vdf（如 configset_TST0000000001.vdf）：
        // 若内含 413080 条目，Steam 会优先加载 413080\<serial>.vdf；缺失则回退到内置 steamdesktop.vdf。
        var serialTritonLayouts = new List<SteamDesktopLayoutScan>();
        foreach (var scan in configSets)
        {
            if (string.IsNullOrWhiteSpace(scan.SerialNumberHint) || !scan.Has413080Entry)
            {
                continue;
            }

            var serial = scan.SerialNumberHint;
            var expectedFileName = serial + ".vdf";
            var matchedSerialLayout = layouts.FirstOrDefault(layout =>
                string.Equals(layout.FileName, expectedFileName, StringComparison.OrdinalIgnoreCase));

            if (matchedSerialLayout is null)
            {
                var summary = string.IsNullOrWhiteSpace(scan.Entry413080Summary)
                    ? string.Empty
                    : $"（{scan.Entry413080Summary}）";
                warnings.Add(
                    $"序列号配置集 {scan.FileName} 含 413080 条目{summary}，但缺少对应桌面布局 {DesktopAppId}\\{expectedFileName}：" +
                    "Steam 会回退到内置 steamdesktop.vdf（如 X→PageUp、左触控板反向滚轮），与 DeskMouse 产生冲突。");
                continue;
            }

            if (string.Equals(matchedSerialLayout.ControllerType, SteamSyncProfile.TritonControllerType, StringComparison.OrdinalIgnoreCase))
            {
                serialTritonLayouts.Add(matchedSerialLayout);
            }
        }

        if (configDir is not null && serialTritonLayouts.Count == 0)
        {
            if (!tritonConfigSetPresent)
            {
                warnings.Add("未找到 configset_controller_triton.vdf：Steam 尚未为 2026 款控制器写入 configset。");
            }
            else if (!tritonHas413080)
            {
                warnings.Add("configset_controller_triton.vdf 中没有 413080 条目：Steam 尚未为 controller_triton 保存桌面配置。");
            }
        }

        var effective = serialTritonLayouts.FirstOrDefault()
                        ?? layouts.FirstOrDefault(layout =>
                            string.Equals(layout.FileName, "controller_triton.vdf", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(layout.ControllerType, SteamSyncProfile.TritonControllerType, StringComparison.OrdinalIgnoreCase))
                        ?? layouts.FirstOrDefault(layout =>
                            string.Equals(layout.ControllerType, SteamSyncProfile.TritonControllerType, StringComparison.OrdinalIgnoreCase))
                        ?? layouts.FirstOrDefault(layout =>
                            string.Equals(layout.FileName, "controller_triton.vdf", StringComparison.OrdinalIgnoreCase))
                        ?? layouts.FirstOrDefault();

        var actualControllerType = effective?.ControllerType;
        var effectiveIsTriton = string.Equals(
            actualControllerType, SteamSyncProfile.TritonControllerType, StringComparison.OrdinalIgnoreCase);

        var unsupported = new List<string>();
        if (effective is not null)
        {
            unsupported.AddRange(effective.UnsupportedItems);
        }

        if (effective is not null && !effectiveIsTriton)
        {
            unsupported.Add(
                $"controller_type 不匹配：期望 controller_triton，文件内实际为 {actualControllerType ?? "(缺失)"}（{effective.FileName}）。");
        }

        var hasTritonLayout = layouts.Any(layout => string.Equals(
            layout.ControllerType, SteamSyncProfile.TritonControllerType, StringComparison.OrdinalIgnoreCase));
        if (!hasTritonLayout)
        {
            unsupported.Add("未找到 controller_triton 的 413080 桌面布局文件（期望 413080\\controller_triton.vdf）。");
            warnings.Add(effective is null
                ? "413080 目录中没有 controller_triton 桌面布局。"
                : $"413080 目录中没有 controller_triton 桌面布局；选中的 {effective.FileName} 实际 controller_type 为 {actualControllerType ?? "(缺失)"}。");
        }

        var distinctUnsupported = unsupported
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var distinctWarnings = warnings
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new SteamDesktopLayoutReport
        {
            SteamDirectory = normalizedSteamDir,
            SteamDirectoryExists = true,
            AccountIds = accountIds.AsReadOnly(),
            CurrentAccountId = currentAccountId,
            CurrentAccountName = currentAccountName,
            CurrentAccountDirectory = accountDir,
            ConfigDirectory = configDir,
            TritonConfigSetPath = tritonConfigSetPath,
            TritonConfigSetPresent = tritonConfigSetPresent,
            TritonConfigSetEntryCount = tritonEntryCount,
            TritonConfigSetHas413080Entry = tritonHas413080,
            DesktopConfigDirectory = desktopConfigDir,
            EffectiveLayoutPath = effective?.Path,
            ActualControllerType = actualControllerType,
            EffectiveLayoutIsTriton = effectiveIsTriton,
            EffectiveLayoutIsBlank = effective is not null && effective.IsEffectivelyBlank,
            KeySummaries = effective?.KeySummaries ?? Array.Empty<SteamKeyBindingSummary>(),
            UnsupportedItems = distinctUnsupported.AsReadOnly(),
            Warnings = distinctWarnings.AsReadOnly(),
            ConfigSets = configSets.AsReadOnly(),
            Layouts = layouts.AsReadOnly()
        };
    }

    // ---------------------------------------------------------------------
    // 生成 / 校验
    // ---------------------------------------------------------------------

    private static TemplateBuild BuildTemplate(SteamSyncProfile profile, string? baselinePath)
    {
        var resolvedActions = ValidateAndResolve(profile);
        var warnings = new List<string>();

        VdfNode root;
        string baselineSource;

        if (!string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath))
        {
            root = VdfParser.ParseFile(baselinePath);
            baselineSource = Path.GetFullPath(baselinePath);
        }
        else
        {
            root = SteamBuiltinBaseline.Create();
            baselineSource = SteamBuiltinBaseline.SourceLabel;
            warnings.Add("未找到可用的 controller_base\\desktop_neptune.vdf，已改用内置最小合法基线；无关输入口保留基线默认值。");
        }

        if (!string.Equals(root.Key, "controller_mappings", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"基线 VDF 的根节点必须是 controller_mappings，实际为 \"{root.Key}\"。");
        }

        var oldTitle = root.GetScalar("title");
        var oldControllerType = root.GetScalar("controller_type");
        var context = GetDefaultLayoutContext(root);

        var applied = new List<AppliedBinding>();
        var trackpadModes = new List<AppliedTrackpadMode>();
        var oldBindings = new Dictionary<string, string?>(StringComparer.Ordinal);
        var oldTrackpadModes = new Dictionary<string, string?>(StringComparer.Ordinal);

        root.SetScalar("controller_type", profile.ControllerType.Trim());
        root.SetScalar("title", profile.TemplateTitle);

        foreach (var target in BindingTargets)
        {
            var action = resolvedActions[target.Input];
            var inputs = FindTargetInputNodes(context, target);

            foreach (var (groupId, inputNode) in inputs)
            {
                oldBindings[BindingHistoryKey(target.Input, groupId, target.VdfInput)] =
                    GetFullPressBindingText(inputNode);

                SetFullPressBinding(inputNode, action.BindingText);
                applied.Add(new AppliedBinding(
                    target.Input,
                    target.Source,
                    groupId,
                    target.VdfInput,
                    action.CanonicalAction,
                    action.BindingText));
            }
        }

        ApplyTrackpadSource(
            context, "left_trackpad", "LeftTrackpad", profile.LeftTrackpadMode,
            oldTrackpadModes, trackpadModes);
        ApplyTrackpadSource(
            context, "right_trackpad", "RightTrackpad", profile.RightTrackpadMode,
            oldTrackpadModes, trackpadModes);

        var vdfText = VdfParser.Serialize(root);

        VdfNode reparsed;
        try
        {
            reparsed = VdfParser.Parse(vdfText);
        }
        catch (VdfParseException ex)
        {
            throw new InvalidOperationException($"生成后的 VDF 文本无法重新解析：{ex.Message}", ex);
        }

        if (!reparsed.DeepEquals(root))
        {
            throw new InvalidOperationException("生成后的 VDF 文本往返解析后与内存 AST 不一致。");
        }

        VerifyTemplateAgainstProfile(reparsed, profile, resolvedActions);

        var diffLines = new List<string>
        {
            $"[字段] controller_type：{oldControllerType ?? "(缺失)"} → {profile.ControllerType.Trim()}",
            $"[字段] title：{oldTitle ?? "(缺失)"} → {profile.TemplateTitle}"
        };

        var changedBindings = 0;
        foreach (var binding in applied)
        {
            var old = oldBindings[BindingHistoryKey(binding.Input, binding.GroupId, binding.VdfInput)];
            if (string.Equals(old, binding.BindingText, StringComparison.Ordinal))
            {
                diffLines.Add(
                    $"[绑定] {binding.Input}（group {binding.GroupId} / {binding.VdfInput}）：保持 {binding.BindingText}（未变化）");
            }
            else
            {
                changedBindings++;
                diffLines.Add(
                    $"[绑定] {binding.Input}（group {binding.GroupId} / {binding.VdfInput}）：{old ?? "(缺失)"} → {binding.BindingText}");
            }
        }

        var changedTrackpads = 0;
        foreach (var trackpad in trackpadModes)
        {
            var old = oldTrackpadModes[TrackpadHistoryKey(trackpad.Trackpad, trackpad.GroupId)];
            if (string.Equals(old, trackpad.VdfMode, StringComparison.Ordinal))
            {
                diffLines.Add($"[触摸板] {trackpad.Trackpad}（group {trackpad.GroupId}）：保持 {trackpad.VdfMode}（未变化）");
            }
            else
            {
                changedTrackpads++;
                diffLines.Add($"[触摸板] {trackpad.Trackpad}（group {trackpad.GroupId}）：{old ?? "(缺失)"} → {trackpad.VdfMode}");
            }
        }

        diffLines.Add(
            $"合计：应用并校验 {applied.Count} 个绑定（{changedBindings} 个相对基线变化）、" +
            $"{trackpadModes.Count} 个触摸板 mode（{changedTrackpads} 个变化）；" +
            "Default 的其他输入、其他预设与 Gamepad 动作集均未改动。");

        var diffSummary = $"基线：{baselineSource}\n{string.Join("\n", diffLines)}";

        return new TemplateBuild
        {
            Root = root,
            VdfText = vdfText,
            ResolvedActions = resolvedActions,
            AppliedBindings = applied,
            TrackpadModes = trackpadModes,
            Warnings = warnings,
            BaselineSource = baselineSource,
            DiffSummary = diffSummary
        };
    }

    /// <summary>
    /// 生成全清零模板。必须要有真实、完整的 desktop_neptune.vdf 基线；缺失时抛
    /// <see cref="InvalidOperationException"/>，绝不拿残缺的内置骨架凑数。
    /// </summary>
    private static TemplateBuild BuildBlankTemplate(string? baselinePath)
    {
        var resolvedBaseline = ResolveRequiredRealBaseline(baselinePath);
        var root = VdfParser.ParseFile(resolvedBaseline);
        if (!string.Equals(root.Key, "controller_mappings", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"基线 VDF 的根节点必须是 controller_mappings，实际为 \"{root.Key}\"。");
        }

        var oldTitle = root.GetScalar("title");
        var oldControllerType = root.GetScalar("controller_type");
        var groups = root.FindAll("group").Where(node => node.IsBlock).ToList();
        if (groups.Count == 0)
        {
            throw new InvalidOperationException("真实基线里没有任何 group，无法生成清零模板。");
        }

        root.SetScalar("controller_type", SteamSyncProfile.TritonControllerType);
        root.SetScalar("title", BlankTemplateTitle);

        foreach (var actionLayer in root.FindAll("action_layers").Where(node => node.IsBlock))
        {
            actionLayer.Children.Clear();
        }

        var removedBlocks = 0;
        foreach (var group in groups)
        {
            group.SetScalar("mode", "disabled");

            // 必须彻底删除 inputs / settings / gameactions：只清空 binding 仍会残留
            // absolute_mouse / scrollwheel / joystick_move 等模式的默认输出。
            for (var i = group.Children.Count - 1; i >= 0; i--)
            {
                var child = group.Children[i];
                if (child.IsBlock
                    && (string.Equals(child.Key, "inputs", StringComparison.Ordinal)
                        || string.Equals(child.Key, "settings", StringComparison.Ordinal)
                        || string.Equals(child.Key, "gameactions", StringComparison.Ordinal)))
                {
                    group.Children.RemoveAt(i);
                    removedBlocks++;
                }
            }
        }

        var settings = root.GetOrAddBlock("settings");
        settings.SetScalar("left_trackpad_mode", "0");
        settings.SetScalar("right_trackpad_mode", "0");

        var vdfText = VdfParser.Serialize(root);
        VdfNode reparsed;
        try
        {
            reparsed = VdfParser.Parse(vdfText);
        }
        catch (VdfParseException ex)
        {
            throw new InvalidOperationException($"生成后的清零 VDF 文本无法重新解析：{ex.Message}", ex);
        }

        if (!reparsed.DeepEquals(root))
        {
            throw new InvalidOperationException("生成后的清零 VDF 文本往返解析后与内存 AST 不一致。");
        }

        VerifyBlankTemplate(reparsed);

        var diffLines = new List<string>
        {
            $"[字段] controller_type：{oldControllerType ?? "(缺失)"} → {SteamSyncProfile.TritonControllerType}",
            $"[字段] title：{oldTitle ?? "(缺失)"} → {BlankTemplateTitle}",
            $"[清零] 遍历全部 {groups.Count} 个 group：mode → disabled，删除 {removedBlocks} 个 inputs/settings/gameactions 块",
            "[清零] action_layers 已清空；settings.left_trackpad_mode=0、right_trackpad_mode=0",
            "[保留] actions、preset 与 group_source_bindings 骨架原样保留",
            "[校验] 全树 0 个 binding 节点、0 个输出 token（key_press / mouse_button / mouse_wheel / xinput_button / controller_action）",
        };

        return new TemplateBuild
        {
            Root = root,
            VdfText = vdfText,
            ResolvedActions = new Dictionary<string, ResolvedAction>(StringComparer.OrdinalIgnoreCase),
            AppliedBindings = new List<AppliedBinding>(),
            TrackpadModes = new List<AppliedTrackpadMode>(),
            Warnings = new List<string>(),
            BaselineSource = resolvedBaseline,
            DiffSummary = $"基线：{resolvedBaseline}\n{string.Join("\n", diffLines)}",
        };
    }

    /// <summary>清零模板必须有真实基线；找不到就抛中文异常（而不是退回内置最小骨架）。</summary>
    private static string ResolveRequiredRealBaseline(string? baselineVdfPath)
    {
        if (!string.IsNullOrWhiteSpace(baselineVdfPath))
        {
            if (!File.Exists(baselineVdfPath))
            {
                throw new FileNotFoundException(
                    $"找不到真实的 desktop_neptune.vdf 基线：{baselineVdfPath}。清零模板不会使用内置最小骨架，已中止。",
                    baselineVdfPath);
            }

            return Path.GetFullPath(baselineVdfPath);
        }

        var steamRoot = DetectSteamInstallDir();
        if (steamRoot is not null)
        {
            var candidate = Path.Combine(steamRoot, "controller_base", "desktop_neptune.vdf");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new InvalidOperationException(
            "找不到真实的 controller_base\\desktop_neptune.vdf 基线文件，无法生成清零模板（不会用残缺的内置骨架）。" +
            "请确认 Steam 已安装，或用 baselineVdfPath 显式指定基线。");
    }

    /// <summary>
    /// 清零模板的完整校验：全部 group disabled 且不再有 inputs/settings/gameactions；
    /// 全树零 binding 节点、零输出 token；actions / preset / group_source_bindings 骨架仍在；
    /// action_layers 已清空；两张触摸板 mode 设为 0。
    /// </summary>
    private static void VerifyBlankTemplate(VdfNode root)
    {
        if (!string.Equals(root.Key, "controller_mappings", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("清零校验失败：根节点不是 controller_mappings。");
        }

        if (!string.Equals(root.GetScalar("controller_type"), SteamSyncProfile.TritonControllerType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("清零校验失败：controller_type 不是 controller_triton。");
        }

        if (!string.Equals(root.GetScalar("title"), BlankTemplateTitle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"清零校验失败：title 应为 \"{BlankTemplateTitle}\"，实际为 \"{root.GetScalar("title") ?? "(缺失)"}\"。");
        }

        var groups = root.FindAll("group").Where(node => node.IsBlock).ToList();
        if (groups.Count == 0)
        {
            throw new InvalidOperationException("清零校验失败：一个 group 都没有。");
        }

        foreach (var group in groups)
        {
            var groupId = group.GetScalar("id") ?? "(无 id)";
            if (!string.Equals(group.GetScalar("mode"), "disabled", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"清零校验失败：group {groupId} 的 mode 应为 disabled，实际为 \"{group.GetScalar("mode") ?? "(缺失)"}\"。");
            }

            if (group.FindBlock("inputs") is not null
                || group.FindBlock("settings") is not null
                || group.FindBlock("gameactions") is not null)
            {
                throw new InvalidOperationException(
                    $"清零校验失败：group {groupId} 仍残留 inputs / settings / gameactions 块。");
            }
        }

        if (ContainsAnyOutputToken(root))
        {
            throw new InvalidOperationException("清零校验失败：全树仍存在 binding 节点或输出 token。");
        }

        foreach (var actionLayer in root.FindAll("action_layers").Where(node => node.IsBlock))
        {
            if (actionLayer.Children.Count > 0)
            {
                throw new InvalidOperationException("清零校验失败：action_layers 没有清空。");
            }
        }

        var settings = root.FindBlock("settings")
                       ?? throw new InvalidOperationException("清零校验失败：根 settings 块缺失。");
        if (!string.Equals(settings.GetScalar("left_trackpad_mode"), "0", StringComparison.Ordinal)
            || !string.Equals(settings.GetScalar("right_trackpad_mode"), "0", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("清零校验失败：settings.left_trackpad_mode / right_trackpad_mode 应为 0。");
        }

        if (root.FindBlock("actions") is null)
        {
            throw new InvalidOperationException("清零校验失败：actions 块缺失。");
        }

        var presets = root.FindAll("preset").Where(node => node.IsBlock).ToList();
        if (presets.Count == 0)
        {
            throw new InvalidOperationException("清零校验失败：preset 骨架缺失。");
        }

        foreach (var preset in presets)
        {
            if (preset.FindBlock("group_source_bindings") is null)
            {
                throw new InvalidOperationException("清零校验失败：preset 的 group_source_bindings 骨架缺失。");
            }
        }
    }

    /// <summary>全树是否还存在任何产出节点（binding）或输出 token。</summary>
    private static bool ContainsAnyOutputToken(VdfNode root)
    {
        foreach (var node in root.Descendants())
        {
            if (string.Equals(node.Key, "binding", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!node.IsScalar || string.IsNullOrEmpty(node.Value))
            {
                continue;
            }

            var value = node.Value;
            if (value.Contains("key_press", StringComparison.OrdinalIgnoreCase)
                || value.Contains("mouse_button", StringComparison.OrdinalIgnoreCase)
                || value.Contains("mouse_wheel", StringComparison.OrdinalIgnoreCase)
                || value.Contains("xinput_button", StringComparison.OrdinalIgnoreCase)
                || value.Contains("controller_action", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, ResolvedAction> ValidateAndResolve(SteamSyncProfile profile)
    {
        var templateTitle = profile.TemplateTitle;
        if (string.IsNullOrWhiteSpace(templateTitle))
        {
            throw new ArgumentException("SteamSyncProfile.TemplateTitle 不能为空。", nameof(profile));
        }

        var controllerType = (profile.ControllerType ?? string.Empty).Trim();
        if (!string.Equals(controllerType, SteamSyncProfile.TritonControllerType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"GenerateTritonTemplateVdf 仅支持 controller_type={SteamSyncProfile.TritonControllerType}，" +
                $"实际为 \"{controllerType}\"。",
                nameof(profile));
        }

        if (!Enum.IsDefined(typeof(SteamTrackpadMode), profile.LeftTrackpadMode))
        {
            throw new ArgumentOutOfRangeException(nameof(profile), profile.LeftTrackpadMode, "未知的左触摸板模式。");
        }

        if (!Enum.IsDefined(typeof(SteamTrackpadMode), profile.RightTrackpadMode))
        {
            throw new ArgumentOutOfRangeException(nameof(profile), profile.RightTrackpadMode, "未知的右触摸板模式。");
        }

        if (profile.Bindings is null)
        {
            throw new ArgumentException("SteamSyncProfile.Bindings 不能为 null。", nameof(profile));
        }

        var provided = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in profile.Bindings)
        {
            var rawKey = pair.Key?.Trim();
            var inputName = SteamSyncProfile.BindingInputNames.FirstOrDefault(
                name => string.Equals(name, rawKey, StringComparison.OrdinalIgnoreCase));

            if (inputName is null)
            {
                throw new ArgumentException(
                    $"profile.Bindings 包含未知输入槽位 \"{pair.Key}\"；允许的槽位是：" +
                    $"{string.Join("、", SteamSyncProfile.BindingInputNames)}。",
                    nameof(profile));
            }

            if (provided.ContainsKey(inputName))
            {
                throw new ArgumentException($"profile.Bindings 重复提供输入槽位 \"{inputName}\"。", nameof(profile));
            }

            if (string.IsNullOrWhiteSpace(pair.Value))
            {
                throw new ArgumentException($"profile.Bindings[\"{inputName}\"] 的规范动作为空。", nameof(profile));
            }

            provided[inputName] = pair.Value.Trim();
        }

        var missing = SteamSyncProfile.BindingInputNames.Where(name => !provided.ContainsKey(name)).ToList();
        if (missing.Count > 0)
        {
            throw new ArgumentException(
                $"profile.Bindings 缺少输入槽位：{string.Join("、", missing)}。", nameof(profile));
        }

        var resolved = new Dictionary<string, ResolvedAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in BindingTargets)
        {
            var canonicalAction = provided[target.Input];
            var bindingText = SteamKeyTokenMap.MapAction(canonicalAction);
            resolved[target.Input] = new ResolvedAction(canonicalAction, bindingText);
        }

        return resolved;
    }

    private static void VerifyTemplateAgainstProfile(
        VdfNode root,
        SteamSyncProfile profile,
        Dictionary<string, ResolvedAction> resolvedActions)
    {
        if (!string.Equals(root.Key, "controller_mappings", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("校验失败：根节点不是 controller_mappings。");
        }

        if (!string.Equals(root.GetScalar("controller_type"), profile.ControllerType.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"校验失败：controller_type 应为 \"{profile.ControllerType.Trim()}\"。" +
                $"实际为 \"{root.GetScalar("controller_type") ?? "(缺失)"}\"。");
        }

        if (!string.Equals(root.GetScalar("title"), profile.TemplateTitle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"校验失败：title 应为 \"{profile.TemplateTitle}\"，实际为 \"{root.GetScalar("title") ?? "(缺失)"}\"。");
        }

        var context = GetDefaultLayoutContext(root);
        var verifiedBindings = 0;

        foreach (var target in BindingTargets)
        {
            var expected = resolvedActions[target.Input].BindingText;
            var inputs = FindTargetInputNodes(context, target);

            foreach (var (groupId, inputNode) in inputs)
            {
                var bindingsBlock = GetFullPressBindingsBlock(inputNode);
                var bindings = bindingsBlock?.FindAll("binding").Where(node => node.IsScalar).ToList();

                if (bindings is null || bindings.Count != 1 ||
                    !string.Equals(bindings[0].Value, expected, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"校验失败：{target.Input}（{target.VdfInput}，group {groupId}）的 Full_Press binding " +
                        $"应为 \"{expected}\"，实际为 \"{bindings?.FirstOrDefault()?.Value ?? "(缺失)"}\"（binding 数 {bindings?.Count ?? 0}）。");
                }

                verifiedBindings++;
            }
        }

        if (verifiedBindings < BindingTargets.Length)
        {
            throw new InvalidOperationException(
                $"校验失败：只找到并验证了 {verifiedBindings} 个绑定，期望至少 {BindingTargets.Length} 个。");
        }

        VerifyTrackpadMode(context, "left_trackpad", profile.LeftTrackpadMode);
        VerifyTrackpadMode(context, "right_trackpad", profile.RightTrackpadMode);
    }

    private static void VerifyTrackpadMode(
        DefaultLayoutContext context, string source, SteamTrackpadMode mode)
    {
        var expected = MapTrackpadMode(mode);
        var groups = ResolveActiveGroups(context, source);
        if (groups.Count == 0)
        {
            throw new InvalidOperationException($"校验失败：Default 预设没有激活的 {source} group。");
        }

        foreach (var (groupId, group) in groups)
        {
            var actual = group.GetScalar("mode");
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"校验失败：{source}（group {groupId}）的 mode 应为 \"{expected}\"，实际为 \"{actual ?? "(缺失)"}\"。");
            }
        }
    }

    private static DefaultLayoutContext GetDefaultLayoutContext(VdfNode root)
    {
        var presets = root.FindAll("preset").Where(node => node.IsBlock).ToList();
        var preset = presets.FirstOrDefault(node =>
                         string.Equals(node.GetScalar("name"), "Default", StringComparison.Ordinal))
                     ?? presets.FirstOrDefault(node =>
                         string.Equals(node.GetScalar("id"), "0", StringComparison.Ordinal));

        if (preset is null)
        {
            throw new InvalidOperationException("基线缺少名为 Default 的 preset，无法定位 Desktop 动作集。");
        }

        var sourceBlock = preset.FindBlock("group_source_bindings")
                          ?? throw new InvalidOperationException("Default 预设缺少 group_source_bindings 块。");

        var sourceBindings = new List<SourceBindingEntry>();
        foreach (var child in sourceBlock.Children)
        {
            if (!child.IsScalar || string.IsNullOrWhiteSpace(child.Value))
            {
                continue;
            }

            var tokens = child.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                continue;
            }

            // "dpad active modeshift" 是按住组合键时才生效的附加层，不是 Default 的常规激活映射；
            // 只把纯 active 项当作目标，避免误改 modeshift 层里的 group。
            var isActive = tokens.Skip(1).Any(token =>
                               string.Equals(token, "active", StringComparison.OrdinalIgnoreCase)) &&
                           !tokens.Skip(1).Any(token =>
                               string.Equals(token, "modeshift", StringComparison.OrdinalIgnoreCase));
            sourceBindings.Add(new SourceBindingEntry(child.Key, tokens[0], isActive));
        }

        var groupsById = new Dictionary<string, VdfNode>(StringComparer.Ordinal);
        foreach (var group in root.FindAll("group").Where(node => node.IsBlock))
        {
            var id = group.GetScalar("id");
            if (id is not null && !groupsById.ContainsKey(id))
            {
                groupsById[id] = group;
            }
        }

        return new DefaultLayoutContext
        {
            Preset = preset,
            SourceBindings = sourceBindings,
            GroupsById = groupsById
        };
    }

    private static List<(string GroupId, VdfNode Group)> ResolveActiveGroups(
        DefaultLayoutContext context, string source)
    {
        var result = new List<(string GroupId, VdfNode Group)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in context.SourceBindings)
        {
            if (!entry.IsActive ||
                !string.Equals(entry.Source, source, StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(entry.GroupId))
            {
                continue;
            }

            if (context.GroupsById.TryGetValue(entry.GroupId, out var group))
            {
                result.Add((entry.GroupId, group));
            }
        }

        return result;
    }

    private static List<(string GroupId, VdfNode InputNode)> FindTargetInputNodes(
        DefaultLayoutContext context, BindingTarget target)
    {
        var groups = ResolveActiveGroups(context, target.Source);
        if (groups.Count == 0)
        {
            throw new InvalidOperationException(
                $"基线 Default 预设没有激活的 \"{target.Source}\" group，无法写入 {target.Input}。");
        }

        var result = new List<(string GroupId, VdfNode InputNode)>();
        foreach (var (groupId, group) in groups)
        {
            var inputs = group.FindBlock("inputs");
            var inputNode = inputs?.Children.FirstOrDefault(node =>
                node.IsBlock && string.Equals(node.Key, target.VdfInput, StringComparison.Ordinal));

            if (inputNode is not null)
            {
                result.Add((groupId, inputNode));
            }
        }

        if (result.Count == 0)
        {
            throw new InvalidOperationException(
                $"基线 Default 预设的激活 {target.Source} group 中没有 {target.VdfInput} 输入口，无法写入 {target.Input}。");
        }

        return result;
    }

    private static VdfNode? GetFullPressBlock(VdfNode inputNode)
    {
        var activators = inputNode.FindBlock("activators");
        return activators?.Children.FirstOrDefault(node =>
            node.IsBlock && string.Equals(node.Key, "Full_Press", StringComparison.OrdinalIgnoreCase));
    }

    private static VdfNode? GetFullPressBindingsBlock(VdfNode inputNode) =>
        GetFullPressBlock(inputNode)?.FindBlock("bindings");

    private static string? GetFullPressBindingText(VdfNode inputNode) =>
        GetFullPressBindingsBlock(inputNode)?
            .FindAll("binding")
            .FirstOrDefault(node => node.IsScalar)?
            .Value;

    private static void SetFullPressBinding(VdfNode inputNode, string bindingText)
    {
        var activators = inputNode.GetOrAddBlock("activators");
        var fullPress = activators.Children.FirstOrDefault(node =>
            node.IsBlock && string.Equals(node.Key, "Full_Press", StringComparison.OrdinalIgnoreCase));

        if (fullPress is null)
        {
            fullPress = new VdfNode("Full_Press");
            activators.Children.Add(fullPress);
        }

        var bindings = fullPress.GetOrAddBlock("bindings");
        bindings.Children.Clear();
        bindings.Children.Add(new VdfNode("binding", bindingText));
    }

    private static void ApplyTrackpadSource(
        DefaultLayoutContext context,
        string source,
        string trackpadName,
        SteamTrackpadMode mode,
        Dictionary<string, string?> oldTrackpadModes,
        List<AppliedTrackpadMode> appliedTrackpadModes)
    {
        var groups = ResolveActiveGroups(context, source);
        if (groups.Count == 0)
        {
            throw new InvalidOperationException(
                $"基线 Default 预设没有激活的 {source} group，无法设置 {trackpadName} 模式。");
        }

        var vdfMode = MapTrackpadMode(mode);

        foreach (var (groupId, group) in groups)
        {
            var currentMode = group.GetScalar("mode");
            oldTrackpadModes[TrackpadHistoryKey(trackpadName, groupId)] = currentMode;

            if (!string.Equals(currentMode, vdfMode, StringComparison.Ordinal))
            {
                group.SetScalar("mode", vdfMode);

                switch (mode)
                {
                    case SteamTrackpadMode.ScrollWheel2D:
                        RebuildScrollWheelInputs(group);
                        break;
                    case SteamTrackpadMode.Mouse:
                        RebuildMouseInputs(group);
                        break;
                    case SteamTrackpadMode.Disabled:
                        // disabled 模式本身不依赖 inputs；保留原来的 inputs 块避免丢信息。
                        break;
                }
            }

            appliedTrackpadModes.Add(new AppliedTrackpadMode(trackpadName, source, groupId, vdfMode));
        }
    }

    private static string MapTrackpadMode(SteamTrackpadMode mode) => mode switch
    {
        SteamTrackpadMode.ScrollWheel2D => "scrollwheel",
        SteamTrackpadMode.Mouse => "absolute_mouse",
        SteamTrackpadMode.Disabled => "disabled",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知的触摸板模式。")
    };

    private static void RebuildScrollWheelInputs(VdfNode group)
    {
        var inputs = new VdfNode("inputs");
        inputs.Add(CreateActivatorInput("scroll_clockwise", "Full_Press", "mouse_wheel SCROLL_DOWN"));
        inputs.Add(CreateActivatorInput("scroll_counterclockwise", "Full_Press", "mouse_wheel SCROLL_UP"));
        inputs.Add(CreateActivatorInput("click", "Soft_Press", "mouse_button MIDDLE"));
        ReplaceInputsBlock(group, inputs);

        var settings = group.GetOrAddBlock("settings");
        if (settings.GetScalar("scroll_angle") is null)
        {
            settings.Add("scroll_angle", "160");
        }
    }

    private static void RebuildMouseInputs(VdfNode group)
    {
        var inputs = new VdfNode("inputs");
        inputs.Add(CreateActivatorInput("click", "Soft_Press", "mouse_button LEFT"));
        ReplaceInputsBlock(group, inputs);
    }

    private static void ReplaceInputsBlock(VdfNode group, VdfNode newInputs)
    {
        var firstIndex = -1;
        for (var i = group.Children.Count - 1; i >= 0; i--)
        {
            var child = group.Children[i];
            if (child.IsBlock && string.Equals(child.Key, "inputs", StringComparison.Ordinal))
            {
                firstIndex = i;
                group.Children.RemoveAt(i);
            }
        }

        if (firstIndex >= 0 && firstIndex <= group.Children.Count)
        {
            group.Children.Insert(firstIndex, newInputs);
        }
        else
        {
            group.Children.Add(newInputs);
        }
    }

    private static VdfNode CreateActivatorInput(string inputName, string activatorName, string binding)
    {
        var input = new VdfNode(inputName);
        var activators = input.AddBlock("activators");
        var activator = activators.AddBlock(activatorName);
        activator.AddBlock("bindings").Add("binding", binding);
        input.AddBlock("disabled_activators");
        return input;
    }

    private static string BindingHistoryKey(string input, string groupId, string vdfInput) =>
        $"{input}|{groupId}|{vdfInput}";

    private static string TrackpadHistoryKey(string trackpad, string groupId) =>
        $"{trackpad}|{groupId}";

    // ---------------------------------------------------------------------
    // 写入
    // ---------------------------------------------------------------------

    private static string ResolveExistingSteamDir(string? steamDir)
    {
        if (string.IsNullOrWhiteSpace(steamDir))
        {
            throw new InvalidOperationException(
                "未找到 Steam 安装目录：注册表 HKCU\\Software\\Valve\\Steam\\SteamPath 与默认路径均不可用。" +
                "请显式传入 steamDir。");
        }

        var normalized = NormalizeSteamPath(steamDir);
        if (normalized is null || !Directory.Exists(normalized))
        {
            throw new DirectoryNotFoundException($"Steam 安装目录不存在：{steamDir}。");
        }

        return normalized;
    }

    private static string NormalizeOutputFileName(string? outputFileName, SteamTemplateMode mode = SteamTemplateMode.Mapped)
    {
        if (string.IsNullOrWhiteSpace(outputFileName))
        {
            return mode == SteamTemplateMode.BlankPassthrough ? BlankTemplateFileName : DefaultTemplateFileName;
        }

        var name = outputFileName.Trim();
        if (name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('\\') ||
            name.Contains('/') ||
            !string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "outputFileName 只能是 templates 目录下的单个文件名，不能包含路径分隔符或非法字符。",
                nameof(outputFileName));
        }

        if (!name.EndsWith(".vdf", StringComparison.OrdinalIgnoreCase))
        {
            name += ".vdf";
        }

        return name;
    }

    private static void AtomicWriteAllText(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath)
                        ?? throw new InvalidOperationException($"目标路径没有父目录：{targetPath}");
        var tempPath = Path.Combine(
            directory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
            using (var stream = new FileStream(
                       tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       bufferSize: 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            // 临时文件与目标文件在同一目录（同一卷），覆盖重命名是原子替换。
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // 清理临时文件失败不应掩盖原始写入异常。
            }

            throw;
        }
    }

    private static List<string> BuildNextStepGuide(string targetPath, string templateTitle) => new()
    {
        "1. 打开 Steam → 设置 → 控制器 → Steam Controller 桌面布局（2026 款 Steam Controller 的 controller_type 为 controller_triton）。",
        $"2. 在模板下拉框中选择 “{templateTitle}”（文件 {Path.GetFileName(targetPath)}），应用并确认保存为当前桌面配置。",
        "3. 回到桌面验证：右触摸板移动指针；R1 左键、L1 右键、X 右 Ctrl、A 回车、B Esc、Y 中键，D-Pad 为方向键。",
        "4. 若模板列表里暂时看不到新模板：完全退出并重启 Steam 后再查看；本工具只写 controller_base\\templates\\，不会改 413080 的云同步 autosave。"
    };

    private static List<string> BuildBlankNextStepGuide(string targetPath) => new()
    {
        "1. 打开 Steam → 设置 → 控制器 → Steam Controller 桌面布局（2026 款 Steam Controller 的 controller_type 为 controller_triton）。",
        $"2. 在模板下拉框中选择 “{BlankTemplateTitle}”（文件 {Path.GetFileName(targetPath)}），应用并保存为当前桌面配置。",
        "3. 把 DeskMouse 的 Steam 共存策略设为「仅游戏时礼让（OffOnlyInGame）」：Steam 桌面空闲时由 DeskMouse 接管，进入游戏后立刻礼让、退出游戏 400ms 后收回。",
        "4. 清零布局禁用全部 group 的输入输出、只保留骨架；本工具只写 controller_base\\templates\\，不会改 413080 的云同步 autosave。"
    };

    // ---------------------------------------------------------------------
    // 只读巡检
    // ---------------------------------------------------------------------

    private static SteamConfigSetScan ScanConfigSetFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var (hint, serialHint) = InferConfigSetTarget(fileName);

        try
        {
            var root = VdfParser.ParseFile(filePath);
            var container = string.Equals(root.Key, "controller_config", StringComparison.Ordinal)
                ? root
                : root.FindBlock("controller_config") ?? root;

            var entryBlocks = container.Children.Where(child => child.IsBlock).ToList();
            var appIds = entryBlocks.Select(child => child.Key).ToList();
            var desktopEntry = entryBlocks.FirstOrDefault(child => string.Equals(child.Key, DesktopAppId, StringComparison.Ordinal));

            return new SteamConfigSetScan
            {
                Path = fullPath,
                FileName = fileName,
                ControllerTypeHint = hint,
                SerialNumberHint = serialHint,
                EntryCount = entryBlocks.Count,
                AppIds = appIds.AsReadOnly(),
                Has413080Entry = desktopEntry is not null,
                Entry413080Summary = desktopEntry is null ? null : SummarizeScalarBlock(desktopEntry),
                Error = null
            };
        }
        catch (Exception ex)
        {
            return new SteamConfigSetScan
            {
                Path = fullPath,
                FileName = fileName,
                ControllerTypeHint = hint,
                SerialNumberHint = serialHint,
                Error = ex.Message
            };
        }
    }

    private static (string? ControllerTypeHint, string? SerialNumberHint) InferConfigSetTarget(string fileName)
    {
        const string prefix = "configset_";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".vdf", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var inner = fileName[prefix.Length..^4];
        if (string.IsNullOrWhiteSpace(inner))
        {
            return (null, null);
        }

        return inner.StartsWith("controller_", StringComparison.OrdinalIgnoreCase)
            ? (inner, null)
            : (null, inner);
    }

    private static string SummarizeScalarBlock(VdfNode block)
    {
        var pairs = block.Children
            .Where(child => child.IsScalar)
            .Select(child => $"{child.Key}={child.Value}")
            .ToList();

        return pairs.Count == 0 ? "(空块)" : string.Join(", ", pairs);
    }

    private static SteamDesktopLayoutScan ScanDesktopLayoutFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        var fullPath = Path.GetFullPath(filePath);

        try
        {
            var root = VdfParser.ParseFile(filePath);
            var presets = root.FindAll("preset").Where(node => node.IsBlock).ToList();
            var presetNames = presets
                .Select(preset => preset.GetScalar("name") ?? preset.GetScalar("id") ?? "(未命名)")
                .ToList();
            var groupBlocks = root.FindAll("group").Where(node => node.IsBlock).ToList();
            var nonDisabledGroups = groupBlocks
                .Where(group => !string.Equals(group.GetScalar("mode"), "disabled", StringComparison.OrdinalIgnoreCase))
                .Select(group => group.GetScalar("id") ?? "(无 id)")
                .ToList();
            var isEffectivelyBlank = groupBlocks.Count > 0
                                     && nonDisabledGroups.Count == 0
                                     && !ContainsAnyOutputToken(root);

            var summaries = new List<SteamKeyBindingSummary>();
            var unsupported = new List<string>();
            string? defaultPresetName = null;
            string? leftTrackpadMode = null;
            string? rightTrackpadMode = null;

            try
            {
                var context = GetDefaultLayoutContext(root);
                defaultPresetName = context.Preset.GetScalar("name") ?? "Default";

                foreach (var target in BindingTargets)
                {
                    var groups = ResolveActiveGroups(context, target.Source);
                    if (groups.Count == 0)
                    {
                        unsupported.Add($"Default 预设缺少激活的 {target.Source} 来源（{target.Input}）。");
                        continue;
                    }

                    var foundInput = false;

                    foreach (var (groupId, group) in groups)
                    {
                        var inputNode = group.FindBlock("inputs")?.Children.FirstOrDefault(node =>
                            node.IsBlock && string.Equals(node.Key, target.VdfInput, StringComparison.Ordinal));

                        if (inputNode is null)
                        {
                            continue;
                        }

                        foundInput = true;
                        var bindingText = GetFullPressBindingText(inputNode) ?? string.Empty;
                        string? canonical = null;
                        if (bindingText.Length > 0 &&
                            SteamKeyTokenMap.TryMapBinding(bindingText, out var mapped))
                        {
                            canonical = mapped;
                        }

                        summaries.Add(new SteamKeyBindingSummary
                        {
                            Input = target.Input,
                            GroupId = groupId,
                            Source = target.Source,
                            VdfInput = target.VdfInput,
                            BindingText = bindingText,
                            CanonicalAction = canonical
                        });

                        if (canonical is null)
                        {
                            unsupported.Add(
                                $"{target.Input}（{target.VdfInput}）：\"{(bindingText.Length == 0 ? "(空)" : bindingText)}\" 无法 1:1 映射为桌面鼠标规范动作。");
                        }
                    }

                    if (!foundInput)
                    {
                        unsupported.Add($"Default 预设的 {target.Source} group 中缺少 {target.VdfInput} 输入口（{target.Input}）。");
                    }
                }

                leftTrackpadMode = ReadTrackpadMode(context, "left_trackpad", unsupported);
                rightTrackpadMode = ReadTrackpadMode(context, "right_trackpad", unsupported);
            }
            catch (Exception ex)
            {
                unsupported.Add($"Default 预设结构无法完整解析：{ex.Message}");
            }

            return new SteamDesktopLayoutScan
            {
                Path = fullPath,
                FileName = fileName,
                Title = root.GetScalar("title"),
                ControllerType = root.GetScalar("controller_type"),
                Description = root.GetScalar("description"),
                GroupCount = groupBlocks.Count,
                EnabledGroupCount = nonDisabledGroups.Count,
                NonDisabledGroups = nonDisabledGroups.AsReadOnly(),
                IsEffectivelyBlank = isEffectivelyBlank,
                PresetCount = presets.Count,
                PresetNames = presetNames.AsReadOnly(),
                DefaultPresetName = defaultPresetName,
                LeftTrackpadMode = leftTrackpadMode,
                RightTrackpadMode = rightTrackpadMode,
                KeySummaries = summaries.AsReadOnly(),
                UnsupportedItems = unsupported.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Error = null
            };
        }
        catch (Exception ex)
        {
            return new SteamDesktopLayoutScan
            {
                Path = fullPath,
                FileName = fileName,
                Error = ex.Message
            };
        }
    }

    private static string? ReadTrackpadMode(
        DefaultLayoutContext context, string source, List<string> unsupported)
    {
        var groups = ResolveActiveGroups(context, source);
        if (groups.Count == 0)
        {
            unsupported.Add($"Default 预设缺少激活的 {source} group。");
            return null;
        }

        var mode = groups[0].Group.GetScalar("mode");
        if (string.IsNullOrWhiteSpace(mode))
        {
            unsupported.Add($"{source}（group {groups[0].GroupId}）缺少 mode 字段。");
            return null;
        }

        return mode;
    }

    private static (string? AccountId, string? AccountName) DetectCurrentAccount(string steamRoot)
    {
        var loginUsersPath = Path.Combine(steamRoot, "config", "loginusers.vdf");
        if (!File.Exists(loginUsersPath))
        {
            return (null, null);
        }

        try
        {
            var root = VdfParser.ParseFile(loginUsersPath);
            var usersBlock = string.Equals(root.Key, "users", StringComparison.Ordinal)
                ? root
                : root.FindBlock("users");
            var userNodes = usersBlock?.Children.Where(child => child.IsBlock).ToList();

            if (userNodes is null || userNodes.Count == 0)
            {
                return (null, null);
            }

            var chosen = userNodes.FirstOrDefault(node =>
                             string.Equals(node.GetScalar("MostRecent"), "1", StringComparison.Ordinal))
                         ?? userNodes.FirstOrDefault(node =>
                             string.Equals(node.GetScalar("AutoLogin"), "1", StringComparison.Ordinal))
                         ?? userNodes
                             .OrderByDescending(node =>
                                 long.TryParse(node.GetScalar("Timestamp"), out var timestamp) ? timestamp : 0L)
                             .First();

            string? accountId = null;
            if (long.TryParse(chosen.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var steamId64) &&
                steamId64 > SteamId64Base)
            {
                accountId = (steamId64 - SteamId64Base).ToString(CultureInfo.InvariantCulture);
            }

            var accountName = chosen.GetScalar("AccountName") ?? chosen.GetScalar("PersonaName");
            return (accountId, accountName);
        }
        catch
        {
            return (null, null);
        }
    }

    // ---------------------------------------------------------------------
    // 注册表与路径小工具
    // ---------------------------------------------------------------------

    [SupportedOSPlatform("windows")]
    private static string? ReadRegistryString(string subKeyPath, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeSteamPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var normalized = path.Trim().Trim('"').Replace('/', '\\');
            var full = Path.GetFullPath(normalized);
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return null;
        }
    }
}
