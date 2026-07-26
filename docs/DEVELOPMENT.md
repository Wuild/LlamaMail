# Development, packaging, and updates

## Rider

Open `LlamaMail.sln` in Rider. Do not open the repository as a generic folder:
Rider must load the solution so `src/LlamaMail/LlamaMail.csproj` is registered
as a .NET project. The shared `.run` directory provides two
direct .NET Project configurations that build first and support Run or Debug:

- **LlamaMail Debug** runs against normal local application data.
- **LlamaMail Demo Debug** sets `LLAMAMAIL_DEMO=1` for deterministic visual
  data.
- **LlamaMail Portable Debug** targets `net10.0` and is the configuration to
  use from Rider on Linux or macOS.

The same directory also adds:

- **Build Debug**
- **Build Release**
- **Package Windows 0.1.0**

Windows debug builds run the generated `LlamaMail.exe` apphost. This is required
for Avalonia native-host controls such as WebView because Windows reads
supported-OS compatibility declarations from the process executable's embedded
manifest. Running `dotnet LlamaMail.dll` uses `dotnet.exe` as the process and
does not expose LlamaMail's manifest to the native child-window host.

If Rider has already opened the project, reload it after pulling changes so it
discovers the shared configurations.

## Command-line equivalents

```powershell
./scripts/build.ps1 -Configuration Debug
./scripts/build.ps1 -Configuration Release
./scripts/package-windows.ps1 -Version 0.1.0 -Runtime win-x64
./scripts/package-linux.sh linux-x64 0.1.0
./scripts/package-linux.sh linux-arm64 0.1.0
./scripts/publish-platform.ps1 -Version 0.1.0 -Runtime osx-arm64
./scripts/package-macos.sh artifacts/publish/osx-arm64/0.1.0 0.1.0
```

Packaging produces self-contained applications, installers, portable bundles,
full and delta update packages, and per-platform release feeds beneath
`artifacts/releases/<runtime>`. End users do not need to install .NET.

- Windows receives `Setup.exe` installers for x64 and ARM64. The installer
  bootstraps the Microsoft Edge WebView2 runtime when it is absent.
- Linux receives self-updating AppImages for x64 and ARM64. Debian/Ubuntu users
  additionally receive `.deb` installers whose dependency metadata installs
  WPE WebKit, libsecret, and libnotify. Fedora/RHEL-family users receive native
  `.rpm` installers that select WebKitGTK and install its dependencies through
  the distro package manager.
- macOS ARM64 receives an application bundle, portable zip, and `.pkg`
  installer. WKWebView and Keychain are operating-system components, so no
  additional runtime is required.

The executable, taskbar, windows, and installer use
`src/LlamaMail/Assets/LlamaMail.ico`.
The notification area uses the separate small-format
`src/LlamaMail/Assets/LlamaMailTray.ico`. Both are generated from the original Electron
artwork:

```powershell
./scripts/generate-windows-icons.ps1
```

The application keeps running when its last window is closed. The native tray
menu can restore the window, compose a message, synchronize mail, or quit the
process explicitly.

Production installers should be Authenticode-signed. The local packaging
command intentionally leaves binaries unsigned until a signing certificate and
CI secret are configured.

## GitHub releases

The `release.yml` workflow runs the test suite and publishes every supported
installer and update feed from semantic-version tags shaped like:

```text
v0.1.1
```

Prerelease tags such as `v0.2.0-beta.1` are supported. Before packing each
runtime, CI downloads the previous release in that runtime's channel. Velopack
then emits a Zstandard delta package when a suitable base exists, alongside the
full package. The first release in a channel is full-only.

The release contains five independent update channels. Installed applications
remember their packaging channel, so the updater cannot accidentally install a
package for a different operating system or CPU:

