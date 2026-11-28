# CSSH

**A simple & modern SSH VPN client for Windows.**

CSSH turns any SSH server into a system-wide VPN. It opens a secure SSH tunnel, starts a local
SOCKS5 and HTTP proxy on your PC, and points the Windows proxy settings at them — so browsers and
other proxy-aware apps go through the tunnel with one click. It is a single small `CSSH.exe`: no
installer, no admin rights, no telemetry.

## 📥 Download

Download the latest version of CSSH from the link below.

**[⬇️ Download CSSH](https://github.com/hydra80a/CSSH/releases/latest)**

## ✨ Features

- **One-click connect** — SSH dynamic port forwarding with a local SOCKS5 proxy (`127.0.0.1:9001`)
  and an HTTP/CONNECT bridge (`127.0.0.1:9000`) for WinINet
- **Password, private key, or both** — supports encrypted keys and keyboard-interactive login
- **Kill switch** — if the tunnel drops, proxy-aware apps stay blocked until you decide
- **Server verification** — trust-on-first-use host key pinning; a changed host key blocks the
  connection (protects against man-in-the-middle)
- **Strong crypto by default** — optional *Strict crypto* mode drops weak/legacy SSH algorithms
- **Protected saved passwords** — encrypted with Windows DPAPI (current user + app entropy)
- **Crash-safe** — Windows proxy settings are restored even if CSSH was killed while connected
- **Optional exit-IP display** — shows your exit IP, country and flag through the tunnel (opt-in)
- **Single executable** — SSH.NET is embedded inside the exe

## 📸 Screenshots

<img width="317" height="328" alt="Screenshot (79)" src="https://github.com/user-attachments/assets/966b171a-c13d-4abb-90c5-63961aeeeda0" />
<img width="284" height="268" alt="Screenshot (78)" src="https://github.com/user-attachments/assets/ce098c18-b951-49a8-aeac-53cb06ae6f24" />

## 🔨 Build from source

### Visual Studio (Windows)

1. Open `ssh-vpn.sln` in Visual Studio
2. Restore NuGet packages (happens automatically on the first build)
3. Build the **Release** configuration → `ssh-vpn\bin\Release\CSSH.exe`

All SSH.NET dependency DLLs are embedded into `CSSH.exe` at build time, so the app stays a single file.
When building with Visual Studio, run `generate-embedded-deps.ps1` once after restoring NuGet packages
(CI runs it automatically).

### Mono (Linux / WSL)

```bash
sudo apt update && sudo apt install -y mono-devel curl
bash build-wsl.sh        # output: out/CSSH.exe
```

The build script restores **SSH.NET 2026.0.0** and embeds it (and its dependencies) into the exe.
To protect the supply chain, every downloaded artifact is SHA-256 locked:

| File | Locks |
|------|-------|
| `deps.sha256` | the SSH.NET package and every embedded DLL |
| `nuget.exe.sha256` | the `nuget.exe` used for restore |

On the first build these files are created — **verify them independently and commit them**. Later
builds abort if any hash changes. To accept a deliberate dependency update:

```bash
ALLOW_DEP_CHANGE=1 bash build-wsl.sh   # then review the lock-file diff before committing
```

## 🔒 Security notes

- Saved passwords are encrypted with **Windows DPAPI**: only the same Windows user on the same PC
  can decrypt them. Private-key passphrases are never stored.
- On first connect you are asked to verify the server fingerprint (TOFU). A later change of the
  server's host key blocks the connection. Manage pinned keys in *Settings*.
- **Kill switch limits:** it only affects apps that honor the Windows proxy setting. Apps that
  ignore the system proxy can still reach the internet directly.
- While connected, any local process can use the local proxies (`127.0.0.1:9000` / `9001`). They
  listen on loopback only, but treat the tunnel as shared with your user session.
- *Show IP + flag* contacts third-party services (ipwho.is, ipapi.co, flagcdn.com) through the
  tunnel. It is disabled by default.

## 🗂 Project structure

| Path | Purpose |
|------|---------|
| `ssh-vpn/Form1.cs` | Main window — connect/disconnect, kill switch, Windows proxy handling |
| `ssh-vpn/HttpToSocksProxy.cs` | Loopback HTTP→SOCKS5 bridge (for WinINet) |
| `ssh-vpn/GeoLookup.cs` | Optional exit-IP / country lookup through the tunnel |
| `ssh-vpn/Secrets.cs` | DPAPI password protection |
| `ssh-vpn/SettingsForm.cs` | Settings window |
| `ssh-vpn/PassphraseForm.cs` | Private-key passphrase prompt |
| `build-wsl.sh` | Mono/Linux build script with dependency hash locking |

## 📄 License

This project is licensed under the **GNU General Public License v3.0** — see the
[LICENSE](LICENSE) file for the full text.

---

<p align="center">
  Made with ❤️ by <a href="https://github.com/hydra80a">hydra80a</a>
</p>
