"""systemd-logind session monitoring over D-Bus.

Why logind and not log scraping: logind is the component that actually owns
session lifecycle on any modern Ubuntu. It emits SessionNew/SessionRemoved on
the system bus for every login and logout regardless of display manager, TTY,
SSH or desktop environment. Parsing wtmp or auth.log would be a guess at the
same information, and would break the first time a log format or a DM changed.

The AD username comes from SSSD via the session's Unix uid: logind reports the
uid, and NSS (wired to SSSD by realmd) maps it back to the AD account name. The
agent never talks to AD itself.
"""

from __future__ import annotations

import logging
import pwd
from dataclasses import dataclass
from typing import Callable

import dbus
from dbus.mainloop.glib import DBusGMainLoop

log = logging.getLogger(__name__)

LOGIND_BUS = "org.freedesktop.login1"
LOGIND_PATH = "/org/freedesktop/login1"
MANAGER_IFACE = "org.freedesktop.login1.Manager"
SESSION_IFACE = "org.freedesktop.login1.Session"
PROPERTIES_IFACE = "org.freedesktop.DBus.Properties"

# Sessions that represent a real person being present. logind also creates
# sessions for background services and cron; those have class "background" and
# must not count as attendance.
INTERACTIVE_CLASSES = {"user", "user-early"}


@dataclass
class SessionInfo:
    session_id: str
    uid: int
    username: str
    path: str = ""
    seat: str = ""
    session_class: str = ""
    session_type: str = ""
    remote: bool = False


def resolve_username(uid: int) -> str | None:
    """Map a Unix uid to an account name via NSS, which realmd/sssd wires to AD.

    Returns None for a uid with no passwd entry (a deleted account, or SSSD
    being temporarily unable to reach a domain controller).
    """
    try:
        return pwd.getpwuid(uid).pw_name
    except KeyError:
        log.warning("No passwd entry for uid %d; SSSD may be unable to reach the domain.", uid)
        return None


def is_system_account(uid: int) -> bool:
    """Filter out local system/service accounts.

    AD accounts resolved through SSSD get high uids (typically well above
    100000), while local system accounts sit below 1000 on Debian/Ubuntu.
    Recording root's cron session as attendance would be noise at best.
    """
    return uid < 1000


def _load_local_usernames() -> set[str]:
    """Usernames defined directly in /etc/passwd -- i.e. local accounts.

    AD users are resolved dynamically through SSSD/NSS and are NOT written to
    /etc/passwd, so membership in this file is a reliable local-vs-AD
    discriminator. Read once at import; local accounts effectively never change
    on a workstation, and the service is restarted on upgrade.
    """
    names: set[str] = set()
    try:
        with open("/etc/passwd", "r", encoding="utf-8") as fh:
            for line in fh:
                if ":" in line:
                    names.add(line.split(":", 1)[0])
    except OSError:
        pass
    return names


_LOCAL_USERNAMES = _load_local_usernames()


def is_local_account(username: str) -> bool:
    """True if the name is a local /etc/passwd account rather than an AD user.

    This is what stops a leftover local account (e.g. the 'ubuntu'/'admin'
    account created at install, or a personal local login that shares a first
    name with someone's AD account) from being tracked as attendance and
    inflating a phantom row. Only AD users -- the people this system is for --
    are recorded.
    """
    return username in _LOCAL_USERNAMES


