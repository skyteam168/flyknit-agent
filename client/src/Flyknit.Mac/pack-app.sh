#!/bin/bash
# 把 dotnet publish 的输出装成 FlyknitBuddy.app（在 Mac 上跑：要用系统自带的 sips / iconutil / codesign）。
# 用法：pack-app.sh <publish 目录> <输出目录> <版本号>
# 签名：
# - 设了 MAC_SIGN_IDENTITY（钥匙串里的证书名，如 "Developer ID Application: 公司名 (TEAMID)"）就用公司证书正式签名，
#   打开强化运行时（公证必须），权限按 FlyknitBuddy.entitlements；签好后再交给 notarize-mac.sh 公证。
# - 没设就是临时签名（ad-hoc）：Apple 芯片的 Mac 能运行，但从网上下载的会被 Gatekeeper 拦（docs/macos.md）。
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
  <!-- flyknit://share/编号：同事发来的分享链接点了拉起本程序（见 Mac/MacUrlHandler.cs，对应 Windows 的 ShareLinkRegistration） -->
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key><string>com.flyknit.buddy.share</string>
      <key>CFBundleURLSchemes</key><array><string>flyknit</string></array>
    </dict>
  </array>
  <!-- Mac 开通包里的「双击开通.flyknit」：双击由本程序打开（见 Mac/MacLogin.cs、MacUrlHandler.cs），存好服务器地址和安装凭证后用指纹登录 -->
  <key>CFBundleDocumentTypes</key>
  <array>
    <dict>
      <key>CFBundleTypeName</key><string>FlyknitBuddy 开通文件</string>
      <key>CFBundleTypeRole</key><string>Viewer</string>
      <key>LSHandlerRank</key><string>Owner</string>
      <key>LSItemContentTypes</key><array><string>com.flyknit.buddy.provision</string></array>
      <key>CFBundleTypeExtensions</key><array><string>flyknit</string></array>
    </dict>
  </array>
  <key>UTExportedTypeDeclarations</key>
  <array>
    <dict>
      <key>UTTypeIdentifier</key><string>com.flyknit.buddy.provision</string>
      <key>UTTypeDescription</key><string>FlyknitBuddy 开通文件</string>
      <key>UTTypeConformsTo</key><array><string>public.data</string></array>
      <key>UTTypeTagSpecification</key>
      <dict>
        <key>public.filename-extension</key><array><string>flyknit</string></array>
      </dict>
    </dict>
  </array>
  <!-- 界面从本机 127.0.0.1 上的文件服务取资料库文件、视频（见 Mac/MacLocalFiles.cs）；只放行本机 / 局域网地址，不放行外网明文 http -->
  <key>NSAppTransportSecurity</key>
  <dict>
    <key>NSAllowsLocalNetworking</key><true/>
    <!-- AI 浏览器（Mac/MacBrowserWindow.cs）要能打开内网的 http 系统，和 Windows 的 WebView2 一样；只放开网页内容，程序自己的请求照旧 -->
    <key>NSAllowsArbitraryLoadsInWebContent</key><true/>
  </dict>
  <!-- 语音输入、语音对话、录音纪要要用麦克风；没有这一项系统会在第一次打开麦克风时直接结束程序 -->
  <key>NSMicrophoneUsageDescription</key><string>FlyknitBuddy 用麦克风做语音输入、语音对话和录音纪要。Microphone is used for voice input, voice chat and meeting minutes.</string>
  <!-- 唤醒词：系统语音识别，只在本机识别（没有这一项，申请授权时系统会直接关掉程序） -->
  <key>NSSpeechRecognitionUsageDescription</key><string>FlyknitBuddy 在这台 Mac 上本机识别唤醒词（如「你好小飞」），声音不发出去。Wake words are recognized on this Mac only.</string>
  <!-- 录音纪要录会议里对方的声音（电脑正在播放的声音，macOS 14.2 起） -->
  <key>NSAudioCaptureUsageDescription</key><string>FlyknitBuddy 录电脑正在播放的声音，用来做录音纪要。System audio is recorded for meeting minutes.</string>
  <!-- 读、转换 Keynote / Pages / Numbers 文件：交给这几个 App 打开、另存（AppleScript） -->
  <key>NSAppleEventsUsageDescription</key><string>FlyknitBuddy 让 Keynote、Pages、Numbers 打开和转换你的文件。Keynote, Pages and Numbers are used to open and convert your files.</string>
  <!-- 访达右键菜单（macOS「服务」，见 Mac/MacServices.cs）：NSMessage 要和 MacServices.Messages 一致；
       文字按系统语言取 *.lproj/ServicesMenu.strings（和 Core 的 ExplorerMenu.Label 同样的三语） -->
  <key>CFBundleDevelopmentRegion</key><string>zh_CN</string>
  <key>NSServices</key>
  <array>
    <dict>
      <key>NSMenuItem</key><dict><key>default</key><string>发给 FlyknitBuddy 提问</string></dict>
      <key>NSMessage</key><string>flyknitAsk</string>
      <key>NSPortName</key><string>FlyknitBuddy</string>
      <key>NSSendFileTypes</key><array><string>public.data</string></array>
      <key>NSRequiredContext</key><dict/>
    </dict>
    <dict>
      <key>NSMenuItem</key><dict><key>default</key><string>用 FlyknitBuddy 总结</string></dict>
      <key>NSMessage</key><string>flyknitSummarize</string>
      <key>NSPortName</key><string>FlyknitBuddy</string>
      <key>NSSendFileTypes</key><array><string>public.data</string></array>
      <key>NSRequiredContext</key><dict/>
    </dict>
    <dict>
      <key>NSMenuItem</key><dict><key>default</key><string>用 FlyknitBuddy 翻译</string></dict>
      <key>NSMessage</key><string>flyknitTranslate</string>
      <key>NSPortName</key><string>FlyknitBuddy</string>
      <key>NSSendFileTypes</key><array><string>public.data</string></array>
      <key>NSRequiredContext</key><dict/>
    </dict>
    <dict>
      <key>NSMenuItem</key><dict><key>default</key><string>在这里用 FlyknitBuddy 办事</string></dict>
      <key>NSMessage</key><string>flyknitWorkspace</string>
      <key>NSPortName</key><string>FlyknitBuddy</string>
      <key>NSSendFileTypes</key><array><string>public.folder</string></array>
      <key>NSRequiredContext</key><dict/>
    </dict>
  </array>
  <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
