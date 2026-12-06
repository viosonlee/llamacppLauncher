using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using LlamaManager.Models;
using LlamaManager.Services;

namespace LlamaManager.Engines;

/// <summary>
/// Which engine a <see cref="StrataBackend"/> drives. Both Strata and PolyStrata are the same
/// shape: a native <c>*.exe</c> that speaks a line protocol, wrapped by the project's own
/// <c>serve/server.py</c>, which exposes the OpenAI/Anthropic HTTP API. Only the engine
/// executable's folder/name and the architecture differ.
/// </summary>
public sealed record StrataEngineProfile(
    string Id,
    string DisplayName,
    string Description,
    string EngineSubdir,
    string EngineExeName,
    string Arch);

/// <summary>
/// A Strata-family engine. It does not run a one-shot prompt pipeline; it starts the engine's
/// own OpenAI/Anthropic HTTP service
/// (<c>python -m serve.server --engine strata --config &lt;runconfig&gt; --port &lt;port&gt;</c>),
/// so any agent (pi, Claude Code, Codex) can attach to the base URL.
///
/// The engine reads the GGUF in place (no pack), so the only preparation is the tokenizer
/// directory the server needs (vocab.json / merges.txt / token_type.json).
/// </summary>
public sealed class StrataBackend : IServerBackend
{
    public static readonly StrataEngineProfile PolyProfile = new(
        "polystrata",
        "PolyStrata (strata-poly)",
        "基于 Strata 内核的多家族 MoE 引擎（Qwen4 / Qwen3.6 / Inkling 2 / Gemma 4；BasinKV 稀疏长上下文 + MTP / DFlash2 草稿）；通过自带 HTTP 服务接入 agent。",
        "engine-poly", "strata-poly.exe", "qwen35moe");

    public static readonly StrataEngineProfile KvmemProfile = new(
        "kvmem", "KVMem (PolyStrata · 分层 KV)",
        "真实 KVMem 分页引擎：qwen35moe GGUF、单 GPU，历史放 RAM/SSD；保留原版 PolyStrata。",
        "workers/polystrata", "strata-poly.exe", "qwen35moe");

    private readonly StrataEngineProfile _profile;
    private bool IsKvmem => _profile.Id == KvmemProfile.Id;
    internal Func<EngineSession, CancellationToken, Task>? BeforePublishAsync { get; init; }
    internal Action? OnStartLeaseContention { get; init; }

