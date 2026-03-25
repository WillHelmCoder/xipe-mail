using eMail.Core.Models;

namespace eMail.Core.Interfaces;

public interface IMailStore
{
    Task<Message> DeliverAsync(int userId, string mailboxName, Stream mimeStream, CancellationToken ct = default);
    Task<Stream> GetMessageStreamAsync(int userId, string mailboxName, string filename, CancellationToken ct = default);
    Task<string> GetMaildirPath(int userId, string mailboxName);
    Task MoveMessageFileAsync(int userId, string sourceMailbox, string destMailbox, string filename, string newFilename, CancellationToken ct = default);
    Task DeleteMessageFileAsync(int userId, string mailboxName, string filename, CancellationToken ct = default);
    Task EnsureMailboxDirsAsync(int userId, string mailboxName, CancellationToken ct = default);
}
