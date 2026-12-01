#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT="$ROOT/artifacts/nuget"

mkdir -p "$OUT"

# 核心包：运行时抽象 + build/AutoGrpc.targets + tools/generator（内置生成器）
dotnet pack "$ROOT/src/AutoGrpc.Abstractions/AutoGrpc.Abstractions.csproj" \
  -c Release -o "$OUT" -p:Version=1.0.0 --nologo

# ASP.NET Core 服务端集成包；依赖核心包 AutoGrpc 1.0.0
dotnet pack "$ROOT/src/AutoGrpc.AspNetCore/AutoGrpc.AspNetCore.csproj" \
  -c Release -o "$OUT" -p:Version=1.0.0 -p:Authors=AutoGrpc --nologo

# 强类型客户端集成包（net10.0）；依赖核心包 AutoGrpc 1.0.0
dotnet pack "$ROOT/src/AutoGrpc.Client/AutoGrpc.Client.csproj" \
  -c Release -o "$OUT" -p:Version=1.0.0 -p:Authors=AutoGrpc --nologo

echo "NuGet packages written to: $OUT"
