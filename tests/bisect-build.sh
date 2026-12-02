#!/usr/bin/env bash
# git bisect run 的构建探针：编译通过返回 0，编译失败返回 1，环境/构建设施问题返回 125（跳过）。
#
# 用法：
#   git bisect start
#   git bisect bad  <坏提交>
#   git bisect good <好提交>
#   git bisect run tests/bisect-build.sh
#
# 退出码语义（bisect 只认这三档）：
#   0   编译通过
#   1   编译错误（CS / MC）—— 这才是"代码坏了"
#   125 跳过：没装 SDK / 找不到工程 / 还原失败 / MSB·NU 等构建设施错误
#
# 为什么要把 MSB 错误单独拎出来跳过：
#   第一版探针把所有 "error XXX" 都判成 bad，结果 bisect 指着 300d412 说"就是它"，
#   而那个提交在干净环境里是 0 错误——真实原因是 bin 下文件被占用/杀软扫描，
#   MSBuild 复制失败（MSB3021）。把环境噪声判成 bad，bisect 的结论就是错的，
#   而且错得很像真的：它会给出一串编译错误，看起来完全像代码问题。
#   所以只认 CS（C# 编译器）与 MC（XAML 编译器），其余一律跳过。
#
# 只做 Release 编译、不跑测试：定位"哪一步开始编不过"用构建探针最合适；
# 要定位"哪一步行为变了"，把最后一行的脚本换成 tests/Verify 或 tests/Ipc。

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

compile_err=$(printf '%s\n' "$out" | grep -E "error (CS|MC)[0-9]+")
if [ -n "$compile_err" ]; then
    printf '%s\n' "$compile_err" | sed 's/ \[.*//' | sort -u | head -8
    exit 1
fi

if [ $status -ne 0 ]; then
    echo "skip: 非编译错误的构建失败（状态码 $status），多半是文件占用 / 还原 / 环境问题"
    printf '%s\n' "$out" | grep -E "error [A-Z]+[0-9]+" | sed 's/ \[.*//' | sort -u | head -5
    exit 125
fi

exit 0
