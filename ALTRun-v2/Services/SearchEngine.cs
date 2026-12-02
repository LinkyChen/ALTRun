using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ALTRun.Models;

namespace ALTRun.Services
{
    public class SearchResult
    {
        public List<ShortCutItem> Items { get; set; } = new();
        public string ExtractedParam { get; set; } = string.Empty;
        public string RawQuery { get; set; } = string.Empty;
    }

    public class SearchEngine
    {
        public static SearchResult Search(string rawInput, List<ShortCutItem> allItems)
        {
            var result = new SearchResult { RawQuery = rawInput };
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                // 空输入页：置顶 → 最近使用 → 高频，取 10 条。
                // 分三档而不是简单按 Freq 排：
                //   置顶（用户显式固定）永远在最前，组内按频次；
                //   用过但没置顶的按最近使用时间倒序（"昨天用的那个"通常比"一个月前用了 50 次"更常找）；
                //   剩下的才退回历史频次。
                var topList = allItems
                    .OrderByDescending(EmptyInputTier)
                    .ThenByDescending(x => EmptyInputTier(x) == 2 ? x.Freq : 0)
                    .ThenByDescending(x => EmptyInputTier(x) == 1 ? x.LastUsedAt : 0)
                    .ThenByDescending(x => x.Freq)
                    .Take(10)
                    .Select(x => x.CopyForDisplay())
                    .ToList();

                AssignDisplayIndex(topList);
                result.Items = topList;
                return result;
            }

            string input = rawInput.Trim();

            // 0. 文件搜索模式 `f 关键词`：结果需要磁盘 IO（Everything / 回退枚举），
            //    由调用方异步补入，本方法只负责把普通候选项清空，避免"先闪一批无关结果"。
            if (TryParseFileQuery(input, out _))
            {
                result.Items = new List<ShortCutItem>();
                return result;
            }

            // 1. 命令行直达模式: 以 > 开头
            if (input.StartsWith(">"))
            {
                string cmdToRun = input.Substring(1).Trim();
                var cmdItem = new ShortCutItem
                {
                    ShortCut = ">",
                    Name = $"执行终端命令: {cmdToRun}",
                    CommandLine = $"RUNCMD:{cmdToRun}",
                    DisplayIndex = "1",
                    IsSpecialCommand = true
                };
                result.Items.Add(cmdItem);
                return result;
            }

            // 2. 即时计算 / 单位换算 / 进制与日期运算：以 = 开头，或输入形如算式/换算
            if (input.StartsWith("=") || IsMathExpression(input) || LooksLikeConversion(input))
            {
                string expr = input.StartsWith("=") ? input.Substring(1).Trim() : input;
                string? calcVal = TryEvaluateExtended(expr, out string calcDisplay);
                if (!string.IsNullOrEmpty(calcVal))
                {
                    var calcItem = new ShortCutItem
                    {
                        ShortCut = input.StartsWith("=") ? "=" : "≈",
                        Name = $"计算结果: {calcDisplay} (回车复制)",
                        CommandLine = $"COPY:{calcVal}",
                        DisplayIndex = "1",
                        IsSpecialCommand = true
                    };
                    result.Items.Add(calcItem);
                }
            }

            // 3. 分离关键词与参数 (例如 "g rust" -> 关键词 "g", 参数 "rust")
            string keyword = input;
            string param = string.Empty;
            int spaceIndex = input.IndexOf(' ');
            if (spaceIndex > 0)
            {
                keyword = input.Substring(0, spaceIndex).Trim();
                param = input.Substring(spaceIndex + 1).Trim();
            }
            result.ExtractedParam = param;

            string lowerKeyword = keyword.ToLowerInvariant();

            // 4. 对所有快捷项进行加权打分
            // 只为最终入选的 Top 10 分配对象：原实现对「每个命中项」都 CopyForDisplay() 再 Take(10)，
            // 200 条配置输入单个字母时常有上百条命中，每次按键都会产生上百个即死对象（Gen0 压力直接转成 CPU）。
            const int MaxResults = 10;
            Span<int> topScores = stackalloc int[MaxResults];
            Span<int> topFreqs = stackalloc int[MaxResults];
            var topItems = new ShortCutItem?[MaxResults];
            int topCount = 0;

