# WSL Backup Manager: the full guide

Everything the app and `wbm` do, in detail. The [README](../README.md) is the short version.

- [What it does](#what-it-does)
- [Requirements](#requirements) · [Getting started](#getting-started) · [Your data](#your-data) · [Compatibility](#compatibility)
- [Desktop app](#desktop-app) · [Command line](#command-line) ([exit codes](#exit-codes), [demo mode](#demo-mode))
- [Containers](#containers) · [Off-site copies](#off-site-copies) · [Where things live](#where-things-live) · [Schedules](#schedules) · [Live backups](#live-backups)
- [Project layout](#project-layout) · [Build](#build)

## What it does

- **Safe by default.**
  - Backups get unique timestamped names and are never overwritten.
  - Every `wsl.exe` result is checked.
  - Each backup gets a SHA-256 checksum and a small JSON metadata file.
  - Exporting a running distro needs explicit consent, because WSL shuts it down.
  - A backup never takes the last of a drive: it leaves 2% of it free (1 to 10 GiB), checked before it starts and watched while it writes.
  - Updates are signed: the app installs a new version only when its publisher signed it.
  - A backup folder the app makes is kept to you: on a local NTFS or ReFS drive, only you and this PC's administrators (and Windows itself) can open it. An existing one is looked at, and offered the same fix.
- **Encrypted backups (opt-in, experimental: the file format is the app's own and hasn't been reviewed outside yet).** Turned on in Settings → Encryption (or `wbm encryption on`), new backups are encrypted with AES-256 as they are written, distros and (since v0.12.3) containers, images and volumes: nothing is put on the disk in the clear on the way (a VHDX disk image excepted, which is exported first and encrypted straight after). Restoring an encrypted image or container decrypts it into a work file beside it for wslc, deleted as soon as wslc has it (wslc can't read those from a pipe); volumes and distro archives are decrypted straight into the restore. You get a **recovery key** (`WBMK1-` and 11 groups of 5 characters) to keep somewhere other than the PC and the backup drive: without it (or the password, if you set one) the backups can't be opened on another PC, or on this one after Windows is reinstalled. The app makes you type part of it back before turning encryption on. A **password**, if you set one, unlocks them on any PC. Restoring, checking, browsing and increments work on encrypted backups, and their off-site copy is the encrypted file as it is; a PC without the key says the backups are locked and asks for it.
- **Uses what WSL can do.** Where WSL can (it asks `wsl --help`, not the version number) it uses native `--format tar.gz|tar.xz|vhd` exports. Where it can't, it falls back to compressing a plain tar itself.
- **Live backups.** A distro can be backed up while it runs: tar inside it, streamed out, so nothing stops (`wsl --export` stops it). It keeps permissions, owners, xattrs, file capabilities, hard links, special and sparse files, leaves out what you exclude, and can run a command before and after (to pause a database, say).
- **Incremental backups (opt-in, an advanced option).** With live backups, after a full backup the later ones hold only what changed (GNU tar's `--listed-incremental`): quick and small. A full backup and the increments after it are a *chain*; restoring any point of it, browsing it and taking files out of it all work, and retention, pin, delete and the off-site copy treat a chain as one backup. You choose when a new full backup starts (every N backups, every N days, each month, or only when you ask). A new full backup is also made when the chain can't be continued, for instance after the distro was restored, or when GNU tar would write an increment it can't unpack (a folder renamed onto a name something else keeps). Backups made with `wsl --export` (VHDX included) are always full.
- **Restore as new, or replace in place.** Replace takes a safety snapshot first and puts the original back automatically if the restore fails. If a replace is cut short (the PC restarts, the app is closed), the distro shows under **Recently deleted** and **Needs attention**, to bring back as it was just before.
- **Fast clone.** WSL 2 distros are copied by disk image (`--format vhd` + `--import-in-place`), with no tar round trip.
- **Your user, not root.** Imports always land as root. The original default user is restored afterwards.
- **Scheduled backups** of distros (and containers or images, with the Containers page on) through Windows Task Scheduler, made and changed on the Schedules page. They run windowless, skip what's in use, catch up after a missed run, clean up old backups afterwards, and can report failures to ntfy, a webhook or Healthchecks.
- **Retention.** Keep last / daily / weekly / monthly, with pinning. Cleaning up in the app, and `wbm prune`, show what would go first; a scheduled run applies the rules by itself (unless `--no-prune`). Safety backups, backups that failed their last check, backups whose note can't be read, chains that can't be restored and backups dated in the future are never removed by the rules, and take no place from a good one.
- **A second copy, off-site.** Every backup can also go to a folder or a share (`\\nas\backups`, a USB drive, a OneDrive or Dropbox folder): sent without a window, read back and checked after it's sent, with its own retention, and carried on where it stopped if it's interrupted. A copy is the backup as it is, so with encryption on it is encrypted too. Any copy can be brought back as an ordinary backup, on this PC or a new one.
- **Restore tests.** The newest backup of a distro (or its off-site copy) is restored into a throwaway distro, which has to start and answer a command, and is removed again. The throwaway is kept from Windows: its drives aren't mounted and it can't run Windows programs, whatever its own `wsl.conf` says; for a tar backup its own `/etc/fstab` doesn't mount anything either (its `wsl.conf` is set aside for the test). So a backup's services and cron jobs don't reach this PC's files through `/mnt/c`, a Windows folder its fstab names, or a Windows program. A disk-image (VHDX) or tar.xz backup can't be changed before it starts, so for those its fstab still applies, and the result says so. It isn't a sandbox: root inside it could still mount a drive on purpose, and it has the network. Run it by hand or on a schedule; a failure is reported like a failed backup.
- **Needs attention.** At the top of the Distros page (and `wbm attention`): distros not backed up for a week, releases out of support or ending within 90 days (from a list shipped with the app), a disk file much bigger than the files in it, backups on the same drive as the distros with no off-site copy, a backup folder other accounts can read or on a drive without permissions, encryption locked, and a distro whose disk file isn't there. It looks inside a distro only while it already runs; it never starts one.
- **Browse a backup and take single files out.** Look inside a tar or tar.gz backup, search it, and take files or folders out to a folder on this PC, without restoring the whole thing. With the advanced options on, they can also go back into the distro they came from (with their owners and permissions).
- **Manage a distro.** Make it the default, choose the user it opens as, move its disk to another drive, change how large it may grow, compact it: moving and resizing with a safety backup first, and each with only that distro stopped. With the advanced options on, rename it too (its backups, options, schedules, shortcut and Terminal profile follow).
- **Install a distro** (v0.15): from Microsoft's list, the one `wsl --list --online` shows (so it is always current, and the app keeps no list of its own), or from a file (a `.wsl` package or a root file system archive). You choose its name and folder, WSL 1 or 2 and a disk limit; they are checked as you type, because WSL's own refusals are cryptic codes and it installs into a folder that already holds files without a word. WSL downloads and checks the distro itself. The dialog says which schedule will back it up, and can add it to one that lists its distros, so it is protected from day one.
- **Update a distro's packages** (v0.16), one or all of them, with the distro's own package manager (apt, dnf, zypper, pacman or apk), run as root without questions (changed configuration files keep your version). A safety backup is taken first (you can untick it; a running distro is stopped for it only with your yes). Afterwards the distro has to start; if it doesn't, the app offers to put it back from that safety backup. Another app's distros and ones whose setup isn't finished are left out.
- **A distro's everyday life.** **Finish setup** for one installed but never opened (most distros ask for your user then). Open a terminal in it, its files in Explorer or VS Code, start it, stop it (only that one), convert it between WSL 1 and WSL 2, or **delete** it: a safety backup is taken first (you can untick it) and you type the distro's name to confirm. A deleted distro stays under **Recently deleted**, where **Bring back** restores it as it was; its safety backup goes off-site like any backup. Distros another app manages (Docker Desktop, Podman, Rancher Desktop) are left to that app.
- **Rescue a distro that won't start** (measured on WSL 3.0.3). **Diagnose** (Distros → More, `wbm distro diagnose`, or offered when Start fails) says why, in plain words and in WSL's own: its disk file read-only, moved away, held open by another program or its file system damaged; or, inside, the default user's shell or `/bin/sh` gone, a default user that doesn't exist, systemd asked for without systemd. It changes nothing in the distro (it may start it to look, and stops it again if it was stopped). Then the ways back, the one to try first chosen: make the disk writable, point WSL at the disk where it is now, **repair the file system** (WSL's own `e2fsck`, no administrator), open as root for now, put a missing shell back from the newest backup, take a bad setting out of `wsl.conf`, restore the newest backup, or a root terminal past the default user and its shell. A fix that writes into the distro copies its disk into your backups first (unless you untick that, or pass `--no-copy`).
- **WSL itself.** Settings → This PC shows WSL's version and what it can do, sets the version new distros get, and opens Microsoft's WSL Settings app (for `.wslconfig`). Updating WSL and shutting it down are left to WSL (`wsl --update`, `wsl --shutdown`, the Store).
- **Containers (WSL's own, `wslc`, WSL 3.0 and later; the Containers page is off until switched on in Settings → App).** Containers, images and the data in named volumes are backed up and restored; see [Containers](#containers).
- **Move to a new PC.** One bundle file holds your settings, schedules, WSL's own `.wslconfig` and a list of what to bring back, with the encryption keys and alert addresses sealed by a passphrase; on the new PC it sets everything up and brings the distros, containers and volumes back from the backup folder or the off-site copies. The settings copy kept with the backups opens the same way (settings and schedules only).
- **One portable exe.** Nothing to install. It looks for a newer version on this repository's Releases page and offers to install it; updates are signed. A copy of the settings is kept with the backups.
- **Advanced options** (Settings → App → *Show advanced options*, or `wbm settings set advanced true`): incremental backups, plain tar and tar.xz, commands before and after a backup, putting files back into a distro, renaming a distro, scheduled restore tests, and schedules that run while you're signed out. Off by default; whatever is already in use stays shown. `wbm` has them all either way.

## Requirements

- Windows 10/11 (x64) with the WSL app, version 2.0 or later (`wsl --version` shows it). This is the app's version, not "WSL 2": WSL 1 and WSL 2 distros are both backed up. The WSL app 3.0 and later add container backups.
- **What has been run for real:** one PC and a virtual machine on it.
  - **Windows 11** on the PC, with WSL 3.0.3 at first and 3.0.5 since: everything the app does.
  - **Windows 10 22H2** in a Hyper-V VM on that same PC, as installed (19045, without later updates), with the WSL built into it: the app and `wbm` start (from v0.11.1), and a WSL 1 distro was backed up (tar.gz, compressed by the app since that WSL can't), checked, restored, and the same encrypted.
  - **WSL 3.0.3** on that VM (v0.12.2, Windows 10 updated to 19045.6456): everything the app did at that version, containers included.
  - **WSL 2.7.14** (the last 2.x) on that VM (v0.16.4 and v0.16.5): everything but containers, which need WSL 3.0 (the app says so), and compacting a disk, which also came with WSL 3.0 (refused with a message).
  - Older 2.x versions are written for (the app reads what WSL can do from its own help) but haven't been run for real.
- Nothing else to run it: the exe brings its own .NET runtime. The .NET 10 SDK to build it.

## Getting started

- **Run `WslBackupManager.exe`** from wherever you keep it. There's nothing to install and no admin rights are needed.
  - **SmartScreen:** the exe isn't code-signed yet. Windows may say "Windows protected your PC" the first time: choose **More info**, then **Run anyway**.
  - The first start unpacks a few small WPF files (about 8 MB) into `%TEMP%\.net\WslBackupManager`; WPF can't load them from inside the exe.
- **Settings → App** has switches for:
  - **a Start menu shortcut**, starting this copy;
  - **the `wbm` command in terminals:** the app writes out `wbm.exe` (a copy of itself, marked a console program) to `%LOCALAPPDATA%\Programs\WslBackupManager` and puts that folder on your PATH. Turning it off takes off exactly that PATH entry.
- **Updates:** Settings → App looks for a newer version when the app starts (you can turn that off) or when you click **Check for updates**. A newer version is also shown under the version number, bottom left on every page; that line opens Settings → App. An update file that isn't signed by the publisher, or is broken, is refused and offers nothing. **Install and restart** downloads the new exe, checks its SHA-256, puts it in place of this one and starts it.
  - The `wbm-update.json` that comes with each release must be signed by the app's publisher (ECDSA, with a key kept on the release PC): a changed or unsigned one is refused, so whoever can change what the update address serves still can't make the app install something else.
  - A scheduled backup that's running carries on with the old exe; Windows lets a running exe be renamed. The old file is deleted at the next start.
  - From a terminal: `wbm update`, then `wbm update --apply`.
  - The update address (this repository's latest release) is built into each release; Settings → App (*Update folder*, or `wbm settings set updateFeed ...`) can point it elsewhere: a web address or a folder.
- **Scheduled backups run this exe**, without a window. If you move the exe, the app notices the schedules left pointing at the old place and offers to point them at the new one.
- **Remove from this PC** (Settings → App) takes off the shortcut and the `wbm` command, asks before removing this copy's schedules, and asks before deleting your settings and history. Backups are never touched. Then delete the exe.

## Your data

- **Settings and history** are in `%APPDATA%\WslBackupManager` and `%LOCALAPPDATA%\WslBackupManager` by default.
- **Settings → Your data** shows where they are (`wbm settings data-folder` too). A folder chosen with a version before v0.14 is still used (it is remembered per user in `HKCU\Software\WslBackupManager`); since v0.14 it can't be moved from the app.
- **A copy of the settings:** by default `WslBackupManager-config-<PC name>.json` is kept in the backup folder (one per PC, since PCs can share a backup folder), refreshed whenever settings or schedules change and after scheduled runs. On a new PC, **Set this PC up from a bundle** (or `wbm bundle import`) opens it: settings and schedules. A bundle (Make a bundle…) carries the keys and alert addresses too, sealed. History isn't in either.
- `--data-dir DIR` (or `WBM_DATA_DIR`) keeps settings and history in another folder for one run.

## Compatibility

The app reads what the installed WSL can do from `wsl --help` and wslc's own help, rather than from version numbers. Settings → **This PC** and `wbm version` show what was found.

| WSL app | Distro backups | Containers |
|---|---|---|
| 3.0.1 or later (3.0.3 and 3.0.5 tested) | everything | yes, unless turned off by policy |
| 2.5 – 2.9 | everything except `--manage --compact` | no |
| 2.0 – 2.4 | tar, tar.gz (native from 2.4.4, else compressed by the app), VHDX, clone, restore | no |
| inbox `wsl.exe` (older Windows) | tar and tar.gz only; shown as older than supported | no |

- **Minimum supported: WSL 2.0.**
- **The versions here are the WSL app's** (`wsl --version`: 2.5.8, 3.0.3…). Distros are WSL 1 or WSL 2 whatever the app's version.
- **Policy:**
  - If your organization turns containers off (`AllowWSLContainer`), the Containers page (when shown), This PC and `wbm containers` say so instead of showing errors.
  - If it turns WSL off (`AllowWSL`), the Distros page, `wbm list` and `wbm version` say so. Containers keep working, as they do in WSL itself.
  - A registry allow-list (`WSLContainerRegistryAllowlist`) is listed under This PC. The app pulls one image of its own: the small helper that reads and fills volumes (Alpine 3.24.4 from Docker Hub, pinned by its digest so it is the same image every time), the first time a volume is backed up or restored. If your organization only allows certain registries, set `volumeHelperImage` (`wbm settings set volumeHelperImage …`) to an image from one of them that has `tar`. Container and image backups and restores pull nothing (they load or import from the backup file).
- **Running as administrator:** wslc keeps separate containers for elevated processes (`wslc-cli-admin-<user>`). The app run as administrator therefore sees different containers than the app run normally. This PC shows which ones the app is using, and `wbm schedule show` which ones a schedule backs up.

## Desktop app

From the Start menu once installed, or from a build:

```powershell
dotnet run --project src/WslBackupManager.App            # real system
dotnet run --project src/WslBackupManager.App -- --demo  # fake WSL in a temp folder: try every feature safely
```

The app has seven pages (six until the Containers page is switched on):
- **Distros:** **Install…**, **Update all…** and Back up all are above the list, and **Needs attention** when something does. Each distro shows its OS and version, and **Setup not finished** (with **Finish setup**, which opens a terminal) until its first start. Each has **Back up now** (one click, as its Backup settings say; it only asks when an export would stop it while it runs) and a **More** menu: back up with other options (live or export as two plain choices, format, a note, another folder), **Backup settings…**, **Open a terminal**, **Open its files in Explorer**, **Open in VS Code** (when it's installed), **Start**, **Stop**, **Diagnose…** (it won't start), clone, **Manage…** (default, user, move, resize, compact; rename with the advanced options), **Edit its wsl.conf…**, **Convert to WSL 1 or 2…**, the folder of its disk, **Delete…** (a safety backup first unless you untick it, and the name typed to confirm). Under the list, **Recently deleted**: **Bring back** or **Remove for good**. A distro's **Backup settings**: live or export, what to leave out (**Find space-wasters** measures the usual caches inside it); incremental backups and commands before and after with the advanced options.
- **Backups:** restore, replace, **Browse…** (take single files out), verify, pin, notes, delete, clean up, and **Test a restore…**.
- **Containers** (WSL 3.0+, switched on in Settings → App, or shown while there are container backups): back up containers, images and the data in volumes, restore an image, recreate a container or fill a volume, verify, clean up.
- **Schedules:** what each one backs up and when, its last run and result, its next run; new, change, run now, on/off, remove; and its alerts, with **Send a test**.
- **Off-site:** where the second copy goes and whether it's up to date, **Copy now**, the copies there (this PC's or another's) with **Bring back**, its own clean-up, **Test a restore…** of the off-site copy, and **Set up…** (the folder or share, what's copied, what's kept).
- **Activity:** the shared history, which includes scheduled runs, off-site copies, restore tests and the commands run before and after backups.
- **Settings**: folders, backups, **Encryption**, clean-up rules, **This PC** (the WSL and kernel version, every detected WSL feature, container status, storage and policy, the version new distros get, **Open WSL Settings**), **App** (the Containers page and advanced options switches, shortcut, `wbm` command, updates) and **Your data** (where settings live, the copy kept with the backups, **Moving to a new PC**).

It minimizes to the tray.

## Command line

```text
wbm list                                  installed distros, state, size, last backup
wbm backups [--distro X]                  backups, newest first
wbm backup <distro>... | --all [--format tar|tar.gz|tar.xz|vhd] [--running fail|stop|skip] [--notes T] [--dest DIR] [--prune] [--live | --export] [--full]
wbm distro-options <distro> [--method export|live|default] [--increments on|off|default] [--new-full backups:N|days:N|monthly|never] [--exclude PATH]... [--include PATH]... [--pre CMD] [--post CMD] [--timeout S] [--suggest] [--reset]
wbm restore <file> --name NEW [--location DIR]
wbm replace <file> --distro X [--no-safety-snapshot] [--yes]
wbm clone <distro> <new-name> [--location DIR] [--stop-if-running]
wbm distro online [--json]                                the distros Microsoft's list offers (wsl --list --online)
wbm distro install <name> | --from-file FILE [--name NEW] [--location DIR] [--version 1|2] [--disk-size 40GB [--fixed-disk]] [--schedule NAME]
                                                          install one, never opened (its setup is yours, in a terminal); --schedule adds it to that schedule
wbm distro update <distro>... | --all [--no-safety-backup] [--stop-if-running] [--json]    its packages, with its own package manager, after a safety backup
wbm distro default <distro> | default-user <distro> <user>
wbm distro move <distro> <folder> | resize <distro> <size>    [--stop-if-running] [--no-safety-backup]
wbm distro compact <distro> [--stop-if-running]
wbm distro rename <distro> <new-name> [--stop-if-running]    its backups, options, schedules, shortcut and Terminal profile follow
wbm distro wsl-conf <distro> [--set section.key=value]... [--unset section.key]... [--restart] [--file]
wbm distro start <distro> | stop <distro>                 stop ends only that distro
wbm distro diagnose <distro> [--json]                     why it doesn't start, and what can be done (changes nothing in it)
wbm distro fix <distro> <fix> [--disk FILE] [--path P] [--no-copy]    a fix diagnose named; the disk is copied first when it writes inside
wbm distro convert <distro> 1|2 [--stop-if-running] [--no-safety-backup]
wbm distro delete <distro> --yes [--stop-if-running] [--no-safety-backup] [--even-if-managed]    nothing is deleted without --yes
wbm distro deleted | undelete <distro> [--location DIR] | forget <distro> --yes    deleted distros: list, bring back, remove for good
wbm wsl status                                          WSL's version and status, and what runs (wsl --update and wsl --shutdown do the rest)
wbm wsl default-version <1|2>                             the version new distros get
wbm browse <backup> [path] [--find TEXT]  what is inside a tar or tar.gz backup, folder by folder
wbm extract <backup> <path>... --to DIR [--overwrite]       take files or folders out to a folder on this PC
wbm put-back <backup> <path>... --into <distro> [--overwrite]    put them back into the distro, at the same paths
wbm bundle create FILE [--no-secrets] | show FILE       FILE can also be the settings copy kept with the backups
wbm bundle import FILE [--restore-all | --restore NAME...] [--backup-root DIR] [--install-root DIR]
                       [--no-settings] [--no-schedules] [--no-wslconfig] [--no-secrets] [--yes] [--trust] [--allow-host-access]
                                          set a new PC up from the old one; secrets are sealed with a passphrase (--passphrase-stdin)
wbm verify <file> | --all [--deep]
wbm encryption status | on [--password] [--key-file FILE] | off | show-key | password [--remove] | unlock [KEY-OR-FILE]
                                          encrypted backups: the recovery key is shown once; keep it (on asks for its last 5 characters)
wbm attention [--json] [--keep-folder-private]    what needs attention; exit code 1 when something does
wbm prune [--distro X] [--keep-last N ...] [--apply]      dry run unless --apply
wbm schedule add <name> --at 03:00 [--days mon,thu] [what] [--running skip|stop|fail] [--no-prune] [--logged-off] [--disabled]
             what: [--distro X]... (default: all distros) | --containers | --container X... | --image REF... | --volumes | --volume X...
wbm schedule list | show <name> | run <name> | enable <name> | disable <name> | remove <name>
                                          list: what, when, last run and its result, next run
wbm schedule add <name> --at 04:00 --restore-test [--distro X]... [--offsite]     a scheduled restore test
wbm schedule alert-add <name> --ntfy URL | --webhook URL | --healthchecks URL [--on-success] [--token T]
wbm schedule alert-remove <name> [URL] | alert-test <name>
wbm restore-test <distro>... | --all [--offsite]        restore the newest backup into a throwaway distro, check it starts, remove it
wbm offsite status [--json]               where the second copy goes, and how it stands
wbm offsite set [--folder PATH] [--name PC] [--auto true|false] [--containers true|false] [--verify-read-back true|false]
                [--keep-last N ...] [--plain] [--on | --off]   --plain: send copies as the backups are (settings from before v0.14)
wbm offsite test | sync [--no-prune] | list [--pc NAME | --pcs] | prune [--apply]
wbm offsite fetch <file or source>... | --all [--pc NAME] [--to DIR]      bring copies back as ordinary backups
wbm offsite key show | export FILE [--passphrase-stdin] | import FILE [--passphrase-stdin]    the key of copies encrypted before v0.14
wbm backup ... [--no-offsite]             (and the container backups) skip the automatic off-site copy
wbm history | version                     version: the app, update folder, data folder, WSL, kernel, features, wslc, storage, policy
wbm settings [show | set KEY VALUE]       the settings, shared with the app (showContainers, advanced, ...)
wbm settings data-folder                  where settings and history are kept
wbm update [--apply] [--feed URL|DIR]     look for a newer version of the app; --apply puts it in place
wbm setup [shortcut on|off | command on|off]   the Start menu shortcut and the wbm command for this copy
wbm --data-dir DIR <command> ...          keep settings and history in DIR (like WBM_DATA_DIR); must come first.
                                          Schedules made with it pass it on to their tasks.

wbm containers list                       containers (image, state, size) and images, last backup of each
wbm containers backups                    container and image backups, newest first
wbm containers backup <container>... | --all [--stop-if-running | --skip-running] [--no-compress] [--notes T] [--dest DIR] [--prune]
wbm containers backup-image <image>... [--no-compress] [--notes T] [--dest DIR] [--prune]
wbm containers backup-volume <volume>... | --all [--stop-if-running | --skip-running] [--no-compress] [--notes T] [--dest DIR] [--prune]
wbm containers restore <file> [--image REF] [--recreate NAME] [--volume-name NAME [--into-existing]] [--no-verify] [--allow-host-access]
wbm containers verify <file> | --all [--deep]
wbm containers prune [--container X | --image REF | --volume NAME] [--apply]    the retention settings, per container or image
```

Every command takes `--json` where it makes sense, and `--help` everywhere.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | Failed or cancelled; also `backup --all` (distros, containers or volumes) with nothing to back up |
| 2 | Usage error |
| 3 | Partly done (some distros, containers or images in a batch failed or were skipped) |

### Demo mode

Set `WBM_DEMO=1` to run any command against the fake WSL and wslc.

## Containers

WSL 3.0 or later, through `wslc`. The Containers page is off until switched on in Settings → App (it shows anyway while there are container backups); `wbm containers` works either way.
- **Backing up.** A container backup is the container's filesystem (`wslc export`) plus its settings: command, entrypoint, env, labels, ports, mounts, working directory and user. Volume contents aren't in it (back the volumes up with `backup-volume`). An image backup is `wslc save` output.
- **Where backups go.** All are gzipped by default, with a SHA-256 sidecar, under `<backupRoot>\wslc\containers\<name>\`, `<backupRoot>\wslc\images\<name>\` and `<backupRoot>\wslc\volumes\<name>\`.
- **Running containers.** A running container is refused unless you pass `--stop-if-running` (it's stopped for the export and started again afterwards) or `--skip-running`.
- **Volumes.** `wbm containers backup-volume` reads a volume's files through a throwaway container (the `volumeHelperImage` setting: Alpine 3.24.4 pinned by its digest, pulled the first time) that mounts it read-only and runs `tar`; owners, permissions and links are kept. A volume that a running container uses is refused unless you pass `--stop-if-running` (those containers are stopped for the read and started again) or `--skip-running`. Backups go under `<backupRoot>\wslc\volumes\<name>\`. `containers restore` fills a new volume (or, with `--into-existing`, one that exists: files of the same name are replaced, the others stay).
- **Restoring.** An image backup is loaded back under its original name. A container backup becomes an image (`--image`, default `wbm-restored/<name>:<timestamp>`). With `--recreate NAME`, you also get a container with the original settings. It's created but not started: run `wslc start NAME`.
- **What needs a yes (v0.14.5).** The settings and the image names come from the backup's note and archive, which anyone who can write the backup folder could change. So a restore that would give the container a folder of this PC, `--network host` or root, use clear settings of an encrypted backup, or load an image under another name than the backup's, lists that and stops; the app asks, and `wbm` goes ahead with `--allow-host-access`.
- **What `--recreate` brings back:** command, entrypoint, env, labels, ports, mounts (read-only stays read-only), tmpfs, working directory, user, stop timeout, memory and CPU limits, ulimits, the health check, and `host`/`none` networking.
  - A container on a network you created is told how to reconnect, because that network may not exist where you restore.
  - Hostname and stop signal can't be restored: `wslc inspect` doesn't report them.
  - Options your wslc doesn't support are left out, and the result names them.

## Off-site copies

- **Where:** a folder: a disk, a mapped drive, or a share such as `\\nas\backups` (Windows does the SMB, with the login it has for that server). SFTP was removed in v0.14; settings that pointed at an SFTP server say so and ask for a folder.
- **When:** after every backup made by the app or a scheduled run (switch it off with *Copy after every backup*), or when you press **Copy now** / run `wbm offsite sync`. It copies whatever isn't there yet, including backups an earlier run couldn't send. A copy that fails never undoes the local backup, but it counts as a problem: the run is "partly failed" (exit code 3), so its alerts fire.
- **How a copy is made:** a file goes to `name.partial`, is **read back and its SHA-256 compared**, and is only then renamed into place. A note (`name.json`) is written last: a copy without one isn't finished. Interrupted, it carries on at the byte it got to.
- **Layout:** `<location>/<PC name>/<distro>/…` and `…/wslc/containers|images/<name>/…`, so several PCs can share one place. On a new PC, set *This PC's folder there* to the old PC's name to reach its copies.
- **Its own retention:** keep last / daily / weekly / monthly, apart from the local rules, decided together with what's on this PC (so nothing is sent just to be removed). **Clean up…** shows what would go first. Backups on this PC are never touched by it.
- **Encryption:** a copy is the backup as it is: with backup encryption on (Settings → Encryption) the copy is the encrypted file. A backup made before encryption was turned on is not encrypted, and neither is its copy. Before v0.14 copies could be encrypted on their own, with a key of their own: those stay readable and aren't sent again; that key comes to another PC with a bundle or `wbm offsite key import` (the app no longer opens key files). While that old setting is still on, nothing unencrypted is sent: with backup encryption off nothing is copied until the choice is made again (turn on encryption, save the off-site settings, or `wbm offsite set --plain`), and with it on, backups made before it are left out (`--plain` sends them too).
- **Bringing a copy back:** **Bring back** (or `wbm offsite fetch`) downloads it, decrypts it if it was encrypted before v0.14, and checks it against its checksums; it's then an ordinary backup in your backup folder, ready to verify and restore.
- **Restore tests:** **Test a restore…** (Backups and Off-site pages), `wbm restore-test`, or a schedule of that kind. Only the throwaway distro it made itself (`wbm-restoretest-…`) is ever removed. It needs room for a copy of the distro.

## Where things live

| What | Default |
|---|---|
| Backups | `%USERPROFILE%\WSL-Backups\<distro>\<distro>_yyyyMMdd-HHmmss.<ext>` + `.json` sidecar |
| Installed, restored and cloned distros | `%USERPROFILE%\WSL\<name>` (the install folder in Settings) |
| What was last seen inside each distro (release, disk use), for Needs attention | `distro-facts.json` next to the settings |
| Encrypted backups | `<backup>.wbme` (for example `Ubuntu_20261108-101010.tar.gz.wbme`); the `.json` note beside it isn't encrypted |
| The backup encryption key | Windows' Credential Manager, `WslBackupManager:offsite-key:<id>` (the name it had when it was the off-site key's) |
| The password-sealed key, when a password is set | `WslBackupManager-key-<id>.json` beside the backups (one per key), and in the settings |
| Settings | `%APPDATA%\WslBackupManager\settings.json` (or `--data-dir`) |
| History | `%LOCALAPPDATA%\WslBackupManager\history.jsonl` (or `--data-dir`) |
| A copy of settings and schedules | `<backup folder>\WslBackupManager-config-<PC name>.json` (without passwords, keys, tokens or alert addresses) |
| The second copy | `<location>\<PC name>\<distro>\<backup>` + `.json` note (`<backup>.<key id>.wbme` for copies encrypted before v0.14) |
| Schedules | Task Scheduler folder `\WSL Backup Manager\` |
| The app | wherever you keep `WslBackupManager.exe` |
| The `wbm` command, when turned on | `%LOCALAPPDATA%\Programs\WslBackupManager\wbm.exe` |
| wslc's own storage (not ours) | `%LOCALAPPDATA%\wslc\sessions\<session>\storage.vhdx`, or under `session.storagePath` in `%LOCALAPPDATA%\wslc\settings.yaml` |

## Schedules

- **By default** a schedule runs only while you're signed in, with your normal (not elevated) rights. A backup missed while you were signed out or the PC was off runs at the next chance.
- **`--logged-off`** (an advanced option in the app) also runs it while you're signed out (Task Scheduler's "run whether user is logged on or not", with no password stored). Creating one needs an elevated prompt.
  - While you're signed out, such a run can't read Windows' Credential Manager (measured on Windows 10: every secret reads as missing). So encrypted backups fail then. The app warns about such a schedule, and a run that hits this says why.
- **Which containers a schedule sees.** wslc keeps an administrator's elevated containers apart from their normal ones (see Compatibility), so:
  - a container or image schedule made from a normal prompt backs up the containers a normal window sees;
  - one made from an elevated prompt runs with highest privileges and backs up the elevated ones;
  - with `--logged-off`, an administrator account always gets its full rights, so it backs up the elevated ones (measured on WSL 3.0.3).
  - `wbm schedule add` says so when it applies, and `wbm schedule show` names the wslc session.
- **Where to keep the app for such schedules.** A schedule with highest privileges, or one that runs while you're signed out from an administrator account, runs the app with full administrator rights. Keep `WslBackupManager.exe` in a folder only administrators can change (for example `C:\Program Files\WSL Backup Manager`) before making one: from Downloads or another folder of yours, a program running without those rights could replace it and be run with them at the next run. The app and `wbm schedule add` warn when that's the case.
- **Cleanup:** unless `--no-prune`, each run applies the retention settings to what it just backed up.
- **Alerts** (per schedule): failures by default, every run with "Every run" / `--on-success`. A run that fails outright (WSL or wslc not answering) is a failure too, and so is one that skipped everything it was meant to back up; skipping some is fine.
  - **ntfy:** a topic URL (ntfy.sh or your own server) gets a notification with a title, priority and the summary; an access token goes in as "Bearer".
  - **Webhook:** any URL gets the run as JSON (schedule, PC, success, exit code, summary, times).
  - **Healthchecks:** the ping URL gets `/start` when a run begins, then the URL itself or `/fail` with the summary; every run, so it notices when backups stop. The two are paired by a run id.
  - Alerts are sent by the scheduled runs, so a schedule made before v0.5 needs making again (Change → Save, or `schedule add --replace`) to say which schedule it is; `schedule alert-add` warns about that.
  - Tokens are kept in the settings, but left out of the copy kept in the backup folder (a bundle has them, sealed). Problems sending go to the history without the address's secret part (an ntfy topic, a check's id).

## Live backups

- **When:** per backup (*Live* in the Back up dialog, `wbm backup --live`), per distro (Backup settings, `wbm distro-options --method live`), or for every distro (Settings → Backups, `wbm settings set defaultMethod live`). The most specific one wins.
- **How:** the app runs GNU tar (or bsdtar) inside the distro as root, from `/`, on its own file system only (so `/proc`, `/sys`, `/dev`, `/mnt/c` and other mounts are left out but their mount points kept, as `wsl --export` does), and streams it out over standard output into the backup file, gzipping it on the Windows side. tar or tar.gz.
- **Measured on WSL 3.0.3:** about as fast as `wsl --export`, ten times faster than writing through `/mnt/c`; `wsl --export` stops a running distro, a live backup doesn't.
- **What survives a restore:** permissions, owners, xattrs, file capabilities, setuid, hard links, symlinks, fifos, device nodes, sparse files, times. **ACLs** are in the backup file, but `wsl --import` drops them (it does the same with its own exports, which don't even store them).
- **BusyBox's tar** (Alpine's default) can't do it; the app says to install tar (`apk add tar`). bsdtar works too (checked with 3.8.10).
- A file that changes while it's read is as it was at that moment; the result names such files. A distro that wasn't running is started for the backup and stopped again.
- **Commands before and after** (an advanced option in the app) run inside the distro as root, with nothing on their standard input and a time limit (10 minutes by default), which `timeout` keeps inside the distro. If the one before fails (a non-zero exit code: for several lines, the last one's, unless they start with `set -e`), there's no backup; the one after always runs. What they print goes to the history.
- With **wsl --export**, a distro started by the command before is stopped again for the export. A VHDX export then needs the other distros stopped too: WSL holds on to the disk while they run.

## Project layout

| Path | What it is |
|---|---|
| `src/WslBackupManager.Core` | Everything that talks to WSL: the `wsl.exe` wrapper, the Lxss registry reader, and the backup/restore/clone/verify/retention/scheduling services. Also `FakeWsl` for tests and demo mode. |
| `src/WslBackupManager.App` | WPF desktop app (MVVM, Fluent theme). Given wbm's arguments it runs them without a window, which is what scheduled tasks do. `--demo --smoke` runs its self-check. |
| `src/WslBackupManager.Cli` | the `wbm` commands (built into the app; `wbm.exe` on its own for development) |

## Build

```powershell
dotnet build WslBackupManager.slnx
src\WslBackupManager.App\bin\Debug\net10.0-windows\WslBackupManager.exe --demo --smoke   # app self-test, exit code 0 = passed
```

The self-test runs the app's pages against a fake WSL (the app's demo data).

The one-file exe, as the releases are built:

```powershell
dotnet publish src\WslBackupManager.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o artifacts
```

That writes `artifacts\WslBackupManager.exe`. A build made this way has no update address, so it looks for updates only once you set one (`wbm settings set updateFeed <url-or-folder>`, or Settings → App), and then installs only updates signed with the publisher's key; being one file, it can make the `wbm` command (Settings → App), which the `dotnet build` one can't.

The tests (unit tests, and end-to-end tests against real WSL) aren't in this repository: it has the source code of each release, and development happens elsewhere.
