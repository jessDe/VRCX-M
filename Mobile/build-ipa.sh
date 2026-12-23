#!/usr/bin/env bash
# Build the physical iPhone app for signing by a sideloading tool.
set -euo pipefail
cd "$(dirname "$0")"

if [[ "$(uname -s)" != Darwin ]]; then
    echo "A Mac with Xcode is required to create the native iPhone bundle." >&2
    exit 1
fi

xcodebuild -version
xcrun --sdk iphoneos --show-sdk-version
dotnet --version
if [[ "${VRCX_UI_BUILT:-0}" != 1 ]]; then
    (cd .. && npm run build:mobile)
fi
test -s wwwroot/mobile.html || { echo "Missing mobile UI build." >&2; exit 1; }
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
ipa="$work/VRCX-Mobile.ipa"

dotnet publish VRCX.Mobile.csproj -f net10.0-ios -c Release -r ios-arm64 \
    -p:TargetFrameworks=net10.0-ios \
    -p:EnableCodeSigning=false -p:CodesignRequireProvisioningProfile=false \
    -p:BuildIpa=true -p:IpaPackagePath="$ipa"

# Some SDK configurations print "Created the package" even without a native bundle.
test -s "$ipa" || { echo "No IPA produced." >&2; exit 1; }
ditto -x -k "$ipa" "$work/unpacked"
apps=("$work"/unpacked/Payload/*.app)
[[ ${#apps[@]} == 1 && -d "${apps[0]}" ]] || { echo "Expected one app in Payload." >&2; exit 1; }
app="${apps[0]}"
test -s "$app/wwwroot/mobile.html" || { echo "Missing shared UI in iPhone bundle." >&2; exit 1; }
# The app: scheme in WKWebView has an opaque origin. Do not ship a module
# entry or require a cross-origin load from the local MAUI scheme handler.
grep -Fq "script-src 'self' app://0.0.0.1;" "$app/wwwroot/mobile.html"
# The iOS startup command must work with string evaluation disabled.
if grep -Fq "'unsafe-eval'" "$app/wwwroot/mobile.html"; then
    echo "The mobile page must not enable unsafe-eval." >&2
    exit 1
fi
grep -Fq '<script defer src="/assets/' "$app/wwwroot/mobile.html"
if grep -Eq 'type="module"|modulepreload|crossorigin' "$app/wwwroot/mobile.html"; then
    echo "Unexpected cross-origin mobile bundle request." >&2
    exit 1
fi
test -s "$app/vrcx.png" || { echo "Missing sign-in logo in iPhone bundle." >&2; exit 1; }
plist="$app/Info.plist"
[[ "$(plutil -extract CFBundleIdentifier raw "$plist")" == app.vrcx.mobile ]]
[[ "$(plutil -extract CFBundleSupportedPlatforms.0 raw "$plist")" == iPhoneOS ]]
for key in CFBundleShortVersionString CFBundleVersion; do
    echo "$key $(plutil -extract "$key" raw "$plist")"
done
for key in NSCameraUsageDescription NSLocalNetworkUsageDescription; do
    [[ -n "$(plutil -extract "$key" raw "$plist")" ]] || { echo "Missing pairing permission $key" >&2; exit 1; }
done
binary="$app/$(plutil -extract CFBundleExecutable raw "$plist")"
test -x "$binary"
xcrun lipo "$binary" -verify_arch arm64
xcrun vtool -show-build "$binary" | grep -Ei 'platform[[:space:]]+IOS[[:space:]]*$'

mkdir -p bin/sideload
cp "$ipa" bin/sideload/VRCX-Mobile.ipa
cd bin/sideload
shasum -a 256 VRCX-Mobile.ipa | tee VRCX-Mobile.ipa.sha256
echo "Verified unsigned iPhone archive at $PWD/VRCX-Mobile.ipa"
