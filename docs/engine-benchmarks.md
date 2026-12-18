# 引擎与模型实测基准

第 1–5 节记录 2026-10-18 在本机（AMD Ryzen 7 5800H / 23.4 GB 内存 / RTX 3060 Laptop 6 GB）上
`llamacpp` 与 `polystrata` 两个引擎在真实模型上的对比，以及 MTP（投机解码）与
CPU 线程数这两个变量的实测结论。**所有数字都来自引擎自己回报的 `timings`
（`predicted_per_second` / `prompt_per_second`），不是客户端估算。**

测量方法：同一段中文提示词（Qwen 分词器下 749 token，Gemma 4 / LFM 的分词器下
830–890 token）、`temperature=0`、生成 256 token；每个引擎独占 8080 端口、独占显卡；
服务就绪后先发一个 8 token 的预热请求。poly 用 `context=40960`、`tail-skip=6`、`threads=8`；
llama.cpp 用 `-t 8 -tb 8 -c 40960 -ub 256 -fa on --jinja`，`--n-cpu-moe` 按模型取最佳值。

## 1. 两个引擎的横向对比

| 模型 | 大小 GB | poly 解码 | poly 预填 | llama.cpp 解码 | llama.cpp 预填 | poly 倍数 |
|---|---|---|---|---|---|---|
| Qwen3.6-35B-A3B APEX-I-Mini（原版） | 13.29 | **70.2** | 320 | 30.4 | 164 | 2.3× |
| Ornith-1.5-35B APEX-I-Mini | 13.29 | **64.5** | 250 | 28.4 | 158 | 2.3× |
| Qwen3.6 Claude-4.7-Distill APEX-I-Mini | 13.29 | **66.1** | 395 | 29.8 | 159 | 2.2× |
| Qwen3.6-heretic（去审查）APEX-I-Compact | 15.85 | **64.7** | 302 | 24.5 | 118 | 2.6× |
| Qwopus3.6-Coder APEX-I-Compact | 16.14 | **57.2** | 285 | 25.0 | 118 | 2.3× |
| LFM2.5-24B-A2B APEX-I-Compact | 10.44 | **51.3** | 542 | 28.6 | 185 | 1.8× |
| Gemma 4 26B-A4B QAT Q4_0（Google 官方） | 13.45 | **44.8** | 401 | 19.1 | 152 | 2.3× |
| Ornith-1.5-9B（`qwen35` 稠密） | 4.15 | 不支持 | — | 67.8 | 1291 | — |

结论：

- **在 poly 支持的模型上，poly 普遍快 1.8–2.6 倍**，且显存稳定在 5.0 GB 左右
  （实测 4973–5159 MB）；llama.cpp 则在 4.4–6.0 GB 之间大幅波动，取决于 `--n-cpu-moe`
  与是否开 MTP——贴着 6144 时速度会断崖下跌。
- **Ornith-1.5-9B 只能走 llama.cpp**：它的架构是 `qwen35`（稠密），poly 只跑 `qwen35moe`，
  引擎启动即报 `is a 'qwen35' model, which this engine does not run` 并退出。
- **llama.cpp 的 `--n-cpu-moe` 不是越大越安全**：LFM2.5 在 22 时显存冲到 5905 MB、
  解码掉到 6.4 tok/s，改成 28 就回到 28.6。表中 LFM 的 28.6 就是 `--n-cpu-moe 28` 的结果。
- poly 的优势来自动态专家缓存（按空闲显存伸缩）与 `--tail-skip`，不来自更快的单步计算。

## 2. MTP（投机解码）：取决于显存余量，不取决于模型

同一个模型（Qwen3.6 APEX-I-Mini），llama.cpp，只切换 `--spec-type draft-mtp`：

**4K 上下文（`-c 4096 -ub 512 -ctk q8_0 -ctv q8_0`）**

