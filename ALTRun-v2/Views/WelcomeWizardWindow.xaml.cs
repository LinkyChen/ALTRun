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
