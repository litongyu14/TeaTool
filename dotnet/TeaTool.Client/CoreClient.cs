using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TeaTool.Client;

/// <summary>扫描结果中的单个语言文件。</summary>
public sealed record CoreScanEntry(string Path, string ModId, bool Nested, bool English);

/// <summary>`--scan` 的扫描结果。</summary>
public sealed record CoreScanResult(IReadOnlyList<CoreScanEntry> Entries, bool Signed, int NestedCount)
{
    internal static CoreScanResult FromJson(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var entries = new List<CoreScanEntry>();
        if (root.TryGetProperty("entries", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                entries.Add(new CoreScanEntry(
                    item.TryGetProperty("path", out var path) ? path.GetString() ?? "" : "",
                    item.TryGetProperty("modid", out var modId) ? modId.GetString() ?? "" : "",
                    item.TryGetProperty("nested", out var nested) && nested.ValueKind == JsonValueKind.True,
                    item.TryGetProperty("english", out var english) && english.ValueKind == JsonValueKind.True));
            }
        }
        var signed = root.TryGetProperty("signed", out var flag) && flag.ValueKind == JsonValueKind.True;
        var nestedCount = root.TryGetProperty("nestedCount", out var count) && count.TryGetInt32(out var value)
            ? value
            : 0;
        return new CoreScanResult(entries, signed, nestedCount);
    }
}