            foreach (var item in allItems)
            {
                int score = CalculateMatchScore(item, lowerKeyword);
                if (score <= 0) continue;

                int freq = item.Freq;

                // 槽位已满且不比末位更优：直接丢弃，连比较都省掉后续搬移
                if (topCount == MaxResults &&
                    !IsHigherRank(score, freq, topScores[MaxResults - 1], topFreqs[MaxResults - 1]))
                {
                    continue;
                }

                int pos = topCount < MaxResults ? topCount : MaxResults - 1;
                while (pos > 0 && IsHigherRank(score, freq, topScores[pos - 1], topFreqs[pos - 1]))
                {
                    topScores[pos] = topScores[pos - 1];
                    topFreqs[pos] = topFreqs[pos - 1];
                    topItems[pos] = topItems[pos - 1];
                    pos--;
                }

                topScores[pos] = score;
                topFreqs[pos] = freq;
                topItems[pos] = item;
                if (topCount < MaxResults) topCount++;
            }

            // 排序口径与原实现一致：匹配分高者优先，同分时按使用频次 Freq 降序
            var finalItems = new List<ShortCutItem>(topCount + result.Items.Count);
            for (int i = 0; i < topCount; i++)
            {
                var copy = topItems[i]!.CopyForDisplay();
                copy.MatchScore = topScores[i];
                finalItems.Add(copy);
            }

            // 如果已有计算器条目，插在最前
            if (result.Items.Count > 0)
            {
                finalItems.InsertRange(0, result.Items);
            }

            AssignDisplayIndex(finalItems);
            result.Items = finalItems;
            return result;
        }

        /// <summary>
        /// 排序比较：匹配分高者排前；同分时频次高者排前；两者都相同则视为「不更优」，
        /// 从而保留先出现的条目（与被替换掉的稳定排序 Take(10) 行为一致）。
        /// </summary>
        private static bool IsHigherRank(int scoreA, int freqA, int scoreB, int freqB)
            => scoreA > scoreB || (scoreA == scoreB && freqA > freqB);

        /// <summary>
        /// 只判断"有没有匹配"，不打分排序、不 CopyForDisplay、不构造 SearchResult。
        /// 数字键直达只需要一个布尔判断，走 Search() 会在按键热路径上产生整表分配。
        /// </summary>
        public static bool HasAnyMatch(string rawInput, List<ShortCutItem> allItems)
        {
            if (allItems == null || allItems.Count == 0) return false;
            if (string.IsNullOrWhiteSpace(rawInput)) return true;

            string input = rawInput.Trim();

            // 命令行直达、文件搜索与计算/换算结果与 Search() 保持一致
            if (input.StartsWith(">")) return true;
            if (TryParseFileQuery(input, out _)) return true;
            if (input.StartsWith("=") || IsMathExpression(input) || LooksLikeConversion(input))
            {
                string expr = input.StartsWith("=") ? input.Substring(1).Trim() : input;
                if (!string.IsNullOrEmpty(TryEvaluateExtended(expr, out _))) return true;
            }

            string keyword = input;
            int spaceIndex = input.IndexOf(' ');
            if (spaceIndex > 0) keyword = input.Substring(0, spaceIndex).Trim();

            string lowerKeyword = keyword.ToLowerInvariant();
            foreach (var item in allItems)
            {
                if (CalculateMatchScore(item, lowerKeyword) > 0) return true;
            }
            return false;
        }

