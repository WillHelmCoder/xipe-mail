using eMail.Core.Models;

namespace eMail.Core.Interfaces;

public interface IAuthService
{
    Task<User?> AuthenticateAsync(string email, string password, CancellationToken ct = default);
    Task<User?> GetUserByIdAsync(int userId, CancellationToken ct = default);
    Task<User> RegisterAsync(string localPart, string domainName, string password, string displayName = "", CancellationToken ct = default);
    Task ChangePasswordAsync(int userId, string newPassword, CancellationToken ct = default);
    Task DeleteAccountAsync(int userId, CancellationToken ct = default);
    Task<bool> ValidateCredentialsAsync(string email, string password, CancellationToken ct = default);
}
