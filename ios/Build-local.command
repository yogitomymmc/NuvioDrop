#!/bin/bash
set -euo pipefail
fail() { printf '%s\n' "$*" >&2; exit 1; }
[[ $(uname -s) == Darwin ]] || fail "Запусти этот файл на Mac."
cd "$(dirname "$0")"
base=$(pwd -P)
[[ -f NuvioDrop.xcodeproj/project.pbxproj ]] || fail "Распакуй весь архив вместе с проектом."
if [[ -z "${DEVELOPER_DIR:-}" ]]; then
  for app in /Applications/Xcode-15.2.app /Applications/Xcode.app "$HOME/Applications/Xcode.app" "$HOME/Downloads/Xcode.app"; do
    if [[ -x "$app/Contents/Developer/usr/bin/xcodebuild" ]]; then
      export DEVELOPER_DIR="$app/Contents/Developer"
      break
    fi
  done
fi
[[ -n "${DEVELOPER_DIR:-}" ]] || fail "Установи Xcode 15.2 в /Applications и открой его один раз."
mkdir -p "$base/Builds"
run=$(mktemp -d "$base/Builds/Run.XXXXXXXX")
echo "Журнал сборки: $run/build.log"
build() {
  /usr/bin/xcodebuild -version
  if ! /usr/bin/xcodebuild -checkFirstLaunchStatus; then
    fail "Заверши первую настройку Xcode и запусти скрипт повторно."
  fi
  xcrun --sdk iphoneos --show-sdk-version
  /usr/bin/xcodebuild -project NuvioDrop.xcodeproj -target NuvioDrop \
    -configuration Release -sdk iphoneos -jobs 2 ARCHS=arm64 ONLY_ACTIVE_ARCH=NO \
    CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO \
    OBJROOT="$run/obj" SYMROOT="$run/products" CONFIGURATION_BUILD_DIR="$run/ios" build
  cd "$run"
  mkdir Payload
  app=Payload/NuvioDrop.app
  ditto ios/NuvioDrop.app "$app"
  plutil -lint "$app/Info.plist"
  xcrun lipo "$app/NuvioDrop" -verify_arch arm64
  for asset in Nearby Laptop TransferIcons; do
    [[ -s "$app/$asset.png" ]] || fail "Нет ресурса $asset.png"
  done
  zip -qr NuvioDrop-unsigned.ipa Payload
  unzip -tq NuvioDrop-unsigned.ipa
  echo "IPA собран без подписи. Для установки потребуется подпись."
}
build 2>&1 | tee "$run/build.log"
open -R "$run/NuvioDrop-unsigned.ipa"
