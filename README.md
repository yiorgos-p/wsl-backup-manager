# WSL Backup Manager

Back up your WSL distros, on a schedule, with a second copy somewhere else, and get them back when something goes wrong. A Windows desktop app and a command-line tool (`wbm`) that share one engine.

**Free and open source** ([MIT](LICENSE)). **[Download](../../releases/latest).** **Beta:** it is tested end to end against real WSL, but so far on one PC and a Windows 10 virtual machine only (see [Requirements](#requirements)). Until it has run on more, keep another backup, made some other way (a plain `wsl --export`, say), of anything you can't lose, and please [report what breaks](../../issues). Not affiliated with Microsoft.

![The Distros page, with the app's demo data](docs/images/distros.png)

## What it does

- **Back up.** One click per distro, or all of them, as tar.gz or a VHDX disk image, each with a SHA-256 checksum. A distro can be backed up while it runs (live), so nothing stops.
- **On a schedule.** Daily or weekly through Windows Task Scheduler, without a window. Missed runs catch up. Old backups are cleaned up by your rules (keep the last N, daily, weekly, monthly; pinned ones stay). A failed run can tell you through ntfy, a webhook or Healthchecks.
- **A second copy.** Every backup can also go to a folder or a share: a NAS (`\\nas\backups`), a USB drive, a OneDrive folder. Each copy is read back and checked, and an interrupted copy carries on where it stopped.
- **Restore.** As a new distro, or in place of the old one (a safety snapshot is taken first, and put back if the restore fails). Afterwards the distro opens as your user again, not as root.
- **Take single files out.** Browse a backup, search it, and copy files or folders out without restoring the whole distro.
- **Know your backups work.** A restore test puts the newest backup into a throwaway distro, checks that it starts, and removes it, by hand or on a schedule. **Needs attention** says which distros haven't been backed up lately, whose release is going out of support, and what else needs a look.
- **Rescue a distro that won't start.** Diagnose says why, in plain words and in WSL's own, and offers the fix: make the disk writable, point WSL at a moved disk, repair the file system, put a missing shell back from a backup, and more. A fix that writes into the distro copies its disk first (unless you untick that).
- **Install a distro** from Microsoft's own list (or a file), under the name and in the folder you choose, and add it to a backup schedule straight away.
- **Update a distro's packages**, one or all, with its own package manager, after a safety backup. If it doesn't start afterwards, the app offers to put it back.
- **Everyday care.** Clone, move a distro's disk, resize or compact it, change its default user, edit its `wsl.conf`, convert between WSL 1 and 2, delete it with a safety backup first (and bring it back from **Recently deleted**).
- **Move to a new PC.** One bundle file with your settings, schedules and the list of what to bring back; secrets are sealed with a passphrase.
- **Encryption (opt-in, experimental).** Backups encrypted with AES-256 as they are written (a VHDX disk image is exported first and encrypted straight after), with a recovery key and an optional password. The small `.json` file beside each backup (for a distro: its name, dates, sizes, your notes, where it was installed and the paths you left out) is not encrypted, and the key is kept on this PC in Windows' Credential Manager: encryption protects the backup drive and the off-site copy, not this PC. The file format is the app's own and hasn't been reviewed outside yet.

More, for those who want it, in **Settings → App**:
- **Show advanced options:** incremental backups, plain tar and tar.xz, commands before and after a backup, putting files back into a distro, renaming a distro, scheduled restore tests, schedules that run while you're signed out.
- **Show the Containers page:** backups of WSL's own containers, images and volumes (`wslc`, WSL 3.0 and later).

![The Backups page, with the app's demo data](docs/images/backups.png)

Everything, in detail: **[the full guide](docs/guide.md)**.

## Safe by default

- Backups get unique, timestamped names and are never overwritten. Every `wsl.exe` result is checked.
- Backing up a running distro with `wsl --export` stops it, so the app asks first (a live backup doesn't stop it).
- A backup never takes the last of a drive: 2% of it (1 to 10 GiB) stays free.
- Deleting or replacing a distro asks first, and takes a safety backup first unless you say not to.
- Updates are signed: the app only installs a new version its publisher signed.
- The backup folder the app makes can be opened only by you and this PC's administrators (and Windows itself), on a local NTFS or ReFS drive. **Needs attention** says when a backup folder is open to other accounts, or on a drive that keeps no permissions (FAT, exFAT) while encryption is off. A network share isn't checked: who can read it is set on the server.

## Getting started

1. **Download `WslBackupManager.exe`** from the [latest release](../../releases/latest) **and run it.** Nothing to install, no administrator needed. The exe isn't code-signed yet, so Windows may say "Windows protected your PC" the first time: choose **More info**, then **Run anyway**.
2. **Back up:** **Back up all…** on the Distros page, or **Back up now** on a distro.
3. **Schedule it:** the Schedules page, **New schedule…**.
4. **Keep a second copy:** the Off-site page, **Set up…**, and choose a folder or share.

Settings → App can add a Start menu shortcut and the `wbm` command to your terminals.

**Updates.** The app looks for a newer version on this repository's Releases page when it starts. If there is one, a line under the version number in the app's window says so (and a notification, when the window isn't in front), and Settings → App offers to install it; nothing is installed until you say so, and the same page turns the check off. The app itself contacts nothing else, apart from the alerts you set up. What you ask for (installing a distro, updating its packages, the small helper image for container volumes) is downloaded by WSL or by the distro, not by the app.

**To try it without touching anything:** `WslBackupManager.exe --demo` runs the app against a fake WSL in a temp folder.

## Requirements

- Windows 10 or 11 (x64) with the WSL app, version 2.0 or later (`wsl --version` shows it). This is the app's version, not "WSL 2": WSL 1 and WSL 2 distros are both backed up. Container backups need the WSL app 3.0 or later.
- **Tested for real on:** one PC with Windows 11 (WSL 3.0.3 at first, 3.0.5 since), and a Windows 10 22H2 virtual machine (Hyper-V) on that same PC: with its built-in WSL (start-up, and a WSL 1 distro backed up, checked and restored, also encrypted), with WSL 3.0.3, and with WSL 2.7.14 (everything but containers, which need WSL 3.0). Older 2.x versions are supported by reading what WSL can do from its own help, but haven't been run for real.
- Nothing else: the exe brings its own .NET runtime.

## Command line

```text
wbm list                                  distros, state, size, last backup
wbm backup <distro>... | --all            back up (--format tar.gz|vhd, --live, --running stop|skip|fail)
wbm backups [--distro X]                  backups, newest first
wbm restore <file> --name NEW             restore as a new distro
wbm replace <file> --distro X --yes       restore in place, with a safety snapshot
wbm schedule add <name> --at 03:00 [--days mon,thu]
wbm offsite set --folder \\nas\backups    then: wbm offsite sync | list | fetch
wbm restore-test <distro>                 restore into a throwaway distro, check it starts
wbm distro diagnose <distro>              why it won't start, and what can be done
wbm attention                             what needs a look; exit code 1 when something does
```

Every command has `--help`, and `--json` where it makes sense. The full list: [the guide](docs/guide.md#command-line).

## Build

```powershell
dotnet build WslBackupManager.slnx
src\WslBackupManager.App\bin\Debug\net10.0-windows\WslBackupManager.exe --demo --smoke   # the app's self-test
```

The project layout is in [the guide](docs/guide.md#project-layout). The tests (unit tests, and end-to-end tests against real WSL) aren't in this repository.

## Problems, security, contributing

- **Something broke?** [Open an issue](../../issues).
- **Found a security problem?** Please report it privately (**Security → Report a vulnerability** on this repository), not as an issue.
- **Contributing.** This repository has the source code of each release; development happens elsewhere. Issues are welcome. Please open an issue before a pull request.

## Background

WSL Backup Manager is a spiritual successor to [WSL-Snapshot-Manager-Improved](https://github.com/yiorgos-p/WSL-Snapshot-Manager-Improved), which was itself based on [WSL-Snapshot-Manager](https://github.com/ekinakkaya/WSL-Snapshot-Manager) by ekinakkaya. It was written from scratch: no code was carried over from either.

## Licence

[MIT](LICENSE): free to use, change and share, with no warranty.

This is an independent project. It isn't made, endorsed or supported by Microsoft. Windows and WSL (Windows Subsystem for Linux) are Microsoft's; the names are used here only to say what the app works with.
