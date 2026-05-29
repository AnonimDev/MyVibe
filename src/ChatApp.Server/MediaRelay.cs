using System.Collections.Concurrent;
using System.Net.WebSockets;

namespace ChatApp.Server;

public static class MediaRelay
{
    private static readonly ConcurrentDictionary<string, WebSocket> _connections = new();
    private static readonly ConcurrentDictionary<int, HashSet<string>> _voiceRooms = new();
    private static readonly ConcurrentDictionary<string, byte[]> _lastKeyframes = new();

    public static void JoinVoiceRoom(int channelId, string username)
    {
        var room = _voiceRooms.GetOrAdd(channelId, _ => new HashSet<string>());
        lock (room) { room.Add(username); }
    }

    public static void LeaveVoiceRoom(int channelId, string username)
    {
        if (_voiceRooms.TryGetValue(channelId, out var room))
            lock (room) { room.Remove(username); }
        _lastKeyframes.TryRemove(username, out _);
    }

    public static async Task HandleAsync(WebSocket ws, string username)
    {
        _connections[username] = ws;
        var buffer = new byte[2 * 1024 * 1024];

        // Send existing keyframes to new joiner
        await SendExistingKeyframes(ws, username);

        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Binary) continue;

                var data = new ReadOnlyMemory<byte>(buffer, 0, result.Count);

                // Store keyframe (first byte = 0 means keyframe)
                if (result.Count > 1 && buffer[0] == 0)
                {
                    var copy = new byte[result.Count];
                    Buffer.BlockCopy(buffer, 0, copy, 0, result.Count);
                    _lastKeyframes[username] = copy;
                }

                // Try DM call peer first
                var peer = Hubs.ChatHub.GetCallPeer(username);
                if (peer != null && _connections.TryGetValue(peer, out var peerWs) && peerWs.State == WebSocketState.Open)
                {
                    await peerWs.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
                    continue;
                }

                // Otherwise broadcast to voice room
                foreach (var (channelId, room) in _voiceRooms)
                {
                    HashSet<string> members;
                    lock (room) { members = room.ToHashSet(); }

                    if (!members.Contains(username)) continue;

                    foreach (var member in members)
                    {
                        if (member == username) continue;
                        if (_connections.TryGetValue(member, out var memberWs) && memberWs.State == WebSocketState.Open)
                        {
                            try
                            {
                                await memberWs.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
                            }
                            catch { }
                        }
                    }
                    break;
                }
            }
        }
        catch { }
        finally
        {
            _connections.TryRemove(username, out _);
            _lastKeyframes.TryRemove(username, out _);
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
    }

    private static async Task SendExistingKeyframes(WebSocket ws, string username)
    {
        // Find which room this user is in
        foreach (var (channelId, room) in _voiceRooms)
        {
            HashSet<string> members;
            lock (room) { members = room.ToHashSet(); }
            if (!members.Contains(username)) continue;

            // Send keyframes from other members
            foreach (var member in members)
            {
                if (member == username) continue;
                if (_lastKeyframes.TryGetValue(member, out var keyframe))
                {
                    try
                    {
                        await ws.SendAsync(keyframe, WebSocketMessageType.Binary, true, CancellationToken.None);
                    }
                    catch { }
                }
            }
            break;
        }
    }
}
