// 创建并启动Worker

using PythonWorkerManager;

// 获取一个可用的端口
int availablePort = PythonWorker.GetAvailablePort();
Console.WriteLine($"找到可用端口: {availablePort}");

using var ttsWorker = new PythonWorker("C:\\Users\\KiraY\\MomiyaAppData\\VoiceModel\\VoiceOutput\\BertVits2\\infer_V240ZH.py",
    "D:\\Dev\\MomiyaAI\\MomiyaAI.VoiceOutput\\BertVits2\\Deploy\\ONNX_Infer\\Python3.13.2\\python.exe") .WithArgument($"--port {availablePort}")
    .WithGlobals(new Dictionary<string, object>
                    {
                        {"__WorkingDirectoryRootPath__", "s1" },
                        { "__PathConfig_VoiceSourceModelRootPath__", "s2" },
                        { "__PathConfig_TTSModelName__",  "s3"}
                    });

await ttsWorker.StartAsync();

// def exposed_GenerateTTSAudio(self, text, speakerId, length_scale, sdp_ratio, noise_scale, noise_scale_w, language=None) -> str:
// InferenceAudioFromTextMultiLang(
// #     "Hello World, 你好世界, こんにちは、世界",
// #     speakerId,
// #     length_scale,
// #     sdp_ratio,
// #     noise_scale,
// #     noise_scale_w,
// #     None
// # )

var result = await ttsWorker.CallFunctionAsync<string>(
    "GenerateTTSAudio",
    new { 
        text = "こんにちは, 今日はいい天気ですね, 今日は何をしますか？",
        speakerId = 0,
        length_scale = 1.0,
        sdp_ratio = 1.0,
        noise_scale = 0.2,
        noise_scale_w = 0.2
    }
);

// base64字符串转byte[]并保存到文件
byte[] audioData = Convert.FromBase64String(result);
await File.WriteAllBytesAsync("output.wav", audioData);
Console.WriteLine("音频生成完成，已保存到 output.wav 文件。");
