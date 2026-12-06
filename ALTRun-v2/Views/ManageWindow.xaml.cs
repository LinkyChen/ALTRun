using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using ALTRun.Models;
using ALTRun.Services;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;
using WpfSaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace ALTRun.Views
{
    public partial class ManageWindow : Window
    {
        private ObservableCollection<ShortCutItem> _viewList = new();
        private ShortCutItem? _selectedItem;

        // 筛选输入防抖：快速连续输入时合并为一次 RefreshGrid，避免每个字符都重建全部行容器
        private readonly System.Windows.Threading.DispatcherTimer _filterDebounceTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };

        // 通过“新建项”生成、但尚未点“保存修改”确认的占位项。
        // 再次点“新建项”时据此弹“是否保存新建项”提示；点保存修改或删除后清空。
        private ShortCutItem? _pendingNewItem;

        // 候选项右键菜单的图标规格：20×20 圆角徽标 + 12×12 自适应缩放的矢量字形。
        // 尺寸收在一处，删除/置顶/取消置顶不再各写一套数字。
        private const double ContextIconBadgeSize = 20d;
        private const double ContextIconGlyphSize = 12d;
        private const double ContextIconRadius = 4d;

        // 24×24 视图坐标下的字形路径。Stretch=Uniform 会把各自的外接框归一化到 12×12，
        // 所以这里只关心形状比例，不需要把坐标缩放到 0..12。
        private const string PinGlyph = "M16,12V4H17V2H7V4H8V12L6,14V16H11.2V22H12.8V16H18V14L16,12Z";
        private const string DeleteGlyph = "M19,4H15.5L14.5,3H9.5L8.5,4H5V6H19M6,19A2,2 0 0,0 8,21H16A2,2 0 0,0 18,19V7H6V19M8,9H16V19H8V9M9,11V17H11V11H9M13,11V17H15V11H13Z";

        // 取消置顶的 × 拆成两条独立的臂（各自为一个旋转 45° 的矩形）。
        // 必须分别声明再 Union 合并，不能拼成同一个 Data 的两个子路径：
        // Path 默认 FillRule 是 EvenOdd，两条臂的交叉区会被数两次而挖成空洞。
        private const string CrossArmDown = "M6.41,8.53L15.47,17.59L17.59,15.47L8.53,6.41Z";
        private const string CrossArmUp = "M6.41,15.47L8.53,17.59L17.59,8.53L15.47,6.41Z";

        public ManageWindow(ShortCutItem? itemToEdit = null, bool addNew = false)
        {
            InitializeComponent();
            AppLog.WriteDebug($"[ManageSel] ManageWindow 创建 Hash={GetHashCode()} addNew={addNew} itemToEdit={itemToEdit?.ShortCut}");
            WindowHelper.FitToWorkArea(this);
            InitVersionInfo();
            InitHotKeyControls();
            _filterDebounceTimer.Tick += (s, e) =>
            {
                _filterDebounceTimer.Stop();
                RefreshGrid(TxtFilter.Text);
            };
            // 主题统一在 Loaded 里应用一次：构造函数里再应用一次会重复创建约 30 个画刷、
            // 重复调用 DWM 并提前强制创建窗口句柄，是打开偏慢的次要原因。

            Loaded += (s, e) =>
            {
                ManageWindow_Loaded(s, e);

                if (addNew)
                {
                    BtnAdd_Click(this, new RoutedEventArgs());
                }
                else if (itemToEdit != null)
                {
                    SelectAndFocusItem(itemToEdit);
                }
            };

            // Esc 关闭管理中心：用冒泡阶段 KeyDown，让 ComboBox 下拉等子控件
            // 先用 Esc 关闭自身弹层；子控件未处理时再由窗口关闭。
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };
        }

        public void SelectAndFocusItem(ShortCutItem item)
        {
            var match = App.Config.Settings.ShortCuts.FirstOrDefault(x => x.Id == item.Id ||
                (x.ShortCut == item.ShortCut && x.Name == item.Name && x.CommandLine == item.CommandLine));

            if (match != null)
            {
                // 清空筛选文本后显式重建列表（筛选已改为防抖，不能依赖 TextChanged 的立即副作用），
                // 确保 _viewList 是完整列表，SelectItemByReference 才能按引用定位到目标项。
                if (!string.IsNullOrEmpty(TxtFilter.Text))
                {
                    TxtFilter.Text = string.Empty;
                    RefreshGrid(string.Empty);
                }
                SelectItemByReference(match, focusEditor: true);
            }
        }

        private void InitVersionInfo()
        {
            try
            {
                var ver = typeof(ManageWindow).Assembly.GetName().Version;
                string verStr = ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v2.0.8.8";
                Title = string.Format(AppStrings.ManageTitleFormat, verStr);
            }
            catch
            {
                Title = AppStrings.ManageTitleFallback;
            }
        }

        private void ManageWindow_Loaded(object sender, RoutedEventArgs e)
        {
            AppLog.WriteDebug($"[ManageSel] Loaded Hash={GetHashCode()} 存活ManageWindow数={System.Windows.Application.Current.Windows.OfType<ManageWindow>().Count()}");
            // 绑定主题下拉选项
            CmbThemes.ItemsSource = ThemeManager.Themes;
            var currentTheme = ThemeManager.GetTheme(App.Config.Settings.Theme, App.Config.Settings.DarkMode);
            CmbThemes.SelectedItem = ThemeManager.Themes.FirstOrDefault(x => x.Id == currentTheme.Id) ?? ThemeManager.Themes[0];
            ApplyTheme(currentTheme);

            LoadCurrentHotKey();
            RefreshGrid();
        }

        private void InitHotKeyControls()
        {
            // 初始化常用按键候选列表
            var keys = new List<string>();

            // 字母 A-Z
            for (char c = 'A'; c <= 'Z'; c++)
            {
                keys.Add(c.ToString());
            }

            // 特殊键
            keys.Add("Space");
            keys.Add("Tab");
            keys.Add("Return");
            keys.Add("OemTilde");

            // 数字 0-9
            for (int i = 0; i <= 9; i++)
            {
                keys.Add("D" + i);
            }

            // 功能键 F1-F12
            for (int i = 1; i <= 12; i++)
            {
                keys.Add("F" + i);
            }

            CmbKey.ItemsSource = keys;
        }

        private void LoadCurrentHotKey()
        {
            string current = App.Config.Settings.HotKey;
            var (modifiers, key) = MainWindow.ParseHotKey(current);
            ChkAlt.IsChecked = (modifiers & KeyModifiers.Alt) != 0;
            ChkCtrl.IsChecked = (modifiers & KeyModifiers.Control) != 0;
            ChkShift.IsChecked = (modifiers & KeyModifiers.Shift) != 0;
            ChkWin.IsChecked = (modifiers & KeyModifiers.Windows) != 0;

            string keyStr = key == Key.Space ? "Space" : key.ToString();
            CmbKey.SelectedItem = keyStr;
            if (CmbKey.SelectedIndex < 0)
            {
                CmbKey.SelectedItem = "R";
            }
        }

        private void BtnSaveHotKey_Click(object sender, RoutedEventArgs e)
        {
            KeyModifiers modifiers = KeyModifiers.None;
            if (ChkAlt.IsChecked == true) modifiers |= KeyModifiers.Alt;
            if (ChkCtrl.IsChecked == true) modifiers |= KeyModifiers.Control;
            if (ChkShift.IsChecked == true) modifiers |= KeyModifiers.Shift;
            if (ChkWin.IsChecked == true) modifiers |= KeyModifiers.Windows;

            if (modifiers == KeyModifiers.None)
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleHint, AppStrings.HotKeyNeedModifier,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
                return;
            }

            string? selectedKeyStr = CmbKey.SelectedItem as string;
            if (string.IsNullOrEmpty(selectedKeyStr))
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleHint, AppStrings.HotKeyNeedMainKey,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
                return;
            }

            Key key;
            if (selectedKeyStr == "Space")
            {
                key = Key.Space;
            }
            else if (!Enum.TryParse(selectedKeyStr, true, out key))
            {
                key = Key.R;
            }

            if (System.Windows.Application.Current.MainWindow is MainWindow mainWin)
            {
                bool success = mainWin.UpdateHotKey(modifiers, key);
                if (success)
                {
                    string hotkeyText = MainWindow.FormatHotKeyText(modifiers, key);
                    ConfirmDialogWindow.Confirm(this, AppStrings.HotKeyUpdatedTitle,
                        string.Format(AppStrings.HotKeyUpdatedFormat, hotkeyText),
                        AppStrings.OkButton, string.Empty, focusSecondary: false);
                }
                else
                {
                    ConfirmDialogWindow.Confirm(this, AppStrings.HotKeyConflictTitle, AppStrings.HotKeyConflict,
                        AppStrings.OkButton, string.Empty, focusSecondary: false);
                }
            }
        }

        public void ApplyTheme(ThemeDefinition theme)
        {
            // 全部画刷（含 RowBg/RowAltBg/HeaderBg/GridLine/BadgeBg 等表格派生色）
            // 统一由 ThemeManager.ApplyTheme 计算，窗口不再维护私有覆盖层——
            // 否则主界面热切换主题时这些键不会刷新，表格会残留旧主题颜色。
            ThemeManager.ApplyTheme(this, theme);

            if (CmbThemes != null && (CmbThemes.SelectedItem as ThemeDefinition)?.Id != theme.Id)
            {
                var match = ThemeManager.Themes.FirstOrDefault(x => x.Id == theme.Id);
                if (match != null)
                {
                    CmbThemes.SelectedItem = match;
                }
            }
        }

        private void CmbThemes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbThemes.SelectedItem is ThemeDefinition selected)
            {
                if (App.Config.Settings.Theme != selected.Id)
                {
                    App.Config.Settings.Theme = selected.Id;
                    App.Config.Settings.DarkMode = selected.IsDark;
                    App.Config.Save();

                    ApplyTheme(selected);

                    if (System.Windows.Application.Current.MainWindow is MainWindow mainWin)
                    {
                        mainWin.ApplyTheme(selected);
                    }
                }
            }
        }



        private void BtnToggleTheme_Click(object sender, RoutedEventArgs e)
        {
            var allThemes = ThemeManager.Themes;
            var current = ThemeManager.GetTheme(App.Config.Settings.Theme, App.Config.Settings.DarkMode);
            int idx = allThemes.FindIndex(x => x.Id == current.Id);
            int nextIdx = (idx + 1) % allThemes.Count;
            var nextTheme = allThemes[nextIdx];

            CmbThemes.SelectedItem = nextTheme;
        }

        /// <summary>供外部窗口（扫描窗等）导入完成后刷新列表，保留当前筛选词。</summary>
        public void RefreshListExternal()
        {
            RefreshGrid(TxtFilter.Text);
        }

        private void RefreshGrid(string filter = "")
        {
            var source = App.Config.Settings.ShortCuts;
            if (!string.IsNullOrWhiteSpace(filter))
            {
                string lower = filter.ToLowerInvariant();
                source = source.Where(x => (x.ShortCut ?? "").ToLowerInvariant().Contains(lower) ||
                                           (x.Name ?? "").ToLowerInvariant().Contains(lower) ||
                                           (x.CommandLine ?? "").ToLowerInvariant().Contains(lower) ||
                                           (x.PinyinInitials ?? "").ToLowerInvariant().Contains(lower)).ToList();
            }

            _viewList = new ObservableCollection<ShortCutItem>(source);
            ShortcutGrid.ItemsSource = _viewList;
        }

        private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 防抖：连续输入只在停顿后触发一次重建，避免快速输入时反复重建 DataGrid 行容器
            _filterDebounceTimer.Stop();
            _filterDebounceTimer.Start();
        }

        private void ShortcutGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 优先取"本次新增"的选中项：DataGrid 内部状态异常时 SelectedItems 可能同时残留旧行与新行，
            // SelectedItem 属性只反映其中第一个（可能是旧行），取 AddedItems 最后一个才是用户真正点到的行。
            var target = e.AddedItems.Count > 0
                ? e.AddedItems[e.AddedItems.Count - 1] as ShortCutItem
                : ShortcutGrid.SelectedItem as ShortCutItem;

            AppLog.WriteDebug($"[ManageSel] SelectionChanged Added={e.AddedItems.Count} Removed={e.RemovedItems.Count} " +
                         $"SelectedItems={ShortcutGrid.SelectedItems.Count} -> {target?.ShortCut}");
            ApplySelection(target);
        }

        /// <summary>按引用（而非 record 值相等）在当前视图列表中定位索引，避免值相等项歧义。</summary>
        private int IndexOfReference(ShortCutItem item)
        {
            for (int i = 0; i < _viewList.Count; i++)
            {
                if (ReferenceEquals(_viewList[i], item))
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// 按引用选中一项并同步编辑框。用 SelectedIndex（索引赋值）而非 SelectedItem（要经过
        /// IndexOf/Equals 查找），从机制上排除 record 值相等导致的选中错位。
        /// </summary>
        private void SelectItemByReference(ShortCutItem item, bool focusEditor = false)
        {
            int idx = IndexOfReference(item);
            if (idx >= 0)
            {
                ShortcutGrid.SelectedIndex = idx;
                ShortcutGrid.ScrollIntoView(item);
            }
            ApplySelection(item);

            if (focusEditor)
            {
                EditShortCut.Focus();
                EditShortCut.SelectAll();
            }
        }

        /// <summary>
        /// 点击表格行：先 UnselectAll 彻底清掉 DataGrid 内部的选中记录（含可能残留的旧行），
        /// 再按索引重设选中，最后强制同步编辑框。这条路径不依赖 SelectionChanged 是否正常触发，
        /// 即使 DataGrid 选中状态被破坏，文本框也能跟着点击走。
        /// </summary>
        private void ShortcutGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? dep = e.OriginalSource as DependencyObject;
            while (dep != null && dep is not DataGridRow)
            {
                dep = VisualTreeHelper.GetParent(dep);
            }

            if (dep is DataGridRow row && row.DataContext is ShortCutItem item)
            {
                int idx = IndexOfReference(item);
                AppLog.WriteDebug($"[ManageSel] 点击行 ShortCut={item.ShortCut} idx={idx} rowIsSelected={row.IsSelected} " +
                             $"SelectedItem={(ShortcutGrid.SelectedItem as ShortCutItem)?.ShortCut} " +
                             $"SelectedItems={ShortcutGrid.SelectedItems.Count}");

                if (idx < 0)
                {
                    // 该行不在当前视图列表（如筛选重建后残留的旧容器），交给 DataGrid 默认逻辑
                    return;
                }

                ShortcutGrid.UnselectAll();
                ShortcutGrid.SelectedIndex = idx;
                ClearStaleRowVisual(item);
                ApplySelection(item);
            }
        }

        /// <summary>
        /// 强制清除"视觉残留选中"：行容器回收（VirtualizationMode=Recycling）或状态错乱时，
        /// 旧行容器的 IsSelected 可能仍为 true，而 DataGrid 的逻辑选中已不含它（UnselectAll
        /// 清不到这种残留，运行日志已证实 selectedItems 会出现 2 条）。这里按 DataContext
        /// 逐一核对，非当前选中项一律强制复位，保证视觉上永远只有一行高亮。
        /// </summary>
        private void ClearStaleRowVisual(ShortCutItem current)
        {
            for (int i = 0; i < ShortcutGrid.Items.Count; i++)
            {
                if (ShortcutGrid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow r &&
                    r.IsSelected &&
                    r.DataContext is ShortCutItem it &&
                    !ReferenceEquals(it, current))
                {
                    AppLog.WriteDebug($"[ManageSel] 清除视觉残留: index={i} ShortCut={it.ShortCut}");
                    r.IsSelected = false;
                }
            }
        }

        private void ApplySelection(ShortCutItem? item)
        {
            // 用户改选其它行（含清空/删除）后，原先"新建未保存"的占位项已不在编辑状态，
            // 清除挂起标记，避免下次点"新建项"把别的行内容误写回它。
            if (_pendingNewItem != null && !ReferenceEquals(item, _pendingNewItem))
            {
                var abandoned = _pendingNewItem;
                _pendingNewItem = null;

                // 若一个字都没填就被放弃（点了别的行），把它从配置里摘掉，
                // 否则配置里会留下 new / 新快捷方式 / 空命令行 的脏条目。
                DiscardPlaceholder(abandoned);
            }

            _selectedItem = item;
            EditShortCut.Text = item?.ShortCut ?? string.Empty;
            EditName.Text = item?.Name ?? string.Empty;
            EditCommandLine.Text = item?.CommandLine ?? string.Empty;
            SetSelectedParamType(item?.ParamType ?? ParamType.ptNone);
        }

        /// <summary>当前编辑表单选中的参数类型（四档，与"发送到"添加对话框一致）。</summary>
        private ParamType GetSelectedParamType()
        {
            if (CmbParamType.SelectedItem is ComboBoxItem { Tag: string tag } &&
                Enum.TryParse(tag, true, out ParamType pt))
            {
                return pt;
            }
            return ParamType.ptNone;
        }

        private void SetSelectedParamType(ParamType type)
        {
            string name = type.ToString();
            foreach (ComboBoxItem comboItem in CmbParamType.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(comboItem.Tag as string, name, StringComparison.OrdinalIgnoreCase))
                {
                    CmbParamType.SelectedItem = comboItem;
                    return;
                }
            }
            CmbParamType.SelectedIndex = 0;
        }

        /// <summary>
        /// 丢弃"从未被填写过"的新建占位项。只处理原始占位值，用户真填了内容就保留（内容不能丢）。
        /// </summary>
        private void DiscardPlaceholder(ShortCutItem? item)
        {
            if (item == null || !IsUntouchedPlaceholder(item)) return;
            if (!App.Config.Settings.ShortCuts.Remove(item)) return;

            App.Config.Save();
            AppLog.Write($"[ALTRun] 已丢弃未使用的新建占位项: {item.ShortCut}/{item.Name}");
        }

        private void BtnBrowseFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new WpfOpenFileDialog
            {
                Title = AppStrings.SelectProgramTitle,
                Filter = AppStrings.ProgramFileFilter
            };

            if (dialog.ShowDialog() == true)
            {
                string filePath = dialog.FileName;
                EditCommandLine.Text = filePath;

                // 若名称为空或是默认占位符，自动提取文件名
                if (string.IsNullOrWhiteSpace(EditName.Text) || EditName.Text == AppStrings.NewShortCutName)
                {
                    string name = Path.GetFileNameWithoutExtension(filePath);
                    EditName.Text = name;

                    if (string.IsNullOrWhiteSpace(EditShortCut.Text) || EditShortCut.Text == "new")
                    {
                        string initials = PinyinHelper.GetInitials(name).ToLowerInvariant();
                        EditShortCut.Text = !string.IsNullOrEmpty(initials) ? initials : name.ToLowerInvariant();
                    }
                }
            }
        }

        private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = AppStrings.SelectFolderTitle
            };

            if (dialog.ShowDialog(this) == true)
            {
                string folderPath = dialog.FolderName;
                EditCommandLine.Text = folderPath;

                if (string.IsNullOrWhiteSpace(EditName.Text) || EditName.Text == AppStrings.NewShortCutName)
                {
                    string name = Path.GetFileName(folderPath);
                    if (string.IsNullOrEmpty(name)) name = folderPath;
                    EditName.Text = name;

                    if (string.IsNullOrWhiteSpace(EditShortCut.Text) || EditShortCut.Text == "new")
                    {
                        string initials = PinyinHelper.GetInitials(name).ToLowerInvariant();
                        EditShortCut.Text = !string.IsNullOrEmpty(initials) ? initials : name.ToLowerInvariant();
                    }
                }
            }
        }

        private void BtnSaveEdit_Click(object sender, RoutedEventArgs e)
        {
            string shortCut = EditShortCut.Text.Trim();
            string name = EditName.Text.Trim();
            string command = EditCommandLine.Text.Trim();

            // 快捷词 / 名称为空会生成"主界面永远搜不到"的条目（而且 IsSpecialCommandItem 里
            // cmd.Length == 0 还会让右键菜单少一项）。保存前统一拦住，避免脏数据落盘。
            if (string.IsNullOrEmpty(shortCut) || string.IsNullOrEmpty(name))
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleHint, AppStrings.EmptyRequiredMessage,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
                if (string.IsNullOrEmpty(shortCut))
                {
                    EditShortCut.Focus();
                    EditShortCut.SelectAll();
                }
                else
                {
                    EditName.Focus();
                    EditName.SelectAll();
                }
                return;
            }

            // S1-3 快捷词查重：两条同快捷词条目搜索时并列出现、执行哪条取决于频次排序，
            // 用户感知为"时灵时不灵"。保存前统一拦住：让用户选自动加序号或返回手改。
            // 编辑自身时排除原条目（快捷词没改不应误报冲突）。
            string? conflictOwner = App.Config.FindShortcutConflictOwner(shortCut, exclude: _selectedItem);
            if (conflictOwner != null)
            {
                string autoKey = App.Config.EnsureUniqueShortcut(shortCut, exclude: _selectedItem);
                bool autoRename = ConfirmDialogWindow.Confirm(this, AppStrings.ShortcutConflictTitle,
                    string.Format(AppStrings.ShortcutConflictFormat, shortCut, conflictOwner, autoKey),
                    AppStrings.ShortcutConflictAutoRename, AppStrings.ShortcutConflictBackEdit,
                    focusSecondary: false);

                if (!autoRename)
                {
                    EditShortCut.Focus();
                    EditShortCut.SelectAll();
                    return;
                }

                shortCut = autoKey;
                EditShortCut.Text = autoKey;
            }

            if (_selectedItem != null)
            {
                // 保存过程中会重建列表（筛选状态），那会把 _selectedItem 清成 null，
                // 因此先抓住局部引用，后面恢复选中还要用。
                var saving = _selectedItem;

                AppLog.WriteDebug($"[ManageSel] 保存前 _selectedItem={saving.ShortCut} " +
                             $"gridSelectedItem={(ShortcutGrid.SelectedItem as ShortCutItem)?.ShortCut} " +
                             $"selectedItems={ShortcutGrid.SelectedItems.Count}");

                saving.ShortCut = shortCut;
                saving.Name = name;
                saving.CommandLine = command;
                saving.ParamType = GetSelectedParamType();
                // 用户已明确点"保存修改"，草稿转正：此后 Save() 才会把它写进配置
                saving.IsDraft = false;

                // 兜底：该项可能已被"丢弃未使用占位项"逻辑摘出配置（表格里还暂时显示着旧行），
                // 直接保存会让改动落在一个不在配置里的对象上——静默丢失。这里先补回配置。
                if (!App.Config.Settings.ShortCuts.Any(x => ReferenceEquals(x, saving)))
                {
                    App.Config.Settings.ShortCuts.Insert(0, saving);
                    AppLog.Write($"[ALTRun] 保存时发现条目不在配置中，已补回: {saving.ShortCut}");
                }

                // 必须走 RefreshPinyinCache：它同时刷新拼音首字母与 4 个小写缓存（LowerShortCut / LowerName /
                // LowerPinyinInitials / LowerPinyinShortcut）。只更新 PinyinInitials/PinyinShortcut 会漏掉小写缓存，
                // 导致改名后主界面仍用旧关键词匹配——新名字搜不到，旧关键词却能搜到（搜索结果与显示内容不一致）。
                // 单条编辑只需刷新这一项，不必重算整表。
                App.Config.RefreshPinyinCache(saving);
                App.Config.Save();

                // 该项已通过“保存修改”确认，清除新建挂起标记（必须在重建列表前清，
                // 否则 RefreshGrid 触发的 ApplySelection(null) 会把它清掉，顺序上更清晰）
                if (ReferenceEquals(saving, _pendingNewItem))
                {
                    _pendingNewItem = null;
                }

                // ShortCutItem 已实现 INotifyPropertyChanged，上面改属性时四列绑定会自动刷新，
                // 这里绝不能再调用 Items.Refresh() / RefreshGrid()：它们会重建全部行容器，
                // 让 DataGrid 的视觉选中与 SelectedItem 脱节（表现为 A、B 两行同时高亮、
                // 点击其它行不再切换、编辑框不更新）。
                // 只有处于筛选状态时，修改后的项可能不再匹配筛选词，才按筛选重建列表。
                if (!string.IsNullOrWhiteSpace(TxtFilter.Text))
                {
                    RefreshGrid(TxtFilter.Text);
                    // 重建 ItemsSource 会清空 DataGrid 选中并触发 SelectionChanged(null)，
                    // 三个编辑框瞬间变空（保存其实成功了，看起来像没保存）。这里按引用把选中恢复回来。
                    SelectItemByReference(saving);
                }

                AppLog.WriteDebug($"[ManageSel] 保存后 selectedItems={ShortcutGrid.SelectedItems.Count} " +
                             $"gridSelectedItem={(ShortcutGrid.SelectedItem as ShortCutItem)?.ShortCut}");

                ConfirmDialogWindow.Confirm(this, AppStrings.AppName, AppStrings.SavedMessage,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
            }
            else
            {
                // 若没有选中项，直接作为新增项保存
                var newItem = new ShortCutItem
                {
                    ShortCut = shortCut,
                    Name = name,
                    CommandLine = command,
                    ParamType = GetSelectedParamType(),
                    Freq = 0
                };
                App.Config.Settings.ShortCuts.Insert(0, newItem);
                App.Config.RefreshPinyinCache(newItem);   // 新增项同样补齐小写缓存，保证立刻可被新名称/新快捷键搜到
                App.Config.Save();
                RefreshGrid(TxtFilter.Text);
                SelectItemByReference(newItem);
                ConfirmDialogWindow.Confirm(this, AppStrings.AppName, AppStrings.AddedMessage,
                    AppStrings.OkButton, string.Empty, focusSecondary: false);
            }
        }

        public void BtnAdd_Click_External()
        {
            BtnAdd_Click(this, new RoutedEventArgs());
        }

        private void BtnAdd_Click(object sender, RoutedEventArgs e)
        {
            // 若上一次“新建项”尚未点“保存修改”确认，先询问是否保存。
            // 左“保存”聚焦且为深色主按钮，右“取消”浅色（focusSecondary: false）。
            if (_pendingNewItem != null)
            {
                bool save = ConfirmDialogWindow.Confirm(
                    this,
                    AppStrings.SaveNewItemTitle,
                    AppStrings.SaveNewItemMessage,
                    AppStrings.SaveNewItemSave,
                    AppStrings.SaveNewItemCancel,
                    focusSecondary: false);

                if (save)
                {
                    string sc = EditShortCut.Text.Trim();
                    string nm = EditName.Text.Trim();

                    if (string.IsNullOrEmpty(sc) || string.IsNullOrEmpty(nm))
                    {
                        // 内容不完整（和"保存修改"同一套必填校验）：不落盘，
                        // 直接把这条件占位项撤掉，等价于取消本次新建。
                        var discarded = _pendingNewItem;
                        _pendingNewItem = null;
                        App.Config.Settings.ShortCuts.Remove(discarded);
                        App.Config.Save();
                        AppLog.Write("[ALTRun] 新建项内容不完整（快捷词/名称为空），已撤销");
                    }
                    else
                    {
                        // 保存：把当前 3 个文本框内容写回挂起的新建项并持久化
                        _pendingNewItem.ShortCut = sc;
                        _pendingNewItem.Name = nm;
                        _pendingNewItem.CommandLine = EditCommandLine.Text.Trim();
                        _pendingNewItem.ParamType = GetSelectedParamType();
                        _pendingNewItem.IsDraft = false;   // 草稿转正
                        App.Config.RefreshPinyinCache(_pendingNewItem);
                        App.Config.Save();

                        // 已确认保存，挂起标记必须清掉：
                        // 否则下面 RefreshGrid 触发的 ApplySelection(null) 会把它当成"被放弃的占位项"删掉。
                        _pendingNewItem = null;
                    }
                }
                else
                {
                    // 取消：取消本次新建，不生成新项，停留在当前编辑状态
                    return;
                }
            }

            var newItem = new ShortCutItem
            {
                ShortCut = "new",
                Name = AppStrings.NewShortCutName,
                CommandLine = "",
                Freq = 0,
                // 草稿：ConfigManager.Save() 会把它从序列化列表里摘出，
                // 只有用户点"保存修改"或关闭时收口确认后才会清除该标记、真正落盘。
                IsDraft = true
            };

            // S4 占位项免落盘：占位条目只进内存，点"保存修改"确认后才落盘。
            // 原实现一点新建就 Insert + Save 立刻写盘一条 new/新快捷方式/空命令行，
            // 中途崩溃/断电会在配置里留下脏条目，且一次新建至少触发 2 次全量保存（写放大）。
            App.Config.Settings.ShortCuts.Insert(0, newItem);
            App.Config.RefreshPinyinCache(newItem);
            RefreshGrid(TxtFilter.Text);

            SelectItemByReference(newItem, focusEditor: true);
            _pendingNewItem = newItem;
        }

        private void BtnScanApps_Click(object sender, RoutedEventArgs e)
        {
            var scanWin = new ScanAppsWindow
            {
                Owner = this
            };

            if (scanWin.ShowDialog() == true)
            {
                RefreshGrid(TxtFilter.Text);
            }
        }

        private void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            // 用 _selectedItem（按引用核对仍在当前视图列表中）而非 ShortcutGrid.SelectedItem：
            // SelectedItem 在选中状态异常时可能指向残留对象，按引用核对可避免误删。
            var item = _selectedItem;
            if (item != null && _viewList.Any(x => ReferenceEquals(x, item)))
            {
                ConfirmAndDeleteItem(item);
            }
        }

        /// <summary>
        /// 管理中心删除条目：复用主界面同一套确认窗口（快捷词/名称/命令行 + 删除/取消），
        /// 供顶部“删除选中”按钮与列表右键菜单共用。确认后走 ConfigManager.RemoveItem
        /// （与主界面 DeleteShortcutItem 同一实现：按 Id 定位 → 引用回退 → 刷新缓存 → 保存）。
        /// </summary>
        private void ConfirmAndDeleteItem(ShortCutItem item)
        {
            if (item == null) return;
            if (!DeleteConfirmWindow.Confirm(item, this)) return;

            App.Config.RemoveItem(item);

            // 删除后清空可能指向已删项的编辑框与选中态，再重建列表。
            // _pendingNewItem 也必须一起清：它若还指向刚被删掉的对象，下次点“新建项”会把文本框内容
            // 写回一个已不在配置里的对象（看起来像保存了，实际静默丢失）。
            if (ReferenceEquals(item, _pendingNewItem))
            {
                _pendingNewItem = null;
            }

            _selectedItem = null;
            RefreshGrid(TxtFilter.Text);
        }

        /// <summary>
        /// 右键菜单图标的统一构建：20×20 圆角 BadgeBgBrush 底 + 12×12 AccentBrush 字形。
        /// 画刷一律走 FindResource 取主题资源，且菜单每次右键都重建，因此切换主题后
        /// 下次弹出即是新配色，不需要额外监听主题变更事件。
        /// </summary>
        /// <param name="glyph">24×24 视图坐标下的字形几何。</param>
        /// <param name="glyphTransform">可选的几何变换（如倾斜），会在 Stretch 归一化之前应用。</param>
        private UIElement CreateContextIcon(Geometry glyph, Transform? glyphTransform = null)
        {
            if (glyphTransform != null)
            {
                // Geometry.Parse 返回的是已冻结实例，直接赋 Transform 会抛
                // InvalidOperationException（"因为它处于只读状态"），必须先 Clone 出可写副本。
                if (glyph.IsFrozen) glyph = glyph.Clone();

                // 变换烘进几何而非挂 RenderTransform：Stretch 依据的是 Data 的外接框，
                // 用 RenderTransform 会先按未倾斜的框缩放到 12×12 再在框外旋转，边缘被裁掉。
                glyph.Transform = glyphTransform;
            }

            return new Border
            {
                Width = ContextIconBadgeSize,
                Height = ContextIconBadgeSize,
                CornerRadius = new CornerRadius(ContextIconRadius),
                Background = (Brush)FindResource("BadgeBgBrush"),
                Child = new System.Windows.Shapes.Path
                {
                    Data = glyph,
                    Fill = (Brush)FindResource("AccentBrush"),
                    Width = ContextIconGlyphSize,
                    Height = ContextIconGlyphSize,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center
                }
            };
        }

        /// <summary>
        /// “置顶”动作的图标：倾斜 45° 的图钉（帽朝右上、针尖朝左下）。
        /// 注意图标对应的是**将要执行的动作**，不是当前状态——菜单文字写“置顶”时
        /// 给的必须是图钉，写“取消置顶”时才给 ×，两者语义须一致。
        /// </summary>
        private UIElement CreatePinIcon()
        {
            return CreateContextIcon(Geometry.Parse(PinGlyph), new RotateTransform(45, 12, 12));
        }

        /// <summary>
        /// “取消置顶”动作的图标：与图钉同视觉重量的粗体 ×，
        /// 与 <see cref="CreatePinIcon"/> 共用同一套徽标规格，在菜单里并列时不会一大一小。
        /// </summary>
        private UIElement CreateUnpinIcon()
        {
            // 两条臂做 Union 合成单一轮廓，消除 EvenOdd 交叉挖空（见 CrossArmDown 注释）
            var cross = new CombinedGeometry(
                GeometryCombineMode.Union,
                Geometry.Parse(CrossArmDown),
                Geometry.Parse(CrossArmUp));
            return CreateContextIcon(cross);
        }

        /// <summary>
        /// 构建与主界面候选项右键菜单第 3 项“删除本条目”完全一致的矢量图标。
        /// </summary>
        private UIElement CreateDeleteIcon()
        {
            return CreateContextIcon(Geometry.Parse(DeleteGlyph));
        }

        /// <summary>
        /// 切换置顶状态并立即落盘。置顶项在主界面空输入页排在最前（见 SearchEngine 空输入分支），
        /// 是"每次呼出都要用的那几项"的固定位。
        /// </summary>
        private void TogglePin(ShortCutItem item)
        {
            if (item == null) return;
            item.Pinned = !item.Pinned;
            App.Config.Save();
            AppLog.Write($"[ALTRun] 置顶状态变更: {item.ShortCut} -> {(item.Pinned ? "置顶" : "取消置顶")}");
        }

        /// <summary>
        /// 列表右键：先按引用选中被点中的行（复用左键的选中路径，避免 DataGrid 残留选中），
        /// 再弹出右键菜单。菜单里的“删除本条目”走与顶部按钮相同的确认流程。
        /// </summary>
        private void ShortcutGrid_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? dep = e.OriginalSource as DependencyObject;
            while (dep != null && dep is not DataGridRow)
            {
                dep = VisualTreeHelper.GetParent(dep);
            }

            if (dep is DataGridRow row && row.DataContext is ShortCutItem item)
            {
                int idx = IndexOfReference(item);
                if (idx < 0) return;

                ShortcutGrid.UnselectAll();
                ShortcutGrid.SelectedIndex = idx;
                ClearStaleRowVisual(item);
                ApplySelection(item);

                var menu = new ContextMenu();
                // 文字与图标同指“将执行的动作”：未置顶时给“置顶 + 图钉”，已置顶时给“取消置顶 + ×”。
                var miPin = new MenuItem
                {
                    Header = item.Pinned ? AppStrings.ContextUnpin : AppStrings.ContextPin,
                    Icon = item.Pinned ? CreateUnpinIcon() : CreatePinIcon()
                };
                miPin.Click += (_, _) => TogglePin(item);
                menu.Items.Add(miPin);

                var miDelete = new MenuItem
                {
                    Header = AppStrings.ContextDelete,
                    Icon = CreateDeleteIcon()
                };
                miDelete.Click += (_, _) => ConfirmAndDeleteItem(item);
                menu.Items.Add(miDelete);

                menu.PlacementTarget = row;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                menu.IsOpen = true;
                e.Handled = true;
            }
        }

        /// <summary>
        /// 列表查重：按目标路径（CommandLine）归一化分组。
        /// 每组以频次最高的项为主项，其余项按频次从高到低把快捷词用“-”接到主项快捷词后，
        /// 然后删除重复项、刷新拼音缓存并保存。执行前先弹出预览，用户确认后才写入。
        /// </summary>
        private void BtnDedup_Click(object sender, RoutedEventArgs e)
        {
            var all = App.Config.Settings.ShortCuts;

            // 1. 按归一化目标路径分组（忽略大小写与首尾空格），跳过空目标
            var groups = all
                .Where(x => !string.IsNullOrWhiteSpace(x.CommandLine))
                .GroupBy(x => NormalizeTarget(x.CommandLine), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .ToList();

            if (groups.Count == 0)
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.DedupNoDuplicate,
                    AppStrings.DedupNoDuplicateBody, AppStrings.OkButton, string.Empty, focusSecondary: false);
                return;
            }

            // 2. 计算每组合并方案：Freq 最高为主，其余快捷词按 Freq 降序用“-”连接
            var plans = new List<(List<ShortCutItem> Group, ShortCutItem Master, string MergedShortCut, int RemovedCount)>();
            foreach (var group in groups)
            {
                var ordered = group
                    .OrderByDescending(x => x.Freq)
                    .ThenBy(x => x.ShortCut, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var master = ordered[0];

                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(master.ShortCut)) parts.Add(master.ShortCut.Trim());
                foreach (var dup in ordered.Skip(1))
                {
                    string sc = (dup.ShortCut ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(sc) &&
                        !parts.Any(p => string.Equals(p, sc, StringComparison.OrdinalIgnoreCase)))
                    {
                        parts.Add(sc);
                    }
                }
                string merged = string.Join("-", parts);
                plans.Add((group.ToList(), master, merged, group.Count() - 1));
            }

            int totalRemoved = plans.Sum(p => p.RemovedCount);

            // 3. 预览：列出每组的原目标与合并后的快捷词
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(string.Format(AppStrings.DedupConfirmHeader, plans.Count, totalRemoved));
            sb.AppendLine();
            foreach (var plan in plans)
            {
                string target = plan.Master.CommandLine ?? string.Empty;
                if (target.Length > 60) target = target.Substring(0, 60) + "…";
                sb.AppendLine(string.Format(AppStrings.DedupMergeLine, target, plan.MergedShortCut, plan.Master.Freq));
            }
            // 按钮文案已放在窗口底部，正文不再重复"确认合并 / 取消?"提示
            var confirmed = ConfirmDialogWindow.Confirm(this, AppStrings.DedupConfirmTitle,
                sb.ToString(), AppStrings.DedupConfirmYes, AppStrings.DedupConfirmNo, focusSecondary: false);
            if (!confirmed) return;

            // 4. 执行合并：主项快捷词更新为合并串，Freq 取组内最大；删除其余重复项
            var toRemove = new HashSet<ShortCutItem>();
            foreach (var plan in plans)
            {
                plan.Master.ShortCut = plan.MergedShortCut;
                int maxFreq = plan.Group.Max(x => x.Freq);
                plan.Master.Freq = maxFreq;
                foreach (var dup in plan.Group)
                {
                    if (!ReferenceEquals(dup, plan.Master)) toRemove.Add(dup);
                }
            }
            foreach (var item in toRemove)
            {
                all.Remove(item);
            }

            App.Config.RefreshPinyinCache();
            App.Config.Save();
            RefreshGrid(TxtFilter.Text);

            ConfirmDialogWindow.Confirm(this, AppStrings.DedupDoneTitle,
                string.Format(AppStrings.DedupDoneFormat, plans.Count, totalRemoved),
                AppStrings.OkButton, string.Empty, focusSecondary: false);
        }

        /// <summary>目标路径归一化：去首尾空白、统一大小写由调用方 GroupBy 比较器处理。</summary>
        private static string NormalizeTarget(string commandLine)
        {
            return (commandLine ?? string.Empty).Trim().TrimEnd('\\', '/');
        }

        private void BtnImport_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new WpfOpenFileDialog
            {
                Filter = AppStrings.LegacyImportFilter,
                Title = AppStrings.SelectLegacyTitle,
                // 与导出对称：导出默认落在程序目录，导入也从程序目录开局，
                // 「导出 → 隔天从程序目录导回」不用每次都手动跳目录。
                InitialDirectory = AppDomain.CurrentDomain.BaseDirectory
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    var imported = App.Config.ImportFromLegacyFile(dialog.FileName);
                    if (imported.Count > 0)
                    {
                        foreach (var newItem in imported)
                        {
                            // 手工编辑过的配置可能出现 null 字段，旧写法 x.ShortCut.Equals(...) 会抛空引用 → "导入失败"
                            var existing = App.Config.Settings.ShortCuts.FirstOrDefault(x =>
                                string.Equals(x.ShortCut, newItem.ShortCut, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(x.Name, newItem.Name, StringComparison.OrdinalIgnoreCase));

                            if (existing != null)
                            {
                                existing.CommandLine = newItem.CommandLine;
                                existing.Freq = Math.Max(existing.Freq, newItem.Freq);
                            }
                            else
                            {
                                App.Config.Settings.ShortCuts.Add(newItem);
                            }
                        }

                        App.Config.RefreshPinyinCache();
                        App.Config.Save();
                        RefreshGrid(TxtFilter.Text);

                        // 导入/导出提示统一走主题确认窗：同文件"保存修改"等提示已是 ConfirmDialog，
                        // 混用系统 MessageBox 会让同一窗口出现两种弹窗视觉
                        ConfirmDialogWindow.Confirm(this, AppStrings.ImportTitle,
                            string.Format(AppStrings.ImportSuccessFormat, imported.Count),
                            AppStrings.OkButton, string.Empty, focusSecondary: false);
                    }
                    else
                    {
                        ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleHint, AppStrings.ImportEmpty,
                            AppStrings.OkButton, string.Empty, focusSecondary: false);
                    }
                }
                catch (Exception ex)
                {
                    ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleError,
                        AppStrings.ImportFailPrefix + ex.Message,
                        AppStrings.OkButton, string.Empty, focusSecondary: false);
                }
            }
        }

        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new WpfSaveFileDialog
            {
                Filter = AppStrings.LegacyExportFilter,
                FileName = string.Format(AppStrings.ExportDefaultFileNameFormat, DateTime.Now),
                Title = AppStrings.ExportLegacyTitle,
                // 不指定 InitialDirectory 时，系统会用「上次访问过的文件夹」开局。
                // 绿色软件常从 U 盘、下载目录或桌面直接启动，那个目录跟 ALTRun 毫无关系，
                // 每次导出都要先手动跳一次。默认落在程序自己所在目录，符合「导出的列表就放程序旁边」的习惯。
                InitialDirectory = AppDomain.CurrentDomain.BaseDirectory
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    App.Config.ExportToLegacyFile(dialog.FileName);
                    ConfirmDialogWindow.Confirm(this, AppStrings.ExportTitle,
                        string.Format(AppStrings.ExportSuccessFormat, dialog.FileName),
                        AppStrings.OkButton, string.Empty, focusSecondary: false);
                }
                catch (Exception ex)
                {
                    ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleError,
                        AppStrings.ExportFailPrefix + ex.Message,
                        AppStrings.OkButton, string.Empty, focusSecondary: false);
                }
            }
        }

        private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            var btn = BtnCheckUpdate;
            // 按钮 Content 在 XAML 里是带图标和文字的 StackPanel 对象。
            // 必须保存对象引用本身：用 ToString() 会存下 "System.Windows.Controls.StackPanel"
            // 这个类型名字符串，弹窗结束后恢复的就是这串文字，按钮内容被永久破坏。
            object? originalContent = btn.Content;
            btn.IsEnabled = false;
            btn.Content = AppStrings.UpdateBtnChecking;

            try
            {
                var info = await UpdateCheckerService.CheckForUpdatesAsync();

                if (info.HasUpdate)
                {
                    string msg = string.Format(AppStrings.UpdateNewVersionBodyFormat, info.CurrentVersion, info.LatestVersion);

                    // 右"否"按钮默认聚焦：空格/回车/Esc/鼠标点击都能取消，避免误开链接
                    bool open = ConfirmDialogWindow.Confirm(this, AppStrings.UpdateTitleSoftware,
                        msg, AppStrings.YesButton, AppStrings.NoButton, focusSecondary: true, swapButtonColors: true);
                    if (open)
                    {
                        UpdateCheckerService.OpenUrl(info.ReleaseUrl);
                    }
                }
                else
                {
                    string statusDesc = string.IsNullOrEmpty(info.ErrorMessage)
                        ? AppStrings.UpdateLatest
                        : AppStrings.UpdateNoticePrefix + info.ErrorMessage;

                    string msg = string.Format(AppStrings.UpdateLatestWithNoticeBodyFormat,
                        info.CurrentVersion, UpdateCheckerService.RepoUrl, statusDesc);

                    // 右"否"按钮默认聚焦：空格/回车/Esc/鼠标点击都能取消，避免误开链接
                    bool open = ConfirmDialogWindow.Confirm(this, AppStrings.UpdateTitleVersion,
                        msg, AppStrings.YesButton, AppStrings.NoButton, focusSecondary: true, swapButtonColors: true);
                    if (open)
                    {
                        UpdateCheckerService.OpenUrl(UpdateCheckerService.RepoUrl);
                    }
                }
            }
            catch (Exception ex)
            {
                ConfirmDialogWindow.Confirm(this, AppStrings.MsgBoxTitleHint,
                    AppStrings.UpdateErrorPrefix + ex.Message, AppStrings.OkButton, string.Empty, focusSecondary: false);
            }
            finally
            {
                btn.IsEnabled = true;
                btn.Content = originalContent;
            }
        }

        /// <summary>
        /// 关闭前收尾：把"点新建项"可能留下的占位条目处理掉。
        /// 原来的实现是一点"新建项"就 Insert + Save 一条 new / 新快捷方式 / 空命令行，
        /// 而 _pendingNewItem 只有在"再点一次新建项"时才可能被询问保存。
        /// 于是"点新建项 → 什么都不填 → Esc 关闭"会在配置里永久留下一条脏条目，
        /// 主界面候选项里也能搜到它。这里在关闭时统一收口：
        /// ・仍是占位值（或缺少快捷词/名称，本来就不该落盘）→ 直接从配置移除并保存；
        /// ・用户已填内容但没点"保存修改" → 先把编辑框内容写回并静默保存，避免输入白丢。
        /// </summary>
        private void ResolvePendingNewItem()
        {
            var pending = _pendingNewItem;
            _pendingNewItem = null;
            if (pending == null) return;

            var all = App.Config.Settings.ShortCuts;
            if (!all.Any(x => ReferenceEquals(x, pending)))
            {
                // 已被删除或在其他路径清理过，无需处理
                return;
            }

            // 正在编辑该占位项：把编辑框里的最新内容写回（保持与"保存修改"一致的行为）
            if (ReferenceEquals(_selectedItem, pending))
            {
                pending.ShortCut = EditShortCut.Text.Trim();
                pending.Name = EditName.Text.Trim();
                pending.CommandLine = EditCommandLine.Text.Trim();
                pending.ParamType = GetSelectedParamType();
            }

            bool hasRequired = !string.IsNullOrWhiteSpace(pending.ShortCut) &&
                               !string.IsNullOrWhiteSpace(pending.Name);

            if (!hasRequired || IsUntouchedPlaceholder(pending))
            {
                all.Remove(pending);
                App.Config.RefreshPinyinCache();
                App.Config.Save();
                AppLog.Write($"[ALTRun] 关闭管理中心：清理未保存的新建占位项 ShortCut={pending.ShortCut} Name={pending.Name}");
                return;
            }

            // 有实际内容但用户没点“保存修改”：静默保存，避免"填了却没生效"
            pending.IsDraft = false;   // 草稿转正，否则下面的 Save 仍会把它摘出、等于没保存
            App.Config.RefreshPinyinCache(pending);
            App.Config.Save();
            AppLog.Write($"[ALTRun] 关闭管理中心：自动保存未确认的新建项 ShortCut={pending.ShortCut}");
        }

        /// <summary>是否仍是"新建项"的原始占位值（用户一个字都没填）。</summary>
        private static bool IsUntouchedPlaceholder(ShortCutItem item)
        {
            return string.Equals((item.ShortCut ?? "").Trim(), "new", StringComparison.OrdinalIgnoreCase)
                && string.Equals((item.Name ?? "").Trim(), AppStrings.NewShortCutName, StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(item.CommandLine);
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            ResolvePendingNewItem();
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            // 窗口已关闭，防抖计时器再跑一次只会白白拖着一个不可见的窗口引用
            _filterDebounceTimer.Stop();

            AppLog.WriteDebug($"[ManageSel] Closed Hash={GetHashCode()} " +
                         $"存活ManageWindow数={System.Windows.Application.Current.Windows.OfType<ManageWindow>().Count()}");
            base.OnClosed(e);
        }
    }
}
