"""Sends records of the standard logging module in the background. Rules: sdks/SPEC.md"""
from __future__ import annotations

import collections
import datetime as _dt
import gzip
import json
import logging
import os
import socket
import sys
import threading
import time
import traceback
import urllib.error
import urllib.request
import uuid

__all__ = ["RingpineHandler"]

_PREFIX = "RINGPINE"
_MAX_BYTES = 1_000_000
_STANDARD = set(vars(logging.LogRecord("", 0, "", 0, "", (), None))) | {"message", "asctime", "taskName"}


def _level(n: int) -> str:
    return "trace" if n < 10 else "debug" if n < 20 else "info" if n < 30 else "warn" if n < 40 else "error" if n < 50 else "fatal"


def _span() -> dict:
    trace = sys.modules.get("opentelemetry.trace")  # only when the application already uses it
    if trace is None:
        return {}
    c = trace.get_current_span().get_span_context()
    return {"@tr": format(c.trace_id, "032x"), "@sp": format(c.span_id, "016x")} if c.is_valid else {}


class RingpineHandler(logging.Handler):
    def __init__(self, url: str, key: str, service: str | None = None, env: str | None = None, version: str | None = None, commit: str | None = None, level: int = logging.NOTSET, *, queue_limit: int = 10_000, batch_size: int = 500, period: float = 2.0, close_timeout: float = 5.0):
        super().__init__(level)
        if not url:
            raise ValueError("url is required")
        self._url = url.rstrip("/") + "/ingest"
        self._key = key
        get = os.environ.get
        common = {"service": service or os.path.basename(sys.argv[0] or "python"), "env": env or get(_PREFIX + "_ENV"), "version": version or get(_PREFIX + "_VERSION"), "commit": commit or get(_PREFIX + "_COMMIT"), "host": socket.gethostname()}
        self._common = {k: v for k, v in common.items() if v}
        self._limit, self._batch, self._period, self._close_timeout = queue_limit, batch_size, period, close_timeout
        self._start()
        if hasattr(os, "register_at_fork"):
            os.register_at_fork(after_in_child=self._start)

    def _start(self) -> None:
        # Threads do not survive a fork, and the parent still sends what it had queued.
        self._queue: collections.deque[bytes] = collections.deque()
        self._cond = threading.Condition()
        self._closed = self._abort = self._hurry = self._complained = False
        self._busy = False
        self.dropped = 0
        self._reported = 0
        self._pending = 0  # taken from the queue, no answer yet
        self._late = 0.0
        self._thread: threading.Thread | None = None

    def emit(self, record: logging.LogRecord) -> None:
        if record.name.startswith("urllib3") and threading.current_thread() is self._thread:
            return
        try:
            line = self._line(record)
        except Exception:
            self.handleError(record)
            return
        self._put(line)

    def _put(self, line: bytes, front: bool = False) -> None:  # front: our own note about lost lines fits even in a full queue
        with self._cond:
            if self._closed:
                return
            if len(self._queue) >= self._limit and not front:
                self.dropped += 1
                return
            (self._queue.appendleft if front else self._queue.append)(line)
            if self._thread is None:
                self._thread = threading.Thread(target=self._loop, name="log-sender", daemon=True)
                self._thread.start()
            if len(self._queue) == 1 or len(self._queue) >= self._batch:
                self._cond.notify_all()

    def _line(self, r: logging.LogRecord) -> bytes:
        e: dict = {"@t": _dt.datetime.fromtimestamp(r.created, _dt.timezone.utc).isoformat(), "@l": _level(r.levelno), "@m": r.getMessage(), "logger": r.name, **self._common, **_span()}
        if r.args and isinstance(r.msg, str):
            e["@mt"] = r.msg
        if r.exc_info and r.exc_info[0]:
            e["@x"] = "".join(traceback.format_exception(*r.exc_info)).rstrip()
        elif r.levelno >= logging.ERROR:
            e.update({"code.file.path": r.pathname, "code.line.number": r.lineno, "code.function.name": r.funcName})
        for k, v in vars(r).items():
            if k not in _STANDARD and not k.startswith("_"):
                e[k] = v
        return json.dumps(e, default=str, ensure_ascii=False).encode("utf-8", "replace") + b"\n"

    def _loop(self) -> None:
        while True:
            with self._cond:
                self._cond.wait_for(lambda: self._queue or self._closed)
                if self._queue and not self._closed and not self._hurry:
                    self._cond.wait_for(lambda: self._closed or self._hurry or len(self._queue) >= self._batch, self._period)
                if not self._queue:
                    if self._closed:
                        return
                    continue
                lines, size = [], 0
                while self._queue and len(lines) < self._batch and size < _MAX_BYTES:
                    lines.append(self._queue.popleft())
                    size += len(lines[-1])
                self._busy = True
                self._pending = len(lines)
            try:
                self._deliver(lines)
            finally:
                with self._cond:
                    self._busy = False
                    self._cond.notify_all()
            if self._abort:
                return
            lost = self.dropped - self._reported
            if lost > 0 and not self._closed and not self._complained:
                self._reported = self.dropped
                r = logging.LogRecord(_PREFIX.lower(), logging.WARNING, __file__, 0, "%s log lines were dropped before they could be sent", (lost,), None)
                r.Dropped = lost
                self._put(self._line(r), True)

    def _deliver(self, lines: list[bytes]) -> None:
        batch_id = uuid.uuid4().hex  # the server drops a second copy of the same batch
        wait = 0.5
        while not self._abort:
            after = 0.0
            req = urllib.request.Request(self._url, gzip.compress(b"".join(lines), 1), {"Content-Type": "application/vnd.serilog.clef", "Content-Encoding": "gzip", "X-Api-Key": self._key, "X-Batch-Id": batch_id}, method="POST")
            try:
                with urllib.request.urlopen(req, timeout=30) as r:
                    r.read()
                self._settle(len(lines))
                self._complained = False
                return
            except urllib.error.HTTPError as e:
                body = e.read(500).decode("utf-8", "replace")
                if e.code == 413 and len(lines) > 1:
                    half = len(lines) // 2
                    self._deliver(lines[:half])
                    self._deliver(lines[half:])
                    return
                if 400 <= e.code < 500 and e.code not in (408, 429):
                    self._settle(len(lines), True)
                    self._complain(f"the server refused {len(lines)} log lines: {e.code} {body}")
                    return
                try:
                    after = float(e.headers.get("Retry-After") or 0)
                except ValueError:
                    pass
                self._complain(f"server answered {e.code}; will keep trying")
            except OSError as e:
                self._complain(f"cannot reach {self._url}: {e}; will keep trying")
            pause = after or wait
            until = time.monotonic() + (min(pause, 0.5) if self._closed else pause)
            with self._cond:
                closed = self._closed
                self._cond.wait_for(lambda: self._abort or self._closed != closed, max(0.0, until - time.monotonic()))
            wait = min(wait * 2, 30.0)
        self._settle(len(lines), True)

    def _settle(self, n: int, lost: bool = False) -> None:
        with self._cond:
            self._pending -= n
            if lost:
                self.dropped += n

    def _complain(self, text: str) -> None:
        if not self._complained:
            self._complained = True
            self._say(text)

    @staticmethod
    def _say(text: str) -> None:
        try:
            print(f"[{_PREFIX.lower()}] {text}", file=sys.stderr)
        except (OSError, ValueError):  # stderr is closed
            pass

    def flush(self, timeout: float | None = None) -> bool:
        """Waits until everything queued so far is handled. Returns False when the time ran out first."""
        if self._thread is None or not self._thread.is_alive():
            return True
        with self._cond:
            self._hurry = True
            self._cond.notify_all()
            ok = self._cond.wait_for(lambda: not self._queue and not self._busy, self._close_timeout if timeout is None else timeout)
            self._hurry = False
            self._late = 0.0 if ok else time.monotonic()
        return ok

    def close(self) -> None:
        with self._cond:
            already, self._closed = self._closed, True
            self._cond.notify_all()
        if not already and self._thread is not None and self._thread is not threading.current_thread():
            # logging.shutdown() calls flush() and then close(): the waiting time is not spent twice
            self._thread.join(0.2 if time.monotonic() - self._late < 1 else self._close_timeout)
            if self._thread.is_alive():
                with self._cond:
                    self._abort = True
                    self._cond.notify_all()
        if not already:
            with self._cond:
                self.dropped += len(self._queue)
                self._queue.clear()
                lost = self.dropped - self._reported + self._pending
            if lost > 0:
                self._say(f"{lost} log lines were not delivered before the application closed")
        super().close()
