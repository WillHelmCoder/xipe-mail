using System.Text;
using eMail.Core.Interfaces;
using eMail.Core.Models;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace eMail.Imap;

public class FetchResponseBuilder
{
    private readonly IMailStore _mailStore;
    private readonly ILogger _logger;

    public FetchResponseBuilder(IMailStore mailStore, ILogger logger)
    {
        _mailStore = mailStore;
        _logger = logger;
    }

    public async Task<string> BuildFetchResponseAsync(
        int userId, string mailboxName, Message msg, int seqNum, string dataItems, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"* {seqNum} FETCH (");

        var items = ParseDataItems(dataItems);
        var needMime = items.Any(i =>
            i.StartsWith("BODY") || i == "ENVELOPE" || i == "BODYSTRUCTURE" || i == "RFC822" ||
            i == "RFC822.HEADER" || i == "RFC822.TEXT" || i == "RFC822.SIZE");

        MimeMessage? mime = null;
        if (needMime)
        {
            try
            {
                var stream = await _mailStore.GetMessageStreamAsync(userId, mailboxName, msg.MaildirFilename, ct);
                mime = await MimeMessage.LoadAsync(stream, ct);
                await stream.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load MIME for message UID {Uid}", msg.Uid);
            }
        }

        var parts = new List<string>();

        foreach (var item in items)
        {
            switch (item.ToUpperInvariant())
            {
                case "FLAGS":
                    parts.Add($"FLAGS ({FormatFlags(msg.Flags)})");
                    break;

                case "UID":
                    parts.Add($"UID {msg.Uid}");
                    break;

                case "RFC822.SIZE":
                    parts.Add($"RFC822.SIZE {msg.SizeBytes}");
                    break;

                case "INTERNALDATE":
                    parts.Add($"INTERNALDATE \"{msg.InternalDate:dd-MMM-yyyy HH:mm:ss} +0000\"");
                    break;

                case "ENVELOPE":
                    if (mime != null)
                        parts.Add($"ENVELOPE {BuildEnvelope(mime)}");
                    break;

                case "BODYSTRUCTURE":
                    if (mime != null)
                        parts.Add($"BODYSTRUCTURE {BuildBodyStructure(mime.Body, extended: true)}");
                    break;

                case "BODY":
                    if (mime != null)
                        parts.Add($"BODY {BuildBodyStructure(mime.Body, extended: false)}");
                    break;

                case "RFC822":
                case "BODY[]":
                case "BODY.PEEK[]":
                    if (mime != null)
                    {
                        var fullText = SerializeMime(mime);
                        parts.Add($"BODY[] {{{fullText.Length}}}\r\n{fullText}");
                        if (!item.Contains("PEEK"))
                            msg.Flags |= MessageFlags.Seen;
                    }
                    break;

                case "RFC822.HEADER":
                case "BODY[HEADER]":
                case "BODY.PEEK[HEADER]":
                    if (mime != null)
                    {
                        var headerText = SerializeHeaders(mime);
                        parts.Add($"BODY[HEADER] {{{headerText.Length}}}\r\n{headerText}");
                    }
                    break;

                case "RFC822.TEXT":
                case "BODY[TEXT]":
                case "BODY.PEEK[TEXT]":
                    if (mime != null)
                    {
                        var bodyText = SerializeBody(mime);
                        parts.Add($"BODY[TEXT] {{{bodyText.Length}}}\r\n{bodyText}");
                        if (!item.Contains("PEEK"))
                            msg.Flags |= MessageFlags.Seen;
                    }
                    break;

                default:
                    // Handle BODY[section] variants
                    if (item.StartsWith("BODY[", StringComparison.OrdinalIgnoreCase) ||
                        item.StartsWith("BODY.PEEK[", StringComparison.OrdinalIgnoreCase))
                    {
                        if (mime != null)
                        {
                            var section = ExtractSection(item);
                            var content = GetBodySection(mime, section);
                            var key = item.Contains("PEEK") ? item.Replace(".PEEK", "") : item;
                            parts.Add($"{key.ToUpperInvariant()} {{{content.Length}}}\r\n{content}");
                            if (!item.Contains("PEEK", StringComparison.OrdinalIgnoreCase))
                                msg.Flags |= MessageFlags.Seen;
                        }
                    }
                    break;
            }
        }

