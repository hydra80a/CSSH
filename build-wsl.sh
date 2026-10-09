#!/usr/bin/env bash
# Builds a single-file ssh-vpn.exe (Renci.SshNet.dll is embedded inside it) using Mono.
# Run inside WSL / Linux:   bash build-wsl.sh
# Result: out/ssh-vpn.exe  (copy only this file to Windows)
set -e
cd "$(dirname "$0")/ssh-vpn"

if ! command -v mcs >/dev/null || ! command -v resgen >/dev/null; then
  echo "Mono is missing. Install it with:  sudo apt update && sudo apt install -y mono-devel"
  exit 1
fi

OUT=../out
SSH_DLL=../packages/SSH.NET.2020.0.2/lib/net40/Renci.SshNet.dll
mkdir -p "$OUT/obj"

resgen Form1.resx                "$OUT/obj/ssh_vpn.Form1.resources"
resgen SettingsForm.resx         "$OUT/obj/ssh_vpn.SettingsForm.resources"
resgen Properties/Resources.resx "$OUT/obj/ssh_vpn.Properties.Resources.resources"

mcs -target:winexe -out:"$OUT/ssh-vpn.exe" -win32icon:vpn-icon.ico \
  -r:"$SSH_DLL" -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Core.dll -r:System.Security.dll \
  -resource:"$OUT/obj/ssh_vpn.Form1.resources" \
  -resource:"$OUT/obj/ssh_vpn.SettingsForm.resources" \
  -resource:"$OUT/obj/ssh_vpn.Properties.Resources.resources" \
  -resource:"$SSH_DLL",Renci.SshNet.dll \
  Form1.cs Form1.Designer.cs SettingsForm.cs SettingsForm.Designer.cs PassphraseForm.cs Secrets.cs Program.cs \
  Properties/AssemblyInfo.cs Properties/Resources.Designer.cs Properties/Settings.Designer.cs

rm -rf "$OUT/obj"
echo
echo "Built: $(cd "$OUT" && pwd)/ssh-vpn.exe"
