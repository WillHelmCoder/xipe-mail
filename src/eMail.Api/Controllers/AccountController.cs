using System.Security.Claims;
using System.Text.Json;
using eMail.Core.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace eMail.Api.Controllers;

[ApiController]
[Route("api/account")]
[IgnoreAntiforgeryToken]
public class AccountController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly IDataProtector _protector;
    private const string SessionsCookie = ".eMail.Sessions";

    public AccountController(IAuthService auth, IDataProtectionProvider dp)
    {
        _auth = auth;
        _protector = dp.CreateProtector("eMail.Sessions");
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromForm] string email, [FromForm] string password)
    {
        var user = await _auth.AuthenticateAsync(email, password);
        if (user is null)
            return Redirect("/login?error=invalid");

        await SignInUser(user.Id, user.Email, user.DisplayName, user.Role);
        AddSession(user.Id, user.Email, user.DisplayName, user.Role);
        return Redirect("/mail/INBOX");
    }

    [HttpGet("switch")]
    public async Task<IActionResult> SwitchAccount([FromQuery] string email)
    {
        var sessions = GetSessions();
        var session = sessions.FirstOrDefault(s =>
            string.Equals(s.Email, email, StringComparison.OrdinalIgnoreCase));

        if (session == null)
            return Redirect("/login");

        // Verify user still exists in DB
        var user = await _auth.GetUserByIdAsync(session.UserId);
        if (user == null)
        {
            sessions.RemoveAll(s => s.UserId == session.UserId);
            SaveSessions(sessions);
            return Redirect("/login");
        }

        await SignInUser(user.Id, user.Email, user.DisplayName, user.Role);
        return Redirect("/mail/INBOX");
    }

    [HttpGet("sessions")]
    [Authorize]
    public IActionResult GetSessionsList()
    {
        var sessions = GetSessions();
        return Ok(sessions.Select(s => new { s.Email, s.DisplayName }));
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register(
        [FromForm] string localPart,
        [FromForm] string domainName,
        [FromForm] string password,
        [FromForm] string confirmPassword,
        [FromForm] string displayName)
    {
        if (password != confirmPassword)
            return Redirect($"/register/{domainName}?error=Passwords+do+not+match");

        if (string.IsNullOrWhiteSpace(localPart) || localPart.Length < 2)
            return Redirect($"/register/{domainName}?error=Username+must+be+at+least+2+characters");

        if (password.Length < 8)
            return Redirect($"/register/{domainName}?error=Password+must+be+at+least+8+characters");

        try
        {
            await _auth.RegisterAsync(localPart, domainName, password, displayName);
            return Redirect($"/register/{domainName}?success=true");
        }
        catch (Exception ex)
        {
            return Redirect($"/register/{domainName}?error={Uri.EscapeDataString(ex.Message)}");
        }
    }

    [HttpPost("change-password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest req)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        await _auth.ChangePasswordAsync(userId, req.NewPassword);
        return Ok();
    }

    [HttpPost("delete-account")]
    [Authorize]
    public async Task<IActionResult> DeleteAccount()
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var email = User.FindFirstValue(ClaimTypes.Email);

        // Remove from sessions
        var sessions = GetSessions();
        sessions.RemoveAll(s => s.UserId == userId);
        SaveSessions(sessions);

        // Delete from DB
        await _auth.DeleteAccountAsync(userId);

        // Sign out
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        // If other sessions exist, switch to first one
        if (sessions.Count > 0)
        {
            var next = sessions[0];
            var user = await _auth.GetUserByIdAsync(next.UserId);
            if (user != null)
            {
                await SignInUser(user.Id, user.Email, user.DisplayName, user.Role);
                return Ok(new { redirect = "/mail/INBOX" });
            }
        }

        return Ok(new { redirect = "/login" });
    }

    [HttpGet("logout")]
    public async Task<IActionResult> Logout()
    {
        // Remove current account from sessions
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (int.TryParse(userIdStr, out var userId))
        {
            var sessions = GetSessions();
            sessions.RemoveAll(s => s.UserId == userId);
            SaveSessions(sessions);

            // If other sessions remain, switch to the first one
            if (sessions.Count > 0)
            {
                var next = sessions[0];
                var user = await _auth.GetUserByIdAsync(next.UserId);
                if (user != null)
                {
                    await SignInUser(user.Id, user.Email, user.DisplayName, user.Role);
                    return Redirect("/mail/INBOX");
                }
            }
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Redirect("/login");
    }

    // --- Helpers ---

    private async Task SignInUser(int userId, string email, string displayName, string role)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(ClaimTypes.Name, email),
            new(ClaimTypes.Email, email),
            new("DisplayName", displayName),
            new(ClaimTypes.Role, role)
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties { IsPersistent = true });
    }

    private List<SessionEntry> GetSessions()
    {
        var cookie = Request.Cookies[SessionsCookie];
        if (string.IsNullOrEmpty(cookie)) return new();
        try
        {
            var json = _protector.Unprotect(cookie);
            return JsonSerializer.Deserialize<List<SessionEntry>>(json) ?? new();
        }
        catch { return new(); }
    }

    private void SaveSessions(List<SessionEntry> sessions)
    {
        var json = JsonSerializer.Serialize(sessions);
        var encrypted = _protector.Protect(json);
        Response.Cookies.Append(SessionsCookie, encrypted, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Expires = DateTimeOffset.UtcNow.AddDays(30),
            Path = "/"
        });
    }

    private void AddSession(int userId, string email, string displayName, string role)
    {
        var sessions = GetSessions();
        sessions.RemoveAll(s => s.UserId == userId);
        sessions.Add(new SessionEntry(userId, email, displayName, role));
        SaveSessions(sessions);
    }

    public record ChangePasswordRequest(string NewPassword);
    private record SessionEntry(int UserId, string Email, string DisplayName, string Role);
}
