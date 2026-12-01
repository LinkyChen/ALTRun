using System;
using System.IO;
using Microsoft.Win32;

namespace ALTRun.Services
{
    public static class AutoRunService
    {
        private const string AppName = "ALTRun";
        private const string RunRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        public static string StartupShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), $"{AppName}.lnk");

        /// <summary>
        /// 开机静默启动的关键：历史上启动文件夹里可能存在 ALTRun.lnk / ALTRun.exe.lnk 等
        /// 无 --silent 参数的旧快捷方式。它们开机时会再拉起一个实例，触发单实例唤醒事件，
        /// 把已经静默驻留托盘的主界面弹出来。这里统一清理这些指向本程序的旧快捷方式。
        ///
        /// 另外，程序换过安装目录（例如从 D:\ALTRun\ 挪到别处）时，旧 lnk 指向的是**旧路径的 exe**，
        /// 原来"只删指向当前 exe 的项"清不掉它，开机仍会拉起旧实例 → 单实例唤醒 → 静默启动又被弹窗，
        /// 正是 14.4 想根治的现象换个形态复现。这类项改为"原地改名停用"，既不会再被执行，也能人工恢复。
        /// </summary>
        private static void CleanLegacyStartupShortcuts()
        {
            try
            {
                string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (string.IsNullOrEmpty(startupFolder) || !Directory.Exists(startupFolder)) return;

                // 只在能确定当前进程路径时清理：无法定位自身 exe 时绝不冒误删风险
                string currentExe = Environment.ProcessPath ?? string.Empty;
                if (string.IsNullOrEmpty(currentExe)) return;

                foreach (string lnk in Directory.GetFiles(startupFolder, $"{AppName}*.lnk"))
                {
                    // GetFiles 的通配符会命中 .lnk.bak 这类长扩展名，显式再筛一次，避免反复处理自己改名后的备份
                    if (!string.Equals(Path.GetExtension(lnk), ".lnk", StringComparison.OrdinalIgnoreCase)) continue;

                    string? targetPath = ResolveShortcutTarget(lnk);
                    if (string.IsNullOrWhiteSpace(targetPath)) continue;   // 解析失败：保守跳过，绝不删

                    if (IsSamePath(targetPath, currentExe))
                    {
                        // 指向当前 exe 的旧 lnk：注册表启动项已经负责静默启动，直接删除避免双启动
                        TryDelete(lnk);
                    }
                    else if (LooksLikeAltRunExe(targetPath))
                    {
                        // 指向"别处的 ALTRun*.exe"（换过安装路径的旧版本）：改名停用而不是删除
                        Quarantine(lnk);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] AutoRunService.CleanLegacy 静默异常: {ex.Message}");
            }
        }

        private static void TryDelete(string lnkPath)
        {
            try
            {
                File.Delete(lnkPath);
                AppLog.Write($"[ALTRun] 已清理开机自启动残留快捷方式: {lnkPath}");
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] AutoRunService 删除旧开机快捷方式失败 ({lnkPath}): {ex.Message}");
            }
        }

        /// <summary>
        /// 原地改名停用：把 xxx.lnk 改成 xxx.lnk.legacy-&lt;时间戳&gt;。
        /// 扩展名变了，Windows 启动项不会再执行它；文件仍在原目录，用户可随时改名恢复。
        /// </summary>
        private static void Quarantine(string lnkPath)
        {
            try
            {
                string quarantined = $"{lnkPath}.legacy-{DateTime.Now:yyyyMMdd-HHmmss}";
                int suffix = 1;
                while (File.Exists(quarantined))
                {
                    quarantined = $"{lnkPath}.legacy-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix++}";
                }

                File.Move(lnkPath, quarantined);
                AppLog.Write($"[ALTRun] 旧安装路径的开机快捷方式已停用（改名保留）: {lnkPath} -> {quarantined}");
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] AutoRunService 停用旧开机快捷方式失败 ({lnkPath}): {ex.Message}");
            }
        }

        /// <summary>
        /// 解析 .lnk 的目标路径；解析失败返回 null（调用方据此保守跳过，不删任何东西）。
        /// </summary>
        private static string? ResolveShortcutTarget(string lnkPath)
        {
            try
            {
                // 用 WScript.Shell 解析 .lnk 的目标路径，无需引入额外依赖
                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;

                object shellObj = Activator.CreateInstance(shellType)!;
                try
                {
                    dynamic shell = shellObj;
                    dynamic shortcut = shell.CreateShortcut(lnkPath);
                    string? targetPath = shortcut.TargetPath as string;
                    return string.IsNullOrWhiteSpace(targetPath) ? null : targetPath;
                }
                finally
                {
                    // COM 对象用完即释放，避免每次启动都留下一批未释放的 RCW
                    if (System.Runtime.InteropServices.Marshal.IsComObject(shellObj))
                    {
                        System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shellObj);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSamePath(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a.Trim().Trim('"')),
                    Path.GetFullPath(b.Trim().Trim('"')),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>目标文件名是否形如 ALTRun*.exe（旧版本装到别的目录后留下的 exe）。</summary>
        private static bool LooksLikeAltRunExe(string targetPath)
        {
            try
            {
                string fileName = Path.GetFileName(targetPath.Trim().Trim('"'));
                return fileName.StartsWith(AppName, StringComparison.OrdinalIgnoreCase) &&
                       fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static void ApplyAutoRun(bool enable)
        {
            string exePath = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                return;
            }

            // 1. 注册表启动项 (HKCU\Software\Microsoft\Windows\CurrentVersion\Run)
            // 规范化添加 --silent 参数，确保开机静默常驻托盘，即使被系统多次拉起也不会误唤醒主界面
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true);
                if (key != null)
                {
                    string desiredValue = $"\"{exePath}\" --silent";
                    string? currentValue = key.GetValue(AppName) as string;

                    if (enable)
                    {
                        // 值没变就不写：避免每次开机启动都做一次无谓的注册表写入（也会引起杀软/系统提示）
                        if (!string.Equals(currentValue, desiredValue, StringComparison.Ordinal))
                        {
                            key.SetValue(AppName, desiredValue);
                        }
                    }
                    else if (currentValue != null)
                    {
                        key.DeleteValue(AppName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] AutoRunService.cs:40 静默异常: {ex.Message}");
            }

            // 2. 清理历史遗留的 Windows 用户启动文件夹 (shell:startup) 快捷方式
            // 避免注册表与启动文件夹同时存在造成双重自启动冲突，也避免无 --silent 参数的
            // 旧 lnk 开机拉起第二实例、唤醒并弹出静默驻留的主界面。
            CleanLegacyStartupShortcuts();
        }

        public static bool CheckStatus()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
                return key?.GetValue(AppName) != null;
            }
            catch
            {
                return false;
            }
        }
    }
}
