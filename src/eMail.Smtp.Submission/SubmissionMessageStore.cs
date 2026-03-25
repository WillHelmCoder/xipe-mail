using System.Buffers;
using eMail.Core.Interfaces;
using eMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace eMail.Smtp.Submission;

public class SubmissionMessageStore : MessageStore, IMessageStoreFactory
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly IMailStore _mailStore;
    private readonly IOutboundQueue _outboundQueue;
    private readonly ILogger<SubmissionMessageStore> _logger;

    public SubmissionMessageStore(
        IDbContextFactory<EmailDbContext> dbFactory,
        IMailStore mailStore,
        IOutboundQueue outboundQueue,
        ILogger<SubmissionMessageStore> logger)
    {
        _dbFactory = dbFactory;
        _mailStore = mailStore;
        _outboundQueue = outboundQueue;
        _logger = logger;
    }

    public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken ct)
    {
        try
        {
            var fromAddress = transaction.From.AsAddress();
            var atIndex = fromAddress.LastIndexOf('@');
            var localPart = fromAddress[..atIndex].ToLowerInvariant();
            var domainName = fromAddress[(atIndex + 1)..].ToLowerInvariant();

            using var db = _dbFactory.CreateDbContext();
            var sender = db.Users
                .Include(u => u.Domain)
                .FirstOrDefault(u => u.LocalPart == localPart && u.Domain.Name == domainName);

            if (sender is null)
            {
                _logger.LogWarning("Submission from unknown sender: {From}", fromAddress);
                return Task.FromResult(new SmtpResponse(SmtpReplyCode.MailboxUnavailable, "Sender not found"));
            }

            var messageData = buffer.ToArray();
            var stream = new MemoryStream(messageData);

            // Save to Sent folder
            _mailStore.DeliverAsync(sender.Id, "Sent", stream, ct);

            // Enqueue for each recipient
            foreach (var recipient in transaction.To)
            {
                var toAddress = recipient.AsAddress();

                // Check if this is a local delivery
                var toAt = toAddress.LastIndexOf('@');
                var toLocal = toAddress[..toAt].ToLowerInvariant();
                var toDomain = toAddress[(toAt + 1)..].ToLowerInvariant();

                var localUser = db.Users
                    .Include(u => u.Domain)
                    .FirstOrDefault(u => u.LocalPart == toLocal && u.Domain.Name == toDomain);

                if (localUser != null)
                {
                    // Local delivery - deliver directly to inbox
                    stream.Position = 0;
                    _mailStore.DeliverAsync(localUser.Id, "INBOX", stream, ct);
                    _logger.LogInformation("Local delivery from {From} to {To}", fromAddress, toAddress);
                }
                else
                {
                    // Remote delivery - save file and enqueue
                    var outboundPath = Path.Combine("/data/outbound", $"{Guid.NewGuid()}.eml");
                    Directory.CreateDirectory("/data/outbound");
                    File.WriteAllBytes(outboundPath, messageData);
                    _outboundQueue.EnqueueAsync(fromAddress, toAddress, outboundPath, ct);
                    _logger.LogInformation("Enqueued outbound from {From} to {To}", fromAddress, toAddress);
                }
            }

            return Task.FromResult(SmtpResponse.Ok);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Submission processing failed");
            return Task.FromResult(new SmtpResponse(SmtpReplyCode.TransactionFailed, "Processing failed"));
        }
    }

    public IMessageStore CreateInstance(ISessionContext context) => this;
}
