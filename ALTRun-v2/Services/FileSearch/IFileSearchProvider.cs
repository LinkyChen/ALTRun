using System.Collections.Generic;
using System.Threading;

namespace ALTRun.Services.FileSearch
{
    /// <summary>
    /// "文件搜索"这个能力的端口。
    /// <para>
    /// 抽出端口的原因很实际：同一个需求有三种完全不同的实现（Everything IPC / es.exe 子进程 /
    /// 目录枚举），它们的可用性、耗时、返回粒度都不一样。原来的写法把三条路塞在一个
    /// <c>SearchCore</c> 里，加第四种（比如 HTTP / ETP）就得改调用方，也没法单独测某一条路。
    /// </para>
    /// <para>
    /// 契约：
    /// ① <see cref="IsAvailable"/> 必须便宜且可重复调用（用于选择顺序，不能有副作用）；
    /// ② <see cref="Search"/> 只返回"路径字符串"，不做排序、不构造 UI 模型——排序与候选项
    ///    构造是编排层的职责，所有适配器共享同一套规则；
    /// ③ 任何实现都不得抛异常：失败一律返回空列表并写日志，由编排层决定降级到下一个适配器。
    /// </para>
    /// </summary>
    internal interface IFileSearchProvider
    {
        /// <summary>引擎名，用于日志与"当前引擎"提示。</summary>
        string Name { get; }

        /// <summary>当前环境下这条路是否可用。</summary>
        bool IsAvailable { get; }

        /// <summary>
        /// 执行一次搜索。返回的路径可能包含目录；空列表表示"没有结果"或"这条路过不通"，
        /// 编排层会对两种情况都继续尝试下一个适配器。
        /// </summary>
        List<string> Search(string keyword, int maxResults, CancellationToken cancellationToken);
    }
}
