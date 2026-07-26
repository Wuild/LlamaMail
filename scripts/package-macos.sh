#!/usr/bin/env bash
set -euo pipefail

publish_dir="${1:?publish directory is required}"
version="${2:-0.1.0}"
output_dir="${3:-artifacts/releases/osx-arm64}"
repository_url="${4:-https://github.com/Wuild/LlamaMail}"
download_previous="${5:-false}"
channel="${6:-osx}"

project_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
pack_id="LlamaMail-osx-arm64"
iconset="$output_dir/LlamaMail.iconset"
icon_path="$output_dir/LlamaMail.icns"

rm -rf "$iconset"
mkdir -p "$output_dir" "$iconset"

for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$project_root/src/LlamaMail/Assets/llama.png" \
    --out "$iconset/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  sips -z "$double" "$double" "$project_root/src/LlamaMail/Assets/llama.png" \
    --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$icon_path"
rm -rf "$iconset"

dotnet tool restore

if [[ "$download_previous" == "true" ]]; then
  download_args=(
    dotnet tool run vpk --
    download github
    --repoUrl "$repository_url"
    --outputDir "$output_dir"
    --channel "$channel"
  )
  if [[ -n "${GITHUB_TOKEN:-}" ]]; then
    download_args+=(--token "$GITHUB_TOKEN")
  fi
  if [[ "$version" == *-* ]]; then
    download_args+=(--pre)
  fi
  "${download_args[@]}" ||
    echo "No previous macOS release was available; producing a full package."
fi

pack_args=(
  dotnet tool run vpk --
  pack
  --packId "$pack_id"
  --packVersion "$version"
  --packDir "$publish_dir"
  --mainExe LlamaMail
  --runtime osx-arm64
  --channel "$channel"
  --outputDir "$output_dir"
  --packTitle LlamaMail
  --packAuthors Wuild
  --icon "$icon_path"
  --bundleId se.voracious.llamamail
  --delta BestSpeed
)

if [[ -n "${APPLE_SIGN_APP_IDENTITY:-}" &&
      -n "${APPLE_SIGN_INSTALL_IDENTITY:-}" &&
      -n "${APPLE_NOTARY_PROFILE:-}" ]]; then
  pack_args+=(
    --signAppIdentity "$APPLE_SIGN_APP_IDENTITY"
    --signInstallIdentity "$APPLE_SIGN_INSTALL_IDENTITY"
    --notaryProfile "$APPLE_NOTARY_PROFILE"
  )
  if [[ -n "${APPLE_SIGN_KEYCHAIN:-}" ]]; then
    pack_args+=(--keychain "$APPLE_SIGN_KEYCHAIN")
  fi
else
  echo "::warning::macOS signing secrets are absent; generating an unsigned .pkg that macOS users must approve manually."
fi

"${pack_args[@]}"
echo "macOS application, installer, and update packages: $output_dir"
