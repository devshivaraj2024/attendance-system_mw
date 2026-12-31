using System.Diagnostics;
using Attendance.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Attendance.Web.Controllers;

public class ErrorViewModel
{
    public string? RequestId { get; set; }
    public string? Message { get; set; }
    public int StatusCode { get; set; } = 500;
}

public class HomeController(ILogger<HomeController> logger) : Controller
{
    [Authorize]
    public IActionResult Index() =>
        User.IsInRole(RoleNames.HR) || User.IsInRole(RoleNames.Admin)
            ? RedirectToAction("Index", "Reports")
            : RedirectToAction("Index", "MyAttendance");

    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Error()
    {
        var feature = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
        var requestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier;

        if (feature?.Error is not null)
            logger.LogError(feature.Error, "Unhandled exception on {Path} (request {RequestId}).", feature.Path, requestId);

        return View(new ErrorViewModel
        {
            RequestId = requestId,
            Message = "Something went wrong handling that request."
        });
    }

    [AllowAnonymous]
    [Route("Home/StatusCode/{code:int}")]
    public IActionResult StatusCodeHandler(int code) =>
        View("Error", new ErrorViewModel
        {
            StatusCode = code,
            RequestId = HttpContext.TraceIdentifier,
            Message = code switch
            {
                404 => "That page does not exist.",
                403 => "You do not have access to that page.",
                _ => "The request could not be completed."
            }
        });
}
