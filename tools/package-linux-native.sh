#!/usr/bin/env bash
# Build native Linux GUI + daemon packages from one clean source commit.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version="${GLIDE_PACKAGE_VERSION:-1.1.0}"
case "$version" in
  *[!0-9.]*|.*|*.) echo "Invalid numeric package version" >&2; exit 2 ;;
esac
if [[ -n "$(git -C "$repo" status --porcelain)" ]]; then
  echo "Refusing to package a dirty working tree; commit the implementation first." >&2
  exit 2
fi
for command in dotnet tar dpkg-deb rpmbuild rpm2cpio cpio sha256sum cmp; do
  command -v "$command" >/dev/null || { echo "Missing packaging tool: $command" >&2; exit 2; }
done

case "$(uname -m)" in
  x86_64) native_rid=linux-x64 ;;
  aarch64|arm64) native_rid=linux-arm64 ;;
  *) echo "Unsupported native Linux architecture" >&2; exit 2 ;;
esac
if [[ "$#" -eq 0 ]]; then set -- "$native_rid"; fi
for rid in "$@"; do
  [[ "$rid" == "$native_rid" ]] || {
    echo "Build $rid packages on a matching native runner; this host is $native_rid." >&2
    exit 2
  }
done

commit="$(git -C "$repo" rev-parse HEAD)"
run_id="$(date -u +%Y%m%dT%H%M%SZ)"
out="$repo/build/distributions/runs/${commit}-${run_id}/linux"
mkdir -p "$out"
work="$(mktemp -d "${TMPDIR:-/tmp}/linux-package.XXXXXXXX")"
trap 'rm -rf -- "$work"' EXIT

for rid in "$@"; do
  case "$rid" in
    linux-x64) deb_arch=amd64; rpm_arch=x86_64 ;;
    linux-arm64) deb_arch=arm64; rpm_arch=aarch64 ;;
    *) echo "Unsupported Linux runtime: $rid" >&2; exit 2 ;;
  esac

  gui="$work/$rid/gui"
  daemon="$work/$rid/daemon"
  root="$work/$rid/root"
  mkdir -p "$gui" "$daemon" "$root/usr/lib/glide/desktop" \
    "$root/usr/lib/glide/daemon" "$root/usr/bin" \
    "$root/usr/share/applications" \
    "$root/usr/lib/systemd/user" \
    "$root/usr/lib/firewalld/services" \
    "$root/usr/share/glide" \
    "$root/etc/ufw/applications.d" \
    "$root/DEBIAN"

  dotnet publish "$repo/desktop/linux/Glide.Linux.UI/Glide.Linux.UI.csproj" \
    -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=true -p:Version="$version" -o "$gui"
  dotnet publish "$repo/desktop/src/Glide.App/Glide.App.csproj" \
    -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=true -p:Version="$version" -o "$daemon"
  test -s "$gui/Glide.Linux.UI" && test -s "$daemon/Glide.App" || {
    echo "A required Linux executable is missing" >&2; exit 1;
  }

  cp -a "$gui/." "$root/usr/lib/glide/desktop/"
  cp -a "$daemon/." "$root/usr/lib/glide/daemon/"
  printf '%s\n' "$commit" > "$root/usr/lib/glide/SOURCE_COMMIT"
  chmod 0755 "$root/usr/lib/glide/desktop/Glide.Linux.UI" \
    "$root/usr/lib/glide/daemon/Glide.App"
  ln -s ../lib/glide/desktop/Glide.Linux.UI "$root/usr/bin/glide-desktop"
  ln -s ../lib/glide/daemon/Glide.App "$root/usr/bin/glide"
  # GNOME matches the desktop-file ID to the window's glide-desktop WM_CLASS.
  install -m 0644 "$repo/desktop/linux/glide.desktop" \
    "$root/usr/share/applications/glide-desktop.desktop"
  install -m 0644 "$repo/desktop/linux/glide.service" \
    "$root/usr/lib/systemd/user/glide.service"
  install -m 0644 "$repo/desktop/linux/firewall/glide.xml" \
    "$root/usr/lib/firewalld/services/glide.xml"
  install -m 0644 "$repo/desktop/linux/firewall/glide-ufw" \
    "$root/usr/share/glide/ufw-glide"
  install -m 0644 "$repo/desktop/linux/firewall/glide-ufw" \
    "$root/etc/ufw/applications.d/glide"
  for size in 16 32 64 128 256 512; do
    mkdir -p "$root/usr/share/icons/hicolor/${size}x${size}/apps"
    install -m 0644 "$repo/assets/platforms/desktop/glide-${size}.png" \
      "$root/usr/share/icons/hicolor/${size}x${size}/apps/dev.glide.app.png"
  done

  # Detect libicu dependency (libicu78 on Ubuntu 26.04+, libicu74 on Ubuntu 24.04).
  deb_icu="libicu78 | libicu74"
  if [[ -n "${GLIDE_DEB_ICU_DEP:-}" ]]; then
    deb_icu="$GLIDE_DEB_ICU_DEP"
  elif [[ -f /etc/os-release ]]; then
    # shellcheck disable=SC1091
    . /etc/os-release
    if [[ "${VERSION_ID:-}" == "26.04"* ]]; then
      deb_icu="libicu78"
    fi
  fi

  installed_kb="$(du -sk "$root/usr" | cut -f1)"

  cat > "$root/DEBIAN/control" <<EOF
