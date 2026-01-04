# -*- coding: utf-8 -*-
"""
Python Worker 基类 - 跨平台 HTTP/JSON-RPC 方案
安装依赖: pip install flask flask-cors
"""

from flask import Flask, request, jsonify
from flask_cors import CORS
import traceback
import threading
import sys
from abc import ABC, abstractmethod
from typing import Any, Dict, Callable
import logging


class PythonWorkerBase(ABC):
    """Python Worker基类 - 使用HTTP服务器与C#通信"""

    def __init__(self, host: str = "127.0.0.1", port: int = 0):
        self.host = host
        self.port = port
        self.app = Flask(__name__)
        CORS(self.app)  # 允许跨域请求

        self.functions: Dict[str, Callable] = {}
        self.server_thread = None
        self.actual_port = None

        # 配置日志
        log = logging.getLogger('werkzeug')
        log.setLevel(logging.WARNING)

        # 自动注册所有以 'exposed_' 开头的方法
        self._register_exposed_functions()

        # 设置路由
        self._setup_routes()

    def _register_exposed_functions(self):
        """自动注册所有暴露的函数"""
        for attr_name in dir(self):
            if attr_name.startswith('exposed_'):
                func = getattr(self, attr_name)
                if callable(func):
                    func_name = attr_name[8:]  # 去掉 'exposed_' 前缀
                    self.functions[func_name] = func
                    print(f"[OK] Registered function: {func_name}")

    def register_function(self, name: str, func: Callable):
        """手动注册函数"""
        self.functions[name] = func
        print(f"[OK] Manually registered function: {name}")

    def _setup_routes(self):
        """设置HTTP路由"""

        @self.app.route('/health', methods=['GET'])
        def health_check():
            """健康检查端点"""
            return jsonify({
                "status": "healthy",
                "functions": list(self.functions.keys())
            })

        @self.app.route('/call', methods=['POST'])
        def call_function():
            """调用Python函数的主要端点"""
            try:
                data = request.get_json()
                function_name = data.get('function')
                arguments = data.get('arguments', {})

                if function_name not in self.functions:
                    return jsonify({
                        "success": False,
                        "error": f"Function '{function_name}' not found"
                    }), 404

                func = self.functions[function_name]

                # 调用函数
                if isinstance(arguments, dict):
                    result = func(**arguments)
                elif isinstance(arguments, list):
                    result = func(*arguments)
                else:
                    result = func(arguments)

                return jsonify({
                    "success": True,
                    "result": result
                })

            except Exception as e:
                error_msg = f"{type(e).__name__}: {str(e)}"
                print(f"[ERROR] {error_msg}")
                traceback.print_exc()

                return jsonify({
                    "success": False,
                    "error": error_msg,
                    "traceback": traceback.format_exc()
                }), 500

        @self.app.route('/functions', methods=['GET'])
        def list_functions():
            """列出所有可用的函数"""
            return jsonify({
                "functions": list(self.functions.keys())
            })

    @abstractmethod
    def initialize(self):
        """子类实现:初始化模型等资源"""
        pass

    def start(self, blocking: bool = True):
        """启动HTTP服务器"""
        print("=" * 60)
        print("[START] Starting Python Worker...")
        print("=" * 60)

        # 初始化资源
        print("\n[INIT] Initializing worker...")
        self.initialize()
        print("[OK] Initialization complete!")

        # 启动Flask服务器
        if blocking:
            self._start_server_blocking()
        else:
            self._start_server_threaded()

    def _start_server_blocking(self):
        """阻塞方式启动服务器"""
        # 如果port为0,让系统自动分配端口
        if self.port == 0:
            import socket
            sock = socket.socket()
            sock.bind(('', 0))
            self.actual_port = sock.getsockname()[1]
            sock.close()
        else:
            self.actual_port = self.port

        print(f"\n[OK] Worker ready on http://{self.host}:{self.actual_port}")
        print(f"[OK] Available functions: {list(self.functions.keys())}")
        print(f"\n[INFO] Use Ctrl+C to stop\n")
        print("=" * 60)

        # 输出端口号供C#程序读取
        sys.stdout.flush()
        print(f"WORKER_PORT:{self.actual_port}")
        sys.stdout.flush()

        self.app.run(host=self.host, port=self.actual_port, debug=False)

    def _start_server_threaded(self):
        """线程方式启动服务器(非阻塞)"""
        self.server_thread = threading.Thread(
            target=self._start_server_blocking,
            daemon=True
        )
        self.server_thread.start()


# ========== TTS Worker 示例 ==========

# class TTSWorker(PythonWorkerBase):
#     """TTS模型Worker示例"""

#     def initialize(self):
#         """加载TTS模型"""
#         print("  [LOAD] Loading TTS model...")
#         # 这里加载你的实际TTS模型
#         # import torch
#         # self.model = torch.load('tts_model.pth')
#         # self.vocoder = load_vocoder()

#         self.model_loaded = True
#         print("  [OK] TTS model loaded successfully!")

