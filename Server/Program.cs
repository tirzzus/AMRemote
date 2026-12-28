using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32;

namespace AMRemote;

public static class Program
{
    private static AppConfig _config = null!;
    private static StateHub _hub = null!;
    private static SmtcCore _smtc = null!;
    private static NotifyIcon? _tray;
    private static IHost? _host;
    private static MdnsResponder? _mdns;

    [STAThread]
    public static async Task Main(string[] args)
    {
        _config = AppConfig.Load();

        // 首次运行自动完成系统集成：防火墙入站规则 + 开机自启
        try { EnsureSystemIntegration(); }
        catch (Exception ex) { Log($"系统集成初始化失败: {ex.Message}"); }

        _smtc = new SmtcCore();
        try { await _smtc.InitializeAsync(); }
        catch (Exception ex)
        {
            Log($"SMTC 初始化失败: {ex.Message}");
        }

        _hub = new StateHub(_smtc);

        // 启动 Web 服务
        _host = BuildHost();
        _ = _host.StartAsync();

        // 启动 mDNS 响应器：让手机固定访问 amremote.local，换网络 IP 变了也自动连上
        try
        {
            _mdns = new MdnsResponder();
            _mdns.Start();
            Log($"mDNS 已启动：{MdnsResponder.HostName} -> {GetLocalIP()}");
        }
        catch (Exception ex)
        {
            Log($"mDNS 启动失败: {ex.Message}");
        }

        // 状态轮询
        _ = _hub.RunAsync(CancellationToken.None);

        ShowTray();

        // 跟随模式：Apple Music 关闭时自动退出（由计划任务在 AM 启动时拉起）
        _ = WatchAppleMusicAsync();

        // 控制台保持运行
        Application.Run();
    }

    /// <summary>
    /// 首次运行自动完成系统集成：
    /// 仅添加防火墙入站规则（TCP 端口，允许局域网手机连接）。
    /// 已存在则跳过，不重复添加。
    /// 注意：不做开机自启——AMRemote 由计划任务随 Apple Music 拉起，
    /// 开机自启会让它在未开 Apple Music 时常驻托盘，违背"跟随 AM"的设计。
    /// </summary>
    private static void EnsureSystemIntegration()
    {
        // 防火墙规则（需要管理员；非管理员会静默失败，不影响程序运行）
        try
        {
            var check = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"AMRemote\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            var outText = check?.StandardOutput.ReadToEnd() ?? "";
            check?.WaitForExit();
            if (!outText.Contains("AMRemote"))
            {
                var add = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = $"advfirewall firewall add rule name=\"AMRemote\" dir=in action=allow protocol=TCP localport={_config.Port}",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                add?.WaitForExit();
                Log($"已添加防火墙规则 (TCP {_config.Port})");
            }
        }
        catch { }
    }

