using System.ComponentModel.DataAnnotations;

namespace Attendance.Data.Entities;

/// <summary>
/// A company holiday, shown to employees and (optionally) usable later to
/// exclude holidays from attendance expectations. Managed by admins.
/// </summary>
public class Holiday
{
    public int Id { get; set; }

    public DateOnly Date { get; set; }

    [MaxLength(256)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional note, e.g. "Regional holiday - Tamil Nadu only".</summary>
    [MaxLength(512)]
    public string? Description { get; set; }

    public DateTime CreatedUtc { get; set; }

    [MaxLength(256)]
    public string? CreatedBy { get; set; }
}
