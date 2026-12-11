#!/bin/bash
# 把 dotnet publish 的输出装成 FlyknitBuddy.app（在 Mac 上跑：要用系统自带的 sips / iconutil / codesign）。
# 用法：pack-app.sh <publish 目录> <输出目录> <版本号>
# 现在是临时签名（ad-hoc）：Apple 芯片的 Mac 能运行，但从网上下载的会被 Gatekeeper 拦，
# 正式发给员工要用公司的 Developer ID 签名 + 公证（docs/macos.md）。
set -euo pipefail
src="$1"; out="$2"; version="${3:-0.1.0}"
app="$out/FlyknitBuddy.app"
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$src"/. "$app/Contents/MacOS/"

# 图标：PNG → 各尺寸 → .icns
iconset="$(mktemp -d)/FlyknitBuddy.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z $size $size "$src/Assets/flyknitbuddy.png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z $((size * 2)) $((size * 2)) "$src/Assets/flyknitbuddy.png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/FlyknitBuddy.icns"

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>FlyknitBuddy</string>
  <key>CFBundleDisplayName</key><string>FlyknitBuddy</string>
  <key>CFBundleIdentifier</key><string>com.flyknit.buddy</string>
  <key>CFBundleExecutable</key><string>FlyknitBuddy</string>
  <key>CFBundleIconFile</key><string>FlyknitBuddy</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>${version}</string>
  <key>CFBundleVersion</key><string>${version}</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <!-- 界面从本机 127.0.0.1 上的文件服务取资料库文件、视频（见 Mac/MacLocalFiles.cs）；只放行本机 / 局域网地址，不放行外网明文 http -->
  <key>NSAppTransportSecurity</key>
  <dict>
    <key>NSAllowsLocalNetworking</key><true/>
  </dict>
  <!-- 语音输入、语音对话、录音纪要要用麦克风；没有这一项系统会在第一次打开麦克风时直接结束程序 -->
  <key>NSMicrophoneUsageDescription</key><string>FlyknitBuddy 用麦克风做语音输入、语音对话和录音纪要。Microphone is used for voice input, voice chat and meeting minutes.</string>
  <!-- 录音纪要录会议里对方的声音（电脑正在播放的声音，macOS 14.2 起） -->
  <key>NSAudioCaptureUsageDescription</key><string>FlyknitBuddy 录电脑正在播放的声音，用来做录音纪要。System audio is recorded for meeting minutes.</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
</dict>
</plist>
PLIST

codesign --force --deep --sign - "$app"
echo "packed $app"
