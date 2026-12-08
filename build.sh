#!/usr/bin/env bash
set -uo pipefail

# G-Helper Linux — Build Script
# Compiles the project as a native AOT binary and copies output to dist/

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC_DIR="$SCRIPT_DIR/src"
DIST_DIR="$SCRIPT_DIR/dist"
PUBLISH_DIR="$SRC_DIR/bin/Release/net10.0/linux-x64/publish"

USE_AOT=1
USE_NATIVE=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --no-aot|--fast|-f)
            USE_AOT=0
            ;;
        --native)
            USE_NATIVE=1
            ;;
        -h|--help)
            cat <<EOF
Usage: $0 [--no-aot|--fast|-f] [--native]

Modes:
  (default)            Full Native AOT build (x86-64-v3, ISO-portable).
                       Single uncompressed binary in dist/ghelper.
  --no-aot, --fast,-f  Fast iteration build. Skips AOT/trimming. dist/
                       becomes a folder (~80MB) containing ghelper + DLLs.
                       Incremental rebuilds (~5-10s after first run).

Other flags:
  --native             Target host CPU (-march=native / IlcInstructionSet=native)
                       instead of portable x86-64-v3.
  -h|--help           Show this message.
EOF
            exit 0
            ;;
        *)
            echo "Unknown flag: $1" >&2
            echo "Run '$0 --help' for usage." >&2
            exit 2
            ;;
    esac
    shift
done

if (( USE_NATIVE )); then
    TARGET_ARCH="native"
else
    TARGET_ARCH="x86-64-v3"
fi

echo "=== G-Helper Linux Build ==="
if (( USE_AOT )); then
    echo "    Mode: Native AOT (arch: $TARGET_ARCH)"
else
    echo "    Mode: Fast (no AOT, no trim)"
fi
echo ""

# Check .NET SDK (check PATH and ~/.dotnet)
if ! command -v dotnet &>/dev/null && [[ -x "$HOME/.dotnet/dotnet" ]]; then
    export PATH="$HOME/.dotnet:$PATH"
fi

if ! command -v dotnet &>/dev/null; then
    echo "ERROR: .NET SDK not found."
    echo "Install it with:"
    echo "  Ubuntu/Debian:  sudo apt install dotnet-sdk-10.0"
    echo "  Fedora:         sudo dnf install dotnet-sdk-10.0"
    echo "  Arch:           sudo pacman -S dotnet-sdk"
    exit 1
fi

SDK_VERSION=$(dotnet --version 2>/dev/null || echo "unknown")
echo "Using .NET SDK: $SDK_VERSION"

# Check for clang (required for AOT)
if ! command -v clang &>/dev/null; then
    echo ""
    echo "WARNING: clang not found. Native AOT requires clang."
    echo "Install it with:"
    echo "  Ubuntu/Debian:  sudo apt install clang zlib1g-dev"
    echo "  Fedora:         sudo dnf install clang zlib-devel"
    echo "  Arch:           sudo pacman -S clang"
    echo ""
    read -rp "Try building anyway? [y/N] " ans
    [[ "$ans" =~ ^[Yy] ]] || exit 1
fi

# Build ghelper-audio (PipeWire audio helper for noise suppression + DSP chain).
# Compiled as a tiny native helper, embedded into the AOT binary, extracted
# at runtime by NativeLibExtractor. Vendored rnnoise (BSD-3) is GPL-3 compatible.
AUDIO_HELPER_DIR="$SCRIPT_DIR/audio-helper"
AUDIO_HELPER_BIN=""

if ! command -v pkg-config &>/dev/null || \
   ! pkg-config --exists libpipewire-0.3 2>/dev/null || \
   ! command -v cc &>/dev/null; then
    echo ""
    echo "ERROR: Cannot build ghelper-audio — libpipewire-0.3 dev headers not found."
    echo "  Install with:"
    echo "    Ubuntu/Debian: sudo apt install libpipewire-0.3-dev pkg-config"
    echo "    Fedora:        sudo dnf install pipewire-devel pkg-config"
    echo "    Arch:          sudo pacman -S libpipewire pkg-config"
    exit 1
fi

