using System.Text.Json;

namespace PythonWorkerManager;

public class WorkerConfig
{
    public string Name { get; set; } = string.Empty;
    public string PythonScriptPath { get; set; } = string.Empty;
    public string? PythonExecutable { get; set; }
    public List<string> Arguments { get; set; } = [];
    public Dictionary<string, object> Globals { get; set; } = [];
    public bool AutoRestart { get; set; } = true;
    public int MaxRestartAttempts { get; set; } = 3;
}

/// <summary>按名称持有进程。每个名称同时只有一个启动任务，业务调用可以并发。</summary>
public class PythonWorkerPool : IDisposable
{
    private sealed class Registration(WorkerConfig config, PythonWorker worker, Task<PythonWorker> ready)
    {
        public WorkerConfig Config { get; } = config;
        public PythonWorker Worker { get; set; } = worker;
        public PythonWorker? PreviousWorker { get; set; }
        public Task<PythonWorker> Ready { get; set; } = ready;
        public int RestartCount { get; set; }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Registration> _workers = [];
    private bool _disposed;

    public async Task<PythonWorker> RegisterWorkerAsync(WorkerConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.PythonScriptPath);
        if (config.PythonExecutable is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(config.PythonExecutable);
        ArgumentNullException.ThrowIfNull(config.Arguments);
        ArgumentNullException.ThrowIfNull(config.Globals);
        ArgumentOutOfRangeException.ThrowIfNegative(config.MaxRestartAttempts);
        cancellationToken.ThrowIfCancellationRequested();

        // 固定脚本路径、解释器路径、启动参数及嵌套配置，避免后续工作目录或对象变更影响重启。
        var globals = new Dictionary<string, object>(config.Globals.Count);
        foreach (var (key, value) in config.Globals)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key, nameof(config));
            globals[key] = JsonSerializer.SerializeToElement(value);
        }

        var snapshot = new WorkerConfig
        {
            Name = config.Name,
            PythonScriptPath = Path.GetFullPath(config.PythonScriptPath),
            PythonExecutable = SnapshotExecutable(config.PythonExecutable),
            Arguments = [.. config.Arguments],
            Globals = globals,
            AutoRestart = config.AutoRestart,
            MaxRestartAttempts = config.MaxRestartAttempts
        };

