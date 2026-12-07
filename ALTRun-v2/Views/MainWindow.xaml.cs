using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ALTRun.Models;
using ALTRun.Services;
using ContextMenu = System.Windows.Controls.ContextMenu;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using Color = System.Windows.Media.Color;

namespace ALTRun.Views
{
    public partial class MainWindow : Window
    {
        private GlobalHotKey? _globalHotKey;
        private TrayIconService? _trayIconService;
        private SearchResult _currentResult = new();

        /// <summary>
        /// 候选列表的显示集合：一次性绑定到 ListBox，之后只做原地属性更新。
        /// 原实现每次搜索都整体替换 ItemsSource，WPF 会销毁并重建 10 行数据模板容器
        /// （每行约 10~13 个元素，合计 100+ 个），这才是打字掉帧的主因，而非搜索算法本身。
        /// </summary>
        private readonly ObservableCollection<ShortCutItem> _displayItems = new();

        /// <summary>结果列表的 ScrollViewer，模板应用后取一次缓存，避免每次搜索都遍历视觉树。</summary>
        private ScrollViewer? _resultScrollViewer;

        /// <summary>主容器的缩放变换（呼出动画用），首次使用时从 XAML 的 RenderTransform 取回。</summary>
        private ScaleTransform? _containerScale;

        /// <summary>启动预热是否已经做过/已排过（幂等，避免重复付 0.6 秒）。</summary>
        private bool _isPrewarmed;

        // 候选列表的“逻辑选中索引”。ListBox.SelectedIndex 会在窗口 Hide/Show、ItemsSource
        // 重建或布局刷新时被 WPF 重置为 -1（尤其“运行一次后再次呼出”这条路径），
        // 因此滚轮/上下键统一以本字段为唯一真相源，避免被视觉选中态干扰。
        private int _selectedResultIndex = -1;

        // 搜索防抖：连续输入合并为一次搜索，避免每个字符都全量遍历并重建列表。
        // 原值 30ms 短于人类按键间隔（约 100~250ms），定时器总在两次按键之间自行触发，
        // 等于「每次按键都完整搜一遍」，防抖形同虚设；提到 100ms 后打字期间搜索次数约降为 1/3。
        private readonly System.Windows.Threading.DispatcherTimer _searchDebounceTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };

        private bool _isSystemIntegrationInitialized = false;

        // 文件未找到提示窗：非模态、位于主界面上层，且打开期间不触发“失焦隐藏”
        private Window? _missingFileTip;
        private bool _suppressHideOnDeactivate;

        // 隐藏窗口时会清空搜索框，这属于内部清场而不是用户输入，不应再触发一次搜索
        private bool _suspendSearch;

        public MainWindow()
        {
            InitializeComponent();
            _searchDebounceTimer.Tick += (_, _) => PerformSearch();

            // 显示集合只绑定一次；搜索结果通过原地更新复用它（见 SyncDisplayItems）
            ResultListBox.ItemsSource = _displayItems;

            ApplySavedWindowSize();
            ApplyTheme(ThemeManager.GetTheme(App.Config.Settings.Theme, App.Config.Settings.DarkMode));
            SourceInitialized += (s, e) => InitializeSystemIntegration();
            Activated += (s, e) =>
            {
                // 提示窗打开时，即使主界面被再次激活，也把提示窗保持在最上层
                if (_missingFileTip != null && _missingFileTip.IsLoaded)
                {
                    _missingFileTip.Activate();
                }
            };
            Loaded += MainWindow_Loaded;
            Closing += (s, e) =>
            {
                // 尺寸保存统一由 HideWindow 负责（它内部已调用），这里不再重复写盘
                e.Cancel = true;
                HideWindow();
            };

            // 托盘常驻：不再轮询，改为「隐藏后启动一次性延迟裁剪」（见 HideWindow）
            MemoryTrimmer.Start(this);
        }

