#!/usr/bin/env bash
# Builds the Windows Taildrop.exe on Linux and zips it to dist/Taildrop.zip.
#
#   tools/build-exe.sh
#
# Needs Microsoft's .NET 8 SDK, which includes the Windows Desktop SDK (Ubuntu's own dotnet-sdk-8.0 package
# doesn't). On first run it downloads Microsoft's packages from packages.microsoft.com and unpacks them into
# $TAILDROP_DOTNET (default ~/.cache/taildrop-dotnet); later runs reuse them. The NuGet packages for win-x64
# come from api.nuget.org during restore. dist/ is gitignored: never commit the exe.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
cache=${TAILDROP_DOTNET:-$HOME/.cache/taildrop-dotnet}
dotnet_root=$cache/root/usr/share/dotnet

has_desktop_sdk() {
    [ -x "$1/dotnet" ] && compgen -G "$1/sdk/8.*/Sdks/Microsoft.NET.Sdk.WindowsDesktop" >/dev/null
}

if ! has_desktop_sdk "$dotnet_root"; then
    echo "Downloading Microsoft's .NET 8 SDK into $cache"
    feed=https://packages.microsoft.com/ubuntu/22.04/prod
    mkdir -p "$cache/debs" "$cache/root"
    curl -fsSL -o "$cache/Packages.gz" "$feed/dists/jammy/main/binary-amd64/Packages.gz"
    # Newest version of each package the SDK needs.
    zcat "$cache/Packages.gz" \
        | awk '/^Package: /{p=$2} /^Version: /{v=$2} /^Filename: /{print p, v, $2}' \
        | grep -E '^(dotnet-sdk-8\.0|dotnet-runtime-8\.0|aspnetcore-runtime-8\.0|dotnet-hostfxr-8\.0|dotnet-host|dotnet-targeting-pack-8\.0|aspnetcore-targeting-pack-8\.0|dotnet-apphost-pack-8\.0|netstandard-targeting-pack-2\.1) ' \
        | sort -V | awk '{last[$1]=$3} END{for (k in last) print last[k]}' \
        | while read -r file; do
            deb=$cache/debs/$(basename "$file")
            # Downloaded under a temporary name, so an interrupted download is never mistaken for a finished one.
            [ -s "$deb" ] || { curl -fsSL -o "$deb.part" "$feed/$file" && mv "$deb.part" "$deb"; }
            dpkg-deb -x "$deb" "$cache/root"
        done
    has_desktop_sdk "$dotnet_root" || { echo "The downloaded SDK has no Windows Desktop SDK" >&2; exit 1; }
fi

export DOTNET_ROOT=$dotnet_root DOTNET_MULTILEVEL_LOOKUP=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT

"$DOTNET_ROOT/dotnet" publish "$root/TaildropApp" -c Release -r win-x64 -p:EnableWindowsTargeting=true -o "$out" -v quiet -nologo -clp:ErrorsOnly

mkdir -p "$root/dist"
rm -f "$root/dist/Taildrop.zip"
(cd "$out" && zip -q -9 "$root/dist/Taildrop.zip" Taildrop.exe)

echo "Built $root/dist/Taildrop.zip ($(du -h "$root/dist/Taildrop.zip" | cut -f1)) from $(git -C "$root" rev-parse --short HEAD)$(git -C "$root" diff --quiet HEAD -- . ':!dist' || echo ' + uncommitted changes')"
