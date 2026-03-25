namespace eMail.Core.Models;

public class Domain
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DkimPrivateKey { get; set; } = string.Empty;
    public string DkimPublicKey { get; set; } = string.Empty;
    public string DkimSelector { get; set; } = "default";
    public bool RegistrationOpen { get; set; }
    public long QuotaBytes { get; set; } = 1_073_741_824; // 1 GB
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<User> Users { get; set; } = new();
}
