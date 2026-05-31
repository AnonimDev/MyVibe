using ChatApp.Client.Services;

namespace ChatApp.Client.Pages;

public partial class DeviceSettingsPage : ContentPage
{
    private readonly MediaDeviceService _devices;
    private readonly VoipService? _activeCall;
    private List<(int index, string name)> _audioInputs = [];
    private List<(int index, string name)> _audioOutputs = [];
    private List<string> _videoDevices = [];

    // activeCall is supplied when opened during a call so device changes apply
    // immediately instead of only taking effect on the next call.
    public DeviceSettingsPage(MediaDeviceService devices, VoipService? activeCall = null)
    {
        InitializeComponent();
        _devices = devices;
        _activeCall = activeCall;
        _ = LoadDevicesAsync();
    }

    private async Task LoadDevicesAsync()
    {
        try
        {
            _audioInputs = MediaDeviceService.GetAudioInputDevices();
            foreach (var (_, name) in _audioInputs)
                MicPicker.Items.Add(name);
            var micIdx = _audioInputs.FindIndex(d => d.index == _devices.AudioInputDeviceIndex);
            MicPicker.SelectedIndex = micIdx >= 0 ? micIdx : (_audioInputs.Count > 0 ? 0 : -1);
        }
        catch { }

        try
        {
            _audioOutputs = MediaDeviceService.GetAudioOutputDevices();
            foreach (var (_, name) in _audioOutputs)
                SpeakerPicker.Items.Add(name);
            var spkIdx = _audioOutputs.FindIndex(d => d.index == _devices.AudioOutputDeviceIndex);
            SpeakerPicker.SelectedIndex = spkIdx >= 0 ? spkIdx : (_audioOutputs.Count > 0 ? 0 : -1);
        }
        catch { }

        try
        {
            _videoDevices = await MediaDeviceService.GetVideoDevicesAsync();
            foreach (var name in _videoDevices)
                CameraPicker.Items.Add(name);
            if (_devices.VideoDeviceName != null)
                CameraPicker.SelectedIndex = _videoDevices.IndexOf(_devices.VideoDeviceName);
            else if (_videoDevices.Count > 0)
                CameraPicker.SelectedIndex = 0;
        }
        catch { }
    }

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        if (MicPicker.SelectedIndex >= 0 && MicPicker.SelectedIndex < _audioInputs.Count)
        {
            var idx = _audioInputs[MicPicker.SelectedIndex].index;
            _devices.AudioInputDeviceIndex = idx;
            _activeCall?.SetAudioInputDevice(idx);
        }
        if (SpeakerPicker.SelectedIndex >= 0 && SpeakerPicker.SelectedIndex < _audioOutputs.Count)
        {
            var idx = _audioOutputs[SpeakerPicker.SelectedIndex].index;
            _devices.AudioOutputDeviceIndex = idx;
            _activeCall?.SetAudioOutputDevice(idx);
        }
        if (CameraPicker.SelectedIndex >= 0 && CameraPicker.SelectedIndex < _videoDevices.Count)
        {
            var name = _videoDevices[CameraPicker.SelectedIndex];
            _devices.VideoDeviceName = name;
            _activeCall?.SetVideoDevice(name);
        }

        await Navigation.PopModalAsync();
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
}