| 配置 | 短提示 | 中提示 | 显存 MB |
|---|---|---|---|
| `--n-cpu-moe 30` + **MTP** | 30.4 | **34.9** | 5911 |
| `--n-cpu-moe 30` 无 MTP | 27.5 | 31.0 | 4737 |
| `--n-cpu-moe 32` + **MTP** | 29.2 | **33.0** | 5337 |
| `--n-cpu-moe 32` 无 MTP | 25.9 | 28.9 | 4161 |

**40K 上下文（`-c 40960`）**

| 配置 | 中提示 | 显存 MB |
|---|---|---|
| `--n-cpu-moe 32` + MTP | 28.4 | 5613 |
| `--n-cpu-moe 30` + MTP | 19.4 | 5969（撞墙） |
| `--n-cpu-moe 32` 无 MTP | 28.0 | 4423 |
| `--n-cpu-moe 30` 无 MTP | **31.2** | 4999 |
| `--n-cpu-moe 26` 无 MTP | 33.8 | 5919（余量仅 225 MB） |

规则：

- **MTP 固定多吃约 1.2 GB 显存**（5337 − 4161）。
- 显存有余量时（4K），它换来 **+13%** 解码；余量被 KV 吃掉时（40K），
  它把模型推过 6144 的悬崖，反而更慢。
- 投机解码省的是"专家搬运次数"，验证多个 token 仍要付等量 CPU 计算。本机大部分专家
  在 CPU 上算（poly 的缓存只放得下 2162/10496 个；llama.cpp 的 `--n-cpu-moe 30` 同理），
  所以带宽不是瓶颈时收益就被抵消。
- **poly 侧同样规律**：`--window 1`（完全不猜）与默认（窗口 8 + 草稿）在 40K 下
  都是 64.5–66.6 tok/s，差异在噪声内；`--no-draft` 只关掉块草稿，重复猜测仍在。
- 接受率 66–67%（llama.cpp）/ 85–93%（poly）说明这些文件的 MTP 头**是训练过的**，
  不是"坏头"。

## 3. CPU 线程数（poly 的 `threads`）

同一模型、中提示、生成 256 token，各 3 次：

| threads | 128 token 口径 | 256 token 口径（3 次） | 256 均值 |
|---|---|---|---|
| 0（自动 = 16 线程） | 55.4 | — | — |
| **8** | 67.9 | 63.6 / 65.8 / 68.6 | **66.0** |
| 10 | — | 64.0 / 65.0 | 64.5 |
| 12 | 69.5 | 63.0 / 63.6 / 64.1 | 63.6 |

两种口径都明显高于自动（16 线程）：128 token 口径下 8 与 12 分别是 67.9 / 69.5，
比自动的 55.4 快 22–25%；256 token 口径下 8 最稳（66.0）。取 **8** 是因为它更长生成
时更稳，且与 llama.cpp 的 `-t 8` 最优值一致：超线程会与显存搬运争抢内存带宽。
代码里的默认值仍是 0（自动），因为这是按核数自适应的；本机在面板里填 8。

## 4. 复现方式

```powershell
# llama.cpp：直接起进程，避免被已保存的模型预设覆盖参数
& llama-server.exe --host 127.0.0.1 --port 8080 -m <model.gguf> -t 8 -tb 8 `
  -c 40960 -np 1 -b 2048 -ub 256 -ngl all --fit on -fa on --jinja `
  -ctk q8_0 -ctv q4_0 --reasoning on --reasoning-budget -1 --n-cpu-moe 30

# poly：经启动器启动（它会生成 runconfig）
.\LlamaManager.exe --start --backend polystrata --model <model.gguf> --port 8080
```

注意：`llama-manager.config.json` 里的 `ModelPresets` 会在启动时覆盖参数框的内容，
做参数对比时要先把对应模型的预设删掉，否则测的是旧预设。

## 5. 预设生成器如何使用这些数字

`PresetService.Plan` 是新机器第一次选模型时的起点。对**放不进显存的 MoE**，它不再按
「层数 × 整个文件大小」去砍 `-ngl`（那会把 13 GiB 的 A3B 算成几乎纯 CPU），而是
`-ngl 999` 满层卸载 + `--n-cpu-moe N`：显存先付计算预留（768 MiB）与 KV 缓存，
剩下的装专家；专家约占文件 91%（35B-A3B 实测口径），装不下的层数就是要放到 CPU 的 N。