| Runtime | Velopack channel | Installer |
| --- | --- | --- |
| Windows x64 | `win` | `Setup.exe` |
| Windows ARM64 | `win-arm64` | `Setup.exe` |
| Linux x64 | `linux` | AppImage, `.deb`, and `.rpm` |
| Linux ARM64 | `linux-arm64` | AppImage, `.deb`, and `.rpm` |
| macOS ARM64 | `osx` | `.pkg` |

The installed application checks `https://github.com/Wuild/LlamaMail` on a
background worker. It downloads and verifies the best available delta chain,
falling back to the full package when appropriate. A prepared update is applied
by Velopack on the next application start.

For a fork or staging repository, override the source without recompiling:

```powershell
$env:LLAMAMAIL_UPDATE_REPOSITORY = "https://github.com/owner/repository"
$env:LLAMAMAIL_UPDATE_PRERELEASE = "1"
```

Update checks are skipped automatically for ordinary Rider/Debug runs because
those processes are not installed Velopack applications.

### macOS signing secrets

Apple requires Developer ID signing and notarization for public distribution.
Configure these GitHub Actions secrets to make the generated `.pkg` publicly
installable:

| Secret | Purpose |
| --- | --- |
| `MACOS_APP_CERTIFICATE_BASE64` | Base64-encoded Developer ID Application `.p12` |
| `MACOS_INSTALLER_CERTIFICATE_BASE64` | Base64-encoded Developer ID Installer `.p12` |
| `MACOS_CERTIFICATE_PASSWORD` | Password shared by the imported `.p12` files |
| `MACOS_KEYCHAIN_PASSWORD` | Temporary CI keychain password |
| `MACOS_APP_SIGN_IDENTITY` | `Developer ID Application: …` identity |
| `MACOS_INSTALLER_SIGN_IDENTITY` | `Developer ID Installer: …` identity |
| `APPLE_ID` | Apple developer account email |
| `APPLE_APP_PASSWORD` | App-specific Apple password |
| `APPLE_TEAM_ID` | Apple Developer team ID |

The tag-driven release workflow fails deliberately when these secrets are
absent rather than publishing a package Gatekeeper would reject. The regular
cross-platform build workflow can still create an unsigned inspection artifact.
Windows installers should also be Authenticode-signed before a public launch to
avoid SmartScreen reputation warnings; the unsigned installer remains
functional for internal testing.

## Linux and macOS

The portable application target is `net10.0`; Windows continues to use
`net10.0-windows` so its native notification balloons, GDI print dialog, and
taskbar badge remain available.

Avalonia's `NativeWebView` uses WKWebView on macOS. On Linux it uses WPE WebKit.
The `.deb` installer requests the required Debian/Ubuntu packages automatically:

```text
libwpewebkit-2.0-1
libsecret-1-0
libnotify-bin
libfuse2t64
pkexec
```

The `.rpm` installs the self-contained AppImage under `/opt/llamamail`, retaining
the Linux update identity, and uses Avalonia's WebKitGTK fallback. Its dependency
metadata requests `gtk3`, `webkit2gtk4.1`, `libsecret`, `libnotify`, `polkit`,
and `fuse-libs`.

AppImage users on other distributions must install their distribution's WPE
WebKit package. The exact name differs between distributions. Linux falls back to opening a
printable text document because WPE WebKit does not currently expose the native
print UI. macOS uses WKWebView's native print UI.

If WPE WebKit is unavailable but WebKitGTK is installed, launch with
`LLAMAMAIL_PREFER_WEBKITGTK=1` to select Avalonia's WebKitGTK adapter.

The publish profiles under
`src/LlamaMail/Properties/PublishProfiles/` produce self-contained outputs for
`linux-x64`, `linux-arm64`, and `osx-arm64`. Trimming is deliberately disabled:
Avalonia XAML, NativeWebView adapters, SQLite, and the credential-store package
all use runtime discovery.

macOS distribution still requires an Apple Developer ID certificate,
codesigning, and notarization on a macOS runner. Cross-publishing the binaries
from Windows is supported, but it does not replace that final packaging step.
