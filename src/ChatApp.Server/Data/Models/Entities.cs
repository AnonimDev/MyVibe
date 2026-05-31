namespace ChatApp.Server.Data.Models;

public class AppUser
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? DisplayName { get; set; }
    public string? AboutMe { get; set; }
    public string? Status { get; set; } // online, idle, dnd, invisible
    public string? CustomStatus { get; set; }
    public string? ProfileColor { get; set; } // hex color for banner
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class GuildServer
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? IconUrl { get; set; }
    public int OwnerId { get; set; }
    public string InviteCode { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<Channel> Channels { get; set; } = new();
    public List<ServerMember> Members { get; set; } = new();
}

public class ServerMember
{
    public int ServerId { get; set; }
    public int UserId { get; set; }
    public string Role { get; set; } = "member";
    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
    public AppUser? User { get; set; }
}

public enum ChannelType { Text, Voice }

public class Channel
{
    public int Id { get; set; }
    public int ServerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public ChannelType Type { get; set; } = ChannelType.Text;
    public int Position { get; set; }
    public string? IconUrl { get; set; }
}

public class Message
{
    public long Id { get; set; }
    public int ChannelId { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public bool IsEdited { get; set; }
    public long? ReplyToId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class DirectMessage
{
    public long Id { get; set; }
    public int SenderId { get; set; }
    public int RecipientId { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class MessageReaction
{
    public int Id { get; set; }
    public long MessageId { get; set; }
    public int UserId { get; set; }
    public string Emoji { get; set; } = string.Empty;
}

// A directed friendship edge. A pending request is a single row (Status=pending);
// accepting flips it to accepted. The pair (RequesterId, AddresseeId) is unique.
public class Friendship
{
    public int Id { get; set; }
    public int RequesterId { get; set; }
    public int AddresseeId { get; set; }
    public string Status { get; set; } = "pending"; // pending, accepted
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
