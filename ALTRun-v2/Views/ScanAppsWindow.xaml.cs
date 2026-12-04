using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ALTRun.Models;
using ALTRun.Services;

namespace ALTRun.Views
{
    public partial class ScanAppsWindow : Window
    {
        private List<ScannedAppItem> _allScannedItems = new();
        private ICollectionView? _collectionView;

        // 筛选防抖：与 ManageWindow 的 120ms 口径保持一致。
        // 原实现在 TextChanged 里直接 Refresh()，每个字符都重建整个 DataGrid 的行容器；
        // 扫描结果动辄上百行，连打几个字符就能明显看到列表闪烁与输入迟滞。
        private readonly System.Windows.Threading.DispatcherTimer _filterDebounceTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };

        public int ImportedCount { get; private set; } = 0;

        public ScanAppsWindow()
        {
            InitializeComponent();
            WindowHelper.FitToWorkArea(this);
            ApplyCurrentThemeColors();
            _filterDebounceTimer.Tick += (s, e) =>
            {
                _filterDebounceTimer.Stop();
                _collectionView?.Refresh();
                UpdateStatusText();
            };
            // Esc 关闭窗口：与「取消」按钮走同一条路径（CloseWindow），
            // Owner 关系、OnClosed 里的计时器清理与点按钮完全一致。
            // 用冒泡阶段的 KeyDown 而非 PreviewKeyDown：让 DataGrid 单元格编辑、
            // 输入法候选框等子控件先消费 Esc 取消自身状态，它们没处理完时再关窗，
            // 避免"正在改单元格，按 Esc 直接把整个窗口关掉"。
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    CloseWindow();
                    e.Handled = true;
                }
            };

            Loaded += async (s, e) => await StartScanAsync();
        }

        private void ApplyCurrentThemeColors()
        {
            try
            {
                // 全部画刷（含 RowBg/HeaderBg/RowAltBg 等表格派生色）统一由
                // ThemeManager.ApplyTheme 计算，窗口不再维护私有覆盖层，
                // 保证与 ManageWindow 同一主题下表格颜色一致、热切换不残留。
                var theme = ThemeManager.GetTheme(App.Config.Settings.Theme, App.Config.Settings.DarkMode);
                ThemeManager.ApplyTheme(this, theme);
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] ScanAppsWindow.xaml.cs:47 静默异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 单例重新激活入口（托盘再次点击"扫描已装软件"时调用）：
        /// 置前并重扫一次，保证"已存在"状态与最新配置一致；正在扫描中则只置前。
        /// </summary>
        public void ReactivateAndRescan()
        {
            Activate();
            if (GridApps.Visibility == Visibility.Visible)
            {
                _ = StartScanAsync();
            }
        }

        private async Task StartScanAsync()
        {
            PnlLoading.Visibility = Visibility.Visible;
            GridApps.Visibility = Visibility.Collapsed;
            BtnImportSelected.IsEnabled = false;

            var existing = App.Config.Settings.ShortCuts.ToList();

            // 异步后台扫描，确保 UI 线程完全不卡顿
            _allScannedItems = await Task.Run(() => AppScannerService.ScanInstalledApps(existing));

            PnlLoading.Visibility = Visibility.Collapsed;
            GridApps.Visibility = Visibility.Visible;
            BtnImportSelected.IsEnabled = true;

            _collectionView = CollectionViewSource.GetDefaultView(_allScannedItems);
            _collectionView.Filter = FilterPredicate;
            GridApps.ItemsSource = _collectionView;

            UpdateStatusText();
        }

        private bool FilterPredicate(object obj)
        {
            if (obj is not ScannedAppItem item) return false;
            string filter = TxtFilter.Text.Trim();
            if (string.IsNullOrEmpty(filter)) return true;

            return item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                   item.ShortCut.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                   item.TargetPath.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 防抖：连续输入只在停顿后刷新一次（与 ManageWindow 一致）
            _filterDebounceTimer.Stop();
            _filterDebounceTimer.Start();
        }

        /// <summary>
        /// 只允许编辑新软件的软件名称：已存在的条目改名后仍不会导入，
        /// 改了反而让人误以为会覆盖原条目，因此直接禁止进入编辑态。
        /// 快捷词不是 DataGrid 编辑态（列模板里常驻 TextBox），由 XAML 的
        /// IsReadOnly 数据触发器拦截，两者必须成对，否则会出现"名称不可改但快捷词可改"。
        /// </summary>
        private void GridApps_BeginningEdit(object sender, DataGridBeginningEditEventArgs e)
        {
            if (e.Row.Item is ScannedAppItem item && item.IsAlreadyExists)
            {
                e.Cancel = true;
            }
        }

        private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _allScannedItems)
            {
                if (!item.IsAlreadyExists)
                {
                    item.IsSelected = true;
                }
            }
            _collectionView?.Refresh();
            UpdateStatusText();
        }

        private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _allScannedItems)
            {
                item.IsSelected = false;
            }
            _collectionView?.Refresh();
            UpdateStatusText();
        }

        private async void BtnRescan_Click(object sender, RoutedEventArgs e)
        {
            await StartScanAsync();
        }

        private void CheckBox_Click(object sender, RoutedEventArgs e)
        {
            UpdateStatusText();
        }

        private void UpdateStatusText()
        {
            int total = _allScannedItems.Count;
            int selected = _allScannedItems.Count(x => x.IsSelected);
            int newCount = _allScannedItems.Count(x => !x.IsAlreadyExists);

            TxtStatus.Text = string.Format(AppStrings.ScanStatusFormat, total, newCount, selected);
            BtnImportSelected.Content = string.Format(AppStrings.ImportSelectedButtonFormat, selected);
            BtnImportSelected.IsEnabled = selected > 0;
        }

        private void BtnImportSelected_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = _allScannedItems.Where(x => x.IsSelected).ToList();
            if (selectedItems.Count == 0)
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.TipTitle, AppStrings.PleaseSelectSoftware,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
                return;
            }

            int count = 0;
            try
            {
                // 导入逻辑统一收编到 ConfigManager.ImportScannedItems：
                // 去重口径与拖放导入一致（展开环境变量后比较完整路径），
                // 快捷词冲突自动加序号——原先此处只做裸 Trim 比较，会导入重复条目
                count = App.Config.ImportScannedItems(selectedItems);
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] ScanAppsWindow 导入已扫描软件失败: {ex.Message}");
                ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleError,
                    AppStrings.ImportFailPrefix + ex.Message,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
                return;
            }

            if (count > 0)
            {
                ImportedCount = count;

                // 导入成功后刷新所有已打开的管理中心列表（托盘入口是非模态的，
                // 原实现只有模态路径 Owner 会刷新，用户会一直看到旧列表）。
                // 模态路径下 Owner 会在对话框关闭后自行刷新，这里跳过避免刷两次。
                foreach (var manageWin in System.Windows.Application.Current.Windows.OfType<ManageWindow>().ToList())
                {
                    if (ReferenceEquals(manageWin, Owner)) continue;
                    manageWin.RefreshListExternal();
                }

                ConfirmDialogWindow.Confirm(this, AppStrings.ImportSelectedSuccessTitle,
                    string.Format(AppStrings.ImportSelectedSuccessFormat, count),
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
                CloseWindow();
            }
            else
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.TipTitle, AppStrings.AlreadyImported,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            CloseWindow();
        }

        /// <summary>
        /// 关闭本窗口。本窗口由 App.OpenScanAppsWindow 以 Show() 非模态打开，
        /// 没有 DialogResult 语义：原实现给 DialogResult 赋值，非模态窗口会抛
        /// InvalidOperationException，再靠 catch 兜底走到 Close()——功能虽对，
        /// 但用异常做流程控制，调试时每次关闭都会留下一次首机会异常。
        /// 导入结果由 ImportedCount 属性回传，调用方不读 DialogResult，直接关闭即可。
        /// （欢迎向导 WelcomeWizardWindow 是 ShowDialog 真模态，那边仍需要 DialogResult。）
        /// </summary>
        private void CloseWindow()
        {
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            // 窗口关闭后防抖计时器再跑一次只会白白拖着一个不可见的窗口引用
            _filterDebounceTimer.Stop();
            base.OnClosed(e);
        }
    }
}