        private static int CalculateMatchScore(ShortCutItem item, string lowerKeyword)
        {
            // 优先使用预计算缓存；临时构造项（计算器/终端命令）缓存为空时实时计算兜底。
            // 配置被手工编辑成 "ShortCut": null 时旧写法的 ToLowerInvariant() 会抛空引用，因此统一用 ?? "" 兜底。
            string lowerShortcut = string.IsNullOrEmpty(item.LowerShortCut)
                ? (item.ShortCut ?? "").ToLowerInvariant() : item.LowerShortCut;
            string lowerName = string.IsNullOrEmpty(item.LowerName)
                ? (item.Name ?? "").ToLowerInvariant() : item.LowerName;
            string pinyinName = string.IsNullOrEmpty(item.LowerPinyinInitials)
                ? (item.PinyinInitials ?? "").ToLowerInvariant() : item.LowerPinyinInitials;
            string pinyinShortcut = string.IsNullOrEmpty(item.LowerPinyinShortcut)
                ? (item.PinyinShortcut ?? "").ToLowerInvariant() : item.LowerPinyinShortcut;

            int baseScore = 0;

            // 1. 完全精确匹配 (ShortCut 或 拼音首字母，如输入 jsq 完全命中 计算器)
            if (lowerShortcut == lowerKeyword)
            {
                baseScore = 10000;
            }
            else if (!string.IsNullOrEmpty(pinyinName) && pinyinName == lowerKeyword)
            {
                baseScore = 9000;
            }
            else if (!string.IsNullOrEmpty(pinyinShortcut) && pinyinShortcut == lowerKeyword)
            {
                baseScore = 8500;
            }
            // 2. 前缀匹配 (如输入 js 前缀命中 计算器 jsq)
            else if (lowerShortcut.StartsWith(lowerKeyword))
            {
                baseScore = 7000 - (lowerShortcut.Length - lowerKeyword.Length) * 10;
            }
            else if (!string.IsNullOrEmpty(pinyinName) && pinyinName.StartsWith(lowerKeyword))
            {
                baseScore = 6500 - (pinyinName.Length - lowerKeyword.Length) * 10;
            }
            else if (!string.IsNullOrEmpty(pinyinShortcut) && pinyinShortcut.StartsWith(lowerKeyword))
            {
                baseScore = 6400 - (pinyinShortcut.Length - lowerKeyword.Length) * 10;
            }
            // 3. 包含匹配 (如输入 q 包含命中 计算器 jsq)
            else if (lowerShortcut.Contains(lowerKeyword))
            {
                baseScore = 3500;
            }
            else if (!string.IsNullOrEmpty(pinyinName) && pinyinName.Contains(lowerKeyword))
            {
                baseScore = 3200;
            }
            else if (!string.IsNullOrEmpty(pinyinShortcut) && pinyinShortcut.Contains(lowerKeyword))
            {
                baseScore = 3100;
            }
            // 4. 名称中文直接包含匹配 (如输入 "计算" 包含命中 "计算器")
            else if (lowerName.Contains(lowerKeyword))
            {
                baseScore = 3000;
            }
            // 5. 模糊跳字匹配 (Fuzzy Match: 如 "calc" 匹配 "clc", "jsq" 匹配 "jq")
            else if (IsFuzzyMatch(lowerShortcut, lowerKeyword) ||
                     IsFuzzyMatch(lowerName, lowerKeyword) ||
                     (!string.IsNullOrEmpty(pinyinName) && IsFuzzyMatch(pinyinName, lowerKeyword)) ||
                     (!string.IsNullOrEmpty(pinyinShortcut) && IsFuzzyMatch(pinyinShortcut, lowerKeyword)))
            {
                baseScore = 1500;
            }

            if (baseScore > 0)
            {
                // 结合历史频次加权
                return baseScore + Math.Min(item.Freq * 5, 2000);
            }

            return 0;
        }

        private static bool IsFuzzyMatch(string target, string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return true;
            if (string.IsNullOrEmpty(target)) return false;

            int patternIdx = 0;
            for (int i = 0; i < target.Length; i++)
            {
                if (target[i] == pattern[patternIdx])
                {
                    patternIdx++;
                    if (patternIdx == pattern.Length) return true;
                }
            }
            return false;
        }

