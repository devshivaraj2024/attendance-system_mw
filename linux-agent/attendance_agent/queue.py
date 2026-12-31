"""Durable local event queue, stored as JSON Lines.

Mirrors the Windows agent's queue: append-only writes, prefix removal only
after the server confirms receipt, and an oldest-first cap so a long-offline
machine cannot fill its own disk.
"""

from __future__ import annotations

import json
import logging
import os
import tempfile
import threading
from typing import Any

log = logging.getLogger(__name__)


class EventQueue:
    def __init__(self, path: str, max_events: int) -> None:
        self._path = path
        self._max_events = max_events

        # Both the D-Bus signal thread and the flush loop touch the file.
        self._lock = threading.RLock()

        os.makedirs(os.path.dirname(path), exist_ok=True)

    @property
    def path(self) -> str:
        return self._path

    def enqueue(self, event: dict[str, Any]) -> None:
        with self._lock:
            with open(self._path, "a", encoding="utf-8") as fh:
                fh.write(json.dumps(event, separators=(",", ":")) + "\n")

                # fsync before returning: an event acknowledged in memory but
                # lost to a power cut is exactly what the queue exists to stop.
                fh.flush()
                os.fsync(fh.fileno())

            log.info(
                "Queued %s for %s at %s",
                event.get("eventType"),
                event.get("username"),
                event.get("timestamp"),
            )

            self._trim_if_oversized()

    def peek(self, max_count: int) -> list[dict[str, Any]]:
        with self._lock:
            return self._read_all()[:max_count]

    def dequeue(self, count: int) -> None:
        """Drop the first `count` events. Only ever called for events the server confirmed."""
        if count <= 0:
            return

        with self._lock:
            remaining = self._read_all()[count:]
            self._rewrite(remaining)
            log.info("Removed %d sent events; %d still queued.", count, len(remaining))

    def count(self) -> int:
        with self._lock:
            return len(self._read_all())

    def _read_all(self) -> list[dict[str, Any]]:
        if not os.path.exists(self._path):
            return []

        events: list[dict[str, Any]] = []

        with open(self._path, "r", encoding="utf-8") as fh:
            for line in fh:
                line = line.strip()
                if not line:
                    continue
                try:
                    events.append(json.loads(line))
                except json.JSONDecodeError:
                    # A torn final line from an interrupted write. Skipping it
                    # loses one event; refusing the file would lose all of them.
                    log.warning("Skipping an unreadable line in %s", self._path)

        return events

    def _rewrite(self, events: list[dict[str, Any]]) -> None:
        # Write to a temp file in the same directory and rename: rename is
        # atomic on POSIX, so a crash mid-rewrite leaves the old queue intact
        # rather than a truncated one.
        directory = os.path.dirname(self._path)
        fd, temp_path = tempfile.mkstemp(dir=directory, prefix=".queue-", suffix=".tmp")

        try:
            with os.fdopen(fd, "w", encoding="utf-8") as fh:
                for event in events:
                    fh.write(json.dumps(event, separators=(",", ":")) + "\n")
                fh.flush()
                os.fsync(fh.fileno())

            os.replace(temp_path, self._path)
            os.chmod(self._path, 0o600)
        except Exception:
            if os.path.exists(temp_path):
                os.unlink(temp_path)
            raise

    def _trim_if_oversized(self) -> None:
        events = self._read_all()
        if len(events) <= self._max_events:
            return

        drop = len(events) - self._max_events

        # Loud: this is real attendance data being discarded, and the journal is
        # the only trace it will leave.
        log.error(
            "Local queue exceeded %d events; discarding the %d oldest. This machine has been "
            "unable to reach the server for a long time and attendance data has been LOST.",
            self._max_events,
            drop,
        )

        self._rewrite(events[drop:])
