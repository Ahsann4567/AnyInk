#!/usr/bin/env bash
# Package the published AnyInk Linux build as:
#   AnyInk-<version>-linux-x64.tar.gz    (extract and run, no install)
#   AnyInk-<version>-linux-x64.AppImage  (single file, chmod +x and run)
#
# Usage:
#   package-linux.sh <publish-dir> <version> [output-dir]
#
# Example (from the repo root, after `dotnet publish` of the Linux head):
#   bash cross/packaging/linux/package-linux.sh publish/linux 0.7.17 dist
#
# Environment overrides:
#   APPIMAGETOOL   path to an existing appimagetool binary/AppImage.
#                  If unset, the script downloads the official x86_64
#                  appimagetool from the AppImage project on GitHub
#                  (free; no account needed) into a temp cache.
#   ICON_SRC       path to the PNG icon to bundle.
#                  Default: <repo-root>/Assets/icon.png (512x512).
#   SKIP_APPIMAGE  set to 1 to build only the tar.gz (e.g. offline).
set -euo pipefail

PUBLISH_DIR="${1:?usage: package-linux.sh <publish-dir> <version> [output-dir]}"
VERSION="${2:?usage: package-linux.sh <publish-dir> <version> [output-dir]}"
OUTPUT_DIR="${3:-dist}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../../.." && pwd)"
ICON_SRC="${ICON_SRC:-${REPO_ROOT}/Assets/icon.png}"
APP_NAME="AnyInk-${VERSION}-linux-x64"

if [[ ! -d "${PUBLISH_DIR}" ]]; then
    echo "error: publish directory not found: ${PUBLISH_DIR}" >&2
    exit 1
fi
if [[ ! -f "${ICON_SRC}" ]]; then
    echo "error: icon not found: ${ICON_SRC}" >&2
    echo "       set ICON_SRC to a PNG icon, or restore Assets/icon.png" >&2
    exit 1
fi

# --- Find the published executable -------------------------------------------
# The name follows the Linux head's AssemblyName; accept the known names.
EXE_NAME=""
for candidate in AnyInk AnyInk.Linux anyink; do
    if [[ -f "${PUBLISH_DIR}/${candidate}" ]]; then
        EXE_NAME="${candidate}"
        break
    fi
done
if [[ -z "${EXE_NAME}" ]]; then
    echo "error: no AnyInk executable found in ${PUBLISH_DIR}" >&2
    echo "       expected one of: AnyInk, AnyInk.Linux, anyink" >&2
    ls -la "${PUBLISH_DIR}" >&2 || true
    exit 1
fi
chmod +x "${PUBLISH_DIR}/${EXE_NAME}"
echo "Executable: ${EXE_NAME}"

mkdir -p "${OUTPUT_DIR}"
OUTPUT_DIR="$(cd "${OUTPUT_DIR}" && pwd)"

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "${WORK_DIR}"' EXIT

# --- Desktop file with the real executable name ------------------------------
# AppImage tooling expects Exec= to name a binary inside usr/bin, so rewrite
# the template's placeholder to whatever the publish actually produced.
DESKTOP_FILE="${WORK_DIR}/anyink.desktop"
sed "s|^Exec=.*|Exec=${EXE_NAME} %f|" "${SCRIPT_DIR}/anyink.desktop" > "${DESKTOP_FILE}"

# --- tar.gz -------------------------------------------------------------------
# Layout: AnyInk-<version>-linux-x64/ containing the self-contained publish
# output plus the desktop file and icon for optional menu integration.
TAR_STAGE="${WORK_DIR}/${APP_NAME}"
mkdir -p "${TAR_STAGE}"
cp -a "${PUBLISH_DIR}/." "${TAR_STAGE}/"
cp "${DESKTOP_FILE}" "${TAR_STAGE}/anyink.desktop"
cp "${ICON_SRC}" "${TAR_STAGE}/anyink.png"
# Never ship symbol files; they only bloat the download.
find "${TAR_STAGE}" -name '*.pdb' -delete

tar -czf "${OUTPUT_DIR}/${APP_NAME}.tar.gz" -C "${WORK_DIR}" "${APP_NAME}"
echo "Created ${OUTPUT_DIR}/${APP_NAME}.tar.gz"

# --- AppImage -----------------------------------------------------------------
if [[ "${SKIP_APPIMAGE:-0}" == "1" ]]; then
    echo "SKIP_APPIMAGE=1: skipping AppImage"
    exit 0
fi

# AppDir layout expected by appimagetool:
#   AppRun            entry point script (must be executable)
#   anyink.desktop    desktop entry (Icon=anyink, Exec=<exe>)
#   anyink.png        icon named after Icon= in the desktop file
#   .DirIcon          icon shown for the AppImage file itself
#   usr/bin/...       the self-contained publish output
APPDIR="${WORK_DIR}/AnyInk.AppDir"
mkdir -p "${APPDIR}/usr/bin"
cp -a "${PUBLISH_DIR}/." "${APPDIR}/usr/bin/"
find "${APPDIR}/usr/bin" -name '*.pdb' -delete
chmod +x "${APPDIR}/usr/bin/${EXE_NAME}"

cp "${SCRIPT_DIR}/AppRun" "${APPDIR}/AppRun"
chmod +x "${APPDIR}/AppRun"
cp "${DESKTOP_FILE}" "${APPDIR}/anyink.desktop"
cp "${ICON_SRC}" "${APPDIR}/anyink.png"
cp "${ICON_SRC}" "${APPDIR}/.DirIcon"

# Locate or download appimagetool (official AppImage project, free).
if [[ -n "${APPIMAGETOOL:-}" ]]; then
    if [[ ! -x "${APPIMAGETOOL}" ]]; then
        echo "error: APPIMAGETOOL is set but not executable: ${APPIMAGETOOL}" >&2
        exit 1
    fi
else
    CACHE_DIR="${XDG_CACHE_HOME:-${HOME}/.cache}/anyink-packaging"
    mkdir -p "${CACHE_DIR}"
    APPIMAGETOOL="${CACHE_DIR}/appimagetool-x86_64.AppImage"
    if [[ ! -x "${APPIMAGETOOL}" ]]; then
        echo "Downloading appimagetool (one-time, free)..."
        curl -fL --retry 3 -o "${APPIMAGETOOL}.tmp" \
            "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
        mv "${APPIMAGETOOL}.tmp" "${APPIMAGETOOL}"
        chmod +x "${APPIMAGETOOL}"
    fi
fi

# --appimage-extract-and-run avoids needing FUSE, which GitHub-hosted
# runners (and some user machines) do not provide.
echo "Building AppImage with ${APPIMAGETOOL} ..."
ARCH=x86_64 "${APPIMAGETOOL}" --appimage-extract-and-run \
    "${APPDIR}" "${OUTPUT_DIR}/${APP_NAME}.AppImage"
chmod +x "${OUTPUT_DIR}/${APP_NAME}.AppImage"
echo "Created ${OUTPUT_DIR}/${APP_NAME}.AppImage"

ls -lh "${OUTPUT_DIR}"
