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
| 1 | 计算器：单位换算、进制、日期运算、256 字符与 64 层上限 |
| 2 | 搜索：特殊前缀、`f ` 模式、空输入排序（置顶 → 最近 → 高频） |
| 3 | 排序稳定性与频次/最近使用写回 |
| 4 | `fakeEs/` 假 es.exe：验证子进程调用链、编码解码、超时 |
| 5 | 无 Everything 时的目录枚举回退 |
| 6 | 草稿项（`IsDraft`）不落盘、草稿转正可落盘 |

`fakeEs/` 是一个只打印固定路径的假 `es.exe`，用来验证调用链而不用真装 Everything。

## Ipc 覆盖

Everything 原生 IPC：窗口探测、安装目录识别（含 `D:\Everything` 这类非默认位置）、
查询耗时、中文路径、无匹配、连续 20 次查询稳定性、上层候选项构造与重排。

## 注意

- `Verify` 的配置用例会临时改写 `bin\Release\net8.0-windows\ALTRun_Config.json`，**测完自动还原**。
- `Ipc` 需要 Everything 进程在跑；没装时 `IsRunning` 会判 False，相关断言失败属预期。
