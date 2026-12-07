using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ALTRun.Models;
using ALTRun.Services;

namespace ALTRun.Views
{
    public partial class WelcomeWizardWindow : Window
    {
        public WelcomeWizardWindow()
        {
            InitializeComponent();
            WindowHelper.CenterFixedWindowAtCursor(this);
            ApplyCurrentTheme();
        }

        /// <summary>
        /// 跟随当前主题配色（原先固定为珍珠晨曦，用户切到深色主题后首次启动弹出一个纯白窗口）。
        /// 直接把主题画刷写进本窗口的 Resources：DynamicResource 就近解析，
        /// 不依赖主窗口 / Application.Resources 是否已经合并主题字典，时序上更安全。
        /// 失败时保留 XAML 里的浅色兜底值，不会出现未上色的透明窗。
        /// </summary>
        private void ApplyCurrentTheme()
        {
            try
            {
                var theme = ThemeManager.GetTheme(App.Config.Settings.Theme, App.Config.Settings.DarkMode);
                ThemeManager.ApplyTheme(this, theme);
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] 欢迎向导应用主题失败（回退浅色默认值）: {ex.Message}");
            }
        }

        private void Window_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private async void BtnAutoImport_Click(object sender, RoutedEventArgs e)
        {
            PnlButtons.IsEnabled = false;
            PnlScanning.Visibility = Visibility.Visible;

            // UI 线程先取快照，后台只做磁盘扫描；共享配置的写入、缓存刷新与保存全部回到 UI 线程，
            // 避免后台直接替换列表/改缓存与搜索遍历并发。
            var existing = App.Config.Settings.ShortCuts.ToList();
            var scanned = await Task.Run(() => AppScannerService.ScanInstalledApps(existing));

            // 导入逻辑统一收编到 ConfigManager.ImportScannedItems（与扫描窗同一实现）：
            // 去重口径与拖放导入一致，快捷词冲突自动加序号。
            // 原先此处独立重写一遍"构造条目 + WorkingDir 兜底 + 裸 Trim 去重"。
            int count = App.Config.ImportScannedItems(scanned);

            PnlScanning.Visibility = Visibility.Collapsed;

            // 与其余弹窗统一走主题确认窗（原来这里是系统 MessageBox）
            ConfirmDialogWindow.Confirm(this, AppStrings.WizardReadyTitle,
                string.Format(AppStrings.WizardImportSuccessFormat, count) + AppStrings.WizardReadySuffix,
                AppStrings.OkButton, string.Empty, focusSecondary: false);

            SafeClose(true);
        }

        private void BtnCustomSelect_Click(object sender, RoutedEventArgs e)
        {
            var scanWin = new ScanAppsWindow
            {
                Owner = this
            };

            bool? res = scanWin.ShowDialog();
            if (res == true)
            {
                SafeClose(true);
            }
        }

        private void BtnSkip_Click(object sender, RoutedEventArgs e)
        {
            SafeClose(false);
        }

        private void SafeClose(bool? dialogResult = null)
        {
            try
            {
                DialogResult = dialogResult;
            }
            catch
            {
                Close();
            }
        }
    }
}
