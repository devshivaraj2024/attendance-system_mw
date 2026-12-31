using Attendance.WindowsAgent;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = Host.CreateApplicationBuilder(args);

// The service's working directory is set by the SCM (often System32), so config
// must be located relative to the executable, not the CWD.
var exeDir = AppContext.BaseDirectory;
builder.Configuration
    .SetBasePath(exeDir)
    .AddJsonFile(Path.Combine(exeDir, "agent.config.json"), optional: false, reloadOnChange: true)
    // Registry last-but-one so the MSI's per-machine values beat the shipped
    // defaults; environment last so a support engineer can override anything
    // temporarily without editing files.
    .AddInMemoryCollection(RegistryConfiguration.Read())
    .AddEnvironmentVariables("ATTENDANCE_AGENT_");

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "AttendanceAgent";
});

// The event log is the only place a service's output is visible on a
// workstation, and it is where a helpdesk engineer will look.
builder.Logging.AddEventLog(settings =>
{
    settings.SourceName = "AttendanceAgent";
    settings.LogName = "Application";
});

builder.Services.AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection(AgentOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton<SessionChangeQueue>();
builder.Services.AddSingleton<EventQueue>();
builder.Services.AddSingleton<AgentStateStore>();

// AddWindowsService registers the stock WindowsServiceLifetime, which does not
// ask the SCM for session-change notifications. Replace it with the subclass
// that sets CanHandleSessionChangeEvent, or no lock/unlock is ever delivered.
//
// Only under the SCM: WindowsServiceLifetime derives from ServiceBase and needs
// a real service host. Installing it in a console run would hang the process,
// and running the agent interactively is the first thing anyone does to
// diagnose a machine that is not checking in.
if (WindowsServiceHelpers.IsWindowsService())
{
    builder.Services.Replace(ServiceDescriptor.Singleton<IHostLifetime, SessionAwareServiceLifetime>());
}
else
{
    Console.WriteLine(
        "Running interactively. Enrolment, queue flushing and heartbeats work, but Windows only\n" +
        "delivers session change notifications to a registered service, so no logon/lock/unlock\n" +
        "events will be captured in this mode. Install the MSI to capture attendance.\n");
}

builder.Services.AddHttpClient<AttendanceApiClient>((sp, client) =>
{
    var opt = sp.GetRequiredService<IOptions<AgentOptions>>().Value;

    var baseUrl = opt.ApiBaseUrl.TrimEnd('/') + "/";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(opt.HttpTimeoutSeconds);
    client.DefaultRequestHeaders.UserAgent.ParseAdd($"AttendanceAgent/{AgentVersion.Current} (Windows)");
})
.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    // Workstations trust the corporate CA through the machine store, so the
    // default validation is correct. It is deliberately not relaxed: the API key
    // travels in this request and must not be exposed to interception.
    AutomaticDecompression = System.Net.DecompressionMethods.All
});

builder.Services.AddHostedService<AgentWorker>();

var host = builder.Build();
await host.RunAsync();
