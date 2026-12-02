using System;
using System.IO;

namespace ALTRun.Services.FileSearch
{
    /// <summary>
    /// 文件系统判断的公共小工具。枚举、重排、候选项构造都要用，
    /// 放在这里避免各适配器各写一份（口径不一致是这类代码最常见的隐性 bug）。
    /// </summary>
    internal static class PathProbe
    {
        /// <summary>是不是目录。取不到属性（已删除 / 无权限）时按"不是目录"处理。</summary>
        public static bool IsDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
            }
            catch (Exception ex)
            {
                // 这里每次列举都会调用，只在 Debug 构建落盘，发布版不写，避免日志刷屏
                AppLog.WriteDebug($"[ALTRun] 读取文件属性失败（按非目录处理）{path}: {ex.Message}");
                return false;
            }
        }

        /// <summary>明显会拖慢枚举、且用户几乎不会去找的目录：跳过而不是硬扫。</summary>
        public static bool IsNoisyDirectory(string name)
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
        /// 系统缓存目录：命中率极高但用户永远不会从启动器里打开它们，
        /// 不剔掉的话十条结果会被同一类目录占满。
        /// </summary>
        public static bool IsNoisePath(string path)
        {
            return path.Contains(@"\WinSxS\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Windows\Installer\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\Windows\servicing\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>路径层级（反斜杠个数），用于"越浅越靠前"的排序权重。</summary>
        public static int CountSeparators(string path)
        {
            int count = 0;
            foreach (char c in path)
            {
                if (c == '\\') count++;
            }
            return count;
        }
    }
}
