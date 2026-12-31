using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Attendance.WindowsAgent;

public class AgentState
{
    /// <summary>Per-machine key issued at enrolment. Never leaves this machine.</summary>
    public string? ApiKey { get; set; }

    public string? KeyId { get; set; }
    public int? AgentId { get; set; }
    public DateTimeOffset? EnrolledAt { get; set; }
}

/// <summary>
/// Raised when the state file exists but cannot be read. Distinct from "no
/// state file", because the correct response is the opposite in each case.
/// </summary>
public class AgentStateUnavailableException(string message, Exception inner)
    : Exception(message, inner);

/// <summary>
/// Persists the issued API key under %ProgramData%, outside the install
/// directory so an MSI upgrade or repair does not wipe it and force a re-enrol.
/// </summary>
public class AgentStateStore
{
    private readonly string _path;
    private readonly ILogger<AgentStateStore> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AgentStateStore(IOptions<AgentOptions> options, ILogger<AgentStateStore> logger)
    {
        var dir = options.Value.ResolveDataDirectory();
        Directory.CreateDirectory(dir);

        _path = System.IO.Path.Combine(dir, "state.json");
        _logger = logger;
    }

    /// <summary>
    /// Returns empty state only when this machine genuinely has no key yet.
    ///
    /// An unreadable file must NOT be reported as "not enrolled": the caller
    /// would respond by enrolling again, saving again, failing to read again,
    /// and looping — rotating this machine's key against the server on every
    /// pass. Permission problems therefore throw rather than silently reset.
    /// </summary>
    public async Task<AgentState> LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!File.Exists(_path))
                return new AgentState();

            var json = await File.ReadAllTextAsync(_path, ct);
            return JsonSerializer.Deserialize<AgentState>(json) ?? new AgentState();
        }
        catch (JsonException ex)
        {
            // Corrupt content is genuinely unrecoverable, and re-enrolling IS the
            // right fix. Remove the file so the retry does not read it again.
            _logger.LogError(ex, "Agent state at {Path} is corrupt; discarding it and re-enrolling.", _path);
            TryDelete();
            return new AgentState();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Re-enrolling cannot fix a permission or locking problem, and trying
            // would spin. Surface it and let the caller back off.
            throw new AgentStateUnavailableException(
                $"Agent state at '{_path}' exists but could not be read ({ex.GetType().Name}: {ex.Message}). " +
                "The agent will not re-enrol, to avoid rotating this machine's key in a loop. " +
                "Check that the service account can read this file.", ex);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(AgentState state, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_path, json, ct);

            RestrictAccess(_path);
            _logger.LogInformation("Agent state saved to {Path}.", _path);
        }
        finally
        {
            _lock.Release();
        }
    }

    private void TryDelete()
    {
        try { File.Delete(_path); } catch { /* best effort */ }
    }

    /// <summary>
    /// The file holds a live credential, so inherited ACLs are stripped and only
    /// SYSTEM, Administrators and the identity actually running the agent are
    /// granted access. Otherwise an interactive user on the workstation could
    /// read the key and forge attendance events for anyone.
    ///
    /// The current identity must be included or the agent locks itself out of
    /// its own state: under the MSI that identity is LocalSystem (already in the
    /// list and therefore a no-op), but a hand-run or a service reconfigured to
    /// a domain account would otherwise be unable to read what it just wrote.
    /// </summary>
    private void RestrictAccess(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();

            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                security.RemoveAccessRule(rule);

            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));

            var current = WindowsIdentity.GetCurrent().User;
            if (current is not null && current != system)
                security.AddAccessRule(new FileSystemAccessRule(current, FileSystemRights.FullControl, AccessControlType.Allow));

            security.SetOwner(current ?? system);
            info.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            // Not fatal: an unhardened file still works, it is just readable by
            // more accounts than it should be. Say so plainly.
            _logger.LogWarning(ex,
                "Could not restrict permissions on {Path}. The API key may be readable by local users on this machine.",
                path);
        }
    }
}
