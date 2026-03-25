namespace eMail.Core.Models;

public class User
{
    public int Id { get; set; }
    public string LocalPart { get; set; } = string.Empty;
    public int DomainId { get; set; }
    public Domain Domain { get; set; } = null!;
    public string PasswordHash { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Role { get; set; } = "user"; // "admin" | "user"
    public long QuotaBytes { get; set; } = 104_857_600; // 100 MB
    public long UsedBytes { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<Mailbox> Mailboxes { get; set; } = new();

    public string Email => $"{LocalPart}@{Domain.Name}";
}
