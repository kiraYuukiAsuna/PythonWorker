using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PythonWorkerManager;

/// <summary>管理一个本机 Python 子进程及其 HTTP/JSON 会话。</summary>
public class PythonWorker : IDisposable
{
    private readonly Lock _sync = new();
    private readonly HttpClientHandler _handler = new() { UseProxy = false, AllowAutoRedirect = false };
    private readonly HttpClient _httpClient;
    private readonly string _pythonScriptPath;
    private readonly string _pythonExecutable;
    private readonly PythonResolutionEnvironment? _resolutionEnvironment;
    private readonly List<string> _additionalArgs = [];
    private readonly Dictionary<string, object> _globalVariables = [];
    private Process? _process;
    private CancellationTokenSource? _startup;
    private int _port;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    internal bool HttpClientUseProxy => _handler.UseProxy;
    internal bool IsDisposed { get { lock (_sync) return _disposed; } }

    public string WorkerName { get; }

    /// <summary>初始化完成后才公布端口。未就绪或进程已退出时返回 0。</summary>
    public int Port
    {
        get
        {
            lock (_sync)
                return _process is { HasExited: false } ? _port : 0;
        }
    }

    public bool IsHealthy => Port != 0;

    public bool IsProcessAlive()
    {
        lock (_sync)
            return _process is { HasExited: false };
    }

    public PythonWorker(string pythonScriptPath, string pythonExecutable = "python", string workerName = "")
        : this(pythonScriptPath, pythonExecutable, workerName, null)
    {
    }

    internal PythonWorker(string pythonScriptPath, string pythonExecutable, string workerName,
        PythonResolutionEnvironment? resolutionEnvironment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pythonScriptPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(pythonExecutable);
        _pythonScriptPath = pythonScriptPath;
        WorkerName = workerName == "" ? Path.GetFileNameWithoutExtension(pythonScriptPath) : workerName;
        _pythonExecutable = pythonExecutable;
        _resolutionEnvironment = resolutionEnvironment;
        _httpClient = new HttpClient(_handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    private void EnsureStopped()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_startup != null || _process is { HasExited: false })
            throw new InvalidOperationException($"Worker '{WorkerName}' 正在启动或已运行。");
    }

    /// <summary>原样追加一个 argv 元素。选项和值分两次传入。</summary>
    public PythonWorker WithArgument(string arg)
    {
        ArgumentNullException.ThrowIfNull(arg);
        if (arg == "--port" || arg.StartsWith("--port=", StringComparison.Ordinal))
            throw new ArgumentException("请通过 StartAsync(port: ...) 指定端口。", nameof(arg));

        lock (_sync)
        {
            EnsureStopped();
            _additionalArgs.Add(arg);
        }
        return this;
    }