    public StrataBackend(StrataEngineProfile profile)
    {
        _profile = profile;
        Descriptor = new BackendDescriptor(profile.Id, profile.DisplayName, profile.Description,
            BuiltIn: true, GpuHeavy: true);
        var list = new List<ParameterSpec>
        {
            new("packageRoot", "引擎包目录", "路径", ParamType.FolderPath, "",
                "包含 engine\\" + profile.EngineExeName + " 与 serve\\server.py 的根目录。留空自动匹配默认目录。",
                Help: "【引擎包目录】\n• 作用：Strata 引擎二进制与配套服务脚本所在的根目录。\n• 建议：留空，系统会自动匹配 engines/polystrata。\n• 包含：engine\\" + profile.EngineExeName + " 与 serve\\server.py。"),
            new("serveRoot", "服务源码根", "路径", ParamType.FolderPath, "",
                "包含 serve\\server.py 的 Python 服务目录；留空默认使用引擎包目录。",
                Help: "【服务源码根】\n• 作用：提供 OpenAI / Anthropic 兼容 HTTP API 的 Python 服务源码根目录。\n• 建议：留空即可，默认使用“引擎包目录”。"),
            new("pythonPath", "Python 解释器", "路径", ParamType.FilePath, "",
                "Python 3.10+ 的 python.exe；留空自动使用一键配置好的专属虚拟环境。",
                Help: "【Python 解释器】\n• 作用：启动 API 服务端所需的 Python 3.10+ 可执行文件。\n• 建议：留空即可，系统会使用「一键配置环境」准备好的专属虚拟环境。"),
            new("servePort", "服务端口", "基本", ParamType.Integer, "8080",
                "Strata HTTP API 监听端口（默认 8080，与 llama.cpp 共用 agent 接入地址）。", 1, 65535,
                Help: "【服务端口】\n• 作用：Strata HTTP API 监听端口，外部客户端通过它连接模型。\n• 默认：8080，与 llama.cpp 统一，切换引擎不需要修改 agent 配置。\n• 同一端口一次只能有一个服务监听；请先停止旧引擎再启动新引擎。\n• 启动失败时只报告原因，不会自动更换端口。",
                RangeHint: "1–65535，默认 8080"),
            new("host", "监听地址", "基本", ParamType.Text, "127.0.0.1",
                "监听 IP 地址。默认 127.0.0.1 仅本机安全访问；设为 0.0.0.0 允许局域网设备访问。",
                Help: "【监听地址】\n• 作用：HTTP API 监听哪个网络地址。\n• 127.0.0.1（默认）：仅本机访问，最安全。\n• 0.0.0.0：允许局域网内其他设备调用，注意防火墙与鉴权。"),
            new("context", "上下文", "基本", ParamType.Integer, "4096",
                "单次最大上下文 Token 数（--max-context）。显存紧张设 2048~4096，显存充裕可设 8192 或更大。", 256, 1048576,
                Help: "【上下文】\n• 作用：引擎单次能处理的上下文 Token 上限（--max-context）。\n• 显存：上下文越大，KV 缓存占用越多。\n• 参考：6GB 显存建议 2048–4096；8–12GB 建议 4096–8192；16GB+ 可到 16384。",
                Unit: "tokens", RangeHint: "256–1,048,576，推荐 4096 / 8192"),
        };
        list.Add(new("vramReserveMib", "显存预留", "基本", ParamType.Integer, "256",
            "为桌面与显卡驱动预留的安全显存量（--vram-reserve-mib，默认 256）。", 0, 60000,
            Help: "【显存预留】\n• 作用：引擎分配显存时强行预留指定 MiB（--vram-reserve-mib），剩余显存用于缓存 MoE 专家。\n• 为什么需要：防止显存被 100% 占满导致桌面黑屏或驱动重置。\n• 参考：单显卡或笔记本独显推荐 256–500 MiB；双显卡可设 256 MiB 腾出更多显存。",
            Unit: "MiB", RangeHint: "0–60,000，推荐 256"));
        list.Add(new("tailSkip", "尾部跳过", "基本", ParamType.Integer, "0",
            "显存外、且每个 token 都排在第 N+1 位之后的专家被跳过（--tail-skip）。0 表示不跳过。", 0, 64,
            Help: "【尾部跳过】\n• 作用：显存外、且在一个窗口内每个 token 都排在第 N+1 位或更后的专家被直接跳过（--tail-skip）。\n• 为什么能快：被跳过的是本来也进不了显存、命中率最低的那批专家，省掉了它们的搬运和计算。\n• 代价：答案会略有变化（官方原文：the answers move a little）。\n• 默认 0（不跳过）；项目自带的安装脚本给 Qwen3.6 家族设 6。\n• 建议：6 是质量与速度的平衡点；1 更快，但偏离更大。",
            RangeHint: "0–64，推荐 6（质量优先）或 1（速度优先）"));
        list.Add(new("kv", "KV 缓存格式", "基本", ParamType.Choice, "",
            "注意力缓存的存储格式（--kv）。q8_0/fp8 约减半 KV 显存；q4_0 适合流式；int8/int8k 适用 Gemma 4。开启 BasinKV 时自动忽略此项。",
            Help: "【KV 缓存格式】\n• 作用：K/V 注意力缓存的格式（--kv）。\n• 默认（fp16）：精度最高，引擎不传该参数。\n• q8_0：显存约为一半，答案略有差异；省下的显存会给专家缓存（qwen35moe / Inkling 2 CUDA 支持）。\n• q4_0：4-bit ggml KV 缓存，配合流式 KV 减少约 47% 主机内存与 PCIe 传输。\n• fp8：Inkling 2 专用 8-bit KV 缓存，32K 上下文下可再省约 0.7 GB 显存。\n• int8 / int8k：Gemma 4 系列专用，int8k 仅压缩 Key 缓存。\n• 注意：启用 BasinKV（--basinkv）时由 BasinKV 自管 FP16 热区与内存分层，本参数自动跳过。",
            Choices:
            [
                new ParamChoice("", "默认（fp16）", "引擎默认，精度最高。", Recommended: true),
                new ParamChoice("fp16", "fp16", "显式指定全精度。"),
                new ParamChoice("q8_0", "q8_0（KV 减半）", "qwen35moe / Inkling 2 CUDA 支持；长上下文更省显存。"),
                new ParamChoice("q4_0", "q4_0（4-bit KV）", "4-bit ggml KV，进一步缩减流式 KV 主机占用。"),
                new ParamChoice("fp8", "fp8（Inkling 2）", "Inkling 2 8-bit KV 缓存，32K 省约 0.7 GB 显存。"),
                new ParamChoice("int8", "int8（Gemma 4）", "Gemma 4 系列专用，KV 均使用 int8。"),
                new ParamChoice("int8k", "int8k（Gemma 4 仅键）", "Gemma 4 系列专用，仅 Key 缓存使用 int8。"),
            ]));
        list.Add(new("cacheBias", "显存专家路由偏置", "基本", ParamType.Decimal, "0",
            "给已在显存内的专家加路由偏置（--cache-bias），减少跨内存取专家。支持 qwen35moe、qwen4exp 与 Inkling 2，0 为关闭。", 0, 2,
            Help: "【显存专家路由偏置】\n• 作用：设置 --cache-bias F，token 逐个生成时，路由器给已在显存内的专家加分，偏向选用无需跨 PCIe 搬运的专家（权重仍是路由器原始值）。\n• 效果：显存外专家越多（小显存显卡）解码加速越显著。\n• 适用：qwen35moe（Qwen3.6、Tiel Coder 等）、qwen4exp（Qwen4-35B-A3B 等）与 Inkling 2 家族。\n• 建议：0.3–0.6 起试；实测 Qwen4 上 1.0 以上可能影响工具调用准确度，0.6 可兼顾高准确率与明显提速。\n• 默认 0：关闭。",
            RangeHint: "0–2，推荐 0.5–0.6", Unit: "F"));
        list.Add(new("conversationCache", "对话驻留缓存", "基本", ParamType.Choice, "",
            "把暂停的对话驻留在内存（--conversation-cache-mib），多会话切换无需重新读取提示词。",
            Help: "【对话驻留缓存】\n• 作用：设置 --conversation-cache-mib，把暂停中的对话状态驻留在物理内存，切回时无需重新预填充。\n• 适用场景：多个 agent 工具（pi / Claude Code 等）共用同一服务端口、来回切换对话时直接有感。\n• auto：按模型加载后的空闲内存自动分配（40%，上限 8192 MiB，空闲不足 1024 MiB 时关闭）。\n• 固定值：显式指定驻留缓存的 MiB 数。\n• 默认（关闭）：引擎行为不变。",
            Choices:
            [
                new ParamChoice("", "关闭", "不驻留，切回对话时重新读取提示词（引擎默认）。", Recommended: true),
                new ParamChoice("auto", "auto（按空闲内存）", "模型加载后空闲内存的 40%，最多 8192 MiB。"),
                new ParamChoice("2048", "2048 MiB", "固定 2 GiB。"),
                new ParamChoice("4096", "4096 MiB", "固定 4 GiB。"),
                new ParamChoice("8192", "8192 MiB", "固定 8 GiB。"),
            ]));
        list.Add(new("tensorCoreMma", "Tensor-Core 线性注意力", "高级", ParamType.Boolean, "1",
            "设置 STRATA_GDN_MMA=1，利用 Tensor Core 加速 Qwen3.6 / Ornith / Tiel 等线性注意力层，Prompt 提速 12%~18%（RTX 30+ 显卡）。",
            Help: "【Tensor-Core 线性注意力加速】\n• 作用：设置环境变量 STRATA_GDN_MMA=1。\n• 效果：利用 llama.cpp 的 Tensor-Core 内核读取 Qwen3.6、Ornith 1.5、Tiel Coder 和 MiniCPM-V 的线性注意力层，Prompt 吞吐提升约 12%~18%。\n• 要求：RTX 30 系列及更新显卡（本机 RTX 3060 支持）。",
            Advanced: true));
        list.Add(new("polyFlashAttention", "Flash Attention 加速", "高级", ParamType.Boolean, "1",
            "设置 STRATA_FATTN=1 与 STRATA_FDEC=1，启用长上下文 Flash Attention 与 Tensor Core 写入核，大幅加速长文本。",
            Help: "【Flash Attention 与解码加速】\n• 作用：设置环境变量 STRATA_FATTN=1 与 STRATA_FDEC=1。\n• 效果：在 Qwen3.6 及其衍生模型（Ornith、Tiel 等）上，长文本 Prompt 通过 Flash Attention 内核计算，生成阶段通过单次显存读取的 Tensor Core 核解码，极大降低显存带宽瓶颈。\n• 要求：RTX 30 系列及更新显卡。",
            Advanced: true));
        list.Add(new("threads", "CPU 线程数", "高级", ParamType.Integer, "0",
            "显存外的专家在 CPU 上计算时使用的线程数（--threads）。0 表示由引擎自动分配。", 0, 256,
            Help: "【CPU 线程数】\n• 作用：显存外的专家在 CPU 上计算时使用的线程数（--threads）。\n• 默认 0：由引擎按可用核心自动分配（本机为 16 线程）。\n• 建议：默认先跑一次，再试 8 / 12 对比；线程过多会与显卡搬运争抢内存带宽，反而变慢。",
            Advanced: true, RangeHint: "0–256，推荐 0（自动）"));
        list.Add(new("reasoningBudget", "reasoning 预算", "高级", ParamType.Integer, "0",
            "思考模型单次推理最大 Token 预算。0 为不限制。", 0, 65536,
            Help: "【reasoning 预算】\n• 作用：限制带思维链的模型单次思考输出的 Token 上限。\n• 0（默认）：不设上限，由模型自主推理完再作答。\n• 正数（如 1024、2048）：限制思考深度，换取更快响应。",
            Advanced: true, Unit: "tokens", RangeHint: "0–65,536，0 表示不限"));
        list.Add(new("anthropicThinking", "Anthropic 思考", "高级", ParamType.Choice, "model",
            "Anthropic 协议客户端未要求思考时的行为。",
            Help: "【Anthropic 协议思考行为】\n• 作用：Anthropic 客户端未显式指定 thinking 时的默认行为。\n• 跟随模型（默认）：按模型自身设定决定是否思考。\n• 按客户端请求：仅当请求中显式包含 thinking 时才思考。",
            Choices:
            [
                new ParamChoice("model", "跟随模型", "由模型的系统提示与思考模板决定是否思考（默认）。", Recommended: true),
                new ParamChoice("on_request", "按客户端请求", "仅在 Anthropic 客户端显式要求思考时才产生思考内容。"),
            ],
            Advanced: true));
        list.Add(new("mmproj", "视觉投影 (mmproj)", "视觉 / 多模态", ParamType.FilePath, "",
            "多模态视觉投影模型文件（如 mmproj-Q8_0.gguf）。设置后由 strata-vision 伴生服务提供图像理解。",
            Help: "【视觉投影 (mmproj)】\n• 作用：指定多模态视觉投影模型文件（如 mmproj-Q8_0.gguf）。\n• 原理：Strata 引擎会启动同目录下的 strata-vision.exe 视觉伴生服务，将图片编码为特征嵌入，使大模型具备多模态识图问答能力。\n• 留空：不启动视觉编码器。"));
        list.Add(new("draftModel", "草稿 / MTP / DFlash2 模型", "高级", ParamType.FilePath, "",
            "外部草稿模型路径（--draft-model）：支持 mtp-*.gguf / dspark-*.gguf，以及 Qwen4 / Inkling DFlash2 的 .safetensors 文件或目录。",
            Help: "【草稿 / MTP / DFlash2 模型】\n• 作用：为 strata-poly 指定外部草稿权重文件或目录（--draft-model）。\n• 适用：\n  1) GGUF 外部草稿（mtp-*.gguf / dspark-*.gguf）；\n  2) Qwen4 / Inkling 2 DFlash2（model.safetensors 或包含 config.json + model.safetensors 的目录）。\n• 留空：使用模型内置 MTP 块或不使用外部草稿。",
            Advanced: true));

        if (!IsKvmem)
        {
            const string basinGroup = "长上下文 (BasinKV)";
            list.Add(new("basinkv", "启用 BasinKV 稀疏长上下文", basinGroup, ParamType.Boolean, "0",
                "开启 --basinkv：显存仅留固定 FP16 热区，完整 KV 历史放入锁页内存并通过 GPU 块摘要索引预取（支持 Qwen4 / Qwen3.6）。",
                Help: "【BasinKV 稀疏长上下文卸载】\n• 作用：传递 --basinkv（支持 qwen4exp / qwen35moe / clover_moe）。\n• 效果：6–8 GB 小显存卡可锁定显存峰值，在 32K–256K 超长上下文下避免爆显存并保持高预填充速度。\n• 注意：开启后由 BasinKV 自管 FP16 热区与主机量化层，原「KV 缓存格式 (--kv)」将自动忽略。"));
            list.Add(new("basinkvResident", "BasinKV 显存热区", basinGroup, ParamType.Integer, "",
                "每层常驻显存的 FP16 热区 Token 数（--basinkv-resident，必须为 256 的倍数且 >= 256）；留空默认 2048。", 256, 65536,
                VisibleWhen: "param.basinkv", Unit: "tokens", RangeHint: "256–65536，256 对齐，默认 2048", MultipleOf: 256, Advanced: true));
            list.Add(new("basinkvCap", "BasinKV 步进冷块上限", basinGroup, ParamType.Integer, "",
                "每步每个 KV 头最多取回的冷块数（--basinkv-cap，1–64）；留空默认 8。", 1, 64,
                VisibleWhen: "param.basinkv", RangeHint: "1–64，默认 8", Advanced: true));
            list.Add(new("basinkvIndex", "BasinKV GPU 块索引", basinGroup, ParamType.Choice, "",
                "BasinKV 的 GPU 块摘要索引算法（--basinkv-index）；留空默认 quest。",
                Choices:
                [
                    new ParamChoice("", "默认（quest）", "INT8 缩放框摘要索引（默认）。", Recommended: true),
                    new ParamChoice("quest", "quest（INT8 缩放框）"),
                    new ParamChoice("sphere", "sphere（WHT INT4 球面索引）"),
                ],
                VisibleWhen: "param.basinkv", Advanced: true));
            list.Add(new("basinkvKvQuant", "BasinKV 内存历史量化", basinGroup, ParamType.Choice, "",
                "BasinKV 主机锁页内存里的历史 KV 存储格式（--basinkv-kv-quant）；留空默认 int8。",
                Choices:
                [
                    new ParamChoice("", "默认（int8）", "主机历史使用 INT8 存储（精度更高）。", Recommended: true),
                    new ParamChoice("int8", "int8"),
                    new ParamChoice("wht_int4", "wht_int4（4-bit 省内存）"),
                ],
                VisibleWhen: "param.basinkv", Advanced: true));
            list.Add(new("drafting", "草稿策略 (drafting)", "高级", ParamType.Choice, "",
                "控制 serve.server 如何调度内置 MTP 或外挂 DFlash2 草稿（写入 runconfig.drafting）；留空由引擎默认。",
                Choices:
                [
                    new ParamChoice("", "默认（引擎决定）", "不写入 runconfig，由服务默认策略决定。", Recommended: true),
                    new ParamChoice("auto", "auto（自动择优）"),
                    new ParamChoice("mtp", "mtp（强制使用内置 MTP）"),
                    new ParamChoice("dflash2", "dflash2（使用外挂 DFlash2）"),
                    new ParamChoice("off", "off（关闭草稿解码）"),
                ],
                Help: "【草稿策略】\n• auto：显存/参数允许时自动选择最佳草稿。\n• mtp：强制使用模型内置 MTP（若填写了 DFlash2 外挂模型会自动剥离）。\n• dflash2：配合「草稿 / MTP / DFlash2 模型」使用外部 DFlash2 加速。\n• off：关闭草稿解码（等价注入 --no-draft）。",
                Advanced: true));
            list.Add(new("batchMtp", "并发 MTP 草稿解码", "高级", ParamType.Boolean, "0",
                "并发多请求时为每个槽位开启内置 MTP 草稿解码（--batch-mtp）。",
                Help: "【并发 MTP 草稿解码】\n• 作用：启用 --batch-mtp，在并发大于 1 且模型自带 MTP 头时保持草稿加速。",
                Advanced: true));
            list.Add(new("ramExpertsMib", "内存冷专家缓存上限", "高级", ParamType.Integer, "",
                "固定保留在 RAM 里的显存外专家容量（--ram-experts-mib）。-1 映射全部，正数限制 MiB 上限，留空由引擎按可用内存自动决定。", -1, 524288,
                Help: "【内存冷专家缓存上限】\n• 作用：传递 --ram-experts-mib N。\n• 留空：引擎自动估算（可用内存充裕时全留 RAM，紧张时留出 4 GiB 余量）。\n• -1：将全部显存外专家映射进 RAM。\n• 正整数（如 8192）：限制常驻 RAM 的冷专家上限，其余通过系统文件缓存按需读取。",
                Unit: "MiB", RangeHint: "-1 或正整数 MiB，留空自动", Advanced: true));
            list.Add(new("lockExperts", "锁定 RAM 冷专家防换出", "高级", ParamType.Boolean, "0",
                "开启 --lock-experts：把 RAM 冷专家池锁页固定，防止 Windows 在内存吃紧时换出到页面文件或被其他程序挤占。",
                Help: "【锁定 RAM 冷专家防换出】\n• 作用：传递 --lock-experts（PolyStrata Windows 稳定性保护）。\n• 建议：在 24–32 GB 内存上长时间挂机时开启，配合「内存冷专家缓存上限」可限制锁页大小。",
                Advanced: true));
            list.Add(new("coldLut", "冷专家 T-MAC LUT 重排", "高级", ParamType.Boolean, "0",
                "开启 --cold-lut：载入时将 RAM 常驻冷专家重排为 T-MAC 位平面 LUT 格式以加速 CPU 计算。",
                Help: "【冷专家 T-MAC LUT 重排】\n• 作用：传递 --cold-lut，用少量载入准备时间换取 CPU 侧冷专家推理加速。",
                Advanced: true));
            list.Add(new("vramPool", "启动预占完整显存池 (--vram-pool)", "高级", ParamType.Boolean, "0",
                "开启 --vram-pool：载入时一次性声明除去显存预留外的所有可用显存，防止长提示词临时峰值触发永久缩减专家缓存。",
                Help: "【启动预占完整显存池】\n• 作用：传递 --vram-pool。\n• 适用：Windows 小显存显卡（如 6 GB）。首次长请求临时演算缓冲区可能触发 DXGI 压力保护导致专家缓存被永久缩容且不再恢复，配合合理的「提示词批大小」开启可显著提高常驻显存专家数量。",
                Advanced: true));
            list.Add(new("promptBatch", "提示词批大小 (--prompt-batch)", "高级", ParamType.Integer, "",
                "单批评估的提示词 token 上限（--prompt-batch N），留空使用引擎默认 1024。小显存推荐 512。", 1, 8192,
                Help: "【提示词批大小】\n• 作用：传递 --prompt-batch N，限制单次前向评估的提示词 token 数（默认 1024，临时草稿缓冲区随批大小成比例增长）。\n• 建议：6 GB 显存显卡推荐 512，可将首次请求峰值缓冲区减半、保留更多显存给 MoE 专家，同时保持约 225–250 tok/s 预填充速度。",
                Unit: "tokens", RangeHint: "1–8192，6 GB 推荐 512", Advanced: true));
            list.Add(new("deferRank", "CPU 专家异步延后 (defer-rank)", "高级", ParamType.Integer, "",
                "异步计算显存外 CPU 专家（--defer-rank N）。-1 关闭，0 延后全部 CPU 未命中，留空保持引擎默认。", -1, 64,
                Help: "【CPU 专家异步延后】\n• 作用：传递 --defer-rank N，当路由排名 >= N 的冷专家在 CPU 计算时，与显卡计算下一层并行并随后合并。\n• 留空：默认策略；-1：彻底关闭；0：延后所有 CPU 未命中。",
                RangeHint: "-1（关闭）或 0–64，留空默认", Advanced: true));
            list.Add(new("attnRequant", "注意力权重量化 (小显存)", "高级", ParamType.Choice, "",
                "小显存显卡可选将注意力矩阵重编码为低位宽以减少每步读取字节（--attn-requant）。",
                Choices:
                [
                    new ParamChoice("", "默认（不开启）", "保持原始注意力权重精度。", Recommended: true),
                    new ParamChoice("q5_k", "q5_k（5-bit，Inkling 2 小显存推荐）", "降低每 token 读取带宽，略微影响输出一致性。"),
                    new ParamChoice("q6_k", "q6_k（6-bit）", "温和压缩注意力权重。"),
                    new ParamChoice("q5_0", "q5_0（5-bit）", "5-bit 注意力权重重编码。"),
                    new ParamChoice("q4_0", "q4_0（4-bit）", "更激进压缩注意力权重。"),
                    new ParamChoice("iq4_nl", "iq4_nl（4-bit）", "4-bit 非线性注意力重编码。"),
                ],
                Help: "【注意力权重量化】\n• 作用：传递 --attn-requant（如 q5_k），常与 --loop-bf16 和 --tail-skip 搭配提升小显存卡上的 Inkling 2 Mini 解码速度。",
                Advanced: true));
            list.Add(new("loopBf16", "Loop 控制器 BF16", "高级", ParamType.Boolean, "0",
                "将循环层控制器转为 BF16 计算以节省显存带宽（--loop-bf16，Inkling 2 小显存适用）。",
                Help: "【Loop 控制器 BF16】\n• 作用：传递 --loop-bf16，将 Inkling 2 循环层控制器从 FP32 降为 BF16。",
                Advanced: true));
            list.Add(new("loopcdHidden", "LoopCD 隐状态外推", "高级", ParamType.Decimal, "",
                "Inkling 2 Mini 可选循环隐藏层外推系数（--loopcd-hidden，0–1）；留空不传（默认关闭）。", 0, 1,
                Help: "【LoopCD 隐状态外推】\n• 作用：传递 --loopcd-hidden F（0–1，如 0.2），用于低思考预算或 Q2_K_XL 下的循环外推增强；留空不传。",
                RangeHint: "0–1（小数），留空不传", Advanced: true));
            list.Add(new("reasoningEffort", "思考强度 (reasoning_effort)", "高级", ParamType.Choice, "",
                "设置 Qwen4 / Qwen3.6 / Inkling 2 等模型的默认 reasoning_effort；留空跟随模型或客户端请求。",
                Choices:
                [
                    new ParamChoice("", "默认（跟随模型/请求）", "不写入 runconfig，由模型默认或请求指定。", Recommended: true),
                    new ParamChoice("off", "off（Qwen4 关闭思考）"),
                    new ParamChoice("none", "none（0）"),
                    new ParamChoice("minimal", "minimal（0.1）"),
                    new ParamChoice("low", "low（0.2）"),
                    new ParamChoice("medium", "medium（0.4 / 中）"),
                    new ParamChoice("high", "high（0.9 / 高）"),
                    new ParamChoice("xhigh", "xhigh（Qwen4 最高 / Inkling 0.99）"),
                    new ParamChoice("max", "max（Hy4 / Inkling 最高）"),
                ],
                Help: "【思考强度】\n• 作用：在 strata-runconfig.json 中设置 reasoning_effort（Inkling 2 也支持填 0–0.99 小数）。\n• Qwen4 支持：off / none / low / medium / high / xhigh。\n• Qwen3.6 支持：none / low / medium / high。",
                Editable: true, Advanced: true));
            list.Add(new("warmStart", "系统提示词热启动", "高级", ParamType.Boolean, "0",
                "持久化系统提示词与工具前缀状态（warm_start），新对话/重启后显著降低首字延迟。",
                Help: "【系统提示词热启动】\n• 作用：写入 \"warm_start\": true，在首次读取系统提示词后持久化前缀缓存。",
                Advanced: true));
            list.Add(new("fitMaxTokens", "自适应最大输出", "高级", ParamType.Choice, "",
                "当 prompt + max_tokens 超出上下文时，自动缩短 max_tokens 还是像 llama.cpp 一样返回 400。",
                Choices:
                [
                    new ParamChoice("", "默认（引擎决定）", "不写入 runconfig，由 PolyStrata 默认策略决定。", Recommended: true),
                    new ParamChoice("1", "开启（自动缩短）"),
                    new ParamChoice("0", "关闭（严格返回 400）"),
                ],
                Help: "【自适应最大输出】\n• 作用：写入 fit_max_tokens，避免请求较大 max_tokens 时直接报 400。",
                Advanced: true));
            list.Add(new("idleUnloadSeconds", "空闲自动卸载 (秒)", "高级", ParamType.Integer, "",
                "无请求超过指定秒数后自动卸载模型释放显存（idle_unload_s）；留空不卸载。", 0, 86400,
                Help: "【空闲自动卸载】\n• 作用：写入 idle_unload_s，空闲超时后释放 GPU 显存，下次请求时重新载入。",
                Unit: "秒", RangeHint: "0–86400，留空不启用", Advanced: true));
        }

        if (IsKvmem)
        {
            // Stock PolyStrata has no paging kernel. Only the distinct KVMem profile gets this UI.
            list.RemoveAll(p => p.Key is "draftModel" or "conversationCache");
            list.Add(new("maxOutputTokens", "默认回复上限", "推理", ParamType.Integer, "8192",
                "客户端没有指定最大输出时的默认上限；思考与正文共用此预算。", 1, 131072,
                Help: "【默认回复上限】\n• 仅在客户端未指定 max_tokens / max_completion_tokens 时生效，显式请求值优先。\n• 思考 tokens 和最终回答共用总预算，1024 很容易让长回答被截断。\n• 默认 8192；需要更长回复可增加，但不能超过逻辑上下文，且仍须留下提示词与运行内存空间。\n• 此参数不是 KVMem 的追加区 R，也不改变 B/R 或模型权重。\n• 保存到当前模型，下次启动服务生效。",
                Unit: "tokens", RangeHint: "1–131072；默认8192，思考与正文合计"));
            for (var i = 0; i < list.Count; i++)
                list[i] = list[i].Key switch
                {
                    "context" => list[i] with { Default = "65536", ToolTip = "逻辑上下文上限，不等于 GPU 活跃槽位；开启 KVMem 时必须 >= B + R。", Help = "【逻辑上下文】\n• 历史存放 RAM/SSD，GPU 只留 B + R 槽位。\n• 6GB 从 65536、B=8192、R=512 起试；仍须保证系统内存/SSD 和工作区足够。" },
                    "kv" => list[i] with { Default = "q8_0", Choices = [new ParamChoice("q8_0", "q8_0", "减少活跃 KV 占用。", Recommended: true), new ParamChoice("fp16", "fp16", "全精度活跃 KV。") ] },
                    "vramReserveMib" => list[i] with { Default = "512", Min = 256 },
                    "tensorCoreMma" => list[i] with { Default = "0" },
                    "packageRoot" => list[i] with { ToolTip = "KVMem 完整统一包根目录（workers、backends、runtime）；留空查找本机已部署版本。", Help = "【KVMem 完整包】\n• 不要选择原版 engines/polystrata。\n• 新版本保存在 engines/kvmem 的独立版本目录中；原版引擎不覆盖。" },
                    _ => list[i]
                };
            list.AddRange(KvmemParameters.Specs);
        }

        Parameters = list;
    }

