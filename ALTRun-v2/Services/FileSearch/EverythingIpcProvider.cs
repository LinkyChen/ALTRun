using System.Collections.Generic;
using System.Threading;

namespace ALTRun.Services.FileSearch
{
    /// <summary>
    /// 适配器一：Everything 原生 IPC（首选）。
    /// <para>
    /// 前提只有一个——Everything 正在后台运行。不依赖 es.exe，也不碰它的索引文件，
    /// 全盘范围与毫秒级延迟都由 Everything 提供，本程序只负责发一次查询、收一次结果。
    /// </para>
    /// </summary>
    internal sealed class EverythingIpcProvider : IFileSearchProvider
    {
        // Everything 常驻内存，正常 20~80ms 返回；"开机后第一次"可能撞上它建索引，
        // 给到 1.5 秒避免第一次 f 搜索就被判超时。查询在工作线程上跑，用户继续输入会取消。
        private const int TimeoutMs = 1500;

        public string Name => "Everything IPC";

        public bool IsAvailable => EverythingIpc.IsRunning;

        public List<string> Search(string keyword, int maxResults, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return new List<string>();
            return EverythingIpc.Search(keyword, maxResults, TimeoutMs);
        }
    }
}
