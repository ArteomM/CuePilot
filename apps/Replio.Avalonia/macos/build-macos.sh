#!/bin/bash
# Builds Replio.app for macOS and packs it into a zip. Runs on a Mac (or a macOS CI runner) with
# the .NET 8 SDK, Xcode command line tools (swiftc) and cmake.
#
#   apps/Replio.Avalonia/macos/build-macos.sh [arm64|x64]     (default: arm64, Apple Silicon)
#
# Result: dist/macos/Replio-<version>-mac-<arch>.zip with a signed (not notarized) Replio.app: Replio's own
# certificate when MAC_SIGN_IDENTITY is set (CI, see ci-signing.sh), otherwise an ad-hoc signature.
set -euo pipefail

ARCH="${1:-arm64}"
case "$ARCH" in
  arm64) RID=osx-arm64; SWIFT_TARGET=arm64-apple-macos13.0; CMAKE_ARCH=arm64 ;;
  x64)   RID=osx-x64;   SWIFT_TARGET=x86_64-apple-macos13.0; CMAKE_ARCH=x86_64 ;;
  *) echo "unknown arch: $ARCH (arm64 or x64)"; exit 64 ;;
esac

ROOT="$(cd "$(dirname "$0")/../../.." && pwd)"
APP_PROJECT="$ROOT/apps/Replio.Avalonia"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$APP_PROJECT/Replio.Avalonia.csproj" | head -1)"
WORK="$ROOT/dist/macos/work-$ARCH"
APP="$ROOT/dist/macos/Replio.app"
WHISPER_TAG="${WHISPER_TAG:-v1.7.4}"

rm -rf "$WORK" "$APP"
mkdir -p "$WORK/stage"
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

echo "[build] Replio $VERSION for $RID"
dotnet publish "$APP_PROJECT/Replio.Avalonia.csproj" -c Release -r "$RID" --self-contained true -o "$WORK/stage" -v q --nologo
dotnet publish "$ROOT/apps/DesktopCapture/DesktopCapture.csproj" -c Release -r "$RID" --self-contained true -p:ReplioMac=true -o "$WORK/stage" -v q --nologo
# The command for AI agents (CLI + MCP server). Named replio-cli: the Mac disk ignores letter case, so «replio»
# and «replio.dll» would overwrite the app's own «Replio» and «Replio.dll». Shares the runtime files with the app.
dotnet publish "$ROOT/apps/ReplioCli/ReplioCli.csproj" -c Release -r "$RID" --self-contained true -p:AssemblyName=replio-cli -o "$WORK/stage" -v q --nologo
test -f "$WORK/stage/replio-cli" || { echo "[build] replio-cli is missing"; exit 1; }

echo "[build] audio helper"
swiftc -O -swift-version 5 -target "$SWIFT_TARGET" "$APP_PROJECT/macos/AudioHelper/main.swift" -o "$WORK/stage/replio-audio"

echo "[build] whisper.cpp $WHISPER_TAG"
if [ ! -d "$WORK/../whisper.cpp-$WHISPER_TAG" ]; then
  git clone --depth 1 --branch "$WHISPER_TAG" https://github.com/ggml-org/whisper.cpp.git "$WORK/../whisper.cpp-$WHISPER_TAG"
fi
# Static libraries: whisper-cli and whisper-server then need no dylibs inside the bundle. Metal is embedded.
# GGML_NATIVE=OFF: no -march=native, so the Intel build can be cross-compiled on Apple Silicon and runs on any Mac.
cmake -S "$WORK/../whisper.cpp-$WHISPER_TAG" -B "$WORK/whisper-build" -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_OSX_ARCHITECTURES="$CMAKE_ARCH" -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0 \
  -DBUILD_SHARED_LIBS=OFF -DGGML_NATIVE=OFF -DGGML_METAL_EMBED_LIBRARY=ON -DWHISPER_BUILD_TESTS=OFF -DWHISPER_BUILD_SERVER=ON -DWHISPER_SDL2=OFF
