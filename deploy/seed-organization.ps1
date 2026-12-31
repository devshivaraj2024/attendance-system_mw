<#
.SYNOPSIS
    One-time setup for a new organisation's deployment.

.DESCRIPTION
    Generates an install key, optionally seeds an initial Admin override, and
    prints the values to paste into appsettings.json.

    Run this AFTER `dotnet ef database update` has created the schema.

    The Admin override exists to solve the chicken-and-egg problem: roles come
    from AD group membership, so if the Attendance-Admins group does not exist
    yet (or you are not in it), nobody can reach the admin panel to fix that.
    Seeding one override breaks the deadlock. Remove it once the AD group is in
    place.

.EXAMPLE
    .\seed-organization.ps1 -ConnectionString "Server=.\SQLEXPRESS;Database=Attendance_Contoso;Integrated Security=true;TrustServerCertificate=true" -InitialAdmin jdoe

.EXAMPLE
    .\seed-organization.ps1 -GenerateKeyOnly
#>
[CmdletBinding()]
param(
    [string]$ConnectionString,

    # sAMAccountName of the person who should hold Admin before the AD group exists.
    [string]$InitialAdmin,

    [switch]$GenerateKeyOnly
)

$ErrorActionPreference = "Stop"

function New-InstallKey {
    # 32 bytes of CSPRNG, base64url. Matches the format the server issues and is
    # far beyond guessing. Do NOT substitute Get-Random: it is not cryptographic.
    #
    # RNGCryptoServiceProvider rather than RandomNumberGenerator.Fill, because
    # Windows PowerShell 5.1 runs on .NET Framework where Fill does not exist --
    # and 5.1 is what ships on Windows Server.
    $bytes = New-Object byte[] 32
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    try {
        $rng.GetBytes($bytes)
    }
    finally {
        $rng.Dispose()
    }
    return [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$installKey = New-InstallKey

Write-Host ""
Write-Host "=====================================================================" -ForegroundColor Cyan
Write-Host " Install key for this organisation" -ForegroundColor Cyan
Write-Host "=====================================================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "  $installKey" -ForegroundColor Green
Write-Host ""
Write-Host "Paste into appsettings.json:" -ForegroundColor Yellow
Write-Host "  `"Agents`": { `"InstallKey`": `"$installKey`" }"
Write-Host ""
Write-Host "Give the SAME value to the agents:" -ForegroundColor Yellow
Write-Host "  Windows:  msiexec /i AttendanceAgent.msi /qn APIBASEURL=`"https://...`" INSTALLKEY=`"$installKey`""
Write-Host "  Linux:    InstallKey in /etc/attendance-agent/config.json"
Write-Host ""
Write-Host "Rotate it after the rollout: already-enrolled agents hold their own" -ForegroundColor DarkGray
Write-Host "per-machine keys and are unaffected." -ForegroundColor DarkGray
Write-Host ""

if ($GenerateKeyOnly) { return }

if (-not $ConnectionString) {
    Write-Warning "No -ConnectionString supplied, so nothing was seeded to the database. Re-run with -ConnectionString to seed an initial Admin."
    return
}

Write-Host "==> Connecting to the database..." -ForegroundColor Cyan

Add-Type -AssemblyName System.Data

$conn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
try {
    $conn.Open()
}
catch {
    throw "Could not connect: $($_.Exception.Message)`nHas 'dotnet ef database update' been run against this database?"
}

try {
    # Fail clearly rather than throwing a raw SQL error at the operator.
    $check = $conn.CreateCommand()
    $check.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name IN ('AppUsers','AppRoles','AggregationState')"
    if ([int]$check.ExecuteScalar() -lt 3) {
        throw "This database is missing the schema. Run 'dotnet ef database update' (or database-schema.sql) first."
    }

    $roles = $conn.CreateCommand()
    $roles.CommandText = "SELECT COUNT(*) FROM AppRoles"
    Write-Host "    roles seeded by migration: $($roles.ExecuteScalar())" -ForegroundColor DarkGray

    $agg = $conn.CreateCommand()
    $agg.CommandText = "SELECT COUNT(*) FROM AggregationState"
    Write-Host "    aggregation state row:     $($agg.ExecuteScalar())" -ForegroundColor DarkGray

    if ($InitialAdmin) {
        $username = $InitialAdmin.Trim().ToLowerInvariant()

        # Strip DOMAIN\ or @domain to match the server's normalisation, or the
        # override silently never matches the signed-in user.
        if ($username.Contains('\')) { $username = $username.Split('\')[-1] }
        if ($username.Contains('@')) { $username = $username.Split('@')[0] }

        $cmd = $conn.CreateCommand()
        $cmd.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM AppUsers WHERE Username = @u AND RoleName = 'Admin')
    INSERT INTO AppUsers (Username, RoleName, Enabled, Note, CreatedUtc, CreatedBy)
    VALUES (@u, 'Admin', 1, 'Seeded during initial deployment. Remove once the AD Admin group is in place.', SYSUTCDATETIME(), 'seed-organization.ps1');
SELECT COUNT(*) FROM AppUsers WHERE Username = @u AND RoleName = 'Admin';
"@
        $p = $cmd.CreateParameter(); $p.ParameterName = "@u"; $p.Value = $username
        $cmd.Parameters.Add($p) | Out-Null

        $count = $cmd.ExecuteScalar()

        Write-Host ""
        Write-Host "==> Seeded '$username' with the Admin role." -ForegroundColor Green
        Write-Host "    That account can now sign in and reach Admin even before the AD group exists." -ForegroundColor DarkGray
        Write-Host "    Remove the override from Admin -> Access once '$($env:USERDOMAIN)\Attendance-Admins' is populated." -ForegroundColor DarkGray
    }
    else {
        Write-Host ""
        Write-Warning "No -InitialAdmin supplied. If nobody is in the AdminGroup yet, nobody will be able to reach the admin panel."
    }
}
finally {
    $conn.Close()
}

Write-Host ""
Write-Host "Done." -ForegroundColor Green
