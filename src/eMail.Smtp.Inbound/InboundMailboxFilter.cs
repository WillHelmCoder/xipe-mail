using eMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Storage;

namespace eMail.Smtp.Inbound;

public class InboundMailboxFilter : IMailboxFilter, IMailboxFilterFactory
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly ILogger<InboundMailboxFilter> _logger;

    public InboundMailboxFilter(IDbContextFactory<EmailDbContext> dbFactory, ILogger<InboundMailboxFilter> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox from, int size, CancellationToken ct)
    {
        _logger.LogInformation("SMTP MAIL FROM: {From}", from.AsAddress());
        return Task.FromResult(true);
    }

    public async Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken ct)
    {
        var address = to.AsAddress();
        _logger.LogInformation("SMTP RCPT TO: {To}", address);

        var atIndex = address.LastIndexOf('@');
        if (atIndex < 1) return false;

        var localPart = address[..atIndex].ToLowerInvariant();
        var domainName = address[(atIndex + 1)..].ToLowerInvariant();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // Check if domain is ours
        var domain = await db.Domains.FirstOrDefaultAsync(d => d.Name == domainName, ct);
        if (domain is null)
        {
            _logger.LogWarning("Rejecting mail for unknown domain: {Domain}", domainName);
            return false;
        }

        // Check if user exists
        var userExists = await db.Users.AnyAsync(
            u => u.LocalPart == localPart && u.DomainId == domain.Id && u.IsActive, ct);

        if (!userExists)
        {
            _logger.LogWarning("Rejecting mail for unknown user: {Address}", address);
            return false;
        }

        return true;
    }

    public IMailboxFilter CreateInstance(ISessionContext context) => this;
}
