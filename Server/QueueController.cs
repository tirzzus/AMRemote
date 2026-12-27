using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace AMRemote;

/// <summary>
/// 队列控制器：通过 UI Automation 读取 Apple Music 的「待播清单」和「历史记录」，
/// 以及点播（跳到某首歌）。基于实测：
///   - 队列入口按钮: AutomationId="PlayQueueToggleButton"（TogglePattern）
///   - 标签按钮:     Name="待播清单" / Name="历史记录"（TogglePattern，无 AutomationId）
///   - 队列列表:     AutomationId="PlayQueueListView"（List），子项 ListItem 有 SelectionItemPattern
///   - 列表项子元素: Group(ItemSwipeContainer) 下三个 Text = 歌名 / 艺人—专辑 / 时长(mm:ss)
/// 点播关键实测结论：
///   - SelectionItem.Select() 只改高亮，不触发播放
///   - 需模拟鼠标【双击】在 ListItem 中心点才能真实跳播
///   - 双击坐标来自 UIA 的 BoundingRectangle 中心（语义化定位派生，非硬编码），
///     但要求 Apple Music 窗口【可见】（最小化时坐标在屏幕外，需先恢复窗口）
/// </summary>
public static class QueueController
{
    private const string WindowName = "Apple Music";
    private const string QueueToggleId = "PlayQueueToggleButton";
    private const string QueueListId = "PlayQueueListView";
    private const string UpNextTab = "待播清单";
    private const string HistoryTab = "历史记录";