</dict>
</plist>
PLIST

# 访达右键菜单的三语文字（键是 Info.plist 里的默认文字）
mkdir -p "$app/Contents/Resources/zh-Hans.lproj"
cat > "$app/Contents/Resources/zh-Hans.lproj/ServicesMenu.strings" <<'STRINGS'
"发给 FlyknitBuddy 提问" = "发给 FlyknitBuddy 提问";
"用 FlyknitBuddy 总结" = "用 FlyknitBuddy 总结";
"用 FlyknitBuddy 翻译" = "用 FlyknitBuddy 翻译";
"在这里用 FlyknitBuddy 办事" = "在这里用 FlyknitBuddy 办事";
STRINGS
mkdir -p "$app/Contents/Resources/vi.lproj"
cat > "$app/Contents/Resources/vi.lproj/ServicesMenu.strings" <<'STRINGS'
"发给 FlyknitBuddy 提问" = "Gửi cho FlyknitBuddy để hỏi";
"用 FlyknitBuddy 总结" = "Tóm tắt bằng FlyknitBuddy";
"用 FlyknitBuddy 翻译" = "Dịch bằng FlyknitBuddy";
"在这里用 FlyknitBuddy 办事" = "Làm việc ở đây với FlyknitBuddy";
STRINGS
mkdir -p "$app/Contents/Resources/en.lproj"
cat > "$app/Contents/Resources/en.lproj/ServicesMenu.strings" <<'STRINGS'
"发给 FlyknitBuddy 提问" = "Ask FlyknitBuddy about it";
"用 FlyknitBuddy 总结" = "Summarize with FlyknitBuddy";
"用 FlyknitBuddy 翻译" = "Translate with FlyknitBuddy";
"在这里用 FlyknitBuddy 办事" = "Work here with FlyknitBuddy";
STRINGS

if [ -n "${MAC_SIGN_IDENTITY:-}" ]; then
  here="$(cd "$(dirname "$0")" && pwd)"
  entitlements="$here/FlyknitBuddy.entitlements"
  # 由里到外签：先签 Contents/MacOS 下除主程序以外的每个文件，最后签整个 .app（同时签主程序）。
  # .NET 程序的 .dll、.json、界面文件都和主程序放在一起，系统把这个目录里的东西都当代码看，
  # 没签的会报「code object is not signed at all」；不是 Mach-O 的文件签名写在扩展属性里（ditto 打 zip 会保留）。
  # 不用 --deep 签（苹果不推荐，嵌套的东西签不对公证会退回）
  main="$app/Contents/MacOS/FlyknitBuddy"
  while IFS= read -r -d '' f; do
    [ "$f" = "$main" ] && continue
    if file -b "$f" | grep -q "Mach-O" && file -b "$f" | grep -q "executable"; then
      # 另一个可执行程序（命令行 flyknit、createdump）：也是 .NET，要同样的运行时权限
      codesign --force --timestamp --options runtime --entitlements "$entitlements" --sign "$MAC_SIGN_IDENTITY" "$f"
    elif file -b "$f" | grep -q "Mach-O"; then
      codesign --force --timestamp --options runtime --sign "$MAC_SIGN_IDENTITY" "$f"
    else
      # .dll、界面文件这些不是可执行代码：不要苹果的时间戳（几百个文件逐个连苹果服务器太慢），公证只要求可执行代码带
      codesign --force --sign "$MAC_SIGN_IDENTITY" "$f"
    fi
  done < <(find "$app/Contents/MacOS" -type f -print0)
  codesign --force --timestamp --options runtime --entitlements "$entitlements" --sign "$MAC_SIGN_IDENTITY" "$app"
  codesign --verify --deep --strict --verbose=2 "$app"
  echo "packed ${app}（正式签名：${MAC_SIGN_IDENTITY}）"
else
  codesign --force --deep --sign - "$app"
  echo "packed ${app}（临时签名）"
fi
