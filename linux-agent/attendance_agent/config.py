"""Configuration loading for the attendance agent.

Everything deployment-specific lives in /etc/attendance-agent/config.json.
Nothing organisation-specific is baked into this package.
"""

from __future__ import annotations

import json
import os
from dataclasses import dataclass
from typing import Any

CONFIG_PATH = os.environ.get("ATTENDANCE_AGENT_CONFIG", "/etc/attendance-agent/config.json")

# Queue and issued key live here, separate from config, because this directory
# is written by the agent at runtime while config is managed by Ansible/apt.
DEFAULT_STATE_DIR = "/var/lib/attendance-agent"


class ConfigError(Exception):
    """Raised for a config problem an operator must fix. Never retried."""


@dataclass
class AgentConfig:
    api_base_url: str
    install_key: str | None = None
    api_key: str | None = None

    retry_interval_seconds: int = 60
    heartbeat_minutes: int = 15
    batch_size: int = 100
    max_queued_events: int = 50_000
    http_timeout_seconds: int = 30
    state_dir: str = DEFAULT_STATE_DIR

    # Record a logon for sessions already open when the service starts, so
    # installing or restarting the agent mid-shift does not lose the day.
    report_existing_sessions_on_startup: bool = True

    # Verify the server's TLS certificate. Only ever turn this off against a
    # test server: the API key travels in these requests.
    verify_tls: bool = True

    # Optional path to a corporate CA bundle, when the CA is not in the system
    # trust store.
    ca_bundle: str | None = None

    # AD username of the single person this machine belongs to. When set, EVERY
    # interactive login on this machine (local OR AD account) is attributed to
    # this person, and the local-account filter is bypassed. Use on dedicated
    # workstations where people log in with a shared local account (e.g. via
    # RustDesk) but each machine is one person's. Leave empty for normal
    # per-user AD machines.
    assigned_user: str | None = None

    @property
    def queue_path(self) -> str:
        return os.path.join(self.state_dir, "queue.jsonl")

    @property
    def state_path(self) -> str:
        return os.path.join(self.state_dir, "state.json")

    @staticmethod
    def load(path: str = CONFIG_PATH) -> "AgentConfig":
        if not os.path.exists(path):
            raise ConfigError(
                f"Configuration file {path} does not exist. "
                f"Copy {path}.example to {path} and fill in ApiBaseUrl and InstallKey."
            )

        try:
            with open(path, "r", encoding="utf-8") as fh:
                raw: dict[str, Any] = json.load(fh)
        except json.JSONDecodeError as exc:
            raise ConfigError(f"{path} is not valid JSON: {exc}") from exc
        except PermissionError as exc:
            raise ConfigError(f"Cannot read {path}: {exc}") from exc

        # Keys starting with "//" are comments in the shipped example file.
        raw = {k: v for k, v in raw.items() if not k.startswith("//")}

        api_base_url = str(raw.get("ApiBaseUrl", "")).strip().rstrip("/")
        if not api_base_url:
            raise ConfigError(f"ApiBaseUrl is not set in {path}.")

        if not api_base_url.startswith(("http://", "https://")):
            raise ConfigError(f"ApiBaseUrl in {path} must start with http:// or https://.")

        if api_base_url.startswith("http://"):
            # Not fatal (a lab deployment may be plain HTTP), but the API key is
            # in these requests, so it must not pass silently.
            print(
                f"WARNING: ApiBaseUrl is plain HTTP. The API key will cross the network "
                f"in the clear. Use HTTPS in production.",
                flush=True,
            )

        install_key = _opt_str(raw.get("InstallKey"))
        api_key = _opt_str(raw.get("ApiKey"))

        if not install_key and not api_key:
            raise ConfigError(
                f"Neither InstallKey nor ApiKey is set in {path}. "
                f"Supply the server's Agents:InstallKey to self-enrol, or a per-machine "
                f"key issued from the admin panel."
            )

        return AgentConfig(
            api_base_url=api_base_url,
            install_key=install_key,
            api_key=api_key,
            retry_interval_seconds=int(raw.get("RetryIntervalSeconds", 60)),
            heartbeat_minutes=int(raw.get("HeartbeatMinutes", 15)),
            batch_size=int(raw.get("BatchSize", 100)),
            max_queued_events=int(raw.get("MaxQueuedEvents", 50_000)),
            http_timeout_seconds=int(raw.get("HttpTimeoutSeconds", 30)),
            state_dir=str(raw.get("StateDir", DEFAULT_STATE_DIR)),
            report_existing_sessions_on_startup=bool(raw.get("ReportExistingSessionsOnStartup", True)),
            verify_tls=bool(raw.get("VerifyTls", True)),
            ca_bundle=_opt_str(raw.get("CaBundle")),
            assigned_user=_opt_str(raw.get("AssignedUser")),
        )


def _opt_str(value: Any) -> str | None:
    """Treat an empty or whitespace-only string as unset, matching the example file."""
    if value is None:
        return None
    text = str(value).strip()
    return text or None
