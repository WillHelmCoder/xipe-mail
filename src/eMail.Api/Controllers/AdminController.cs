using eMail.Core.Interfaces;
using eMail.Core.Models;
using eMail.Data;
using eMail.Smtp.Outbound;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace eMail.Api.Controllers;

[ApiController]
[Route("api/admin")]
[Authorize(Roles = "admin")]
public class AdminController : ControllerBase
{
    private readonly EmailDbContext _db;
    private readonly IDnsService _dnsService;
    private readonly IAuthService _authService;
    private readonly IOutboundQueue _outboundQueue;

    public AdminController(EmailDbContext db, IDnsService dnsService, IAuthService authService, IOutboundQueue outboundQueue)
    {
        _db = db;
        _dnsService = dnsService;
        _authService = authService;
        _outboundQueue = outboundQueue;
    }

    // === Domains ===

    [HttpGet("domains")]
    public async Task<IActionResult> GetDomains()
    {
        var domains = await _db.Domains
            .Select(d => new { d.Id, d.Name, d.DkimSelector, d.RegistrationOpen, d.QuotaBytes, d.CreatedAt, UserCount = d.Users.Count })
            .ToListAsync();
        return Ok(domains);
    }

    [HttpPost("domains")]
    public async Task<IActionResult> CreateDomain([FromBody] CreateDomainRequest request)
    {
        if (await _db.Domains.AnyAsync(d => d.Name == request.DomainName))
            return Conflict(new { error = "Domain already exists" });

        var (privateKey, publicKey) = DkimSigningHelper.GenerateKeyPair();

        var domain = new Domain
        {
            Name = request.DomainName.ToLowerInvariant(),
            RegistrationOpen = request.RegistrationOpen,
            DkimPrivateKey = privateKey,
            DkimPublicKey = publicKey,
            DkimSelector = "default"
        };

        _db.Domains.Add(domain);
        await _db.SaveChangesAsync();

        return Ok(new
        {
            domain.Id,
            domain.Name,
            DnsRecords = new
            {
                MX = $"{domain.Name} MX 10 mail.{domain.Name}",
                SPF = $"{domain.Name} TXT \"v=spf1 ip4:<YOUR_SERVER_IP> -all\"",
                DKIM = $"{domain.DkimSelector}._domainkey.{domain.Name} TXT \"v=DKIM1; k=rsa; p={publicKey}\"",
                DMARC = $"_dmarc.{domain.Name} TXT \"v=DMARC1; p=quarantine; rua=mailto:postmaster@{domain.Name}\""
            }
        });
    }

    [HttpDelete("domains/{id}")]
    public async Task<IActionResult> DeleteDomain(int id)
    {
        var domain = await _db.Domains.FindAsync(id);
        if (domain is null) return NotFound();

        var hasUsers = await _db.Users.AnyAsync(u => u.DomainId == id);
        if (hasUsers)
            return BadRequest(new { error = "Cannot delete domain with existing users" });

        _db.Domains.Remove(domain);
        await _db.SaveChangesAsync();
        return Ok(new { message = "Domain deleted" });
    }

    [HttpPost("domains/{id}/dkim")]
    public async Task<IActionResult> RegenerateDkim(int id)
    {
        var domain = await _db.Domains.FindAsync(id);
        if (domain is null) return NotFound();

        var (privateKey, publicKey) = DkimSigningHelper.GenerateKeyPair();
        domain.DkimPrivateKey = privateKey;
        domain.DkimPublicKey = publicKey;
        await _db.SaveChangesAsync();

        return Ok(new
        {
            DkimRecord = $"{domain.DkimSelector}._domainkey.{domain.Name} TXT \"v=DKIM1; k=rsa; p={publicKey}\""
        });
    }

    [HttpGet("domains/{id}/dns")]
    public async Task<IActionResult> VerifyDns(int id, [FromQuery] string? serverIp)
    {
        var domain = await _db.Domains.FindAsync(id);
        if (domain is null) return NotFound();

        var ip = serverIp ?? "0.0.0.0";
        var result = await _dnsService.VerifyDomainDnsAsync(domain.Name, ip, domain.DkimSelector, domain.DkimPublicKey);

        return Ok(new
        {
            result.MxValid,
            result.SpfValid,
            result.DkimValid,
            result.DmarcValid,
            AllValid = result.MxValid && result.SpfValid && result.DkimValid && result.DmarcValid,
            result.Issues
        });
    }

    // === Users ===

    [HttpGet("users")]
    public async Task<IActionResult> GetUsers([FromQuery] int? domainId)
    {
        var query = _db.Users.Include(u => u.Domain).AsQueryable();
        if (domainId.HasValue)
            query = query.Where(u => u.DomainId == domainId.Value);

        var users = await query.Select(u => new
        {
            u.Id,
            Email = u.LocalPart + "@" + u.Domain.Name,
            u.DisplayName,
            u.Role,
            u.IsActive,
            u.QuotaBytes,
            u.UsedBytes,
            u.CreatedAt
        }).ToListAsync();

        return Ok(users);
    }

    [HttpPost("users")]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest request)
    {
        try
        {
            var user = await _authService.RegisterAsync(request.LocalPart, request.DomainName, request.Password, request.DisplayName);
            return Ok(new { user.Id, Email = $"{user.LocalPart}@{request.DomainName}" });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("users/{id}")]
    public async Task<IActionResult> DeleteUser(int id)
    {
        var user = await _db.Users.FindAsync(id);
        if (user is null) return NotFound();

        user.IsActive = false;
        await _db.SaveChangesAsync();
        return Ok(new { message = "User deactivated" });
    }

    // === Queue ===

    [HttpGet("queue")]
    public async Task<IActionResult> GetQueue()
    {
        var messages = await _outboundQueue.GetQueueStatusAsync();
        return Ok(messages.Select(m => new
        {
            m.Id,
            m.FromAddress,
            m.ToAddress,
            Status = m.Status.ToString(),
            m.RetryCount,
            m.NextRetryAt,
            m.LastError,
            m.CreatedAt
        }));
    }

    // === Stats ===

    [HttpGet("stats")]
    public async Task<IActionResult> GetStats()
    {
        return Ok(new
        {
            TotalDomains = await _db.Domains.CountAsync(),
            TotalUsers = await _db.Users.CountAsync(u => u.IsActive),
            TotalMessages = await _db.Messages.CountAsync(),
            QueuePending = await _db.OutboundMessages.CountAsync(m => m.Status == OutboundStatus.Pending || m.Status == OutboundStatus.Deferred),
            QueueFailed = await _db.OutboundMessages.CountAsync(m => m.Status == OutboundStatus.Failed),
            QueueSent = await _db.OutboundMessages.CountAsync(m => m.Status == OutboundStatus.Sent)
        });
    }
}

public record CreateDomainRequest(string DomainName, bool RegistrationOpen = true);
public record CreateUserRequest(string LocalPart, string DomainName, string Password, string DisplayName = "");
