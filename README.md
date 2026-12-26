# PythonWorker

PythonWorker 让 .NET 应用启动本机 Python 子进程，通过 HTTP 和 JSON 调用 Python 函数。用 `PythonWorker` 管理一个进程，用 `PythonWorkerPool` 按名称管理多个进程。每个名称对应一个进程，模型和配置在进程内复用。

## 快速运行

在仓库根目录执行以下命令。C# 项目目标为 `net10.0`，需要可构建该目标的 .NET SDK 和 .NET 10 运行时。建议使用 Python 3.13。Python 依赖见 [requirements.txt](PythonWorker_Python/requirements.txt)。

Windows PowerShell

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -r PythonWorker_Python/requirements.txt
dotnet run --project PythonWorker_CSharp/PythonWorker
```

macOS 或 Linux

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install -r PythonWorker_Python/requirements.txt
dotnet run --project PythonWorker_CSharp/PythonWorker
```

[入口程序](PythonWorker_CSharp/PythonWorker/Program.cs) 启动随构建和发布一起复制的 `python_worker.py`，写入采样率，再调用 `GenerateTTSAudio`。输出的 JSON 应包含 `"sample_rate":24000` 和 `"voice":"zh-CN-female"`。示例只返回模拟数据，`file_path` 是示例字段，磁盘上不会生成 WAV 文件。

| `--type` | 示例函数 | 返回内容 |
| --- | --- | --- |
| `tts`（默认） | `GenerateTTSAudio`、`GetConfig`、`GetVoices` | 音频元数据、配置或声音列表 |
| `image` | `ProcessImage`、`BatchProcess` | 模拟的图像处理结果 |
| `llm` | `Generate` | 包含 `prompt`、`response`、`tokens_used` 的对象 |

## C# 调用

下面的代码可用于替换示例项目中的 `Program.cs`。传入其他脚本时，相对路径从宿主进程当前目录解析，子进程工作目录设为脚本所在目录。

```csharp
using System.Text.Json;
using PythonWorkerManager;

using var pool = new PythonWorkerPool();
var script = Path.Combine(AppContext.BaseDirectory, "python_worker.py");
await pool.RegisterWorkersAsync(
    new WorkerConfig
    {
        Name = "text",
        PythonScriptPath = script,
        Arguments = ["--type", "llm"]
    },
    new WorkerConfig
    {
        Name = "voice",
        PythonScriptPath = script,
        Arguments = ["--type", "tts"],
        Globals = { ["sample_rate"] = 24000 },
        AutoRestart = true,
        MaxRestartAttempts = 3
    });

var text = await pool.CallAsync<JsonElement>("text", "Generate", new { prompt = "你好" });
var audio = await pool.CallAsync<JsonElement>("voice", "GenerateTTSAudio",
    new { text = text.GetProperty("response").GetString() });
Console.WriteLine(audio.GetProperty("sample_rate").GetInt32());
```

- 每个 `WithArgument` 或 `Arguments` 元素对应一个完整参数。空格、引号、空字符串都原样保留，选项和值可分开传入。路径含空格时直接传路径，不要手工添加引号。
- 函数名区分大小写。匿名对象或字典对应 Python 关键字参数，数组对应位置参数。省略参数会发送空对象。要传入一个列表参数，可以用 `new { texts = new[] { "甲", "乙" } }`。
- 返回类型可使用 `JsonElement` 或自定义类型。若返回字段为 `sample_rate`，C# 属性为 `SampleRate`，请用 `[JsonPropertyName("sample_rate")]` 指定映射。
- `WithGlobal`、`WithGlobals` 用于启动前配置。运行中调用 `SetGlobalAsync` 或 `SetGlobalsAsync` 只改当前进程，不会重新执行初始化。使用 `GetAvailableFunctionsAsync()` 查询实际注册的函数。

### 解释器选择

默认值 `"python"` 表示自动查找。先检查 `VIRTUAL_ENV`，然后依次检查脚本目录、宿主当前目录、应用基目录及各自的 `.venv` 和 `venv`，再查找 `PATH`。macOS 和 Linux 还会检查系统安装目录。Windows 查找 `Scripts` 或根目录下的 `python.exe`、`python3.exe`，Unix 查找 `bin` 或根目录下可执行的 `python3`、`python`。

需要固定环境时，给构造函数的 `pythonExecutable` 或 `WorkerConfig.PythonExecutable` 传入本机解释器路径或环境目录。其他命令名按指定名称查找。指定路径无效会报错，不会改用另一套环境。

## 启动、失败和恢复

