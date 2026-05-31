using System.Collections.Concurrent;
using ChatApp.Server.Data;
using ChatApp.Server.Data.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Hubs;

[Authorize]
public class ChatHub : Hub
{
    private static readonly ConcurrentDictionary<string, string> OnlineUsers = new();
    private static readonly ConcurrentDictionary<string, string> _callPeers = new();
    private static readonly ConcurrentDictionary<int, HashSet<string>> _voiceChannels = new();

    private readonly AppDbContext _db;

    public ChatHub(AppDbContext db)
    {
        _db = db;
    }

    // --- Channel messaging ---

    public async Task SendChannelMessage(int channelId, string text)
    {
        var username = Context.User?.Identity?.Name ?? "Unknown";

        var msg = new Message
        {
            ChannelId = channelId,
            UserId = 0,
            Username = username,
            Text = text
        };
        _db.Messages.Add(msg);
        await _db.SaveChangesAsync();

        await Clients.Group($"channel_{channelId}").SendAsync("ChannelMessage", new
        {
            msg.Id, msg.ChannelId, msg.Username, msg.Text, msg.CreatedAt, msg.ReplyToId
        });
    }

    public async Task SendChannelMessageWithReply(int channelId, string text, long replyToId)
    {
        var username = Context.User?.Identity?.Name ?? "Unknown";

        var msg = new Message
        {
            ChannelId = channelId,
            UserId = 0,
            Username = username,
            Text = text,
            ReplyToId = replyToId
        };
        _db.Messages.Add(msg);
        await _db.SaveChangesAsync();

        await Clients.Group($"channel_{channelId}").SendAsync("ChannelMessage", new
        {
            msg.Id, msg.ChannelId, msg.Username, msg.Text, msg.CreatedAt, msg.ReplyToId
        });
    }

    public async Task NotifyMessageEdited(int channelId, long messageId, string newText)
    {
        await Clients.Group($"channel_{channelId}").SendAsync("MessageEdited", new
        {
            Id = messageId, Text = newText, IsEdited = true
        });
    }

    public async Task NotifyMessageDeleted(int channelId, long messageId)
    {
        await Clients.Group($"channel_{channelId}").SendAsync("MessageDeleted", messageId);
    }

