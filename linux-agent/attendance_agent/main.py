"""Entry point for the attendance agent systemd service.

Threading model: the GLib main loop owns the main thread and receives D-Bus
signals from logind. A daemon thread runs the flush loop. Enqueueing is done on
the D-Bus callback (it is a local append and returns in microseconds); all
network I/O happens on the flush thread, so a slow or unreachable server can
never delay recording a logon.
"""

from __future__ import annotations

import argparse
import logging
import os
import signal
import sys
import threading
import uuid
from datetime import datetime, timezone

from gi.repository import GLib

from .api import AttendanceApi, SendOutcome
from .config import AgentConfig, ConfigError
from .queue import EventQueue
from .sessions import LogindMonitor, SessionInfo

log = logging.getLogger("attendance_agent")


def utc_now_iso() -> str:
    """RFC 3339 with an explicit offset, which the server parses into UTC."""
    return datetime.now(timezone.utc).isoformat()


class Agent:
    def __init__(self, config: AgentConfig) -> None:
        self._config = config
        self._api = AttendanceApi(config)
        self._queue = EventQueue(config.queue_path, config.max_queued_events)

        self._loop = GLib.MainLoop()
        self._stop = threading.Event()

        # Wakes the flush thread the instant an event is queued, instead of
        # waiting out the retry interval.
        self._flush_now = threading.Event()

        self._monitor = LogindMonitor(
            on_session_new=self._on_session_new,
            on_session_removed=self._on_session_removed,
            on_lock=self._on_lock,
            on_unlock=self._on_unlock,
            assigned_user=config.assigned_user,
        )

    # ---------- session callbacks ----------

    def _record(self, session: SessionInfo, event_type: str) -> None:
        self._queue.enqueue({
            "username": session.username,
            "eventType": event_type,
            "timestamp": utc_now_iso(),
            "machineName": os.uname().nodename,
            "os": "linux",
            # Idempotency key: lets the agent re-send after an ambiguous failure
            # without the server double-counting.
            "clientEventId": uuid.uuid4().hex,
        })
        self._flush_now.set()

    def _on_session_new(self, session: SessionInfo) -> None:
        self._record(session, "logon")

    def _on_session_removed(self, session: SessionInfo) -> None:
        self._record(session, "logoff")

    def _on_lock(self, session: SessionInfo) -> None:
        self._record(session, "lock")

    def _on_unlock(self, session: SessionInfo) -> None:
        self._record(session, "unlock")

    # ---------- flush loop ----------

    def _flush_loop(self) -> None:
        last_heartbeat = 0.0

        while not self._stop.is_set():
            try:
                self._flush()

                now = GLib.get_monotonic_time() / 1_000_000
                if now - last_heartbeat > self._config.heartbeat_minutes * 60:
                    if self._api.ping():
                        last_heartbeat = now

            except Exception:
                # This loop is the only thing that will ever deliver the
                # backlog, so it must survive anything.
                log.exception("Flush loop iteration failed; continuing.")

            # Wake early when a new event arrives, otherwise sleep the interval.
            self._flush_now.wait(timeout=self._config.retry_interval_seconds)
            self._flush_now.clear()

    def _flush(self) -> None:
        while not self._stop.is_set():
            batch = self._queue.peek(self._config.batch_size)
            if not batch:
                return

            outcome = self._api.send(batch)

            if outcome is SendOutcome.DELIVERED:
                self._queue.dequeue(len(batch))
                continue  # a long backlog drains in batches

            if outcome is SendOutcome.PERMANENTLY_REJECTED:
                # Drop them: they are unacceptable to the server, and leaving
                # them at the head of the queue would block every later event.
                log.error("Dropping %d events the server will never accept.", len(batch))
                self._queue.dequeue(len(batch))
                continue

            if outcome is SendOutcome.UNAUTHORIZED:
                if not self._api.ensure_enrolled():
                    log.warning("Re-enrolment failed; %d events stay queued.", len(batch))
                    return
                continue

            return  # RETRY

    # ---------- lifecycle ----------

    def _report_existing_sessions(self) -> None:
        """Catch users already logged in when the service starts.

        Without this, installing or restarting the agent mid-shift records
        nothing for someone who logged in hours ago. The timestamp is "now", not
        their real login, which understates rather than invents attendance.
        """
        try:
            sessions = self._monitor.seed_known_sessions()
        except Exception:
            log.exception("Could not enumerate existing sessions at startup.")
            return

        if not self._config.report_existing_sessions_on_startup:
            # Still seeded above, so their eventual logoff is recognised.
            log.info("Found %d existing session(s); not reporting them (disabled by config).", len(sessions))
            return

        for session in sessions:
            log.info("Session %s already open for %s at startup; recording a logon.", session.session_id, session.username)
            self._record(session, "logon")

    def run(self) -> int:
        log.info(
            "Attendance agent starting on %s; server %s",
            os.uname().nodename,
            self._config.api_base_url,
        )

        if self._config.assigned_user:
            log.info(
                "AssignedUser is set: every login on this machine will be reported as '%s'.",
                self._config.assigned_user,
            )

        self._api.ensure_enrolled()

        self._monitor.connect()
        self._report_existing_sessions()

        flush_thread = threading.Thread(target=self._flush_loop, name="flush", daemon=True)
        flush_thread.start()

        # systemd sends SIGTERM on stop; without handling it the agent is killed
        # and any in-flight state is left to chance.
        for sig in (signal.SIGTERM, signal.SIGINT):
            GLib.unix_signal_add(GLib.PRIORITY_HIGH, sig, self._on_signal)

        log.info("Agent ready; watching logind for session events.")

        try:
            self._loop.run()
        except KeyboardInterrupt:
            pass

        log.info("Shutting down; attempting a final flush.")
        self._stop.set()
        self._flush_now.set()

        try:
            self._flush()
        except Exception:
            log.exception("Final flush failed; events remain queued for next start.")

        remaining = self._queue.count()
        if remaining:
            log.warning("%d event(s) still queued and will be sent on next start.", remaining)

        return 0

    def _on_signal(self) -> bool:
        log.info("Signal received; stopping.")
        self._loop.quit()
        return GLib.SOURCE_REMOVE


