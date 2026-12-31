# Hosting the Attendance web app on 192.168.2.4 — GUI walkthrough

One server, everything on it: IIS (the web app) + SQL Server Express 2022 (the
database). Every step is done through a graphical tool. Where a value is
specific to your setup it is written in **`<angle brackets>`**.

Do the phases in order. Each ends with a check.

---

## Phase 0 — Prerequisites (do these first)

### 0.1 Confirm the server is domain-joined
`Win+R` → `sysdm.cpl` → **Computer Name** tab.

- Shows **`Domain: moiterworkz.com`** → good, continue.
- Shows **`Workgroup: ...`** → click **Change…**, select **Domain**, type
  `moiterworkz.com`, enter a domain admin credential when prompted, reboot.

**Without this, nobody can log in to the app** — it validates passwords against
Active Directory, which needs the server to be a domain member.

### 0.2 Have these ready
- The AD **service account** (read-only), e.g. `MOITERWORKZ\svc-attendance`, and
  its password. (Created in DEPLOY.md Step 1 — an account the app uses to look
  up users.)
- The two AD groups `Attendance-Admins` and `Attendance-HR` must exist.
- The **AttendanceWeb-1.0.0.zip** package, copied to the server.
- Administrator rights on 192.168.2.4.

### 0.3 Decide how people will reach it
You said the address is `192.168.2.4`. Two options:

- **By IP** (`https://192.168.2.4`) — simplest. A self-signed certificate works,
  but browsers show a one-time warning you click through. Fine for getting
  started and for internal use.
- **By name** (`https://attendance.moiterworkz.com`) — nicer, and needed later so
  the agents trust the certificate without fuss. Ask whoever runs DNS to add an
  **A record** `attendance` → `192.168.2.4`. You can start with the IP and switch
  later.

This guide uses the IP. Anywhere it says `192.168.2.4`, use your DNS name instead
if you set one up.

---

## Phase A — Install IIS (Server Manager)

1. Open **Server Manager** (it usually opens at login; or Start → Server Manager).
2. **Manage** (top right) → **Add Roles and Features**.
3. **Next** through *Before You Begin*.
4. *Installation Type*: **Role-based or feature-based installation** → **Next**.
5. *Server Selection*: your server is selected → **Next**.
6. *Server Roles*: tick **Web Server (IIS)**. A popup appears → **Add Features** →
   **Next**.
7. *Features*: **Next** (defaults are fine — .NET is provided by the Hosting
   Bundle in Phase B).
