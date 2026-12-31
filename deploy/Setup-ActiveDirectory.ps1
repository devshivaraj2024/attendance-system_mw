<#
.SYNOPSIS
    Discovers this domain's AD settings, tests the bind, and writes appsettings.json.

.DESCRIPTION
    Answers "what do I put in the AD config?" by asking the domain itself rather
    than making you look values up.

    Three modes, run in this order:

      -Discover     Read-only. Prints the values it found. Changes nothing.
                    Run this first, always.

      -TestBind     Verifies the service account can actually bind and that the
                    role groups exist. Changes nothing.

      -WriteConfig  Generates appsettings.json from the discovered values.

    Group/service-account creation is NOT done here. Creating AD objects is a
    Domain Admin action with real blast radius, and it belongs in the hands of
    whoever owns your directory -- this script prints the exact commands for
    them instead (-ShowAdCommands).

.EXAMPLE
    # Step 1 - see what this domain looks like (safe, read-only)
    .\Setup-ActiveDirectory.ps1 -Discover

.EXAMPLE
    # Step 2 - get the commands to hand to your AD admin
    .\Setup-ActiveDirectory.ps1 -ShowAdCommands

.EXAMPLE
    # Step 3 - confirm the service account works
    .\Setup-ActiveDirectory.ps1 -TestBind -ServiceAccount "MOITERWORKZ\svc-attendance"

.EXAMPLE
    # Step 4 - write the config
    .\Setup-ActiveDirectory.ps1 -WriteConfig `
        -ServiceAccount "MOITERWORKZ\svc-attendance" `
        -ConnectionString "Server=.\SQLEXPRESS;Database=Attendance;Integrated Security=true;TrustServerCertificate=true" `
        -OutputPath C:\inetpub\attendance\appsettings.json
#>
[CmdletBinding(DefaultParameterSetName = "Discover")]
param(
    [Parameter(ParameterSetName = "Discover")]
    [switch]$Discover,

    [Parameter(ParameterSetName = "ShowAdCommands")]
    [switch]$ShowAdCommands,

    [Parameter(ParameterSetName = "TestBind", Mandatory = $true)]
    [switch]$TestBind,

    [Parameter(ParameterSetName = "WriteConfig", Mandatory = $true)]
    [switch]$WriteConfig,

    [Parameter(ParameterSetName = "TestBind")]
    [Parameter(ParameterSetName = "WriteConfig")]
    [string]$ServiceAccount,

    [Parameter(ParameterSetName = "WriteConfig")]
    [string]$ConnectionString,

    [Parameter(ParameterSetName = "WriteConfig")]
    [string]$OutputPath,

    [string]$AdminGroup = "Attendance-Admins",
    [string]$HrGroup = "Attendance-HR",

    # Windows or IANA time zone id. Decides which calendar day an event belongs to.
    [string]$TimeZone = "",

    [string]$Domain
)

$ErrorActionPreference = "Stop"

# ---------------------------------------------------------------- discovery

function Get-AdSettings {
    param([string]$DomainName)

    $result = [ordered]@{}

    try {
        if ($DomainName) {
            $ctx = New-Object System.DirectoryServices.ActiveDirectory.DirectoryContext("Domain", $DomainName)
            $domain = [System.DirectoryServices.ActiveDirectory.Domain]::GetDomain($ctx)
        }
        else {
            $domain = [System.DirectoryServices.ActiveDirectory.Domain]::GetCurrentDomain()
        }
    }
    catch {
        throw "Could not contact a domain. Is this machine domain-joined, and can it reach a domain controller?`n$($_.Exception.Message)"
    }

    $result.Domain = $domain.Name
    $result.Forest = $domain.Forest.Name

    # The distinguished name of the domain root is what LdapPath needs. Read it
    # from RootDSE rather than assembling it from the domain name by hand --
    # they differ whenever the NetBIOS name and DNS name diverge.
    $rootDse = [ADSI]"LDAP://$($domain.Name)/RootDSE"
    $result.DefaultNamingContext = $rootDse.defaultNamingContext[0]
    $result.LdapPath = "LDAP://$($domain.Name)/$($result.DefaultNamingContext)"

    $dcs = @()
    foreach ($dc in $domain.DomainControllers) { $dcs += $dc.Name }
    $result.DomainControllers = $dcs

    try { $result.PdcEmulator = $domain.PdcRoleOwner.Name } catch { $result.PdcEmulator = "(unavailable)" }

    # NetBIOS name -- this is what DOMAIN\user prefixes actually use, and it is
    # frequently NOT just the first label of the DNS name.
    try {
        $configNc = $rootDse.configurationNamingContext[0]
        $searcher = New-Object System.DirectoryServices.DirectorySearcher
        $searcher.SearchRoot = [ADSI]"LDAP://$($domain.Name)/CN=Partitions,$configNc"
        $searcher.Filter = "(&(objectClass=crossRef)(nCName=$($result.DefaultNamingContext)))"
        $searcher.PropertiesToLoad.Add("nETBIOSName") | Out-Null
        $found = $searcher.FindOne()
        $result.NetBiosName = if ($found) { $found.Properties["netbiosname"][0] } else { $env:USERDOMAIN }
    }
    catch {
        $result.NetBiosName = $env:USERDOMAIN
    }

    return $result
}

