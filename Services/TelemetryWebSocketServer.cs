using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace TempflowHud.Services;

public sealed class TelemetryWebSocketServer : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly ConcurrentDictionary<Guid, WebSocket> clients = new();
    private CancellationTokenSource? lifetime;
    private Task? acceptTask;
    public bool IsRunning { get; private set; }
    public int ClientCount => clients.Count;

    public void Start()
    {
        if (IsRunning) return;
        listener.Prefixes.Clear();
        listener.Prefixes.Add("http://127.0.0.1:8085/");
        listener.Start();
        lifetime = new CancellationTokenSource();
        IsRunning = true;
        acceptTask = Task.Run(() => AcceptLoop(lifetime.Token));
    }

    private async Task AcceptLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().WaitAsync(token); }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            if (context.Request.Url?.AbsolutePath.TrimEnd('/') != "/ws" || !context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                continue;
            }

            try
            {
                var accepted = await context.AcceptWebSocketAsync(null);
                var id = Guid.NewGuid();
                clients[id] = accepted.WebSocket;
                _ = Task.Run(() => WatchClient(id, accepted.WebSocket, token));
            }
            catch { try { context.Response.Abort(); } catch { } }
        }
    }

    private async Task WatchClient(Guid id, WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[512];
        try
        {
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch { }
        finally
        {
            clients.TryRemove(id, out _);
            try { if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None); } catch { }
            socket.Dispose();
        }
    }

    public async Task BroadcastAsync(string json)
    {
        if (!IsRunning || clients.IsEmpty) return;
        var bytes = Encoding.UTF8.GetBytes(json);
        foreach (var pair in clients.ToArray())
        {
            var socket = pair.Value;
            if (socket.State != WebSocketState.Open) { clients.TryRemove(pair.Key, out _); continue; }
            try { await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None); }
            catch { clients.TryRemove(pair.Key, out _); try { socket.Abort(); socket.Dispose(); } catch { } }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try { lifetime?.Cancel(); listener.Stop(); listener.Close(); } catch { }
        foreach (var socket in clients.Values)
        {
            try { if (socket.State == WebSocketState.Open) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server stopped", CancellationToken.None); } catch { }
            socket.Dispose();
        }
        clients.Clear();
        if (acceptTask != null) { try { await acceptTask; } catch { } }
        lifetime?.Dispose();
        lifetime = null;
    }
}