        private static bool IsMathExpression(string text)
        {
            if (text.Length < 3) return false;
            bool hasOp = false;
            foreach (char c in text)
            {
                if (c == '+' || c == '-' || c == '*' || c == '/' || c == '%')
                    hasOp = true;
                else if (!char.IsDigit(c) && c != '.' && c != '(' && c != ')' && c != ' ')
                    return false;
            }
            if (!hasOp) return false;

            // 日期不是算式：2026-11-28 完全符合"数字 + 运算符"，会被算成 1987 并霸占候选第 1 位。
            // 三段纯数字（用 - 或 / 连接，且首尾有一段是 4 位年份）按日期处理，交回正常搜索；
            // 需要强制计算时仍可用 "=" 前缀（=2026-11-28）绕开这个判断。
            if (LooksLikeDate(text)) return false;

            return true;
        }

        /// <summary>
        /// 形如 2026-11-28 / 2026/11/28 / 11-28-2026 的日期；要求至少一段是 4 位年份，
        /// 避免把 "1-2-3" 这种正常算式误判成日期而漏算。
        /// </summary>
        private static bool LooksLikeDate(string text)
        {
            string[] parts = text.Trim().Split('-', '/');
            if (parts.Length != 3) return false;

            foreach (string part in parts)
            {
                if (part.Length == 0 || part.Length > 4) return false;
                foreach (char c in part)
                {
                    if (!char.IsDigit(c)) return false;
                }
            }

            return parts[0].Length == 4 || parts[2].Length == 4;
        }

        // ══════════════════════════════════════════════════════════════
        //  空输入分档：2 = 置顶，1 = 用过（按最近使用），0 = 其余（按频次）
        // ══════════════════════════════════════════════════════════════
        private static int EmptyInputTier(ShortCutItem x)
            => x.Pinned ? 2 : (x.LastUsedAt > 0 ? 1 : 0);

        /// <summary>
        /// 识别 `f 关键词` 文件搜索。命中返回 true 并给出关键词；结果由调用方异步补入
        /// （Everything 或回退枚举），本类保持纯同步、不碰磁盘。
        /// </summary>
        public static bool TryParseFileQuery(string? rawInput, out string keyword)
        {
            keyword = string.Empty;
            if (string.IsNullOrWhiteSpace(rawInput)) return false;

            string t = rawInput.Trim();
            if (t.Length < 3) return false;
            if ((t[0] != 'f' && t[0] != 'F') || t[1] != ' ') return false;

            keyword = t.Substring(2).Trim();
            return keyword.Length > 0;
        }

        // ══════════════════════════════════════════════════════════════
        //  扩展求值：日期运算 → 单位/进制换算 → 普通算式
        // ══════════════════════════════════════════════════════════════

        /// <summary>
        /// 统一求值入口。返回「回车时要复制的值」，同时给出「候选行上显示的文本」
        /// （换算结果可能带单位/进制注释，比复制值更长）。
        /// </summary>
        private static string? TryEvaluateExtended(string expr, out string display)
        {
            display = string.Empty;
            if (string.IsNullOrWhiteSpace(expr)) return null;

            // 与输入框 MaxLength=256 保持同一上限：即便有别的调用方绕过输入框，也不能让
            // 解析器吃到超长字符串（深度上限挡的是嵌套，长度还得单独挡）。
            if (expr.Length > 256) return null;

            // 1. 日期运算：today + 30d / now - 2h
            if (TryEvaluateDateMath(expr, out string dateValue, out string dateDisplay))
            {
                display = dateDisplay;
                return dateValue;
            }

            // 2. 单位换算 / 进制换算：10 km in mi、255 in hex
            if (TryEvaluateConversion(expr, out string convValue, out string convDisplay))
            {
                display = convDisplay;
                return convValue;
            }

            // 3. 普通算式（含 0x / 0b 字面量）
            if (MathExpressionEvaluator.TryEvaluate(expr, out double value))
            {
                string plain = value.ToString("G", CultureInfo.InvariantCulture);
                display = plain;

                // 输入里出现进制字面量时，额外给出十六进制视图，省得再查一次
                if (ContainsRadixLiteral(expr) && value >= 0 && Math.Abs(value - Math.Round(value)) < 1e-9)
                {
                    display = $"{plain} （0x{(long)Math.Round(value):X}）";
                }
                return plain;
            }

            return null;
        }

