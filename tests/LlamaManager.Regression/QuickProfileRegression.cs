using System.IO;
using System.Text.Json;
using LlamaManager.Engines;
using LlamaManager.Models;
using LlamaManager.Services;
using static Program;

internal static class QuickProfileRegression
{
    public static void Run(string root)
    {
        var work = Path.Combine(root, "quick-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var polyRoot = Path.Combine(work, "engines", "polystrata");
            _ = CreateFakeBundle(polyRoot, "v0.2.20-poly.6-cuda-13.0");
            _ = CreateFakeBundle(polyRoot, "v0.2.20-poly.10-cuda-13.0");
            _ = CreateFakeBundle(polyRoot, "v0.2.20-poly.11-cuda-13.0");

            var qwenDir = Path.Combine(work, "Qwen4-35B-A3B");
            var inkDir = Path.Combine(work, "Inkling-2-Mini");
            Directory.CreateDirectory(qwenDir);
            Directory.CreateDirectory(inkDir);

            var qwenModel = Path.Combine(qwenDir, "Qwen4-35B-A3B-VAL-APEX-MiniPlus-V3-00001-of-00002.gguf");
            var gsqModel = Path.Combine(qwenDir, "Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-00001-of-00002.gguf");
            var qwenMtp = Path.Combine(qwenDir, "mtp-Qwen4-35B-A3B-Q4_0.gguf");
            var qwenDflash = Path.Combine(qwenDir, "DFlash2");
            var inkModel = Path.Combine(inkDir, "Inkling-2-Mini-GSQ-RCO-IQ3_S.gguf");
            var inkDspark = Path.Combine(inkDir, "dspark-Inkling-2-Mini-Q8_0_Old.gguf");
            var inkMmproj = Path.Combine(inkDir, "mmproj-Inkling-2-Mini-BF16.gguf");
            foreach (var file in new[] { qwenModel, gsqModel, qwenMtp, inkModel, inkDspark, inkMmproj })
                File.WriteAllBytes(file, []);
            Directory.CreateDirectory(qwenDflash);
            File.WriteAllText(Path.Combine(qwenDflash, "config.json"), "{}");
            File.WriteAllText(Path.Combine(qwenDflash, "model.safetensors"), "weights");

            var backend = BackendRegistry.ServerById("polystrata")!;
            Equal(QuickModelFamily.Qwen4, QuickProfileService.IdentifyFamily(qwenModel));
            Equal(QuickModelFamily.Inkling2, QuickProfileService.IdentifyFamily(inkModel));

            // 1. Default Qwen4 128K is SSD-mmap safe (~6.8 GB private RAM): coldLut=0, --no-draft, 7168 MiB expert cache.
            var initial = new EngineSettings { ModelPath = qwenModel };
            var q128Safe = QuickProfileService.ApplyPolyStrataProfile(initial, qwenModel, QuickProfileKind.Agent128K, highMemoryLut: false, polystrataEnginesRoot: polyRoot);
            Equal(QuickProfileKind.Agent128K, QuickProfileService.DetectActiveProfile(q128Safe, qwenModel, backend));
            Check(!QuickProfileService.IsHighMemoryLutActive(q128Safe, qwenModel), "default Qwen4 must keep highMemoryLut=false");
            Check(q128Safe.Parameters["packageRoot"].Contains("v0.2.20-poly.11", StringComparison.OrdinalIgnoreCase), "Qwen4 must bind the newest compatible poly release");
            Equal("v0.2.20-poly.11", q128Safe.Parameters["releaseVersion"]);
            Equal("v0.2.20-poly.11", QuickProfileService.DescribeRuntimeVersion(QuickModelFamily.Qwen4, polyRoot));

            var (q128Rc, q128SafeArgs) = BuildRunConfig(backend, q128Safe, work);
            Equal("off", q128Rc.GetProperty("drafting").GetString());
            Check(q128SafeArgs.Contains("--max-context") && q128SafeArgs[q128SafeArgs.IndexOf("--max-context") + 1] == "131072", "Qwen4 128K missing context");
            Check(q128SafeArgs.Contains("--basinkv") && !q128SafeArgs.Contains("--kv"), "Qwen4 128K must use basinkv without --kv");
            Check(q128SafeArgs.Contains("--basinkv-kv-quant") && q128SafeArgs[q128SafeArgs.IndexOf("--basinkv-kv-quant") + 1] == "wht_int4", "Qwen4 128K missing wht_int4");
            Check(q128SafeArgs.Contains("--vram-pool") && !q128SafeArgs.Contains("--draft-model") && !q128SafeArgs.Contains("--cold-lut"), "default Qwen4 must omit --cold-lut and --draft-model");
            Check(q128SafeArgs.Contains("--prompt-batch") && q128SafeArgs[q128SafeArgs.IndexOf("--prompt-batch") + 1] == "512", "Qwen4 missing prompt-batch 512");
            Check(q128SafeArgs.Contains("--ram-experts-mib") && q128SafeArgs[q128SafeArgs.IndexOf("--ram-experts-mib") + 1] == "7168", "default Qwen4 128K must set ram-experts-mib to 7168");
            Check(q128SafeArgs.Contains("--threads") && q128SafeArgs[q128SafeArgs.IndexOf("--threads") + 1] == "10", "default Qwen4 128K must use the measured 10 workers");
            Check(q128SafeArgs.Contains("--expert-profile"), "missing auto --expert-profile");

            var stableRoot = Path.Combine(work, "engines", "polystrata-stable-selection");
            _ = CreateFakeBundle(stableRoot, "v0.2.20-poly.16-rc.3-cuda-13.0");
            _ = CreateFakeBundle(stableRoot, "v0.2.20-poly.15-cuda-13.0");
            _ = CreateFakeBundle(stableRoot, "v0.2.20-poly.16-cuda-13.0");
            Equal("v0.2.20-poly.16", QuickProfileService.DescribeRuntimeVersion(QuickModelFamily.Qwen4, stableRoot));
            var stableGsq = QuickProfileService.ApplyPolyStrataProfile(initial, gsqModel, QuickProfileKind.Fast32K,
                polystrataEnginesRoot: stableRoot);
            Equal("v0.2.20-poly.16", stableGsq.Parameters["releaseVersion"]);
            Check(stableGsq.ExecutablePath.Contains("v0.2.20-poly.16-cuda-13.0\\engine-poly\\strata-poly.exe", StringComparison.OrdinalIgnoreCase),
                "stable Qwen4 profile selected a prerelease bundle");

            // A missing newer bundle must fall back to the verified poly.10, not bind a nonexistent path.
            var olderRoot = Path.Combine(work, "engines", "polystrata-older");
            _ = CreateFakeBundle(olderRoot, "v0.2.20-poly.10-cuda-13.0");
            var q128Older = QuickProfileService.ApplyPolyStrataProfile(initial, qwenModel, QuickProfileKind.Agent128K, highMemoryLut: false, polystrataEnginesRoot: olderRoot);
            Check(q128Older.Parameters["packageRoot"].Contains("v0.2.20-poly.10", StringComparison.OrdinalIgnoreCase), "Qwen4 fallback must use poly.10");

            // Opt-in highMemoryLut=true enables --cold-lut and paired MTP draft.
            var q32High = QuickProfileService.ApplyPolyStrataProfile(q128Safe, qwenModel, QuickProfileKind.Fast32K, highMemoryLut: true, polystrataEnginesRoot: polyRoot);
            Equal(QuickProfileKind.Fast32K, QuickProfileService.DetectActiveProfile(q32High, qwenModel, backend));
            Check(QuickProfileService.IsHighMemoryLutActive(q32High, qwenModel), "expected highMemoryLut=true when coldLut=1");
            var (_, q32HighArgs) = BuildRunConfig(backend, q32High, work);
            Check(q32HighArgs.Contains("--max-context") && q32HighArgs[q32HighArgs.IndexOf("--max-context") + 1] == "32768", "Qwen4 32K missing context");
            Check(q32HighArgs.Contains("--kv") && q32HighArgs[q32HighArgs.IndexOf("--kv") + 1] == "q8_0", "Qwen4 32K missing --kv q8_0");
            Check(q32HighArgs.Contains("--cold-lut") && q32HighArgs.Contains("--draft-model"), "highMemoryLut=true must include --cold-lut and --draft-model");
            Check(!q32HighArgs.Contains("--basinkv"), "Qwen4 32K must not enable basinkv");

            // 2. Inkling 2 128K switches to poly.6 and clears BasinKV + slow legacy dspark without clobbering Qwen4 preset.
            var inkSeed = q32High;
            inkSeed.ModelPresets[PathIdentity.Normalize(inkModel)] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mmproj"] = inkMmproj,
                ["draftModel"] = inkDspark,
            };
            var ink128 = QuickProfileService.ApplyPolyStrataProfile(inkSeed, inkModel, QuickProfileKind.Agent128K, polystrataEnginesRoot: polyRoot);
            Equal(QuickProfileKind.Agent128K, QuickProfileService.DetectActiveProfile(ink128, inkModel, backend));
            Check(ink128.Parameters["packageRoot"].Contains("v0.2.20-poly.6", StringComparison.OrdinalIgnoreCase), "Inkling must pin poly.6");
            Check(ink128.ExecutablePath.Contains("v0.2.20-poly.6", StringComparison.OrdinalIgnoreCase), "Inkling exe must match poly.6");

            var (inkRc, inkArgs) = BuildRunConfig(backend, ink128, work);
            Equal("off", inkRc.GetProperty("drafting").GetString());
            Check(inkArgs.Contains("--max-context") && inkArgs[inkArgs.IndexOf("--max-context") + 1] == "131072", "Inkling 128K missing context");
            Check(inkArgs.Contains("--kv") && inkArgs[inkArgs.IndexOf("--kv") + 1] == "fp8", "Inkling must use fp8 KV");
            Check(inkArgs.Contains("--attn-requant") && inkArgs[inkArgs.IndexOf("--attn-requant") + 1] == "q5_0", "Inkling missing q5_0");
            Check(inkArgs.Contains("--loop-bf16"), "Inkling missing --loop-bf16");
            Check(inkArgs.Contains("--vram-pool") && inkArgs.Contains("--prompt-batch"), "Inkling missing pool/prompt-batch");
            Check(!inkArgs.Contains("--basinkv"), "Inkling on poly.6 must never pass --basinkv");
            Check(!inkArgs.Contains("--draft-model"), "Inkling optimized preset disables legacy dspark draft");

            // Selecting back to Qwen4 restores Qwen4 32K cleanly including the newest poly release.
            var backToQwen = EngineModelConfiguration.SelectModel(ink128, qwenModel, backend.Parameters);
            Equal(QuickProfileKind.Fast32K, QuickProfileService.DetectActiveProfile(backToQwen, qwenModel, backend));
            Check(backToQwen.Parameters["packageRoot"].Contains("v0.2.20-poly.11", StringComparison.OrdinalIgnoreCase), "Switching back to Qwen4 lost poly.11 packageRoot");

            // Custom detection when edited manually.
            var custom = EngineModelConfiguration.SelectModel(backToQwen, qwenModel, backend.Parameters);
            EngineModelConfiguration.SetParameter(custom, qwenModel, "cacheBias", "0.3");
            Equal(QuickProfileKind.Custom, QuickProfileService.DetectActiveProfile(custom, qwenModel, backend));

            _ = CreateFakeBundle(polyRoot, "v0.2.20-poly.12-cuda-13.0");
            var gsq32 = QuickProfileService.ApplyPolyStrataProfile(ink128, gsqModel, QuickProfileKind.Fast32K,
                highMemoryLut: true, polystrataEnginesRoot: polyRoot);
            var gsq128 = QuickProfileService.ApplyPolyStrataProfile(gsq32, gsqModel, QuickProfileKind.Agent128K,
                polystrataEnginesRoot: polyRoot);
            foreach (var (settings, profile, context) in new[]
            {
                (gsq32, QuickProfileKind.Fast32K, "32768"),
                (gsq128, QuickProfileKind.Agent128K, "262144"),
            })
            {
                Equal(profile, QuickProfileService.DetectActiveProfile(settings, gsqModel, backend));
                Equal("v0.2.20-poly.12", settings.Parameters["releaseVersion"]);
                Equal("v0.2.20-poly.6", settings.ModelPresets[PathIdentity.Normalize(inkModel)]["releaseVersion"]);
                Check(!QuickProfileService.IsHighMemoryLutActive(settings, gsqModel), "GSQ must not enable the old high-memory profile");
                var (runConfig, arguments) = BuildRunConfig(backend, settings, work);
                Equal("dflash2", runConfig.GetProperty("drafting").GetString());
                var shortContext = profile == QuickProfileKind.Fast32K;
                Check(arguments.Contains("--vram-pool"), "GSQ must use the VRAM pool in both profiles");
                Check(arguments.Contains("--cache-bias") && arguments[arguments.IndexOf("--cache-bias") + 1] == "0.6",
                    "GSQ must pass the measured cache bias");
                Check(arguments.Contains("--draft-model"), "GSQ must pair the available DFlash2/MTP draft model");
                Check(PathIdentity.Equals(arguments[arguments.IndexOf("--draft-model") + 1], qwenDflash),
                    "GSQ must prefer the paired DFlash2 directory over a GGUF MTP file");
                Check(!arguments.Contains("--tail-skip") && !arguments.Contains("--cold-lut"),
                    "GSQ must not pass tail skip or high-memory LUT approximations");
                foreach (var (flag, value) in new[]
                {
                    ("--max-context", context), ("--vram-reserve-mib", "384"),
                    ("--threads", "4"), ("--prompt-batch", "512"), ("--ram-experts-mib", "7168"),
                }.Concat(shortContext ? new[] { ("--kv", "q8_0") } : Array.Empty<(string, string)>()))
                {
                    var flagIndex = arguments.IndexOf(flag);
                    Check(flagIndex >= 0 && flagIndex + 1 < arguments.Count && arguments[flagIndex + 1] == value,
                        $"GSQ {profile} must pass {flag} {value}");
                }
                Equal(!shortContext, arguments.Contains("--basinkv"));
                Equal(shortContext, arguments.Contains("--kv"));
            }
            Check(QuickProfileService.DescribeProfiles(gsqModel, highMemoryLut: true).All(profile => !profile.SupportsHighMemoryLut),
                "GSQ cards must not advertise the APEX high-memory option");
            EngineModelConfiguration.SetParameter(gsq128, gsqModel, "tailSkip", "6");
            Equal(QuickProfileKind.Custom, QuickProfileService.DetectActiveProfile(gsq128, gsqModel, backend));

            // llama.cpp fallback context switching.
            var llama128 = QuickProfileService.ApplyLlamaCppContextProfile(qwenModel, "-c 8192 --port 8080", QuickProfileKind.Agent128K, 8080);
            Check(llama128.Contains("-c 131072", StringComparison.Ordinal), "llama.cpp 128K context missing: " + llama128);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static (JsonElement Root, List<string> Args) BuildRunConfig(IServerBackend backend, EngineSettings settings, string work)
    {
        var cfg = new ManagerConfig { ActiveBackendId = "polystrata" };
        cfg.Engines["polystrata"] = settings;
        var json = ((StrataBackend)backend).BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")).GeneratedFiles.Values.Single();
        var root = JsonDocument.Parse(json).RootElement.Clone();
        var args = root.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
        return (root, args);
    }

    private static string CreateFakeBundle(string root, string folder)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(Path.Combine(dir, "engine-poly"));
        Directory.CreateDirectory(Path.Combine(dir, "terminal", "serve"));
        Directory.CreateDirectory(Path.Combine(dir, "runtime", "venv", "Scripts"));
        File.WriteAllBytes(Path.Combine(dir, "engine-poly", "strata-poly.exe"), []);
        File.WriteAllText(Path.Combine(dir, "terminal", "serve", "server.py"), "");
        File.WriteAllBytes(Path.Combine(dir, "runtime", "venv", "Scripts", "python.exe"), []);
        return dir;
    }
}