function Test-AdGroup {
    param([string]$LdapPath, [string]$GroupName)

    $searcher = New-Object System.DirectoryServices.DirectorySearcher
    $searcher.SearchRoot = [ADSI]$LdapPath
    $searcher.Filter = "(&(objectCategory=group)(sAMAccountName=$GroupName))"
    $searcher.PropertiesToLoad.Add("distinguishedName") | Out-Null

    $found = $searcher.FindOne()
    if ($found) { return $found.Properties["distinguishedname"][0] }
    return $null
}

# ---------------------------------------------------------------- modes

if ($Discover -or $PSCmdlet.ParameterSetName -eq "Discover") {

    Write-Host ""
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host " Active Directory discovery (read-only - nothing is being changed)" -ForegroundColor Cyan
    Write-Host "=====================================================================" -ForegroundColor Cyan

    $ad = Get-AdSettings -DomainName $Domain

    Write-Host ""
    Write-Host "  Domain (DNS)      : $($ad.Domain)"
    Write-Host "  Domain (NetBIOS)  : $($ad.NetBiosName)"
    Write-Host "  Forest            : $($ad.Forest)"
    Write-Host "  Naming context    : $($ad.DefaultNamingContext)"
    Write-Host "  Domain controllers: $($ad.DomainControllers -join ', ')"
    Write-Host "  PDC emulator      : $($ad.PdcEmulator)"

    Write-Host ""
    Write-Host "  These are the values for appsettings.json:" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "    `"Domain`":   `"$($ad.Domain)`"" -ForegroundColor Green
    Write-Host "    `"LdapPath`": `"$($ad.LdapPath)`"" -ForegroundColor Green
    Write-Host ""

    Write-Host "  Role groups:" -ForegroundColor Yellow
    foreach ($g in @($AdminGroup, $HrGroup)) {
        $dn = Test-AdGroup -LdapPath $ad.LdapPath -GroupName $g
        if ($dn) {
            Write-Host "    [FOUND]   $g" -ForegroundColor Green
            Write-Host "              $dn" -ForegroundColor DarkGray
        }
        else {
            Write-Host "    [MISSING] $g  <- must be created before anyone can sign in" -ForegroundColor Red
        }
    }

    Write-Host ""
    Write-Host "  Next: .\Setup-ActiveDirectory.ps1 -ShowAdCommands" -ForegroundColor Yellow
    Write-Host ""
    return
}

