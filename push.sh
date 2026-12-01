#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT="$ROOT/artifacts/nuget"
SOURCE="https://api.nuget.org/v3/index.json"

# API Key 从环境变量或第一个参数读取；不要写进脚本文件，避免泄漏到 Git 仓库。
# 用法：
#   NUGET_API_KEY=<key> bash push.sh
#   bash push.sh <api-key>
API_KEY="${NUGET_API_KEY:-${1:-}}"

if [[ -z "$API_KEY" ]]; then
  echo "ERROR: 缺少 NuGet API Key。" >&2
  echo "用法: NUGET_API_KEY=<key> bash push.sh" >&2
  echo "  或: bash push.sh <api-key>" >&2
  exit 1
fi

if [[ ! -d "$OUT" ]]; then
  echo "ERROR: 产物目录不存在: $OUT，请先执行 bash pack.sh" >&2
  exit 1
fi

shopt -s nullglob
packages=("$OUT"/*.nupkg "$OUT"/*.snupkg)
if [[ ${#packages[@]} -eq 0 ]]; then
  echo "ERROR: $OUT 下没有找到包，请先执行 bash pack.sh" >&2
  exit 1
fi

echo "推送目标: $SOURCE"
for pkg in "${packages[@]}"; do
  echo "==> 推送 $(basename "$pkg")"
  dotnet nuget push "$pkg" \
    --api-key "$API_KEY" \
    --source "$SOURCE" \
    --skip-duplicate
done

echo "全部推送完成。"
