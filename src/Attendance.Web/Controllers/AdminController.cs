using Attendance.Data;
using Attendance.Data.Entities;
using Attendance.Web.Options;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Attendance.Web.Controllers;

public class AgentListViewModel
{
    public List<Agent> Agents { get; set; } = [];
    public AggregationState? Aggregation { get; set; }
    public int StaleThresholdHours { get; set; } = 24;

    /// <summary>Shown once, immediately after issuing or rotating a key.</summary>
    public string? NewlyIssuedKey { get; set; }
    public string? NewlyIssuedMachine { get; set; }
}

public class AccessViewModel
{
    public List<AppUser> Overrides { get; set; } = [];
    public string AdminGroup { get; set; } = string.Empty;
    public string HrGroup { get; set; } = string.Empty;
}

public class ConfigViewModel
{
    public ActiveDirectoryOptions Ad { get; set; } = new();
    public AggregationOptions Aggregation { get; set; } = new();
    public AgentOptions Agents { get; set; } = new();
    public string? DatabaseName { get; set; }
    public string? DatabaseServer { get; set; }
    public bool AdReachable { get; set; }
    public string Environment { get; set; } = string.Empty;
}

[Authorize(Roles = RoleNames.Admin)]
public class AdminController(
    AttendanceDbContext db,
    ApiKeyService keys,
    RoleResolver roleResolver,
    IDirectoryService directory,
    IOptions<ActiveDirectoryOptions> adOptions,
    IOptions<AggregationOptions> aggOptions,
    IOptions<AgentOptions> agentOptions,
    IWebHostEnvironment env,
    TimeProvider clock,
    ILogger<AdminController> logger) : Controller
{
    public IActionResult Index() => RedirectToAction(nameof(Agents));

    // ---------- Agents ----------

    [HttpGet]
    public async Task<IActionResult> Agents(CancellationToken ct)
    {
        var model = new AgentListViewModel
        {
            Agents = await db.Agents.AsNoTracking().OrderBy(a => a.MachineName).ToListAsync(ct),
            Aggregation = await db.AggregationState.AsNoTracking().FirstOrDefaultAsync(ct),
            NewlyIssuedKey = TempData["NewKey"] as string,
            NewlyIssuedMachine = TempData["NewKeyMachine"] as string
        };

        return View(model);
    }

    /// <summary>
    /// Issues a key for a machine that will not self-enrol — a locked-down box,
    /// or one being provisioned by hand.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> IssueKey(string machineName, string os, CancellationToken ct)
    {
        machineName = Normalize.MachineName(machineName);
        os = Normalize.OperatingSystem(os);

        if (string.IsNullOrWhiteSpace(machineName) || !OperatingSystems.IsValid(os))
        {
            TempData["Error"] = "A machine name and a valid OS (windows/linux) are required.";
            return RedirectToAction(nameof(Agents));
        }

        if (await db.Agents.AnyAsync(a => a.MachineName == machineName && a.OS == os, ct))
        {
            TempData["Error"] = $"'{machineName}' is already enrolled. Use Rotate to issue a replacement key.";
            return RedirectToAction(nameof(Agents));
        }

        var issued = keys.Issue();

        db.Agents.Add(new Agent
        {
            MachineName = machineName,
            OS = os,
            KeyId = issued.KeyId,
            ApiKeyHash = issued.Hash,
            ApiKeySalt = issued.Salt,
            EnrolledAt = clock.GetUtcNow().UtcDateTime,
            Enabled = true,
            KeyVersion = 1
        });

        await db.SaveChangesAsync(ct);

        logger.LogInformation("Admin {User} issued a key for machine '{Machine}'.", User.Identity?.Name, machineName);

        // The plaintext key exists only here. Once this page is closed it is
        // gone for good and the machine must be rotated instead.
        TempData["NewKey"] = issued.PlainText;
        TempData["NewKeyMachine"] = machineName;

        return RedirectToAction(nameof(Agents));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RotateKey(int id, CancellationToken ct)
    {
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return NotFound();

        var issued = keys.Issue();

        agent.KeyId = issued.KeyId;
        agent.ApiKeyHash = issued.Hash;
        agent.ApiKeySalt = issued.Salt;
        agent.KeyVersion++;
        agent.KeyRotatedAt = clock.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(ct);

        logger.LogWarning("Admin {User} rotated the key for '{Machine}'; the old key stopped working immediately.",
            User.Identity?.Name, agent.MachineName);

        TempData["NewKey"] = issued.PlainText;
        TempData["NewKeyMachine"] = agent.MachineName;

        return RedirectToAction(nameof(Agents));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetAgentEnabled(int id, bool enabled, CancellationToken ct)
    {
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return NotFound();

        agent.Enabled = enabled;
        await db.SaveChangesAsync(ct);

        logger.LogWarning("Admin {User} set agent '{Machine}' enabled={Enabled}.", User.Identity?.Name, agent.MachineName, enabled);
        TempData["Message"] = $"Agent '{agent.MachineName}' is now {(enabled ? "enabled" : "revoked")}.";

        return RedirectToAction(nameof(Agents));
    }

    // ---------- Access overrides ----------

    [HttpGet]
    public async Task<IActionResult> Access(CancellationToken ct)
    {
        var model = new AccessViewModel
        {
            Overrides = await db.AppUsers.AsNoTracking().OrderBy(u => u.Username).ThenBy(u => u.RoleName).ToListAsync(ct),
            AdminGroup = adOptions.Value.AdminGroup,
            HrGroup = adOptions.Value.HrGroup
        };

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddOverride(string username, string roleName, bool enabled, string? note, CancellationToken ct)
    {
        username = Normalize.Username(username);

        if (string.IsNullOrWhiteSpace(username) || !RoleNames.All.Contains(roleName))
        {
            TempData["Error"] = "A username and a valid role are required.";
            return RedirectToAction(nameof(Access));
        }

        // Warn but allow: an override for a user AD has never heard of is
        // usually a typo, but may be a not-yet-created account.
        if (await directory.FindUserAsync(username, ct) is null)
            TempData["Message"] = $"Note: '{username}' was not found in Active Directory. The override was saved anyway.";

        var existing = await db.AppUsers.FirstOrDefaultAsync(u => u.Username == username && u.RoleName == roleName, ct);

        if (existing is not null)
        {
            existing.Enabled = enabled;
            existing.Note = note;
        }
        else
        {
            db.AppUsers.Add(new AppUser
            {
                Username = username,
                RoleName = roleName,
                Enabled = enabled,
                Note = note,
                CreatedUtc = clock.GetUtcNow().UtcDateTime,
                CreatedBy = User.Identity?.Name
            });
        }

        await db.SaveChangesAsync(ct);

        logger.LogWarning("Admin {Admin} set override {User}/{Role} enabled={Enabled}.",
            User.Identity?.Name, username, roleName, enabled);

        return RedirectToAction(nameof(Access));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveOverride(int id, CancellationToken ct)
    {
        var row = await db.AppUsers.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (row is null) return NotFound();

        db.AppUsers.Remove(row);
        await db.SaveChangesAsync(ct);

        logger.LogWarning("Admin {Admin} removed the override {User}/{Role}; AD group membership now decides alone.",
            User.Identity?.Name, row.Username, row.RoleName);

        return RedirectToAction(nameof(Access));
    }

    /// <summary>Autocomplete enabled AD users by prefix for the Access page.</summary>
    [HttpGet]
    public async Task<IActionResult> SearchUsers(string? q, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q))
            return Json(Array.Empty<object>());

        try
        {
            var users = await directory.SearchUsersAsync(q, maxResults: 20, ct);
            return Json(users.Select(u => new
            {
                username = u.Username,
                displayName = u.DisplayName,
                department = u.Department
            }));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AD user search failed for query '{Query}'.", q);
            return Json(Array.Empty<object>());
        }
    }

    /// <summary>Shows what a given user's effective roles resolve to. Answers "why can't X log in?" directly.</summary>
    [HttpGet]
    public async Task<IActionResult> WhoAmI(string? username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username))
            return Json(new { error = "Supply a username." });

        var name = Normalize.Username(username);

        try
        {
            var user = await directory.FindUserAsync(name, ct);
            var groupRoles = await directory.GetGroupRolesAsync(name, ct);
            var effective = await roleResolver.ResolveAsync(name, groupRoles, ct);

            return Json(new
            {
                username = name,
                foundInAd = user is not null,
                displayName = user?.DisplayName,
                department = user?.Department,
                enabledInAd = user?.IsActive,
                rolesFromAdGroups = groupRoles,
                effectiveRoles = effective
            });
        }
        catch (DirectoryUnavailableException ex)
        {
            return Json(new { error = "Active Directory is unreachable.", detail = ex.Message });
        }
    }

    // ---------- Config ----------

    [HttpGet]
    public async Task<IActionResult> Config(CancellationToken ct)
    {
        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.Database.GetConnectionString());

        var ad = adOptions.Value;

        var model = new ConfigViewModel
        {
            // Copy without the password: this page renders configuration, and
            // the service-account credential has no business being in HTML.
            Ad = new ActiveDirectoryOptions
            {
                Mode = ad.Mode,
                Domain = ad.Domain,
                LdapPath = ad.LdapPath,
                ServiceAccountUsername = ad.ServiceAccountUsername,
                ServiceAccountPassword = "(hidden)",
                AdminGroup = ad.AdminGroup,
                HrGroup = ad.HrGroup,
                Container = ad.Container,
                ConnectTimeoutSeconds = ad.ConnectTimeoutSeconds,
                FailStartupIfUnreachable = ad.FailStartupIfUnreachable
            },
            Aggregation = aggOptions.Value,
            Agents = new AgentOptions
            {
                InstallKey = string.IsNullOrWhiteSpace(agentOptions.Value.InstallKey) ? "(not set)" : "(set)",
                EnrollmentEnabled = agentOptions.Value.EnrollmentEnabled,
                AllowReEnrollment = agentOptions.Value.AllowReEnrollment,
                MaxClockSkewMinutes = agentOptions.Value.MaxClockSkewMinutes,
                MaxBackfillDays = agentOptions.Value.MaxBackfillDays,
                MaxBatchSize = agentOptions.Value.MaxBatchSize
            },
            DatabaseName = builder.InitialCatalog,
            DatabaseServer = builder.DataSource,
            Environment = env.EnvironmentName,
            AdReachable = await directory.TestConnectionAsync(ct)
        };

        return View(model);
    }

    /// <summary>
    /// Re-reads every known user from AD immediately (Employee ID, name,
    /// department, etc.), bypassing the 12-hour background-sync throttle. Use
    /// after changing Employee IDs / departments in AD so the report reflects
    /// them without waiting.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncDirectory(CancellationToken ct)
    {
        // Everyone we know about: cached directory rows plus anyone who has
        // attendance but no directory row yet.
        var known = await db.DirectoryUsers.Select(u => u.Username).ToListAsync(ct);
        var withAttendance = await db.DailyAttendance.Select(d => d.Username).Distinct().ToListAsync(ct);
        var usernames = known.Union(withAttendance, StringComparer.OrdinalIgnoreCase).ToList();

        int updated = 0, notFound = 0;
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        try
        {
            foreach (var username in usernames)
            {
                var info = await directory.FindUserAsync(username, ct);

                var row = await db.DirectoryUsers.FirstOrDefaultAsync(u => u.Username == username, ct);
                if (row is null)
                {
                    row = new DirectoryUser { Username = username };
                    db.DirectoryUsers.Add(row);
                }

                if (info is not null)
                {
                    row.DisplayName = info.DisplayName;
                    row.EmployeeId = info.EmployeeId;
                    row.Department = info.Department;
                    row.Title = info.Title;
                    row.Email = info.Email;
                    row.IsActive = info.IsActive;
                    updated++;
                }
                else
                {
                    row.IsActive = false;
                    notFound++;
                }

                row.LastSyncedUtc = nowUtc;
            }

            await db.SaveChangesAsync(ct);

            logger.LogInformation("Admin {User} ran a manual directory sync: {Updated} updated, {NotFound} not found.",
                User.Identity?.Name, updated, notFound);

            TempData["Message"] = $"Directory sync complete: {updated} user(s) refreshed from AD" +
                (notFound > 0 ? $", {notFound} not found in AD (marked inactive)." : ".");
        }
        catch (DirectoryUnavailableException ex)
        {
            logger.LogError(ex, "Manual directory sync failed: AD unreachable.");
            TempData["Error"] = "Directory sync failed: Active Directory is unreachable. " + ex.Message;
        }

        return RedirectToAction(nameof(Config));
    }

    // ---------- Holidays: a manually maintained list, plus an optional PDF ----------

    [HttpGet]
    public async Task<IActionResult> Holidays(CancellationToken ct)
    {
        // Metadata only for the document (not the bytes).
        var doc = await db.HolidayDocuments.AsNoTracking()
            .OrderByDescending(d => d.UploadedUtc)
            .Select(d => new HolidayDocument
            {
                Id = d.Id,
                FileName = d.FileName,
                ContentType = d.ContentType,
                SizeBytes = d.SizeBytes,
                UploadedUtc = d.UploadedUtc,
                UploadedBy = d.UploadedBy,
                Title = d.Title
            })
            .FirstOrDefaultAsync(ct);

        var list = await db.Holidays.AsNoTracking()
            .OrderBy(h => h.Date)
            .ToListAsync(ct);

        return View(new HolidayAdminViewModel { Document = doc, Holidays = list });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddHoliday(DateOnly date, string name, string? description, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            TempData["Error"] = "A holiday name is required.";
            return RedirectToAction(nameof(Holidays));
        }

        var existing = await db.Holidays.FirstOrDefaultAsync(h => h.Date == date, ct);
        if (existing is not null)
        {
            // One holiday per date; updating is friendlier than a hard error.
            existing.Name = name.Trim();
            existing.Description = description?.Trim();
        }
        else
        {
            db.Holidays.Add(new Holiday
            {
                Date = date,
                Name = name.Trim(),
                Description = description?.Trim(),
                CreatedUtc = clock.GetUtcNow().UtcDateTime,
                CreatedBy = User.Identity?.Name
            });
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Admin {User} set holiday {Date}: {Name}.", User.Identity?.Name, date, name);
        TempData["Message"] = $"Holiday '{name}' on {date:dd MMM yyyy} saved.";
        return RedirectToAction(nameof(Holidays));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveHoliday(int id, CancellationToken ct)
    {
        var holiday = await db.Holidays.FirstOrDefaultAsync(h => h.Id == id, ct);
        if (holiday is null) return NotFound();

        db.Holidays.Remove(holiday);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Admin {User} removed holiday {Date}: {Name}.", User.Identity?.Name, holiday.Date, holiday.Name);
        TempData["Message"] = $"Holiday '{holiday.Name}' removed.";
        return RedirectToAction(nameof(Holidays));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ClearAllHolidays(CancellationToken ct)
    {
        var all = await db.Holidays.ToListAsync(ct);
        if (all.Count > 0)
        {
            db.Holidays.RemoveRange(all);
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Admin {User} cleared all {Count} holidays.", User.Identity?.Name, all.Count);
            TempData["Message"] = $"Cleared {all.Count} holiday(s).";
        }

        return RedirectToAction(nameof(Holidays));
    }

    /// <summary>
    /// Replaces the holiday PDF. The file is stored and shown to employees as-is
    /// — nothing is parsed out of it.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<IActionResult> UploadHolidayPdf(IFormFile? pdf, string? title, CancellationToken ct)
    {
        if (pdf is null || pdf.Length == 0)
        {
            TempData["Error"] = "Choose a PDF file to upload.";
            return RedirectToAction(nameof(Holidays));
        }

        if (!pdf.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            TempData["Error"] = "That is not a PDF file. Please upload a .pdf.";
            return RedirectToAction(nameof(Holidays));
        }

        using var ms = new MemoryStream();
        await pdf.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        // Basic sanity check: a real PDF starts with %PDF-
        if (bytes.Length < 5 || bytes[0] != 0x25 || bytes[1] != 0x50 || bytes[2] != 0x44 || bytes[3] != 0x46)
        {
            TempData["Error"] = "That file does not look like a valid PDF.";
            return RedirectToAction(nameof(Holidays));
        }

        // Replace: only one current holiday list.
        var existing = await db.HolidayDocuments.ToListAsync(ct);
        if (existing.Count > 0) db.HolidayDocuments.RemoveRange(existing);

        db.HolidayDocuments.Add(new HolidayDocument
        {
            FileName = Path.GetFileName(pdf.FileName),
            ContentType = "application/pdf",
            Content = bytes,
            SizeBytes = bytes.LongLength,
            UploadedUtc = clock.GetUtcNow().UtcDateTime,
            UploadedBy = User.Identity?.Name,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim()
        });

        await db.SaveChangesAsync(ct);

        var imported = await UpsertTamilNaduHolidaysFromPdfAsync(bytes, ct);

        logger.LogInformation("Admin {User} uploaded holiday PDF '{File}' ({Size} bytes), imported {Count} Tamil Nadu holidays.",
            User.Identity?.Name, pdf.FileName, bytes.Length, imported);

        TempData["Message"] = imported > 0
            ? $"Holiday list '{pdf.FileName}' uploaded and {imported} Tamil Nadu holiday(s) imported."
            : $"Holiday list '{pdf.FileName}' uploaded — employees can see it now (no Tamil Nadu table rows detected to auto-import).";
        return RedirectToAction(nameof(Holidays));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ImportTamilNaduHolidaysFromPdf(CancellationToken ct)
    {
        var doc = await db.HolidayDocuments.AsNoTracking()
            .OrderByDescending(d => d.UploadedUtc)
            .FirstOrDefaultAsync(ct);

        if (doc is null || doc.Content.Length == 0)
        {
            TempData["Error"] = "No holiday PDF is uploaded yet.";
            return RedirectToAction(nameof(Holidays));
        }

        var imported = await UpsertTamilNaduHolidaysFromPdfAsync(doc.Content, ct);
        TempData["Message"] = imported > 0
            ? $"Imported {imported} Tamil Nadu holiday(s) from '{doc.FileName}'."
            : $"Could not detect any Tamil Nadu holiday rows in '{doc.FileName}'. You can add them manually above.";

        return RedirectToAction(nameof(Holidays));
    }

    private async Task<int> UpsertTamilNaduHolidaysFromPdfAsync(byte[] pdfBytes, CancellationToken ct)
    {
        IReadOnlyList<HolidayPdfParser.ParsedHoliday> parsed;
        try
        {
            parsed = HolidayPdfParser.ParseTamilNaduHolidays(pdfBytes);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse Tamil Nadu holidays from uploaded PDF.");
            return 0;
        }

        if (parsed.Count == 0)
            return 0;

        var dates = parsed.Select(p => p.Date).ToList();
        var existingByDate = await db.Holidays
            .Where(h => dates.Contains(h.Date))
            .ToDictionaryAsync(h => h.Date, ct);

        var now = clock.GetUtcNow().UtcDateTime;
        var user = User.Identity?.Name;

        foreach (var item in parsed)
        {
            if (existingByDate.TryGetValue(item.Date, out var existing))
            {
                existing.Name = item.Name;
                existing.Description = "Tamil Nadu (from PDF)";
                existing.CreatedUtc = now;
                existing.CreatedBy = user;
            }
            else
            {
                db.Holidays.Add(new Holiday
                {
                    Date = item.Date,
                    Name = item.Name,
                    Description = "Tamil Nadu (from PDF)",
                    CreatedUtc = now,
                    CreatedBy = user
                });
            }
        }

        await db.SaveChangesAsync(ct);
        return parsed.Count;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteHolidayPdf(CancellationToken ct)
    {
        var all = await db.HolidayDocuments.ToListAsync(ct);
        if (all.Count > 0)
        {
            db.HolidayDocuments.RemoveRange(all);
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Admin {User} removed the holiday PDF.", User.Identity?.Name);
            TempData["Message"] = "Holiday PDF removed.";
        }

        return RedirectToAction(nameof(Holidays));
    }
}

public class HolidayAdminViewModel
{
    /// <summary>The optional uploaded PDF (metadata only), or null if none.</summary>
    public HolidayDocument? Document { get; set; }

    /// <summary>The manually maintained holiday list.</summary>
    public IReadOnlyList<Holiday> Holidays { get; set; } = [];
}
