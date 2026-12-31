using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Attendance.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Agents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    MachineName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    OS = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    KeyId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ApiKeyHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ApiKeySalt = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    EnrolledAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastSeen = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    KeyVersion = table.Column<int>(type: "int", nullable: false),
                    KeyRotatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AgentVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Agents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AggregationState",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    LastProcessedEventId = table.Column<long>(type: "bigint", nullable: false),
                    LastRunUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastSuccessUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AggregationState", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AppRoles",
                columns: table => new
                {
                    Name = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppRoles", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "DailyAttendance",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    FirstLogon = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastLogoff = table.Column<DateTime>(type: "datetime2", nullable: true),
                    TotalActiveMinutes = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    MachineCount = table.Column<int>(type: "int", nullable: false),
                    ComputedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DailyAttendance", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DirectoryUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Department = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Title = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    LastSyncedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DirectoryUsers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MonthlyAttendance",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Year = table.Column<int>(type: "int", nullable: false),
                    Month = table.Column<int>(type: "int", nullable: false),
                    DaysPresent = table.Column<int>(type: "int", nullable: false),
                    DaysPartial = table.Column<int>(type: "int", nullable: false),
                    TotalActiveMinutes = table.Column<int>(type: "int", nullable: false),
                    ComputedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MonthlyAttendance", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WeeklyAttendance",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Year = table.Column<int>(type: "int", nullable: false),
                    WeekNumber = table.Column<int>(type: "int", nullable: false),
                    WeekStart = table.Column<DateOnly>(type: "date", nullable: false),
                    WeekEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    DaysPresent = table.Column<int>(type: "int", nullable: false),
                    DaysPartial = table.Column<int>(type: "int", nullable: false),
                    TotalActiveMinutes = table.Column<int>(type: "int", nullable: false),
                    ComputedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WeeklyAttendance", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AttendanceEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    EventType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Timestamp = table.Column<DateTime>(type: "datetime2", nullable: false),
                    MachineName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    OS = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    AgentId = table.Column<int>(type: "int", nullable: true),
                    ClientEventId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AttendanceEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AttendanceEvents_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "AppUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Username = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    RoleName = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppUsers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AppUsers_AppRoles_RoleName",
                        column: x => x.RoleName,
                        principalTable: "AppRoles",
                        principalColumn: "Name",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "AggregationState",
                columns: new[] { "Id", "LastError", "LastProcessedEventId", "LastRunUtc", "LastSuccessUtc" },
                values: new object[] { 1, null, 0L, null, null });

            migrationBuilder.InsertData(
                table: "AppRoles",
                columns: new[] { "Name", "Description" },
                values: new object[,]
                {
                    { "Admin", "Manage agents, role overrides and application configuration." },
                    { "HR", "View and export attendance reports." }
                });

            migrationBuilder.CreateIndex(
                name: "IX_Agents_KeyId",
                table: "Agents",
                column: "KeyId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Agents_MachineName_OS",
                table: "Agents",
                columns: new[] { "MachineName", "OS" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppUsers_RoleName",
                table: "AppUsers",
                column: "RoleName");

            migrationBuilder.CreateIndex(
                name: "IX_AppUsers_Username_RoleName",
                table: "AppUsers",
                columns: new[] { "Username", "RoleName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceEvents_AgentId",
                table: "AttendanceEvents",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceEvents_ClientEventId",
                table: "AttendanceEvents",
                column: "ClientEventId",
                unique: true,
                filter: "[ClientEventId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceEvents_Id",
                table: "AttendanceEvents",
                column: "Id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceEvents_MachineName",
                table: "AttendanceEvents",
                column: "MachineName");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceEvents_ReceivedAt",
                table: "AttendanceEvents",
                column: "ReceivedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceEvents_Username_Timestamp",
                table: "AttendanceEvents",
                columns: new[] { "Username", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_DailyAttendance_Date",
                table: "DailyAttendance",
                column: "Date");

            migrationBuilder.CreateIndex(
                name: "IX_DailyAttendance_Username_Date",
                table: "DailyAttendance",
                columns: new[] { "Username", "Date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DirectoryUsers_Department",
                table: "DirectoryUsers",
                column: "Department");

            migrationBuilder.CreateIndex(
                name: "IX_DirectoryUsers_Username",
                table: "DirectoryUsers",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MonthlyAttendance_Username_Year_Month",
                table: "MonthlyAttendance",
                columns: new[] { "Username", "Year", "Month" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MonthlyAttendance_Year_Month",
                table: "MonthlyAttendance",
                columns: new[] { "Year", "Month" });

            migrationBuilder.CreateIndex(
                name: "IX_WeeklyAttendance_Username_Year_WeekNumber",
                table: "WeeklyAttendance",
                columns: new[] { "Username", "Year", "WeekNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WeeklyAttendance_Year_WeekNumber",
                table: "WeeklyAttendance",
                columns: new[] { "Year", "WeekNumber" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AggregationState");

            migrationBuilder.DropTable(
                name: "AppUsers");

            migrationBuilder.DropTable(
                name: "AttendanceEvents");

            migrationBuilder.DropTable(
                name: "DailyAttendance");

            migrationBuilder.DropTable(
                name: "DirectoryUsers");

            migrationBuilder.DropTable(
                name: "MonthlyAttendance");

            migrationBuilder.DropTable(
                name: "WeeklyAttendance");

            migrationBuilder.DropTable(
                name: "AppRoles");

            migrationBuilder.DropTable(
                name: "Agents");
        }
    }
}
