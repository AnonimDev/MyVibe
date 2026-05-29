using System.ComponentModel;
using ChatApp.Shared.Models;

namespace ChatApp.Client.ViewModels;

public class ChatMessageViewModel : INotifyPropertyChanged
{
    private bool _isRead;

    public string Id { get; }
    public string User { get; }
    public string Text { get; }
    public string TimeString { get; }
    public string Initials { get; }
    public Color BubbleColor { get; }
    public Color AvatarColor { get; }
    public bool IsOwn { get; }
    public bool IsOther => !IsOwn;
    public bool IsSystem { get; }

    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (_isRead == value) return;
            _isRead = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRead)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusIcon)));
        }
    }

    public string StatusIcon => IsOwn ? (IsRead ? "✓✓" : "✓") : "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public ChatMessageViewModel(Message message, string currentUser)
    {
        Id = message.Id;
        User = message.User;
        Text = message.Text;
        TimeString = message.Timestamp.ToLocalTime().ToString("HH:mm");
        IsSystem = message.User == "System";
        IsOwn = string.Equals(message.User, currentUser, StringComparison.OrdinalIgnoreCase);
        _isRead = message.IsRead;

        Initials = message.User.Length >= 2
            ? message.User[..2].ToUpper()
            : message.User.ToUpper();

        BubbleColor = IsSystem
            ? Color.FromArgb("#2A2A4A")
            : IsOwn
                ? Color.FromArgb("#2B5278")
                : Color.FromArgb("#2C2C54");

        AvatarColor = IsSystem
            ? Color.FromArgb("#555577")
            : IsOwn
                ? Color.FromArgb("#E94560")
                : GetAvatarColor(message.User);
    }

    private static Color GetAvatarColor(string username)
    {
        var colors = new[]
        {
            "#6C5CE7", "#00B894", "#FDCB6E", "#E17055",
            "#0984E3", "#D63031", "#00CEC9", "#A29BFE"
        };
        var index = Math.Abs(username.GetHashCode()) % colors.Length;
        return Color.FromArgb(colors[index]);
    }
}
