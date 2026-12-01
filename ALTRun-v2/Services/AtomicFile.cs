using System;
using System.IO;
using System.Text;

namespace ALTRun.Services
{
    /// <summary>
    /// 原子写盘工具：先写同目录临时文件，再一次性替换目标文件。
    /// 避免"写到一半被断电/杀软中断"生成半截 JSON——那正是下次启动被判为文件损坏的根因。
    /// 原先在 ConfigManager 与 FrequencyStore 各有一份逐行相同的实现，此处收编共用。
    /// </summary>
    internal static class AtomicFile
    {
        /// <summary>logPrefix 用于失败日志前缀，便于区分调用方（配置 / 频次）。</summary>
        public static void WriteAllText(string path, string content, string logPrefix)
        {
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, content, Encoding.UTF8);

            if (File.Exists(path))
            {
                try
                {
                    // File.Replace 是真正的原子替换（同时保留原文件 ACL）
                    File.Replace(tempPath, path, null);
                    return;
                }
                catch (Exception ex)
                {
                    // FAT32 / 部分网络盘不支持 Replace，退回 Move 覆盖
                    AppLog.Write($"[{logPrefix}] File.Replace 失败，改用 Move: {ex.Message}");
                }
            }

            try
            {
                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception)
            {
                // 彻底写不进去（目标被独占、目录只读等）：清掉临时文件，避免目录里堆积 .tmp
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception cleanupEx)
                {
                    AppLog.Write($"[{logPrefix}] 清理临时文件失败: {cleanupEx.Message}");
                }
                throw;
            }
        }
    }
}
