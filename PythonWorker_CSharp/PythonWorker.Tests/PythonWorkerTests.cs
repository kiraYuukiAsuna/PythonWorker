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

        string GetFullPath(string path, string root)
        {
            if ((platform == OSPlatform.Windows) == OperatingSystem.IsWindows())
                return Path.GetFullPath(path, root);
            if (platform == OSPlatform.Windows)
                return path.Contains(@":\") ? path : $@"{root}\{path}";
            return path.StartsWith('/') ? path : $"{root}/{path}";
        }

        return new PythonResolutionEnvironment
        {
            Platform = platform,
            GetFullPath = GetFullPath,
            FileExists = fileSet.Contains,
            IsExecutable = _ => true,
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
    public void PublicDefaults_UseNullForAutoDiscoveryAndRejectWhitespace()
    {
        var ctor = typeof(PythonWorker).GetConstructor([typeof(string), typeof(string), typeof(string)]);
        Assert.NotNull(ctor);

        var parameters = ctor!.GetParameters();
        Assert.Null(parameters[1].DefaultValue);
        Assert.Null(parameters[2].DefaultValue);

        var config = new WorkerConfig();
        Assert.Null(config.PythonExecutable);

        Assert.Throws<ArgumentException>(() => new PythonWorker("worker.py", pythonExecutable: " "));
        Assert.Throws<ArgumentException>(() => new PythonWorker("worker.py", workerName: ""));
        Assert.Throws<ArgumentException>(() => PythonExecutableResolver.Resolve(" "));
    }

    [Fact]
    public void Resolve_ExplicitCommandName_SearchesPathWithoutAutoDiscovery()
    {
        var env = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/srv/worker/.venv/bin/python3", "/usr/bin/python"],
            pathEnv: "/usr/bin");

        Assert.Equal("/srv/worker/.venv/bin/python3", PythonExecutableResolver.Resolve(null, "/srv/worker/app.py", env));
        Assert.Equal("/usr/bin/python", PythonExecutableResolver.Resolve("python", "/srv/worker/app.py", env));
    }

    [Fact]
    public void Resolve_Windows_FindsScriptsPythonExeInLocalVenv()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\workers\.venv\Scripts\python.exe", @"C:\Python313\python.exe"],
            pathEnv: @"C:\Python313");

        var resolved = PythonExecutableResolver.Resolve(null, @"C:\workers\tts_worker.py", env);

        Assert.Equal(@"C:\workers\.venv\Scripts\python.exe", resolved);
    }

    [Fact]
    public void Resolve_Windows_FindsPythonExeOnPath()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Python313\python.exe"],
            pathEnv: @"C:\Windows\System32;""C:\Python313""");

        var resolved = PythonExecutableResolver.Resolve(null, @"C:\workers\tts_worker.py", env);

        Assert.Equal(@"C:\Python313\python.exe", resolved);
    }

    [Fact]
    public void Resolve_Windows_ReportsMissingInterpreter()
    {
        var env = CreateMockEnv(OSPlatform.Windows);

        Assert.Throws<FileNotFoundException>(() =>
            PythonExecutableResolver.Resolve(null, @"C:\workers\tts_worker.py", env));
    }

    [Fact]
    public void Resolve_SkipsMalformedPathEntries()
    {
        var fileSet = new HashSet<string>([@"C:\Python313\python.exe"], StringComparer.OrdinalIgnoreCase);
        var env = new PythonResolutionEnvironment
        {
            Platform = OSPlatform.Windows,
            GetFullPath = (path, root) =>
            {
                if (path.Contains("bad"))
                    throw new ArgumentException("malformed path");
                return path.Contains(@":\") ? path : $@"{root}\{path}";
            },
            FileExists = fileSet.Contains,
            DirectoryExists = _ => false,
            IsExecutable = _ => true,
            GetEnvironmentVariable = key => key == "PATH" ? @"C:\bad;C:\Python313" : null,
            CurrentDirectory = @"C:\work",
            BaseDirectory = @"C:\app"
        };

        Assert.Equal(@"C:\Python313\python.exe", PythonExecutableResolver.Resolve(null, @"C:\workers\app.py", env));
    }

    [Fact]
    public void Resolve_MacOS_PrefersBinPython3OverBinPython()
    {
        var env = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/worker/bin/python", "/opt/worker/bin/python3", "/usr/bin/python3"]);

        var resolved = PythonExecutableResolver.Resolve(null, "/opt/worker/tts_worker.py", env);

        Assert.Equal("/opt/worker/bin/python3", resolved);
    }

    [Fact]
    public void Resolve_MacOS_FallsBackToBinPythonWhenPython3MissingInLocalDir()
    {
        var env = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/worker/bin/python"]);

        var resolved = PythonExecutableResolver.Resolve(null, "/opt/worker/tts_worker.py", env);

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
            PythonExecutableResolver.Resolve(null, "/opt/worker/tts_worker.py", pathEnv));

        var homebrewEnv = CreateMockEnv(
            OSPlatform.OSX,
            files: ["/opt/homebrew/bin/python3"],
            pathEnv: "");

        Assert.Equal(
            "/opt/homebrew/bin/python3",
            PythonExecutableResolver.Resolve(null, "/opt/worker/tts_worker.py", homebrewEnv));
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
            PythonExecutableResolver.Resolve(null, "/srv/worker/app.py", venvEnv));

        var pythonOnlyOnPath = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/usr/local/bin/python"],
            pathEnv: "/usr/bin:/usr/local/bin");

        Assert.Equal(
            "/usr/local/bin/python",
            PythonExecutableResolver.Resolve(null, "/srv/worker/app.py", pythonOnlyOnPath));

        var missingEnv = CreateMockEnv(OSPlatform.Linux, pathEnv: "/usr/bin");
        Assert.Throws<FileNotFoundException>(() =>
            PythonExecutableResolver.Resolve(null, "/srv/worker/app.py", missingEnv));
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
        using var worker = new PythonWorker(scriptPath, null, "TTS", env)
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
    public void BuildProcessStartInfo_Windows_ForwardsEachArgumentVerbatim()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Program Files\Python313\python.exe"],
            pathEnv: @"C:\Program Files\Python313");

        const string scriptPath = @"C:\Users\Alice Smith\Workers\infer worker.py";
        using var worker = new PythonWorker(scriptPath, null, "TTS", env)
            .WithArgument("--name Foo")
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
                "--name Foo",
                @"--config ""C:\Users\Alice Smith\My Configs\app config.json""",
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
            Arguments = ["--type", "llm", "--threads", "4"]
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

        var resolved = PythonExecutableResolver.Resolve(null, @"C:\tts_worker.py", env);

        Assert.Equal(@"C:\.venv\Scripts\python.exe", resolved);
    }

    [Fact]
    public void BuildProcessStartInfo_EqualsFlagWithQuotedSpaces_RetainsLiteralQuotes()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Python313\python.exe"],
            pathEnv: @"C:\Python313");

        using var worker = new PythonWorker(@"C:\workers\infer.py", null, "TTS", env)
            .WithArgument(@"--config=""C:\Users\Alice Smith\My Configs\app config.json""");

        var startInfo = worker.BuildProcessStartInfo(0);

        Assert.Equal(
            ["-u", @"C:\workers\infer.py", @"--config=""C:\Users\Alice Smith\My Configs\app config.json"""],
            startInfo.ArgumentList);
    }

    [Fact]
    public void BuildProcessStartInfo_PreservesApostrophesJsonTrailingBackslashesAndEmptyArgs()
    {
        var env = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Python313\python.exe"],
            pathEnv: @"C:\Python313");

        using var worker = new PythonWorker(@"C:\workers\infer.py", null, "TTS", env)
            .WithArgument("--name=O'Brien")
            .WithArgument("--prompt=Alice's voice")
            .WithArgument("""--json={"a": 1}""")
            .WithArgument("--dir")
            .WithArgument(@"C:\My Folder\")
            .WithArgument("--mode")
            .WithArgument("fast")
            .WithArgument("--posix")
            .WithArgument(@"C:\Single Folder\")
            .WithArgument("--flag")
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
            files: [@"C:\repo\venv\Scripts\python.exe"],
            currentDirectory: @"C:\repo");

        using var winWorker = new PythonWorker(@"workers\tts_worker.py", @"venv\Scripts\python.exe", "TTS", winEnv);
        var winStartInfo = winWorker.BuildProcessStartInfo(0);

        Assert.Equal(@"C:\repo\venv\Scripts\python.exe", winStartInfo.FileName);
        Assert.Equal(@"C:\repo\workers", winStartInfo.WorkingDirectory);
        Assert.Equal(["-u", @"C:\repo\workers\tts_worker.py"], winStartInfo.ArgumentList);

        var unixEnv = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/srv/repo/.venv/bin/python3"],
            currentDirectory: "/srv/repo");

        using var unixWorker = new PythonWorker("workers/tts_worker.py", ".venv/bin/python3", "TTS", unixEnv);
        var unixStartInfo = unixWorker.BuildProcessStartInfo(0);

        Assert.Equal("/srv/repo/.venv/bin/python3", unixStartInfo.FileName);
        Assert.Equal("/srv/repo/workers", unixStartInfo.WorkingDirectory);
        Assert.Equal(["-u", "/srv/repo/workers/tts_worker.py"], unixStartInfo.ArgumentList);
    }

    [Fact]
    public void Resolve_Unix_NeverSubstitutesAnotherInterpreterForAnExplicitPath()
    {
        var scriptsEnv = CreateMockEnv(
            OSPlatform.Linux,
            files: ["/opt/myvenv/bin/python3", "/usr/bin/python3"],
            pathEnv: "/usr/bin");

        foreach (var path in new[] { "/opt/myvenv/Scripts/python.exe", @"D:\Deploy\python.exe",
                     "python.exe", "/missing/bin/python3", "missing" })
            Assert.Throws<FileNotFoundException>(() =>
                PythonExecutableResolver.Resolve(path, "/srv/app.py", scriptsEnv));
    }

    [Fact]
    public void Resolve_Unix_SkipsNonExecutableCandidates()
    {
        var nonExecSet = new HashSet<string>(["/usr/local/bin/python3", "/usr/bin/python3"], StringComparer.Ordinal);
        var execOnlySet = new HashSet<string>(["/usr/bin/python3"], StringComparer.Ordinal);
        var execCheckedEnv = new PythonResolutionEnvironment
        {
            Platform = OSPlatform.Linux,
            GetFullPath = (path, _) => path,
            FileExists = nonExecSet.Contains,
            DirectoryExists = _ => false,
            IsExecutable = execOnlySet.Contains,
            GetEnvironmentVariable = k => k == "PATH" ? "/usr/local/bin:/usr/bin" : null,
            CurrentDirectory = "/work",
            BaseDirectory = "/app"
        };

        Assert.Equal("/usr/bin/python3", PythonExecutableResolver.Resolve(null, "/srv/app.py", execCheckedEnv));
    }

    [Fact]
    public void Resolve_Windows_UsesNativeExecutablesOnly()
    {
        var venvEnv = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\envs\demo\Scripts\python.exe"],
            virtualEnv: @"C:\envs\demo");

        Assert.Equal(
            @"C:\envs\demo\Scripts\python.exe",
            PythonExecutableResolver.Resolve(null, @"C:\workers\app.py", venvEnv));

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

        Assert.Throws<FileNotFoundException>(() =>
            PythonExecutableResolver.Resolve("python3", @"C:\workers\app.py", pathEnv));
        Assert.Equal(
            @"C:\Python313\python.exe",
            PythonExecutableResolver.Resolve(null, @"C:\workers\app.py", pathEnv));
        Assert.Equal(
            @"C:\Python313\python.exe",
            PythonExecutableResolver.Resolve("python", @"C:\workers\app.py", pathEnv));

        var cmdOnlyEnv = CreateMockEnv(
            OSPlatform.Windows,
            files: [@"C:\Git\usr\bin\python", @"C:\Shims\python.cmd"],
            pathEnv: @"C:\Git\usr\bin;C:\Shims");

        Assert.Throws<FileNotFoundException>(() =>
            PythonExecutableResolver.Resolve(null, @"C:\workers\app.py", cmdOnlyEnv));
        Assert.Throws<FileNotFoundException>(() =>
            PythonExecutableResolver.Resolve(@"C:\Shims\python.cmd", @"C:\workers\app.py", cmdOnlyEnv));
        Assert.Throws<FileNotFoundException>(() =>
            PythonExecutableResolver.Resolve("C:python.exe", @"C:\workers\app.py", pathEnv));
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
    public async Task WithGlobals_And_SetGlobalsAsync_RejectInvalidKeysAtomically()
    {
        using var worker = new PythonWorker("worker.py");
        Assert.Throws<ArgumentException>(() =>
            worker.WithGlobals(new Dictionary<string, object> { ["valid"] = 1, [" "] = 2 }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            worker.SetGlobalsAsync(new Dictionary<string, object> { ["valid"] = 1, [""] = 2 }));
    }

    [Fact]
    public async Task RegisterWorkerAsync_ValidatesNullArgumentsAndGlobals()
    {
        using var pool = new PythonWorkerPool();
        await Assert.ThrowsAsync<ArgumentNullException>(() => pool.RegisterWorkerAsync(new WorkerConfig
        {
            Name = "bad-args",
            PythonScriptPath = "worker.py",
            Arguments = null!
        }));
        await Assert.ThrowsAsync<ArgumentNullException>(() => pool.RegisterWorkerAsync(new WorkerConfig
        {
            Name = "bad-globals",
            PythonScriptPath = "worker.py",
            Globals = null!
        }));
    }

    [Fact]
    public async Task StartAsync_RetryFailure_DoesNotDisposeWorkerOrHttpClient_AndDisablesProxy()
    {
        var missingScript = Path.Combine(Path.GetTempPath(), $"missing-worker-{Guid.NewGuid():N}.py");
        using var worker = new PythonWorker(missingScript, workerName: "RetryTest");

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
}
