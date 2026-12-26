using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MimeKit;

namespace TelegramMailMcp.Tests;

/// <summary>
/// Minimal plaintext SMTP server for integration tests. It supports EHLO, AUTH PLAIN/LOGIN,
/// MAIL FROM, RCPT TO, DATA and QUIT and captures the messages accepted from MailKit.
/// TLS is intentionally not implemented here; it is provided by MailKit in production.
/// </summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentQueue<CapturedSmtpMessage> _messages = new();
    private int _authenticatedSessions;

    public string Username { get; }
    public string Password { get; }
    public int Port { get; }
    public IReadOnlyList<CapturedSmtpMessage> Messages => _messages.ToArray();
    public int AuthenticatedSessions => Volatile.Read(ref _authenticatedSessions);

    public FakeSmtpServer(string username = "robot@example.test", string password = "test-app-password")
    {
        Username = username;
        Password = password;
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
                await SendAsync(stream, "220 fake-smtp.local ESMTP ready", cancellationToken);
                var authenticated = false;
                string? mailFrom = null;
                var recipients = new List<string>();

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

                    var command = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();
                    var argument = line.Length > command.Length ? line[(command.Length + 1)..] : string.Empty;
                    switch (command)
                    {
                        case "EHLO":
                            await SendAsync(stream, "250-fake-smtp.local", cancellationToken);
                            await SendAsync(stream, "250-AUTH PLAIN LOGIN", cancellationToken);
                            await SendAsync(stream, "250-8BITMIME", cancellationToken);
                            await SendAsync(stream, "250 SIZE 10485760", cancellationToken);
                            break;

                        case "HELO":
                            await SendAsync(stream, "250 fake-smtp.local", cancellationToken);
                            break;

                        case "AUTH":
                            authenticated = await HandleAuthAsync(stream, argument, cancellationToken);
                            break;

                        case "MAIL":
                            if (!authenticated)
                            {
                                await SendAsync(stream, "530 5.7.0 Authentication required", cancellationToken);
                                break;
                            }

                            mailFrom = ExtractMailbox(argument);
                            recipients.Clear();
                            await SendAsync(stream, "250 2.1.0 Sender OK", cancellationToken);
                            break;

                        case "RCPT":
                            if (mailFrom is null)
                            {
                                await SendAsync(stream, "503 5.5.1 Need MAIL first", cancellationToken);
                                break;
                            }

                            recipients.Add(ExtractMailbox(argument));
                            await SendAsync(stream, "250 2.1.5 Recipient OK", cancellationToken);
                            break;

                        case "DATA":
                            if (mailFrom is null || recipients.Count == 0)
                            {
                                await SendAsync(stream, "503 5.5.1 Need MAIL and RCPT first", cancellationToken);
                                break;
                            }

                            await SendAsync(stream, "354 End data with <CR><LF>.<CR><LF>", cancellationToken);
                            var data = new StringBuilder();
                            while (true)
                            {
                                var dataLine = await ReadLineAsync(stream, cancellationToken)
                                    ?? throw new IOException("Connection closed during DATA.");
                                if (dataLine == ".")
                                {
                                    break;
                                }

                                if (dataLine.StartsWith("..", StringComparison.Ordinal))
                                {
                                    dataLine = dataLine[1..];
                                }

                                data.Append(dataLine).Append("\r\n");
                            }

                            using (var mimeStream = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString())))
                            {
                                var parsed = await MimeMessage.LoadAsync(mimeStream, cancellationToken);
                                _messages.Enqueue(new CapturedSmtpMessage(mailFrom, [.. recipients], parsed, data.ToString()));
                            }

                            mailFrom = null;
                            recipients.Clear();
                            await SendAsync(stream, "250 2.0.0 Message accepted for delivery", cancellationToken);
                            break;

                        case "RSET":
                            mailFrom = null;
                            recipients.Clear();
                            await SendAsync(stream, "250 2.0.0 Reset", cancellationToken);
                            break;

                        case "NOOP":
                            await SendAsync(stream, "250 2.0.0 OK", cancellationToken);
                            break;

                        case "QUIT":
                            await SendAsync(stream, "221 2.0.0 Bye", cancellationToken);
                            return;

                        default:
                            await SendAsync(stream, "502 5.5.1 Command not implemented", cancellationToken);
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task<bool> HandleAuthAsync(NetworkStream stream, string argument, CancellationToken cancellationToken)
    {
        var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var mechanism = parts.Length > 0 ? parts[0].ToUpperInvariant() : string.Empty;
        string? username;
        string? password;

        try
        {
            if (mechanism == "PLAIN")
            {
                var response = parts.Length > 1 ? parts[1] : null;
                if (response is null)
                {
                    await SendAsync(stream, "334 ", cancellationToken);
                    response = await ReadLineAsync(stream, cancellationToken) ?? string.Empty;
                }

                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(response));
                var fields = decoded.Split('\0');
                username = fields.Length >= 3 ? fields[1] : string.Empty;
                password = fields.Length >= 3 ? fields[2] : string.Empty;
            }
            else if (mechanism == "LOGIN")
            {
                if (parts.Length > 1)
                {
                    username = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
                }
                else
                {
                    await SendAsync(stream, "334 VXNlcm5hbWU6", cancellationToken);
                    username = Encoding.UTF8.GetString(Convert.FromBase64String(await ReadLineAsync(stream, cancellationToken) ?? string.Empty));
                }

                await SendAsync(stream, "334 UGFzc3dvcmQ6", cancellationToken);
                password = Encoding.UTF8.GetString(Convert.FromBase64String(await ReadLineAsync(stream, cancellationToken) ?? string.Empty));
            }
            else
            {
                await SendAsync(stream, "504 5.5.4 Unsupported authentication mechanism", cancellationToken);
                return false;
            }
        }
        catch (FormatException)
        {
            await SendAsync(stream, "501 5.5.2 Invalid base64", cancellationToken);
            return false;
        }

        if (string.Equals(username, Username, StringComparison.Ordinal) && string.Equals(password, Password, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _authenticatedSessions);
            await SendAsync(stream, "235 2.7.0 Authentication successful", cancellationToken);
            return true;
        }

        await SendAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken);
        return false;
    }

    private static string ExtractMailbox(string argument)
    {
        var colon = argument.IndexOf(':');
        var value = colon >= 0 ? argument[(colon + 1)..].Trim() : argument.Trim();
        if (value.StartsWith('<'))
        {
            var end = value.IndexOf('>');
            if (end > 0)
            {
                value = value[1..end];
            }
        }

        return value;
    }

    private static async Task SendAsync(NetworkStream stream, string line, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        await stream.WriteAsync(bytes, cancellationToken);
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

public sealed class CapturedSmtpMessage(string mailFrom, IReadOnlyList<string> recipients, MimeMessage message, string raw)
{
    public string MailFrom { get; } = mailFrom;
    public IReadOnlyList<string> Recipients { get; } = recipients;
    public MimeMessage Message { get; } = message;
    public string Raw { get; } = raw;
}
