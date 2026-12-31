<#
.SYNOPSIS
    Assembles three separate, ready-to-hand-off packages from this solution.

.DESCRIPTION
    Produces, under dist\:

      1. AttendanceWeb-<ver>.zip        The web app + DB scripts + AD tooling.
                                        Unzip on the IIS server and follow its README.

      2. AttendanceWindowsAgent-<ver>.zip   The built MSI + install instructions.

      3. AttendanceUbuntuAgent-<ver>.tar.gz The Linux agent source + build script.
                                        Must be built into a .deb ON an Ubuntu box
                                        (dpkg-deb does not exist on Windows).

    Each package carries its own README and everything it needs. Nothing else
    from the repo is required at the target.

    Run .\deploy\publish-web.ps1 and installers\WindowsAgent.Msi\build-msi.ps1
    first if those outputs are stale; this script uses whatever is there and
    warns if it is missing.

.EXAMPLE
    .\Package-All.ps1
    .\Package-All.ps1 -Version 1.0.0 -Rebuild
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",

    # Re-run the web publish and MSI build before packaging.
    [switch]$Rebuild
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path

$dist = Join-Path $repo "dist"
$staging = Join-Path $repo "dist\_staging"

Write-Host ""
Write-Host "=====================================================================" -ForegroundColor Cyan
Write-Host " Packaging Attendance System $Version" -ForegroundColor Cyan
Write-Host "=====================================================================" -ForegroundColor Cyan

# Fresh staging every run, but keep previously built .zip/.tar.gz in dist\.
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dist, $staging | Out-Null

# ---------------------------------------------------------------- optional rebuild

if ($Rebuild) {
    Write-Host "`n==> Rebuilding web publish..." -ForegroundColor Cyan
    & (Join-Path $repo "deploy\publish-web.ps1") | Out-Null

    Write-Host "==> Rebuilding MSI..." -ForegroundColor Cyan
    Push-Location (Join-Path $repo "installers\WindowsAgent.Msi")
    try { & .\build-msi.ps1 | Out-Null } finally { Pop-Location }
}

# ---------------------------------------------------------------- helpers

function Convert-ToUnixLineEndings {
    param([string]$Path)
    # dpkg-deb maintainer scripts and bash refuse CRLF. These files were written
    # on Windows, so normalise every text file in the Linux package to LF and
    # strip any UTF-8 BOM.
    $textExtensions = @(".sh", ".py", ".json", ".md", ".service", ".conf", "")
    Get-ChildItem $Path -Recurse -File | ForEach-Object {
        $ext = $_.Extension.ToLowerInvariant()
        $isMaintainerScript = $_.Name -in @("control", "postinst", "prerm", "postrm", "conffiles")
        if ($ext -in $textExtensions -or $isMaintainerScript) {
            $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
            # Strip BOM if present.
            if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
                $bytes = $bytes[3..($bytes.Length - 1)]
            }
            $text = [System.Text.Encoding]::UTF8.GetString($bytes)
            $text = $text -replace "`r`n", "`n" -replace "`r", "`n"
            [System.IO.File]::WriteAllText($_.FullName, $text, (New-Object System.Text.UTF8Encoding($false)))
        }
    }
}

