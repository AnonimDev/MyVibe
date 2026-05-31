using ChatApp.Client.Services;
using Microsoft.Maui.Hosting;
using Plugin.Maui.Audio;

namespace ChatApp.Client;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        // Initialize FFmpeg early
        try
        {
            var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
            if (Directory.Exists(ffmpegPath))
            {
                FFmpeg.AutoGen.ffmpeg.RootPath = ffmpegPath;
                FFmpeg.AutoGen.DynamicallyLoadedBindings.Initialize();
                AppLogger.Log($"[FFmpeg] Initialized from {ffmpegPath}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"[FFmpeg] Init failed: {ex.Message}");
        }

        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddTransient<ChatService>();
        builder.Services.AddSingleton(MediaDeviceService.Shared);
        builder.Services.AddSingleton(AudioManager.Current);
        builder.Services.AddSingleton<SoundService>();

        return builder.Build();
    }
}
