using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace ALTRun.Services.FileSearch
{
    /// <summary>
    /// 适配器三：常用目录轻量枚举（最后兜底）。
    /// <para>
    /// 只扫用户在设置里给的 3~5 个根目录，限深 3 层、限时 500ms、限扫描条目数，超限即返回已有结果。
    /// <b>刻意不把整个盘符当根</b>，也绝不在后台建索引——单盘全盘枚举会卡鼠标，
    /// 索引数据库则会让"绿色单文件、常驻十几 MB"的定位彻底失效。
    /// </para>
    /// </summary>
    internal sealed class FolderEnumerationProvider : IFileSearchProvider
    {
        private const int BudgetMs = 500;
        private const int MaxDepth = 3;
        private const int MaxScanned = 4000;

        public string Name => "常用目录枚举";

        // 这条永远可用：最坏情况是枚举完一无所获，但不会比"没装 Everything"更差。
        public bool IsAvailable => true;

        public List<string> Search(string keyword, int maxResults, CancellationToken ct)
        {
            var results = new List<string>();
            var stopwatch = Stopwatch.StartNew();
            int scanned = 0;

            foreach (string root in GetRoots())
            {
                if (ct.IsCancellationRequested) return results;

                bool rootExists;
                try { rootExists = Directory.Exists(root); }
                catch (Exception ex)
                {
                    AppLog.WriteDebug($"[ALTRun] 判断搜索根目录是否存在失败 {root}: {ex.Message}");
                    rootExists = false;
                }
                if (!rootExists) continue;

                var pending = new Stack<(string Dir, int Depth)>();
                pending.Push((root, 0));

                while (pending.Count > 0)
                {
                    if (ct.IsCancellationRequested) return results;
                    if (stopwatch.ElapsedMilliseconds > BudgetMs) return results;
                    if (scanned > MaxScanned) return results;

                    var (dir, depth) = pending.Pop();

                    IEnumerable<string> entries;
                    try
                    {
                        entries = Directory.EnumerateFileSystemEntries(dir);
                    }
                    catch (Exception ex)
                    {
                        AppLog.WriteDebug($"[ALTRun] 枚举目录失败 {dir}: {ex.Message}");
                        continue;   // 权限不足 / 目录消失：跳过，不影响其它目录
                    }

                    try
                    {
                        foreach (string entry in entries)
                        {
                            if (++scanned > MaxScanned) return results;
                            if (stopwatch.ElapsedMilliseconds > BudgetMs) return results;

                            string name = Path.GetFileName(entry);
                            if (name.Length == 0 || name[0] == '.') continue;

                            if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                results.Add(entry);
                                if (results.Count >= maxResults) return results;
                            }

                            if (depth >= MaxDepth) continue;
                            if (!PathProbe.IsDirectory(entry)) continue;
                            if (PathProbe.IsNoisyDirectory(name)) continue;

                            pending.Push((entry, depth + 1));
                        }
                    }
                    catch (Exception ex)
                    {
                        // 枚举中途被外部删除/占用：放弃这个目录即可
                        AppLog.WriteDebug($"[ALTRun] 枚举中断，跳过目录 {dir}: {ex.Message}");
                    }
                }
            }

            return results;
        }

        /// <summary>
        /// 回退枚举的根目录：优先用用户在配置里给的，未配置则给一份"够用且不越界"的默认集合。
        /// </summary>
        private static IEnumerable<string> GetRoots()
        {
            var configured = App.Config?.Settings?.FileSearchRoots;
            if (configured != null && configured.Count > 0)
            {
                foreach (string root in configured)
                {
                    if (!string.IsNullOrWhiteSpace(root)) yield return root.Trim();
                }
                yield break;
            }

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var defaults = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Path.Combine(profile, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            };

            foreach (string dir in defaults)
            {
                if (!string.IsNullOrWhiteSpace(dir)) yield return dir;
            }
        }
    }
}
