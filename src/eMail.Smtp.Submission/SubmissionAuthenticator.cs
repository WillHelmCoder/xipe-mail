using eMail.Core.Interfaces;
using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.Authentication;

namespace eMail.Smtp.Submission;

public class SubmissionAuthenticator : IUserAuthenticator, IUserAuthenticatorFactory
{
    private readonly IAuthService _auth;
    private readonly ILogger<SubmissionAuthenticator> _logger;

    public SubmissionAuthenticator(IAuthService auth, ILogger<SubmissionAuthenticator> logger)
    {
        _auth = auth;
        _logger = logger;
    }

    public async Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken ct)
    {
        _logger.LogInformation("SMTP AUTH attempt for {User}", user);
        var result = await _auth.ValidateCredentialsAsync(user, password, ct);
        if (!result)
            _logger.LogWarning("SMTP AUTH failed for {User}", user);
        return result;
    }

    public IUserAuthenticator CreateInstance(ISessionContext context) => this;
}
