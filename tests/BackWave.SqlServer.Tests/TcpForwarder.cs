using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// Accepts each client on a loopback port and pumps its bytes both ways to an upstream endpoint, so a test can
/// cut the network between a store and its database. <see cref="Stop"/> drops every live connection and closes
/// the port, so a new connect is refused. <see cref="Resume"/> opens the same port again.
/// </summary>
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

    /// <summary>The loopback port the forwarder listens on.</summary>
    public int Port { get; private set; }

    public static TcpForwarder Start(string upstreamHost, int upstreamPort) => new(upstreamHost, upstreamPort);

    /// <summary>The network drops: every live connection closes, and connects are refused until <see cref="Resume"/>.</summary>
    public async Task StopAsync()
    {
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

    /// <summary>The database answers again on the same port.</summary>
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

    // Pumps both ways until either side closes, then closes both, so the other side sees the drop too.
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
