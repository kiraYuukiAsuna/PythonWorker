using System.Text.Json;
using PythonWorkerManager;

var script = Path.Combine(AppContext.BaseDirectory, "python_worker.py");
using var worker = new PythonWorker(script, workerName: "Demo")
    .WithArgument("--type").WithArgument("tts")
    .WithGlobal("sample_rate", 24000);

await worker.StartAsync();
var result = await worker.CallFunctionAsync<JsonElement>(
    "GenerateTTSAudio", new { text = "你好，Python Worker！", voice = "zh-CN-female" });

Console.WriteLine($"TTS 示例返回的模拟元数据（不会生成实际音频文件）：{Environment.NewLine}{result}");
