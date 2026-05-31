using ChatApp.Server.Data;
using ChatApp.Server.Data.Models;
using ChatApp.Server.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Endpoints;

public static class ServerEndpoints
{
    public static void MapServerEndpoints(this WebApplication app)
    {
        app.MapGet("/api/servers", async (HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            if (username == null) return Results.Unauthorized();

            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            var servers = await db.ServerMembers
                .Where(sm => sm.UserId == user.Id)
                .Join(db.Servers, sm => sm.ServerId, s => s.Id, (sm, s) => new
                {
                    s.Id, s.Name, s.IconUrl, s.InviteCode, s.OwnerId
                })
                .ToListAsync();

            return Results.Ok(servers);
        }).RequireAuthorization();

        app.MapPost("/api/servers", async (HttpContext ctx, AppDbContext db, CreateServerRequest req) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            var server = new GuildServer
            {
                Name = req.Name,
                OwnerId = user.Id
            };
            db.Servers.Add(server);
            await db.SaveChangesAsync();

            db.ServerMembers.Add(new ServerMember { ServerId = server.Id, UserId = user.Id, Role = "owner" });
            db.Channels.Add(new Channel { ServerId = server.Id, Name = "general", Type = ChannelType.Text, Position = 0 });
            db.Channels.Add(new Channel { ServerId = server.Id, Name = "Голосовой", Type = ChannelType.Voice, Position = 1 });
            await db.SaveChangesAsync();

            return Results.Ok(new { server.Id, server.Name, server.InviteCode });
        }).RequireAuthorization();

