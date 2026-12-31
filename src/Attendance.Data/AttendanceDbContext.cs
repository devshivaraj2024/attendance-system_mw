using Attendance.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Data;

public class AttendanceDbContext(DbContextOptions<AttendanceDbContext> options) : DbContext(options)
{
    public DbSet<AttendanceEvent> AttendanceEvents => Set<AttendanceEvent>();
    public DbSet<DailyAttendance> DailyAttendance => Set<DailyAttendance>();
    public DbSet<WeeklyAttendance> WeeklyAttendance => Set<WeeklyAttendance>();
    public DbSet<MonthlyAttendance> MonthlyAttendance => Set<MonthlyAttendance>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<DirectoryUser> DirectoryUsers => Set<DirectoryUser>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<AppRole> AppRoles => Set<AppRole>();
    public DbSet<AggregationState> AggregationState => Set<AggregationState>();
    public DbSet<Holiday> Holidays => Set<Holiday>();
    public DbSet<HolidayDocument> HolidayDocuments => Set<HolidayDocument>();
    public DbSet<OnDutyRequest> OnDutyRequests => Set<OnDutyRequest>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AttendanceEvent>(e =>
        {
            e.HasKey(x => x.Id);

            // The aggregator's hot path: "which (user, day) pairs changed since
            // the watermark", then "replay this user's events for that day".
            e.HasIndex(x => new { x.Username, x.Timestamp });
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => x.ReceivedAt);
            e.HasIndex(x => x.MachineName);

            // Idempotency for agent queue flushes. Filtered so the many rows
            // predating a ClientEventId (or sent by an older agent) don't collide on NULL.
            e.HasIndex(x => x.ClientEventId)
                .IsUnique()
                .HasFilter("[ClientEventId] IS NOT NULL");

            // Keep event history when an agent row is removed.
            e.HasOne(x => x.Agent)
                .WithMany(a => a.Events)
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<DailyAttendance>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Username, x.Date }).IsUnique();
            e.HasIndex(x => x.Date);
        });

        b.Entity<WeeklyAttendance>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Username, x.Year, x.WeekNumber }).IsUnique();
            e.HasIndex(x => new { x.Year, x.WeekNumber });
        });

        b.Entity<MonthlyAttendance>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Username, x.Year, x.Month }).IsUnique();
            e.HasIndex(x => new { x.Year, x.Month });
        });

        b.Entity<Agent>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.KeyId).IsUnique();
            e.HasIndex(x => new { x.MachineName, x.OS }).IsUnique();
        });

        b.Entity<DirectoryUser>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Username).IsUnique();
            e.HasIndex(x => x.Department);
        });

        b.Entity<AppRole>(e =>
        {
            e.HasKey(x => x.Name);

            e.HasData(
                new AppRole { Name = RoleNames.Admin, Description = "Manage agents, role overrides and application configuration." },
                new AppRole { Name = RoleNames.HR, Description = "View and export attendance reports." });
        });

        b.Entity<AppUser>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Username, x.RoleName }).IsUnique();

            e.HasOne(x => x.Role)
                .WithMany(r => r.Users)
                .HasForeignKey(x => x.RoleName)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<OnDutyRequest>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Username, x.Date }).IsUnique();
            e.HasIndex(x => x.Status);
        });

        b.Entity<Holiday>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Date).IsUnique();
        });

        b.Entity<HolidayDocument>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UploadedUtc);
        });

        b.Entity<AggregationState>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();

            e.HasData(new AggregationState
            {
                Id = Entities.AggregationState.SingletonId,
                LastProcessedEventId = 0
            });
        });

        // Every DateTime in this model is UTC. SQL Server's datetime2 carries no
        // offset, so values round-trip as Unspecified and silently break
        // comparisons against DateTime.UtcNow. Force the Kind back on read.
        var utcConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        var nullableUtcConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v.Value : v.Value.ToUniversalTime()) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var prop in entity.GetProperties())
            {
                if (prop.ClrType == typeof(DateTime))
                    prop.SetValueConverter(utcConverter);
                else if (prop.ClrType == typeof(DateTime?))
                    prop.SetValueConverter(nullableUtcConverter);
            }
        }

        base.OnModelCreating(b);
    }
}
