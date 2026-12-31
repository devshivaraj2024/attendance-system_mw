<#
.SYNOPSIS
    Publishes the attendance web app for IIS deployment.

.DESCRIPTION
    Produces a self-contained publish folder plus an idempotent SQL migration
    script, ready to copy to an IIS server.

    Deliberately does NOT copy appsettings.json into the publish output: that
    file is per-organisation and must never travel between deployments. The
    template is included instead, and the deployment step fills it in.

.EXAMPLE
    .\publish-web.ps1
    .\publish-web.ps1 -OutputPath D:\deploy\attendance -Runtime win-x64
#>
[CmdletBinding()]
param(
    [string]$OutputPath = "",
    [string]$Configuration = "Release",

    # Framework-dependent by default: an IIS box with the ASP.NET Core Hosting
    # Bundle already has the runtime, and a shared runtime is patched centrally
    # by Windows Update rather than needing a redeploy per CVE.
    [ValidateSet("framework-dependent", "win-x64", "win-x86")]
    [string]$Runtime = "framework-dependent",

    [switch]$SkipMigrationScript
)

$ErrorActionPreference = "Stop"

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Resolve-Path (Join-Path $here "..")
$webProj = Join-Path $repo "src\Attendance.Web\Attendance.Web.csproj"
$dataProj = Join-Path $repo "src\Attendance.Data\Attendance.Data.csproj"

if (-not $OutputPath) { $OutputPath = Join-Path $repo "publish" }

Write-Host "==> Publishing the web app ($Configuration, $Runtime)..." -ForegroundColor Cyan

if (Test-Path $OutputPath) { Remove-Item $OutputPath -Recurse -Force }

$publishArgs = @($webProj, "-c", $Configuration, "-o", $OutputPath)

if ($Runtime -ne "framework-dependent") {
    $publishArgs += @("-r", $Runtime, "--self-contained", "true")
}

dotnet publish @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

Write-Host "==> Installing the IIS web.config..." -ForegroundColor Cyan

# Overwrites the one dotnet publish generated, which lacks the environment
# variables and security headers a real deployment needs.
Copy-Item (Join-Path $here "web.config") (Join-Path $OutputPath "web.config") -Force

Write-Host "==> Removing per-organisation config from the publish output..." -ForegroundColor Cyan

# appsettings.json in the output would carry the previous org's domain and
# connection string onto the next server. The template is what ships.
foreach ($f in @("appsettings.json", "appsettings.Development.json")) {
    $p = Join-Path $OutputPath $f
    if (Test-Path $p) {
        Remove-Item $p -Force
        Write-Host "    removed $f (fill in appsettings.example.json on the target)" -ForegroundColor DarkGray
    }
}

if (-not $SkipMigrationScript) {
    Write-Host "==> Generating the idempotent SQL migration script..." -ForegroundColor Cyan

    $sqlPath = Join-Path $OutputPath "database-schema.sql"

    # --idempotent means the script checks each migration before applying it, so
    # a DBA can run it against a fresh OR an existing database and it is safe to
    # re-run. Some orgs will not permit `dotnet ef database update` against
    # production; this gives them a script to review instead.
    dotnet ef migrations script `
        --project $dataProj `
        --startup-project $dataProj `
        --idempotent `
        --output $sqlPath

    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Could not generate the migration script. Install the EF tool with: dotnet tool restore"
    }
    else {
        Write-Host "    wrote $sqlPath" -ForegroundColor DarkGray
    }
}

$size = [math]::Round((Get-ChildItem $OutputPath -Recurse -File | Measure-Object Length -Sum).Sum / 1MB, 1)

Write-Host ""
Write-Host "==> Published to $OutputPath ($size MB)" -ForegroundColor Green
Write-Host ""
Write-Host "Next steps on the IIS server:" -ForegroundColor Yellow
Write-Host "  1. Copy this folder to e.g. C:\inetpub\attendance"
Write-Host "  2. Copy appsettings.example.json to appsettings.json and fill in:"
Write-Host "       ConnectionStrings:AttendanceDb"
Write-Host "       ActiveDirectory:Domain / :LdapPath / :ServiceAccountUsername / :ServiceAccountPassword"
Write-Host "       ActiveDirectory:AdminGroup / :HrGroup"
Write-Host "       Agents:InstallKey        (generate one - see the README)"
Write-Host "  3. Apply the schema:  dotnet ef database update   (or run database-schema.sql)"
Write-Host "  4. Create the IIS site + app pool (No Managed Code, identity = AD service account)"
Write-Host "  5. Browse to https://<host>/health - both checks must report Healthy"
Write-Host ""
Write-Host "Full instructions: README.md" -ForegroundColor Yellow
