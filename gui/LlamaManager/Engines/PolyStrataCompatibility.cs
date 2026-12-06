using LlamaManager.Services;

namespace LlamaManager.Engines;

/// <summary>
/// PolyStrata (strata-poly) reads the GGUF in place and runs the MoE families on its own engine.
/// Its expert-format support is close to the patched Strata engine's, plus Q4_0/Q4_1 and the MTP
/// draft block. This is a coarse check: unknown roles are noted, not blocked.
/// </summary>
public static class PolyStrataCompatibility
{
    private static readonly HashSet<uint> Supported =
        [2, 3, 6, 7, 8, 10, 11, 12, 13, 14, 16, 17, 18, 19, 20, 21, 22, 23, 29, 39, 40, 42];

    public static CompatibilityReport Analyze(GgufMetadata md)
    {
        var notes = new List<string>();
        var blockers = new List<string>();
        foreach (var (name, type) in md.TensorFormats)
        {
            if (!name.Contains("_exps.weight")) continue;
            if (!Supported.Contains(type))
                blockers.Add($"{name} 使用 {StrataCompatibility.TypeName(type)}：strata-poly 可能不支持该专家格式。");
        }
        if (md.Architecture is "inkling2_loop" or "inkling2")
        {
            notes.Add("Inkling 2 架构：24 层权重按 48 层循环执行，滑窗注意力省显存；可搭配 DSpark / DFlash2 草稿模型或小显存优化参数。");
        }
        else if (md.Architecture == "qwen4exp")
        {
            notes.Add("Qwen4-35B-A3B 架构：支持 --basinkv 稀疏长上下文卸载、内置 MTP 与外挂 DFlash2 草稿解码，以及 mmproj 视觉。");
        }
        if (md.HasMtp) notes.Add("含内置 MTP 草稿块：strata-poly 会启用草稿解码。");
        else if (md.Architecture is not ("inkling2_loop" or "inkling2")) notes.Add("无 MTP 草稿块：strata-poly 仅用重复/lookup 猜测。");
        // Do not assert a VRAM minimum here: this check only reads GGUF metadata and has no
        // GPU observation, and a 6 GiB card demonstrably ran strata-poly with real prompts.
        notes.Add("strata-poly 使用专家缓存：显存外的专家在 CPU 计算，速度受内存带宽限制；显存越小，越需要更小的上下文与专家缓存。");
        var summary = blockers.Count == 0
            ? $"PolyStrata 预检通过：{md.Architecture} / {md.LayerCount} 层。"
            : $"PolyStrata 预检发现问题（{blockers.Count} 项）。";
        return new CompatibilityReport(blockers.Count == 0, blockers, notes, summary, null);
    }
}
