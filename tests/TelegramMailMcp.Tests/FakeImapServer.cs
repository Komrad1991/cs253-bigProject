using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MimeKit;

namespace TelegramMailMcp.Tests;

public sealed record FakeImapMessage(uint Uid, MimeMessage Message, MessageFlags Flags, DateTimeOffset InternalDate, byte[] Raw);

public sealed class FakeImapMailbox(string name, IEnumerable<FakeImapMessage> messages)
{
    public string Name { get; } = name;
    public List<FakeImapMessage> Messages { get; } = [.. messages.OrderBy(message => message.Uid)];
}

/// <summary>
/// A very small plaintext IMAP4rev1 test double covering the commands issued by MailKit for
/// EXAMINE, UID SEARCH, UID FETCH summaries/BODY.PEEK[] and LIST. It is not an IMAP server implementation.
/// </summary>
public sealed class FakeImapServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly List<FakeImapMailbox> _mailboxes;
    private readonly ConcurrentQueue<string> _commands = new();

    public string Username { get; }
    public string Password { get; }
    public int Port { get; }
    public IReadOnlyList<string> Commands => _commands.ToArray();

    public FakeImapServer(IEnumerable<FakeImapMailbox> mailboxes, string username = "robot@example.test", string password = "test-app-password")
    {
        Username = username;
        Password = password;
        _mailboxes = [.. mailboxes];
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => HandleClientAsync(client, _stop.Token), CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            try
            {
                await WriteAsciiAsync(stream, "* OK [CAPABILITY IMAP4rev1 AUTH=PLAIN AUTH=LOGIN SASL-IR NAMESPACE] Fake IMAP ready\r\n", cancellationToken);
                var authenticated = false;
                FakeImapMailbox? selected = null;
                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await ReadLineAsync(stream, cancellationToken);
                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length == 0)
                    {
                        continue;
                    }

                    _commands.Enqueue(line);
                    var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        continue;
                    }

                    var tag = parts[0];
                    var command = parts[1].ToUpperInvariant();
                    var arguments = parts.Length > 2 ? parts[2] : string.Empty;
                    switch (command)
                    {
                        case "CAPABILITY":
                            await WriteAsciiAsync(stream, "* CAPABILITY IMAP4rev1 AUTH=PLAIN AUTH=LOGIN SASL-IR NAMESPACE\r\n" + tag + " OK CAPABILITY completed\r\n", cancellationToken);
                            break;

                        case "NOOP":
                            await WriteAsciiAsync(stream, tag + " OK NOOP completed\r\n", cancellationToken);
                            break;

                        case "LOGOUT":
                            await WriteAsciiAsync(stream, "* BYE Fake IMAP logging out\r\n" + tag + " OK LOGOUT completed\r\n", cancellationToken);
                            return;

                        case "AUTHENTICATE":
                            authenticated = await HandleAuthenticateAsync(stream, tag, arguments, cancellationToken);
                            break;

                        case "LOGIN":
                            authenticated = await HandleLoginAsync(stream, tag, arguments, cancellationToken);
                            break;

                        case "NAMESPACE" when authenticated:
                            await WriteAsciiAsync(stream, "* NAMESPACE ((\"\" \"/\")) NIL NIL\r\n" + tag + " OK NAMESPACE completed\r\n", cancellationToken);
                            break;

                        case "LIST" when authenticated:
                            await HandleListAsync(stream, tag, arguments, cancellationToken);
                            break;

                        case "STATUS" when authenticated:
                            await HandleStatusAsync(stream, tag, arguments, cancellationToken);
                            break;

                        case "EXAMINE" or "SELECT" when authenticated:
                            selected = FindMailbox(UnquoteFirstToken(arguments));
                            if (selected is null)
                            {
                                await WriteAsciiAsync(stream, tag + " NO Mailbox does not exist\r\n", cancellationToken);
                            }
                            else
                            {
                                await HandleSelectAsync(stream, tag, selected, command == "EXAMINE", cancellationToken);
                            }

                            break;

                        case "UID" when authenticated && selected is not null:
                            await HandleUidAsync(stream, tag, selected, arguments, cancellationToken);
                            break;

                        default:
                            if (!authenticated)
                            {
                                await WriteAsciiAsync(stream, tag + " NO Authenticate first\r\n", cancellationToken);
                            }
                            else
                            {
                                await WriteAsciiAsync(stream, tag + " BAD Unsupported command\r\n", cancellationToken);
                            }

                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task<bool> HandleAuthenticateAsync(NetworkStream stream, string tag, string arguments, CancellationToken cancellationToken)
    {
        var pieces = arguments.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length == 0)
        {
            await WriteAsciiAsync(stream, tag + " BAD Missing mechanism\r\n", cancellationToken);
            return false;
        }

        var mechanism = pieces[0].ToUpperInvariant();
        string response;
        if (mechanism == "PLAIN")
        {
            if (pieces.Length > 1)
            {
                response = pieces[1].Trim();
            }
            else
            {
                await WriteAsciiAsync(stream, "+ \r\n", cancellationToken);
                response = (await ReadLineAsync(stream, cancellationToken) ?? string.Empty).Trim();
            }

            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(response)).Split('\0');
                if (decoded.Length >= 3 && decoded[1] == Username && decoded[2] == Password)
                {
                    await WriteAsciiAsync(stream, tag + " OK AUTHENTICATE completed\r\n", cancellationToken);
                    return true;
                }
            }
            catch (FormatException)
            {
            }
        }
        else if (mechanism == "LOGIN")
        {
            await WriteAsciiAsync(stream, "+ VXNlcm5hbWU6\r\n", cancellationToken);
            var username = await ReadOptionalBase64Async(stream, cancellationToken);
            await WriteAsciiAsync(stream, "+ UGFzc3dvcmQ6\r\n", cancellationToken);
            var password = await ReadOptionalBase64Async(stream, cancellationToken);
            if (username == Username && password == Password)
            {
                await WriteAsciiAsync(stream, tag + " OK AUTHENTICATE completed\r\n", cancellationToken);
                return true;
            }
        }
        else
        {
            await WriteAsciiAsync(stream, tag + " NO Unsupported authentication mechanism\r\n", cancellationToken);
            return false;
        }

        await WriteAsciiAsync(stream, tag + " NO [AUTHENTICATIONFAILED] Invalid credentials\r\n", cancellationToken);
        return false;
    }

    private async Task<bool> HandleLoginAsync(NetworkStream stream, string tag, string arguments, CancellationToken cancellationToken)
    {
        var values = ParseTokens(arguments);
        if (values.Count >= 2 && values[0] == Username && values[1] == Password)
        {
            await WriteAsciiAsync(stream, tag + " OK LOGIN completed\r\n", cancellationToken);
            return true;
        }

        await WriteAsciiAsync(stream, tag + " NO [AUTHENTICATIONFAILED] Invalid credentials\r\n", cancellationToken);
        return false;
    }

    private async Task HandleListAsync(NetworkStream stream, string tag, string arguments, CancellationToken cancellationToken)
    {
        var tokens = ParseTokens(arguments);
        var pattern = tokens.Count >= 2 ? tokens[1] : "*";
        var response = new StringBuilder();
        foreach (var mailbox in _mailboxes)
        {
            if (pattern is "*" or "%" or "" || mailbox.Name.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                response.Append("* LIST (\\HasNoChildren) \"/\" \"").Append(mailbox.Name).Append("\"\r\n");
            }
        }

        response.Append(tag).Append(" OK LIST completed\r\n");
        await WriteAsciiAsync(stream, response.ToString(), cancellationToken);
    }

    private async Task HandleStatusAsync(NetworkStream stream, string tag, string arguments, CancellationToken cancellationToken)
    {
        var tokens = ParseTokens(arguments);
        var mailbox = tokens.Count > 0 ? FindMailbox(tokens[0]) : null;
        if (mailbox is null)
        {
            await WriteAsciiAsync(stream, tag + " NO Mailbox does not exist\r\n", cancellationToken);
            return;
        }

        var response = new StringBuilder("* STATUS \"").Append(mailbox.Name).Append("\" (");
        var maxUid = mailbox.Messages.Count == 0 ? 0u : mailbox.Messages.Max(message => message.Uid);
        response.Append("MESSAGES ").Append(mailbox.Messages.Count)
            .Append(" RECENT 0 UIDNEXT ").Append(maxUid + 1)
            .Append(" UIDVALIDITY 1 UNSEEN ").Append(mailbox.Messages.Count(message => !message.Flags.HasFlag(MessageFlags.Seen)))
            .Append(")\r\n").Append(tag).Append(" OK STATUS completed\r\n");
        await WriteAsciiAsync(stream, response.ToString(), cancellationToken);
    }

    private async Task HandleSelectAsync(NetworkStream stream, string tag, FakeImapMailbox mailbox, bool readOnly, CancellationToken cancellationToken)
    {
        var maxUid = mailbox.Messages.Count == 0 ? 0u : mailbox.Messages.Max(message => message.Uid);
        var unseen = mailbox.Messages.Count(message => !message.Flags.HasFlag(MessageFlags.Seen));
        var response = new StringBuilder()
            .Append("* ").Append(mailbox.Messages.Count).Append(" EXISTS\r\n")
            .Append("* 0 RECENT\r\n")
            .Append("* OK [UIDVALIDITY 1] UIDs valid\r\n")
            .Append("* OK [UIDNEXT ").Append(maxUid + 1).Append("] Predicted next UID\r\n")
            .Append("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)\r\n")
            .Append("* OK [PERMANENTFLAGS ()] No permanent flags permitted\r\n")
            .Append("* OK [UNSEEN ").Append(unseen).Append("] First unseen\r\n")
            .Append(tag).Append(readOnly ? " OK [READ-ONLY] EXAMINE completed\r\n" : " OK [READ-WRITE] SELECT completed\r\n");
        await WriteAsciiAsync(stream, response.ToString(), cancellationToken);
    }

    private async Task HandleUidAsync(NetworkStream stream, string tag, FakeImapMailbox mailbox, string arguments, CancellationToken cancellationToken)
    {
        var pieces = arguments.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length == 0)
        {
            await WriteAsciiAsync(stream, tag + " BAD Missing UID command\r\n", cancellationToken);
            return;
        }

        var subcommand = pieces[0].ToUpperInvariant();
        var rest = pieces.Length > 1 ? pieces[1] : string.Empty;
        if (subcommand == "SEARCH")
        {
            var upper = rest.ToUpperInvariant();
            IEnumerable<FakeImapMessage> matches = mailbox.Messages;
            if (upper.Contains("UNSEEN", StringComparison.Ordinal))
            {
                matches = matches.Where(message => !message.Flags.HasFlag(MessageFlags.Seen));
            }
            else if (upper.Contains("SEEN", StringComparison.Ordinal))
            {
                matches = matches.Where(message => message.Flags.HasFlag(MessageFlags.Seen));
            }

            var ids = string.Join(" ", matches.Select(message => message.Uid));
            await WriteAsciiAsync(stream, "* SEARCH" + (ids.Length > 0 ? " " + ids : string.Empty) + "\r\n" + tag + " OK SEARCH completed\r\n", cancellationToken);
            return;
        }

        if (subcommand == "FETCH")
        {
            var split = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (split.Length < 2)
            {
                await WriteAsciiAsync(stream, tag + " BAD Missing FETCH arguments\r\n", cancellationToken);
                return;
            }

            var ids = ParseUidSet(split[0]);
            var items = split[1];
            var wantsWholeMessage = items.Contains("BODY.PEEK[]", StringComparison.OrdinalIgnoreCase) ||
                                    items.Contains("BODY[]", StringComparison.OrdinalIgnoreCase);
            foreach (var uid in ids)
            {
                var index = mailbox.Messages.FindIndex(message => message.Uid == uid);
                if (index < 0)
                {
                    continue;
                }

                var message = mailbox.Messages[index];
                var sequence = index + 1;
                if (wantsWholeMessage)
                {
                    await WriteAsciiAsync(stream, $"* {sequence} FETCH (UID {message.Uid} BODY[] {{{message.Raw.Length}}}\r\n", cancellationToken);
                    await stream.WriteAsync(message.Raw, cancellationToken);
                    await WriteAsciiAsync(stream, ")\r\n", cancellationToken);
                }
                else
                {
                    await HandleSummaryFetchAsync(stream, sequence, message, cancellationToken);
                }
            }

            await WriteAsciiAsync(stream, tag + " OK UID FETCH completed\r\n", cancellationToken);
            return;
        }

        await WriteAsciiAsync(stream, tag + " BAD Unsupported UID command\r\n", cancellationToken);
    }

    private static async Task HandleSummaryFetchAsync(NetworkStream stream, int sequence, FakeImapMessage message, CancellationToken cancellationToken)
    {
        await WriteAsciiAsync(stream, $"* {sequence} FETCH (UID {message.Uid} FLAGS ({FormatFlags(message.Flags)}) INTERNALDATE \"{FormatDate(message.InternalDate, rfc2822: false)}\" RFC822.SIZE {message.Raw.Length} ENVELOPE ", cancellationToken);
        var envelope = BuildEnvelope(message.Message);
        await stream.WriteAsync(envelope, cancellationToken);
        await WriteAsciiAsync(stream, ")\r\n", cancellationToken);
    }

    private static byte[] BuildEnvelope(MimeMessage message)
    {
        using var output = new MemoryStream();
        output.WriteByte((byte)'(');
        WriteNString(output, message.Date == default ? null : FormatDate(message.Date, rfc2822: true));
        output.WriteByte((byte)' ');
        WriteNString(output, message.Subject);
        output.WriteByte((byte)' ');
        WriteAddressList(output, message.From);
        output.WriteByte((byte)' ');
        WriteAddressList(output, message.From);
        output.WriteByte((byte)' ');
        WriteAddressList(output, message.ReplyTo.Count > 0 ? message.ReplyTo : message.From);
        output.WriteByte((byte)' ');
        WriteAddressList(output, message.To);
        output.WriteByte((byte)' ');
        WriteAddressList(output, message.Cc);
        output.WriteByte((byte)' ');
        WriteAddressList(output, message.Bcc);
        output.WriteByte((byte)' ');
        WriteNString(output, message.InReplyTo);
        output.WriteByte((byte)' ');
        WriteNString(output, message.MessageId is null ? null : message.MessageId.StartsWith('<') ? message.MessageId : $"<{message.MessageId}>");
        output.WriteByte((byte)')');
        return output.ToArray();
    }

    private static void WriteAddressList(Stream output, InternetAddressList? list)
    {
        var mailboxes = list?.OfType<MailboxAddress>().ToList() ?? [];
        if (mailboxes.Count == 0)
        {
            WriteAscii(output, "NIL");
            return;
        }

        output.WriteByte((byte)'(');
        foreach (var mailbox in mailboxes)
        {
            var at = mailbox.Address.LastIndexOf('@');
            var local = at > 0 ? mailbox.Address[..at] : mailbox.Address;
            var host = at > 0 ? mailbox.Address[(at + 1)..] : string.Empty;
            // Address list: '(' address* ')'; each address: '(' name route mailbox host ')'.
            WriteAscii(output, "(");
            WriteNString(output, mailbox.Name);
            output.WriteByte((byte)' ');
            WriteAscii(output, "NIL ");
            WriteNString(output, local);
            output.WriteByte((byte)' ');
            WriteNString(output, host);
            WriteAscii(output, ")");
        }

        output.WriteByte((byte)')');
    }

    private static void WriteNString(Stream output, string? value)
    {
        if (value is null)
        {
            WriteAscii(output, "NIL");
            return;
        }

        if (value.All(symbol => symbol is >= ' ' and <= '~') && !value.Contains('"') && !value.Contains('\\') && value.Length < 500)
        {
            WriteAscii(output, "\"" + value + "\"");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        WriteAscii(output, "{" + bytes.Length + "}\r\n");
        output.Write(bytes);
    }

    private static void WriteAscii(Stream output, string value)
    {
        output.Write(Encoding.ASCII.GetBytes(value));
    }

    private static string FormatFlags(MessageFlags flags)
    {
        var values = new List<string>();
        if (flags.HasFlag(MessageFlags.Seen)) values.Add("\\Seen");
        if (flags.HasFlag(MessageFlags.Answered)) values.Add("\\Answered");
        if (flags.HasFlag(MessageFlags.Flagged)) values.Add("\\Flagged");
        if (flags.HasFlag(MessageFlags.Deleted)) values.Add("\\Deleted");
        if (flags.HasFlag(MessageFlags.Draft)) values.Add("\\Draft");
        return string.Join(" ", values);
    }

    private static string FormatDate(DateTimeOffset value, bool rfc2822)
    {
        var format = rfc2822 ? "ddd, dd MMM yyyy HH:mm:ss " : "dd-MMM-yyyy HH:mm:ss ";
        var offset = value.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", string.Empty, StringComparison.Ordinal);
        return value.ToString(format, CultureInfo.InvariantCulture) + offset;
    }

    private static IEnumerable<uint> ParseUidSet(string set)
    {
        var result = new List<uint>();
        foreach (var part in set.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split(':', 2);
            if (range.Length == 2 &&
                uint.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start) &&
                uint.TryParse(range[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end))
            {
                // MailKit asks for newest-first UID sets such as "103:101"; a sequence range
                // may be written in either direction.
                var step = start <= end ? 1L : -1L;
                for (var value = (long)start; ; value += step)
                {
                    result.Add((uint)value);
                    if (value == end)
                    {
                        break;
                    }
                }
            }
            else if (uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var single))
            {
                result.Add(single);
            }
        }

        return result;
    }

    private FakeImapMailbox? FindMailbox(string name) =>
        _mailboxes.FirstOrDefault(mailbox => mailbox.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string UnquoteFirstToken(string value)
    {
        var tokens = ParseTokens(value);
        return tokens.Count > 0 ? tokens[0] : string.Empty;
    }

    private static List<string> ParseTokens(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var escaped = false;
        foreach (var symbol in input)
        {
            if (quoted)
            {
                if (escaped)
                {
                    current.Append(symbol);
                    escaped = false;
                }
                else if (symbol == '\\')
                {
                    escaped = true;
                }
                else if (symbol == '"')
                {
                    quoted = false;
                }
                else
                {
                    current.Append(symbol);
                }
            }
            else if (symbol == '"')
            {
                quoted = true;
            }
            else if (char.IsWhiteSpace(symbol))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(symbol);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static async Task<string?> ReadOptionalBase64Async(NetworkStream stream, CancellationToken cancellationToken)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(await ReadLineAsync(stream, cancellationToken) ?? string.Empty));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static async Task WriteAsciiAsync(NetworkStream stream, string value, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(value), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        var bytes = new List<byte>(128);
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
            }

            if (buffer[0] == '\n')
            {
                if (bytes.Count > 0 && bytes[^1] == '\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }

                return Encoding.UTF8.GetString(bytes.ToArray());
            }

            bytes.Add(buffer[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or AggregateException)
        {
        }

        _stop.Dispose();
    }
}
