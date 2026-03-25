using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmtpServer;

namespace eMail.Smtp.Inbound;

public class SmtpInboundService : BackgroundService
{
    private readonly SmtpServer.SmtpServer _smtpServer;
    private readonly ILogger<SmtpInboundService> _logger;

    public SmtpInboundService(
        ISmtpServerOptions options,
        IServiceProvider serviceProvider,
        ILogger<SmtpInboundService> logger)
    {
        _logger = logger;
        _smtpServer = new SmtpServer.SmtpServer(options, serviceProvider);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SMTP Inbound server starting on port 25");
        try
        {
            await _smtpServer.StartAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("SMTP Inbound server stopped");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "SMTP Inbound server crashed");
            throw;
        }
    }
}