    public BackendDescriptor Descriptor { get; }

    public IReadOnlyList<ParameterSpec> Parameters { get; }

    /// <summary>
    /// Reads a setting from the backend's own EngineSettings, falling back to the legacy
    /// StrataConfig block so existing installs keep working. Empty values fall through.
    /// </summary>
    private string? Param(ManagerConfig config, string key)
    {
        var settings = config.Engines.GetValueOrDefault(_profile.Id);
        if (settings != null && settings.Parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            return value;
        return null;
    }

    private int ParamInt(ManagerConfig config, string key, int fallback)
    {
        var value = Param(config, key);
        return value != null && int.TryParse(value, out var parsed) ? parsed : fallback;
    }

    // The panel shows what the engine will actually receive. Fields that predate the schema
    // panel still resolve from the legacy StrataConfig block, so read them from there when the
    // user has not overridden them yet. Empty means "fall back to the declared default".
    internal string? LegacyWorkers(ManagerConfig config) => config.Strata.Workers > 0 ? config.Strata.Workers.ToString() : null;

    internal string? LegacyReasoningBudget(ManagerConfig config) =>
        config.Strata.ReasoningBudgetTokens > 0 ? config.Strata.ReasoningBudgetTokens.ToString() : null;

    internal string? LegacyAnthropicThinking(ManagerConfig config) =>
        string.IsNullOrWhiteSpace(config.Strata.AnthropicThinking) ? null : config.Strata.AnthropicThinking;

    public async Task<BackendStatus> ProbeAsync(CancellationToken ct)
    {
        var config = ConfigService.ReadConfig();
        var engine = ResolveEngine(config, _profile);
        if (engine == null)
            return BackendStatus.Unavailable($"未找到 {_profile.EngineExeName}；请在面板中选择引擎包目录，或用「初始化环境」下载。");
        if (!File.Exists(engine))
            return BackendStatus.Unavailable($"未找到 {_profile.EngineExeName}：" + engine);
        var server = ResolveServer(config, _profile);
        if (server == null)
            return BackendStatus.Unavailable("未找到 serve\\server.py；请设置服务源码根目录。");
        var python = await ResolvePythonAsync(config, _profile, ct).ConfigureAwait(false);
        if (python == null)
            return BackendStatus.Unavailable("未找到 Python 3.10+（服务需要）。");
        if (IsKvmem)
        {
            var bundle = KvmemInstallation.ResolvePackageRoot(config)!;
            var capability = await EngineAcquisitionService.DetectComputeCapabilityAsync(ct).ConfigureAwait(false);
            var architecture = EngineCatalog.KvmemArchitecture(capability);
            if (architecture == null) return BackendStatus.Unavailable("无法确定受支持的精确 KVMem GPU 架构；不会猜测引擎包。");
            var layout = KvmemInstallation.Validate(bundle, architecture);
            if (!layout.Ok) return BackendStatus.Unavailable(layout.Detail);
            var validation = await KvmemInstallation.ValidateRuntimeAsync(bundle, ct).ConfigureAwait(false);
            if (!validation.Ok) return BackendStatus.Unavailable(validation.Detail);
            return new BackendStatus(true, engine, validation.Version, null);
        }
        return new BackendStatus(true, engine, null, null);
    }

    public async Task<CompatibilityReport> InspectAsync(string modelPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            return new CompatibilityReport(false, ["请先选择已下载完成的 GGUF 模型。"], [], "未选择模型。", null);
        var md = await Task.Run(() => GgufService.ReadShards(modelPath, ct), ct).ConfigureAwait(false);
        var poly = PolyStrataCompatibility.Analyze(md);
        if (IsKvmem)
        {
            var blockers = poly.Blockers.ToList();
            if (md.Architecture != "qwen35moe") blockers.Add("KVMem v0.19.1 PolyStrata 仅支持 qwen35moe GGUF；稠密 .ninfer 需上游 NInfer，不在此后端范围。");
            return new CompatibilityReport(blockers.Count == 0, blockers,
                ["固定活跃 KV + RAM/SSD 历史池；块稀疏注意力，不保证与全量注意力相同。", "模型权重、系统和 KV 共用主机内存；6GB GPU 仍须控制 B/R/工作区。"],
                $"KVMem：{md.Architecture} / {md.LayerCount} 层。", Estimate(md, modelPath));
        }
        return new CompatibilityReport(poly.Runnable, poly.Blockers, poly.Notes, poly.Summary,
            Estimate(md, modelPath));
    }

    public Task<EngineStatus> StatusAsync(EngineSession? session, CancellationToken ct) =>
        EngineSessionStatus.QueryAsync(session, ReadyAsync, ct);

    public LaunchPlan BuildLaunch(EngineStartRequest request) =>
        BuildLaunch(request, TokenizerDir(request.Config, _profile.Id, ResolveModel(request.Config, _profile)));

    public LaunchPlan BuildLaunch(EngineStartRequest request, string tokenizer)
    {
        var config = request.Config;
        var model = ResolveModel(config, _profile);
        var engine = ResolveEngine(config, _profile) ?? throw new FileNotFoundException($"未找到 {_profile.EngineExeName}。");
        var server = ResolveServer(config, _profile) ?? throw new FileNotFoundException("未找到 serve\\server.py。");
        var python = ResolvePython(config, _profile) ?? throw new FileNotFoundException("未找到 Python 3.10+。");
        var port = ResolvePort(request);
        var host = Param(config, "host") ?? (IsKvmem || string.IsNullOrWhiteSpace(config.Strata.Host) ? "127.0.0.1" : config.Strata.Host);

        if (IsKvmem)
        {
            var md = GgufService.TryReadShards(model);
            if (md?.Architecture != "qwen35moe") throw new NotSupportedException("KVMem PolyStrata 仅支持 qwen35moe GGUF。");
        }
        var runconfig = BuildRunConfig(config, engine, model, tokenizer, port, host);
        var configPath = RunConfigPath(_profile.Id, model);

        var args = new List<string> { "-X", "utf8", "-u", "-m", "serve.server", "--engine", "strata", "--config", configPath, "--port", port.ToString() };
        if (!string.Equals(host, "127.0.0.1", StringComparison.Ordinal)) { args.Add("--host"); args.Add(host); }

        var env = new Dictionary<string, string> { ["PYTHONUTF8"] = "1", ["PYTHONUNBUFFERED"] = "1" };
        var mma = Param(config, "tensorCoreMma") ?? (IsKvmem ? "0" : "1");
        env["STRATA_GDN_MMA"] = mma is "1" or "true" or "True" ? "1" : "0";
        var fattn = Param(config, "polyFlashAttention") ?? "1";
        env["STRATA_FATTN"] = env["STRATA_FDEC"] = fattn is "1" or "true" or "True" ? "1" : "0";
        var engineDir = Path.GetDirectoryName(engine);
        var managerRoot = ConfigService.GetManagerRoot();
        var llamaCppRoot = ConfigService.GetLlamaCppRoot();
        var extraDirs = new[] { engineDir, managerRoot, llamaCppRoot }
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var extraPath = string.Join(";", extraDirs);
        if (!string.IsNullOrEmpty(extraPath))
        {
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            env["PATH"] = extraPath + ";" + currentPath;
        }

        var files = new Dictionary<string, string> { [configPath] = JsonSerializer.Serialize(runconfig, new JsonSerializerOptions { WriteIndented = true }) };
        // `python -m serve.server` resolves the `serve` package from the working directory, so
        // this must be the source root (serve/'s parent), not the serve/ folder itself.
        var cwd = Path.GetDirectoryName(Path.GetDirectoryName(server))!;
        return new LaunchPlan(python, args, cwd, env, files);
    }

    public async Task<EngineSession> StartAsync(EngineStartRequest request, ILogSink log, CancellationToken ct)
    {
        request = request with { Config = JsonSerializer.Deserialize<ManagerConfig>(JsonSerializer.Serialize(request.Config))! };
        EngineSession session;
        using (await EngineArbiter.AcquireGpuStartLeaseAsync(ct, OnStartLeaseContention).ConfigureAwait(false))
        using (await EngineArbiter.AcquireBackendLeaseAsync(_profile.Id, ct).ConfigureAwait(false))
        {
        if (IsKvmem)
        {
            var normalized = KvmemParameters.NormalizeValues(request.Config.Engines.GetValueOrDefault(_profile.Id)?.Parameters);
            foreach (var adjustment in normalized.Adjustments) log.Write("参数自动对齐：" + adjustment.Message);
            if (!normalized.IsValid) throw new ArgumentException(string.Join("；", normalized.Errors.Select(e => e.Error)));
        }
        var model = ResolveModel(request.Config, _profile);
        // One shared GPU arbitration for GUI, CLI and autostart; a stale record with no live
        // process must not block a start, and a second instance must never load the same GPU.
        EngineArbiter.EnsureGpuAvailable(ConfigService.ReadConfig(), _profile.Id, gpuHeavy: true, displayName: _profile.DisplayName);
        // The server needs the tokenizer directory (vocab.json etc.); prepare it first so the
        // runconfig can point at the directory the tool actually produced.
        var server = ResolveServer(request.Config, _profile)
            ?? throw new FileNotFoundException($"未找到 {_profile.DisplayName} 的服务源码 serve\\server.py。请先点击「配置环境」初始化。");
        var engine = ResolveEngine(request.Config, _profile)
            ?? throw new FileNotFoundException($"未找到 {_profile.EngineExeName}。请先点击「配置环境」初始化。");
        var python = ResolvePython(request.Config, _profile)
            ?? throw new FileNotFoundException("未找到 Python 3.10+。请先点击「配置环境」初始化。");
        var serveRoot = Path.GetDirectoryName(Path.GetDirectoryName(server))!;
        log.Write("准备分词表…");
        if (IsKvmem)
        {
            var probe = await ProbeAsync(ct).ConfigureAwait(false);
            if (!probe.Available) throw new InvalidOperationException(probe.Problem);
            var report = await InspectAsync(model, ct).ConfigureAwait(false);
            if (!report.Runnable) throw new NotSupportedException(string.Join("；", report.Blockers));
        }
        var tokenizer = IsKvmem
            ? await KvmemRuntime.EnsureTokenizerAsync(KvmemInstallation.ResolvePackageRoot(request.Config)!,
                serveRoot, python, model, Path.GetDirectoryName(TokenizerDir(request.Config, _profile.Id, model))!, log, ct).ConfigureAwait(false)
            : await StrataPackService.EnsureTokenizerDirAsync(serveRoot, model,
                TokenizerDir(request.Config, _profile.Id, model),
                Param(request.Config, _profile.Id, "pythonPath") ?? request.Config.Strata.PythonPath, log.Write, ct).ConfigureAwait(false);
        log.Write("分词表：" + tokenizer);
        if (!IsKvmem && !CudaService.CachedTotalVramMb.HasValue)
            _ = await CudaService.DetectAsync(model).ConfigureAwait(false);
        var plan = BuildLaunch(request, tokenizer);
        // Materialize generated files (the runconfig) before launching.
        foreach (var (path, content) in plan.GeneratedFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, ct).ConfigureAwait(false);
        }
        var port = ResolvePort(request);
        var portProblem = ServerService.PortUnavailableReason(port,
            Param(request.Config, "host") ?? (IsKvmem ? "127.0.0.1" : request.Config.Strata.Host));
        if (portProblem != null) throw new InvalidOperationException(portProblem);
        var args = string.Join(" ", plan.Arguments.Select(LauncherArguments.Quote));
        log.Write($"启动 {_profile.DisplayName} 服务：{plan.FileName} {args}");
        ct.ThrowIfCancellationRequested();
        using var process = DetachedProcess.Start(plan.FileName, args,
            Path.Combine(ConfigService.GetManagerRoot(), "logs", $"engine-{_profile.Id}.stdout.log"),
            Path.Combine(ConfigService.GetManagerRoot(), "logs", $"engine-{_profile.Id}.stderr.log"),
            plan.WorkingDirectory, plan.Environment);
        ServerSession? captured = null;
        try
        {
            session = new EngineSession
            {
                BackendId = _profile.Id, ProcessId = process.Id,
                StartTimeUtcTicks = process.StartTime.ToUniversalTime().Ticks, ExecutablePath = plan.FileName,
                ModelPath = model, Arguments = args, Port = port,
                Extra = { ["runconfig"] = RunConfigPath(_profile.Id, model) },
            };
            captured = ToServerSession(session);
            using (var verified = ServerService.ValidateProcess(captured))
                if (verified == null) throw new InvalidOperationException("新启动的服务进程身份验证失败。");
            if (BeforePublishAsync != null) await BeforePublishAsync(session, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using (var verified = ServerService.ValidateProcess(captured))
                if (verified == null) throw new InvalidOperationException("登记前服务进程身份已变化。");
            ConfigService.SaveSessionSlot(request.Config, _profile.Id, captured);
        }
        catch
        {
            await EngineArbiter.CleanupUnpublishedAsync(process, captured, plan.FileName).ConfigureAwait(false);
            throw;
        }
        if (IsKvmem)
        {
            session.Extra["kvmem"] = KvmemParameters.Enabled(request.Config, _profile.Id) ? "1" : "0";
            using var generated = JsonDocument.Parse(plan.GeneratedFiles.Values.Single());
            var nativeArgs = generated.RootElement.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToList();
            foreach (var (flag, field) in new[] { ("--kvmem-budget", "budget_tokens"), ("--kvmem-gen-reserve", "reserve_tokens"),
                ("--kvmem-host-mib", "host_mib"), ("--kvmem-block-tokens", "block_tokens"), ("--kvmem-sessions", "retained_sessions"),
                ("--kvmem-disk-mib", "disk_mib") })
            {
                var index = nativeArgs.IndexOf(flag);
                session.Extra[field] = index >= 0 ? nativeArgs[index + 1] : "0";
            }
        }
        } // Persistent identity is durable; release both leases before network readiness waits.
        try { await WaitReadyAsync(session, log, ct).ConfigureAwait(false); }
        catch
        {
            if (IsKvmem) await StopAsync(session, log).ConfigureAwait(false);
            throw;
        }
        return session;
    }

    public async Task StopAsync(EngineSession session, ILogSink log)
    {
        using var lifecycle = await EngineArbiter.AcquireBackendLeaseAsync(_profile.Id, CancellationToken.None).ConfigureAwait(false);
        // Validate all identity components, including executable path, before any tree kill.
        Process? process = session.ProcessId > 0 ? ServerService.ValidateProcess(ToServerSession(session)) : null;
        if (process == null)
        {
            ConfigService.ClearSessionSlotIfMatches(_profile.Id, ToServerSession(session));
            log.Write($"记录的 {_profile.DisplayName} 服务进程已不存在，已清理记录。");
            return;
        }
        using (process)
        {
            log.Write($"正在停止 {_profile.DisplayName} 服务，PID {process.Id}。");
            process.Kill(entireProcessTree: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) { throw new InvalidOperationException("引擎进程尚未退出，保留运行记录。", ex); }
        }
        StopOrphanedVisionProcesses(session.ExecutablePath);
        ConfigService.ClearSessionSlotIfMatches(_profile.Id, ToServerSession(session));
    }

    public Task<bool> ReadyAsync(EngineSession session, CancellationToken ct) =>
        IsKvmem ? KvmemRuntime.ReadyAsync(session, ct) : ServerService.TestApiReadyAsync(session.Port, ct);

    public int ResolvePort(EngineStartRequest request) =>
        request.Port ?? ParamInt(request.Config, "servePort", IsKvmem ? 8080 : request.Config.Strata.ServePort);

    public string HealthUrl(EngineSession session) => $"http://127.0.0.1:{session.Port}/health";

    /// <summary>
    /// The serve frontend serves its chat UI at "/" for every profile; "/props" is the raw
    /// JSON capability endpoint and must never be what the browser button opens.
    /// </summary>
    public string WebUiUrl(EngineSession session) => $"http://127.0.0.1:{session.Port}/";

    /// <summary>
    /// True only when the installed bundle actually ships the serve frontend's chat page.
    /// The unified KVMem package contains no serve/web/index.html, and requesting "/" there
    /// raises FileNotFoundError in the frontend instead of returning a page.
    /// </summary>
    public bool HasWebUi(ManagerConfig config)
    {
        var server = ResolveServer(config, _profile);
        if (server == null) return false;
        var web = Path.Combine(Path.GetDirectoryName(server)!, "web");
        return File.Exists(Path.Combine(web, "index.html"));
    }

    public void OpenWebUi(EngineSession session) =>
        Process.Start(new ProcessStartInfo(WebUiUrl(session)) { UseShellExecute = true });

    // ---- helpers ----

    private async Task WaitReadyAsync(EngineSession session, ILogSink log, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(180);
        var expected = ToServerSession(session);
        while (DateTime.UtcNow < deadline)
        {
            LaunchSessionGuard.EnsureCurrent(_profile.Id, expected, ct);
            if (await ReadyAsync(session, ct).ConfigureAwait(false))
            {
                LaunchSessionGuard.EnsureCurrent(_profile.Id, expected, ct);
                log.Write($"{_profile.DisplayName} 服务已就绪：http://127.0.0.1:{session.Port}/v1");
                return;
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        if (IsKvmem) throw new TimeoutException("180 秒内 KVMem 未报告模型载入及分层 KV 就绪；将清理本次启动的服务。请查看引擎日志。");
        log.Write("180 秒内 API 尚未就绪，进程仍在加载；可查看日志或停止服务。");
    }

    private Dictionary<string, object> BuildRunConfig(ManagerConfig config, string engine, string model,
        string tokenizer, int port, string host)
    {
        var s = config.Strata;
        var context = ParamInt(config, "context", IsKvmem ? 65536 : s.Context);
        var args = new List<string> { "--model", model, "--max-context", context.ToString() };
        var reserve = ParamInt(config, "vramReserveMib", IsKvmem ? 512 : 256);
        if (IsKvmem && reserve < 256) throw new ArgumentException("KVMem 显存预留必须至少 256 MiB。");
        var tailSkip = ParamInt(config, "tailSkip", 0);
        var threads = ParamInt(config, "threads", s.Workers);
        if (reserve > 0) { args.Add("--vram-reserve-mib"); args.Add(reserve.ToString()); }
        if (tailSkip > 0) { args.Add("--tail-skip"); args.Add(tailSkip.ToString()); }
        if (threads > 0) { args.Add("--threads"); args.Add(threads.ToString()); }
        var basinkvEnabled = !IsKvmem && Param(config, "basinkv") is "1" or "true" or "True";
        // KV format: omitted when BasinKV is active because BasinKV owns its FP16 hot slab + quantized host tier.
        var kv = Param(config, "kv") ?? (IsKvmem ? "q8_0" : null);
        if (!basinkvEnabled && kv is "fp16" or "q8_0" or "q4_0" or "fp8" or "int8" or "int8k") { args.Add("--kv"); args.Add(kv); }
        // Router bias and the conversation park are opt-in (strata-poly defaults both off);
        // emit them only when the user chose a value, so older configs stay byte-identical.
        var cacheBias = Param(config, "cacheBias");
        if (double.TryParse(cacheBias, NumberStyles.Float, CultureInfo.InvariantCulture, out var bias) && bias > 0)
        {
            args.Add("--cache-bias");
            args.Add(bias.ToString("0.0######", CultureInfo.InvariantCulture));
        }
        var conversationCache = Param(config, "conversationCache");
        if (conversationCache is "auto" || (int.TryParse(conversationCache, out var parkMib) && parkMib > 0))
        {
            args.Add("--conversation-cache-mib");
            args.Add(conversationCache);
        }
        if (IsKvmem) KvmemParameters.Append(config, _profile.Id, context, args);
        else
        {
            if (Param(config, "kvmem") is "1" or "true" or "True")
                throw new NotSupportedException("原版 PolyStrata 不支持 KVMem；请选择独立 KVMem 后端或启用 BasinKV（--basinkv）。");
            if (basinkvEnabled)
            {
                args.Add("--basinkv");
                var residentText = Param(config, "basinkvResident");
                if (!string.IsNullOrWhiteSpace(residentText))
                {
                    if (!int.TryParse(residentText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var resident)
                        || resident < 256 || resident > 65536 || resident % 256 != 0)
                        throw new ArgumentException("BasinKV 显存热区 Token 数必须是 256–65536 之间且为 256 的倍数。");
                    args.Add("--basinkv-resident");
                    args.Add(resident.ToString(CultureInfo.InvariantCulture));
                }
                var capText = Param(config, "basinkvCap");
                if (!string.IsNullOrWhiteSpace(capText))
                {
                    if (!int.TryParse(capText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap) || cap < 1 || cap > 64)
                        throw new ArgumentException("BasinKV 步进冷块上限必须在 1–64 之间。");
                    args.Add("--basinkv-cap");
                    args.Add(cap.ToString(CultureInfo.InvariantCulture));
                }
                var index = Param(config, "basinkvIndex");
                if (!string.IsNullOrWhiteSpace(index))
                {
                    if (index is not ("quest" or "sphere"))
                        throw new ArgumentException("BasinKV GPU 块索引只支持 quest 或 sphere。");
                    args.Add("--basinkv-index");
                    args.Add(index);
                }
                var kvQuant = Param(config, "basinkvKvQuant");
                if (!string.IsNullOrWhiteSpace(kvQuant))
                {
                    if (kvQuant is not ("int8" or "wht_int4"))
                        throw new ArgumentException("BasinKV 内存历史量化只支持 int8 或 wht_int4。");
                    args.Add("--basinkv-kv-quant");
                    args.Add(kvQuant);
                }
            }
            if (Param(config, "batchMtp") is "1" or "true" or "True")
                args.Add("--batch-mtp");
            if (Param(config, "vramPool") is "1" or "true" or "True")
                args.Add("--vram-pool");
            AddOptionalBoundedIntFlag(args, Param(config, "promptBatch"), "--prompt-batch", 1, 8192,
                "提示词批大小 (--prompt-batch) 必须在 1–8192 之间。");
            AddOptionalBoundedIntFlag(args, Param(config, "ramExpertsMib"), "--ram-experts-mib", 1, 524288,
                "内存冷专家缓存上限必须为 -1 或 1–524288 之间的整数 MiB。", allowedSentinel: -1);
            if (Param(config, "lockExperts") is "1" or "true" or "True")
                args.Add("--lock-experts");
            if (Param(config, "coldLut") is "1" or "true" or "True")
                args.Add("--cold-lut");
            AddOptionalBoundedIntFlag(args, Param(config, "deferRank"), "--defer-rank", -1, 64,
                "CPU 专家异步延后排名必须在 -1–64 之间。");
            var attnRequant = Param(config, "attnRequant");
            if (attnRequant is "q5_k" or "q6_k" or "q5_0" or "q4_0" or "iq4_nl")
            {
                args.Add("--attn-requant");
                args.Add(attnRequant);
            }
            if (Param(config, "loopBf16") is "1" or "true" or "True")
                args.Add("--loop-bf16");
            var loopcdText = Param(config, "loopcdHidden");
            if (!string.IsNullOrWhiteSpace(loopcdText))
            {
                if (!double.TryParse(loopcdText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var loopcd)
                    || !double.IsFinite(loopcd) || loopcd < 0 || loopcd > 1)
                    throw new ArgumentException("LoopCD 隐状态外推系数必须为 0–1 的有限小数。");
                args.Add("--loopcd-hidden");
                args.Add(loopcd.ToString("0.0######", CultureInfo.InvariantCulture));
            }
            // Upstream PolyStrata records hot expert frequency per model so VRAM keeps the most active experts.
            args.Add("--expert-profile");
            args.Add(Path.Combine(DataDir(_profile.Id, model), "expert-profile.txt"));
        }
        var detectedArch = !IsKvmem ? GgufService.TryReadShards(model)?.Architecture : null;
        var cfg = new Dictionary<string, object>
        {
            ["exe"] = engine,
            ["args"] = args,
            ["cwd"] = Path.GetDirectoryName(engine)!,
            ["tokenizer"] = tokenizer,
            ["model_name"] = Path.GetFileNameWithoutExtension(model).ToLowerInvariant(),
            ["arch"] = !string.IsNullOrWhiteSpace(detectedArch) ? detectedArch : _profile.Arch,
            ["log"] = Path.Combine(ConfigService.GetManagerRoot(), "logs", $"engine-{_profile.Id}.log"),
            ["port"] = port,
            ["host"] = host,
        };
        if (IsKvmem)
        {
            var bundle = KvmemInstallation.ResolvePackageRoot(config)!;
            cfg["backend"] = "cuda";
            cfg["gpu"] = 0; // Explicit single GPU: KVMem PolyStrata's supported contract.
            cfg["lib_dirs"] = new[] { Path.Combine(bundle, KvmemInstallation.CudaRelativePath) };
            cfg["env"] = new Dictionary<string, string>
            {
                ["KVMEM_POLY_STORAGE_METRICS"] = "1", ["KVMEM_POLY_SESSION_METRICS"] = "1",
                ["STRATA_FATTN"] = Param(config, "polyFlashAttention") is "0" or "false" ? "0" : "1",
                ["STRATA_FDEC"] = Param(config, "polyFlashAttention") is "0" or "false" ? "0" : "1",
                ["STRATA_GDN_MMA"] = Param(config, "tensorCoreMma") is "1" or "true" or "True" ? "1" : "0",
                ["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"
            };
            cfg["warm_start"] = false;
            var outputText = Param(config, "maxOutputTokens");
            // An unset field must not block startup: follow the logical context when it is
            // smaller than the 8192 default (e.g. a small B/R on a 4096-token context).
            var outputLimit = string.IsNullOrWhiteSpace(outputText) ? Math.Min(8192, context) : 0;
            if (!string.IsNullOrWhiteSpace(outputText) && !int.TryParse(outputText, NumberStyles.Integer, CultureInfo.InvariantCulture, out outputLimit))
                throw new ArgumentException("默认回复上限必须是整数。");
            if (outputLimit is < 1 or > 131072 || outputLimit > context)
                throw new ArgumentException("默认回复上限必须在1–131072之间，且不能超过逻辑上下文。");
            cfg["kvmem_default_max_tokens"] = outputLimit; // Client request limits still override this default.
            cfg["client_reasoning_history"] = true;
            cfg["kvmem_mtp_policy"] = "off";
            cfg["kvmem_mtp_drafts_max"] = 0;
            cfg["kvmem_vram_reserve_mib"] = reserve;
        }
        var reasoning = ParamInt(config, "reasoningBudget", s.ReasoningBudgetTokens);
        if (reasoning > 0) cfg["reasoning_budget_tokens"] = reasoning;
        var thinking = Param(config, "anthropicThinking") ?? s.AnthropicThinking;
        if (!string.IsNullOrWhiteSpace(thinking)) cfg["anthropic_thinking"] = thinking;
        if (!IsKvmem)
        {
            var drafting = Param(config, "drafting");
            if (drafting is "auto" or "mtp" or "dflash2" or "off")
                cfg["drafting"] = drafting;
            var effort = Param(config, "reasoningEffort");
            if (!string.IsNullOrWhiteSpace(effort))
            {
                var normalizedEffort = effort.Trim().ToLowerInvariant();
                if (normalizedEffort is "off" or "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
                    cfg["reasoning_effort"] = normalizedEffort;
                else if (double.TryParse(normalizedEffort.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var numericEffort)
                    && double.IsFinite(numericEffort) && numericEffort >= 0 && numericEffort <= 1)
                    cfg["reasoning_effort"] = numericEffort;
                else
                    throw new ArgumentException("思考强度必须为 off/none/minimal/low/medium/high/xhigh/max 或 0–1 小数。");
            }
            if (Param(config, "warmStart") is "1" or "true" or "True")
                cfg["warm_start"] = true;
            var fitMax = Param(config, "fitMaxTokens");
            if (fitMax is "1" or "true" or "True") cfg["fit_max_tokens"] = true;
            else if (fitMax is "0" or "false" or "False") cfg["fit_max_tokens"] = false;
            var idleText = Param(config, "idleUnloadSeconds");
            if (!string.IsNullOrWhiteSpace(idleText))
            {
                if (!int.TryParse(idleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idleSeconds) || idleSeconds < 0)
                    throw new ArgumentException("空闲自动卸载秒数必须为非负整数。");
                cfg["idle_unload_s"] = idleSeconds;
            }
        }
        var engineParams = config.Engines.GetValueOrDefault(_profile.Id)?.Parameters;
        var mmproj = Param(config, "mmproj");
        if (string.IsNullOrWhiteSpace(mmproj) && !(engineParams != null && engineParams.ContainsKey("mmproj")))
        {
            mmproj = ModelPairingService.FindPairedMmproj(model);
        }
        if (!string.IsNullOrWhiteSpace(mmproj) && File.Exists(mmproj))
        {
            var engineDir = Path.GetDirectoryName(engine)!;
            var visionExe = Path.Combine(engineDir, "strata-vision.exe");
            if (File.Exists(visionExe))
            {
                // Upstream PolyStrata runs strata-vision on CPU below 15.5 GiB VRAM so vision never evicts experts.
                var vramMb = CudaService.CachedTotalVramMb;
                var gpuVision = !IsKvmem && (!vramMb.HasValue || vramMb.Value >= 15872);
                cfg["vision"] = new Dictionary<string, object>
                {
                    ["exe"] = visionExe,
                    ["mmproj"] = Path.GetFullPath(mmproj),
                    ["model"] = Path.GetFullPath(model),
                    ["gpu"] = gpuVision,
                    ["max_tokens"] = 1024,
                    ["threads"] = Math.Clamp(threads > 0 ? threads : 8, 1, 16),
                };
            }
        }
        var draftModel = Param(config, "draftModel");
        if (IsKvmem && KvmemParameters.Enabled(config, _profile.Id)) draftModel = null;
        else if (string.IsNullOrWhiteSpace(draftModel) && !(engineParams != null && engineParams.ContainsKey("draftModel")))
        {
            draftModel = ModelPairingService.FindPairedDraftModel(model);
        }
        if (!string.IsNullOrWhiteSpace(draftModel) && (File.Exists(draftModel) || Directory.Exists(draftModel)))
        {
            args.Add("--draft-model");
            args.Add(Path.GetFullPath(draftModel));
        }
        return cfg;
    }

    private static string RunConfigPath(string backendId, string model) =>
        Path.Combine(DataDir(backendId, model), "strata-runconfig.json");

    /// <summary>The tokenizer directory the server reads (vocab.json etc.); prepared from the GGUF.</summary>
    public static string TokenizerDir(ManagerConfig config, string model) => TokenizerDir(config, "polystrata", model);

    public static string TokenizerDir(ManagerConfig config, string backendId, string model) =>
        Path.Combine(DataDir(backendId, model), "tokenizer");

    private static string DataDir(string backendId, string model)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(PathIdentity.Normalize(model))))[..16];
        return Path.Combine(ConfigService.GetManagerRoot(), "data", backendId, hash);
    }

    /// <summary>Resolves the engine exe for the PolyStrata profile (legacy static entry point).</summary>
    public static string? ResolveEngine(ManagerConfig config) => ResolveEngine(config, PolyProfile);

    public static string? ResolveEngine(ManagerConfig config, StrataEngineProfile profile)
    {
        var root = profile.Id == KvmemProfile.Id ? KvmemInstallation.ResolvePackageRoot(config)
            : Param(config, profile.Id, "packageRoot") ?? config.Strata.PackageRoot;
        if (string.IsNullOrWhiteSpace(root)) return null;
        var engine = Path.Combine(Path.GetFullPath(root), profile.EngineSubdir, profile.EngineExeName);
        return File.Exists(engine) ? engine : null;
    }

    /// <summary>Resolves serve/server.py for the PolyStrata profile (legacy static entry point).</summary>
    public static string? ResolveServer(ManagerConfig config) => ResolveServer(config, PolyProfile);

    public static string? ResolveServer(ManagerConfig config, StrataEngineProfile profile)
    {
        if (profile.Id == KvmemProfile.Id)
        {
            var bundle = KvmemInstallation.ResolvePackageRoot(config);
            if (bundle == null) return null;
            var explicitRoot = Param(config, profile.Id, "serveRoot");
            var candidate = string.IsNullOrWhiteSpace(explicitRoot)
                ? Path.Combine(bundle, KvmemInstallation.ServerRelativePath)
                : Path.Combine(Path.GetFullPath(explicitRoot), "serve", "server.py");
            return File.Exists(candidate) ? candidate : null;
        }
        var serveRoot = Param(config, profile.Id, "serveRoot") ?? config.Strata.ServeRoot;
        var packageRoot = Param(config, profile.Id, "packageRoot") ?? config.Strata.PackageRoot;
        foreach (var root in new[] { serveRoot, packageRoot })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var fullRoot = Path.GetFullPath(root);
            var direct = Path.Combine(fullRoot, "serve", "server.py");
            if (File.Exists(direct)) return direct;
            var terminal = Path.Combine(fullRoot, "terminal", "serve", "server.py");
            if (File.Exists(terminal)) return terminal;
        }
        return null;
    }

    internal static string? ResolvePython(ManagerConfig config) => ResolvePython(config, PolyProfile);

    internal static string? ResolvePython(ManagerConfig config, StrataEngineProfile profile)
    {
        var configured = Param(config, profile.Id, "pythonPath") ?? (profile.Id == KvmemProfile.Id ? null : config.Strata.PythonPath);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;
        if (profile.Id == KvmemProfile.Id)
        {
            var bundle = KvmemInstallation.ResolvePackageRoot(config);
            var bundled = bundle == null ? null : Path.Combine(bundle, KvmemInstallation.PythonRelativePath);
            return bundled != null && File.Exists(bundled) ? bundled : null;
        }
        foreach (var candidate in new[] { "python", "py" })
        {
            var path = FindOnPath(candidate);
            if (path != null) return path;
        }
        // Installed by us (winget / python.org), but not on this process's PATH yet.
        return Services.PythonInstaller.ProbeInstalledDirectories();
    }

    private static Task<string?> ResolvePythonAsync(ManagerConfig config, CancellationToken ct) =>
        ResolvePythonAsync(config, PolyProfile, ct);

    private static async Task<string?> ResolvePythonAsync(ManagerConfig config, StrataEngineProfile profile, CancellationToken ct)
    {
        var direct = ResolvePython(config, profile);
        if (direct == null) return null;
        Process? process = null;
        try
        {
            var start = StrataService.CaptureStart(direct);
            if (Path.GetFileNameWithoutExtension(direct).Equals("py", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add("-3");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("import sys; assert sys.version_info>=(3,10)");
            process = Process.Start(start);
            if (process == null) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }
            return process.ExitCode == 0 ? direct : null;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        finally
        {
            try { if (process is { HasExited: false }) process.Kill(true); } catch { }
            process?.Dispose();
        }
    }

    private static string? FindOnPath(string name)
    {
        var pathExt = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';');
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (var ext in pathExt)
            {
                var candidate = Path.Combine(dir, name + ext.ToLowerInvariant());
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    internal static string ResolveModel(ManagerConfig config) => ResolveModel(config, PolyProfile);

    internal static string ResolveModel(ManagerConfig config, StrataEngineProfile profile)
    {
        // The engine page stores the model in the backend's settings; the legacy Strata block
        // is the fallback for installs that predate it.
        var model = config.Engines.GetValueOrDefault(profile.Id)?.ModelPath;
        if (string.IsNullOrWhiteSpace(model) && profile.Id != KvmemProfile.Id) model = config.Strata.ModelPath;
        if (!string.IsNullOrWhiteSpace(model) && File.Exists(model)) return Path.GetFullPath(model);
        throw new FileNotFoundException("请先选择已下载完成的 GGUF 模型。", model);
    }

    /// <summary>Parses an optional bounded integer parameter and appends <paramref name="flag"/> when configured.</summary>
    private static void AddOptionalBoundedIntFlag(
        List<string> args,
        string? raw,
        string flag,
        int min,
        int max,
        string errorMessage,
        int? allowedSentinel = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || ((allowedSentinel == null || value != allowedSentinel.Value) && (value < min || value > max)))
            throw new ArgumentException(errorMessage);
        args.Add(flag);
        args.Add(value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Reads a backend's own parameter, falling back to the legacy Strata block.</summary>
    private static string? Param(ManagerConfig config, string backendId, string key)
    {
        var settings = config.Engines.GetValueOrDefault(backendId);
        if (settings != null && settings.Parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            return value;
        return null;
    }

    private static ResourceEstimate? Estimate(GgufMetadata md, string modelPath)
    {
        try { return ResourceEstimator.ForGguf(modelPath, md.LayerCount); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void StopOrphanedVisionProcesses(string? pythonOrExePath)
    {
        if (string.IsNullOrWhiteSpace(pythonOrExePath)) return;
        var full = Path.GetFullPath(pythonOrExePath);
        var marker = Path.DirectorySeparatorChar + "engines" + Path.DirectorySeparatorChar;
        var rootIdx = full.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        var rootScope = rootIdx > 0 ? full[..(rootIdx + marker.Length)] : Path.GetDirectoryName(full) ?? "";
        foreach (var proc in Process.GetProcessesByName("strata-vision"))
        {
            using (proc)
            {
                try
                {
                    var exePath = proc.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exePath)
                        && !string.IsNullOrEmpty(rootScope)
                        && exePath.Contains(rootScope, StringComparison.OrdinalIgnoreCase))
                        proc.Kill(entireProcessTree: true);
                }
                catch { /* Exited or access denied; never fail StopAsync on cleanup. */ }
            }
        }
    }

    private ServerSession ToServerSession(EngineSession session) => new()
    {
        ProcessId = session.ProcessId,
        StartTimeUtcTicks = session.StartTimeUtcTicks,
        EnginePath = session.ExecutablePath,
        ModelPath = session.ModelPath,
        Args = session.Arguments,
        Port = session.Port,
        Embedding = false,
    };
}