echo ""
echo "Building ghelper-audio (PipeWire helper)..."
(
    cd "$AUDIO_HELPER_DIR"
    make clean >/dev/null 2>&1
    make -j"$(nproc 2>/dev/null || echo 2)" -l"$(nproc 2>/dev/null || echo 2)"
)
if [[ -f "$AUDIO_HELPER_DIR/ghelper-audio" ]]; then
    AUDIO_HELPER_BIN="$AUDIO_HELPER_DIR/ghelper-audio"
    echo "  ghelper-audio built: $(du -sh "$AUDIO_HELPER_BIN" | cut -f1)"
else
    echo ""
    echo "ERROR: ghelper-audio build failed — see make output above."
    exit 1
fi



# Build gpu-helper (root-only privileged GPU operations multiplexer, vendored)
GPU_HELPER_DIR="$SCRIPT_DIR/vendor/gpu-helper"
GPU_HELPER_BIN=""

if command -v cc &>/dev/null; then
    echo ""
    echo "Building gpu-helper..."
    (
        cd "$GPU_HELPER_DIR"
        HELPER_SRCS="process_ops.c nvidia_ops.c pci_ops.c \
                     wmi_ops.c ec_ops.c msr_ops.c lenovo_ops.c"
        MOLD_FLAG=""
        if command -v mold &>/dev/null; then
            MOLD_FLAG="-fuse-ld=mold"
        fi
        cc -march="$TARGET_ARCH" -O2 -pipe -fno-plt -fexceptions -fstack-clash-protection -fcf-protection \
           -Wl,-O1 -Wl,--sort-common -Wl,--as-needed -Wl,-z,relro -Wl,-z,now $MOLD_FLAG -flto=auto \
           -Wall -Wno-unused-result -DNDEBUG \
           -o gpu-helper gpu-helper.c $HELPER_SRCS \
           -ldl
        strip --strip-all gpu-helper
    )
    if [[ -f "$GPU_HELPER_DIR/gpu-helper" ]]; then
        GPU_HELPER_BIN="$GPU_HELPER_DIR/gpu-helper"
        echo "  gpu-helper built: $(du -sh "$GPU_HELPER_BIN" | cut -f1)"
    else
        echo "ERROR: gpu-helper build failed (privileged GPU operations unavailable)"
        echo "  Check: 'cc' is installed"
        exit 1
    fi
else
    echo ""
    echo "NOTE: cc not found, skipping gpu-helper build."
fi

# Clean previous build artifacts. Skipped in fast mode so MSBuild's
# up-to-date check can shortcut unchanged work on repeat runs.
echo ""
if (( USE_AOT )); then
    echo "[1/4] Cleaning previous build..."
    rm -rf "$SRC_DIR/bin/Release" 2>/dev/null || true
else
    echo "[1/4] Cleaning (fast mode) to force MSBuild condition re-evaluation..."
    rm -rf "$SRC_DIR/bin/Release" "$SRC_DIR/obj/Release" 2>/dev/null || true
fi

# Restore packages
echo "[2/4] Restoring packages..."
if ! dotnet restore "$SRC_DIR" --runtime linux-x64 -q; then
    echo "ERROR: Package restore failed."
    exit 1
fi

# Prepare native .so for embedding
EMBED_DIR="$SCRIPT_DIR/build/embedded"
rm -rf "$EMBED_DIR"
mkdir -p "$EMBED_DIR"

