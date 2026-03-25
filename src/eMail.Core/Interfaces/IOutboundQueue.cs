using eMail.Core.Models;

namespace eMail.Core.Interfaces;

public interface IOutboundQueue
{
    Task EnqueueAsync(string from, string to, string messagePath, CancellationToken ct = default);
    Task<OutboundMessage?> DequeueAsync(CancellationToken ct = default);
    Task MarkSentAsync(long messageId, CancellationToken ct = default);
    Task MarkFailedAsync(long messageId, string error, CancellationToken ct = default);
    Task MarkDeferredAsync(long messageId, string error, TimeSpan retryAfter, CancellationToken ct = default);
    Task<List<OutboundMessage>> GetQueueStatusAsync(CancellationToken ct = default);
}
