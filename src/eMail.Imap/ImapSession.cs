using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using eMail.Core.Interfaces;
using eMail.Core.Models;
using eMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace eMail.Imap;

public enum ImapState
{
    NotAuthenticated,
    Authenticated,
    Selected,
    Logout
}

public class ImapSession
{
    private readonly Stream _stream;
    private readonly EmailDbContext _db;
    private readonly IMailStore _mailStore;
    private readonly IAuthService _auth;
    private readonly ILogger _logger;
    private readonly FetchResponseBuilder _fetchBuilder;
    private readonly CancellationToken _ct;

    private ImapState _state = ImapState.NotAuthenticated;
    private User? _user;
    private Mailbox? _selectedMailbox;
    private List<Message>? _selectedMessages;
    private bool _readOnly;

    public ImapSession(
        Stream stream,
        EmailDbContext db,
        IMailStore mailStore,
        IAuthService auth,
        ILogger logger,
        CancellationToken ct)
    {
        _stream = stream;
        _db = db;
        _mailStore = mailStore;
        _auth = auth;
        _logger = logger;
        _fetchBuilder = new FetchResponseBuilder(mailStore, logger);
        _ct = ct;
    }

    public async Task RunAsync()
    {
        await SendLineAsync("* OK eMail IMAP4rev1 server ready");

        using var reader = new StreamReader(_stream, Encoding.UTF8, leaveOpen: true);

        while (_state != ImapState.Logout && !_ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(_ct);
            }
            catch
            {
                break;
            }

            if (line is null) break;

            _logger.LogDebug("C: {Line}", line);

            var spaceIndex = line.IndexOf(' ');
            if (spaceIndex < 0)
            {
                await SendLineAsync("* BAD Invalid command");
                continue;
            }

            var tag = line[..spaceIndex];
            var rest = line[(spaceIndex + 1)..];
            var cmdEnd = rest.IndexOf(' ');
            var command = (cmdEnd >= 0 ? rest[..cmdEnd] : rest).ToUpperInvariant();
            var args = cmdEnd >= 0 ? rest[(cmdEnd + 1)..] : "";

            try
            {
                await HandleCommandAsync(tag, command, args, reader);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing IMAP command {Command}", command);
                await SendLineAsync($"{tag} NO Internal server error");
            }
        }
    }

    private async Task HandleCommandAsync(string tag, string command, string args, StreamReader reader)
    {
        switch (command)
        {
            case "CAPABILITY":
                await HandleCapability(tag);
                break;
            case "NOOP":
                await SendLineAsync($"{tag} OK NOOP completed");
                break;
            case "LOGOUT":
                await HandleLogout(tag);
                break;
            case "LOGIN":
                await HandleLogin(tag, args);
                break;
            case "LIST":
                await HandleList(tag, args);
                break;
            case "LSUB":
                await HandleLsub(tag, args);
                break;
            case "SELECT":
                await HandleSelect(tag, args, readOnly: false);
                break;
            case "EXAMINE":
                await HandleSelect(tag, args, readOnly: true);
                break;
            case "CLOSE":
                await HandleClose(tag);
                break;
            case "FETCH":
                await HandleFetch(tag, args, useUid: false);
                break;
            case "STORE":
                await HandleStore(tag, args, useUid: false);
                break;
            case "SEARCH":
                await HandleSearch(tag, args, useUid: false);
                break;
            case "EXPUNGE":
                await HandleExpunge(tag);
                break;
            case "COPY":
                await HandleCopy(tag, args, useUid: false);
                break;
            case "APPEND":
                await HandleAppend(tag, args, reader);
                break;
            case "CREATE":
                await HandleCreate(tag, args);
                break;
            case "DELETE":
                await HandleDelete(tag, args);
                break;
            case "RENAME":
                await HandleRename(tag, args);
                break;
            case "IDLE":
                await HandleIdle(tag, reader);
                break;
            case "UID":
                await HandleUid(tag, args, reader);
                break;
            case "NAMESPACE":
                await SendLineAsync("* NAMESPACE ((\"\" \"/\")) NIL NIL");
                await SendLineAsync($"{tag} OK NAMESPACE completed");
                break;
            case "ID":
                await SendLineAsync("* ID (\"name\" \"eMail\" \"version\" \"1.0\")");
                await SendLineAsync($"{tag} OK ID completed");
                break;
            default:
                await SendLineAsync($"{tag} BAD Unknown command {command}");
                break;
        }
    }

    private async Task HandleCapability(string tag)
    {
        await SendLineAsync("* CAPABILITY IMAP4rev1 IDLE LITERAL+ ID NAMESPACE UIDPLUS MOVE");
        await SendLineAsync($"{tag} OK CAPABILITY completed");
    }

    private async Task HandleLogout(string tag)
    {
        await SendLineAsync("* BYE Server shutting down");
        await SendLineAsync($"{tag} OK LOGOUT completed");
        _state = ImapState.Logout;
    }

    private async Task HandleLogin(string tag, string args)
    {
        if (_state != ImapState.NotAuthenticated)
        {
            await SendLineAsync($"{tag} BAD Already authenticated");
            return;
        }

        var (username, password) = ParseLoginArgs(args);
        if (username is null || password is null)
        {
            await SendLineAsync($"{tag} BAD Invalid arguments");
            return;
        }

        _user = await _auth.AuthenticateAsync(username, password, _ct);
        if (_user is null)
        {
            await SendLineAsync($"{tag} NO Authentication failed");
            return;
        }

        _state = ImapState.Authenticated;
        _logger.LogInformation("IMAP LOGIN: {User}", username);
        await SendLineAsync($"{tag} OK LOGIN completed");
    }

    private async Task HandleList(string tag, string args)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        var (reference, pattern) = ParseListArgs(args);

        if (pattern == "")
        {
            // Return hierarchy delimiter
            await SendLineAsync("* LIST (\\Noselect) \"/\" \"\"");
            await SendLineAsync($"{tag} OK LIST completed");
            return;
        }

        var mailboxes = await _db.Mailboxes
            .Where(m => m.UserId == _user!.Id)
            .OrderBy(m => m.Name)
            .ToListAsync(_ct);

        foreach (var mb in mailboxes)
        {
            var attrs = GetMailboxAttributes(mb.Name);
            await SendLineAsync($"* LIST ({attrs}) \"/\" \"{mb.Name}\"");
        }

        await SendLineAsync($"{tag} OK LIST completed");
    }

    private async Task HandleLsub(string tag, string args)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        var mailboxes = await _db.Mailboxes
            .Where(m => m.UserId == _user!.Id)
            .OrderBy(m => m.Name)
            .ToListAsync(_ct);

        foreach (var mb in mailboxes)
        {
            var attrs = GetMailboxAttributes(mb.Name);
            await SendLineAsync($"* LSUB ({attrs}) \"/\" \"{mb.Name}\"");
        }

        await SendLineAsync($"{tag} OK LSUB completed");
    }

    private async Task HandleSelect(string tag, string args, bool readOnly)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        var mailboxName = UnquoteString(args.Trim());
        var mailbox = await _db.Mailboxes
            .FirstOrDefaultAsync(m => m.UserId == _user!.Id && m.Name == mailboxName, _ct);

        if (mailbox is null)
        {
            await SendLineAsync($"{tag} NO Mailbox not found");
            return;
        }

        _selectedMailbox = mailbox;
        _readOnly = readOnly;
        _selectedMessages = await _db.Messages
            .Where(m => m.MailboxId == mailbox.Id)
            .OrderBy(m => m.Uid)
            .ToListAsync(_ct);

        _state = ImapState.Selected;

        var flags = "\\Seen \\Answered \\Flagged \\Deleted \\Draft";
        await SendLineAsync($"* {_selectedMessages.Count} EXISTS");
        await SendLineAsync($"* {mailbox.RecentCount} RECENT");
        await SendLineAsync($"* FLAGS ({flags})");
        await SendLineAsync($"* OK [PERMANENTFLAGS ({flags} \\*)] Permanent flags");
        await SendLineAsync($"* OK [UIDVALIDITY {mailbox.UidValidity}] UIDs valid");
        await SendLineAsync($"* OK [UIDNEXT {mailbox.NextUid}] Predicted next UID");

        var firstUnseen = _selectedMessages.FindIndex(m => !m.Flags.HasFlag(MessageFlags.Seen));
        if (firstUnseen >= 0)
            await SendLineAsync($"* OK [UNSEEN {firstUnseen + 1}] First unseen");

        var mode = readOnly ? "READ-ONLY" : "READ-WRITE";
        await SendLineAsync($"{tag} OK [{mode}] {(readOnly ? "EXAMINE" : "SELECT")} completed");
    }

    private async Task HandleClose(string tag)
    {
        if (_state != ImapState.Selected)
        {
            await SendLineAsync($"{tag} NO No mailbox selected");
            return;
        }

        // Expunge deleted messages silently
        if (!_readOnly)
        {
            await ExpungeDeletedMessages();
        }

        _selectedMailbox = null;
        _selectedMessages = null;
        _state = ImapState.Authenticated;
        await SendLineAsync($"{tag} OK CLOSE completed");
    }

    private async Task HandleFetch(string tag, string args, bool useUid)
    {
        if (_state != ImapState.Selected)
        {
            await SendLineAsync($"{tag} NO No mailbox selected");
            return;
        }

        var spaceIdx = args.IndexOf(' ');
        if (spaceIdx < 0)
        {
            await SendLineAsync($"{tag} BAD Invalid FETCH arguments");
            return;
        }

        var sequenceSet = args[..spaceIdx];
        var dataItems = args[(spaceIdx + 1)..].Trim();

        var messages = ResolveSequenceSet(sequenceSet, useUid);

        foreach (var (seqNum, msg) in messages)
        {
            var response = await _fetchBuilder.BuildFetchResponseAsync(
                _user!.Id, _selectedMailbox!.Name, msg, seqNum, dataItems, _ct);
            await SendLineAsync(response);
        }

        await SendLineAsync($"{tag} OK {(useUid ? "UID " : "")}FETCH completed");
    }

    private async Task HandleStore(string tag, string args, bool useUid)
    {
        if (_state != ImapState.Selected || _readOnly)
        {
            await SendLineAsync($"{tag} NO Cannot store in current state");
            return;
        }

        // Parse: sequence_set data_item flags
        var parts = args.Split(' ', 3);
        if (parts.Length < 3)
        {
            await SendLineAsync($"{tag} BAD Invalid STORE arguments");
            return;
        }

        var sequenceSet = parts[0];
        var action = parts[1].ToUpperInvariant();
        var flagsStr = parts[2];

        var flagsToSet = ParseFlags(flagsStr);
        var messages = ResolveSequenceSet(sequenceSet, useUid);
        var silent = action.Contains(".SILENT");

        foreach (var (seqNum, msg) in messages)
        {
            if (action.StartsWith("+FLAGS"))
                msg.Flags |= flagsToSet;
            else if (action.StartsWith("-FLAGS"))
                msg.Flags &= ~flagsToSet;
            else if (action.StartsWith("FLAGS"))
                msg.Flags = flagsToSet;

            if (!silent)
            {
                var flagStr = FormatFlags(msg.Flags);
                await SendLineAsync($"* {seqNum} FETCH (FLAGS ({flagStr}))");
            }
        }

        await _db.SaveChangesAsync(_ct);
        await SendLineAsync($"{tag} OK {(useUid ? "UID " : "")}STORE completed");
    }

    private async Task HandleSearch(string tag, string args, bool useUid)
    {
        if (_state != ImapState.Selected)
        {
            await SendLineAsync($"{tag} NO No mailbox selected");
            return;
        }

        var criteria = args.ToUpperInvariant().Trim();
        var results = new List<string>();

        foreach (var (seqNum, msg) in _selectedMessages!.Select((m, i) => (i + 1, m)))
        {
            if (MatchesSearchCriteria(msg, criteria))
            {
                results.Add(useUid ? msg.Uid.ToString() : seqNum.ToString());
            }
        }

        await SendLineAsync($"* SEARCH {string.Join(' ', results)}");
        await SendLineAsync($"{tag} OK {(useUid ? "UID " : "")}SEARCH completed");
    }

    private async Task HandleExpunge(string tag)
    {
        if (_state != ImapState.Selected || _readOnly)
        {
            await SendLineAsync($"{tag} NO Cannot expunge in current state");
            return;
        }

        var expunged = await ExpungeDeletedMessages();
        foreach (var seqNum in expunged.OrderByDescending(n => n))
        {
            await SendLineAsync($"* {seqNum} EXPUNGE");
        }

        await SendLineAsync($"{tag} OK EXPUNGE completed");
    }

    private async Task HandleCopy(string tag, string args, bool useUid)
    {
        if (_state != ImapState.Selected)
        {
            await SendLineAsync($"{tag} NO No mailbox selected");
            return;
        }

        var spaceIdx = args.IndexOf(' ');
        if (spaceIdx < 0)
        {
            await SendLineAsync($"{tag} BAD Invalid COPY arguments");
            return;
        }

        var sequenceSet = args[..spaceIdx];
        var destMailboxName = UnquoteString(args[(spaceIdx + 1)..].Trim());

        var destMailbox = await _db.Mailboxes
            .FirstOrDefaultAsync(m => m.UserId == _user!.Id && m.Name == destMailboxName, _ct);

        if (destMailbox is null)
        {
            await SendLineAsync($"{tag} NO [TRYCREATE] Destination mailbox not found");
            return;
        }

        var messages = ResolveSequenceSet(sequenceSet, useUid);

        foreach (var (_, msg) in messages)
        {
            var stream = await _mailStore.GetMessageStreamAsync(_user!.Id, _selectedMailbox!.Name, msg.MaildirFilename, _ct);
            await _mailStore.DeliverAsync(_user.Id, destMailboxName, stream, _ct);
            await stream.DisposeAsync();
        }

        await SendLineAsync($"{tag} OK {(useUid ? "UID " : "")}COPY completed");
    }

    private async Task HandleAppend(string tag, string args, StreamReader reader)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        // Parse: mailbox_name (flags) date {size}
        var mailboxName = UnquoteString(args.Split(' ')[0]);
        var mailbox = await _db.Mailboxes
            .FirstOrDefaultAsync(m => m.UserId == _user!.Id && m.Name == mailboxName, _ct);

        if (mailbox is null)
        {
            await SendLineAsync($"{tag} NO [TRYCREATE] Mailbox not found");
            return;
        }

        // Find literal size {N}
        var braceStart = args.LastIndexOf('{');
        var braceEnd = args.LastIndexOf('}');
        if (braceStart < 0 || braceEnd < 0)
        {
            await SendLineAsync($"{tag} BAD Invalid APPEND syntax");
            return;
        }

        var sizeStr = args[(braceStart + 1)..braceEnd];
        if (!int.TryParse(sizeStr, out var size))
        {
            await SendLineAsync($"{tag} BAD Invalid literal size");
            return;
        }

        // Send continuation
        await SendLineAsync("+ Ready for literal data");

        // Read literal data
        var buffer = new char[size];
        var totalRead = 0;
        while (totalRead < size)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(totalRead, size - totalRead), _ct);
            if (read == 0) break;
            totalRead += read;
        }

        // Read trailing CRLF
        await reader.ReadLineAsync(_ct);

        var data = Encoding.UTF8.GetBytes(buffer, 0, totalRead);
        using var stream = new MemoryStream(data);
        await _mailStore.DeliverAsync(_user!.Id, mailboxName, stream, _ct);

        await SendLineAsync($"{tag} OK APPEND completed");
    }

    private async Task HandleCreate(string tag, string args)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        var name = UnquoteString(args.Trim());
        var exists = await _db.Mailboxes.AnyAsync(m => m.UserId == _user!.Id && m.Name == name, _ct);
        if (exists)
        {
            await SendLineAsync($"{tag} NO Mailbox already exists");
            return;
        }

        _db.Mailboxes.Add(new Mailbox { UserId = _user!.Id, Name = name });
        await _db.SaveChangesAsync(_ct);
        await _mailStore.EnsureMailboxDirsAsync(_user.Id, name, _ct);

        await SendLineAsync($"{tag} OK CREATE completed");
    }

    private async Task HandleDelete(string tag, string args)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        var name = UnquoteString(args.Trim());
        if (name == "INBOX")
        {
            await SendLineAsync($"{tag} NO Cannot delete INBOX");
            return;
        }

        var mailbox = await _db.Mailboxes
            .FirstOrDefaultAsync(m => m.UserId == _user!.Id && m.Name == name, _ct);

        if (mailbox is null)
        {
            await SendLineAsync($"{tag} NO Mailbox not found");
            return;
        }

        // Delete all messages in the mailbox
        var messages = await _db.Messages.Where(m => m.MailboxId == mailbox.Id).ToListAsync(_ct);
        foreach (var msg in messages)
        {
            await _mailStore.DeleteMessageFileAsync(_user!.Id, name, msg.MaildirFilename, _ct);
        }
        _db.Messages.RemoveRange(messages);
        _db.Mailboxes.Remove(mailbox);
        await _db.SaveChangesAsync(_ct);

        await SendLineAsync($"{tag} OK DELETE completed");
    }

    private async Task HandleRename(string tag, string args)
    {
        if (_state < ImapState.Authenticated)
        {
            await SendLineAsync($"{tag} NO Not authenticated");
            return;
        }

        var parts = SplitQuotedArgs(args);
        if (parts.Count < 2)
        {
            await SendLineAsync($"{tag} BAD Invalid RENAME arguments");
            return;
        }

        var oldName = parts[0];
        var newName = parts[1];

        if (oldName == "INBOX")
        {
            await SendLineAsync($"{tag} NO Cannot rename INBOX");
            return;
        }

        var mailbox = await _db.Mailboxes
            .FirstOrDefaultAsync(m => m.UserId == _user!.Id && m.Name == oldName, _ct);

        if (mailbox is null)
        {
            await SendLineAsync($"{tag} NO Mailbox not found");
            return;
        }

        mailbox.Name = newName;
        await _db.SaveChangesAsync(_ct);

        await SendLineAsync($"{tag} OK RENAME completed");
    }

    private async Task HandleIdle(string tag, StreamReader reader)
    {
        if (_state != ImapState.Selected)
        {
            await SendLineAsync($"{tag} NO No mailbox selected");
            return;
        }

        await SendLineAsync("+ idling");

        // Listen for PostgreSQL NOTIFY
        using var conn = new Npgsql.NpgsqlConnection(_db.Database.GetConnectionString());
        await conn.OpenAsync(_ct);
        await using var listenCmd = new Npgsql.NpgsqlCommand("LISTEN new_mail", conn);
        await listenCmd.ExecuteNonQueryAsync(_ct);

        conn.Notification += async (_, e) =>
        {
            var payload = e.Payload;
            if (payload.StartsWith($"{_user!.Id}:{_selectedMailbox!.Name}:"))
            {
                // Refresh mailbox state
                var count = await _db.Messages.CountAsync(m => m.MailboxId == _selectedMailbox.Id, _ct);
                await SendLineAsync($"* {count} EXISTS");
            }
        };

        // Wait for DONE or notification
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var idleTask = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                await conn.WaitAsync(cts.Token);
            }
        }, cts.Token);

        // Wait for DONE from client
        var line = await reader.ReadLineAsync(_ct);
        if (line?.Trim().ToUpperInvariant() == "DONE")
        {
            await cts.CancelAsync();
        }

        await SendLineAsync($"{tag} OK IDLE completed");
    }

    private async Task HandleUid(string tag, string args, StreamReader reader)
    {
        var spaceIdx = args.IndexOf(' ');
        if (spaceIdx < 0)
        {
            await SendLineAsync($"{tag} BAD Invalid UID command");
            return;
        }

        var subCommand = args[..spaceIdx].ToUpperInvariant();
        var subArgs = args[(spaceIdx + 1)..];

        switch (subCommand)
        {
            case "FETCH":
                await HandleFetch(tag, subArgs, useUid: true);
                break;
            case "STORE":
                await HandleStore(tag, subArgs, useUid: true);
                break;
            case "SEARCH":
                await HandleSearch(tag, subArgs, useUid: true);
                break;
            case "COPY":
                await HandleCopy(tag, subArgs, useUid: true);
                break;
            default:
                await SendLineAsync($"{tag} BAD Unknown UID subcommand");
                break;
        }
    }

    // === Helper methods ===

    private List<(int SeqNum, Message Msg)> ResolveSequenceSet(string set, bool useUid)
    {
        var result = new List<(int, Message)>();
        if (_selectedMessages is null) return result;

        foreach (var range in set.Split(','))
        {
            if (range.Contains(':'))
            {
                var parts = range.Split(':');
                var start = ParseSeqNumber(parts[0], useUid);
                var end = ParseSeqNumber(parts[1], useUid);

                for (int i = 0; i < _selectedMessages.Count; i++)
                {
                    var msg = _selectedMessages[i];
                    var value = useUid ? (int)msg.Uid : (i + 1);
                    if (value >= start && value <= end)
                        result.Add((i + 1, msg));
                }
            }
            else
            {
                var num = ParseSeqNumber(range, useUid);
                if (useUid)
                {
                    for (int i = 0; i < _selectedMessages.Count; i++)
                    {
                        if (_selectedMessages[i].Uid == num)
                        {
                            result.Add((i + 1, _selectedMessages[i]));
                            break;
                        }
                    }
                }
                else if (num >= 1 && num <= _selectedMessages.Count)
                {
                    result.Add((num, _selectedMessages[num - 1]));
                }
            }
        }

        return result;
    }

    private int ParseSeqNumber(string s, bool useUid)
    {
        if (s == "*")
        {
            if (_selectedMessages is null || _selectedMessages.Count == 0) return 0;
            return useUid ? (int)_selectedMessages[^1].Uid : _selectedMessages.Count;
        }
        return int.TryParse(s, out var n) ? n : 0;
    }

    private async Task<List<int>> ExpungeDeletedMessages()
    {
        var expunged = new List<int>();
        if (_selectedMessages is null || _selectedMailbox is null) return expunged;

        for (int i = _selectedMessages.Count - 1; i >= 0; i--)
        {
            var msg = _selectedMessages[i];
            if (msg.Flags.HasFlag(MessageFlags.Deleted))
            {
                await _mailStore.DeleteMessageFileAsync(_user!.Id, _selectedMailbox.Name, msg.MaildirFilename, _ct);
                _db.Messages.Remove(msg);
                _selectedMessages.RemoveAt(i);
                expunged.Add(i + 1);
                _selectedMailbox.MessageCount--;
            }
        }

        await _db.SaveChangesAsync(_ct);
        return expunged;
    }

    private bool MatchesSearchCriteria(Message msg, string criteria)
    {
        // Basic search criteria support
        if (criteria == "ALL") return true;
        if (criteria == "SEEN") return msg.Flags.HasFlag(MessageFlags.Seen);
        if (criteria == "UNSEEN") return !msg.Flags.HasFlag(MessageFlags.Seen);
        if (criteria == "FLAGGED") return msg.Flags.HasFlag(MessageFlags.Flagged);
        if (criteria == "UNFLAGGED") return !msg.Flags.HasFlag(MessageFlags.Flagged);
        if (criteria == "DELETED") return msg.Flags.HasFlag(MessageFlags.Deleted);
        if (criteria == "UNDELETED") return !msg.Flags.HasFlag(MessageFlags.Deleted);
        if (criteria == "DRAFT") return msg.Flags.HasFlag(MessageFlags.Draft);
        if (criteria == "ANSWERED") return msg.Flags.HasFlag(MessageFlags.Answered);
        if (criteria == "RECENT") return msg.Flags.HasFlag(MessageFlags.Recent);

        // NOT criteria
        if (criteria.StartsWith("NOT "))
            return !MatchesSearchCriteria(msg, criteria[4..]);

        // SUBJECT search
        if (criteria.StartsWith("SUBJECT "))
        {
            var term = UnquoteString(criteria[8..]);
            return msg.Subject.Contains(term, StringComparison.OrdinalIgnoreCase);
        }

        // FROM search
        if (criteria.StartsWith("FROM "))
        {
            var term = UnquoteString(criteria[5..]);
            return msg.EnvelopeFrom.Contains(term, StringComparison.OrdinalIgnoreCase);
        }

        // TO search
        if (criteria.StartsWith("TO "))
        {
            var term = UnquoteString(criteria[3..]);
            return msg.EnvelopeTo.Contains(term, StringComparison.OrdinalIgnoreCase);
        }

        // UID range
        if (criteria.StartsWith("UID "))
        {
            var uidSet = criteria[4..];
            var resolved = ResolveSequenceSet(uidSet, useUid: true);
            return resolved.Any(r => r.Msg.Uid == msg.Uid);
        }

        // Default: match all for unrecognized criteria
        return true;
    }

    private static MessageFlags ParseFlags(string flagsStr)
    {
        var flags = MessageFlags.None;
        flagsStr = flagsStr.Trim('(', ')');
        foreach (var flag in flagsStr.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            flags |= flag.Trim('\\').ToUpperInvariant() switch
            {
                "SEEN" => MessageFlags.Seen,
                "ANSWERED" => MessageFlags.Answered,
                "FLAGGED" => MessageFlags.Flagged,
                "DELETED" => MessageFlags.Deleted,
                "DRAFT" => MessageFlags.Draft,
                _ => MessageFlags.None
            };
        }
        return flags;
    }

    private static string FormatFlags(MessageFlags flags)
    {
        var list = new List<string>();
        if (flags.HasFlag(MessageFlags.Seen)) list.Add("\\Seen");
        if (flags.HasFlag(MessageFlags.Answered)) list.Add("\\Answered");
        if (flags.HasFlag(MessageFlags.Flagged)) list.Add("\\Flagged");
        if (flags.HasFlag(MessageFlags.Deleted)) list.Add("\\Deleted");
        if (flags.HasFlag(MessageFlags.Draft)) list.Add("\\Draft");
        if (flags.HasFlag(MessageFlags.Recent)) list.Add("\\Recent");
        return string.Join(' ', list);
    }

    private static string GetMailboxAttributes(string name)
    {
        return name switch
        {
            "INBOX" => "\\HasNoChildren",
            "Sent" => "\\Sent \\HasNoChildren",
            "Drafts" => "\\Drafts \\HasNoChildren",
            "Trash" => "\\Trash \\HasNoChildren",
            "Junk" => "\\Junk \\HasNoChildren",
            _ => "\\HasNoChildren"
        };
    }

    private static (string? user, string? pass) ParseLoginArgs(string args)
    {
        var parts = SplitQuotedArgs(args);
        if (parts.Count < 2) return (null, null);
        return (parts[0], parts[1]);
    }

    private static (string reference, string pattern) ParseListArgs(string args)
    {
        var parts = SplitQuotedArgs(args);
        if (parts.Count < 2) return ("", "*");
        return (parts[0], parts[1]);
    }

    private static List<string> SplitQuotedArgs(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        var i = 0;

        while (i < input.Length)
        {
            var c = input[i];
            if (c == '"')
            {
                inQuote = !inQuote;
            }
            else if (c == ' ' && !inQuote)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
            i++;
        }

        if (current.Length > 0)
            result.Add(current.ToString());

        return result;
    }

    private static string UnquoteString(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            return s[1..^1];
        return s;
    }

    private async Task SendLineAsync(string line)
    {
        _logger.LogDebug("S: {Line}", line);
        var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        await _stream.WriteAsync(bytes, _ct);
        await _stream.FlushAsync(_ct);
    }
}
