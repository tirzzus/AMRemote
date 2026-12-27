using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace AMRemote;

/// <summary>
/// Apple Music 自动拉起 + 封面读取。
/// 拉起用 ShellExecute 启动 AUMID（无需管理员，走系统应用激活）。
/// </summary>
public static class AppleMusicLauncher
{
    private const string AppleMusicAumid = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ShellExecuteW(IntPtr hwnd, string lpOperation, string lpFile,
        string lpParameters, string lpDirectory, int nShowCmd);

    /// <summary>尝试启动 Apple Music。返回是否发起成功。</summary>
    public static bool Launch()
    {
        try
        {
            // 用 AUMID 作为文件名通过 ShellExecute 激活 UWP 应用
            int ret = ShellExecuteW(IntPtr.Zero, "open", $"shell:AppsFolder\\{AppleMusicAumid}",
                null!, null!, 1 /*SW_SHOWNORMAL*/);
            // 返回值 > 32 表示成功
            return ret > 32;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Apple Music 进程是否在运行</summary>
    public static bool IsRunning()
    {
        var procs = Process.GetProcessesByName("AppleMusic");
        return procs.Length > 0;
    }

    /// <summary>
    /// 读取封面缩略图为 JPEG 字节数组。无封面返回 null。
    /// </summary>
    public static async Task<byte[]?> GetThumbnailAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var thumb = props?.Thumbnail;
            if (thumb == null) return null;
            using var stream = await thumb.OpenReadAsync();
            if (stream.Size == 0) return null;
            var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            var buf = new byte[stream.Size];
            reader.ReadBytes(buf);
            return buf;
        }
        catch
        {
            return null;
        }
    }
}
