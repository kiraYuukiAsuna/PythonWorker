using System.Collections.Concurrent;

namespace PythonWorkerManager
{
    /// <summary>
    /// Worker配置
    /// </summary>
    public class WorkerConfig
    {
        public string Name { get; set; } = string.Empty;
        public string PythonScriptPath { get; set; } = string.Empty;
        public string PythonExecutable { get; set; } = "python";
        public List<string> Arguments { get; set; } = new List<string>();
        public Dictionary<string, object> Globals { get; set; } = new Dictionary<string, object>();
        public bool AutoRestart { get; set; } = true;
        public int MaxRestartAttempts { get; set; } = 3;
    }

    /// <summary>
    /// Python Worker池管理器 - 统一管理多个Python Worker
    /// </summary>
    public class PythonWorkerPool : IDisposable
    {
        private readonly ConcurrentDictionary<string, PythonWorker> _workers;
        private readonly ConcurrentDictionary<string, WorkerConfig> _configs;
        private readonly ConcurrentDictionary<string, int> _restartCounts;

        public PythonWorkerPool()
        {
            _workers = new ConcurrentDictionary<string, PythonWorker>();
            _configs = new ConcurrentDictionary<string, WorkerConfig>();
            _restartCounts = new ConcurrentDictionary<string, int>();
        }