function New-Zip {
    param([string]$SourceDir, [string]$ZipPath)
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    Compress-Archive -Path (Join-Path $SourceDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal
}

# =================================================================
# PACKAGE 1 - Web app
# =================================================================

Write-Host "`n==> [1/3] Web app package" -ForegroundColor Green

$webStage = Join-Path $staging "web"
$publishSrc = Join-Path $repo "publish"

if (-not (Test-Path (Join-Path $publishSrc "Attendance.Web.dll"))) {
    throw "publish\ is empty. Run .\deploy\publish-web.ps1 first, or pass -Rebuild."
}

New-Item -ItemType Directory -Force -Path "$webStage\app", "$webStage\tools" | Out-Null

# The application itself (already has web.config + database-schema.sql +
# appsettings.example.json from publish-web.ps1).
Copy-Item "$publishSrc\*" "$webStage\app" -Recurse -Force

# The setup tooling an operator runs on the server.
Copy-Item (Join-Path $repo "deploy\Setup-ActiveDirectory.ps1") "$webStage\tools\"
Copy-Item (Join-Path $repo "deploy\seed-organization.ps1")     "$webStage\tools\"

Copy-Item (Join-Path $repo "DEPLOY.md") "$webStage\DEPLOY.md"

# A short, package-specific README so the operator is not hunting the repo.
Set-Content "$webStage\README.txt" @"
ATTENDANCE WEB APP - deployment package $Version
=====================================================================

CONTENTS
  app\                     The published ASP.NET Core app. Copy this to the
                           IIS server (e.g. C:\inetpub\attendance).
    appsettings.example.json   Config template (do NOT edit; tools\ writes the real one)
    database-schema.sql        Idempotent schema script for the DB
    web.config                 IIS configuration
  tools\
    Setup-ActiveDirectory.ps1  Discovers AD, tests the bind, writes appsettings.json
    seed-organization.ps1      Generates install key + seeds a fallback admin
  DEPLOY.md                 The full step-by-step runbook. START HERE.

QUICK START (full detail in DEPLOY.md)
  1. Install the ASP.NET Core 8 Hosting Bundle on the server, then RESTART IIS:
        net stop was /y & net start w3svc
  2. Create the database:
        sqlcmd -S .\SQLEXPRESS -Q "CREATE DATABASE Attendance"
  3. Copy app\ to C:\inetpub\attendance
  4. Discover your AD settings (read-only):
        .\tools\Setup-ActiveDirectory.ps1 -Discover
  5. Create the AD groups it reports as missing:
        .\tools\Setup-ActiveDirectory.ps1 -ShowAdCommands
  6. Test the service-account bind:
        .\tools\Setup-ActiveDirectory.ps1 -TestBind -ServiceAccount 'DOMAIN\svc-attendance'
  7. Write the config:
        .\tools\Setup-ActiveDirectory.ps1 -WriteConfig -ServiceAccount 'DOMAIN\svc-attendance' ``
          -ConnectionString '<conn>' -OutputPath 'C:\inetpub\attendance\appsettings.json'
     -> SAVE THE INSTALL KEY IT PRINTS. The agents need it.
  8. Create the schema (needs the .NET SDK + EF tool), or run app\database-schema.sql:
        dotnet ef database update  (see DEPLOY.md)
  9. Create the IIS site + app pool (DEPLOY.md Step 5)
 10. Browse to https://<host>/health  ->  both checks must say "Healthy"

REQUIREMENTS ON THE SERVER
  - Windows Server, domain-joined
  - IIS + ASP.NET Core 8 Hosting Bundle
  - SQL Server (Express is fine)
  - An HTTPS certificate for the site
"@

New-Zip -SourceDir $webStage -ZipPath (Join-Path $dist "AttendanceWeb-$Version.zip")
Write-Host "    -> dist\AttendanceWeb-$Version.zip" -ForegroundColor DarkGray

# =================================================================
# PACKAGE 2 - Windows agent
# =================================================================

Write-Host "==> [2/3] Windows agent package" -ForegroundColor Green

$winStage = Join-Path $staging "winagent"
$msiSrc = Join-Path $repo "installers\WindowsAgent.Msi\out\AttendanceAgent.msi"

if (-not (Test-Path $msiSrc)) {
    throw "MSI not found. Run installers\WindowsAgent.Msi\build-msi.ps1 first, or pass -Rebuild."
}

New-Item -ItemType Directory -Force -Path $winStage | Out-Null
Copy-Item $msiSrc "$winStage\AttendanceAgent.msi"

Set-Content "$winStage\INSTALL.txt" @"
ATTENDANCE WINDOWS AGENT $Version
=====================================================================

WHAT IT IS
  A Windows service (runs as LocalSystem) that reports logon / lock / unlock /
  logoff to the attendance server. Self-contained - target machines need NO
  .NET runtime installed. Queues locally when offline and flushes on reconnect.

BEFORE YOU START
  You need two values from whoever deployed the web app:
    - The site URL,   e.g. https://attendance.yourdomain.com
    - The INSTALL KEY (printed by Setup-ActiveDirectory.ps1 -WriteConfig)

TEST ON ONE MACHINE FIRST
  Open an ELEVATED PowerShell / cmd, then:

    msiexec /i AttendanceAgent.msi /qn ^
      APIBASEURL="https://attendance.yourdomain.com" ^
      INSTALLKEY="<the install key>"

  Confirm it is running:
    Get-Service AttendanceAgent
    Get-EventLog -LogName Application -Source AttendanceAgent -Newest 20

  Lock the screen (Win+L), unlock it, then check Admin -> Agents in the web app
  for this machine with a recent "Last seen".

  NOTE: the MSI REFUSES to install without APIBASEURL and INSTALLKEY. That is
  deliberate - an agent with no server would run and report nothing.

ROLL OUT TO THE FLEET

  Group Policy (cannot pass properties -> needs a transform):
    1. Install Orca (Windows SDK).
    2. Open AttendanceAgent.msi -> Transform -> New Transform.
    3. In the Property table set APIBASEURL and INSTALLKEY.
    4. Transform -> Generate Transform -> save AttendanceAgent.mst
    5. Put the .msi + .mst on a share readable by Domain Computers.
    6. GPO -> Computer Config -> Policies -> Software Settings ->
       Software installation -> New -> the .msi -> Advanced ->
       Modifications -> add the .mst
    7. Link the GPO to your workstation OU. Machines install at next boot.

  Intune / SCCM (properties go on the command line, no transform):
    msiexec /i AttendanceAgent.msi /qn APIBASEURL="https://..." INSTALLKEY="<key>"
    Install context: Device / System.

UNINSTALL
    msiexec /x AttendanceAgent.msi /qn

TROUBLESHOOTING
  Agent installed but silent? Run the exe from an elevated console on that box
  to watch it live:
    & "C:\Program Files\Attendance\Agent\AttendanceAgent.exe"
  (It will say it is running interactively; enrolment and flushing still work,
  only live session-event capture needs the service.)
"@

New-Zip -SourceDir $winStage -ZipPath (Join-Path $dist "AttendanceWindowsAgent-$Version.zip")
Write-Host "    -> dist\AttendanceWindowsAgent-$Version.zip" -ForegroundColor DarkGray

# =================================================================
# PACKAGE 3 - Ubuntu agent (source; built into a .deb on Linux)
# =================================================================

Write-Host "==> [3/3] Ubuntu agent package" -ForegroundColor Green

$linStage = Join-Path $staging "ubuntuagent\attendance-agent-$Version"
New-Item -ItemType Directory -Force -Path $linStage | Out-Null

# The whole linux-agent tree, minus any previous build output.
Copy-Item (Join-Path $repo "linux-agent\*") $linStage -Recurse -Force
Remove-Item (Join-Path $linStage "build") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $linStage "dist") -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem $linStage -Recurse -Directory -Filter "__pycache__" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

