using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using ALTRun.Services;
using ALTRun.Views;

namespace ALTRun
{
    public partial class App : System.Windows.Application
    {
        private const string MutexName = "Local\\ALTRun_V2_SingleInstance_Mutex";
        private const string WakeupEventName = "Local\\ALTRun_V2_Wakeup_Event";

        // "发送到 ALTRun"传进来的文件路径（冷启动时使用；单实例时改走 FileSendMailbox）
        private static string[] _startupAddFiles = Array.Empty<string>();

        private static Mutex? _mutex;
        private static bool _ownsMutex = false;
        private static EventWaitHandle? _wakeEvent;
        private static RegisteredWaitHandle? _registeredWait;

        // 崩溃提示窗正在显示：模态窗会跑嵌套消息循环，期间若再次抛异常，
        // 只记录日志不再叠一层弹窗（否则可能无限套娃）。
        private static bool _crashDialogShowing;

        public static ConfigManager Config { get; } = new();

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            // 渲染模式交由 WPF 默认（硬件加速）：保留 ClearType 字体与流畅动画。
            // 不再强制 SoftwareOnly——强制软件渲染会让字体失去 ClearType、动画掉帧，
            // 与主题切换的淡入淡出效果冲突，且实测"极速呼出"并无收益。

            AppLog.Write($"===== ALTRun 启动 v{typeof(App).Assembly.GetName().Version} ({(e.Args?.Length > 0 ? string.Join(" ", e.Args) : "无参数")}) =====");

            // 非 UI 线程的未处理异常（如后台任务）同样落盘，便于事后排查
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
                AppLog.Write("AppDomain 未处理异常", args.ExceptionObject as Exception);

            DispatcherUnhandledException += (s, args) =>
            {
                // 针对 DirectWrite 字体度量或文件丢失偶发异常做静默容错保护
                if (args.Exception != null &&
                    (args.Exception.Message.Contains("Unable to find the specified file") ||
                     args.Exception.StackTrace?.Contains("GetDesignGlyphMetrics") == true ||
                     args.Exception.StackTrace?.Contains("GlyphTypeface") == true))
                {
                    AppLog.Write("已忽略字体度量异常", args.Exception);
                    args.Handled = true;
                    return;
                }

                AppLog.Write("UI 线程未处理异常", args.Exception);
                args.Handled = true;

                // 崩溃提示也走主题确认窗，避免深色主题下闪出一块系统白底框。
                // 此时已处于异常路径，自绘窗可能因环境损坏而创建失败：
                // 创建失败退回系统 MessageBox——用户正在崩溃，提示绝不能静默丢失。
                string crashMessage = string.Format(AppStrings.CrashMessageFormat,
                    args.Exception?.Message, args.Exception?.StackTrace);

                if (_crashDialogShowing)
                {
                    AppLog.Warn("[ALTRun] 崩溃提示窗已在显示，本次异常仅记录");
                    return;
                }

                try
                {
                    _crashDialogShowing = true;
                    var crashOwner = Current?.MainWindow is Window win && win.IsVisible ? win : null;
                    ConfirmDialogWindow.Confirm(crashOwner, AppStrings.TipTitle, crashMessage,
                        AppStrings.OkButton, string.Empty, focusSecondary: false, warning: true);
                }
                catch (Exception dialogEx)
                {
                    AppLog.Warn($"[ALTRun] 崩溃提示改用主题弹窗失败，退回系统提示: {dialogEx.Message}");
                    try
                    {
                        System.Windows.MessageBox.Show(crashMessage, AppStrings.TipTitle,
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    catch (Exception fallbackEx)
                    {
                        // 连系统弹窗都起不来（会话已注销/桌面退出），只剩日志
                        AppLog.Write("[ALTRun] 崩溃提示窗完全失败", fallbackEx);
                    }
                }
                finally
                {
                    _crashDialogShowing = false;
                }
            };

            // 检测是否为开机静默启动参数 (--silent 或 --autorun)，并分离"发送到"传进来的文件路径
            bool isSilentStartup = false;
            var addFiles = new List<string>();
            if (e.Args != null && e.Args.Length > 0)
            {
                foreach (var arg in e.Args)
                {
                    if (string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "--autorun", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "-silent", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "/silent", StringComparison.OrdinalIgnoreCase))
                    {
                        isSilentStartup = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(arg) && (File.Exists(arg) || Directory.Exists(arg)))
                    {
                        // "发送到"既可能是文件也可能是文件夹：两者都作为目标交给添加对话框。
                        // 此前只认 File.Exists，文件夹被静默丢弃，右键文件夹发送到只会呼出主窗口。
                        addFiles.Add(arg);
                    }
                }
            }
            _startupAddFiles = addFiles.ToArray();

            // 单实例检测与重复运行唤醒支持
            _mutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                // 仅当用户手动显式再次运行程序（非开机静默自启动模式）时，才触发命名事件唤醒现有实例的主搜索框
                if (!isSilentStartup)
                {
                    try
                    {
                        // "发送到 ALTRun"的文件路径先落到信箱，再唤醒主实例去取
                        if (_startupAddFiles.Length > 0)
                        {
                            FileSendMailbox.Append(_startupAddFiles);
                        }
                        if (EventWaitHandle.TryOpenExisting(WakeupEventName, out var existingEvent))
                        {
                            // 把「设置前台窗口」的权限让渡给正在运行的实例：它是随后弹窗的一方，
                            // 却没有这个权限。不让渡的话，"发送到"的添加对话框只画在最上层、
                            // 键盘焦点仍留在资源管理器里，用户打字会打空。
                            // 让渡失败只在"本进程自己也不是前台"时发生（如被脚本拉起），
                            // 此时主实例会退回注入空按键那一级，行为与旧版一致。
                            bool granted = SystemController.AllowAnyProcessSetForeground();
                            AppLog.Write($"[SendTo] 前台权限让渡: {(granted ? "成功" : "失败（主实例将走兜底）")}");

                            existingEvent.Set();
                            existingEvent.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"[ALTRun] 重复运行唤醒处理失败，本次唤醒被忽略: {ex.Message}");
                    }
                }

                // 当前实例并未拥有互斥体所有权，绝不调用 ReleaseMutex，直接释放句柄并退出
                _mutex.Dispose();
                _mutex = null;
                AppLog.Write("检测到已有实例，本次启动已退出并唤醒现有实例");
                Shutdown();
                return;
            }

