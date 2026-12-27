using Flick.App.Models;

namespace Flick.App.Services;

public static class AudioDeviceService
{
    public static IReadOnlyList<AudioDeviceInfo> GetMicrophones()
    {
        List<AudioDeviceInfo> result = [AudioDeviceInfo.DefaultOption];
        foreach (var mic in ReplayRecorder.ListMicrophones())
            result.Add(new AudioDeviceInfo { Id = mic.Id, Name = mic.Name, IsDefault = mic.Default });
        return result;
    }
}
