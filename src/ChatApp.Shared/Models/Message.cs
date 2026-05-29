namespace ChatApp.Shared.Models;

public class Message
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string User { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? Recipient { get; set; }
    public bool IsRead { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
