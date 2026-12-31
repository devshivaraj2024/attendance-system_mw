# Prerequisite: join the Ubuntu machine to Active Directory

**The agent does not join the domain and does not talk to Active Directory.**

It asks systemd-logind who owns a session, gets back a Unix uid, and resolves
that uid to a username through NSS. On a domain-joined machine, SSSD is what
makes NSS return `jdoe` instead of "unknown user 1234567". If the machine is not
joined, the agent runs, looks healthy, and reports nothing useful — so do this
first.

Do this **before** installing `attendance-agent.deb`, or immediately after.

---

## 1. Install the join tooling

```bash
sudo apt update
sudo apt install -y realmd sssd sssd-tools adcli samba-common-bin \
                    oddjob oddjob-mkhomedir packagekit
```

## 2. Check the domain is reachable

```bash
realm discover yourdomain.com
```

You should see `type: kerberos`, `realm-name: YOURDOMAIN.COM` and a
`configured: no` line. If this fails, it is DNS: the workstation must use the
domain controllers as its DNS servers, because the join relies on the
`_ldap._tcp.yourdomain.com` SRV records they serve.

```bash
resolvectl status | grep -i 'dns servers'
```

## 3. Join

```bash
sudo realm join --user=Administrator yourdomain.com
```

Use any account with permission to create computer objects — it does not have to
be Domain Admin. To place the computer object in a specific OU:

```bash
sudo realm join --user=svc-join --computer-ou="OU=Linux,OU=Workstations,DC=corp,DC=example,DC=com" yourdomain.com
```

## 4. Verify the join resolves users

This is the step that actually matters to the agent:

```bash
id jdoe@yourdomain.com
getent passwd jdoe@yourdomain.com
```

Both must return a real uid. If they do not, the agent cannot name anyone and
will log `No passwd entry for uid ...`.

## 5. Decide on the username format

By default SSSD returns fully-qualified names (`jdoe@yourdomain.com`). The
central server strips the domain suffix, so `jdoe@corp.example.com`,
`CORP\jdoe` and `jdoe` all roll up to the same person — either format works and
matches the Windows agents.

To use short names instead, in `/etc/sssd/sssd.conf`:

```ini
[sssd]
use_fully_qualified_names = False
```

```bash
sudo systemctl restart sssd
```

## 6. Allow logins

`realm join` permits everyone by default on some versions and nobody on others.
Check and set explicitly:

```bash
realm list                                  # look at 'login-policy'
sudo realm permit --all                     # or:
sudo realm permit --groups 'Domain Users'
```

## 7. Create home directories on first login

Without this, an AD user logs in and lands in a broken session:

```bash
sudo pam-auth-update --enable mkhomedir
```

---

## Verifying the agent after the join

```bash
sudo systemctl status attendance-agent
sudo attendance-agent --check            # validates config, prints enrolment state
journalctl -u attendance-agent -f        # then lock/unlock the screen and watch
```

You should see `Session N opened for jdoe` lines. Then confirm the machine shows
a recent **Last seen** under **Admin → Agents** in the web app.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `No passwd entry for uid 1234567` | SSSD cannot reach a DC, or the machine is not joined | `realm list`, `sudo systemctl restart sssd`, check DNS |
| `realm discover` finds nothing | Workstation is not using the DCs for DNS | Point `resolvectl` at the domain controllers |
| Agent runs but no events at all | Not a domain problem — check `ApiBaseUrl`/`InstallKey` | `sudo attendance-agent --check` |
| Sessions open but never close | logind not emitting `SessionRemoved` | Rare; the server caps an unterminated session at `Aggregation:MaxOpenIntervalMinutes` so hours cannot inflate |
| No lock/unlock events, only logon/logoff | Desktop environment does not report locking to logind | Expected on minimal WMs. GNOME does. Logon/logoff is always reliable |
| `Enrolment rejected: install key not accepted` | `InstallKey` does not match the server's `Agents:InstallKey` | Copy it again from `appsettings.json` |

## What the agent needs, in one line

`getent passwd <someone>` must return an AD user. That is the whole contract.
