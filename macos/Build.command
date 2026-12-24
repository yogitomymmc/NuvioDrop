#!/bin/bash
set -euo pipefail

fail() { printf '%s\n' "$*" >&2; exit 1; }
mode="${1:-}"
case "$mode" in
    ""|--build-only|--dmg) ;;
    *) fail "Использование: bash Build.command [--build-only | --dmg]" ;;
esac
[[ $# -le 1 ]] || fail "Укажи один режим сборки."
[[ $(/usr/bin/uname -s) == Darwin ]] || fail "Этот скрипт запускается на Mac."
cd "$(dirname "$0")"
base=$(pwd -P)
version=$(/usr/bin/sw_vers -productVersion)
[[ ${version%%.*} -ge 13 ]] || fail "Нужна macOS Ventura 13 или новее."

if [[ -z "${DEVELOPER_DIR:-}" ]]; then
    for candidate in /Applications/Xcode-15.2.app /Applications/Xcode.app "$HOME/Applications/Xcode.app" "$HOME/Downloads/Xcode.app"; do
        if [[ -x "$candidate/Contents/Developer/usr/bin/xcodebuild" ]]; then
            export DEVELOPER_DIR="$candidate/Contents/Developer"
            break
        fi
    done
fi

sdk=$(/usr/bin/xcrun --sdk macosx --show-sdk-path) || fail "Открой Xcode 15.2 и дождись завершения первой настройки."
arch=$(/usr/bin/uname -m)
case "$arch" in
    x86_64) goarch=amd64 ;;
    arm64) goarch=arm64 ;;
    *) fail "Архитектура Mac не поддерживается: $arch" ;;
esac
icons="$base/Resources/TransferIcons.png"
if [[ ! -s "$icons" ]]; then icons="$base/../ios/NuvioDrop/TransferIcons.png"; fi
[[ -s "$icons" ]] || fail "Не найден TransferIcons.png. Распакуй архив целиком."
hero="$base/Resources/TransferHero.png"
[[ -s "$hero" ]] || fail "Не найден TransferHero.png. Распакуй новый архив целиком."

/bin/mkdir -p "$base/Builds"
run=$(/usr/bin/mktemp -d "$base/Builds/Run.XXXXXXXX")
log="$run/build.log"
app="$run/NuvioDrop.app"
macos="$app/Contents/MacOS"
resources="$app/Contents/Resources"
/bin/mkdir -p "$macos" "$resources"
echo "Сборка NuvioDrop для macOS $version ($arch). Журнал: $log"

helper="$base/Support/nuviodrop-receiver-$arch"
if [[ -s "$helper" ]]; then
    /bin/cp "$helper" "$macos/nuviodrop-receiver"
    /bin/cp "$base/Support/Go-LICENSE.txt" "$base/Support/Go-PATENTS.txt" "$resources/"
else
    command -v go >/dev/null || fail "В архиве для Intel уже есть модуль приёма. Для сборки только из исходников нужен Go 1.26 или новее."
    (cd "$base/receiver"; GOTOOLCHAIN=local CGO_ENABLED=0 GOOS=darwin GOARCH="$goarch" \
        go build -trimpath -o "$macos/nuviodrop-receiver" .) > "$log" 2>&1 || {
        /bin/cat "$log"
        fail "Не удалось собрать модуль приёма. Журнал: $log"
    }
    goroot=$(go env GOROOT)
    /bin/cp "$goroot/LICENSE" "$resources/Go-LICENSE.txt"
    /bin/cp "$goroot/PATENTS" "$resources/Go-PATENTS.txt"
fi
/bin/chmod +x "$macos/nuviodrop-receiver"
/bin/cp "$base/Info.plist" "$app/Contents/Info.plist"
/bin/cp "$icons" "$resources/TransferIcons.png"
/bin/cp "$hero" "$resources/TransferHero.png"

if ! /usr/bin/xcrun --sdk macosx swiftc -parse-as-library -swift-version 5 \
        -sdk "$sdk" -target "$arch-apple-macos13.0" -module-name NuvioDropMac -O \
        -o "$macos/NuvioDrop" "$base"/App/*.swift >> "$log" 2>&1; then
    /bin/cat "$log"
    fail "Не удалось собрать интерфейс. Журнал: $log"
fi

if ! (
    /usr/bin/plutil -lint "$app/Contents/Info.plist" &&
    /usr/bin/xcrun lipo "$macos/NuvioDrop" -verify_arch "$arch" &&
    /usr/bin/xcrun lipo "$macos/nuviodrop-receiver" -verify_arch "$arch" &&
    /usr/bin/codesign --force --sign - "$macos/nuviodrop-receiver" &&
    /usr/bin/codesign --force --sign - "$app" &&
    /usr/bin/codesign --verify --deep --strict "$app"
) >> "$log" 2>&1; then
    /bin/cat "$log"
    fail "Не удалось проверить и подписать приложение. Журнал: $log"
fi

echo "Приложение собрано. $app"

make_dmg() {
    local app_version image staging mountpoint
    app_version=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$app/Contents/Info.plist") || return 1
    [[ "$app_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || return 1
    image="$run/NuvioDrop-$app_version-$arch.dmg"
    staging="$run/DMG-contents"
    mountpoint="$run/DMG-verification"

    /bin/mkdir "$staging" "$mountpoint" || return 1
    /usr/bin/ditto "$app" "$staging/NuvioDrop.app" || return 1
    /bin/ln -s /Applications "$staging/Applications" || return 1
    /usr/bin/hdiutil create -volname NuvioDrop -fs HFS+ -format UDZO -srcfolder "$staging" "$image" || return 1
    /usr/bin/hdiutil verify "$image" || return 1
    /usr/bin/hdiutil attach "$image" -readonly -nobrowse -mountpoint "$mountpoint" || return 1

    local valid=0
    if [[ -L "$mountpoint/Applications" ]] &&
        [[ $(/usr/bin/readlink "$mountpoint/Applications") == /Applications ]] &&
        /usr/bin/codesign --verify --deep --strict "$mountpoint/NuvioDrop.app"; then
        valid=1
    fi
    /usr/bin/hdiutil detach "$mountpoint" || return 1
    [[ $valid -eq 1 ]] || return 1
    dmg="$image"
}

case "$mode" in
    --dmg)
        if ! make_dmg >> "$log" 2>&1; then
            /bin/cat "$log"
            fail "Не удалось создать или проверить DMG. Журнал: $log"
        fi
        echo "DMG готов: $dmg"
        /usr/bin/open -R "$dmg"
        ;;
    --build-only) ;;
    "")
        /usr/bin/open "$app"
        echo "Значок NuvioDrop появится в строке меню."
        ;;
esac