Package: glide
Version: $version
Section: net
Priority: optional
Architecture: $deb_arch
Maintainer: Glide Developers
Installed-Size: $installed_kb
Depends: ca-certificates, libc6, libgcc-s1, libgssapi-krb5-2, $deb_icu, libssl3t64, libstdc++6, tzdata, zlib1g, libx11-6, libice6, libsm6, libfontconfig1, xdg-utils
Recommends: network-manager, polkitd | policykit-1
Description: Glide native local file sharing
 Offline authenticated file transfers with a desktop GUI and optional daemon.
EOF

  printf '%s\n' '/etc/ufw/applications.d/glide' > "$root/DEBIAN/conffiles"

  cat > "$root/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
  firewall-cmd --reload >/dev/null 2>&1 || true
  firewall-cmd --zone=nm-shared --add-port=42424/tcp --permanent >/dev/null 2>&1 || true
  firewall-cmd --zone=nm-shared --add-port=45848/udp --permanent >/dev/null 2>&1 || true
  firewall-cmd --zone=nm-shared --add-port=5353/udp --permanent >/dev/null 2>&1 || true
  firewall-cmd --reload >/dev/null 2>&1 || true
fi
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -qi 'Status: active'; then
  ufw allow Glide >/dev/null 2>&1 || true
fi
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || true
fi
exit 0
EOF
  chmod 0755 "$root/DEBIAN/postinst"

  cat > "$root/DEBIAN/postrm" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = "remove" ] || [ "$1" = "purge" ]; then
  if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
    firewall-cmd --zone=nm-shared --remove-port=42424/tcp --permanent >/dev/null 2>&1 || true
    firewall-cmd --zone=nm-shared --remove-port=45848/udp --permanent >/dev/null 2>&1 || true
    firewall-cmd --reload >/dev/null 2>&1 || true
  fi
  if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
  fi
  if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || true
  fi
fi
exit 0
EOF
  chmod 0755 "$root/DEBIAN/postrm"

  portable="$out/glide-${version}-${rid}.tar.gz"
  deb="$out/glide_${version}_${deb_arch}.deb"
  rpm="$out/glide-${version}-1.${rpm_arch}.rpm"
  tar -czf "$portable" -C "$root" usr
  dpkg-deb --root-owner-group --build "$root" "$deb"

  rpm_top="$work/$rid/rpm"
  mkdir -p "$rpm_top"/{BUILD,BUILDROOT,RPMS,SOURCES,SPECS,SRPMS}
  spec="$rpm_top/SPECS/glide.spec"
  cat > "$spec" <<EOF
# These are already-published .NET bundles. RPM post-processing must not strip
# or otherwise rewrite their appended managed payloads.
%global __os_install_post %{nil}
%global _build_id_links none
Name: glide
Version: $version
Release: 1
Summary: Native local file sharing
License: LicenseRef-Glide
BuildArch: $rpm_arch
AutoReqProv: no
Requires: ca-certificates, glibc, libgcc, krb5-libs, libicu, openssl-libs, libstdc++, tzdata, zlib, libX11, libICE, libSM, fontconfig, xdg-utils

%description
Glide offline authenticated local file sharing GUI and daemon.

%install
mkdir -p %{buildroot}
cp -a "$root/usr" %{buildroot}/

