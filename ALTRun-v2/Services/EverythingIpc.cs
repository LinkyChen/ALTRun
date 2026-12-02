using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ALTRun.Services
{
    /// <summary>
    /// 与 Everything 的原生 IPC 客户端（WM_COPYDATA 协议，见 Everything SDK 的 everything_ipc.h）。
    /// <para>
    /// 为什么不用 <c>es.exe</c>：es.exe 是 Everything 的独立命令行组件，安装包里默认不带，
    /// 用户机器上常见"有 Everything.exe 而没有 es.exe"，靠它检测就等于"装了 Everything 却用不上"。
    /// 这里直接跟运行中的 Everything 说话：找到它的隐藏窗口，发一次查询，
    /// 它把结果列表用 WM_COPYDATA 回推给我们。零外部进程、零索引、零依赖。
    /// </para>
    /// <para>
    /// 前置条件只有一个：Everything 正在后台运行，且没关掉 IPC（Everything.ini 里 <c>ipc=1</c>）。
    /// 任何一步不满足都返回空列表，由调用方降级到目录枚举，绝不抛异常。
    /// </para>
    /// <para>
    /// 线程模型：每次查询在调用线程上建一个 message-only 窗口接收回包，查询期间抽自己的消息，
    /// 因此调用方应当在工作线程上调用（FileSearchService 已经在 Task.Run 里）。
    /// </para>
    /// </summary>
    internal static class EverythingIpc
    {
        private const string EverythingWindowClass = "EVERYTHING_TASKBAR_NOTIFICATION";
        private const string QueryWindowClass = "ALTRun.EverythingIpc.QueryWindow";

        private const uint WM_COPYDATA = 0x004A;
        private const uint WM_NCDESTROY = 0x0082;

        /// <summary>EVERYTHING_IPC_COPYDATAQUERYW：发宽字符查询，回包也是宽字符。</summary>
        private const uint CopyDataQueryW = 2;

        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint QS_ALLINPUT = 0x04FF;
        private const int GWLP_USERDATA = -21;
        private static readonly IntPtr HWND_MESSAGE = new(-3);

        // 查询结构体（#pragma pack(1)）：5 个 DWORD + 变长宽字符串
        private const int QueryHeaderSize = 20;
        // 结果列表头：7 个 DWORD，之后是 12 字节一项
        private const int ListHeaderSize = 28;
        private const int ListItemSize = 12;

        /// <summary>回包用的 dwData 标记，Everything 会原样回填，用来确认这是我们这次的查询。</summary>
        private const uint ReplyMessageId = 0x414C5452;   // 'ALTR'

        private static bool _classRegistered;
        private static readonly object ClassLock = new();
        private static WndProcDelegate? _wndProcKeepAlive;

        // ──────────────────────────────────────────────────────────
        //  对外接口
        // ──────────────────────────────────────────────────────────

        /// <summary>Everything 是否正在运行（IPC 窗口存在）。只做一次 FindWindow，很便宜。</summary>
        public static bool IsRunning => FindWindow(EverythingWindowClass, null) != IntPtr.Zero;

        /// <summary>
        /// 找 Everything 的安装目录。顺序：卸载信息里的 InstallLocation（最可靠，
        /// 装在 D 盘 / 非默认目录也能拿到）→ 运行中进程的 exe 路径 → App Paths → Program Files
        /// → 本程序同目录（绿色版）。
        /// </summary>
        public static string? FindInstallDirectory()
        {
            foreach (string dir in EnumerateInstallCandidates())
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(dir) &&
                        File.Exists(Path.Combine(dir, "Everything.exe")))
                    {
                        return dir;
                    }
                }
                catch (Exception ex)
                {
                    // 无权限访问的候选路径直接跳过（安装目录探测是"试错"语义，属正常分支）
                    AppLog.WriteDebug($"[ALTRun] 探测 Everything 安装目录失败 {dir}: {ex.Message}");
                }
            }

            return null;
        }

        /// <summary>
        /// 执行一次查询。返回文件/文件夹的完整路径；超时、协议异常、Everything 未运行都返回空列表。
        /// </summary>
        public static List<string> Search(string query, int maxResults, int timeoutMs)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(query) || maxResults <= 0) return results;

            IntPtr everythingWnd = FindWindow(EverythingWindowClass, null);
            if (everythingWnd == IntPtr.Zero) return results;

            if (!EnsureWindowClass()) return results;

            var session = new Session();
            IntPtr hwnd = IntPtr.Zero;
            GCHandle sessionHandle = default;

            try
            {
                hwnd = CreateWindowEx(0, QueryWindowClass, string.Empty, 0,
                    0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
                if (hwnd == IntPtr.Zero) return results;

                sessionHandle = GCHandle.Alloc(session);
                SetWindowLongPtrSafe(hwnd, GWLP_USERDATA, GCHandle.ToIntPtr(sessionHandle));

                byte[] payload = BuildQueryPayload(hwnd, query, maxResults);
                GCHandle pinned = GCHandle.Alloc(payload, GCHandleType.Pinned);
                try
                {
                    var cds = new COPYDATASTRUCT
                    {
                        dwData = new IntPtr(CopyDataQueryW),
                        cbData = payload.Length,
                        lpData = pinned.AddrOfPinnedObject()
                    };

                    // 用 SendMessageTimeout 而不是 SendMessage：Everything 假死时不会把本程序一起拖住
                    IntPtr ok = SendMessageTimeout(everythingWnd, WM_COPYDATA, hwnd, ref cds,
                        SMTO_ABORTIFHUNG, (uint)Math.Max(300, timeoutMs / 2), out _);
                    if (ok == IntPtr.Zero)
                    {
                        AppLog.Write("[ALTRun] Everything IPC 无响应（可能已关闭 IPC 服务），本次降级目录枚举");
                        return results;
                    }
                }
                finally
                {
                    pinned.Free();
                }

                // 结果通常异步回推，这里抽消息直到收到或超时。抽的时候会进入 WndProc 解析列表。
                PumpUntil(() => session.Done, timeoutMs);
                results = session.Results;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[ALTRun] Everything IPC 查询失败，本次降级目录枚举: {ex.Message}");
            }
            finally
            {
                if (hwnd != IntPtr.Zero)
                {
                    try { DestroyWindow(hwnd); }
                    catch (Exception ex) { AppLog.WriteDebug($"[ALTRun] 销毁 IPC 查询窗口失败: {ex.Message}"); }
                }

                if (sessionHandle.IsAllocated) sessionHandle.Free();
            }

            return results;
        }

        // ──────────────────────────────────────────────────────────
        //  安装目录探测
        // ──────────────────────────────────────────────────────────

        private static IEnumerable<string> EnumerateInstallCandidates()
        {
            // ① 卸载信息：安装版一定会写，且带 D:\Everything 这种真实安装路径
            foreach (string uninstallRoot in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                         @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
                     })
            {
                foreach (RegistryKey root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                {
                    foreach (string? sub in SafeSubKeyNames(root, uninstallRoot))
                    {
                        string? location = null;
                        try
                        {
                            using RegistryKey? key = root.OpenSubKey($@"{uninstallRoot}\{sub}");
                            if (key == null) continue;

                            // 只认 Everything 自己的条目，避免匹配到 "Everything else" 之类
                            string? displayName = key.GetValue("DisplayName") as string;
                            if (displayName == null ||
                                !displayName.StartsWith("Everything", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            location = key.GetValue("InstallLocation") as string;
                        }
                        catch
                        {
                            continue;
                        }

                        if (!string.IsNullOrWhiteSpace(location))
                        {
                            yield return location.Trim().TrimEnd('\\');
                        }
                    }
                }
            }

            // ② 运行中进程的 exe 所在目录（绿色版、便携版往往没有卸载信息）
            Process[] processes;
            try { processes = Process.GetProcessesByName("Everything"); }
            catch (Exception ex)
            {
                AppLog.WriteDebug($"[ALTRun] 枚举 Everything 进程失败: {ex.Message}");
                processes = Array.Empty<Process>();
            }

            foreach (Process proc in processes)
            {
                string? dir = null;
                try { dir = Path.GetDirectoryName(proc.MainModule?.FileName); }
                catch (Exception ex)
                {
                    // 32/64 位或权限差异会读不到 MainModule，属预期情况，换下一条候选
                    AppLog.WriteDebug($"[ALTRun] 读取 Everything 进程路径失败（pid {proc.Id}）: {ex.Message}");
                }
                finally { proc.Dispose(); }

                if (!string.IsNullOrWhiteSpace(dir)) yield return dir!;
            }

            // ③ App Paths / Everything 自己的注册表项
            foreach (string keyPath in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Everything.exe",
                         @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\Everything.exe",
                         @"SOFTWARE\Everything"
                     })
            {
                foreach (RegistryKey root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                {
                    string? exe = null;
                    try
                    {
                        using RegistryKey? key = root.OpenSubKey(keyPath);
                        if (key == null) continue;
                        exe = (key.GetValue(null) as string) ?? (key.GetValue("Install Path") as string);
                    }
                    catch
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(exe)) continue;

                    string expanded = Environment.ExpandEnvironmentVariables(exe.Trim().Trim('"'));
                    string? dir = expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(expanded)
                        : expanded;

                    if (!string.IsNullOrWhiteSpace(dir)) yield return dir!;
                }
            }

            // ④ 默认安装位置
            foreach (Environment.SpecialFolder folder in new[]
                     {
                         Environment.SpecialFolder.ProgramFiles,
                         Environment.SpecialFolder.ProgramFilesX86
                     })
            {
                string programFiles = Environment.GetFolderPath(folder);
                if (!string.IsNullOrWhiteSpace(programFiles))
                {
                    yield return Path.Combine(programFiles, "Everything");
                }
            }

            // ⑤ 绿色版：和本程序放一起
            yield return AppDomain.CurrentDomain.BaseDirectory;
        }

        private static IEnumerable<string?> SafeSubKeyNames(RegistryKey root, string path)
        {
            string[]? names = null;
            try { names = root.OpenSubKey(path)?.GetSubKeyNames(); }
            catch (Exception ex)
            {
                AppLog.WriteDebug($"[ALTRun] 枚举注册表子项失败 {path}: {ex.Message}");
            }

            if (names == null) yield break;
            foreach (string name in names) yield return name;
        }

        // ──────────────────────────────────────────────────────────
        //  协议实现
        // ──────────────────────────────────────────────────────────

        private sealed class Session
        {
            public readonly List<string> Results = new(16);
            public volatile bool Done;
        }

        private static byte[] BuildQueryPayload(IntPtr replyHwnd, string query, int maxResults)
        {
            int charCount = query.Length;
            var buffer = new byte[QueryHeaderSize + (charCount + 1) * 2];

            WriteUInt32(buffer, 0, (uint)replyHwnd.ToInt64());       // reply_hwnd：句柄只有低 32 位有效
            WriteUInt32(buffer, 4, ReplyMessageId);                   // reply_copydata_message
            WriteUInt32(buffer, 8, 0);                                // search_flags：默认"文件名包含"
            WriteUInt32(buffer, 12, 0);                               // offset
            WriteUInt32(buffer, 16, (uint)maxResults);                // max_results

            // search_string：UTF-16LE，末尾必须带 \0（buffer 已清零）
            for (int i = 0; i < charCount; i++)
            {
                buffer[QueryHeaderSize + i * 2] = (byte)(query[i] & 0xFF);
                buffer[QueryHeaderSize + i * 2 + 1] = (byte)(query[i] >> 8);
            }

            return buffer;
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        /// <summary>
        /// 解析 EVERYTHING_IPC_LISTW（包在 WM_COPYDATA 里）。所有偏移都以列表首地址为基准，
        /// 并且必须按 cbData 做越界检查——协议数据来自另一个进程，不能假定它一定合法。
        /// </summary>
        private static void ParseList(IntPtr listPtr, int cbData, List<string> sink)
        {
            if (listPtr == IntPtr.Zero || cbData < ListHeaderSize) return;

            int numItems = Marshal.ReadInt32(listPtr, 20);
            if (numItems <= 0) return;
            if (numItems > 10000) numItems = 10000;   // 防御：异常大的 numitems 直接截断

            for (int i = 0; i < numItems; i++)
            {
                int itemOffset = ListHeaderSize + i * ListItemSize;
                if (itemOffset + ListItemSize > cbData) break;

                int filenameOffset = Marshal.ReadInt32(listPtr, itemOffset + 4);
                int pathOffset = Marshal.ReadInt32(listPtr, itemOffset + 8);

                string fileName = ReadWideString(listPtr, cbData, filenameOffset);
                string directory = ReadWideString(listPtr, cbData, pathOffset);
                if (fileName.Length == 0) continue;

                string full = directory.Length == 0
                    ? fileName
                    : (directory.EndsWith("\\", StringComparison.Ordinal) ? directory + fileName : directory + "\\" + fileName);

                if (!sink.Contains(full, StringComparer.OrdinalIgnoreCase)) sink.Add(full);
            }
        }

        private static string ReadWideString(IntPtr listPtr, int cbData, int offset)
        {
            if (offset <= 0 || offset >= cbData) return string.Empty;

            int maxChars = (cbData - offset) / 2;
            if (maxChars <= 0) return string.Empty;
            if (maxChars > 4096) maxChars = 4096;

            string raw = Marshal.PtrToStringUni(listPtr + offset, maxChars) ?? string.Empty;
            int nullAt = raw.IndexOf('\0');
            return nullAt >= 0 ? raw.Substring(0, nullAt) : raw;
        }

        /// <summary>
        /// 按协议解析一段列表数据（<see cref="ParseList"/> 的可测外壳）。
        /// 单独暴露出来是因为"畸形报文"这条路径没法用真的 Everything 复现——
        /// 它只在对方版本不匹配或数据被截断时才出现，必须能拿人造字节直接压测。
        /// </summary>
        internal static List<string> ParseListBytes(byte[]? payload)
        {
            var sink = new List<string>();
            if (payload == null || payload.Length == 0) return sink;

            GCHandle pinned = GCHandle.Alloc(payload, GCHandleType.Pinned);
            try
            {
                ParseList(pinned.AddrOfPinnedObject(), payload.Length, sink);
            }
            catch (Exception ex)
            {
                // 解析异常一律当作"这条报文不可用"，绝不能让它冒到搜索链路上
                AppLog.Warn($"[ALTRun] 解析 Everything 回包失败（已丢弃本次结果）: {ex.Message}");
            }
            finally
            {
                pinned.Free();
            }

            return sink;
        }

        // ──────────────────────────────────────────────────────────
        //  Win32 窗口与消息
        // ──────────────────────────────────────────────────────────

        private static bool EnsureWindowClass()
        {
            if (_classRegistered) return true;

            lock (ClassLock)
            {
                if (_classRegistered) return true;

                _wndProcKeepAlive = WndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = _wndProcKeepAlive,
                    hInstance = GetModuleHandle(null),
                    lpszClassName = QueryWindowClass
                };

                if (RegisterClassEx(ref wc) == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    // 1400 = 类已存在（上一次注册残留），不算失败
                    if (err != 1400)
                    {
                        AppLog.Write($"[ALTRun] 注册 Everything IPC 查询窗口类失败，Win32 错误码 {err}");
                        return false;
                    }
                }

                _classRegistered = true;
                return true;
            }
        }

        private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
            {
                Session? session = null;
                try
                {
                    IntPtr handlePtr = GetWindowLongPtrSafe(hwnd, GWLP_USERDATA);
                    if (handlePtr != IntPtr.Zero)
                    {
                        var handle = GCHandle.FromIntPtr(handlePtr);
                        session = handle.Target as Session;
                    }
                }
                catch
                {
                    session = null;
                }

                if (session != null)
                {
                    var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                    if (cds.dwData.ToInt64() == ReplyMessageId)
                    {
                        // 必须在返回前把数据拷完：返回后 Everything 那边就释放了
                        ParseList(cds.lpData, cds.cbData, session.Results);
                        session.Done = true;
                    }
                }

                return new IntPtr(1);   // 约定：处理了 WM_COPYDATA 就返回 TRUE
            }

            if (msg == WM_NCDESTROY)
            {
                try { SetWindowLongPtrSafe(hwnd, GWLP_USERDATA, IntPtr.Zero); }
                catch (Exception ex) { AppLog.WriteDebug($"[ALTRun] 清理窗口 USERDATA 失败: {ex.Message}"); }
            }

            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private static void PumpUntil(Func<bool> done, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();

            while (!done() && sw.ElapsedMilliseconds < timeoutMs)
            {
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) break;

                uint signaled = MsgWaitForMultipleObjectsEx(0, null, (uint)Math.Min(remaining, 50),
                    QS_ALLINPUT, 0);

                if (signaled != 0) continue;   // 0 = WAIT_OBJECT_0 表示"有消息到"，其它是超时

                while (PeekMessage(out MSG msg, IntPtr.Zero, 0, 0, 1 /* PM_REMOVE */))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                    if (done()) return;
                }
            }
        }

        // ──────────────────────────────────────────────────────────
        //  P/Invoke
        // ──────────────────────────────────────────────────────────

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        // 注意：这里**不能**用 Pack=1。原生 COPYDATASTRUCT 是自然对齐的
        // （x64：dwData 0、cbData 8、lpData 16、共 24 字节），压紧后会读到错误的 lpData。
        // 只有 Everything 自己的 QUERY / LIST 结构是 #pragma pack(1)，那部分是本文件手工拼字节的。
        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
            public uint lPrivate;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName,
            uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
            IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam,
            ref COPYDATASTRUCT lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint MsgWaitForMultipleObjectsEx(uint nCount, IntPtr[]? pHandles,
            uint dwMilliseconds, uint dwWakeMask, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin,
            uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        private static IntPtr SetWindowLongPtrSafe(IntPtr hWnd, int nIndex, IntPtr value)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr(hWnd, nIndex, value)
                : new IntPtr(SetWindowLong(hWnd, nIndex, value.ToInt32()));
        }

        private static IntPtr GetWindowLongPtrSafe(IntPtr hWnd, int nIndex)
        {
            return IntPtr.Size == 8
                ? GetWindowLongPtr(hWnd, nIndex)
                : new IntPtr(GetWindowLong(hWnd, nIndex));
        }
    }
}
