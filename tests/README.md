# ALTRun 验证工程

这两个工程不是产品的一部分，只用于改动后快速回归。都不进主工程引用，主工程编译不受影响。

## 用法

```bash
# 1) 先编译主工程（两个工程都引用 bin\Release 下的 ALTRun.dll）
cd ..\ALTRun-v2
dotnet build ALTRun.csproj -c Release

# 2) 逻辑回归（计算器 / 排序 / 草稿过滤 / 配置读写，约 30 项断言）
cd ..\tests\Verify
dotnet run -c Release

# 3) Everything IPC 联调（需 Everything 正在运行）
cd ..\tests\Ipc
dotnet run -c Release
```

两者都以退出码表示结果（0 = 全过），可直接串进脚本。

## Verify 覆盖

| 段落 | 内容 |
|---|---|
| 1 | 计算器：单位换算、进制、日期运算 |
| 2 | 256 字符与嵌套深度上限 |
| 3 | 普通搜索、`=` 强制计算、日期串不误判 |
| 4 | 空输入排序：置顶 → 最近 → 高频 |
| 5 | `f ` 前缀解析 |
| 6 | 计算器边界：非法字面量、进制上界、溢出、嵌套边界实测 |
| 7 | 排序稳定性：同分保持插入顺序、置顶组整体压过高频项 |
| 8 | 草稿项（`IsDraft`）不落盘、草稿转正可落盘 |
| 9 | 写盘失败降级：文件被占用时不抛异常、内容不改写、脏标记保留可重试 |
| 10 | 性能阈值：搜索 220 条 < 20ms、计算器 < 5ms、空输入页 < 20ms |

`fakeEs/` 是一个只打印固定路径的假 `es.exe`，用来验证调用链而不用真装 Everything。

## Ipc 覆盖

Everything 原生 IPC：窗口探测、安装目录识别（含 `D:\Everything` 这类非默认位置）、
查询耗时、中文路径、无匹配、连续 20 次查询稳定性、上层候选项构造与重排。

补充段落：

| 段落 | 内容 |
|---|---|
| 8 | `Pinned` / `LastUsedAt` 是否进入 JSON |
| 9 | 畸形报文：null / 空 / 头部截断 / 项截断 / numitems 谎报 / 偏移越界 / 随机字节，解析必须不崩 |
| 10 | `f ` 端到端耗时（平均 < 300ms） |
| 11 | 启动预热耗时（读最近一次真实启动日志，< 1500ms） |

阈值都留了 3~5 倍余量，只拦"数量级退步"，机器忙的时候不会误报。

## 定位「哪一步开始编不过」：git bisect

`bisect-build.sh` 是给 `git bisect run` 用的构建探针：能编译返回 0，编不过返回 1，
环境缺失（没装 SDK / 找不到工程 / 还原失败）返回 **125 跳过**——不把环境噪声判成 bad，
否则 bisect 会指着一个无辜的提交说"就是它"。

```bash
git bisect start
git bisect bad  <怀疑是坏的提交>
git bisect good <确认是好的提交>
git bisect run tests/bisect-build.sh
```

要定位的是"行为变了"而不是"编不过"时，把最后一行换成 `tests/Verify` 或 `tests/Ipc` 的可执行文件，
两者同样以退出码表示结果。

## 注意

- `Verify` 的配置用例会临时改写 `bin\Release\net8.0-windows\ALTRun_Config.json`，**测完自动还原**。
- `Ipc` 需要 Everything 进程在跑；没装时 `IsRunning` 会判 False，相关断言失败属预期。
