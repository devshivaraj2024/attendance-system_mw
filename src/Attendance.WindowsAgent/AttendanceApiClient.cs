using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Attendance.WindowsAgent;

public class EnrollResponse
{
    [JsonPropertyName("apiKey")] public string ApiKey { get; set; } = string.Empty;
    [JsonPropertyName("keyId")] public string KeyId { get; set; } = string.Empty;
    [JsonPropertyName("agentId")] public int AgentId { get; set; }
    [JsonPropertyName("machineName")] public string MachineName { get; set; } = string.Empty;
}

public class IngestResponse
{
    [JsonPropertyName("accepted")] public int Accepted { get; set; }
    [JsonPropertyName("duplicates")] public int Duplicates { get; set; }
    [JsonPropertyName("rejected")] public int Rejected { get; set; }
    [JsonPropertyName("errors")] public List<string> Errors { get; set; } = [];
}

public enum SendOutcome
{
    /// <summary>Server stored (or already had) the events. Safe to drop them locally.</summary>
    Delivered,

    /// <summary>Network or server-side problem. Keep the events and retry.</summary>
    Retry,

    /// <summary>Our key is bad or revoked. Re-enrol before retrying.</summary>
    Unauthorized,

    /// <summary>Server refused these events permanently. Retrying cannot help.</summary>
    PermanentlyRejected
}

