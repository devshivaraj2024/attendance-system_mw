# Attendance Agent — Linux (Ubuntu)

A small systemd service that reports session open/close to the central
attendance server.

## How it works

- Subscribes to **systemd-logind** D-Bus signals (`SessionNew`, `SessionRemoved`,
  and per-session `Lock`/`Unlock`) on the system bus. No log scraping.
- Resolves the AD username for each session from the session's Unix uid via NSS,
  which **realmd/SSSD** wires to Active Directory. The agent never talks to AD
  itself and does not perform the domain join.
- Posts `{username, eventType, timestamp, machineName, os: "linux"}` to the same
  API the Windows agent uses.
- Queues events to `/var/lib/attendance-agent/queue.jsonl` when the server is
  unreachable and flushes on reconnect.

## Prerequisite

**The machine must already be domain-joined** with `realmd` + `sssd`. See
[AD-JOIN.md](AD-JOIN.md). The one-line contract: `getent passwd <someone>` must
return an AD user.

## Build

```bash
./build-deb.sh                # -> dist/attendance-agent_1.0.0_all.deb
./build-deb.sh 1.2.0          # override the version
```

Requires `dpkg-deb` — i.e. run it on any Debian/Ubuntu machine (or in WSL). The
package is `Architecture: all` (pure Python, nothing compiled), so one build
serves every Ubuntu workstation.

## Install

```bash
sudo apt install ./attendance-agent_1.0.0_all.deb
sudo nano /etc/attendance-agent/config.json     # set ApiBaseUrl + InstallKey
sudo systemctl restart attendance-agent
sudo systemctl status attendance-agent
```

`apt install ./file.deb` (rather than `dpkg -i`) resolves `python3-dbus` and
`python3-gi` automatically.

The package deliberately does **not** start the service until it is configured —
an unconfigured agent would just put a failed unit in front of you.

## Configuration

`/etc/attendance-agent/config.json`, mode `640`, owned by root. The two values
that matter:

| Key | Meaning |
|---|---|
| `ApiBaseUrl` | Base URL of the web app, e.g. `https://attendance.corp.example.com` |
| `InstallKey` | The server's `Agents:InstallKey`. Used once to self-enrol, then replaced by a per-machine key in `/var/lib/attendance-agent/state.json` |

Everything else has a working default — see the comments in
`/etc/attendance-agent/config.json.example`.

## Deploying at scale with Ansible

```yaml
- name: Attendance agent
  hosts: ubuntu_workstations
  become: true
  tasks:
    - name: Confirm the machine is domain-joined
      ansible.builtin.command: id {{ ad_test_user }}
      changed_when: false
      # Fails loudly rather than installing an agent that cannot name anyone.

    - name: Copy the package
      ansible.builtin.copy:
        src: attendance-agent_1.0.0_all.deb
        dest: /tmp/attendance-agent.deb
        mode: "0644"

    - name: Install
      ansible.builtin.apt:
        deb: /tmp/attendance-agent.deb
        state: present

    - name: Configure
      ansible.builtin.template:
        src: config.json.j2
        dest: /etc/attendance-agent/config.json
        owner: root
        group: root
        mode: "0640"
      notify: restart attendance-agent

    - name: Enable and start
      ansible.builtin.systemd:
        name: attendance-agent
        enabled: true
        state: started
        daemon_reload: true

  handlers:
    - name: restart attendance-agent
      ansible.builtin.systemd:
        name: attendance-agent
        state: restarted
```

Keep `InstallKey` in Ansible Vault, not in the template in plain text.

## Verify

```bash
sudo attendance-agent --check          # validates config, prints enrolment state
journalctl -u attendance-agent -f      # then log out and back in
```

Then confirm the machine shows a recent **Last seen** under **Admin → Agents**.

## Files

| Path | Purpose |
|---|---|
| `/usr/bin/attendance-agent` | Launcher |
| `/usr/lib/attendance-agent/attendance_agent/` | Python module |
| `/lib/systemd/system/attendance-agent.service` | Unit |
| `/etc/attendance-agent/config.json` | Config (not overwritten on upgrade) |
| `/var/lib/attendance-agent/queue.jsonl` | Offline queue |
| `/var/lib/attendance-agent/state.json` | Issued per-machine API key (mode 600) |

`apt remove` keeps config and queued events; `apt purge` deletes them.

## Known limitations

- **Lock/unlock is best-effort.** logind only emits `Lock`/`Unlock` when
  something tells it the session locked. GNOME does; a bare TTY or a minimal WM
  may not. Session open/close is always reliable. A missing unlock cannot inflate
  anyone's hours — the server caps an unterminated interval at
  `Aggregation:MaxOpenIntervalMinutes`.
- **Runs as root.** Required to read other users' session details from logind.
  The unit is heavily sandboxed in compensation (`ProtectSystem=strict`, empty
  `CapabilityBoundingSet`, `SystemCallFilter=@system-service`, and a single
  writable path).
- **System accounts (uid < 1000) and non-interactive sessions are ignored**, so
  cron and service logins do not appear as attendance.
