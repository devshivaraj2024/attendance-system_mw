<#
.SYNOPSIS
    Assembles ONE production bundle containing all four components + guides.

.DESCRIPTION
    Produces dist\AttendanceSystem-<ver>.zip with this layout:

      START-HERE.md          master deploy runbook
      1-WebApp\               published app + DB script + AD tools + guides
      2-WindowsAgent\         the MSI + install notes
      3-LinuxAgent\           the Ubuntu agent source tarball + notes
      source\                 full source code (reference / rebuild)

    Ships the BLANK config template only (appsettings.example.json) -- no
    secrets. You create appsettings.json on each server. The same binaries run
    as test or production; only the config differs.

    Does NOT stop the locally-running dev server -- it publishes to a staging
    folder, so your test instance keeps running.

.EXAMPLE
    .\Bundle-Production.ps1
    .\Bundle-Production.ps1 -Version 1.0.1
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.1"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:PATH += ";$env:USERPROFILE\.dotnet\tools"

$dist = Join-Path $repo "dist"
$root = Join-Path $dist "_bundle\AttendanceSystem-$Version"

Write-Host "`n=== Building production bundle $Version ===" -ForegroundColor Cyan

if (Test-Path (Join-Path $dist "_bundle")) { Remove-Item (Join-Path $dist "_bundle") -Recurse -Force }
New-Item -ItemType Directory -Force -Path $root | Out-Null

function LF([string]$Path) {
    Get-ChildItem $Path -Recurse -File | Where-Object {
        $_.Extension -in '.sh','.py','.json','.md','.service','.conf','' -or
        $_.Name -in 'control','postinst','prerm','postrm','conffiles'
    } | ForEach-Object {
        $b = [IO.File]::ReadAllBytes($_.FullName)
        if ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF) { $b = $b[3..($b.Length-1)] }
        $t = ([Text.Encoding]::UTF8.GetString($b)) -replace "`r`n","`n" -replace "`r","`n"
        [IO.File]::WriteAllText($_.FullName, $t, (New-Object Text.UTF8Encoding($false)))
    }
}

# ---------------------------------------------------------------- 1. Web app
Write-Host "==> 1-WebApp (publish, clean of secrets)..." -ForegroundColor Green
$webApp = Join-Path $root "1-WebApp"
$appDir = Join-Path $webApp "app"
New-Item -ItemType Directory -Force -Path "$webApp\tools" | Out-Null

# Publish to staging (does not touch the running publish\ folder).
dotnet publish (Join-Path $repo "src\Attendance.Web\Attendance.Web.csproj") -c Release -o $appDir --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw "web publish failed" }

# Strip any real/placeholder config so ONLY the template ships. No secrets.
Remove-Item "$appDir\appsettings.json" -ErrorAction SilentlyContinue
Remove-Item "$appDir\appsettings.Development.json" -ErrorAction SilentlyContinue

