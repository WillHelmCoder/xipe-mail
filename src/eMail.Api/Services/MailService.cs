using eMail.Core.Interfaces;
using eMail.Core.Models;
using eMail.Data;
using Ganss.Xss;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace eMail.Api.Services;

public class MailService
{
    private readonly IDbContextFactory<EmailDbContext> _dbFactory;
    private readonly IMailStore _mailStore;
    private readonly IOutboundQueue _outboundQueue;
    private readonly HtmlSanitizer _sanitizer;

    public MailService(
        IDbContextFactory<EmailDbContext> dbFactory,
        IMailStore mailStore,
        IOutboundQueue outboundQueue)
    {
        _dbFactory = dbFactory;
        _mailStore = mailStore;
        _outboundQueue = outboundQueue;
        _sanitizer = new HtmlSanitizer();
    }

    public Task<List<Mailbox>> GetMailboxesAsync(int userId, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var result = db.Mailboxes
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.Name)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<List<Message>> GetMessagesAsync(int userId, string mailboxName, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();
        var mailbox = db.Mailboxes
            .FirstOrDefault(m => m.UserId == userId && m.Name == mailboxName);
        if (mailbox is null) return Task.FromResult(new List<Message>());

        var result = db.Messages
            .Where(m => m.MailboxId == mailbox.Id)
            .OrderByDescending(m => m.InternalDate)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<(Message message, string bodyHtml, string bodyText, List<AttachmentInfo> attachments)?> GetMessageDetailAsync(
        int userId, string mailboxName, uint uid, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();

        var mailbox = db.Mailboxes
            .FirstOrDefault(m => m.UserId == userId && m.Name == mailboxName);
        if (mailbox is null) return Task.FromResult<(Message, string, string, List<AttachmentInfo>)?>(null);

        var message = db.Messages
            .FirstOrDefault(m => m.MailboxId == mailbox.Id && m.Uid == uid);
        if (message is null) return Task.FromResult<(Message, string, string, List<AttachmentInfo>)?>(null);

        // Mark as seen
        if (!message.Flags.HasFlag(MessageFlags.Seen))
        {
            message.Flags |= MessageFlags.Seen;
            mailbox.UnseenCount = Math.Max(0, mailbox.UnseenCount - 1);
            db.SaveChanges();
        }

        // Load MIME
        var stream = _mailStore.GetMessageStreamAsync(userId, mailboxName, message.MaildirFilename, ct).Result;
        var mime = MimeMessage.Load(stream);
        stream.Dispose();

        var bodyHtml = "";
        var bodyText = "";
        var attachments = new List<AttachmentInfo>();

        if (mime.HtmlBody != null)
            bodyHtml = _sanitizer.Sanitize(mime.HtmlBody);
        if (mime.TextBody != null)
            bodyText = mime.TextBody;

        foreach (var attachment in mime.Attachments)
        {
            if (attachment is MimePart part)
            {
                attachments.Add(new AttachmentInfo
                {
                    FileName = part.FileName ?? "attachment",
                    ContentType = part.ContentType.MimeType,
                    Size = part.Content?.Stream?.Length ?? 0
                });
            }
        }

        return Task.FromResult<(Message, string, string, List<AttachmentInfo>)?>((message, bodyHtml, bodyText, attachments));
    }

    public Task<(string fileName, string contentType, byte[] data)?> GetAttachmentAsync(
        int userId, string mailboxName, uint uid, int index, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();

        var mailbox = db.Mailboxes.FirstOrDefault(m => m.UserId == userId && m.Name == mailboxName);
        if (mailbox is null) return Task.FromResult<(string, string, byte[])?>(null);

        var message = db.Messages.FirstOrDefault(m => m.MailboxId == mailbox.Id && m.Uid == uid);
        if (message is null) return Task.FromResult<(string, string, byte[])?>(null);

        var stream = _mailStore.GetMessageStreamAsync(userId, mailboxName, message.MaildirFilename, ct).Result;
        var mime = MimeMessage.Load(stream);
        stream.Dispose();

        var attachments = mime.Attachments.OfType<MimePart>().ToList();
        if (index < 0 || index >= attachments.Count)
            return Task.FromResult<(string, string, byte[])?>(null);

        var part = attachments[index];
        using var ms = new MemoryStream();
        part.Content.DecodeTo(ms);
        return Task.FromResult<(string, string, byte[])?>(
            (part.FileName ?? "attachment", part.ContentType.MimeType, ms.ToArray()));
    }

    public Task SendMessageAsync(int userId, string from, List<string> to, string subject, string bodyHtml,
        List<Microsoft.AspNetCore.Http.IFormFile>? files = null, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();

        var user = db.Users.Include(u => u.Domain).First(u => u.Id == userId);

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(user.DisplayName, from));
        foreach (var addr in to)
            message.To.Add(MailboxAddress.Parse(addr));
        message.Subject = subject;

        var textPart = new TextPart("html") { Text = bodyHtml };

        if (files is { Count: > 0 })
        {
            var multipart = new Multipart("mixed");
            multipart.Add(textPart);
            foreach (var file in files)
            {
                var attachment = new MimePart(file.ContentType)
                {
                    Content = new MimeContent(file.OpenReadStream()),
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    FileName = file.FileName
                };
                multipart.Add(attachment);
            }
            message.Body = multipart;
        }
        else
        {
            message.Body = textPart;
        }

        using var ms = new MemoryStream();
        message.WriteTo(ms);

        // Save to Sent
        ms.Position = 0;
        _mailStore.DeliverAsync(userId, "Sent", ms, ct);

        // Enqueue for each recipient
        foreach (var recipient in to)
        {
            var atIdx = recipient.LastIndexOf('@');
            var toLocal = recipient[..atIdx].ToLowerInvariant();
            var toDomain = recipient[(atIdx + 1)..].ToLowerInvariant();

            var localUser = db.Users
                .Include(u => u.Domain)
                .FirstOrDefault(u => u.LocalPart == toLocal && u.Domain.Name == toDomain);

            if (localUser != null)
            {
                ms.Position = 0;
                _mailStore.DeliverAsync(localUser.Id, "INBOX", ms, ct);
            }
            else
            {
                var outPath = Path.Combine("/data/outbound", $"{Guid.NewGuid()}.eml");
                Directory.CreateDirectory("/data/outbound");
                ms.Position = 0;
                using var fs = File.Create(outPath);
                ms.CopyTo(fs);
                _outboundQueue.EnqueueAsync(from, recipient, outPath, ct);
            }
        }

        return Task.CompletedTask;
    }

