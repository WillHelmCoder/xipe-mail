using DnsClient;
using eMail.Auth;
using eMail.Core.Interfaces;
using eMail.Data;
using eMail.Imap;
using eMail.Mailstore;
using eMail.Smtp.Inbound;
using eMail.Smtp.Outbound;
using eMail.Smtp.Submission;
using Microsoft.EntityFrameworkCore;
using Serilog;
using SmtpServer;
using SmtpServer.Authentication;
using SmtpServer.Storage;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File("logs/daemon-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddSerilog();

    // Database — manual factory
    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
        ?? "Host=localhost;Database=email;Username=email;Password=email";
    if (!connectionString.Contains("Pooling=", StringComparison.OrdinalIgnoreCase))
        connectionString += ";Pooling=false";
    var dbFactory = new EmailDbContextFactory(connectionString);
    builder.Services.AddSingleton<IDbContextFactory<EmailDbContext>>(dbFactory);

    // Core services — singletons, each creates its own DbContext per operation
    builder.Services.AddSingleton<IAuthService>(new AuthService(dbFactory));
    builder.Services.AddSingleton<IMailStore>(sp =>
        new MaildirStore(
            dbFactory,
            sp.GetRequiredService<ILogger<MaildirStore>>(),
            builder.Configuration["Maildir:BasePath"] ?? "/data/mailboxes"));
    builder.Services.AddSingleton<IOutboundQueue>(new OutboundQueue(dbFactory));
    builder.Services.AddSingleton<ILookupClient>(new LookupClient());
    builder.Services.AddSingleton<IDnsService>(sp =>
        new eMail.Dns.DnsService(
            sp.GetRequiredService<ILookupClient>(),
            sp.GetRequiredService<ILogger<eMail.Dns.DnsService>>()));

    // SMTP Inbound (port 25)
    builder.Services.AddScoped<InboundMailboxFilter>();
    builder.Services.AddScoped<InboundMessageStore>();
    builder.Services.AddTransient<IMailboxFilterFactory>(sp => sp.GetRequiredService<InboundMailboxFilter>());
    builder.Services.AddTransient<IMessageStoreFactory>(sp => sp.GetRequiredService<InboundMessageStore>());

    var mailHostname = builder.Configuration["MailHostname"] ?? "mail.aidva.co";
    builder.Services.AddSingleton<ISmtpServerOptions>(sp =>
    {
        var options = new SmtpServerOptionsBuilder()
            .ServerName(mailHostname)
            .Port(25)
            .Build();
        return options;
    });
    builder.Services.AddHostedService<SmtpInboundService>();

    // SMTP Submission (port 587) — authenticated sending
    builder.Services.AddScoped<SubmissionAuthenticator>();
    builder.Services.AddScoped<SubmissionMessageStore>();
    builder.Services.AddHostedService<SmtpSubmissionService>();

    // IMAP Server (port 993)
    builder.Services.AddHostedService<ImapServer>();

    // SMTP Outbound delivery worker
    builder.Services.AddHostedService<DeliveryWorker>();

    var host = builder.Build();

    // Auto-create database schema
    {
        await using var db = dbFactory.CreateDbContext();
        try
        {
            await db.Database.MigrateAsync();
        }
        catch
        {
            await db.Database.EnsureCreatedAsync();
        }
    }

    Log.Information("eMail Daemon starting...");
    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "eMail Daemon terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
