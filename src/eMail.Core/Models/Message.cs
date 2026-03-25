namespace eMail.Core.Models;

[Flags]
public enum MessageFlags
{
    None = 0,
    Seen = 1,
    Answered = 2,
    Flagged = 4,
    Deleted = 8,
    Draft = 16,
    Recent = 32
}

public class Message
{
    public long Id { get; set; }
    public int MailboxId { get; set; }
    public Mailbox Mailbox { get; set; } = null!;
    public uint Uid { get; set; }
    public string MaildirFilename { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public MessageFlags Flags { get; set; }
    public DateTime InternalDate { get; set; } = DateTime.UtcNow;
    public string Subject { get; set; } = string.Empty;
    public string EnvelopeFrom { get; set; } = string.Empty;
    public string EnvelopeTo { get; set; } = string.Empty;
    public string MessageId { get; set; } = string.Empty;

    public string FlagsSuffix
    {
        get
        {
            var flags = new List<char>();
            if (Flags.HasFlag(MessageFlags.Draft)) flags.Add('D');
            if (Flags.HasFlag(MessageFlags.Flagged)) flags.Add('F');
            if (Flags.HasFlag(MessageFlags.Answered)) flags.Add('R');
            if (Flags.HasFlag(MessageFlags.Seen)) flags.Add('S');
            if (Flags.HasFlag(MessageFlags.Deleted)) flags.Add('T');
            return flags.Count > 0 ? $":2,{string.Concat(flags)}" : ":2,";
        }
    }
}
