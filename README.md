# AD-Integrated Attendance System

Tracks workstation attendance from Active Directory session events across
Windows and Ubuntu, and reports it to HR.

Three components:

| Component | Stack | Deployed as |
|---|---|---|
| **Central web app** | ASP.NET Core 8 MVC, EF Core, SQL Server | IIS site |
| **Windows agent** | .NET 8 Worker Service (LocalSystem) | MSI, pushed via GPO / Intune / SCCM |
| **Linux agent** | Python 3 + systemd | `.deb`, pushed via Ansible / apt |

Both agents authenticate with a per-machine API key obtained by self-enrolling
with one shared install key. HR and Admin sign in with their domain accounts;
roles come from AD group membership.

---

## Table of contents

1. [Architecture](#architecture)
2. [Repository layout](#repository-layout)
3. [Deploying for a new organisation](#deploying-for-a-new-organisation)
   - [Part 1 — Web app](#part-1--web-app)
   - [Part 2 — Windows agents](#part-2--windows-agents)
   - [Part 3 — Linux agents](#part-3--linux-agents)
4. [How attendance is calculated](#how-attendance-is-calculated)
5. [Configuration reference](#configuration-reference)
6. [Operations](#operations)
7. [Security notes](#security-notes)
8. [Design decisions worth knowing](#design-decisions-worth-knowing)
9. [Build from source](#build-from-source)
10. [Troubleshooting](#troubleshooting)

---

## Architecture

```
  Windows workstation                    Ubuntu workstation
  ┌───────────────────────┐              ┌───────────────────────┐
  │ AttendanceAgent       │              │ attendance-agent      │
  │ (Windows Service,     │              │ (systemd, root)       │
  │  LocalSystem)         │              │                       │
  │                       │              │  logind D-Bus signals │
  │  SERVICE_CONTROL_     │              │  SessionNew/Removed   │
  │  SESSIONCHANGE        │              │  Lock/Unlock          │
  │  logon/lock/unlock/   │              │                       │
  │  logoff               │              │  uid -> AD name       │
  │                       │              │  via NSS/SSSD         │
  │  queue.jsonl          │              │  queue.jsonl          │
  └──────────┬────────────┘              └──────────┬────────────┘
             │  POST /api/attendance/events         │
             │  X-Api-Key: <per-machine key>        │
             └──────────────┬───────────────────────┘
                            ▼
              ┌───────────────────────────────┐
              │ IIS  —  Attendance.Web        │
              │                               │
              │  Ingestion API (API key auth) │
              │  Enrolment API                │
              │  Aggregation IHostedService   │──── LDAP bind ───▶ Active
              │  Report UI (cookie auth)      │◀─── group roles ── Directory
              │  Excel / PDF export           │
              └──────────────┬────────────────┘
                             ▼
                 ┌────────────────────────┐
                 │ SQL Server Express     │
                 │ ONE DATABASE PER ORG   │
                 │                        │
                 │ AttendanceEvents (raw) │
                 │      ↓ aggregation     │
                 │ Daily / Weekly /       │
                 │ Monthly rollups        │
                 └────────────────────────┘
```

**Isolation model:** one IIS deployment and one dedicated database per
organisation. There is no `TenantId` column and no shared database — each
deployment's connection string points at its own DB.

---

## Repository layout

```
AttendanceSystem.sln
global.json                          SDK pin (rollForward latestMajor)
Directory.Build.props

src/
  Attendance.Data/                   EF Core entities, DbContext, migrations
    Entities/
    Migrations/                      InitialCreate (committed)
  Attendance.Web/                    ASP.NET Core MVC + API
    Controllers/  Api/               Ingestion + enrolment
    Services/                        AD, aggregation, reports, exporters
    Security/                        API key auth handler
    Views/                           Login, reports, admin
    appsettings.example.json         ◀── the template you fill in per org
  Attendance.WindowsAgent/           .NET 8 Worker Service

installers/
  WindowsAgent.Msi/
    Package.wxs                      WiX authoring
    build-msi.ps1                    publish + package

linux-agent/
  attendance_agent/                  Python module
  debian/                            control, postinst, systemd unit
  build-deb.sh
  AD-JOIN.md                         ◀── realmd/sssd prerequisite
  README.md

deploy/
  web.config                         IIS config (copied over on publish)
  publish-web.ps1                    publish + generate SQL script
  seed-organization.ps1              install key + initial Admin
```

---

## Deploying for a new organisation

Work through the three parts in order. Part 1 must be complete and healthy
before the agents have anywhere to report to.

### Prerequisites

**IIS server**
- Windows Server 2019+ joined to the domain
- IIS with the **ASP.NET Core 8 Hosting Bundle**
  ([download](https://dotnet.microsoft.com/download/dotnet/8.0)) — this installs
  the ASP.NET Core Module v2. **IIS must be restarted after installing it**
  (`net stop was /y && net start w3svc`)
- **SQL Server Express 2019+** (free to 10 GB — ample for attendance data)
- An HTTPS certificate for the site. Not optional: the auth cookie and every
  agent API key travel over it

**Active Directory**
- A read-only service account, e.g. `CORP\svc-attendance`. It needs directory
  read only — **no admin rights**
- Two groups: one for Admins, one for HR (any names; you supply them in config)

---

### Part 1 — Web app

#### 1.1 Create the database

```powershell
sqlcmd -S .\SQLEXPRESS -Q "CREATE DATABASE Attendance_Contoso"
```

One database per organisation. Name it after them.

#### 1.2 Publish

On a build machine:

```powershell
cd AttendanceSystem
.\deploy\publish-web.ps1
```

Produces `publish\`, containing the app, the IIS `web.config`, and
`database-schema.sql` (an idempotent migration script for DBAs who will not run
`dotnet ef` against production).

The script deliberately **removes `appsettings.json`** from the output so one
organisation's domain and connection string can never travel to another. The
template ships instead.

#### 1.3 Configure

Copy `publish\` to the IIS server (e.g. `C:\inetpub\attendance`), then:

```powershell
cd C:\inetpub\attendance
Copy-Item appsettings.example.json appsettings.json
notepad appsettings.json
```

Fill in the five AD fields plus the two groups and the connection string:

```jsonc
{
  "ConnectionStrings": {
    "AttendanceDb": "Server=.\\SQLEXPRESS;Database=Attendance_Contoso;Integrated Security=true;TrustServerCertificate=true"
  },
  "ActiveDirectory": {
    "Mode": "ActiveDirectory",
    "Domain": "corp.contoso.com",
    "LdapPath": "LDAP://corp.contoso.com/DC=corp,DC=contoso,DC=com",
    "ServiceAccountUsername": "CORP\\svc-attendance",
    "ServiceAccountPassword": "",            // see below — prefer the app pool env var
    "AdminGroup": "Attendance-Admins",
    "HrGroup": "Attendance-HR"
  },
  "Aggregation": {
    "TimeZone": "India Standard Time",       // decides which day an event belongs to
    "FullDayMinutes": 420
  }
}
```

> **Service-account password.** Prefer setting it on the app pool rather than in
> the file:
> ```powershell
> C:\Windows\System32\inetsrv\appcmd.exe set config -section:system.applicationHost/applicationPools `
>   "/+[name='AttendanceAppPool'].environmentVariables.[name='ActiveDirectory__ServiceAccountPassword',value='<password>']" `
>   /commit:apphost
> ```
> Best of all: use a **Group Managed Service Account** and skip the password.

#### 1.4 Generate the install key and seed an initial Admin

```powershell
.\deploy\seed-organization.ps1 `
  -ConnectionString "Server=.\SQLEXPRESS;Database=Attendance_Contoso;Integrated Security=true;TrustServerCertificate=true" `
  -InitialAdmin jdoe
```

Paste the printed key into `appsettings.json` under `Agents:InstallKey`. Keep it
— the agents need the same value.

> **Why seed an Admin?** Roles come from AD group membership. If
> `Attendance-Admins` does not exist yet, or you are not in it, nobody can reach
> the admin panel to fix that. The override breaks the deadlock. Remove it from
> **Admin → Access** once the AD group is populated.

#### 1.5 Apply the schema

```powershell
# From a machine with the SDK and the repo:
dotnet tool restore
$env:ATTENDANCE_DESIGNTIME_CONNECTION = "Server=.\SQLEXPRESS;Database=Attendance_Contoso;Integrated Security=true;TrustServerCertificate=true"
dotnet ef database update --project src\Attendance.Data --startup-project src\Attendance.Data
```

Or hand `publish\database-schema.sql` to a DBA — it is idempotent and safe to
re-run.

#### 1.6 Create the IIS site

```powershell
Import-Module WebAdministration

New-WebAppPool -Name "AttendanceAppPool"
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name managedRuntimeVersion -Value ""      # No Managed Code
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name startMode -Value AlwaysRunning       # keep the aggregator alive

# Run as the AD service account so the LDAP bind and Integrated Security both work.
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.identityType -Value SpecificUser
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.userName -Value "CORP\svc-attendance"
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.password -Value "<password>"

# The aggregator is an IHostedService: it dies if IIS recycles the process on idle.
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.idleTimeout -Value "00:00:00"
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name recycling.periodicRestart.time -Value "00:00:00"

New-Website -Name "Attendance" -PhysicalPath "C:\inetpub\attendance" -ApplicationPool "AttendanceAppPool" `
            -Port 443 -Ssl -HostHeader "attendance.corp.contoso.com"

# Grant the app pool identity read access to the folder.
icacls "C:\inetpub\attendance" /grant "CORP\svc-attendance:(OI)(CI)(RX)" /T
```

> `idleTimeout` and `periodicRestart` are set to zero on purpose. IIS shuts an
> idle app pool down by default, which would stop the aggregation job overnight —
> exactly when it has a day to roll up.

If SQL Server uses **Integrated Security** (as above), grant the app pool
identity access:

```sql
CREATE LOGIN [CORP\svc-attendance] FROM WINDOWS;
USE Attendance_Contoso;
CREATE USER [CORP\svc-attendance] FOR LOGIN [CORP\svc-attendance];
ALTER ROLE db_datareader ADD MEMBER [CORP\svc-attendance];
ALTER ROLE db_datawriter ADD MEMBER [CORP\svc-attendance];
```

#### 1.7 Confirm the AD test-bind passes

```powershell
Invoke-RestMethod https://attendance.corp.contoso.com/health | ConvertTo-Json -Depth 5
```

Both checks must say `Healthy`:

```json
{ "status": "Healthy",
  "checks": [ { "name": "active-directory", "status": "Healthy", "description": "Bound to domain 'corp.contoso.com'." },
              { "name": "database",         "status": "Healthy" } ] }
```

If the site returns **HTTP 500.30**, the AD test-bind failed and the app
**refused to start on purpose** — a running site that cannot reach AD rejects
every login with no visible cause. Check the Windows Event Log
(source `AttendanceWeb`) for the exact reason.

Sign in and confirm you land on the report page.

---

### Part 2 — Windows agents

#### 2.1 Build the MSI

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add --global WixToolset.Util.wixext/5.0.2

cd installers\WindowsAgent.Msi
.\build-msi.ps1
# -> out\AttendanceAgent.msi
```

> **WiX version:** v6 and v7 require accepting the Open Source Maintenance Fee
> EULA (a paid licence for commercial use). **v5 is the last freely licensed
> release** (MS-RL) and is what the build targets.

The MSI is self-contained (~92 MB): it carries the .NET runtime, so workstations
need nothing pre-installed.

#### 2.2 Test on one machine first

```powershell
msiexec /i AttendanceAgent.msi /qn `
  APIBASEURL="https://attendance.corp.contoso.com" `
  INSTALLKEY="<the install key from step 1.4>"

Get-Service AttendanceAgent
Get-EventLog -LogName Application -Source AttendanceAgent -Newest 20
```

Lock and unlock the machine, then check **Admin → Agents** for a recent
**Last seen**.

The MSI **refuses to install** without `APIBASEURL` and one of
`INSTALLKEY`/`APIKEY`. That is deliberate: an agent installed without a server
would run forever, report nothing, and look perfectly healthy.

#### 2.3 Push via GPO

GPO Software Installation cannot pass MSI properties, so create a transform:

1. Install the **Orca** MSI editor (from the Windows SDK).
2. Open `AttendanceAgent.msi` → **Transform → New Transform**.
3. In the `Property` table, set:
   - `APIBASEURL` = `https://attendance.corp.contoso.com`
   - `INSTALLKEY` = your install key
4. **Transform → Generate Transform** → save as `AttendanceAgent.mst`.
5. Put the `.msi` and `.mst` on a share readable by **Domain Computers**
   (read access for the *computer* accounts, not the users — a machine-scoped
   GPO installs as SYSTEM).
6. GPO → **Computer Configuration → Policies → Software Settings → Software
   installation** → New → Package → select the `.msi` → **Advanced** →
   **Modifications** tab → add the `.mst`.
7. Link the GPO to the workstation OU.

Machines install it at next boot.

#### 2.4 Push via Intune / SCCM

Both accept properties on the command line, so no transform is needed:

```
msiexec /i AttendanceAgent.msi /qn APIBASEURL="https://attendance.corp.contoso.com" INSTALLKEY="<key>"
```

- **Detection rule:** MSI product code, or the file
  `%ProgramFiles%\Attendance\Agent\AttendanceAgent.exe`
- **Install context:** Device/System

#### 2.5 Close enrolment

Once the fleet has enrolled, set `Agents:EnrollmentEnabled` to `false` in
`appsettings.json` and recycle the app pool. Machines that already enrolled hold
their own per-machine keys and are unaffected.

---

### Part 3 — Linux agents

#### 3.1 Confirm the domain join

**This is the prerequisite.** The agent reads the AD username through SSSD; it
does not join the domain itself.

```bash
sudo realm join corp.contoso.com     # if not already joined
id jdoe                              # must return a real uid
```

Full instructions and troubleshooting: **[linux-agent/AD-JOIN.md](linux-agent/AD-JOIN.md)**

#### 3.2 Build the .deb

```bash
cd linux-agent
./build-deb.sh                       # -> dist/attendance-agent_1.0.0_all.deb
```

Needs `dpkg-deb`, so run it on any Debian/Ubuntu box (or WSL). The package is
`Architecture: all`.

#### 3.3 Install

```bash
sudo apt install ./attendance-agent_1.0.0_all.deb
sudo nano /etc/attendance-agent/config.json     # ApiBaseUrl + InstallKey
sudo systemctl restart attendance-agent
sudo attendance-agent --check
journalctl -u attendance-agent -f
```

Use `apt install ./file.deb`, not `dpkg -i` — apt resolves `python3-dbus` and
`python3-gi` for you.

#### 3.4 Push via Ansible

See the playbook in **[linux-agent/README.md](linux-agent/README.md)**. Keep the
install key in Ansible Vault.

#### 3.5 Confirm check-in

Each machine should appear under **Admin → Agents** with OS `linux` and a recent
**Last seen**.

---

## How attendance is calculated

Agents report four event types: `logon`, `lock`, `unlock`, `logoff`. Raw events
are **append-only** and never modified.

A background job (`Aggregation:IntervalMinutes`, default 10) folds them into
daily/weekly/monthly rollups:

- **Active time** = the union of `logon|unlock` → `lock|logoff` intervals.
  Per machine first, then unioned across machines — so a user on a laptop and a
  desktop at once gets one person-minute per minute, not two.
- **Overnight sessions** are attributed correctly: the replay starts a day early,
  so a 23:00 login with a 01:00 logout counts an hour on each day.
- **An unterminated session** (crash, killed agent, missing logoff) is capped at
  `Aggregation:MaxOpenIntervalMinutes` (default 600) — a forgotten unlocked
  workstation cannot book a 24-hour day.
- **Today's open session** is counted only up to now, so figures grow through the
  day rather than jumping to the cap.
- **Status:** `Present` ≥ `FullDayMinutes` (default 420 = 7 h), `Partial` > 0,
  otherwise `Absent`.
- **Which calendar day** an event belongs to is decided by `Aggregation:TimeZone`.
  All timestamps are stored in UTC and converted for reporting.

The whole pass is **idempotent**: a touched (user, day) is always recomputed from
raw events, never incrementally adjusted. Re-running it, or replaying after a
crash, converges on the same answer.

---

## Configuration reference

### Web app — `appsettings.json`

| Key | Meaning |
|---|---|
| `ConnectionStrings:AttendanceDb` | This organisation's dedicated database |
| `ActiveDirectory:Mode` | `ActiveDirectory` always. `Development` is an in-memory stub and the app **refuses to start** with it outside the Development environment |
| `ActiveDirectory:Domain` | FQDN, e.g. `corp.contoso.com` |
| `ActiveDirectory:LdapPath` | `LDAP://corp.contoso.com/DC=corp,DC=contoso,DC=com` |
| `ActiveDirectory:ServiceAccountUsername` | Read-only account |
| `ActiveDirectory:ServiceAccountPassword` | Prefer the app pool env var `ActiveDirectory__ServiceAccountPassword` |
| `ActiveDirectory:AdminGroup` / `:HrGroup` | AD groups granting each role |
| `ActiveDirectory:Container` | Optional OU to scope searches. `null` = whole domain |
| `ActiveDirectory:FailStartupIfUnreachable` | Keep `true` |
| `Agents:InstallKey` | Shared enrolment key |
| `Agents:EnrollmentEnabled` | Set `false` after rollout |
| `Agents:MaxClockSkewMinutes` | Rejects events from a machine with a wrong clock |
| `Agents:MaxBackfillDays` | Bounds how far back a long-offline agent may back-fill |
| `Aggregation:TimeZone` | Windows or IANA id. Decides the calendar day |
| `Aggregation:FullDayMinutes` | Present threshold |
| `Aggregation:MaxOpenIntervalMinutes` | Caps an unterminated session |
| `Aggregation:LookbackDays` | Days re-checked each pass; keeps today accurate and self-heals late arrivals |

### Roles

AD group membership grants a role. The **AppUsers** override table adjusts it:

- an **enabled** override *grants* the role even without the AD group;
- a **disabled** override *revokes* it **even if the AD group grants it**.

Deny beats grant deliberately: it is the only lever that cuts access faster than
an AD group change replicates.

**Admin → Access → Check a user** shows exactly how any account resolves — it
answers "why can't this person sign in?" directly.

---

## Operations

| Task | Where |
|---|---|
| See enrolled agents and last check-in | **Admin → Agents** |
| Rotate a machine's key | **Admin → Agents → Rotate** (old key dies immediately; the agent re-enrols) |
| Revoke a machine | **Admin → Agents → Revoke** (keeps its history) |
| Issue a key by hand | **Admin → Agents → Issue key** (shown **once**) |
| Grant/revoke a role | **Admin → Access** |
| Check loaded config + AD status | **Admin → Config** |
| Aggregation health | **Admin → Agents** (top card) |
| Health probe | `GET /health` (deps) · `GET /health/live` (process only) |
| Logs | Windows Event Log, source `AttendanceWeb` / `AttendanceAgent`; `journalctl -u attendance-agent` |

An **amber dot** on an agent means no check-in for 24 h — the machine may be off
or off-network. Agents queue locally while offline, so a stale agent is not
necessarily lost data.

---

## Security notes

- **API keys** are stored only as PBKDF2-SHA256 hashes (100k iterations, per-key
  salt). The plaintext is shown once at issue and is unrecoverable — a lost key
  is rotated, not retrieved. The `keyId` prefix is a plaintext lookup handle so
  verification is one indexed read rather than a scan.
- **Key verification is constant-time** (`FixedTimeEquals`).
- **On-workstation key storage** is locked to SYSTEM + Administrators (Windows)
  and mode `0600` (Linux), so a standard user cannot read the key and forge
  attendance for a colleague.
- **The install key is a credential.** It goes in the MSI's registry key (ACL'd
  to SYSTEM/Administrators) and in a `640` root-owned file on Linux. Rotate it
  after each rollout wave and set `EnrollmentEnabled: false` when done.
- **Agents cannot spoof another machine:** the server overrides the reported
  `machineName` with the one bound to the presented key.
- **HTTPS is required.** The auth cookie is `Secure`+`HttpOnly`+`SameSite=Lax`,
  and every agent key crosses the wire in a header.
- **CSRF** protection is on by default for all MVC POSTs; the agent APIs opt out
  explicitly because they are key-authenticated and carry no ambient cookie.
- **The service account needs directory read only.** No admin rights.
- **Reports are RBAC-gated**: HR and Admin can read; only Admin can manage.

---

## Design decisions worth knowing

Three places where the implementation deliberately differs from an obvious
approach, because the obvious one does not work:

**1. The Windows agent uses `SERVICE_CONTROL_SESSIONCHANGE`, not
`SystemEvents.SessionSwitch`.**
`SystemEvents.SessionSwitch` is driven by a hidden message-pump window receiving
`WM_WTSSESSION_CHANGE` for the process's *own interactive session*. A service
runs in session 0 with no interactive desktop and would receive **nothing** — it
would install cleanly, run happily, and silently never report a single event. The
agent subclasses `WindowsServiceLifetime`, sets `CanHandleSessionChangeEvent`,
and overrides `OnSessionChange`, which is the mechanism the SCM actually provides
to services.

**2. The Windows agent resolves usernames via the WTS API, not
`WindowsIdentity.GetCurrent()`.**
The service runs as LocalSystem, so `GetCurrent()` returns `SYSTEM` for every
event. The session id arrives with the notification and
`WTSQuerySessionInformation` maps it to the real account.

**3. The MSI writes settings to the registry, not into `agent.config.json`.**
Windows Installer can set registry values declaratively but cannot author JSON
without a custom-action DLL — and a custom action is exactly what turns a silent
GPO push into a 1603 on 200 machines at once. The agent layers its config
`agent.config.json` → registry → environment, so the file remains the readable
default and the registry carries the per-machine values.

---

## Build from source

```powershell
# Everything
dotnet build AttendanceSystem.sln

# Web app -> publish\
.\deploy\publish-web.ps1

# Windows agent MSI -> installers\WindowsAgent.Msi\out\
cd installers\WindowsAgent.Msi; .\build-msi.ps1

# Linux .deb -> linux-agent/dist/   (on Debian/Ubuntu or WSL)
cd linux-agent && ./build-deb.sh
```

**Requirements:** .NET 8 SDK · WiX 5 CLI (MSI) · `dpkg-deb` (.deb) · SQL Server
for migrations.

### Running locally without a domain controller

```powershell
cd src\Attendance.Web
dotnet run
```

`appsettings.Development.json` sets `ActiveDirectory:Mode` to `Development`, an
in-memory stub directory. Sign in as **`admin`** / **`hr`** / **`jdoe`**, password
**`dev`**. `Program.cs` throws at startup if that mode is used in any environment
other than Development, so it cannot reach production by accident.

### Adding a migration

```powershell
dotnet ef migrations add <Name> --project src\Attendance.Data --startup-project src\Attendance.Data
```

The design-time factory reads `ATTENDANCE_DESIGNTIME_CONNECTION`, so migrations
can be added without a reachable domain controller.

### Using SQLite instead of SQL Server

SQL Server Express is the default and the only provider with committed
migrations. SQLite is viable only for a very small org (a few dozen machines) and
would need: the `Microsoft.EntityFrameworkCore.Sqlite` package, `UseSqlite` in
`Program.cs`, a **separate migrations assembly** (providers cannot share one),
and replacing the `[ClientEventId] IS NOT NULL` filtered-index syntax in
`AttendanceDbContext`. Concurrent writes from many agents are the reason SQL
Server is the default.

---

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| **HTTP 500.30** on the site | AD test-bind failed; the app refuses to start | Event Log → `AttendanceWeb`. Check the AD settings and that both groups exist |
| "Active Directory is currently unreachable" at login | DC unreachable *now* | `/health`; check the service account password has not expired |
| "Your account is valid but has no access" | Authenticated, but no role | Add to the HR/Admin AD group, or add an override in **Admin → Access** |
| Login works, reports empty | No rollups yet | Wait one aggregation interval; check the **Aggregation** card for `Last error` |
| Reports stop updating overnight | App pool recycled/idled out | Set `idleTimeout` and `periodicRestart` to `00:00:00` (step 1.6) |
| Agent installs but never checks in | Wrong URL/key, or no HTTPS trust | Event Log → `AttendanceAgent`. Run `AttendanceAgent.exe` from a console to see it live |
| MSI fails with "APIBASEURL must be supplied" | Properties not passed | Working as designed — pass them, or use an `.mst` for GPO |
| Linux agent: `No passwd entry for uid` | Machine not domain-joined, or SSSD down | `id <user>`, `systemctl restart sssd`, see AD-JOIN.md |
| Linux agent: unit failed, exit 78 | Config error (`EX_CONFIG`) | `sudo attendance-agent --check`. systemd will not restart-loop on this |
| No lock/unlock on Linux, only logon/logoff | Desktop does not report locks to logind | Expected on minimal WMs. Hours cannot inflate — see `MaxOpenIntervalMinutes` |
| Events rejected: "beyond the skew allowance" | Workstation clock is wrong | Fix time sync. The guard stops a bad clock poisoning future dates |
| Duplicate agent rows after re-imaging | Machine re-enrolled | Expected; `AllowReEnrollment` replaces the key on the same row |

---

## Licence notes

- **QuestPDF** (PDF export) is used under the **Community licence**: free for
  organisations under **$1M USD** annual revenue. Above that, a commercial
  licence is required — see [questpdf.com](https://www.questpdf.com/license/).
- **ClosedXML** (Excel export) — MIT.
- **WiX Toolset v5** — MS-RL, free. v6/v7 require the Open Source Maintenance
  Fee for commercial use.