        var worker = CreateWorker(snapshot);
        var tcs = CreateReadySource();
        Registration entry;
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_workers.ContainsKey(snapshot.Name))
                    throw new InvalidOperationException($"Worker '{snapshot.Name}' 已存在，请勿重复注册。");

                entry = new Registration(snapshot, worker, tcs.Task);
                _workers.Add(snapshot.Name, entry);
            }
        }
        catch
        {
            worker.Dispose();
            throw;
        }

        _ = RunStartAsync(entry, worker, previousWorker: null, initial: true, tcs, cancellationToken);
        return await tcs.Task.ConfigureAwait(false);
    }

    public Task RegisterWorkersAsync(params WorkerConfig[] configs) =>
        RegisterWorkersAsync((IEnumerable<WorkerConfig>)configs);

    public Task RegisterWorkersAsync(IEnumerable<WorkerConfig> configs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configs);
        var tasks = configs.Select(config => RegisterWorkerAsync(config, cancellationToken)).ToArray();
        return Task.WhenAll(tasks);
    }

    internal static PythonWorker CreateWorker(WorkerConfig config, PythonResolutionEnvironment? resolutionEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(config.Arguments);
        ArgumentNullException.ThrowIfNull(config.Globals);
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

    private static string? SnapshotExecutable(string? executable)
    {
        if (executable is null) return null;
        string fullPath = Path.GetFullPath(executable);
        if (Directory.Exists(fullPath) || PythonExecutableResolver.IsExplicitPath(executable, OperatingSystem.IsWindows()))
            return fullPath;
        return executable;
    }

    private static TaskCompletionSource<PythonWorker> CreateReadySource()
    {
        var tcs = new TaskCompletionSource<PythonWorker>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 避免所有等待者取消后，后台启动失败的任务在 GC 时触发 UnobservedTaskException。
        _ = tcs.Task.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return tcs;
    }

    private async Task RunStartAsync(Registration entry, PythonWorker worker, PythonWorker? previousWorker,
        bool initial, TaskCompletionSource<PythonWorker> tcs, CancellationToken cancellationToken)
    {
        try
        {
            if (previousWorker != null)
            {
                try
                {
                    await Task.Run(previousWorker.Dispose).ConfigureAwait(false);
                }
                finally
                {
                    lock (_sync)
                    {
                        if (entry.PreviousWorker == previousWorker)
                            entry.PreviousWorker = null;
                    }
                }
            }

            lock (_sync)
            {
                if (_workers.GetValueOrDefault(entry.Config.Name) != entry)
                    throw new OperationCanceledException($"Worker '{entry.Config.Name}' 已停止。");
            }

            await worker.StartAsync(maxRetries: initial ? 3 : 1, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            lock (_sync)
            {
                if (_workers.GetValueOrDefault(entry.Config.Name) != entry)
                    throw new OperationCanceledException($"Worker '{entry.Config.Name}' 已停止。");
            }

            tcs.TrySetResult(worker);
        }
        catch (Exception ex)
        {
            bool removed;
            lock (_sync)
            {
                removed = _workers.GetValueOrDefault(entry.Config.Name) != entry;
                if (initial && !removed)
                    _workers.Remove(entry.Config.Name);
            }
            worker.Dispose();

            if (ex is OperationCanceledException oce)
                tcs.TrySetCanceled(oce.CancellationToken);
            else if (removed)
                tcs.TrySetCanceled(CancellationToken.None);
            else
                tcs.TrySetException(ex);
        }
    }

    /// <summary>仅在发送前恢复失效的进程。请求发出后不重放，避免重复执行有副作用的函数。</summary>
    public async Task<T> CallAsync<T>(string workerName, string functionName, object? arguments = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);
        cancellationToken.ThrowIfCancellationRequested();

        Registration? restartEntry = null;
        PythonWorker? previousWorker = null;
        PythonWorker? newWorker = null;
        TaskCompletionSource<PythonWorker>? tcs = null;
        Task<PythonWorker> ready;

        lock (_sync)
        {
            var entry = GetRegistration(workerName);
            if (entry.Ready.IsCompleted && !entry.Worker.IsHealthy)
            {
                if (!entry.Config.AutoRestart || entry.RestartCount >= entry.Config.MaxRestartAttempts)
                    throw new PythonWorkerException($"Worker '{workerName}' 已停止，且未启用自动重启或已达到最大重启次数。");
                (previousWorker, newWorker, tcs) = BeginRestartLocked(entry, automatic: true);
                restartEntry = entry;
            }
            ready = entry.Ready;
        }

        if (restartEntry != null)
            _ = RunStartAsync(restartEntry, newWorker!, previousWorker, initial: false, tcs!, CancellationToken.None);

        var worker = await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await worker.CallFunctionAsync<T>(functionName, arguments, cancellationToken).ConfigureAwait(false);
    }

    public Task<PythonWorker> RestartWorkerAsync(string workerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerName);
        cancellationToken.ThrowIfCancellationRequested();

        Registration? restartEntry = null;
        PythonWorker? previousWorker = null;
        PythonWorker? newWorker = null;
        TaskCompletionSource<PythonWorker>? tcs = null;
        Task<PythonWorker> ready;

        lock (_sync)
        {
            var entry = GetRegistration(workerName);
            entry.RestartCount = 0;
            if (entry.Ready.IsCompleted)
            {
                (previousWorker, newWorker, tcs) = BeginRestartLocked(entry, automatic: false);
                restartEntry = entry;
            }
            ready = entry.Ready;
        }

        if (restartEntry != null)
            _ = RunStartAsync(restartEntry, newWorker!, previousWorker, initial: false, tcs!, CancellationToken.None);

        return cancellationToken.CanBeCanceled ? ready.WaitAsync(cancellationToken) : ready;
    }

    private Registration GetRegistration(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _workers.TryGetValue(name, out var entry)
            ? entry
            : throw new InvalidOperationException($"找不到已注册的 Worker '{name}'。");
    }

    private static (PythonWorker PreviousWorker, PythonWorker NewWorker, TaskCompletionSource<PythonWorker> ReadySource)
        BeginRestartLocked(Registration entry, bool automatic)
    {
        var previousWorker = entry.Worker;
        var newWorker = CreateWorker(entry.Config);
        var tcs = CreateReadySource();
        entry.PreviousWorker = previousWorker;
        entry.Worker = newWorker;
        entry.RestartCount = automatic ? entry.RestartCount + 1 : 0;
        entry.Ready = tcs.Task;
        return (previousWorker, newWorker, tcs);
    }

    /// <summary>移除注册并结束进程。重新使用该名称需要再次注册。</summary>
    public void StopWorker(string workerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerName);
        PythonWorker? worker = null;
        PythonWorker? previousWorker = null;
        lock (_sync)
        {
            if (_workers.Remove(workerName, out var entry))
            {
                worker = entry.Worker;
                previousWorker = entry.PreviousWorker;
                entry.PreviousWorker = null;
            }
        }
        previousWorker?.Dispose();
        worker?.Dispose();
    }

    public bool IsWorkerHealthy(string workerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerName);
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
        List<PythonWorker> workers;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            workers = new List<PythonWorker>(_workers.Count * 2);
            foreach (var entry in _workers.Values)
            {
                if (entry.PreviousWorker != null)
                {
                    workers.Add(entry.PreviousWorker);
                    entry.PreviousWorker = null;
                }
                workers.Add(entry.Worker);
            }
            _workers.Clear();
        }

        List<Exception>? errors = null;
        foreach (var worker in workers)
        {
            try
            {
                worker.Dispose();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }
        if (errors != null)
            throw new AggregateException("释放进程池时，部分 Worker 未能正常停止。", errors);
    }
}

public class WorkerStatus
{
    public string Name { get; set; } = string.Empty;
    public bool IsHealthy { get; set; }
    public int Port { get; set; }
    public int RestartCount { get; set; }
}