8. *Web Server Role (IIS)* intro → **Next**.
9. *Role Services* — the defaults are enough, but confirm these are ticked:
   - **Web Server → Common HTTP Features → Static Content, Default Document,
     HTTP Errors**
   - **Web Server → Security → Request Filtering** (default on)
   - **Web Server → Performance → Static Content Compression**
   - **Management Tools → IIS Management Console** (this is the GUI you'll use)
10. **Next** → **Install**. Wait for it to finish → **Close**.

**✅ Check:** open a browser on the server to `http://localhost` — you should see
the default IIS welcome page.

---

## Phase B — Install the ASP.NET Core 8 Hosting Bundle

This is the piece that lets IIS run the app. **The app will NOT start without it.**

1. On the server, browse to <https://dotnet.microsoft.com/download/dotnet/8.0>.
2. In the **ASP.NET Core Runtime 8.0.x** column, click **Hosting Bundle**
   (file name looks like `dotnet-hosting-8.0.x-win.exe`).
3. Run the downloaded installer → tick the licence → **Install** → **Close**.
4. **Restart IIS so it picks up the new module.** Open **Command Prompt as
   Administrator** and run:
   ```
   net stop was /y
   net start w3svc
   ```
   (Yes, this one step is a command — there is no GUI button for it. Everything
   else is GUI.)

**✅ Check:** in File Explorer, confirm this file now exists:
`C:\Windows\System32\inetsrv\aspnetcorev2.dll`

---

## Phase C — Install SQL Server Express 2022 + SSMS

### C.1 SQL Server Express 2022
1. Download **SQL Server 2022 Express** from
   <https://www.microsoft.com/sql-server/sql-server-downloads> (Express is free).
2. Run the installer → choose **Basic** for the simplest path, **or** **Custom**
   if you want to pick the instance name.
3. Accept the licence, accept the install location → **Install**. Wait.
4. When it finishes, note the **Instance name** it shows —
   usually **`SQLEXPRESS`**, giving a server address of
   **`localhost\SQLEXPRESS`**. Write it down; you need it in Phase E.
5. Leave the completion window open or note the connection string it displays.

> **Authentication:** the Basic install sets up **Windows authentication** only.
> This guide uses a dedicated **SQL login** instead (simpler to wire to IIS on a
> single box), which needs **Mixed Mode**. Enable it in C.3 below — no reinstall
> needed.

### C.2 SQL Server Management Studio (SSMS) — the GUI for the database
1. Download **SSMS** from
   <https://learn.microsoft.com/sql/ssms/download-sql-server-management-studio-ssms>.
2. Run the installer → **Install** → restart if it asks.
3. Launch **SSMS**. In the *Connect to Server* dialog:
   - **Server name:** `localhost\SQLEXPRESS`
   - **Authentication:** Windows Authentication
   - **Connect**.

### C.3 Turn on Mixed Mode (so a SQL login can be used)
1. In SSMS **Object Explorer**, right-click the server (top node) → **Properties**.
2. **Security** page → under *Server authentication* select
   **SQL Server and Windows Authentication mode** → **OK**.
3. Right-click the server again → **Restart** → **Yes**.

**✅ Check:** SSMS reconnects and Object Explorer shows the server with a green
arrow.

---

## Phase D — Create the database and schema (all in SSMS)

### D.1 Create the database
1. In Object Explorer, right-click **Databases** → **New Database…**.
2. **Database name:** `Attendance` → **OK**.

### D.2 Create a SQL login for the app
1. Object Explorer → **Security** → right-click **Logins** → **New Login…**.
2. **Login name:** `attendance_app`.
3. Select **SQL Server authentication**.
4. **Password:** choose a strong one and write it down (you need it in Phase E).
5. Untick **Enforce password expiration** (so the app doesn't break when it
   expires).
6. **User Mapping** page (left) → tick **Attendance** → in the lower box tick
   **db_datareader**, **db_datawriter**, and **db_ddladmin** → **OK**.

### D.3 Apply the schema
The package includes `database-schema.sql` (in the `app` folder).

1. SSMS → **File → Open → File…** → select
   `...\AttendanceWeb-1.0.0\app\database-schema.sql`.
2. On the toolbar, in the database dropdown, select **Attendance** (important —
   so it runs against the right database).
3. Click **Execute** (or press F5).
4. It should report **Commands completed successfully**.

**✅ Check:** Object Explorer → expand **Databases → Attendance → Tables**. You
should see ~10 tables including `AttendanceEvents`, `DailyAttendance`, `Agents`,
`AppRoles`. Right-click `AppRoles` → **Select Top 1000 Rows** → you should see
two rows, `Admin` and `HR` (seeded automatically).

---

## Phase E — Deploy the app files and config

### E.1 Copy the files
1. Unzip **AttendanceWeb-1.0.0.zip**.
2. In File Explorer, create folder **`C:\inetpub\attendance`**.
3. Copy everything from the package's **`app\`** folder into
   `C:\inetpub\attendance`.
   (You should see `Attendance.Web.dll`, `web.config`, `appsettings.example.json`
   there.)

### E.2 Create appsettings.json
1. In `C:\inetpub\attendance`, right-click **`appsettings.example.json`** → copy,
   paste, rename the copy to **`appsettings.json`**.
2. Open `appsettings.json` in **Notepad** (right-click → Edit).
3. Replace its contents with the following, filling in the two `<...>` values:

```json
{
  "ConnectionStrings": {
    "AttendanceDb": "Server=localhost\\SQLEXPRESS;Database=Attendance;User Id=attendance_app;Password=<the SQL password from D.2>;TrustServerCertificate=True"
  },
  "ActiveDirectory": {
    "Mode": "ActiveDirectory",
    "Domain": "moiterworkz.com",
    "LdapPath": "LDAP://moiterworkz.com/DC=moiterworkz,DC=com",
    "ServiceAccountUsername": "MOITERWORKZ\\svc-attendance",
    "ServiceAccountPassword": "<the service account password>",
    "AdminGroup": "Attendance-Admins",
    "HrGroup": "Attendance-HR",
    "Container": null,
    "ConnectTimeoutSeconds": 15,
    "FailStartupIfUnreachable": true
  },
  "Agents": {
    "InstallKey": "<paste an install key here>",
    "EnrollmentEnabled": true,
    "AllowReEnrollment": true,
    "MaxClockSkewMinutes": 10,
    "MaxBackfillDays": 30,
    "MaxBatchSize": 500
  },
  "Aggregation": {
    "Enabled": true,
    "IntervalMinutes": 10,
    "TimeZone": "India Standard Time",
    "FullDayMinutes": 420,
    "MaxOpenIntervalMinutes": 600,
    "LookbackDays": 7
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
    }
  },
  "AllowedHosts": "*"
}
```

4. For the **InstallKey**, generate one: `Win+R` → `powershell` → paste this one
   line and copy the result into the file:
   ```
   [Convert]::ToBase64String((1..32 | %{ Get-Random -Max 256 })) -replace '[+/=]','x'
   ```
   *(Good enough to get running. For a proper cryptographic key, use
   `tools\seed-organization.ps1 -GenerateKeyOnly` from the package instead.)*
   Save that key somewhere — the agents need the exact same value later.

5. **Save** the file (Notepad → File → Save). Make sure Notepad didn't add a
   `.txt` — the file must be exactly `appsettings.json`.

> **Note on double backslashes:** in JSON, `\` must be written `\\`. That's why
> `localhost\\SQLEXPRESS` and `MOITERWORKZ\\svc-attendance` have two. Keep them.

---

## Phase F — Create the site in IIS Manager

Open **IIS Manager**: Start → type **IIS** → *Internet Information Services (IIS)
Manager*.

### F.1 Create the application pool
1. Expand your server in the left tree → right-click **Application Pools** →
   **Add Application Pool…**.
2. **Name:** `AttendanceAppPool`.
3. **.NET CLR version:** select **No Managed Code** (required for ASP.NET Core).
4. **Managed pipeline mode:** Integrated → **OK**.

### F.2 Run the pool as the AD service account
1. Click **Application Pools**, select **AttendanceAppPool** → in the right panel
   **Advanced Settings…**.
2. Find **Process Model → Identity** → click the **…** button.
3. Select **Custom account** → **Set…** →
   - **User name:** `MOITERWORKZ\svc-attendance`
   - **Password / Confirm:** the service account password → **OK**.
4. Still in Advanced Settings, set these so the aggregation job doesn't stop
   overnight:
   - **Start Mode:** `AlwaysRunning`
   - **Process Model → Idle Time-out (minutes):** `0`
   - **Recycling → Regular Time Interval (minutes):** `0`
   - → **OK**.

> This account is used both for the AD lookup **and** — because you'll add it to
> SQL too if you prefer Windows auth. This guide uses the `attendance_app` SQL
> login instead (Phase E), so nothing extra is needed in SQL for the app pool
> identity.

### F.3 Grant the folder permission
1. File Explorer → right-click **`C:\inetpub\attendance`** → **Properties** →
   **Security** tab → **Edit… → Add…**.
2. Type `MOITERWORKZ\svc-attendance` → **Check Names** → **OK**.
3. Tick **Read & execute** → **OK** → **OK**.

### F.3b Create the Data Protection keys folder (REQUIRED — or login 500s)
The app encrypts the login cookie and antiforgery tokens with keys it must be
able to write. If the app pool can't write them, **the login page returns HTTP
500** while `/health` still works. Create the folder and grant write:

```powershell
New-Item -ItemType Directory -Force "C:\inetpub\attendance\keys"
icacls "C:\inetpub\attendance\keys" /grant "IIS_IUSRS:(OI)(CI)M"
```

(`IIS_IUSRS` covers whichever identity the app pool runs as. The app defaults to
a `keys` subfolder under its content root; override with `DataProtection:KeysPath`
in appsettings if you want it elsewhere.)

### F.4 Create a certificate (self-signed, for the IP)
1. In IIS Manager, click the **server node** (top of the tree) → double-click
   **Server Certificates**.
2. Right panel → **Create Self-Signed Certificate…**.
3. **Friendly name:** `attendance` → **OK**.
   *(This cert names the machine, not the IP, so a browser reaching it by IP will
   still warn once — that's expected. For a warning-free setup, use a DNS name and
   a proper certificate later.)*

### F.5 Create the website
1. Right-click **Sites** → **Add Website…**.
2. **Site name:** `Attendance`.
3. **Physical path:** `C:\inetpub\attendance`.
4. **Binding:**
   - **Type:** `https`
   - **IP address:** `All Unassigned` (or pick `192.168.2.4`)
   - **Port:** `443`
   - **Host name:** leave **blank** (you're using an IP, not a hostname)
   - **SSL certificate:** select **attendance** (from F.4)
5. **OK**.

> IIS may warn that a default binding on port 80 already exists for the Default
> Web Site. That's fine — the app forces HTTPS anyway.

---

## Phase G — Firewall and first run

### G.1 Open the firewall for HTTPS
1. Start → **Windows Defender Firewall with Advanced Security**.
2. **Inbound Rules** → **New Rule…** → **Port** → **Next**.
3. **TCP**, **Specific local ports:** `443` → **Next**.
4. **Allow the connection** → **Next** → tick **Domain** (and Private if you
   want) → **Next**.
5. **Name:** `Attendance HTTPS` → **Finish**.

### G.2 Start the site
1. In IIS Manager, click the **Attendance** site → right panel **Manage Website →
   Start** (if not already started).

### G.3 Verify — the health page
On the server, open a browser to:

```
https://192.168.2.4/health
```

Click through the certificate warning (expected with a self-signed cert). You
want to see:

```json
{ "status": "Healthy",
  "checks": [ { "name": "active-directory", "status": "Healthy" },
              { "name": "database", "status": "Healthy" } ] }
```

- **`database` Healthy** → SQL is wired up correctly.
- **`active-directory` Healthy** → the domain bind works.

### G.4 Log in
Browse to `https://192.168.2.4` and sign in with **your own domain username and
password**. You should land on the reports page.

If your account isn't in `Attendance-Admins`/`Attendance-HR` yet, you'll get a
clear "no access" message — add yourself to a group, or seed a fallback admin
with `tools\seed-organization.ps1` (see DEPLOY.md Step 7).

---

## If a page error appears instead

Open **Event Viewer** (Start → Event Viewer) → **Windows Logs → Application**,
and look for the newest entry from source **`AttendanceWeb`** or **`IIS AspNetCore
Module V2`**. It states the exact reason. Common ones:

| Browser shows | Meaning | Fix |
|---|---|---|
| **HTTP Error 500.19** | Config/module problem | Hosting Bundle not installed or IIS not restarted — redo Phase B including `net stop was /y & net start w3svc` |
| **HTTP Error 500.31** | ASP.NET Core Module can't find the runtime | Hosting Bundle missing → Phase B |
| **HTTP Error 500.30** | App started then failed | Almost always AD or DB config. Check Event Viewer → `AttendanceWeb`. Usually a wrong password in `appsettings.json`, or the `Attendance-*` groups don't exist |
| **`database` Unhealthy** on /health | SQL login/connection string wrong | Recheck the `ConnectionStrings` line in `appsettings.json` (password, `\\SQLEXPRESS`) |
| **`active-directory` Unhealthy** | Bind failed | Wrong service account password, account locked, or groups missing |
| **Can't reach the page at all** | Firewall / site stopped | Phase G.1, and confirm the site is Started |

---

## What's next (after the site is green)

1. The **install key** you put in `appsettings.json` is what the Windows and
   Ubuntu agents need. Same value for both.
2. Windows agents: install `AttendanceAgent.msi` with
   `APIBASEURL="https://192.168.2.4"`. **But** with a self-signed cert the agents
   won't trust it — either import the cert into each machine's Trusted Root store,
   or (better) switch to a DNS name + proper certificate before rolling out agents.
3. Ubuntu agents: set `ApiBaseUrl` to `https://192.168.2.4`; if using the
   self-signed cert, set `"VerifyTls": false` in the agent config for testing
   (not for production).

This is why a real certificate (or at least a DNS name) is worth setting up
before you go past a couple of test machines.
```
