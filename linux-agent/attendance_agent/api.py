"""HTTP client for the central attendance API.

Uses urllib from the standard library rather than requests, so the .deb depends
only on python3, python3-dbus and python3-gi. Every one of those is already
present on a stock Ubuntu desktop, which keeps the package installable on a
locked-down machine with no package mirror beyond the base archive.
"""

from __future__ import annotations

import enum
import json
import logging
import os
import ssl
import stat
import urllib.error
import urllib.request
from typing import Any

from .config import AgentConfig

log = logging.getLogger(__name__)

AGENT_VERSION = "1.0.0"


class SendOutcome(enum.Enum):
    """The caller's only decisions are drop, keep, or re-enrol."""

    DELIVERED = "delivered"
    RETRY = "retry"
    UNAUTHORIZED = "unauthorized"
    PERMANENTLY_REJECTED = "rejected"


class StateUnavailable(Exception):
    """State file exists but cannot be read.

    Deliberately distinct from "not enrolled": treating an unreadable state file
    as "no key" would make the agent enrol again, save again, fail to read
    again, and loop -- rotating this machine's key against the server every time.
    """


class AttendanceApi:
    def __init__(self, config: AgentConfig) -> None:
        self._config = config
        self._ssl_context = self._build_ssl_context()

    def _build_ssl_context(self) -> ssl.SSLContext | None:
        if not self._config.api_base_url.startswith("https://"):
            return None

        if not self._config.verify_tls:
            log.warning(
                "TLS verification is DISABLED by config. The API key is exposed to interception. "
                "Never do this against a production server."
            )
            ctx = ssl.create_default_context()
            ctx.check_hostname = False
            ctx.verify_mode = ssl.CERT_NONE
            return ctx

        if self._config.ca_bundle:
            return ssl.create_default_context(cafile=self._config.ca_bundle)

        return ssl.create_default_context()

    # ---------- state ----------

    def load_state(self) -> dict[str, Any]:
        path = self._config.state_path

        if not os.path.exists(path):
            return {}

        try:
            with open(path, "r", encoding="utf-8") as fh:
                return json.load(fh)
        except json.JSONDecodeError:
            # Corrupt content is genuinely unrecoverable and re-enrolling IS the
            # right fix. Remove it so the retry does not read it again.
            log.error("State file %s is corrupt; discarding it and re-enrolling.", path)
            try:
                os.unlink(path)
            except OSError:
                pass
            return {}
        except (PermissionError, OSError) as exc:
            raise StateUnavailable(
                f"State file {path} exists but could not be read ({exc}). Not re-enrolling, "
                f"to avoid rotating this machine's key in a loop. Check that the agent's user "
                f"can read this file."
            ) from exc

    def save_state(self, state: dict[str, Any]) -> None:
        path = self._config.state_path
        os.makedirs(os.path.dirname(path), exist_ok=True)

        with open(path, "w", encoding="utf-8") as fh:
            json.dump(state, fh, indent=2)

        # The file holds a live credential. 0600 keeps it away from every other
        # local user; without it, any user on the box could read the key and
        # forge attendance for a colleague.
        os.chmod(path, stat.S_IRUSR | stat.S_IWUSR)

    # ---------- enrolment ----------

    def ensure_enrolled(self) -> bool:
        try:
            state = self.load_state()
        except StateUnavailable as exc:
            log.error("%s", exc)
            return False

        if state.get("apiKey"):
            return True

        # A hand-issued key in config wins: that machine was provisioned
        # deliberately and should not consume an install key.
        if self._config.api_key:
            log.info("Using the pre-issued API key from the config file.")
            self.save_state({"apiKey": self._config.api_key})
            return True

        if not self._config.install_key:
            log.error("Not enrolled, and neither InstallKey nor ApiKey is configured.")
            return False

        return self._enroll()

    def _enroll(self) -> bool:
        payload = {
            "installKey": self._config.install_key,
            "machineName": os.uname().nodename,
            "os": "linux",
            "agentVersion": AGENT_VERSION,
        }

        try:
            status, body = self._request("POST", "/api/agents/enroll", payload)
        except urllib.error.URLError as exc:
            log.warning("Enrolment could not reach %s (%s); will retry.", self._config.api_base_url, exc.reason)
            return False

        if status == 401:
            log.error("Enrolment rejected: the InstallKey in the config file is not accepted by the server.")
            return False

        if status == 403:
            log.error("Enrolment rejected: self-enrolment is disabled on the server. Ask an administrator to issue a key for this machine.")
            return False

        if status != 200 or not body:
            log.warning("Enrolment failed with HTTP %s; will retry.", status)
            return False

        api_key = body.get("apiKey")
        if not api_key:
            log.error("Enrolment returned no API key.")
            return False

        self.save_state({
            "apiKey": api_key,
            "keyId": body.get("keyId"),
            "agentId": body.get("agentId"),
        })

        log.info("Enrolled with the central server as agent %s (%s).", body.get("agentId"), body.get("machineName"))
        return True

    # ---------- sending ----------

    def send(self, events: list[dict[str, Any]]) -> SendOutcome:
        if not events:
            return SendOutcome.DELIVERED

        try:
            state = self.load_state()
        except StateUnavailable as exc:
            # RETRY, not UNAUTHORIZED: UNAUTHORIZED would trigger a re-enrol,
            # which is the loop StateUnavailable exists to prevent.
            log.error("%s", exc)
            return SendOutcome.RETRY

        api_key = state.get("apiKey")
        if not api_key:
            return SendOutcome.UNAUTHORIZED

        try:
            status, body = self._request("POST", "/api/attendance/events", {"events": events}, api_key=api_key)
        except urllib.error.URLError as exc:
            log.info("Cannot reach the server (%s); %d events stay queued.", exc.reason, len(events))
            return SendOutcome.RETRY

        if status in (401, 403):
            log.warning("Server rejected our API key (HTTP %s). Re-enrolling.", status)
            self.save_state({})
            return SendOutcome.UNAUTHORIZED

        if 200 <= status < 300:
            if body:
                # Duplicates count as success: that is exactly what a retry after
                # an ambiguous failure looks like.
                log.info(
                    "Sent %d: accepted=%s duplicates=%s rejected=%s",
                    len(events), body.get("accepted"), body.get("duplicates"), body.get("rejected"),
                )
                for error in (body.get("errors") or [])[:5]:
                    log.warning("Server rejected an event: %s", error)
            return SendOutcome.DELIVERED

        if status == 400:
            # The server will never accept these. Keeping them would block the
            # head of the queue forever and lose every later event behind them.
            log.error("Server permanently rejected a batch of %d events: %s", len(events), body)
            return SendOutcome.PERMANENTLY_REJECTED

        log.warning("Send failed with HTTP %s; keeping events queued.", status)
        return SendOutcome.RETRY

    def ping(self) -> bool:
        try:
            state = self.load_state()
        except StateUnavailable:
            return False

        api_key = state.get("apiKey")
        if not api_key:
            return False

        try:
            status, _ = self._request("GET", "/api/attendance/ping", None, api_key=api_key)
        except urllib.error.URLError:
            return False

        if status in (401, 403):
            log.warning("Heartbeat rejected; the key was revoked or rotated. Re-enrolling.")
            self.save_state({})
            return False

        return 200 <= status < 300

    # ---------- transport ----------

    def _request(
        self,
        method: str,
        path: str,
        payload: dict[str, Any] | None,
        api_key: str | None = None,
    ) -> tuple[int, dict[str, Any] | None]:
        url = self._config.api_base_url + path
        data = json.dumps(payload).encode("utf-8") if payload is not None else None

        request = urllib.request.Request(url, data=data, method=method)
        request.add_header("Content-Type", "application/json")
        request.add_header("Accept", "application/json")
        request.add_header("User-Agent", f"AttendanceAgent/{AGENT_VERSION} (Linux)")

        if api_key:
            request.add_header("X-Api-Key", api_key)

        try:
            with urllib.request.urlopen(
                request,
                timeout=self._config.http_timeout_seconds,
                context=self._ssl_context,
            ) as response:
                return response.status, self._read_json(response)

        except urllib.error.HTTPError as exc:
            # An HTTP error status is a normal, expected answer here (401 means
            # re-enrol, 400 means drop), so it is returned rather than raised.
            # Only genuine transport failures propagate as URLError.
            return exc.code, self._read_json(exc)

    @staticmethod
    def _read_json(response) -> dict[str, Any] | None:
        try:
            raw = response.read()
            if not raw:
                return None
            return json.loads(raw.decode("utf-8"))
        except (json.JSONDecodeError, UnicodeDecodeError, OSError):
            return None
