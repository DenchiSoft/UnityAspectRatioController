#!/usr/bin/env bash
#
# build_macos_plugin.sh
#
# Builds the Universal (arm64 + x86_64) macOS AppKit plugin bundle into Plugins/macOS/.
# Requires Xcode command line tools (clang++, lipo, plutil); no Xcode project or signing identity required.
#
# Usage: ./build_macos_plugin.sh [--verify]
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Configuration

BUNDLE_NAME="AspectRatioControllerMac"
SOURCE_FILE="${SCRIPT_DIR}/${BUNDLE_NAME}.mm"
PLUGINS_DIR="$(cd "${SCRIPT_DIR}/../../Plugins/macOS" && pwd)"
OUTPUT_BUNDLE="${PLUGINS_DIR}/${BUNDLE_NAME}.bundle"
OUTPUT_BINARY="${OUTPUT_BUNDLE}/Contents/MacOS/${BUNDLE_NAME}"
OUTPUT_PLIST="${OUTPUT_BUNDLE}/Contents/Info.plist"

ARCHS=("arm64" "x86_64")
MIN_MACOS_VERSION="11.0"

BUILD_DIR="$(mktemp -d "${TMPDIR:-/tmp}/arc-macos-build.XXXXXX")"
trap 'rm -rf "${BUILD_DIR}"' EXIT

# Toolchain

if ! xcrun --find clang++ >/dev/null 2>&1; then
    echo "error: clang++ not found. Install the Xcode command line tools (xcode-select --install)." >&2
    exit 1
fi

SDK_PATH="$(xcrun --sdk macosx --show-sdk-path)"
CLANGXX=(xcrun --sdk macosx clang++)

echo "== AspectRatioController macOS plugin build =="
echo "source : ${SOURCE_FILE}"
echo "output : ${OUTPUT_BUNDLE}"
echo "sdk    : ${SDK_PATH} ($(xcrun --sdk macosx --show-sdk-version))"
echo "archs  : ${ARCHS[*]} (min macOS ${MIN_MACOS_VERSION})"
echo

if [[ ! -f "${SOURCE_FILE}" ]]; then
    echo "error: source file not found: ${SOURCE_FILE}" >&2
    exit 1
fi

# Compile one thin bundle binary per architecture

# Only the five ARC_Mac_* symbols are exported (-fvisibility=hidden); Mach-O MH_BUNDLE for CFBundleLoad().
COMMON_FLAGS=(
    -std=c++17
    -O2
    -fobjc-arc
    -fvisibility=hidden
    -fno-exceptions
    -fno-rtti
    -Wall
    -Wextra
    -Wno-unused-parameter
    -mmacosx-version-min="${MIN_MACOS_VERSION}"
    -isysroot "${SDK_PATH}"
    -c
)

LINK_FLAGS=(
    -bundle
    -fobjc-arc
    -mmacosx-version-min="${MIN_MACOS_VERSION}"
    -isysroot "${SDK_PATH}"
    -framework Cocoa
    -framework Foundation
)

for arch in "${ARCHS[@]}"; do
    echo "-- compiling ${arch}"
    obj="${BUILD_DIR}/${BUNDLE_NAME}-${arch}.o"
    "${CLANGXX[@]}" "${COMMON_FLAGS[@]}" -arch "${arch}" "${SOURCE_FILE}" -o "${obj}"
    "${CLANGXX[@]}" "${LINK_FLAGS[@]}" -arch "${arch}" "${obj}" -o "${BUILD_DIR}/${BUNDLE_NAME}-${arch}"
done

# Assemble the Universal bundle

echo "-- lipo: creating universal binary"
UNIVERSAL_BINARY="${BUILD_DIR}/${BUNDLE_NAME}"
lipo -create \
    "${BUILD_DIR}/${BUNDLE_NAME}-arm64" \
    "${BUILD_DIR}/${BUNDLE_NAME}-x86_64" \
    -output "${UNIVERSAL_BINARY}"

