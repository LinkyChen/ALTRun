using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace ALTRun.Models
{
    public enum ParamType
    {
        ptNone,
        ptNoEncoding,
        ptURLQuery,
        ptUTF8Query
    }

    /// <summary>
    /// 快捷项数据模型。
    /// 注意：必须是普通 class（身份相等），不能用 record！record 的编译器生成 GetHashCode
    /// 会哈希所有字段值，而本模型的核心字段（ShortCut/Name/CommandLine）在管理界面可编辑——
    /// 保存时字段一变，对象的哈希码就变，WPF DataGrid 内部以对象为键的容器/选中映射
    /// （哈希表）立刻找不到原条目，"移除旧选中"静默失败，留下僵尸选中记录：
    /// 表现为 Single 模式下 SelectedItems 出现 2 条、A/B 两行同时高亮、文本框被残留事件改回旧行。
    /// 用身份相等后哈希码终生不变，该问题从机制上消失。
    /// </summary>
    public sealed class ShortCutItem : INotifyPropertyChanged
    {
        // 管理界面 DataGrid 的四列直接绑定到这些属性。实现 INotifyPropertyChanged 后，
        // 下方文本框修改并保存时单元格会自动刷新，不需要调用 Items.Refresh() 重建所有行容器
        // （重建会让 DataGrid 的视觉选中 / SelectedItem / 文本框三者脱节，表现为选中卡住）。
        public event PropertyChangedEventHandler? PropertyChanged;

        private void Notify([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private string _shortCut = string.Empty;
        private string _name = string.Empty;
        private string _commandLine = string.Empty;
        private string _displayIndex = string.Empty;
        private int _freq;
        private bool _pinned;
        private long _lastUsedAt;

        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string ShortCut
        {
            get => _shortCut;
            set { if (_shortCut != value) { _shortCut = value; Notify(); } }
        }

        public string Name
        {
            get => _name;
            set { if (_name != value) { _name = value; Notify(); } }
        }

        public string CommandLine
        {
            get => _commandLine;
            set { if (_commandLine != value) { _commandLine = value; Notify(); } }
        }

        public string WorkingDir { get; set; } = string.Empty;

        public int Freq
        {
            get => _freq;
            set { if (_freq != value) { _freq = value; Notify(); } }
        }

        public ParamType ParamType { get; set; } = ParamType.ptNone;

        /// <summary>
        /// 置顶：空输入页优先展示。写入配置持久化，老配置缺该字段时按 false 处理（100% 向后兼容）。
        /// </summary>
        public bool Pinned
        {
            get => _pinned;
            set
            {
                if (_pinned != value)
                {
                    _pinned = value;
                    Notify();
                    // 表格里的"置顶"标记列绑定 PinMark，必须一并通知，否则勾掉置顶后图标不消失
                    Notify(nameof(PinMark));
                }
            }
        }

        /// <summary>
        /// 最近使用时间（Unix 秒，0 表示从未使用）。
        /// 用 long 而不是 DateTime：JSON 里是纯数字，不依赖时区/格式串，也不会被反序列化默认值干扰。
        /// </summary>
        public long LastUsedAt
        {
            get => _lastUsedAt;
            set { if (_lastUsedAt != value) { _lastUsedAt = value; Notify(); } }
        }

        /// <summary>管理界面"置顶"列的显示标记（只读派生，不参与序列化）。</summary>
        [JsonIgnore]
        public string PinMark => _pinned ? "📌" : string.Empty;

        /// <summary>
        /// 草稿标记：仅"管理中点新建项"产生的占位条目会置 true。
        /// 它只存在于内存，ConfigManager.Save() 序列化时会把草稿临时摘出——
        /// 这样即使中途有别的路径（执行快捷项触发频次自增的延迟保存、切主题等）
        /// 意外调用了 Save()，占位项也不会被写进磁盘。
        /// </summary>
        [JsonIgnore]
        public bool IsDraft { get; set; }

        [JsonIgnore]
        public string PinyinInitials { get; set; } = string.Empty;

        [JsonIgnore]
        public string PinyinShortcut { get; set; } = string.Empty;

        [JsonIgnore]
        public string PinyinFull { get; set; } = string.Empty;

        // 预计算的小写缓存：搜索时直接复用，避免每个字符都执行 ToLowerInvariant 分配新字符串
        [JsonIgnore]
        public string LowerShortCut { get; set; } = string.Empty;

        [JsonIgnore]
        public string LowerName { get; set; } = string.Empty;

        [JsonIgnore]
        public string LowerPinyinInitials { get; set; } = string.Empty;

        [JsonIgnore]
        public string LowerPinyinShortcut { get; set; } = string.Empty;

        [JsonIgnore]
        public ImageSource? IconSource { get; set; }

        [JsonIgnore]
        public string DisplayIndex
        {
            get => _displayIndex;
            // 必须是可通知属性：主界面采用「原地更新候选对象」而非重建 ItemsSource，
            // 若这里不通知，序号徽标在排序变化时不会刷新，会显示上一轮的旧序号。
            set { if (_displayIndex != value) { _displayIndex = value; Notify(); } }
        }

        [JsonIgnore]
        public int MatchScore { get; set; } = 0;

        [JsonIgnore]
        public bool IsSpecialCommand { get; set; } = false;

        /// <summary>
        /// 复制出一个用于展示/搜索的副本：显式复制所有持久化字段与拼音/小写缓存；
        /// 运行时字段（图标、序号、匹配分、特殊命令标记）显式重置——这些属于展示态，
        /// 不应从源项继承，需由搜索/渲染流程重新计算。
        /// 新增字段时务必同步在这里补一行拷贝，避免漏拷。
        /// </summary>
        public ShortCutItem CopyForDisplay()
        {
            return new ShortCutItem
            {
                Id = Id,
                ShortCut = ShortCut,
                Name = Name,
                CommandLine = CommandLine,
                WorkingDir = WorkingDir,
                Freq = Freq,
                ParamType = ParamType,
                Pinned = Pinned,
                LastUsedAt = LastUsedAt,
                PinyinInitials = PinyinInitials,
                PinyinShortcut = PinyinShortcut,
                PinyinFull = PinyinFull,
                LowerShortCut = LowerShortCut,
                LowerName = LowerName,
                LowerPinyinInitials = LowerPinyinInitials,
                LowerPinyinShortcut = LowerPinyinShortcut,
                IconSource = null,
                DisplayIndex = string.Empty,
                MatchScore = 0,
                IsSpecialCommand = false
            };
        }

        /// <summary>
        /// 把另一个条目的状态整体写入本实例，且**不改变对象身份**。
        /// <para>
        /// 主界面用它做「原地更新」：ListBox 的容器与选中态得以保留，不必每次搜索都重建 10 行视觉树。
        /// </para>
        /// <para>
        /// ⚠ 必须与 <see cref="CopyForDisplay"/> 保持字段一致——尤其是 <see cref="Id"/>：
        /// 右键菜单的「删除 / 编辑」是按 Id 定位原始配置项的，若只同步显示字段而漏掉 Id，
        /// 该行换了内容后仍会去删/改上一行对应的条目（静默删错东西）。
        /// </para>
        /// </summary>
        public void CopyDisplayStateFrom(ShortCutItem src)
        {
            if (src == null || ReferenceEquals(src, this)) return;

            Id = src.Id;
            ShortCut = src.ShortCut;
            Name = src.Name;
            CommandLine = src.CommandLine;
            WorkingDir = src.WorkingDir;
            Freq = src.Freq;
            ParamType = src.ParamType;
            Pinned = src.Pinned;
            LastUsedAt = src.LastUsedAt;

            PinyinInitials = src.PinyinInitials;
            PinyinShortcut = src.PinyinShortcut;
            PinyinFull = src.PinyinFull;
            LowerShortCut = src.LowerShortCut;
            LowerName = src.LowerName;
            LowerPinyinInitials = src.LowerPinyinInitials;
            LowerPinyinShortcut = src.LowerPinyinShortcut;

            IsSpecialCommand = src.IsSpecialCommand;
            DisplayIndex = src.DisplayIndex;
            MatchScore = src.MatchScore;

            // 与 CopyForDisplay 一致：图标属于展示态，由渲染流程重新决定，不在此继承
            IconSource = null;
        }
    }
}
