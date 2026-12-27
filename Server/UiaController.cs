using System;
using System.Threading;
using System.Windows.Automation;

namespace AMRemote;

/// <summary>
/// UI Automation 兜底控制：实现 SMTC 不支持的 seek / 随机 / 循环。
/// 通过 Apple Music 窗口的 accessibility 控件（AutomationId）语义化定位，
/// 不是坐标点击。控件已实测：
///   - 进度条 Slider: AutomationId="LCDScrubber"（RangeValuePattern 可写）
///   - 随机按钮:      AutomationId="ShuffleButton"
///   - 循环按钮:      AutomationId="RepeatButton"
/// </summary>
public static class UiaController
{
    private const string WindowName = "Apple Music";
    private const string ScrubberId = "LCDScrubber";
    private const string ShuffleId = "ShuffleButton";
    private const string RepeatId = "RepeatButton";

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

    /// <summary>拖动进度条到指定秒数。返回是否成功，并回读真实位置校验。</summary>
    public static bool Seek(double positionSec, out double actualPositionSec)
    {
        actualPositionSec = 0;
        try
        {
            var win = FindWindow();
            if (win == null) return false;

            var slider = FindById(win, ScrubberId);
            if (slider == null) return false;

            if (!slider.TryGetCurrentPattern(RangeValuePattern.Pattern, out object? po) || po is not RangeValuePattern rv)
                return false;

            if (rv.Current.IsReadOnly) return false;

            double max = rv.Current.Maximum;
            double target = Math.Max(0, Math.Min(max, positionSec));
            rv.SetValue(target);

            // 回读校验
            Thread.Sleep(300);
            actualPositionSec = rv.Current.Value;
            // 允许 2 秒误差（seek 后可能略有回弹）
            return Math.Abs(actualPositionSec - target) < 3.0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>点击随机按钮（切换随机状态）。返回是否成功执行切换。</summary>
    public static bool ToggleShuffle()
    {
        return InvokeOrToggle(ShuffleId);
    }

    /// <summary>点击循环按钮（切换循环模式）。返回是否成功执行切换。</summary>
    public static bool ToggleRepeat()
    {
        return InvokeOrToggle(RepeatId);
    }

    /// <summary>读取随机按钮当前状态名</summary>
    public static string? GetShuffleState()
    {
        var win = FindWindow();
        if (win == null) return null;
        return FindById(win, ShuffleId)?.Current.Name;
    }

    /// <summary>读取随机按钮的 ToggleState（On=随机开启，Off=随机关闭，更可靠）</summary>
    public static bool? GetShuffleToggleState()
    {
        try
        {
            var win = FindWindow();
            if (win == null) return null;
            var btn = FindById(win, ShuffleId);
            if (btn == null) return null;
            if (btn.TryGetCurrentPattern(TogglePattern.Pattern, out object? tp) && tp is TogglePattern tg)
            {
                return tg.Current.ToggleState == ToggleState.On;
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>读取循环按钮当前状态名</summary>
    public static string? GetRepeatState()
    {
        var win = FindWindow();
        if (win == null) return null;
        return FindById(win, RepeatId)?.Current.Name;
    }

    /// <summary>
    /// 通用按钮调用：优先 InvokePattern，其次 TogglePattern（Apple Music 的
    /// ShuffleButton 是 TogglePattern，RepeatButton 是 InvokePattern，需都支持）。
    /// 返回是否成功执行了切换动作。
    /// </summary>
    private static bool InvokeOrToggle(string automationId)
    {
        try
        {
            var win = FindWindow();
            if (win == null) return false;
            var btn = FindById(win, automationId);
            if (btn == null) return false;

            if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out object? po) && po is InvokePattern inv)
            {
                inv.Invoke();
                return true;
            }
            else if (btn.TryGetCurrentPattern(TogglePattern.Pattern, out object? tp) && tp is TogglePattern tg)
            {
                tg.Toggle();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
