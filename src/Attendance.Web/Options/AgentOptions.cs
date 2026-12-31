using System.ComponentModel.DataAnnotations;

namespace Attendance.Web.Options;

public class AgentOptions
{
    public const string SectionName = "Agents";

    /// <summary>
    /// Shared secret baked into the MSI / .deb config that lets a machine
    /// self-enrol once and receive its own per-machine key. Rotate it after a
    /// rollout wave; existing agents keep working because they no longer use it.
    /// </summary>
    public string? InstallKey { get; set; }

    /// <summary>
    /// Turn off once a rollout completes to close self-enrolment entirely.
    /// Per-machine keys issued earlier continue to work.
    /// </summary>
    public bool EnrollmentEnabled { get; set; } = true;

    /// <summary>
    /// Allow an already-enrolled machine to re-enrol with the install key,
    /// replacing its key. Convenient for re-imaged machines; disable if you
    /// would rather delete the agent row by hand first.
    /// </summary>
    public bool AllowReEnrollment { get; set; } = true;

    /// <summary>Reject events whose timestamp is further in the future than this (clock skew guard).</summary>
    [Range(0, 1440)]
    public int MaxClockSkewMinutes { get; set; } = 10;

    /// <summary>Reject events older than this on arrival. Bounds how much a long-offline agent can back-fill.</summary>
    [Range(1, 365)]
    public int MaxBackfillDays { get; set; } = 30;

    /// <summary>Cap on events accepted in one batch POST.</summary>
    [Range(1, 5000)]
    public int MaxBatchSize { get; set; } = 500;
}
