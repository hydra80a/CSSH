## Description :
A program to use the SSH protocol as a VPN. It starts an SSH session with a dynamic (SOCKS5) forward on `127.0.0.1:9000` and sets it as the Windows proxy.

Project page: https://github.com/hydra80a/CSSH

## What is new in 3.0.0 :
- **Two login methods** (Settings -> *Login with*): **Password** or **Private key**. Choose one and fill only that field.
- **Single file:** `Renci.SshNet.dll` is embedded inside `ssh-vpn.exe`, so you only need to copy the exe.
- **Safer password storage:** the password is encrypted with Windows DPAPI (only your Windows user can read it) and the box is masked. Old plain-text passwords are accepted and re-saved encrypted.
- **Host key verification:** on the first connection you confirm the server fingerprint (`SHA256:...`). If it changes later, the connection is blocked.
- If the private key is encrypted, a passphrase prompt appears (the passphrase is never saved).
- Startup/runtime errors are shown in a message box and saved to `%TEMP%\ssh-vpn-error.log`.
- The GitHub button opens https://github.com/hydra80a/CSSH.

## Set up key login (recommended) :
1. On your Windows PC (PowerShell):
   ```
   ssh-keygen -t ed25519
   ```
   Leave the passphrase empty (see the key table below) and keep `id_ed25519` private.
2. Install the **public** key on the server (use your SSH port):
   ```
   type $env:USERPROFILE\.ssh\id_ed25519.pub | ssh -p 8443 user@server_ip "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys && chmod 700 ~/.ssh && chmod 600 ~/.ssh/authorized_keys"
   ```
3. In the app: *Settings* -> IP, port, username -> *Private key* -> pick `id_ed25519` -> *Save* -> *Connect*.
4. When key login works, you can disable password login on the server (`PasswordAuthentication no` in `/etc/ssh/sshd_config`, then `sudo systemctl restart ssh`).

### Key type note (SSH.NET 2020.0.2, bundled) :
Tested with this exact library against OpenSSH 9.6:

| Key | Result |
| --- | --- |
| ed25519, no passphrase | works |
| ed25519 with passphrase (new OpenSSH format) | not supported by this library |
| RSA | library only signs with legacy `ssh-rsa` (SHA-1); OpenSSH 8.8+ rejects it by default |
| ECDSA | not supported |

For passphrase-protected or RSA keys, update the `SSH.NET` NuGet package to a current version (Visual Studio -> Manage NuGet Packages -> Updates) and target .NET Framework 4.8. The passphrase dialog is already in the app. Rebuild and test after updating.

## Build :
**Visual Studio:** open `ssh-vpn.sln` and build (Release). Output: `ssh-vpn\bin\Release\ssh-vpn.exe` (single file, the DLL is embedded).

**WSL / Linux (Mono):**
```
sudo apt update && sudo apt install -y mono-devel
bash build-wsl.sh
```
Output: `out/ssh-vpn.exe`. Copy only this file to Windows.

Note for developers: Mono's class library has extra overloads that do not exist in .NET Framework (for example `string.TrimEnd(char)`); code compiled with Mono must not use them or it fails on Windows with "Method not found".

## Screenshots (older version) :
<img width="278" height="225" alt="Screenshot (69)" src="https://github.com/user-attachments/assets/8a56653b-2908-4636-a0c3-3eccac978780" />
<img width="275" height="246" alt="Screenshot (68)" src="https://github.com/user-attachments/assets/5d1a636a-ef52-4b58-848c-0c6f9dee7bfb" />


## Credits :
Based on the original project https://github.com/omidmousavi/CSharp-SSH-VPN

## How to buy server :
https://github.com/iranxray/hope/blob/main/buy-server.md

## Learn more about filtering...
https://github.com/iranxray/hope
