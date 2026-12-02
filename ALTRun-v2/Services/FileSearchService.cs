using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ALTRun.Models;
using Microsoft.Win32;

namespace ALTRun.Services
{
    /// <summary>
    /// `f ` 前缀的文件 / 文件夹搜索。
    /// <para>
    /// 策略（刻意保持"轻"）：
    /// ① Everything 正在运行 → 走它的原生 IPC（WM_COPYDATA，不需要 es.exe），全盘秒搜由它负责；
    /// ② IPC 不可用但找到了 es.exe → 走 es.exe 命令行（老机器 / 关掉了 IPC 的场景）；
    /// ③ 都没有时，只枚举用户在设置里给的 3~5 个根目录（桌面 / 下载 / 文档 / 图片），
    ///    限深 3 层、限时 500ms、限扫描条目数，超限即返回已有结果；
    /// ④ <b>绝不后台建全盘索引</b> —— 索引数据库是启动器最大的复杂度来源，
    ///    与本项目"绿色单文件、常驻十几 MB"的定位直接冲突。
    /// </para>
    /// <para>
    /// 所有磁盘操作都在线程池里做，UI 线程只拿最终列表；外部进程有硬超时，超时即 Kill，
    /// 任何异常都降级为"空结果 + 日志"，不影响主界面可用性。
    /// </para>
    /// </summary>
    internal static class FileSearchService
    {
        private const int MaxResults = 10;

        // 查询本身很快（Everything 常驻内存），但「开机后第一次」可能撞上它建索引，给到 1.5 秒。
        // 查询在工作线程上跑，用户继续输入会立即取消，不存在"卡住 UI"的风险。
        private const int EverythingTimeoutMs = 1500;
        private const int FallbackBudgetMs = 500;
        private const int FallbackMaxDepth = 3;
        private const int FallbackMaxScanned = 4000;

        /// <summary>向搜索引擎多取几倍候选再本地重排，最终仍只显示 <see cref="MaxResults"/> 条。</summary>
        private const int FetchMultiplier = 3;

        /// <summary>es.exe 路径缓存：查一次注册表/常见目录就够了，不必每次敲字都找一遍。</summary>
        private static string? _cachedEsPath;
        private static bool _lookupDone;
        private static bool _engineLogged;

