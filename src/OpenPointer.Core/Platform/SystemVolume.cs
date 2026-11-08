using System.Runtime.InteropServices;

namespace OpenPointer.Platform;

/// <summary>
/// The default playback device's master volume, on the same 0-100 scale as the Windows volume slider
/// and its on-screen overlay. Writes land at once and synthesize no keys, so a sliding finger can
/// drive the volume to any level instead of nudging it 2% per key press.
/// </summary>
internal static class SystemVolume
{
    private static readonly object Sync = new();
    private static IAudioEndpointVolume? _endpoint;
    private static bool _reported;

    /// <summary>
    /// Drops the cached endpoint, so the next call resolves the default device again. Worth calling
    /// when a gesture starts: an endpoint whose device has gone away (headphones unplugged) keeps
    /// accepting writes that never reach what anyone is listening to.
    /// </summary>
    public static void Invalidate()
    {
        lock (Sync)
        {
            _endpoint = null;
            _reported = false;
        }
    }

    /// <summary>The master volume as 0-100, or null when there is no playback device.</summary>
    public static float? Read()
    {
        lock (Sync)
        {
            try
            {
                if (Endpoint() is { } endpoint && endpoint.GetMasterVolumeLevelScalar(out var scalar) == 0)
                    return scalar * 100f;
            }
            catch (Exception ex) { Drop("Reading the system volume", ex); }
            return null;
        }
    }

    /// <summary>Sets the master volume from a 0-100 percentage, clamped. Unmuting is for a slide's first write.</summary>
    public static bool Write(float percent, bool unmute = false)
    {
        var scalar = Math.Clamp(percent, 0f, 100f) / 100f;
        lock (Sync)
        {
            try
            {
                if (Endpoint() is not { } endpoint) return false;
                if (unmute && endpoint.GetMute(out var muted) == 0 && muted) endpoint.SetMute(false, Guid.Empty);
                return endpoint.SetMasterVolumeLevelScalar(scalar, Guid.Empty) == 0;
            }
            catch (Exception ex) { Drop("Setting the system volume", ex); }
            return false;
        }
    }

    private static IAudioEndpointVolume? Endpoint()
    {
        if (_endpoint != null) return _endpoint;
        var devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        // Playback, multimedia: the device the volume keys and the Windows overlay act on.
        if (devices.GetDefaultAudioEndpoint(0, 1, out var device) != 0 || device == null) return null;
        var id = typeof(IAudioEndpointVolume).GUID;
        if (device.Activate(ref id, ClsCtxAll, IntPtr.Zero, out var activated) != 0) return null;
        return _endpoint = activated as IAudioEndpointVolume;
    }

    /// <summary>A call failed, usually because the device was invalidated: resolve it again next time.</summary>
    private static void Drop(string what, Exception ex)
    {
        _endpoint = null;
        if (_reported) return;
        _reported = true;
        Log.Error(what, ex);
    }

    private const int ClsCtxAll = 0x17;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int stateMask, out IntPtr collection);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid id, int context, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
    }

    /// <summary>Core Audio's endpoint volume. The methods must stay in this order: it is a COM vtable.</summary>
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr client);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr client);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float decibels, Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float decibels);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float decibels, Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float decibels);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