        private static bool ContainsRadixLiteral(string expr)
        {
            for (int i = 0; i + 1 < expr.Length; i++)
            {
                if (expr[i] == '0' && (expr[i + 1] == 'x' || expr[i + 1] == 'X' || expr[i + 1] == 'b' || expr[i + 1] == 'B'))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 是否需要当作"换算表达式"处理。刻意设得保守，避免把普通英文搜索当成算式：
        /// 只认 0x/0b 字面量、today/now 前缀，以及同时含数字和 " in " / " to " 关键字的输入。
        /// </summary>
        private static bool LooksLikeConversion(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();

            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) return true;

            if (StartsWithToken(t, "today") || StartsWithToken(t, "now")) return true;

            if (FindConversionSeparator(t) > 0)
            {
                foreach (char c in t)
                {
                    if (char.IsDigit(c)) return true;
                }
            }
            return false;
        }

        /// <summary>匹配 "today"/"now" 这类独立词：后面必须是结束、空格或正负号。</summary>
        private static bool StartsWithToken(string text, string token)
        {
            if (!text.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return false;
            if (text.Length == token.Length) return true;
            char c = text[token.Length];
            return c == ' ' || c == '+' || c == '-';
        }

        /// <summary>找 " in " / " to " 分隔符，返回其起始索引；找不到返回 -1。两者长度都是 4。</summary>
        private static int FindConversionSeparator(string text)
        {
            for (int i = 1; i + 3 < text.Length; i++)
            {
                if (text[i] != ' ') continue;
                if (text[i + 3] != ' ') continue;
                char a = char.ToLowerInvariant(text[i + 1]);
                char b = char.ToLowerInvariant(text[i + 2]);
                if ((a == 'i' && b == 'n') || (a == 't' && b == 'o')) return i;
            }
            return -1;
        }

        // ── 单位表：基准量纲 + 到基准的倍率 ──────────────────────────
        // 只收高频单位。刻意不引第三方库、不接单位换算服务——启动器要保持零依赖单文件。
        private static readonly Dictionary<string, (string Dim, double Factor)> Units = new(StringComparer.OrdinalIgnoreCase)
        {
            // 长度（基准：米）
            ["mm"] = ("len", 0.001), ["cm"] = ("len", 0.01), ["m"] = ("len", 1), ["km"] = ("len", 1000),
            ["in"] = ("len", 0.0254), ["inch"] = ("len", 0.0254), ["ft"] = ("len", 0.3048),
            ["foot"] = ("len", 0.3048), ["feet"] = ("len", 0.3048), ["yd"] = ("len", 0.9144),
            ["mi"] = ("len", 1609.344), ["mile"] = ("len", 1609.344),
            // 质量（基准：克）
            ["mg"] = ("mass", 0.001), ["g"] = ("mass", 1), ["kg"] = ("mass", 1000), ["t"] = ("mass", 1000000),
            ["lb"] = ("mass", 453.59237), ["oz"] = ("mass", 28.349523125),
            // 存储（基准：字节，按 1024 进制——与资源管理器显示口径一致）
            ["b"] = ("data", 1), ["byte"] = ("data", 1), ["kb"] = ("data", 1024),
            ["mb"] = ("data", 1048576), ["gb"] = ("data", 1073741824), ["tb"] = ("data", 1099511627776),
            // 时间（基准：秒）
            ["ms"] = ("time", 0.001), ["s"] = ("time", 1), ["sec"] = ("time", 1), ["min"] = ("time", 60),
            ["h"] = ("time", 3600), ["hr"] = ("time", 3600), ["d"] = ("time", 86400),
            ["day"] = ("time", 86400), ["w"] = ("time", 604800),
            // 温度（仿射变换，倍率占位，实际走 ConvertTemperature）
            ["c"] = ("temp", 1), ["℃"] = ("temp", 1), ["f"] = ("temp", 1), ["℉"] = ("temp", 1),
            ["k"] = ("temp", 1)
        };

        private static readonly Dictionary<string, int> BaseKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            ["hex"] = 16, ["16"] = 16, ["十六进制"] = 16,
            ["bin"] = 2, ["2"] = 2, ["二进制"] = 2,
            ["oct"] = 8, ["8"] = 8, ["八进制"] = 8,
            ["dec"] = 10, ["10"] = 10, ["十进制"] = 10
        };

        private static bool TryEvaluateConversion(string expr, out string copyValue, out string display)
        {
            copyValue = string.Empty;
            display = string.Empty;

            int sep = FindConversionSeparator(expr);
            if (sep <= 0) return false;

            string left = expr.Substring(0, sep).Trim();
            string right = expr.Substring(sep + 4).Trim();
            if (left.Length == 0 || right.Length == 0) return false;

            // ① 进制换算：255 in hex
            if (BaseKeywords.TryGetValue(right, out int radix))
            {
                if (!TryParseNumber(left, out double number)) return false;
                if (number < 0 || Math.Abs(number - Math.Round(number)) > 1e-9) return false; // 只有非负整数能转

                long iv = (long)Math.Round(number);
                copyValue = FormatRadix(iv, radix);
                display = radix == 10 ? copyValue : $"{copyValue} （十进制 {iv}）";
                return true;
            }

            // ② 单位换算：10 km in mi
            if (!TrySplitNumberUnit(left, out double value, out string fromUnit)) return false;
            if (!Units.TryGetValue(fromUnit, out var src)) return false;
            if (!Units.TryGetValue(right, out var dst)) return false;
            if (!string.Equals(src.Dim, dst.Dim, StringComparison.Ordinal)) return false; // 不同量纲不换算

            double converted = src.Dim == "temp"
                ? ConvertTemperature(value, fromUnit, right)
                : value * src.Factor / dst.Factor;

            string text = converted.ToString("0.##########", CultureInfo.InvariantCulture);
            copyValue = $"{text} {right}";
            display = copyValue;
            return true;
        }

        private static double ConvertTemperature(double value, string from, string to)
        {
            string f = from.ToLowerInvariant();
            string t = to.ToLowerInvariant();

            double celsius = f switch
            {
                "f" or "℉" => (value - 32) * 5 / 9,
                "k" => value - 273.15,
                _ => value
            };

            return t switch
            {
                "f" or "℉" => celsius * 9 / 5 + 32,
                "k" => celsius + 273.15,
                _ => celsius
            };
        }

        private static string FormatRadix(long value, int radix) => radix switch
        {
            16 => "0x" + value.ToString("X", CultureInfo.InvariantCulture),
            2 => "0b" + Convert.ToString(value, 2),
            8 => "0o" + Convert.ToString(value, 8),
            _ => value.ToString(CultureInfo.InvariantCulture)
        };

        /// <summary>解析一个纯数字（支持 0x / 0b 字面量与小数）。</summary>
        private static bool TryParseNumber(string text, out double value)
        {
            value = 0;
            string t = text.Trim();
            if (t.Length == 0) return false;

            if (t.Length > 2 && t[0] == '0' && (t[1] == 'x' || t[1] == 'X'))
            {
                if (long.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hv))
                {
                    value = hv;
                    return true;
                }
                return false;
            }

            if (t.Length > 2 && t[0] == '0' && (t[1] == 'b' || t[1] == 'B'))
            {
                string digits = t.Substring(2);
                foreach (char c in digits)
                {
                    if (c != '0' && c != '1') return false;
                }
                try
                {
                    value = Convert.ToInt64(digits, 2);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>把 "10km" / "10 km" / "-3.5 m" 拆成数值与单位。</summary>
        private static bool TrySplitNumberUnit(string text, out double value, out string unit)
        {
            value = 0;
            unit = string.Empty;

            string t = text.Trim();
            if (t.Length == 0) return false;

            int i = 0;
            if (t[i] == '+' || t[i] == '-') i++;
            int digitStart = i;
            while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '.')) i++;
            if (i == digitStart) return false;   // 没有数字部分

            if (!double.TryParse(t.Substring(0, i), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return false;

            unit = t.Substring(i).Trim();
            return unit.Length > 0;
        }

        /// <summary>日期运算：today + 30d、today - 1w、now + 2h。支持连续加减。</summary>
        private static bool TryEvaluateDateMath(string expr, out string copyValue, out string display)
        {
            copyValue = string.Empty;
            display = string.Empty;

            string t = expr.Trim();
            bool fromNow = StartsWithToken(t, "now");
            if (!fromNow && !StartsWithToken(t, "today")) return false;

            string rest = t.Substring(fromNow ? 3 : 5).Trim();
            DateTime result = fromNow ? DateTime.Now : DateTime.Today;

            int guard = 0;
            while (rest.Length > 0)
            {
                if (++guard > 8) return false;   // 防止 "today +1d +1d +1d ..." 无限叠加

                char op = rest[0];
                if (op != '+' && op != '-') return false;
                rest = rest.Substring(1).Trim();

                int i = 0;
                while (i < rest.Length && (char.IsDigit(rest[i]) || rest[i] == '.')) i++;
                if (i == 0) return false;
                if (!double.TryParse(rest.Substring(0, i), NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
                    return false;
                rest = rest.Substring(i).Trim();

                int j = 0;
                while (j < rest.Length && char.IsLetter(rest[j])) j++;
                string unit = rest.Substring(0, j).ToLowerInvariant();
                rest = rest.Substring(j).Trim();

                if (amount < 0) return false;
                int sign = op == '-' ? -1 : 1;

                switch (unit)
                {
                    case "d": case "day": case "days": result = result.AddDays(sign * amount); break;
                    case "w": case "week": case "weeks": result = result.AddDays(sign * amount * 7); break;
                    case "h": case "hour": case "hours": result = result.AddHours(sign * amount); break;
                    case "min": case "m": result = result.AddMinutes(sign * amount); break;
                    case "mo": case "month": case "months": result = result.AddMonths(sign * (int)amount); break;
                    case "y": case "year": case "years": result = result.AddYears(sign * (int)amount); break;
                    default: return false;
                }
            }

            copyValue = fromNow
                ? result.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : result.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            display = $"{copyValue} {WeekdayCn(result)}";
            return true;
        }

        private static string WeekdayCn(DateTime d)
            => "周" + "日一二三四五六"[(int)d.DayOfWeek];

        /// <summary>
        /// 轻量四则运算求值器：支持 + - * / %、括号、一元正负号与小数。
        /// 递归下降文法：expr := term {('+'|'-') term}；term := factor {('*'|'/'|'%') factor}；
        /// factor := ('+'|'-')? primary；primary := number | '(' expr ')'。
        /// </summary>
        private class MathExpressionEvaluator
        {
            /// <summary>递归深度上限。正常算式远达不到；纯粹用于阻挡 "(((..." / "----..." 这类恶意的超深嵌套。</summary>
            private const int MaxNestingDepth = 64;

            private readonly string _text;
            private int _pos;
            private int _depth;

            private MathExpressionEvaluator(string text) => _text = text;

            public static bool TryEvaluate(string expression, out double result)
            {
                result = 0;
                if (string.IsNullOrWhiteSpace(expression)) return false;
                try
                {
                    var parser = new MathExpressionEvaluator(expression);
                    double value = parser.ParseExpr();
                    parser.SkipWhiteSpace();
                    // 必须消耗完整输入，否则视为非法表达式（如 "1+2abc"）
                    if (parser._pos != parser._text.Length) return false;
                    if (double.IsNaN(value) || double.IsInfinity(value)) return false;
                    result = value;
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            /// <summary>
            /// 进入一层递归。超过 MaxNestingDepth 立即抛出 FormatException——
            /// 递归下降解析器的栈帧无法通过 try/catch 从 StackOverflow 恢复（后者会直接终止进程），
            /// 因此必须在耗尽栈之前主动中断。
            /// </summary>
            private void EnterRecursion()
            {
                if (++_depth > MaxNestingDepth)
                {
                    _depth--;
                    throw new FormatException("表达式嵌套层级过深");
                }
            }

            private void SkipWhiteSpace()
            {
                while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
            }

            private bool TryConsume(char c)
            {
                SkipWhiteSpace();
                if (_pos < _text.Length && _text[_pos] == c) { _pos++; return true; }
                return false;
            }

            // expr := term {('+'|'-') term}
            private double ParseExpr()
            {
                EnterRecursion();
                try
                {
                    double left = ParseTerm();
                    while (true)
                    {
                        SkipWhiteSpace();
                        if (_pos >= _text.Length) break;
                        char op = _text[_pos];
                        if (op != '+' && op != '-') break;
                        _pos++;
                        double right = ParseTerm();
                        left = op == '+' ? left + right : left - right;
                    }
                    return left;
                }
                finally
                {
                    _depth--;
                }
            }

            // term := factor {('*'|'/'|'%') factor}
            private double ParseTerm()
            {
                double left = ParseFactor();
                while (true)
                {
                    SkipWhiteSpace();
                    if (_pos >= _text.Length) break;
                    char op = _text[_pos];
                    if (op != '*' && op != '/' && op != '%') break;
                    _pos++;
                    double right = ParseFactor();
                    if ((op == '/' || op == '%') && right == 0)
                        throw new DivideByZeroException();
                    left = op switch
                    {
                        '*' => left * right,
                        '/' => left / right,
                        _ => left % right
                    };
                }
                return left;
            }

            // factor := ('+'|'-')? primary
            private double ParseFactor()
            {
                EnterRecursion();
                try
                {
                    if (TryConsume('+')) return ParseFactor();
                    if (TryConsume('-')) return -ParseFactor();
                    return ParsePrimary();
                }
                finally
                {
                    _depth--;
                }
            }

            // primary := number | '(' expr ')'
            private double ParsePrimary()
            {
                SkipWhiteSpace();
                if (TryConsume('('))
                {
                    double value = ParseExpr();
                    if (!TryConsume(')')) throw new FormatException("缺少右括号");
                    return value;
                }

                int start = _pos;

                // 0x / 0b 字面量：先按进制读完整数，再交给上层做四则运算
                // （"0xFF + 1" 这类输入必须能进解析器，否则只能靠字符串特判，逻辑会分叉）
                if (_pos + 1 < _text.Length && _text[_pos] == '0' &&
                    (_text[_pos + 1] == 'x' || _text[_pos + 1] == 'X'))
                {
                    _pos += 2;
                    int hexStart = _pos;
                    while (_pos < _text.Length && Uri.IsHexDigit(_text[_pos])) _pos++;
                    if (_pos == hexStart) throw new FormatException("非法十六进制字面量");
                    return Convert.ToInt64(_text.Substring(hexStart, _pos - hexStart), 16);
                }

                if (_pos + 1 < _text.Length && _text[_pos] == '0' &&
                    (_text[_pos + 1] == 'b' || _text[_pos + 1] == 'B'))
                {
                    _pos += 2;
                    int binStart = _pos;
                    while (_pos < _text.Length && (_text[_pos] == '0' || _text[_pos] == '1')) _pos++;
                    if (_pos == binStart) throw new FormatException("非法二进制字面量");
                    return Convert.ToInt64(_text.Substring(binStart, _pos - binStart), 2);
                }

                while (_pos < _text.Length && (char.IsDigit(_text[_pos]) || _text[_pos] == '.')) _pos++;
                if (start == _pos) throw new FormatException("缺少操作数");
                string number = _text.Substring(start, _pos - start);
                if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
                    throw new FormatException("非法数字");
                return result;
            }
        }

        private static void AssignDisplayIndex(List<ShortCutItem> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                // 1~9 以及 0
                items[i].DisplayIndex = ((i + 1) % 10).ToString();
            }
        }
    }
}
