# Gemini Tunnel Manager

Windows tray app for company Gemini seat tunnels and per-user Antigravity setup on Linux clusters.

## Download

Download the Windows x64 ZIP from the [GitHub Releases page](https://github.com/mtkresearch/gemini-tunnel-manager/releases/latest). Extract the entire ZIP.

- Double-click Install.cmd for a per-user installation and Start menu shortcut.
- Double-click Start.cmd to run from the extracted folder in portable mode.
- Release downloads contain prebuilt executables. Source checkouts build locally with the Windows .NET Framework compiler.
- On first launch, configure your own approved Gemini Enterprise URL and SSH targets in Settings.
- Authorized cluster SSH access, a Gemini Enterprise account, Windows OpenSSH Client, .NET Framework 4.8 and Google Chrome are required.
- Published binaries are unsigned. Managed Windows environments may require your organization's normal approval/signing process.

Each release includes SHA256SUMS for the ZIP and a per-file release manifest. The installer verifies the manifest before preparing downloaded scripts or copying files. It preserves existing local connection settings during updates.

## Screenshots

The monitor shows each cluster's connection health, SSH probe latency, connected duration and server status, with independent tunnel controls.

![Gemini Tunnel Manager with three running cluster connections](https://raw.githubusercontent.com/mtkresearch/gemini-tunnel-manager/main/docs/screenshots/monitor.png)

<details>
<summary>Troubleshooting and connection settings</summary>

Per-cluster troubleshooting keeps diagnostic output beside the connection controls.

![Per-cluster troubleshooting with an example SSH connection failure](https://raw.githubusercontent.com/mtkresearch/gemini-tunnel-manager/main/docs/screenshots/troubleshooting.png)

Settings let each team member configure their own SSH targets, Gemini URL and dedicated Chrome profile.

![Connection settings with example SSH aliases and a generic Chrome profile path](https://raw.githubusercontent.com/mtkresearch/gemini-tunnel-manager/main/docs/screenshots/settings.png)

App and CLI updates are managed in one window, with independent cluster actions and a visible automatic-check preference.

![App and per-cluster Antigravity CLI update checking with preview versions](https://raw.githubusercontent.com/mtkresearch/gemini-tunnel-manager/main/docs/screenshots/updates.png)

</details>

Screenshots use preview data. Hostnames, versions, timing values and diagnostics are examples; no personal credentials or private network addresses are shown.

## Install from source

1. Clone this repository, or extract a company-approved source release.
2. Double-click Install.cmd. A source checkout builds locally and installs for the current user under %LOCALAPPDATA%\GeminiTunnelManager. Administrator privileges are unnecessary.
3. Open Gemini Tunnel Manager from the Start menu and review Settings.

Requirements are Windows x64, .NET Framework 4.8, the Windows OpenSSH Client, Windows tar, and Google Chrome. Cluster access must be authorized and reachable through the company network/VPN.

SSH targets default to colglx1200, colglx2002 and colglx2003. Set each entry to your own SSH alias or username@hostname. Existing SSH config supplies keys, ports and ProxyJump settings. Verify a new host's fingerprint through your normal SSH terminal before using background connections.

## Daily use

- Each cluster has a connection panel with Start, Stop and Restart controls, live SSH probe latency, connected duration and Antigravity status.
- Setup server installs or updates the per-user Antigravity program, checks Node and the CLI, and verifies Gemini login after starting the tunnel.
- Check server refreshes installation, CLI, tunnel and Gemini sign-in status. The Activity and Troubleshooting views retain separate output for the selected cluster.
- Troubleshoot checks the laptop browser, SSH, the reverse listener and server status.
- Sign in opens the dedicated Chrome profile for your company Google sign-in. Complete any MFA yourself.
- Closing or minimizing the monitor hides it to the system tray. Use tray Quit to stop managed tunnels.
- Reopening the executable brings the existing monitor forward.

One dedicated Chrome profile is shared by the cluster tunnels. Changing or restarting that browser affects their Gemini connection. Coding sessions are launched by the user.

## Updates

Open **Updates** in the monitor or tray menu. App and per-cluster Antigravity CLI versions are checked shortly after startup and every six hours. **Check now** refreshes them manually. A tray notification and the monitor's Updates indicator announce new versions once per version. Disable automatic checks in the Updates window if preferred. Failed checks retry after 30 minutes and show their errors; they never install anything automatically.

**App updates:** choose **Install update**. The app downloads the latest stable release from this GitHub repository, verifies its SHA256 and per-file manifest, and asks before restarting. Only application files are replaced. Connection settings, saved Windows credentials, Chrome profile, logs and user data are preserved. Previously running tunnels reconnect; stopped tunnels stay stopped. Program-file backups and update logs are retained under `%LOCALAPPDATA%\GeminiTunnelManagerUpdates`. Failed file replacement rolls back the program files and attempts to reopen the previous app.

**CLI updates:** the Updates table shows Installed and Latest for each cluster. Choose **Update CLI** on that cluster to install the exact version shown. The official Antigravity manifest and SHA512 checksum are verified, a backup is retained under `~/.cache/gemini-tunnel-manager/cli-backups`, and only `~/.local/bin/agy` is atomically replaced. Login files, project files and the `agi` wrapper are preserved. Running sessions keep the previous binary; start a new session to use the new version. A changed upstream manifest requires a fresh check. Use Setup server first if the CLI is not installed.

Users of v1.1.0 or earlier need to install an update-enabled Windows release once; those versions do not contain the updater. Source builds should use the packaged installer for in-app updates. Network checks use the Windows HTTPS/certificate/proxy policy and ordinary authorized SSH access; update failures never disable certificate or host-key verification.

## Sleep and reconnect

Keep PC awake while tunnels run requests that Windows prevent automatic idle sleep while a managed tunnel or server setup is active. The display can still turn off. Explicit sleep, hibernation, lid-close actions and shutdown interrupt SSH. The app restarts desired tunnels after resume and retries temporary network/VPN failures.

## Server setup

Setup writes program files under ~/antigravity, creates ~/.local/bin/agi, and adds ~/.local/bin to the user's shell PATH. Open a fresh shell or use the full command:

    ~/.local/bin/agi

Useful explicit commands are:

    ~/.local/bin/agi --status
    ~/.local/bin/agi --login

The package uses the existing company seat relay and your own Chrome sign-in. Setup runs the login verifier. Coding sessions are started by the user with agi.

Prerequisites are Python 3.9+, curl, tar and a supported Linux x86_64/arm64 environment. If Node 22+ is missing, setup downloads the current Node 22 LTS release from nodejs.org and verifies its SHA256 manifest. If agy is missing, setup uses the official Antigravity release manifest and verifies SHA512. Runtime downloads require outbound HTTPS and valid system CA certificates. Existing usable runtimes are retained.

Existing Antigravity program files are retained in a per-user backup under ~/.cache/gemini-tunnel-manager when upgraded. Browser cookies, SSH private keys, user login tokens and CLI settings are excluded from the copied package. Normal TLS validation remains enabled. Company CA certificates can be configured through the standard OS trust and Node NODE_EXTRA_CA_CERTS mechanism.

Per-user CDP ports come from the shared company registry when it exists. Setup supplies a home-directory registry when the shared registry is unavailable. Per-host connection records live under ~/.config/gemini-tunnel-manager.

## SSH credentials

The app tries existing SSH keys and the Windows SSH agent first. If authentication fails, it prompts for the SSH username and password or key passphrase.

Credentials are encrypted with Windows DPAPI for the current Windows account. Remember controls persistence. Session credentials are removed on normal exit and purged at the next startup after a crash. Passwords are passed to OpenSSH through a local askpass helper and are excluded from command-line arguments and logs.

Interactive MFA or a new host's trust confirmation may require a normal SSH terminal first. The app preserves strict host-key verification.

## Local files

seat-servers.json stores local connection settings beside the program. seat-server.txt, also in the program folder, preserves the selected legacy target. Both files are excluded from Git. seat-servers.example.json supplies credential-free team defaults.

Logs contains monitor and server-setup diagnostics. seat-tunnel-logs contains SSH supervisor logs. UserData/Credentials contains DPAPI-protected local credentials. These locations are excluded from Git.

## Build and internal distribution

Run Package-Release.ps1 -Version 1.2.0 to build a downloadable Windows ZIP and SHA256SUMS under Release.

Run Build.ps1 to compile Gemini Tunnel Manager.next.exe, build the SSH askpass helper, and regenerate the checksummed server package. This uses the Windows .NET Framework compiler and does not require a downloaded NuGet toolchain.

Run Install.cmd for installation or Install.ps1 -Destination "C:\your\folder" for a custom per-user location. Quit the installed app before an update.

Commit source, build/install scripts, the icon, template settings and ServerPackage program source. The included .gitignore excludes executables, logs, personal settings, credentials, downloaded archives and caches. Build.ps1 recreates the deployment archive from source. Antigravity and Node binaries are downloaded during server setup.

The app and installer are unsigned local builds. Use the company's normal code-signing/release process for wider managed distribution.

## Shared-cluster access

The seat transport exposes Chrome DevTools through a TCP loopback listener on each Linux host. Other accounts on that same host may be able to connect to that port. This design assumes trusted, company-approved cluster users. Review this access boundary and the dedicated browser profile with the company security team before wider rollout.

Managed server watchdogs release their own user SSH session after repeated laptop CDP failures. This reduces stale listener conflicts after network loss or sleep.

## UI verification

Run Tests/Run-UiSmoke.ps1 to exercise all cluster action mappings, per-cluster diagnostics, status and busy controls, and standard/compact/enlarged layouts. Native preview windows appear briefly. The checks do not connect to SSH or change saved settings. Screenshots and test binaries are stored under ignored .oil-ui. DESIGN.md records the monitor's visual and interaction rules.

Run Tests/Run-UpdateSmoke.ps1 for app update integrity, settings preservation, rollback and tunnel-resume checks. Run python Tests/test_cli_updates.py on Linux to include active-session preservation; the remaining CLI tests also run on Windows.