校准锚点就是本机数据：13.29 GB 的 A3B 文件、6144 MiB 卡、4K 上下文，
实测「能跑」的边界是 `--n-cpu-moe 26`（5919 MiB，贴悬崖），「最快」是 30；
公式对这台机器给出 **28**，落在两者之间偏快的一侧。换一台机器（显存、层数、KV 头不同）
会按同一公式重算，所以它只是起点——仍然要用实测去微调，这正是 REQ-113 的要求。
模型装得下时不加 `--n-cpu-moe`，稠密模型走原来的 KV 感知砍层路径。

## 6. 相关

- 二创版本生态：[qwen36-35b-a3b-ecosystem.md](qwen36-35b-a3b-ecosystem.md)
- 引擎注册与参数：[engine-plugins.md](engine-plugins.md) §6
- 决策记录：[CHANGELOG-DECISIONS.md](CHANGELOG-DECISIONS.md) 2026-10-18

## 7. Qwen4 GSQ-RCO 与 6 GiB 显存复测

设备为 Windows RTX 3060 Laptop（6144 MiB，驱动 621.40，WDDM）与 23.4 GiB 系统内存。
每组先预热，再用相同的三条短提示词各生成 256 token（`temperature=0`，关闭思考）。
解码取引擎报告的中位数，显存取 `nvidia-smi` 每 200 ms 采样的整卡峰值；上下文列是配置容量，
不是提示词长度。这是短输入吞吐测试，不是满上下文或回答质量测试。

| 引擎 / 权重 | 上下文 | 相对设置 | 解码 tok/s | 峰值 MiB |
|---|---:|---|---:|---:|
| PolyStrata `v0.2.20-poly.11` / APEX MiniPlus V3 | 128K | 路由偏置 0.6，尾部跳过 6 | 29.0 | 4971 |
| PolyStrata `v0.2.20-poly.12` / APEX MiniPlus V3 | 128K | 同上 | 32.3 | 4991 |
| PolyStrata `v0.2.20-poly.12` / GSQ-RCO IQ3_XXS | 128K | 同上 | **38.3** | 4997 |
| PolyStrata `v0.2.20-poly.12` / GSQ-RCO IQ3_XXS | 128K | 关闭路由偏置和专家跳过 | 30.7 | 4991 |
| 原版 Strata `0.1.77` / GSQ-RCO IQ3_XXS | 32K | `--vram-reserve-mib 256`，MTP 关闭 | 30.4 | 4937 |
| 原版 Strata `0.1.77` / GSQ-RCO IQ3_XXS | 32K | `--kv-grow`，预留 256 MiB，MTP 关闭 | 30.5 | 4939 |
| 原版 Strata `0.1.77` / GSQ-RCO IQ3_XXS | 32K | 同上，启用 MTP（`--spec 3 --spec-min-p 0.5`） | 30.0 | 4949 |
| 原版 Strata `0.1.77` / Compact | 32K | `--vram-reserve 640`，MTP 关闭 | 22.5 | 4605 |
| 原版 Strata `0.1.77` / Compact | 32K | 仅将预留降到 256 MiB | 24.7 | 4989 |
| llama.cpp `b13095` / GSQ-RCO IQ3_XXS | 4K | `--n-cpu-moe 30` | 24.55 | 5469 |
| llama.cpp `b13095` / GSQ-RCO IQ3_XXS | 4K | 仅将 `--n-cpu-moe` 改为 29 | 25.84 | 5799 |
| llama.cpp `b13095` / GSQ-RCO IQ3_XXS | 4K | `--n-cpu-moe 30 --moe-cache-mib 368` | 23.20 | **5871** |