        /// <summary>当前环境是否有可用的全盘搜索能力（Everything 在跑，或找到了 es.exe）。</summary>
        public static bool IsEverythingAvailable => EverythingIpc.IsRunning || ResolveEsExe() != null;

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
                AppLog.Write($"[ALTRun] 文件搜索失败（本次降级为空结果）: {ex.Message}");
                return new List<ShortCutItem>();
            }
        }

        private static List<string> SearchCore(string keyword, CancellationToken ct)
        {
            if (!_engineLogged)
            {
                _engineLogged = true;
                string engine = EverythingIpc.IsRunning
                    ? "Everything IPC"
                    : (ResolveEsExe() != null ? "es.exe" : "常用目录枚举");
                AppLog.Write($"[ALTRun] 文件搜索引擎: {engine}");
            }

            // ① Everything IPC：装了且在跑就直接用它，全盘范围、毫秒级，且不依赖 es.exe
            if (EverythingIpc.IsRunning)
            {
                // 多取几倍再重排：Everything 默认按自己的规则排序，WinSxS 之类的目录很容易霸榜
                var fromIpc = EverythingIpc.Search(keyword, MaxResults * FetchMultiplier, EverythingTimeoutMs);
                if (fromIpc.Count > 0) return Rank(fromIpc, keyword);
                // 返回空可能是"确实没有匹配"，也可能是索引还没建完；两种情况都再试下一条路，
                // 毕竟让用户看到零结果不如再花 500ms 扫一遍常用目录。
            }

            // ② es.exe：IPC 被关掉、或 Everything 不在跑但配了 es.exe 的场景
            string? es = ResolveEsExe();
            if (es != null)
            {
                var fromEverything = QueryEverything(es, keyword, ct);
                if (fromEverything.Count > 0) return Rank(fromEverything, keyword);
            }

            return EnumerateFallback(keyword, ct);
        }

        /// <summary>
        /// 命中结果重排：文件名与关键词完全一致 &gt; 前缀一致 &gt; 包含；
        /// 同档次里「文件优先于目录、路径更浅优先」，并剔掉 WinSxS / Installer 这类
        /// 用户永远不会在这里打开的目录，免得十条结果全被系统缓存目录占满。
        /// </summary>
        private static List<string> Rank(List<string> paths, string keyword)
        {
            var ranked = new List<(string Path, int Score)>(paths.Count);

            foreach (string path in paths)
            {
                if (IsNoisePath(path)) continue;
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

            if (!IsDirectory(path)) score += 15;      // 同名时文件比目录更可能是用户要找的
            score -= CountSeparators(path) * 2;       // 目录越深越靠后

            return score;
        }

        private static int CountSeparators(string path)
        {
            int count = 0;
            foreach (char c in path) if (c == '\\') count++;
            return count;
        }

        private static bool IsNoisePath(string path)
        {
            return path.Contains(@"\WinSxS\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Windows\Installer\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Windows\servicing\", StringComparison.OrdinalIgnoreCase);
        }

        // ──────────────────────────────────────────────────────────
        //  Everything
        // ──────────────────────────────────────────────────────────

        /// <summary>
        /// 找 es.exe（Everything 的命令行客户端）。
        /// 顺序：Everything 的实际安装目录（含装在 D 盘等非默认位置）→ 注册表 App Paths → 常见安装目录 → 本程序目录。
        /// 注意这只是**备用通道**：正常路径是 <see cref="EverythingIpc"/>，即使完全没有 es.exe 也能全盘搜索。
        /// </summary>
        private static string? ResolveEsExe()
        {
            if (_lookupDone) return _cachedEsPath;
            _lookupDone = true;

            var candidates = new List<string>();

            // 先看 Everything 真实装在哪（D:\Everything 之类），es.exe 通常就跟它放一起
            string? installDir = EverythingIpc.FindInstallDirectory();
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                candidates.Add(Path.Combine(installDir!, "es.exe"));
            }

            string[] appPathKeys =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\es.exe",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\es.exe",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Everything.exe",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\Everything.exe"
            };

            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                foreach (string keyPath in appPathKeys)
                {
                    try
                    {
                        using var key = root.OpenSubKey(keyPath);
                        if (key?.GetValue(null) is not string value || string.IsNullOrWhiteSpace(value)) continue;

                        string expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                        candidates.Add(expanded);

                        string? dir = Path.GetDirectoryName(expanded);
                        if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, "es.exe"));
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write($"[ALTRun] 读取 Everything 注册表项失败 {keyPath}: {ex.Message}");
                    }
                }
            }

            foreach (var programFiles in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                     })
            {
                if (string.IsNullOrEmpty(programFiles)) continue;
                candidates.Add(Path.Combine(programFiles, "Everything", "es.exe"));
            }

            candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "es.exe"));

            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(candidate) &&
                        string.Equals(Path.GetFileName(candidate), "es.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedEsPath = candidate;
                        AppLog.Write($"[ALTRun] 检测到 Everything 命令行客户端: {candidate}");
                        return _cachedEsPath;
                    }
                }
                catch
                {
                    // 权限不足等场景直接看下一个候选
                }
            }

            // es.exe 只是备用通道：没它不影响 `f ` 搜索，只要 Everything 在跑就走 IPC。
            string? dirHint = EverythingIpc.FindInstallDirectory();
            AppLog.Write($"[ALTRun] 未检测到 es.exe（Everything 安装目录: {dirHint ?? "未找到"}，IPC 可用: {EverythingIpc.IsRunning}）");
            return null;
        }

        private static List<string> QueryEverything(string esPath, string keyword, CancellationToken ct)
        {
            var results = new List<string>();

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = esPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                // 用 ArgumentList 而不是拼字符串：关键词里带空格、引号、& 都不会破坏命令行
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add(MaxResults.ToString());
                psi.ArgumentList.Add(keyword);

                using var proc = new Process { StartInfo = psi };
                proc.Start();

                // 自己解码而不是依赖 StandardOutputEncoding：es.exe 的输出编码随系统代码页变化，
                // 先按严格 UTF-8 解，失败再按 GB18030 解，中文路径才不会变乱码。
                byte[] raw;
                using (var buffer = new MemoryStream())
                {
                    var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(buffer, 81920, ct);

                    if (!proc.WaitForExit(EverythingTimeoutMs))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        AppLog.Write($"[ALTRun] es.exe 查询超时（>{EverythingTimeoutMs}ms），已终止");
                        return results;
                    }

                    try { copyTask.Wait(300, ct); } catch { }
                    raw = buffer.ToArray();
                }

                ct.ThrowIfCancellationRequested();

                string text = DecodeAuto(raw);
                foreach (string line in text.Split('\n'))
                {
                    string path = line.Trim('\r', ' ', '\t', '"');
                    if (path.Length == 0) continue;
                    if (!Path.IsPathRooted(path)) continue;          // 过滤 es.exe 的错误提示行
                    if (results.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;

                    results.Add(path);
                    if (results.Count >= MaxResults) break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] 调用 es.exe 失败，回退目录枚举: {ex.Message}");
            }

            return results;
        }

        /// <summary>严格 UTF-8 优先，非法字节回退 GB18030（中文 Windows 的 ANSI 代码页）。</summary>
        private static string DecodeAuto(byte[] bytes)
        {
            if (bytes.Length == 0) return string.Empty;

            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            try
            {
                return strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                try
                {
                    return Encoding.GetEncoding("GB18030").GetString(bytes);
                }
                catch
                {
                    return Encoding.UTF8.GetString(bytes);
                }
            }
        }

        // ──────────────────────────────────────────────────────────
        //  回退：常用目录轻量枚举
        // ──────────────────────────────────────────────────────────

        private static List<string> EnumerateFallback(string keyword, CancellationToken ct)
        {
            var results = new List<string>();
            var stopwatch = Stopwatch.StartNew();
            int scanned = 0;

            foreach (string root in GetRoots())
            {
                if (ct.IsCancellationRequested) return results;

                bool rootExists;
                try { rootExists = Directory.Exists(root); }
                catch { rootExists = false; }
                if (!rootExists) continue;

                var pending = new Stack<(string Dir, int Depth)>();
                pending.Push((root, 0));

                while (pending.Count > 0)
                {
                    if (ct.IsCancellationRequested) return results;
                    if (stopwatch.ElapsedMilliseconds > FallbackBudgetMs) return results;
                    if (scanned > FallbackMaxScanned) return results;

                    var (dir, depth) = pending.Pop();

                    IEnumerable<string> entries;
                    try
                    {
                        entries = Directory.EnumerateFileSystemEntries(dir);
                    }
                    catch
                    {
                        continue;   // 权限不足 / 目录消失：跳过，不影响其它目录
                    }

                    try
                    {
                        foreach (string entry in entries)
                        {
                            if (++scanned > FallbackMaxScanned) return results;
                            if (stopwatch.ElapsedMilliseconds > FallbackBudgetMs) return results;

                            string name = Path.GetFileName(entry);
                            if (name.Length == 0 || name[0] == '.') continue;

                            if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                results.Add(entry);
                                if (results.Count >= MaxResults) return results;
                            }

                            if (depth >= FallbackMaxDepth) continue;
                            if (!IsDirectory(entry)) continue;
                            if (IsNoisyDirectory(name)) continue;

                            pending.Push((entry, depth + 1));
                        }
                    }
                    catch
                    {
                        // 枚举中途被外部删除/占用：放弃这个目录即可
                    }
                }
            }

            return results;
        }

        private static bool IsDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>明显会拖慢枚举、且用户几乎不会去找的目录：跳过而不是硬扫。</summary>
        private static bool IsNoisyDirectory(string name)
        {
            return name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                || name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
                || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || name.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AppData", StringComparison.OrdinalIgnoreCase)
                || name.Equals("packages", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 回退枚举的根目录：优先用用户在配置里给的，未配置则给一份"够用且不越界"的默认集合。
        /// 单盘全盘枚举会卡鼠标，这里绝不把整个盘符当根。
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

        // ──────────────────────────────────────────────────────────
        //  结果 → 候选项
        // ──────────────────────────────────────────────────────────

        private static List<ShortCutItem> BuildItems(List<string> paths)
        {
            var items = new List<ShortCutItem>(paths.Count);

            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                bool isDir = IsDirectory(path);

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