%files
/usr/lib/glide
/usr/bin/glide
/usr/bin/glide-desktop
/usr/share/applications/glide-desktop.desktop
/usr/share/icons/hicolor/*/apps/dev.glide.app.png
/usr/lib/systemd/user/glide.service
/usr/lib/firewalld/services/glide.xml
/usr/share/glide/ufw-glide

%post
if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
  firewall-cmd --reload >/dev/null 2>&1 || true
  firewall-cmd --zone=nm-shared --add-port=42424/tcp --permanent >/dev/null 2>&1 || true
  firewall-cmd --zone=nm-shared --add-port=45848/udp --permanent >/dev/null 2>&1 || true
  firewall-cmd --zone=nm-shared --add-port=5353/udp --permanent >/dev/null 2>&1 || true
  firewall-cmd --reload >/dev/null 2>&1 || true
fi
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -qi 'Status: active'; then
  ufw allow Glide >/dev/null 2>&1 || true
fi
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || true
fi

%postun
if [ "\$1" -eq 0 ]; then
  if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
    firewall-cmd --zone=nm-shared --remove-port=42424/tcp --permanent >/dev/null 2>&1 || true
    firewall-cmd --zone=nm-shared --remove-port=45848/udp --permanent >/dev/null 2>&1 || true
    firewall-cmd --reload >/dev/null 2>&1 || true
  fi
  if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
  fi
  if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || true
  fi
fi
EOF
  rpmbuild -bb --define "_topdir $rpm_top" --target "$rpm_arch" "$spec"
  cp "$rpm_top/RPMS/$rpm_arch/glide-${version}-1.${rpm_arch}.rpm" "$rpm"

  # Universal self-extracting installer built from the same portable payload.
  installer="$out/glide-${version}-${rid}-installer.run"
  bash "$repo/desktop/linux/installer/make-installer.sh" "$portable" "$installer" \
    "$version" "$commit" "$rpm_arch"

  # Check the packaged executable bytes against the compiler output before
  # generating a manifest. This inspects payloads; it does not install packages.
  for format in portable deb rpm; do
    extracted="$work/$rid/extracted-$format"
    mkdir -p "$extracted"
    case "$format" in
      portable) tar -xzf "$portable" -C "$extracted" ;;
      deb) dpkg-deb --extract "$deb" "$extracted" ;;
      rpm) (cd "$extracted" && rpm2cpio "$rpm" | cpio -idm --quiet) ;;
    esac
    cmp "$gui/Glide.Linux.UI" "$extracted/usr/lib/glide/desktop/Glide.Linux.UI"
    cmp "$daemon/Glide.App" "$extracted/usr/lib/glide/daemon/Glide.App"
    grep -Fq 'StartupWMClass=glide-desktop' \
      "$extracted/usr/share/applications/glide-desktop.desktop"
    grep -Fq 'Icon=/usr/share/icons/hicolor/128x128/apps/dev.glide.app.png' \
      "$extracted/usr/share/applications/glide-desktop.desktop"
    test -s "$extracted/usr/share/icons/hicolor/128x128/apps/dev.glide.app.png"
    test -s "$extracted/usr/lib/firewalld/services/glide.xml"
    test -s "$extracted/usr/share/glide/ufw-glide"
  done

  # The installer's embedded payload must match the portable archive, and the
  # installer must complete a sandboxed install/upgrade/uninstall cycle.
  "$installer" --verify
  installer_extract="$work/$rid/extracted-installer"
  "$installer" --extract "$installer_extract" >/dev/null
  cmp "$gui/Glide.Linux.UI" "$installer_extract/usr/lib/glide/desktop/Glide.Linux.UI"
  cmp "$daemon/Glide.App" "$installer_extract/usr/lib/glide/daemon/Glide.App"
  test -s "$installer_extract/usr/lib/firewalld/services/glide.xml"
  test -s "$installer_extract/usr/share/glide/ufw-glide"
  bash "$repo/tools/test-linux-installer.sh" "$installer"

  for artifact in "$portable" "$deb" "$rpm" "$installer"; do test -s "$artifact"; done
  (cd "$out" && sha256sum "$(basename "$portable")" "$(basename "$deb")" "$(basename "$rpm")" \
    "$(basename "$installer")") > "$out/SHA256SUMS-${rid}.txt"
done

cat > "$out/BUILD-MANIFEST.txt" <<EOF
source_commit=$commit
build_utc=$run_id
dotnet_sdk=$(dotnet --version)
build_arch=$(uname -m)
build_os=$(uname -sr)
rpm_version=$(rpmbuild --version)
package_version=$version
runtimes=$*
signing_status=unsigned_development
EOF
echo "Linux packages built from $commit in $out"
