using System.ComponentModel;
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
    private readonly string? _pythonExecutable;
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

    public PythonWorker(string pythonScriptPath, string? pythonExecutable = null, string? workerName = null)
        : this(pythonScriptPath, pythonExecutable, workerName, null)
    {
    }

    internal PythonWorker(string pythonScriptPath, string? pythonExecutable, string? workerName,
        PythonResolutionEnvironment? resolutionEnvironment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pythonScriptPath);
        if (pythonExecutable is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(pythonExecutable);
        if (workerName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(workerName);

        _pythonScriptPath = pythonScriptPath;
        WorkerName = workerName ?? ResolveDefaultWorkerName(pythonScriptPath);
        _pythonExecutable = pythonExecutable;
        _resolutionEnvironment = resolutionEnvironment;
        _httpClient = new HttpClient(_handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    private static string ResolveDefaultWorkerName(string pythonScriptPath)
    {
        var stem = Path.GetFileNameWithoutExtension(pythonScriptPath);
        return string.IsNullOrWhiteSpace(stem) ? Path.GetFileName(pythonScriptPath) : stem;
    }

    private void EnsureStopped()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_startup != null || _process is { HasExited: false })
            throw new InvalidOperationException($"Worker '{WorkerName}' 正在启动或已在运行中，无法重复操作。");
    }

    /// <summary>原样追加一个 argv 元素。选项和值分两次传入。</summary>
    public PythonWorker WithArgument(string arg)
    {
        ArgumentNullException.ThrowIfNull(arg);
        if (arg == "--port" || arg.StartsWith("--port=", StringComparison.Ordinal))
            throw new ArgumentException("请通过 StartAsync(port: ...) 指定端口，不要在额外参数中传入 --port。", nameof(arg));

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
        ValidateGlobalKeys(globals, nameof(globals));
        lock (_sync)
        {
            EnsureStopped();
            foreach (var (name, value) in globals)
                _globalVariables[name] = value;
        }
        return this;
    }

    private static void ValidateGlobalKeys(Dictionary<string, object> globals, string paramName)
    {
        foreach (var name in globals.Keys)
            ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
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
                            throw new PythonWorkerException($"Worker '{WorkerName}' 在初始化过程中意外退出。");
                        _port = boundPort;
                    }
                    return;
                }
                catch (Exception ex)
                {
                    CleanupProcess();
                    startup.Token.ThrowIfCancellationRequested();
                    if (attempt >= maxRetries)
                        throw new PythonWorkerException($"Worker '{WorkerName}' 启动失败（已尝试 {attempt} 次）：{ex.Message}", ex);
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
        var env = _resolutionEnvironment ?? new PythonResolutionEnvironment();
        var script = env.GetFullPath(_pythonScriptPath, env.CurrentDirectory);
        if (!env.FileExists(script))
            throw new FileNotFoundException($"找不到 Python 脚本：{script}", script);
        var info = BuildProcessStartInfo(port);

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var reportedPort = new TaskCompletionSource<(int Port, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                    reportedPort.TrySetResult((0, $"Worker '{WorkerName}' 返回了无效的监听端口。"));
                    return;
                }
                reportedPort.TrySetResult((actualPort, null));
            }
            else
            {
                Console.WriteLine($"[{WorkerName}] {line}");
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { } line)
            {
                errorEof.TrySetResult();
                return;
            }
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
                    throw new PythonWorkerException($"无法启动 Worker '{WorkerName}' 的 Python 进程。");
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

        Task signal;
        try
        {
            signal = await Task.WhenAny(reportedPort.Task, exited.Task)
                .WaitAsync(TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new PythonWorkerException($"等待 Worker '{WorkerName}' 报告监听端口超时（超过 60 秒）。", ex);
        }

        token.ThrowIfCancellationRequested();
        if (signal == exited.Task)
        {
            // 等待异步 stderr 读取到达 EOF，确保报错包含子进程退出前的最后输出。
            try
            {
                await errorEof.Task.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 子进程派生句柄仍占着 stderr 时不阻断退出报错。
            }

            int? exitCode = null;
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (_process == process && process.HasExited)
                    exitCode = process.ExitCode;
            }

            string codeText = exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "unknown";
            lock (errors)
                throw new PythonWorkerException($"Worker '{WorkerName}' 在报告端口前已退出 ({codeText})。{errors}");
        }

        var (boundPort, error) = await reportedPort.Task.ConfigureAwait(false);
        if (error != null)
            throw new PythonWorkerException(error);
        return boundPort;
    }

    private async Task InitializeProcessAsync(int port, CancellationToken token)
    {
        string url = BaseUrl(port);
        using (var probe = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            probe.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var health = await SendAsync(url, "/health", HttpMethod.Get, null, probe.Token).ConfigureAwait(false);
                if (!health.TryGetProperty("status", out var status) || status.GetString() != "healthy")
                    throw new PythonWorkerException($"Worker '{WorkerName}' 健康检查未通过。");
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new PythonWorkerException($"Worker '{WorkerName}' 健康检查超时（30 秒内未响应）。", ex);
            }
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
            if (_port == 0)
                throw new InvalidOperationException($"Worker '{WorkerName}' 尚未就绪，请先等待 StartAsync() 完成。");
            if (_process is not { HasExited: false })
                throw new PythonWorkerException($"Worker '{WorkerName}' 进程已退出，请重新启动后再调用。");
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
        ValidateGlobalKeys(globals, nameof(globals));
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
            throw new PythonWorkerException($"调用函数 '{functionName}' 成功，但响应中缺少 result 字段。");
        return result.Deserialize<T>(JsonOptions)!;
    }

    public async Task<List<string>> GetAvailableFunctionsAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(GetReadyUrl(), "/functions", HttpMethod.Get, null, cancellationToken)
            .ConfigureAwait(false);
        if (response.TryGetProperty("functions", out var functions) && functions.Deserialize<List<string>>() is { } names)
            return names;
        throw new PythonWorkerException("Worker 响应中缺少 functions 函数列表。");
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
            JsonElement json;
            try
            {
                json = JsonSerializer.Deserialize<JsonElement>(bytes);
            }
            catch (JsonException ex)
            {
                throw new PythonWorkerException($"{path} 未返回有效 JSON (HTTP {(int)response.StatusCode})。", ex);
            }

            if (json.ValueKind != JsonValueKind.Object)
                throw new PythonWorkerException($"{path} 未返回 JSON 对象 (HTTP {(int)response.StatusCode})。");

            if (!response.IsSuccessStatusCode || (method == HttpMethod.Post &&
                (!json.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)))
            {
                string error = json.TryGetProperty("error", out var message) ? message.ToString() : "响应未指明成功";
                string? traceback = json.TryGetProperty("traceback", out var trace)
                    ? trace.ValueKind == JsonValueKind.String ? trace.GetString() : trace.ToString()
                    : null;
                throw new PythonWorkerException($"{path} 失败 (HTTP {(int)response.StatusCode}): {error}", traceback);
            }
            return json;
        }
        catch (HttpRequestException ex)
        {
            throw new PythonWorkerException($"无法连接到 Worker '{WorkerName}'：{ex.Message}", ex);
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
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException && process.HasExited)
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

    public PythonWorkerException(string message, string? traceback) : base(message)
    {
        Traceback = traceback;
    }
}
