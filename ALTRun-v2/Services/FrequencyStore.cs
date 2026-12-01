using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ALTRun.Models;

namespace ALTRun.Services
{
    /// <summary>
    /// 独立使用频次存储：把 Freq 从 ALTRun_Config.json 中拆出，写入同目录的 ALTRun_Freq.json。
    /// 版本更新时只需替换 exe（即使连默认配置一起替换），历史使用次数也不会丢失。
    ///
    /// 匹配策略：优先按 Id（Guid，跨版本稳定）；Id 对不上时回退按 ShortCut（快捷词），
    /// 这样即使配置被重建导致 Id 变化，频次依然能找回来。
    /// 文件缺失或损坏时静默降级——沿用配置内的 Freq，绝不因此中断启动。
    /// </summary>
    public class FrequencyStore
    {
        private const string FileName = "ALTRun_Freq.json";
        private readonly string _filePath;
        private readonly Dictionary<string, int> _byId = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _byShortCut = new(StringComparer.OrdinalIgnoreCase);

        public string FilePath => _filePath;

        // S4 频次脏标志：记录上次成功写盘的条目内容。
        // 原实现每次 ConfigManager.Save() 都无条件全量重写频次文件，且 SavedAt = DateTime.Now
        // 保证内容必然变化——即使频次根本没变，文件同步 / 杀软 / 网盘每次都会看到变更。
        private string? _lastWrittenPayload;

        public FrequencyStore(string appDir)
        {
            _filePath = Path.Combine(appDir, FileName);
        }

        /// <summary>从 ALTRun_Freq.json 读取频次到内存。必须在配置加载之前调用。</summary>
        public void Load()
        {
            _byId.Clear();
            _byShortCut.Clear();

            if (!File.Exists(_filePath)) return;

            try
            {
                // 先读进内存再处理，避免持有句柄时又写同目录文件
                string json;
                using (var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                {
                    json = reader.ReadToEnd();
                }

                var data = JsonSerializer.Deserialize<FrequencyData>(json);
                if (data?.Items == null) return;

                foreach (var entry in data.Items)
                {
                    if (entry == null) continue;
                    // 重复键（手工编辑/历史迁移产生）时保留频次较大者，避免后写覆盖前写导致数据丢失
                    if (!string.IsNullOrWhiteSpace(entry.Id))
                    {
                        if (!_byId.TryGetValue(entry.Id, out int existingFreq) || entry.Freq > existingFreq)
                        {
                            _byId[entry.Id] = entry.Freq;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(entry.ShortCut))
                    {
                        if (!_byShortCut.TryGetValue(entry.ShortCut, out int existingFreq) || entry.Freq > existingFreq)
                        {
                            _byShortCut[entry.ShortCut] = entry.Freq;
                        }
                    }
                }

                AppLog.Write($"[ALTRun] 独立频次已加载: {data.Items.Count} 项 ({FilePath})");
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] 独立频次读取失败（忽略，沿用配置内频次）: {ex.Message}");
            }
        }

        /// <summary>把内存中的频次覆盖到快捷项列表上。未匹配到的项保持配置里的原值。</summary>
        public void ApplyTo(IEnumerable<ShortCutItem> items)
        {
            if (items == null) return;

            foreach (var item in items)
            {
                if (item == null) continue;

                if (!string.IsNullOrWhiteSpace(item.Id) && _byId.TryGetValue(item.Id, out int freqById))
                {
                    item.Freq = freqById;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(item.ShortCut) && _byShortCut.TryGetValue(item.ShortCut, out int freqByShortCut))
                {
                    item.Freq = freqByShortCut;
                }
            }
        }

        /// <summary>
        /// 把当前快捷项列表的频次写回 ALTRun_Freq.json（全量覆盖，原子写）。
        /// S4：频次内容没变时直接跳过写盘（SavedAt 也只在内容真正变化时更新），
        /// 消除"每次保存配置都重写频次文件"的写放大。
        /// </summary>
        public void SaveFrom(IEnumerable<ShortCutItem> items)
        {
            try
            {
                var entries = (items ?? Enumerable.Empty<ShortCutItem>())
                    .Where(x => x != null)
                    .Select(x => new FrequencyEntry
                    {
                        Id = x.Id,
                        ShortCut = x.ShortCut,
                        Freq = x.Freq
                    })
                    .ToList();

                // 脏标志比较：序列化条目本体（不含 SavedAt）作为指纹
                string payload = JsonSerializer.Serialize(entries);
                if (string.Equals(payload, _lastWrittenPayload, StringComparison.Ordinal))
                {
                    return; // 频次没变，不写盘
                }

                var data = new FrequencyData
                {
                    Version = 1,
                    // SavedAt 与文件内容一起保持稳定：仅频次真正变化时才更新
                    SavedAt = DateTime.Now,
                    Items = entries
                };

                string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
                WriteAllTextAtomic(_filePath, json);

                // 指纹必须在写盘成功后才更新：若上面抛异常（磁盘满/被占用），
                // 下次 Save 仍会重试；提前更新会让本次频次变化被永久跳过。
                _lastWrittenPayload = payload;
            }
            catch (Exception ex)
            {
                AppLog.Write($"[ALTRun] 独立频次保存失败: {ex.Message}");
            }
        }

        /// <summary>原子写盘收编到 AtomicFile（原先与 ConfigManager 各有一份逐行相同的实现）。</summary>
        private static void WriteAllTextAtomic(string path, string content)
        {
            AtomicFile.WriteAllText(path, content, "独立频次");
        }
    }

    /// <summary>ALTRun_Freq.json 的序列化模型。</summary>
    public class FrequencyData
    {
        public int Version { get; set; } = 1;
        public DateTime SavedAt { get; set; }
        public List<FrequencyEntry> Items { get; set; } = new();
    }

    public class FrequencyEntry
    {
        public string Id { get; set; } = string.Empty;
        public string ShortCut { get; set; } = string.Empty;
        public int Freq { get; set; }
    }
}
