import io
import socket
import threading
import unittest
from concurrent.futures import ThreadPoolExecutor
from contextlib import redirect_stdout, redirect_stderr

from python_worker import PythonWorkerBase


class SampleWorker(PythonWorkerBase):
    def initialize(self):
        self.initial = self.get_global("value")

    def exposed_(self):
        return "ignored"

    def exposed_echo(self, value):
        return value


class WorkerTests(unittest.TestCase):
    def setUp(self):
        self.worker = SampleWorker()
        self.client = self.worker.app.test_client()

    def test_initialization_order_and_argument_shapes(self):
        call = {"function": "echo", "arguments": {"value": 7}}
        self.assertEqual(503, self.client.post("/call", json=call).status_code)
        self.assertTrue(self.client.post("/set_globals", json={"value": 42}).json["success"])
        self.assertTrue(self.client.post("/initialize").json["success"])
        self.assertEqual(42, self.worker.initial)
        self.assertEqual(7, self.client.post("/call", json=call).json["result"])
        self.assertEqual(8, self.client.post("/call", json={**call, "arguments": [8]}).json["result"])
        self.assertEqual(404, self.client.post("/call", json={"function": "missing"}).status_code)

    def test_bad_requests_do_not_run_functions_or_partially_change_state(self):
        self.client.post("/initialize")
        for payload in ([], {}, {"function": []}, {"function": "echo", "arguments": 1}):
            with self.subTest(payload=payload):
                self.assertEqual(400, self.client.post("/call", json=payload).status_code)
        self.assertEqual(400, self.client.post("/set_globals", json={"a": 1, " ": 2}).status_code)
        self.assertEqual({}, self.worker.globals)

    def test_register_function_validation_and_bare_exposed_ignored(self):
        self.assertNotIn("", self.worker.functions)
        with self.assertRaises(ValueError):
            self.worker.register_function(" ", lambda: None)
        with self.assertRaises(TypeError):
            self.worker.register_function("not_callable", 123)

    def test_unknown_route_and_wrong_method_return_json(self):
        not_found = self.client.get("/unknown")
        self.assertEqual(404, not_found.status_code)
        self.assertFalse(not_found.json["success"])

        wrong_method = self.client.get("/call")
        self.assertEqual(405, wrong_method.status_code)
        self.assertFalse(wrong_method.json["success"])

    def test_concurrent_initialize_runs_once_and_does_not_block_health_or_503(self):
        entered = threading.Event()
        release = threading.Event()
        calls = []

        def initialize():
            calls.append(1)
            entered.set()
            release.wait(3)

        self.worker.initialize = initialize
        with ThreadPoolExecutor(2) as executor:
            first = executor.submit(self.client.post, "/initialize")
            self.assertTrue(entered.wait(2))
            try:
                health = self.worker.app.test_client().get("/health")
                self.assertEqual(200, health.status_code)
                self.assertFalse(health.json["initialized"])

                unready = self.worker.app.test_client().post("/call", json={"function": "echo", "arguments": [1]})
                self.assertEqual(503, unready.status_code)

                second = executor.submit(self.worker.app.test_client().post, "/initialize")
                try:
                    second.result(timeout=0.2)
                except TimeoutError:
                    pass
            finally:
                release.set()
            self.assertTrue(first.result().json["success"])
            self.assertTrue(second.result().json["success"])
        self.assertEqual(1, len(calls))

    def test_failed_bind_never_advertises_a_port(self):
        output = io.StringIO()
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen()
            self.worker.port = listener.getsockname()[1]
            with redirect_stdout(output), redirect_stderr(io.StringIO()):
                with self.assertRaises((OSError, SystemExit)):
                    self.worker.start()
        self.assertNotIn("WORKER_PORT:", output.getvalue())

    def test_background_server_can_be_stopped_and_releases_its_port(self):
        with redirect_stdout(io.StringIO()):
            self.worker.start(blocking=False)
            thread = self.worker.server_thread
            port = self.worker.actual_port
            try:
                self.assertTrue(thread.is_alive())
                self.assertGreater(port, 0)
                with self.assertRaises(RuntimeError):
                    self.worker.start(blocking=False)
            finally:
                self.worker.stop()
            self.worker.stop()
            self.assertFalse(thread.is_alive())
            with socket.socket() as probe:
                probe.bind(("127.0.0.1", port))
