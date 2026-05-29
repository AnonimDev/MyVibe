namespace ChatApp.Client.Services;

public static class AppLogger
{
    private static readonly string LogPath;
    private static readonly object Lock = new();

    static AppLogger()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyVibe", "logs");
        Directory.CreateDirectory(dir);
        LogPath = Path.Combine(dir, "myvibe.log");
    }

    public static void Log(string message)
    {
        try
        {
            lock (Lock)
            {
                File.AppendAllText(LogPath,
                    $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static void Log(string context, Exception ex)
    {
        Log($"[{context}] ERROR: {ex.GetType().Name}: {ex.Message}\n  {ex.StackTrace}");
    }
}
