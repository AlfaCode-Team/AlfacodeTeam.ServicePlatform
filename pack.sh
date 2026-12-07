#!/usr/bin/env bash
#
# Build the kernel as a NuGet package, into a local feed.
#
# This is the only supported way to use the kernel from a project that lives
# outside this repository. Inside it, the samples and Kernel.Tests reach the
# kernel by relative ProjectReference, which works only because they share a
# directory tree; an application that is built and installed separately cannot.
#
# THE TWELVE PLUGINS ARE NOT PACKED HERE ANY MORE. Each one is its own
# repository and packs itself:  https://github.com/AlfaCode-Team
# To build a local feed holding the whole set, clone them beside this one and
# run their pack.sh too, or restore the published packages instead.
#
#   ./pack.sh                 -> ./artifacts/feed
#   ./pack.sh /some/where     -> that directory
#
# Point a project at the result with a NuGet.config beside its .csproj:
#
#   <configuration>
#     <packageSources>
#       <clear />
#       <add key="hkm-local" value="/absolute/path/to/feed" />
#     </packageSources>
#   </configuration>
#
set -euo pipefail

FEED="${1:-$(cd "$(dirname "$0")" && pwd)/artifacts/feed}"
mkdir -p "$FEED"
FEED="$(cd "$FEED" && pwd)"

# EMPTIED FIRST. NuGet caches a package id+version the first time it restores
# one, so leaving an older build of the same version in the feed means a
# consumer can restore either, depending on what its cache already holds -- and
# the one that wins is not the one just built.
rm -rf "${FEED:?}"/AlfacodeTeam.*.nupkg "${FEED:?}"/AlfacodeTeam.*.snupkg

cd "$(dirname "$0")"
dotnet pack src/AlfacodeTeam.ServicePlatform.Kernel/AlfacodeTeam.ServicePlatform.Kernel.csproj \
  -c Release -o "$FEED" --nologo

echo
echo "feed: $FEED"
ls "$FEED"/*.nupkg | sed 's|.*/|  |'
echo
echo "A consumer that restores from here must also clear its NuGet cache of any"
echo "previous build of the same version:  dotnet nuget locals global-packages --clear"
