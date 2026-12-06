using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaManager.Engines;
using LlamaManager.Models;
using LlamaManager.Services;
using static Program;

internal static class PolyV02AdaptationRegression
{
    public static async Task RunTerminalLayoutInstallAsync(string root)
    {
        using var fixture = new TerminalInstallFixture(root);
        var updated = await EngineAcquisitionService.UpdateAsync("polystrata", fixture.Log, CancellationToken.None);
        Check(updated.Updated && updated.LatestVersion == "v0.2.20-poly.6", "v0.2.20-poly.6 update failed");
        var installed = updated.PackageRoot!;
        var expectedServeRoot = Path.Combine(installed, "terminal");
        Check(Directory.Exists(expectedServeRoot), "terminal/ runtime layout was not extracted");
        Check(File.Exists(Path.Combine(expectedServeRoot, "serve", "server.py")), "terminal/serve/server.py missing");
        Check(File.Exists(Path.Combine(expectedServeRoot, "strata_control", "__init__.py")), "terminal/strata_control missing");
        Check(File.Exists(Path.Combine(expectedServeRoot, "strata_cli", "__init__.py")), "terminal/strata_cli missing");
        Check(File.Exists(Path.Combine(expectedServeRoot, "tools", "strata_tokenizer.py")), "terminal/tools/strata_tokenizer.py missing");
        Check(File.Exists(Path.Combine(installed, "runtime", "venv", "Scripts", "python.exe")), "private venv missing at packageRoot");
        var cfg = ConfigService.ReadConfig();
        Check(PathIdentity.Equals(expectedServeRoot, cfg.Engines["polystrata"].Parameters["serveRoot"]), "serveRoot did not point to terminal/");
        Check(PathIdentity.Equals(Path.Combine(expectedServeRoot, "serve", "server.py"),
            StrataBackend.ResolveServer(cfg, StrataBackend.PolyProfile)), "ResolveServer did not find terminal/serve/server.py");

        // Mismatched BUILD.version vs engine/CMakeLists.txt must still be rejected.
        fixture.ReleaseBuildVersion = "0.1.99";
        fixture.Tag = "v0.2.20-poly.7";
        var failed = false;
        try { await EngineAcquisitionService.UpdateAsync("polystrata", fixture.Log, CancellationToken.None); }
        catch (InvalidDataException) { failed = true; }
        Check(failed, "mismatched BUILD.json vs CMakeLists.txt version was accepted");
    }

