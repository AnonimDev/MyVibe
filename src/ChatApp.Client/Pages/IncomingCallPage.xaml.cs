using ChatApp.Client.Services;
using ChatApp.Shared.Models;

namespace ChatApp.Client.Pages;

public partial class IncomingCallPage : ContentPage
{
    private readonly ChatService _chatService;
    private readonly SoundService _soundService;
    private readonly CallOffer _offer;
    private readonly string _myUsername;

    public IncomingCallPage(ChatService chatService, SoundService soundService, CallOffer offer, string myUsername)
    {
        InitializeComponent();
        _chatService = chatService;
        _soundService = soundService;
        _offer = offer;
        _myUsername = myUsername;

        CallerLabel.Text = offer.CallerUsername;
        CallTypeLabel.Text = "Аудиозвонок";
        AvatarLabel.Text = offer.CallerUsername.Length >= 2
            ? offer.CallerUsername[..2].ToUpper()
            : offer.CallerUsername.ToUpper();

        _ = _soundService.StartLoopingAsync("ringtone.wav");
    }

    private async void OnAcceptClicked(object? sender, EventArgs e)
    {
        _soundService.StopLooping();

        await _chatService.StartVoipCallAsync(_offer.CallerUsername);
        await _chatService.AnswerCallAsync(_offer.CallerUsername, "voip");

        await Navigation.PopModalAsync();

        var voip = new VoipService(_chatService, _chatService.ServerUrl!, _myUsername)
        {
            AudioInputDeviceIndex = MediaDeviceService.Shared.AudioInputDeviceIndex,
            AudioOutputDeviceIndex = MediaDeviceService.Shared.AudioOutputDeviceIndex,
            VideoDeviceName = MediaDeviceService.Shared.VideoDeviceName
        };
        // DM calls have no channel/sidebar context, so host the call in its own window.
        var callView = new CallView(_chatService, voip, _soundService, _offer.CallerUsername);
        var window = new Window(new NavigationPage(new CallPage(callView, _offer.CallerUsername)));
        WindowChrome.Apply(window, _offer.CallerUsername);
        Application.Current!.OpenWindow(window);
    }

    private async void OnDeclineClicked(object? sender, EventArgs e)
    {
        _soundService.StopLooping();
        await _chatService.DeclineCallAsync(_offer.CallerUsername);
        await Navigation.PopModalAsync();
    }
}
