using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using TeaTool.Client;

namespace TeaTool.Wpf;

public partial class MainWindow : Window
{
    private readonly CoreClient _client;
    private readonly ObservableCollection<PreviewRow> _rows = new();
    private readonly Dictionary<string, ProviderConfig> _providerConfigs = new();
    private readonly Dictionary<TextBlock, DateTime> _lastPop = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    private ConfigStore? _store;
    private string _configPath = "";
    private bool _syncingTheme;
    private bool _syncingAppearance;
    private AppConfig _config = new();
    private string _accent = "";
    private bool _solidBackground;
    private bool _motion = true;
    private IReadOnlyList<CoreProvider> _providers = Array.Empty<CoreProvider>();
    private CoreProvider? _currentProvider;
    private CoreScanResult? _scanResult;
    private CancellationTokenSource? _cts;
    private string? _lastOutput;
    private int _todo;
    private int _cached;
    private int _done;
    private int _fail;
    private bool _busy;
    private bool _dark = false;
    private int _viewIndex;

    public MainWindow()
    {
        InitializeComponent();
        _client = new CoreClient();
        _client.EventReceived += OnCoreEvent;
        PreviewGrid.ItemsSource = _rows;
        Loaded += Window_Loaded;
        Closing += Window_Closing;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        PlayEntrance();
        var root = Path.GetDirectoryName(_client.ScriptPath) ?? AppContext.BaseDirectory;
        _configPath = Path.Combine(root, "teatool_wpf.json");
        _store = new ConfigStore(_configPath);
        ConfigPathText.Text = _configPath;
        _config = _store.Load();
        _config.Providers ??= new Dictionary<string, ProviderConfig>();
        foreach (var item in _config.Providers)
        {
            _providerConfigs[item.Key] = item.Value;
        }

        _accent = _config.Accent ?? "";
        _solidBackground = _config.SolidBackground;
        _motion = _config.Motion;
        ApplyTheme(_config.DarkTheme, persist: false);
        ApplyFont(root);
        RestoreConfigToUi();
        await LoadProvidersAsync();

        if (!string.IsNullOrWhiteSpace(JarBox.Text) && File.Exists(JarBox.Text))
        {
            await ScanJarAsync(JarBox.Text.Trim());
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveConfig();
        if (_busy || _client.IsRunning)
        {
            try
            {
                _client.CancelAsync().Wait(2500);
            }
            catch (Exception)
            {
                // 忽略
            }
        }
    }

    // ---------------------------------------------------------------- 主题 / 字体

    private void ApplyTheme(bool dark, bool persist = true)
    {
        _dark = dark;
        var theme = dark ? "Dark" : "Light";
        var source = new Uri($"pack://application:,,,/Themes/{theme}.xaml", UriKind.Absolute);
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        if (dictionaries.Count == 0)
        {
            dictionaries.Add(new ResourceDictionary { Source = source });
        }
        else
        {
            dictionaries[0] = new ResourceDictionary { Source = source };
        }
        ThemeLabel.Text = dark ? "浅色" : "深色";
        _syncingTheme = true;
        DarkThemeRadio.IsChecked = dark;
        LightThemeRadio.IsChecked = !dark;
        _syncingTheme = false;
        ApplyAccent(_accent);
        ApplyBackground(_solidBackground);
        if (persist)
        {
            _config.DarkTheme = dark;
        }
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingTheme || !IsLoaded)
        {
            return;
        }
        ApplyTheme(DarkThemeRadio.IsChecked == true);
        SaveConfig();
    }

    private void ApplyAccent(string hex)
    {
        var resources = Application.Current.Resources;
        if (string.IsNullOrWhiteSpace(hex))
        {
            resources.Remove("AccentBrush");
            resources.Remove("AccentHoverBrush");
            resources.Remove("AccentSoftBrush");
            resources.Remove("HeaderBrush");
            resources.Remove("HeaderHoverBrush");
            resources.Remove("HeaderSelectedBrush");
            return;
        }
        try
        {
            var baseColor = (Color)ColorConverter.ConvertFromString(hex)!;
            resources["AccentBrush"] = CreateBrush(baseColor);
            resources["AccentHoverBrush"] = CreateBrush(Shade(baseColor, -0.14));
            resources["AccentSoftBrush"] = CreateBrush(_dark
                ? Blend(baseColor, (Color)ColorConverter.ConvertFromString("#1A2434")!, 0.82)
                : Shade(baseColor, 0.88));
            resources["HeaderBrush"] = CreateBrush(baseColor);
            resources["HeaderHoverBrush"] = CreateBrush(Shade(baseColor, 0.10));
            resources["HeaderSelectedBrush"] = CreateBrush(Shade(baseColor, 0.18));
        }
        catch (Exception)
        {
            // 配置中的颜色无效时保持主题默认
        }
    }

