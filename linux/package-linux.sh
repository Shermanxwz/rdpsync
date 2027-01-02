#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-only
# Build self-contained Linux x64 release packages (.tar.gz, .AppImage, .deb) + SHA-256 manifests.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
VERSION="${RDPSYNC_VERSION:-1.8.0}"
OUT_DIR="${1:-/tmp/rdpsync-linux-dist}"

mkdir -p "${OUT_DIR}"
OUT_DIR="$(cd "${OUT_DIR}" && pwd)"
STAGE_DIR="$(mktemp -d -t rdpsync-pkg-XXXXXXXX)"
trap 'rm -rf "${STAGE_DIR}"' EXIT

echo "[1/6] Ensuring verified stock scrcpy-server.jar (v5.1)..."
python3 - "${REPO_ROOT}" << 'PY'
import pathlib, runpy, sys
root = pathlib.Path(sys.argv[1])
target = root / "linux/RdpSync.Linux/obj/scrcpy/scrcpy-server.jar"
mod = runpy.run_path(str(root / "scripts/restore-scrcpy-server.py"))
mod["restore"](target)
PY

echo "[2/6] Building native FreeRDP 3 bridge (librdpsync_freerdp.so)..."
cmake -S "${SCRIPT_DIR}/RdpSync.Linux.Native" \
      -B "${SCRIPT_DIR}/RdpSync.Linux.Native/build" \
      -G Ninja \
      -DCMAKE_BUILD_TYPE=Release
cmake --build "${SCRIPT_DIR}/RdpSync.Linux.Native/build"
NATIVE_SO="${SCRIPT_DIR}/RdpSync.Linux.Native/build/librdpsync_freerdp.so"
test -f "${NATIVE_SO}"

echo "[3/6] Publishing self-contained .NET 8 Linux x64 desktop bundle..."
PUBLISH_DIR="${STAGE_DIR}/publish"
dotnet publish "${SCRIPT_DIR}/RdpSync.Linux/RdpSync.Linux.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:PublishSingleFile=false \
  -p:DebugType=None \
  -p:DebugSymbols=false \
  -o "${PUBLISH_DIR}"

cp -f "${NATIVE_SO}" "${PUBLISH_DIR}/librdpsync_freerdp.so"
chmod -R a+rX "${PUBLISH_DIR}"
chmod 0755 "${PUBLISH_DIR}/rdpsync-linux" "${PUBLISH_DIR}/librdpsync_freerdp.so"
find "${PUBLISH_DIR}" -maxdepth 1 \( -name "*.dll" -o -name "*.so" -o -name "createdump" \) -exec chmod 0755 {} +
ICON_SRC="${SCRIPT_DIR}/RdpSync.Linux/Assets/logo64.png"

DESKTOP_CONTENT="[Desktop Entry]
Type=Application
Version=1.0
Name=RdpSync
GenericName=Remote Desktop & Device Client
Comment=Unified native remote desktop client for RDP, SSH, SFTP, VNC, and Scrcpy
Exec=rdpsync %U
Icon=rdpsync
Terminal=false
Categories=Network;RemoteAccess;
StartupWMClass=rdpsync-linux
"

echo "[4/6] Packaging portable archive RdpSync-v${VERSION}-linux-x64-portable.tar.gz..."
PORTABLE_NAME="RdpSync-v${VERSION}-linux-x64"
PORTABLE_ROOT="${STAGE_DIR}/${PORTABLE_NAME}"
mkdir -p "${PORTABLE_ROOT}"
cp -a "${PUBLISH_DIR}/." "${PORTABLE_ROOT}/"
cp -f "${ICON_SRC}" "${PORTABLE_ROOT}/rdpsync.png"
printf '%s' "${DESKTOP_CONTENT}" > "${PORTABLE_ROOT}/rdpsync.desktop"

cat << 'LAUNCHER' > "${PORTABLE_ROOT}/rdpsync"
#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export LD_LIBRARY_PATH="${HERE}:${LD_LIBRARY_PATH:-}"
exec "${HERE}/rdpsync-linux" "$@"
LAUNCHER
chmod 0755 "${PORTABLE_ROOT}/rdpsync"

TAR_OUT="${OUT_DIR}/RdpSync-v${VERSION}-linux-x64-portable.tar.gz"
tar -C "${STAGE_DIR}" -czf "${TAR_OUT}" "${PORTABLE_NAME}"
(cd "${OUT_DIR}" && sha256sum "$(basename "${TAR_OUT}")" > "$(basename "${TAR_OUT}").sha256")

echo "[5/6] Packaging single-file RdpSync-v${VERSION}-linux-x64.AppImage..."
APPDIR="${STAGE_DIR}/RdpSync.AppDir"
mkdir -p "${APPDIR}/usr/bin" \
         "${APPDIR}/usr/lib/rdpsync" \
         "${APPDIR}/usr/share/applications" \
         "${APPDIR}/usr/share/icons/hicolor/64x64/apps"

cp -a "${PUBLISH_DIR}/." "${APPDIR}/usr/lib/rdpsync/"
cp -f "${ICON_SRC}" "${APPDIR}/rdpsync.png"
cp -f "${ICON_SRC}" "${APPDIR}/.DirIcon"
cp -f "${ICON_SRC}" "${APPDIR}/usr/share/icons/hicolor/64x64/apps/rdpsync.png"
printf '%s' "${DESKTOP_CONTENT}" > "${APPDIR}/rdpsync.desktop"
printf '%s' "${DESKTOP_CONTENT}" > "${APPDIR}/usr/share/applications/rdpsync.desktop"