if ($ShowAdCommands) {

    $ad = Get-AdSettings -DomainName $Domain
    $netbios = $ad.NetBiosName

    Write-Host ""
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host " Commands for your AD administrator" -ForegroundColor Cyan
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "Run these on a domain controller (or any box with RSAT), as an" -ForegroundColor Yellow
    Write-Host "account that can create users and groups. This script does not run" -ForegroundColor Yellow
    Write-Host "them for you on purpose - creating AD objects is your call, not mine." -ForegroundColor Yellow
    Write-Host ""
    Write-Host "  Import-Module ActiveDirectory" -ForegroundColor White
    Write-Host ""
    Write-Host "  # 1. Read-only service account. NO admin rights needed." -ForegroundColor DarkGray
    Write-Host "  New-ADUser ``" -ForegroundColor White
    Write-Host "    -Name 'svc-attendance' ``" -ForegroundColor White
    Write-Host "    -SamAccountName 'svc-attendance' ``" -ForegroundColor White
    Write-Host "    -UserPrincipalName 'svc-attendance@$($ad.Domain)' ``" -ForegroundColor White
    Write-Host "    -AccountPassword (Read-Host -AsSecureString 'Password') ``" -ForegroundColor White
    Write-Host "    -Enabled `$true ``" -ForegroundColor White
    Write-Host "    -PasswordNeverExpires `$true ``" -ForegroundColor White
    Write-Host "    -CannotChangePassword `$true ``" -ForegroundColor White
    Write-Host "    -Description 'Attendance app - read-only LDAP bind'" -ForegroundColor White
    Write-Host ""
    Write-Host "  # PasswordNeverExpires matters: when this password expires," -ForegroundColor DarkGray
    Write-Host "  # every login in the app stops working at once." -ForegroundColor DarkGray
    Write-Host ""
    Write-Host "  # 2. Role groups." -ForegroundColor DarkGray
    Write-Host "  New-ADGroup -Name '$AdminGroup' -GroupScope Global -GroupCategory Security ``" -ForegroundColor White
    Write-Host "    -Description 'Attendance: full admin (agents, access, config)'" -ForegroundColor White
    Write-Host "  New-ADGroup -Name '$HrGroup' -GroupScope Global -GroupCategory Security ``" -ForegroundColor White
    Write-Host "    -Description 'Attendance: view and export reports'" -ForegroundColor White
    Write-Host ""
    Write-Host "  # 3. Put yourself in Admins so you can get in." -ForegroundColor DarkGray
    Write-Host "  Add-ADGroupMember -Identity '$AdminGroup' -Members '$env:USERNAME'" -ForegroundColor White
    Write-Host ""
    Write-Host "  # 4. Add your HR staff." -ForegroundColor DarkGray
    Write-Host "  Add-ADGroupMember -Identity '$HrGroup' -Members 'user1','user2'" -ForegroundColor White
    Write-Host ""
    Write-Host "Then verify:" -ForegroundColor Yellow
    Write-Host "  .\Setup-ActiveDirectory.ps1 -TestBind -ServiceAccount '$netbios\svc-attendance'" -ForegroundColor White
    Write-Host ""
    return
}

if ($TestBind) {

    if (-not $ServiceAccount) { throw "-ServiceAccount is required. Example: -ServiceAccount '$env:USERDOMAIN\svc-attendance'" }

    $ad = Get-AdSettings -DomainName $Domain

    Write-Host ""
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host " Testing the LDAP bind" -ForegroundColor Cyan
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "  Domain : $($ad.Domain)"
    Write-Host "  Account: $ServiceAccount"
    Write-Host ""

    $cred = Get-Credential -UserName $ServiceAccount -Message "Password for the attendance service account"
    $plain = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($cred.Password))

    Add-Type -AssemblyName System.DirectoryServices.AccountManagement

    $ok = $true

    try {
        # Exactly what the app does at startup: bind, then confirm both groups
        # resolve. If this passes, the app's health check will pass too.
        $ctx = New-Object System.DirectoryServices.AccountManagement.PrincipalContext(
            [System.DirectoryServices.AccountManagement.ContextType]::Domain,
            $ad.Domain, $ServiceAccount, $plain)

        $server = $ctx.ConnectedServer
        Write-Host "  [PASS] Bound to $server" -ForegroundColor Green
    }
    catch {
        Write-Host "  [FAIL] Bind failed: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host ""
        Write-Host "  Usual causes: wrong password, account locked/expired, or no route to a DC." -ForegroundColor Yellow
        return
    }

    foreach ($g in @($AdminGroup, $HrGroup)) {
        $dn = Test-AdGroup -LdapPath $ad.LdapPath -GroupName $g
        if ($dn) {
            Write-Host "  [PASS] Group '$g' exists" -ForegroundColor Green
        }
        else {
            Write-Host "  [FAIL] Group '$g' NOT FOUND - the app will start but grant nobody that role" -ForegroundColor Red
            $ok = $false
        }
    }

    # Prove a real lookup works, not just the bind. A bind can succeed while
    # searches fail if the account is scoped oddly.
    try {
        $me = [System.DirectoryServices.AccountManagement.UserPrincipal]::FindByIdentity($ctx, $env:USERNAME)
        if ($me) {
            Write-Host "  [PASS] Resolved a user through the service account ('$($me.SamAccountName)' -> $($me.DisplayName))" -ForegroundColor Green
        }
        else {
            Write-Host "  [WARN] Bind works but could not resolve '$env:USERNAME'. Check the Container setting." -ForegroundColor Yellow
        }
    }
    catch {
        Write-Host "  [WARN] User lookup threw: $($_.Exception.Message)" -ForegroundColor Yellow
    }

    Write-Host ""
    if ($ok) {
        Write-Host "  Bind is good. Next: -WriteConfig" -ForegroundColor Green
    }
    else {
        Write-Host "  Create the missing group(s) before deploying." -ForegroundColor Red
    }
    Write-Host ""
    return
}

