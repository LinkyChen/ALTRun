using System;
using System.Windows;
using System.Windows.Input;
using ALTRun.Services;

namespace ALTRun.Views
{
    /// <summary>
    /// 统一风格的二选一确认弹窗（深色圆角卡片 + 主题按钮），与主界面 DeleteConfirmWindow 同风格，
    /// 取代系统原生 MessageBox。左为主按钮（确定/是/确认合并），右为次按钮（否/取消）。
    /// 结果通过 ShowDialog 返回：true=主按钮，false/null=次按钮。
    /// 次按钮文案留空时退化为单按钮提示窗（OK 场景）；warning=true 时正文左侧显示警示图标。
    /// </summary>
    public partial class ConfirmDialogWindow : Window
    {
        private ConfirmDialogWindow(Window? owner, string title, string message,
            string primaryText, string secondaryText, bool focusSecondary,
            bool swapButtonColors = false, bool warning = false)
        {
            InitializeComponent();

            Title = string.IsNullOrEmpty(title) ? AppStrings.AppName : title;
            TxtMessage.Text = message ?? string.Empty;
            BtnPrimary.Content = primaryText;
            BtnSecondary.Content = secondaryText;
            // 次按钮文案为空时隐藏，退化为单按钮提示窗（OK 场景）
            bool single = string.IsNullOrEmpty(secondaryText);
            BtnSecondary.Visibility = single ? Visibility.Collapsed : Visibility.Visible;

            // 警示语义（崩溃、关闭全部窗口、打开链接失败）：加一个主题色三角图标，
            // 替代原先 MessageBoxImage.Warning 的图标语义。Collapsed 时不占位。
            WarnIcon.Visibility = warning ? Visibility.Visible : Visibility.Collapsed;

            // 检查更新场景：左右按钮配色互换（左"是"灰底描边、右"否"主题强调色实底）。
            // 仅交换样式，不影响按钮文字、位置、聚焦与键盘/鼠标行为。
            if (swapButtonColors && !single)
            {
                Style primaryStyle = BtnPrimary.Style;
                BtnPrimary.Style = BtnSecondary.Style;
                BtnSecondary.Style = primaryStyle;
            }

            // 只在宿主确实可见时挂 Owner：Owner 若停在屏幕外（预热后主界面留在 -30000）
            // 或被隐藏，"发送到 ALTRun"的提示窗会跟着算错显示器、甚至被 Windows 连带隐藏。
            // 无 Owner 时本窗 Topmost=true 且 ShowInTaskbar=false，行为一致。
            if (owner != null && owner.IsVisible) Owner = owner;

            // 跟随宿主显示器居中（收编到 WindowHelper.CenterInWorkArea，三个对话框共用）；
            // 无可用宿主时回退到鼠标所在显示器
            WindowHelper.CenterInWorkArea(this, owner, minMaxHeight: 240);

            if (focusSecondary && !single)
            {
                // 检查更新场景：右侧"否"按钮聚焦，且空格/回车/ESC/鼠标点击都能触发
                BtnSecondary.IsDefault = true;   // 回车 → 否
                BtnSecondary.IsCancel = true;    // ESC → 否（并自动 DialogResult=false）
                BtnPrimary.IsDefault = false;
            }
            else
            {
                // 查重合并场景：左侧主按钮聚焦；右侧"取消"响应 ESC（单按钮时隐藏不影响）
                BtnPrimary.IsDefault = true;
                BtnSecondary.IsCancel = true;
            }

            try
            {
                ThemeManager.ApplyTheme(this, ThemeManager.GetTheme(
                    App.Config.Settings.Theme, App.Config.Settings.DarkMode));
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ConfirmDialog] 主题应用失败: {ex.Message}");
            }

            // Esc 由 BtnSecondary.IsCancel=true 统一处理（两个分支都设置了），
            // 无需额外 PreviewKeyDown，避免与 IsCancel 重复关闭窗口。

            Loaded += (_, _) =>
            {
                (focusSecondary && !single ? BtnSecondary : BtnPrimary).Focus();
            };
        }

        /// <summary>
        /// 弹出确认窗。返回 true=点击左侧主按钮，false=点击右侧次按钮 / Esc / 关闭。
        /// </summary>
        /// <param name="owner">
        /// 宿主窗口，可为 null：无可见宿主时（"发送到 ALTRun"直接弹窗、主界面不显示）
        /// 不挂 Owner，按鼠标所在显示器居中。
        /// </param>
        public static bool Confirm(Window? owner, string title, string message,
            string primaryText, string secondaryText, bool focusSecondary,
            bool swapButtonColors = false, bool warning = false)
        {
            var dlg = new ConfirmDialogWindow(owner, title, message, primaryText, secondaryText,
                focusSecondary, swapButtonColors, warning);
            return dlg.ShowDialog() == true;
        }

        private void BtnPrimary_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void BtnSecondary_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