        /// <summary>
        /// 注册并启动一个Worker
        /// </summary>
        public async Task<PythonWorker> RegisterWorkerAsync(WorkerConfig config)
        {
            if (_workers.ContainsKey(config.Name))
            {
                throw new InvalidOperationException($"Worker '{config.Name}' already registered");
            }

            _configs[config.Name] = config;

            var worker = CreateWorker(config);

            try
            {
                await worker.StartAsync();
                _workers[config.Name] = worker;
                _restartCounts[config.Name] = 0;

                Console.WriteLine($"Worker '{config.Name}' registered and started");
                return worker;
            }
            catch
            {
                worker.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 批量注册Worker
        /// </summary>
        public async Task RegisterWorkersAsync(params WorkerConfig[] configs)
        {
            var tasks = configs.Select(RegisterWorkerAsync);
            await Task.WhenAll(tasks);
        }

        internal static PythonWorker CreateWorker(WorkerConfig config, PythonResolutionEnvironment? resolutionEnvironment = null)
        {
            ArgumentNullException.ThrowIfNull(config);

            var worker = new PythonWorker(
                config.PythonScriptPath,
                config.PythonExecutable,
                config.Name,
                resolutionEnvironment);

            foreach (var arg in config.Arguments)
            {
                worker.WithArgument(arg);
            }

            worker.WithGlobals(config.Globals);
            return worker;
        }

        /// <summary>
        /// 调用指定Worker的函数
        /// </summary>
        public async Task<T> CallAsync<T>(string workerName, string functionName, object? arguments = null)
        {
            if (!_workers.TryGetValue(workerName, out var worker))
            {
                throw new InvalidOperationException(
                    $"Worker '{workerName}' not found. Available workers: {string.Join(", ", _workers.Keys)}");
            }

            try
            {
                return await worker.CallFunctionAsync<T>(functionName, arguments);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error calling {workerName}.{functionName}: {ex.Message}");

                // 如果配置了自动重启
                if (_configs.TryGetValue(workerName, out var config) && config.AutoRestart)
                {
                    var restartCount = _restartCounts.GetOrAdd(workerName, 0);

                    if (restartCount < config.MaxRestartAttempts)
                    {
                        Console.WriteLine(
                            $"Attempting to restart worker '{workerName}' (attempt {restartCount + 1}/{config.MaxRestartAttempts})...");

                        try
                        {
                            worker = await RestartWorkerAsync(workerName);
                            _restartCounts[workerName] = restartCount + 1;

                            // 重试调用
                            return await worker.CallFunctionAsync<T>(functionName, arguments);
                        }
                        catch (Exception restartEx)
                        {
                            Console.WriteLine($"Failed to restart worker: {restartEx.Message}");
                        }
                    }
                    else
                    {
                        Console.WriteLine(
                            $"Max restart attempts ({config.MaxRestartAttempts}) reached for worker '{workerName}'");
                    }
                }

                throw;
            }
        }

        /// <summary>
        /// 重启指定的Worker
        /// </summary>
        public async Task<PythonWorker> RestartWorkerAsync(string workerName)
        {
            if (_workers.TryRemove(workerName, out var oldWorker))
            {
                oldWorker.Dispose();
            }

            if (_configs.TryGetValue(workerName, out var config))
            {
                var newWorker = CreateWorker(config);

                try
                {
                    await newWorker.StartAsync();
                    _workers[workerName] = newWorker;

                    Console.WriteLine($"Worker '{workerName}' restarted successfully");
                    return newWorker;
                }
                catch
                {
                    newWorker.Dispose();
                    throw;
                }
            }
            else
            {
                throw new InvalidOperationException($"Config for worker '{workerName}' not found");
            }
        }

        /// <summary>
        /// 停止指定的Worker
        /// </summary>
        public void StopWorker(string workerName)
        {
            if (_workers.TryRemove(workerName, out var worker))
            {
                worker.Dispose();
                Console.WriteLine($"Worker '{workerName}' stopped");
            }
        }

        /// <summary>
        /// 获取指定Worker的健康状态
        /// </summary>
        public bool IsWorkerHealthy(string workerName)
        {
            return _workers.TryGetValue(workerName, out var worker) && worker.IsHealthy;
        }

        /// <summary>
        /// 获取所有Worker的状态
        /// </summary>
        public Dictionary<string, WorkerStatus> GetAllWorkerStatus()
        {
            return _workers.ToDictionary(
                kvp => kvp.Key,
                kvp => new WorkerStatus
                {
                    Name = kvp.Key,
                    IsHealthy = kvp.Value.IsHealthy,
                    Port = kvp.Value.Port,
                    RestartCount = _restartCounts.GetOrAdd(kvp.Key, 0)
                }
            );
        }

        public void Dispose()
        {
            foreach (var worker in _workers.Values)
            {
                worker.Dispose();
            }

            _workers.Clear();
            Console.WriteLine("All workers disposed");
        }
    }

    public class WorkerStatus
    {
        public string Name { get; set; } = string.Empty;
        public bool IsHealthy { get; set; }
        public int Port { get; set; }
        public int RestartCount { get; set; }
    }

    // ========== 高级使用示例 ==========

    // public class AdvancedExamples
    // {
    //     public static async Task CompleteWorkflowExample()
    //     {
    //         Console.WriteLine("\n" + new string('=', 60));
    //         Console.WriteLine("完整工作流示例 - 管理多个AI模型");
    //         Console.WriteLine(new string('=', 60));
    //
    //         using var pool = new PythonWorkerPool();
    //
    //         // 批量注册多个Worker
    //         await pool.RegisterWorkersAsync(
    //             new WorkerConfig
    //             {
    //                 Name = "TTS",
    //                 PythonScriptPath = "workers/tts_worker.py",
    //                 Arguments = new List<string> { "--type", "tts" },
    //                 AutoRestart = true
    //             },
    //             new WorkerConfig
    //             {
    //                 Name = "ImageProcessing",
    //                 PythonScriptPath = "workers/image_worker.py",
    //                 Arguments = new List<string> { "--type", "image" },
    //                 AutoRestart = true
    //             },
    //             new WorkerConfig
    //             {
    //                 Name = "LLM",
    //                 PythonScriptPath = "workers/llm_worker.py",
    //                 Arguments = new List<string> { "--type", "llm" },
    //                 AutoRestart = true
    //             }
    //         );
    //
    //         // 显示所有Worker状态
    //         Console.WriteLine("\nWorker Status:");
    //         var statuses = pool.GetAllWorkerStatus();
    //         foreach (var status in statuses.Values)
    //         {
    //             Console.WriteLine($"   {status.Name}: {(status.IsHealthy ? "✅" : "❌")} (Port: {status.Port})");
    //         }
    //
    //         // 1. 使用LLM生成文本
    //         Console.WriteLine("\nStep 1: Generating text with LLM...");
    //         var generatedText = await pool.CallAsync<GenerateResult>(
    //             "LLM",
    //             "Generate",
    //             new { prompt = "Write a short story about a robot", max_length = 200 }
    //         );
    //         Console.WriteLine($"   Generated: {generatedText.Response.Substring(0, Math.Min(100, generatedText.Response.Length))}...");
    //
    //         // 2. 将文本转换为语音
    //         Console.WriteLine("\n  Step 2: Converting text to speech...");
    //         var audioResult = await pool.CallAsync<AudioResult>(
    //             "TTS",
    //             "GenerateTTSAudio",
    //             new { text = generatedText.Response, voice = "en-US-female" }
    //         );
    //         Console.WriteLine($"   Audio saved to: {audioResult.FilePath}");
    //
    //         // 3. 并行处理多张图片
    //         Console.WriteLine("\n  Step 3: Processing images in parallel...");
    //         var imageTasks = new[]
    //         {
    //             pool.CallAsync<ImageResult>("ImageProcessing", "ProcessImage", 
    //                 new { image_path = "image1.jpg", operation = "enhance" }),
    //             pool.CallAsync<ImageResult>("ImageProcessing", "ProcessImage", 
    //                 new { image_path = "image2.jpg", operation = "colorize" }),
    //             pool.CallAsync<ImageResult>("ImageProcessing", "ProcessImage", 
    //                 new { image_path = "image3.jpg", operation = "upscale" })
    //         };
    //
    //         var imageResults = await Task.WhenAll(imageTasks);
    //         Console.WriteLine($"   Processed {imageResults.Length} images:");
    //         foreach (var result in imageResults)
    //         {
    //             Console.WriteLine($"   - {result.OutputPath} ({result.Status})");
    //         }
    //
    //         Console.WriteLine("\nComplete workflow finished!");
    //     }
    //
    //     public static async Task StreamingExample()
    //     {
    //         Console.WriteLine("\n" + new string('=', 60));
    //         Console.WriteLine("批量处理示例");
    //         Console.WriteLine(new string('=', 60));
    //
    //         using var pool = new PythonWorkerPool();
    //
    //         await pool.RegisterWorkerAsync(new WorkerConfig
    //         {
    //             Name = "TTS",
    //             PythonScriptPath = "workers/tts_worker.py",
    //             Arguments = new List<string> { "--type", "tts" }
    //         });
    //
    //         // 批量生成多个音频文件
    //         var texts = new[]
    //         {
    //             "This is the first sentence.",
    //             "This is the second sentence.",
    //             "This is the third sentence.",
    //             "This is the fourth sentence.",
    //             "This is the fifth sentence."
    //         };
    //
    //         var batchResult = await pool.CallAsync<List<AudioResult>>(
    //             "TTS",
    //             "BatchGenerate",
    //             new { texts, voice = "en-US-female" }
    //         );
    //
    //         Console.WriteLine($"\nBatch generated {batchResult.Count} audio files:");
    //         for (int i = 0; i < batchResult.Count; i++)
    //         {
    //             Console.WriteLine($"   {i + 1}. {batchResult[i].FilePath} ({batchResult[i].Duration}s)");
    //         }
    //     }
    // }

    // ========== Facade模式 - 为特定应用创建简化接口 ==========

    // public class TTSService : IDisposable
    // {
    //     private readonly PythonWorker _worker;
    //
    //     public TTSService(string scriptPath = "workers/tts_worker.py")
    //     {
    //         _worker = new PythonWorker(scriptPath).WithArgument("--type tts");
    //     }
    //
    //     public async Task InitializeAsync()
    //     {
    //         await _worker.StartAsync();
    //     }
    //
    //     public async Task<AudioResult> GenerateAsync(string text, string voice = "en-US-female", float speed = 1.0f)
    //     {
    //         return await _worker.CallFunctionAsync<AudioResult>(
    //             "GenerateTTSAudio",
    //             new { text, voice, speed }
    //         );
    //     }
    //
    //     public async Task<List<AudioResult>> BatchGenerateAsync(string[] texts, string voice = "en-US-female")
    //     {
    //         return await _worker.CallFunctionAsync<List<AudioResult>>(
    //             "BatchGenerate",
    //             new { texts, voice }
    //         );
    //     }
    //
    //     public async Task<List<VoiceInfo>> GetVoicesAsync()
    //     {
    //         return await _worker.CallFunctionAsync<List<VoiceInfo>>("GetVoices");
    //     }
    //
    //     public void Dispose() => _worker?.Dispose();
    // }
    //
    // // 使用Facade的示例
    // public class FacadeExample
    // {
    //     public static async Task SimpleTTSUsage()
    //     {
    //         Console.WriteLine("\n" + new string('=', 60));
    //         Console.WriteLine("简化的TTS服务使用");
    //         Console.WriteLine(new string('=', 60));
    //
    //         using var tts = new TTSService();
    //         await tts.InitializeAsync();
    //
    //         var result = await tts.GenerateAsync("Hello, this is a simple example");
    //         Console.WriteLine($" Generated: {result.FilePath}");
    //
    //         var voices = await tts.GetVoicesAsync();
    //         Console.WriteLine($" Available voices: {voices.Count}");
    //     }
    // }
    //
    // // 返回值类型
    // public class GenerateResult
    // {
    //     public string Prompt { get; set; }
    //     public string Response { get; set; }
    //     public int TokensUsed { get; set; }
    // }
    //
    // public class ImageResult
    // {
    //     public string InputPath { get; set; }
    //     public string OutputPath { get; set; }
    //     public string Operation { get; set; }
    //     public string Status { get; set; }
    // }
}