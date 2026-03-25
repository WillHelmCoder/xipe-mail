using eMail.Core.Interfaces;
using eMail.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace eMail.Data;

public class OutboundQueue : IOutboundQueue
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;

    public OutboundQueue(IDbContextFactory<EmailDbContext> dbFactory) => _dbFactory = dbFactory;

    public Task EnqueueAsync(string from, string to, string messagePath, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        db.OutboundMessages.Add(new OutboundMessage
        {
            FromAddress = from,
            ToAddress = to,
            MessagePath = messagePath,
            Status = OutboundStatus.Pending,
            NextRetryAt = DateTime.UtcNow
        });
        db.SaveChanges();
        return Task.CompletedTask;
    }

    public Task<OutboundMessage?> DequeueAsync(CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var msg = db.OutboundMessages
            .FromSqlRaw("""
                SELECT * FROM "OutboundMessages"
                WHERE "Status" IN (0, 4) AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= NOW())
                ORDER BY "CreatedAt"
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .FirstOrDefault();

        if (msg is null) return Task.FromResult<OutboundMessage?>(null);

        msg.Status = OutboundStatus.Sending;
        db.SaveChanges();
        return Task.FromResult<OutboundMessage?>(msg);
    }

    public Task MarkSentAsync(long messageId, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var msg = db.OutboundMessages.Find(messageId);
        if (msg is null) return Task.CompletedTask;
        msg.Status = OutboundStatus.Sent;
        msg.SentAt = DateTime.UtcNow;
        db.SaveChanges();
        return Task.CompletedTask;
    }

    public Task MarkFailedAsync(long messageId, string error, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var msg = db.OutboundMessages.Find(messageId);
        if (msg is null) return Task.CompletedTask;
        msg.Status = OutboundStatus.Failed;
        msg.LastError = error;
        db.SaveChanges();
        return Task.CompletedTask;
    }

    public Task MarkDeferredAsync(long messageId, string error, TimeSpan retryAfter, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var msg = db.OutboundMessages.Find(messageId);
        if (msg is null) return Task.CompletedTask;

        msg.RetryCount++;
        msg.LastError = error;
        msg.NextRetryAt = DateTime.UtcNow.Add(retryAfter);

        // After 72 hours total, mark as failed
        if (msg.CreatedAt.AddHours(72) < DateTime.UtcNow)
        {
            msg.Status = OutboundStatus.Failed;
        }
        else
        {
            msg.Status = OutboundStatus.Deferred;
        }

        db.SaveChanges();
        return Task.CompletedTask;
    }

    public Task<List<OutboundMessage>> GetQueueStatusAsync(CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var result = db.OutboundMessages
            .Where(m => m.Status != OutboundStatus.Sent)
            .OrderByDescending(m => m.CreatedAt)
            .Take(100)
            .ToList();
        return Task.FromResult(result);
    }
}
