# AnyInk cross-platform (Linux + Android)

AnyInk started as a Windows app (WPF, `AnyInk.csproj` in the repo root).
This `cross/` folder adds Linux and Android builds of the same app using
[Avalonia](https://avaloniaui.net/), so teachers are not locked to Windows.

**Everything here is free, end to end:**

- No app store account, no store fees, no paid signing certificate.
- Linux and Android builds run on free GitHub Actions runners
  (`.github/workflows/cross.yml`) and are published as direct downloads
  from GitHub Releases — the same place the Windows build is published.
- Linux: a self-contained `.tar.gz` and a single-file `.AppImage`.
  No .NET installation needed on the user's machine.
- Android: a debug-signed `.apk` that installs directly on a phone or
  tablet (sideload). It is intentionally **not** a Google Play build.

The Windows app is untouched by this work: `AnyInk.csproj`, the WPF code,
and the existing `build.yml` / `release.yml` workflows keep working exactly
as before. Cross-platform code lives only under `cross/`.

> Status note: the cross-platform UI is a port, not a copy of the WPF app.
> Expect the core annotate-a-PDF experience first; Windows-only extras
> (for example annotating over other apps, or Windows shell integration)
> may be absent or behave differently on Linux/Android until they are
> deliberately ported. Check a release's notes before relying on a
> specific feature on a new platform.

## Architecture

```
AnyInk (repo root)                 Windows app — WPF, net8.0-windows
                                   Built by build.yml / release.yml.
                                   Not referenced by cross/.

cross/
  AnyInk.Cross/                    Shared Avalonia project (library, net8.0)
    Shared UI and logic used by both heads below. It also links the
    platform-neutral core from the Windows app (Models/*.cs plus
    Services/ProjectFile.cs, AnnotationStore.cs, ErrorLog.cs), so the
    .ink project format and annotation model are literally the same code
    on every platform. No OS-specific APIs here; anything that differs
    per platform goes behind an interface implemented by a head.

  AnyInk.Linux/                    Linux desktop head
    net8.0 + Avalonia.Desktop. Thin entry point: starts Avalonia with
    the shared app. Published self-contained for linux-x64.

  AnyInk.Android/                  Android head
    net8.0-android34.0 + Avalonia.Android. Thin entry point: an Android
    activity hosting the shared app. Published as an installable APK.

  packaging/linux/                 Linux packaging (see below)
    AppRun, anyink.desktop, package-linux.sh
```

Rules that keep this maintainable:

1. **Shared code goes in `AnyInk.Cross`.** The two heads stay thin —
   startup plus platform services (file picking, storage paths, etc.).
2. **No Windows/WPF references in `cross/`.** If logic from the Windows
   app is reused, copy/port the platform-neutral parts; do not reference
   `AnyInk.csproj`.
3. **One version number everywhere.** Release tags are `v<version>`
   (e.g. `v0.7.17`), matching `<Version>` in the root `AnyInk.csproj`.
   The cross workflow reads that same version for manual runs, so Linux,
   Android, and Windows downloads of a release line up.

## Getting AnyInk (users)

Download from the project's **GitHub Releases** page. No store, no account.

### Linux — AppImage (easiest)

1. Download `AnyInk-<version>-linux-x64.AppImage`.
2. Make it executable: right-click → Properties → Permissions →
   "Allow executing", or in a terminal:
   ```sh
   chmod +x AnyInk-<version>-linux-x64.AppImage
   ```
3. Double-click it (or `./AnyInk-<version>-linux-x64.AppImage`).

To update, download the newer AppImage and replace the old file.

If double-clicking does nothing on a minimal system, FUSE may be missing.
Either install it (Debian/Ubuntu: `sudo apt install libfuse2`) or run
without FUSE:

```sh
./AnyInk-<version>-linux-x64.AppImage --appimage-extract-and-run
```

### Linux — tar.gz

1. Download `AnyInk-<version>-linux-x64.tar.gz` and extract it anywhere:
   ```sh
   tar -xzf AnyInk-<version>-linux-x64.tar.gz
   cd AnyInk-<version>-linux-x64
   ./AnyInk
   ```
2. Optional menu integration: copy `anyink.desktop` to
   `~/.local/share/applications/` (edit its `Exec=` line to the full path
   of the executable first) and `anyink.png` to
   `~/.local/share/icons/hicolor/512x512/apps/anyink.png`.

The build is self-contained (the .NET runtime is included), but it still
uses the system's graphics/font libraries, as every Linux desktop app
does. On a very minimal install you may need, for example on
Debian/Ubuntu: `libfontconfig1`, `libx11-6`, `libice6`, `libsm6`.
A normal desktop Ubuntu/Debian/Fedora/Arch install already has these.

### Android — APK (sideload)

1. Download `AnyInk-<version>-android.apk` on the phone/tablet (or copy
   it over USB).
2. Tap the file. Android will ask permission to install apps from that
   source (browser/files app) the first time — allow it for this install.
   This is the normal "install from outside the Play Store" prompt; there
   is no Play Store listing.
3. Open AnyInk from the app drawer.

Notes:

- The APK is signed with the standard Android **debug key** (free, no
  certificate to buy). Android only accepts an update if it is signed
  with the same key as the installed copy. Builds from this repo's
  workflow use a fresh debug key per runner, so if an update refuses to
  install over the old version ("app not installed" /
  `INSTALL_FAILED_UPDATE_INCOMPATIBLE`), uninstall the old AnyInk first,
  then install the new APK. **Back up your annotated files / `.ink`
  projects before uninstalling** if they live in app-private storage.
- Which CPU architectures are included depends on the Android project's
  `RuntimeIdentifiers`. A universal APK installs on any modern device;
  an `android-arm64`-only APK covers almost all current phones/tablets
  but will not install on old 32-bit or x86 devices ("app not
  compatible" / parse errors usually mean this, or an Android version
  older than the app's minimum, currently Android 12 / API 31 (PDFium requirement)).

## Building from source (developers)

Prerequisites: the free [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
Nothing paid is required for any platform.

### Linux

```sh
# from the repo root
dotnet publish cross/AnyInk.Linux/AnyInk.Linux.csproj \
  -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=false -o publish/linux

# package as tar.gz + AppImage into dist/
bash cross/packaging/linux/package-linux.sh publish/linux 0.7.17 dist
```

`package-linux.sh` (see `cross/packaging/linux/`):

- finds the published executable (`AnyInk`, `AnyInk.Linux`, or `anyink`),
- copies the app icon from `Assets/icon.png` and rewrites
  `anyink.desktop`'s `Exec=` to the real executable name,
- builds `AnyInk-<version>-linux-x64.tar.gz`,
- assembles an AppDir (`AppRun` + desktop file + icon + `usr/bin/…`) and
  builds `AnyInk-<version>-linux-x64.AppImage` with
  [appimagetool](https://github.com/AppImage/appimagetool), downloading it
  once (free, from the AppImage project on GitHub) if it is not already
  present. Set `APPIMAGETOOL=/path/to/appimagetool` to use your own copy,
  `ICON_SRC=/path/to/icon.png` for a different icon, or `SKIP_APPIMAGE=1`
  to build only the tarball (e.g. offline).

For a quick local run without packaging, `dotnet run --project
cross/AnyInk.Linux` works on a Linux desktop.

### Android

```sh
# one-time: install the free Android workload (needs JDK 17 available)
dotnet workload install android

dotnet publish cross/AnyInk.Android/AnyInk.Android.csproj \
  -c Release -f net8.0-android34.0 \
  -p:AndroidPackageFormat=apk -p:EmbedAssembliesIntoApk=true

# the installable, debug-signed APK lands under:
#   cross/AnyInk.Android/bin/Release/net8.0-android34.0/**/ *-Signed.apk
```

Install it on a connected device with `adb install <file>.apk`, or copy
it to the device and tap it as described above. No keystore setup is
needed or wanted: with none configured, the build is debug-signed, which
is exactly what free direct distribution needs. (A Play Store release
would need a paid developer account and a release keystore — out of
scope by design.)

### CI / releases (`.github/workflows/cross.yml`)

- **Manual run** (`workflow_dispatch`, Actions tab → "Cross (Linux +
  Android)" → Run workflow): builds both platforms and uploads workflow
  artifacts `AnyInk-linux-x64` (tar.gz + AppImage) and `AnyInk-android`
  (APK). Use this to test packaging without cutting a release.
- **Tag run** (pushing a `v*` tag): same builds, and the files are also
  attached to the GitHub Release for that tag, alongside the Windows
  assets from `release.yml`. Whichever workflow creates the release
  first, the other uploads into it; neither overwrites the other's
  assets (`--clobber` only replaces same-named files).
- The workflow discovers each head's `.csproj` under
  `cross/AnyInk.Linux/` / `cross/AnyInk.Android/`, so it does not depend
  on the exact project file name.
- Android CI installs JDK 17 and runs `dotnet workload install android`
  on the free Ubuntu runner; no secrets or signing keys are configured.

Typical release flow: bump `<Version>` in `AnyInk.csproj`, commit, tag
`v<version>`, push the tag. Windows, Linux, and Android assets all land
on the same GitHub Release for direct download.

## Troubleshooting

| Symptom | Likely cause / fix |
| --- | --- |
| AppImage won't start, "FUSE" error | Install `libfuse2` (Debian/Ubuntu) or run with `--appimage-extract-and-run`. |
| AppImage/tarball app starts then exits, font/X11 library errors | Minimal system missing desktop libraries; install `libfontconfig1 libx11-6 libice6 libsm6` (Debian/Ubuntu names). |
| "Permission denied" running the AppImage or tarball executable | `chmod +x` the file first. |
| APK: "app not installed" when updating | Signing-key mismatch (debug key). Back up data, uninstall old version, install new APK. |
| APK: parse error / not compatible | Wrong CPU architecture build for the device, or Android version below the app's minimum. |
| Android blocks the install | Allow "install unknown apps" for the browser/files app you opened the APK from; this is expected for non-Play-Store installs. |