NUGET_DIR="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
ASSETS_JSON="$SRC_DIR/obj/project.assets.json"
for lib_spec in \
    "libSkiaSharp.so:skiasharp.nativeassets.linux:runtimes/linux-x64/native/libSkiaSharp.so" \
    "libHarfBuzzSharp.so:harfbuzzsharp.nativeassets.linux:runtimes/linux-x64/native/libHarfBuzzSharp.so"; do
    IFS=':' read -r lib_name pkg_name pkg_path <<< "$lib_spec"
    pkg_dir=""
    if [[ -f "$ASSETS_JSON" ]]; then
        pkg_ver=$(grep -ioE "\"${pkg_name}/[^\"]+\"" "$ASSETS_JSON" | head -1 | sed -E 's|.*/([^"]+)".*|\1|')
        if [[ -n "$pkg_ver" && -d "$NUGET_DIR/$pkg_name/$pkg_ver" ]]; then
            pkg_dir="$NUGET_DIR/$pkg_name/$pkg_ver"
        fi
    fi
    if [[ -z "$pkg_dir" ]]; then
        pkg_dir=$(find "$NUGET_DIR/$pkg_name" -maxdepth 1 -mindepth 1 -type d 2>/dev/null | sort -V | tail -1)
    fi
    if [[ -n "$pkg_dir" && -f "$pkg_dir/$pkg_path" ]]; then
        cp "$pkg_dir/$pkg_path" "$EMBED_DIR/$lib_name"
        strip --strip-unneeded "$EMBED_DIR/$lib_name" 2>/dev/null || true
        echo "  Embedded $lib_name ($(basename "$pkg_dir")): $(du -sh "$EMBED_DIR/$lib_name" | cut -f1) (stripped)"
    fi
done

# Embed ghelper-audio helper if it was built
if [[ -n "$AUDIO_HELPER_BIN" && -f "$AUDIO_HELPER_BIN" ]]; then
    cp "$AUDIO_HELPER_BIN" "$EMBED_DIR/ghelper-audio"
    echo "  Embedded ghelper-audio: $(du -sh "$EMBED_DIR/ghelper-audio" | cut -f1)"
fi

# Publish
if (( USE_AOT )); then
    echo "[3/4] Compiling native AOT binary (IlcInstructionSet=$TARGET_ARCH)..."
    dotnet publish "$SRC_DIR" -c Release --no-restore -p:IlcInstructionSet="$TARGET_ARCH" 2>&1 \
        | grep -v "^.*error : Deleting file" || true
else
    echo "[3/4] Compiling (fast mode, no AOT)..."
    dotnet publish "$SRC_DIR" -c Release --no-restore \
        -p:PublishAot=false \
        -p:PublishTrimmed=false \
        -p:StripSymbols=false \
        --self-contained true -r linux-x64 2>&1 \
        | grep -v "^.*error : Deleting file" || true
fi

# Verify the binary was produced
if [[ ! -f "$PUBLISH_DIR/ghelper" ]]; then
    echo ""
    echo "ERROR: Build failed — binary not found at $PUBLISH_DIR/ghelper"
    echo "Run 'dotnet publish src/ -c Release' manually to see full errors."
    exit 1
fi

# Copy to dist/
echo "[4/4] Copying to dist/..."
rm -rf "$DIST_DIR"
mkdir -p "$DIST_DIR"

if (( USE_AOT )); then
    cp "$PUBLISH_DIR/ghelper" "$DIST_DIR/"
else
    cp -r "$PUBLISH_DIR/." "$DIST_DIR/"
fi
chmod +x "$DIST_DIR/ghelper"



# Clean ghelper-audio build artifacts (binary is embedded)
if [[ -n "$AUDIO_HELPER_BIN" ]]; then
    (cd "$AUDIO_HELPER_DIR" && make clean >/dev/null 2>&1) || true
fi

# Clean gpu-helper build artifact from vendor dir (binary is embedded in ghelper)
if [[ -n "$GPU_HELPER_BIN" ]]; then
    rm -f "$GPU_HELPER_DIR/gpu-helper"
fi

# Summary
BINARY_SIZE=$(du -sh "$DIST_DIR/ghelper" | cut -f1)
TOTAL_SIZE=$(du -sh "$DIST_DIR" | cut -f1)
FILE_COUNT=$(ls -1 "$DIST_DIR" | wc -l)

echo ""
echo "=== Build Complete ==="
if (( USE_AOT )); then
    echo "  Mode:    Native AOT (single binary)"
else
    echo "  Mode:    Fast (no AOT, folder output)"
fi
echo "  Binary:  $BINARY_SIZE  (ghelper)"
echo "  Total:   $TOTAL_SIZE  ($FILE_COUNT files)"
echo "  Output:  $DIST_DIR/"
echo ""
echo "Run it:"
echo "  $DIST_DIR/ghelper"
