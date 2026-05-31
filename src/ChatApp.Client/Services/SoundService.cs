using Plugin.Maui.Audio;

namespace ChatApp.Client.Services;

public class SoundService
{
    private readonly IAudioManager _audioManager;
    private IAudioPlayer? _loopingPlayer;

    public SoundService(IAudioManager audioManager)
    {
        _audioManager = audioManager;
    }

    public async Task PlayMessageAsync()
    {
        await PlayAsync("message.wav");
    }

    public async Task PlayPrivateAsync()
    {
        await PlayAsync("private.wav");
    }

    public async Task PlaySentAsync()
    {
        await PlayAsync("sent.wav");
    }

    public async Task PlayJoinAsync()
    {
        await PlayAsync("join.wav");
    }

    public async Task PlayLeaveAsync()
    {
        await PlayAsync("leave.wav");
    }

    public async Task StartLoopingAsync(string filename)
    {
        StopLooping();
        try
        {
            _loopingPlayer = _audioManager.CreatePlayer(
                await FileSystem.OpenAppPackageFileAsync(filename));
            _loopingPlayer.Loop = true;
            _loopingPlayer.Play();
        }
        catch { }
    }

    public void StopLooping()
    {
        try
        {
            _loopingPlayer?.Stop();
            _loopingPlayer?.Dispose();
        }
        catch { }
        _loopingPlayer = null;
    }

    private async Task PlayAsync(string filename)
    {
        try
        {
            var player = _audioManager.CreatePlayer(
                await FileSystem.OpenAppPackageFileAsync(filename));
            player.Play();
        }
        catch { }
    }
}
