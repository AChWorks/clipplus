# ClipPlus

A lightweight Windows clipboard history manager that keeps the familiar Win+V workflow and adds search, editable titles, pins, colors, categories, compact view, a floating pinned quick-paste panel and persistent popup geometry.

[Download installer](https://github.com/AChWorks/clipplus/releases/latest/download/ClipPlus-Setup.exe) · [Download portable](https://github.com/AChWorks/clipplus/releases/latest/download/ClipPlus.exe) · [Releases and checksums](https://github.com/AChWorks/clipplus/releases/latest)

## Download and install

ClipPlus targets Windows 10 and 11. It uses the Windows-provided .NET Framework 4.7.2 or later and SQLite engine (winsqlite3.dll). Both are normally available on modern Windows installations; older systems may need the corresponding Windows components updated. No separately installed modern .NET Desktop Runtime is needed. See [Microsoft's Framework version table](https://learn.microsoft.com/dotnet/framework/install/versions-and-dependencies) and the release's documented validation scope.

| Download | How to use |
| --- | --- |
| [ClipPlus-Setup.exe](https://github.com/AChWorks/clipplus/releases/latest/download/ClipPlus-Setup.exe) | Recommended. Run the graphical installer as the intended logged-in administrator. Choose administrator privileges (fresh-install default) or ordinary account privileges, then complete the wizard. Updates initially use the existing task settings. |
| [ClipPlus.exe](https://github.com/AChWorks/clipplus/releases/latest/download/ClipPlus.exe) | Portable single executable, no installation or sidecar files. Exit any running ClipPlus instance first, then launch it. Use Run as administrator when you need to paste into elevated applications. |

The installer registers ClipPlus in Windows Installed Apps and creates a per-user **ClipPlus** Start menu shortcut, without a SID in its display name. It migrates the previous owned common shortcut. It configures an interactive per-user startup task, not a Windows service. Fresh installs start with Windows; updates preserve the actual logon-trigger state and privileges unless explicitly changed. Tray > Start with Windows toggles only the logon trigger; the Start menu shortcut still works and the running app is not stopped. Tray > Startup privileges changes future launches after confirmation. Normal startup uses the account's ordinary Windows token, which may already be administrative on an account without a filtered token.

Publisher metadata identifies AChWorks. The initial release is unsigned, so Windows may display Unknown publisher or SmartScreen warnings. Verify the executable against its accompanying SHA-256 file from the [official release](https://github.com/AChWorks/clipplus/releases/latest); metadata alone does not authenticate the publisher. Do not disable UAC or SmartScreen.

## Using ClipPlus

| Action | Control |
| --- | --- |
| Open or dismiss history | Win+V; Esc closes the popup |
| Alternate shortcut | Tray > Shortcut: Ctrl+Shift+V or Ctrl+Alt+V |
| Search | Type a title or copied text; searches all views, real title matches rank first |
| Navigate and paste | Up/Down and Enter, or select and click the clip preview |
| Edit a title | Click the title or No Title; Enter saves, Esc cancels |
| Organize clips | Pin, unpin, delete or choose one of eight colors or Default from the color swatch |
| Categories | Select Pinned, Recent or a custom category; + adds a category (up to ten), double-click or F2 edits it, drag or Ctrl+Left/Right reorders it |
| Assign a category | Use + or the category name on the clip; select No category to detach it |
| Compact view | Use the centered footer toggle to collapse titled clips; untitled clips retain their previews |
| Pinned quick-paste | Use the pin icon beside Close to enter or leave the persistent title-only panel |
| Clear history | Clear removes all unpinned items (including categorized items) and keeps pins |
| Move or resize | Drag the header to move or any edge to resize; each mode remembers its own position, width and height |
| Restore contextual position | Tray > Reset popup position |
| Preserve the last Copy | Tray > Preserve clipboard after paste (checked by default) |

ClipPlus keeps 100 recent unpinned clips plus all pinned clips, deduplicates equivalent copies without losing their metadata, and retains Unicode text, HTML and relevant native image formats. Pinned is the complete global view, all pins first and then all unpinned recent items; Recent shows only global unpinned items. Custom categories contain their own pins first and then their unpinned clips. A clip can belong to one category. Deleting a category detaches its clips without deleting them. Categorization does not prevent normal history eviction: pin a clip to keep it. Category order, the selected view and compact mode persist. In compact mode, use the Paste clip button or Enter to paste a titled clip; clicking its title still edits it. The popup follows the system light/dark appearance, with a subtly rounded search field, a slim Windows-style scrollbar, balanced side spacing and stable card widths regardless of overflow. Inactive category tabs have subtle theme-aware fills. Hover over a color swatch for a short moment (350 ms) to open its palette, or click/activate it directly without waiting.

With **Preserve clipboard after paste** enabled, selecting a history or pinned item pastes it and then restores the previous Windows clipboard for ordinary Ctrl+V. This is a temporary native clipboard operation, not a second stored history. A newer Copy takes precedence. If two reads of the same clipboard find different OLE and Windows bytes for a same-sized `image/jxl`, ClipPlus restores the complete Windows JPEG XL bytes when it also has a separate bitmap or matching PNG. The differing OLE rendering is not retained separately. Windows has no universal paste-completion acknowledgement: restoration is best-effort after native read activity or a short fallback window. Live source-dependent transfers (for example, Explorer Cut) and unsupported formats that cannot be faithfully recreated are left untouched; uncheck the setting to use permanent replacement instead. If the app has no validated paste target, selecting a clip intentionally copies it for manual Paste. The preference persists across restarts.

The quick-paste panel lists only actual global pins, including untitled pins as No Title. Click a title to paste its original clipboard formats into the foreground application. The panel stays visible after successful pastes. By default, clicking outside it collapses it to a movable, always-on-top 42-DIP borderless circular glass-like icon. It becomes fully clear when hovered or dragged and gently fades to partial opacity after a short idle delay. High contrast keeps it opaque, including when enabled while the icon is already visible. Drag the icon anywhere within a monitor work area; a click expands the panel and focuses Search while remembering the external paste target. The clipboard shortcut expands the panel without taking focus. The full panel shifts to fit the current monitor, while the icon keeps its own remembered position. Tray > Pinned panel behavior > Always expanded disables automatic collapse; Floating icon (Auto-collapse) restores it. Search matches pinned titles and content, ranks title matches first, and resets to all pins after a successful paste without moving focus back to ClipPlus. Type immediately after clicking the floating icon, or click Search in an already expanded passive panel; use Up/Down and Enter if preferred. A canceled or copy-only operation retains the query. Drag the header and resize any edge; quick geometry is saved separately from ordinary popup geometry. The initial widths are 360 and 260 device-independent pixels (DIP), respectively, for ordinary and quick mode. Both can shrink by 100 DIP (to 260 and 160 DIP) or expand within the monitor work area. Long titles display an ellipsis when necessary; the full title remains available in its tooltip. The pin toggle returns to ordinary history; Close hides the panel and floating icon. Win+V does not dismiss quick mode and reopens a collapsed panel. No quick panel opens automatically at sign-in. Windows foreground and integrity restrictions still apply.

## Update, uninstall and recovery

- **Update:** direct in-place updates are tested and supported from the three most recent preceding stable releases. Run the new trusted Setup under the same account; history and preferences are preserved. For older releases or pre-release test installers, exit ClipPlus, back up both applicable history/settings directories, uninstall the old application through Windows Installed Apps, and then install the new version. Ordinary uninstall retains history and settings; compatibility of very old retained data is not guaranteed. Do not delete your data directories. If old data cannot be opened, keep the backup and report the error before attempting recovery. Arbitrary downgrades are not supported.
- **Uninstall:** use Windows Installed Apps (Apps & features on Windows 10). ClipPlus removes its owned installation, task, shortcut and registration; retained history and preferences are not purged.
- **Interrupted installation:** run the trusted Setup again as the same administrator account. It recovers interrupted installation or rollback before continuing. If recovery reports inconsistent protected state, preserve the indicated transaction directory and correct the reported error before retrying. Do not delete the backup or history manually.

### Repair protected history permissions

If an update and its rollback both fail with task result 1, keep the transaction folder. Run the new **ClipPlus-Setup.exe** interactively under the same account. When Setup asks **Repair ClipPlus history permissions?**, choose **Yes** to remove the extra direct Full Control grant for that account. Setup rechecks the protected folders and affected files before repair. It keeps history, pins, settings and startup privileges in place. Declining or running unattended leaves permissions unchanged. For an unrecognized layout or permissions, keep the data intact and report the error.

[File Explorer can permanently grant access](https://learn.microsoft.com/troubleshoot/windows-server/windows-security/dont-have-permission-access-folder) when you click **Continue** on a protected folder. For Administrator diagnostics, open Windows PowerShell as administrator and run the following command instead. It reads only recent local diagnostic entries.

```powershell
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Get-Content -LiteralPath "$env:ProgramFiles\ClipPlusData\$sid\diagnostics.log" -Tail 20
```

## Local data and privacy

| Execution mode | Data directory |
| --- | --- |
| Normal | `%LOCALAPPDATA%\ClipPlus` |
| Administrator | Protected per-user directory under `%ProgramFiles%\ClipPlusData\<user SID>` |

Clipboard history is stored in local SQLite; preferences use JSON. Normal and elevated histories are deliberately separate. If pins appear missing after an update, check the running privilege and configured startup privilege in the tray. Exit the running copy and launch with the intended mode. Setup warns about a detected profile mismatch before updating; it never automatically merges, copies, overwrites or deletes either history. History is not application-encrypted and should not be treated as a password vault or encrypted backup. ClipPlus honors clipboard exclusion markers and keeps clipboard payloads out of diagnostics. No account, network service, telemetry or cloud synchronization is required. Exit from the tray to stop capture.

For troubleshooting, inspect `diagnostics.log` in the active mode's data directory. For clipboard preservation failures, look for the reason, numeric format ID and native error code when available. ClipPlus allows one fresh comparison within the overall attempt limit, even when rendering the first image takes longer than the transient read deadline. If that retry also fails, `firstMismatchFormat` identifies the format that triggered it. `OleNativeMismatch` means a byte comparison failed, `OleNativeLength` means the allocation sizes differ, and `NativeSize` or `NativeLock` means Windows could not expose the requested memory. Registered format IDs can vary between Windows sessions. When reporting an issue, include the version, Windows build, execution mode, reproduction steps and relevant diagnostics without sharing actual clipboard content or credentials.

## Build and test

Development requires the .NET 10 SDK, PowerShell 7 and Inno Setup 6 on Windows. These are build tools, not user runtime requirements.

```powershell
dotnet test tests/ClipPlus.Tests/ClipPlus.Tests.csproj -c Release
dotnet build tests/ClipPlus.WindowsSmoke/ClipPlus.WindowsSmoke.csproj -c Release
pwsh -File scripts/Build-Package.ps1
```

The package script writes the executables, checksums, license and notices to artifacts/. PR CI selects affected tests and reuses applicable successful evidence; informational documentation-only PRs do not start CI. Proven source comments and display-only copy need only lightweight classification. For release qualification, targeted local validation and benchmarks, see [CI selection and Windows acceptance](docs/WINDOWS-ACCEPTANCE.md#ci-selection-and-release-qualification). Official downloads and compatibility evidence come from [Releases](https://github.com/AChWorks/clipplus/releases).

## License and development

ClipPlus is developed by AChWorks and licensed under [MPL-2.0](LICENSE). Corresponding first-party source is available at each release tag and in GitHub's source archives. The portable and installed application provide the complete license and third-party notices in the tray's License and notices menu; the same notices accompany the release assets.

- [Project specification](docs/PROJECT-SPEC.md)
- [Windows acceptance checklist](docs/WINDOWS-ACCEPTANCE.md)
- [Third-party licenses and dependency inventory](docs/licenses/)
- [Build and test workflow](.github/workflows/ci.yml)
- [Report an issue](https://github.com/AChWorks/clipplus/issues)
