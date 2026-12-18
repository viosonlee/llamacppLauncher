using System.IO;
using System.Globalization;
using LlamaManager.Engines;
using LlamaManager.Models;

namespace LlamaManager.Services;

public enum QuickProfileKind
{
    Fast32K,
    Agent128K,
    Custom,
}

public enum QuickModelFamily
{
    Qwen4,
    Inkling2,
    Generic,
}

public sealed record QuickProfileDescriptor(
    QuickProfileKind Kind,
    string Title,
    string Subtitle,
    string Detail,
    bool SupportsHighMemoryLut,
    bool IsHighMemoryLutActive);

public static class QuickProfileService
{
    private const string Qwen4FallbackVersion = "v0.2.20-poly.10";
    private const string Inkling2Version = "v0.2.20-poly.6";
    private const string Qwen4MinimumVersion = "v0.2.20-poly.10";
    private const string GsqHotTokens = "2048";
    private const string GsqHistoryQuant = "wht_int4";

    private static bool IsGsqWeight(string? path) =>
        Path.GetFileName(path)?.Contains("GSQ-RCO", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Classifies the selected model so one-click profiles never mix Qwen4 and Inkling flags.</summary>
    public static QuickModelFamily IdentifyFamily(string? modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return QuickModelFamily.Generic;
        var name = Path.GetFileName(modelPath);
        var arch = GgufService.TryReadShards(modelPath)?.Architecture ?? "";
        if (arch.StartsWith("inkling", StringComparison.OrdinalIgnoreCase)
            || arch.Equals("clover_moe", StringComparison.OrdinalIgnoreCase)
            || name.Contains("inkling", StringComparison.OrdinalIgnoreCase))
            return QuickModelFamily.Inkling2;
        if (arch.Equals("qwen4exp", StringComparison.OrdinalIgnoreCase)
            || name.Contains("qwen4", StringComparison.OrdinalIgnoreCase))
            return QuickModelFamily.Qwen4;
        return QuickModelFamily.Generic;
    }

    /// <summary>Describes both one-click presets for the active model so UI copy reflects verified numbers.</summary>
    public static IReadOnlyList<QuickProfileDescriptor> DescribeProfiles(string? modelPath, bool highMemoryLut = false)
    {
        var family = IdentifyFamily(modelPath);
        return family switch
        {
            QuickModelFamily.Qwen4 when IsGsqWeight(modelPath) =>
            [
                new(QuickProfileKind.Fast32K,
                    "⚡ 32K 日常性能",
                    "本机短提示约 27–30 tok/s · Q8 KV + DFlash2",
                    "32768 上下文，Q8 KV，4 个线程，512 批量，预留 384 MiB，DFlash2 草稿解码和 7168 MiB 冷专家缓存。cacheBias=0.6 用于速度调优。",
                    SupportsHighMemoryLut: false, IsHighMemoryLutActive: false),
                new(QuickProfileKind.Agent128K,
                    "🧠 256K Agent 长上下文",
                    "本机短提示约 29 tok/s · BasinKV + DFlash2",
                    "262144 上下文，BasinKV 默认稀疏历史，4 个线程，512 批量，预留 384 MiB，DFlash2 草稿解码和 7168 MiB 冷专家缓存。",
                    SupportsHighMemoryLut: false, IsHighMemoryLutActive: false),
            ],
            QuickModelFamily.Qwen4 =>
            [
                new(QuickProfileKind.Fast32K,
                    "⚡ 32K 极速性能",
                    highMemoryLut ? "约 50–61 tok/s · LUT 重排 (~18 GB 内存)" : "约 40+ tok/s · 约 12 秒快启 · ~7 GB 内存",
                    highMemoryLut
                        ? "32K + q8_0 + vramPool + pb=512 + bias=0.6 + ram=3584 + cold-lut + MTP（需高空闲内存）。"
                        : "32K + q8_0 + vramPool + pb=512 + bias=0.6 + ram=7168 + expert-profile，N-gram 留 SSD mmap 不爆内存。",
                    SupportsHighMemoryLut: true, IsHighMemoryLutActive: highMemoryLut),
                new(QuickProfileKind.Agent128K,
                    "🧠 128K Agent 长上下文",
                    highMemoryLut ? "128K BasinKV · ~58 tok/s (~18 GB 内存)" : "128K BasinKV · 39–43 tok/s · ~7.7 GB 内存",
                    highMemoryLut
                        ? "131072 + BasinKV(2048/wht_int4/cap=8) + vramPool + pb=512 + bias=0.6 + ram=2816 + cold-lut + MTP。"
                        : "131072 + BasinKV(2048/wht_int4/cap=8) + vramPool + pb=512 + bias=0.6 + ram=7168 + expert-profile（N-gram 留 SSD，稳跑 43 tok/s）。",
                    SupportsHighMemoryLut: true, IsHighMemoryLutActive: highMemoryLut),
            ],
            QuickModelFamily.Inkling2 =>
            [
                new(QuickProfileKind.Fast32K,
                    "⚡ 32K 极速性能",
                    "约 46.5 tok/s · 约 10 秒快启 · poly.6",
                    "32K 上下文 + FP8 KV + vramPool + pb=512 + bias=0.6 + ram=3584 + q5_0/BF16，关闭占显存旧草稿以多驻留 1/3 专家。",
                    SupportsHighMemoryLut: false, IsHighMemoryLutActive: false),
                new(QuickProfileKind.Agent128K,
                    "🧠 128K Agent 长上下文",
                    "128K FP8 · 46 tok/s / 16K 30 tok/s · 约 10 秒启",
                    "131072 上下文 + FP8 KV + vramPool + pb=512 + bias=0.6 + ram=3584 + q5_0/BF16（实测大海捞针与工具调用 100% 通过）。",
                    SupportsHighMemoryLut: false, IsHighMemoryLutActive: false),
            ],
            _ =>
            [
                new(QuickProfileKind.Fast32K,
                    "⚡ 32K 极速性能",
                    "32K 上下文 + 显存池优化",
                    "32768 上下文 + q8_0 + vramPool + pb=512 + tailSkip=6，自动保留当前模型独立草稿与视觉配置。",
                    SupportsHighMemoryLut: false, IsHighMemoryLutActive: false),
                new(QuickProfileKind.Agent128K,
                    "🧠 128K Agent 长上下文",
                    "131072 长上下文 + BasinKV / q8_0",
                    "131072 上下文（qwen35moe/qwen4exp 自动启用 BasinKV wht_int4，其余模型使用 q8_0）+ vramPool + pb=512。",
                    SupportsHighMemoryLut: false, IsHighMemoryLutActive: false),
            ],
        };
    }

    /// <summary>Detects which one-click profile currently matches the engine settings.</summary>
    public static QuickProfileKind DetectActiveProfile(EngineSettings? settings, string? modelPath, IEngineBackend? backend)
    {
        if (backend == null) return QuickProfileKind.Custom;
        if (backend is LlamaCppBackend) return QuickProfileKind.Custom;
        if (settings == null || string.IsNullOrWhiteSpace(modelPath)) return QuickProfileKind.Custom;

        var p = settings.Parameters;
        var ctx = Get(p, "context");
        var family = IdentifyFamily(modelPath);

        if (family == QuickModelFamily.Qwen4)
        {
            if (IsGsqWeight(modelPath))
            {
                if (Get(p, "cacheBias") != "0.6" || Get(p, "tailSkip") != "0" || Get(p, "drafting") != "dflash2"
                    || Get(p, "coldLut") != "0" || Get(p, "threads") != "4" || Get(p, "ramExpertsMib") != "7168"
                    || Get(p, "vramPool") != "1" || Get(p, "promptBatch") != "512")
                    return QuickProfileKind.Custom;
                if (ctx == "32768" && Get(p, "basinkv") == "0" && Get(p, "kv") == "q8_0" && Get(p, "vramReserveMib") == "384")
                    return QuickProfileKind.Fast32K;
                if (ctx == "262144" && Get(p, "vramReserveMib") == "384" && Get(p, "basinkv") == "1")
                    return QuickProfileKind.Agent128K;
                return QuickProfileKind.Custom;
            }
            if (ctx == "32768" && Get(p, "basinkv") != "1" && Get(p, "kv") == "q8_0"
                && Get(p, "vramPool") == "1" && Get(p, "promptBatch") == "512" && Get(p, "cacheBias") == "0.6")
                return QuickProfileKind.Fast32K;
            if (ctx == "131072" && Get(p, "basinkv") == "1" && Get(p, "basinkvKvQuant") == "wht_int4"
                && Get(p, "vramPool") == "1" && Get(p, "promptBatch") == "512" && Get(p, "cacheBias") == "0.6")
                return QuickProfileKind.Agent128K;
            return QuickProfileKind.Custom;
        }

        if (family == QuickModelFamily.Inkling2)
        {
            if (Get(p, "kv") == "fp8" && Get(p, "vramPool") == "1" && Get(p, "promptBatch") == "512"
                && Get(p, "cacheBias") == "0.6" && Get(p, "drafting") == "off")
            {
                if (ctx == "32768") return QuickProfileKind.Fast32K;
                if (ctx == "131072") return QuickProfileKind.Agent128K;
            }
            return QuickProfileKind.Custom;
        }

        if (ctx == "32768" && Get(p, "vramPool") == "1" && Get(p, "promptBatch") == "512") return QuickProfileKind.Fast32K;
        if (ctx == "131072" && Get(p, "vramPool") == "1" && Get(p, "promptBatch") == "512") return QuickProfileKind.Agent128K;
        return QuickProfileKind.Custom;
    }

    public static bool IsHighMemoryLutActive(EngineSettings? settings, string? modelPath) =>
        IdentifyFamily(modelPath) == QuickModelFamily.Qwen4
        && !IsGsqWeight(modelPath)
        && settings != null
        && Get(settings.Parameters, "coldLut") == "1";

    /// <summary>
    /// The version label the quick-profile UI should show. Qwen4 uses the newest installed
    /// compatible bundle; Inkling 2 stays pinned to its verified bundle.
    /// </summary>
    public static string DescribeRuntimeVersion(QuickModelFamily family, string? polystrataEnginesRoot = null)
    {
        if (family == QuickModelFamily.Inkling2) return Inkling2Version;
        if (family != QuickModelFamily.Qwen4) return "";
        return FindPreferredQwen4Bundle(polystrataEnginesRoot) is { } bundle
            ? Path.GetFileName(bundle).Split("-cuda-", 2)[0]
            : Qwen4FallbackVersion;
    }

    /// <summary>Applies a validated one-click profile onto a deep copy of <paramref name="settings"/> for PolyStrata.</summary>
    public static EngineSettings ApplyPolyStrataProfile(
        EngineSettings settings,
        string modelPath,
        QuickProfileKind profile,
        bool highMemoryLut = false,
        string? polystrataEnginesRoot = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (profile == QuickProfileKind.Custom)
            throw new ArgumentException("请选择具体的预设方案。", nameof(profile));

        var schema = BackendRegistry.ServerById("polystrata")!.Parameters;
        var fullModel = Path.GetFullPath(modelPath);
        var updated = EngineModelConfiguration.SelectModel(settings, fullModel, schema);
        var family = IdentifyFamily(fullModel);
        var gsq = family == QuickModelFamily.Qwen4 && IsGsqWeight(fullModel);
        if (gsq) highMemoryLut = false;
        var arch = GgufService.TryReadShards(fullModel)?.Architecture ?? "";

        void Set(string key, string value) => EngineModelConfiguration.SetParameter(updated, fullModel, key, value);

        // Preserve endpoint basics cleanly.
        if (string.IsNullOrWhiteSpace(Get(updated.Parameters, "servePort"))) Set("servePort", "8080");
        if (string.IsNullOrWhiteSpace(Get(updated.Parameters, "host"))) Set("host", "127.0.0.1");

        // Ensure packageRoot/serveRoot/pythonPath point at the engine version proven compatible for the family.
        ApplyFamilyRuntimePaths(updated, fullModel, family, polystrataEnginesRoot);

        // Common small-VRAM safeguards verified on the local RTX 2060 6 GB.
        Set("vramReserveMib", gsq ? "384" : "256");
        Set("vramPool", "1");
        Set("promptBatch", "512");
        Set("tailSkip", gsq ? "0" : "6");
        Set("tensorCoreMma", "1");
        Set("polyFlashAttention", "1");
        Set("anthropicThinking", "model");
        Set("conversationCache", "");
        Set("deferRank", "");
        // Four workers kept PCIe expert transfers from competing with the GPU on the local 8-core CPU.
        Set("threads", gsq ? "4" : "10");
        Set("batchMtp", "0");

        if (family == QuickModelFamily.Qwen4)
        {
            var pairedDraft = ModelPairingService.FindPairedDraftModel(fullModel) ?? "";
            Set("cacheBias", "0.6");
            // GSQ uses the measured external DFlash2 drafter; other Qwen4 profiles retain their prior safe default.
            Set("drafting", gsq ? "dflash2" : (highMemoryLut ? "" : "off"));
            Set("draftModel", gsq || highMemoryLut ? pairedDraft : "");
            Set("mmproj", "");
            Set("reasoningEffort", "high");
            Set("attnRequant", "");
            Set("loopBf16", "0");
            Set("coldLut", highMemoryLut ? "1" : "0");

            var shortContext = profile == QuickProfileKind.Fast32K;
            var basin = !shortContext;
            Set("context", gsq && !shortContext ? "262144" : (shortContext ? "32768" : "131072"));
            Set("kv", "q8_0");
            Set("basinkv", basin ? "1" : "0");
            Set("basinkvResident", basin && !gsq ? GsqHotTokens : "");
            Set("basinkvCap", basin && !gsq ? "8" : "");
            Set("basinkvIndex", basin && !gsq ? "quest" : "");
            Set("basinkvKvQuant", basin && !gsq ? GsqHistoryQuant : "");
            Set("ramExpertsMib", highMemoryLut ? (shortContext ? "3584" : "2816") : "7168");
        }
        else if (family == QuickModelFamily.Inkling2)
        {
            // Inkling 2 (inkling2_loop) drops legacy low-acceptance dspark and frees VRAM via fp8 + vramPool (+380 experts).
            Set("context", profile == QuickProfileKind.Agent128K ? "131072" : "32768");
            Set("kv", "fp8");
            Set("basinkv", "0");
            Set("basinkvResident", "");
            Set("basinkvCap", "");
            Set("basinkvIndex", "");
            Set("basinkvKvQuant", "");
            Set("cacheBias", "0.6");
            Set("ramExpertsMib", "3584");
            Set("attnRequant", "q5_0");
            Set("loopBf16", "1");
            Set("coldLut", "0");
            Set("drafting", "off");
            Set("draftModel", "");
            Set("mmproj", "");
            Set("reasoningEffort", "");
        }
        else
        {
            var pairedDraft = ModelPairingService.FindPairedDraftModel(fullModel) ?? "";
            var pairedMmproj = ModelPairingService.FindPairedMmproj(fullModel) ?? "";
            Set("drafting", "");
            Set("draftModel", pairedDraft);
            Set("mmproj", pairedMmproj);
            Set("coldLut", "0");
            if (profile == QuickProfileKind.Agent128K)
            {
                Set("context", "131072");
                if (arch.Equals("qwen35moe", StringComparison.OrdinalIgnoreCase))
                {
                    Set("basinkv", "1");
                    Set("basinkvResident", "2048");
                    Set("basinkvCap", "8");
                    Set("basinkvIndex", "quest");
                    Set("basinkvKvQuant", "wht_int4");
                    Set("ramExpertsMib", "2048");
                }
                else
                {
                    Set("basinkv", "0");
                    Set("kv", "q8_0");
                    Set("ramExpertsMib", "2560");
                }
            }
            else
            {
                Set("context", "32768");
                Set("basinkv", "0");
                Set("kv", "q8_0");
                Set("ramExpertsMib", "2560");
            }
        }

        return updated;
    }

    /// <summary>Updates llama.cpp raw arguments cleanly when toggling 32K vs 128K context.</summary>
    public static string ApplyLlamaCppContextProfile(string modelPath, string? currentArgs, QuickProfileKind profile, int port)
    {
        if (profile == QuickProfileKind.Custom) return currentArgs ?? "";
        var baseArgs = string.IsNullOrWhiteSpace(currentArgs)
            ? PresetService.GeneratePresetArgs(modelPath, port)
            : currentArgs;
        var ctx = profile == QuickProfileKind.Agent128K ? "131072" : "32768";
        return new LauncherArguments(baseArgs).Set("-c", ctx);
    }

    private static void ApplyFamilyRuntimePaths(
        EngineSettings settings,
        string fullModel,
        QuickModelFamily family,
        string? polystrataEnginesRoot)
    {
        var root = !string.IsNullOrWhiteSpace(polystrataEnginesRoot)
            ? polystrataEnginesRoot
            : Path.Combine(ConfigService.GetManagerRoot(), "engines", "polystrata");
        if (!Directory.Exists(root)) return;

        var preferredVersion = family == QuickModelFamily.Inkling2 ? Inkling2Version : null;
        var bundleDir = preferredVersion == null
            ? FindPreferredQwen4Bundle(root)
            : Directory.EnumerateDirectories(root, preferredVersion + "*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        if (bundleDir == null) return;

        var exe = Path.Combine(bundleDir, "engine-poly", "strata-poly.exe");
        var serveRoot = Path.Combine(bundleDir, "terminal");
        var python = Path.Combine(bundleDir, "runtime", "venv", "Scripts", "python.exe");
        if (!File.Exists(exe)) return;

        EngineModelConfiguration.SetParameter(settings, fullModel, "packageRoot", bundleDir);
        settings.ExecutablePath = exe;
        if (Directory.Exists(serveRoot)) EngineModelConfiguration.SetParameter(settings, fullModel, "serveRoot", serveRoot);
        if (File.Exists(python)) EngineModelConfiguration.SetParameter(settings, fullModel, "pythonPath", python);
        var actualVersion = preferredVersion ?? Path.GetFileName(bundleDir).Split("-cuda-", 2)[0];
        EngineModelConfiguration.SetParameter(settings, fullModel, "releaseVersion", actualVersion);
        EngineModelConfiguration.SetParameter(settings, fullModel, "runtimeCuda", "13.0");
    }

    /// <summary>
    /// Chooses the newest installed Qwen4-compatible bundle, but never below the first release
    /// that supports qwen4exp. Folder names are release identities; no network or model load.
    /// </summary>
    private static string? FindPreferredQwen4Bundle(string? polystrataEnginesRoot)
    {
        var root = !string.IsNullOrWhiteSpace(polystrataEnginesRoot)
            ? polystrataEnginesRoot
            : Path.Combine(ConfigService.GetManagerRoot(), "engines", "polystrata");
        if (!Directory.Exists(root)) return null;
        return Directory.EnumerateDirectories(root, "v0.2.20-poly.*-cuda-*")
            .Where(dir => File.Exists(Path.Combine(dir, "engine-poly", "strata-poly.exe")))
            .Where(dir => System.Text.RegularExpressions.Regex.IsMatch(
                Path.GetFileName(dir).Split("-cuda-", 2)[0], @"^v?\d+\.\d+\.\d+-poly\.\d+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .Where(dir => ComparePolyVersions(Path.GetFileName(dir).Split("-cuda-", 2)[0], Qwen4MinimumVersion) >= 0)
            .OrderByDescending(dir => dir, Comparer<string>.Create(ComparePolyBundlePaths))
            .FirstOrDefault();
    }

    private static int ComparePolyBundlePaths(string left, string right) =>
        ComparePolyVersions(Path.GetFileName(left).Split("-cuda-", 2)[0], Path.GetFileName(right).Split("-cuda-", 2)[0]);

    private static int ComparePolyVersions(string left, string right)
    {
        var a = System.Text.RegularExpressions.Regex.Match(left, @"^v?(\d{1,6})\.(\d{1,6})\.(\d{1,6})-poly\.(\d{1,6})$");
        var b = System.Text.RegularExpressions.Regex.Match(right, @"^v?(\d{1,6})\.(\d{1,6})\.(\d{1,6})-poly\.(\d{1,6})$");
        if (!a.Success || !b.Success) return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        foreach (var group in new[] { 1, 2, 3, 4 })
        {
            if (!int.TryParse(a.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var av) ||
                !int.TryParse(b.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bv))
                return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
            var comparison = av.CompareTo(bv);
            if (comparison != 0) return comparison;
        }
        return 0;
    }

    private static string Get(IReadOnlyDictionary<string, string> parameters, string key) =>
        parameters.TryGetValue(key, out var value) ? value.Trim() : "";
}
