namespace eMail.Core.Models;

public class Mailbox
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public string Name { get; set; } = "INBOX";
    public uint UidValidity { get; set; } = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public uint NextUid { get; set; } = 1;
    public int MessageCount { get; set; }
    public int UnseenCount { get; set; }
    public int RecentCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<Message> Messages { get; set; } = new();

    public static readonly string[] DefaultMailboxes = { "INBOX", "Sent", "Drafts", "Trash", "Junk" };
}
