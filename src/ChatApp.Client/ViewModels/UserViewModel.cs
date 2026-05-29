using System.ComponentModel;

namespace ChatApp.Client.ViewModels;

public class UserViewModel : INotifyPropertyChanged
{
    private int _unreadCount;

    public string Username { get; }
    public string Initials { get; }
    public Color AvatarColor { get; }

    public int UnreadCount
    {
        get => _unreadCount;
        set
        {
            if (_unreadCount == value) return;
            _unreadCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadCount)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasUnread)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadText)));
        }
    }

    public bool HasUnread => _unreadCount > 0;
    public string UnreadText => _unreadCount > 99 ? "99+" : _unreadCount.ToString();

    public event PropertyChangedEventHandler? PropertyChanged;

    public UserViewModel(string username)
    {
        Username = username;
        Initials = username.Length >= 2
            ? username[..2].ToUpper()
            : username.ToUpper();
        AvatarColor = GetColor(username);
    }

    private static Color GetColor(string username)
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
