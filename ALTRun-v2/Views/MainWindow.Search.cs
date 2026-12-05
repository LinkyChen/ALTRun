using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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
        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 只有可见性真的变了才赋值：WPF 依赖属性虽会短路相同值，但这里连比较都省下来
            var wanted = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (PlaceholderText.Visibility != wanted)
            {
                PlaceholderText.Visibility = wanted;
            }

            // 程序内部清空输入（隐藏窗口时）不需要再搜一次
            if (_suspendSearch) return;

            // 防抖：重置定时器，连续输入只在最后一次停顿后触发一次搜索
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }

        private void PerformSearch()
        {
            // 立即执行时取消待触发的防抖，避免随后又重复搜索一次
            _searchDebounceTimer.Stop();

            string query = SearchBox.Text;
            _currentResult = SearchEngine.Search(query, App.Config.Settings.ShortCuts);

            // 原地同步到固定显示集合，避免整体替换 ItemsSource 导致 10 行容器全量重建
            SyncDisplayItems(_currentResult.Items);

            // 搜索结果重建后重置到第一项，并同步逻辑索引（SelectedIndex 会被布局重置，不能作为真相源）
            _selectedResultIndex = _currentResult.Items.Count > 0 ? 0 : -1;
            if (_selectedResultIndex >= 0)
            {
                ResultListBox.SelectedIndex = 0;
            }

            EmptyHintText.Visibility = _currentResult.Items.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            ResetListScrollToTop();

            // 文件搜索是唯一需要磁盘 IO 的候选来源，异步补入（普通候选项在上面已经出结果）
            StartFileSearch(query);
        }

        // ══════════════════════════════════════════════════════════════
        //  `f 关键词` 异步文件搜索
        //  用递增 token + 文本比对双重校验丢弃过期结果：
        //  用户连续敲字时会有多个查询在飞，谁后到不重要，只认"最后一次输入"的结果。
        // ══════════════════════════════════════════════════════════════

        private int _fileSearchToken;
        private CancellationTokenSource? _fileSearchCts;

        private void StartFileSearch(string query)
        {
            // 不是文件搜索：取消在途查询，避免旧结果在后续输入里冒出来
            if (!SearchEngine.TryParseFileQuery(query, out string keyword))
            {
                _fileSearchCts?.Cancel();
                return;
            }

            _fileSearchCts?.Cancel();
            var cts = new CancellationTokenSource();
            _fileSearchCts = cts;
            int token = ++_fileSearchToken;

            // 文件结果尚未返回期间不要显示"无匹配结果"，否则用户会先看到一句空提示再看到列表
            EmptyHintText.Visibility = Visibility.Collapsed;

            _ = RunFileSearchAsync(keyword, query, token, cts.Token);
        }

        private async Task RunFileSearchAsync(string keyword, string query, int token, CancellationToken ct)
        {
            var files = await FileSearchService.SearchAsync(keyword, ct);

            // 过期结果直接丢弃：token 变了说明有更新的查询，文本变了说明用户已经改了输入
            if (token != _fileSearchToken || ct.IsCancellationRequested) return;
            if (!string.Equals(SearchBox.Text, query, StringComparison.Ordinal)) return;

            var merged = new List<ShortCutItem>(_currentResult.Items.Count + files.Count);
            merged.AddRange(_currentResult.Items);

            var seen = new HashSet<string>(
                _currentResult.Items.Select(x => x.CommandLine ?? string.Empty),
                StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                if (seen.Add(file.CommandLine ?? string.Empty)) merged.Add(file);
            }

            _currentResult = new SearchResult
            {
                Items = merged,
                ExtractedParam = _currentResult.ExtractedParam,
                RawQuery = _currentResult.RawQuery
            };

            SyncDisplayItems(merged);

            // 保留用户当前的选择位置；列表变短时收敛到末项
            if (merged.Count == 0)
            {
                _selectedResultIndex = -1;
            }
            else
            {
                _selectedResultIndex = Math.Max(0, Math.Min(_selectedResultIndex, merged.Count - 1));
                ResultListBox.SelectedIndex = _selectedResultIndex;
            }

            EmptyHintText.Visibility = merged.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 把搜索结果同步到固定的显示集合。
        /// 条目数不变时逐项「原地更新」（容器与选中态都保留），数量变化时才重建集合。
        /// 目的：让打字过程中 ListBox 不再反复销毁/重建 10 行数据模板容器。
        /// </summary>
        private void SyncDisplayItems(List<ShortCutItem> source)
        {
            if (_displayItems.Count == source.Count)
            {
                for (int i = 0; i < source.Count; i++)
                {
                    // 必须整对象同步（含 Id）：右键菜单的删除/编辑按 Id 定位原始配置项，
                    // 只同步显示字段会导致「该行换了内容、却删掉上一行的条目」。
                    _displayItems[i].CopyDisplayStateFrom(source[i]);
                }
                return;
            }

            _displayItems.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                _displayItems.Add(source[i]);
            }
        }

        /// <summary>
        /// 统一设置当前候选项：同步逻辑索引与 ListBox 视觉选中，并把目标项滚入视野。
        /// 滚轮/上下键都通过本方法，确保“运行一次后再次呼出、SelectedIndex 被重置为 -1”时仍能连续切换。
        /// </summary>
        private void SetSelectedResult(int index)
        {
            int count = ResultListBox.Items.Count;
            if (count == 0)
            {
                _selectedResultIndex = -1;
                return;
            }
            index = Math.Max(0, Math.Min(count - 1, index));
            _selectedResultIndex = index;
            ResultListBox.SelectedIndex = index;
            ResultListBox.ScrollIntoView(ResultListBox.Items[index]);
        }


        /// <summary>
        /// 键盘执行类操作前调用：若还有防抖未落地，先同步执行一次，确保基于最新输入结果操作。
        /// </summary>
        private void FlushPendingSearch()
        {
            if (_searchDebounceTimer.IsEnabled)
            {
                PerformSearch();
            }
        }

        private void ResetListScrollToTop()
        {
            try
            {
                // 优先用 Loaded 时缓存的引用，避免每次搜索都递归遍历视觉树
                var scrollViewer = _resultScrollViewer ?? FindVisualChild<ScrollViewer>(ResultListBox);
                scrollViewer?.ScrollToTop();

                // 必须用显示集合里的实例：原地更新后 ResultListBox.Items 指向 _displayItems，
                // 传入 _currentResult.Items 里的旧对象会被 ListBox 视为不在集合中。
                if (_displayItems.Count > 0)
                {
                    ResultListBox.ScrollIntoView(_displayItems[0]);
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] MainWindow.xaml.cs:609 静默异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 鼠标滚轮：每格切换一个候选项。候选全部可见时列表本身不会滚动；
        /// 候选超出可视区时 ScrollIntoView 会把新选中项滚入视野。
        /// </summary>
        private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            FlushPendingSearch();
            if (ResultListBox.Items.Count == 0) return;

            int steps = Math.Max(1, Math.Abs(e.Delta) / 120);
            if (e.Delta > 0) steps = -steps; // 向上滚动选中上一项

            // 关键：以逻辑索引为起点，绝不读 ListBox.SelectedIndex。
            // 窗口 Hide/Show 或布局刷新会把 SelectedIndex 重置为 -1，若据此计算，
            // 每次向下滚都会得到 -1 + 1 = 0，表现就是“永远停在第 1 项”。
            int current = _selectedResultIndex;
            if (current < 0 || current >= ResultListBox.Items.Count)
            {
                // 兜底：逻辑索引失效时，向下滚从 -1 起步落到第 1 项，向上滚从末尾倒着选
                current = steps < 0 ? ResultListBox.Items.Count : -1;
            }
            int target = Math.Min(ResultListBox.Items.Count - 1, Math.Max(0, current + steps));

            if (target != current)
            {
                SetSelectedResult(target);
            }
            else
            {
                // 目标与逻辑索引一致时也要确保视觉选中被重新应用（SelectedIndex 可能已被重置）
                ResultListBox.SelectedIndex = target;
                ResultListBox.ScrollIntoView(ResultListBox.Items[target]);
            }
            e.Handled = true;
        }

        /// <summary>
        /// 取当前逻辑选中的候选项。绝不读 ListBox.SelectedItem —— 替换 ItemsSource 后，
        /// 它（与集合视图的 CurrentItem 同步时）会残留上一次的旧项对象，导致
        /// “候选项显示正常变化，但执行时永远运行同一项（如记事本）”。
        /// 唯一真相源是 _currentResult.Items + _selectedResultIndex。
        /// </summary>
        private ShortCutItem? GetSelectedResultItem()
        {
            if (_selectedResultIndex < 0 || _selectedResultIndex >= _currentResult.Items.Count)
                return null;
            return _currentResult.Items[_selectedResultIndex];
        }

        /// <summary>
        /// 执行当前选中项。
        /// <para>
        /// 不在 UI 线程里跑 <c>Process.Start</c>：<c>UseShellExecute=true</c> 会对目标映像做安全验证，
        /// 大体积 exe 首次启动实测可阻塞数秒（191 MB 的 omap.exe 冷启动 5.8s、热态 44ms），
        /// 期间整个界面无响应。这里先隐藏窗口，再交给专用 STA 线程执行。
        /// </para>
        /// <para>
        /// 必须是 STA 而不是线程池：<c>COPY:</c> 模式（计算结果回车复制）要写剪贴板，
        /// <c>%c</c> 宏要读剪贴板，WPF 的 Clipboard 在 MTA 线程上会直接抛
        /// "Current thread must be set to single thread apartment (STA)"。
        /// </para>
        /// </summary>
        private void ExecuteSelectedItem(bool runAsAdmin)
        {
            if (GetSelectedResultItem() is not ShortCutItem item)
            {
                return;
            }

            string param = _currentResult.ExtractedParam;
            // HideWindow 会清空输入框；失败后要把界面还回来时用它回填，用户还能接着改条目
            string pendingQuery = SearchBox.Text;

            // 先隐藏：按下执行键后界面立刻消失，不必等进程真正创建完成
            HideWindow();

            var worker = new Thread(() =>
            {
                bool success = false;
                string? errorMessage = null;
                ExecFailReason reason = ExecFailReason.Other;

                try
                {
                    success = CommandExecutor.Execute(item, param, runAsAdmin, out errorMessage, out reason);
                }
                catch (Exception ex)
                {
                    // 后台线程未处理异常会直接终止进程；CommandExecutor 内部只包了 Process.Start，
                    // 系统指令、环境变量展开等仍在 try 之外，这里兜住并降级成"启动失败"提示
                    AppLog.Write($"[ALTRun] 后台启动未捕获异常: {item.CommandLine}", ex);
                    success = false;
                    reason = ExecFailReason.Other;
                    errorMessage = AppStrings.LaunchFailedTip;
                }

                // 收尾必须回 UI 线程：Freq/LastUsedAt 要写回原始配置项，提示窗也是 UI 对象
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (success)
                        {
                            // 搜索结果是 Clone 副本，Freq 自增发生在副本上；按 Id 同步回原始配置项才能持久化
                            var original = App.Config.Settings.ShortCuts.FirstOrDefault(x => x.Id == item.Id);
                            if (original != null)
                            {
                                original.Freq = item.Freq;

                                // 最近使用时间：空输入页"用过但没置顶"的那一档按它倒序排。
                                // 必须落在原始项上（副本不会进配置），一次执行只写一次，不额外触发写盘——
                                // 下面的 MarkDirty 会把 Freq 与 LastUsedAt 一起合并保存。
                                original.LastUsedAt = DateTimeOffset.Now.ToUnixTimeSeconds();
                            }
                            App.Config.MarkDirty();
                            return;
                        }

                        // UserCancelled：用户已主动拒绝 UAC，静默返回，不弹任何窗口
                        if (reason == ExecFailReason.UserCancelled) return;

                        // 失败时界面已经隐藏：提示窗以主窗口为 Owner，主窗口不可见会把提示一起藏掉，
                        // 所以先把主界面还回来、回填刚才的输入，再按原分类给提示
                        if (!IsVisible)
                        {
                            ShowAndActivate();
                            SearchBox.Text = pendingQuery;
                            SearchBox.CaretIndex = pendingQuery.Length;
                            PerformSearch();
                        }

                        if (reason == ExecFailReason.TargetMissing)
                        {
                            // 只有"确实找不到目标"才提示"删除 or 检查"——这条提示带删除按钮，误判会引导误删
                            ShowMissingFileTip(errorMessage ?? AppStrings.FileNotFound, item);
                        }
                        else if (reason == ExecFailReason.AccessDenied && !string.IsNullOrEmpty(errorMessage))
                        {
                            // 没有权限：条目本身有效，提示窗不给删除按钮，避免误导
                            ShowMissingFileTip(errorMessage, item, canDelete: false);
                        }
                        else
                        {
                            // 其它未知失败：给中性提示，同样不提供删除按钮
                            ShowMissingFileTip(AppStrings.LaunchFailedTip, item, canDelete: false);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    // 应用正在退出时 Dispatcher 已关闭，BeginInvoke 会抛；此时结果已无意义，记一笔即可
                    AppLog.Write($"[ALTRun] 执行结果回投 UI 失败: {ex.Message}");
                }
            })
            {
                IsBackground = true,
                Name = "ALTRun.Execute"
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

    }
}
