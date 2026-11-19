using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>A WebSocket opening handshake a test server received: its request line and headers (names lowercase).</summary>
internal sealed record Handshake(string RequestLine, IReadOnlyDictionary<string, string> Headers)
{
    public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var value) ? value : null;
}

/// <summary>
/// A WebSocket server for tests, in this process, on a free port of 127.0.0.1 (RFC 6455 over a
/// <see cref="TcpListener"/>, the framing by <see cref="WebSocket.CreateFromStream(Stream, WebSocketCreationOptions)"/>):
/// it records each handshake, and can answer it with a redirect, accept compression when it is
/// offered, or never answer it (a black hole).
/// </summary>
internal sealed class WsServer : IAsyncDisposable
{
    private const string Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<WsConnection, Task> _onConnection;
    private readonly List<TcpClient> _tcp = [];
    private readonly List<WsConnection> _clients = [];
    private readonly List<Handshake> _handshakes = [];
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;
    private int _holesClosed;

    public WsServer(Func<WsConnection, Task> onConnection)
    {
        _onConnection = onConnection;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    /// <summary>Answers each handshake with a redirect (302) to this location.</summary>
    public string? RedirectTo { get; set; }

    /// <summary>Takes each TCP connection and never answers its handshake.</summary>
    public bool BlackHole { get; set; }

    /// <summary>Accepts permessage-deflate when a client offers it (none should).</summary>
    public bool AcceptCompression { get; set; }

    /// <summary>Adds to its handshake's answer a header of this many bytes (a head no client should hold).</summary>
    public int HandshakeHeaderBytes { get; set; }

    /// <summary>In a black hole, the connections their client closed (or the server ended).</summary>
    public int HolesClosed => Volatile.Read(ref _holesClosed);

    /// <summary>The handshakes received, in order.</summary>
    public IReadOnlyList<Handshake> Handshakes
    {
        get
        {
            lock (_handshakes)
            {
                return [.. _handshakes];
            }
        }
    }

    /// <summary>The connections open now.</summary>
    public IReadOnlyList<WsConnection> Clients
    {
        get
        {
            lock (_clients)
            {
                return [.. _clients.Where(client => client.IsOpen)];
            }
        }
    }

    /// <summary>Ends every connection at once (no close frame).</summary>
    public void TerminateAll()
    {
        WsConnection[] clients;
        TcpClient[] tcp;
        lock (_clients)
        {
            clients = [.. _clients];
            tcp = [.. _tcp];
        }
        foreach (var client in clients)
        {
            client.Terminate();
        }
        foreach (var connection in tcp)
        {
            connection.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        await _stop.CancelAsync();
        _listener.Stop();
        TerminateAll();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            lock (_clients)
            {
                _tcp.Add(client);
            }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var handshake = await ReadHandshakeAsync(stream);
            if (handshake is null)
            {
                client.Dispose();
                return;
            }
            lock (_handshakes)
            {
                _handshakes.Add(handshake);
            }
            if (BlackHole)
            {
                // Held open, never answered: the client's handshake runs out of time. Its end is counted.
                try
                {
                    var buffer = new byte[1024];
                    while (await stream.ReadAsync(buffer, _stop.Token) > 0)
                    {
                    }
                }
                catch (Exception)
                {
                    // Gone, or the server stopped.
                }
                Interlocked.Increment(ref _holesClosed);
                client.Dispose();
                return;
            }
            if (RedirectTo is { } location)
            {
                await WriteAsync(stream, $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                client.Dispose();
                return;
            }
            var key = handshake.Header("sec-websocket-key") ?? "";
#pragma warning disable CA5350 // RFC 6455's handshake is SHA-1 of the key: no security of the tests rests on it.
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + Guid)));
#pragma warning restore CA5350
            var compress = AcceptCompression && (handshake.Header("sec-websocket-extensions")?.Contains("permessage-deflate", StringComparison.Ordinal) ?? false);
            var response = new StringBuilder()
                .Append("HTTP/1.1 101 Switching Protocols\r\n")
                .Append("Upgrade: websocket\r\n")
                .Append("Connection: Upgrade\r\n")
                .Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
            if (compress)
            {
                response.Append("Sec-WebSocket-Extensions: permessage-deflate\r\n");
            }
            if (HandshakeHeaderBytes > 0)
            {
                // Its line, written a piece at a time: the client may stop reading it.
                await WriteAsync(stream, response.Append("X-Long: ").ToString());
                response.Clear();
                var piece = new string('a', 64 * 1024);
                for (var left = HandshakeHeaderBytes; left > 0; left -= piece.Length)
                {
                    await WriteAsync(stream, left >= piece.Length ? piece : piece[..left]);
                }
                response.Append("\r\n");
            }
            response.Append("\r\n");
            await WriteAsync(stream, response.ToString());
            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.Zero,
                DangerousDeflateOptions = compress ? new WebSocketDeflateOptions() : null,
            });
            var connection = new WsConnection(socket, client, handshake);
            lock (_clients)
            {
                _clients.Add(connection);
            }
            await _onConnection(connection);
        }
        catch (Exception)
        {
            client.Dispose();
        }
    }

    private static Task WriteAsync(Stream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    /// <summary>The request line and headers, up to the blank line (16 KiB at most).</summary>
    private static async Task<Handshake?> ReadHandshakeAsync(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 16 * 1024)
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return null;
            }
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
            {
                break;
            }
        }
        var lines = Encoding.UTF8.GetString([.. bytes]).Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
            }
        }
        return new Handshake(lines[0], headers);
    }
}

/// <summary>One client's WebSocket on a <see cref="WsServer"/>: its messages read, its sends one at a time.</summary>
#pragma warning disable CA1001 // The semaphore holds no handle until a wait blocks; a connection ends with its socket.
internal sealed class WsConnection(WebSocket socket, TcpClient client, Handshake handshake)
#pragma warning restore CA1001
{
    private readonly SemaphoreSlim _sending = new(1, 1);

    public WebSocket Socket { get; } = socket;

    public Handshake Handshake { get; } = handshake;

    public bool IsOpen => Socket.State == WebSocketState.Open;

    /// <summary>Sends <paramref name="text"/> as one text message; nothing once the socket is not open.</summary>
    public async Task SendAsync(string text)
    {
        await _sending.WaitAsync();
        try
        {
            if (IsOpen)
            {
                await Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // The client went away.
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>Each text message of the client (16 MiB at most), until it closes or fails.</summary>
    public async Task ReadAllAsync(Func<string, Task> onMessage)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (IsOpen)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await Socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await CloseAsync();
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > 16 << 20)
                    {
                        Terminate();
                        return;
                    }
                }
                while (!result.EndOfMessage);
                await onMessage(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            }
        }
        catch (Exception)
        {
            Terminate();
        }
    }

    private async Task CloseAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(1000);
            await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }
        catch (Exception)
        {
            // Gone already.
        }
        Terminate();
    }

    /// <summary>Ends the connection at once.</summary>
    public void Terminate()
    {
        Socket.Abort();
        client.Dispose();
    }
}
