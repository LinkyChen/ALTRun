using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal static class IpcProbe
{
    private static int _fail;

    private static void Check(string name, object actual, object expected)
    {
        bool ok = string.Equals(Convert.ToString(actual), Convert.ToString(expected), StringComparison.Ordinal);
        if (ok) Console.WriteLine($"  [OK]   {name} = {actual}");
        else { _fail++; Console.WriteLine($"  [FAIL] {name} = {actual}（期望 {expected}）"); }
    }

    private static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var asm = typeof(ALTRun.Services.SearchEngine).Assembly;
        Type ipc = asm.GetType("ALTRun.Services.EverythingIpc");
        if (ipc == null) { Console.WriteLine("找不到 EverythingIpc 类型"); Environment.Exit(2); }

        Console.WriteLine("===== 1. Everything 探测 =====");
        var isRunningProp = ipc.GetProperty("IsRunning", BindingFlags.Public | BindingFlags.Static);
        bool running = (bool)isRunningProp.GetValue(null);
        Check("Everything IPC 窗口可见", running, "True");

        var findDir = ipc.GetMethod("FindInstallDirectory", BindingFlags.Public | BindingFlags.Static);
        string dir = (string)findDir.Invoke(null, null);
        Console.WriteLine($"  安装目录 = {dir ?? "<未找到>"}");

        Console.WriteLine("===== 2. IPC 查询（notepad） =====");
        var search = ipc.GetMethod("Search", BindingFlags.Public | BindingFlags.Static);
        var sw = Stopwatch.StartNew();
        var list = (List<string>)search.Invoke(null, new object[] { "notepad", 5, 1500 });
        sw.Stop();
        Console.WriteLine($"  耗时 {sw.ElapsedMilliseconds}ms，命中 {list.Count} 条");
        foreach (string p in list) Console.WriteLine("    " + p);
        Check("有结果", list.Count > 0, "True");
        Check("结果数不超过上限", list.Count <= 5, "True");
        Check("全部为绝对路径", AllRooted(list), "True");
        Check("耗时 < 1500ms", sw.ElapsedMilliseconds < 1500, "True");

        Console.WriteLine("===== 3. 中文关键词（.docx 文档） =====");
        var cnList = (List<string>)search.Invoke(null, new object[] { "文档", 5, 1500 });
        Console.WriteLine($"  命中 {cnList.Count} 条");
        foreach (string p in cnList) Console.WriteLine("    " + p);
        Check("中文结果非乱码", cnList.TrueForAll(p => !p.Contains('\uFFFD')), "True");

        Console.WriteLine("===== 4. 无匹配关键词 =====");
        var sw2 = Stopwatch.StartNew();
        var none = (List<string>)search.Invoke(null, new object[] { "zzz_不存在的东西_9f3a", 5, 1500 });
        sw2.Stop();
        Check("无匹配时返回空", none.Count, "0");
        Check("无匹配不超时", sw2.ElapsedMilliseconds < 1500, "True");

        Console.WriteLine("===== 5. 连续 20 次查询（稳定性 / 句柄泄漏粗测） =====");
        var seq = Stopwatch.StartNew();
        int total = 0;
        for (int i = 0; i < 20; i++)
        {
            var r = (List<string>)search.Invoke(null, new object[] { "a", 3, 1500 });
            total += r.Count;
        }
        seq.Stop();
        Console.WriteLine($"  20 次共 {total} 条，平均 {seq.ElapsedMilliseconds / 20.0:F1}ms/次");
        Check("平均单次 < 120ms", seq.ElapsedMilliseconds / 20.0 < 120, "True");

        Console.WriteLine("===== 6. FileSearchService 上层（含候选项构造） =====");
        var fss = asm.GetType("ALTRun.Services.FileSearchService");
        var searchAsync = fss.GetMethod("SearchAsync", BindingFlags.Public | BindingFlags.Static);
        var task = (Task)searchAsync.Invoke(null, new object[] { "notepad", CancellationToken.None });
        task.Wait(6000);
        var items = (IList)task.GetType().GetProperty("Result").GetValue(task);
        Console.WriteLine($"  候选项 {items.Count} 条");
        foreach (object it in items)
        {
            var t = it.GetType();
            Console.WriteLine($"    [{t.GetProperty("DisplayIndex").GetValue(it)}] {t.GetProperty("Name").GetValue(it)}  ->  {t.GetProperty("CommandLine").GetValue(it)}");
        }
        Check("上层返回候选项", items.Count > 0, "True");

        Console.WriteLine("===== 7. 上层结果不应被 WinSxS 占满 =====");
        string firstPath = (string)items[0].GetType().GetProperty("CommandLine").GetValue(items[0]);
        Console.WriteLine("  首条 = " + firstPath);
        Check("首条不含 WinSxS", !firstPath.Contains("WinSxS", StringComparison.OrdinalIgnoreCase), "True");

        Console.WriteLine("===== 8. 新字段是否进入 JSON =====");
        var itemType = asm.GetType("ALTRun.Models.ShortCutItem");
        object probeItem = Activator.CreateInstance(itemType);
        itemType.GetProperty("ShortCut").SetValue(probeItem, "demo");
        itemType.GetProperty("Name").SetValue(probeItem, "演示");
        itemType.GetProperty("CommandLine").SetValue(probeItem, "demo.exe");
        itemType.GetProperty("Pinned").SetValue(probeItem, true);
        itemType.GetProperty("LastUsedAt").SetValue(probeItem, 638000000000000000L);
        string json = System.Text.Json.JsonSerializer.Serialize(probeItem, itemType, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        Check("JSON 含 Pinned", json.Contains("\"Pinned\""), "True");
        Check("JSON 含 LastUsedAt", json.Contains("\"LastUsedAt\""), "True");

        Console.WriteLine("===== 9. IPC 畸形报文（解析必须不崩） =====");
        TestMalformedPayloads(ipc);

        Console.WriteLine("===== 10. f 搜索端到端耗时 =====");
        TestFileSearchLatency(asm);

        Console.WriteLine("===== 11. 启动预热耗时（读最近一次真实启动日志） =====");
        TestStartupPrewarm();

        Console.WriteLine();
        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        Environment.Exit(_fail == 0 ? 0 : 1);
    }

    // ──────────────────────────────────────────────────────────
    //  9. 畸形报文
    // ──────────────────────────────────────────────────────────

    private static void TestMalformedPayloads(Type ipc)
    {
        var parse = ipc.GetMethod("ParseListBytes", BindingFlags.NonPublic | BindingFlags.Static);
        if (parse == null)
        {
            _fail++;
            Console.WriteLine("[FAIL] 找不到 EverythingIpc.ParseListBytes");
            return;
        }

        List<string> Run(byte[] payload, string label)
        {
            try
            {
                return (List<string>)parse.Invoke(null, new object[] { payload });
            }
            catch (Exception ex)
            {
                _fail++;
                Console.WriteLine($"[FAIL] {label,-34} => 抛异常 {ex.GetBaseException().GetType().Name}");
                return new List<string>();
            }
        }

        // ① 合法报文：2 项
        var good = Run(BuildList(new[] { ("a.txt", @"C:\dir1"), ("b.exe", @"C:\dir2") }), "合法报文");
        Check("合法报文解析出 2 条", good.Count, "2");
        Check("路径拼接正确(1)", good[0], @"C:\dir1\a.txt");
        Check("路径拼接正确(2)", good[1], @"C:\dir2\b.exe");

        // ② null / 空
        Check("null 报文", Run(null!, "null").Count, "0");
        Check("空报文", Run(Array.Empty<byte>(), "空报文").Count, "0");

        // ③ 截断：不足列表头
        var truncatedHeader = new byte[20];
        Check("头部被截断(20B)", Run(truncatedHeader, "头部截断").Count, "0");

        // ④ 头部完整但项被截断
        var goodBytes = BuildList(new[] { ("c.txt", @"C:\dir3"), ("d.txt", @"C:\dir4") });
        var truncatedItem = new byte[28 + 6];
        Array.Copy(goodBytes, truncatedItem, truncatedItem.Length);
        int partial = Run(truncatedItem, "项被截断").Count;
        Check("项被截断时不越界(≤1)", partial <= 1, "True");

        // ⑤ numitems 谎报（声称 100000，实际只有 1 项数据）
        var lying = BuildList(new[] { ("e.txt", @"C:\dir5") }, declaredCount: 100000);
        int lyingCount = Run(lying, "numitems 谎报").Count;
        Check("谎报数量时只解析真实项", lyingCount <= 1, "True");

        // ⑥ 偏移越界（filename_offset 指向缓冲区之外）
        var badOffset = BuildList(new[] { ("f.txt", @"C:\dir6") });
        BitConverter.GetBytes(999999).CopyTo(badOffset, 28 + 4);   // 第一项的 filename_offset
        Check("偏移越界时该项被跳过", Run(badOffset, "偏移越界").Count, "0");

        // ⑦ 纯垃圾字节
        var garbage = new byte[64];
        new Random(42).NextBytes(garbage);
        Run(garbage, "随机垃圾字节");
        Console.WriteLine("[OK]   随机垃圾字节                          => 未抛异常");
    }

    /// <summary>按 EVERYTHING_IPC_LISTW 的布局造一份回包（pack(1)，字符串以 \0 结尾的 UTF-16）。</summary>
    private static byte[] BuildList((string Name, string Dir)[] entries, int? declaredCount = null)
    {
        const int header = 28, itemSize = 12;
        int strStart = header + entries.Length * itemSize;

        var names = new byte[entries.Length][];
        var dirs = new byte[entries.Length][];
        var nameOff = new int[entries.Length];
        var dirOff = new int[entries.Length];

        int cursor = strStart;
        for (int i = 0; i < entries.Length; i++)
        {
            names[i] = System.Text.Encoding.Unicode.GetBytes(entries[i].Name + "\0");
            nameOff[i] = cursor;
            cursor += names[i].Length;
        }
        for (int i = 0; i < entries.Length; i++)
        {
            dirs[i] = System.Text.Encoding.Unicode.GetBytes(entries[i].Dir + "\0");
            dirOff[i] = cursor;
            cursor += dirs[i].Length;
        }

        var buffer = new byte[cursor];
        void Put(int offset, int value) => BitConverter.GetBytes(value).CopyTo(buffer, offset);

        Put(0, 0); Put(4, 0);                       // totfolders / totfiles
        Put(8, entries.Length);                     // totitems
        Put(12, 0); Put(16, 0);                     // numfolders / numfiles
        Put(20, declaredCount ?? entries.Length);   // numitems
        Put(24, 0);                                 // offset

        for (int i = 0; i < entries.Length; i++)
        {
            int item = header + i * itemSize;
            Put(item, 0);                 // flags
            Put(item + 4, nameOff[i]);    // filename_offset
            Put(item + 8, dirOff[i]);     // path_offset
            names[i].CopyTo(buffer, nameOff[i]);
            dirs[i].CopyTo(buffer, dirOff[i]);
        }

        return buffer;
    }

    // ──────────────────────────────────────────────────────────
    //  10. f 搜索端到端耗时
    // ──────────────────────────────────────────────────────────

    private static void TestFileSearchLatency(Assembly asm)
    {
        var fss = asm.GetType("ALTRun.Services.FileSearchService");
        var searchAsync = fss?.GetMethod("SearchAsync", BindingFlags.Public | BindingFlags.Static);
        if (searchAsync == null)
        {
            _fail++;
            Console.WriteLine("[FAIL] 找不到 FileSearchService.SearchAsync");
            return;
        }

        int RunOnce(out long elapsedMs)
        {
            var sw = Stopwatch.StartNew();
            var task = (Task)searchAsync.Invoke(null, new object[] { "notepad", CancellationToken.None });
            task.Wait(8000);
            var items = (IList)task.GetType().GetProperty("Result").GetValue(task);
            sw.Stop();
            elapsedMs = sw.ElapsedMilliseconds;
            return items.Count;
        }

        RunOnce(out _);                     // 预热：首轮含引擎探测与静态初始化
        long total = 0;
        int last = 0;
        for (int i = 0; i < 5; i++)
        {
            last = RunOnce(out long ms);
            total += ms;
        }

        double avg = total / 5.0;
        Console.WriteLine($"  5 次平均 {avg:F1} ms，末次命中 {last} 条");
        Check("有结果", last > 0, "True");
        Check("平均 < 300ms", avg < 300, "True");
    }

    // ──────────────────────────────────────────────────────────
    //  11. 启动预热（真实日志）
    // ──────────────────────────────────────────────────────────

    private static void TestStartupPrewarm()
    {
        try
        {
            string logDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ALTRun", "logs");
            if (!System.IO.Directory.Exists(logDir))
            {
                Console.WriteLine("  [跳过] 没有日志目录，未做启动耗时断言");
                return;
            }

            string? latest = null;
            DateTime latestTime = DateTime.MinValue;
            foreach (string f in System.IO.Directory.GetFiles(logDir, "*.log"))
            {
                var t = System.IO.File.GetLastWriteTime(f);
                if (t > latestTime) { latestTime = t; latest = f; }
            }
            if (latest == null)
            {
                Console.WriteLine("  [跳过] 没有日志文件");
                return;
            }

            int best = int.MaxValue;
            foreach (string line in System.IO.File.ReadAllLines(latest))
            {
                int idx = line.IndexOf("启动预热完成，耗时", StringComparison.Ordinal);
                if (idx < 0) continue;
                string rest = line.Substring(idx + "启动预热完成，耗时".Length).Trim();
                int msIdx = rest.IndexOf("ms", StringComparison.Ordinal);
                if (msIdx > 0 && int.TryParse(rest.Substring(0, msIdx).Trim(), out int ms) && ms < best)
                {
                    best = ms;
                }
            }

            if (best == int.MaxValue)
            {
                Console.WriteLine("  [跳过] 日志里还没有「启动预热完成」记录（全新安装或未启动过）");
                return;
            }

            Console.WriteLine($"  最近日志 {System.IO.Path.GetFileName(latest)} 中的最佳预热耗时 = {best} ms");
            Check("启动预热 < 1500ms", best < 1500, "True");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"[FAIL] 启动耗时断言异常: {ex.Message}");
        }
    }

    private static bool AllRooted(List<string> paths)
    {
        foreach (string p in paths) if (!System.IO.Path.IsPathRooted(p)) return false;
        return true;
    }
}
