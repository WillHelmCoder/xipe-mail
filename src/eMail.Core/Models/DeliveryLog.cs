namespace eMail.Core.Models;

public class DeliveryLog
{
    public long Id { get; set; }
    public long OutboundMessageId { get; set; }
    public OutboundMessage OutboundMessage { get; set; } = null!;
    public string RemoteHost { get; set; } = string.Empty;
    public int SmtpStatusCode { get; set; }
    public string SmtpResponse { get; set; } = string.Empty;
    public DateTime AttemptedAt { get; set; } = DateTime.UtcNow;
}