    private void ApplyBackground(bool solid)
    {
        var resources = Application.Current.Resources;
        if (!solid)
        {
            resources.Remove("ContentBackgroundBrush");
            return;
        }
        var color = (Color)ColorConverter.ConvertFromString(_dark ? "#0C1726" : "#EEF6FF")!;
        resources["ContentBackgroundBrush"] = CreateBrush(color);
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        return Color.FromRgb(
            (byte)(from.R + (to.R - from.R) * amount),
            (byte)(from.G + (to.G - from.G) * amount),
            (byte)(from.B + (to.B - from.B) * amount));
    }

    private static Color Shade(Color color, double amount)
    {
        if (amount >= 0)
        {
            return Color.FromRgb(
                (byte)(color.R + (255 - color.R) * amount),
                (byte)(color.G + (255 - color.G) * amount),
                (byte)(color.B + (255 - color.B) * amount));
        }
        var factor = 1 + amount;
        return Color.FromRgb(
            (byte)(color.R * factor),
            (byte)(color.G * factor),
            (byte)(color.B * factor));
    }

    private void AccentRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingAppearance || !IsLoaded)
        {
            return;
        }
        _accent = (sender as RadioButton)?.Tag as string ?? "";
        ApplyAccent(_accent);
        SaveConfig();
    }

    private void BackgroundRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingAppearance || !IsLoaded)
        {
            return;
        }
        _solidBackground = SolidBgRadio.IsChecked == true;
        ApplyBackground(_solidBackground);
        SaveConfig();
    }

    private void MotionBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingAppearance || !IsLoaded)
        {
            return;
        }
        _motion = MotionBox.IsChecked == true;
        SaveConfig();
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_configPath))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + _configPath + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开目录：\n" + ex.Message, "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        LogBox.Document.Blocks.Clear();
    }

    private void ShowView(string view)
    {
        var index = view == "settings" ? 1 : view == "log" ? 2 : 0;
        var target = index == 1 ? SettingsView : index == 2 ? LogView : MainView;
        MainView.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        LogView.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        var selected = index == 1 ? NavSettingsButton
            : index == 2 ? NavLogButton
            : NavHomeButton;
        foreach (var button in new[] { NavHomeButton, NavSettingsButton, NavLogButton })
        {
            button.Style = (Style)FindResource(
                button == selected ? "HeaderNavSelectedButton" : "HeaderNavButton");
        }
        if (index != _viewIndex)
        {
            AnimateViewIn(target, index > _viewIndex ? 1 : -1);
            _viewIndex = index;
        }
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_dark);
        SaveConfig();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void NavHome_Click(object sender, RoutedEventArgs e)
    {
        ShowView("main");
        LeftScroll.ScrollToTop();
    }

    private void NavSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowView("settings");
    }

    private void NavLog_Click(object sender, RoutedEventArgs e)
    {
        ShowView("log");
        LogBox.ScrollToEnd();
    }

    private void NavAbout_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "TeaTool · Minecraft 模组汉化器\n\n"
            + ".NET 8 / WPF 前端，通过 JSON Lines 协议调用 Python 核心。\n"
            + "支持 LLM、免费接口与百度 / 有道 / 腾讯云翻译。",
            "关于 TeaTool", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ApplyFont(string root)
    {
        var fontFile = Path.Combine(root, "fonts", "OPPO Sans 4.0.ttf");
        if (!File.Exists(fontFile))
        {
            return;
        }
        try
        {
            FontFamily = new FontFamily(new Uri(fontFile), "./#OPPO Sans 4.0");
        }
        catch (Exception)
        {
            // 字体加载失败时使用系统字体
        }
    }

    // ---------------------------------------------------------------- 配置

    private void RestoreConfigToUi()
    {
        JarBox.Text = _config.Jar ?? "";
        OutDirBox.Text = _config.OutputDir ?? "";
        GlossaryBox.Text = _config.Glossary ?? "";
        BatchBox.Text = (_config.Batch > 0 ? _config.Batch : 100).ToString();
        WorkersBox.Text = (_config.Workers > 0 ? _config.Workers : 1).ToString();
        RememberBox.IsChecked = _config.Remember;
        DictBox.IsChecked = _config.UseDict;
        ResumeBox.IsChecked = _config.Resume;
        CustomUrlBox.Text = _config.FreeUrl ?? "";
        CustomFieldBox.Text = string.IsNullOrWhiteSpace(_config.FreeField) ? "translation" : _config.FreeField;

        _syncingAppearance = true;
        foreach (var radio in AccentPanel.Children.OfType<RadioButton>())
        {
            radio.IsChecked = string.Equals((string?)radio.Tag ?? "", _accent,
                StringComparison.OrdinalIgnoreCase);
        }
        GradientBgRadio.IsChecked = !_solidBackground;
        SolidBgRadio.IsChecked = _solidBackground;
        MotionBox.IsChecked = _motion;
        _syncingAppearance = false;
    }

    private void SaveConfig()
    {
        if (_store is null)
        {
            return;
        }
        StashProviderFields(_currentProvider);
        var remember = RememberBox.IsChecked == true;
        var providers = new Dictionary<string, ProviderConfig>();
        foreach (var item in _providerConfigs)
        {
            providers[item.Key] = new ProviderConfig
            {
                Key = remember ? item.Value.Key : "",
                Base = item.Value.Base,
                Model = item.Value.Model,
            };
        }
        _config.Provider = _currentProvider?.Name ?? _config.Provider;
        _config.Providers = providers;
        _config.Jar = JarBox.Text.Trim();
        _config.OutputDir = OutDirBox.Text.Trim();
        _config.Glossary = GlossaryBox.Text.Trim();
        _config.Batch = ParseInt(BatchBox.Text, 100, 1, 500);
        _config.Workers = ParseInt(WorkersBox.Text, 1, 1, 8);
        _config.Remember = remember;
        _config.UseDict = DictBox.IsChecked == true;
        _config.Resume = ResumeBox.IsChecked == true;
        _config.DarkTheme = _dark;
        _config.Accent = _accent;
        _config.SolidBackground = _solidBackground;
        _config.Motion = _motion;
        _config.FreeUrl = CustomUrlBox.Text.Trim();
        _config.FreeField = CustomFieldBox.Text.Trim();
        _store.Save(_config);
    }

    private void StashProviderFields(CoreProvider? provider)
    {
        if (provider is null)
        {
            return;
        }
        _providerConfigs[provider.Name] = new ProviderConfig
        {
            Key = provider.Free ? "" : KeyBox.Password.Trim(),
            Base = BaseBox.Text.Trim(),
            Model = ModelBox.Text.Trim(),
        };
    }

    private ProviderConfig GetProviderConfig(string name)
    {
        if (_providerConfigs.TryGetValue(name, out var config))
        {
            return config;
        }
        config = new ProviderConfig();
        _providerConfigs[name] = config;
        return config;
    }

    // ---------------------------------------------------------------- 服务商

    private async Task LoadProvidersAsync()
    {
        try
        {
            _providers = await _client.GetProvidersAsync();
        }
        catch (Exception ex)
        {
            AppendLog("err", "读取服务商列表失败，使用内置默认值：" + ex.Message);
            _providers = new[]
            {
                new CoreProvider("DeepSeek", "https://api.deepseek.com",
                    new[] { "deepseek-chat", "deepseek-reasoner" }, false, "", "", "DEEPSEEK_API_KEY"),
                new CoreProvider("免费接口", "",
                    new[] { "自动（全部引擎）", "MyMemory", "Google", "Lingva", "SimplyTranslate", "自定义接口" },
                    true, "", "", ""),
            };
        }

        ProviderBox.ItemsSource = _providers;
        var selected = _providers.FirstOrDefault(p => p.Name == _config.Provider) ?? _providers.FirstOrDefault();
        if (selected is not null)
        {
            ProviderBox.SelectedItem = selected;
        }
    }

    private void ProviderBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ProviderBox.SelectedItem is not CoreProvider provider)
        {
            return;
        }
        StashProviderFields(_currentProvider);
        _currentProvider = provider;
        ApplyProvider(provider);
    }

    private void ApplyProvider(CoreProvider provider)
    {
        KeyPanel.Visibility = provider.Free ? Visibility.Collapsed : Visibility.Visible;
        KeyColumn.Width = provider.Free ? new GridLength(0) : new GridLength(210);
        BasePanel.Visibility = provider.Free || !string.IsNullOrEmpty(provider.CustomApi)
            ? Visibility.Collapsed
            : Visibility.Visible;

        var saved = GetProviderConfig(provider.Name);
        KeyBox.Password = saved.Key;
        BaseBox.Text = string.IsNullOrWhiteSpace(saved.Base) ? provider.Base : saved.Base;
        ModelBox.ItemsSource = provider.Models;
        ModelBox.Text = string.IsNullOrWhiteSpace(saved.Model)
            ? provider.Models.FirstOrDefault() ?? ""
            : saved.Model;

        var hints = new List<string>();
        if (!string.IsNullOrWhiteSpace(provider.KeyHint))
        {
            hints.Add(provider.KeyHint);
        }
        if (!string.IsNullOrWhiteSpace(provider.Env))
        {
            hints.Add("可用环境变量：" + provider.Env);
        }
        if (provider.Free)
        {
            hints.Add("免费接口无需 Key，额度耗尽时会自动切换引擎。");
        }
        KeyHintText.Text = string.Join("　", hints);
        UpdateCustomVisibility();
    }

    private void ModelBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateCustomVisibility();
    }

    private void UpdateCustomVisibility()
    {
        var visible = _currentProvider?.Free == true
            && (ModelBox.Text ?? "").Contains("自定义", StringComparison.Ordinal);
        CustomPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- 文件选择

    private async void BrowseJarButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要汉化的 jar",
            Filter = "Jar / Zip|*.jar;*.zip|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) == true)
        {
            JarBox.Text = dialog.FileName;
            OutDirBox.Text = Path.GetDirectoryName(dialog.FileName) ?? "";
            await ScanJarAsync(dialog.FileName);
        }
    }

    private void BrowseOutButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择输出目录" };
        if (dialog.ShowDialog(this) == true)
        {
            OutDirBox.Text = dialog.FolderName;
        }
    }

    private void BrowseGlossaryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择术语表（每行 英文=中文）",
            Filter = "文本文件|*.txt;*.csv|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) == true)
        {
            GlossaryBox.Text = dialog.FileName;
        }
    }

    // ---------------------------------------------------------------- 扫描

    private async Task ScanJarAsync(string jar)
    {
        await _scanLock.WaitAsync();
        try
        {
            LanguageList.ItemsSource = null;
            _scanResult = null;
            SetStatus("正在扫描语言文件…");
            var result = await _client.ScanAsync(jar);
            if (JarBox.Text.Trim() != jar)
            {
                return; // 扫描期间切换了 jar，丢弃旧结果
            }
            _scanResult = result;
            LanguageList.ItemsSource = result.Entries;
            foreach (var entry in result.Entries.Where(item => item.English))
            {
                LanguageList.SelectedItems.Add(entry);
            }
            var extra = result.NestedCount > 0 ? $"，含 {result.NestedCount} 个嵌套 jar" : "";
            AppendLog("info", $"扫描到 {result.Entries.Count} 个语言文件{extra}，已默认选中英文文件。");
            SetStatus(result.Entries.Count == 0
                ? "未找到语言文件"
                : $"已扫描：{result.Entries.Count} 个语言文件");
        }
        catch (Exception ex)
        {
            AppendLog("err", "扫描失败：" + ex.Message);
            SetStatus("扫描失败");
            MessageBox.Show(this, "无法扫描 jar：\n" + ex.Message, "扫描失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    // ---------------------------------------------------------------- 运行

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }
        var jar = JarBox.Text.Trim();
        if (!File.Exists(jar))
        {
            MessageBox.Show(this, "请先选择存在的 jar 文件。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var entries = LanguageList.SelectedItems.Cast<CoreScanEntry>().Select(item => item.Path).ToList();
        if (entries.Count == 0)
        {
            MessageBox.Show(this, "请至少选择一个语言文件。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var provider = _currentProvider ?? _providers.FirstOrDefault();
        if (provider is null)
        {
            MessageBox.Show(this, "服务商列表尚未加载完成，请稍后重试。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var model = ModelBox.Text.Trim();
        if (string.IsNullOrEmpty(model))
        {
            model = provider.Models.FirstOrDefault() ?? "";
        }
        var key = provider.Free ? "" : KeyBox.Password.Trim();
        var baseUrl = provider.Free ? "" : BaseBox.Text.Trim();
        if (!provider.Free && string.IsNullOrWhiteSpace(key) && string.IsNullOrEmpty(provider.Env))
        {
            MessageBox.Show(this, "请在顶部「设置」中填写 " + provider.Name + " 的 API Key。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (provider.Free && model.Contains("自定义", StringComparison.Ordinal)
            && (!CustomUrlBox.Text.Contains("{text}") || string.IsNullOrWhiteSpace(CustomFieldBox.Text)))
        {
            MessageBox.Show(this, "请在顶部「设置」中完善自定义接口：URL 需包含 {text}，并填写响应字段。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var removeSignature = false;
        if (_scanResult?.Signed == true)
        {
            var choice = MessageBox.Show(this,
                "检测到 META-INF 下的签名文件。\n修改后签名会失效，是否删除这些文件？",
                "签名文件", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.Yes)
            {
                return;
            }
            removeSignature = true;
        }

        var outdir = OutDirBox.Text.Trim();
        if (string.IsNullOrEmpty(outdir))
        {
            outdir = Path.GetDirectoryName(jar) ?? "";
        }
        try
        {
            Directory.CreateDirectory(outdir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法创建输出目录：\n" + ex.Message, "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        SaveConfig();

        var config = new CoreConfig
        {
            JarPath = jar,
            Entries = entries,
            Provider = provider.Name,
            Key = key,
            BaseUrl = baseUrl,
            Model = model,
            Batch = ParseInt(BatchBox.Text, 100, 1, 500),
            GlossaryPath = GlossaryBox.Text.Trim(),
            OutputDir = outdir,
            RemoveSignature = removeSignature,
            UseDict = DictBox.IsChecked == true,
            CustomUrl = provider.Free ? CustomUrlBox.Text.Trim() : "",
            CustomField = string.IsNullOrWhiteSpace(CustomFieldBox.Text) ? "translation" : CustomFieldBox.Text.Trim(),
            Resume = ResumeBox.IsChecked == true,
            Workers = ParseInt(WorkersBox.Text, 1, 1, 8),
        };

        ResetRunUi();
        AppendLog("info", "=" + new string('=', 60));
        AppendLog("info", "开始处理：" + jar);
        AppendLog("info", "服务商：" + provider.Name + "　模型：" + model);
        AppendLog("info", "选中语言文件：" + string.Join(", ", entries));

        _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            var exitCode = await _client.RunAsync(config, _cts.Token);
            if (exitCode != 0)
            {
                AppendLog("err", "核心退出码：" + exitCode);
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("warn", "任务已取消（已完成的译文已写入缓存，下次可继续）。");
        }
        catch (Exception ex)
        {
            AppendLog("err", "运行失败：" + ex.Message);
            SetStatus("运行失败");
        }
        finally
        {
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        SetStatus("正在取消…");
        _cts?.Cancel();
    }

    private void OpenOutputButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutput) || !File.Exists(_lastOutput))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + _lastOutput + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开目录：\n" + ex.Message, "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------------------------------------------------------------- 核心事件

    private void OnCoreEvent(CoreEvent coreEvent)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }
        Dispatcher.BeginInvoke(new Action(() => HandleCoreEvent(coreEvent)));
    }

    private void HandleCoreEvent(CoreEvent coreEvent)
    {
        switch (coreEvent.Type)
        {
            case "hello":
                AppendLog("info", $"Python 核心已连接（协议 v{coreEvent.Protocol}，版本 {coreEvent.Version}）。");
                break;
            case "log":
                AppendLog(coreEvent.Level ?? "info", coreEvent.Message ?? "");
                break;
            case "status":
                SetStatus(coreEvent.Message ?? "");
                break;
            case "stats":
                if (coreEvent.Todo.HasValue && coreEvent.Todo.Value != _todo)
                {
                    _todo = coreEvent.Todo.Value;
                    TodoText.Text = _todo.ToString();
                    PopNumber(TodoText);
                }
                if (coreEvent.Cached.HasValue && coreEvent.Cached.Value != _cached)
                {
                    _cached = coreEvent.Cached.Value;
                    CachedText.Text = _cached.ToString();
                    PopNumber(CachedText);
                }
                if (coreEvent.Done.HasValue && coreEvent.Done.Value != _done)
                {
                    _done = coreEvent.Done.Value;
                    DoneText.Text = _done.ToString();
                    PopNumber(DoneText);
                }
                if (coreEvent.Fail.HasValue && coreEvent.Fail.Value != _fail)
                {
                    _fail = coreEvent.Fail.Value;
                    FailText.Text = _fail.ToString();
                    PopNumber(FailText);
                }
                break;
            case "progress":
                var total = coreEvent.Total ?? 0;
                var done = coreEvent.Done ?? 0;
                Progress.Maximum = Math.Max(total, 1);
                AnimateProgress(done);
                ProgressText.Text = total > 0
                    ? $"{done} / {total}　({done * 100 / total}%)"
                    : $"{done} / ?";
                break;
            case "row":
                if (_rows.Count < 2000)
                {
                    _rows.Add(new PreviewRow(
                        coreEvent.File ?? "",
                        coreEvent.Key ?? "",
                        coreEvent.Source ?? "",
                        coreEvent.Destination ?? "",
                        coreEvent.Flag ?? "ok"));
                }
                break;
            case "outpath":
                _lastOutput = coreEvent.Path;
                OpenOutputButton.IsEnabled = !string.IsNullOrWhiteSpace(_lastOutput);
                break;
            case "stderr":
                AppendLog("err", coreEvent.Message ?? "");
                break;
        }
    }

    // ---------------------------------------------------------------- 界面辅助

    private void PlayEntrance()
    {
        if (!_motion)
        {
            RootSlide.Y = 0;
            RootLayer.Opacity = 1;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
        RootLayer.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    private void AnimateViewIn(FrameworkElement view, int direction)
    {
        if (view.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            view.RenderTransform = transform;
        }
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        view.BeginAnimation(OpacityProperty, null);
        if (!_motion)
        {
            transform.X = 0;
            view.Opacity = 1;
            return;
        }
        transform.X = 22 * direction;
        view.Opacity = 0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        transform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        view.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    private void AnimateProgress(double value)
    {
        if (!_motion)
        {
            Progress.BeginAnimation(ProgressBar.ValueProperty, null);
            Progress.Value = value;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Progress.BeginAnimation(ProgressBar.ValueProperty,
            new DoubleAnimation(value, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    private void PopNumber(TextBlock block)
    {
        if (!_motion)
        {
            return;
        }
        var now = DateTime.UtcNow;
        if (_lastPop.TryGetValue(block, out var last) && (now - last).TotalMilliseconds < 100)
        {
            return;
        }
        _lastPop[block] = now;

        if (block.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            block.RenderTransform = scale;
            block.RenderTransformOrigin = new Point(0.5, 1);
        }
        var animation = new DoubleAnimation(1.16, 1, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        StartButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        BrowseJarButton.IsEnabled = !busy;
        ProviderBox.IsEnabled = !busy;
        BatchBox.IsEnabled = !busy;
        WorkersBox.IsEnabled = !busy;
        DictBox.IsEnabled = !busy;
        ResumeBox.IsEnabled = !busy;
    }

    private void ResetRunUi()
    {
        _rows.Clear();
        _todo = _cached = _done = _fail = 0;
        TodoText.Text = "0";
        CachedText.Text = "0";
        DoneText.Text = "0";
        FailText.Text = "0";
        Progress.BeginAnimation(ProgressBar.ValueProperty, null);
        Progress.Maximum = 1;
        Progress.Value = 0;
        ProgressText.Text = "0 / 0";
        StatusText.Text = "准备中…";
        _lastOutput = null;
        OpenOutputButton.IsEnabled = false;
        LogBox.Document.Blocks.Clear();
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
    }

    private void AppendLog(string level, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }
        var brushKey = level switch
        {
            "ok" => "LogOkBrush",
            "warn" => "LogWarnBrush",
            "err" => "LogErrBrush",
            _ => "LogInfoBrush",
        };
        var paragraph = new Paragraph(new Run(message))
        {
            Margin = new Thickness(0, 1, 0, 1),
            Foreground = (Brush)FindResource(brushKey),
        };
        var document = LogBox.Document;
        document.Blocks.Add(paragraph);
        while (document.Blocks.Count > 3000 && document.Blocks.FirstBlock is { } first)
        {
            document.Blocks.Remove(first);
        }
        LogBox.ScrollToEnd();
    }

    private static int ParseInt(string text, int fallback, int min, int max)
    {
        return int.TryParse(text.Trim(), out var value)
            ? Math.Clamp(value, min, max)
            : fallback;
    }
}
