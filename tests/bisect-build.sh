#!/usr/bin/env bash
# git bisect run 的构建探针：编译通过返回 0，编译失败返回 1，环境缺失返回 125（跳过）。
#
# 用法：
#   git bisect start
#   git bisect bad  <坏提交>
#   git bisect good <好提交>
#   git bisect run tests/bisect-build.sh
#
# 设计要点：
#   · 只做 Release 编译，不跑测试 —— 定位"哪一步开始编不过"用构建探针最合适；
#     要定位"哪一步行为变了"再换成 tests/Verify 或 tests/Ipc。
#   · 125 是 bisect 的跳过码：没装 SDK / 找不到工程时不该被判成 bad，
#     否则会把"环境问题"记成"代码问题"，bisect 给出的结论就是错的。
#   · 构建输出里带 NuGet 警告时仍算通过，只认 compiler error。

set -u

cd "$(dirname "$0")/../ALTRun-v2" 2>/dev/null || {
    echo "skip: 找不到 ALTRun-v2 目录"
    exit 125
}

DOTNET="${DOTNET:-/c/Program Files/dotnet/dotnet}"
if [ ! -x "$DOTNET" ]; then
    if command -v dotnet >/dev/null 2>&1; then
        DOTNET=dotnet
    else
        echo "skip: 未找到 dotnet SDK"
        exit 125
    fi
fi

out=$("$DOTNET" build ALTRun.csproj -c Release -v q --nologo -p:NuGetAudit=false 2>&1)
status=$?

# 编译错误一律判 bad；其他非零（如还原失败、SDK 版本不匹配）交给 bisect 跳过，
# 避免把环境噪声算进"第一个坏提交"。
if printf '%s\n' "$out" | grep -qE "error [A-Z]+[0-9]+"; then
    printf '%s\n' "$out" | grep -E "error [A-Z]+[0-9]+" | sed 's/ \[.*//' | sort -u | head -8
    exit 1
fi

if [ $status -ne 0 ]; then
    echo "skip: 构建以非编译错误退出（状态码 $status）"
    printf '%s\n' "$out" | tail -5
    exit 125
fi

exit 0
