#!/usr/bin/env bash
# Build CSSH 1.2 with Mono on Linux/WSL. Requires mono-devel and curl.
#
# Supply-chain protection: the first successful build writes deps.sha256 (SHA-256 of the SSH.NET
# package and of every DLL that gets embedded) and nuget.exe.sha256 (SHA-256 of the nuget.exe used
# for restore). Later builds ABORT if any hash differs. Review both files once, then commit them.
# To accept a deliberate dependency update:
#   ALLOW_DEP_CHANGE=1 bash build-wsl.sh   (and review the new deps.sha256 diff)
# To download nuget.exe from another mirror, set NUGET_URL.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")" && pwd)"
PROJECT="$ROOT/ssh-vpn"
PACKAGES="$ROOT/packages"
OUT="$ROOT/out"
OBJ="$OUT/obj"
LOCK="$ROOT/deps.sha256"
NUGET_LOCK="$ROOT/nuget.exe.sha256"
NUGET_URL="${NUGET_URL:-https://dist.nuget.org/win-x86-commandline/latest/nuget.exe}"
SSHNET_VERSION="2026.0.0"

for cmd in mcs resgen mono curl sha256sum; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Missing dependency: $cmd"
    echo "On Debian/Ubuntu/WSL try: sudo apt update && sudo apt install -y mono-devel curl"
    exit 1
  fi
done

mkdir -p "$PACKAGES" "$OUT" "$OBJ"

# Package folder names differ between nuget versions (SSH.NET.2026.0.0 vs ssh.net/2026.0.0), so search for it.
find_sshnet() {
  find "$PACKAGES" -type f -ipath "*/ssh.net*/lib/net462/Renci.SshNet.dll" 2>/dev/null | head -n 1
}

# Downloads nuget.exe (if needed) and verifies it against nuget.exe.sha256. The first download
# creates that file: verify the hash independently, then commit it.
fetch_nuget() {
  if [ ! -f "$ROOT/nuget.exe" ]; then
    echo "Downloading nuget.exe from $NUGET_URL ..."
    curl -fsSL -o "$ROOT/nuget.exe" "$NUGET_URL"
  fi
  local sum want
  sum="$(sha256sum "$ROOT/nuget.exe" | cut -d' ' -f1)"
  if [ -f "$NUGET_LOCK" ]; then
    want="$(cut -d' ' -f1 "$NUGET_LOCK")"
    if [ "$sum" != "$want" ]; then
      echo "nuget.exe HASH MISMATCH (expected $want, got $sum)."
      if [ "${ALLOW_DEP_CHANGE:-0}" = "1" ]; then
        echo "ALLOW_DEP_CHANGE=1 set: updating nuget.exe.sha256. Review this change before committing!"
        printf '%s  nuget.exe\n' "$sum" > "$NUGET_LOCK"
      else
        echo "Delete nuget.exe and retry, or verify the new download and update nuget.exe.sha256."
        exit 4
      fi
    else
      echo "nuget.exe hash matches nuget.exe.sha256."
    fi
  else
    printf '%s  nuget.exe\n' "$sum" > "$NUGET_LOCK"
    echo "Created nuget.exe.sha256 (first download). Verify this hash independently, then commit this file."
  fi
}

SSH_DLL="$(find_sshnet)"
if [ -z "$SSH_DLL" ]; then
  echo "Restoring NuGet dependencies (internet access required)..."
  # The apt "nuget" package is too old for -DependencyVersion, so use nuget.exe through mono.
  fetch_nuget
  (cd "$ROOT" && mono nuget.exe install SSH.NET -Version "$SSHNET_VERSION" -DependencyVersion Lowest -OutputDirectory "$PACKAGES" -NonInteractive)
  SSH_DLL="$(find_sshnet)"
fi

if [ -z "$SSH_DLL" ]; then
  echo "Could not find SSH.NET net462 assembly. Check NuGet restore output."
  exit 2
fi

# Select framework-compatible dependency DLLs from restored packages and embed all of them.
DLLS=()
declare -A SEEN_DLLS
# Prefer .NET Framework assets, then compatible .NET Standard assets.
for tfm in net462 net461 netstandard2.0 netstandard1.6 netstandard1.3; do
  while IFS= read -r -d '' dll; do
    base="$(basename "$dll")"
    if [ -z "${SEEN_DLLS[$base]+x}" ]; then
      SEEN_DLLS[$base]=1
      DLLS+=("$dll")
    fi
  done < <(find "$PACKAGES" -type f -path "*/lib/$tfm/*.dll" -print0)
