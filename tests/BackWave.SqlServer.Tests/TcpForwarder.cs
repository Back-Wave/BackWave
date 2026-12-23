using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace BackWave.SqlServer.Tests;

internal sealed class TcpForwarder : IAsyncDisposable
{
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly ConcurrentDictionary<Task, (TcpClient Client, TcpClient Upstream)> _connections = new();
    private CancellationTokenSource _stopping = new();
    private TcpListener? _listener;
    private Task _accepting = Task.CompletedTask;

    private TcpForwarder(string upstreamHost, int upstreamPort)
    {
        _upstreamHost = upstreamHost;
        _upstreamPort = upstreamPort;
        Listen(0);
    }

    public int Port { get; private set; }

    public static TcpForwarder Start(string upstreamHost, int upstreamPort) => new(upstreamHost, upstreamPort);

    public async Task StopAsync(bool reset = false)
    {
        if (reset)
        {
            // A zero linger makes the close send a RST. This disposes the socket itself, before the pumps are
            // cancelled, because TcpClient.Dispose shuts the socket down first and so sends a FIN ahead of the RST.
            // On Linux a read that sees the FIN returns end of stream, not the reset.
            foreach (var (client, _) in _connections.Values)
            {
                client.Client.LingerState = new LingerOption(true, 0);
                client.Client.Dispose();
            }
        }
        _stopping.Cancel();
        _listener?.Stop();
        _listener = null;
        foreach (var (client, upstream) in _connections.Values)
        {
            client.Dispose();
            upstream.Dispose();
        }
        await Task.WhenAll(_connections.Keys.Append(_accepting));
        _stopping.Dispose();
        _stopping = new CancellationTokenSource();
    }

    public void Resume() => Listen(Port);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stopping.Dispose();
    }

    private void Listen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _accepting = AcceptAsync(listener, _stopping.Token);
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stopping);
                var upstream = new TcpClient();
                var completed = new TaskCompletionSource();
                _connections[completed.Task] = (client, upstream);
                _ = PumpAsync(client, upstream, completed, stopping);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task PumpAsync(TcpClient client, TcpClient upstream, TaskCompletionSource completed, CancellationToken stopping)
    {
        try
        {
            await upstream.ConnectAsync(_upstreamHost, _upstreamPort, stopping);
            var clientStream = client.GetStream();
            var upstreamStream = upstream.GetStream();
            var copies = new[]
            {
                clientStream.CopyToAsync(upstreamStream, stopping),
                upstreamStream.CopyToAsync(clientStream, stopping),
            };
            await Task.WhenAny(copies);
            client.Dispose();
            upstream.Dispose();
            await Task.WhenAll(copies);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            client.Dispose();
            upstream.Dispose();
            _connections.TryRemove(completed.Task, out _);
            completed.SetResult();
        }
    }
}
