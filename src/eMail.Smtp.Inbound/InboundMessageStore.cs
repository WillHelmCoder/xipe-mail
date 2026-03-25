using System.Buffers;
using eMail.Core.Interfaces;
using eMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace eMail.Smtp.Inbound;

public class InboundMessageStore : MessageStore, IMessageStoreFactory
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly IMailStore _mailStore;
    private readonly ILogger<InboundMessageStore> _logger;

    public InboundMessageStore(IDbContextFactory<EmailDbContext> dbFactory, IMailStore mailStore, ILogger<InboundMessageStore> logger)
    {
        _dbFactory = dbFactory;
        _mailStore = mailStore;
        _logger = logger;
    }

    public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken ct)
    {
        try
        {
            var stream = new MemoryStream(buffer.ToArray());

            using var db = _dbFactory.CreateDbContext();
            foreach (var recipient in transaction.To)
            {
                var address = recipient.AsAddress();
                var atIndex = address.LastIndexOf('@');
                var localPart = address[..atIndex].ToLowerInvariant();
                var domainName = address[(atIndex + 1)..].ToLowerInvariant();

                var user = db.Users
                    .Include(u => u.Domain)
                    .FirstOrDefault(u => u.LocalPart == localPart && u.Domain.Name == domainName);

                if (user is null)
                {
                    _logger.LogWarning("User not found for delivery: {Address}", address);
                    continue;
                }

                stream.Position = 0;
                _mailStore.DeliverAsync(user.Id, "INBOX", stream, ct);
                _logger.LogInformation("Delivered inbound message to {Address}", address);
            }

            return Task.FromResult(SmtpResponse.Ok);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deliver inbound message");
            return Task.FromResult(new SmtpResponse(SmtpReplyCode.TransactionFailed, "Delivery failed"));
        }
    }

    public IMessageStore CreateInstance(ISessionContext context) => this;
}