#     def exposed_GenerateTTSAudio(self, text: str, voice: str = "en-US",
#                                  speed: float = 1.0) -> Dict[str, Any]:
#         """生成TTS音频"""
#         print(f"  [TTS] Generating TTS: '{text[:50]}...' (voice: {voice})")

#         # 这里调用实际的TTS模型
#         # audio_data = self.model.synthesize(text, voice, speed)
#         # output_path = f"output_{hash(text)}.wav"
#         # save_audio(audio_data, output_path)

#         # 模拟返回结果
#         return {
#             "file_path": f"output_{hash(text)}.wav",
#             "duration": len(text) * 0.1,
#             "sample_rate": 22050,
#             "voice": voice,
#             "text_length": len(text)
#         }

#     def exposed_GetVoices(self) -> list:
#         """获取可用的声音列表"""
#         return [
#             {"id": "en-US-male", "name": "English US Male"},
#             {"id": "en-US-female", "name": "English US Female"},
#             {"id": "zh-CN-female", "name": "Chinese Female"},
#             {"id": "ja-JP-female", "name": "Japanese Female"}
#         ]

#     def exposed_GetCharacterName(self, text: str) -> list:
#         return ["Alice", "Bob", "Charlie"]

#     def exposed_BatchGenerate(self, texts: list, voice: str = "en-US") -> list:
#         """批量生成音频"""
#         results = []
#         for text in texts:
#             result = self.exposed_GenerateTTSAudio(text, voice)
#             results.append(result)
#         return results


# ========== 图像处理 Worker 示例 ==========

# class ImageProcessingWorker(PythonWorkerBase):
#     """图像处理Worker示例"""

#     def initialize(self):
#         print("  Loading image processing model...")
#         # import cv2
#         # import torch
#         # self.model = torch.load('image_model.pth')
#         print("  Image model loaded!")

#     def exposed_ProcessImage(self, image_path: str, operation: str = "enhance") -> Dict:
#         """处理单张图像"""
#         print(f"  Processing: {image_path} ({operation})")

#         # 实际的图像处理逻辑
#         # image = cv2.imread(image_path)
#         # processed = self.model.process(image, operation)
#         # output_path = f"processed_{image_path}"
#         # cv2.imwrite(output_path, processed)

#         return {
#             "input_path": image_path,
#             "output_path": f"processed_{image_path}",
#             "operation": operation,
#             "status": "success"
#         }

#     def exposed_BatchProcess(self, image_paths: list, operation: str = "enhance") -> list:
#         """批量处理图像"""
#         return [self.exposed_ProcessImage(path, operation) for path in image_paths]

#     def exposed_GetSupportedOperations(self) -> list:
#         """获取支持的操作列表"""
#         return ["enhance", "denoise", "upscale", "colorize", "segment"]


# ========== LLM Worker 示例 ==========

# class LLMWorker(PythonWorkerBase):
#     """大语言模型Worker示例"""

#     def initialize(self):
#         print("  Loading LLM...")
#         # from transformers import AutoModelForCausalLM, AutoTokenizer
#         # self.model = AutoModelForCausalLM.from_pretrained("model_name")
#         # self.tokenizer = AutoTokenizer.from_pretrained("model_name")
#         print("  LLM loaded!")

#     def exposed_Generate(self, prompt: str, max_length: int = 100,
#                          temperature: float = 0.7) -> Dict:
#         """生成文本"""
#         print(f"  Generating response for: '{prompt[:50]}...'")

#         # 实际的生成逻辑
#         # inputs = self.tokenizer(prompt, return_tensors="pt")
#         # outputs = self.model.generate(**inputs, max_length=max_length)
#         # response = self.tokenizer.decode(outputs[0])

#         return {
#             "prompt": prompt,
#             "response": f"Generated response for: {prompt}",
#             "tokens_used": max_length
#         }


# ========== 入口点 ==========

# if __name__ == "__main__":
#     import argparse

#     parser = argparse.ArgumentParser(description='Python Worker Server')
#     parser.add_argument('--type', type=str, default='tts',
#                         choices=['tts', 'image', 'llm'],
#                         help='Worker type')
#     parser.add_argument('--port', type=int, default=1234,
#                         help='Port number (1234 for auto)')
#     parser.add_argument('--host', type=str, default='127.0.0.1',
#                         help='Host address')

#     args = parser.parse_args()

#     # 根据类型创建对应的Worker
#     workers = {
#         'tts': TTSWorker,
#         # 'image': ImageProcessingWorker,
#         # 'llm': LLMWorker
#     }

#     WorkerClass = workers.get(args.type, TTSWorker)
#     worker = WorkerClass(host=args.host, port=args.port)

#     try:
#         worker.start(blocking=True)
#     except KeyboardInterrupt:
#         print("\n\n[INFO] Worker stopped by user")
#     except Exception as e:
#         print(f"\n[ERROR] Worker error: {e}")
#         traceback.print_exc()
#         sys.exit(1)
