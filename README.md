# LlamaMail Native

LlamaMail is being ported from Electron/React to a fully native C# desktop
application built with Avalonia. It deliberately uses the operating system's
window frames and caption controls. Email bodies and the composer use
Avalonia's cross-platform `NativeWebView`.
The application uses native operating-system titlebars, frames, and caption
buttons.

## Implemented

- Native LlamaMail shell matching the three-pane Electron layout
- Original LlamaMail application artwork, native tray icon/menu, and
  close-to-tray lifecycle
- Electron-style first-run onboarding and three-step provider/account wizard
- Expanded multi-account folder tree, dense top-table message list, action bar,
  compact message header, and native message reader
- Multiple IMAP/SMTP and POP3/SMTP accounts with standards-based
  autoconfiguration and manual server fallback
- Credential verification before an account is saved
- Passwords stored in the operating system keyring; non-secret account settings
  stored in SQLite
- IMAP folder discovery and synchronization, plus Inbox-only POP3 synchronization
- Offline folder and message list cache
- Lazy message-body download, local caching, and read-state updates
- Local contacts plus optional CardDAV discovery and synchronization
- Contact search and a native new-contact dialog
- Plain-text composition, reply/forward addressing, and SMTP sending
- Local mailbox search plus archive and move-to-trash actions

## Current migration boundaries

- Rich-text composition, inline images, signatures, drafts, and attachments are
  deferred. Plain-text SMTP composition and sending are functional.
- HTML email is converted to safe plain text for the native reader. There is no
  embedded browser renderer.
- Account authentication currently supports passwords and app passwords.
  OAuth for Microsoft and Google is a later migration slice.
- CardDAV currently supports Basic authentication and pull synchronization.
- Calendar, cloud files, account settings pages, table customization, and the
  Electron context-menu surface are not ported yet.

## Visual comparison mode

The Electron project includes a developer demo dataset used for screenshots.
The native port has an equivalent opt-in dataset for visual and interaction QA:

```powershell
$env:LLAMAMAIL_DEMO = "1"
# Windows
dotnet run --project src/LlamaMail/LlamaMail.csproj -f net10.0-windows

# Linux or macOS
dotnet run --project src/LlamaMail/LlamaMail.csproj -f net10.0
```

Demo accounts are removed automatically on the next normal start.

## Run

The project targets .NET 10 on Windows, Linux x64/ARM64, and macOS ARM64.

```powershell
dotnet restore LlamaMail.sln
dotnet run --project src/LlamaMail/LlamaMail.csproj
```

On Debian/Ubuntu 24.04 or newer, the release `.deb` installs LlamaMail and its
native WebView, credential-store, notification, AppImage, and update-elevation
dependencies automatically. Fedora/RHEL-family releases also include `.rpm`
installers for x64 and ARM64; those use the distro-provided WebKitGTK backend.
AppImage users can install the Debian/Ubuntu dependencies manually:

```bash
sudo apt install libwpewebkit-2.0-1 libsecret-1-0 libnotify-bin libfuse2t64 pkexec
```

`libsecret` connects account passwords to the desktop keyring, and
`libnotify-bin` supplies desktop notifications.

Self-contained portable publishes can be created from any development machine:

```powershell
./scripts/publish-platform.ps1 -Runtime linux-x64
./scripts/publish-platform.ps1 -Runtime linux-arm64
./scripts/publish-platform.ps1 -Runtime osx-arm64
```

The macOS binaries can be cross-published, but the final `.app` must be signed
and notarized on macOS.

Tagged releases are built automatically. Pushing a semantic version tag such
as `v0.1.1` runs tests and publishes Windows x64/ARM64 installers, Linux
x64/ARM64 AppImages, Debian installers, and RPM installers, plus a macOS ARM64
package to GitHub Releases. The packaged applications use those same
per-platform release assets for full or delta automatic updates.

If no system SDK is installed, this workspace also supports the locally
installed SDK:

```powershell
.\.dotnet\dotnet.exe restore LlamaMail.sln
.\.dotnet\dotnet.exe run --project src/LlamaMail/LlamaMail.csproj -f net10.0-windows
```

Rider profiles, shared build/package configurations, Windows installer
generation, and the GitHub delta-update workflow are documented in
[`docs/DEVELOPMENT.md`](docs/DEVELOPMENT.md).

Application data is stored beneath the platform's local application-data
directory in `LlamaMail/llamamail.db`. Secrets are kept separately in the
platform credential store.

## Project map

- `assets/source/` — source artwork used to generate Windows application and tray icons
- `src/LlamaMail/Views/` — native Avalonia windows and the main mail/contact shell
- `src/LlamaMail/ViewModels/` — UI state and orchestration
- `src/LlamaMail/Services/` — account verification, IMAP sync, and CardDAV sync
- `src/LlamaMail/Infrastructure/Data/` — SQLite schema and repositories
- `src/LlamaMail/Infrastructure/Security/` — platform credential-store integration
- `src/LlamaMail/Infrastructure/Background/` — bounded worker execution and cancellation
- `src/LlamaMail/Models/` — account, folder, message, body, attachment, and contact records
- `src/LlamaMail/RichText/` — deferred native composition document model; not currently wired
  into the UI

The required worker/UI boundary is documented in
[`docs/THREADING.md`](docs/THREADING.md). New IMAP, SMTP, CardDAV, CalDAV, and
database workflows must use that boundary.
