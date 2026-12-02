using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace ALTRun.Services
{
    /// <summary>
    /// 轻量文件日志。
    /// <para>
    /// 原实现只有 <see cref="Debug.WriteLine(string)"/>，而它在 Release 下会被编译器整体剔除，
    /// 也就是说发布版出问题时没有任何线索可查。这里把关键事件与异常落到
    /// <c>%LOCALAPPDATA%\ALTRun\logs\yyyy-MM-dd.log</c>，单文件超过 1MB 自动滚动为 <c>.1</c>。
    /// </para>
    /// <para>
    /// 设计原则：日志绝不能影响主流程——所有 IO 异常一律吞掉，目录不可写时直接停用（只记录一次失败原因）。
    /// </para>
    /// </summary>
    public static class AppLog
    {
        private const long MaxLogBytes = 1024 * 1024;   // 单文件上限 1MB
        private const int RetainDays = 30;              // S4：历史日志保留天数
        private static readonly object SyncRoot = new();

        private static readonly string? LogDirectory = ResolveLogDirectory();
        private static bool _disabled;
        private static bool _cleanupDone;
        private static bool _directoryReady;

        // 日期串缓存：原实现每次写日志都要做两次 DateTime.Now 格式化（HH:mm:ss.fff 与 yyyy-MM-dd），
        // 异常风暴时这部分纯属浪费。跨天时重算一次即可。
        private static DateTime _cachedDate = DateTime.MinValue;
        private static string _cachedDateText = string.Empty;

        /// <summary>写入一条普通事件日志。</summary>
        public static void Write(string message) => Write(message, null);

        /// <summary>
        /// 警告：功能降级但整体仍可用。典型场景——外部工具不可用、某条数据损坏被跳过、
        /// 某次写盘失败但有后端补偿。这类事件必须留痕，否则用户只会看到"搜不到 / 丢了一条"。
        /// </summary>
        public static void Warn(string message, Exception? ex = null) => Write("WARN   " + message, ex);

        /// <summary>
        /// 错误：功能已经受影响，需要用户动作或开发者介入（配置损坏、启动失败、关键依赖缺失）。
        /// </summary>
        public static void Error(string message, Exception? ex = null) => Write("ERROR  " + message, ex);

        /// <summary>
        /// 调试诊断日志：仅 Debug 构建落盘，发布版默认关闭。
        /// 高频选中/点击诊断（如 [ManageSel]）原先每次行点击都同步写盘，日志量可观。
        /// </summary>
        public static void WriteDebug(string message)
        {
#if DEBUG
            Write(message);
#endif
        }

        /// <summary>写入一条日志；<paramref name="ex"/> 不为空时追加异常类型与堆栈。</summary>
        public static void Write(string message, Exception? ex)
        {
#if DEBUG
            Debug.WriteLine(ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");
#endif
            if (_disabled || LogDirectory == null) return;

            // S4：首次写日志时顺带清理历史日志（原实现只滚动当天文件，
            // 历史日期的 .log 永不清理，%LOCALAPPDATA%\ALTRun\logs\ 每天新增、无限累积）
            if (!_cleanupDone)
            {
                _cleanupDone = true;
                CleanupOldLogs();
            }

            try
            {
                DateTime now = DateTime.Now;

                var sb = new StringBuilder(message.Length + 64);
                sb.Append(now.ToString("HH:mm:ss.fff")).Append("  ").Append(message);
                if (ex != null)
                {
                    sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
                    if (!string.IsNullOrEmpty(ex.StackTrace))
                    {
                        sb.AppendLine().Append(ex.StackTrace);
                    }
                }

                string file = Path.Combine(LogDirectory, GetDateText(now));

                lock (SyncRoot)
                {
                    // 目录创建只做一次，不必每次写日志都走一遍
                    if (!_directoryReady)
                    {
                        Directory.CreateDirectory(LogDirectory);
                        _directoryReady = true;
                    }
                    RotateIfTooLarge(file);
                    File.AppendAllText(file, sb.ToString() + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (Exception logEx)
            {
                // 日志写不进去就彻底停用，避免每次异常都重复触发 IO 失败
                _disabled = true;
                Debug.WriteLine($"[ALTRun] 文件日志已停用: {logEx.Message}");
            }
        }

        private static string? ResolveLogDirectory()
        {
            try
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(root))
                {
                    return null;
                }
                return Path.Combine(root, "ALTRun", "logs");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ALTRun] 解析日志目录失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>返回当日日志文件名（yyyy-MM-dd.log）。跨天时才重新格式化，避免每条日志都做一次。</summary>
        private static string GetDateText(DateTime now)
        {
            if (now.Date != _cachedDate)
            {
                _cachedDate = now.Date;
                _cachedDateText = now.ToString("yyyy-MM-dd") + ".log";
            }
            return _cachedDateText;
        }

        /// <summary>超过上限就把当前文件滚成 .1（覆盖上一次的 .1），保证日志不会无限增长。</summary>
        private static void RotateIfTooLarge(string file)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length < MaxLogBytes) return;

                string rolled = file + ".1";
                if (File.Exists(rolled))
                {
                    File.Delete(rolled);
                }
                File.Move(file, rolled);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ALTRun] 日志滚动失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 清理 N 天前的历史日志。文件名形如 yyyy-MM-dd.log / yyyy-MM-dd.log.1，
        /// 日期解析失败的文件（非本程序命名）一律跳过不动。清理失败静默忽略，绝不影响主流程。
        /// </summary>
        private static void CleanupOldLogs()
        {
            try
            {
                if (LogDirectory == null || !Directory.Exists(LogDirectory)) return;

                DateTime cutoff = DateTime.Today.AddDays(-RetainDays);
                foreach (string file in Directory.GetFiles(LogDirectory))
                {
                    string name = Path.GetFileName(file);
                    if (name.Length < 10) continue;

                    if (!DateTime.TryParseExact(name.Substring(0, 10), "yyyy-MM-dd",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out DateTime date))
                    {
                        continue;
                    }

                    if (date >= cutoff) continue;

                    try
                    {
                        File.Delete(file);
                        Debug.WriteLine($"[ALTRun] 已清理过期日志: {name}");
                    }
                    catch (Exception ex)
                    {
                        // 这里是日志系统自己的清理，绝不能回头调 AppLog（会递归），只在 Debug 输出
                        Debug.WriteLine($"[ALTRun] 清理过期日志失败 {name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ALTRun] 清理历史日志失败: {ex.Message}");
            }
        }
    }
}