done

if [ "${#DLLS[@]}" -eq 0 ]; then
  echo "No net462 dependency DLLs found after restore."
  exit 2
fi

# ---- dependency hash lock ---------------------------------------------------------------
NEWLOCK="$OBJ/deps.sha256.new"
: > "$NEWLOCK"
while IFS= read -r -d '' pkg; do
  printf '%s  nupkg/%s\n' "$(sha256sum "$pkg" | cut -d' ' -f1)" "$(basename "$pkg")" >> "$NEWLOCK"
done < <(find "$PACKAGES" -type f -name '*.nupkg' -print0)
for dll in "${DLLS[@]}"; do
  printf '%s  dll/%s\n' "$(sha256sum "$dll" | cut -d' ' -f1)" "$(basename "$dll")" >> "$NEWLOCK"
done
sort -o "$NEWLOCK" "$NEWLOCK"

if [ -f "$LOCK" ]; then
  if ! diff -u "$LOCK" "$NEWLOCK" >/dev/null; then
    echo "DEPENDENCY HASH MISMATCH - the restored packages differ from deps.sha256:"
    diff -u "$LOCK" "$NEWLOCK" || true
    if [ "${ALLOW_DEP_CHANGE:-0}" = "1" ]; then
      echo "ALLOW_DEP_CHANGE=1 set: updating deps.sha256. Review this change before committing!"
      cp "$NEWLOCK" "$LOCK"
    else
      echo "Aborting. If you changed dependencies on purpose: ALLOW_DEP_CHANGE=1 bash build-wsl.sh"
      exit 3
    fi
  else
    echo "Dependency hashes match deps.sha256."
  fi
else
  cp "$NEWLOCK" "$LOCK"
  echo "Created deps.sha256 (first build). Verify the SSH.NET package hash against an independent source, then commit this file."
fi

# Build reference/resource arguments; the exact-name assembly resolver loads embedded dependencies.
REF_ARGS=()
RES_ARGS=()
for dll in "${DLLS[@]}"; do
  REF_ARGS+=("-r:$dll")
  base="$(basename "$dll")"
  RES_ARGS+=("-resource:$dll,$base")
done

resgen "$PROJECT/Form1.resx" "$OBJ/ssh_vpn.Form1.resources"
resgen "$PROJECT/SettingsForm.resx" "$OBJ/ssh_vpn.SettingsForm.resources"
resgen "$PROJECT/Properties/Resources.resx" "$OBJ/ssh_vpn.Properties.Resources.resources"

# Compile against the .NET Framework 4.6.2 reference assemblies (not Mono's own corlib), so APIs that
# do not exist on Windows (e.g. String.Trim(char)) fail at build time instead of at run time.
mcs -sdk:4.6.2-api -lib:/usr/lib/mono/4.6.2-api/Facades -target:winexe -langversion:latest -optimize+ -warn:4 -out:"$OUT/CSSH.exe" -win32icon:"$PROJECT/vpn-icon.ico" \
  -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Core.dll -r:System.Security.dll \
  -r:System.dll -r:System.Xml.dll "${REF_ARGS[@]}" \
  -resource:"$OBJ/ssh_vpn.Form1.resources" \
  -resource:"$OBJ/ssh_vpn.SettingsForm.resources" \
  -resource:"$OBJ/ssh_vpn.Properties.Resources.resources" \
  "${RES_ARGS[@]}" \
  "$PROJECT/Form1.cs" "$PROJECT/Form1.Designer.cs" "$PROJECT/GeoLookup.cs" "$PROJECT/HttpToSocksProxy.cs" \
  "$PROJECT/SettingsForm.cs" "$PROJECT/SettingsForm.Designer.cs" \
  "$PROJECT/PassphraseForm.cs" "$PROJECT/Secrets.cs" "$PROJECT/Program.cs" \
  "$PROJECT/Properties/AssemblyInfo.cs" "$PROJECT/Properties/Resources.Designer.cs" \
  "$PROJECT/Properties/Settings.Designer.cs"

rm -rf "$OBJ"
sha256sum "$OUT/CSSH.exe" | tee "$OUT/CSSH.exe.sha256"
echo "Build complete: $OUT/CSSH.exe"
echo "Dependency DLLs were embedded as resources; verify on a clean Windows machine before distribution."
echo "If deps.sha256 or nuget.exe.sha256 were just created/updated: review them and commit them."
