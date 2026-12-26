using System.Diagnostics;
using System.Text.Json;
using PythonWorkerManager;
using Xunit;

namespace PythonWorkerTests;

public sealed class LifecycleTests
{
    private static string Script => Path.Combine(AppContext.BaseDirectory, "python_worker.py");

    private static WorkerConfig Config() => new()
    {
        Name = "test",
        PythonScriptPath = Path.Combine(AppContext.BaseDirectory, "lifecycle_worker.py"),
        Globals = { ["name"] = "初始值" }
    };

    [Theory]
    [InlineData("tts", "GetConfig")]
    [InlineData("image", "ProcessImage")]
    [InlineData("llm", "Generate")]
    public async Task BundledWorker_StartsRequestedType(string type, string function)
    {
        using var worker = new PythonWorker(Script).WithArgument("--type").WithArgument(type);
        await worker.StartAsync(maxRetries: 1);
        Assert.Contains(function, await worker.GetAvailableFunctionsAsync());
    }

    [Fact]
    public async Task FunctionError_DoesNotRestartHealthyWorker()
    {
        using var pool = new PythonWorkerPool();
        var worker = await pool.RegisterWorkerAsync(Config());
        var error = await Assert.ThrowsAsync<PythonWorkerException>(() => pool.CallAsync<int>("test", "missing"));
        Assert.Contains("not found", error.Message);
        Assert.Null(error.Traceback);
        var failure = await Assert.ThrowsAsync<PythonWorkerException>(() => pool.CallAsync<int>("test", "fail"));
        Assert.Contains("ValueError: function failed", failure.Traceback);
        await Assert.ThrowsAsync<JsonException>(() => pool.CallAsync<int>("test", "state"));
        Assert.True(worker.IsProcessAlive());
        Assert.Equal(0, pool.GetAllWorkerStatus()["test"].RestartCount);
    }

    [Fact]
    public async Task DirectCallAfterProcessExit_ThrowsPythonWorkerException()
    {
        using var worker = new PythonWorker(Config().PythonScriptPath).WithGlobal("name", "初始值");
        await worker.StartAsync(maxRetries: 1);
        await Assert.ThrowsAsync<PythonWorkerException>(() => worker.CallFunctionAsync<int>("exit"));
        Assert.True(SpinWait.SpinUntil(() => !worker.IsProcessAlive(), TimeSpan.FromSeconds(3)));
        var error = await Assert.ThrowsAsync<PythonWorkerException>(() => worker.CallFunctionAsync<JsonElement>("state"));
        Assert.Contains("已退出", error.Message);
    }

    [Fact]
    public async Task EarlyExitBeforePortReport_IncludesExitCodeAndStderr()
    {
        using var worker = new PythonWorker(Config().PythonScriptPath).WithArgument("--early-exit");
        var error = await Assert.ThrowsAsync<PythonWorkerException>(() => worker.StartAsync(maxRetries: 1));
        Assert.Contains("(42)", error.Message);
        Assert.Contains("fatal startup stderr line", error.Message);
    }

    [Fact]
    public async Task ProcessExit_InvalidatesHealthAndDoesNotReplaySideEffects()
    {
        using var pool = new PythonWorkerPool();
        var worker = await pool.RegisterWorkerAsync(Config());
        var marker = Path.GetTempFileName();
        try
        {
            await Assert.ThrowsAsync<PythonWorkerException>(() =>
                pool.CallAsync<int>("test", "exit", new { marker }));
            Assert.Single(File.ReadAllLines(marker));
            Assert.True(SpinWait.SpinUntil(() => !worker.IsProcessAlive(), TimeSpan.FromSeconds(3)));
            Assert.False(worker.IsHealthy);
            Assert.Equal(0, worker.Port);
            var states = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => pool.CallAsync<JsonElement>("test", "state")));
            Assert.Single(states.Select(s => s.GetProperty("pid").GetInt32()).Distinct());
            Assert.Equal("初始值", states[0].GetProperty("initial").GetString());
            Assert.Equal(1, pool.GetAllWorkerStatus()["test"].RestartCount);
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public async Task InvalidFunctionName_DoesNotTriggerAutoRestart()
    {
        using var pool = new PythonWorkerPool();
        var worker = await pool.RegisterWorkerAsync(Config());
        worker.Dispose();
        await Assert.ThrowsAsync<ArgumentException>(() => pool.CallAsync<int>("test", " "));
        Assert.Equal(0, pool.GetAllWorkerStatus()["test"].RestartCount);
    }