        app.MapPost("/api/servers/join", async (HttpContext ctx, AppDbContext db, JoinServerRequest req) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            var server = await db.Servers.FirstOrDefaultAsync(s => s.InviteCode == req.InviteCode);
            if (server == null) return Results.NotFound("Сервер не найден");

            var exists = await db.ServerMembers.AnyAsync(sm => sm.ServerId == server.Id && sm.UserId == user.Id);
            if (exists) return Results.Ok(new { server.Id, server.Name });

            db.ServerMembers.Add(new ServerMember { ServerId = server.Id, UserId = user.Id });
            await db.SaveChangesAsync();

            return Results.Ok(new { server.Id, server.Name });
        }).RequireAuthorization();

        app.MapGet("/api/servers/{serverId}/channels", async (int serverId, AppDbContext db) =>
        {
            var channels = await db.Channels
                .Where(c => c.ServerId == serverId)
                .OrderBy(c => c.Position)
                .Select(c => new { c.Id, c.Name, c.Type, c.Position, c.IconUrl })
                .ToListAsync();
            return Results.Ok(channels);
        }).RequireAuthorization();

        app.MapGet("/api/servers/{serverId}/members", async (int serverId, AppDbContext db) =>
        {
            var members = await db.ServerMembers
                .Where(sm => sm.ServerId == serverId)
                .Join(db.Users, sm => sm.UserId, u => u.Id, (sm, u) => new
                {
                    u.Id, u.Username, sm.Role
                })
                .ToListAsync();
            return Results.Ok(members);
        }).RequireAuthorization();

        app.MapGet("/api/channels/{channelId}/messages", async (int channelId, AppDbContext db, long? before) =>
        {
            var query = db.Messages.Where(m => m.ChannelId == channelId);
            if (before.HasValue) query = query.Where(m => m.Id < before.Value);

            var messages = await query
                .OrderByDescending(m => m.Id)
                .Take(30)
                .OrderBy(m => m.Id)
                .Select(m => new { m.Id, m.Username, m.Text, m.CreatedAt, m.IsEdited, m.IsPinned, m.ReplyToId })
                .ToListAsync();
            return Results.Ok(messages);
        }).RequireAuthorization();

        // DM history between the caller and another user (both directions).
        app.MapGet("/api/dm/{peer}", async (string peer, HttpContext ctx, AppDbContext db, long? before) =>
        {
            var username = ctx.User?.Identity?.Name;
            var me = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            var other = await db.Users.FirstOrDefaultAsync(u => u.Username == peer);
            if (me == null || other == null) return Results.Ok(new List<object>());

            var query = db.DirectMessages
                .Where(d => (d.SenderId == me.Id && d.RecipientId == other.Id)
                         || (d.SenderId == other.Id && d.RecipientId == me.Id));
            if (before.HasValue) query = query.Where(d => d.Id < before.Value);

            var messages = await query
                .OrderByDescending(d => d.Id)
                .Take(30)
                .OrderBy(d => d.Id)
                .Join(db.Users, d => d.SenderId, u => u.Id, (d, u) => new
                {
                    d.Id, Sender = u.Username, d.Text, d.CreatedAt
                })
                .ToListAsync();
            return Results.Ok(messages);
        }).RequireAuthorization();

        // Create channel
        app.MapPost("/api/servers/{serverId}/channels", async (int serverId, CreateChannelRequest req, AppDbContext db, IHubContext<ChatHub> hub) =>
        {
            var position = await db.Channels.Where(c => c.ServerId == serverId).CountAsync();
            var channel = new Channel
            {
                ServerId = serverId,
                Name = req.Name,
                Type = (ChannelType)req.Type,
                Position = position
            };
            db.Channels.Add(channel);
            await db.SaveChangesAsync();

            // Tell every connected client so the new channel shows up live, not
            // just for the creator after a manual refresh.
            await hub.Clients.All.SendAsync("ChannelCreated", new
            {
                channel.Id, channel.ServerId, channel.Name, Type = (int)channel.Type, channel.Position
            });

            return Results.Ok(new { channel.Id, channel.Name, channel.Type });
        }).RequireAuthorization();

        // Rename server
        app.MapPut("/api/servers/{serverId}", async (int serverId, RenameServerRequest req, AppDbContext db) =>
        {
            var server = await db.Servers.FindAsync(serverId);
            if (server == null) return Results.NotFound();
            server.Name = req.Name;
            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();

        // Leave server
        app.MapDelete("/api/servers/{serverId}/leave", async (int serverId, HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            var member = await db.ServerMembers.FirstOrDefaultAsync(sm => sm.ServerId == serverId && sm.UserId == user.Id);
            if (member != null)
            {
                db.ServerMembers.Remove(member);
                await db.SaveChangesAsync();
            }
            return Results.Ok();
        }).RequireAuthorization();

        // Delete channel
        app.MapDelete("/api/channels/{channelId}", async (int channelId, AppDbContext db) =>
        {
            var channel = await db.Channels.FindAsync(channelId);
            if (channel == null) return Results.NotFound();
            db.Channels.Remove(channel);
            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();

        // Rename channel
        app.MapPut("/api/channels/{channelId}", async (int channelId, RenameServerRequest req, AppDbContext db) =>
        {
            var channel = await db.Channels.FindAsync(channelId);
            if (channel == null) return Results.NotFound();
            channel.Name = req.Name;
            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();

        // Set channel icon (data URI, like user avatars)
        app.MapPost("/api/channels/{channelId}/icon", async (int channelId, ChannelIconRequest req,
            AppDbContext db, IHubContext<ChatHub> hub) =>
        {
            var channel = await db.Channels.FindAsync(channelId);
            if (channel == null) return Results.NotFound();
            channel.IconUrl = req.DataUri;
            await db.SaveChangesAsync();

            // Tell clients so the icon refreshes live for everyone in the server.
            await hub.Clients.All.SendAsync("ChannelUpdated", new
            {
                channel.Id, channel.ServerId, channel.Name, Type = (int)channel.Type, channel.Position, channel.IconUrl
            });
            return Results.Ok();
        }).RequireAuthorization();

        // Set the server's own icon/avatar (data URI).
        app.MapPost("/api/servers/{serverId}/icon", async (int serverId, ChannelIconRequest req,
            HttpContext ctx, AppDbContext db, IHubContext<ChatHub> hub) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            var server = await db.Servers.FindAsync(serverId);
            if (server == null) return Results.NotFound();
            // Only the owner may change the server avatar.
            if (server.OwnerId != user.Id) return Results.Forbid();

            server.IconUrl = req.DataUri;
            await db.SaveChangesAsync();

            await hub.Clients.All.SendAsync("ServerUpdated", new
            {
                server.Id, server.Name, server.IconUrl
            });
            return Results.Ok();
        }).RequireAuthorization();

        // Delete message
        app.MapDelete("/api/messages/{messageId}", async (long messageId, HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            var msg = await db.Messages.FindAsync(messageId);
            if (msg == null) return Results.NotFound();
            if (msg.Username != username) return Results.Forbid();
            db.Messages.Remove(msg);
            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();

        // Add/remove reaction
        app.MapPost("/api/messages/{messageId}/reactions", async (long messageId, ReactionRequest req, HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            var existing = await db.Reactions.FirstOrDefaultAsync(r =>
                r.MessageId == messageId && r.UserId == user.Id && r.Emoji == req.Emoji);

            if (existing != null)
                db.Reactions.Remove(existing);
            else
                db.Reactions.Add(new MessageReaction { MessageId = messageId, UserId = user.Id, Emoji = req.Emoji });

            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();

        // Get reactions for message
        app.MapGet("/api/messages/{messageId}/reactions", async (long messageId, AppDbContext db) =>
        {
            var reactions = await db.Reactions
                .Where(r => r.MessageId == messageId)
                .GroupBy(r => r.Emoji)
                .Select(g => new { Emoji = g.Key, Count = g.Count() })
                .ToListAsync();
            return Results.Ok(reactions);
        }).RequireAuthorization();

        // Search users (for DM start)
        app.MapGet("/api/users/search", async (string q, AppDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Length < 2) return Results.Ok(new List<object>());
            var users = await db.Users
                .Where(u => u.Username.Contains(q.ToLower()))
                .Take(20)
                .Select(u => new { u.Id, u.Username, u.DisplayName, u.AvatarUrl })
                .ToListAsync();
            return Results.Ok(users);
        }).RequireAuthorization();

        // Get voice channel users
        app.MapGet("/api/channels/{channelId}/voice-users", (int channelId) =>
        {
            var users = Hubs.ChatHub.GetVoiceChannelUsers(channelId);
            return Results.Ok(users);
        }).RequireAuthorization();

        // Edit message
        app.MapPut("/api/messages/{messageId}", async (long messageId, EditMessageRequest req, HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            var msg = await db.Messages.FindAsync(messageId);
            if (msg == null) return Results.NotFound();
            if (msg.Username != username) return Results.Forbid();
            msg.Text = req.Text;
            msg.IsEdited = true;
            await db.SaveChangesAsync();
            return Results.Ok(new { msg.Id, msg.Text, msg.IsEdited });
        }).RequireAuthorization();

        // Pin/unpin message
        app.MapPost("/api/messages/{messageId}/pin", async (long messageId, AppDbContext db) =>
        {
            var msg = await db.Messages.FindAsync(messageId);
            if (msg == null) return Results.NotFound();
            msg.IsPinned = !msg.IsPinned;
            await db.SaveChangesAsync();
            return Results.Ok(new { msg.Id, msg.IsPinned });
        }).RequireAuthorization();

        // Get pinned messages
        app.MapGet("/api/channels/{channelId}/pinned", async (int channelId, AppDbContext db) =>
        {
            var pinned = await db.Messages
                .Where(m => m.ChannelId == channelId && m.IsPinned)
                .OrderByDescending(m => m.CreatedAt)
                .Select(m => new { m.Id, m.Username, m.Text, m.CreatedAt, m.IsEdited })
                .ToListAsync();
            return Results.Ok(pinned);
        }).RequireAuthorization();

        // Search messages in channel
        app.MapGet("/api/channels/{channelId}/search", async (int channelId, string q, AppDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(q)) return Results.Ok(new List<object>());
            var results = await db.Messages
                .Where(m => m.ChannelId == channelId && m.Text.ToLower().Contains(q.ToLower()))
                .OrderByDescending(m => m.CreatedAt)
                .Take(50)
                .Select(m => new { m.Id, m.Username, m.Text, m.CreatedAt, m.IsEdited, m.IsPinned, m.ReplyToId })
                .ToListAsync();
            return Results.Ok(results);
        }).RequireAuthorization();
    }
}

public record CreateServerRequest(string Name);
public record JoinServerRequest(string InviteCode);
public record CreateChannelRequest(string Name, int Type);
public record RenameServerRequest(string Name);
public record ChannelIconRequest(string DataUri);
public record ReactionRequest(string Emoji);
public record EditMessageRequest(string Text);
