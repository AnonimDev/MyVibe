using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace ChatApp.Server;

// Media relay for group calls.
//
// Wire protocol (binary WebSocket):
//   client -> server:  [kind:1][type:1][payload...]
//   server -> client:  [nameLen:1][name:nameLen][kind:1][type:1][payload...]
//
//   kind: 0 = camera, 1 = screen share
//   type: 0 = H.264 keyframe, 1 = H.264 delta, 2 = JPEG, 3 = stream stopped (no payload)
//
// The server tags every forwarded frame with the sender's username so receivers
// can route each stream to its own decoder/tile instead of collapsing everyone
// onto a single surface.
public static class MediaRelay
{
    private static readonly ConcurrentDictionary<string, WebSocket> _connections = new();
    private static readonly ConcurrentDictionary<int, HashSet<string>> _voiceRooms = new();
    // Last H.264 keyframe per "username:kind", already framed for forwarding.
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
        RemoveKeyframes(username);
    }

    private static void RemoveKeyframes(string username)
    {
        foreach (var key in _lastKeyframes.Keys)
            if (key.StartsWith(username + ":", StringComparison.Ordinal))
                _lastKeyframes.TryRemove(key, out _);
    }

    public static async Task HandleAsync(WebSocket ws, string username)
    {
        if (string.IsNullOrEmpty(username)) { return; }
        _connections[username] = ws;
        var nameBytes = Encoding.UTF8.GetBytes(username);
        var buffer = new byte[4 * 1024 * 1024];

        await SendExistingKeyframes(ws, username);

        try
        {
            while (ws.State == WebSocketState.Open)
            {
                // A WebSocket message may arrive across several reads. Large
                // screen-share keyframes exceed a single frame, so accumulate
                // until EndOfMessage before forwarding — otherwise receivers get
                // a truncated H.264 payload that never decodes.
                int total = 0;
                WebSocketReceiveResult result;
                do
                {
                    int space = buffer.Length - total;
                    if (space <= 0) break; // oversized; drop
                    result = await ws.ReceiveAsync(
                        new ArraySegment<byte>(buffer, total, space), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close) goto closed;
                    if (result.MessageType != WebSocketMessageType.Binary) { total = 0; break; }
                    total += result.Count;
                } while (!result.EndOfMessage);

                if (total < 2) continue;

                byte kind = buffer[0];
                byte type = buffer[1];

                // Build forwarded packet: [nameLen][name][kind][type][payload]
                var framed = new byte[1 + nameBytes.Length + total];
                framed[0] = (byte)nameBytes.Length;
                Buffer.BlockCopy(nameBytes, 0, framed, 1, nameBytes.Length);
                Buffer.BlockCopy(buffer, 0, framed, 1 + nameBytes.Length, total);

                var keyframeKey = $"{username}:{kind}";
                if (type == 0)
                    _lastKeyframes[keyframeKey] = framed;          // remember latest keyframe
                else if (type == 3)
                    _lastKeyframes.TryRemove(keyframeKey, out _);  // stream stopped

                await ForwardToRoom(username, framed);
            }
            closed: ;
        }
        catch { }
        finally
        {
            _connections.TryRemove(username, out _);
            // Tell everyone this user's streams are gone so their tiles disappear.
            await BroadcastStop(username, nameBytes);
            RemoveKeyframes(username);
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
    }

    private static async Task ForwardToRoom(string sender, byte[] framed)
    {
        foreach (var (_, room) in _voiceRooms)
        {
            HashSet<string> members;
            lock (room) { members = room.ToHashSet(); }
            if (!members.Contains(sender)) continue;

            foreach (var member in members)
            {
                if (member == sender) continue;
                if (_connections.TryGetValue(member, out var memberWs) && memberWs.State == WebSocketState.Open)
                {
                    try { await memberWs.SendAsync(framed, WebSocketMessageType.Binary, true, CancellationToken.None); }
                    catch { }
                }
            }
            break;
        }
    }

    private static async Task BroadcastStop(string username, byte[] nameBytes)
    {
        // Synthesize "stream stopped" frames for both camera and screen.
        foreach (byte kind in new byte[] { 0, 1 })
        {
            var stop = new byte[1 + nameBytes.Length + 2];
            stop[0] = (byte)nameBytes.Length;
            Buffer.BlockCopy(nameBytes, 0, stop, 1, nameBytes.Length);
            stop[1 + nameBytes.Length] = kind;
            stop[2 + nameBytes.Length] = 3; // type = stopped
            await ForwardToRoom(username, stop);
        }
    }

    private static async Task SendExistingKeyframes(WebSocket ws, string username)
    {
        foreach (var (_, room) in _voiceRooms)
        {
            HashSet<string> members;
            lock (room) { members = room.ToHashSet(); }
            if (!members.Contains(username)) continue;

            foreach (var member in members)
            {
                if (member == username) continue;
                foreach (byte kind in new byte[] { 0, 1 })
                {
                    if (_lastKeyframes.TryGetValue($"{member}:{kind}", out var keyframe))
                    {
                        try { await ws.SendAsync(keyframe, WebSocketMessageType.Binary, true, CancellationToken.None); }
                        catch { }
                    }
                }
            }
            break;
        }
    }
}
