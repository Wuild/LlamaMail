#!/usr/bin/env bash
set -euo pipefail

runtime="${1:-linux-x64}"
version="${2:-0.1.0}"
repository_url="${3:-https://github.com/Wuild/LlamaMail}"
download_previous="${4:-false}"

case "$runtime" in
  linux-x64)
    channel="linux"
    deb_arch="amd64"
    rpm_arch="x86_64"
    ;;
  linux-arm64)
    channel="linux-arm64"
    deb_arch="arm64"
    rpm_arch="aarch64"
    ;;
  *)
    echo "Unsupported Linux runtime: $runtime" >&2
    exit 2
    ;;
esac

project_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
publish_dir="$project_root/artifacts/publish/$runtime/$version"
release_dir="$project_root/artifacts/releases/$runtime"
pack_id="LlamaMail-$runtime"
icon_path="$project_root/src/LlamaMail/Assets/llama.png"

mkdir -p "$publish_dir" "$release_dir"
dotnet tool restore

if [[ "$download_previous" == "true" ]]; then
  download_args=(
    dotnet tool run vpk --
    download github
    --repoUrl "$repository_url"
    --outputDir "$release_dir"
    --channel "$channel"
  )
  if [[ -n "${GITHUB_TOKEN:-}" ]]; then
    download_args+=(--token "$GITHUB_TOKEN")
  fi
  if [[ "$version" == *-* ]]; then
    download_args+=(--pre)
  fi
  "${download_args[@]}" ||
    echo "No previous $channel release was available; producing a full package."
fi

dotnet publish "$project_root/src/LlamaMail/LlamaMail.csproj" \
  --configuration Release \
  --framework net10.0 \
  --runtime "$runtime" \
  --self-contained true \
  --output "$publish_dir" \
  -p:Version="$version" \
  -p:UseAppHost=true \
  -p:PublishTrimmed=false

chmod +x "$publish_dir/LlamaMail"

dotnet tool run vpk -- pack \
  --packId "$pack_id" \
  --packVersion "$version" \
  --packDir "$publish_dir" \
  --mainExe LlamaMail \
  --runtime "$runtime" \
  --channel "$channel" \
  --outputDir "$release_dir" \
  --packTitle LlamaMail \
  --packAuthors Wuild \
  --icon "$icon_path" \
  --categories "Network;Office;Email" \
  --delta BestSpeed

appimage_path="$(find "$release_dir" -maxdepth 1 -type f -name '*.AppImage' -print -quit)"
if [[ -z "$appimage_path" ]]; then
  echo "Velopack did not produce an AppImage." >&2
  exit 1
fi

# Debian/Ubuntu installer. The application and .NET runtime are self-contained
# in the AppImage; these package dependencies provide the native browser,
# credential-store, and notification integrations used by LlamaMail.
deb_root="$project_root/artifacts/deb/$runtime"
rm -rf "$deb_root"
mkdir -p \
  "$deb_root/DEBIAN" \
  "$deb_root/opt/llamamail" \
  "$deb_root/usr/bin" \
  "$deb_root/usr/share/applications" \
  "$deb_root/usr/share/icons/hicolor/512x512/apps"

install -m 0755 "$appimage_path" \
  "$deb_root/opt/llamamail/LlamaMail.AppImage"
install -m 0644 "$icon_path" \
  "$deb_root/usr/share/icons/hicolor/512x512/apps/llamamail.png"

cat > "$deb_root/DEBIAN/control" <<CONTROL
Package: llamamail
Version: $version
Section: mail
Priority: optional
Architecture: $deb_arch
Maintainer: Wuild
Depends: libwpewebkit-2.0-1, libsecret-1-0, libnotify-bin, libfuse2t64, pkexec
Description: Native cross-platform mail, contacts, and calendar client
 LlamaMail provides IMAP/POP3 mail, CardDAV contacts, and CalDAV calendars.
CONTROL

cat > "$deb_root/usr/bin/llamamail" <<'LAUNCHER'
#!/usr/bin/env sh
exec /opt/llamamail/LlamaMail.AppImage "$@"
LAUNCHER
chmod 0755 "$deb_root/usr/bin/llamamail"

cat > "$deb_root/usr/share/applications/llamamail.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=LlamaMail
Comment=Mail, contacts, and calendar
Exec=/usr/bin/llamamail
Icon=llamamail
Terminal=false
Categories=Network;Office;Email;
StartupNotify=true
DESKTOP

