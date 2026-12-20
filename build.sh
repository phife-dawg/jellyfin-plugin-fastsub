#!/bin/bash
# Builds the plugin and writes dist/fastsub_<version>.zip (the DLL and meta.json). Needs the .NET 10 SDK and, for the
# first build, access to nuget.org.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

project=src/Jellyfin.Plugin.FastSub
name=Jellyfin.Plugin.FastSub
version="$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' "$project/meta.json")"
grep -q "<AssemblyVersion>$version</AssemblyVersion>" "$project/$name.csproj" || { echo "meta.json and the project disagree on the version" >&2; exit 1; }

rm -rf dist "$project/bin" "$project/obj"
dotnet build "$project/$name.csproj" -c Release -o "$project/bin/package"

# Nothing but the plugin itself may be in the output (see the project file).
found="$(ls "$project/bin/package")"
[ "$found" = "$name.dll" ] || { echo "unexpected files in the build output: $found" >&2; exit 1; }
cp "$project/meta.json" "$project/bin/package/"

mkdir dist
zip="dist/fastsub_$version.zip"
dotnet msbuild package.proj -nologo -p:Folder="$PWD/$project/bin/package" -p:Zip="$PWD/$zip"
sha256sum "$project/bin/package/$name.dll" "$zip"

# manifest.json is what Jellyfin's plugin catalogue reads. Jellyfin installs a zip only if its MD5 is the one given there.
md5="$(md5sum "$zip" | cut -d ' ' -f 1)"
echo "MD5 for manifest.json: $md5"
grep -q "\"$md5\"" manifest.json || echo "manifest.json does not have this MD5. It must have the one of the zip that is published." >&2
