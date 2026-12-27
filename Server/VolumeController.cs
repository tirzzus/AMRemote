using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AMRemote;

/// <summary>
/// Apple Music 音量控制（双层策略）：
/// 1. 优先 WASAPI 会话级音量：通过 IAudioSessionManager2 枚举音频会话，
///    找到 Apple Music 进程（AppleMusic.exe）的会话，用 ISimpleAudioVolume
///    只调它的音量——打游戏/看视频等其他应用完全不受影响。
/// 2. 回退系统主音量：Apple Music 暂停/静音时 WASAPI 不保留其会话，
///    此时会话枚举不到，回退到 IAudioEndpointVolume 调系统主音量，
///    保证音量功能随时可用（代价是回退期间调的是全局音量）。
/// </summary>
public static class VolumeController
{
    // 目标进程名（不含 .exe）
    private const string TargetProcessName = "AppleMusic";

    private static readonly Guid IID_IAudioSessionManager2 =
        new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IID_IAudioEndpointVolume =
        new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private static IAudioSessionManager2? _manager;
    private static IAudioEndpointVolume? _masterVolume;

    private static IAudioSessionManager2? GetManager()
    {
        if (_manager != null) return _manager;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var dev);
            var iid = IID_IAudioSessionManager2;
            dev.Activate(ref iid, CLSCTX.ALL, IntPtr.Zero, out var obj);
            _manager = (IAudioSessionManager2)obj;
            return _manager;
        }
        catch { return null; }
    }

    private static IAudioEndpointVolume? GetMasterVolume()
    {
        if (_masterVolume != null) return _masterVolume;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var dev);
            var iid = IID_IAudioEndpointVolume;
            dev.Activate(ref iid, CLSCTX.ALL, IntPtr.Zero, out var obj);
            _masterVolume = (IAudioEndpointVolume)obj;
            return _masterVolume;
        }
        catch { return null; }
    }

    /// <summary>找到 Apple Music 的音频会话，无则 null</summary>
    private static IAudioSessionControl2? FindAppleMusicSession(IAudioSessionManager2 mgr)
    {
        try
        {
            mgr.GetSessionEnumerator(out var enumerator);
            int count;
            enumerator.GetCount(out count);
            for (int i = 0; i < count; i++)
            {
                enumerator.GetSession(i, out var ctl);
                if (ctl == null) continue;
                if (ctl.GetProcessId(out uint pid) == 0 && pid != 0 && IsAppleMusicPid(pid))
                    return ctl;
            }
        }
        catch { }
        return null;
    }

    private static bool IsAppleMusicPid(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return string.Equals(p.ProcessName, TargetProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // GetProcessById 偶发失败（UWP 进程瞬时状态），降级用全量枚举比对
            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    if (proc.Id == (int)pid)
                    {
                        bool hit = string.Equals(proc.ProcessName, TargetProcessName, StringComparison.OrdinalIgnoreCase);
                        proc.Dispose();
                        return hit;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>读取音量 0.0~1.0。会话级优先，找不到回退主音量；都失败返回 -1</summary>
    public static float GetLevel()
    {
        // 1. 会话级（AM 播放时）
        try
        {
            var mgr = GetManager();
            if (mgr != null)
            {
                var session = FindAppleMusicSession(mgr);
                if (session != null && session is ISimpleAudioVolume simple &&
                    simple.GetMasterVolume(out float v) == 0)
                    return v;
            }
        }
        catch { }

        // 2. 回退系统主音量
        try
        {
            var master = GetMasterVolume();
            if (master != null && master.GetMasterVolumeLevelScalar(out float mv) == 0)
                return mv;
        }
        catch { }

        return -1f;
    }

    /// <summary>设置音量 0.0~1.0。会话级优先，找不到回退主音量；都失败返回 false</summary>
    public static bool SetLevel(float level)
    {
        if (level < 0) level = 0;
        if (level > 1) level = 1;

        // 1. 会话级（AM 播放时）
        try
        {
            var mgr = GetManager();
            if (mgr != null)
            {
                var session = FindAppleMusicSession(mgr);
                if (session != null && session is ISimpleAudioVolume simple)
                {
                    var ctx = Guid.Empty;
                    if (simple.SetMasterVolume(level, ref ctx) == 0)
                        return true;
                }
            }
        }
        catch { }

        // 2. 回退系统主音量
        try
        {
            var master = GetMasterVolume();
            if (master != null)
            {
                var ctx = Guid.Empty;
                if (master.SetMasterVolumeLevelScalar(level, ctx) == 0)
                    return true;
            }
        }
        catch { }

        return false;
    }

    public static bool GetMute()
    {
        // 会话级优先
        try
        {
            var mgr = GetManager();
            if (mgr != null)
            {
                var session = FindAppleMusicSession(mgr);
                if (session != null && session is ISimpleAudioVolume simple &&
                    simple.GetMute(out bool m) == 0)
                    return m;
            }
        }
        catch { }
        // 回退主音量
        try
        {
            var master = GetMasterVolume();
            if (master != null && master.GetMute(out bool mm) == 0)
                return mm;
        }
        catch { }
        return false;
    }

    public static bool SetMute(bool mute)
    {
        // 会话级优先
        try
        {
            var mgr = GetManager();
            if (mgr != null)
            {
                var session = FindAppleMusicSession(mgr);
                if (session != null && session is ISimpleAudioVolume simple)
                {
                    var ctx = Guid.Empty;
                    if (simple.SetMute(mute, ref ctx) == 0) return true;
                }
            }
        }
        catch { }
        // 回退主音量
        try
        {
            var master = GetMasterVolume();
            if (master != null)
            {
                var ctx = Guid.Empty;
                if (master.SetMute(mute, ctx) == 0) return true;
            }
        }
        catch { }
        return false;
    }
}

#region COM interop

[Flags]
internal enum CLSCTX : uint
{
    ALL = 0x17,
}

internal enum EDataFlow
{
    eRender = 0,
    eCapture = 1,
    eAll = 2,
}

internal enum ERole
{
    eConsole = 0,
    eMultimedia = 1,
    eCommunications = 2,
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumerator { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    void NotImpl1();
    void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
    void NotImpl2();
    void NotImpl3();
    void NotImpl4();
    void NotImpl5();
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    void Activate(ref Guid iid, CLSCTX dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    void NotImpl1();
    void NotImpl2();
    void NotImpl3();
    void NotImpl4();
    void NotImpl5();
}

// IAudioSessionManager2：枚举音频会话
[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    // IAudioSessionManager（父接口）的 2 个方法（未实际使用，仅占 vtable 位置）
    void GetAudioSessionControl(Guid audioSessionGuid, uint streamFlags, out IAudioSessionControl2 sessionControl);
    void GetSimpleAudioVolume(Guid audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume);
    // IAudioSessionManager2 新增
    void GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);
    void RegisterSessionNotification(IAudioSessionNotification sessionNotification);
    void UnregisterSessionNotification(IAudioSessionNotification sessionNotification);
    void RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IAudioVolumeDuckNotification duckNotification);
    void UnregisterDuckNotification(IAudioVolumeDuckNotification duckNotification);
    void RegisterSessionNotificationForSession([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IAudioSessionNotification sessionNotification);
    void UnregisterSessionNotificationForSession([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IAudioSessionNotification sessionNotification);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    void GetCount(out int sessionCount);
    void GetSession(int sessionCount, [MarshalAs(UnmanagedType.Interface)] out IAudioSessionControl2 session);
}

// IAudioSessionControl2：独立接口（不继承），完整平铺 vtable。
// .NET COM interop 对继承的 ComImport 接口做 as 转换会抛 Specified cast is not valid，
// 故把父接口 IAudioSessionControl 的 9 个方法也平铺进来，GetSession 直接返回本接口。
[ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);
    [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);
    [PreserveSig] int GetGroupingParam(out Guid groupingId);
    [PreserveSig] int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents newNotifications);
    [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string sessionId);
    [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string sessionInstanceId);
    [PreserveSig] int GetProcessId(out uint processId);
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference(bool optOut);
}

// ISimpleAudioVolume：会话级音量
[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute(bool isMuted, ref Guid eventContext);
    [PreserveSig] int GetMute(out bool isMuted);
}

// IAudioEndpointVolume：系统主音量（回退用）
[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig] int NotImpl1();
    [PreserveSig] int NotImpl2();
    [PreserveSig] int GetChannelCount(out uint channelCount);
    [PreserveSig] int SetMasterVolumeLevel(float levelDB, Guid eventContext);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid eventContext);
    [PreserveSig] int GetMasterVolumeLevel(out float levelDB);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDB, Guid eventContext);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);
    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDB);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
    [PreserveSig] int SetMute(bool isMuted, Guid eventContext);
    [PreserveSig] int GetMute(out bool isMuted);
    [PreserveSig] int NotImpl3();
    [PreserveSig] int NotImpl4();
    [PreserveSig] int NotImpl5();
    [PreserveSig] int NotImpl6();
    [PreserveSig] int NotImpl7();
    [PreserveSig] int NotImpl8();
    [PreserveSig] int NotImpl9();
    [PreserveSig] int NotImpl10();
}

// 以下接口仅在 vtable 签名中作为参数类型占位，未实际使用其成员
[ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEvents { }

[ComImport, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionNotification { }

[ComImport, Guid("C3B284D4-6D39-4359-B3CF-B56DDB3BB39C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioVolumeDuckNotification { }

#endregion
