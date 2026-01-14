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
        private Process _pythonProcess;
        private readonly HttpClient _httpClient;
        private string _baseUrl;
        private readonly string _pythonScriptPath;
        private readonly string _pythonExecutable;
        private readonly List<string> _additionalArgs;
        private readonly Dictionary<string, object> _globalVariables;
        private bool _isDisposed;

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
        {
            _pythonScriptPath = pythonScriptPath ?? throw new ArgumentNullException(nameof(pythonScriptPath));
            WorkerName = workerName == "" ? Path.GetFileNameWithoutExtension(pythonScriptPath) : workerName;
            _pythonExecutable = pythonExecutable;
            _additionalArgs = new List<string>();
            _globalVariables = new Dictionary<string, object>();

            _httpClient = new HttpClient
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
        public async Task StartAsync(int port = 0, int maxRetries = 3)
        {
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

                    if (retry < maxRetries - 1)
                    {
                        await Task.Delay(2000); // 等待2秒后重试
                        Dispose(); // 清理之前的进程
                    }
                    else
                    {
                        throw new PythonWorkerException($"无法启动Worker '{WorkerName}',已重试{maxRetries}次", ex);
                    }
                }
            }
        }

        /// <summary>
        /// 内部方法:启动Python进程
        /// </summary>
        private async Task StartProcessAsync(int port)
        {
            // 验证脚本文件是否存在
            if (!File.Exists(_pythonScriptPath))
            {
                throw new FileNotFoundException($"Python脚本不存在: {_pythonScriptPath}");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = _pythonExecutable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(_pythonScriptPath) ?? Directory.GetCurrentDirectory()
            };

            // 构建命令行参数
            var args = new List<string> { "-u", $"\"{_pythonScriptPath}\"" };
            if (port > 0)
            {
                args.Add($"--port {port}");
            }

            args.AddRange(_additionalArgs);

            startInfo.Arguments = string.Join(" ", args);

            Console.WriteLine($"正在启动Python Worker: {WorkerName}");
            Console.WriteLine($"   命令: {_pythonExecutable} {startInfo.Arguments}");

            _pythonProcess = Process.Start(startInfo);

            if (_pythonProcess == null)
            {
                throw new PythonWorkerException("无法启动Python进程");
            }

            // 异步读取输出以防止缓冲区死锁
            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();
            var portDetected = new TaskCompletionSource<int>();

            _pythonProcess.OutputDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Console.WriteLine($"[{WorkerName}] {e.Data}");
                    outputBuilder.AppendLine(e.Data);

                    // 检测端口号输出: WORKER_PORT:5000
                    var match = Regex.Match(e.Data, @"WORKER_PORT:(\d+)");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out int detectedPort))
                    {
                        portDetected.TrySetResult(detectedPort);
                    }
                }
            };

            _pythonProcess.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Console.WriteLine($"[{WorkerName} ERROR] {e.Data}");
                    errorBuilder.AppendLine(e.Data);
                }
            };

            _pythonProcess.BeginOutputReadLine();
            _pythonProcess.BeginErrorReadLine();

            // 等待端口号被检测到(最多60秒)
            var timeoutTask = Task.Delay(60000);
            var completedTask = await Task.WhenAny(portDetected.Task, timeoutTask);

            if (completedTask == timeoutTask)
            {
                var errorMsg = errorBuilder.ToString();
                var outputMsg = outputBuilder.ToString();

                throw new TimeoutException(
                    $"Python Worker '{WorkerName}' 在30秒内没有启动成功。\n" +
                    $"输出: {outputMsg}\n" +
                    $"错误: {errorMsg}");
            }

            Port = await portDetected.Task;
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
            Exception lastException = null;

            while (DateTime.Now - startTime < timeout)
            {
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
                        Console.WriteLine($"   可用函数: {string.Join(", ", health.Functions)}");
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
        public async Task<T> CallFunctionAsync<T>(string functionName, object arguments = null)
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
                        $"Python函数 '{functionName}' 执行失败: {error.Error}",
                        error.Traceback);
                }

                var result = JsonSerializer.Deserialize<SuccessResponse<T>>(responseText, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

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

            return result.Functions;
        }

        /// <summary>
        /// 检查Worker进程是否还在运行
        /// </summary>
        public bool IsProcessAlive()
        {
            return _pythonProcess != null && !_pythonProcess.HasExited;
        }

        /// <summary>
        /// 释放资源,停止Python进程
        /// </summary>
        public void Dispose()
        {
            if (_isDisposed) return;

            _isDisposed = true;
            IsHealthy = false;

            _httpClient?.Dispose();

            if (_pythonProcess != null && !_pythonProcess.HasExited)
            {
                try
                {
                    // 尝试优雅地终止进程树
                    _pythonProcess.Kill(entireProcessTree: true);
                    _pythonProcess.WaitForExit(3000);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"停止Worker时出错: {ex.Message}");
                }
                finally
                {
                    _pythonProcess?.Dispose();
                }
            }

            Console.WriteLine($"Worker '{WorkerName}' 已停止");
        }
    }

    // ==================== 响应数据结构 ====================

    /// <summary>
    /// 健康检查响应
    /// </summary>
    public class HealthResponse
    {
        public string Status { get; set; }
        public List<string> Functions { get; set; }
    }

    /// <summary>
    /// 成功响应
    /// </summary>
    public class SuccessResponse<T>
    {
        public bool Success { get; set; }
        public T Result { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// 错误响应
    /// </summary>
    public class ErrorResponse
    {
        public bool Success { get; set; }
        public string Error { get; set; }
        public string Traceback { get; set; }
    }

    /// <summary>
    /// 函数列表响应
    /// </summary>
    public class FunctionsResponse
    {
        public List<string> Functions { get; set; }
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
        public string Traceback { get; }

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