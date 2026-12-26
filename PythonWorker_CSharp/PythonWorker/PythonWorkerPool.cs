using System.Text.Json;

namespace PythonWorkerManager;

public class WorkerConfig
{
    public string Name { get; set; } = string.Empty;
    public string PythonScriptPath { get; set; } = string.Empty;
    public string PythonExecutable { get; set; } = "python";
    public List<string> Arguments { get; set; } = [];
    public Dictionary<string, object> Globals { get; set; } = [];
    public bool AutoRestart { get; set; } = true;
    public int MaxRestartAttempts { get; set; } = 3;
}

/// <summary>按名称持有进程。每个名称同时只有一个启动任务，业务调用可以并发。</summary>
public class PythonWorkerPool : IDisposable
{
    private sealed class Registration(WorkerConfig config)
    {
        public WorkerConfig Config { get; } = config;
        public PythonWorker Worker { get; set; } = CreateWorker(config);
        public Task<PythonWorker> Ready { get; set; } = null!;
        public int RestartCount { get; set; }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Registration> _workers = [];
    private bool _disposed;

    public async Task<PythonWorker> RegisterWorkerAsync(WorkerConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Name);
        ArgumentOutOfRangeException.ThrowIfNegative(config.MaxRestartAttempts);
        cancellationToken.ThrowIfCancellationRequested();

        // 固定启动参数及嵌套配置，避免调用方稍后修改配置导致重启时加载不同资源。
        var snapshot = new WorkerConfig
        {
            Name = config.Name,
            PythonScriptPath = config.PythonScriptPath,
            PythonExecutable = config.PythonExecutable,
            Arguments = [.. config.Arguments],
            Globals = config.Globals.ToDictionary(pair => pair.Key, pair => (object)JsonSerializer.SerializeToElement(pair.Value)),
            AutoRestart = config.AutoRestart,
            MaxRestartAttempts = config.MaxRestartAttempts
        };
        Task<PythonWorker> ready;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workers.ContainsKey(snapshot.Name))
                throw new InvalidOperationException($"Worker '{snapshot.Name}' 已注册。");

            var entry = new Registration(snapshot);
            _workers.Add(snapshot.Name, entry);
            ready = entry.Ready = StartAsync(entry, initial: true, cancellationToken);
        }
        return await ready.ConfigureAwait(false);
    }

    public Task RegisterWorkersAsync(params WorkerConfig[] configs) =>
        Task.WhenAll(configs.Select(config => RegisterWorkerAsync(config)));

    internal static PythonWorker CreateWorker(WorkerConfig config, PythonResolutionEnvironment? resolutionEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var worker = new PythonWorker(config.PythonScriptPath, config.PythonExecutable, config.Name, resolutionEnvironment);
        try
        {
            foreach (var arg in config.Arguments)
                worker.WithArgument(arg);
            return worker.WithGlobals(config.Globals);
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    private async Task<PythonWorker> StartAsync(Registration entry, bool initial, CancellationToken cancellationToken)
    {
        var worker = entry.Worker;
        try
        {
            await worker.StartAsync(maxRetries: initial ? 3 : 1, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            lock (_sync)
            {
                if (_workers.GetValueOrDefault(entry.Config.Name) != entry)
                    throw new OperationCanceledException($"Worker '{entry.Config.Name}' 已停止。");
            }
            return worker;
        }
        catch
        {
            lock (_sync)
            {
                if (initial && _workers.GetValueOrDefault(entry.Config.Name) == entry)
                    _workers.Remove(entry.Config.Name);
            }
            worker.Dispose();
            throw;
        }
    }

    /// <summary>仅在发送前恢复失效的进程。请求发出后不重放，避免重复执行有副作用的函数。</summary>
    public async Task<T> CallAsync<T>(string workerName, string functionName, object? arguments = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<PythonWorker> ready;
        lock (_sync)
        {
            var entry = GetRegistration(workerName);
            if (entry.Ready.IsCompleted && !entry.Worker.IsHealthy)
            {
                if (!entry.Config.AutoRestart || entry.RestartCount >= entry.Config.MaxRestartAttempts)
                    throw new PythonWorkerException($"Worker '{workerName}' 已停止，自动重启已禁用或达到上限。");
                Restart(entry, automatic: true);
            }
            ready = entry.Ready;
        }

        var worker = await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await worker.CallFunctionAsync<T>(functionName, arguments, cancellationToken).ConfigureAwait(false);
    }

    public Task<PythonWorker> RestartWorkerAsync(string workerName)
    {
        lock (_sync)
        {
            var entry = GetRegistration(workerName);
            if (entry.Ready.IsCompleted)
                Restart(entry, automatic: false);
            return entry.Ready;
        }
    }

    private Registration GetRegistration(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _workers.TryGetValue(name, out var entry)
            ? entry
            : throw new InvalidOperationException($"Worker '{name}' 未注册。");
    }

    private void Restart(Registration entry, bool automatic)
    {
        entry.Worker.Dispose();
        entry.Worker = CreateWorker(entry.Config);
        entry.RestartCount = automatic ? entry.RestartCount + 1 : 0;
        entry.Ready = StartAsync(entry, initial: false, CancellationToken.None);
    }

    /// <summary>移除注册并结束进程。重新使用该名称需要再次注册。</summary>
    public void StopWorker(string workerName)
    {
        Registration? entry;
        lock (_sync)
            _workers.Remove(workerName, out entry);
        entry?.Worker.Dispose();
    }

    public bool IsWorkerHealthy(string workerName)
    {
        lock (_sync)
            return _workers.TryGetValue(workerName, out var entry) && entry.Worker.IsHealthy;
    }

    public Dictionary<string, WorkerStatus> GetAllWorkerStatus()
    {
        lock (_sync)
        {
            return _workers.ToDictionary(pair => pair.Key, pair =>
            {
                int port = pair.Value.Worker.Port;
                return new WorkerStatus
                {
                    Name = pair.Key,
                    IsHealthy = port != 0,
                    Port = port,
                    RestartCount = pair.Value.RestartCount
                };
            });
        }
    }

    public void Dispose()
    {
        Registration[] entries;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _workers.Values];
            _workers.Clear();
        }

        List<Exception>? errors = null;
        foreach (var entry in entries)
        {
            try
            {
                entry.Worker.Dispose();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }
        if (errors != null)
            throw new AggregateException("部分 Worker 未能正常停止。", errors);
    }
}

public class WorkerStatus
{
    public string Name { get; set; } = string.Empty;
    public bool IsHealthy { get; set; }
    public int Port { get; set; }
    public int RestartCount { get; set; }
}