旧版 PolyStrata 在解码过程中触发了显存压力回收，降到约 4203 MiB；其峰值出现在加载阶段，
不能把新版的全部速度差归因于内核升级。同一新版、同一 128K 配置下，GSQ 在这组提示词上比
APEX 快约 19%。Compact 降低预留后快约 10%；llama.cpp 更接近 5.7 GiB 时，多放一层专家快约 5%，
而单纯增加专家缓存反而慢约 5.5%。**应看驻留策略和实际吞吐，不应把 5.7 GiB 当成性能目标。**

原版和 PolyStrata 按本次 Windows 提供的显存预算计算专家缓存；预留 256 MiB 不等于一定使用
`6144 - 256` MiB。原版 GSQ 在固定 KV 下因显存预算不足自动关闭 MTP。启用 `--kv-grow` 后，
从第一分片提取的 MTP 确实加载，三轮接受了 398/554 个草稿 token（约 72%）；但 GPU 专家槽位
从 1500 降至 864，未测到解码加速，没有理由为此默认开启 MTP。DFlash2 未做实测。

复测用的配置：

- **PolyStrata**：`--threads 10 --prompt-batch 512 --ram-experts-mib 7168 --vram-reserve-mib 256`，
  `--basinkv --basinkv-resident 2048 --basinkv-cap 8 --basinkv-index quest --basinkv-kv-quant wht_int4`，
  `--vram-pool --no-draft`。最快组另外有 `--cache-bias 0.6 --tail-skip 6`。前者会改变专家选择，
  后者会省略一部分专家计算；不接受这两种近似时，将启动器的路由偏置和尾部跳过都设为 0。
- **llama.cpp**：`-t 10 -tb 8 -np 1 -b 512 -ub 512 -ngl all --fit off -fa on --jinja -ctk q8_0 -ctv q8_0`。
  表中的三个 GSQ 工况只改变专家放置或缓存；关闭 MTP。
- **原版 Strata**：GSQ-RCO 的 CUDA 支持从引擎 `0.1.76` 开始；本机测试 `0.1.77`（CUDA 13.0，
  Control `0.1.78`）。用官方 `qwen4_split_gguf.py` 生成 40 层 trunk，再用 `iq_pack.py --compat-bf16`
  准备 pack 和分词器，并用 `write_uniform_profile` 生成专家配置。专家和 PLE 表字节不变；部分
  稠密张量需要转换舍入，不能承诺与原始 GGUF 逐 token 相同。用 `gguf_engine_args` 生成启动参数，
  `--ple-gguf` 指向独立的 Q8_0 表，使用 `--kv int8 --ram-keep-gib 5 --ple-io direct`。
  此处的 n-gram 是模型的 PLE 查表权重，不是投机解码草稿。

两份 GSQ 下载均验证了 SHA-256。原始权重未被改写：把 Q8_0 n-gram 表硬链接为同名前缀的
`00002-of-00002.gguf` 后，启动器可从第一分片加载，不必复制第二分片。转换结果和测速日志留在
本机忽略目录中。未启动或停止生产服务，也未修改已有模型预设。

## 8. Qwen4 GSQ 一键预置验收

同一 RTX 3060 Laptop / Windows 机器、实际 `IQ3_XXS` 与 Q8_0 PLE、PolyStrata `v0.2.20-poly.12`。
禁用 `--cache-bias`、`--tail-skip` 和草稿；均使用 10 线程、512 prompt batch、7168 MiB 主机专家缓存及显存池。
短解码是三个提示、每次 160 token 的引擎中位数；长请求检查从首段找回同一个合成测试码。

| 配置 | VRAM 预留 | 短解码 tok/s | 长请求 | 峰值 MiB |
|---|---:|---:|---|---:|
| 32K Q8 KV | 256 MiB | 30.8 | 4112 token 请求因 KV 扩容显存不足失败 | 5073 |
| **32K Q8 KV** | **768 MiB** | **30.5** | **30550 token 通过；预填 30.49 s** | 4569 |
| 32K BasinKV 2048 | 256 MiB | 32.9 | 30550 token 通过；预填 32.23 s | 4995 |
| 128K Q8 KV | 256 MiB | 32.3 | 4112 token 请求因 KV 扩容显存不足失败 | 5109 |
| **128K BasinKV 2048** | **256 MiB** | **31.1** | **124627 token 通过；预填 224.15 s** | 4999 |
| 128K BasinKV 4096 | 256 MiB | 20.0 | 4112 token 通过；未验证近满上下文 | 4993 |

