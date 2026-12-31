using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Options;
using Attendance.Web.Security;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using QuestPDF.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Windows Event Log is where an IIS operator actually looks when a site will
// not start; console logging is invisible under the ASP.NET Core Module.
builder.Logging.AddEventLog(settings => settings.SourceName = "AttendanceWeb");

// QuestPDF Community licence: free for organisations under $1M USD annual
// revenue. Larger deployments must buy a licence — see the README.
QuestPDF.Settings.License = LicenseType.Community;

// ---------------------------------------------------------------------------
// Options — everything deployment-specific is bound and validated here, so a
// misconfigured appsettings.json fails at startup rather than at 3pm on Friday.
// ---------------------------------------------------------------------------

builder.Services.AddOptions<ActiveDirectoryOptions>()
    .Bind(builder.Configuration.GetSection(ActiveDirectoryOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection(AgentOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<AggregationOptions>()
    .Bind(builder.Configuration.GetSection(AggregationOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// ---------------------------------------------------------------------------
// Database
// ---------------------------------------------------------------------------

var connectionString = builder.Configuration.GetConnectionString("AttendanceDb")
    ?? throw new InvalidOperationException(
        "ConnectionStrings:AttendanceDb is not configured. Copy appsettings.example.json to " +
        "appsettings.json and point it at this organisation's database.");

builder.Services.AddDbContext<AttendanceDbContext>(opt =>
{
    opt.UseSqlServer(connectionString, sql =>
    {
        sql.MigrationsAssembly(typeof(AttendanceDbContext).Assembly.FullName);

        // Agents post from workstations over VPN and flaky links; a transient
        // network blip should retry rather than surface as a lost event.
        sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null);
        sql.CommandTimeout(60);
    });
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMemoryCache();

// ---------------------------------------------------------------------------
// Data Protection — the antiforgery tokens and the auth cookie are encrypted
// with these keys. Under IIS the app pool identity usually CANNOT write to the
// default key location (the LocalSystem / ApplicationPoolIdentity systemprofile
// AppData path), which makes the first form render throw and every page 500
// while the form-less /health endpoint still works. Persist the keys to a
// folder we control instead. Path is configurable via DataProtection:KeysPath;
// defaults to a "keys" folder under the app content root. Grant the app pool
// (or IIS_IUSRS) Modify on that folder. SetApplicationName keeps keys stable
// across restarts and app-pool recycles.
// ---------------------------------------------------------------------------
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(keysPath))
    keysPath = Path.Combine(builder.Environment.ContentRootPath, "keys");

var dataProtection = builder.Services.AddDataProtection().SetApplicationName("AttendanceWeb");
try
{
    Directory.CreateDirectory(keysPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}
catch (Exception ex)
{
    // Don't crash the host if the folder can't be used; surface it in the logs
    // and fall back to the framework default so at least startup diagnostics run.
    Console.Error.WriteLine($"WARNING: Data Protection key path '{keysPath}' is not usable ({ex.Message}). " +
        "Antiforgery/login will fail until the app pool can write to a key folder.");
}

// ---------------------------------------------------------------------------
// Directory
// ---------------------------------------------------------------------------

var adSection = builder.Configuration.GetSection(ActiveDirectoryOptions.SectionName);
var directoryMode = adSection.GetValue<DirectoryMode>("Mode");

if (directoryMode == DirectoryMode.Development)
{
    // A stub directory in production would authenticate anyone who types "dev".
    // Refuse to start rather than trust an operator to have noticed.
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "ActiveDirectory:Mode is 'Development', which bypasses real authentication, but the host " +
            $"environment is '{builder.Environment.EnvironmentName}'. Set Mode to 'ActiveDirectory' for any " +
            "non-development deployment.");
    }

    builder.Services.AddScoped<IDirectoryService, DevelopmentDirectoryService>();
}
else
{
    builder.Services.AddScoped<IDirectoryService, ActiveDirectoryService>();
}

builder.Services.AddScoped<RoleResolver>();
builder.Services.AddScoped<ApiKeyService>();
builder.Services.AddScoped<AttendanceAggregator>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<ExcelExporter>();
builder.Services.AddScoped<PdfExporter>();

builder.Services.AddSingleton<DirectoryUserSync>();
builder.Services.AddHostedService<DirectoryUserSyncService>();
builder.Services.AddHostedService<AggregationHostedService>();

// Registered last so options validation and DI wiring errors surface before the
// AD probe does — a config typo should read as a config error, not "AD is down".
builder.Services.AddHostedService<DirectoryStartupCheck>();

// ---------------------------------------------------------------------------
// AuthN / AuthZ
// ---------------------------------------------------------------------------

// HTTPS is the default and the correct choice: this app authenticates with AD
// passwords, which must not cross the network in cleartext. Setting
// RequireHttps=false in config enables a plain-HTTP mode for an initial
// bring-up on a trusted LAN -- it disables the HTTPS redirect/HSTS and relaxes
// the Secure cookie so login works over HTTP. It is logged loudly at startup.
var requireHttps = builder.Configuration.GetValue("RequireHttps", true);

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/Denied";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Cookie.Name = "Attendance.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;

        // Always over HTTPS: the auth cookie is the whole security boundary for
        // HR data. In HTTP mode it must be SameAsRequest, or the cookie is never
        // sent back over HTTP and login silently never persists.
        options.Cookie.SecurePolicy = requireHttps
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
    })
    .AddScheme<AgentApiKeyOptions, AgentApiKeyAuthenticationHandler>(
        AgentApiKeyOptions.SchemeName, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", p => p.RequireRole(RoleNames.Admin));
    options.AddPolicy("HrOrAdmin", p => p.RequireRole(RoleNames.HR, RoleNames.Admin));

    // Cookie auth by default; the ingestion controllers opt into the agent
    // scheme explicitly. An unauthenticated hit on an MVC page gets the login
    // redirect, which is what a browser wants.
    options.FallbackPolicy = null;
});

builder.Services.AddControllersWithViews(options =>
{
    // CSRF protection on by default for every POST, rather than remembering to
    // decorate each action.
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
})
.AddJsonOptions(json =>
{
    json.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    json.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
});

// ---------------------------------------------------------------------------
// Health
// ---------------------------------------------------------------------------

builder.Services.AddHealthChecks()
    .AddCheck<DirectoryHealthCheck>("active-directory", tags: ["ready"])
    .AddDbContextCheck<AttendanceDbContext>("database", tags: ["ready"]);

// IIS in front of Kestrel: without this the remote IP in the agent-rejection
// logs is always the proxy, not the workstation.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

var app = builder.Build();

app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseStatusCodePagesWithReExecute("/Home/StatusCode/{0}");

    // HSTS tells browsers "only ever use HTTPS for this host" and is remembered
    // for months. Sending it in HTTP mode would lock clients out of the very
    // HTTP site they are meant to use, so it is gated on the same switch.
    if (requireHttps)
        app.UseHsts();
}

if (requireHttps)
{
    app.UseHttpsRedirection();
}
else
{
    app.Logger.LogWarning(
        "RequireHttps is FALSE. The site is serving plain HTTP: Active Directory passwords and the " +
        "session cookie cross the network in cleartext. Use this only for initial bring-up on a trusted " +
        "LAN, and switch to HTTPS before real use.");
}

app.UseStaticFiles();

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json";

        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                error = e.Value.Exception?.Message
            })
        };

        await context.Response.WriteAsJsonAsync(payload);
    }
}).AllowAnonymous();

// Liveness only — no dependency probing, so IIS/load balancers can tell "the
// process is up" apart from "AD is reachable".
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" })).AllowAnonymous();

app.Run();
