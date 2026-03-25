using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.Authentication;
using SmtpServer.Storage;

namespace eMail.Smtp.Submission;

public class SmtpSubmissionService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SmtpSubmissionService> _logger;
    private readonly string _hostname;

    public SmtpSubmissionService(
        IServiceProvider serviceProvider,
        ILogger<SmtpSubmissionService> logger,
        IConfiguration configuration)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _hostname = configuration["MailHostname"] ?? "localhost";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SMTP Submission server starting on port 587");
        try
        {
            var options = new SmtpServerOptionsBuilder()
                .ServerName(_hostname)
                .Port(587)
                .Build();

            var wrappedProvider = new SubmissionServiceProvider(_serviceProvider);
            var smtpServer = new SmtpServer.SmtpServer(options, wrappedProvider);
            await smtpServer.StartAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("SMTP Submission server stopped");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "SMTP Submission server crashed");
            throw;
        }
    }

    /// <summary>
    /// Wraps the main service provider so SmtpServer resolves submission-specific
    /// factories instead of the inbound ones from the main DI container.
    /// </summary>
    private class SubmissionServiceProvider : IServiceProvider
    {
        private readonly IServiceProvider _inner;

        public SubmissionServiceProvider(IServiceProvider inner) => _inner = inner;

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceScopeFactory))
                return new SubmissionScopeFactory(_inner.GetRequiredService<IServiceScopeFactory>());

            return _inner.GetService(serviceType);
        }
    }

    private class SubmissionScopeFactory : IServiceScopeFactory
    {
        private readonly IServiceScopeFactory _inner;
        public SubmissionScopeFactory(IServiceScopeFactory inner) => _inner = inner;

        public IServiceScope CreateScope() => new SubmissionScope(_inner.CreateScope());
    }

    private class SubmissionScope : IServiceScope
    {
        private readonly IServiceScope _inner;
        public SubmissionScope(IServiceScope inner) => _inner = inner;
        public IServiceProvider ServiceProvider => new SubmissionScopedProvider(_inner.ServiceProvider);
        public void Dispose() => _inner.Dispose();
    }

    private class SubmissionScopedProvider : IServiceProvider
    {
        private readonly IServiceProvider _inner;
        public SubmissionScopedProvider(IServiceProvider inner) => _inner = inner;

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IUserAuthenticatorFactory))
                return _inner.GetRequiredService<SubmissionAuthenticator>();

            if (serviceType == typeof(IMessageStoreFactory))
                return _inner.GetRequiredService<SubmissionMessageStore>();

            if (serviceType == typeof(IMailboxFilterFactory))
                return new AcceptAllMailboxFilter();

            return _inner.GetService(serviceType);
        }
    }

    private class AcceptAllMailboxFilter : IMailboxFilter, IMailboxFilterFactory
    {
        public Task<bool> CanAcceptFromAsync(ISessionContext context, SmtpServer.Mail.IMailbox @from, int size, CancellationToken ct)
            => Task.FromResult(true);

        public Task<bool> CanDeliverToAsync(ISessionContext context, SmtpServer.Mail.IMailbox to, SmtpServer.Mail.IMailbox @from, CancellationToken ct)
            => Task.FromResult(true);

        public IMailboxFilter CreateInstance(ISessionContext context) => this;
    }
}
