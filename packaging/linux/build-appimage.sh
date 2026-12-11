#!/usr/bin/env bash
# Builds dist/Almatter-<version>-x86_64.AppImage from this checkout:
#   1. the Rust core in release mode (core/target/release/libalmatter_ffi.so)
#   2. the app compiled with Native AOT for linux-x64
#   3. both laid out as an AppDir and packed by appimagetool
#
# Run it on the oldest system the AppImage must start on: the executable and
# the core are linked against that system's glibc and refuse older ones. The
# release build runs in an ubuntu:22.04 container (.github/workflows/
# build-appimage.yml); packaging/linux/build-in-container.sh does the same on
# any machine with podman or docker.
#
# Needs on PATH: cargo, dotnet (11), clang, curl, plus zlib1g-dev installed.
#
# --version 0.29.0 labels the build with another version than the csproj's,
# as installer/build-installer.ps1 -Version does (for testing auto-update).

set -euo pipefail

# Pinned tools. A download is used only if it matches the SHA-256 GitHub
# recorded for the release file; anything else stops the build. Bump both
# by hand, after reading their release notes.
APPIMAGETOOL_URL="https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-x86_64.AppImage"
APPIMAGETOOL_SHA256="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0"
# The static runtime: needs no libfuse2, which Ubuntu 22.04 and later lack.
RUNTIME_URL="https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64"
RUNTIME_SHA256="2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d"

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
project="$repo/app/Almatter.App/Almatter.App.csproj"
work="$repo/packaging/linux/build"
dist="$repo/dist"

version=""
if [[ "${1:-}" == "--version" ]]; then
    version="${2:?--version needs a value}"
    [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "not a version number: $version" >&2; exit 1; }
    version_args=("-p:Version=$version")
else
    version="$(sed -n 's:.*<Version>\([0-9][0-9.]*\)</Version>.*:\1:p' "$project" | head -n 1)"
    [[ -n "$version" ]] || { echo "no <Version> in $project" >&2; exit 1; }
    version_args=()
fi
echo "Almatter $version"

rm -rf "$work"
mkdir -p "$work/tools" "$dist"

fetch() { # url sha256 destination
    curl --fail --location --silent --show-error --proto '=https' --tlsv1.2 -o "$3" "$1"
    echo "$2  $3" | sha256sum --check --quiet || { echo "$3 does not match its pinned SHA-256" >&2; exit 1; }
}
fetch "$APPIMAGETOOL_URL" "$APPIMAGETOOL_SHA256" "$work/tools/appimagetool"
fetch "$RUNTIME_URL" "$RUNTIME_SHA256" "$work/tools/runtime"
chmod +x "$work/tools/appimagetool"

# 1. The core. The csproj picks up core/target/release/libalmatter_ffi.so
#    for a Release build.
(cd "$repo/core" && cargo build --release --locked -p almatter-ffi)

# 2. The app. Native AOT: one native executable, no .NET to install.
#    A trim or AOT warning stops the build, as in build-installer.ps1: under
#    AOT it is a feature that may fail at run time, not a style remark.
dotnet publish "$project" -c Release -r linux-x64 -o "$work/publish" -nologo "${version_args[@]}" \
    | tee "$work/publish.log"
if grep -E 'warning (IL|AOT)[0-9]+' "$work/publish.log"; then
    echo "dotnet publish reported trim/AOT warnings (above)" >&2
    exit 1
fi

# 3. The AppDir. Debug symbols (.dbg) stay out: they triple the size.
appdir="$work/Almatter.AppDir"
mkdir -p "$appdir/usr/bin"
find "$work/publish" -maxdepth 1 -type f ! -name '*.dbg' ! -name '*.pdb' -exec cp {} "$appdir/usr/bin/" \;
[[ -x "$appdir/usr/bin/Almatter" ]] || { echo "the publish produced no Almatter executable" >&2; exit 1; }
[[ -f "$appdir/usr/bin/libalmatter_ffi.so" ]] || { echo "libalmatter_ffi.so is missing from the publish" >&2; exit 1; }
ln -s usr/bin/Almatter "$appdir/AppRun"
cp "$repo/packaging/linux/almatter.desktop" "$appdir/almatter.desktop"
cp "$repo/app/Almatter.App/Assets/almatter-logo.png" "$appdir/almatter.png"
ln -s almatter.png "$appdir/.DirIcon"

output="$dist/Almatter-$version-x86_64.AppImage"
rm -f "$output"
# No FUSE inside a container: the tool unpacks itself and runs from there.
APPIMAGE_EXTRACT_AND_RUN=1 ARCH=x86_64 "$work/tools/appimagetool" \
    --runtime-file "$work/tools/runtime" --no-appstream "$appdir" "$output"

echo
ls -l "$output"
sha256sum "$output"