/// <summary>
/// HTTP access to the central API. Deliberately returns an outcome rather than
/// throwing: the caller's decision is only ever "drop, keep, or re-enrol", and
/// the distinction between those three is what protects against data loss.
/// </summary>
public class AttendanceApiClient(
    HttpClient http,
    AgentStateStore stateStore,
    IOptions<AgentOptions> options,
    ILogger<AttendanceApiClient> logger)
{
    private readonly AgentOptions _opt = options.Value;

    public async Task<bool> EnsureEnrolledAsync(CancellationToken ct)
    {
        AgentState state;
        try
        {
            state = await stateStore.LoadAsync(ct);
        }
        catch (AgentStateUnavailableException ex)
        {
            // Do not fall through to enrolment: this machine may well hold a
            // perfectly good key that we simply cannot read, and re-enrolling
            // would rotate it on every retry.
            logger.LogError(ex, "Cannot read agent state, so enrolment is being skipped.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(state.ApiKey))
            return true;

        // A hand-issued key in config wins: that machine was provisioned
        // deliberately and should not consume an install key.
        if (!string.IsNullOrWhiteSpace(_opt.ApiKey))
        {
            logger.LogInformation("Using the pre-issued API key from agent.config.json.");
            await stateStore.SaveAsync(new AgentState { ApiKey = _opt.ApiKey, EnrolledAt = DateTimeOffset.UtcNow }, ct);
            return true;
        }

        if (string.IsNullOrWhiteSpace(_opt.InstallKey))
        {
            logger.LogError(
                "This machine is not enrolled and agent.config.json contains neither InstallKey nor ApiKey. " +
                "Nothing can be reported until one is supplied.");
            return false;
        }

        return await EnrollAsync(ct);
    }

    private async Task<bool> EnrollAsync(CancellationToken ct)
    {
        var payload = new
        {
            installKey = _opt.InstallKey,
            machineName = Environment.MachineName,
            os = "windows",
            agentVersion = AgentVersion.Current
        };

        try
        {
            using var response = await http.PostAsJsonAsync("api/agents/enroll", payload, ct);

            if (response.StatusCode is HttpStatusCode.Unauthorized)
            {
                logger.LogError("Enrolment rejected: the install key in agent.config.json is not accepted by {Url}.", _opt.ApiBaseUrl);
                return false;
            }

            if (response.StatusCode is HttpStatusCode.Forbidden)
            {
                logger.LogError("Enrolment rejected: self-enrolment is disabled on the server. Ask an administrator to issue a key for this machine.");
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Enrolment failed with {Status}; will retry.", response.StatusCode);
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<EnrollResponse>(cancellationToken: ct);
            if (result is null || string.IsNullOrWhiteSpace(result.ApiKey))
            {
                logger.LogError("Enrolment returned no API key.");
                return false;
            }

            await stateStore.SaveAsync(new AgentState
            {
                ApiKey = result.ApiKey,
                KeyId = result.KeyId,
                AgentId = result.AgentId,
                EnrolledAt = DateTimeOffset.UtcNow
            }, ct);

            logger.LogInformation("Enrolled with the central server as agent {AgentId} ({Machine}).", result.AgentId, result.MachineName);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Enrolment could not reach {Url} ({Message}); will retry.", _opt.ApiBaseUrl, ex.Message);
            return false;
        }
    }

    public async Task<SendOutcome> SendAsync(IReadOnlyList<QueuedEvent> events, CancellationToken ct)
    {
        if (events.Count == 0) return SendOutcome.Delivered;

        AgentState state;
        try
        {
            state = await stateStore.LoadAsync(ct);
        }
        catch (AgentStateUnavailableException ex)
        {
            // Retry, not Unauthorized: Unauthorized would trigger a re-enrol,
            // which is exactly the loop this exception exists to prevent.
            logger.LogError(ex, "Cannot read the API key; events stay queued.");
            return SendOutcome.Retry;
        }

        if (string.IsNullOrWhiteSpace(state.ApiKey))
            return SendOutcome.Unauthorized;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/attendance/events")
            {
                Content = JsonContent.Create(new { events })
            };
            request.Headers.Add("X-Api-Key", state.ApiKey);

            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                logger.LogWarning("Server rejected our API key ({Status}). Re-enrolling.", response.StatusCode);
                await stateStore.SaveAsync(new AgentState(), ct);
                return SendOutcome.Unauthorized;
            }

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<IngestResponse>(cancellationToken: ct);

                if (result is not null)
                {
                    // Duplicates are a success: the server already has them, which
                    // is exactly what a retry after an ambiguous failure looks like.
                    logger.LogInformation("Sent {Count}: accepted={Accepted} duplicates={Duplicates} rejected={Rejected}.",
                        events.Count, result.Accepted, result.Duplicates, result.Rejected);

                    foreach (var error in result.Errors.Take(5))
                        logger.LogWarning("Server rejected an event: {Error}", error);
                }

                return SendOutcome.Delivered;
            }

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                // The server will never accept these. Keeping them would block the
                // queue head forever and lose every later event behind them.
                var body = await response.Content.ReadAsStringAsync(ct);
                logger.LogError("Server permanently rejected a batch of {Count} events: {Body}", events.Count, body);
                return SendOutcome.PermanentlyRejected;
            }

            logger.LogWarning("Send failed with {Status}; keeping events queued.", response.StatusCode);
            return SendOutcome.Retry;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            logger.LogInformation("Cannot reach the server ({Message}); {Count} events stay queued.", ex.Message, events.Count);
            return SendOutcome.Retry;
        }
    }

    /// <summary>Heartbeat, so an idle machine still shows a recent "last seen".</summary>
    public async Task<bool> PingAsync(CancellationToken ct)
    {
        AgentState state;
        try
        {
            state = await stateStore.LoadAsync(ct);
        }
        catch (AgentStateUnavailableException)
        {
            // Already logged in detail by the send path; a heartbeat is not
            // worth a second copy of the same stack trace every interval.
            return false;
        }

        if (string.IsNullOrWhiteSpace(state.ApiKey)) return false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/attendance/ping");
            request.Headers.Add("X-Api-Key", state.ApiKey);

            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                logger.LogWarning("Heartbeat rejected; the key was revoked or rotated. Re-enrolling.");
                await stateStore.SaveAsync(new AgentState(), ct);
                return false;
            }

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

public static class AgentVersion
{
    public static readonly string Current =
        typeof(AgentVersion).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
}