    public Task MoveToTrashAsync(int userId, string mailboxName, uint uid, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();

        var mailbox = db.Mailboxes
            .FirstOrDefault(m => m.UserId == userId && m.Name == mailboxName);
        if (mailbox is null) return Task.CompletedTask;

        var message = db.Messages
            .FirstOrDefault(m => m.MailboxId == mailbox.Id && m.Uid == uid);
        if (message is null) return Task.CompletedTask;

        // Copy file to Trash
        var stream = _mailStore.GetMessageStreamAsync(userId, mailboxName, message.MaildirFilename, ct).Result;
        _mailStore.DeliverAsync(userId, "Trash", stream, ct);
        stream.Dispose();

        // Delete from source
        _mailStore.DeleteMessageFileAsync(userId, mailboxName, message.MaildirFilename, ct);
        db.Messages.Remove(message);
        mailbox.MessageCount--;
        db.SaveChanges();

        return Task.CompletedTask;
    }

    public Task ToggleFlagAsync(int userId, string mailboxName, uint uid, MessageFlags flag, CancellationToken ct = default)
    {
        using var db = _dbFactory.CreateDbContext();

        var mailbox = db.Mailboxes
            .FirstOrDefault(m => m.UserId == userId && m.Name == mailboxName);
        if (mailbox is null) return Task.CompletedTask;

        var message = db.Messages
            .FirstOrDefault(m => m.MailboxId == mailbox.Id && m.Uid == uid);
        if (message is null) return Task.CompletedTask;

        message.Flags ^= flag;
        db.SaveChanges();

        return Task.CompletedTask;
    }
}

public class AttachmentInfo
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
}
