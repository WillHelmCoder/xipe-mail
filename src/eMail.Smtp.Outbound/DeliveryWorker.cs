using eMail.Core.Interfaces;
using eMail.Core.Models;
using eMail.Data;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace eMail.Smtp.Outbound;

public class SmtpRelayOptions
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public bool UseTls { get; set; } = true;
}

public class DeliveryWorker : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<DeliveryWorker> _logger;
    private readonly SmtpRelayOptions _relay;
    private readonly string _heloHostname;

    private static readonly TimeSpan[] RetryIntervals =
    {
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(4),
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(24)
    };

    public DeliveryWorker(IServiceProvider services, ILogger<DeliveryWorker> logger, IConfiguration configuration)
    {
        _services = services;
        _logger = logger;

        var section = configuration.GetSection("SmtpRelay");
        _heloHostname = configuration["MailHostname"] ?? System.Net.Dns.GetHostName();

        _relay = new SmtpRelayOptions
        {
            Enabled = string.Equals(section["Enabled"], "true", StringComparison.OrdinalIgnoreCase),
            Host = section["Host"] ?? "",
            Port = int.TryParse(section["Port"], out var p) ? p : 587,
            Username = section["Username"] ?? "",
            Password = section["Password"] ?? "",
            UseTls = !string.Equals(section["UseTls"], "false", StringComparison.OrdinalIgnoreCase)
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Delivery worker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var queue = _services.GetRequiredService<IOutboundQueue>();
                var dnsService = _services.GetRequiredService<IDnsService>();
                var dbFactory = _services.GetRequiredService<IDbContextFactory<EmailDbContext>>();

                var message = await queue.DequeueAsync(stoppingToken);
                if (message is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                await DeliverMessageAsync(message, queue, dnsService, dbFactory, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Delivery worker error");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    private async Task DeliverMessageAsync(
        OutboundMessage outbound,
        IOutboundQueue queue,
        IDnsService dnsService,
        IDbContextFactory<EmailDbContext> dbFactory,
        CancellationToken ct)
    {
        _logger.LogInformation("Delivering message {Id} from {From} to {To}",
            outbound.Id, outbound.FromAddress, outbound.ToAddress);

        try
        {
            // Load and DKIM sign the message
            var mimeMessage = MimeMessage.Load(outbound.MessagePath);

            var senderDomain = outbound.FromAddress.Split('@').Last().ToLowerInvariant();
            Domain? domain;
            using (var db = dbFactory.CreateDbContext())
            {
                domain = db.Domains.FirstOrDefault(d => d.Name == senderDomain);
            }

            if (domain?.DkimPrivateKey is { Length: > 0 })
            {
                DkimSigningHelper.SignMessage(mimeMessage, domain.Name, domain.DkimSelector, domain.DkimPrivateKey);
                _logger.LogInformation("DKIM signed message for {Domain}", domain.Name);
            }

            if (_relay.Enabled)
            {
                await DeliverViaRelayAsync(outbound, mimeMessage, queue, dbFactory, ct);
            }
            else
            {
                await DeliverDirectAsync(outbound, mimeMessage, queue, dnsService, dbFactory, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deliver message {Id}", outbound.Id);
            var retryIndex = Math.Min(outbound.RetryCount, RetryIntervals.Length - 1);
            await queue.MarkDeferredAsync(outbound.Id, ex.Message, RetryIntervals[retryIndex], ct);
        }
    }

    private async Task DeliverViaRelayAsync(
        OutboundMessage outbound,
        MimeMessage mimeMessage,
        IOutboundQueue queue,
        IDbContextFactory<EmailDbContext> dbFactory,
        CancellationToken ct)
    {
        _logger.LogInformation("Delivering message {Id} via relay {Host}:{Port}",
            outbound.Id, _relay.Host, _relay.Port);

        using var client = new SmtpClient();
        var tlsOption = _relay.UseTls ? SecureSocketOptions.StartTls : SecureSocketOptions.StartTlsWhenAvailable;
        await client.ConnectAsync(_relay.Host, _relay.Port, tlsOption, ct);

        if (!string.IsNullOrEmpty(_relay.Username))
        {
            await client.AuthenticateAsync(_relay.Username, _relay.Password, ct);
        }

        await client.SendAsync(mimeMessage, ct);
        await client.DisconnectAsync(true, ct);

        await queue.MarkSentAsync(outbound.Id, ct);
        LogDelivery(dbFactory, outbound.Id, _relay.Host, 250, "OK (relay)");
        _logger.LogInformation("Message {Id} delivered via relay {Host}", outbound.Id, _relay.Host);
    }

    private async Task DeliverDirectAsync(
        OutboundMessage outbound,
        MimeMessage mimeMessage,
        IOutboundQueue queue,
        IDnsService dnsService,
        IDbContextFactory<EmailDbContext> dbFactory,
        CancellationToken ct)
    {
        var recipientDomain = outbound.ToAddress.Split('@').Last();
        var mxRecords = await dnsService.ResolveMxAsync(recipientDomain, ct);

        if (mxRecords.Count == 0)
        {
            await queue.MarkFailedAsync(outbound.Id, $"No MX records for {recipientDomain}", ct);
            LogDelivery(dbFactory, outbound.Id, recipientDomain, 550, "No MX records");
            return;
        }

        Exception? lastException = null;
        foreach (var mx in mxRecords)
        {
            try
            {
                using var client = new SmtpClient();
                client.LocalDomain = _heloHostname;
                await client.ConnectAsync(mx.Host, 25, SecureSocketOptions.StartTlsWhenAvailable, ct);
                await client.SendAsync(mimeMessage, ct);
                await client.DisconnectAsync(true, ct);

                await queue.MarkSentAsync(outbound.Id, ct);
                LogDelivery(dbFactory, outbound.Id, mx.Host, 250, "OK");

                _logger.LogInformation("Message {Id} delivered via {MX}", outbound.Id, mx.Host);
                return;
            }
            catch (Exception ex)
            {
                lastException = ex;
                _logger.LogWarning(ex, "Failed to deliver via {MX}, trying next", mx.Host);
                LogDelivery(dbFactory, outbound.Id, mx.Host, 0, ex.Message);
            }
        }

        var retryIndex = Math.Min(outbound.RetryCount, RetryIntervals.Length - 1);
        var retryAfter = RetryIntervals[retryIndex];
        await queue.MarkDeferredAsync(outbound.Id, lastException?.Message ?? "All MX failed", retryAfter, ct);
    }

    private static void LogDelivery(IDbContextFactory<EmailDbContext> dbFactory, long outboundId, string host, int statusCode, string response)
    {
        using var db = dbFactory.CreateDbContext();
        db.DeliveryLogs.Add(new DeliveryLog
        {
            OutboundMessageId = outboundId,
            RemoteHost = host,
            SmtpStatusCode = statusCode,
            SmtpResponse = response.Length > 2048 ? response[..2048] : response
        });
        db.SaveChanges();
    }
}
