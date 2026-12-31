# Deployment runbook — moiterworkz.com

A single linear sequence. Do the steps in order; each one ends with a check that
must pass before you move on.

Values already discovered from your domain (by
`deploy\Setup-ActiveDirectory.ps1 -Discover`):

| Setting | Your value |
|---|---|
| Domain (DNS) | `moiterworkz.com` |
| Domain (NetBIOS) | `MOITERWORKZ` |
| Domain controller | `MW-AD-DC1.moiterworkz.com` |
| LdapPath | `LDAP://moiterworkz.com/DC=moiterworkz,DC=com` |

Fill these in as you go:

| Setting | Yours |
|---|---|
| Web server hostname | `______________________` |
| SQL Server instance | `______________________` |
| Site URL (HTTPS) | `https://______________` |
| Install key | *(generated in Step 4)* |

---

## Step 0 — What you need before starting

- [ ] Web server is **domain-joined** to `moiterworkz.com`
- [ ] **ASP.NET Core 8 Hosting Bundle** installed on the web server
      ([download](https://dotnet.microsoft.com/download/dotnet/8.0) → "Hosting Bundle")
- [ ] **IIS restarted after** installing it — `net stop was /y; net start w3svc`
      *(skipping this is the single most common cause of a site that will not start)*
- [ ] SQL Server reachable
- [ ] An **HTTPS certificate** for the site. Not optional — the auth cookie and
      every agent API key travel over it
- [ ] You can create AD users/groups, or you know who can

---

## Step 1 — Create the AD objects

The app reads AD; it does not create anything in it. These must exist first.

Run on `MW-AD-DC1` (or any box with RSAT), as someone who can create users and groups:

```powershell
Import-Module ActiveDirectory

# 1. Read-only service account. It needs NO admin rights.
New-ADUser `
  -Name 'svc-attendance' `
  -SamAccountName 'svc-attendance' `
  -UserPrincipalName 'svc-attendance@moiterworkz.com' `
  -AccountPassword (Read-Host -AsSecureString 'Password') `
  -Enabled $true `
  -PasswordNeverExpires $true `
  -CannotChangePassword $true `
  -Description 'Attendance app - read-only LDAP bind'

# 2. The two role groups.
New-ADGroup -Name 'Attendance-Admins' -GroupScope Global -GroupCategory Security `
  -Description 'Attendance: full admin (agents, access, config)'
New-ADGroup -Name 'Attendance-HR' -GroupScope Global -GroupCategory Security `
  -Description 'Attendance: view and export reports'

# 3. Put yourself in Admins, or you will not be able to get in.
Add-ADGroupMember -Identity 'Attendance-Admins' -Members 'shiva.v'

# 4. Your HR staff.
Add-ADGroupMember -Identity 'Attendance-HR' -Members 'hruser1','hruser2'
```

> **`-PasswordNeverExpires` matters.** When that password expires, every login in
> the app stops working at once, and the error will not obviously point at AD.

**✅ Check — must print `[PASS]` on all three lines:**

```powershell
cd C:\Users\shiva.v\AttendanceSystem
.\deploy\Setup-ActiveDirectory.ps1 -TestBind -ServiceAccount 'MOITERWORKZ\svc-attendance'
```

It prompts for the password, binds exactly the way the app does, and confirms
both groups resolve. **Do not continue until this passes** — everything after
depends on it.

---

## Step 2 — Create the database

```powershell
sqlcmd -S .\SQLEXPRESS -Q "CREATE DATABASE Attendance"
```

Use your instance name if it is not `.\SQLEXPRESS`.

**✅ Check:**
```powershell
sqlcmd -S .\SQLEXPRESS -Q "SELECT name FROM sys.databases WHERE name='Attendance'"
```

---

## Step 3 — Publish the app

On this machine (or any box with the .NET 8 SDK and this source):

```powershell
cd C:\Users\shiva.v\AttendanceSystem
.\deploy\publish-web.ps1
```

Copy the resulting `publish\` folder to the web server, e.g. `C:\inetpub\attendance`.

> The publish script deliberately **deletes `appsettings.json`** from the output.
> Step 4 generates a fresh one. This stops one deployment's domain, password and
> connection string from ever travelling to another.

---

## Step 4 — Generate the config (this is the AD integration)

On the **web server**, from the source folder:

```powershell
.\deploy\Setup-ActiveDirectory.ps1 -WriteConfig `
  -ServiceAccount "MOITERWORKZ\svc-attendance" `
  -ConnectionString "Server=.\SQLEXPRESS;Database=Attendance;Integrated Security=true;TrustServerCertificate=true" `
  -TimeZone "India Standard Time" `
  -OutputPath "C:\inetpub\attendance\appsettings.json"
```

This queries your domain live, writes every AD value correctly, and generates a
cryptographic install key.

**📋 Copy the INSTALL KEY it prints.** Both agents need that exact value. You can
re-read it later from `appsettings.json` under `Agents:InstallKey`.

> `TimeZone` decides which calendar day an event belongs to. Get it right, or a
> 9pm login lands on the wrong day. `Get-TimeZone` shows this server's.

**The password is deliberately left blank** — set it on the app pool in Step 5.

---

## Step 5 — Create the IIS site

```powershell
Import-Module WebAdministration

New-WebAppPool -Name "AttendanceAppPool"
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name managedRuntimeVersion -Value ""
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name startMode -Value AlwaysRunning

# Run as the service account so the LDAP bind and SQL Integrated Security both work.
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.identityType -Value SpecificUser
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.userName -Value "MOITERWORKZ\svc-attendance"
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.password -Value "<the password>"

# CRITICAL: the aggregation job is an in-process background service.
# IIS shuts idle app pools down by default, which would stop attendance
# being calculated overnight - exactly when there is a day to roll up.
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name processModel.idleTimeout -Value "00:00:00"
Set-ItemProperty IIS:\AppPools\AttendanceAppPool -Name recycling.periodicRestart.time -Value "00:00:00"

New-Website -Name "Attendance" `
  -PhysicalPath "C:\inetpub\attendance" `
  -ApplicationPool "AttendanceAppPool" `
  -Port 443 -Ssl -HostHeader "attendance.moiterworkz.com"

icacls "C:\inetpub\attendance" /grant "MOITERWORKZ\svc-attendance:(OI)(CI)(RX)" /T
```

Bind your HTTPS certificate to the site in IIS Manager (**Site → Bindings → https**).

Put the service-account password in the app pool environment instead of the config file:

```powershell
C:\Windows\System32\inetsrv\appcmd.exe set config `
  -section:system.applicationHost/applicationPools `
  "/+[name='AttendanceAppPool'].environmentVariables.[name='ActiveDirectory__ServiceAccountPassword',value='<the password>']" `
  /commit:apphost
```

Grant SQL access (Integrated Security):

```sql
CREATE LOGIN [MOITERWORKZ\svc-attendance] FROM WINDOWS;
USE Attendance;
CREATE USER [MOITERWORKZ\svc-attendance] FOR LOGIN [MOITERWORKZ\svc-attendance];
ALTER ROLE db_datareader ADD MEMBER [MOITERWORKZ\svc-attendance];
ALTER ROLE db_datawriter ADD MEMBER [MOITERWORKZ\svc-attendance];
ALTER ROLE db_ddladmin  ADD MEMBER [MOITERWORKZ\svc-attendance];
```

> `db_ddladmin` is only needed if you run `dotnet ef database update` as this
> account. Drop it afterwards if you prefer.

---

## Step 6 — Create the schema

```powershell
cd C:\Users\shiva.v\AttendanceSystem
dotnet tool restore
$env:ATTENDANCE_DESIGNTIME_CONNECTION = "Server=.\SQLEXPRESS;Database=Attendance;Integrated Security=true;TrustServerCertificate=true"
dotnet ef database update --project src\Attendance.Data --startup-project src\Attendance.Data
```

No SDK on the server? Run `publish\database-schema.sql` instead — it is
idempotent and safe to re-run.

**✅ Check — expect 10 tables:**
```powershell
sqlcmd -S .\SQLEXPRESS -d Attendance -Q "SELECT COUNT(*) FROM sys.tables"
```

---

## Step 7 — Seed a fallback admin (recommended)

Insurance in case the AD group is not right yet:

```powershell
.\deploy\seed-organization.ps1 `
  -ConnectionString "Server=.\SQLEXPRESS;Database=Attendance;Integrated Security=true;TrustServerCertificate=true" `
  -InitialAdmin shiva.v
```

Ignore the install key it prints — Step 4's is the real one. Remove this override
from **Admin → Access** once the AD group works.

---

## Step 8 — Start it and verify AD

```powershell
Start-WebAppPool -Name "AttendanceAppPool"
Start-Website -Name "Attendance"

Invoke-RestMethod https://attendance.moiterworkz.com/health | ConvertTo-Json -Depth 5
```

**✅ Both checks must say `Healthy`:**

```json
{ "status": "Healthy",
  "checks": [ { "name": "active-directory", "status": "Healthy",
                "description": "Bound to domain 'moiterworkz.com'." },
              { "name": "database", "status": "Healthy" } ] }
```

**If you get HTTP 500.30**, the AD bind failed and the app **refused to start on
purpose** — a running site that cannot reach AD rejects every login with no
visible cause. The exact reason is in **Event Viewer → Windows Logs →
Application → source `AttendanceWeb`**.

Now browse to the site and sign in with **your normal domain account and
password**. You should land on the report page. That is AD integration working.

---

## Step 9 — Windows agents

The MSI is **already built**:

```
C:\Users\shiva.v\AttendanceSystem\installers\WindowsAgent.Msi\out\AttendanceAgent.msi
```

It is self-contained (~92 MB) — target machines need no .NET installed.

### 9a. Test on ONE machine first

```powershell
msiexec /i AttendanceAgent.msi /qn `
  APIBASEURL="https://attendance.moiterworkz.com" `
  INSTALLKEY="<install key from Step 4>"

Get-Service AttendanceAgent          # must be Running
Get-EventLog -LogName Application -Source AttendanceAgent -Newest 20
```

Lock the machine (`Win+L`), unlock it, then check **Admin → Agents** for a recent
**Last seen**.

> The MSI **refuses to install** without `APIBASEURL` and `INSTALLKEY`. That is
> deliberate — an agent installed without a server would run forever, report
> nothing, and look perfectly healthy.

**Do not roll out to the fleet until this one machine reports correctly.**

### 9b. Roll out via GPO

GPO cannot pass MSI properties, so you need a transform:

1. Install **Orca** (Windows SDK).
2. Open `AttendanceAgent.msi` → **Transform → New Transform**.
3. `Property` table → set `APIBASEURL` and `INSTALLKEY`.
4. **Transform → Generate Transform** → save `AttendanceAgent.mst`.
5. Copy `.msi` + `.mst` to a share readable by **Domain Computers**
   (the *computer* accounts — a machine-scoped GPO installs as SYSTEM, not as the user).
6. GPO → **Computer Configuration → Policies → Software Settings → Software
   installation** → New → Package → **Advanced** → **Modifications** → add the `.mst`.
7. Link to your workstation OU.

Machines install at next boot.

### 9b-alt. Intune / SCCM

No transform needed — properties go on the command line:

```
msiexec /i AttendanceAgent.msi /qn APIBASEURL="https://attendance.moiterworkz.com" INSTALLKEY="<key>"
```

Install context: **Device/System**.

---

## Step 10 — Ubuntu agents

### 10a. Confirm the machine is domain-joined — do this FIRST

The agent reads AD usernames through SSSD. It does **not** join the domain.
Without this, it installs, runs, looks healthy, and reports nothing usable.

```bash
id shiva.v                      # must return a real uid
```

Not joined?

```bash
sudo apt update
sudo apt install -y realmd sssd sssd-tools adcli samba-common-bin oddjob oddjob-mkhomedir packagekit
realm discover moiterworkz.com
sudo realm join --user=Administrator moiterworkz.com
id shiva.v                      # must now work
```

Full detail + troubleshooting: `linux-agent/AD-JOIN.md`

### 10b. Build the .deb

**This has to run on an Ubuntu machine** — `dpkg-deb` does not exist on Windows,
so I could not build it for you here.

Copy the `linux-agent` folder to any Ubuntu box, then:

```bash
cd linux-agent
chmod +x build-deb.sh
./build-deb.sh
# -> dist/attendance-agent_1.0.0_all.deb
```

Build it **once**; the package is `Architecture: all` (pure Python), so the same
file installs on every Ubuntu workstation.

### 10c. Install

```bash
sudo apt install ./attendance-agent_1.0.0_all.deb
sudo nano /etc/attendance-agent/config.json
```

Set two values:

```json
{
  "ApiBaseUrl": "https://attendance.moiterworkz.com",
  "InstallKey": "<install key from Step 4>"
}
```

```bash
sudo systemctl restart attendance-agent
sudo attendance-agent --check
journalctl -u attendance-agent -f
```

Use `apt install ./file.deb`, **not** `dpkg -i` — apt pulls in `python3-dbus`
and `python3-gi` for you.

**✅ Check:** log out and back in. The journal should show
`Session N opened for shiva.v`, and the machine should appear under
**Admin → Agents** with OS `linux`.

> ⚠️ **This is the least-tested path in the system.** The logind D-Bus layer has
> never been executed anywhere — I had no Ubuntu machine. Watch that journal
> closely on the first box before going wider.

### 10d. Roll out via Ansible

See the playbook in `linux-agent/README.md`. Keep the install key in Ansible Vault.

---

## Step 11 — After rollout

1. Wait ~10 minutes (one aggregation interval), then check **Reports**.
2. Close self-enrolment — edit `appsettings.json`:
   ```json
   "Agents": { "EnrollmentEnabled": false }
   ```
   then `Restart-WebAppPool -Name "AttendanceAppPool"`.
   Machines that already enrolled hold their own per-machine keys and are unaffected.
3. Remove the Step 7 fallback admin override from **Admin → Access**.
4. Back up: the `Attendance` database, and `appsettings.json` (it holds the
   install key).

---

## Quick reference

| Problem | Where to look |
|---|---|
| Site will not start (500.30) | Event Viewer → Application → `AttendanceWeb` |
| AD bind failing | `.\deploy\Setup-ActiveDirectory.ps1 -TestBind -ServiceAccount 'MOITERWORKZ\svc-attendance'` |
| "No access to this application" | Not in `Attendance-HR`/`Attendance-Admins`. Check via **Admin → Access → Check a user** |
| Reports empty | Wait one interval; check the **Aggregation** card on **Admin → Agents** |
| Reports stop overnight | App pool idled out — recheck the `idleTimeout` settings in Step 5 |
| Windows agent silent | Run `AttendanceAgent.exe` from a console on that machine to watch it live |
| Linux agent silent | `sudo attendance-agent --check`, then `journalctl -u attendance-agent -f` |
| Linux `No passwd entry for uid` | Not domain-joined / SSSD down → Step 10a |

**Full reference:** `README.md`
