using CIM.Core;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CIM.Infrastructure;

/// <summary>One mutually authenticated TLS stream per exchange. The certificate fingerprint is the device ID.</summary>
public sealed class Transport : IPeerTransport
{
    private const int MaxIncoming = 32;
    private const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);
    private readonly X509Certificate2 _certificate;
    private readonly SslStreamCertificateContext _identity;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _incoming, _active;
    private Task? _listening, _shutdown;

    public string Id { get; }
    public int Port { get; private set; }
    public event Action<string>? Warning;
    public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }

    public Transport(string dataDirectory, int port = 0)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _certificate = LoadIdentity(dataDirectory);
        try
        {
            // The local identity never changes during a session. Build its chain offline once.
            // Every new connection still performs mutual TLS and verifies the remote certificate.
            _identity = SslStreamCertificateContext.Create(_certificate, null, offline: true);
            Id = Fingerprint(_certificate);
        }
        catch
        {
            _certificate.Dispose();
            throw;
        }
    }

    private static string Fingerprint(X509Certificate certificate) =>
        certificate.GetCertHashString(HashAlgorithmName.SHA256);

    private static X509Certificate2 LoadIdentity(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "identity.pfx");
        if (!File.Exists(path))
        {
            using var key = RSA.Create(3072);
            var request = new CertificateRequest("CN=CIM", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            // Never replace an existing identity, including when two instances start at once.
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = new FileStream(temp, options))
                {
                    file.Write(certificate.Export(X509ContentType.Pkcs12));
                    // Publish the identity only after its contents reach storage.
                    // An abrupt device shutdown must not leave a named empty file.
                    file.Flush(flushToDisk: true);
                }
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temp); }
        }
        return X509CertificateLoader.LoadPkcs12FromFile(path, null);
    }

    // No public CA or network lookups. Peers are identified by their exact certificate.
    private static X509ChainPolicy LocalPolicy() => new()
    {
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck
    };

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            if (_listening != null) return;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _listening = AcceptAsync(_stop.Token);
        }
    }

    public async Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
        CancellationToken cancellationToken = default)
    {
        if (!Discovery.IsLocal(peer.Address) || peer.Id == Id)
            throw new InvalidOperationException("只能连接局域网内的其他设备。");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            _active++;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            using var client = new TcpClient { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            timeout.CancelAfter(HandshakeTimeout);
            await client.ConnectAsync(peer.Address, peer.Port, timeout.Token).ConfigureAwait(false);
            using var stream = new SslStream(client.GetStream());
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "CIM",
                ClientCertificateContext = _identity,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && Fingerprint(cert) == peer.Id,
                CertificateChainPolicy = LocalPolicy(),
                EnabledSslProtocols = Protocols,
                AllowTlsResume = false,
                AllowRenegotiation = false
            }, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (!stream.IsMutuallyAuthenticated)
                throw new AuthenticationException("对端未启用双向身份认证。");
            await exchange(stream, linked.Token).ConfigureAwait(false);
        }
        finally { Release(false); }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (SocketException ex)
            {
                if (!token.IsCancellationRequested) Warning?.Invoke("无法接收连接：" + ex.Message);
                break;
            }
            lock (_gate)
            {
                if (_incoming >= MaxIncoming || token.IsCancellationRequested)
                {
                    client.Dispose();
                    continue;
                }
                _incoming++;
                _active++;
            }
            _ = ReceiveAsync(client, token);
        }
    }

    private async Task ReceiveAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using var connection = client;
            if (client.Client.RemoteEndPoint is not IPEndPoint endpoint || !Discovery.IsLocal(endpoint.Address))
                return;
            client.NoDelay = true;
            using var stream = new SslStream(client.GetStream());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(HandshakeTimeout);
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = _identity,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null,
                CertificateChainPolicy = LocalPolicy(),
                EnabledSslProtocols = Protocols,
                AllowTlsResume = false,
                AllowRenegotiation = false
            }, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            // Derive the sender ID from TLS, never from untrusted presence or message fields.
            if (stream.IsMutuallyAuthenticated && stream.RemoteCertificate is { } cert && Handler is { } handler)
            {
                var sender = Fingerprint(cert);
                if (sender != Id)
                    await handler(sender, endpoint.Address, stream, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // A failed or malformed exchange affects this connection only.
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally { Release(true); }
    }

    private void Release(bool incoming)
    {
        lock (_gate)
        {
            if (incoming) _incoming--;
            if (--_active == 0 && _stop.IsCancellationRequested) _drained.TrySetResult();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_listening != null) await _listening.ConfigureAwait(false);
        _listener.Stop();
        lock (_gate)
        {
            if (_active == 0) _drained.TrySetResult();
        }
        await _drained.Task.ConfigureAwait(false);
        _certificate.Dispose();
        _stop.Dispose();
    }
}
