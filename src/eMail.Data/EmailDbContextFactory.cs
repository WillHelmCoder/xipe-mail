using Microsoft.EntityFrameworkCore;

namespace eMail.Data;

/// <summary>
/// Creates independent DbContext instances, each with its own options
/// to prevent EF Core internal service provider caching from sharing connections.
/// </summary>
public class EmailDbContextFactory : IDbContextFactory<EmailDbContext>
{
    private readonly string _connectionString;

    public EmailDbContextFactory(string connectionString)
    {
        _connectionString = connectionString;
    }

    public EmailDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<EmailDbContext>()
            .UseNpgsql(_connectionString)
            .EnableServiceProviderCaching(false)
            .Options;
        return new EmailDbContext(options);
    }
}
