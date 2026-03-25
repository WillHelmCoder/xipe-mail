using System.Security.Claims;
using DnsClient;
using eMail.Auth;
using eMail.Core.Interfaces;
using eMail.Data;
using eMail.Mailstore;
using eMail.Api.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File("logs/api-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSerilog();

// Database
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Host=localhost;Database=email;Username=email;Password=email";
if (!connectionString.Contains("Pooling=", StringComparison.OrdinalIgnoreCase))
    connectionString += ";Pooling=false";
var dbFactory = new EmailDbContextFactory(connectionString);
builder.Services.AddSingleton<IDbContextFactory<EmailDbContext>>(dbFactory);
builder.Services.AddScoped(_ => dbFactory.CreateDbContext());

// Core services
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
builder.Services.AddSingleton<MailService>();

// Shared Data Protection (same keys as eMail.Web)
var keyPath = builder.Configuration["DataProtection:KeyPath"] ?? "/data/keys";
Directory.CreateDirectory(keyPath);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyPath))
    .SetApplicationName("eMail");

// Cookie auth (for direct browser/curl testing)
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = ".eMail.Auth";
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = 401;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddControllers();

var app = builder.Build();

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
        | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
});

app.UseAuthentication();

// Internal auth from Blazor frontend (localhost only, before authorization)
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        var userId = context.Request.Headers["X-User-Id"].FirstOrDefault();
        if (userId != null)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            var email = context.Request.Headers["X-User-Email"].FirstOrDefault();
            if (email != null) claims.Add(new(ClaimTypes.Email, email));
            var role = context.Request.Headers["X-User-Role"].FirstOrDefault();
            if (role != null) claims.Add(new(ClaimTypes.Role, role));
            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Internal"));
        }
    }
    await next();
});

app.UseAuthorization();
app.MapControllers();

// Auto-create database schema
{
    await using var db = dbFactory.CreateDbContext();
    try { await db.Database.MigrateAsync(); }
    catch { await db.Database.EnsureCreatedAsync(); }
}

Log.Information("eMail API starting on port 5100...");
await app.RunAsync();
