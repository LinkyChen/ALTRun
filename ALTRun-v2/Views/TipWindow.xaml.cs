using System;
using System.Windows;
using System.Windows.Input;
using ALTRun.Services;

namespace ALTRun.Views
{
    /// <summary>
    /// “未找到该条目”提示窗：非模态、置顶于主界面上层，在屏幕工作区内上下左右居中。
    /// canDelete=true 时提供“删除 / 检查”：默认聚焦且 IsDefault 的是“检查”（安全动作），
    /// 回车 / 空格只会走“检查”，鼠标点击才能触发“删除”，从而打断“按住回车 → 一路删掉条目”的链路。
    /// canDelete=false 时（没权限 / 启动失败）只显示“知道了”。
    /// Esc 一律视为“检查”，直接关闭返回主界面。
    /// </summary>
    public partial class TipWindow : Window
    {
        /// <summary>点击“删除”时回调，由宿主决定是否弹出删除确认窗口。</summary>
        public Action? OnDeleteRequested { get; set; }

        private bool _closeByCheck;

        public TipWindow(string message, Window owner, bool canDelete = true)
        {
            InitializeComponent();

            // 与其它对话框一致：内容色与 DWM 标题栏都按当前主题着色。
            // 本窗此前是唯一没有调 ApplyTheme 的窗口，深色主题下会留一条亮色标题栏。
            try
            {
                ThemeManager.ApplyTheme(this, ThemeManager.GetTheme(
                    App.Config.Settings.Theme, App.Config.Settings.DarkMode));
            }
            catch (Exception ex)
            {
                AppLog.Write($"[TipWindow] 主题应用失败: {ex.Message}");
            }

            MessageText.Text = message;
            Owner = owner;

            if (!canDelete)
            {
                // 没有删除语义（如“没有权限”）：隐藏删除按钮，把“检查”降级为“知道了”
                DeleteButton.Visibility = Visibility.Collapsed;
                CheckButton.Content = AppStrings.BtnGotIt;
            }

            // 跟随宿主显示器居中（收编到 WindowHelper.CenterInWorkArea，三个对话框共用）
            WindowHelper.CenterInWorkArea(this, owner, minMaxHeight: 160);

            // 打开瞬间的键盘抑制（收编到 WindowHelper.SuppressInitialKeys，与 DeleteConfirmWindow 共用）：
            // 用户按住回车执行条目时，系统会持续投递重复 KeyDown，落在提示窗上会把按钮按掉
            WindowHelper.SuppressInitialKeys(this);

            // 键盘语义：
            // - 空格 / 回车：交给聚焦的“检查”按钮（CheckButton 为 IsDefault），即安全动作；
            // - Esc：视为“检查”，标记后关闭返回主界面。
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    _closeByCheck = true;
                    Close();
                    e.Handled = true;
                }
                // 注意：不再对 Enter / Space 直接 Close()。
                // Enter 由 IsDefault 的 CheckButton 触发 Click；Space 由聚焦按钮原生触发 Click。
            };

            // SizeToContent 下需在 Loaded 后拿到实际尺寸再定位（CenterInWorkArea 已处理），
            // 这里只负责把焦点交给“检查”按钮
            Loaded += (_, _) => CheckButton.Focus();
        }

        /// <summary>宿主读取：本次是否通过“检查/Esc”关闭（用于区分是否需要清理条目）。</summary>
        public bool ClosedByCheck => _closeByCheck;

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            // 宿主没挂回调时不能静默无响应，按“检查”处理并关闭
            if (OnDeleteRequested == null)
            {
                _closeByCheck = true;
                Close();
                return;
            }

            OnDeleteRequested.Invoke();
        }

        private void CheckButton_Click(object sender, RoutedEventArgs e)
        {
            _closeByCheck = true;
            Close();
        }
    }
}
