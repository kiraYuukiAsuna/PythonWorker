using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PythonWorkerManager
{
    /// <summary>
    /// Python Worker客户端 - 跨平台HTTP通信方案
    /// 负责启动Python进程、管理通信、调用Python函数
    /// </summary>
    public class PythonWorker : IDisposable
    {
        private Process? _pythonProcess;
        private readonly HttpClientHandler _httpClientHandler;
        private readonly HttpClient _httpClient;
        private string _baseUrl = string.Empty;
        private readonly string _pythonScriptPath;
        private readonly string _pythonExecutable;
        private readonly PythonResolutionEnvironment? _resolutionEnvironment;
        private readonly List<string> _additionalArgs;
        private readonly Dictionary<string, object> _globalVariables;
        private bool _isDisposed;

        private static readonly TimeSpan StartupPortTimeout = TimeSpan.FromSeconds(60);

        internal bool IsDisposed => _isDisposed;
        internal bool HttpClientUseProxy => _httpClientHandler.UseProxy;

        /// <summary>
        /// Worker名称
        /// </summary>
        public string WorkerName { get; }

        /// <summary>
        /// Worker监听的端口号
        /// </summary>
        public int Port { get; private set; }

        /// <summary>
        /// Worker是否健康
        /// </summary>
        public bool IsHealthy { get; private set; }

        /// <summary>
        /// 创建Python Worker实例
        /// </summary>
        /// <param name="pythonScriptPath">Python脚本路径</param>
        /// <param name="pythonExecutable">Python可执行文件路径(默认"python")</param>
        /// <param name="workerName">Worker名称(可选,默认使用脚本文件名)</param>
        public PythonWorker(string pythonScriptPath, string pythonExecutable = "python", string workerName = "")
            : this(pythonScriptPath, pythonExecutable, workerName, null)
        {
        }

        internal PythonWorker(
            string pythonScriptPath,
            string pythonExecutable,
            string workerName,
            PythonResolutionEnvironment? resolutionEnvironment)
        {
            _pythonScriptPath = pythonScriptPath ?? throw new ArgumentNullException(nameof(pythonScriptPath));
            WorkerName = workerName == "" ? Path.GetFileNameWithoutExtension(pythonScriptPath) : workerName;
            _pythonExecutable = pythonExecutable;
            _resolutionEnvironment = resolutionEnvironment;
            _additionalArgs = new List<string>();
            _globalVariables = new Dictionary<string, object>();

            _httpClientHandler = new HttpClientHandler
            {
                UseProxy = false
            };
            _httpClient = new HttpClient(_httpClientHandler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromMinutes(5) // 长超时时间,适合深度学习模型
            };
        }

        /// <summary>
        /// 获取一个可用的端口号
        /// </summary>
        /// <param name="startPort">起始端口号(默认5000)</param>
        /// <param name="endPort">结束端口号(默认65535)</param>
        /// <returns>可用的端口号</returns>
        /// <exception cref="InvalidOperationException">如果在范围内找不到可用端口</exception>
        public static int GetAvailablePort(int startPort = 5000, int endPort = 65535)
        {
            // 方法1: 让系统自动分配端口
            if (startPort == 0)
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var assignedPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
                return assignedPort;
            }

            // 方法2: 在指定范围内查找可用端口
            if (startPort < 1 || startPort > 65535)
                throw new ArgumentException("起始端口必须在1-65535之间", nameof(startPort));

            if (endPort < startPort || endPort > 65535)
                throw new ArgumentException("结束端口必须大于起始端口且不超过65535", nameof(endPort));

            for (int port = startPort; port <= endPort; port++)
            {
                try
                {
                    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                    return port;
                }
                catch (SocketException)
                {
                    // 端口被占用,继续尝试下一个
                    continue;
                }
            }

            throw new InvalidOperationException($"在端口范围 {startPort}-{endPort} 内未找到可用端口");
        }

        /// <summary>
        /// 添加额外的Python脚本参数
        /// </summary>
        /// <param name="arg">参数字符串</param>
        /// <returns>返回自身以支持链式调用</returns>
        public PythonWorker WithArgument(string arg)
        {
            _additionalArgs.Add(arg);
            return this;
        }

        /// <summary>
        /// 设置全局变量(链式调用)
        /// </summary>
        /// <param name="name">变量名</param>
        /// <param name="value">变量值</param>
        /// <returns>返回自身以支持链式调用</returns>
        public PythonWorker WithGlobal(string name, object value)
        {
            _globalVariables[name] = value;
            return this;
        }

        /// <summary>
        /// 批量设置全局变量(链式调用)
        /// </summary>
        /// <param name="globals">全局变量字典</param>
        /// <returns>返回自身以支持链式调用</returns>
        public PythonWorker WithGlobals(Dictionary<string, object> globals)
        {
            foreach (var kv in globals)
            {
                _globalVariables[kv.Key] = kv.Value;
            }
            return this;
        }

        /// <summary>
        /// 设置单个全局变量(需要Worker已启动)
        /// </summary>
        /// <param name="name">变量名</param>
        /// <param name="value">变量值</param>
        public async Task SetGlobalAsync(string name, object value)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(PythonWorker));
            }

            if (string.IsNullOrEmpty(_baseUrl))
            {
                throw new InvalidOperationException("Worker还未启动,请先调用StartAsync()");
            }

            var request = new { name, value };
            var json = JsonSerializer.Serialize(request);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            try
            {
                var response = await _httpClient.PostAsync($"{_baseUrl}/set_global", content);
                var responseText = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    throw new PythonWorkerException($"设置全局变量 '{name}' 失败: {responseText}");
                }
            }
            catch (HttpRequestException ex)
            {
                throw new PythonWorkerException($"无法与Python Worker通信: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 批量设置全局变量(需要Worker已启动)
        /// </summary>
        /// <param name="globals">全局变量字典</param>
        public async Task SetGlobalsAsync(Dictionary<string, object> globals)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(PythonWorker));
            }

            if (string.IsNullOrEmpty(_baseUrl))
            {
                throw new InvalidOperationException("Worker还未启动,请先调用StartAsync()");
            }

            var json = JsonSerializer.Serialize(globals);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            try
            {
                var response = await _httpClient.PostAsync($"{_baseUrl}/set_globals", content);
                var responseText = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    throw new PythonWorkerException($"批量设置全局变量失败: {responseText}");
                }

                Console.WriteLine($"已设置 {globals.Count} 个全局变量");
            }
            catch (HttpRequestException ex)
            {
                throw new PythonWorkerException($"无法与Python Worker通信: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 启动Python Worker进程
        /// </summary>
        /// <param name="port">指定端口(0表示自动分配)</param>
        /// <param name="maxRetries">最大重试次数</param>
        public Task StartAsync(int port = 0, int maxRetries = 3)
            => StartAsync(port, maxRetries, TimeSpan.FromSeconds(2));

        internal async Task StartAsync(int port, int maxRetries, TimeSpan retryDelay)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(PythonWorker));
            }

            if (maxRetries < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRetries), "最大重试次数必须大于等于1");
            }

            for (int retry = 0; retry < maxRetries; retry++)
            {
                try
                {
                    await StartProcessAsync(port);
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"启动尝试 {retry + 1}/{maxRetries} 失败: {ex.Message}");
                    CleanupProcess(); // 清理之前的进程，但保留 _httpClient 且不标记 _isDisposed

                    if (retry < maxRetries - 1)
                    {
                        if (retryDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(retryDelay);
                        }
                    }
                    else
                    {
                        throw new PythonWorkerException($"无法启动Worker '{WorkerName}',已重试{maxRetries}次", ex);
                    }
                }
            }
        }

        /// <summary>
        /// 内部方法:构建Python进程启动信息
        /// </summary>
        internal ProcessStartInfo BuildProcessStartInfo(int port)
        {
            var env = _resolutionEnvironment ?? new PythonResolutionEnvironment();
            var normalizedScriptPath = PythonExecutableResolver.NormalizeFullPath(_pythonScriptPath, env);
            var resolvedExecutable = PythonExecutableResolver.Resolve(
                _pythonExecutable,
                normalizedScriptPath,
                env);

            var workingDirectory = PythonExecutableResolver.GetDirectoryName(normalizedScriptPath, env.IsWindows);
            if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                workingDirectory = env.CurrentDirectory;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = resolvedExecutable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory
            };

            startInfo.ArgumentList.Add("-u");
            startInfo.ArgumentList.Add(normalizedScriptPath);
            if (port > 0)
            {
                startInfo.ArgumentList.Add("--port");
                startInfo.ArgumentList.Add(port.ToString());
            }

            foreach (var arg in _additionalArgs)
            {
                AddAdditionalArguments(startInfo.ArgumentList, arg);
            }

            return startInfo;
        }

        private static void AddAdditionalArguments(IList<string> argumentList, string rawArg)
        {
            if (rawArg is null)
            {
                return;
            }

            if (rawArg.Length == 0)
            {
                argumentList.Add(string.Empty);
                return;
            }

            var trimmed = rawArg.Trim();
            if (trimmed.Length == 0 || !trimmed.StartsWith('-'))
            {
                argumentList.Add(rawArg);
                return;
            }

            var firstWhitespaceIndex = FindFirstWhitespaceIndex(trimmed);
            var equalsIndex = trimmed.IndexOf('=');

            // Single token without whitespace (e.g. "--verbose", "--name=O'Brien", "--json={\"a\":1}", "--key=\"value\"").
            if (firstWhitespaceIndex < 0)
            {
                if (equalsIndex > 0
                    && IsWrappedInBalancedQuotes(trimmed[(equalsIndex + 1)..])
                    && TrySplitCommandLineArguments(trimmed, out var singleTokens))
                {
                    foreach (var token in singleTokens)
                    {
                        argumentList.Add(token);
                    }
                }
                else
                {
                    argumentList.Add(trimmed);
                }

                return;
            }

            // Preserve backwards compatibility with callers passing "--key=\"value with spaces\""
            // or "--key=\"value\" --other val" in one WithArgument call, while keeping single-token
            // values containing apostrophes or JSON (e.g. "--prompt=Alice's voice", "--json={\"a\": 1}",
            // "--checkpoint=C:\\My Path\\best.pth") completely intact.
            if (equalsIndex > 0 && equalsIndex < firstWhitespaceIndex)
            {
                var valuePart = trimmed[(equalsIndex + 1)..];
                if (StartsWithBalancedQuotedSegment(valuePart)
                    && TrySplitCommandLineArguments(trimmed, out var eqTokens))
                {
                    foreach (var token in eqTokens)
                    {
                        argumentList.Add(token);
                    }
                }
                else
                {
                    argumentList.Add(rawArg);
                }

                return;
            }

            // Multi-token CLI string starting with a flag (e.g. "--port 5050", "--dir \"C:\\My Folder\\\\\" --mode fast").
            if (TrySplitCommandLineArguments(trimmed, out var multiTokens))
            {
                foreach (var token in multiTokens)
                {
                    argumentList.Add(token);
                }
            }
            else
            {
                argumentList.Add(rawArg);
            }
        }

        private static int FindFirstWhitespaceIndex(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsWhiteSpace(value[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        private static bool IsWrappedInBalancedQuotes(string value)
        {
            if (value.Length < 2 || (value[0] != '"' && value[0] != '\''))
            {
                return false;
            }

            return FindMatchingQuoteEnd(value, 0) == value.Length - 1;
        }

        private static bool StartsWithBalancedQuotedSegment(string value)
        {
            if (value.Length < 2 || (value[0] != '"' && value[0] != '\''))
            {
                return false;
            }

            var closeIdx = FindMatchingQuoteEnd(value, 0);
            if (closeIdx < 0)
            {
                return false;
            }

            if (closeIdx == value.Length - 1)
            {
                return true;
            }

            return char.IsWhiteSpace(value[closeIdx + 1])
                && TrySplitCommandLineArguments(value[(closeIdx + 1)..], out _);
        }

        private static int FindMatchingQuoteEnd(string value, int openQuoteIndex)
        {
            var quote = value[openQuoteIndex];
            if (quote == '\'')
            {
                // Inside single quotes, backslashes are literal per POSIX shell rules.
                return value.IndexOf('\'', openQuoteIndex + 1);
            }

            for (var i = openQuoteIndex + 1; i < value.Length; i++)
            {
                var c = value[i];
                if (c == '\\')
                {
                    var backslashCount = 0;
                    while (i + backslashCount < value.Length && value[i + backslashCount] == '\\')
                    {
                        backslashCount++;
                    }

                    if (i + backslashCount < value.Length && value[i + backslashCount] == '"')
                    {
                        if (backslashCount % 2 == 1)
                        {
                            i += backslashCount;
                        }
                        else
                        {
                            return i + backslashCount;
                        }
                    }
                    else
                    {
                        i += backslashCount - 1;
                    }
                }
                else if (c == '"')
                {
                    return i;
                }
            }

            return -1;
        }

        internal static List<string> SplitCommandLineArguments(string commandLine)
        {
            TrySplitCommandLineArguments(commandLine, out var tokens);
            return tokens;
        }

        internal static bool TrySplitCommandLineArguments(string commandLine, out List<string> tokens)
        {
            tokens = new List<string>();
            var current = new StringBuilder();
            var quoteChar = '\0';
            var hasToken = false;

            for (var i = 0; i < commandLine.Length; i++)
            {
                var c = commandLine[i];

                if (quoteChar == '\'')
                {
                    // Inside single quotes, backslashes are literal per POSIX shell rules.
                    if (c == '\'')
                    {
                        quoteChar = '\0';
                    }
                    else
                    {
                        current.Append(c);
                    }
                }
                else if (quoteChar == '"')
                {
                    if (c == '\\')
                    {
                        var backslashCount = 0;
                        while (i + backslashCount < commandLine.Length && commandLine[i + backslashCount] == '\\')
                        {
                            backslashCount++;
                        }

                        if (i + backslashCount < commandLine.Length && commandLine[i + backslashCount] == '"')
                        {
                            current.Append('\\', backslashCount / 2);
                            if (backslashCount % 2 == 1)
                            {
                                current.Append('"');
                                i += backslashCount;
                            }
                            else
                            {
                                i += backslashCount - 1;
                            }
                        }
                        else
                        {
                            current.Append('\\', backslashCount);
                            i += backslashCount - 1;
                        }
                    }
                    else if (c == '"')
                    {
                        quoteChar = '\0';
                    }
                    else
                    {
                        current.Append(c);
                    }
                }
                else if (char.IsWhiteSpace(c))
                {
                    if (hasToken)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        hasToken = false;
                    }
                }
                else if (c == '\\')
                {
                    var backslashCount = 0;
                    while (i + backslashCount < commandLine.Length && commandLine[i + backslashCount] == '\\')
                    {
                        backslashCount++;
                    }

                    if (i + backslashCount < commandLine.Length && commandLine[i + backslashCount] == '"')
                    {
                        current.Append('\\', backslashCount / 2);
                        if (backslashCount % 2 == 1)
                        {
                            current.Append('"');
                            i += backslashCount;
                        }
                        else
                        {
                            i += backslashCount - 1;
                        }
                    }
                    else
                    {
                        current.Append('\\', backslashCount);
                        i += backslashCount - 1;
                    }

                    hasToken = true;
                }
                else if (c is '"' or '\'')
                {
                    quoteChar = c;
                    hasToken = true;
                }
                else
                {
                    current.Append(c);
                    hasToken = true;
                }
            }

            if (hasToken)
            {
                tokens.Add(current.ToString());
            }

            return quoteChar == '\0';
        }

        /// <summary>
        /// 内部方法:启动Python进程
        /// </summary>
        private async Task StartProcessAsync(int port)
        {
            var env = _resolutionEnvironment ?? new PythonResolutionEnvironment();
            var fullScriptPath = PythonExecutableResolver.NormalizeFullPath(_pythonScriptPath, env);

            // 验证脚本文件是否存在
            if (!File.Exists(fullScriptPath))
            {
                throw new FileNotFoundException($"Python脚本不存在: {fullScriptPath}");
            }

            var startInfo = BuildProcessStartInfo(port);

            Console.WriteLine($"正在启动Python Worker: {WorkerName}");
            Console.WriteLine($"   命令: {startInfo.FileName} {string.Join(" ", startInfo.ArgumentList)}");

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            // 异步读取输出以防止缓冲区死锁，仅在启动检测阶段同步缓存日志
            var startupLogLock = new object();
            var captureStartupLogs = true;
            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();
            var outputEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var errorEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var portDetected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data is null)
                {
                    outputEof.TrySetResult();
                    return;
                }

                if (e.Data.Length > 0)
                {
                    Console.WriteLine($"[{WorkerName}] {e.Data}");

                    lock (startupLogLock)
                    {
                        if (captureStartupLogs)
                        {
                            outputBuilder.AppendLine(e.Data);
                        }
                    }

                    // 检测端口号输出: WORKER_PORT:5000
                    var match = Regex.Match(e.Data, @"WORKER_PORT:(\d+)");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out int detectedPort))
                    {
                        lock (startupLogLock)
                        {
                            captureStartupLogs = false;
                            outputBuilder.Clear();
                            errorBuilder.Clear();
                        }

                        portDetected.TrySetResult(detectedPort);
                    }
                }
            };

            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data is null)
                {
                    errorEof.TrySetResult();
                    return;
                }

                if (e.Data.Length > 0)
                {
                    Console.WriteLine($"[{WorkerName} ERROR] {e.Data}");
                    lock (startupLogLock)
                    {
                        if (captureStartupLogs)
                        {
                            errorBuilder.AppendLine(e.Data);
                        }
                    }
                }
            };

            process.Exited += (s, e) =>
            {
                _ = Task.Run(async () =>
                {
                    // 等待短暂时间让异步 stdout/stderr 刷新完崩溃日志
                    await Task.WhenAny(Task.WhenAll(outputEof.Task, errorEof.Task), Task.Delay(500));

                    int? exitCode = null;
                    try { exitCode = process.ExitCode; } catch { }

                    string outputMsg;
                    string errorMsg;
                    lock (startupLogLock)
                    {
                        captureStartupLogs = false;
                        outputMsg = outputBuilder.ToString();
                        errorMsg = errorBuilder.ToString();
                        outputBuilder.Clear();
                        errorBuilder.Clear();
                    }

                    portDetected.TrySetException(new PythonWorkerException(
                        $"Python Worker '{WorkerName}' 在报告端口前意外退出 (退出码: {exitCode?.ToString() ?? "unknown"})。\n" +
                        $"输出: {outputMsg}\n" +
                        $"错误: {errorMsg}"));
                });
            };

            if (!process.Start())
            {
                process.Dispose();
                throw new PythonWorkerException("无法启动Python进程");
            }

            _pythonProcess = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // 等待端口号被检测到(最多60秒)
            using var timeoutCts = new CancellationTokenSource();
            var timeoutTask = Task.Delay(StartupPortTimeout, timeoutCts.Token);
            var completedTask = await Task.WhenAny(portDetected.Task, timeoutTask);

            if (completedTask == timeoutTask)
            {
                string errorMsg;
                string outputMsg;
                lock (startupLogLock)
                {
                    captureStartupLogs = false;
                    errorMsg = errorBuilder.ToString();
                    outputMsg = outputBuilder.ToString();
                    outputBuilder.Clear();
                    errorBuilder.Clear();
                }

                throw new TimeoutException(
                    $"Python Worker '{WorkerName}' 在{(int)StartupPortTimeout.TotalSeconds}秒内没有启动成功。\n" +
                    $"输出: {outputMsg}\n" +
                    $"错误: {errorMsg}");
            }

            timeoutCts.Cancel();
            Port = await portDetected.Task;
            lock (startupLogLock)
            {
                captureStartupLogs = false;
                outputBuilder.Clear();
                errorBuilder.Clear();
            }

            _baseUrl = $"http://127.0.0.1:{Port}";

            // 等待健康检查通过
            await WaitForHealthyAsync(TimeSpan.FromSeconds(30));

            // 设置预定义的全局变量
            if (_globalVariables.Count > 0)
            {
                await SetGlobalsAsync(_globalVariables);
            }

            // 触发Python端的初始化（此时全局变量已设置完成）
            await InitializeAsync();

            Console.WriteLine($"Python Worker '{WorkerName}' 启动成功 (端口: {Port})");
        }

        /// <summary>
        /// 触发Python Worker的初始化（在设置全局变量后调用）
        /// </summary>
        public async Task InitializeAsync()
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(PythonWorker));
            }

            if (string.IsNullOrEmpty(_baseUrl))
            {
                throw new InvalidOperationException("Worker还未启动,请先调用StartAsync()");
            }

            try
            {
                Console.WriteLine($"[{WorkerName}] 正在初始化 Worker...");
                var response = await _httpClient.PostAsync($"{_baseUrl}/initialize", null);
                var responseText = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    throw new PythonWorkerException($"初始化Worker失败: {responseText}");
                }

                Console.WriteLine($"[{WorkerName}] Worker初始化成功");
            }
            catch (HttpRequestException ex)
            {
                throw new PythonWorkerException($"无法与Python Worker通信: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 等待Worker健康检查通过
        /// </summary>
        private async Task WaitForHealthyAsync(TimeSpan timeout)
        {
            var startTime = DateTime.Now;
            Exception? lastException = null;

            while (DateTime.Now - startTime < timeout)
            {
                if (_pythonProcess is { HasExited: true } exitedProcess)
                {
                    int? exitCode = null;
                    try { exitCode = exitedProcess.ExitCode; } catch { }
                    throw new PythonWorkerException(
                        $"Worker '{WorkerName}' 进程在健康检查通过前已退出 (退出码: {exitCode?.ToString() ?? "unknown"})");
                }

                try
                {
                    var response = await _httpClient.GetAsync($"{_baseUrl}/health");
                    if (response.IsSuccessStatusCode)
                    {
                        var content = await response.Content.ReadAsStringAsync();
                        var health = JsonSerializer.Deserialize<HealthResponse>(content, new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        });

                        IsHealthy = true;
                        Console.WriteLine($"   可用函数: {string.Join(", ", health?.Functions ?? new List<string>())}");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    // 继续等待
                }

                await Task.Delay(500);
            }

            throw new TimeoutException(
                $"Worker '{WorkerName}' 健康检查超时。" +
                (lastException != null ? $" 最后错误: {lastException.Message}" : ""));
        }

        /// <summary>
        /// 调用Python函数
        /// </summary>
        /// <typeparam name="T">返回值类型</typeparam>
        /// <param name="functionName">函数名称</param>
        /// <param name="arguments">函数参数(可以是匿名对象、字典等)</param>
        /// <returns>Python函数的返回值</returns>
        public async Task<T> CallFunctionAsync<T>(string functionName, object? arguments = null)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(PythonWorker));
            }

            if (string.IsNullOrEmpty(functionName))
            {
                throw new ArgumentException("函数名不能为空", nameof(functionName));
            }

            var request = new
            {
                function = functionName,
                arguments = arguments ?? new { }
            };

            var json = JsonSerializer.Serialize(request);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            try
            {
                var response = await _httpClient.PostAsync($"{_baseUrl}/call", content);
                var responseText = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    var error = JsonSerializer.Deserialize<ErrorResponse>(responseText, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

                    throw new PythonWorkerException(
                        $"Python函数 '{functionName}' 执行失败: {error?.Error ?? responseText}",
                        error?.Traceback ?? string.Empty);
                }

                var result = JsonSerializer.Deserialize<SuccessResponse<T>>(responseText, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (result == null)
                {
                    throw new PythonWorkerException($"函数 '{functionName}' 返回空响应");
                }

                if (!result.Success)
                {
                    throw new PythonWorkerException($"函数调用失败: {result.Error}");
                }

                return result.Result;
            }
            catch (HttpRequestException ex)
            {
                IsHealthy = false;
                throw new PythonWorkerException(
                    $"无法与Python Worker通信: {ex.Message}", ex);
            }
            catch (TaskCanceledException ex)
            {
                throw new PythonWorkerException(
                    $"函数 '{functionName}' 调用超时", ex);
            }
        }

        /// <summary>
        /// 获取Worker中所有可用的函数列表
        /// </summary>
        public async Task<List<string>> GetAvailableFunctionsAsync()
        {
            var response = await _httpClient.GetAsync($"{_baseUrl}/functions");
            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<FunctionsResponse>(content, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return result?.Functions ?? new List<string>();
        }

        /// <summary>
        /// 检查Worker进程是否还在运行
        /// </summary>
        public bool IsProcessAlive()
        {
            var process = _pythonProcess;
            if (process == null)
            {
                return false;
            }

            try
            {
                return !process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private void CleanupProcess()
        {
            var process = _pythonProcess;
            _pythonProcess = null;
            IsHealthy = false;
            _baseUrl = string.Empty;
            Port = 0;

            if (process == null)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    // 尝试优雅地终止进程树
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"停止Worker时出错: {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }

        /// <summary>
        /// 释放资源,停止Python进程
        /// </summary>
        public void Dispose()
        {
            if (_isDisposed) return;

            _isDisposed = true;
            CleanupProcess();
            _httpClient.Dispose();

            Console.WriteLine($"Worker '{WorkerName}' 已停止");
        }
    }

    // ==================== 响应数据结构 ====================

    /// <summary>
    /// 健康检查响应
    /// </summary>
    public class HealthResponse
    {
        public string Status { get; set; } = string.Empty;
        public List<string> Functions { get; set; } = new();
    }

    /// <summary>
    /// 成功响应
    /// </summary>
    public class SuccessResponse<T>
    {
        public bool Success { get; set; }
        public T Result { get; set; } = default!;
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    /// 错误响应
    /// </summary>
    public class ErrorResponse
    {
        public bool Success { get; set; }
        public string Error { get; set; } = string.Empty;
        public string Traceback { get; set; } = string.Empty;
    }

    /// <summary>
    /// 函数列表响应
    /// </summary>
    public class FunctionsResponse
    {
        public List<string> Functions { get; set; } = new();
    }

    // ==================== 自定义异常 ====================

    /// <summary>
    /// Python Worker异常
    /// </summary>
    public class PythonWorkerException : Exception
    {
        /// <summary>
        /// Python堆栈跟踪信息
        /// </summary>
        public string? Traceback { get; }

        public PythonWorkerException(string message) : base(message)
        {
        }

        public PythonWorkerException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        public PythonWorkerException(string message, string traceback) : base(message)
        {
            Traceback = traceback;
        }
    }

    // ==================== 使用示例 ====================

    // public class Examples
    // {
    //     /// <summary>
    //     /// 基础使用示例
    //     /// </summary>
    //     public static async Task BasicExample()
    //     {
    //         // 创建Worker
    //         using var worker = new PythonWorker("workers/tts_worker.py", "python", "TTS")
    //             .WithArgument("--type tts");
    //
    //         // 启动Worker
    //         await worker.StartAsync();
    //
    //         // 调用Python函数
    //         var result = await worker.CallFunctionAsync<AudioResult>(
    //             "GenerateTTSAudio",
    //             new 
    //             { 
    //                 text = "Hello World",
    //                 voice = "en-US-female",
    //                 speed = 1.0
    //             }
    //         );
    //
    //         Console.WriteLine($"音频文件: {result.FilePath}");
    //         Console.WriteLine($"时长: {result.Duration}秒");
    //     }
    //
    //     /// <summary>
    //     /// 错误处理示例
    //     /// </summary>
    //     public static async Task ErrorHandlingExample()
    //     {
    //         using var worker = new PythonWorker("workers/tts_worker.py");
    //         await worker.StartAsync();
    //
    //         try
    //         {
    //             await worker.CallFunctionAsync<object>("NonExistentFunction");
    //         }
    //         catch (PythonWorkerException ex)
    //         {
    //             Console.WriteLine($"错误: {ex.Message}");
    //             if (!string.IsNullOrEmpty(ex.Traceback))
    //             {
    //                 Console.WriteLine($"Python堆栈:\n{ex.Traceback}");
    //             }
    //         }
    //     }
    //
    //     /// <summary>
    //     /// 获取可用函数示例
    //     /// </summary>
    //     public static async Task ListFunctionsExample()
    //     {
    //         using var worker = new PythonWorker("workers/tts_worker.py");
    //         await worker.StartAsync();
    //
    //         var functions = await worker.GetAvailableFunctionsAsync();
    //         Console.WriteLine("可用函数:");
    //         foreach (var func in functions)
    //         {
    //             Console.WriteLine($"  - {func}");
    //         }
    //     }
    // }
    //
    // // ==================== 返回值类型示例 ====================
    //
    // public class AudioResult
    // {
    //     public string FilePath { get; set; }
    //     public double Duration { get; set; }
    //     public int SampleRate { get; set; }
    //     public string Voice { get; set; }
    //     public int TextLength { get; set; }
    // }
}