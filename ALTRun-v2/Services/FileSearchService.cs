using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ALTRun.Models;
using ALTRun.Services.FileSearch;

namespace ALTRun.Services
{
    /// <summary>
    /// `f ` 前缀的文件 / 文件夹搜索（编排层）。
    /// <para>
    /// 本身不实现任何检索，只做三件事：
    /// ① 按顺序挑选可用的 <see cref="IFileSearchProvider"/>（Everything IPC → es.exe → 目录枚举）；
    /// ② 把命中结果重排成"用户最可能想要的那十条"；
    /// ③ 把路径转成主界面认识的 <see cref="ShortCutItem"/>。
    /// </para>
    /// <para>
    /// 这样拆的好处：新增一种检索方式只需实现一个适配器并加进 <see cref="Providers"/>，
    /// 排序与展示规则对所有来源保持一致；某个适配器坏掉也只影响它自己那条路。
    /// </para>
    /// <para>
    /// 所有磁盘 / 跨进程操作都在线程池里做，UI 线程只拿最终列表；每个适配器自带硬超时，
    /// 任何异常都降级为"空结果 + 日志"，不影响主界面可用性。
    /// </para>
    /// </summary>
    internal static class FileSearchService
    {
        /// <summary>最终展示条数。</summary>
        private const int MaxResults = 10;

        /// <summary>向搜索引擎多取几倍候选再本地重排，避免"取十条全被系统目录占满"。</summary>
        private const int FetchMultiplier = 3;

        /// <summary>
        /// 检索适配器，<b>顺序即优先级</b>。
        /// 前两个是 Everything 的两种接法（IPC 优先，因为不起外部进程）；
        /// 最后一个是永远可用的兜底，必须放末尾。
        /// </summary>
        private static readonly IFileSearchProvider[] Providers =
        {
            new EverythingIpcProvider(),
            new EverythingEsProvider(),
            new FolderEnumerationProvider()
        };

        private static bool _engineLogged;

        /// <summary>当前环境是否有可用的全盘搜索能力（Everything 在跑，或找到了 es.exe）。</summary>
        public static bool IsEverythingAvailable => Providers[0].IsAvailable || Providers[1].IsAvailable;

        /// <summary>当前实际会使用的引擎名，用于日志与诊断。</summary>
        public static string ActiveEngineName
        {
            get
            {
                foreach (IFileSearchProvider provider in Providers)
                {
                    if (provider.IsAvailable) return provider.Name;
                }
                return "无";
            }
        }

        /// <summary>
        /// 搜索文件。永不抛异常：调用方（搜索热路径）不需要为它加 try/catch。
        /// </summary>
        public static async Task<List<ShortCutItem>> SearchAsync(string keyword, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(keyword)) return new List<ShortCutItem>();

            try
            {
                List<string> paths = await Task.Run(() => SearchCore(keyword, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return BuildItems(paths);
            }
            catch (OperationCanceledException)
            {
                return new List<ShortCutItem>();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[ALTRun] 文件搜索失败（本次降级为空结果）: {ex.Message}", ex);
                return new List<ShortCutItem>();
            }
        }

        private static List<string> SearchCore(string keyword, CancellationToken ct)
        {
            if (!_engineLogged)
            {
                _engineLogged = true;
                AppLog.Write($"[ALTRun] 文件搜索引擎: {ActiveEngineName}");
            }

            foreach (IFileSearchProvider provider in Providers)
            {
                if (!provider.IsAvailable) continue;

                List<string> hits;
                try
                {
                    hits = provider.Search(keyword, MaxResults * FetchMultiplier, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 适配器契约要求自己吞异常，这里是最后一道防线：一个引擎炸了不该影响后面的
                    AppLog.Warn($"[ALTRun] 搜索适配器 {provider.Name} 抛异常，继续尝试下一个: {ex.Message}");
                    continue;
                }

                if (hits.Count == 0)
                {
                    // 空结果可能是"确实没有匹配"，也可能是"这条路过不通 / 索引还没建完"，
                    // 两种情况都继续尝试下一档，比让用户看到空白更稳妥。
                    AppLog.WriteDebug($"[ALTRun] 适配器 {provider.Name} 无命中，继续下一个");
                    continue;
                }

                AppLog.WriteDebug($"[ALTRun] 适配器 {provider.Name} 命中 {hits.Count} 条");
                return Rank(hits, keyword);
            }

            return new List<string>();
        }

        /// <summary>
        /// 命中结果重排：文件名与关键词完全一致 &gt; 前缀一致 &gt; 包含；
        /// 同档次里"文件优先于目录、路径更浅优先"，并剔掉 WinSxS / Installer 这类
        /// 用户永远不会在这里打开的目录。
        /// </summary>
        private static List<string> Rank(List<string> paths, string keyword)
        {
            var ranked = new List<(string Path, int Score)>(paths.Count);

            foreach (string path in paths)
            {
                if (PathProbe.IsNoisePath(path)) continue;
                ranked.Add((path, ScorePath(path, keyword)));
            }

            ranked.Sort((a, b) =>
            {
                int byScore = b.Score.CompareTo(a.Score);
                return byScore != 0 ? byScore : a.Path.Length.CompareTo(b.Path.Length);
            });

            var result = new List<string>(Math.Min(ranked.Count, MaxResults));
            foreach (var entry in ranked)
            {
                result.Add(entry.Path);
                if (result.Count >= MaxResults) break;
            }

            // 极端情况：全被判成噪声（比如整盘只有 WinSxS 命中），仍回退到原始顺序，避免"突然搜不到"
            if (result.Count == 0) result.AddRange(paths.Take(MaxResults));
            return result;
        }

        private static int ScorePath(string path, string keyword)
        {
            int score = 0;

            string name = Path.GetFileName(path);
            string stem = Path.GetFileNameWithoutExtension(path);

            if (string.Equals(stem, keyword, StringComparison.OrdinalIgnoreCase)) score += 100;
            else if (name.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) score += 60;
            else if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) score += 30;

            if (!PathProbe.IsDirectory(path)) score += 15;              // 同名时文件比目录更可能是用户要找的
            score -= PathProbe.CountSeparators(path) * 2;               // 目录越深越靠后

            return score;
        }

        // ──────────────────────────────────────────────────────────
        //  结果 → 候选项
        // ──────────────────────────────────────────────────────────

        private static List<ShortCutItem> BuildItems(List<string> paths)
        {
            var items = new List<ShortCutItem>(paths.Count);

            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                bool isDir = PathProbe.IsDirectory(path);

                string name = Path.GetFileName(path.TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(name)) name = path;

                items.Add(new ShortCutItem
                {
                    // 徽标统一显示 f（与触发前缀一致），不占用真实快捷词空间；
                    // IsSpecialCommand = true 让右键菜单只提供"打开所在目录/复制路径"这类安全动作。
                    ShortCut = "f",
                    Name = isDir ? name + "  📁" : name,
                    CommandLine = path,
                    WorkingDir = isDir ? path : (Path.GetDirectoryName(path) ?? string.Empty),
                    Freq = 0,
                    IsSpecialCommand = true,
                    DisplayIndex = ((i + 1) % 10).ToString()
                });
            }

            return items;
        }
    }
}