class LogindMonitor:
    """Watches logind for session start/stop and reports them via callbacks."""

    def __init__(
        self,
        on_session_new: Callable[[SessionInfo], None],
        on_session_removed: Callable[[SessionInfo], None],
        on_lock: Callable[[SessionInfo], None] | None = None,
        on_unlock: Callable[[SessionInfo], None] | None = None,
        assigned_user: str | None = None,
    ) -> None:
        self._on_new = on_session_new
        self._on_removed = on_session_removed
        self._on_lock = on_lock
        self._on_unlock = on_unlock

        # When set, this machine is dedicated to one person: every interactive
        # session is attributed to them and the local-account filter is bypassed.
        self._assigned_user = assigned_user

        # Must be installed before the Bus is constructed, or signals never
        # reach the GLib main loop.
        DBusGMainLoop(set_as_default=True)

        self._bus = dbus.SystemBus()
        self._manager = dbus.Interface(
            self._bus.get_object(LOGIND_BUS, LOGIND_PATH),
            MANAGER_IFACE,
        )

        # Remember uid/details per session: on SessionRemoved logind has already
        # torn the session object down, so its properties can no longer be read
        # and the username would be unrecoverable.
        self._known: dict[str, SessionInfo] = {}

        # Lock/Unlock arrive with no arguments, identified only by the object
        # path they were emitted on, so path -> session id must be tracked.
        self._by_path: dict[str, str] = {}

    def list_sessions(self) -> list[SessionInfo]:
        """Interactive sessions open right now."""
        sessions: list[SessionInfo] = []

        for session_id, uid, _username, _seat, path in self._manager.ListSessions():
            info = self._read_session(str(session_id), str(path), int(uid))
            if info is not None:
                sessions.append(info)

        return sessions

    def _read_session(self, session_id: str, path: str, uid_hint: int | None = None) -> SessionInfo | None:
        try:
            props = dbus.Interface(self._bus.get_object(LOGIND_BUS, path), PROPERTIES_IFACE)

            def get(name: str, default=None):
                try:
                    return props.Get(SESSION_IFACE, name)
                except dbus.DBusException:
                    return default

            # User is a (uid, path) struct.
            user = get("User")
            uid = int(user[0]) if user is not None else (uid_hint if uid_hint is not None else -1)

            session_class = str(get("Class", "") or "")
            session_type = str(get("Type", "") or "")
            seat = get("Seat")
            seat_id = str(seat[0]) if seat else ""
            remote = bool(get("Remote", False))

        except dbus.DBusException as exc:
            # The session vanished between the signal and this read. Normal on a
            # fast logout, not an error.
            log.debug("Could not read session %s at %s: %s", session_id, path, exc)
            return None

        if uid < 0:
            return None

        if is_system_account(uid):
            log.debug("Ignoring session %s: uid %d is a system account.", session_id, uid)
            return None

        if session_class and session_class not in INTERACTIVE_CLASSES:
            log.debug("Ignoring session %s: class '%s' is not interactive.", session_id, session_class)
            return None

        username = resolve_username(uid)
        if username is None:
            return None

        if self._assigned_user:
            # Dedicated machine: attribute every interactive login (local or AD)
            # to the configured owner. The local-account filter is bypassed on
            # purpose -- here the local account IS how this person works.
            username = self._assigned_user
        elif is_local_account(username):
            # A local account, not an AD user -- do not track it. This is what
            # keeps a stray local login from appearing as a phantom person.
            log.debug("Ignoring session %s: '%s' is a local account, not an AD user.", session_id, username)
            return None

        return SessionInfo(
            session_id=session_id,
            uid=uid,
            username=username,
            path=path,
            seat=seat_id,
            session_class=session_class,
            session_type=session_type,
            remote=remote,
        )

    def _remember(self, info: SessionInfo) -> None:
        self._known[info.session_id] = info
        if info.path:
            self._by_path[info.path] = info.session_id

    def _forget(self, session_id: str) -> SessionInfo | None:
        info = self._known.pop(session_id, None)
        if info is not None and info.path:
            self._by_path.pop(info.path, None)
        return info

    def _handle_session_new(self, session_id, path) -> None:
        try:
            info = self._read_session(str(session_id), str(path))
            if info is None:
                return

            self._remember(info)
            log.info("Session %s opened for %s (%s/%s).", info.session_id, info.username, info.session_class, info.session_type)
            self._on_new(info)
        except Exception:
            # A raised exception inside a D-Bus callback would kill the main
            # loop and take the whole agent down with it.
            log.exception("Error handling SessionNew for %s", session_id)

    def _handle_session_removed(self, session_id, path) -> None:
        try:
            sid = str(session_id)
            info = self._forget(sid)

            if info is None:
                # Opened before the agent started and not in the startup scan
                # (or a non-interactive session we deliberately ignored).
                log.debug("SessionRemoved for unknown session %s; ignoring.", sid)
                return

            log.info("Session %s closed for %s.", sid, info.username)
            self._on_removed(info)
        except Exception:
            log.exception("Error handling SessionRemoved for %s", session_id)

    def _session_from_path(self, path: str | None) -> SessionInfo | None:
        """Lock/Unlock carry no arguments; the emitting object path is the only identifier."""
        if not path:
            return None

        session_id = self._by_path.get(str(path))
        if session_id is None:
            return None

        return self._known.get(session_id)

    def _handle_lock(self, *_args, path=None, **_kwargs) -> None:
        try:
            info = self._session_from_path(path)
            if info is not None and self._on_lock is not None:
                log.info("Session %s locked (%s).", info.session_id, info.username)
                self._on_lock(info)
        except Exception:
            log.exception("Error handling Lock on %s", path)

    def _handle_unlock(self, *_args, path=None, **_kwargs) -> None:
        try:
            info = self._session_from_path(path)
            if info is not None and self._on_unlock is not None:
                log.info("Session %s unlocked (%s).", info.session_id, info.username)
                self._on_unlock(info)
        except Exception:
            log.exception("Error handling Unlock on %s", path)

    def seed_known_sessions(self) -> list[SessionInfo]:
        """Populate the cache from sessions already open, so their later removal is recognised."""
        sessions = self.list_sessions()
        for info in sessions:
            self._remember(info)
        return sessions

    def connect(self) -> None:
        """Subscribe to logind signals. Call before running the main loop."""
        self._manager.connect_to_signal("SessionNew", self._handle_session_new)
        self._manager.connect_to_signal("SessionRemoved", self._handle_session_removed)

        # Lock/Unlock are per-session signals rather than manager signals, so
        # they are matched on the interface across all session objects.
        #
        # Caveat worth knowing: logind only emits these when something actually
        # tells it the session locked. GNOME does; a bare TTY or a minimal WM
        # may not. Session open/close is always reliable, lock/unlock is
        # best-effort, and the server's aggregator caps an unterminated interval
        # so a missing unlock cannot inflate someone's hours.
        self._bus.add_signal_receiver(
            self._handle_lock,
            signal_name="Lock",
            dbus_interface=SESSION_IFACE,
            path_keyword="path",
        )
        self._bus.add_signal_receiver(
            self._handle_unlock,
            signal_name="Unlock",
            dbus_interface=SESSION_IFACE,
            path_keyword="path",
        )

        log.info("Subscribed to logind session signals.")
