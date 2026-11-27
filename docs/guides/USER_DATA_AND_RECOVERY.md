# User Data, Credentials, Backup, and Recovery Guide

## 1. Where AI File Organizer Stores Data

All runtime state is stored **per-user** under `%LocalAppData%\AIFileOrganizer` (zero registry secrets, zero writes outside user-selected folders except explicit approved moves/renames):

| File / Path | Contents | Portability | Preserved on Upgrade & Default Uninstall? |
| :--- | :--- | :--- | :--- |
| `%LocalAppData%\AIFileOrganizer\organizer.db` (+ `-wal`/`-shm`) | SQLite WAL database: scan sessions, file metadata inventory, staged organization plans/proposals, and `operation_journal` | Portable across machines (contains zero API keys and zero extracted document text) | **Yes** |
| `%LocalAppData%\AIFileOrganizer\organizer.db.pre-vN-*.bak` | Automatic rollback-safe backup created prior to SQLite schema upgrades | Portable SQLite file | **Yes** |
| `%LocalAppData%\AIFileOrganizer\secrets.dpapi` | Cloud AI API keys encrypted with Windows DPAPI (`CurrentUser` scope + app entropy) and restricted NTFS ACL | **Non-portable** — bound to the signed-in Windows user account on this PC | **Yes** |
| `%LocalAppData%\Programs\AIFileOrganizer\` | Installed application binaries & notices (no user files or secrets) | App binaries only | Replaced in-place on upgrade; deleted on guarded uninstall (when `.afo-install-root` / HKCU registration verified and non-reparse) |

> **QA / Clean-Profile Isolation:** Setting `AFO_DATA_DIR` before launching `AIFileOrganizer.App.exe` redirects database and DPAPI vault storage to an isolated directory without touching your live user data. In `v0.9.0-rc.3+`, `Uninstall-AIFileOrganizer.ps1` accepts no custom directory overrides and validates `%LocalAppData%\AIFileOrganizer` (plus Start Menu / `AppData` non-reparse guards) upfront before removing any binaries or data when `-RemoveUserData` is explicitly supplied.

---

## 2. DPAPI Credential Behavior Across Accounts or Machines

Because AI File Organizer runs unpackaged (`WindowsPackageType=None`) and stores API keys in `secrets.dpapi` encrypted with **`DataProtectionScope.CurrentUser`**:
- Copying `secrets.dpapi` to **another Windows user account** or **another PC** will fail decryption cleanly (`SecretReadStatus.Corrupted`) rather than leaking secrets or crashing.
- Settings will display an explicit message prompting you to delete or re-enter your API key. `organizer.db` scan/journal history remains intact.

---

## 3. SQLite Schema Migration & Backups

- `SqliteSchemaMigrator` manages database schema via SQLite **`PRAGMA user_version`** (currently `1`).
- **Pre-Migration Backup:** Whenever an existing pre-versioned (`user_version = 0`) or older-version database is opened, `SqliteSchemaMigrator` uses SQLite's online `BackupDatabase` API to write a clean `.pre-v{N}-{timestamp}.bak` snapshot **before** running transactional DDL upgrades. Any DDL error rolls back cleanly.
- **Downgrade Protection:** If a database has `user_version > CurrentSchemaVersion` (opened from a newer app build), the store refuses to open or overwrite it and throws a clear message so newer data cannot be corrupted.
- **Manual Backup & Restore:**
  1. Close AI File Organizer completely (so WAL checkpoints flush).
  2. Copy `%LocalAppData%\AIFileOrganizer\organizer.db` (or the entire `%LocalAppData%\AIFileOrganizer\` folder on the same Windows account) to your backup location.
  3. To restore, close the app and copy `organizer.db` back.

---

## 4. Recovering Interrupted File Operations

If power loss, termination, or an unexpected crash interrupts an active **Apply** batch:
1. Before every file move/rename, `FileExecutionService` writes an **`IntentPending`** entry to `operation_journal`.
2. Open **History & Undo** (which runs `JournalRecoveryService.RecoverIncompleteIntentsAsync()` automatically before loading history — or before starting new changes).
3. Recovery evaluates the disk cleanly **without retrying destructive actions or overwriting files**:
   - **Source intact, destination absent:** Transitions entry to `InterruptedRecovered` (*"source file remains safely intact"*) and removes only incomplete `.afo-stage-*.part` staging files created by interrupted cross-volume copies.
   - **Source absent, destination present:** Transitions entry to `InterruptedRecovered` recording `ActualDestinationPath` and live `DestinationSnapshot` so you can verify the result safely.
   - **Both source and destination present:** Transitions entry to `InterruptedRecovered` without deleting or overwriting either file.
