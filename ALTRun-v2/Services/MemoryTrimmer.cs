using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace ALTRun.Services
{
    /// <summary>
    /// 隐藏态工作集裁剪（一次性触发，非常驻轮询）。
    /// <para>
    /// 背景：托盘常驻程序的真实内存大头是「已驻留但暂时用不到的页」——WPF 视觉树、字体缓存、
    /// 运行时 JIT 代码等。主窗口隐藏后这些页没有用处，可以在长时间闲置后交还系统。
    /// </para>
    /// <para>
    /// 与原实现的区别（原实现每 10 秒轮询、每 5 分钟复裁一次）：
    /// ① 改为 Hide 时挂一个「N 分钟后触发一次」的 <see cref="Timer"/>，触发后自停，
    ///    不再有常驻定时器每 10 秒唤醒 UI 线程（原先一天约 8640 次，会阻止 CPU 进入深度待机）；
    /// ② 裁剪只是把物理页转入待命列表，private commit 并不会真的下降，
    ///    反复裁剪只会让下次呼出时集中缺页（磁盘 IO + 首帧卡顿），因此只做一次；
    /// ③ 裁剪前先让托管堆真正收缩，否则只是把「迟早还要用到的垃圾页」换出去，意义有限。
    /// </para>
    /// </summary>
    internal static class MemoryTrimmer
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        /// <summary>传 -1 表示「交给系统决定」，即标准的工作集裁剪语义。</summary>
        private static readonly IntPtr TrimToSystemChoice = new IntPtr(-1);

        /// <summary>隐藏满这么久才裁一次：避免「呼出又立刻隐藏」被反复裁剪。</summary>
        private const int TrimDelayMinutes = 5;

        private static Timer? _trimTimer;
        private static Window? _owner;

        /// <summary>
        /// 托盘右键菜单是 Popup，不在 Application.Windows 中。打开期间必须把它计入"有界面在交互"，
        /// 否则裁剪会把菜单后续操作需要的页换出去，出现缺页卡顿。
        /// </summary>
        public static bool IsTrayMenuOpen { get; set; }

        /// <summary>挂上主窗口。重复调用无副作用；此处刻意不启动任何定时器。</summary>
        public static void Start(Window owner)
        {
            _owner = owner;
        }

        /// <summary>退出时停掉未触发的裁剪并清空状态。</summary>
        public static void Stop()
        {
            CancelTrim();
            _owner = null;
            IsTrayMenuOpen = false;
        }

        /// <summary>
        /// 窗口完全隐藏后调用：重置一个 N 分钟后触发一次的裁剪。
        /// 重复调用以最后一次为准（例如快速反复呼出/隐藏）。
        /// </summary>
        public static void ScheduleTrim()
        {
            if (_owner == null) return;

            CancelTrim();

            // 一次性定时器：触发后不再排下一次，也不需要任何轮询
            _trimTimer = new Timer(OnTrimTimer, null,
                TimeSpan.FromMinutes(TrimDelayMinutes), Timeout.InfiniteTimeSpan);
        }

        /// <summary>界面重新出现时调用：撤销挂起的裁剪。</summary>
        public static void CancelTrim()
        {
            var timer = _trimTimer;
            _trimTimer = null;
            if (timer == null) return;

            try
            {
                timer.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MemoryTrimmer 取消裁剪计时器失败: {ex.Message}");
            }
        }

        private static void OnTrimTimer(object? state)
        {
            CancelTrim();

            // 触发时刻可能正好在呼出过程中：再确认一次确实没有可见窗口
            if (IsAnyWindowVisible()) return;

            Trim();
        }

        /// <summary>在 UI 线程上判定是否还有可见窗口（含托盘菜单）。判定失败时保守返回 true，宁可不裁。</summary>
        private static bool IsAnyWindowVisible()
        {
            var app = System.Windows.Application.Current;
            if (app == null) return true;

            bool visible = false;
            try
            {
                app.Dispatcher.Invoke(() =>
                {
                    if (IsTrayMenuOpen)
                    {
                        visible = true;
                        return;
                    }

                    foreach (Window window in app.Windows)
                    {
                        if (window.IsVisible)
                        {
                            visible = true;
                            return;
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MemoryTrimmer 可见性判定失败，跳过本次裁剪: {ex.Message}");
                return true;
            }

            return visible;
        }

        private static void Trim()
        {
            // 裁剪前做一次轻量 GC：把明显已成垃圾的对象放掉，避免它们被换出又立刻换回。
            // 实测说明（框架依赖版，隐藏满 5 分钟裁一次）：
            //   GC.Collect(Optimized, 非阻塞)      -> 裁剪后工作集 17.5 MB
            //   GC.Collect(Forced, 阻塞+压缩)      -> 裁剪后工作集 17.4 MB
            // 两者无差别，说明残留下来的不是托管垃圾，而是线程栈、渲染线程等"仍被触碰"的页，
            // 只有像旧实现那样每 10 秒反复裁才压得到 1 MB——而那正是呼出掉帧的代价。
            // 因此这里保留廉价的非阻塞调用，不为了一个压不下去的数字去阻塞 UI 线程。
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MemoryTrimmer 托管堆收缩失败: {ex.Message}");
            }

            long before = ReadWorkingSet();
            try
            {
                if (!SetProcessWorkingSetSize(GetCurrentProcess(), TrimToSystemChoice, TrimToSystemChoice))
                {
                    AppLog.Write($"MemoryTrimmer 工作集裁剪失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("MemoryTrimmer 工作集裁剪异常", ex);
                return;
            }

            long after = ReadWorkingSet();
            AppLog.Write($"MemoryTrimmer 隐藏态裁剪：工作集 {before / 1024:N0} KB → {after / 1024:N0} KB");
        }

        private static long ReadWorkingSet()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                return process.WorkingSet64;
            }
            catch (Exception ex)
            {
                AppLog.Write("MemoryTrimmer 读取工作集失败", ex);
                return 0;
            }
        }
    }
}
