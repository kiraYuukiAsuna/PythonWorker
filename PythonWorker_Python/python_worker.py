"""本机 HTTP/JSON Worker 基类及三个不依赖模型的示例。"""

import argparse
import os
import threading
import traceback
from abc import ABC, abstractmethod
from collections.abc import Callable
from typing import Any

from flask import Flask, jsonify, request
from werkzeug.exceptions import HTTPException
from werkzeug.serving import ThreadedWSGIServer


class _WorkerServer(ThreadedWSGIServer):
    # Windows 的 SO_REUSEADDR 允许两个活动的 Worker 绑定同一个地址。
    allow_reuse_address = os.name != "nt"


class PythonWorkerBase(ABC):
    """先绑定端口，再由客户端写入配置并触发初始化。"""

    def __init__(self, host: str = "127.0.0.1", port: int = 0):
        self.host = host
        self.port = port
        self.app = Flask(__name__)
        self.functions: dict[str, Callable] = {}
        self.globals: dict[str, Any] = {}
        self.server_thread = None
        self.actual_port = None
        self.initialized = False
        self._init_lock = threading.RLock()
        self._state_lock = threading.Lock()
        self._server_lock = threading.Lock()
        self._server = None

        for name in dir(self):
            if name.startswith("exposed_"):
                exposed_name = name.removeprefix("exposed_")
                if exposed_name:
                    func = getattr(self, name)
                    if callable(func):
                        self.register_function(exposed_name, func)

        self._setup_routes()

    def register_function(self, name: str, func: Callable):
        """手动注册一个可供客户端调用的函数。"""
        if not isinstance(name, str) or not name.strip():
            raise ValueError("函数名必须是非空字符串")
        if not callable(func):
            raise TypeError("注册对象必须可调用")
        with self._state_lock:
            self.functions[name] = func

    def get_global(self, name: str, default: Any = None) -> Any:
        with self._state_lock:
            return self.globals.get(name, default)

    def get_globals_snapshot(self) -> dict[str, Any]:
        with self._state_lock:
            return dict(self.globals)

    def _setup_routes(self):
        def failure(exc: Exception):
            return jsonify(success=False, error=f"{type(exc).__name__}: {exc}",
                           traceback=traceback.format_exc()), 500

        @self.app.errorhandler(HTTPException)
        def handle_http_exception(exc: HTTPException):
            return jsonify(success=False, error=exc.description or exc.name), exc.code or 500

        @self.app.get("/health")
        def health_check():
            with self._state_lock:
                return jsonify(status="healthy", initialized=self.initialized,
                               functions=list(self.functions), globals_count=len(self.globals))

        @self.app.get("/functions")
        def list_functions():
            with self._state_lock:
                return jsonify(functions=list(self.functions))

        @self.app.post("/initialize")
        def initialize_worker():
            with self._init_lock:
                if not self.initialized:
                    try:
                        self.initialize()
                    except Exception as exc:
                        return failure(exc)
                    with self._state_lock:
                        self.initialized = True
                return jsonify(success=True, globals_set=list(self.get_globals_snapshot()))

        @self.app.post("/call")
        def call_function():
            with self._state_lock:
                if not self.initialized:
                    return jsonify(success=False, error="Worker 尚未初始化"), 503

            data = request.get_json(silent=True)
            if not isinstance(data, dict):
                return jsonify(success=False, error="请求体必须是 JSON 对象"), 400
            name = data.get("function")
            arguments = data.get("arguments", {})
            if not isinstance(name, str) or not name.strip():
                return jsonify(success=False, error="函数名必须是非空字符串"), 400
            if not isinstance(arguments, (dict, list)):
                return jsonify(success=False, error="arguments 必须是对象或数组"), 400

            with self._state_lock:
                func = self.functions.get(name)
            if func is None:
                return jsonify(success=False, error=f"Function '{name}' not found"), 404

            try:
                result = func(**arguments) if isinstance(arguments, dict) else func(*arguments)
                return jsonify(success=True, result=result)
            except Exception as exc:
                return failure(exc)

        @self.app.post("/set_globals")
        def set_globals():
            data = request.get_json(silent=True)
            if not isinstance(data, dict) or any(not isinstance(key, str) or not key.strip() for key in data):
                return jsonify(success=False, error="请求体必须是键名非空的 JSON 对象"), 400
            with self._init_lock:
                with self._state_lock:
                    self.globals.update(data)
            return jsonify(success=True, variables=list(data))

        @self.app.get("/get_globals")
        def get_globals():
            snapshot = self.get_globals_snapshot()
            return jsonify(success=True, globals=snapshot, count=len(snapshot))

    @abstractmethod
    def initialize(self):
        """子类在此读取配置并加载资源。"""

    def start(self, blocking: bool = True):
        """绑定成功后才向父进程报告实际端口，端口 0 由系统分配。"""
        with self._server_lock:
            if self._server is not None:
                raise RuntimeError("Worker 已在运行")
            server = _WorkerServer(self.host, self.port, self.app)
            self._server = server
            self.actual_port = server.server_port
            try:
                print(f"WORKER_PORT:{self.actual_port}", flush=True)
                if not blocking:
                    self.server_thread = threading.Thread(target=self._serve, args=(server,), daemon=True)
                    self.server_thread.start()
                    return
            except BaseException:
                server.server_close()
                self._server = self.actual_port = self.server_thread = None
                raise
        self._serve(server)

    def _serve(self, server):
        try:
            server.serve_forever()
        finally:
            with self._server_lock:
                self._server = self.actual_port = self.server_thread = None

    def stop(self):
        """从其他线程停止监听，等待后台服务线程结束。"""
        with self._server_lock:
            server, thread = self._server, self.server_thread
        if server is not None:
            server.shutdown()
            if thread is not None and thread is not threading.current_thread():
                thread.join()