    // 点播诊断日志：写到 %LOCALAPPDATA%\AMRemote\playtrack.log，用于排查「有时行有时不行」
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AMRemote", "playtrack.log");

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
        }
        catch { }
    }

    public sealed class QueueTrack
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public string Duration { get; set; } = "";
    }

    private static AutomationElement? FindWindow()
    {
        try
        {
            var root = AutomationElement.RootElement;
            var cond = new PropertyCondition(AutomationElement.NameProperty, WindowName);
            return root.FindFirst(TreeScope.Children, cond);
        }
        catch { return null; }
    }

    private static AutomationElement? FindById(AutomationElement win, string automationId)
    {
        try
        {
            var cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
            return win.FindFirst(TreeScope.Descendants, cond);
        }
        catch { return null; }
    }

    private static AutomationElement? FindByName(AutomationElement win, string name)
    {
        try
        {
            var cond = new PropertyCondition(AutomationElement.NameProperty, name);
            return win.FindFirst(TreeScope.Descendants, cond);
        }
        catch { return null; }
    }

    /// <summary>确保队列面板打开（若未打开则点击队列按钮展开）。返回是否成功。</summary>
    private static bool EnsureQueueOpen(AutomationElement win)
    {
        try
        {
            if (FindById(win, QueueListId) != null) return true; // 已打开
            var btn = FindById(win, QueueToggleId);
            if (btn == null) return false;
            if (btn.TryGetCurrentPattern(TogglePattern.Pattern, out object po) && po is TogglePattern tg)
            {
                tg.Toggle();
                Thread.Sleep(250);
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>切换到指定标签（待播清单/历史记录）。返回是否成功。</summary>
    private static bool SwitchTab(AutomationElement win, string tabName, bool log = false)
    {
        try
        {
            var btn = FindByName(win, tabName);
            if (btn == null) { if (log) Log($"SwitchTab: 找不到标签按钮 '{tabName}'"); return false; }
            if (btn.TryGetCurrentPattern(TogglePattern.Pattern, out object po) && po is TogglePattern tg)
            {
                var state = tg.Current.ToggleState;
                if (log) Log($"SwitchTab: '{tabName}' 当前 ToggleState={state}");
                // 已在选中态就不再切换（避免把已选中的标签切走）
                if (state == ToggleState.On)
                {
                    if (log) Log($"SwitchTab: '{tabName}' 已是选中态，不做切换");
                    Thread.Sleep(300);
                    return true;
                }
                tg.Toggle();
                Thread.Sleep(500);
                return true;
            }
            if (log) Log($"SwitchTab: '{tabName}' 不支持 TogglePattern");
            return false;
        }
        catch (Exception ex) { if (log) Log($"SwitchTab 异常: {ex.Message}"); return false; }
    }

    /// <summary>
    /// 读取队列列表。kind = "upnext"（待播）或 "history"（历史）。
    /// 返回曲目列表；失败返回 null。
    /// </summary>
    public static List<QueueTrack>? GetQueue(string kind, int maxItems = 50)
    {
        try
        {
            var win = FindWindow();
            if (win == null) return null;

            if (!EnsureQueueOpen(win)) return null;
            win = FindWindow();
            if (win == null) return null;

            // 切换标签
            if (kind == "history")
            {
                if (!SwitchTab(win, HistoryTab)) return null;
            }
            else
            {
                if (!SwitchTab(win, UpNextTab)) return null;
            }
            win = FindWindow();
            if (win == null) return null;

            var list = FindById(win, QueueListId);
            if (list == null) return null;

            var items = list.FindAll(TreeScope.Children, Condition.TrueCondition);
            var result = new List<QueueTrack>();
            var seen = new HashSet<string>(); // 历史记录可能有重复，去重

            int count = 0;
            foreach (AutomationElement it in items)
            {
                if (count >= maxItems) break;

                var track = ParseTrackFromListItem(it);
                if (track == null) continue;
                if (string.IsNullOrWhiteSpace(track.Title)) continue;

                // 去重（同歌同艺人只保留一条）
                var key = $"{track.Title}|{track.Artist}";
                if (!seen.Add(key)) continue;

                result.Add(track);
                count++;
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>点播结果枚举：区分不同失败原因，便于上层给出明确提示。</summary>
    public enum PlayResult
    {
        Ok,                 // 已发出双击
        WindowNotFound,     // 找不到 Apple Music 窗口
        QueueNotOpen,       // 队列面板无法打开
        TrackNotFound,      // 在列表里找不到匹配曲目
        InvalidCoordinate,  // 双击坐标无效（窗口不可见/未就绪）
        Failed              // 其他异常
    }

    /// <summary>
    /// 点播：跳到待播清单中的某首歌（按标题+艺人匹配）。
    /// 流程：检查当前状态（是否已就绪）→ 必要时还原窗口 → 确保队列面板/标签 → 双击 → 返回结果。
    /// 关键：不再盲目还原窗口（避免无谓的窗口闪烁），先判断列表是否已经可用。
    /// </summary>
    public static PlayResult PlayTrack(string title, string artist)
    {
        try
        {
            Log($"===== PlayTrack 开始: title='{title}', artist='{artist}' =====");

            var win = FindWindow();
            if (win == null) { Log("窗口未找到 → WindowNotFound"); return PlayResult.WindowNotFound; }

            // 判断窗口当前是否「可见且坐标真实」
            bool windowReady = !win.Current.IsOffscreen &&
                               !win.Current.BoundingRectangle.IsEmpty &&
                               win.Current.BoundingRectangle.Width > 0;

            AutomationElement? list = null;

            // 优先：如果窗口已就绪，直接找列表（避免无谓还原）
            if (windowReady)
            {
                list = FindById(win, QueueListId);
                Log($"窗口已就绪，直接找列表: {(list != null ? "找到" : "未找到")}");
            }

            // 若窗口不可见（最小化）或其列表不可用，则还原窗口并等待窗口坐标就绪
            if (list == null)
            {
                Log("窗口未就绪或列表不可用 → 执行 RestoreWindow");
                RestoreWindow(win);

                // 等窗口坐标真正就绪（通常瞬时；最多 2 秒，不做无谓的 5 秒长等）
                for (int i = 0; i < 8; i++)
                {
                    win = FindWindow();
                    if (win != null && !win.Current.IsOffscreen)
                    {
                        var wr = win.Current.BoundingRectangle;
                        if (!wr.IsEmpty && wr.Width > 0 && wr.Height > 0)
                            break;
                    }
                    Thread.Sleep(250);
                }
            }

            if (win == null) { Log("还原后窗口消失 → WindowNotFound"); return PlayResult.WindowNotFound; }

            // 窗口就绪后：若列表还不可用，立刻尝试通过队列按钮打开（不先白等）
            if (list == null)
            {
                list = FindById(win, QueueListId);
                if (list == null)
                {
                    Log("列表不可用 → 立刻 EnsureQueueOpen（不白等）");
                    EnsureQueueOpen(win);
                    for (int i = 0; i < 12; i++)
                    {
                        win = FindWindow();
                        if (win != null)
                        {
                            list = FindById(win, QueueListId);
                            if (list != null && !list.Current.IsOffscreen) { Log("EnsureQueueOpen 后列表就绪"); break; }
                        }
                        Thread.Sleep(200);
                    }
                }
            }
            if (win == null || list == null) { Log("列表无法就绪 → QueueNotOpen"); return PlayResult.QueueNotOpen; }

            // 确保在待播清单标签
            SwitchTab(win, UpNextTab, log: true);
            Thread.Sleep(300);

            // 重新定位列表（切标签后引用可能失效）
            win = FindWindow();
            if (win == null) { Log("切标签后窗口消失 → WindowNotFound"); return PlayResult.WindowNotFound; }
            list = FindById(win, QueueListId);
            if (list == null) { Log("切标签后列表消失 → QueueNotOpen"); return PlayResult.QueueNotOpen; }

            // 遍历找匹配项
            var items = list.FindAll(TreeScope.Children, Condition.TrueCondition);
            Log($"待播清单项数: {items.Count}");
            foreach (AutomationElement it in items)
            {
                var track = ParseTrackFromListItem(it);
                if (track == null) continue;
                if (track.Title != title) continue;
                if (!string.IsNullOrEmpty(artist) &&
                    !track.Artist.Contains(artist) && !artist.Contains(track.Artist))
                    continue;

                // 取双击坐标（此时窗口已确认可见且前台，坐标应真实）
                var rect = it.Current.BoundingRectangle;
                if (rect.IsEmpty) { Log("坐标为空 → InvalidCoordinate"); return PlayResult.InvalidCoordinate; }
                int cx = (int)(rect.X + rect.Width / 2);
                int cy = (int)(rect.Y + rect.Height / 2);
                if (cx < 0 || cy < 0 || cx > 10000 || cy > 10000)
                {
                    Log($"坐标无效 ({cx},{cy}) → InvalidCoordinate"); return PlayResult.InvalidCoordinate;
                }

                // 双击前最后确认前台
                var fgHwnd = (IntPtr)win.Current.NativeWindowHandle;
                SetForegroundWindow(fgHwnd);
                Thread.Sleep(150);

                Log($"找到曲目 '{track.Title}'，双击坐标 ({cx},{cy})");
                DoubleClick(cx, cy);
                Log("双击已发出 → Ok");
                return PlayResult.Ok;
            }
            Log($"未找到匹配曲目 '{title}' → TrackNotFound");
            return PlayResult.TrackNotFound;
        }
        catch (Exception ex)
        {
            Log($"异常: {ex.Message} → Failed");
            return PlayResult.Failed;
        }
    }

    /// <summary>
    /// 从 ListItem 的子元素解析结构化信息。
    /// 实测 ListItem 结构：
    ///   ListItem
    ///     └ Group (AutomationId="ItemSwipeContainer")
    ///         ├ Text[0] = 歌名
    ///         ├ Text[1] = "艺人 — 专辑"
    ///         └ Text[2] = 时长 (mm:ss)
    /// </summary>
    private static QueueTrack? ParseTrackFromListItem(AutomationElement item)
    {
        try
        {
            var children = item.FindAll(TreeScope.Children, Condition.TrueCondition);
            if (children.Count == 0)
            {
                // 兜底：无子元素时用 Name 整体解析
                return ParseTrackName(item.Current.Name ?? "");
            }

            // 找到 Group（或直接取子元素）
            AutomationElement? container = null;
            foreach (AutomationElement c in children)
            {
                if (c.Current.ControlType == ControlType.Group)
                {
                    container = c;
                    break;
                }
            }
            var source = container ?? item;
            var texts = source.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));

            if (texts.Count < 2)
            {
                return ParseTrackName(item.Current.Name ?? "");
            }

            string title = texts[0].Current.Name?.Trim() ?? "";
            string artistAlbum = texts[1].Current.Name?.Trim() ?? "";
            string duration = texts.Count >= 3 ? (texts[2].Current.Name?.Trim() ?? "") : "";

            // 拆分 "艺人 — 专辑"
            string artist = artistAlbum;
            string album = "";
            var idx = artistAlbum.LastIndexOf('—');
            if (idx > 0)
            {
                artist = artistAlbum.Substring(0, idx).Trim();
                album = artistAlbum.Substring(idx + 1).Trim();
            }

            return new QueueTrack
            {
                Title = title,
                Artist = artist,
                Album = album,
                Duration = duration,
            };
        }
        catch
        {
            return ParseTrackName(item.Current.Name ?? "");
        }
    }

    /// <summary>兜底解析：从 Name 字符串整体解析（无结构化子元素时）。</summary>
    private static QueueTrack? ParseTrackName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return null;

        var idx = name.LastIndexOf('—');
        string left, right;
        if (idx > 0)
        {
            left = name.Substring(0, idx).Trim();
            right = name.Substring(idx + 1).Trim();
        }
        else
        {
            left = name;
            right = "";
        }

        string album = right;
        string duration = "";
        var durFull = Regex.Match(right, @"\d+\s*(?:分钟|分|秒|秒钟)(?:\s*，\s*\d+\s*(?:秒|秒钟))?\s*$");
        if (durFull.Success)
        {
            duration = durFull.Value.Trim();
            album = right.Substring(0, durFull.Index).Trim();
        }

        return new QueueTrack { Title = left, Artist = "", Album = album, Duration = duration };
    }

    // ---- 鼠标双击模拟（点播用）----
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const int SW_RESTORE = 9;

    /// <summary>
    /// 恢复 Apple Music 窗口到前台并置顶。
    /// 最小化时坐标在屏幕外，点播前必须恢复；置顶确保盖过其他窗口。
    /// </summary>
    private static void RestoreWindow(AutomationElement win)
    {
        try
        {
            var hwnd = (IntPtr)win.Current.NativeWindowHandle;
            ShowWindow(hwnd, SW_RESTORE);      // 还原（若最小化）
            Thread.Sleep(120);
            SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW); // 置顶
            Thread.Sleep(120);
            SetForegroundWindow(hwnd);         // 置前台
            Thread.Sleep(120);
        }
        catch { }
    }

    private static void Click(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    private static void DoubleClick(int x, int y)
    {
        Click(x, y);
        Thread.Sleep(60); // 双击间隔
        Click(x, y);
    }
}
