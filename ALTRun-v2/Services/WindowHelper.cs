using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ALTRun.Services
{
    /// <summary>
    /// 让窗口尺寸始终落在**鼠标所在显示器**的工作区（已排除任务栏）内，并在该显示器居中。
    /// 解决固定 Width/Height 在较矮屏幕上超出屏幕、顶部/底部被裁掉的问题，
    /// 以及多显示器环境下按窗口自身坐标定位导致窗口落在主屏的问题。
    /// </summary>
    public static class WindowHelper
    {
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        // Win8.1+ 提供；按显示器取有效 DPI，避免跨屏不同缩放下用窗口自身 DPI 换算出错
        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

        public static void FitToWorkArea(Window window, double margin = 16)
        {
            if (window == null) return;

            Rect area = GetWorkAreaAtCursor(window);
            if (area.IsEmpty || area.Width <= 0 || area.Height <= 0) return;

            double maxW = Math.Max(320, area.Width - margin * 2);
            double maxH = Math.Max(240, area.Height - margin * 2);

            // 最小尺寸本身也不能大于屏幕，否则小屏幕上依然会溢出
            double minW = Math.Min(window.MinWidth, maxW);
            double minH = Math.Min(window.MinHeight, maxH);
            window.MinWidth = minW;
            window.MinHeight = minH;
            window.MaxWidth = maxW;
            window.MaxHeight = maxH;

            double w = double.IsNaN(window.Width) ? minW : window.Width;
            double h = double.IsNaN(window.Height) ? minH : window.Height;
            window.Width = Math.Min(Math.Max(w, minW), maxW);
            window.Height = Math.Min(Math.Max(h, minH), maxH);

            // 手动定位，避免 CenterScreen 在窗口高于工作区时把 Top 算成负数
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = area.Left + Math.Max(0, (area.Width - window.Width) / 2);
            window.Top = area.Top + Math.Max(0, (area.Height - window.Height) / 2);
        }

        /// <summary>
        /// 取窗口所在显示器的工作区（DIP 单位）。窗口尚无句柄或查询失败时退回主屏工作区。
        /// </summary>
        public static Rect GetWorkArea(Window window)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                    if (monitor != IntPtr.Zero && TryGetWorkArea(monitor, window, out Rect area))
                    {
                        return area;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] WindowHelper 获取显示器工作区失败，回退主屏: {ex.Message}");
            }

            return SystemParameters.WorkArea;
        }

        /// <summary>
        /// 取鼠标当前所在显示器的工作区（DIP 单位）。全局呼出时用这个定位，
        /// 保证鼠标在副屏时搜索框出现在副屏而不是主屏；查询失败时退回主屏工作区。
        /// </summary>
        public static Rect GetWorkAreaAtCursor(Window window)
        {
            try
            {
                if (GetCursorPos(out POINT cursor))
                {
                    IntPtr monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
                    if (monitor != IntPtr.Zero && TryGetWorkArea(monitor, window, out Rect area))
                    {
                        return area;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] WindowHelper 获取鼠标所在显示器工作区失败，回退主屏: {ex.Message}");
            }

            return SystemParameters.WorkArea;
        }

        /// <summary>
        /// 对话框的鼠标屏幕居中（ConfirmDialog / DeleteConfirm / TipWindow 共用）：
        /// 先按鼠标所在显示器限制 MaxHeight，再在 Loaded 后按实际尺寸居中到该显示器
        /// （SizeToContent 窗口必须等 Loaded 才拿得到实际尺寸）。
        /// 不再跟随宿主窗口：弹窗从主界面打开时鼠标可能已移到另一块屏幕，
        /// 用户要的是「鼠标在哪块屏，弹窗就落在那块屏中间」。
        /// </summary>
        /// <param name="window">待定位的对话框。</param>
        /// <param name="minMaxHeight">MaxHeight 下限，保证极矮屏幕上内容仍可滚动展示。</param>
        /// <param name="margin">距工作区边缘的预留量。</param>
        public static void CenterInWorkArea(Window window, double minMaxHeight, double margin = 40)
        {
            Rect area = GetWorkAreaAtCursor(window);
            if (!area.IsEmpty && area.Height > 0)
            {
                window.MaxHeight = Math.Max(minMaxHeight, area.Height - margin);
            }

            CenterAtLoaded(window);
        }

        /// <summary>
        /// 固定尺寸窗口（AddShortcut / WelcomeWizard）用同一口径定位，但不改动 MaxHeight。
        /// </summary>
        public static void CenterFixedWindowAtCursor(Window window)
        {
            CenterAtLoaded(window);
        }

        // 定位放在 Loaded：窗口此时才有真实尺寸；鼠标屏幕在 Loaded 时重新取一次，
        // 避免「按键时鼠标在 A 屏、弹窗真正显示时已移到 B 屏」却仍落在 A 屏。
        private static void CenterAtLoaded(Window window)
        {
            window.Loaded += (_, _) =>
            {
                Rect area = GetWorkAreaAtCursor(window);
                if (area.IsEmpty || area.Width <= 0 || area.Height <= 0) return;

                window.Left = Math.Max(area.Left, area.Left + (area.Width - window.ActualWidth) / 2);
                window.Top = Math.Max(area.Top, area.Top + (area.Height - window.ActualHeight) / 2);
            };
        }

        /// <summary>
        /// 窗口刚打开瞬间的键盘抑制（TipWindow / DeleteConfirmWindow 原先各一份相同实现）：
        /// 用户按住回车执行条目时，系统会持续投递重复 KeyDown，这些消息若落在刚弹出的
        /// 对话框按钮上会把按钮"按掉"（甚至误删）。suppressMs 毫秒内的 Enter/Space 一律忽略。
        /// </summary>
        public static void SuppressInitialKeys(Window window, int suppressMs = 250)
        {
            DateTime openedAt = DateTime.UtcNow;
            window.PreviewKeyDown += (_, e) =>
            {
                if ((DateTime.UtcNow - openedAt).TotalMilliseconds < suppressMs &&
                    (e.Key == System.Windows.Input.Key.Enter || e.Key == System.Windows.Input.Key.Space))
                {
                    e.Handled = true;
                }
            };
        }

        private static bool TryGetWorkArea(IntPtr monitor, Window window, out Rect area)
        {
            area = Rect.Empty;
            var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(monitor, ref info)) return false;

            // GetMonitorInfo 返回物理像素，WPF 的 Window.Left/Top/Width/Height 是 DIP，
            // 需按显示器自身 DPI 换算；跨屏不同缩放时不能用窗口旧的 DPI。
            double scaleX = 1.0;
            double scaleY = 1.0;
            bool gotDpi = false;
            try
            {
                int hr = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY);
                if (hr == 0 && dpiX > 0 && dpiY > 0)
                {
                    scaleX = dpiX / 96.0;
                    scaleY = dpiY / 96.0;
                    gotDpi = true;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] WindowHelper GetDpiForMonitor 失败，回退窗口 DPI: {ex.Message}");
            }

            if (!gotDpi)
            {
                try
                {
                    DpiScale dpi = VisualTreeHelper.GetDpi(window);
                    scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                    scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                }
                catch
                {
                    scaleX = 1.0;
                    scaleY = 1.0;
                }
            }

            area = new Rect(
                info.rcWork.Left / scaleX,
                info.rcWork.Top / scaleY,
                (info.rcWork.Right - info.rcWork.Left) / scaleX,
                (info.rcWork.Bottom - info.rcWork.Top) / scaleY);
            return true;
        }
    }
}
