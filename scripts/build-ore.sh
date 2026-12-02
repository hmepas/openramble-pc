#!/usr/bin/env bash
# Build upstream's recognition engine, ore, as a shared library for linux-x64.
#
# The source is vendored in third_party/ore (plain C11, no dependencies; see its README for the
# upstream commit). Upstream builds it as a static library only; here the same sources and flags
# go into libore.so, which the C# binding loads. The result lands in artifacts/native/linux-x64,
# where src/LocalASR picks it up for every build, test and publish; a second run with the same
# sources, image and flags does nothing, and a change to any of them rebuilds.
#
# The build runs in Ubuntu 22.04 (pinned by digest) so the library asks for no glibc newer than
# 2.35: built on a current distribution, sqrtf alone pulls in GLIBC_2.43. ORE_BUILD_ON_HOST=1
# compiles with the host's gcc instead, for a quick local try - that library only runs on glibcs
# as new as the host's, so the glibc ceiling is not enforced for it, and its stamp differs, so the
# next default run rebuilds in the container.
set -euo pipefail
cd "$(dirname "$0")/.."

# ubuntu:22.04 as pulled on 2026-12-02.
IMAGE=ubuntu@sha256:b000e69a50ff940390233025e7a337fb8469b509e2334fa4d018ac30f3e18cdb
GLIBC_MAX=2.35
SOURCE=third_party/ore
OUT=artifacts/native/linux-x64

# Upstream's own flags (engine/CMakeLists.txt), plus what a shared library needs.
FLAGS=(
    -O3 -std=c11 -Wall -Wextra -ffp-contract=off -march=x86-64
    -D_POSIX_C_SOURCE=200809L -D_DEFAULT_SOURCE
    -fPIC -shared -Wl,-soname,libore.so -Wl,--no-undefined
)
LIBS=(-lm -lpthread)

if [ "${ORE_BUILD_ON_HOST:-0}" = 1 ]; then
    WHERE=host
else
    WHERE=$IMAGE
fi
# What the output was built from: every source file, where, and every flag.
SOURCES_HASH=$(cd "$SOURCE" && find include src -type f | LC_ALL=C sort | xargs sha256sum | sha256sum | cut -d' ' -f1)
STAMP="$SOURCES_HASH $WHERE ${FLAGS[*]} ${LIBS[*]}"

if [ -f "$OUT/.build-ore" ] && [ "$(cat "$OUT/.build-ore")" = "$STAMP" ] && [ -f "$OUT/libore.so" ]; then
    echo "ore already built in $OUT"
    exit 0
fi

mkdir -p "$OUT"
rm -f "$OUT/libore.so" "$OUT/.build-ore"
COMPILE="gcc ${FLAGS[*]} -I $SOURCE/include $SOURCE/src/*.c ${LIBS[*]}"
if [ "$WHERE" = host ]; then
    $COMPILE -o "$OUT/libore.so.part"
else
    # The repository is mounted read-only at its own path (under colima only $HOME reaches the VM)
    # and the library comes back on standard output: a file written through the VM's mount can
    # meet a stale view of a name the host has just removed.
    docker run --rm -v "$PWD:$PWD:ro" -w "$PWD" "$IMAGE" sh -euc "
        exec 3>&1 1>&2
        apt-get update -qq
        DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends gcc libc6-dev >/dev/null
        gcc --version | head -1
        $COMPILE -o /tmp/libore.so
        cat /tmp/libore.so >&3" > "$OUT/libore.so.part"
    chmod +x "$OUT/libore.so.part"
fi

# A library a 22.04 machine cannot load, or one that needs something besides libc, fails here
# rather than on the user's machine.
NEWEST=$(objdump -T "$OUT/libore.so.part" | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -uV | tail -1)
echo "libore.so needs glibc $NEWEST"
if [ "$WHERE" != host ] && [ "$(printf '%s\n%s\n' "$NEWEST" "$GLIBC_MAX" | sort -V | tail -1)" != "$GLIBC_MAX" ]; then
    echo "libore.so needs GLIBC_$NEWEST, newer than $GLIBC_MAX; removed" >&2
    rm -f "$OUT/libore.so.part"
    exit 1
fi
NEEDED=$(readelf -d "$OUT/libore.so.part" | sed -n 's/.*Shared library: \[\(.*\)\]/\1/p')
for library in $NEEDED; do
    case "$library" in
        libc.so.6 | libm.so.6 | libpthread.so.0) ;;
        *) echo "libore.so depends on $library; removed" >&2; rm -f "$OUT/libore.so.part"; exit 1 ;;
    esac
done
# Upstream's own check that the engine asks the system for nothing but memory, math, one mapped
# file, a clock and threads.
"$SOURCE/scripts/check-symbols.sh" "$OUT/libore.so.part" \
    || { rm -f "$OUT/libore.so.part"; exit 1; }

mv "$OUT/libore.so.part" "$OUT/libore.so"
# MIT asks for the notices to travel with the binary: the engine's own and those of the code it
# follows (NOTICE.md).
cat "$SOURCE/LICENSE" <(echo) "$SOURCE/NOTICE.md" > "$OUT/ore-MIT.txt"
echo "$STAMP" > "$OUT/.build-ore"

echo "ore built into $OUT:"
ls -la "$OUT/libore.so" "$OUT/ore-MIT.txt"
