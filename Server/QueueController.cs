using System;
using System.Collections.Generic;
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
                Thread.Sleep(600);
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>切换到指定标签（待播清单/历史记录）。返回是否成功。</summary>
    private static bool SwitchTab(AutomationElement win, string tabName)
    {
        try
        {
            var btn = FindByName(win, tabName);
            if (btn == null) return false;
            if (btn.TryGetCurrentPattern(TogglePattern.Pattern, out object po) && po is TogglePattern tg)
            {
                tg.Toggle();
                Thread.Sleep(600);
                return true;
            }
            return false;
        }
        catch { return false; }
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

    /// <summary>
    /// 点播：跳到待播清单中的某首歌（按标题+艺人匹配）。
    /// 实测：SelectionItem.Select() 只高亮不播放，需模拟鼠标双击在 ListItem 中心点。
    /// 双击坐标来自 BoundingRectangle 中心（语义化定位派生，非硬编码坐标）。
    /// 要求 Apple Music 窗口可见；最小化时先恢复窗口。
    /// 稳定性增强：恢复窗口后轮询确认「队列面板真正打开且坐标有效」再双击，
    /// 消除固定 Sleep 死等带来的「窗口未就绪就点空」问题。
    /// </summary>
    public static bool PlayTrack(string title, string artist)
    {
        try
        {
            var win = FindWindow();
            if (win == null) return false;

            // 恢复窗口到前台（最小化时坐标在屏幕外，必须恢复）
            RestoreWindow(win);

            // 轮询等待窗口真正就绪（队列面板打开 + 列表可见），最多等 3 秒
            AutomationElement? list = null;
            for (int i = 0; i < 12; i++)
            {
                win = FindWindow();
                if (win != null)
                {
                    list = FindById(win, QueueListId);
                    if (list != null && !list.Current.IsOffscreen)
                        break;
                }
                Thread.Sleep(250);
            }
            if (win == null || list == null) return false;

            // 确保在待播清单标签（历史记录标签下列表内容不同，点播需在待播清单）
            SwitchTab(win, UpNextTab);

            // 重新定位列表（切标签后引用可能失效）
            win = FindWindow();
            if (win == null) return false;
            list = FindById(win, QueueListId);
            if (list == null) return false;

            var items = list.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement it in items)
            {
                var track = ParseTrackFromListItem(it);
                if (track == null) continue;
                // 标题精确匹配（艺人做宽松匹配，避免艺人名格式差异）
                if (track.Title == title &&
                    (string.IsNullOrEmpty(artist) || track.Artist.Contains(artist) || artist.Contains(track.Artist)))
                {
                    // 模拟双击在 ListItem 中心点
                    var rect = it.Current.BoundingRectangle;
                    if (rect.IsEmpty) return false;
                    int cx = (int)(rect.X + rect.Width / 2);
                    int cy = (int)(rect.Y + rect.Height / 2);
                    if (cx < 0 || cy < 0) return false; // 坐标无效（窗口不可见）

                    DoubleClick(cx, cy);
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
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

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const int SW_RESTORE = 9;

    /// <summary>恢复 Apple Music 窗口到前台（最小化时坐标在屏幕外，点播前必须恢复）。</summary>
    private static void RestoreWindow(AutomationElement win)
    {
        try
        {
            var hwnd = (IntPtr)win.Current.NativeWindowHandle;
            ShowWindow(hwnd, SW_RESTORE);
            Thread.Sleep(150);
            SetForegroundWindow(hwnd);
            Thread.Sleep(150);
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
