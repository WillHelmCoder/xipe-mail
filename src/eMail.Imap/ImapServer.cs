using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using eMail.Core.Interfaces;
using eMail.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace eMail.Imap;

public class ImapServer : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<ImapServer> _logger;
    private readonly IConfiguration _config;
    private TcpListener? _listener;

    public ImapServer(IServiceProvider services, ILogger<ImapServer> logger, IConfiguration config)
    {
        _services = services;
        _logger = logger;
        _config = config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = _config.GetValue("Imap:Port", 993);
        var useTls = _config.GetValue("Imap:UseTls", true);

        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();

        _logger.LogInformation("IMAP server listening on port {Port} (TLS: {UseTls})", port, useTls);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(stoppingToken);
                _ = HandleClientAsync(client, useTls, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("IMAP server stopped");
        }
        finally
        {
            _listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, bool useTls, CancellationToken ct)
    {
        var remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        _logger.LogInformation("IMAP connection from {Remote}", remoteEndpoint);

        try
        {
            Stream stream = client.GetStream();

            if (useTls)
            {
                var certPath = _config["Imap:CertPath"] ?? "/etc/ssl/certs/mail.pem";
                var keyPath = _config["Imap:KeyPath"] ?? "/etc/ssl/private/mail.key";

                X509Certificate2 cert;
                if (File.Exists(keyPath))
                    cert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
                else
                    cert = new X509Certificate2(certPath);

                var sslStream = new SslStream(stream, false);
                await sslStream.AuthenticateAsServerAsync(cert, false, System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, false);
                stream = sslStream;
            }

            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<EmailDbContext>();
            var mailStore = scope.ServiceProvider.GetRequiredService<IMailStore>();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthService>();

            var session = new ImapSession(stream, db, mailStore, auth, _logger, ct);
            await session.RunAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IMAP session error for {Remote}", remoteEndpoint);
        }
        finally
        {
            client.Close();
        }
    }
}