            _ownsMutex = true;

            // 监听重复运行唤醒事件
            try
            {
                _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeupEventName);
                _registeredWait = ThreadPool.RegisterWaitForSingleObject(_wakeEvent, (state, timedOut) =>
                {
                    if (!timedOut)
                    {
                        Current?.Dispatcher?.InvokeAsync(() =>
                        {
                            if (Current.MainWindow is not MainWindow mainWin) return;

                            // 先取信箱：带文件说明是"发送到 ALTRun"，此时要的是添加快捷方式的
                            // 对话框，不是搜索框。
                            var files = FileSendMailbox.TakeAll();

                            if (files.Count > 0)
                            {
                                // 原实现先 ShowAndActivate() 再添加，于是主界面会「弹出→
                                // （添加对话框抢到焦点后按 HideWhenLostFocus 自动隐藏）→消失」，
                                // 用户看到的是一次无意义的闪屏。这里直接开对话框，主界面全程不显示。
                                MemoryTrimmer.CancelTrim();
                                mainWin.AddFilesAsShortcuts(files, confirmReplace: true);
                                return;
                            }

                            mainWin.ShowAndActivate();
                        });
                    }
                }, null, -1, false);
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] 唤醒事件注册失败（多次启动互相唤醒将不可用）: {ex.Message}");
            }

            // 加载配置
            Config.Load();

            // 配置损坏时已自动备份原文件，稍后（主窗口就绪后）明确告知用户备份位置：
            // 避免"我的快捷方式莫名全没了"的误解，也给出恢复路径。
            // 开机静默启动时不打扰用户（备份文件就在程序目录，随时可取）。
            bool hasCorruptNotice = Config.CorruptConfigBackupPath != null && !isSilentStartup;

            // 启动主搜索窗（静默常驻右下角托盘，不弹窗打扰用户，极速待命）
            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.InitializeBackgroundTray();

            // 损坏告知改走主题确认窗：主窗口此时已就绪，可作 Owner；
            // 原来这里是系统 MessageBox（白底），与托盘/管理中心弹窗视觉不一致
            if (hasCorruptNotice)
            {
                try
                {
                    ConfirmDialogWindow.Confirm(mainWindow, AppStrings.ConfigCorruptTitle,
                        string.Format(AppStrings.ConfigCorruptMessageFormat, Config.CorruptConfigBackupPath),
                        AppStrings.OkButton, string.Empty, focusSecondary: false);
                }
                catch (Exception ex)
                {
                    AppLog.Write($"[ALTRun] App.xaml.cs:119 提示配置备份失败: {ex.Message}");
                }
            }

            // 首次运行向导（如果是全新运行无配置，引导用户扫描已安装软件；但若为开机静默启动，绝不弹窗打扰用户）
            if (Config.IsFirstRun && !isSilentStartup)
            {
                var wizard = new WelcomeWizardWindow();
                wizard.ShowDialog();
            }

            // 启动预热：把 WPF 首次渲染管线的一次性开销（冷态实测 464~479ms）提前在后台付掉，
            // 让「重启后第一次按热键」也是热态速度（Show 576ms → 2.4ms）。
            // 放在 ApplicationIdle：开机自启时系统正被一堆启动项抢资源，空闲优先级会自动排队等风头过去，
            // 既不拖慢开机观感，又能在用户真正按热键之前完成。
            // 首次运行需等向导关闭后再预热，避免和向导抢 CPU 让首屏发卡。
            mainWindow.Dispatcher.BeginInvoke(
                new Action(mainWindow.Prewarm),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // 冷启动时"发送到 ALTRun"带来的文件：等主窗口 Loaded 后再添加，
            // 避免窗口句柄未就绪时弹确认框出问题。
            if (_startupAddFiles.Length > 0 && !isSilentStartup)
            {
                var startupFiles = _startupAddFiles;
                mainWindow.Dispatcher.BeginInvoke(new Action(() =>
                {
                    mainWindow.AddFilesAsShortcuts(startupFiles, confirmReplace: true);
                }), System.Windows.Threading.DispatcherPriority.Normal);
            }

            // 后台静默检测 GitHub Releases 更新（延迟 10 秒启动，完全不影响开机极速响应）
            CheckUpdateInBackground();
        }

        private static void CheckUpdateInBackground()
        {
            // 每月 1 号检查一次更新，避免每次启动都请求 GitHub API（原为每次启动都检查）。
            // 用配置里的 LastUpdateCheckMonth（yyyy-MM）记录已检查月份，同一天多次启动不会重复请求；
            // 若 1 号当天未开机，则本月跳过、次月 1 号再检查。
            var now = DateTime.Now;
            if (now.Day != 1) return;

            string thisMonth = now.ToString("yyyy-MM");
            if (string.Equals(Config.Settings.LastUpdateCheckMonth, thisMonth, StringComparison.Ordinal)) return;

            Task.Run(async () =>
            {
                await Task.Delay(10000);
                try
                {
                    var info = await UpdateCheckerService.CheckForUpdatesAsync();
                    if (info.HasUpdate)
                    {
                        Current?.Dispatcher?.Invoke(() =>
                        {
                            // 与管理中心/托盘"检查更新"同一套主题确认窗：
                            // 原来这里是系统 MessageBox，同一功能三个入口出现两种视觉。
                            // 右"否"默认聚焦：空格/回车/Esc 都能取消，避免误开链接。
                            var owner = Current.MainWindow;
                            if (owner == null) return;

                            string msg = string.Format(AppStrings.UpdateNewVersionBodyFormat, info.CurrentVersion, info.LatestVersion);
                            bool open = ConfirmDialogWindow.Confirm(owner, AppStrings.UpdateTitleSoftware,
                                msg, AppStrings.YesButton, AppStrings.NoButton,
                                focusSecondary: true, swapButtonColors: true);
                            if (open)
                            {
                                UpdateCheckerService.OpenUrl(info.ReleaseUrl);
                            }
                        });
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[ALTRun] 更新提示弹窗构建失败，已跳过本次提示: {ex.Message}");
                }
                finally
                {
                    // 无论是否有更新、网络是否可用，都标记本月已检查，避免 1 号当天反复启动反复请求。
                    // 用 MarkDirty 延迟合并写盘，不阻塞后台线程。
                    Current?.Dispatcher?.Invoke(() =>
                    {
                        Config.Settings.LastUpdateCheckMonth = thisMonth;
                        Config.MarkDirty();
                    });
                }
            });
        }

        /// <summary>
        /// 打开"扫描已装软件"窗口（单例）：已打开则置前并重扫一次（保证"已存在"状态与
        /// 最新配置一致），否则新建。原托盘入口每次 new 一个无 Owner 的窗口，
        /// 可重复打开多个，且导入完成后已打开的管理中心列表不会刷新。
        /// </summary>
        public static void OpenScanAppsWindow()
        {
            foreach (Window win in Current.Windows)
            {
                if (win is ScanAppsWindow scanWin)
                {
                    scanWin.ReactivateAndRescan();
                    return;
                }
            }

            var newScanWin = new ScanAppsWindow
            {
                Owner = Current.MainWindow
            };
            newScanWin.Show();
        }

        public static void OpenManageWindow(Models.ShortCutItem? itemToEdit = null, bool addNew = false)
        {
            foreach (Window win in Current.Windows)
            {
                if (win is ManageWindow manageWin)
                {
                    if (addNew)
                    {
                        manageWin.BtnAdd_Click_External();
                    }
                    else if (itemToEdit != null)
                    {
                        manageWin.SelectAndFocusItem(itemToEdit);
                    }
                    manageWin.Activate();
                    return;
                }
            }

            var newManageWin = new ManageWindow(itemToEdit, addNew);
            newManageWin.Show();
        }

        private void Application_Exit(object sender, ExitEventArgs e)
        {
            // 兜底释放托盘图标与全局热键：Shutdown 强关窗口时不一定走 OnClosed，
            // 不释放会残留"僵尸"托盘图标（鼠标划过才消失）。
            try
            {
                (this.MainWindow as MainWindow)?.ReleaseSystemResources();
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] App.xaml.cs:208 释放系统资源失败: {ex.Message}");
            }

            // 确保延迟保存的频次改动在退出前落盘
            Config.FlushPendingSave();

            try
            {
                _registeredWait?.Unregister(null);
                _wakeEvent?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] App.xaml.cs:206 静默异常: {ex.Message}");
            }

            if (_ownsMutex && _mutex != null)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"[ALTRun] App.xaml.cs:214 静默异常: {ex.Message}");
                }
                _mutex.Dispose();
                _mutex = null;
            }

            AppLog.Write("===== ALTRun 退出 =====");
        }
    }
}
