<h1>
  <img src="./assets/readme/hero.svg" width="100%" alt="Gemini Tunnel Manager">
</h1>

Manage authorized Gemini Enterprise SSH tunnels to Linux clusters from the Windows system tray. Use one dedicated Chrome profile for Gemini sign-in, and set up Antigravity for your Linux user on each cluster.

[Download for Windows x64](https://github.com/mtkresearch/gemini-tunnel-manager/releases/latest) · [Quick start](#quick-start) · [System design](#system-design) · [Updates](#updates)

[![Windows monitor with three cluster panels showing tunnel health, SSH probe latency, connected time, and Antigravity status](./docs/screenshots/monitor.png)](./docs/screenshots/monitor.png)

*Monitor with sample data. Open the screenshot to view it at full size.*

## Quick start

**You’ll need** Windows x64 with .NET Framework 4.8, OpenSSH Client, Windows tar, and Google Chrome, plus a Gemini Enterprise account and approved SSH access to your clusters.

1. Download the [Windows x64 ZIP](https://github.com/mtkresearch/gemini-tunnel-manager/releases/latest) and extract the entire archive. Run `Install.cmd` for a per-user Start menu install, or `Start.cmd` to run from the extracted folder.
2. Open **Settings** and enter your approved Gemini Enterprise URL and SSH targets. Use an existing SSH alias or `username@hostname`. For a new host, verify its fingerprint in your normal SSH terminal first.
3. Choose **Gemini sign-in**, complete sign-in in the dedicated Chrome profile, then choose **Start** on a cluster to bring its tunnel up. Check that the cluster shows **Running**.

The release includes prebuilt, unsigned binaries. Follow your organization’s approval process for managed Windows devices. `SHA256SUMS` accompanies the ZIP, and the installer verifies the bundled per-file manifest.

<details>
<summary>Install from source</summary>

Run `Install.cmd` from a source checkout to build with the Windows .NET Framework compiler and install for the current Windows user. Open **Gemini Tunnel Manager** from the Start menu, then configure it in **Settings**.

</details>

## Set up Antigravity on a cluster

Choose **Setup server** on the cluster you want to use. It installs or updates Antigravity for your Linux user and checks the Gemini sign-in. Once setup is ready, start a coding session from your cluster shell.

```bash
~/.local/bin/agi
```

Server setup requires Python 3.9+, `curl`, `tar`, and outbound HTTPS on Linux x86_64 or arm64. Setup reuses suitable runtimes and installs missing dependencies for your Linux user.

## System design

<p>
  <img src="./assets/readme/system-design.svg" width="100%" alt="Windows tray monitor manages the Linux SSH service. Gemini requests go from the Antigravity CLI to a local relay, back to Windows Chrome over reverse SSH, and on to Gemini Enterprise over HTTPS.">
</p>

- **Tunnel management.** The Windows tray monitor opens the SSH tunnel and runs setup and health checks on each approved Linux cluster. All managed clusters share one dedicated Chrome sign-in profile.
- **Gemini requests.** On Linux, `agi` starts the Antigravity CLI and a local relay. The CLI talks to the relay over local HTTP. The relay reaches Chrome through the reverse SSH tunnel, and Chrome connects to Gemini Enterprise over HTTPS.
- **Update downloads.** The Windows app contacts GitHub Releases. Each cluster’s CLI updater contacts the Antigravity release service. Both use HTTPS.

## Keep tunnels running

- **Start, stop, or restart each cluster independently.** The monitor shows SSH probe latency, time connected, and Antigravity status for each cluster.
- **Diagnose a connection.** Use **Check server** to refresh installation and sign-in status, or **Troubleshoot** to check the browser, SSH, and server connection. Select a cluster to see its diagnostic output.
- **Run from the tray.** Closing or minimizing hides the monitor. **Quit** in the tray stops managed tunnels. **Prevent idle sleep** keeps Windows awake while tunnels or setup are active. After Windows resumes, the app reconnects tunnels that were running before sleep.

The clusters share the dedicated Chrome profile. Restarting that browser can interrupt their connections.

<details>
<summary>View troubleshooting, settings, and update screenshots</summary>

These screenshots use sample settings, versions, and diagnostics.

**Troubleshooting** shows the result for the selected cluster.

![Troubleshooting tab showing a sample SSH connection failure](./docs/screenshots/troubleshooting.png)

**Settings** lets you configure the Gemini URL, SSH targets, and dedicated Chrome profile path.

![Settings window with sample SSH aliases and a dedicated Chrome profile](./docs/screenshots/settings.png)

**Updates** shows the app version and each cluster’s Antigravity CLI version.

![Updates window with app update controls and independent Antigravity CLI actions for each cluster](./docs/screenshots/updates.png)

</details>

## Updates

Open **Updates** from the monitor or tray. Use **Check now** or leave automatic checks enabled. Updates install when you choose **Install update** for the Windows app or **Update CLI** for a cluster.

- **Windows app.** The updater verifies the release files, preserves your settings and user data, and reconnects previously running tunnels after restart.
- **Antigravity CLI.** The updater replaces the CLI for the selected cluster and preserves your login and project files. Start a fresh session to use the new version.

If you’re running v1.1.0 or earlier, use the [packaged installer](https://github.com/mtkresearch/gemini-tunnel-manager/releases/latest) once to get the updater.

## Shared-cluster access

Use trusted, company-approved clusters. Other users on a shared Linux host may be able to reach the tunnel’s browser debugging listener. Review this boundary and the dedicated Chrome profile with your security team before wider rollout.
