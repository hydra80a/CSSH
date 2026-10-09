#!/usr/bin/env bash
# Build CSSH with Mono on Linux/WSL. Requires mono-devel, nuget, unzip and curl.
# SSH.NET 2026.0.0 includes fixes for the 2026 pre-authentication DoS advisory.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")" && pwd)"
PROJECT="$ROOT/ssh-vpn"
PACKAGES="$ROOT/packages"
OUT="$ROOT/out"
OBJ="$OUT/obj"

for cmd in mcs resgen nuget unzip; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Missing dependency: $cmd"
    echo "On Debian/Ubuntu/WSL try: sudo apt update && sudo apt install -y mono-devel nuget unzip"
    exit 1
  fi
done

mkdir -p "$PACKAGES" "$OUT" "$OBJ"
if [ ! -f "$PACKAGES/SSH.NET.2026.0.0/lib/net462/Renci.SshNet.dll" ]; then
  echo "Restoring NuGet dependencies (internet access required)..."
  (cd "$ROOT" && nuget install SSH.NET -Version 2026.0.0 -OutputDirectory "$PACKAGES" -NonInteractive)
fi

SSH_DIR="$PACKAGES/SSH.NET.2026.0.0/lib/net462"
if [ ! -f "$SSH_DIR/Renci.SshNet.dll" ]; then
  echo "Could not find SSH.NET net462 assembly. Check NuGet restore output."
  exit 2
fi

# Select framework-compatible dependency DLLs from restored packages and embed all of them.
DLLS=()
declare -A SEEN_DLLS
# Prefer .NET Framework assets, then compatible .NET Standard assets.
# System.Memory and related transitive assemblies may only be shipped in netstandard2.0.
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

# Build reference/resource arguments; assembly resolver loads embedded dependencies.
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

mcs -target:winexe -langversion:latest -out:"$OUT/CSSH.exe" -win32icon:"$PROJECT/vpn-icon.ico" \
  -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Core.dll -r:System.Security.dll \
  -r:System.dll -r:System.Xml.dll "${REF_ARGS[@]}" \
  -resource:"$OBJ/ssh_vpn.Form1.resources" \
  -resource:"$OBJ/ssh_vpn.SettingsForm.resources" \
  -resource:"$OBJ/ssh_vpn.Properties.Resources.resources" \
  "${RES_ARGS[@]}" \
  "$PROJECT/Form1.cs" "$PROJECT/Form1.Designer.cs" "$PROJECT/HttpToSocksProxy.cs" \
  "$PROJECT/SettingsForm.cs" "$PROJECT/SettingsForm.Designer.cs" \
  "$PROJECT/PassphraseForm.cs" "$PROJECT/Secrets.cs" "$PROJECT/Program.cs" \
  "$PROJECT/Properties/AssemblyInfo.cs" "$PROJECT/Properties/Resources.Designer.cs" \
  "$PROJECT/Properties/Settings.Designer.cs"

rm -rf "$OBJ"
sha256sum "$OUT/CSSH.exe" | tee "$OUT/CSSH.exe.sha256"
echo "Build complete: $OUT/CSSH.exe"
echo "Dependency DLLs were embedded as resources; verify on a clean Windows machine before distribution."
