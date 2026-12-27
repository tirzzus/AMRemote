using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace AMRemote;

/// <summary>
/// SMTC 核心：管理 Apple Music 媒体会话。
/// 只跟踪 Apple Music (AUMID 前缀 AppleInc.AppleMusicWin) 的会话，不控制其他播放器。
/// </summary>
public sealed class SmtcCore
{
    // Apple Music for Windows 的 AUMID 前缀（实测值）
    private const string AppleMusicAumidPrefix = "AppleInc.AppleMusicWin";

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    public bool IsSessionAvailable => _session != null;

    /// <summary>当前会话（无则 null）</summary>
    public GlobalSystemMediaTransportControlsSession? Session => _session;

    /// <summary>
    /// 初始化并拿到会话管理器。订阅会话变化事件，
    /// 当 Apple Music 成为当前会话或切换时自动跟随。
    /// </summary>
    public async Task InitializeAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.CurrentSessionChanged += OnCurrentSessionChanged;
        RefreshSession();
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        RefreshSession();
    }

    /// <summary>重新定位到 Apple Music 会话（优先当前会话，否则枚举所有会话查找）</summary>
    public void RefreshSession()
    {
        if (_manager == null) return;
        var cur = _manager.GetCurrentSession();
        if (cur != null && cur.SourceAppUserModelId.StartsWith(AppleMusicAumidPrefix))
        {
            _session = cur;
            return;
        }
        // 当前会话不是 Apple Music，枚举所有会话找（可能其他播放器占着"当前"位）
        _session = FindAppleMusicSession();
    }

    /// <summary>枚举所有会话中是否包含 Apple Music（即使它不是"当前"会话也返回其会话对象）</summary>
    public GlobalSystemMediaTransportControlsSession? FindAppleMusicSession()
    {
        if (_manager == null) return null;
        var sessions = _manager.GetSessions();
        for (int i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            if (s.SourceAppUserModelId.StartsWith(AppleMusicAumidPrefix))
                return s;
        }
        return null;
    }

    /// <summary>读取快照：元数据 + 播放状态 + 进度 + 控制能力</summary>
    public async Task<PlaybackSnapshot?> GetSnapshotAsync()
    {
        var s = _session;
        if (s == null) return null;

        var info = s.GetPlaybackInfo();
        var timeline = s.GetTimelineProperties();
        var props = await s.TryGetMediaPropertiesAsync();

        // 随机/循环：SMTC 不暴露，用 UIA 读取真实状态
        var shuffleState = UiaController.GetShuffleToggleState();
        var repeatState = UiaController.GetRepeatState();

        var snap = new PlaybackSnapshot
        {
            Aumid = s.SourceAppUserModelId,
            Title = props?.Title ?? "",
            Artist = props?.Artist ?? "",
            Album = props?.AlbumTitle ?? "",
            TrackNumber = props?.TrackNumber ?? 0,
            Status = MapStatus(info?.PlaybackStatus),
            PositionSec = timeline?.Position.TotalSeconds ?? 0,
            DurationSec = timeline?.EndTime.TotalSeconds ?? 0,
            CanNext = info?.Controls.IsNextEnabled ?? false,
            CanPrevious = info?.Controls.IsPreviousEnabled ?? false,
            CanPlay = info?.Controls.IsPlayEnabled ?? false,
            CanPause = info?.Controls.IsPauseEnabled ?? false,
            CanStop = info?.Controls.IsStopEnabled ?? false,
            CanSeek = true, // UIA 支持 seek（LCDScrubber 可写），始终标记为可
            ShuffleActive = shuffleState,
            RepeatMode = repeatState,
        };
        return snap;
    }

    /// <summary>强制重新定位会话（切歌/会话切换后调用，丢弃可能悬空的旧 session 引用）</summary>
    public void ForceRefresh()
    {
        RefreshSession();
    }

    private static string MapStatus(GlobalSystemMediaTransportControlsSessionPlaybackStatus? st)
    {
        return st switch
        {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => "playing",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => "paused",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => "stopped",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing => "changing",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => "closed",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened => "opened",
            _ => "unknown",
        };
    }

    // ---- 控制命令 ----

    public async Task<bool> PlayAsync()
    {
        if (_session == null) return false;
        return await _session.TryPlayAsync();
    }

    public async Task<bool> PauseAsync()
    {
        if (_session == null) return false;
        return await _session.TryPauseAsync();
    }

    public async Task<bool> ToggleAsync()
    {
        if (_session == null) return false;
        return await _session.TryTogglePlayPauseAsync();
    }

    public async Task<bool> NextAsync()
    {
        if (_session == null) return false;
        return await _session.TrySkipNextAsync();
    }

    public async Task<bool> PreviousAsync()
    {
        if (_session == null) return false;
        return await _session.TrySkipPreviousAsync();
    }

    public async Task<bool> StopAsync()
    {
        if (_session == null) return false;
        return await _session.TryStopAsync();
    }

    /// <summary>
    /// 进度拖动。优先走 UI Automation（Apple Music 的 LCDScrubber Slider，实测生效），
    /// SMTC 的 TryChangePlaybackPositionAsync 在 Apple Music 上实测无效（返回 true 但位置不动），
    /// 故不再依赖它。
    /// </summary>
    public async Task<bool> SeekAsync(double positionSec)
    {
        // 优先 UIA（真实生效）
        if (UiaController.Seek(positionSec, out _))
        {
            return true;
        }

        // 兜底：SMTC（Apple Music 上通常无效，但保留作为最后手段）
        if (_session == null) return false;
        try
        {
            long ticks = (long)(positionSec * TimeSpan.TicksPerSecond);
            return await _session.TryChangePlaybackPositionAsync(ticks);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>切换随机播放（UIA）。返回是否成功。</summary>
    public bool ToggleShuffle() => UiaController.ToggleShuffle();

    /// <summary>切换循环模式（UIA）。返回是否成功。</summary>
    public bool ToggleRepeat() => UiaController.ToggleRepeat();

    /// <summary>读取随机当前状态（UIA，SMTC 不暴露）</summary>
    public string? GetShuffleState() => UiaController.GetShuffleState();

    /// <summary>读取循环当前状态（UIA，SMTC 不暴露）</summary>
    public string? GetRepeatState() => UiaController.GetRepeatState();
}

/// <summary>播放状态快照，序列化为 JSON 推送前端</summary>
public sealed class PlaybackSnapshot
{
    public string Aumid { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public int TrackNumber { get; set; }
    public string Status { get; set; } = "unknown";
    public double PositionSec { get; set; }
    public double DurationSec { get; set; }
    public bool CanNext { get; set; }
    public bool CanPrevious { get; set; }
    public bool CanPlay { get; set; }
    public bool CanPause { get; set; }
    public bool CanStop { get; set; }
    public bool CanSeek { get; set; }
    public bool? ShuffleActive { get; set; }
    public string? RepeatMode { get; set; }
}