# Idempotent schema script (offline generation; no DB needed).
# Note: dotnet ef does NOT accept --nologo.
dotnet ef migrations script --idempotent `
    --project (Join-Path $repo "src\Attendance.Data") `
    --startup-project (Join-Path $repo "src\Attendance.Data") `
    -o "$appDir\database-schema.sql"
if (-not (Test-Path "$appDir\database-schema.sql")) { throw "schema script generation failed" }

# IIS web.config (the publish produces one; ensure it exists).
if (-not (Test-Path "$appDir\web.config")) {
    Copy-Item (Join-Path $repo "Deploy\web.config") "$appDir\web.config" -ErrorAction SilentlyContinue
}

Copy-Item (Join-Path $repo "deploy\Setup-ActiveDirectory.ps1") "$webApp\tools\" -ErrorAction SilentlyContinue
Copy-Item (Join-Path $repo "deploy\seed-organization.ps1")     "$webApp\tools\" -ErrorAction SilentlyContinue
Copy-Item (Join-Path $repo "HOST-IN-IIS-GUI.md") "$webApp\" -ErrorAction SilentlyContinue
Copy-Item (Join-Path $repo "DEPLOY.md")          "$webApp\" -ErrorAction SilentlyContinue

# ---------------------------------------------------------------- 2. Windows agent
Write-Host "==> 2-WindowsAgent (MSI)..." -ForegroundColor Green
$winDir = Join-Path $root "2-WindowsAgent"
New-Item -ItemType Directory -Force -Path $winDir | Out-Null
Copy-Item (Join-Path $repo "installers\WindowsAgent.Msi\out\AttendanceAgent.msi") $winDir
Set-Content "$winDir\INSTALL.txt" @"
WINDOWS AGENT $Version

Test on ONE machine first (elevated cmd/PowerShell):
  msiexec /i AttendanceAgent.msi /qb APIBASEURL="https://<your-site>" INSTALLKEY="<install key>"
Confirm:
  Get-Service AttendanceAgent
  Get-EventLog -LogName Application -Source AttendanceAgent -Newest 20
Then check Admin -> Agents in the web app for this machine.

Roll out: GPO (needs an .mst transform for APIBASEURL/INSTALLKEY) or Intune/SCCM
(properties on the msiexec command line). Self-contained - no .NET runtime needed.

Uninstall:  msiexec /x AttendanceAgent.msi /qb
"@

# ---------------------------------------------------------------- 3. Linux agent
Write-Host "==> 3-LinuxAgent (source tarball)..." -ForegroundColor Green
$linDir = Join-Path $root "3-LinuxAgent"
$linSrc = Join-Path $dist "_bundle\lin\attendance-agent-$Version"
New-Item -ItemType Directory -Force -Path $linDir, $linSrc | Out-Null

Copy-Item (Join-Path $repo "linux-agent\*") $linSrc -Recurse -Force
Remove-Item (Join-Path $linSrc "build"),(Join-Path $linSrc "dist") -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem $linSrc -Recurse -Directory -Filter "__pycache__" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
LF (Join-Path $dist "_bundle\lin")

# tar.gz preserves LF + the +x bit; that's what you scp to the Ubuntu box.
Push-Location (Join-Path $dist "_bundle\lin")
tar --create --gzip --file (Join-Path $linDir "attendance-agent-$Version.tar.gz") "attendance-agent-$Version"
Pop-Location
Copy-Item (Join-Path $repo "linux-agent\AD-JOIN.md") $linDir -ErrorAction SilentlyContinue
Set-Content "$linDir\INSTALL.txt" @"
UBUNTU AGENT $Version  (SOURCE - build the .deb on Ubuntu; dpkg-deb is not on Windows)

Prereq: the machine must be AD-joined (realm/sssd). Verify: id someaduser
See AD-JOIN.md if not joined.

Build the .deb (on any Ubuntu box):
  tar xzf attendance-agent-$Version.tar.gz
  cd attendance-agent-$Version && chmod +x build-deb.sh && ./build-deb.sh

Install (each workstation):
  sudo apt install ./dist/attendance-agent_${Version}_all.deb
  sudo nano /etc/attendance-agent/config.json    # set ApiBaseUrl + InstallKey
  sudo systemctl restart attendance-agent
  sudo attendance-agent --check
Only AD users are tracked; local accounts are ignored.
"@

# ---------------------------------------------------------------- source/
Write-Host "==> source (full tree, minus build output)..." -ForegroundColor Green
$srcDir = Join-Path $root "source"
New-Item -ItemType Directory -Force -Path $srcDir | Out-Null
# robocopy: exclude build/scratch dirs. /XD = exclude dirs, /NFL /NDL /NJH /NJS quiet.
$exclude = @('bin','obj','publish','dist','.vs','.git','__pycache__','.dotnet','_bundle')
$xd = $exclude | ForEach-Object { $_ }
robocopy $repo $srcDir /E /XD $xd /XF "*.user" /NFL /NDL /NJH /NJS /NP | Out-Null
# robocopy exit codes 0-7 are success.
if ($LASTEXITCODE -ge 8) { throw "source copy (robocopy) failed with $LASTEXITCODE" }

# ---------------------------------------------------------------- top-level
Copy-Item (Join-Path $repo "START-HERE.md") $root

# ---------------------------------------------------------------- zip
Write-Host "==> zipping..." -ForegroundColor Green
$zip = Join-Path $dist "AttendanceSystem-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $root -DestinationPath $zip -CompressionLevel Optimal

Remove-Item (Join-Path $dist "_bundle") -Recurse -Force

$mb = [math]::Round((Get-Item $zip).Length/1MB,1)
Write-Host "`n=== Bundle ready: dist\AttendanceSystem-$Version.zip ($mb MB) ===" -ForegroundColor Green