        private void ApplySavedWindowSize()
        {
            if (App.Config.Settings.WindowWidth >= 480)
            {
                Width = App.Config.Settings.WindowWidth;
            }
            if (App.Config.Settings.WindowHeight >= 260)
            {
                Height = App.Config.Settings.WindowHeight;
            }
        }

        private void SaveWindowSize()
        {
            if (WindowState == WindowState.Normal && Width >= 480 && Height >= 260)
            {
                if (Math.Abs(App.Config.Settings.WindowWidth - Width) > 1 ||
                    Math.Abs(App.Config.Settings.WindowHeight - Height) > 1)
                {
                    App.Config.Settings.WindowWidth = Math.Round(Width);
                    App.Config.Settings.WindowHeight = Math.Round(Height);
                    App.Config.Save();
                }
            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            InitializeSystemIntegration();

            // 列表模板此时已应用，ScrollViewer 稳定存在，取一次即可（原先每次搜索都遍历视觉树）
            _resultScrollViewer ??= FindVisualChild<ScrollViewer>(ResultListBox);

            PerformSearch();
        }

        public void ForceForeground()
        {
            try
            {
                IntPtr hWnd = new WindowInteropHelper(this).Handle;
                if (hWnd == IntPtr.Zero) return;

                // 抢前台的「一次成功 + 失败兜底注入空按键」逻辑收编到 SystemController，
                // 与"发送到 ALTRun"添加对话框共用同一份实现（那里主界面从未显示，
                // 本进程没有前台权限，必须走同样的兜底路径）。
                SystemController.ForceForeground(hWnd);
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MainWindow.xaml.cs:250 静默异常: {ex.Message}");
            }
        }

        public void ShowAndActivate()
        {
            Dispatcher.Invoke(() =>
            {
                // 界面重新出现：撤销挂起的隐藏态裁剪（否则裁剪会落在正在交互的窗口上）
                MemoryTrimmer.CancelTrim();

                var helper = new WindowInteropHelper(this);
                IntPtr currentFg = SystemController.GetForegroundWindow();
                if (currentFg != IntPtr.Zero && currentFg != helper.Handle)
                {
                    SystemController.LastForegroundWindow = currentFg;
                }

                // 呼出位置：先按鼠标当前坐标判定显示器（含 DPI 换算），再在该显示器工作区内居中，
                // 与所有弹窗口径统一。此前垂直方向固定在 22% 高度处，现在改为正中间。
                Rect workArea = WindowHelper.GetWorkAreaAtCursor(this);
                double targetLeft = workArea.Left + (workArea.Width - Width) / 2;
                double targetTop = workArea.Top + (workArea.Height - Height) / 2;
                Left = Math.Max(workArea.Left + 10, Math.Min(targetLeft, workArea.Left + workArea.Width - Width - 10));
                Top = Math.Max(workArea.Top + 10, Math.Min(targetTop, workArea.Top + workArea.Height - Height - 10));

                // 必须先 Show 再搜索：窗口处于 Hidden 时 ListBox 尚未进入可视树，
                // 此时设置的 ItemsSource / SelectedIndex=0 会在 Show 后被布局重置为 -1。
                // 结果就是“成功运行一次后再次呼出，未输入字符时滚轮始终停在第 1 项”。
                Show();
                WindowState = WindowState.Normal;

                PerformSearch(); // 内部已调用 ResetListScrollToTop()，无需重复复位

                Activate();
                ForceForeground();
                PlayShowAnimation();
                SearchBox.Focus();
                SearchBox.SelectAll();
            });
        }

        /// <summary>呼出入口动画：110ms 内从 0.97 轻微放大到 1.0。
        /// 只动 ScaleTransform（纯合成层），不触发布局与重绘，几乎零 CPU 开销。
        /// <para>
        /// 刻意「不做透明度淡入」：本窗口是普通非分层窗口（AllowsTransparency=false），
        /// 半透明内容会被 DWM 与黑色底预乘，呼出瞬间会看到一帧发暗；
        /// 若为此开启分层窗口又会丢掉 DWM 圆角与 ClearType，得不偿失。
        /// </para>
        /// <para>
        /// 也刻意不用 DropShadowEffect 做动画——Effect 会退化为软件渲染，直接吃掉帧率。
        /// FillBehavior.Stop 让动画结束后回落到基值 1，即使系统禁用了动画也不会留下缩放异常的窗口。
        /// </para>
        /// </summary>
        private void PlayShowAnimation()
        {
            var scale = GetContainerScale();

            var duration = TimeSpan.FromMilliseconds(110);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            // 基值先设为终态：动画用 FillBehavior.Stop，结束后会回落到基值
            scale.ScaleX = 1;
            scale.ScaleY = 1;

            var zoom = new DoubleAnimation(0.97, 1.0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        }

        /// <summary>取 MainContainer 的缩放变换（XAML 里已声明）；异常情况下兜底新建一个。</summary>
        private ScaleTransform GetContainerScale()
        {
            if (_containerScale != null) return _containerScale;

            if (MainContainer.RenderTransform is ScaleTransform existing)
            {
                _containerScale = existing;
            }
            else
            {
                _containerScale = new ScaleTransform(1, 1);
                MainContainer.RenderTransformOrigin = new Point(0.5, 0.5);
                MainContainer.RenderTransform = _containerScale;
            }

            return _containerScale!;
        }

        /// <summary>
        /// 启动预热：把 WPF「首次渲染管线」的一次性开销提前到开机后台付掉。
        /// <para>
        /// 冷态实测（隔离构建 + Stopwatch + CompositionTarget.Rendering 打点）：
        /// Show() 576~599ms、首帧上屏 638~666ms；热态 Show() 129ms、首帧 207ms。
        /// 差额 464~479ms 全部落在 Show() 内部：建渲染目标、视觉树首次 Measure/Arrange、
        /// 10 行 DataTemplate 实例化、DirectWrite 字形度量、wpfgfx_cor3 首次触达。
        /// 这段开销与搜索算法、托盘、热键都无关，只能靠"先空跑一次"消掉。
        /// </para>
        /// <para>
        /// 做法：以 ShowActivated=false 在屏幕外（-30000）Show 一次并把布局/渲染队列跑空，再 Hide。
        /// 预热后实测 Show() 576ms → 2.4ms、首帧 638ms → 0~124ms。
        /// 代价是启动多花约 0.6 秒，但发生在托盘常驻之后、用户还没按热键的空档，主观无感。
        /// </para>
        /// <para>
        /// 三点安全约束：
        /// ① ShowInTaskbar=False，屏幕外 Show 不会在任务栏闪一下；
        /// ② 直接调 Hide() 而不是 HideWindow()，否则会误触发清空输入、保存尺寸与挂起内存裁剪；
        /// ③ 窗口位置/激活状态/最大化状态全部原样恢复，不给后续 ShowAndActivate 留脏状态。
        /// </para>
        /// </summary>
        public void Prewarm()
        {
            if (_isPrewarmed) return;
            _isPrewarmed = true;

            // 预热排队期间用户已经按热键呼出过，说明管线已经热了，不必再来一次
            if (IsVisible) return;

            var sw = Stopwatch.StartNew();
            bool ok = false;

            bool oldShowActivated = ShowActivated;
            WindowState oldState = WindowState;
            double oldLeft = Left;
            double oldTop = Top;

            try
            {
                ShowActivated = false;
                WindowState = WindowState.Normal;
                Left = -30000;
                Top = -30000;

                Show();
                UpdateLayout();

                // ApplicationIdle 优先级低于 Render：确保渲染队列被真正跑空、首帧确实合成过一次，
                // 否则 DWM 合成层和字形缓存仍是冷的，等于白预热
                Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                ok = true;
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MainWindow.Prewarm 预热失败（不影响正常使用）: {ex.Message}");
            }
            finally
            {
                // 复位本身也必须容错：Prewarm 是 fire-and-forget 调用的，
                // finally 里抛异常会变成 UI 线程未处理异常，弹出崩溃提示框。
                try
                {
                    Hide();

                    // 首次显示前 Left/Top 是 NaN（自动定位），此时不还原，
                    // 保持屏幕外坐标即可——ShowAndActivate 每次都会重算位置。
                    if (!double.IsNaN(oldLeft)) Left = oldLeft;
                    if (!double.IsNaN(oldTop)) Top = oldTop;

                    WindowState = oldState;
                    ShowActivated = oldShowActivated;

                    // 预热会走一遍 PerformSearch，列表滚到第 1 项；复位以免首次真实呼出时选中态错位
                    ResetListScrollToTop();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"[ALTRun] MainWindow.Prewarm 状态复位失败: {ex.Message}");
                }

                // 留一条可对照的日志：重启后想知道「第一次呼出为什么快了/还慢」，看这行即可
                AppLog.Write($"[ALTRun] 启动预热{(ok ? "完成" : "未完成")}，耗时 {sw.ElapsedMilliseconds} ms（此后的首次呼出应接近热态）");
            }
        }

        public void HideWindow()
        {
            SaveWindowSize();

            // 提示窗以主窗口为 Owner：主窗口 Hide 时它会被连带隐藏，但不会触发 Closed，
            // 于是 _missingFileTip 与 _suppressHideOnDeactivate 永远不复位——此后主界面再也不会失焦自动隐藏。
            // 这里先显式关闭（Closed 处理器会复位状态），再兜底强制复位，保证状态一定干净。
            if (_missingFileTip != null)
            {
                try
                {
                    _missingFileTip.Close();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"[ALTRun] MainWindow.HideWindow 关闭提示窗失败: {ex.Message}");
                }
            }
            _missingFileTip = null;
            _suppressHideOnDeactivate = false;

            _searchDebounceTimer.Stop();

            // 清空输入会触发 SearchBox_TextChanged；用 _suspendSearch 抑制其重启防抖定时器，
            // 否则隐藏之后还会再跑一次毫无意义的搜索。
            _suspendSearch = true;
            try
            {
                SearchBox.Text = string.Empty;
            }
            finally
            {
                _suspendSearch = false;
            }

            ResetListScrollToTop();
            Hide();

            // 完全隐藏后才安排一次延迟裁剪；原先的 10 秒轮询定时器已取消
            MemoryTrimmer.ScheduleTrim();
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            // 提示窗打开期间，主界面失去焦点属于预期行为，不能触发自动隐藏
            if (_suppressHideOnDeactivate) return;

            if (App.Config.Settings.HideWhenLostFocus)
            {
                HideWindow();
            }
        }

        private void BtnManage_Click(object sender, RoutedEventArgs e)
        {
            App.OpenManageWindow();
        }

        /// <summary>
        /// 释放系统级资源（托盘图标、全局热键）。幂等实现：窗口关闭与进程退出两条路径都会调用，
        /// 避免某条路径没经过 OnClosed 时在任务栏留下"僵尸"托盘图标或占用热键。
        /// </summary>
        public void ReleaseSystemResources()
        {
            try
            {
                _trayIconService?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MainWindow 释放托盘图标失败: {ex.Message}");
            }
            finally
            {
                _trayIconService = null;
            }

            try
            {
                _globalHotKey?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MainWindow 释放全局热键失败: {ex.Message}");
            }
            finally
            {
                _globalHotKey = null;
            }

            // 停掉隐藏态工作集裁剪的轮询，避免退出过程中还有定时器回调
            MemoryTrimmer.Stop();
        }

        protected override void OnClosed(EventArgs e)
        {
            SaveWindowSize();
            ReleaseSystemResources();
            base.OnClosed(e);
        }

    }
}