Set-Content "$linStage\INSTALL.txt" @"
ATTENDANCE UBUNTU AGENT $Version
=====================================================================

IMPORTANT: this package is SOURCE. The .deb must be built on an Ubuntu/Debian
machine, because dpkg-deb does not exist on Windows. Build it once - the package
is Architecture: all (pure Python), so the same .deb installs on every machine.

BEFORE YOU START
  1. The target machine MUST already be joined to Active Directory with
     realmd + sssd. The agent reads AD usernames through SSSD; it does not
     join the domain. Verify:
         id someuser        # must return a real uid
     Not joined? See AD-JOIN.md in this package.

  2. You need two values from whoever deployed the web app:
       - The site URL,   e.g. https://attendance.yourdomain.com
       - The INSTALL KEY

BUILD THE .deb (on any Ubuntu/Debian box or WSL)
    cd attendance-agent-$Version
    chmod +x build-deb.sh
    ./build-deb.sh
    # -> dist/attendance-agent_$Version`_all.deb

INSTALL (on each workstation)
    sudo apt install ./attendance-agent_$Version`_all.deb
    sudo nano /etc/attendance-agent/config.json
        # set "ApiBaseUrl" and "InstallKey"
    sudo systemctl restart attendance-agent
    sudo attendance-agent --check
    journalctl -u attendance-agent -f
        # then log out and back in - you should see "Session ... opened for <user>"

  Use 'apt install ./file.deb', NOT 'dpkg -i' - apt pulls in python3-dbus and
  python3-gi automatically.

ROLL OUT WITH ANSIBLE
  See README.md in this package (playbook included). Keep the install key in
  Ansible Vault.

DOCS IN THIS PACKAGE
  README.md    How it works, config reference, Ansible playbook, limitations
  AD-JOIN.md   Full realmd/sssd domain-join guide + troubleshooting
"@

Convert-ToUnixLineEndings -Path (Join-Path $staging "ubuntuagent")

# tar.gz, not zip: preserves the +x bit on build-deb.sh and keeps LF endings,
# both of which a Windows zip round-trip would mangle.
$tarPath = Join-Path $dist "AttendanceUbuntuAgent-$Version.tar.gz"
if (Test-Path $tarPath) { Remove-Item $tarPath -Force }
Push-Location (Join-Path $staging "ubuntuagent")
try {
    tar --create --gzip --file $tarPath "attendance-agent-$Version"
}
finally { Pop-Location }
Write-Host "    -> dist\AttendanceUbuntuAgent-$Version.tar.gz" -ForegroundColor DarkGray

# ---------------------------------------------------------------- top-level index

Set-Content (Join-Path $dist "README.txt") @"
ATTENDANCE SYSTEM - deployment packages $Version
=====================================================================

Three packages, deploy in this order:

  1. AttendanceWeb-$Version.zip
     -> The web app + database + AD integration. Deploy this FIRST; the agents
        have nowhere to report until it is up. Unzip on the IIS server, read
        README.txt, follow DEPLOY.md.
        Produces the INSTALL KEY the agents need.

  2. AttendanceWindowsAgent-$Version.zip
     -> The Windows agent MSI, ready to install / push via GPO / Intune.
        Read INSTALL.txt.

  3. AttendanceUbuntuAgent-$Version.tar.gz
     -> The Ubuntu agent SOURCE. Build the .deb on an Ubuntu box (one command),
        then install. Read INSTALL.txt inside.

Every package is self-contained. Hand each to whoever owns that platform.
"@

# ---------------------------------------------------------------- summary

Remove-Item $staging -Recurse -Force

Write-Host ""
Write-Host "=====================================================================" -ForegroundColor Green
Write-Host " Done. Packages in dist\ :" -ForegroundColor Green
Write-Host "=====================================================================" -ForegroundColor Green
Get-ChildItem $dist -File | Sort-Object Name | ForEach-Object {
    "{0,-42} {1,7:N1} MB" -f $_.Name, ($_.Length / 1MB)
}
Write-Host ""
