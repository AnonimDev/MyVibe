using ChatApp.Client.Services;

namespace ChatApp.Client.Pages;

public partial class DeviceSettingsPage : ContentPage
{
    private readonly WebRtcService _webRtcService;
    private List<(int index, string name)> _audioInputs = [];
    private List<(int index, string name)> _audioOutputs = [];
    private List<string> _videoDevices = [];

    public DeviceSettingsPage(WebRtcService webRtcService)
    {
        InitializeComponent();
        _webRtcService = webRtcService;
        _ = LoadDevicesAsync();
    }

    private async Task LoadDevicesAsync()
    {
        try
        {
            _audioInputs = WebRtcService.GetAudioInputDevices();
            foreach (var (_, name) in _audioInputs)
                MicPicker.Items.Add(name);
            var micIdx = _audioInputs.FindIndex(d => d.index == _webRtcService.AudioInputDeviceIndex);
            MicPicker.SelectedIndex = micIdx >= 0 ? micIdx : (_audioInputs.Count > 0 ? 0 : -1);
        }
        catch { }

        try
        {
            _audioOutputs = WebRtcService.GetAudioOutputDevices();
            foreach (var (_, name) in _audioOutputs)
                SpeakerPicker.Items.Add(name);
            var spkIdx = _audioOutputs.FindIndex(d => d.index == _webRtcService.AudioOutputDeviceIndex);
            SpeakerPicker.SelectedIndex = spkIdx >= 0 ? spkIdx : (_audioOutputs.Count > 0 ? 0 : -1);
        }
        catch { }

        try
        {
            _videoDevices = await WebRtcService.GetVideoDevicesAsync();
            foreach (var name in _videoDevices)
                CameraPicker.Items.Add(name);
            if (_webRtcService.VideoDeviceName != null)
                CameraPicker.SelectedIndex = _videoDevices.IndexOf(_webRtcService.VideoDeviceName);
            else if (_videoDevices.Count > 0)
                CameraPicker.SelectedIndex = 0;
        }
        catch { }
    }

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        if (MicPicker.SelectedIndex >= 0 && MicPicker.SelectedIndex < _audioInputs.Count)
            _webRtcService.AudioInputDeviceIndex = _audioInputs[MicPicker.SelectedIndex].index;
        if (SpeakerPicker.SelectedIndex >= 0 && SpeakerPicker.SelectedIndex < _audioOutputs.Count)
            _webRtcService.AudioOutputDeviceIndex = _audioOutputs[SpeakerPicker.SelectedIndex].index;
        if (CameraPicker.SelectedIndex >= 0 && CameraPicker.SelectedIndex < _videoDevices.Count)
            _webRtcService.VideoDeviceName = _videoDevices[CameraPicker.SelectedIndex];

        await Navigation.PopModalAsync();
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
}