if ($WriteConfig) {

    if (-not $ServiceAccount)   { throw "-ServiceAccount is required." }
    if (-not $ConnectionString) { throw "-ConnectionString is required." }
    if (-not $OutputPath)       { throw "-OutputPath is required, e.g. C:\inetpub\attendance\appsettings.json" }

    $ad = Get-AdSettings -DomainName $Domain

    if (-not $TimeZone) {
        $TimeZone = [System.TimeZoneInfo]::Local.Id
        Write-Host "No -TimeZone given; using this server's zone: $TimeZone" -ForegroundColor Yellow
    }

    # Generate the install key here so it is cryptographic, and so the operator
    # cannot skip it. RNGCryptoServiceProvider because Windows PowerShell 5.1
    # (what ships on Server) has no RandomNumberGenerator.Fill.
    $bytes = New-Object byte[] 32
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $installKey = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+','-').Replace('/','_')

    $config = [ordered]@{
        ConnectionStrings = [ordered]@{ AttendanceDb = $ConnectionString }
        ActiveDirectory = [ordered]@{
            Mode = "ActiveDirectory"
            Domain = $ad.Domain
            LdapPath = $ad.LdapPath
            ServiceAccountUsername = $ServiceAccount
            ServiceAccountPassword = ""
            AdminGroup = $AdminGroup
            HrGroup = $HrGroup
            Container = $null
            ConnectTimeoutSeconds = 15
            FailStartupIfUnreachable = $true
        }
        Agents = [ordered]@{
            InstallKey = $installKey
            EnrollmentEnabled = $true
            AllowReEnrollment = $true
            MaxClockSkewMinutes = 10
            MaxBackfillDays = 30
            MaxBatchSize = 500
        }
        Aggregation = [ordered]@{
            Enabled = $true
            IntervalMinutes = 10
            TimeZone = $TimeZone
            FullDayMinutes = 420
            MaxOpenIntervalMinutes = 600
            LookbackDays = 7
        }
        Logging = [ordered]@{
            LogLevel = [ordered]@{
                Default = "Information"
                "Microsoft.AspNetCore" = "Warning"
                "Microsoft.EntityFrameworkCore.Database.Command" = "Warning"
            }
        }
        AllowedHosts = "*"
    }

    $dir = Split-Path -Parent $OutputPath
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

    if (Test-Path $OutputPath) {
        $backup = "$OutputPath.bak-$(Get-Date -Format 'yyyyMMddHHmmss')"
        Copy-Item $OutputPath $backup
        Write-Host "Existing config backed up to $backup" -ForegroundColor Yellow
    }

    $config | ConvertTo-Json -Depth 6 | Set-Content -Path $OutputPath -Encoding UTF8

    Write-Host ""
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host " Wrote $OutputPath" -ForegroundColor Cyan
    Write-Host "=====================================================================" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "  Domain    : $($ad.Domain)"
    Write-Host "  LdapPath  : $($ad.LdapPath)"
    Write-Host "  Account   : $ServiceAccount"
    Write-Host "  Admin grp : $AdminGroup"
    Write-Host "  HR grp    : $HrGroup"
    Write-Host "  Time zone : $TimeZone"
    Write-Host ""
    Write-Host "  INSTALL KEY (the agents need this exact value):" -ForegroundColor Yellow
    Write-Host "    $installKey" -ForegroundColor Green
    Write-Host ""
    Write-Host "  STILL TO DO:" -ForegroundColor Red
    Write-Host "    ServiceAccountPassword is intentionally EMPTY." -ForegroundColor Red
    Write-Host "    Set it on the IIS app pool instead of leaving it in this file:" -ForegroundColor Red
    Write-Host ""
    Write-Host "    C:\Windows\System32\inetsrv\appcmd.exe set config ``" -ForegroundColor White
    Write-Host "      -section:system.applicationHost/applicationPools ``" -ForegroundColor White
    Write-Host "      `"/+[name='AttendanceAppPool'].environmentVariables.[name='ActiveDirectory__ServiceAccountPassword',value='<password>']`" ``" -ForegroundColor White
    Write-Host "      /commit:apphost" -ForegroundColor White
    Write-Host ""
    Write-Host "    (Or put it in the file above if you accept the risk.)" -ForegroundColor DarkGray
    Write-Host ""
    return
}
