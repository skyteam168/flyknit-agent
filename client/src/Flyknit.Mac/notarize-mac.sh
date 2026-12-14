#!/bin/bash
# 把正式签名过的 FlyknitBuddy.app 交给苹果公证，通过后把公证结果钉在 .app 上（stapler），
# 员工从网上、聊天软件下载后双击就能打开，不会再提示「无法验证开发者」。在 Mac 上跑（要 Xcode 命令行工具）。
# 用法：notarize-mac.sh <FlyknitBuddy.app 的路径>
#
# 公证账号三选一（都没设就跳过公证，只提示一句）：
#   1. MAC_NOTARY_PROFILE=名字          先用 `xcrun notarytool store-credentials 名字` 把账号存进钥匙串（本机打包推荐）
#   2. APPLE_API_KEY_PATH=xxx.p8 + APPLE_API_KEY_ID + APPLE_API_ISSUER   App Store Connect 的 API 密钥（CI 推荐）
#   3. APPLE_ID + APPLE_APP_PASSWORD（App 专用密码）+ APPLE_TEAM_ID
set -euo pipefail
app="${1:?用法：notarize-mac.sh FlyknitBuddy.app 的路径}"

auth=()
if [ -n "${MAC_NOTARY_PROFILE:-}" ]; then
  auth=(--keychain-profile "$MAC_NOTARY_PROFILE")
elif [ -n "${APPLE_API_KEY_PATH:-}" ] && [ -n "${APPLE_API_KEY_ID:-}" ] && [ -n "${APPLE_API_ISSUER:-}" ]; then
  auth=(--key "$APPLE_API_KEY_PATH" --key-id "$APPLE_API_KEY_ID" --issuer "$APPLE_API_ISSUER")
elif [ -n "${APPLE_ID:-}" ] && [ -n "${APPLE_APP_PASSWORD:-}" ] && [ -n "${APPLE_TEAM_ID:-}" ]; then
  auth=(--apple-id "$APPLE_ID" --password "$APPLE_APP_PASSWORD" --team-id "$APPLE_TEAM_ID")
else
  echo "没有配置公证账号，跳过公证（只签了名，员工第一次打开仍要在「隐私与安全性」里点「仍要打开」）"
  exit 0
fi

# 临时签名的 .app 交上去必然被退回，先挡住
# 证书名在 -dvv（第二级详细输出）里才有；先存下来再查，免得 pipefail 下 grep 提前退出把 codesign 也算失败
sig="$(codesign -dvv "$app" 2>&1 || true)"
if ! printf '%s\n' "$sig" | grep -q "Authority=Developer ID Application"; then
  echo "这个 .app 不是 Developer ID 签名的，不能公证（打包时设 MAC_SIGN_IDENTITY）" >&2
  exit 1
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
zip="$work/FlyknitBuddy-notarize.zip"
ditto -c -k --keepParent "$app" "$zip"
echo "交给苹果公证（一般几分钟）……"
out="$work/result.json"
if ! xcrun notarytool submit "$zip" "${auth[@]}" --wait --timeout 30m --output-format json > "$out"; then
  cat "$out" || true
fi
status="$(/usr/bin/plutil -extract status raw -o - "$out" 2>/dev/null || echo "")"
id="$(/usr/bin/plutil -extract id raw -o - "$out" 2>/dev/null || echo "")"
if [ "$status" != "Accepted" ]; then
  echo "公证没通过（状态：${status:-未知}）。苹果给的原因：" >&2
  [ -n "$id" ] && xcrun notarytool log "$id" "${auth[@]}" >&2 || true
  exit 1
fi
xcrun stapler staple "$app"
xcrun stapler validate "$app"
spctl --assess --type execute --verbose=2 "$app"
echo "公证通过：$app"
