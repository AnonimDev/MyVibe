using ChatApp.Server.Data;
using ChatApp.Server.Data.Models;
using ChatApp.Server.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Endpoints;

public static class FriendEndpoints
{
    public static void MapFriendEndpoints(this WebApplication app)
    {
        // List friends + incoming/outgoing pending requests for the current user.
        app.MapGet("/api/friends", async (HttpContext ctx, AppDbContext db) =>
        {
            var me = await CurrentUser(ctx, db);
            if (me == null) return Results.Unauthorized();

            var edges = await db.Friendships
                .Where(f => f.RequesterId == me.Id || f.AddresseeId == me.Id)
                .ToListAsync();

            var otherIds = edges.Select(e => e.RequesterId == me.Id ? e.AddresseeId : e.RequesterId).Distinct().ToList();
            var users = await db.Users.Where(u => otherIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u);

            FriendVm Vm(int uid)
            {
                var u = users[uid];
                bool online = ChatHub.GetConnectionId(u.Username) != null;
                return new FriendVm(u.Id, u.Username, u.DisplayName, u.AvatarUrl, u.Status, online);
            }

            var friends = edges.Where(e => e.Status == "accepted")
                .Select(e => Vm(e.RequesterId == me.Id ? e.AddresseeId : e.RequesterId)).ToList();
            var incoming = edges.Where(e => e.Status == "pending" && e.AddresseeId == me.Id)
                .Select(e => Vm(e.RequesterId)).ToList();
            var outgoing = edges.Where(e => e.Status == "pending" && e.RequesterId == me.Id)
                .Select(e => Vm(e.AddresseeId)).ToList();

            return Results.Ok(new { friends, incoming, outgoing });
        }).RequireAuthorization();

        // Send a friend request by username.
        app.MapPost("/api/friends/request", async (HttpContext ctx, AppDbContext db,
            IHubContext<ChatHub> hub, FriendRequest req) =>
        {
            var me = await CurrentUser(ctx, db);
            if (me == null) return Results.Unauthorized();

            var target = await db.Users.FirstOrDefaultAsync(u => u.Username == req.Username);
            if (target == null) return Results.NotFound("Пользователь не найден");
            if (target.Id == me.Id) return Results.BadRequest("Нельзя добавить себя");

            // Already connected in either direction?
            var existing = await db.Friendships.FirstOrDefaultAsync(f =>
                (f.RequesterId == me.Id && f.AddresseeId == target.Id) ||
                (f.RequesterId == target.Id && f.AddresseeId == me.Id));

            if (existing != null)
            {
                if (existing.Status == "accepted") return Results.BadRequest("Уже в друзьях");
                // They already sent us one -> accept it instead of duplicating.
                if (existing.AddresseeId == me.Id)
                {
                    existing.Status = "accepted";
                    await db.SaveChangesAsync();
                    await NotifyFriends(hub, db, me.Id);
                    await NotifyFriends(hub, db, target.Id);
                    return Results.Ok(new { accepted = true });
                }
                return Results.BadRequest("Запрос уже отправлен");
            }

            db.Friendships.Add(new Friendship
            {
                RequesterId = me.Id,
                AddresseeId = target.Id,
                Status = "pending"
            });
            await db.SaveChangesAsync();

            await NotifyFriends(hub, db, target.Id);
            await NotifyFriends(hub, db, me.Id);
            return Results.Ok(new { accepted = false });
        }).RequireAuthorization();

        // Accept an incoming request from {username}.
        app.MapPost("/api/friends/accept", async (HttpContext ctx, AppDbContext db,
            IHubContext<ChatHub> hub, FriendRequest req) =>
        {
            var me = await CurrentUser(ctx, db);
            if (me == null) return Results.Unauthorized();

            var requester = await db.Users.FirstOrDefaultAsync(u => u.Username == req.Username);
            if (requester == null) return Results.NotFound();

            var edge = await db.Friendships.FirstOrDefaultAsync(f =>
                f.RequesterId == requester.Id && f.AddresseeId == me.Id && f.Status == "pending");
            if (edge == null) return Results.NotFound("Запрос не найден");

            edge.Status = "accepted";
            await db.SaveChangesAsync();

            await NotifyFriends(hub, db, me.Id);
            await NotifyFriends(hub, db, requester.Id);
            return Results.Ok();
        }).RequireAuthorization();

        // Decline an incoming request or remove an existing friend / cancel outgoing.
        app.MapPost("/api/friends/remove", async (HttpContext ctx, AppDbContext db,
            IHubContext<ChatHub> hub, FriendRequest req) =>
        {
            var me = await CurrentUser(ctx, db);
            if (me == null) return Results.Unauthorized();

            var other = await db.Users.FirstOrDefaultAsync(u => u.Username == req.Username);
            if (other == null) return Results.NotFound();

            var edge = await db.Friendships.FirstOrDefaultAsync(f =>
                (f.RequesterId == me.Id && f.AddresseeId == other.Id) ||
                (f.RequesterId == other.Id && f.AddresseeId == me.Id));
            if (edge == null) return Results.Ok();

            db.Friendships.Remove(edge);
            await db.SaveChangesAsync();

            await NotifyFriends(hub, db, me.Id);
            await NotifyFriends(hub, db, other.Id);
            return Results.Ok();
        }).RequireAuthorization();
    }

    private static async Task<AppUser?> CurrentUser(HttpContext ctx, AppDbContext db)
    {
        var username = ctx.User?.Identity?.Name;
        return await db.Users.FirstOrDefaultAsync(u => u.Username == username);
    }

    // Push a "FriendsUpdated" ping to a user if they're online, so their list refreshes live.
    private static async Task NotifyFriends(IHubContext<ChatHub> hub, AppDbContext db, int userId)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null) return;
        var conn = ChatHub.GetConnectionId(user.Username);
        if (conn != null)
            await hub.Clients.Client(conn).SendAsync("FriendsUpdated");
    }
}

public record FriendRequest(string Username);
public record FriendVm(int Id, string Username, string? DisplayName, string? AvatarUrl, string? Status, bool Online);