1. [C# 客户端](PythonWorker_CSharp/PythonWorker/PythonWorkerManager.cs) 以 `-u` 启动脚本，读取标准输出和错误流。默认由操作系统分配端口。单实例可用 `StartAsync(port: 5123)` 指定端口，池中使用自动分配。
2. [Python 服务](PythonWorker_Python/python_worker.py) 完成监听后单独输出一行 `WORKER_PORT:<实际端口>`。C# 最多等待 60 秒，校验范围和指定端口，再用最长 30 秒请求一次 `/health`。
3. C# 先发送启动配置，再请求 `/initialize`。只有成功完成初始化且进程仍存活时，`IsHealthy` 才为真，`Port` 才返回实际值。`IsProcessAlive()` 只检查进程。状态属性不主动探测模型是否卡住。
4. `StartAsync` 的 `maxRetries` 默认是 3，包含首次尝试，间隔 2 秒。失败或取消会清理本次进程。已启动的实例拒绝重复启动。`Dispose()` 终止进程树并释放客户端。

[进程池](PythonWorker_CSharp/PythonWorker/PythonWorkerPool.cs) 在注册时保存参数和全局变量的快照。同名重复注册会失败。批量注册等待所有任务结束，成功注册的实例仍归池管理。初次启动失败或取消会释放该名称。

**已发出的函数调用不会自动重放。** 如果子进程在写文件后、返回响应前退出，调用方会收到错误。再次执行业务操作前应先核对结果。函数不存在、函数抛错或 C# 返回类型不匹配，都不会重启健康进程。

- 下一次 `pool.CallAsync` 发现进程已失效时，按 `AutoRestart` 和 `MaxRestartAttempts` 决定是否恢复。并发请求共享同一次启动。一次自动恢复只启动一个进程，尝试次数按注册累计，默认上限为 3。
- `RestartWorkerAsync(name)` 手动重启并返回新实例，重置自动重启计数。需要自动恢复时通过池调用，避免长期持有旧实例。`StopWorker(name)` 会移除注册，之后需重新注册。释放池后不能再注册或重启。
- 启动、注册和调用都可传入 `CancellationToken`。普通 HTTP 请求超时为 5 分钟。取消调用只停止客户端等待，Python 函数可能仍在执行。Python 返回的异常堆栈可从 `PythonWorkerException.Traceback` 读取。

## 自定义 Python Worker

把以下代码保存为与 `python_worker.py` 同目录的脚本，并将 C# 脚本路径指向它。只有 `exposed_` 前缀的方法和用 `register_function(name, func)` 注册的函数会被公开。

```python
import argparse
from python_worker import PythonWorkerBase


class TextWorker(PythonWorkerBase):
    def initialize(self):
        self.prefix = self.get_global("prefix", "你好")

    def exposed_greet(self, name):
        return f"{self.prefix}，{name}"


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=0)
    args = parser.parse_args()
    TextWorker(port=args.port).start()
```

C# 端用 `await worker.CallFunctionAsync<string>("greet", new { name = "小林" })` 调用。初始化与配置写入互斥，业务请求可能并发执行。模型不支持并发时，在子类内保护模型访问。在 Python 程序内使用 `start(blocking=False)` 时，结束后调用 `stop()` 释放监听端口。

### 本机 HTTP 接口

默认监听 `127.0.0.1`，C# 固定连接该地址。接口没有身份验证，配置和异常堆栈可被本机访问。请仅用于受信任的本机环境。

| 请求 | 行为 |
| --- | --- |
| `GET /health` | 返回 `status`、`initialized`、`functions` 和 `globals_count` |
| `GET /functions` | 返回 `functions` 数组 |
| `POST /set_globals` | 接收 JSON 对象，如 `{"sample_rate":24000}`，按键更新配置 |
| `GET /get_globals` | 返回 `globals` 和 `count` |
| `POST /initialize` | 读取当前配置并初始化，成功后再次请求不会重复加载 |
| `POST /call` | 接收 `{"function":"GetConfig","arguments":{}}`，成功返回 `success` 和 `result` |

请求格式错误返回 400，函数不存在返回 404，初始化或执行异常返回 500，初始化前调用函数返回 503。业务错误响应包含 `success: false` 和 `error`。直接运行脚本时，需要自己完成配置和初始化。

## 从旧版迁移

| 旧用法 | 当前用法 |
| --- | --- |
| `WithArgument("--type tts")` | `WithArgument("--type").WithArgument("tts")` |
| 预先调用 `GetAvailablePort()` 或手工拼接 `--port` | `await worker.StartAsync()` 后读取 `worker.Port`，固定端口用 `StartAsync(port: ...)` |
| 显式调用 C# `InitializeAsync()` | 在 `StartAsync()` 前配置全局变量，等待自动初始化 |
| Unix 配置 Windows 的 `Scripts\python.exe`，或 Windows 使用批处理启动器 | 提供当前系统的可执行文件或环境目录 |
| 自定义脚本先输出端口再绑定 | 先完成监听再输出端口，确保第一次健康检查即可返回 `{"status":"healthy"}` |
| `POST /set_global` | `POST /set_globals` 传一个键值对，C# 可直接用 `SetGlobalAsync` |
| `arguments` 直接传标量 | 用一个元素的数组或具名对象包装 |
| 直接引用 `HealthResponse`、`SuccessResponse<T>`、`ErrorResponse`、`FunctionsResponse` | 用 `CallFunctionAsync<T>`、`GetAvailableFunctionsAsync()` 和 `PythonWorkerException`，或自行解析 JSON |
| 依赖浏览器跨域访问 | 已移除 Flask-CORS 及全局跨域放行，本项目仅提供本机进程调用 |

## 验证

先激活上面安装依赖的虚拟环境。集成测试会启动真实的 Python 子进程和本机 HTTP 服务，不需要模型文件。

```sh
dotnet test PythonWorker_CSharp/PythonWorker.slnx -c Release
python -m unittest discover -s PythonWorker_Python -v
```

[.NET 测试](PythonWorker_CSharp/PythonWorker.Tests/) 覆盖解释器定位、参数传递、端口冲突、并发注册、取消、进程崩溃和恢复。[Python 测试](PythonWorker_Python/test_python_worker.py) 覆盖请求校验、初始化顺序、并发初始化和监听端口释放。
