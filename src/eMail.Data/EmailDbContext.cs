using eMail.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace eMail.Data;

public class EmailDbContext : DbContext
{
    public EmailDbContext(DbContextOptions<EmailDbContext> options) : base(options) { }

    public DbSet<Domain> Domains => Set<Domain>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Mailbox> Mailboxes => Set<Mailbox>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<OutboundMessage> OutboundMessages => Set<OutboundMessage>();
    public DbSet<DeliveryLog> DeliveryLogs => Set<DeliveryLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Domain>(e =>
        {
            e.HasIndex(d => d.Name).IsUnique();
            e.Property(d => d.Name).HasMaxLength(253);
            e.Property(d => d.DkimPrivateKey).HasColumnType("text");
            e.Property(d => d.DkimPublicKey).HasColumnType("text");
            e.Property(d => d.DkimSelector).HasMaxLength(63);
        });

        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(u => new { u.LocalPart, u.DomainId }).IsUnique();
            e.Property(u => u.LocalPart).HasMaxLength(64);
            e.Property(u => u.PasswordHash).HasMaxLength(256);
            e.Property(u => u.DisplayName).HasMaxLength(256);
            e.Property(u => u.Role).HasMaxLength(16);
            e.HasOne(u => u.Domain).WithMany(d => d.Users).HasForeignKey(u => u.DomainId);
        });

        modelBuilder.Entity<Mailbox>(e =>
        {
            e.HasIndex(m => new { m.UserId, m.Name }).IsUnique();
            e.Property(m => m.Name).HasMaxLength(256);
            e.HasOne(m => m.User).WithMany(u => u.Mailboxes).HasForeignKey(m => m.UserId);
        });

        modelBuilder.Entity<Message>(e =>
        {
            e.HasIndex(m => new { m.MailboxId, m.Uid }).IsUnique();
            e.HasIndex(m => m.InternalDate);
            e.Property(m => m.MaildirFilename).HasMaxLength(512);
            e.Property(m => m.Subject).HasMaxLength(998);
            e.Property(m => m.EnvelopeFrom).HasMaxLength(320);
            e.Property(m => m.EnvelopeTo).HasMaxLength(320);
            e.Property(m => m.MessageId).HasMaxLength(512);
            e.HasOne(m => m.Mailbox).WithMany(mb => mb.Messages).HasForeignKey(m => m.MailboxId);
        });

        modelBuilder.Entity<OutboundMessage>(e =>
        {
            e.HasIndex(o => new { o.Status, o.NextRetryAt });
            e.Property(o => o.FromAddress).HasMaxLength(320);
            e.Property(o => o.ToAddress).HasMaxLength(320);
            e.Property(o => o.MessagePath).HasMaxLength(1024);
            e.Property(o => o.LastError).HasMaxLength(2048);
        });

        modelBuilder.Entity<DeliveryLog>(e =>
        {
            e.HasIndex(d => d.OutboundMessageId);
            e.Property(d => d.RemoteHost).HasMaxLength(253);
            e.Property(d => d.SmtpResponse).HasMaxLength(2048);
            e.HasOne(d => d.OutboundMessage).WithMany().HasForeignKey(d => d.OutboundMessageId);
        });
    }
}
