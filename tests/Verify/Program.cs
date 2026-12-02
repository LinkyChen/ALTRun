using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ALTRun.Models;
using ALTRun.Services;

internal static class Program
{
    private static int _fail;

    private static void Check(string label, string actual, string expected)
    {
        bool ok = string.Equals(actual, expected, StringComparison.Ordinal);
        if (!ok) _fail++;
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {label,-34} => {actual}{(ok ? "" : $"   (期望 {expected})")}");
    }

    private static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 文件搜索单独跑：es.exe 存在 / 不存在 两种情况需要不同进程（内部有静态缓存）
        if (args.Length > 0 && args[0] == "fs")
        {
            RunFileSearchProbe(args.Length > 1 ? args[1] : "auto");
            Environment.Exit(0);
        }

        Console.WriteLine("===== 1. 扩展计算器：单位 / 进制 / 日期 =====");
        Eval("10km in mi", "6.2137119224 mi");
        Eval("1 gb in mb", "1024 mb");
        Eval("100 f in c", "37.7777777778 c");
        Eval("2 h in min", "120 min");
        Eval("255 in hex", "0xFF");
        Eval("5 in bin", "0b101");
        Eval("=0xFF + 1", "256");
        Eval("=1+2*3", "7");
        Eval("=10/0", null);
        Eval("=((((1))))", "1");

        var today = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd");
        Name("today + 30d", $"计算结果: {today} 周{"日一二三四五六"[(int)DateTime.Today.AddDays(30).DayOfWeek]} (回车复制)");

        Console.WriteLine();
        Console.WriteLine("===== 2. 深度/长度上限仍然生效 =====");
        string deep = new string('(', 200) + "1" + new string(')', 200);
        NoResult("超深嵌套 200 层", "=" + deep);
        NoResult("超长输入 > 256", "=" + new string('1', 300));

        Console.WriteLine();
        Console.WriteLine("===== 3. 普通搜索不受影响 =====");
        var items = new List<ShortCutItem>
        {
            new() { ShortCut = "calc", Name = "计算器", CommandLine = "calc.exe", Freq = 5 },
            new() { ShortCut = "notepad", Name = "记事本", CommandLine = "notepad.exe", Freq = 3 },
            new() { ShortCut = "chrome", Name = "浏览器", CommandLine = "chrome.exe", Freq = 1 }
        };
        foreach (var i in items) Refresh(items, i);

        Check("输入 calc 命中快捷词", SearchEngine.Search("calc", items).Items.FirstOrDefault()?.ShortCut ?? "<null>", "calc");
        Check("输入 计算 命中名称", SearchEngine.Search("计算", items).Items.FirstOrDefault()?.Name ?? "<null>", "计算器");
        Check("输入 2026-11-28 不算算式", SearchEngine.Search("2026-11-28", items).Items.Any(x => x.IsSpecialCommand).ToString(), "False");
        Check("输入 =2026-11-28 强制计算", SearchEngine.Search("=2026-11-28", items).Items.FirstOrDefault()?.CommandLine ?? "<null>", "COPY:1987");

        Console.WriteLine();
        Console.WriteLine("===== 4. 空输入：置顶 → 最近 → 高频 =====");
        var ordered = new List<ShortCutItem>
        {
            new() { ShortCut = "hot",  Name = "高频项", CommandLine = "a.exe", Freq = 900 },
            new() { ShortCut = "recent", Name = "最近项", CommandLine = "b.exe", Freq = 1,
                    LastUsedAt = DateTimeOffset.Now.ToUnixTimeSeconds() },
            new() { ShortCut = "pin",   Name = "置顶项", CommandLine = "c.exe", Freq = 0, Pinned = true }
        };
        var empty = SearchEngine.Search("", ordered).Items;
        Console.WriteLine("        顺序: " + string.Join(" > ", empty.Select(x => x.ShortCut)));
        Check("置顶排第 1", empty[0].ShortCut, "pin");
        Check("最近排第 2", empty[1].ShortCut, "recent");
        Check("高频排第 3", empty[2].ShortCut, "hot");

