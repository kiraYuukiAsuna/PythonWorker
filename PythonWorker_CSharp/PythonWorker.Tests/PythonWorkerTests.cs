using System.Runtime.InteropServices;
using PythonWorkerManager;
using Xunit;

namespace PythonWorkerTests;

public sealed class PythonWorkerTests
{
    private static PythonResolutionEnvironment CreateMockEnv(
        OSPlatform platform,
        IEnumerable<string>? files = null,
        IEnumerable<string>? directories = null,
        string? pathEnv = null,
        string? virtualEnv = null,
        string? currentDirectory = null,
        string? baseDirectory = null)
    {
        var comparer = platform == OSPlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var fileSet = new HashSet<string>(files ?? [], comparer);
        var dirSet = new HashSet<string>(directories ?? [], comparer);

        return new PythonResolutionEnvironment
        {
            Platform = platform,
            FileExists = fileSet.Contains,
            DirectoryExists = dirSet.Contains,
            GetEnvironmentVariable = key => key switch
            {
                "PATH" => pathEnv,
                "VIRTUAL_ENV" => virtualEnv,
                _ => null
            },
            CurrentDirectory = currentDirectory ?? (platform == OSPlatform.Windows ? @"C:\work" : "/work"),
            BaseDirectory = baseDirectory ?? (platform == OSPlatform.Windows ? @"C:\app" : "/app")
        };
    }

    [Fact]
    public void PublicDefaults_PreserveBarePython()
    {
        var ctor = typeof(PythonWorker).GetConstructor([typeof(string), typeof(string), typeof(string)]);
        Assert.NotNull(ctor);

        var parameters = ctor!.GetParameters();
        Assert.Equal("python", parameters[1].DefaultValue);
        Assert.Equal(string.Empty, parameters[2].DefaultValue);

        var config = new WorkerConfig();
        Assert.Equal("python", config.PythonExecutable);
    }

