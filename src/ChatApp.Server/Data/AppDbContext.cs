using ChatApp.Server.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<GuildServer> Servers => Set<GuildServer>();
    public DbSet<ServerMember> ServerMembers => Set<ServerMember>();
    public DbSet<Channel> Channels => Set<Channel>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<DirectMessage> DirectMessages => Set<DirectMessage>();
    public DbSet<MessageReaction> Reactions => Set<MessageReaction>();
    public DbSet<Friendship> Friendships => Set<Friendship>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.Username).IsUnique();
        });

        modelBuilder.Entity<GuildServer>(e =>
        {
            e.HasIndex(s => s.InviteCode).IsUnique();
        });

        modelBuilder.Entity<ServerMember>(e =>
        {
            e.HasKey(sm => new { sm.ServerId, sm.UserId });
        });

        modelBuilder.Entity<Channel>(e =>
        {
            e.HasIndex(c => new { c.ServerId, c.Name }).IsUnique();
        });

        modelBuilder.Entity<Message>(e =>
        {
            e.HasIndex(m => m.ChannelId);
            e.HasIndex(m => m.CreatedAt);
        });

        modelBuilder.Entity<DirectMessage>(e =>
        {
            e.HasIndex(dm => new { dm.SenderId, dm.RecipientId });
            e.HasIndex(dm => dm.CreatedAt);
        });

        modelBuilder.Entity<MessageReaction>(e =>
        {
            e.HasIndex(r => new { r.MessageId, r.UserId, r.Emoji }).IsUnique();
        });

        modelBuilder.Entity<Friendship>(e =>
        {
            e.HasIndex(f => new { f.RequesterId, f.AddresseeId }).IsUnique();
        });
    }
}
