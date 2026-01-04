// 创建并启动Worker

using PythonWorkerManager;

using var ttsWorker = new PythonWorker("C:\\Users\\KiraY\\Desktop\\PythonWorkerBase\\python_worker.py")
    .WithArgument("--type tts");

await ttsWorker.StartAsync();

var result = await ttsWorker.CallFunctionAsync<List<string>>(
    "GetCharacterName",
    new { text = "Hello World" }
);

foreach (var item in result)
{
    Console.WriteLine(item);
}