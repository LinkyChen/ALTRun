using System;
using System.Windows;
using System.Windows.Input;
using ALTRun.Models;
using ALTRun.Services;

namespace ALTRun.Views
{
    /// <summary>
    /// 删除条目确认窗口：展示待删条目的快捷词 / 名称 / 命令行，
    /// 默认聚焦右侧“取消”（安全动作）；“删除”不带 IsDefault，回车不会再删，
    /// 只能鼠标点击或按 Del 键触发。结果通过 DialogResult 返回：true=删除，false=取消。
    /// </summary>
    public partial class DeleteConfirmWindow : Window
    {
        /// <summary>
        /// 统一的删除确认入口：主界面右键 / 未找到提示 / 管理中心（按钮与列表右键）共用，
        /// 展示同一个窗口（快捷词、名称、命令行 + 删除/取消），返回 true 表示用户确认删除。
        /// </summary>
        public static bool Confirm(ShortCutItem item, Window owner)
        {
            if (item == null || owner == null) return false;
            return new DeleteConfirmWindow(item, owner).ShowDialog() == true;
        }

        public DeleteConfirmWindow(ShortCutItem item, Window owner)
        {
            InitializeComponent();

            TxtShortCut.Text = item?.ShortCut ?? string.Empty;
            TxtName.Text = item?.Name ?? string.Empty;
            TxtCommandLine.Text = item?.CommandLine ?? string.Empty;
            Owner = owner;

            // 跟随宿主显示器居中（收编到 WindowHelper.CenterInWorkArea，三个对话框共用）
            WindowHelper.CenterInWorkArea(this, owner, minMaxHeight: 220);

            try
            {
                ThemeManager.ApplyTheme(this, ThemeManager.GetTheme(
                    App.Config.Settings.Theme, App.Config.Settings.DarkMode));
            }
            catch (Exception ex)
            {
                AppLog.Write($"[DeleteConfirm] 主题应用失败: {ex.Message}");
            }

            // 打开瞬间的键盘抑制（收编到 WindowHelper.SuppressInitialKeys，与 TipWindow 共用）：
            // 用户按住回车执行条目时系统会持续投递重复 KeyDown，落到删除按钮上就会误删
            WindowHelper.SuppressInitialKeys(this);

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    DialogResult = false;
                    Close();
                    e.Handled = true;
                    return;
                }

                // 防误删：只有明确按 Del 才删除（回车/空格不再触发删除）
                if (e.Key == Key.Delete)
                {
                    DialogResult = true;
                    Close();
                    e.Handled = true;
                }
            };

            Loaded += (_, _) =>
            {
                // 默认焦点给“取消”，按住回车的重复消息即使落下也只是取消
                BtnCancel.Focus();
            };
        }

        private void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
