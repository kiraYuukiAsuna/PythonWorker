// 创建并启动Worker

// using PythonWorkerManager;
//
// // 获取一个可用的端口
// int availablePort = PythonWorker.GetAvailablePort();
// Console.WriteLine($"找到可用端口: {availablePort}");
//
// using var ttsWorker = new PythonWorker("C:\\Users\\KiraY\\Desktop\\PythonWorkerBase\\python_worker.py")
//     .WithArgument("--type tts").WithArgument($"--port {availablePort}");
//
// await ttsWorker.StartAsync();
//
// var result = await ttsWorker.CallFunctionAsync<List<string>>(
//     "GetCharacterName",
//     new { text = "Hello World" }
// );
//
// foreach (var item in result)
// {
//     Console.WriteLine(item);
// }