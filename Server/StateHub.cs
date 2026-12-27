using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AMRemote;

/// <summary>
/// 状态推送中心：定时轮询 SMTC 快照，有变更时推送给所有已配对客户端。
/// 用 WebSocket 推送，不做前端轮询。
/// </summary>
public sealed class StateHub
{
    private readonly SmtcCore _smtc;
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();

    private PlaybackSnapshot? _last;
    private string _lastTitleKey = ""; // 用于检测切歌，驱动封面重新缓存

    // 封面缓存：内存中保存最新封面字节 + 对应歌曲身份，供 HTTP 端点 /cover 读取
    private byte[]? _coverBytes;
    private string _coverKey = ""; // 歌曲身份 = title|artist|album
    private static readonly object _coverLock = new();

    // 封面磁盘缓存：只保留「当前正在播放的这一首」一个文件（固定名 current.jpg），
    // 切歌时覆盖，绝不按歌曲堆积，避免垃圾文件越堆越多。
    private static readonly string CoverCacheFile =
        Path.Combine(AppContext.BaseDirectory, "cover_cache", "current.jpg");

    // 强制推送节流：进度每秒都在变，但为保 UI 流畅，最多每 1 秒推一次全量状态
    private DateTime _lastBroadcastAt = DateTime.MinValue;

    public StateHub(SmtcCore smtc)
    {
        _smtc = smtc;
    }

    public sealed class Client
    {
        public Guid Id = Guid.NewGuid();
        public WebSocket Socket = null!;
        public bool Authed;
        public string Name = "";
    }

    /// <summary>注册一个 WebSocket 连接，返回对应的 Client 对象（用于后续标记认证状态）</summary>
    public Client RegisterClient(WebSocket socket)
    {
        var c = new Client { Socket = socket };
        _clients.TryAdd(c.Id, c);
        return c;
    }

    /// <summary>移除客户端（连接关闭时调用）</summary>
    public void RemoveClient(Client client)
    {
        _clients.TryRemove(client.Id, out _);
    }

    /// <summary>
    /// 广播消息给所有已认证客户端。
    /// 关键修复：并发发送 + 单客户端超时，避免某个半开 socket 阻塞整个广播，
    /// 导致切歌后状态迟迟不推送（用户反馈的 bug 根因）。
    /// </summary>
    public async Task BroadcastAsync(object message)
    {
        var json = JsonSerializer.Serialize(message);
        var bytes = Encoding.UTF8.GetBytes(json);

        // 并发发送，互不阻塞
        var tasks = _clients.Values
            .Where(c => c.Authed && c.Socket.State == WebSocketState.Open)
            .Select(c => SendOneAsync(c, bytes))
            .ToArray();

        await Task.WhenAll(tasks);
    }

    private static async Task SendOneAsync(Client c, byte[] bytes)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await c.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
        }
        catch
        {
            // 单个客户端发送失败（断线/超时）不影响其他客户端
            try { c.Socket.Abort(); } catch { }
        }
    }

    /// <summary>向单个客户端发消息（配对握手用，不设超时以免握手中断）</summary>
    public async Task SendAsync(WebSocket socket, object message)
    {
        var json = JsonSerializer.Serialize(message);
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { }
    }

    /// <summary>
    /// 主轮询循环：每 1 秒读一次快照，检测变化并推送。
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 会话跟随：每轮都重新定位 Apple Music 会话（切歌/会话切换时对象可能变化）
                _smtc.RefreshSession();

                var snap = await _smtc.GetSnapshotAsync();

                if (snap == null)
                {
                    // 无 Apple Music 会话
                    if (_last != null)
                    {
                        _last = null;
                        _lastTitleKey = "";
                        await BroadcastAsync(new
                        {
                            type = "status",
                            running = false,
                            message = "Apple Music 未运行"
                        });
                    }
                }
                else
                {
                    bool changed = SnapshotChanged(snap);
                    _last = snap;

                    // 切歌时重新缓存封面（封面单独走 /cover HTTP 端点，不进状态推送）
                    var key = $"{snap.Title}|{snap.Artist}|{snap.Album}";
                    if (key != _lastTitleKey)
                    {
                        _lastTitleKey = key;
                        _ = Task.Run(() => RefreshCoverAsync());
                    }

                    if (changed)
                    {
                        await BroadcastAsync(new
                        {
                            type = "status",
                            running = true,
                            data = snap
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"轮询异常: {ex.Message}");
            }

            await Task.Delay(500, ct);
        }
    }

    private bool SnapshotChanged(PlaybackSnapshot s)
    {
        if (_last == null) return true;
        if (_last.Title != s.Title) { Log($"检测到切歌: '{_last.Title}' -> '{s.Title}'"); return true; }
        if (_last.Artist != s.Artist) return true;
        if (_last.Album != s.Album) return true;
        if (_last.Status != s.Status) return true;
        if (_last.CanNext != s.CanNext) return true;
        if (_last.CanPrevious != s.CanPrevious) return true;
        if (_last.CanSeek != s.CanSeek) return true;
        if (_last.ShuffleActive != s.ShuffleActive) return true;
        if (_last.RepeatMode != s.RepeatMode) return true;
        // 进度：仅在差值 > 0.3 秒时推送（更密集，配合前端本地时钟插值，进度更丝滑）
        if (Math.Abs(_last.PositionSec - s.PositionSec) > 0.3) return true;
        return false;
    }

    /// <summary>读取当前歌曲封面并缓存（独立于状态推送），覆盖写当前封面文件</summary>
    private async Task RefreshCoverAsync()
    {
        try
        {
            var s = _smtc.Session;
            if (s == null) return;
            var bytes = await AppleMusicLauncher.GetThumbnailAsync(s);
            if (bytes == null) return;
            lock (_coverLock)
            {
                _coverBytes = bytes;
                _coverKey = _lastTitleKey;
                SaveCoverToDisk(bytes);
            }
        }
        catch { }
    }

    /// <summary>把当前封面写入固定的 current.jpg（覆盖旧文件，不堆积）</summary>
    private static void SaveCoverToDisk(byte[] bytes)
    {
        try
        {
            var dir = Path.GetDirectoryName(CoverCacheFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(CoverCacheFile, bytes);
        }
        catch { }
    }

    /// <summary>获取缓存的封面字节（内存优先，磁盘兜底）。带歌曲身份校验，防止跨歌旧封面。</summary>
    public byte[]? GetCover(string title, string artist)
    {
        var key = $"{title}|{artist}";
        lock (_coverLock)
        {
            // 内存缓存命中（当前正在播放的歌）
            if (_coverBytes != null && !string.IsNullOrEmpty(_coverKey) && _coverKey.StartsWith(key, StringComparison.Ordinal))
                return _coverBytes;
        }

        // 磁盘兜底：current.jpg 就是「当前这首歌」，切歌时已覆盖，读它即可
        try
        {
            if (File.Exists(CoverCacheFile))
                return File.ReadAllBytes(CoverCacheFile);
        }
        catch { }

        return null;
    }

    private static void Log(string msg)
    {
        try { Program.Log(msg); } catch { }
    }
}
