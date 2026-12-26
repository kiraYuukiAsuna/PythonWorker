"""Real subprocess for lifecycle tests. Only the tests launch this worker."""

import os
import sys
import time
from pathlib import Path

from python_worker import PythonWorkerBase


class TestWorker(PythonWorkerBase):
    def initialize(self):
        if marker := self.get_global("block"):
            Path(marker).write_text(str(os.getpid()), encoding="utf-8")
            release = self.get_global("release")
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                if release and Path(release).exists():
                    break
                time.sleep(0.02)
        if self.get_global("fail"):
            raise ValueError("init failed")
        self.initial = self.get_global("name")

    def exposed_state(self):
        return {"pid": os.getpid(), "initial": self.initial, "name": self.get_global("name")}

    def exposed_fail(self):
        raise ValueError("function failed")

    def exposed_exit(self, marker=None):
        if marker is not None:
            with Path(marker).open("a", encoding="utf-8") as file:
                file.write("called\n")
        os._exit(1)


if __name__ == "__main__":
    if "--early-exit" in sys.argv:
        print("fatal startup stderr line", file=sys.stderr, flush=True)
        sys.exit(42)
    TestWorker().start()