        sb.Append(string.Join(' ', parts));
        sb.Append(')');
        return sb.ToString();
    }

    private static List<string> ParseDataItems(string input)
    {
        input = input.Trim();

        // Handle macro names
        switch (input.ToUpperInvariant())
        {
            case "ALL":
                return new List<string> { "FLAGS", "INTERNALDATE", "RFC822.SIZE", "ENVELOPE" };
            case "FAST":
                return new List<string> { "FLAGS", "INTERNALDATE", "RFC822.SIZE" };
            case "FULL":
                return new List<string> { "FLAGS", "INTERNALDATE", "RFC822.SIZE", "ENVELOPE", "BODY" };
        }

        // Strip outer parentheses
        if (input.StartsWith('(') && input.EndsWith(')'))
            input = input[1..^1];

        var items = new List<string>();
        var current = new StringBuilder();
        var bracketDepth = 0;

        foreach (var c in input)
        {
            if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth--;

            if (c == ' ' && bracketDepth == 0)
            {
                if (current.Length > 0)
                {
                    items.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            items.Add(current.ToString());

        return items;
    }

    private static string BuildEnvelope(MimeMessage message)
    {
        var sb = new StringBuilder();
        sb.Append('(');
        sb.Append(QuoteOrNil(message.Date.ToString("ddd, dd MMM yyyy HH:mm:ss zzz")));
        sb.Append(' ');
        sb.Append(QuoteOrNil(message.Subject));
        sb.Append(' ');
        sb.Append(BuildAddressList(message.From));
        sb.Append(' ');
        sb.Append(BuildAddressList(message.Sender != null ? new InternetAddressList { message.Sender } : message.From));
        sb.Append(' ');
        sb.Append(BuildAddressList(message.ReplyTo.Count > 0 ? message.ReplyTo : message.From));
        sb.Append(' ');
        sb.Append(BuildAddressList(message.To));
        sb.Append(' ');
        sb.Append(BuildAddressList(message.Cc));
        sb.Append(' ');
        sb.Append(BuildAddressList(message.Bcc));
        sb.Append(' ');
        sb.Append(QuoteOrNil(message.Headers[HeaderId.InReplyTo]));
        sb.Append(' ');
        sb.Append(QuoteOrNil(message.MessageId != null ? $"<{message.MessageId}>" : null));
        sb.Append(')');
        return sb.ToString();
    }

    private static string BuildAddressList(InternetAddressList? addresses)
    {
        if (addresses is null || addresses.Count == 0) return "NIL";

        var sb = new StringBuilder();
        sb.Append('(');
        foreach (var addr in addresses)
        {
            if (addr is MailboxAddress mailbox)
            {
                sb.Append('(');
                sb.Append(QuoteOrNil(mailbox.Name));
                sb.Append(" NIL ");
                sb.Append(QuoteOrNil(mailbox.Address.Split('@')[0]));
                sb.Append(' ');
                sb.Append(QuoteOrNil(mailbox.Address.Contains('@') ? mailbox.Address.Split('@')[1] : ""));
                sb.Append(')');
            }
            else if (addr is GroupAddress group)
            {
                sb.Append($"(NIL NIL {QuoteOrNil(group.Name)} NIL)");
                foreach (var member in group.Members.OfType<MailboxAddress>())
                {
                    sb.Append('(');
                    sb.Append(QuoteOrNil(member.Name));
                    sb.Append(" NIL ");
                    sb.Append(QuoteOrNil(member.Address.Split('@')[0]));
                    sb.Append(' ');
                    sb.Append(QuoteOrNil(member.Address.Contains('@') ? member.Address.Split('@')[1] : ""));
                    sb.Append(')');
                }
                sb.Append("(NIL NIL NIL NIL)");
            }
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string BuildBodyStructure(MimeEntity entity, bool extended)
    {
        if (entity is Multipart multipart)
        {
            var sb = new StringBuilder();
            sb.Append('(');
            foreach (var part in multipart)
            {
                sb.Append(BuildBodyStructure(part, extended));
            }
            sb.Append($" {QuoteOrNil(multipart.ContentType.MediaSubtype.ToUpperInvariant())}");

            if (extended)
            {
                // Extension data: parameters, disposition, language, location
                sb.Append(' ');
                sb.Append(BuildContentTypeParams(multipart.ContentType));
                sb.Append(" NIL NIL NIL");
            }

            sb.Append(')');
            return sb.ToString();
        }

        if (entity is MessagePart msgPart)
        {
            var sb = new StringBuilder();
            sb.Append('(');
            sb.Append(QuoteOrNil(msgPart.ContentType.MediaType.ToUpperInvariant()));
            sb.Append(' ');
            sb.Append(QuoteOrNil(msgPart.ContentType.MediaSubtype.ToUpperInvariant()));
            sb.Append(' ');
            sb.Append(BuildContentTypeParams(msgPart.ContentType));
            sb.Append(" NIL NIL ");
            sb.Append(QuoteOrNil("7BIT"));
            sb.Append(" 0");

            if (msgPart.Message != null)
            {
                sb.Append(' ');
                sb.Append(BuildEnvelope(msgPart.Message));
                sb.Append(' ');
                sb.Append(BuildBodyStructure(msgPart.Message.Body, extended));
                sb.Append(" 0"); // lines
            }

            if (extended)
            {
                sb.Append(" NIL NIL NIL NIL");
            }

            sb.Append(')');
            return sb.ToString();
        }

        if (entity is MimePart part2)
        {
            var sb = new StringBuilder();
            sb.Append('(');
            sb.Append(QuoteOrNil(part2.ContentType.MediaType.ToUpperInvariant()));
            sb.Append(' ');
            sb.Append(QuoteOrNil(part2.ContentType.MediaSubtype.ToUpperInvariant()));
            sb.Append(' ');
            sb.Append(BuildContentTypeParams(part2.ContentType));
            sb.Append(' ');
            sb.Append(QuoteOrNil(part2.ContentId));
            sb.Append(' ');
            sb.Append(QuoteOrNil(part2.ContentDescription));
            sb.Append(' ');
            sb.Append(QuoteOrNil((part2.ContentTransferEncoding.ToString() ?? "7BIT").ToUpperInvariant()));
            sb.Append(' ');

            // Size
            var size = 0L;
            try
            {
                using var ms = new MemoryStream();
                part2.Content?.DecodeTo(ms);
                size = ms.Length;
            }
            catch { }
            sb.Append(size);

            // For TEXT, add line count
            if (part2.ContentType.MediaType.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
            {
                var lines = 0;
                try
                {
                    using var ms = new MemoryStream();
                    part2.Content?.DecodeTo(ms);
                    ms.Position = 0;
                    using var reader = new StreamReader(ms);
                    while (reader.ReadLine() != null) lines++;
                }
                catch { }
                sb.Append($" {lines}");
            }

            if (extended)
            {
                sb.Append(" NIL"); // MD5
                sb.Append(' ');
                // Disposition
                if (part2.ContentDisposition != null)
                {
                    sb.Append($"({QuoteOrNil(part2.ContentDisposition.Disposition.ToUpperInvariant())}");
                    sb.Append(' ');
                    sb.Append(BuildDispositionParams(part2.ContentDisposition));
                    sb.Append(')');
                }
                else
                {
                    sb.Append("NIL");
                }
                sb.Append(" NIL NIL"); // language, location
            }

            sb.Append(')');
            return sb.ToString();
        }

        return "(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 0 0)";
    }

    private static string BuildContentTypeParams(ContentType contentType)
    {
        var parameters = contentType.Parameters;
        if (parameters.Count == 0) return "NIL";

        var sb = new StringBuilder();
        sb.Append('(');
        var first = true;
        foreach (var param in parameters)
        {
            if (!first) sb.Append(' ');
            sb.Append(QuoteOrNil(param.Name.ToUpperInvariant()));
            sb.Append(' ');
            sb.Append(QuoteOrNil(param.Value));
            first = false;
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string BuildDispositionParams(ContentDisposition disposition)
    {
        var parameters = disposition.Parameters;
        if (parameters.Count == 0) return "NIL";

        var sb = new StringBuilder();
        sb.Append('(');
        var first = true;
        foreach (var param in parameters)
        {
            if (!first) sb.Append(' ');
            sb.Append(QuoteOrNil(param.Name.ToUpperInvariant()));
            sb.Append(' ');
            sb.Append(QuoteOrNil(param.Value));
            first = false;
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string GetBodySection(MimeMessage message, string section)
    {
        if (string.IsNullOrEmpty(section) || section == "")
            return SerializeMime(message);

        if (section.Equals("HEADER", StringComparison.OrdinalIgnoreCase))
            return SerializeHeaders(message);

        if (section.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
            return SerializeBody(message);

        if (section.StartsWith("HEADER.FIELDS", StringComparison.OrdinalIgnoreCase))
        {
            var fieldsStart = section.IndexOf('(');
            var fieldsEnd = section.IndexOf(')');
            if (fieldsStart >= 0 && fieldsEnd >= 0)
            {
                var fieldNames = section[(fieldsStart + 1)..fieldsEnd].Split(' ');
                var sb = new StringBuilder();
                foreach (var name in fieldNames)
                {
                    var header = message.Headers.FirstOrDefault(h =>
                        h.Field.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (header.Field != null)
                        sb.Append($"{header.Field}: {header.Value}\r\n");
                }
                sb.Append("\r\n");
                return sb.ToString();
            }
        }

        // Numeric part references (e.g., "1", "1.2")
        if (char.IsDigit(section[0]))
        {
            var entity = NavigateToSection(message.Body, section);
            if (entity is MimePart part && part.Content != null)
            {
                using var ms = new MemoryStream();
                part.Content.DecodeTo(ms);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
            if (entity != null)
            {
                using var ms = new MemoryStream();
                entity.WriteTo(ms);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        return "";
    }

    private static MimeEntity? NavigateToSection(MimeEntity body, string section)
    {
        var parts = section.Split('.');
        var current = body;

        foreach (var partNum in parts)
        {
            if (!int.TryParse(partNum, out var idx)) break;

            if (current is Multipart multipart)
            {
                if (idx < 1 || idx > multipart.Count) return null;
                current = multipart[idx - 1];
            }
            else if (current is MessagePart msgPart && msgPart.Message != null)
            {
                current = msgPart.Message.Body;
                if (current is Multipart mp2)
                {
                    if (idx < 1 || idx > mp2.Count) return null;
                    current = mp2[idx - 1];
                }
            }
            else
            {
                return idx == 1 ? current : null;
            }
        }

        return current;
    }

    private static string ExtractSection(string item)
    {
        var start = item.IndexOf('[');
        var end = item.IndexOf(']');
        if (start < 0 || end < 0) return "";
        return item[(start + 1)..end];
    }

    private static string SerializeMime(MimeMessage message)
    {
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeHeaders(MimeMessage message)
    {
        var sb = new StringBuilder();
        foreach (var header in message.Headers)
        {
            sb.Append($"{header.Field}: {header.Value}\r\n");
        }
        sb.Append("\r\n");
        return sb.ToString();
    }

    private static string SerializeBody(MimeMessage message)
    {
        using var ms = new MemoryStream();
        message.Body.WriteTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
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

    private static string QuoteOrNil(string? value)
    {
        if (value is null) return "NIL";
        // Escape backslashes and quotes
        var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"\"{escaped}\"";
    }
}
