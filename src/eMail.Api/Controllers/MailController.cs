using System.Security.Claims;
using eMail.Api.Services;
using eMail.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace eMail.Api.Controllers;

[ApiController]
[Route("api/mail")]
[Authorize]
[IgnoreAntiforgeryToken]
public class MailController : ControllerBase
{
    private readonly MailService _mail;
    private readonly EmailDbContext _db;

    public MailController(MailService mail, EmailDbContext db)
    {
        _mail = mail;
        _db = db;
    }

    private int UserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
    private string UserEmail => User.FindFirstValue(ClaimTypes.Email) ?? "";

    [HttpGet("mailboxes")]
    public async Task<IActionResult> GetMailboxes(CancellationToken ct)
    {
        var mailboxes = await _mail.GetMailboxesAsync(UserId, ct);
        return Ok(mailboxes.Select(m => new { m.Name, m.MessageCount, m.UnseenCount }));
    }

    [HttpGet("messages/{folder}")]
    public async Task<IActionResult> GetMessages(string folder, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        var messages = await _mail.GetMessagesAsync(UserId, folder, page, ct: ct);
        return Ok(messages.Select(m => new
        {
            m.Uid, m.Subject, m.EnvelopeFrom, m.EnvelopeTo,
            m.InternalDate, Flags = (int)m.Flags
        }));
    }

    [HttpGet("message/{folder}/{uid:int}")]
    public async Task<IActionResult> GetMessage(string folder, int uid, CancellationToken ct)
    {
        var result = await _mail.GetMessageDetailAsync(UserId, folder, (uint)uid, ct);
        if (result is null) return NotFound();

        var (msg, html, text, atts) = result.Value;
        return Ok(new
        {
            msg.Uid, msg.Subject, msg.EnvelopeFrom, msg.EnvelopeTo,
            msg.InternalDate, Flags = (int)msg.Flags,
            BodyHtml = html, BodyText = text,
            Attachments = atts
        });
    }

    [HttpPost("send")]
    public async Task<IActionResult> Send([FromForm] string to, [FromForm] string? subject, [FromForm] string? body, List<IFormFile>? files, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(to)) return BadRequest("Recipient required");
        var recipients = to.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var bodyHtml = $"<p>{System.Net.WebUtility.HtmlEncode(body ?? "").Replace("\n", "<br/>")}</p>";
        await _mail.SendMessageAsync(UserId, UserEmail, recipients, subject ?? "", bodyHtml, files, ct);
        return Ok();
    }

    [HttpGet("attachment/{folder}/{uid:int}/{index:int}")]
    public async Task<IActionResult> DownloadAttachment(string folder, int uid, int index, CancellationToken ct)
    {
        var result = await _mail.GetAttachmentAsync(UserId, folder, (uint)uid, index, ct);
        if (result is null) return NotFound();
        var (fileName, contentType, data) = result.Value;
        return File(data, contentType, fileName);
    }

    [HttpPost("delete/{folder}/{uid:int}")]
    public async Task<IActionResult> Delete(string folder, int uid, CancellationToken ct)
    {
        await _mail.MoveToTrashAsync(UserId, folder, (uint)uid, ct);
        return Ok();
    }

    [HttpPost("flag/{folder}/{uid:int}")]
    public async Task<IActionResult> ToggleFlag(string folder, int uid, [FromQuery] int flag, CancellationToken ct)
    {
        await _mail.ToggleFlagAsync(UserId, folder, (uint)uid, (eMail.Core.Models.MessageFlags)flag, ct);
        return Ok();
    }

    [HttpGet("contacts")]
    public async Task<IActionResult> GetContacts(CancellationToken ct)
    {
        var email = UserEmail.ToLowerInvariant();
        var contacts = await _db.OutboundMessages
            .Where(m => m.FromAddress.ToLower() == email)
            .Select(m => m.ToAddress)
            .Distinct()
            .OrderBy(a => a)
            .Take(200)
            .ToListAsync(ct);
        return Ok(contacts);
    }

    [HttpGet("health")]
    [AllowAnonymous]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        try
        {
            var mailboxes = await _mail.GetMailboxesAsync(1, ct);
            return Ok(new { status = "ok", dbConnected = true, mailboxCount = mailboxes.Count });
        }
        catch (Exception ex)
        {
            return Ok(new { status = "error", dbConnected = false, error = ex.Message });
        }
    }

}
