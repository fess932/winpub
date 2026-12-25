#!/bin/sh
# Builds dist/WinPub: a folder to copy to any 64-bit Windows 10/11, nothing to install. Runs on macOS, Linux and Git Bash.
set -eu
cd "$(dirname "$0")"
MPV=mpv-v0.42.0-x86_64-pc-windows-msvc.zip
SHA=8dd69cbab079086765fa5d873c09513b2834b85d146c1301718a757e8c0595ef

mkdir -p .cache
[ -f ".cache/$MPV" ] || curl -fL --retry 5 -o ".cache/$MPV" "https://github.com/mpv-player/mpv/releases/download/v0.42.0/$MPV"
echo "$SHA  .cache/$MPV" | shasum -a 256 -c -

rm -rf dist/WinPub
"${DOTNET:-dotnet}" publish WinPub.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=true -p:DebugType=none -p:Version="${VERSION:-0.0.0}" -o dist/WinPub
# mpv is GPL: its licence travels with it, its source is at github.com/mpv-player/mpv, tag v0.42.0
mkdir -p dist/WinPub/mpv
[ -f .cache/LICENSE.GPL ] || curl -fL --retry 5 -o .cache/LICENSE.GPL https://raw.githubusercontent.com/mpv-player/mpv/v0.42.0/LICENSE.GPL
cp .cache/LICENSE.GPL dist/WinPub/mpv/
unzip -q ".cache/$MPV" mpv.exe vulkan-1.dll -d dist/WinPub/mpv
cp player.lua dist/WinPub/mpv/winpub.lua
echo "Готово: dist/WinPub/WinPub.exe"