cmake --build "$WORK/whisper-build" --config Release -j --target whisper-cli whisper-server
cp "$WORK/whisper-build/bin/whisper-cli" "$WORK/whisper-build/bin/whisper-server" "$WORK/stage/"

echo "[build] Replio.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$WORK/stage/." "$APP/Contents/MacOS/"
sed "s/__VERSION__/$VERSION/g" "$APP_PROJECT/macos/Info.plist" > "$APP/Contents/Info.plist"

ICONSET="$WORK/Replio.iconset"
mkdir -p "$ICONSET"
for size in 16 32 128 256; do
  sips -z $size $size "$ROOT/apps/ReplioDesktop/replio-icon.png" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  if [ $double -le 256 ]; then
    sips -z $double $double "$ROOT/apps/ReplioDesktop/replio-icon.png" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
  fi
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/Replio.icns"

chmod +x "$APP/Contents/MacOS/Replio" "$APP/Contents/MacOS/DesktopCapture" "$APP/Contents/MacOS/replio-audio" \
  "$APP/Contents/MacOS/replio-cli" "$APP/Contents/MacOS/whisper-cli" "$APP/Contents/MacOS/whisper-server"

# Signature (Apple Silicon refuses to run unsigned code). macOS remembers the microphone and screen permissions
# together with the signature's requirement. An ad-hoc one is new in every build, so after an update System Settings
# showed Replio allowed while macOS refused it. CI therefore signs with Replio's own certificate (ci-signing.sh,
# MAC_SIGN_IDENTITY = its SHA-1): the requirement stays «identifier app.replio.desktop + this certificate» from
# version to version. A local build without it is signed ad hoc. Either way not notarized, so the first launch needs
# System Settings → Privacy & Security → «Open Anyway» (see README-tester.md).
SIGN_IDENTITY="${MAC_SIGN_IDENTITY:--}"
if [ "$SIGN_IDENTITY" = "-" ]; then
  codesign --force --deep --sign - "$APP"
else
  codesign --force --deep --timestamp=none --sign "$SIGN_IDENTITY" "$APP"
fi
codesign --verify --deep --strict "$APP"
REQUIREMENT="$(codesign -d -r- "$APP" 2>&1 | sed -n 's/.*designated => //p')"
echo "[build] signature requirement: $REQUIREMENT"
if [ -n "${GITHUB_ACTIONS:-}" ]; then
  echo "::notice title=Signature ($ARCH)::$REQUIREMENT"
fi

ZIP="$ROOT/dist/macos/Replio-$VERSION-mac-$ARCH.zip"
rm -f "$ZIP"
ditto -c -k --keepParent "$APP" "$ZIP"

# Installer: a disk image with Replio.app and a shortcut to «Программы» to drag it onto.
DMG="$ROOT/dist/macos/Replio-$VERSION-mac-$ARCH.dmg"
DMG_ROOT="$WORK/dmg"
rm -rf "$DMG_ROOT" "$DMG"
mkdir -p "$DMG_ROOT"
cp -R "$APP" "$DMG_ROOT/"
ln -s /Applications "$DMG_ROOT/Applications"
# hdiutil sometimes fails with "Resource busy" while the system still scans the fresh files; retry a few times.
for attempt in 1 2 3 4 5; do
  if hdiutil create -volname "Replio $VERSION" -srcfolder "$DMG_ROOT" -fs HFS+ -format UDZO -ov "$DMG" >/dev/null; then
    break
  fi
  if [ "$attempt" -eq 5 ]; then
    echo "[build] hdiutil create failed 5 times" >&2
    exit 1
  fi
  echo "[build] hdiutil create failed (attempt $attempt), retrying in $((attempt * 10)) s"
  sleep $((attempt * 10))
done
echo "[build] done: $ZIP, $DMG"
