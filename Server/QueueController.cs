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
    /// 点播：跳到某首歌（按标题+艺人匹配）。
    /// preferredKind = 用户点播时所在标签（"upnext" / "history"），优先在该标签查找。
    /// 流程：检查当前状态 → 必要时还原窗口 → 确保队列面板 → 按标签查找 → 双击 → 返回结果。
    /// </summary>
    public static PlayResult PlayTrack(string title, string artist, string preferredKind = "")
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

            // 在「待播清单」和「历史记录」两个标签里查找（用户在哪个标签点的歌都要能播）
            // 优先查用户点播时所在的标签（preferredKind），其次查当前选中标签，最后兜底
            var candidates = new List<string>();
            if (preferredKind == "history") { candidates.Add(HistoryTab); candidates.Add(UpNextTab); }
            else if (preferredKind == "upnext") { candidates.Add(UpNextTab); candidates.Add(HistoryTab); }
            else
            {
                try
                {
                    var upBtn = FindByName(win, UpNextTab);
                    if (upBtn != null && upBtn.TryGetCurrentPattern(TogglePattern.Pattern, out var upPo) && upPo is TogglePattern upTg)
                    {
                        if (upTg.Current.ToggleState == ToggleState.On) { candidates.Add(UpNextTab); candidates.Add(HistoryTab); }
                        else { candidates.Add(HistoryTab); candidates.Add(UpNextTab); }
                    }
                }
                catch { }
                if (candidates.Count == 0) { candidates.Add(UpNextTab); candidates.Add(HistoryTab); }
            }
            Log($"查找顺序: [{string.Join(", ", candidates)}] (preferredKind='{preferredKind}')");

            foreach (var tabName in candidates)
            {
                // 切到该标签（SwitchTab 内部会检查 ToggleState，已是选中态就不动）
                SwitchTab(win, tabName, log: true);
                Thread.Sleep(300);

                // 切标签后重新定位窗口与列表（引用可能失效，列表内容也会变化）
                win = FindWindow();
                if (win == null) { Log("切标签后窗口消失 → WindowNotFound"); return PlayResult.WindowNotFound; }
                list = FindById(win, QueueListId);
                if (list == null) { Log($"[{tabName}] 列表消失 → QueueNotOpen"); continue; }

                // 重新读取列表项（每次切标签后都基于最新快照，避免旧引用/旧位置）
                var items = list.FindAll(TreeScope.Children, Condition.TrueCondition);
                Log($"[{tabName}] 项数: {items.Count}");

                foreach (AutomationElement it in items)
                {
                    if (!ItemMatches(it, title, artist, out var track) || track == null) continue;

                    // 取可用元素引用：若在视区外先滚入视区（滚动后虚拟化容器会被复用，必须换新引用）
                    AutomationElement target = it;
                    var rect = target.Current.BoundingRectangle;
                    if (rect.IsEmpty || rect.Width < 10 || rect.Height < 10)
                    {
                        // 历史记录 200 项是虚拟化列表：滚出可视区域的项 BoundingRectangle 为空，
                        // 但 ScrollItemPattern 仍可用 → 先滚入视区，再取坐标
                        Log($"[{tabName}] 项在视区外（矩形 {rect.Width}x{rect.Height}）→ 滚入视区");
                        var el = ScrollItemIntoView(list, it, title, artist, tabName);
                        if (el == null)
                        {
                            Log("滚入视区失败 → InvalidCoordinate");
                            return PlayResult.InvalidCoordinate;
                        }
                        target = el;
                        rect = target.Current.BoundingRectangle;
                    }
                    if (rect.IsEmpty) { Log("坐标为空 → InvalidCoordinate"); return PlayResult.InvalidCoordinate; }

                    // 坐标必须严格落在该列表项的矩形内（防 DPI/滚动导致算出屏幕外的点）
                    if (rect.Width < 10 || rect.Height < 10)
                    {
                        Log($"列表项矩形过小 ({rect.Width}x{rect.Height}) → 疑似已滚出可视区域");
                        return PlayResult.InvalidCoordinate;
                    }
                    int cx = (int)(rect.X + rect.Width / 2);
                    int cy = (int)(rect.Y + rect.Height / 2);
                    if (cx < 0 || cy < 0 || cx > 10000 || cy > 10000 ||
                        cx < rect.X || cx > rect.X + rect.Width || cy < rect.Y || cy > rect.Y + rect.Height)
                    {
                        Log($"坐标 ({cx},{cy}) 不在列表项矩形 ({rect.X},{rect.Y},{rect.Width}x{rect.Height}) 内 → InvalidCoordinate");
                        return PlayResult.InvalidCoordinate;
                    }

                    // 点击前最后确认：窗口必须在前台（否则鼠标点击会落到别的窗口/控件上）
                    var fgHwnd = (IntPtr)win.Current.NativeWindowHandle;
                    SetForegroundWindow(fgHwnd);
                    Thread.Sleep(150);
                    if (GetForegroundWindow() != fgHwnd)
                    {
                        Log("点击前窗口未在前台 → WindowNotFound（放弃点击，避免误点）");
                        return PlayResult.WindowNotFound;
                    }

                    // 实测（专辑播放中）：双击历史行不触发播放，只有「单击选中 + Enter」才播。
                    // 流程：单击行 → 确认实际选中的就是目标（SelectionPattern 查名字）→ 前台校验 → Enter。
                    Log($"在 [{tabName}] 找到曲目 '{track.Title}'，单击选中+Enter 坐标 ({cx},{cy})");
                    if (!SelectItemAndPressEnter(list, target, title, artist, cx, cy, (IntPtr)win.Current.NativeWindowHandle, tabName))
                    {
                        Log("选中+Enter 未完成 → Failed");
                        return PlayResult.Failed;
                    }
                    Log("单击选中 + Enter 已发出 → Ok");
                    return PlayResult.Ok;
                }
            }
            Log($"两个标签都未找到匹配曲目 '{title}' → TrackNotFound");
            return PlayResult.TrackNotFound;
        }
        catch (Exception ex)
        {
            Log($"异常: {ex.Message} → Failed");
            return PlayResult.Failed;
        }
    }

    /// <summary>
    /// 把命中的列表项滚入可视区域，返回可用的元素引用（取不到有效 rect 时返回 null）。
    /// 历史记录可达 200 项，超出视区的项被虚拟化，BoundingRectangle 为空，
    /// 必须用 ScrollItemPattern.ScrollIntoView() 滚过去才能拿到真实坐标。
    /// 滚动后等待动画停稳（连续两次读到相同矩形）再返回，避免点到滚动中的位置。
    /// </summary>
    private static AutomationElement? ScrollItemIntoView(AutomationElement list, AutomationElement item,
        string title, string artist, string tabName)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                if (item.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var po) && po is ScrollItemPattern sip)
                {
                    sip.ScrollIntoView();
                }
                else if (item.TryGetCurrentPattern(VirtualizedItemPattern.Pattern, out var vp) && vp is VirtualizedItemPattern vip)
                {
                    vip.Realize();
                }
                else
                {
                    Log($"[{tabName}] 该项不支持 ScrollItem/Virtualized 模式");
                    return null;
                }
            }
            catch (Exception ex)
            {
                Log($"[{tabName}] 滚动第 {attempt} 次异常: {ex.Message}");
            }

            Thread.Sleep(400);

            try
            {
                var r = item.Current.BoundingRectangle;
                if (!r.IsEmpty && r.Width >= 10 && r.Height >= 10)
                {
                    // 等位置稳定（防惯性滚动动画未停）
                    Thread.Sleep(250);
                    var r2 = item.Current.BoundingRectangle;
                    if (!r2.IsEmpty && Math.Abs(r2.X - r.X) < 2 && Math.Abs(r2.Y - r.Y) < 2)
                    {
                        // 滚动会触发 WinUI 虚拟化容器回收复用：旧引用可能已映射到别的行，
                        // 必须从最新快照按内容重新定位，拿到「此刻确实对应目标」的新引用再点击
                        var fresh = FindMatchInList(list, title, artist);
                        if (fresh != null)
                        {
                            var fr = fresh.Current.BoundingRectangle;
                            if (!fr.IsEmpty && fr.Width >= 10 && fr.Height >= 10)
                            {
                                Log($"[{tabName}] 已滚入视区，矩形 ({fr.X},{fr.Y},{fr.Width}x{fr.Height})");
                                return fresh;
                            }
                        }
                        Log($"[{tabName}] 已滚入视区但重新定位不稳定 (try {attempt})，继续等");
                        continue;
                    }
                    Log($"[{tabName}] 滚动动画中 (try {attempt}): ({r.X},{r.Y}) → ({r2.X},{r2.Y})");
                    continue;
                }
                Log($"[{tabName}] 滚动后矩形仍无效 (try {attempt}): {r.Width}x{r.Height}");
            }
            catch (Exception ex)
            {
                // 滚动可能导致虚拟化项引用失效 → 从最新列表快照重新定位该项
                Log($"[{tabName}] 滚动后读矩形失败: {ex.Message} → 重新定位");
                item = FindMatchInList(list, title, artist) ?? item;
            }
        }
        Log($"[{tabName}] 5 次尝试后仍未能将项滚入视区");
        return null;
    }

    /// <summary>判断列表项是否为 title+artist 对应的曲目（并解析出 track）。</summary>
    private static bool ItemMatches(AutomationElement item, string title, string artist, out QueueTrack? track)
    {
        track = null;
        try
        {
            // 快速过滤：先读 Name（便宜），不含目标歌名直接跳过，避免解析 200 项
            string nm = item.Current.Name ?? "";
            if (!nm.Contains(title, StringComparison.OrdinalIgnoreCase)) return false;
            var t = ParseTrackFromListItem(item);
            if (t == null) return false;
            if (!string.Equals(t.Title, title, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(artist) &&
                !t.Artist.Contains(artist, StringComparison.OrdinalIgnoreCase) &&
                !artist.Contains(t.Artist, StringComparison.OrdinalIgnoreCase)) return false;
            track = t;
            return true;
        }
        catch { return false; }
    }

    /// <summary>在列表当前快照中重新找到匹配 title+artist 的项。</summary>
    private static AutomationElement? FindMatchInList(AutomationElement list, string title, string artist)
    {
        try
        {
            var items = list.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement cand in items)
            {
                if (ItemMatches(cand, title, artist, out _)) return cand;
            }
        }
        catch { }
        return null;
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
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private struct POINT { public int X; public int Y; }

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

    /// <summary>
    /// 单次点击：SetCursorPos 后回读坐标校验（防止 DPI/系统把鼠标移到别处），
    /// 确认到位后才发左键，避免「点到别的控件」。
    /// 返回是否成功点击。
    /// </summary>
    private static bool Click(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(60);
        // 回读鼠标位置：必须确实到了目标点（允许 2px 误差）
        if (!GetCursorPos(out var p) || Math.Abs(p.X - x) > 2 || Math.Abs(p.Y - y) > 2)
        {
            Log($"鼠标未到位（期望 {x},{y} 实际 {p.X},{p.Y}），放弃点击");
            return false;
        }
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const byte VK_RETURN = 0x0D;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    /// <summary>
    /// 点播动作：单击该列表项（选中）→ 用 SelectionPattern 查「实际被选中的是谁」并核对是目标曲目 → Enter 播放。
    /// 实测：在「专辑播放中」的历史记录里，双击不触发播放，只有选中后按 Enter 才播。
    /// 关键防线：WinUI 虚拟化容器会回收复用，旧元素引用可能映射到相邻行 → 点完必须查真实选中项，
    /// 若不是目标就绝不按 Enter，而是重新定位重来（最多 3 轮）。
    /// </summary>
    private static bool SelectItemAndPressEnter(AutomationElement list, AutomationElement item,
        string title, string artist, int cx, int cy, IntPtr hwnd, string tabName)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (attempt > 1)
            {
                // 上一轮选中的不是目标 → 重新从列表定位目标、重取坐标
                var fresh = FindMatchInList(list, title, artist);
                if (fresh == null) { Log("重新定位不到目标项 → Failed"); return false; }
                var r = fresh.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width < 10 || r.Height < 10)
                {
                    var el2 = ScrollItemIntoView(list, fresh, title, artist, tabName);
                    if (el2 == null) { Log("重新滚动失败 → Failed"); return false; }
                    fresh = el2;
                    r = fresh.Current.BoundingRectangle;
                }
                if (r.IsEmpty || r.Width < 10 || r.Height < 10) { Log("重定位后坐标无效 → Failed"); return false; }
                item = fresh;
                cx = (int)(r.X + r.Width / 2);
                cy = (int)(r.Y + r.Height / 2);
                Log($"重试第 {attempt} 轮：重新定位目标 → 点击 ({cx},{cy})");
            }

            // 1) 确认窗口在前台
            if (GetForegroundWindow() != hwnd)
            {
                SetForegroundWindow(hwnd);
                Thread.Sleep(150);
            }
            if (GetForegroundWindow() != hwnd) { Log("点击前窗口不在前台 → Failed"); return false; }

            // 2) 单击选中（Click 内部有鼠标到位校验）
            if (!Click(cx, cy)) { Log("单击未完成（鼠标未到位）"); return false; }
            Thread.Sleep(300);

            // 3) 快速确认：引用本身 IsSelected
            if (!IsSelected(item))
            {
                Log("单击后引用未显示选中 → 再点一次");
                if (!Click(cx, cy)) return false;
                Thread.Sleep(300);
            }

            // 4) 关键校验：查全列表「实际被选中的是谁」，必须就是目标曲目（防虚拟化错行）
            string selName = GetSelectedItemName(list, out QueueTrack? selTrack);
            Log($"实际选中项: '{(selName.Length > 70 ? selName.Substring(0, 70) : selName)}'");
            bool ok = selTrack != null &&
                      string.Equals(selTrack.Title, title, StringComparison.OrdinalIgnoreCase) &&
                      (string.IsNullOrEmpty(artist) ||
                       selTrack.Artist.Contains(artist, StringComparison.OrdinalIgnoreCase) ||
                       artist.Contains(selTrack.Artist, StringComparison.OrdinalIgnoreCase));
            if (!ok)
            {
                Log($"选中的不是目标 '{title}' → 不按 Enter，重试");
                continue;
            }

            // 5) Enter 前再次确认窗口仍在前台（避免按键落到别的窗口）
            if (GetForegroundWindow() != hwnd)
            {
                Log("Enter 前窗口已不在前台 → Failed（不盲发按键）");
                return false;
            }
            Log("已确认选中目标曲目 → 发 Enter");
            PressEnter();
            return true;
        }
        Log("3 轮后仍未能选中正确曲目 → Failed");
        return false;
    }

    /// <summary>用 SelectionPattern 拿到当前真正被选中的列表项，返回其 Name 并解析曲目。</summary>
    private static string GetSelectedItemName(AutomationElement list, out QueueTrack? track)
    {
        track = null;
        try
        {
            if (list.TryGetCurrentPattern(SelectionPattern.Pattern, out var po) && po is SelectionPattern sp)
            {
                var sel = sp.Current.GetSelection();
                if (sel != null && sel.Length > 0)
                {
                    var el = sel[0];
                    track = ParseTrackFromListItem(el);
                    return el.Current.Name ?? "";
                }
            }
        }
        catch (Exception ex) { Log($"SelectionPattern 查询异常: {ex.Message}"); }

        // 兜底：逐项查 IsSelected
        try
        {
            var items = list.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement e in items)
            {
                if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p2) && p2 is SelectionItemPattern s2 && s2.Current.IsSelected)
                {
                    track = ParseTrackFromListItem(e);
                    return e.Current.Name ?? "";
                }
            }
        }
        catch { }
        return "";
    }

    private static bool IsSelected(AutomationElement item)
    {
        try
        {
            if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var po) && po is SelectionItemPattern sip)
                return sip.Current.IsSelected;
        }
        catch (Exception ex) { Log($"读选中状态异常: {ex.Message}"); }
        return false;
    }

    private static void PressEnter()
    {
        keybd_event(VK_RETURN, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        keybd_event(VK_RETURN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>
    /// 模拟双击。第一击前校验鼠标到位，失败则不继续（防止乱点）。
    /// 返回是否真正发出了两次点击。
    /// </summary>
    private static bool DoubleClick(int x, int y)
    {
        if (!Click(x, y)) return false;
        Thread.Sleep(60); // 双击间隔
        if (!Click(x, y)) return false;
        return true;
    }
}
