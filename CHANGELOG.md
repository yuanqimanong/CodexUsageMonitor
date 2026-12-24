# Changelog

## 3.2.0

- Request a graceful shutdown of the verified Microsoft Store desktop app when switching accounts. Skip stale activity records after clients exit and report blocking processes by PID.
- Replace the system restart prompt with a themed confirmation that identifies the selected account. Clarify manual switching, saving and applying credentials, and align history and label actions.
- Separate workspace member spending caps from included quotas and low-quota alerts. Fall back to the matching login's plan when a quota reply omits it and preserve the existing trend series.

## 3.1.0

- Show personal and team plans, included usage and workspace credits separately on the redesigned accounts page.
- Save successful account refreshes as local, per-account encrypted summaries. Open a seven-day trend from each account and remember opt-outs across refreshes.
- Limit low-quota notifications to one per rolling hour across accounts and restarts. Check usage permission before announcing recovery.
- Keep the floating monitor, About and quota history out of Alt+Tab. Pause hidden countdowns, reuse tray icons and cancel session scans when the page closes.
- Coalesce quota notifications, pause polling after file logout and reuse buffers for active session logs. Fix missing quota samples, reconnects and session timing after interruptions.

## 3.0.0

- Report the standalone CLI sandbox result separately from desktop verification. Surface Windows launch errors 3 and 1920 without exposing raw RPC messages.
- Show explicit MXC selection or the configured legacy fallback when MXC is preferred. Compare the MXC preference before and after account switches.
- Add an opt-in Windows integration test that requires a successful read-only echo in each switched profile with MXC preferred.

## 2.4.0

- Pin the C# compiler, use the checked-in ICO and compare Release EXEs from separate build directories. Verify the current file on manual same-version update checks.
- Check the target login before switching, block desktop restarts when active sessions are detected, and verify the login, quota owner, sandbox and pet after the switch.
- Compare five-hour, weekly and personal quota windows on the accounts page. Notify once when exhausted quota becomes usable again.
- Add optional, per-account seven-day quota trends protected by Windows DPAPI. Clear the history when disabled or when the saved account is removed.

## 2.2.1

- Show the installed version in **关于** directly above **退出** in the tray menu. The quota view still shows the same version.
- Keep a single manual **更新升级** button in **关于**. Remove the scheduled check and its saved settings.

## 2.2.0

- Offer a confirmed switch and restart for the Microsoft Store desktop. Wait for all clients to exit and abort on busy clients.
- Check the current login, encrypted profiles, effective sandbox configuration and Windows setup indicators without changing sandbox settings.
- Support optional daily GitHub release checks. Confirm portable updates, verify the release digest, manifest and assembly version, and retain a backup.
- Write portable plugin ZIP paths and check the literal entry names during packaging.
- Add Windows CI coverage for live executable replacement, restart acknowledgement and recovery. This release includes the 2.0.1 and 2.1.0 changes below.

## 2.1.0

- Compare live quota with on-demand readings from saved ChatGPT accounts. Isolate each lookup and preserve rotated credentials.
- Add encrypted local account labels and confirmed removal of inactive profiles.
- Notify at 20%, 10% and 5% remaining, with a tray switch and per-account reset tracking.

## 2.0.1

- Clear stale quota when the CLI requests authentication. Retain readings during temporary network failures.
- Keep saved logins accessible if the live file is malformed. Encrypt its original bytes before switching and abort on concurrent changes.
- Protect per-account pet selections after external sign-in and isolate window tests from a running monitor.

## 2.0.0

- The Accounts tab saves and switches local Codex logins. It preserves renewed credentials and restores each account's desktop pet. The active account shows its full email address.
- Switching accounts immediately clears the old quota. An expired login also clears it. Temporary network failures keep the last reading for the current account.
- Recover from damaged pet preferences using the account's native history. Recheck the effective credential store before saving or switching.
- Send the first app-server request as UTF-8 without a byte order mark, including when Windows uses code page 65001.
- Check NTFS permissions before replacing credentials. Stop the switch if Windows would drop a historical inherited access rule.
- Restore edge snapping on startup, reorder session cards as activity changes, and retain complete records at the log reader's size boundary.

## 1.3.3

- Restore the desktop pet selected by each account when switching. Existing accounts can recover their selection from Codex's per-user pet history. A switch interrupted after sign-in can finish restoring the pet with **重新应用**.

## 1.3.2

- Preserve renewed credentials across account switches when refresh timestamps are missing or equal. An unreadable profile can be recovered from its encrypted previous copy or a new login while other accounts remain available.
- Retry brief Windows file-sharing conflicts during account switches and recheck the active credentials before each replacement.
- Check the account ID on quota replies when the CLI supplies it. Show valid personal spending limits and handle accounts without time-window data.
- Use the official CLI to resolve the credential store and start app-server using its default stdio transport for compatibility with older releases.

## 1.3.1

- Show the full email for the active ChatGPT account and keep other accounts masked. Updated the account list and tab navigation for the compact desktop panel.
- Restore the edge handle at Windows sign-in when edge snapping is enabled, including the first start with no saved edge.

## 1.3.0

- Added an Accounts tab for saving the current Codex login, adding a login through the official CLI, and switching between local profiles protected by Windows DPAPI.
- Refresh quota with a new app-server connection when credentials change. Clear the previous account's quota from the panel, compact view and tray while the new account is loading.
- Keep sandbox configuration and project data in the existing Codex home when switching. Active external Codex clients must exit before the switch.

## 1.2.0 — 2026-11-05

- Added running-session cards with response speed, input, cached input, output and reasoning Token totals, using the current Codex sidebar names and filtering removed sessions.
- Made session lists grow with one to five cards and scroll beyond five, with scrolling also available on short displays.
- Made expanded cards snap on release after overshooting a screen edge, while retaining easy inward dragging of compact handles.
- Fixed stretched compact surfaces and oversized content when moving between monitors with different DPI settings.
- Enabled WPF per-monitor rendering on supported runtimes and aligned native sizing with the actual WPF transform.
- Unified quota and session panels at 520 DIPs wide, with matching card spacing and separate rows for session metadata and Token counts.
- Added hidden-window regression checks across connected monitors, using the same DPI manifest as the application.

## 1.1.0

- Replaced the wide compact card with a small direction-aware semicircle: `30×52` DIPs on
  the left/right edges and `52×30` DIPs on the top/bottom edges.
- Added deterministic corner handling so one primary edge owns compact layout and drag state.
- Added direct switching between all four dock directions without retaining the previous
  orthogonal edge.
- Added double-click expansion while preserving drag-away restore.
- Kept `100`, `--`, and `∞` fully visible in every compact orientation; the tooltip retains
  the complete percentage text.

## 1.0.0

- Added the Windows x64 floating Codex usage monitor and notification-area controls.
- Added Cyberpunk, Glass, and Minimal themes.
- Added four-edge snapping, automatic compact mode, and drag-away restore.
- Improved compact percentage layout for `100%`, `--%`, and `∞`.
- Added the Codex-linked usage gauge application and plugin icons.
- Added portable Codex executable discovery and portable MSBuild discovery.
- Bounded app-server stdout/stderr processing, display-field sizes, and pending UI updates.
- Added per-user installation, rollback, uninstall, startup, privacy, and release documentation.
- Excluded PDB, `bin`, `obj`, local logs, settings, probes, schemas, and account-linked data from
  public packaging.
