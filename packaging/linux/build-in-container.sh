#!/usr/bin/env bash
# Builds the AppImage inside a throwaway ubuntu:22.04 container, the oldest
# system it must start on (see build-appimage.sh), with podman or docker.
# The checkout is mounted read-write; the result lands in dist/.
#
# Usage: packaging/linux/build-in-container.sh [--version 0.29.0]

set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
engine="$(command -v podman || command -v docker || true)"
[[ -n "$engine" ]] || { echo "needs podman or docker" >&2; exit 1; }

mkdir -p "$repo/dist"

# The checkout is mounted read-only and copied without its build folders
# (core/target, bin, obj): anything compiled on the host is linked against
# the host's newer glibc and would end up in the AppImage. Only dist/ is
# writable. The Rust and .NET installers fetched below are the projects'
# official ones, over HTTPS. Toolchains, packages and the container's own
# Rust build live in named volumes, so a second run is much faster.
"$engine" run --rm \
    -v "$repo:/src:ro,Z" \
    -v "$repo/dist:/out:Z" \
    -v almatter-build-cargo:/root/.cargo \
    -v almatter-build-rustup:/root/.rustup \
    -v almatter-build-dotnet:/root/.dotnet \
    -v almatter-build-nuget:/root/.nuget \
    -v almatter-build-target:/build/core/target \
    docker.io/library/ubuntu:22.04 \
    bash -c '
        set -euo pipefail
        mkdir -p /build
        tar -C /src --exclude=./core/target --exclude=./dist --exclude=./packaging/linux/build \
            --exclude="*/bin" --exclude="*/obj" -cf - . | tar -C /build -xf -
        cd /build
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq
        apt-get install -y -qq --no-install-recommends ca-certificates curl clang zlib1g-dev file libicu70 build-essential pkg-config libssl-dev >/dev/null
        if [[ ! -x /root/.cargo/bin/cargo ]]; then
            curl --proto "=https" --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal --default-toolchain stable
        fi
        export PATH="/root/.cargo/bin:/root/.dotnet:$PATH" DOTNET_ROOT=/root/.dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1
        if [[ ! -x /root/.dotnet/dotnet ]]; then
            curl --proto "=https" --tlsv1.2 -sSfL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
            bash /tmp/dotnet-install.sh --channel 11.0 --install-dir /root/.dotnet >/dev/null
        fi
        packaging/linux/build-appimage.sh "$@"
        cp dist/*.AppImage /out/
    ' build "$@"
ls -l "$repo"/dist/*.AppImage
