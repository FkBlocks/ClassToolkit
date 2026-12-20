using ClassToolkit.Core.Services;
using Microsoft.Win32;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ClassToolkit.Settings;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly ConfigService _config = new();
    private JsonObject _settings = null!;

    private bool _initializing = true;

    /// <summary>用户自定义主题色（hex 或 null=跟随主题默认）。</summary>
    private string? _accentOverride;

    /// <summary>主题色色块（key = 颜色 hex，空串表示跟随主题）。</summary>
    private readonly Dictionary<string, (Border Ring, FrameworkElement Check)> _swatches = new();

    public MainWindow()
    {
        InitializeComponent();

        _swatches[""] = (SwatchAuto, CheckAuto);
        _swatches["#4A7CF7"] = (SwatchBlue, CheckBlue);
        _swatches["#E53E3E"] = (SwatchRed, CheckRed);
        _swatches["#38A169"] = (SwatchGreen, CheckGreen);
        _swatches["#805AD5"] = (SwatchPurple, CheckPurple);
        _swatches["#1D1D20"] = (SwatchBlack, CheckBlack);

        CategoryList.SelectionChanged += OnCategoryChanged;
        SldBallSize.ValueChanged += OnBallSizeChanged;
        CmbTheme.SelectionChanged += OnThemeChanged;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        Closed += OnClosed;

        UpdatePageVisibility("general");
        LoadSettings();
        _initializing = false;
    }

    // ═══════════════ 字典辅助：带默认值的类型读取 ═══════════════

    private static string GetStr(JsonObject obj, string key, string fallback = "") =>
        obj[key]?.GetValue<string>() ?? fallback;

    private static bool GetBool(JsonObject obj, string key, bool fallback = false) =>
        obj[key]?.GetValue<bool>() ?? fallback;

    private static int GetInt(JsonObject obj, string key, int fallback = 0) =>
        obj[key]?.GetValue<int>() ?? fallback;

    // ═══════════════ 配置读写 ═══════════════

    /// <summary>加载 config.json → JsonObject 字典 → 填入 UI 控件。</summary>
    private void LoadSettings()
    {
        _settings = _config.Load();

        // ── 通用 ──
        SetComboBoxByContent(CmbLanguage, GetStr(_settings, "Language", "简体中文"));
        TglAutoStart.IsChecked = GetBool(_settings, "AutoStart");
        SetComboBoxByContent(CmbCloseBehavior, GetStr(_settings, "CloseBehavior", "直接退出"));

        // ── 外观 ──
        SetComboBoxByContent(CmbTheme, GetStr(_settings, "Theme", "跟随系统"));
        SldBallSize.Value = GetInt(_settings, "BallSize", 60);
        TxtBallSizeValue.Text = $"{(int)SldBallSize.Value} px";

        string accent = GetStr(_settings, "AccentColor", "");
        _accentOverride = string.IsNullOrEmpty(accent) ? null : accent;

        NbxMenuFontSize.Value = GetInt(_settings, "MenuFontSize", 14);

        // ── 工具 ──
        TxtToolsJsonPath.Text = GetStr(_settings, "ToolsJsonPath", "data/tools.json");
        SetComboBoxByContent(CmbToolLaunchMode, GetStr(_settings, "ToolLaunchMode", "由 Windows 决定（推荐）"));
        TxtToolsDirectory.Text = GetStr(_settings, "ToolsDirectory", "Tools");

        // ── 主题应用（最后执行）──
        ApplyThemeWithOverrides();
    }

    /// <summary>把 UI 控件当前值写入 JsonObject 字典 → 持久化到 config.json。</summary>
    private void SaveSettings()
    {
        // ── 通用 ──
        _settings["Language"] = GetComboBoxContent(CmbLanguage);
        _settings["AutoStart"] = TglAutoStart.IsChecked ?? false;
        _settings["CloseBehavior"] = GetComboBoxContent(CmbCloseBehavior);

        // ── 外观 ──
        _settings["Theme"] = GetComboBoxContent(CmbTheme);
        _settings["BallSize"] = (int)SldBallSize.Value;
        _settings["AccentColor"] = _accentOverride;
        _settings["MenuFontSize"] = NbxMenuFontSize.Value is double size
            ? (int)Math.Clamp(Math.Round(size), 12, 20)
            : 14;

        // ── 工具 ──
        _settings["ToolsJsonPath"] = TxtToolsJsonPath.Text;
        _settings["ToolLaunchMode"] = GetComboBoxContent(CmbToolLaunchMode);
        _settings["ToolsDirectory"] = TxtToolsDirectory.Text;

        _config.Save(_settings);
    }

    // ═══════════════ 分类切换 ═══════════════

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryList.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            UpdatePageVisibility(tag);
        }
    }

    private void UpdatePageVisibility(string tag)
    {
        PageGeneral.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        PageTools.Visibility = tag == "tools" ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
    }

    // ═══════════════ 外观页交互 ═══════════════

    /// <summary>切换主题下拉框 → 即时预览，不持久化（保存仍由"应用"按钮负责）。</summary>
    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        ApplyThemeWithOverrides();
    }

    private void OnBallSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        TxtBallSizeValue.Text = $"{(int)e.NewValue} px";
    }

    private void OnSystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        if (GetComboBoxContent(CmbTheme) != "跟随系统") return;
        Dispatcher.BeginInvoke(new Action(ApplyThemeWithOverrides));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
    }

    private void AccentColor_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border border || border.Tag is not string tag)
            return;

        // Tag 为空串 = "跟随主题"（清除自定义主题色）
        _accentOverride = string.IsNullOrEmpty(tag) ? null : tag;
        ApplyThemeWithOverrides();
    }

    /// <summary>应用当前主题与自定义主题色（WPF UI 主题）。</summary>
    private void ApplyThemeWithOverrides()
    {
        UiTheme.Apply(GetComboBoxContent(CmbTheme), _accentOverride);
        UpdateAccentSwatches();
    }

    private void UpdateAccentSwatches()
    {
        Brush ring = Brushes.Transparent;
        try
        {
            if (FindResource("TextFillColorPrimaryBrush") is Brush brush)
                ring = brush;
        }
        catch
        {
            // 资源尚未初始化时忽略
        }

        string selected = _accentOverride ?? "";
        foreach (KeyValuePair<string, (Border Ring, FrameworkElement Check)> pair in _swatches)
        {
            bool isSelected = string.Equals(pair.Key, selected, StringComparison.OrdinalIgnoreCase);
            pair.Value.Ring.BorderBrush = isSelected ? ring : Brushes.Transparent;
            pair.Value.Check.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ═══════════════ ComboBox 辅助 ═══════════════

    private static void SetComboBoxByContent(ComboBox cmb, string content)
    {
        foreach (ComboBoxItem item in cmb.Items)
        {
            if (item.Content?.ToString() == content)
            {
                cmb.SelectedItem = item;
                return;
            }
        }
        cmb.SelectedIndex = 0;
    }

    private static string GetComboBoxContent(ComboBox cmb) =>
        cmb.SelectedItem is ComboBoxItem item ? item.Content?.ToString() ?? "" : "";

    // ═══════════════ 应用按钮 ═══════════════

    private async void ApplySettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveSettings();
            LoadSettings();
        }
        catch (Exception ex)
        {
            var box = new Wpf.Ui.Controls.MessageBox
            {
                Title = "错误",
                Content = $"保存失败: {ex.Message}",
                CloseButtonText = "确定"
            };
            await box.ShowDialogAsync();
            return;
        }

        SavedHintPanel.Visibility = Visibility.Visible;
        BtnApply.IsEnabled = false;
        await Task.Delay(2000);
        SavedHintPanel.Visibility = Visibility.Collapsed;
        BtnApply.IsEnabled = true;
    }
}
