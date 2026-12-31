using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Attendance.Data.Entities;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Attendance.Web.Controllers;

public class LoginViewModel
{
    [Required(ErrorMessage = "Username is required.")]
    [Display(Name = "Username")]
    public string Username { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required.")]
    [DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    public string? ReturnUrl { get; set; }
}

[AllowAnonymous]
public class AccountController(
    IDirectoryService directory,
    RoleResolver roleResolver,
    DirectoryUserSync directorySync,
    ILogger<AccountController> logger) : Controller
{
    [HttpGet]
    public IActionResult Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Reports");

        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return View(model);

        DirectoryAuthResult result;
        try
        {
            result = await directory.AuthenticateAsync(model.Username, model.Password, ct);
        }
        catch (DirectoryUnavailableException ex)
        {
            // Distinct from a bad password: tell the user it is not their fault,
            // and leave a loud trace for whoever is on call.
            logger.LogError(ex, "Login failed because the directory is unreachable.");
            ModelState.AddModelError(string.Empty,
                "Active Directory is currently unreachable. This is a server problem, not a password problem — please contact IT.");
            return View(model);
        }

        if (!result.Succeeded)
        {
            ModelState.AddModelError(string.Empty, result.FailureReason ?? "Invalid username or password.");
            return View(model);
        }

        var roles = await roleResolver.ResolveAsync(result.Username!, result.Roles, ct);

        // Every authenticated AD user is at least an Employee: they can sign in
        // and see their own attendance and the holiday list. Admin/HR are added
        // on top for those in the corresponding groups.
        var effectiveRoles = new List<string>(roles);
        if (!effectiveRoles.Contains(RoleNames.Employee, StringComparer.OrdinalIgnoreCase))
            effectiveRoles.Add(RoleNames.Employee);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, result.Username!),
            new(ClaimTypes.Name, result.Username!),
        };

        if (!string.IsNullOrWhiteSpace(result.User?.DisplayName))
            claims.Add(new Claim("display_name", result.User.DisplayName));

        if (!string.IsNullOrWhiteSpace(result.User?.Department))
            claims.Add(new Claim("department", result.User.Department));

        foreach (var role in effectiveRoles)
            claims.Add(new Claim(ClaimTypes.Role, role));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties
            {
                IsPersistent = false,
                // Sliding expiration is configured on the cookie options; an
                // idle HR session should not stay open on a shared workstation.
                AllowRefresh = true
            });

        directorySync.QueueRefresh(result.Username!);

        logger.LogInformation("User {User} signed in with roles [{Roles}].", result.Username, string.Join(",", effectiveRoles));

        // Only ever redirect inside this app — an attacker-supplied returnUrl is
        // otherwise an open redirect straight off a login page.
        if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
            return Redirect(model.ReturnUrl);

        // Staff land on the full reports; a plain employee lands on their own
        // attendance page (they have nothing else to see).
        var isStaff = effectiveRoles.Any(r =>
            r.Equals(RoleNames.Admin, StringComparison.OrdinalIgnoreCase) ||
            r.Equals(RoleNames.HR, StringComparison.OrdinalIgnoreCase));

        return isStaff
            ? RedirectToAction("Index", "Reports")
            : RedirectToAction("Index", "MyAttendance");
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        var user = User.Identity?.Name;
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        logger.LogInformation("User {User} signed out.", user);
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public IActionResult Denied() => View();
}
