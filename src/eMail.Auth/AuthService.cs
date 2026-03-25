using System.Security.Cryptography;
using eMail.Core.Interfaces;
using eMail.Core.Models;
using eMail.Data;
using Konscious.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace eMail.Auth;

public class AuthService : IAuthService
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;

    public AuthService(IDbContextFactory<EmailDbContext> dbFactory) => _dbFactory = dbFactory;

    public async Task<User?> AuthenticateAsync(string email, string password, CancellationToken ct = default)
    {
        if (!await ValidateCredentialsAsync(email, password, ct))
            return null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (localPart, domainName) = ParseEmail(email);
        return await db.Users
            .Include(u => u.Domain)
            .Include(u => u.Mailboxes)
            .FirstOrDefaultAsync(u => u.LocalPart == localPart && u.Domain.Name == domainName && u.IsActive, ct);
    }

    public async Task<User?> GetUserByIdAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Users
            .Include(u => u.Domain)
            .FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
    }

    public async Task<User> RegisterAsync(string localPart, string domainName, string password, string displayName = "", CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var domain = await db.Domains.FirstOrDefaultAsync(d => d.Name == domainName, ct)
            ?? throw new InvalidOperationException($"Domain '{domainName}' not found");

        if (!domain.RegistrationOpen)
            throw new InvalidOperationException($"Registration is closed for domain '{domainName}'");

        var exists = await db.Users.AnyAsync(u => u.LocalPart == localPart && u.DomainId == domain.Id, ct);
        if (exists)
            throw new InvalidOperationException($"User '{localPart}@{domainName}' already exists");

        var user = new User
        {
            LocalPart = localPart.ToLowerInvariant(),
            DomainId = domain.Id,
            PasswordHash = HashPassword(password),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? localPart : displayName,
            Role = "user"
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        // Create default mailboxes
        foreach (var name in Mailbox.DefaultMailboxes)
        {
            db.Mailboxes.Add(new Mailbox
            {
                UserId = user.Id,
                Name = name
            });
        }
        await db.SaveChangesAsync(ct);

        user = await db.Users
            .Include(u => u.Domain)
            .Include(u => u.Mailboxes)
            .FirstAsync(u => u.Id == user.Id, ct);

        return user;
    }

    public async Task ChangePasswordAsync(int userId, string newPassword, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.FindAsync([userId], ct)
            ?? throw new InvalidOperationException("User not found");
        user.PasswordHash = HashPassword(newPassword);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAccountAsync(int userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users
            .Include(u => u.Mailboxes).ThenInclude(m => m.Messages)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user == null) return;
        db.Users.Remove(user);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> ValidateCredentialsAsync(string email, string password, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (localPart, domainName) = ParseEmail(email);
        var user = await db.Users
            .Include(u => u.Domain)
            .FirstOrDefaultAsync(u => u.LocalPart == localPart && u.Domain.Name == domainName && u.IsActive, ct);

        if (user is null) return false;
        return VerifyPassword(password, user.PasswordHash);
    }

    private static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var argon2 = new Argon2id(System.Text.Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            DegreeOfParallelism = 4,
            MemorySize = 65536, // 64 MB
            Iterations = 3
        };
        var hash = argon2.GetBytes(32);
        return $"$argon2id$v=19$m=65536,t=3,p=4${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPassword(string password, string hashString)
    {
        var parts = hashString.Split('$');
        if (parts.Length != 6) return false;

        var salt = Convert.FromBase64String(parts[4]);
        var expectedHash = Convert.FromBase64String(parts[5]);

        var argon2 = new Argon2id(System.Text.Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            DegreeOfParallelism = 4,
            MemorySize = 65536,
            Iterations = 3
        };
        var computedHash = argon2.GetBytes(32);
        return CryptographicOperations.FixedTimeEquals(computedHash, expectedHash);
    }

    private static (string localPart, string domain) ParseEmail(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 1) throw new ArgumentException("Invalid email address", nameof(email));
        return (email[..at].ToLowerInvariant(), email[(at + 1)..].ToLowerInvariant());
    }
}
