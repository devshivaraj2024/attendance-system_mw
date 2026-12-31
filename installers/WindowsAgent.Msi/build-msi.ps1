<#
.SYNOPSIS
    Publishes the Windows agent and packages it as an MSI.

.DESCRIPTION
    Produces installers\WindowsAgent.Msi\out\AttendanceAgent.msi, a
    self-contained, per-machine installer suitable for GPO / Intune / SCCM.

    Requires the WiX v5 CLI:
        dotnet tool install --global wix --version 5.0.2

    Note on WiX versions: v6 and v7 require accepting the Open Source
    Maintenance Fee EULA (a paid licence for commercial use). v5 is the last
    freely licensed release (MS-RL) and is what this script targets.

.EXAMPLE
    .\build-msi.ps1
    .\build-msi.ps1 -Version 1.2.0
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Resolve-Path (Join-Path $here "..\..")
$agentProj = Join-Path $repo "src\Attendance.WindowsAgent\Attendance.WindowsAgent.csproj"
$publishDir = Join-Path $here "obj\publish"
$outDir = Join-Path $here "out"

if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw "The WiX CLI was not found. Install it with: dotnet tool install --global wix --version 5.0.2"
}

Write-Host "==> Publishing the agent ($Configuration, win-x64, self-contained)..." -ForegroundColor Cyan

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# Self-contained: a workstation cannot be assumed to have a .NET runtime, and a
# GPO push must not depend on one being installed first.
dotnet publish $agentProj `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:Version=$Version `
    -p:AssemblyVersion="$Version.0" `
    -p:FileVersion="$Version.0" `
    -o $publishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

$exe = Join-Path $publishDir "AttendanceAgent.exe"
if (-not (Test-Path $exe)) { throw "Expected $exe after publish, but it is not there." }

Write-Host "    published: $([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB" -ForegroundColor DarkGray

Write-Host "==> Building the MSI..." -ForegroundColor Cyan

$msi = Join-Path $outDir "AttendanceAgent.msi"

# -arch x64 matters: the default is x86, which would install to the 32-bit
# Program Files and write the 32-bit registry view the agent does not read.
& wix build `
    (Join-Path $here "Package.wxs") `
    -arch x64 `
    -d "AgentBinDir=$publishDir" `
    -ext WixToolset.Util.wixext `
    -o $msi

if ($LASTEXITCODE -ne 0) { throw "wix build failed with exit code $LASTEXITCODE." }

$size = [math]::Round((Get-Item $msi).Length / 1MB, 1)

Write-Host ""
Write-Host "==> Built $msi ($size MB)" -ForegroundColor Green
Write-Host ""
Write-Host "Install on a single machine to test:" -ForegroundColor Yellow
Write-Host '  msiexec /i AttendanceAgent.msi /qn APIBASEURL="https://attendance.corp.example.com" INSTALLKEY="<install key>"'
Write-Host ""
Write-Host "Then confirm it is running:" -ForegroundColor Yellow
Write-Host '  Get-Service AttendanceAgent'
Write-Host '  Get-EventLog -LogName Application -Source AttendanceAgent -Newest 20'
Write-Host ""
Write-Host "For GPO, see the README: build an .mst transform setting APIBASEURL and INSTALLKEY." -ForegroundColor Yellow