    public async Task JoinChannel(int channelId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, $"channel_{channelId}");
    }

    public async Task LeaveChannel(int channelId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"channel_{channelId}");
    }

    // --- Direct messages ---

    public async Task SendDirectMessage(string recipient, string text)
    {
        var sender = Context.User?.Identity?.Name ?? "Unknown";

        var senderUser = await _db.Users.FirstOrDefaultAsync(u => u.Username == sender);
        var recipientUser = await _db.Users.FirstOrDefaultAsync(u => u.Username == recipient);
        if (senderUser == null || recipientUser == null) return;

        var dm = new DirectMessage
        {
            SenderId = senderUser.Id,
            RecipientId = recipientUser.Id,
            Text = text
        };
        _db.DirectMessages.Add(dm);
        await _db.SaveChangesAsync();

        var payload = new { dm.Id, Sender = sender, Recipient = recipient, dm.Text, dm.CreatedAt };

        if (OnlineUsers.TryGetValue(recipient, out var recipientConnId))
            await Clients.Client(recipientConnId).SendAsync("DirectMessage", payload);
        await Clients.Caller.SendAsync("DirectMessage", payload);
    }

    // --- Typing indicator ---

    public async Task StartTyping(int channelId)
    {
        var username = Context.User?.Identity?.Name ?? "Unknown";
        await Clients.OthersInGroup($"channel_{channelId}").SendAsync("UserTyping", channelId, username);
    }

    // --- Voice channels (group calls) ---

    public async Task JoinVoiceChannel(int channelId)
    {
        var username = Context.User?.Identity?.Name ?? "Unknown";
        var users = _voiceChannels.GetOrAdd(channelId, _ => new HashSet<string>());

        lock (users) { users.Add(username); }

        MediaRelay.JoinVoiceRoom(channelId, username);

        await Groups.AddToGroupAsync(Context.ConnectionId, $"voice_{channelId}");

        List<string> userList;
        lock (users) { userList = users.ToList(); }
        await Clients.All.SendAsync("VoiceChannelState", channelId, userList);
        await Clients.Caller.SendAsync("VoiceUsers", userList);
    }

    public async Task LeaveVoiceChannel(int channelId)
    {
        var username = Context.User?.Identity?.Name ?? "Unknown";

        if (_voiceChannels.TryGetValue(channelId, out var users))
        {
            lock (users) { users.Remove(username); }
        }

        MediaRelay.LeaveVoiceRoom(channelId, username);

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"voice_{channelId}");

        List<string> userList = new();
        if (users != null) lock (users) { userList = users.ToList(); }
        await Clients.All.SendAsync("VoiceChannelState", channelId, userList);
    }

    // --- Audio relay for voice channels ---

    public async Task SendAudio(byte[] opusData)
    {
        var sender = Context.User?.Identity?.Name ?? "Unknown";

        // DM call
        if (_callPeers.TryGetValue(sender, out var target) &&
            OnlineUsers.TryGetValue(target, out var targetConnectionId))
        {
            await Clients.Client(targetConnectionId).SendAsync("AudioData", sender, opusData);
            return;
        }

        // Voice channel broadcast
        foreach (var (channelId, users) in _voiceChannels)
        {
            HashSet<string> members;
            lock (users) { members = users.ToHashSet(); }
            if (!members.Contains(sender)) continue;

            foreach (var member in members)
            {
                if (member == sender) continue;
                if (OnlineUsers.TryGetValue(member, out var connId))
                    await Clients.Client(connId).SendAsync("AudioData", sender, opusData);
            }
            break;
        }
    }

    // --- DM calls (1:1) ---

    public async Task CallUser(string targetUsername, string sdpOffer, bool isVideo)
    {
        var caller = Context.User?.Identity?.Name ?? "Unknown";
        if (OnlineUsers.TryGetValue(targetUsername, out var targetConnectionId))
        {
            await Clients.Client(targetConnectionId).SendAsync("IncomingCall", new
            {
                CallerUsername = caller, SdpOffer = sdpOffer, IsVideo = isVideo
            });
        }
    }

    public async Task AnswerCall(string callerUsername, string sdpAnswer)
    {
        var answerer = Context.User?.Identity?.Name ?? "Unknown";
        if (OnlineUsers.TryGetValue(callerUsername, out var callerConnectionId))
        {
            await Clients.Client(callerConnectionId).SendAsync("CallAnswered", new
            {
                AnswererUsername = answerer, SdpAnswer = sdpAnswer
            });
        }
    }

    public async Task DeclineCall(string callerUsername)
    {
        if (OnlineUsers.TryGetValue(callerUsername, out var callerConnectionId))
            await Clients.Client(callerConnectionId).SendAsync("CallDeclined");
    }

    public async Task EndCall(string targetUsername)
    {
        if (OnlineUsers.TryGetValue(targetUsername, out var targetConnectionId))
            await Clients.Client(targetConnectionId).SendAsync("CallEnded");
    }

    public Task StartVoipCall(string targetUsername)
    {
        var caller = Context.User?.Identity?.Name ?? "Unknown";
        _callPeers[caller] = targetUsername;
        _callPeers[targetUsername] = caller;
        return Task.CompletedTask;
    }

    public Task EndVoipCall()
    {
        var user = Context.User?.Identity?.Name ?? "Unknown";
        if (_callPeers.TryRemove(user, out var peer))
            _callPeers.TryRemove(peer, out _);
        return Task.CompletedTask;
    }

    public static List<string> GetVoiceChannelUsers(int channelId)
    {
        if (_voiceChannels.TryGetValue(channelId, out var users))
        {
            lock (users) { return users.ToList(); }
        }
        return new List<string>();
    }

    public static string? GetCallPeer(string username)
    {
        _callPeers.TryGetValue(username, out var peer);
        return peer;
    }

    public static string? GetConnectionId(string username)
    {
        OnlineUsers.TryGetValue(username, out var connId);
        return connId;
    }

    // --- Presence ---

    public override async Task OnConnectedAsync()
    {
        var user = Context.User?.Identity?.Name ?? "Unknown";

        // A transient drop (e.g. keepalive stall while screen sharing) can trigger
        // a reconnect before the old connection's OnDisconnectedAsync runs. Replace
        // the stale connection id instead of aborting, so the user isn't kicked out.
        OnlineUsers[user] = Context.ConnectionId;
        await Clients.All.SendAsync("UserOnline", user);
        await Clients.Caller.SendAsync("OnlineUsers", OnlineUsers.Keys.ToList());
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var user = Context.User?.Identity?.Name ?? "Unknown";
        // Only clear presence if this is still the current connection. A stale
        // disconnect arriving after a reconnect must not wipe the new connection.
        if (OnlineUsers.TryGetValue(user, out var current) && current == Context.ConnectionId)
            OnlineUsers.TryRemove(user, out _);
        else
        {
            // This disconnect belongs to a superseded connection; leave voice rooms
            // and presence untouched.
            await base.OnDisconnectedAsync(exception);
            return;
        }

        // Leave all voice channels
        foreach (var (channelId, users) in _voiceChannels)
        {
            bool removed;
            List<string> userList;
            lock (users) { removed = users.Remove(user); userList = users.ToList(); }
            if (removed)
            {
                MediaRelay.LeaveVoiceRoom(channelId, user);
                await Clients.All.SendAsync("VoiceChannelState", channelId, userList);
            }
        }

        await Clients.All.SendAsync("UserOffline", user);
        await base.OnDisconnectedAsync(exception);
    }
}
