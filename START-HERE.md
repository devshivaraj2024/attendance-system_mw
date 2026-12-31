# Attendance System — deployment bundle

One bundle, four parts, deploy in order. Everything here is configuration-driven:
the **same** binaries run as a test setup or as production — the only difference
is the `appsettings.json` you create on each server. Nothing organisation-specific
is compiled in.

```
1-WebApp/        The central web app + database scripts + AD setup tools
2-WindowsAgent/  The Windows agent installer (MSI)
3-LinuxAgent/    The Ubuntu agent source (build the .deb on Linux)
source/          Full source code (reference / rebuild)
START-HERE.md    This file
```

Deploy **1 → 2 → 3**. The agents have nowhere to report until the web app is up.

---

## The one-package-for-test-and-prod idea

You keep a different `appsettings.json` on each machine. To move from test to
production you edit config — you never rebuild or repackage.

| Setting | Test | Production |
| --- | --- | --- |
| `RequireHttps` | `false` (plain HTTP) | `true` (HTTPS in IIS), or `false` if TLS is done by nginx in front |
| `Aggregation:IntervalMinutes` | `1` (see changes fast) | `10` |
| `ActiveDirectory:ServiceAccountPassword` | test password | real password |
| `ConnectionStrings:AttendanceDb` | test DB | production DB |
| `Agents:InstallKey` | any value | a freshly generated key |

---

# PART 1 — Web app on IIS + SQL Server

Full click-by-click GUI walkthrough: **`1-WebApp/HOST-IN-IIS-GUI.md`**.
Short version:

1. **Server prerequisites**
   - Windows Server, **joined to your AD domain** (Reports won't authenticate otherwise).
   - Install **IIS** (Server Manager → Add Roles → Web Server).
   - Install the **ASP.NET Core 8 Hosting Bundle**, then restart IIS:
     `net stop was /y & net start w3svc`. *(This is the #1 cause of a site that won't start.)*
   - Install **SQL Server Express 2022** + **SSMS**.

2. **Database** (in SSMS)
   - Create database **`Attendance`**.
   - Create a SQL login (e.g. `attendance_app`) with a password, mapped to
     `Attendance` as `db_datareader` + `db_datawriter` + `db_ddladmin`.
   - Open **`1-WebApp/app/database-schema.sql`**, select the `Attendance`
     database, **Execute**. (Creates ~10 tables and seeds the Admin/HR roles.)

3. **AD prerequisites** (on your domain controller)
   - A read-only **service account** for the app's LDAP bind.
   - Two groups: **`Attendance-Admins`**, **`Attendance-HR`**. Put your admins /
     HR staff in them.
   - Tool to verify: `1-WebApp/tools/Setup-ActiveDirectory.ps1 -Discover`.

4. **App files + config**
   - Copy **`1-WebApp/app/`** to `C:\inetpub\attendance`.
   - Copy `appsettings.example.json` → `appsettings.json` and fill in:
     connection string, AD domain / LDAP path / service account + password,
     the two group names, and a generated `Agents:InstallKey`.
     **Keep `RequireHttps: true` for production** (unless nginx terminates TLS).
   - Generate an install key (save it — the agents need it):
     `powershell -c "[Convert]::ToBase64String((1..32|%{Get-Random -Max 256})).Substring(0,44) -replace '[+/=]','x'"`

5. **IIS site**
   - App pool **`AttendanceAppPool`**: **No Managed Code**, Start Mode
     `AlwaysRunning`, Idle Time-out `0` (so the aggregation job keeps running).
   - Site bound to **https / 443** with your certificate (or http / 80 if nginx
     fronts it). Physical path `C:\inetpub\attendance`.
   - Grant the app pool identity Read access to the folder.

6. **Verify**
   - Browse to `https://<host>/health` → both `active-directory` and `database`
     must be **Healthy**.
   - Sign in with a domain account that's in `Attendance-Admins`.

---

# PART 2 — Windows agent

Full notes: **`2-WindowsAgent/INSTALL.txt`**.

- You need the **site URL** and the **install key** from Part 1.
- **Test on one machine first** (elevated prompt):
  ```
  msiexec /i AttendanceAgent.msi /qb ^
    APIBASEURL="https://attendance.yourdomain.com" ^
    INSTALLKEY="<install key>"
  ```
  Confirm: `Get-Service AttendanceAgent` is Running, and the machine appears
  under **Admin → Agents** with a recent "Last seen". Lock/unlock and sign
  out/in, then check the report.
- **Roll out** via GPO (needs an `.mst` transform for the two properties) or
  Intune/SCCM (properties on the command line). See INSTALL.txt.
- Self-contained — target machines need **no** .NET runtime.

> **HTTPS note:** if the site uses a self-signed cert, agents won't trust it.
> Use a proper certificate (or import it into each machine's Trusted Root store)
> before rolling out widely.

---

# PART 3 — Linux (Ubuntu) agent

Full notes: **`3-LinuxAgent/INSTALL.txt`**; AD-join guide: `AD-JOIN.md`.

- The Ubuntu machine **must already be AD-joined** (`realm join`, sssd). Verify:
  `id someaduser` returns a uid.
- **Build the `.deb` on any Ubuntu box** (can't build on Windows):
  ```
  tar xzf attendance-agent-<ver>.tar.gz
  cd attendance-agent-<ver> && chmod +x build-deb.sh && ./build-deb.sh
  ```
- **Install** on each workstation:
  ```
  sudo apt install ./dist/attendance-agent_<ver>_all.deb
  sudo nano /etc/attendance-agent/config.json      # set ApiBaseUrl + InstallKey
  sudo systemctl restart attendance-agent
  sudo attendance-agent --check
  ```
- Only AD users are tracked; local accounts are ignored.

---

# Testing checklist (do this before calling it production)

- [ ] `/health` is green (AD + DB).
- [ ] An Admin can sign in and see Agents / Access / Config.
- [ ] An HR user sign in → lands on Reports, **cannot** see the admin tabs.
- [ ] One Windows machine: install agent → appears in Admin → Agents; sign
      out/in → `logon` **and** `logoff` both show in the report.
- [ ] One Linux machine: install agent → appears with `os=linux`; log out/in →
      `logon` and `logoff` both show.
- [ ] A full working day for one person shows the right active hours and a
      **Present** status once they pass 7h.
- [ ] Excel and PDF export produce real files.

# Production hardening checklist

- [ ] **HTTPS** in front of the site (real certificate, not self-signed).
- [ ] **Strong** service-account password (not a test value).
- [ ] `Aggregation:IntervalMinutes` back to **10**.
- [ ] `ServiceAccountPassword` supplied via an **environment variable** on the
      app pool (`ActiveDirectory__ServiceAccountPassword`) rather than sitting
      in the file, if your policy requires it.
- [ ] A **backup** of the `Attendance` database is scheduled.
- [ ] The `Agents:InstallKey` used for rollout is rotated afterwards, or
      `EnrollmentEnabled` set to `false` once every machine is enrolled.
- [ ] Confirm the reporting **time zone** (`Aggregation:TimeZone`) is correct.

---

## Which files hold the detail

| Topic | File |
| --- | --- |
| Full IIS GUI walkthrough | `1-WebApp/HOST-IN-IIS-GUI.md` |
| Web deploy runbook | `1-WebApp/DEPLOY.md` |
| Windows agent install / GPO | `2-WindowsAgent/INSTALL.txt` |
| Linux agent install / Ansible | `3-LinuxAgent/INSTALL.txt` |
| Linux AD-join prerequisite | `3-LinuxAgent/AD-JOIN.md` |
| Rebuild anything from source | `source/` |
