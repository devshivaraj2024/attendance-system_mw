using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

/// <summary>
/// The company holiday list, stored as the uploaded PDF itself and shown to
/// employees as-is. Kept in the database rather than on disk so it survives an
/// app redeploy and needs no file-share permissions.
///
/// Only the most recent upload is shown; uploading again replaces it.
/// </summary>
public class HolidayDocument
{
    public int Id { get; set; }

    [MaxLength(256)]
    public string FileName { get; set; } = string.Empty;

    [MaxLength(128)]
    public string ContentType { get; set; } = "application/pdf";

    /// <summary>The PDF bytes.</summary>
    public byte[] Content { get; set; } = [];

    public long SizeBytes { get; set; }

    public DateTime UploadedUtc { get; set; }

    [MaxLength(256)]
    public string? UploadedBy { get; set; }

    /// <summary>Optional label, e.g. "Holiday list 2026".</summary>
    [MaxLength(256)]
    public string? Title { get; set; }
}