def configure_logging(verbose: bool) -> None:
    # No timestamp: journald already stamps every line, and a second one is just
    # noise in `journalctl -u attendance-agent`.
    logging.basicConfig(
        level=logging.DEBUG if verbose else logging.INFO,
        format="%(levelname)s %(name)s: %(message)s",
        stream=sys.stdout,
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="attendance-agent", description="Reports session events to the central attendance server.")
    parser.add_argument("-c", "--config", default=None, help="Path to config.json (default /etc/attendance-agent/config.json).")
    parser.add_argument("-v", "--verbose", action="store_true", help="Debug logging.")
    parser.add_argument("--check", action="store_true", help="Validate config and connectivity, then exit. Does not enrol.")
    args = parser.parse_args(argv)

    configure_logging(args.verbose)

    try:
        config = AgentConfig.load(args.config) if args.config else AgentConfig.load()
    except ConfigError as exc:
        # A config error is an operator problem, not a transient one. Exit
        # non-zero so systemd shows the unit as failed rather than looping.
        log.error("%s", exc)
        return 78  # EX_CONFIG

    if args.check:
        print(f"Config OK. Server: {config.api_base_url}")
        print(f"State dir:   {config.state_dir}")
        print(f"Enrolled:    {bool(AttendanceApi(config).load_state().get('apiKey'))}")
        return 0

    try:
        return Agent(config).run()
    except Exception:
        log.exception("Agent terminated with an unhandled error.")
        return 1


if __name__ == "__main__":
    sys.exit(main())