        Console.WriteLine();
        Console.WriteLine("===== 5. f 前缀识别 =====");
        Check("f test 命中", SearchEngine.TryParseFileQuery("f test", out var kw).ToString() + "/" + kw, "True/test");
        Check("fx 不命中", SearchEngine.TryParseFileQuery("fx", out _).ToString(), "False");
        Check("f 空关键词不命中", SearchEngine.TryParseFileQuery("f ", out _).ToString(), "False");
        Check("f 模式返回空候选", SearchEngine.Search("f abc", items).Items.Count.ToString(), "0");

        Console.WriteLine();
        Console.WriteLine("===== 6. 计算器边界：字面量 / 上限 / 溢出 =====");
        Eval("0x", null);                                        // 只有前缀没有数字
        Eval("0b2", null);                                       // 非法二进制位
        Eval("65535 in hex", "0xFFFF");                          // 进制换算上界
        Eval("=1e308 * 10", null);                               // 溢出成 Infinity 不应产出结果
        TestNestingBoundary();                                   // 嵌套上限的行为契约

        Console.WriteLine();
        Console.WriteLine("===== 7. 排序稳定性 =====");
        var sameFreq = Enumerable.Range(0, 6)
            .Select(i => new ShortCutItem { ShortCut = "s" + i, Name = "同名" + i, CommandLine = i + ".exe", Freq = 0 })
            .ToList();
        foreach (var i in sameFreq) Refresh(sameFreq, i);
        var stable = SearchEngine.Search("", sameFreq).Items.Select(x => x.ShortCut).ToList();
        Check("同分保持插入顺序", string.Join(",", stable), "s0,s1,s2,s3,s4,s5");

        var pinnedGroup = new List<ShortCutItem>
        {
            new() { ShortCut = "pOld", Name = "置顶旧", CommandLine = "a.exe", Pinned = true, Freq = 1, LastUsedAt = 1000 },
            new() { ShortCut = "pNew", Name = "置顶新", CommandLine = "b.exe", Pinned = true, Freq = 1, LastUsedAt = 9000 },
            new() { ShortCut = "normal", Name = "普通", CommandLine = "c.exe", Freq = 999 }
        };
        foreach (var i in pinnedGroup) Refresh(pinnedGroup, i);
        var groupOrder = SearchEngine.Search("", pinnedGroup).Items.Select(x => x.ShortCut).ToList();
        Console.WriteLine("        顺序: " + string.Join(" > ", groupOrder));
        Check("置顶组整体压过高频项", groupOrder.IndexOf("normal").ToString(), "2");
        Check("置顶组内同频保持原序", string.Join(",", groupOrder.Take(2)), "pOld,pNew");

        Console.WriteLine();
        Console.WriteLine("===== 8. 草稿项不落盘（IsDraft） =====");
        TestDraftPersistence();

        Console.WriteLine();
        Console.WriteLine("===== 9. 写盘失败降级（文件被占用） =====");
        TestWriteFailureKeepsDirty();

        Console.WriteLine();
        Console.WriteLine("===== 10. 性能阈值 =====");
        TestPerformanceThresholds();