32K 选择预留 768 MiB 的 Q8 KV：短解码略低于 BasinKV，但相同长请求略快，不用稀疏历史注意力。
128K 选择 BasinKV `2048 / quest / cap=8 / wht_int4`；较早的 KV 会经稀疏索引取回，不承诺与全量注意力相同。
这两个档位关闭可能改变路由的速度近似，不自动启用外置 MTP、冷专家 LUT 或视觉。当容量不是需求时优先 32K。

## 9. RTX 2060 6 GiB / GSQ-RCO / PolyStrata v0.2.20-poly.16 調査（2026-12-18）

本機は Windows、RTX 2060 6 GiB、Core i7-9700（8 コア）、RAM 32 GiB、SATA SSD である。対象は GSQ-RCO IQ3_XXS GGUF と Q8_0 PLE GGUF。GSQ の重みは変換せず、DFlash2 は外部の草稿モデルとして使用した。公式の v0.2.20-poly.16 Windows CUDA パッケージを SHA-256 検証し、独立ディレクトリへ導入した。公式リリースは https://github.com/simplexai-labs/PolyStrata/releases/tag/v0.2.20-poly.16、Turing の Qwen4 MTP 修正は Issue 818 に記録されている。

短いプロンプト 3 種をウォームアップ後、各 256 token を生成した。主要候補は複数回測定し、decode は completion_tokens / predicted_ms の加重値で集計した。上下文容量は設定値であり、入力がその長さまで埋まった速度を表さない。

| 設定 | 加重 decode tok/s | 測定 |
|---|---:|---:|
| 32K、10 threads、DFlash2 | 15.14 | 6 requests |
| 32K、6 threads、DFlash2 | 27.22 | 3 requests |
| 32K、4 threads、DFlash2 | 26.93 | 15 requests の集計 |
| 32K、4 threads、内蔵 MTP | 26.75 | 3 requests |
| 32K、4 threads、draft-screen | 21.16 | 追加の 2-bit head が約 155 MiB |
| 256K、4 threads、DFlash2 | 29.29 | 6 requests |
| 256K、6 threads、DFlash2 | 20.11 | 3 requests |
| 256K、4 threads、reserve 512 | 27.46 | 安全側の比較 |

4 threads を 32K と 256K の共通プリセットにする。3 threads は単発では速い試行があるが、256K での再測定が不安定だった。draft-screen は GPU 上の専門家キャッシュを圧迫し、PLE direct reader は本機の SSD と短い要求では遅くなった。従って、どちらも既定値にしない。

採用する値は threads=4、vramReserveMib=384、ramExpertsMib=7168、cacheBias=0.6、tailSkip=0、drafting=dflash2、prompt-batch=512、32K は kv=q8_0、256K は basinkv=1 である。256K の BasinKV 詳細値は既定値に任せる。デスクトップ GPU 負荷が高い場合は vramReserveMib=512 に上げるが、通常は速度を優先して 384 を使う。

256K は health.max_context=262144 を確認し、約 2,009 token の入力で検索キーを回収して 512 token を生成した。検索は成功し、3 threads の測定で decode 22.9 tok/s だった。32K の同じ長さの入力は検索に成功し、384 MiB 予留で 14.5 tok/s、512 MiB 予留で 15.2 tok/s だった。これは満杯の 256K 品質・速度を保証する試験ではない。

VRAM pressure guard は reserve 384 でも発生した。観測された専用 VRAM はおよそ 5.4–5.8 GiB、Windows SharedUsage は観測時に約 396 MiB だった。これは WDDM の予算回収と冷専門家の PCIe 転送を示すが、単独でメモリリークを示すものではない。実測ファイルはローカルの logs/poly-speed-search-results.csv と logs/poly-speed-search-20261218.md に保存した。
