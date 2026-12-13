#!/bin/sh
# Downloads the FFmpeg build bundled with the Mac app into mac/external (ffmpeg and ffprobe from the same build),
# checking each download against the pinned SHA-256 below. Static arm64 builds by Martin Riedl, with libx264 and
# libx265, which Precise export needs. To update, change VERSION_PATH and the checksums together.
set -eu

BASE="https://ffmpeg.martin-riedl.de/download/macos/arm64"
VERSION_PATH="1795207104_9.1"
FFMPEG_SHA256="1f66e9a690a7f1c9e60b012379f8869c11818d1797f45b21dbb2f2564ba61ae1"
FFPROBE_SHA256="6ef2df5f575042923a28537ab37adf936f28bf3e7b85de23a1447ed447ec1dbd"

DEST="$(cd "$(dirname "$0")/.." && pwd)/external"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

fetch() {
    name="$1"
    expected="$2"
    curl -fsSL -o "$WORK/$name.zip" "$BASE/$VERSION_PATH/$name.zip"
    actual="$(shasum -a 256 "$WORK/$name.zip" | cut -d' ' -f1)"
    if [ "$actual" != "$expected" ]; then
        echo "Checksum mismatch for $name.zip: expected $expected, got $actual" >&2
        exit 1
    fi
    mkdir -p "$WORK/$name"
    unzip -q -o "$WORK/$name.zip" -d "$WORK/$name"
    mkdir -p "$DEST"
    install -m 755 "$WORK/$name/$name" "$DEST/$name"
    echo "Installed $DEST/$name"
}

fetch ffmpeg "$FFMPEG_SHA256"
fetch ffprobe "$FFPROBE_SHA256"
