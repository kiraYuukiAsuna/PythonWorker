# PythonWorker

PythonWorker 让 .NET 应用启动本机 Python 子进程，通过 HTTP 和 JSON 调用 Python 函数。使用 `PythonWorker` 管理单个进程，使用 `PythonWorkerPool` 按名称管理多个进程；每个名称对应一个常驻进程，模型与配置在进程内复用。

## 快速运行

在仓库根目录执行以下命令。C# 项目目标框架为 `net10.0`，需要支持该目标的 .NET SDK 与运行时，Python 端建议使用 Python 3.13，依赖见 [requirements.txt](PythonWorker_Python/requirements.txt)。

Windows PowerShell

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -r PythonWorker_Python/requirements.txt
dotnet run --project PythonWorker_CSharp/PythonWorker
```

macOS / Linux

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install -r PythonWorker_Python/requirements.txt
dotnet run --project PythonWorker_CSharp/PythonWorker
```

[入口程序](PythonWorker_CSharp/PythonWorker/Program.cs)会启动随构建与发布复制到输出目录的 `python_worker.py`，写入 `sample_rate`，然后调用 `GenerateTTSAudio`。示例仅返回模拟元数据（包含 `"sample_rate":24000` 与 `"voice":"zh-CN-female"`），其中的 `file_path` 为演示字段，不会在磁盘写入实际音频文件。

| `--type` | 示例函数 | 返回内容 |
| --- | --- | --- |
| `tts`（默认） | `GenerateTTSAudio`、`GetConfig`、`GetVoices`、`BatchGenerate` | 音频元数据、配置或声音列表 |
| `image` | `ProcessImage`、`BatchProcess`、`GetSupportedOperations` | 模拟的图像处理结果与支持操作列表 |
| `llm` | `Generate` | 包含 `prompt`、`response`、`tokens_used` 的对象 |

## C# 调用

传入脚本的相对路径按宿主进程当前目录解析，子进程的工作目录设为脚本所在目录。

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

- **命令行参数**：每个 `WithArgument` 或 `WorkerConfig.Arguments` 元素对应一个完整 argv 参数，空格、引号与空字符串均原样传递。选项与值需分开传入，路径包含空格时直接传原路径即可。端口由 `StartAsync(port: ...)` 管理，禁止在额外参数中传 `--port`。
- **函数调用与序列化**：函数名区分大小写。匿名对象或字典按 Python 关键字参数解包，数组或列表按位置参数解包，省略 `arguments` 时发送空对象 `{}`。传递单个列表参数可使用具名对象包装，例如 `new { texts = new[] { "甲", "乙" } }`。
- **返回类型映射**：支持 `JsonElement` 或自定义类型。JSON 反序列化启用大小写不敏感匹配；下划线字段（如 `sample_rate`）映射到 PascalCase 属性（如 `SampleRate`）时使用 `[JsonPropertyName("sample_rate")]`。
- **全局变量**：启动前使用 `WithGlobal` / `WithGlobals` 或 `WorkerConfig.Globals` 配置，变量名必须为非空字符串。运行中通过 `SetGlobalAsync` / `SetGlobalsAsync` 更新当前进程变量，不会重新触发 `initialize()`。可通过 `GetAvailableFunctionsAsync()` 查询已暴露的函数名列表。

### 解释器解析规则

`PythonWorker` 构造函数的 `pythonExecutable` 参数和 `WorkerConfig.PythonExecutable` 默认均为 `null`，表示自动查找解释器：

1. 检查环境变量 `VIRTUAL_ENV`。
2. 依次检查脚本目录、宿主当前目录、应用基目录，以及各目录下的 `.venv` 和 `venv`。
3. 检查环境变量 `PATH`（忽略格式无效的条目）。
4. 在 macOS 和 Linux 上继续检查系统标准安装目录（macOS 含 `/opt/homebrew/bin` 与 `/Library/Frameworks/Python.framework/Versions/Current/bin`，Unix 通用目录含 `/usr/local/bin`、`/usr/bin`、`/bin`）。

目录探测在 Windows 下依次查找 `Scripts` 与目录根下的 `python.exe`、`python3.exe`；在 macOS / Linux 下依次查找 `bin` 与目录根下的可执行 `python3`、`python`。

当显式传入非空字符串时（空白字符串会直接抛出 `ArgumentException`）：

- 传入已存在的目录路径：只在该环境目录中查找解释器，失败直接报错。
- 传入包含路径分隔符（或 Windows 盘符）的文件路径：只校验该路径本身是否为本机可执行文件（Windows 仅接受 `.exe`），失败直接报错，不切换其他环境。
- 传入命令名（如 `python3.12` 或 `python`）：只在搜索路径中按指定命令名查找（Windows 自动补全 `.exe`），不触发虚拟环境自动探测。

## 生命周期、错误处理与恢复

### 单实例 `PythonWorker`

