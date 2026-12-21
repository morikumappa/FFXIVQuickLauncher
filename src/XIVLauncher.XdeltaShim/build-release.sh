#!/usr/bin/env bash
# 复查 P2-8 / 第3轮 P1-5：构建 libxivlauncher_xdelta_shim.dylib（增量更新 vcdiff 应用所需的
# Rust/C 混编 crate）。Xcode 工程引用本目录 target/release/ 下的产物，该路径不入 git——干净
# 克隆必须先产出它。注意：Xcode 的「Ensure xdelta shim dylib」phase 是**内联命令**、不会调用
# 本脚本（它自己无条件跑 cargo build）；本脚本是手工构建/排障入口。
set -euo pipefail
cd "$(dirname "$0")"

cargo build --release

DYLIB="target/release/libxivlauncher_xdelta_shim.dylib"
if [ ! -f "$DYLIB" ]; then
    echo "error: cargo build 成功但未找到 $DYLIB（检查 cargo 目标配置）" >&2
    exit 1
fi
echo "xdelta shim dylib OK: $(pwd)/$DYLIB"
