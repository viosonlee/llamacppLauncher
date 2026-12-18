using System.IO;
using System.Windows;
using System.Windows.Media;
using LlamaManager.Engines;
using LlamaManager.Models;
using LlamaManager.Services;
using Wpf.Ui.Controls;

namespace LlamaManager;

public partial class MainWindow
{
    private bool _quickProfileUpdate;

    private void MaintenanceMenuToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var open = MaintenanceToolsPanel.Visibility != Visibility.Visible;
        MaintenanceToolsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        MaintenanceMenuToggleButton.Content = open ? "维护 ▴" : "维护 ▾";
    }

    private void DetailedParametersToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var open = DetailedParametersPanel.Visibility != Visibility.Visible;
        DetailedParametersPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailedParametersToggleButton.Content = open
            ? "底层详细参数（正常无需展开） ▾"
            : "底层详细参数（正常无需展开） ▸";
    }

    private void RefreshQuickProfileUi()
    {
        _quickProfileUpdate = true;
        try
        {
            var backend = SelectedEngineBackend();
            var modelPath = backend != null ? EngineModelFor(backend) : _config.ModelPath;
            var family = QuickProfileService.IdentifyFamily(modelPath);
            var settings = backend != null ? SettingsFor(backend) : null;
            var highMemLut = QuickProfileService.IsHighMemoryLutActive(settings, modelPath);
            var active = QuickProfileService.DetectActiveProfile(settings, modelPath, backend);
            var descriptors = QuickProfileService.DescribeProfiles(modelPath, highMemLut);
            var fastDesc = descriptors[0];
            var agentDesc = descriptors[1];

            var familyLabel = family switch
            {
                QuickModelFamily.Qwen4 => "Qwen4 · 自动匹配 " + QuickProfileService.DescribeRuntimeVersion(family),
                QuickModelFamily.Inkling2 => "Inkling 2 · 自动匹配 poly.6",
                _ => string.IsNullOrWhiteSpace(modelPath) ? "未选择模型" : Path.GetFileNameWithoutExtension(modelPath),
            };
            QuickModelFamilyBadge.Text = familyLabel;
            QuickProfileModelSubtitle.Text = string.IsNullOrWhiteSpace(modelPath)
                ? "请先在「模型」页选择一个模型，即可一键应用实测方案。"
                : $"当前模型：{Path.GetFileName(modelPath)}";

            ProfileFast32KTitle.Text = fastDesc.Title;
            ProfileFast32KSubtitle.Text = fastDesc.Subtitle;
            ProfileFast32KDetail.Text = fastDesc.Detail;

            ProfileAgent128KTitle.Text = agentDesc.Title;
            ProfileAgent128KSubtitle.Text = agentDesc.Subtitle;
            ProfileAgent128KDetail.Text = agentDesc.Detail;
            ModelQuick128KButton.Content = agentDesc.Title.Contains("256K", StringComparison.OrdinalIgnoreCase)
                ? "🧠 256K Agent" : "🧠 128K Agent";

            var accentBrush = (Brush)FindResource("AccentFillColorDefaultBrush");
            var defaultStroke = (Brush)FindResource("ControlStrokeColorDefaultBrush");

            var is32 = active == QuickProfileKind.Fast32K;
            var is128 = active == QuickProfileKind.Agent128K;
            ProfileFast32KCheckBadge.Visibility = is32 ? Visibility.Visible : Visibility.Collapsed;
            ProfileAgent128KCheckBadge.Visibility = is128 ? Visibility.Visible : Visibility.Collapsed;
            ProfileCardFast32K.BorderBrush = is32 ? accentBrush : defaultStroke;
            ProfileCardAgent128K.BorderBrush = is128 ? accentBrush : defaultStroke;

            ModelQuick32KButton.Appearance = is32 ? ControlAppearance.Primary : ControlAppearance.Secondary;
            ModelQuick128KButton.Appearance = is128 ? ControlAppearance.Primary : ControlAppearance.Secondary;

            var showHighMemToggle = backend?.Descriptor.Id == "polystrata" && fastDesc.SupportsHighMemoryLut;
            QuickFastStartToggle.Visibility = showHighMemToggle ? Visibility.Visible : Visibility.Collapsed;
            QuickFastStartToggle.IsChecked = showHighMemToggle && highMemLut;

            var badgeText = active switch
            {
                QuickProfileKind.Fast32K => $"当前方案：{fastDesc.Title}",
                QuickProfileKind.Agent128K => $"当前方案：{agentDesc.Title}",
                _ => "当前方案：自定义参数",
            };
            ModelPresetStatusBadge.Text = badgeText;
            ModelPresetMetricsHint.Text = active switch
            {
                QuickProfileKind.Fast32K => fastDesc.Subtitle,
                QuickProfileKind.Agent128K => agentDesc.Subtitle,
                _ => "点击右侧按钮一键切换 32K 极速或 Agent 长上下文调优方案",
            };
            QuickProfileSummaryText.Text = active switch
            {
                QuickProfileKind.Fast32K => fastDesc.Detail,
                QuickProfileKind.Agent128K => agentDesc.Detail,
                _ => "当前为自定义底层参数；点击上方任意一张卡片即可一键切换为本机实测最佳配置。",
            };

            var canApply = backend is LlamaCppBackend || backend?.Descriptor.Id == "polystrata";
            QuickProfileSection.Visibility = backend?.Descriptor.Id == "kvmem" ? Visibility.Collapsed : Visibility.Visible;
            ModelQuickPresetBar.Visibility = canApply ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _quickProfileUpdate = false; }
    }

    private void UpdateQuickStartButtonsState(bool running, bool busy)
    {
        var label = busy ? "处理中…" : running ? "重启服务" : "启动服务";
        ModelQuickStartButton.Content = label;
        QuickApplyStartButton.Content = running ? "应用并重启" : "一键启动";
        ModelQuickStartButton.IsEnabled = !busy && !_selecting && !_scanning;
        QuickApplyStartButton.IsEnabled = !busy && !_selecting && !_scanning;
    }

    private void ApplyQuickProfile(QuickProfileKind kind, bool? highMemoryLutOverride = null)
    {
        var backend = SelectedEngineBackend();
        if (backend == null) return;
        var modelPath = EngineModelFor(backend);
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new FileNotFoundException("请先在「模型」页选择一个有效的 GGUF 模型。", modelPath);

        if (backend is LlamaCppBackend)
        {
            var nextArgs = QuickProfileService.ApplyLlamaCppContextProfile(modelPath, ArgsTextBox.Text, kind, _config.Port);
            _config.Args = nextArgs;
            ArgsTextBox.Text = nextArgs;
            SaveCurrentConfig();
            LogService.Write($"已为 {Path.GetFileName(modelPath)} 应用 llama.cpp {(kind == QuickProfileKind.Agent128K ? "128K Agent" : "32K 极速")} 预设。");
            RefreshQuickProfileUi();
            return;
        }

        if (backend.Descriptor.Id != "polystrata") return;
        var current = _config.Engines.GetValueOrDefault("polystrata") ?? new EngineSettings { ModelPath = modelPath };
        var highMemLut = highMemoryLutOverride ?? QuickProfileService.IsHighMemoryLutActive(current, modelPath);
        var updated = QuickProfileService.ApplyPolyStrataProfile(current, modelPath, kind, highMemLut);
        _config.Engines["polystrata"] = updated;
        ConfigService.SaveEngineSettings(_config, "polystrata", updated);
        RebuildEngineParameters();
        RefreshQuickProfileUi();
        var appliedTitle = kind == QuickProfileKind.Agent128K
            ? QuickProfileService.DescribeProfiles(modelPath, highMemLut).Last().Title
            : QuickProfileService.DescribeProfiles(modelPath, highMemLut).First().Title;
        LogService.Write($"已为 {Path.GetFileName(modelPath)} 应用「{appliedTitle}」{(highMemLut && QuickProfileService.IdentifyFamily(modelPath) == QuickModelFamily.Qwen4 ? "（高内存极限加速）" : "（SSD 缓存省内存模式）")}。");
        _ = RefreshEngineAsync();
    }

    private void ProfileCardFast32K_Click(object sender, RoutedEventArgs e)
    {
        try { ApplyQuickProfile(QuickProfileKind.Fast32K); }
        catch (Exception ex) { ShowError("切换方案失败", ex); }
    }

    private void ProfileCardAgent128K_Click(object sender, RoutedEventArgs e)
    {
        try { ApplyQuickProfile(QuickProfileKind.Agent128K); }
        catch (Exception ex) { ShowError("切换方案失败", ex); }
    }

    private void ModelQuick32KButton_Click(object sender, RoutedEventArgs e) => ProfileCardFast32K_Click(sender, e);

    private void ModelQuick128KButton_Click(object sender, RoutedEventArgs e) => ProfileCardAgent128K_Click(sender, e);

    private void QuickApplyStartButton_Click(object sender, RoutedEventArgs e) => StartButton_Click(sender, e);

    private void ModelQuickStartButton_Click(object sender, RoutedEventArgs e) => StartButton_Click(sender, e);

    private void QuickFastStartToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _quickProfileUpdate || _engineUpdate || QuickFastStartToggle.Visibility != Visibility.Visible) return;
        var backend = SelectedEngineBackend();
        if (backend?.Descriptor.Id != "polystrata") return;
        var modelPath = EngineModelFor(backend);
        if (string.IsNullOrWhiteSpace(modelPath)) return;

        try
        {
            var highMemLut = QuickFastStartToggle.IsChecked == true;
            var current = _config.Engines.GetValueOrDefault("polystrata") ?? new EngineSettings { ModelPath = modelPath };
            var active = QuickProfileService.DetectActiveProfile(current, modelPath, backend);
            if (active is QuickProfileKind.Fast32K or QuickProfileKind.Agent128K)
            {
                ApplyQuickProfile(active, highMemoryLutOverride: highMemLut);
            }
            else
            {
                var updated = EngineModelConfiguration.SelectModel(current, modelPath, backend.Parameters);
                EngineModelConfiguration.SetParameter(updated, modelPath, "coldLut", highMemLut ? "1" : "0");
                _config.Engines["polystrata"] = updated;
                ConfigService.SaveEngineSettings(_config, "polystrata", updated);
                RebuildEngineParameters();
                RefreshQuickProfileUi();
            }
        }
        catch (Exception ex) { ShowError("切换冷专家优化失败", ex); }
    }
}
