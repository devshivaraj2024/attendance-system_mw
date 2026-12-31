using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Attendance.Data;

/// <summary>
/// Used only by `dotnet ef` when this project is the --project target. It lets
/// migrations be added without booting the web host (and therefore without a
/// reachable domain controller). The connection string here is never used at
/// runtime; the app supplies its own from appsettings.json.
/// </summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AttendanceDbContext>
{
    public AttendanceDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("ATTENDANCE_DESIGNTIME_CONNECTION")
            ?? "Server=.\\SQLEXPRESS;Database=AttendanceDesignTime;Integrated Security=true;TrustServerCertificate=true";

        var options = new DbContextOptionsBuilder<AttendanceDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly(typeof(AttendanceDbContext).Assembly.FullName))
            .Options;

        return new AttendanceDbContext(options);
    }
}
