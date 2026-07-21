using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Traffic.Dashboard.Configuration;

namespace Traffic.Dashboard.Controllers;

public class AuthController : Controller
{
    private readonly string _dashboardPassword;

    public AuthController(IOptions<AuthOptions> authOptions)
    {
        _dashboardPassword = authOptions.Value.DashboardPassword;
    }

    [HttpGet]
    public IActionResult Login(string? returnUrl)
    {
        ViewData["ReturnUrl"] = returnUrl;
        return View();
    }

    [HttpPost]
    [EnableRateLimiting("Login")]
    public async Task<IActionResult> Login(string password, string? returnUrl)
    {
        if (password != _dashboardPassword)
        {
            ModelState.AddModelError("", "Invalid password");
            return View();
        }

        var claims = new[] { new Claim(ClaimTypes.Name, "DashboardUser") };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);

        return LocalRedirect(returnUrl ?? "/");
    }

    [HttpPost]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction("Login");
    }
}
