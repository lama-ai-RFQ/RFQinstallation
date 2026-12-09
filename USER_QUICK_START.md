# RFQ Application — Windows Quick Start

## Before you start

- Windows 10 or 11, 64-bit, with administrator rights on the PC.
- About 40 GB free on a local drive (the AI model alone is about 30 GB). Don't install into a
  OneDrive or other synced folder.
- Your license key from Scint.
- Internet access to `license-api.scint.ai` and `downloads.scint.ai` on HTTPS (port 443). The full
  allowlist is `NETWORK_REQUIREMENTS.md` in the RFQautomation repository; ask Scint for a copy.

No GitHub account or token is needed.

## Install

1. Download `https://downloads.scint.ai/public/windows/ScintSetup.exe` and run it. Windows asks
   for administrator approval.
2. **Activate your license:** enter the license key.
3. **Choose how RFQ Application should run:**
   - *Runs in the background (Windows service)*, recommended: starts with Windows and keeps
     running, so people on other computers can use it. It needs the password of the Windows
     account the service runs as.
   - *Runs only while it is open*: for a single user on this PC.
4. **Create a Settings password.** It protects the Settings page and the updater's remote page.
   Use *Generate a secure password* and store it in your password manager: there is no default
   password.
5. Choose the install folder (default `C:\Program Files\RFQ Application`) and whether to add a
   desktop shortcut, check the summary, and install. The first installation downloads about 30 GB,
   so it can take a while.
6. On the last page, keep *Launch RFQ Application* ticked. The app opens in your browser at
   `https://localhost:8000`. Other PCs use `https://<this-pc-name>:8000`.

### Install without the wizard

For a scripted install (a remote shell, a deployment tool), give the wizard's answers as options
from an administrator PowerShell:

```powershell
$p = Start-Process .\ScintSetup.exe -Wait -PassThru -NoNewWindow -ArgumentList `
  '--unattended', '--license-key-file', 'C:\setup\license.txt', '--settings-password-file', 'C:\setup\settings-password.txt'
$p.ExitCode   # 0 installed, 1 failed (the reason and the log's path are printed), 2 wrong options
```

- `--license-key-file`: the license file as you received it. `--settings-password-file`: a file
  holding only the Settings password. Both are read from files so they never appear in the
  process list; delete or protect the files afterwards.
- It installs RFQ Application as a Windows service running as Local System, keeps its passwords
  in the install folder's `.env`, and does not open a browser.
- Options: `--install-path <folder>`, `--mode service|standalone`, `--update-channel <channel>`,
  `--server-url <url>`, `--no-desktop-shortcut`, `--no-network-access` (leave the firewall
  closed), `--stop-running-processes` (stop programs holding install files instead of failing).
  `ScintSetup.exe --unattended` alone prints them all.

## Updates

The app checks for updates on its own. Install them from **Settings → System → Updates**, or turn
on Automatic Updates there. Updates come from `downloads.scint.ai`.

## Repair and passwords

Run `ScintSetup.exe` again and choose **Repair**. Repair replaces the application files and the
updater and keeps your `.env` settings, stored passwords, encryption key and database. On the
Repair page:

- **View or Reset Passwords** shows or resets the Settings password and the database passwords.
- **Copy Diagnostics** copies a report to send to Scint support.

## When something goes wrong

| Problem | What to do |
| --- | --- |
| Setup fails | Read the installer log in `C:\ProgramData\RFQ Application Setup\installer.log` (or `%LOCALAPPDATA%\RFQ Application Setup\` if that folder can't be written). Use **Copy Diagnostics** on the Repair page. |
| License or download errors | Check HTTPS access to `license-api.scint.ai` and `downloads.scint.ai`, and that no proxy inspects TLS on those hosts. |
| The app won't open | Check the services `RFQapplication`, `RFQUpdaterService` and `RFQPostgreSQL` in `services.msc`, and the logs in `<install folder>\logs`. Then run Repair. |
| Other PCs can't connect, or can't sign in to email | Allow inbound TCP 8000, 8502 and 8503 on this PC. The installer's rule `RFQ-Application-HTTPS` does this when network access is on; Repair adds 8502 and 8503 to an older rule. |
| Settings says there is no Settings password, or it can't be read | Sign in as an admin, or run Repair and use **View or Reset Passwords**. |
| "Too many wrong passwords" | Wait 15 minutes; five wrong tries lock that browser out for 15 minutes. |

## Uninstall

Use **Settings → Apps → RFQ Application → Uninstall** in Windows. Uninstall removes the
application and stops its database. Your settings, documents and database files stay in the
install folder unless you tick *Also delete the database and all its data*.
It also frees this computer's license so you can install on another one. If the license
server can't be reached, it says so: then ask Scint to free the device.