    public static void RunInklingAndV02Parameters(string root)
    {
        var work = Path.Combine(root, "inkling-v02-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            // Inkling 2 Mini compatibility with MXFP4 (39), IQ1_S (19), Q2_0 (42) and architecture inkling2_loop
            var modelPath = Path.Combine(work, "Inkling-2-Mini-UD-Q2_K_XL.gguf");
            File.WriteAllBytes(modelPath, Fixtures.StrataGguf(gateType: 39, upType: 19, downType: 42, layers: 24, arch: "inkling2_loop"));
            var dsparkPath = Path.Combine(work, "dspark-Inkling-2-Mini-Q8_0.gguf");
            File.WriteAllBytes(dsparkPath, Fixtures.Gguf(moe: false));

            var md = GgufService.ReadShards(modelPath);
            var report = PolyStrataCompatibility.Analyze(md);
            Check(report.Runnable, "Inkling 2 MXFP4/IQ1_S/Q2_0 was blocked: " + string.Join("; ", report.Blockers));
            Check(report.Notes.Any(n => n.Contains("Inkling 2")), "Inkling 2 architecture note missing");

            Check(ModelPairingService.IsAuxiliaryWeight(dsparkPath), "dspark-*.gguf was not recognized as auxiliary draft weight");
            Check(ModelPairingService.FindPairedDraftModel(modelPath) == null, "dspark-*.gguf must remain opt-in rather than forced into auto-pairing");

            var packageRoot = Path.Combine(work, "poly");
            var serveRoot = Path.Combine(packageRoot, "terminal");
            Directory.CreateDirectory(Path.Combine(packageRoot, "engine-poly"));
            Directory.CreateDirectory(Path.Combine(serveRoot, "serve"));
            var exe = Path.Combine(packageRoot, "engine-poly", "strata-poly.exe");
            var serverPy = Path.Combine(serveRoot, "serve", "server.py");
            var python = Path.Combine(packageRoot, "python.exe");
            File.WriteAllText(exe, "exe"); File.WriteAllText(serverPy, "py"); File.WriteAllText(python, "py");

            var cfg = new ManagerConfig();
            cfg.Engines["polystrata"] = new EngineSettings
            {
                ModelPath = modelPath,
                ExecutablePath = exe,
                Parameters = new()
                {
                    ["packageRoot"] = packageRoot,
                    ["serveRoot"] = serveRoot,
                    ["pythonPath"] = python,
                    ["batchMtp"] = "1",
                    ["attnRequant"] = "q5_k",
                    ["loopBf16"] = "1",
                    ["loopcdHidden"] = "0.2",
                    ["reasoningEffort"] = "low",
                    ["warmStart"] = "1",
                    ["fitMaxTokens"] = "0",
                    ["idleUnloadSeconds"] = "300",
                    ["draftModel"] = dsparkPath,
                },
            };

            var backend = new StrataBackend(StrataBackend.PolyProfile);
            var plan = backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok"));
            Equal(serveRoot, plan.WorkingDirectory);
            var runconfig = JsonDocument.Parse(plan.GeneratedFiles.Values.Single()).RootElement;
            Equal("inkling2_loop", runconfig.GetProperty("arch").GetString());
            Equal("low", runconfig.GetProperty("reasoning_effort").GetString());
            Check(runconfig.GetProperty("warm_start").GetBoolean(), "warm_start not written");
            Check(!runconfig.GetProperty("fit_max_tokens").GetBoolean(), "fit_max_tokens=false not written");
            Equal(300, runconfig.GetProperty("idle_unload_s").GetInt32());
            var args = runconfig.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
            Check(args.Contains("--batch-mtp"), "missing --batch-mtp");
            Check(args.Contains("--attn-requant") && args[args.IndexOf("--attn-requant") + 1] == "q5_k", "missing --attn-requant q5_k");
            Check(args.Contains("--loop-bf16"), "missing --loop-bf16");
            Check(args.Contains("--loopcd-hidden") && args[args.IndexOf("--loopcd-hidden") + 1] == "0.2", "missing --loopcd-hidden 0.2");
            Check(args.Contains("--draft-model") && PathIdentity.Equals(args[args.IndexOf("--draft-model") + 1], dsparkPath), "missing --draft-model");

            // Unset opt-in parameters must emit none of the new keys/flags.
            cfg.Engines["polystrata"].Parameters.Remove("batchMtp");
            cfg.Engines["polystrata"].Parameters.Remove("attnRequant");
            cfg.Engines["polystrata"].Parameters.Remove("loopBf16");
            cfg.Engines["polystrata"].Parameters.Remove("loopcdHidden");
            cfg.Engines["polystrata"].Parameters.Remove("reasoningEffort");
            cfg.Engines["polystrata"].Parameters.Remove("warmStart");
            cfg.Engines["polystrata"].Parameters.Remove("fitMaxTokens");
            cfg.Engines["polystrata"].Parameters.Remove("idleUnloadSeconds");
            cfg.Engines["polystrata"].Parameters["draftModel"] = "";
            var minimalJson = backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")).GeneratedFiles.Values.Single();
            var minimal = JsonDocument.Parse(minimalJson).RootElement;
            var minimalArgs = minimal.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
            Check(!minimal.TryGetProperty("warm_start", out _) && !minimal.TryGetProperty("reasoning_effort", out _) && !minimal.TryGetProperty("idle_unload_s", out _),
                "unset v0.2 parameters polluted minimal runconfig");
            Check(!minimalArgs.Contains("--draft-model"), "explicit empty draftModel still emitted --draft-model");
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    public static void RunPoly10Qwen4AndBasinKv(string root)
    {
        var work = Path.Combine(root, "poly10-qwen4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var modelPath = Path.Combine(work, "Qwen4-35B-A3B-UD-IQ2_XS.gguf");
            File.WriteAllBytes(modelPath, Fixtures.StrataGguf(gateType: 14, upType: 12, downType: 20, layers: 40, arch: "qwen4exp", mtp: true));
            var dflashDir = Path.Combine(work, "qwen4-dflash2");
            Directory.CreateDirectory(dflashDir);
            var dflashWeights = Path.Combine(dflashDir, "model.safetensors");
            File.WriteAllText(dflashWeights, "dflash2");

            var report = PolyStrataCompatibility.Analyze(GgufService.ReadShards(modelPath));
            Check(report.Runnable, "Qwen4 qwen4exp was blocked: " + string.Join("; ", report.Blockers));
            Check(report.Notes.Any(n => n.Contains("Qwen4-35B-A3B")), "Qwen4 architecture note missing");

            var packageRoot = Path.Combine(work, "poly");
            var serveRoot = Path.Combine(packageRoot, "terminal");
            Directory.CreateDirectory(Path.Combine(packageRoot, "engine-poly"));
            Directory.CreateDirectory(Path.Combine(serveRoot, "serve"));
            var exe = Path.Combine(packageRoot, "engine-poly", "strata-poly.exe");
            var serverPy = Path.Combine(serveRoot, "serve", "server.py");
            var python = Path.Combine(packageRoot, "python.exe");
            File.WriteAllText(exe, "exe"); File.WriteAllText(serverPy, "py"); File.WriteAllText(python, "py");

            var backend = new StrataBackend(StrataBackend.PolyProfile);
            // Disabled BasinKV emits no --basinkv* flags, allows q4_0/fp8 KV and cold-expert/DFlash2 directory options.
            var cfg = new ManagerConfig();
            cfg.Engines["polystrata"] = new EngineSettings
            {
                ModelPath = modelPath,
                ExecutablePath = exe,
                Parameters = new()
                {
                    ["packageRoot"] = packageRoot,
                    ["serveRoot"] = serveRoot,
                    ["pythonPath"] = python,
                    ["context"] = "65536",
                    ["kv"] = "q4_0",
                    ["basinkv"] = "0",
                    ["basinkvResident"] = "300",
                    ["drafting"] = "dflash2",
                    ["draftModel"] = dflashDir,
                    ["reasoningEffort"] = "off",
                    ["ramExpertsMib"] = "-1",
                    ["lockExperts"] = "1",
                    ["coldLut"] = "1",
                    ["vramPool"] = "1",
                    ["promptBatch"] = "512",
                    ["deferRank"] = "0",
                },
            };
            var json1 = backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")).GeneratedFiles.Values.Single();
            var rc1 = JsonDocument.Parse(json1).RootElement;
            Equal("qwen4exp", rc1.GetProperty("arch").GetString());
            Equal("dflash2", rc1.GetProperty("drafting").GetString());
            Equal("off", rc1.GetProperty("reasoning_effort").GetString());
            var args1 = rc1.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
            Check(!args1.Any(a => a.StartsWith("--basinkv", StringComparison.Ordinal)), "disabled BasinKV leaked flags");
            Check(args1.Contains("--kv") && args1[args1.IndexOf("--kv") + 1] == "q4_0", "missing --kv q4_0");
            Check(args1.Contains("--draft-model") && PathIdentity.Equals(args1[args1.IndexOf("--draft-model") + 1], dflashDir), "DFlash2 directory draftModel omitted");
            Check(args1.Contains("--ram-experts-mib") && args1[args1.IndexOf("--ram-experts-mib") + 1] == "-1", "missing --ram-experts-mib -1");
            Check(args1.Contains("--lock-experts") && args1.Contains("--cold-lut"), "missing cold-expert pin/LUT flags");
            Check(args1.Contains("--vram-pool"), "missing --vram-pool");
            Check(args1.Contains("--prompt-batch") && args1[args1.IndexOf("--prompt-batch") + 1] == "512", "missing --prompt-batch 512");
            Check(args1.Contains("--defer-rank") && args1[args1.IndexOf("--defer-rank") + 1] == "0", "missing --defer-rank 0");

            // Enabled BasinKV emits full BasinKV flags and omits conflicting --kv, while supporting .safetensors file path.
            cfg.Engines["polystrata"].Parameters["basinkv"] = "1";
            cfg.Engines["polystrata"].Parameters["basinkvResident"] = "4096";
            cfg.Engines["polystrata"].Parameters["basinkvCap"] = "16";
            cfg.Engines["polystrata"].Parameters["basinkvIndex"] = "sphere";
            cfg.Engines["polystrata"].Parameters["basinkvKvQuant"] = "wht_int4";
            cfg.Engines["polystrata"].Parameters["draftModel"] = dflashWeights;
            var json2 = backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")).GeneratedFiles.Values.Single();
            var args2 = JsonDocument.Parse(json2).RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
            Check(args2.Contains("--basinkv"), "missing --basinkv");
            Check(args2.Contains("--basinkv-resident") && args2[args2.IndexOf("--basinkv-resident") + 1] == "4096", "missing --basinkv-resident");
            Check(args2.Contains("--basinkv-cap") && args2[args2.IndexOf("--basinkv-cap") + 1] == "16", "missing --basinkv-cap");
            Check(args2.Contains("--basinkv-index") && args2[args2.IndexOf("--basinkv-index") + 1] == "sphere", "missing --basinkv-index");
            Check(args2.Contains("--basinkv-kv-quant") && args2[args2.IndexOf("--basinkv-kv-quant") + 1] == "wht_int4", "missing --basinkv-kv-quant");
            Check(!args2.Contains("--kv"), "BasinKV enabled still passed conflicting --kv");
            Check(args2.Contains("--draft-model") && PathIdentity.Equals(args2[args2.IndexOf("--draft-model") + 1], dflashWeights), "DFlash2 safetensors omitted");

            // Invalid BasinKV alignment / bounds and invalid ramExpertsMib=0 must refuse.
            cfg.Engines["polystrata"].Parameters["basinkvResident"] = "300";
            Throws<ArgumentException>(() => backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")));
            cfg.Engines["polystrata"].Parameters["basinkvResident"] = "2048";
            cfg.Engines["polystrata"].Parameters["basinkvCap"] = "99";
            Throws<ArgumentException>(() => backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")));
            cfg.Engines["polystrata"].Parameters["basinkvCap"] = "8";
            cfg.Engines["polystrata"].Parameters["ramExpertsMib"] = "0";
            Throws<ArgumentException>(() => backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")));
            cfg.Engines["polystrata"].Parameters["ramExpertsMib"] = "3584";
            cfg.Engines["polystrata"].Parameters["promptBatch"] = "0";
            Throws<ArgumentException>(() => backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")));
            cfg.Engines["polystrata"].Parameters["promptBatch"] = "";
            cfg.Engines["polystrata"].Parameters["vramPool"] = "0";
            var json3 = backend.BuildLaunch(new EngineStartRequest { Config = cfg }, Path.Combine(work, "tok")).GeneratedFiles.Values.Single();
            var args3 = JsonDocument.Parse(json3).RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
            Check(!args3.Contains("--vram-pool") && !args3.Contains("--prompt-batch"), "disabled vramPool or empty promptBatch leaked flags");
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    public static void RunLlamaSecurityAndUiFlags(string root)
    {
        var keyFile = Path.Combine(root, "api-key-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(keyFile, "file-secret-token\n");
        try
        {
            Equal("inline-secret", ServerService.ExtractApiKey("--port 8080 --api-key inline-secret -c 4096"));
            Equal("inline-secret", ServerService.ExtractApiKey("--api-key=inline-secret"));
            Equal("file-secret-token", ServerService.ExtractApiKey($"--api-key-file \"{keyFile}\""));
            var redacted = LauncherArguments.RedactSecretArguments("--host 127.0.0.1 --api-key super-secret-xyz --port 8080");
            Check(!redacted.Contains("super-secret-xyz", StringComparison.Ordinal) && redacted.Contains("--api-key ***", StringComparison.Ordinal),
                "API key leaked in redacted string: " + redacted);
            Equal("--host 127.0.0.1 --port 8080", LauncherArguments.RedactSecretArguments("--host 127.0.0.1 --port 8080"));

            var applied = LlamaCppParameters.Apply("-c 4096", "uiAgent", "1");
            applied = LlamaCppParameters.Apply(applied, "mediaAllowPrivateUrls", "1");
            var read = LlamaCppParameters.ReadFromArgs(applied);
            Equal("1", read["uiAgent"]);
            Equal("1", read["mediaAllowPrivateUrls"]);
            applied = LlamaCppParameters.Apply(applied, "uiAgent", "0");
            Check(!new LauncherArguments(applied).Has("--ui-agent") && new LauncherArguments(applied).Has("--media-allow-private-urls"),
                "boolean flag removal broke adjacent flag");
        }
        finally { File.Delete(keyFile); }
    }

    private sealed class TerminalInstallFixture : IDisposable
    {
        private readonly string _root, _work, _configPath, _backupPath;
        private readonly byte[]? _originalConfig, _originalBackup;
        private readonly Func<string, CancellationToken, Task<JsonArray?>> _releases = EngineAcquisitionService.ReleasesFetcher;
        private readonly Func<double> _capability = EngineAcquisitionService.DetectComputeCapability;
        private readonly Func<double> _driver = EngineAcquisitionService.DetectCudaVersion;
        private readonly Func<ReleaseAsset, string, ILogSink, CancellationToken, Task<string>> _archives = EngineAcquisitionService.ArchiveFetcher;
        private readonly Func<string, CancellationToken, Task<ReleaseAsset?>> _wheels = EngineAcquisitionService.RuntimeWheelFetcher;
        private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<BuiltInInstallation.ProbeOutput>> _setup = EngineAcquisitionService.SetupProcessRunner;
        private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<BuiltInInstallation.ProbeOutput>> _native = BuiltInInstallation.NativeProbe;
        private readonly HashSet<string> _existingEngines, _existingDownloads;
        public ILogSink Log { get; } = new DelegateLogSink(_ => { });
        public string Tag { get; set; } = "v0.2.20-poly.6";
        public string ReleaseBuildVersion { get; set; } = "0.1.66";

        public TerminalInstallFixture(string root)
        {
            _root = root;
            _work = Path.Combine(root, "poly-v02-fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_work);
            _configPath = Path.Combine(root, "llama-manager.config.json");
            _backupPath = _configPath + ".bak";
            _originalConfig = File.Exists(_configPath) ? File.ReadAllBytes(_configPath) : null;
            _originalBackup = File.Exists(_backupPath) ? File.ReadAllBytes(_backupPath) : null;
            _existingEngines = Dirs(EngineCatalog.EngineRoot(root, "polystrata"));
            _existingDownloads = Dirs(Path.Combine(root, "downloads", "polystrata"));

            var cfg = new ManagerConfig { ActiveBackendId = "polystrata" };
            cfg.Engines["polystrata"] = new EngineSettings { Parameters = new() { ["packageRoot"] = Path.Combine(_work, "missing") } };
            cfg.Normalize();
            new ConfigStore(_configPath).Save(cfg);

            EngineAcquisitionService.DetectComputeCapability = () => 8.6;
            EngineAcquisitionService.DetectCudaVersion = () => 13.5;
            EngineAcquisitionService.ReleasesFetcher = (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var bin = BuildBinaryZip();
                var sha = Hash(bin);
                return Task.FromResult<JsonArray?>(new JsonArray(new JsonObject
                {
                    ["tag_name"] = Tag,
                    ["assets"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "strata-poly-windows-x64-be429311cde9fc84.zip",
                        ["browser_download_url"] = $"https://github.com/{EngineCatalog.PolyStrataRepo}/releases/download/{Tag}/strata-poly-windows-x64-be429311cde9fc84.zip",
                        ["digest"] = "sha256:" + sha,
                    }),
                }));
            };
            EngineAcquisitionService.ArchiveFetcher = (asset, dir, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, asset.Name);
                if (asset.Name.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
                    File.Copy(BuildWheelZip(asset.Name), dest, overwrite: true);
                else if (asset.Name.StartsWith("strata-poly-", StringComparison.OrdinalIgnoreCase))
                    File.Copy(BuildBinaryZip(), dest, overwrite: true);
                else
                    File.Copy(BuildSourceZip(), dest, overwrite: true);
                return Task.FromResult(dest);
            };
            EngineAcquisitionService.RuntimeWheelFetcher = (pin, _) =>
            {
                var parts = pin.Split("==");
                var name = $"{parts[0].Replace('-', '_')}-{parts[1]}-py3-none-win_amd64.whl";
                var whl = BuildWheelZip(name);
                return Task.FromResult<ReleaseAsset?>(new ReleaseAsset(name, "https://files.pythonhosted.org/packages/test/" + name, Hash(whl)));
            };
            EngineAcquisitionService.SetupProcessRunner = (start, _, _) =>
            {
                if (start.ArgumentList.Contains("venv"))
                {
                    var venvDir = start.ArgumentList.Last();
                    Directory.CreateDirectory(Path.Combine(venvDir, "Scripts"));
                    File.WriteAllText(Path.Combine(venvDir, "Scripts", "python.exe"), "fake python");
                }
                return Task.FromResult(new BuiltInInstallation.ProbeOutput(0, "ok"));
            };
            BuiltInInstallation.NativeProbe = (start, _, _) =>
            {
                var name = Path.GetFileName(start.FileName);
                if (name.Equals("strata-poly.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new BuiltInInstallation.ProbeOutput(2, "usage: strata-poly --max-context N"));
                if (name.Equals("strata-vision.exe", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new BuiltInInstallation.ProbeOutput(2, "usage: strata-vision --mmproj A --model B"));
                if (name.Equals("python.exe", StringComparison.OrdinalIgnoreCase))
                {
                    Check(File.Exists(Path.Combine(start.WorkingDirectory, "serve", "server.py")) &&
                          File.Exists(Path.Combine(start.WorkingDirectory, "strata_control", "__init__.py")),
                        "Python probe cwd did not point to terminal/ source root: " + start.WorkingDirectory);
                    return Task.FromResult(new BuiltInInstallation.ProbeOutput(0, "PolyStrata imports OK"));
                }
                throw new InvalidOperationException("Unexpected native probe: " + start.FileName);
            };
        }

        private string BuildBinaryZip()
        {
            var path = Path.Combine(_work, $"bin-{Tag}-{ReleaseBuildVersion}.zip");
            if (File.Exists(path)) return path;
            var buildJson = JsonSerializer.Serialize(new
            {
                source = "release",
                version = ReleaseBuildVersion,
                archs = new[] { 75, 80, 86, 89, 120 },
                cuda = "13.0",
            });
            WriteZip(path, new Dictionary<string, string>
            {
                ["strata-poly.exe"] = "fake exe " + Tag,
                ["strata-vision.exe"] = "fake vision",
                ["BUILD.json"] = buildJson,
            });
            return path;
        }

        private string BuildSourceZip()
        {
            var path = Path.Combine(_work, $"src-{Tag}.zip");
            if (File.Exists(path)) return path;
            var prefix = $"PolyStrata-{Tag.TrimStart('v')}/";
            WriteZip(path, new Dictionary<string, string>
            {
                [prefix + "engine/CMakeLists.txt"] = "cmake_minimum_required(VERSION 3.24)\nproject(strata VERSION 0.1.66 LANGUAGES CXX)\n",
                [prefix + "terminal/setup.py"] = "CUDA_WHEELS = [\"nvidia-cublas==13.0.2.14\", \"nvidia-cuda-runtime==13.0.96\"]\n",
                [prefix + "terminal/requirements.txt"] = "numpy==2.5.3\n",
                [prefix + "terminal/serve/server.py"] = "# server\n",
                [prefix + "terminal/strata_control/__init__.py"] = "# control\n",
                [prefix + "terminal/strata_cli/__init__.py"] = "APP_NAME = 'PolyStrata'\nXDG_NAME = 'polystrata'\n",
                [prefix + "terminal/tools/strata_tokenizer.py"] = "# tok\n",
                [prefix + "terminal/tools/gguf_reader.py"] = "# reader\n",
                [prefix + "docs/README.md"] = "# skipped doc\n",
            });
            return path;
        }

        private string BuildWheelZip(string name)
        {
            var path = Path.Combine(_work, name);
            if (File.Exists(path)) return path;
            var files = name.Contains("cublas", StringComparison.OrdinalIgnoreCase)
                ? new Dictionary<string, string> { ["nvidia/cublas/bin/cublas64_13.dll"] = "dll", ["nvidia/cublas/bin/cublasLt64_13.dll"] = "dll" }
                : new Dictionary<string, string> { ["nvidia/cuda_runtime/bin/cudart64_13.dll"] = "dll" };
            WriteZip(path, files);
            return path;
        }

        private static void WriteZip(string path, Dictionary<string, string> entries)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        private static HashSet<string> Dirs(string parent) => Directory.Exists(parent)
            ? Directory.EnumerateDirectories(parent).Select(PathIdentity.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);

        public void Dispose()
        {
            EngineAcquisitionService.ReleasesFetcher = _releases;
            EngineAcquisitionService.DetectComputeCapability = _capability;
            EngineAcquisitionService.DetectCudaVersion = _driver;
            EngineAcquisitionService.ArchiveFetcher = _archives;
            EngineAcquisitionService.RuntimeWheelFetcher = _wheels;
            EngineAcquisitionService.SetupProcessRunner = _setup;
            BuiltInInstallation.NativeProbe = _native;
            try
            {
                if (_originalConfig != null) File.WriteAllBytes(_configPath, _originalConfig);
                if (_originalBackup != null) File.WriteAllBytes(_backupPath, _originalBackup);
                else if (File.Exists(_backupPath)) File.Delete(_backupPath);
            }
            finally
            {
                foreach (var dir in Dirs(EngineCatalog.EngineRoot(_root, "polystrata")).Except(_existingEngines))
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                foreach (var dir in Dirs(Path.Combine(_root, "downloads", "polystrata")).Except(_existingDownloads))
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
            }
        }
    }
}