    [Fact]
    public async Task Dispose_PreventsRegistrationAndRestart()
    {
        using var pool = new PythonWorkerPool();
        await pool.RegisterWorkerAsync(Config());
        pool.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.RestartWorkerAsync("test"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.RegisterWorkerAsync(Config()));
    }

    [Fact]
    public async Task Stop_RemovesRegistration()
    {
        using var pool = new PythonWorkerPool();
        await pool.RegisterWorkerAsync(Config());
        pool.StopWorker("test");
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.RestartWorkerAsync("test"));
    }

    [Fact]
    public async Task CallsBeforeStartup_RejectLocally()
    {
        using var worker = new PythonWorker(Script);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.CallFunctionAsync<int>("x"));
        Assert.Contains("StartAsync", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.GetAvailableFunctionsAsync());
    }

    [Fact]
    public async Task DuplicateRegistrationInBatch_WaitsForTheSuccessfulRegistration()
    {
        using var pool = new PythonWorkerPool();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.RegisterWorkersAsync(Config(), Config()));
        Assert.True(pool.IsWorkerHealthy("test"));
        Assert.Single(pool.GetAllWorkerStatus());
    }

    [Fact]
    public async Task RegisterWorkersAsync_HonorsCancellationToken()
    {
        using var pool = new PythonWorkerPool();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pool.RegisterWorkersAsync([Config()], cts.Token));
        Assert.Empty(pool.GetAllWorkerStatus());
    }

    [Fact]
    public async Task Restart_UsesSnapshotAndSharesThePendingStart()
    {
        using var pool = new PythonWorkerPool();
        var config = Config();
        var first = await pool.RegisterWorkerAsync(config);
        config.Globals.Clear();
        config.Name = "changed";
        await first.SetGlobalAsync("name", "运行时");
        var state = await pool.CallAsync<JsonElement>("test", "state");
        Assert.Equal("运行时", state.GetProperty("name").GetString());
        Assert.Equal("初始值", state.GetProperty("initial").GetString());

        var restart = pool.RestartWorkerAsync("test");
        var concurrent = pool.RestartWorkerAsync("test");
        Assert.Same(await restart, await concurrent);
        Assert.False(first.IsProcessAlive());
        var next = await pool.CallAsync<JsonElement>("test", "state");
        Assert.Equal("初始值", next.GetProperty("initial").GetString());
    }

    [Fact]
    public async Task ManualRestartDuringAutoRestart_ResetsBudgetAndSupportsWaitCancellation()
    {
        using var pool = new PythonWorkerPool();
        var marker = Path.GetTempFileName();
        var release = Path.Combine(Path.GetTempPath(), $"release-{Guid.NewGuid():N}.flag");
        try
        {
            var config = Config();
            config.Globals["block"] = marker;
            config.Globals["release"] = release;
            File.WriteAllText(release, "go");

            var first = await pool.RegisterWorkerAsync(config);
            File.Delete(release);
            File.WriteAllText(marker, string.Empty);
            first.Dispose();

            var autoRestartCall = pool.CallAsync<JsonElement>("test", "state");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (new FileInfo(marker).Length == 0)
                await Task.Delay(20, timeout.Token);

            Assert.Equal(1, pool.GetAllWorkerStatus()["test"].RestartCount);

            using var waitCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                pool.RestartWorkerAsync("test", waitCancel.Token));
            Assert.Equal(0, pool.GetAllWorkerStatus()["test"].RestartCount);

            var sharedRestart = pool.RestartWorkerAsync("test", timeout.Token);
            File.WriteAllText(release, "go");

            var restarted = await sharedRestart;
            var state = await autoRestartCall;
            Assert.True(restarted.IsHealthy);
            Assert.Equal("初始值", state.GetProperty("initial").GetString());
            Assert.Equal(0, pool.GetAllWorkerStatus()["test"].RestartCount);
        }
        finally
        {
            File.Delete(marker);
            if (File.Exists(release)) File.Delete(release);
        }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task AutoRestart_RespectsTheRegistrationBudget(bool automatic, int limit)
    {
        using var pool = new PythonWorkerPool();
        var config = Config();
        config.AutoRestart = automatic;
        config.MaxRestartAttempts = limit;
        var first = await pool.RegisterWorkerAsync(config);
        first.Dispose();
        if (automatic && limit > 0)
        {
            var state = await pool.CallAsync<JsonElement>("test", "state");
            Assert.Equal("初始值", state.GetProperty("name").GetString());
            await Assert.ThrowsAsync<PythonWorkerException>(() => pool.CallAsync<int>("test", "exit"));
            Assert.True(SpinWait.SpinUntil(() => !pool.IsWorkerHealthy("test"), TimeSpan.FromSeconds(3)));
        }
        await Assert.ThrowsAsync<PythonWorkerException>(() => pool.CallAsync<JsonElement>("test", "state"));
        Assert.Equal(automatic ? limit : 0, pool.GetAllWorkerStatus()["test"].RestartCount);
    }

    [Fact]
    public async Task DisposeDuringInitialization_CancelsStartupAndTerminatesTheProcess()
    {
        using var pool = new PythonWorkerPool();
        var config = Config();
        var marker = Path.GetTempFileName();
        config.Globals["block"] = marker;
        try
        {
            var registration = pool.RegisterWorkerAsync(config);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (new FileInfo(marker).Length == 0)
                await Task.Delay(20, timeout.Token);
            using var child = Process.GetProcessById(int.Parse(File.ReadAllText(marker)));
            Assert.False(pool.IsWorkerHealthy("test"));
            Assert.Equal(0, pool.GetAllWorkerStatus()["test"].Port);
            pool.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.WaitAsync(timeout.Token));
            Assert.True(registration.IsCanceled);
            Assert.True(child.WaitForExit(3000));
            Assert.Empty(pool.GetAllWorkerStatus());
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public async Task CancelRegistrationDuringRetry_ReleasesName()
    {
        using var pool = new PythonWorkerPool();
        using var cancellation = new CancellationTokenSource();
        var config = Config();
        config.PythonScriptPath = "missing.py";
        var registration = pool.RegisterWorkerAsync(config, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration);
        Assert.Empty(pool.GetAllWorkerStatus());
        var worker = await pool.RegisterWorkerAsync(Config());
        Assert.True(worker.IsHealthy);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pool.CallAsync<int>("test", "fail", cancellationToken: cancellation.Token));
        Assert.Equal(0, pool.GetAllWorkerStatus()["test"].RestartCount);
    }

    [Fact]
    public async Task InitializationFailure_CleansUpAndAllowsFreshStart()
    {
        using var worker = new PythonWorker(Config().PythonScriptPath).WithGlobal("fail", true);
        var error = await Assert.ThrowsAsync<PythonWorkerException>(() => worker.StartAsync(maxRetries: 1));
        Assert.Contains("ValueError: init failed", error.Traceback);
        Assert.False(worker.IsHealthy);
        Assert.False(worker.IsProcessAlive());
        await worker.WithGlobal("fail", false).StartAsync(maxRetries: 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartAsync());
        Assert.True(worker.IsHealthy);
    }

    [Fact]
    public async Task OccupiedPort_NeverConnectsToAnExistingWorker()
    {
        using var owner = new PythonWorker(Script);
        await owner.StartAsync(maxRetries: 1);
        using var contender = new PythonWorker(Script).WithGlobal("device", "wrong");
        await Assert.ThrowsAsync<PythonWorkerException>(() => contender.StartAsync(owner.Port, maxRetries: 1));
        Assert.False(contender.IsProcessAlive());
        var original = await owner.CallFunctionAsync<JsonElement>("GetConfig");
        Assert.Equal("cpu", original.GetProperty("device").GetString());
    }
}
