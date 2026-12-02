using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ALTRun.Services.FileSearch
{
    /// <summary>
    /// 适配器二：Everything 的命令行客户端 <c>es.exe</c>。
    /// <para>
    /// 只在 IPC 走不通时才轮到它（Everything 关了 IPC 服务、或版本不支持窗口消息），
    /// 因为它要拉起一个外部进程、输出编码还随系统代码页变化，成本明显高于 IPC。
    /// </para>
    /// </summary>
    internal sealed class EverythingEsProvider : IFileSearchProvider
    {
        private const int TimeoutMs = 1500;

        private string? _cachedPath;
        private bool _resolved;

        public string Name => "es.exe";

        public bool IsAvailable => ResolvePath() != null;

        /// <summary>解析到的 es.exe 路径，供诊断日志使用。</summary>
        public string? ExecutablePath
        {
            get
            {
                ResolvePath();
                return _cachedPath;
            }
        }

        public List<string> Search(string keyword, int maxResults, CancellationToken cancellationToken)
        {
            string? es = ResolvePath();
            if (es == null) return new List<string>();

            return Query(es, keyword, maxResults, cancellationToken);
        }

        // ──────────────────────────────────────────────────────────
        //  查找 es.exe
        // ──────────────────────────────────────────────────────────

        /// <summary>
        /// 顺序：Everything 实际安装目录（含 D:\Everything 这类非默认位置）→ 注册表 App Paths
        /// → 常见安装目录 → 本程序目录（绿色版）。结果缓存，查一次就够。
        /// </summary>
        private string? ResolvePath()
        {
            if (_resolved) return _cachedPath;
            _resolved = true;

            foreach (string candidate in EnumerateCandidates())
            {
                try
                {
                    if (File.Exists(candidate) &&
                        string.Equals(Path.GetFileName(candidate), "es.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedPath = candidate;
                        AppLog.Write($"[ALTRun] 检测到 Everything 命令行客户端: {candidate}");
                        return _cachedPath;
                    }
                }
                catch (Exception ex)
                {
                    AppLog.WriteDebug($"[ALTRun] 探测 es.exe 候选路径失败 {candidate}: {ex.Message}");
                }
            }

            return null;
        }

        private static IEnumerable<string> EnumerateCandidates()
        {
            var candidates = new List<string>();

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

            foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                foreach (string keyPath in appPathKeys)
                {
                    try
                    {
                        using RegistryKey? key = root.OpenSubKey(keyPath);
                        if (key?.GetValue(null) is not string value || string.IsNullOrWhiteSpace(value)) continue;

                        string expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                        candidates.Add(expanded);

                        string? dir = Path.GetDirectoryName(expanded);
                        if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, "es.exe"));
                    }
                    catch (Exception ex)
                    {
                        AppLog.WriteDebug($"[ALTRun] 读取 Everything 注册表项失败 {keyPath}: {ex.Message}");
                    }
                }
            }

            foreach (string programFiles in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                     })
            {
                if (string.IsNullOrEmpty(programFiles)) continue;
                candidates.Add(Path.Combine(programFiles, "Everything", "es.exe"));
            }

            candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "es.exe"));

            return candidates.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        // ──────────────────────────────────────────────────────────
        //  查询
        // ──────────────────────────────────────────────────────────

        private static List<string> Query(string esPath, string keyword, int maxResults, CancellationToken ct)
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
                psi.ArgumentList.Add(maxResults.ToString());
                psi.ArgumentList.Add(keyword);

                using var proc = new Process { StartInfo = psi };
                proc.Start();

                // 自己解码而不是依赖 StandardOutputEncoding：es.exe 的输出编码随系统代码页变化，
                // 先按严格 UTF-8 解，失败再按 GB18030 解，中文路径才不会变乱码。
                byte[] raw;
                using (var buffer = new MemoryStream())
                {
                    var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(buffer, 81920, ct);

                    if (!proc.WaitForExit(TimeoutMs))
                    {
                        try { proc.Kill(entireProcessTree: true); }
                        catch (Exception killEx) { AppLog.WriteDebug($"[ALTRun] 终止超时的 es.exe 失败: {killEx.Message}"); }

                        AppLog.Warn($"[ALTRun] es.exe 查询超时（>{TimeoutMs}ms），已终止");
                        return results;
                    }

                    try { copyTask.Wait(300, ct); }
                    catch (AggregateException aggEx) { AppLog.WriteDebug($"[ALTRun] 等待 es.exe 输出收尾失败: {aggEx.InnerException?.Message}"); }

                    raw = buffer.ToArray();
                }

                ct.ThrowIfCancellationRequested();

                foreach (string line in DecodeAuto(raw).Split('\n'))
                {
                    string path = line.Trim('\r', ' ', '\t', '"');
                    if (path.Length == 0) continue;
                    if (!Path.IsPathRooted(path)) continue;          // 过滤 es.exe 的错误提示行
                    if (results.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;

                    results.Add(path);
                    if (results.Count >= maxResults) break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[ALTRun] 调用 es.exe 失败，降级到下一个搜索适配器: {ex.Message}");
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
                catch (Exception ex)
                {
                    AppLog.WriteDebug($"[ALTRun] GB18030 解码不可用，退回 UTF-8 宽松解码: {ex.Message}");
                    return Encoding.UTF8.GetString(bytes);
                }
            }
        }
    }
}