1. [C# 客户端](PythonWorker_CSharp/PythonWorker/PythonWorkerManager.cs)以 `-u` 和 UTF-8 编码启动脚本，关闭 HTTP 代理与自动重定向。默认由操作系统分配端口，可通过 `StartAsync(port: 5123)` 指定监听端口。
2. [Python 服务](PythonWorker_Python/python_worker.py)完成端口绑定监听后向标准输出打印一行 `WORKER_PORT:<实际端口>`。客户端最多等待 60 秒并校验端口范围及期望端口，随后在 30 秒内请求一次 `/health`。
3. 健康检查通过后，客户端按序发送启动全局变量（`/set_globals`）并调用 `/initialize`。仅当初始化完成且进程存活时，`Port` 返回实际端口，`IsHealthy` 为 `true`。`IsProcessAlive()` 仅反映操作系统进程状态。
4. `StartAsync` 的 `maxRetries` 默认为 3（含首次尝试），重试间隔 2 秒。单次失败或取消会清理本次子进程并保留实例以供重新启动；运行中的实例拒绝重复启动。`Dispose()` 取消进行中的启动、终止整个进程树并释放 `HttpClient`。
5. 启动完成前调用函数会抛出 `InvalidOperationException`；运行后进程异常退出再直接调用会抛出 `PythonWorkerException`；实例释放后调用会抛出 `ObjectDisposedException`。

### 进程池 `PythonWorkerPool`

- **注册与快照**：[进程池](PythonWorker_CSharp/PythonWorker/PythonWorkerPool.cs)在 `RegisterWorkerAsync` 时固定脚本绝对路径、解释器路径（显式路径或已存在目录转为绝对路径）、参数列表与序列化后的全局变量快照。同名重复注册会抛出 `InvalidOperationException`。`RegisterWorkersAsync` 支持 `params WorkerConfig[]` 与 `(IEnumerable<WorkerConfig>, CancellationToken)`，并发启动所有 Worker 并等待全部结束，已注册成功的实例仍由池管理；初次启动失败或取消会释放该名称。
- **不自动重放调用**：已发出的函数调用不会在失败后重放，避免有副作用的操作重复执行。函数不存在、Python 业务异常或 C# 反序列化失败均不会触发重启。
- **按需自动恢复**：下一次 `CallAsync` 在校验参数后若发现进程失效，且配置满足 `AutoRestart == true` 与 `RestartCount < MaxRestartAttempts`，将触发一次自动恢复（默认上限 3 次，按注册累计）。并发请求共享同一次启动过程；自动恢复单次仅尝试启动一次。
- **手动重启与停止**：`RestartWorkerAsync(name, cancellationToken)` 重置自动重启计数并重启（若已有启动在进行则重置计数并共享该启动），返回新的 `PythonWorker` 实例；传入的 `CancellationToken` 仅取消当前调用方等待，不中断共享中的重启任务。需要自动恢复能力时应通过池的 `CallAsync` 发起调用。`StopWorker(name)` 移除注册并终止进程；`Dispose()` 终止全部进程，之后拒绝新的注册、调用与重启。
- **超时与异常**：单次普通 HTTP 请求超时为 5 分钟。取消调用仅中断客户端等待，Python 侧已进入执行的函数会继续运行至结束。Python 抛出的异常堆栈可通过 `PythonWorkerException.Traceback` 获取（无堆栈时为 `null`）。

## 自定义 Python Worker

将脚本与 `python_worker.py` 置于同一目录（或确保其位于模块搜索路径中），继承 `PythonWorkerBase` 并实现 `initialize()`。以 `exposed_` 为前缀且后缀非空的方法会自动暴露，也可通过 `register_function(name, func)` 手动注册。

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

C# 端可通过 `await worker.CallFunctionAsync<string>("greet", new { name = "小林" })` 调用。

- `initialize()` 与 `/set_globals` 互斥执行，`/health`、`/functions` 及未初始化时的 `/call` 不会因耗时初始化而阻塞。
- 业务函数可能并发执行；底层模型不支持并发访问时，应在子类内部自行加锁保护。
- 读取全局变量可使用 `get_global(name, default)` 或 `get_globals_snapshot()`。
- 在 Python 进程内使用 `start(blocking=False)` 后台运行时，结束前调用 `stop()` 停止服务并释放监听端口。

### 本机 HTTP 接口

服务默认监听 `127.0.0.1`，C# 客户端固定连接该回环地址。接口不包含身份认证，仅适用于受信任的本机环境。

| 接口 | 行为 |
| --- | --- |
| `GET /health` | 返回 `status`、`initialized`、`functions`、`globals_count` |
| `GET /functions` | 返回 `functions` 字符串数组 |
| `POST /set_globals` | 接收键名非空的 JSON 对象（如 `{"sample_rate":24000}`），按键更新配置并返回 `success` 与 `variables` |
| `GET /get_globals` | 返回 `success`、`globals` 快照与 `count` |
| `POST /initialize` | 串行执行一次 `initialize()`，成功后重复调用幂等返回 `success` 与 `globals_set` |
| `POST /call` | 接收 `{"function":"GetConfig","arguments":{}}`，`arguments` 可为对象或数组，成功返回 `success` 与 `result` |

所有错误响应均返回 JSON（包含 `success: false` 与 `error`）：请求格式错误返回 `400`，路由或函数不存在返回 `404`，请求方法不匹配返回 `405`，初始化或函数执行异常返回 `500`（附带 `traceback`），初始化完成前调用 `/call` 返回 `503`。

## 测试与验证

激活已安装 Python 依赖的虚拟环境后执行：

```sh
dotnet test PythonWorker_CSharp/PythonWorker.slnx -c Release
python -m unittest discover -s PythonWorker_Python -v
```

[.NET 测试](PythonWorker_CSharp/PythonWorker.Tests/)覆盖解释器解析、参数透传、原子配置校验、端口冲突、启动失败 stderr 捕获、并发注册、取消、崩溃恢复与池生命周期；[Python 测试](PythonWorker_Python/test_python_worker.py)覆盖请求与注册校验、JSON 错误响应、并发初始化、初始化期间健康检查非阻塞以及后台服务端口释放。