dpkg-deb --root-owner-group --build "$deb_root" \
  "$release_dir/LlamaMail-$version-$runtime.deb"

# Fedora/RHEL-family installer. Keep the Velopack AppImage as the application
# payload so RPM installations retain the same update identity as other Linux
# installations. Fedora does not ship WPE WebKit in its default repositories,
# so the launcher selects Avalonia's supported WebKitGTK fallback.
if ! command -v rpmbuild >/dev/null 2>&1; then
  echo "rpmbuild is required to create the Linux RPM installer." >&2
  exit 1
fi

rpm_version="${version%%-*}"
rpm_version="${rpm_version%%+*}"
rpm_release="1"
if [[ "$version" == *-* ]]; then
  rpm_prerelease="${version#*-}"
  rpm_prerelease="${rpm_prerelease%%+*}"
  rpm_prerelease="$(printf '%s' "$rpm_prerelease" |
    tr -c '[:alnum:].' '.' |
    sed -E 's/^\.+//; s/\.+$//; s/\.+/./g')"
  rpm_release="0.${rpm_prerelease:-preview}"
fi

rpm_top="$project_root/artifacts/rpm/$runtime"
rm -rf "$rpm_top"
mkdir -p \
  "$rpm_top/BUILD" \
  "$rpm_top/BUILDROOT" \
  "$rpm_top/RPMS" \
  "$rpm_top/SOURCES" \
  "$rpm_top/SPECS" \
  "$rpm_top/SRPMS"

install -m 0755 "$appimage_path" \
  "$rpm_top/SOURCES/LlamaMail.AppImage"
install -m 0644 "$icon_path" \
  "$rpm_top/SOURCES/llamamail.png"

cat > "$rpm_top/SOURCES/llamamail" <<'LAUNCHER'
#!/usr/bin/env sh
export LLAMAMAIL_PREFER_WEBKITGTK="${LLAMAMAIL_PREFER_WEBKITGTK:-1}"
exec /opt/llamamail/LlamaMail.AppImage "$@"
LAUNCHER
chmod 0755 "$rpm_top/SOURCES/llamamail"

cat > "$rpm_top/SOURCES/llamamail.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=LlamaMail
Comment=Mail, contacts, and calendar
Exec=/usr/bin/llamamail
Icon=llamamail
Terminal=false
Categories=Network;Office;Email;
StartupNotify=true
DESKTOP

cat > "$rpm_top/SPECS/llamamail.spec" <<SPEC
Name:           llamamail
Version:        $rpm_version
Release:        $rpm_release
Summary:        Native mail, contacts, and calendar client
License:        LicenseRef-Proprietary
URL:            $repository_url
BuildArch:      $rpm_arch

Requires:       gtk3
Requires:       webkit2gtk4.1
Requires:       libsecret
Requires:       libnotify
Requires:       polkit
Requires:       fuse-libs

Source0:        LlamaMail.AppImage
Source1:        llamamail
Source2:        llamamail.desktop
Source3:        llamamail.png

%description
LlamaMail provides IMAP/POP3 mail, CardDAV contacts, and CalDAV calendars.
The .NET runtime is included in the package.

%prep

%build

%install
rm -rf %{buildroot}
install -d %{buildroot}/opt/llamamail
install -m 0755 %{SOURCE0} %{buildroot}/opt/llamamail/LlamaMail.AppImage
install -D -m 0755 %{SOURCE1} %{buildroot}/usr/bin/llamamail
install -D -m 0644 %{SOURCE2} %{buildroot}/usr/share/applications/llamamail.desktop
install -D -m 0644 %{SOURCE3} %{buildroot}/usr/share/icons/hicolor/512x512/apps/llamamail.png

%files
/opt/llamamail
/usr/bin/llamamail
/usr/share/applications/llamamail.desktop
/usr/share/icons/hicolor/512x512/apps/llamamail.png
SPEC

rpmbuild -bb \
  --target "$rpm_arch" \
  --define "_topdir $rpm_top" \
  "$rpm_top/SPECS/llamamail.spec"

rpm_path="$(find "$rpm_top/RPMS" -type f -name '*.rpm' -print -quit)"
if [[ -z "$rpm_path" ]]; then
  echo "rpmbuild did not produce an RPM package." >&2
  exit 1
fi
install -m 0644 "$rpm_path" \
  "$release_dir/LlamaMail-$version-$runtime.rpm"

echo "Linux AppImage, Debian installer, and RPM installer: $release_dir"