    [Fact]
    public void Resolve_Windows_FindsScriptsPythonExeInLocalVenv()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\workers\.venv\Scripts\python.exe", @"C:\Python313\python.exe"],
            pathEnv: @"C:\Python313");

        var resolved = PythonExecutableResolver.Resolve("python", @"C:\workers\tts_worker.py", env);

        Assert.Equal(@"C:\workers\.venv\Scripts\python.exe", resolved);
    }

    [Fact]
    public void Resolve_Windows_FindsPythonExeOnPath()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Python313\python.exe"],
            pathEnv: @"C:\Windows\System32;""C:\Python313""");

        var resolved = PythonExecutableResolver.Resolve("python", @"C:\workers\tts_worker.py", env);

        Assert.Equal(@"C:\Python313\python.exe", resolved);
    }

    [Fact]
    public void Resolve_Windows_ReturnsPythonFallbackWhenNotFound()
    {
        var env = CreateMockEnv(OSPlatform.Windows);

        var resolved = PythonExecutableResolver.Resolve("python", @"C:\workers\tts_worker.py", env);

        Assert.Equal("python", resolved);
    }

    [Fact]
    public void Resolve_MacOS_PrefersBinPython3OverBinPython()
    {
        var env = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/worker/bin/python", "/opt/worker/bin/python3", "/usr/bin/python3"]);

        var resolved = PythonExecutableResolver.Resolve("python", "/opt/worker/tts_worker.py", env);

        Assert.Equal("/opt/worker/bin/python3", resolved);
    }

    [Fact]
    public void Resolve_MacOS_FallsBackToBinPythonWhenPython3MissingInLocalDir()
    {
        var env = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/worker/bin/python"]);

        var resolved = PythonExecutableResolver.Resolve("python", "/opt/worker/tts_worker.py", env);

        Assert.Equal("/opt/worker/bin/python", resolved);
    }

    [Fact]
    public void Resolve_MacOS_FindsPython3OnPath_AndUsesHomebrewFallback()
    {
        var pathEnv = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/usr/local/bin/python3", "/usr/local/bin/python"],
            pathEnv: "/usr/bin:/usr/local/bin");

        Assert.Equal(
            "/usr/local/bin/python3",
            PythonExecutableResolver.Resolve("python", "/opt/worker/tts_worker.py", pathEnv));

        var homebrewEnv = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/homebrew/bin/python3"],
            pathEnv: "");

        Assert.Equal(
            "/opt/homebrew/bin/python3",
            PythonExecutableResolver.Resolve("python", "/opt/worker/tts_worker.py", homebrewEnv));
    }

    [Fact]
    public void Resolve_Linux_ChecksVirtualEnvAndPathPython3AndPython()
    {
        var venvEnv = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/home/user/envs/momiya/bin/python3", "/usr/bin/python3"],
            virtualEnv: "/home/user/envs/momiya",
            pathEnv: "/usr/bin");

        Assert.Equal(
            "/home/user/envs/momiya/bin/python3",
            PythonExecutableResolver.Resolve("python", "/srv/worker/app.py", venvEnv));

        var pythonOnlyOnPath = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/usr/local/bin/python"],
            pathEnv: "/usr/bin:/usr/local/bin");

        Assert.Equal(
            "/usr/local/bin/python",
            PythonExecutableResolver.Resolve("python", "/srv/worker/app.py", pythonOnlyOnPath));

        var missingEnv = CreateMockEnv(OSPlatform.Linux, pathEnv: "/usr/bin");
        Assert.Equal(
            "python3",
            PythonExecutableResolver.Resolve("python", "/srv/worker/app.py", missingEnv));
    }

    [Fact]
    public void Resolve_ExplicitDirectoryOrFilePath_ResolvesAppropriately()
    {
        var unixEnv = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/opt/my venv/bin/python3", "/custom/python3.12"],
            directories: ["/opt/my venv"]);

        Assert.Equal("/opt/my venv/bin/python3", PythonExecutableResolver.Resolve("/opt/my venv", null, unixEnv));
        Assert.Equal("/custom/python3.12", PythonExecutableResolver.Resolve("/custom/python3.12", null, unixEnv));

        var winEnv = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"D:\Deploy\Python313\Scripts\python.exe"],
            directories: [@"D:\Deploy\Python313"]);

        Assert.Equal(@"D:\Deploy\Python313\Scripts\python.exe", PythonExecutableResolver.Resolve(@"D:\Deploy\Python313", null, winEnv));
    }

    [Fact]
    public void BuildProcessStartInfo_MacOSAndLinux_UsesArgumentListForScriptPathsWithSpaces()
    {
        var env = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/homebrew/bin/python3"]);

        const string scriptPath = "/Users/alice smith/Momiya Workers/tts worker.py";
        using var worker = new PythonWorker(scriptPath, "python", "TTS", env)
            .WithArgument("--type")
            .WithArgument("tts")
            .WithArgument("--model")
            .WithArgument("/Users/alice smith/Voice Models/model v2.pth");

        var startInfo = worker.BuildProcessStartInfo(5123);

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(string.Empty, startInfo.Arguments);
        Assert.Equal("/opt/homebrew/bin/python3", startInfo.FileName);
        Assert.Equal("/Users/alice smith/Momiya Workers", startInfo.WorkingDirectory);
        Assert.Equal(
            [
                "-u",
                scriptPath,
                "--port",
                "5123",
                "--type",
                "tts",
                "--model",
                "/Users/alice smith/Voice Models/model v2.pth"
            ],
            startInfo.ArgumentList);
    }

    [Fact]
    public void BuildProcessStartInfo_Windows_SplitsLegacyFlagStringsAndPreservesQuotedSpaces()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Program Files\Python313\python.exe"],
            pathEnv: @"C:\Program Files\Python313");

        const string scriptPath = @"C:\Users\Alice Smith\Workers\infer worker.py";
        using var worker = new PythonWorker(scriptPath, "python", "TTS", env)
            .WithArgument("--port 5050")
            .WithArgument(@"--config ""C:\Users\Alice Smith\My Configs\app config.json""")
            .WithArgument(@"--checkpoint=C:\Users\Alice Smith\Model Weights\best.pth");

        var startInfo = worker.BuildProcessStartInfo(0);

        Assert.Equal(@"C:\Program Files\Python313\python.exe", startInfo.FileName);
        Assert.Equal(@"C:\Users\Alice Smith\Workers", startInfo.WorkingDirectory);
        Assert.Equal(string.Empty, startInfo.Arguments);
        Assert.Equal(
            [
                "-u",
                scriptPath,
                "--port",
                "5050",
                "--config",
                @"C:\Users\Alice Smith\My Configs\app config.json",
                @"--checkpoint=C:\Users\Alice Smith\Model Weights\best.pth"
            ],
            startInfo.ArgumentList);
    }

    [Fact]
    public void PythonWorkerPool_CreateWorker_ForwardsConfigDefaultsAndArguments()
    {
        var env = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/usr/bin/python3"],
            pathEnv: "/usr/bin");

        var config = new WorkerConfig
        {
            Name = "LLM",
            PythonScriptPath = "/srv/my workers/llm worker.py",
            Arguments = ["--type", "llm", "--threads 4"]
        };

        using var worker = PythonWorkerPool.CreateWorker(config, env);
        var startInfo = worker.BuildProcessStartInfo(8088);

        Assert.Equal("/usr/bin/python3", startInfo.FileName);
        Assert.Equal(
            ["-u", "/srv/my workers/llm worker.py", "--port", "8088", "--type", "llm", "--threads", "4"],
            startInfo.ArgumentList);
    }

    [Fact]
    public void Resolve_WindowsDriveRoot_DoesNotDoubleBackslash()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\.venv\Scripts\python.exe"]);

        var resolved = PythonExecutableResolver.Resolve("python", @"C:\tts_worker.py", env);

        Assert.Equal(@"C:\.venv\Scripts\python.exe", resolved);
    }

    [Fact]
    public void BuildProcessStartInfo_EqualsFlagWithQuotedSpaces_DoesNotRetainLiteralQuotes()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Python313\python.exe"],
            pathEnv: @"C:\Python313");

        using var worker = new PythonWorker(@"C:\workers\infer.py", "python", "TTS", env)
            .WithArgument(@"--config=""C:\Users\Alice Smith\My Configs\app config.json""");

        var startInfo = worker.BuildProcessStartInfo(0);

        Assert.Equal(
            ["-u", @"C:\workers\infer.py", @"--config=C:\Users\Alice Smith\My Configs\app config.json"],
            startInfo.ArgumentList);
    }

    [Fact]
    public void BuildProcessStartInfo_PreservesApostrophesJsonTrailingBackslashesAndEmptyArgs()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Python313\python.exe"],
            pathEnv: @"C:\Python313");

        using var worker = new PythonWorker(@"C:\workers\infer.py", "python", "TTS", env)
            .WithArgument("--name=O'Brien")
            .WithArgument("--prompt=Alice's voice")
            .WithArgument("""--json={"a": 1}""")
            .WithArgument(@"--dir ""C:\My Folder\\"" --mode fast")
            .WithArgument(@"--posix 'C:\Single Folder\' --flag")
            .WithArgument("--empty")
            .WithArgument("");

        var startInfo = worker.BuildProcessStartInfo(0);

        Assert.Equal(
            [
                "-u",
                @"C:\workers\infer.py",
                "--name=O'Brien",
                "--prompt=Alice's voice",
                """--json={"a": 1}""",
                "--dir",
                @"C:\My Folder\",
                "--mode",
                "fast",
                "--posix",
                @"C:\Single Folder\",
                "--flag",
                "--empty",
                ""
            ],
            startInfo.ArgumentList);
    }

    [Fact]
    public void BuildProcessStartInfo_RelativeScriptAndExecutable_NormalizedToFullPaths()
    {
        var winEnv = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"venv\Scripts\python.exe"],
            currentDirectory: @"C:\repo");

        using var winWorker = new PythonWorker(@"workers\tts_worker.py", @"venv\Scripts\python.exe", "TTS", winEnv);
        var winStartInfo = winWorker.BuildProcessStartInfo(0);

        Assert.Equal(@"C:\repo\venv\Scripts\python.exe", winStartInfo.FileName);
        Assert.Equal(@"C:\repo\workers", winStartInfo.WorkingDirectory);
        Assert.Equal(["-u", @"C:\repo\workers\tts_worker.py"], winStartInfo.ArgumentList);

        var unixEnv = CreateMockEnv(
            OSPlatform.Linux,
            files: [".venv/bin/python3"],
            currentDirectory: "/srv/repo");

        using var unixWorker = new PythonWorker("workers/tts_worker.py", ".venv/bin/python3", "TTS", unixEnv);
        var unixStartInfo = unixWorker.BuildProcessStartInfo(0);

        Assert.Equal("/srv/repo/.venv/bin/python3", unixStartInfo.FileName);
        Assert.Equal("/srv/repo/workers", unixStartInfo.WorkingDirectory);
        Assert.Equal(["-u", "/srv/repo/workers/tts_worker.py"], unixStartInfo.ArgumentList);
    }

    [Fact]
    public void Resolve_Unix_RemapsWindowsPythonExePaths_AndChecksExecutableBits()
    {
        var scriptsEnv = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/opt/myvenv/bin/python3", "/usr/bin/python3"],
            pathEnv: "/usr/bin");

        Assert.Equal(
            "/opt/myvenv/bin/python3",
            PythonExecutableResolver.Resolve("/opt/myvenv/Scripts/python.exe", "/srv/app.py", scriptsEnv));
        Assert.Equal(
            "/opt/myvenv/bin/python3",
            PythonExecutableResolver.Resolve(@"/opt/myvenv\Scripts\python.exe", "/srv/app.py", scriptsEnv));

        var flatEnv = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/py313/bin/python", "/opt/homebrew/bin/python3"]);

        Assert.Equal(
            "/opt/py313/bin/python",
            PythonExecutableResolver.Resolve("/opt/py313/python.exe", "/srv/app.py", flatEnv));
        Assert.Equal(
            "/opt/homebrew/bin/python3",
            PythonExecutableResolver.Resolve("python.exe", "/srv/app.py", flatEnv));
        Assert.Equal(
            "/opt/homebrew/bin/python3",
            PythonExecutableResolver.Resolve(@"D:\Deploy\Python313\Scripts\python.exe", "/srv/app.py", flatEnv));

        // Unix IsExecutable filter skips non-executable candidates
        var nonExecSet = new HashSet<string>(["/usr/local/bin/python3", "/usr/bin/python3"], StringComparer.Ordinal);
        var execOnlySet = new HashSet<string>(["/usr/bin/python3"], StringComparer.Ordinal);
        var execCheckedEnv = new PythonResolutionEnvironment
        {
            Platform = OSPlatform.Linux,
            FileExists = nonExecSet.Contains,
            DirectoryExists = _ => false,
            IsExecutable = execOnlySet.Contains,
            GetEnvironmentVariable = k => k == "PATH" ? "/usr/local/bin:/usr/bin" : null,
            CurrentDirectory = "/work",
            BaseDirectory = "/app"
        };

        Assert.Equal("/usr/bin/python3", PythonExecutableResolver.Resolve("python", "/srv/app.py", execCheckedEnv));
    }

    [Fact]
    public void Resolve_Windows_HandlesBarePython3_AndSkipsExtensionlessPosixWrappers()
    {
        // Bare "python3" on Windows honors VIRTUAL_ENV and .venv
        var venvEnv = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\envs\demo\Scripts\python.exe"],
            virtualEnv: @"C:\envs\demo");

        Assert.Equal(
            @"C:\envs\demo\Scripts\python.exe",
            PythonExecutableResolver.Resolve("python3", @"C:\workers\app.py", venvEnv));

        // Windows PATH skips extensionless Git Bash wrapper and prefers .exe over .cmd/.bat
        var pathEnv = CreateMockEnv(
            OSPlatform.Windows,
            files:
            [
                @"C:\Git\usr\bin\python3",
                @"C:\Git\usr\bin\python",
                @"C:\Shims\python3.cmd",
                @"C:\Python313\python.exe"
            ],
            pathEnv: @"C:\Git\usr\bin;C:\Shims;C:\Python313");

        Assert.Equal(
            @"C:\Python313\python.exe",
            PythonExecutableResolver.Resolve("python3", @"C:\workers\app.py", pathEnv));
        Assert.Equal(
            @"C:\Python313\python.exe",
            PythonExecutableResolver.Resolve("python", @"C:\workers\app.py", pathEnv));

        // Falls back to .cmd when no .exe exists
        var cmdOnlyEnv = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Git\usr\bin\python", @"C:\Shims\python.cmd"],
            pathEnv: @"C:\Git\usr\bin;C:\Shims");

        Assert.Equal(
            @"C:\Shims\python.cmd",
            PythonExecutableResolver.Resolve("python", @"C:\workers\app.py", cmdOnlyEnv));
    }

    [Fact]
    public void TrimTrailingSeparators_PreservesUnixBackslashAndRootSlash()
    {
        Assert.Equal("/", PythonExecutableResolver.TrimTrailingSeparators("/", isWindows: false));
        Assert.Equal("/", PythonExecutableResolver.TrimTrailingSeparators("///", isWindows: false));
        Assert.Equal(@"/opt/dir\", PythonExecutableResolver.TrimTrailingSeparators(@"/opt/dir\", isWindows: false));
        Assert.Equal(@"/opt/dir\", PythonExecutableResolver.TrimTrailingSeparators(@"/opt/dir\/", isWindows: false));
        Assert.Equal(@"C:\", PythonExecutableResolver.TrimTrailingSeparators(@"C:\", isWindows: true));
        Assert.Equal(@"C:\", PythonExecutableResolver.TrimTrailingSeparators(@"C:\\", isWindows: true));
    }

    [Fact]
    public async Task StartAsync_RetryFailure_DoesNotDisposeWorkerOrHttpClient_AndDisablesProxy()
    {
        var missingScript = Path.Combine(Path.GetTempPath(), $"missing-worker-{Guid.NewGuid():N}.py");
        using var worker = new PythonWorker(missingScript, "python", "RetryTest");

        Assert.False(worker.HttpClientUseProxy);

        // Multi-attempt startup failure must NOT call Dispose() or dispose _httpClient
        var ex = await Assert.ThrowsAsync<PythonWorkerException>(() =>
            worker.StartAsync(port: 0, maxRetries: 2, retryDelay: TimeSpan.Zero));
        Assert.IsType<FileNotFoundException>(ex.InnerException);
        Assert.False(worker.IsDisposed);

        // Calling SetGlobalAsync must report not-started (InvalidOperationException), NOT ObjectDisposedException
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.SetGlobalAsync("k", "v"));

        // A subsequent StartAsync retry still works (does not throw ObjectDisposedException)
        await Assert.ThrowsAsync<PythonWorkerException>(() =>
            worker.StartAsync(port: 0, maxRetries: 1, retryDelay: TimeSpan.Zero));
        Assert.False(worker.IsDisposed);

        // Explicit Dispose marks worker disposed
        worker.Dispose();
        Assert.True(worker.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => worker.SetGlobalAsync("k", "v"));
    }

    [Fact]
    public void PythonWorkerPool_RestartWorkerAsync_ReturnsRestartedWorkerTask()
    {
        var method = typeof(PythonWorkerPool).GetMethod(nameof(PythonWorkerPool.RestartWorkerAsync));
        Assert.NotNull(method);
        Assert.Equal(typeof(Task<PythonWorker>), method!.ReturnType);
    }
}