cat << 'APPRUN' > "${APPDIR}/AppRun"
#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export LD_LIBRARY_PATH="${HERE}/usr/lib/rdpsync:${LD_LIBRARY_PATH:-}"
exec "${HERE}/usr/lib/rdpsync/rdpsync-linux" "$@"
APPRUN
chmod 0755 "${APPDIR}/AppRun"
ln -sf ../lib/rdpsync/rdpsync-linux "${APPDIR}/usr/bin/rdpsync"

APPIMAGE_OUT="${OUT_DIR}/RdpSync-v${VERSION}-linux-x64.AppImage"
TOOL_CACHE="/tmp/rdpsync-appimage-tools"
mkdir -p "${TOOL_CACHE}"

if command -v appimagetool >/dev/null 2>&1; then
  ARCH=x86_64 appimagetool --no-appstream "${APPDIR}" "${APPIMAGE_OUT}"
else
  APPIMAGETOOL_BIN="${TOOL_CACHE}/appimagetool-x86_64.AppImage"
  if [[ ! -x "${APPIMAGETOOL_BIN}" ]]; then
    curl -fsSL -L \
      -A "Mozilla/5.0 (compatible; RdpSyncPackaging/1.8.0)" \
      "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage" \
      -o "${APPIMAGETOOL_BIN}.tmp"
    chmod 0755 "${APPIMAGETOOL_BIN}.tmp"
    mv -f "${APPIMAGETOOL_BIN}.tmp" "${APPIMAGETOOL_BIN}"
  fi
  ARCH=x86_64 "${APPIMAGETOOL_BIN}" --appimage-extract-and-run --no-appstream "${APPDIR}" "${APPIMAGE_OUT}"
fi
chmod 0755 "${APPIMAGE_OUT}"
(cd "${OUT_DIR}" && sha256sum "$(basename "${APPIMAGE_OUT}")" > "$(basename "${APPIMAGE_OUT}").sha256")

echo "[6/6] Packaging Debian installer rdpsync_${VERSION}_amd64.deb..."
DEBROOT="${STAGE_DIR}/debroot"
mkdir -p "${DEBROOT}/DEBIAN" \
         "${DEBROOT}/usr/bin" \
         "${DEBROOT}/usr/lib/rdpsync" \
         "${DEBROOT}/usr/share/applications" \
         "${DEBROOT}/usr/share/icons/hicolor/64x64/apps"

cp -a "${PUBLISH_DIR}/." "${DEBROOT}/usr/lib/rdpsync/"
cp -f "${ICON_SRC}" "${DEBROOT}/usr/share/icons/hicolor/64x64/apps/rdpsync.png"
printf '%s' "${DESKTOP_CONTENT}" > "${DEBROOT}/usr/share/applications/rdpsync.desktop"

cat << 'DEBWRAP' > "${DEBROOT}/usr/bin/rdpsync"
#!/usr/bin/env bash
set -euo pipefail
export LD_LIBRARY_PATH="/usr/lib/rdpsync:${LD_LIBRARY_PATH:-}"
exec /usr/lib/rdpsync/rdpsync-linux "$@"
DEBWRAP
chmod 0755 "${DEBROOT}/usr/bin/rdpsync"

INSTALLED_KB="$(du -sk "${DEBROOT}/usr" | awk '{print $1}')"
cat << CONTROL > "${DEBROOT}/DEBIAN/control"
Package: rdpsync
Version: ${VERSION}
Section: net
Priority: optional
Architecture: amd64
Installed-Size: ${INSTALLED_KB}
Depends: libc6 (>= 2.35), libstdc++6, libssl3 | libssl3t64, libfreerdp3-3, libfreerdp-client3-3, libwinpr3-3, libx11-6, libfontconfig1, libsecret-1-0, ffmpeg
Recommends: adb, libpulse0
Maintainer: RdpSync Project <noreply@rdpsync.invalid>
Homepage: https://github.com/Shermanxwz/rdpsync
Description: Unified native Linux desktop client for RDP, SSH, SFTP, VNC, and Scrcpy
 RdpSync provides an embedded multi-tab remote access workbench supporting
 FreeRDP 3, SSH PTY terminal, SFTP dual-pane file explorer, RFB/VNC, Scrcpy 5.1
 low-latency Android mirroring, and non-truncating 8-file WebDAV sync.
CONTROL
chmod 0755 "${DEBROOT}/DEBIAN"
chmod 0644 "${DEBROOT}/DEBIAN/control"

DEB_OUT="${OUT_DIR}/rdpsync_${VERSION}_amd64.deb"
dpkg-deb --root-owner-group --build "${DEBROOT}" "${DEB_OUT}"
(cd "${OUT_DIR}" && sha256sum "$(basename "${DEB_OUT}")" > "$(basename "${DEB_OUT}").sha256")

(
  cd "${OUT_DIR}"
  sha256sum \
    "$(basename "${TAR_OUT}")" \
    "$(basename "${APPIMAGE_OUT}")" \
    "$(basename "${DEB_OUT}")" > SHA256SUMS.txt
)

echo "=== Linux Release Artifacts Ready in ${OUT_DIR} ==="
ls -lh "${OUT_DIR}"
cat "${OUT_DIR}/SHA256SUMS.txt"