        Console.WriteLine();
        Console.WriteLine(_fail == 0 ? "★ 全部通过" : $"★ 有 {_fail} 项失败");
        Environment.Exit(_fail == 0 ? 0 : 1);
    }

    /// <summary>
    /// 通过反射调用 internal 的 FileSearchService，验证两条路径：
    /// es.exe 存在 → 走 Everything；不存在 → 回退目录枚举。
    /// </summary>
    private static void RunFileSearchProbe(string mode)
    {
        var asm = typeof(SearchEngine).Assembly;
        var type = asm.GetType("ALTRun.Services.FileSearchService");
        if (type == null)
        {
            Console.WriteLine("[FAIL] 找不到 FileSearchService");
            _fail++;
            return;
        }

        var availableProp = type.GetProperty("IsEverythingAvailable",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        bool available = (bool)availableProp.GetValue(null);
        Console.WriteLine($"模式={mode}  IsEverythingAvailable={available}");

        var method = type.GetMethod("SearchAsync",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        var task = (System.Threading.Tasks.Task<List<ShortCutItem>>)method.Invoke(
            null, new object[] { "notepad", System.Threading.CancellationToken.None });
        var list = task.GetAwaiter().GetResult();

        Console.WriteLine($"结果数={list.Count}");
        foreach (var it in list)
        {
            Console.WriteLine($"  [{it.ShortCut}] {it.Name}  <- {it.CommandLine}");
        }

        if (mode == "everything")
        {
            Check("Everything 分支命中 3 条", list.Count.ToString(), "3");
            Check("第 1 条为 notepad", list.ElementAtOrDefault(0)?.CommandLine ?? "", @"C:\Windows\notepad.exe");
            Check("中文路径解码正确", list.ElementAtOrDefault(2)?.CommandLine ?? "", @"C:\测试目录\示例文档.txt");
            Check("候选项标记为动态项", (list.FirstOrDefault()?.IsSpecialCommand ?? false).ToString(), "True");
            Check("徽标显示 f", list.FirstOrDefault()?.ShortCut ?? "", "f");
        }
        else
        {
            // 回退枚举：临时目录造一棵已知结构，把根目录注入配置后按名字搜
            string root = Path.Combine(Path.GetTempPath(), "altrun_fs_probe_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllText(Path.Combine(root, "probe_alpha.txt"), "x");
            File.WriteAllText(Path.Combine(root, "other.txt"), "x");
            File.WriteAllText(Path.Combine(root, "sub", "probe_beta.txt"), "x");

            try
            {
                ALTRun.App.Config.Settings.FileSearchRoots.Add(root);

                var probeMethod = type.GetMethod("SearchAsync",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                var probeTask = (System.Threading.Tasks.Task<List<ShortCutItem>>)probeMethod.Invoke(
                    null, new object[] { "probe_", System.Threading.CancellationToken.None });
                var probeList = probeTask.GetAwaiter().GetResult();

                Console.WriteLine($"  回退命中 {probeList.Count} 条: " +
                                  string.Join(", ", probeList.Select(x => x.Name)));

                Check("回退枚举命中 2 条(含子目录)", probeList.Count.ToString(), "2");
                Check("不误命中无关文件", probeList.Any(x => x.Name.StartsWith("other")).ToString(), "False");
                Check("能下探子目录", probeList.Any(x => x.Name.Contains("probe_beta")).ToString(), "True");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }

    /// <summary>
    /// 嵌套上限的行为契约：一定能容纳到 16 层（够用），但不得超过 64 层（防栈溢出）。
    /// 不写死具体数字——上限指的是"解析器递归深度"，一层括号会消耗两级递归，
    /// 所以括号层数约为常量的一半；改实现时数字会变，但"有上限且落在合理区间"必须恒成立。
    /// </summary>
    private static void TestNestingBoundary()
    {
        int maxN = 0;
        for (int n = 1; n <= 80; n++)
        {
            if (!EvaluatesTo("=" + new string('(', n) + "1" + new string(')', n), "1")) break;
            maxN = n;
        }

        bool inRange = maxN >= 16 && maxN <= 64;
        if (!inRange) _fail++;
        Console.WriteLine($"[{(inRange ? "PASS" : "FAIL")}] {"嵌套上限落在 16~64 层之间",-30} => {maxN} 层（实测边界）");

        bool rejectsMore = maxN > 0 && !EvaluatesTo("=" + new string('(', maxN + 1) + "1" + new string(')', maxN + 1), "1");
        if (!rejectsMore) _fail++;
        Console.WriteLine($"[{(rejectsMore ? "PASS" : "FAIL")}] {"超出一层即被拒绝",-30} => {maxN + 1} 层无结果");
    }

    private static bool EvaluatesTo(string input, string expected)
    {
        var r = SearchEngine.Search(input, new List<ShortCutItem>());
        string copy = r.Items.FirstOrDefault(x => x.IsSpecialCommand)?.CommandLine ?? "<null>";
        if (copy.StartsWith("COPY:")) copy = copy.Substring(5);
        return copy == expected;
    }

    /// <summary>
    /// Windows 下 MoveFileEx 能覆盖只读文件，只读属性挡不住原子替换）。
    /// 期望：不抛异常、磁盘内容不变、脏标记保留（下次还能重试）。
    /// </summary>
    private static void TestWriteFailureKeepsDirty()
    {
        string probe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ALTRun_Config.json");
        string backup = probe + ".ro-bak";

        try
        {
            if (File.Exists(probe)) File.Copy(probe, backup, true);

            var seed = new AppSettings
            {
                ShortCuts = new List<ShortCutItem>
                {
                    new() { ShortCut = "locked", Name = "被占用前", CommandLine = "locked.exe", Freq = 1 }
                }
            };
            File.WriteAllText(probe, JsonSerializer.Serialize(seed, new JsonSerializerOptions { WriteIndented = true }));

            var cfg = new ConfigManager();
            cfg.Load();   // Load 可能补齐缺失字段并回写，因此"基准内容"要在 Load 之后再取
            cfg.Settings.ShortCuts.Add(new ShortCutItem
            {
                ShortCut = "after_unlock",
                Name = "解锁后新增",
                CommandLine = "ro.exe",
                Freq = 0
            });

            string before = File.ReadAllText(probe);

            string outcome;
            using (new FileStream(probe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    cfg.Save();
                    outcome = "no-throw";
                }
                catch (Exception ex)
                {
                    outcome = "throw:" + ex.GetType().Name;
                }
            }

            var dirtyField = typeof(ConfigManager).GetField("_isDirty",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            Check("文件被占用时保存不抛异常", outcome, "no-throw");
            Check("文件被占用时磁盘内容未被改写", (File.ReadAllText(probe) == before).ToString(), "True");
            Check("失败后不留 .tmp 残骸", File.Exists(probe + ".tmp").ToString(), "False");
            Check("写失败保留脏标记（可重试）", (dirtyField?.GetValue(cfg) ?? "<no-field>").ToString(), "True");

            // 占用解除后必须真的写得进去，且脏标记清零
            cfg.Save();
            var onDisk = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(probe));
            Check("解除占用后改动落盘", onDisk.ShortCuts.Any(x => x.ShortCut == "after_unlock").ToString(), "True");
            Check("落盘成功后脏标记清零", (dirtyField?.GetValue(cfg) ?? "<no-field>").ToString(), "False");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"[FAIL] 写盘失败降级用例异常: {ex}");
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.SetAttributes(probe, FileAttributes.Normal);
                if (File.Exists(backup)) { File.Copy(backup, probe, true); File.Delete(backup); }
                else if (File.Exists(probe)) File.Delete(probe);
            }
            catch { }
        }
    }

    /// <summary>
    /// 性能阈值：把已经实测过的数字固化成断言，防止后续迭代悄悄退化。
    /// 阈值都留了 2~5 倍余量，只拦"数量级退步"，不会因为机器忙就红。
    /// </summary>
    private static void TestPerformanceThresholds()
    {
        // 造一份接近真实规模的配置（部署版有 212 条）
        var bulk = new List<ShortCutItem>();
        for (int i = 0; i < 220; i++)
        {
            var item = new ShortCutItem
            {
                ShortCut = "k" + i,
                Name = "测试项目" + i,
                CommandLine = $"C:\\Program Files\\App{i}\\app{i}.exe",
                Freq = i % 17,
                LastUsedAt = i % 3 == 0 ? DateTimeOffset.Now.ToUnixTimeSeconds() - i : 0
            };
            Refresh(bulk, item);
            bulk.Add(item);
        }

        // 预热一轮，避免把 JIT 成本算进第一条
        SearchEngine.Search("k1", bulk);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) SearchEngine.Search("k1", bulk);
        sw.Stop();
        double perSearch = sw.Elapsed.TotalMilliseconds / 100;
        Under("搜索 220 条配置（每次）", perSearch, 20);

        sw.Restart();
        for (int i = 0; i < 100; i++) SearchEngine.Search("=1+2*3", bulk);
        sw.Stop();
        double perCalc = sw.Elapsed.TotalMilliseconds / 100;
        Under("计算器求值（每次）", perCalc, 5);

        sw.Restart();
        for (int i = 0; i < 100; i++) SearchEngine.Search("", bulk);
        sw.Stop();
        double perEmpty = sw.Elapsed.TotalMilliseconds / 100;
        Under("空输入页（每次）", perEmpty, 20);
    }

    private static void Under(string label, double actualMs, double limitMs)
    {
        bool ok = actualMs < limitMs;
        if (!ok) _fail++;
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {label,-34} => {actualMs:F2} ms (阈值 {limitMs} ms)");
    }

    private static void Refresh(List<ShortCutItem> all, ShortCutItem i)
    {
        i.LowerShortCut = (i.ShortCut ?? "").ToLowerInvariant();
        i.LowerName = (i.Name ?? "").ToLowerInvariant();
        i.PinyinInitials = ALTRun.Services.PinyinHelper.GetInitials(i.Name ?? "");
        i.LowerPinyinInitials = i.PinyinInitials.ToLowerInvariant();
        i.PinyinShortcut = ALTRun.Services.PinyinHelper.GetInitials(i.ShortCut ?? "");
        i.LowerPinyinShortcut = i.PinyinShortcut.ToLowerInvariant();
    }

    private static void Eval(string input, string expected)
    {
        var r = SearchEngine.Search("=" + input.TrimStart('='), new List<ShortCutItem>());
        string copy = r.Items.FirstOrDefault(x => x.IsSpecialCommand)?.CommandLine ?? "<null>";
        if (copy.StartsWith("COPY:")) copy = copy.Substring(5);
        if (expected == null) Check($"{input}", copy == "<null>" ? "<null>" : copy, "<null>");
        else Check($"{input}", copy == "<null>" ? "<null>" : copy, expected);
    }

    private static void Name(string input, string expected)
    {
        var r = SearchEngine.Search(input, new List<ShortCutItem>());
        Check($"{input} 显示名", r.Items.FirstOrDefault()?.Name ?? "<null>", expected);
    }

    private static void NoResult(string label, string input)
    {
        var r = SearchEngine.Search(input, new List<ShortCutItem>());
        bool none = !r.Items.Any(x => x.IsSpecialCommand);
        if (!none) _fail++;
        Console.WriteLine($"[{(none ? "PASS" : "FAIL")}] {label,-34} => 未产出计算结果");
    }

    /// <summary>
    /// 直接验证"占位项只进内存不落盘"：加载配置 → 加一条 IsDraft 项 → Save → 重新读盘。
    /// 另测一次"草稿转正"必须能正常写入。
    /// ConfigManager 固定用 BaseDirectory 找配置，所以这里把种子配置写在 Verify.exe 同目录。
    /// </summary>
    private static void TestDraftPersistence()
    {
        string probe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ALTRun_Config.json");
        string backup = probe + ".probe-bak";

        try
        {
            if (File.Exists(probe)) File.Copy(probe, backup, true);

            var seed = new AppSettings
            {
                ShortCuts = new List<ShortCutItem>
                {
                    new() { ShortCut = "keep", Name = "保留项", CommandLine = "keep.exe", Freq = 7 }
                }
            };
            File.WriteAllText(probe, JsonSerializer.Serialize(seed, new JsonSerializerOptions { WriteIndented = true }));

            var cfg = new ConfigManager();
            cfg.Load();

            int before = cfg.Settings.ShortCuts.Count;

            // 模拟"点新建项"留下的占位条目
            cfg.Settings.ShortCuts.Insert(0, new ShortCutItem
            {
                ShortCut = "new",
                Name = AppStrings.NewShortCutName,
                CommandLine = "",
                IsDraft = true
            });

            cfg.Save();   // 这一步在旧实现里会把占位项写进磁盘

            var onDisk = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(probe));
            bool draftLeaked = onDisk.ShortCuts.Any(x => (x.ShortCut ?? "") == "new");
            Check("Save 后磁盘无占位项", draftLeaked.ToString(), "False");
            Check("Save 后真实条目数量不变", onDisk.ShortCuts.Count.ToString(), before.ToString());
            Check("内存里占位项仍在(供界面显示)", cfg.Settings.ShortCuts.Any(x => x.IsDraft).ToString(), "True");

            // 草稿转正后必须能落盘
            var draft = cfg.Settings.ShortCuts.First(x => x.IsDraft);
            draft.IsDraft = false;
            draft.ShortCut = "real";
            draft.Name = "转正项";
            cfg.Save();

            var onDisk2 = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(probe));
            Check("草稿转正后已落盘", onDisk2.ShortCuts.Any(x => x.ShortCut == "real").ToString(), "True");
            Check("落盘后顺序未被打乱", onDisk2.ShortCuts[0].ShortCut, "real");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"[FAIL] 草稿持久化用例异常: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(backup)) { File.Copy(backup, probe, true); File.Delete(backup); }
                else if (File.Exists(probe)) File.Delete(probe);
                string freq = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ALTRun_Freq.json");
                if (File.Exists(freq) && !File.Exists(backup)) File.Delete(freq);
            }
            catch { }
        }
    }
}
