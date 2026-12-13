#!/bin/bash
# 打 Mac 版的发版包（在 Mac 上跑，要装 .NET 8 SDK 和 Node）：Apple 芯片、Intel 各出一个 zip，
# 在管理后台「员工端版本」里分别上传（系统选 Mac（Apple 芯片）/ Mac（Intel））。
# 用法：client/src/Flyknit.Mac/publish-mac.sh 0.3.0 [输出目录，默认 client/dist-mac]
# 版本号同时编进程序（员工端报给服务端的版本）和 Info.plist（后台上传时核对），两边必须一样。
set -euo pipefail
version="${1:?用法：publish-mac.sh 版本号，例如 0.3.0}"
version="${version#v}"
here="$(cd "$(dirname "$0")" && pwd)"
client="$(cd "$here/../.." && pwd)"
out="${2:-$client/dist-mac}"
mkdir -p "$out"

(cd "$client/web" && npm ci && npm run build)

for rid in osx-arm64 osx-x64; do
  case "$rid" in osx-arm64) platform=macos-arm64 ;; osx-x64) platform=macos-x64 ;; esac
  work="$(mktemp -d)"
  dotnet publish "$here" -c Release -r "$rid" --self-contained true -p:Version="$version" -o "$work/publish"
  # 命令行 flyknit 一起装进 .app（菜单栏「安装 flyknit 命令」链到 /usr/local/bin）
  dotnet publish "$client/src/Flyknit.Cli" -c Release -r "$rid" --self-contained true -p:Version="$version" -o "$work/publish"
  "$here/pack-app.sh" "$work/publish" "$work/app" "$version"
  zip="$out/FlyknitBuddy-$version-$platform.zip"
  rm -f "$zip"
  (cd "$work/app" && ditto -c -k --keepParent FlyknitBuddy.app "$zip")
  rm -rf "$work"
  echo "打好了：$zip"
done