/// <summary>核心支持的服务商及其默认配置。</summary>
public sealed record CoreProvider(
    string Name,
    string Base,
    IReadOnlyList<string> Models,
    bool Free,
    string CustomApi,
    string KeyHint,
    string Env)
{
    internal static CoreProvider FromJson(JsonElement item)
    {
        var models = new List<string>();
        if (item.TryGetProperty("models", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in items.EnumerateArray())
            {
                var value = model.GetString();
                if (!string.IsNullOrEmpty(value))
                {
                    models.Add(value);
                }
            }
        }
        string GetString(string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        return new CoreProvider(
            GetString("name"),
            GetString("base"),
            models,
            item.TryGetProperty("free", out var free) && free.ValueKind == JsonValueKind.True,
            GetString("customApi"),
            GetString("keyHint"),
            GetString("env"));
    }
}

/// <summary>启动 Python 核心所需的配置，字段与 CLI 配置键一一对应。</summary>
public sealed class CoreConfig
{
    /// <summary>待汉化的模组 jar 路径。</summary>
    public required string JarPath { get; init; }

    /// <summary>要处理的语言文件（jar 内虚拟路径）；为空时核心自动扫描英文文件。</summary>
    public IReadOnlyList<string> Entries { get; init; } = Array.Empty<string>();

    public string Provider { get; init; } = "DeepSeek";
    public string Key { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public string Model { get; init; } = "";
    public int Batch { get; init; } = 100;
    public string GlossaryPath { get; init; } = "";

    /// <summary>输出目录；为空时使用 jar 所在目录。</summary>
    public string? OutputDir { get; init; }

    public bool RemoveSignature { get; init; }
    public bool UseDict { get; init; } = true;
    public string CustomUrl { get; init; } = "";
    public string CustomField { get; init; } = "translation";
    public bool Resume { get; init; } = true;
    public int Workers { get; init; } = 1;
}

/// <summary>
/// 启动 `teatool.py --cli --json` 子进程，并把 JSON Lines 事件转发给上层。
/// WPF 前端在事件回调里通过 Dispatcher 切回 UI 线程更新界面。
/// </summary>
public sealed class CoreClient : IAsyncDisposable
{
    private readonly string _python;
    private readonly string _script;
    private Process? _process;

    public event Action<CoreEvent>? EventReceived;

    public CoreClient(string? pythonExecutable = null, string? scriptPath = null)
    {
        _python = string.IsNullOrWhiteSpace(pythonExecutable) ? FindPython() : pythonExecutable;
        _script = string.IsNullOrWhiteSpace(scriptPath) ? FindScript() : scriptPath;
    }

    public bool IsRunning
    {
        get
        {
            var process = _process;
            if (process is null)
            {
                return false;
            }
            try
            {
                return !process.HasExited;
            }
            catch (InvalidOperationException)
            {
                // 包含已释放 / 未启动等情况
                return false;
            }
        }
    }

    public string ScriptPath => _script;

    /// <summary>运行一次汉化任务，返回 Python 进程退出码（0 成功，130 已取消）。</summary>
    public async Task<int> RunAsync(CoreConfig config, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            throw new InvalidOperationException("Python 核心已在运行。");
        }

        var process = new Process { StartInfo = BuildStartInfo() };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("无法启动 Python 核心：" + _script);
            }
        }
        catch (Exception)
        {
            process.Dispose();
            throw;
        }
        _process = process;

        try
        {
            WriteConfig(process.StandardInput, config);
            var outputTask = PumpAsync(process.StandardOutput, cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await CancelAsync().ConfigureAwait(false);
                throw;
            }

            await outputTask.ConfigureAwait(false);
            var stderr = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
            {
                EventReceived?.Invoke(new CoreEvent { Type = "stderr", Message = stderr.Trim() });
            }
            return process.ExitCode;
        }
        finally
        {
            process.Dispose();
            _process = null;
        }
    }

    /// <summary>执行一次「启动即返回」的核心命令（扫描 / 服务商列表），返回目标事件行。</summary>
    private async Task<string> RunOneShotAsync(bool scan, bool providers,
        IEnumerable<string> configLines, string expectType,
        CancellationToken cancellationToken)
    {
        if (IsRunning)
        {
            throw new InvalidOperationException("Python 核心已在运行。");
        }

        var process = new Process { StartInfo = BuildStartInfo(scan, providers) };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("无法启动 Python 核心：" + _script);
            }
        }
        catch (Exception)
        {
            process.Dispose();
            throw;
        }
        _process = process;

        try
        {
            foreach (var line in configLines)
            {
                await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
            }
            await process.StandardInput.WriteLineAsync("end=1").ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
            process.StandardInput.Close();

            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            string? found = null;
            string? output;
            while ((output = await process.StandardOutput.ReadLineAsync(cancellationToken)
                       .ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(output))
                {
                    continue;
                }
                CoreEvent coreEvent;
                try
                {
                    coreEvent = CoreEvent.Parse(output);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (coreEvent.Type == "fail")
                {
                    throw new InvalidOperationException(coreEvent.Message ?? "核心返回失败");
                }
                if (coreEvent.Type == expectType)
                {
                    found = output;
                }
                EventReceived?.Invoke(coreEvent);
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await errorTask.ConfigureAwait(false);
            if (found is null)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr) ? "未获取到核心返回结果" : stderr.Trim());
            }
            return found;
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 忽略
                }
            }
            process.Dispose();
            _process = null;
        }
    }

    /// <summary>只扫描 jar 中的语言文件，不执行翻译。</summary>
    public async Task<CoreScanResult> ScanAsync(string jarPath, CancellationToken cancellationToken = default)
    {
        var line = await RunOneShotAsync(
            scan: true,
            providers: false,
            new[] { "jar=" + Uri.EscapeDataString(jarPath) },
            "scan",
            cancellationToken).ConfigureAwait(false);
        return CoreScanResult.FromJson(line);
    }

    /// <summary>获取核心支持的服务商列表（名称、默认地址、模型、Key 提示）。</summary>
    public async Task<IReadOnlyList<CoreProvider>> GetProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        var line = await RunOneShotAsync(
            scan: false,
            providers: true,
            Array.Empty<string>(),
            "providers",
            cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(line);
        var providers = new List<CoreProvider>();
        if (document.RootElement.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                providers.Add(CoreProvider.FromJson(item));
            }
        }
        return providers;
    }

    /// <summary>请求取消：先关闭 stdin 让核心收尾，超时后结束整个进程树。</summary>
    public async Task CancelAsync()
    {
        var process = _process;
        if (process is null)
        {
            return;
        }
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception)
        {
            // 进程可能已退出
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // 忽略
            }
        }
        catch (ObjectDisposedException)
        {
            // 进程已由 RunAsync 收尾
        }
        catch (InvalidOperationException)
        {
            // 进程已退出
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAsync().ConfigureAwait(false);
        _process?.Dispose();
        _process = null;
    }

    private ProcessStartInfo BuildStartInfo(bool scan = false, bool providers = false)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _python,
            WorkingDirectory = Path.GetDirectoryName(_script) ?? Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        startInfo.ArgumentList.Add(_script);
        startInfo.ArgumentList.Add("--cli");
        startInfo.ArgumentList.Add("--json");
        if (scan)
        {
            startInfo.ArgumentList.Add("--scan");
        }
        if (providers)
        {
            startInfo.ArgumentList.Add("--providers");
        }
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        return startInfo;
    }

    private static void WriteConfig(StreamWriter writer, CoreConfig config)
    {
        foreach (var entry in config.Entries)
        {
            writer.WriteLine("entry=" + Uri.EscapeDataString(entry));
        }
        writer.WriteLine("jar=" + Uri.EscapeDataString(config.JarPath));
        writer.WriteLine("provider=" + Uri.EscapeDataString(config.Provider));
        writer.WriteLine("key=" + Uri.EscapeDataString(config.Key));
        writer.WriteLine("base=" + Uri.EscapeDataString(config.BaseUrl));
        writer.WriteLine("model=" + Uri.EscapeDataString(config.Model));
        writer.WriteLine("batch=" + config.Batch.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine("glossary=" + Uri.EscapeDataString(config.GlossaryPath));
        writer.WriteLine("outdir=" + Uri.EscapeDataString(
            config.OutputDir ?? Path.GetDirectoryName(config.JarPath) ?? Environment.CurrentDirectory));
        writer.WriteLine("remove_sig=" + (config.RemoveSignature ? "1" : "0"));
        writer.WriteLine("use_dict=" + (config.UseDict ? "1" : "0"));
        writer.WriteLine("custom_url=" + Uri.EscapeDataString(config.CustomUrl));
        writer.WriteLine("custom_field=" + Uri.EscapeDataString(
            string.IsNullOrWhiteSpace(config.CustomField) ? "translation" : config.CustomField));
        writer.WriteLine("resume=" + (config.Resume ? "1" : "0"));
        writer.WriteLine("workers=" + config.Workers.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine("end=1");
        writer.Flush();
    }

    private async Task PumpAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                CoreEvent coreEvent;
                try
                {
                    coreEvent = CoreEvent.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }
                EventReceived?.Invoke(coreEvent);
            }
        }
        catch (OperationCanceledException)
        {
            // 取消时流会被关闭
        }
        catch (IOException)
        {
            // 进程结束
        }
        catch (ObjectDisposedException)
        {
            // 进程结束
        }
    }

    /// <summary>在 exe 目录及上层目录中查找 teatool.py（发布包中位于 WPF 程序同目录或上一级）。</summary>
    public static string FindScript()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        var local = Path.Combine(directory.FullName, "teatool.py");
        if (File.Exists(local))
        {
            return local;
        }
        for (var i = 0; i < 8 && directory is not null; i++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "teatool.py");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return local;
    }

    /// <summary>依次探测 python / py -3 / python3，返回可用的命令名。</summary>
    public static string FindPython()
    {
        foreach (var candidate in new[] { "python", "py", "python3" })
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = candidate,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                if (candidate == "py")
                {
                    startInfo.ArgumentList.Add("-3");
                }
                startInfo.ArgumentList.Add("--version");
                using var process = Process.Start(startInfo);
                if (process is not null && process.WaitForExit(3000) && process.ExitCode == 0)
                {
                    return candidate;
                }
            }
            catch (Exception)
            {
                // 尝试下一个命令
            }
        }
        return "python";
    }
}
