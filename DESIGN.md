# Gemini Tunnel Manager UI

The monitor is a quiet operations console: crisp light surfaces, ink typography,
indigo controls, and explicit green, amber and red health states.

- **Audience and viewport:** engineers managing three Linux cluster connections on
  Windows. Standard monitor: 1336 × 879; compact: 1060 × 790. Native scaling and
  keyboard-accessible Windows controls take priority over decorative effects.
- **Focus and actions:** cluster connections are the main workspace. Start is the
  primary action while stopped. Stop and Restart remain adjacent. Server setup
  and checks form the second action row; troubleshooting and SSH sign-in form
  the third. A busy operation disables duplicate actions on that cluster only.
- **Baseline and change:** retain the product icon, app name, three targets and
  existing SSH/server workflows. Replace the dense button table with three
  independent panels so health and server status can be read without hovering.
- **Typography and color:** Segoe UI for native interface text; Consolas for SSH
  targets and logs. Canvas #F5F7FB, surface white, ink #1A2235, secondary #56637A,
  accent #4742BE, selected fill #EEEDFC. Indigo identifies actions and selection;
  it does not indicate connection health. Preserve the existing teal app icon.
- **State feedback:** status badges always include words. Running/Ready use green;
  starting, retrying, setup and sign-in states use amber; blocked/check failures
  use red. Unknown metrics show an em dash, never fabricated latency or uptime.
  SSH probe latency is labeled separately from application response time.
- **Motion and entry:** no decorative animations, flashing alerts, or changing
  button geometry. Busy actions show progress text. Logs have an explicit empty
  state, cluster selector and separate Activity/Troubleshooting views. Closing
  and minimizing retain the existing tray behavior.

The selected cluster is outlined and controls the activity viewer and legacy
seat-server.txt selection. Diagnostics are retained separately for each cluster.
Full SSH targets, connection details and server descriptions have native tooltips
when the compact layout needs to truncate them.

The browser profile and keep-awake option remain global. Sign-in may restart the
shared browser, as before. Forced sleep still interrupts SSH. The tunnel engine,
host-key verification, credential storage, server package and Linux watchdog
remain independent of the monitor rendering.

Run `Tests/Run-UiSmoke.ps1` to validate all 21 cluster actions, state and busy
controls, cluster-specific diagnostics, and standard/compact/enlarged layouts.
It briefly displays native preview windows, makes no SSH connections, and stores
screenshots under ignored `.oil-ui/shots`. Mixed-state screenshots are fixtures.
Native control bounds, text and window screenshots replace HTML-only browser lint.

The Updates window follows the monitor's existing light surfaces and indigo controls. It separates app updates from per-cluster CLI updates, shows Installed and Latest explicitly, uses amber/green/red for availability/current/failure, and includes a visible automatic-check opt-out. Checks are silent; installation requires a user action and app restart requires confirmation.
