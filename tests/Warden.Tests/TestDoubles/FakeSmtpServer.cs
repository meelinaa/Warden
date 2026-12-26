using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Small mail server that can only be reached from this computer. It really encrypts its connections
/// and uses a self-signed certificate, so clients must not trust it by default.
/// </summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, port: 0); // 0: Windows or Linux chooses a free port.
    private readonly CancellationTokenSource _stopping = new();
    private readonly bool _offersStartTls;
    private readonly bool _encryptsOnConnect;
    private readonly Task _acceptTask;

    public FakeSmtpServer(bool offersStartTls = true, bool encryptsOnConnect = false)
    {
        _offersStartTls = offersStartTls && !encryptsOnConnect;
        _encryptsOnConnect = encryptsOnConnect;
        _listener.Start();
        _acceptTask = AcceptClientsAsync();
    }

    public bool RejectsEmails { get; init; }

    /// <summary>
    /// Addresses that the server does not know. It rejects them like a real server (550).
    /// </summary>
    public IReadOnlyList<string> UnknownRecipients { get; init; } = [];

    /// <summary>
    /// Addresses that the server only rejects for now, for example because of greylisting (450).
    /// </summary>
    public IReadOnlyList<string> BusyRecipients { get; init; } = [];

    /// <summary>
    /// Every address that a client has asked for, whether the server knows it or not.
    /// </summary>
    public ConcurrentQueue<string> Recipients { get; } = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public X509Certificate2 Certificate { get; } = CreateCertificate();

    /// <summary>
    /// Everything that clients have sent: commands, logins and emails. Encrypted entries begin with "TLS: ".
    /// </summary>
    public ConcurrentQueue<string> Received { get; } = new();

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        _listener.Stop();
        await _acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
        Certificate.Dispose();
        _stopping.Dispose();
    }

    private async Task AcceptClientsAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                await HandleClientAsync(client.GetStream(), _stopping.Token);
            }
            catch (Exception)
            {
                // The client has closed the connection, for example because it does not trust the certificate, or the test is over.
            }
        }
    }

    private async Task HandleClientAsync(Stream stream, CancellationToken ct)
    {
        if (_encryptsOnConnect)
            stream = await EncryptAsync(stream, ct);

        await WriteLineAsync(stream, "220 localhost ready", ct);

        while (await ReadLineAsync(stream, ct) is { } line)
        {
            var prefix = stream is SslStream ? "TLS: " : "";
            switch (line.Split(' ')[0].ToUpperInvariant())
            {
                case "EHLO":
                    Received.Enqueue($"{prefix}EHLO");
                    await WriteLineAsync(stream, "250-localhost", ct);
                    if (_offersStartTls && stream is not SslStream)
                        await WriteLineAsync(stream, "250-STARTTLS", ct);
                    await WriteLineAsync(stream, "250 AUTH PLAIN", ct);
                    break;

                case "STARTTLS":
                    Received.Enqueue($"{prefix}STARTTLS");
                    await WriteLineAsync(stream, "220 go ahead", ct);
                    stream = await EncryptAsync(stream, ct);
                    break;

                case "AUTH": // "AUTH PLAIN", followed by the user name and the password in Base64
                    var login = Encoding.UTF8.GetString(Convert.FromBase64String(line.Split(' ')[2])).Split('\0');
                    Received.Enqueue($"{prefix}LOGIN {login[1]} {login[2]}");
                    await WriteLineAsync(stream, login[2].StartsWith("wrong") ? "535 rejected" : "235 accepted", ct);
                    break;

                case "DATA":
                    await WriteLineAsync(stream, "354 send the email", ct);
                    var email = new StringBuilder();
                    while (await ReadLineAsync(stream, ct) is { } emailLine && emailLine != ".")
                        email.Append(emailLine).Append('\n');
                    Received.Enqueue($"{prefix}EMAIL {email}");
                    await WriteLineAsync(stream, RejectsEmails ? "554 looks like spam" : "250 accepted", ct);
                    break;

                case "RCPT": // "RCPT TO:<name@example.com>"
                    var recipient = line[(line.IndexOf('<') + 1)..line.IndexOf('>')];
                    Recipients.Enqueue(recipient);
                    await WriteLineAsync(stream, UnknownRecipients.Contains(recipient) ? "550 5.1.1 unknown user"
                        : BusyRecipients.Contains(recipient) ? "450 4.2.0 greylisted, try again later" : "250 ok", ct);
                    break;

                case "QUIT":
                    await WriteLineAsync(stream, "221 bye", ct);
                    return;

                default:
                    await WriteLineAsync(stream, "250 ok", ct);
                    break;
            }
        }
    }

    private async Task<Stream> EncryptAsync(Stream stream, CancellationToken ct)
    {
        var sslStream = new SslStream(stream);
        await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, ct);
        return sslStream;
    }

    private static Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
        => stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), ct).AsTask();

    /// <summary>
    /// Reads byte by byte. Reading more at once could already take the beginning of the encrypted data.
    /// </summary>
    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var line = new List<byte>();
        var buffer = new byte[1];

        while (await stream.ReadAsync(buffer, ct) == 1)
        {
            if (buffer[0] == '\n')
                return Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
            line.Add(buffer[0]);
        }

        return null; // The client has closed the connection.
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        // Without this detour, Windows cannot use the key for TLS.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null);
    }
}