rm -rf "${OUTPUT_BUNDLE}"
mkdir -p "${OUTPUT_BUNDLE}/Contents/MacOS"
cp "${UNIVERSAL_BINARY}" "${OUTPUT_BINARY}"
chmod 755 "${OUTPUT_BINARY}"

# CFBundleExecutable must match the binary name for Unity PluginImporter.
cat > "${OUTPUT_PLIST}" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleDevelopmentRegion</key>
	<string>en</string>
	<key>CFBundleExecutable</key>
	<string>${BUNDLE_NAME}</string>
	<key>CFBundleIdentifier</key>
	<string>com.aspectratiocontroller.macos</string>
	<key>CFBundleInfoDictionaryVersion</key>
	<string>6.0</string>
	<key>CFBundleName</key>
	<string>${BUNDLE_NAME}</string>
	<key>CFBundlePackageType</key>
	<string>BNDL</string>
	<key>CFBundleShortVersionString</key>
	<string>1.0</string>
	<key>CFBundleSignature</key>
	<string>????</string>
	<key>CFBundleVersion</key>
	<string>1</string>
	<key>LSMinimumSystemVersion</key>
	<string>${MIN_MACOS_VERSION}</string>
	<key>NSHighResolutionCapable</key>
	<true/>
	<key>NSPrincipalClass</key>
	<string>NSApplication</string>
</dict>
</plist>
PLIST

if command -v plutil >/dev/null 2>&1; then
    plutil -lint "${OUTPUT_PLIST}" >/dev/null
fi

# Linker ad-hoc signs arm64 slices (mandatory on Apple Silicon) and lipo preserves signatures.
# Unity also re-signs nested plugins on player build, so no signing identity is required here.

# Verify

echo
echo "-- verifying"

ACTUAL_ARCHS="$(lipo -archs "${OUTPUT_BINARY}")"
echo "lipo -archs : ${ACTUAL_ARCHS}"
if [[ "${ACTUAL_ARCHS}" != "x86_64 arm64" && "${ACTUAL_ARCHS}" != "arm64 x86_64" ]]; then
    echo "error: expected a Universal binary (x86_64 + arm64), got: ${ACTUAL_ARCHS}" >&2
    exit 1
fi

echo "-- exported symbols (nm -gU)"
EXPORTED_SYMBOLS="$(nm -gU "${OUTPUT_BINARY}" | awk '{print $NF}' | grep -E '^_ARC_Mac_' | sort)"
echo "${EXPORTED_SYMBOLS}"
for symbol in _ARC_Mac_Configure _ARC_Mac_SetUnityPixelSize _ARC_Mac_SetUnityFullScreen _ARC_Mac_GetWindowMetrics _ARC_Mac_Shutdown; do
    if ! grep -qx "${symbol}" <<<"${EXPORTED_SYMBOLS}"; then
        echo "error: missing exported symbol ${symbol}" >&2
        exit 1
    fi
done
EXTRA_SYMBOLS="$(nm -gU "${OUTPUT_BINARY}" | awk '{print $NF}' | grep -v '^_ARC_Mac_' | grep -v '^_' || true)"
if [[ -n "${EXTRA_SYMBOLS}" ]]; then
    echo "note: additional exported symbols:"
    echo "${EXTRA_SYMBOLS}"
fi

echo "-- minimum macOS version per slice"
for arch in "${ARCHS[@]}"; do
    minos="$(xcrun vtool -arch "${arch}" -show-build "${OUTPUT_BINARY}" 2>/dev/null | awk '/minos/ {print $2; exit}')"
    echo "  ${arch}: minos=${minos:-unknown}"
done

echo
echo "OK: ${OUTPUT_BUNDLE}"
ls -la "${OUTPUT_BUNDLE}/Contents" "${OUTPUT_BUNDLE}/Contents/MacOS"