    /// <summary>
    /// 跟随模式：每 5 秒检测 Apple Music 进程。
    /// 若 Apple Music 关闭，AMRemote 自动退出（不再常驻）。
    /// 若退出后 Apple Music 再次打开，由计划任务（进程启动事件）拉起 AMRemote。
    /// </summary>
    private static async Task WatchAppleMusicAsync()
    {
        // 首次运行给 Apple Music 一点启动时间，避免刚拉起就误判退出
        await Task.Delay(TimeSpan.FromSeconds(20));
        int missed = 0;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (!AppleMusicLauncher.IsRunning())
            {
                missed++;
                // 连续 3 次（约 15 秒）检测不到才退出，避免瞬时抖动
                if (missed >= 3)
                {
                    Log("Apple Music 已关闭，AMRemote 自动退出");
                    _tray?.Dispose();
                    Environment.Exit(0);
                }
            }
            else
            {
                missed = 0;
            }
        }
    }

    private static IHost BuildHost()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.ConfigureKestrel(k =>
        {
            // 仅监听局域网（所有接口），端口可配置
            k.Listen(IPAddress.Any, _config.Port);
        });

        var app = builder.Build();

        // 启用 WebSocket 中间件（必须先于 Map 端点）
        app.UseWebSockets();

        // 静态文件：前端资源（wwwroot）
        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(wwwroot))
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
        }

        // WebSocket 端点
        app.Map("/ws", HandleWebSocket);

        // 封面端点（前端 <img> 直接请求，缓存返回）
        app.MapGet("/cover", async ctx =>
        {
            var title = ctx.Request.Query["title"].ToString();
            var artist = ctx.Request.Query["artist"].ToString();
            var bytes = _hub.GetCover(title, artist);
            if (bytes == null)
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            ctx.Response.ContentType = "image/jpeg";
            // 封面按歌曲身份缓存（URL 含 title+artist），同曲可长期复用，
            // 浏览器缓存 + ETag，切回同一首歌秒加载。
            ctx.Response.Headers["Cache-Control"] = "public, max-age=86400";
            ctx.Response.Headers["ETag"] = "\"" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(bytes))[..16] + "\"";
            await ctx.Response.Body.WriteAsync(bytes);
        });

        // 配对信息端点（返回 PIN 和局域网地址，供前端生成二维码）
        app.MapGet("/api/info", ctx =>
        {
            var ip = GetLocalIP();
            var json = JsonSerializer.Serialize(new { pin = _config.Pin, port = _config.Port, ip = ip });
            ctx.Response.ContentType = "application/json; charset=utf-8";
            return ctx.Response.WriteAsync(json);
        });

        // 首页：直接返回 index.html（若 wwwroot 存在）
        app.MapGet("/", async ctx =>
        {
            var idx = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            if (File.Exists(idx))
            {
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(File.ReadAllText(idx));
            }
            else
            {
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync("AMRemote 前端未部署。请将 Web 目录内容放到 wwwroot。");
            }
        });

        return app;
    }

    private static async Task HandleWebSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();

        // 注册到 StateHub（用于后续状态广播），关闭时移除
        var client = _hub.RegisterClient(ws);
        try
        {
            var buffer = new byte[8192];
            var session = new WsSession(client); // 认证状态用引用类型承载，避免 async ref 参数

            while (ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                using var ms = new MemoryStream();
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;

                var text = Encoding.UTF8.GetString(ms.ToArray());
                await ProcessMessage(ws, text, session);
            }
        }
        finally
        {
            _hub.RemoveClient(client);
        }
    }

    private sealed class WsSession
    {
        public StateHub.Client Client;
        public WsSession(StateHub.Client client) => Client = client;
        public bool Authed { get => Client.Authed; set => Client.Authed = value; }
        public string DeviceName { get => Client.Name; set => Client.Name = value; }
    }

    private static async Task ProcessMessage(WebSocket ws, string text, WsSession session)
    {
        try
        {
            var msg = JsonSerializer.Deserialize<JsonElement>(text);
            var type = msg.GetProperty("type").GetString();

            switch (type)
            {
                case "hello":
                    // 客户端携带 token 尝试免 PIN
                    var token = msg.TryGetProperty("token", out var tk) ? tk.GetString() : null;
                    if (!string.IsNullOrEmpty(token) && _config.IsTokenKnown(token))
                    {
                        session.Authed = true;
                        await _hub.SendAsync(ws, new { type = "auth", ok = true, port = _config.Port });
                        await PushFullState(ws);
                    }
                    else
                    {
                        await _hub.SendAsync(ws, new { type = "auth", ok = false, needPin = true, port = _config.Port });
                    }
                    break;

                case "pair":
                    var pin = msg.GetProperty("pin").GetString() ?? "";
                    var name = msg.TryGetProperty("device", out var dn) ? dn.GetString() : "iPhone";
                    session.DeviceName = name ?? "iPhone";
                    if (_config.VerifyPin(pin))
                    {
                        session.Authed = true;
                        var newToken = _config.RememberDevice(session.DeviceName);
                        await _hub.SendAsync(ws, new { type = "paired", ok = true, token = newToken, port = _config.Port });
                        await PushFullState(ws);
                    }
                    else
                    {
                        await _hub.SendAsync(ws, new { type = "paired", ok = false, error = "PIN 错误" });
                    }
                    break;

                case "control":
                    if (!session.Authed) { await _hub.SendAsync(ws, new { type = "error", error = "未配对" }); break; }
                    await HandleControl(ws, msg);
                    break;

                case "volume":
                    if (!session.Authed) break;
                    var level = msg.GetProperty("level").GetSingle();
                    bool ok = VolumeController.SetLevel(level);
                    await _hub.SendAsync(ws, new { type = "volume", ok = ok, level = VolumeController.GetLevel() });
                    break;

                case "getstate":
                    if (!session.Authed) break;
                    await PushFullState(ws);
                    break;

                case "getqueue":
                    if (!session.Authed) break;
                    var kind = msg.TryGetProperty("kind", out var kp) ? kp.GetString() : "upnext";
                    var queueKind = kind == "history" ? "history" : "upnext";
                    // 队列读取走 UI Automation，可能耗时，放后台线程避免阻塞 WS 推送
                    _ = Task.Run(async () =>
                    {
                        var queue = QueueController.GetQueue(queueKind);
                        await _hub.SendAsync(ws, new
                        {
                            type = "queue",
                            kind = queueKind,
                            ok = queue != null,
                            items = queue ?? new System.Collections.Generic.List<QueueController.QueueTrack>(),
                        });
                    });
                    break;

                case "playtrack":
                    if (!session.Authed) break;
                    var ptitle = msg.TryGetProperty("title", out var pt) ? pt.GetString() : "";
                    var partist = msg.TryGetProperty("artist", out var pa) ? pa.GetString() : "";
                    var ptitleStr = ptitle ?? "";
                    var partistStr = partist ?? "";
                    var pkind = msg.TryGetProperty("kind", out var pk) ? (pk.GetString() ?? "") : "";
                    // 点播走 UI Automation + 鼠标双击，耗时且可能阻塞，放后台线程执行
                    _ = Task.Run(async () =>
                    {
                        // 双击前记录当前歌曲，用于之后校验是否切歌
                        var before = await _smtc.GetSnapshotAsync();
                        string beforeTitle = before?.Title ?? "";

                        var result = QueueController.PlayTrack(ptitleStr, partistStr, pkind);
                        string err = "";

                        if (result == QueueController.PlayResult.Ok)
                        {
                            // 双击已发出，校验是否真的切到了目标歌（轮询最多 8 秒，给 SMTC 足够刷新时间）
                            bool switched = await WaitForTrackSwitchAsync(ptitleStr, beforeTitle, 32);
                            if (!switched)
                            {
                                // 没确认到 → 自动重试一次
                                var retry = QueueController.PlayTrack(ptitleStr, partistStr, pkind);
                                if (retry == QueueController.PlayResult.Ok)
                                {
                                    switched = await WaitForTrackSwitchAsync(ptitleStr, beforeTitle, 32);
                                }
                                // 即使未确认，操作已经发出，仍视为「已尝试点播」（不误报失败）
                                if (!switched)
                                {
                                    err = "已选中并回车，但未能确认切歌（Apple Music 窗口可能被遮挡或反应较慢）";
                                }
                            }
                        }
                        else
                        {
                            err = result switch
                            {
                                QueueController.PlayResult.WindowNotFound => "找不到 Apple Music 窗口",
                                QueueController.PlayResult.QueueNotOpen => "无法打开队列面板",
                                QueueController.PlayResult.TrackNotFound => "两个列表里都找不到该曲目",
                                QueueController.PlayResult.InvalidCoordinate => "窗口坐标无效，无法定位曲目",
                                _ => "点播失败"
                            };
                        }

                        bool ok = result == QueueController.PlayResult.Ok && string.IsNullOrEmpty(err);
                        await _hub.SendAsync(ws, new { type = "playtrack_result", ok = ok, title = ptitleStr, artist = partistStr, error = err });
                    });
                    break;

                case "ping":
                    // 心跳：前端定时发 ping，服务端回 pong，用于检测半开连接
                    await _hub.SendAsync(ws, new { type = "pong", t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"消息处理错误: {ex.Message}");
        }
    }

    /// <summary>
    /// 轮询等待「切到了目标歌曲」：SMTC 标题匹配目标才视为成功。
    /// 注意：不能把「标题变了」当成功 —— 曾经误报，实际播了别的歌。
    /// 最多等 tries × 250ms。
    /// </summary>
    private static async Task<bool> WaitForTrackSwitchAsync(string targetTitle, string beforeTitle, int tries)
    {
        for (int i = 0; i < tries; i++)
        {
            await Task.Delay(250);
            var snap = await _smtc.GetSnapshotAsync();
            if (snap == null || string.IsNullOrEmpty(snap.Title)) continue;
            if (TitleMatches(snap.Title, targetTitle)) return true;
        }
        return false;
    }

    /// <summary>标题匹配：忽略大小写 + 长标题截断容错（SMTC 可能截断）。</summary>
    private static bool TitleMatches(string a, string b)
    {
        a = (a ?? "").Trim();
        b = (b ?? "").Trim();
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.Length >= 8 && b.Length >= 8 &&
            (a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static async Task HandleControl(WebSocket ws, JsonElement msg)
    {
        var action = msg.GetProperty("action").GetString();
        bool ok = false;
        switch (action)
        {
            case "play": ok = await _smtc.PlayAsync(); break;
            case "pause": ok = await _smtc.PauseAsync(); break;
            case "toggle": ok = await _smtc.ToggleAsync(); break;
            case "next": ok = await _smtc.NextAsync(); break;
            case "previous": ok = await _smtc.PreviousAsync(); break;
            case "stop": ok = await _smtc.StopAsync(); break;
            case "seek":
                var pos = msg.GetProperty("position").GetDouble();
                // 校验歌曲身份，防止跨歌旧请求
                var reqTitle = msg.TryGetProperty("title", out var rt) ? rt.GetString() : "";
                var snap0 = await _smtc.GetSnapshotAsync();
                if (snap0 != null && !string.IsNullOrEmpty(reqTitle) && snap0.Title != reqTitle)
                {
                    ok = false;
                    await _hub.SendAsync(ws, new { type = "control_result", action = action, ok = false, error = "歌曲已切换，seek 已忽略", data = snap0 });
                    return;
                }
                ok = await _smtc.SeekAsync(pos);
                break;
            case "shuffle":
                ok = _smtc.ToggleShuffle();
                // 控制后回读
                var snapShuffle = await _smtc.GetSnapshotAsync();
                await _hub.SendAsync(ws, new { type = "control_result", action = action, ok = ok, data = snapShuffle });
                return;
            case "repeat":
                ok = _smtc.ToggleRepeat();
                var snapRepeat = await _smtc.GetSnapshotAsync();
                await _hub.SendAsync(ws, new { type = "control_result", action = action, ok = ok, data = snapRepeat });
                return;
        }
        // 控制后立即回读真实状态，验证结果
        var snap = await _smtc.GetSnapshotAsync();
        await _hub.SendAsync(ws, new { type = "control_result", action = action, ok = ok, data = snap });
    }

    private static async Task PushFullState(WebSocket ws)
    {
        var snap = await _smtc.GetSnapshotAsync();
        if (snap == null)
        {
            await _hub.SendAsync(ws, new { type = "status", running = false, message = "Apple Music 未运行" });
        }
        else
        {
            await _hub.SendAsync(ws, new { type = "status", running = true, data = snap });
        }
        // 同时推送一次真实音量，让前端旋钮立即显示正确值（而非默认值）
        var vol = VolumeController.GetLevel();
        if (vol >= 0)
        {
            await _hub.SendAsync(ws, new { type = "volume", ok = true, level = vol });
        }
    }

    // ---- 托盘 ----

    private static void ShowTray()
    {
        var icon = LoadAppIcon();
        _tray = new NotifyIcon
        {
            Icon = icon,
            Text = "AMRemote",
            Visible = true,
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示配对信息", null, (s, e) => ShowPairWindow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => { _tray.Visible = false; Application.Exit(); });
        _tray.ContextMenuStrip = menu;

        _tray.DoubleClick += (s, e) => ShowPairWindow();
    }

    private static void ShowPairWindow()
    {
        var ip = GetLocalIP();
        // 主地址用 IP 直连（100% 通，不依赖 mDNS 域名解析）；域名作兜底提示
        var url = $"http://{ip}:{_config.Port}";
        var mUrl = $"http://{MdnsResponder.HostName}:{_config.Port}";

        // 根据系统 UI 语言选择中/英（桌面配对窗口）
        bool zh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var form = new Form
        {
            Text = zh ? "AMRemote 配对" : "AMRemote Pairing",
            ClientSize = new Size(640, 300),
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = Color.FromArgb(18, 18, 22),
            ForeColor = Color.White,
        };

        // 左侧：二维码（用 QRCoder 按当前 IP 动态生成，不硬编码、不预生成静态图）
        PictureBox qr;
        int qrSize = 200;
        try
        {
            using var qrGen = new QRCoder.QRCodeGenerator();
            using var qrData = qrGen.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
            using var qrCode = new QRCoder.QRCode(qrData);
            using var bmp = qrCode.GetGraphic(8, Color.Black, Color.White, true);
            qr = new PictureBox
            {
                Image = new Bitmap(bmp),
                SizeMode = PictureBoxSizeMode.Zoom,
                Width = qrSize,
                Height = qrSize,
                Location = new Point(20, (form.ClientSize.Height - qrSize) / 2),
                BackColor = Color.White,
            };
        }
        catch
        {
            // 二维码生成失败时，放一个空占位，地址文本仍可见
            qr = new PictureBox { Width = qrSize, Height = qrSize, BackColor = Color.White };
        }

        // 右侧：用 FlowLayoutPanel 从上到下自动排列，保证对齐与间距统一
        int rightX = 252;
        var panel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = new Point(rightX, 40),
            Width = form.ClientSize.Width - rightX - 24,
            BackColor = Color.FromArgb(18, 18, 22),
            Margin = new Padding(0),
            Padding = new Padding(0),
        };

        var pinLabel = new Label
        {
            Text = zh ? "配对码" : "PIN",
            Font = new Font("Segoe UI", 9),
            ForeColor = Color.FromArgb(160, 160, 168),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 2),
        };

        var pinValue = new Label
        {
            Text = _config.Pin,
            Font = new Font("Segoe UI", 30, FontStyle.Bold),
            ForeColor = Color.FromArgb(250, 45, 72),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 16),
        };

        var urlLabel = new Label
        {
            Text = zh ? "iPhone 打开此地址" : "Open this address on iPhone",
            Font = new Font("Segoe UI", 9),
            ForeColor = Color.FromArgb(160, 160, 168),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 2),
        };

        var urlValue = new Label
        {
            Text = url,
            Font = new Font("Segoe UI", 13, FontStyle.Bold),
            ForeColor = Color.White,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4),
        };

        var ipValue = new Label
        {
            Text = $"{(zh ? "备用域名" : "Alt domain")}: {mUrl}",
            Font = new Font("Segoe UI", 9),
            ForeColor = Color.FromArgb(120, 120, 128),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 16),
        };

        var copyBtn = new Button
        {
            Text = zh ? "复制地址" : "Copy address",
            Width = 180,
            Height = 38,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(45, 45, 54),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9),
            Cursor = Cursors.Hand,
            Margin = new Padding(0),
        };
        copyBtn.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 82);
        copyBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 60, 72);
        copyBtn.Click += (s, e) =>
        {
            Clipboard.SetText(url);
            copyBtn.Text = zh ? "已复制 ✓" : "Copied ✓";
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            t.Tick += (s2, e2) => { copyBtn.Text = zh ? "复制地址" : "Copy address"; t.Stop(); t.Dispose(); };
            t.Start();
        };

        panel.Controls.Add(pinLabel);
        panel.Controls.Add(pinValue);
        panel.Controls.Add(urlLabel);
        panel.Controls.Add(urlValue);
        panel.Controls.Add(ipValue);
        panel.Controls.Add(copyBtn);

        form.Controls.Add(panel);
        form.Controls.Add(qr);
        form.Show();
    }

    // ---- 开机自启（已移除，改用计划任务随 Apple Music 拉起）----

    private static Icon LoadAppIcon()
    {
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(ico)) return new Icon(ico);
        }
        catch { }
        return SystemIcons.Application;
    }

    public static void Log(string msg)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AMRemote");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "log.txt"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>获取本机局域网 IPv4 地址</summary>
    public static string GetLocalIP()
    {
        var ip = GetLocalIPObject();
        return ip?.ToString() ?? "127.0.0.1";
    }

    /// <summary>获取本机局域网 IPv4 地址（IPAddress 形式，无则 null）</summary>
    public static IPAddress? GetLocalIPObject()
    {
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(ip))
                    return ip;
            }
        }
        catch { }
        return null;
    }
}