class TTSWorker(PythonWorkerBase):
    """模拟语音合成的返回值，不生成音频。"""

    def initialize(self):
        pass

    def exposed_GenerateTTSAudio(self, text: str, voice: str = "en-US",
                                 speed: float = 1.0) -> dict[str, Any]:
        """返回模拟的音频元数据。"""
        return {
            "file_path": f"output_{hash(text)}.wav",
            "duration": len(text) / 10,
            "sample_rate": self.get_global("sample_rate", 22050),
            "voice": voice,
            "text_length": len(text),
            "model_path": self.get_global("model_path", "default_model"),
            "device": self.get_global("device", "cpu")
        }

    def exposed_GetVoices(self) -> list:
        """获取可用的声音列表"""
        return [
            {"id": "en-US-male", "name": "English US Male"},
            {"id": "en-US-female", "name": "English US Female"},
            {"id": "zh-CN-female", "name": "Chinese Female"},
            {"id": "ja-JP-female", "name": "Japanese Female"}
        ]

    def exposed_GetCharacterName(self, text: str) -> list:
        return ["Alice", "Bob", "Charlie"]

    def exposed_BatchGenerate(self, texts: list, voice: str = "en-US") -> list:
        """批量生成音频"""
        return [self.exposed_GenerateTTSAudio(text, voice) for text in texts]

    def exposed_GetConfig(self) -> dict[str, Any]:
        """获取当前配置（包括全局变量）"""
        snapshot = self.get_globals_snapshot()
        return {
            "model_path": snapshot.get("model_path", "default_model"),
            "device": snapshot.get("device", "cpu"),
            "sample_rate": snapshot.get("sample_rate", 22050),
            "language": snapshot.get("language", "en-US"),
            "all_globals": snapshot
        }


class ImageProcessingWorker(PythonWorkerBase):
    """模拟图像处理的返回值，不读写文件。"""

    def initialize(self):
        pass

    def exposed_ProcessImage(self, image_path: str, operation: str = "enhance") -> dict:
        return {
            "input_path": image_path,
            "output_path": f"processed_{image_path}",
            "operation": operation,
            "status": "success"
        }

    def exposed_BatchProcess(self, image_paths: list, operation: str = "enhance") -> list:
        """批量处理图像"""
        return [self.exposed_ProcessImage(path, operation) for path in image_paths]

    def exposed_GetSupportedOperations(self) -> list:
        """获取支持的操作列表"""
        return ["enhance", "denoise", "upscale", "colorize", "segment"]


class LLMWorker(PythonWorkerBase):
    """模拟文本生成的返回值，不加载语言模型。"""

    def initialize(self):
        pass

    def exposed_Generate(self, prompt: str, max_length: int = 100,
                         temperature: float = 0.7) -> dict:
        return {
            "prompt": prompt,
            "response": f"Generated response for: {prompt}",
            "tokens_used": max_length
        }


if __name__ == "__main__":
    workers = {"tts": TTSWorker, "image": ImageProcessingWorker, "llm": LLMWorker}
    parser = argparse.ArgumentParser(description="Python Worker Server", allow_abbrev=False)
    parser.add_argument("--type", default="tts", choices=workers)
    parser.add_argument("--port", type=int, default=0, help="Port number (0 for auto)")
    parser.add_argument("--host", default="127.0.0.1")
    args = parser.parse_args()
    workers[args.type](host=args.host, port=args.port).start()
