namespace eMail.Core.Models;

public enum OutboundStatus
{
    Pending,
    Sending,
    Sent,
    Failed,
    Deferred
}

public class OutboundMessage
{
    public long Id { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string ToAddress { get; set; } = string.Empty;
    public string MessagePath { get; set; } = string.Empty;
    public OutboundStatus Status { get; set; } = OutboundStatus.Pending;
    public int RetryCount { get; set; }
    public DateTime? NextRetryAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SentAt { get; set; }
}
