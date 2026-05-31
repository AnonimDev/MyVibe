using NAudio.Wave;
using SIPSorceryMedia.Windows;

namespace ChatApp.Client.Services;

// Single source of truth for media-device enumeration and the user's device
// selection. Registered as a singleton so a selection made in DeviceSettingsPage
// is applied to every subsequent call. VoipService reads the indices from here
// when a call starts.
public class MediaDeviceService
{
    // Shared app-wide instance. Pages are constructed manually (not via DI) in
    // this codebase, so a single shared instance is the source of truth for the
    // user's device selection. The same instance is also registered in DI for
    // DeviceSettingsPage's constructor injection.
    public static MediaDeviceService Shared { get; } = new();

    public int AudioInputDeviceIndex { get; set; } = -1;
    public int AudioOutputDeviceIndex { get; set; } = -1;
    public string? VideoDeviceName { get; set; }

    public static List<(int index, string name)> GetAudioInputDevices()
    {
        var result = new List<(int, string)>();
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            result.Add((i, caps.ProductName));
        }
        return result;
    }

    public static List<(int index, string name)> GetAudioOutputDevices()
    {
        var result = new List<(int, string)>();
        for (int i = 0; i < WaveOut.DeviceCount; i++)
        {
            var caps = WaveOut.GetCapabilities(i);
            result.Add((i, caps.ProductName));
        }
        return result;
    }

    public static async Task<List<string>> GetVideoDevicesAsync()
    {
        try
        {
            var devices = await WindowsVideoEndPoint.GetVideoCatpureDevices();
            var result = new List<string>();
            foreach (var d in devices)
                result.Add(d.Name);
            return result;
        }
        catch { return []; }
    }
}
