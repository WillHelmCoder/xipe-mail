using eMail.Core.Interfaces;
using eMail.Core.Models;
using eMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace eMail.Mailstore;

public class MaildirStore : IMailStore
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly ILogger<MaildirStore> _logger;
    private readonly string _basePath;
    private static long _deliveryCounter;

    public MaildirStore(IDbContextFactory<EmailDbContext> dbFactory, ILogger<MaildirStore> logger, string basePath = "/data/mailboxes")
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _basePath = basePath;
    }

    public Task<Message> DeliverAsync(int userId, string mailboxName, Stream mimeStream, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();

        var user = db.Users.Include(u => u.Domain).First(u => u.Id == userId);
        var mailbox = db.Mailboxes.First(m => m.UserId == userId && m.Name == mailboxName);

        // Generate unique Maildir filename
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var seq = Interlocked.Increment(ref _deliveryCounter);
        var pid = Environment.ProcessId;
        var hostname = Environment.MachineName;
        var uniqueName = $"{timestamp}.M{seq}P{pid}.{hostname}";

        var maildirPath = GetMaildirPath(user, mailboxName);
        var tmpDir = Path.Combine(maildirPath, "tmp");
        var newDir = Path.Combine(maildirPath, "new");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(newDir);

        // Write to tmp first (Maildir protocol)
        var tmpPath = Path.Combine(tmpDir, uniqueName);
        using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write))
        {
            mimeStream.Position = 0;
            mimeStream.CopyTo(fs);
        }

        var fileInfo = new FileInfo(tmpPath);
        var sizeBytes = fileInfo.Length;
        var filenameWithSize = $"{uniqueName},S={sizeBytes}";

        // Move from tmp to new
        var newPath = Path.Combine(newDir, filenameWithSize);
        File.Move(tmpPath, newPath);

        // Parse envelope info
        string subject = "", envelopeFrom = "", envelopeTo = "", messageId = "";
        try
        {
            mimeStream.Position = 0;
            var message = MimeMessage.Load(mimeStream);
            subject = message.Subject ?? "";
            envelopeFrom = message.From?.ToString() ?? "";
            envelopeTo = message.To?.ToString() ?? "";
            messageId = message.MessageId ?? "";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse MIME for envelope extraction");
        }

        // Assign UID and insert into DB
        var uid = mailbox.NextUid++;
        mailbox.MessageCount++;
        mailbox.UnseenCount++;
        mailbox.RecentCount++;

        var msg = new Message
        {
            MailboxId = mailbox.Id,
            Uid = uid,
            MaildirFilename = filenameWithSize,
            SizeBytes = sizeBytes,
            Flags = MessageFlags.Recent,
            InternalDate = DateTime.UtcNow,
            Subject = subject.Length > 998 ? subject[..998] : subject,
            EnvelopeFrom = envelopeFrom.Length > 320 ? envelopeFrom[..320] : envelopeFrom,
            EnvelopeTo = envelopeTo.Length > 320 ? envelopeTo[..320] : envelopeTo,
            MessageId = messageId.Length > 512 ? messageId[..512] : messageId
        };

        db.Messages.Add(msg);
        db.SaveChanges();

        // Notify IMAP IDLE via PostgreSQL NOTIFY
        try
        {
            db.Database.ExecuteSqlRaw($"NOTIFY new_mail, '{userId}:{mailboxName}:{uid}'");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send NOTIFY for new mail");
        }

        _logger.LogInformation("Delivered message UID {Uid} to {Email}/{Mailbox}", uid, user.Email, mailboxName);
        return Task.FromResult(msg);
    }

    public Task<Stream> GetMessageStreamAsync(int userId, string mailboxName, string filename, CancellationToken ct = default)
    {
        var path = GetFilePath(userId, mailboxName, filename);
        Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Task.FromResult(stream);
    }

    public Task<string> GetMaildirPath(int userId, string mailboxName)
    {
        var path = Path.Combine(_basePath, userId.ToString(), SanitizeMailboxName(mailboxName));
        return Task.FromResult(path);
    }

    public Task MoveMessageFileAsync(int userId, string sourceMailbox, string destMailbox, string filename, string newFilename, CancellationToken ct = default)
    {
        var srcPath = GetFilePath(userId, sourceMailbox, filename);
        var dstDir = Path.Combine(_basePath, userId.ToString(), SanitizeMailboxName(destMailbox), "cur");
        Directory.CreateDirectory(dstDir);
        var dstPath = Path.Combine(dstDir, newFilename);
        File.Move(srcPath, dstPath);
        return Task.CompletedTask;
    }

    public Task DeleteMessageFileAsync(int userId, string mailboxName, string filename, CancellationToken ct = default)
    {
        var path = GetFilePath(userId, mailboxName, filename);
        if (File.Exists(path))
            File.Delete(path);
        return Task.CompletedTask;
    }

    public Task EnsureMailboxDirsAsync(int userId, string mailboxName, CancellationToken ct = default)
    {
        var basePath = Path.Combine(_basePath, userId.ToString(), SanitizeMailboxName(mailboxName));
        Directory.CreateDirectory(Path.Combine(basePath, "cur"));
        Directory.CreateDirectory(Path.Combine(basePath, "new"));
        Directory.CreateDirectory(Path.Combine(basePath, "tmp"));
        return Task.CompletedTask;
    }

    private string GetMaildirPath(User user, string mailboxName)
    {
        return Path.Combine(_basePath, user.Id.ToString(), SanitizeMailboxName(mailboxName));
    }

    private string GetFilePath(int userId, string mailboxName, string filename)
    {
        var maildirPath = Path.Combine(_basePath, userId.ToString(), SanitizeMailboxName(mailboxName));
        // Check cur/ first, then new/
        var curPath = Path.Combine(maildirPath, "cur", filename);
        if (File.Exists(curPath)) return curPath;
        var newPath = Path.Combine(maildirPath, "new", filename);
        if (File.Exists(newPath)) return newPath;
        return curPath; // Default to cur path
    }

    private static string SanitizeMailboxName(string name)
    {
        if (name == "INBOX") return "INBOX";
        return name.StartsWith('.') ? name : $".{name}";
    }
}