    public PythonWorker WithGlobal(string name, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_sync)
        {
            EnsureStopped();
            _globalVariables[name] = value;
        }
        return this;
    }

    public PythonWorker WithGlobals(Dictionary<string, object> globals)
    {
        ArgumentNullException.ThrowIfNull(globals);
        lock (_sync)
        {
            EnsureStopped();
            foreach (var (name, value) in globals)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                _globalVariables[name] = value;
            }
        }
        return this;
    }

    internal ProcessStartInfo BuildProcessStartInfo(int port)
    {
        var env = _resolutionEnvironment ?? new PythonResolutionEnvironment();
        var script = env.GetFullPath(_pythonScriptPath, env.CurrentDirectory);
        var info = new ProcessStartInfo
        {
            FileName = PythonExecutableResolver.Resolve(_pythonExecutable, script, env),
            WorkingDirectory = PythonExecutableResolver.GetDirectoryName(script, env.IsWindows),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.ArgumentList.Add("-u");
        info.ArgumentList.Add(script);
        if (port != 0)
        {
            info.ArgumentList.Add("--port");
            info.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        }
        foreach (var arg in _additionalArgs)
            info.ArgumentList.Add(arg);
        return info;
    }

    /// <summary>等待绑定、健康检查、启动配置和初始化。maxRetries 含首次尝试。</summary>
    public Task StartAsync(int port = 0, int maxRetries = 3, CancellationToken cancellationToken = default)
        => StartAsync(port, maxRetries, TimeSpan.FromSeconds(2), cancellationToken);

    internal async Task StartAsync(int port, int maxRetries, TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetries, 1);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
        {
            EnsureStopped();
            _startup = startup;
        }

        try
        {
            CleanupProcess();
            for (int attempt = 1; ; attempt++)
            {
                startup.Token.ThrowIfCancellationRequested();
                try
                {
                    int boundPort = await StartProcessAsync(port, startup.Token).ConfigureAwait(false);
                    await InitializeProcessAsync(boundPort, startup.Token).ConfigureAwait(false);
                    lock (_sync)
                    {
                        startup.Token.ThrowIfCancellationRequested();
                        if (_process is not { HasExited: false })
                            throw new PythonWorkerException($"Worker '{WorkerName}' 在初始化期间退出。");
                        _port = boundPort;
                    }
                    return;
                }
                catch (Exception ex)
                {
                    CleanupProcess();
                    startup.Token.ThrowIfCancellationRequested();
                    if (attempt >= maxRetries)
                        throw new PythonWorkerException($"Worker '{WorkerName}' 启动失败（共 {attempt} 次）: {ex.Message}", ex);
                    await Task.Delay(retryDelay, startup.Token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lock (_sync)
                _startup = null;
        }
    }

    private async Task<int> StartProcessAsync(int port, CancellationToken token)
    {
        if (!File.Exists(_pythonScriptPath))
            throw new FileNotFoundException($"Python 脚本不存在: {_pythonScriptPath}", _pythonScriptPath);
        var info = BuildProcessStartInfo(port);

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var reportedPort = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            const string prefix = "WORKER_PORT:";
            if (line.StartsWith(prefix, StringComparison.Ordinal) && !reportedPort.Task.IsCompleted)
            {
                if (!int.TryParse(line.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture,
                        out int actualPort) || actualPort is < 1 or > 65535 || (port != 0 && actualPort != port))
                {
                    reportedPort.TrySetException(new PythonWorkerException($"Worker '{WorkerName}' 报告了无效端口。"));
                    return;
                }
                reportedPort.TrySetResult(actualPort);
            }
            else
            {
                Console.WriteLine($"[{WorkerName}] {line}");
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            Console.Error.WriteLine($"[{WorkerName}] {line}");
            if (reportedPort.Task.IsCompleted) return;
            lock (errors)
            {
                errors.AppendLine(line);
                if (errors.Length > 8192) errors.Remove(0, errors.Length - 8192);
            }
        };
        process.Exited += (_, _) => exited.TrySetResult();

        lock (_sync)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (!process.Start())
                    throw new PythonWorkerException($"Worker '{WorkerName}' 无法启动进程。");
            }
            catch
            {
                process.Dispose();
                throw;
            }
            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        var signal = await Task.WhenAny(reportedPort.Task, exited.Task)
            .WaitAsync(TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
        if (signal == exited.Task)
        {
            // 子进程退出事件可能比 stderr 的最后一行先到达。
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            lock (errors)
                throw new PythonWorkerException($"Worker '{WorkerName}' 在报告端口前退出 ({process.ExitCode})。{errors}");
        }

        return await reportedPort.Task.ConfigureAwait(false);
    }

    private async Task InitializeProcessAsync(int port, CancellationToken token)
    {
        string url = BaseUrl(port);
        using (var probe = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            probe.CancelAfter(TimeSpan.FromSeconds(30));
            var health = await SendAsync(url, "/health", HttpMethod.Get, null, probe.Token).ConfigureAwait(false);
            if (!health.TryGetProperty("status", out var status) || status.GetString() != "healthy")
                throw new PythonWorkerException($"Worker '{WorkerName}' 健康检查失败。");
        }
        if (_globalVariables.Count > 0)
            await SendAsync(url, "/set_globals", HttpMethod.Post, _globalVariables, token).ConfigureAwait(false);
        await SendAsync(url, "/initialize", HttpMethod.Post, null, token).ConfigureAwait(false);
    }

    private static string BaseUrl(int port) => $"http://127.0.0.1:{port}";

    private string GetReadyUrl()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_port == 0 || _process is not { HasExited: false })
                throw new InvalidOperationException($"Worker '{WorkerName}' 未就绪，请先等待 StartAsync() 完成。");
            return BaseUrl(_port);
        }
    }

    public Task SetGlobalAsync(string name, object value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return SetGlobalsAsync(new() { [name] = value }, cancellationToken);
    }

    public async Task SetGlobalsAsync(Dictionary<string, object> globals, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(globals);
        await SendAsync(GetReadyUrl(), "/set_globals", HttpMethod.Post, globals, cancellationToken).ConfigureAwait(false);
    }

    public async Task<T> CallFunctionAsync<T>(string functionName, object? arguments = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);
        var body = new { function = functionName, arguments = arguments ?? new { } };
        var response = await SendAsync(GetReadyUrl(), "/call", HttpMethod.Post, body, cancellationToken)
            .ConfigureAwait(false);
        if (!response.TryGetProperty("result", out var result))
            throw new PythonWorkerException($"函数 '{functionName}' 的响应缺少 result。");
        return result.Deserialize<T>(JsonOptions)!;
    }

    public async Task<List<string>> GetAvailableFunctionsAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(GetReadyUrl(), "/functions", HttpMethod.Get, null, cancellationToken)
            .ConfigureAwait(false);
        if (response.TryGetProperty("functions", out var functions) && functions.Deserialize<List<string>>() is { } names)
            return names;
        throw new PythonWorkerException("Worker 的响应缺少函数列表。");
    }

    private async Task<JsonElement> SendAsync(string url, string path, HttpMethod method, object? body,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, url + path);
        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        try
        {
            using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var json = JsonSerializer.Deserialize<JsonElement>(bytes);
            if (json.ValueKind != JsonValueKind.Object)
                throw new PythonWorkerException($"{path} 未返回 JSON 对象。");

            if (!response.IsSuccessStatusCode || (method == HttpMethod.Post &&
                (!json.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)))
            {
                string error = json.TryGetProperty("error", out var message) ? message.ToString() : "响应未指明成功";
                throw new PythonWorkerException($"{path} 失败 (HTTP {(int)response.StatusCode}): {error}",
                    json.TryGetProperty("traceback", out var trace) ? trace.ToString() : string.Empty);
            }
            return json;
        }
        catch (JsonException ex)
        {
            throw new PythonWorkerException($"{path} 未返回有效 JSON。", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PythonWorkerException($"无法与 Worker '{WorkerName}' 通信: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new PythonWorkerException($"Worker '{WorkerName}' 请求 {path} 超时或被中止。", ex);
        }
    }

    private void CleanupProcess()
    {
        Process? process;
        lock (_sync)
        {
            process = _process;
            _process = null;
            _port = 0;
        }
        if (process == null) return;

        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(3000))
                        Console.Error.WriteLine($"Worker '{WorkerName}' 未在 3 秒内退出。");
                }
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // 在 HasExited 检查与 Kill 之间自行退出。
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _startup?.Cancel();
        }
        try
        {
            CleanupProcess();
        }
        finally
        {
            _httpClient.Dispose();
        }
    }
}

public class PythonWorkerException : Exception
{
    public string? Traceback { get; }

    public PythonWorkerException(string message) : base(message) { }

    public PythonWorkerException(string message, Exception innerException) : base(message, innerException)
    {
        Traceback = (innerException as PythonWorkerException)?.Traceback;
    }

    public PythonWorkerException(string message, string traceback) : base(message)
    {
        Traceback = traceback;
    }
}
