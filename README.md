# backspace-import

Moves your [Duplicacy](https://duplicacy.com/) backups into
[Backspace](https://github.com/backspace-backup/backspace) in one command.
It reads Duplicacy Web Edition, the Duplicacy command line and duplicacy-util.
Each Duplicacy repository becomes a Backspace backup of the same folder, each
storage a Backspace destination beside it, and your filters come along.

**Nothing of Duplicacy's is changed or deleted.** Your old backups stay
where they are and stay readable with Duplicacy. Backspace starts new backups
beside them, so you can keep both until you are happy.

## Quick start

**1. Install Backspace 1.8.0 or later** from its
[download page](https://backspace-backup.github.io/) and open it once. On
Windows this also installs the .NET runtime this tool needs.

**2. Download this tool** for your computer and put it in the same folder as
Backspace (on a Mac, anywhere: it finds Backspace in Applications):

| Computer | Download |
|---|---|
| Windows | [backspace-import-windows-x64.exe](https://github.com/backspace-backup/backspace-import/releases/latest/download/backspace-import-windows-x64.exe) |
| Mac with Apple silicon (M1 or later) | [backspace-import-macos-arm64](https://github.com/backspace-backup/backspace-import/releases/latest/download/backspace-import-macos-arm64) |
| Mac with Intel | [backspace-import-macos-x64](https://github.com/backspace-backup/backspace-import/releases/latest/download/backspace-import-macos-x64) |
| Linux (x64) | [backspace-import-linux-x64](https://github.com/backspace-backup/backspace-import/releases/latest/download/backspace-import-linux-x64) |
| Linux (ARM) | [backspace-import-linux-arm64](https://github.com/backspace-backup/backspace-import/releases/latest/download/backspace-import-linux-arm64) |

**3. Open a terminal in that folder and run it** with the folder your
Duplicacy setup is in:

| You use | Folder to give |
|---|---|
| Web Edition | `.duplicacy-web` in your user folder (`C:\ProgramData\.duplicacy-web` when it runs as a Windows service) |
| Command line | The folder Duplicacy backs up, the one holding `.duplicacy` |
| duplicacy-util | The folder of its setup |

First without `--apply`: it only shows what it would create. The examples are
for Web Edition.

Windows (PowerShell):

```powershell
.\backspace-import-windows-x64.exe "$HOME\.duplicacy-web"
.\backspace-import-windows-x64.exe "$HOME\.duplicacy-web" --apply
```

Mac or Linux (use the file name you downloaded):

```sh
chmod +x backspace-import-macos-arm64
xattr -d com.apple.quarantine backspace-import-macos-arm64   # Mac only: lets it run
./backspace-import-macos-arm64 ~/.duplicacy-web
./backspace-import-macos-arm64 ~/.duplicacy-web --apply
```

**4. Open Backspace.** Your backups are there. Click **Run now** on each to
make its first backup, or let it run at its schedule (Web Edition's, otherwise daily at 20:00).

### What `--apply` asks you

- **Dropbox, Google Drive, OneDrive:** your browser opens to sign in, as when
  you add one in Backspace.
- **S3:** the access key and secret key. They go straight to Backspace's
  saved passwords and are never written to a file.
- **Network share given as `smb://`:** its password, handled the same way.
- **Old snapshots**, when no Web Edition prune job removed any: keep everything,
  as in Duplicacy, or use Backspace's default cleanup.
- **Your saved-passwords password**, only if you gave Backspace one.

Web Edition keeps its passwords encrypted in `duplicacy.json`. The tool doesn't
read them, which is why it asks.

Backspace makes an encryption password for each new destination and saves it.
**The tool shows it once: keep a copy somewhere safe.** Running the tool again
adds only what is missing.

### If something doesn't work

- **"Backspace wasn't found":** put the tool beside Backspace, or name it:
  `--backspace C:\path\to\Backspace.exe` (on Linux, the `Backspace` file in
  its folder).
- **"No Duplicacy repositories found" with Web Edition:** give the folder that
  holds `duplicacy.json`. If the setup it shows is empty or old, Web Edition
  runs as a Windows service and its setup is in `C:\ProgramData\.duplicacy-web`.
- **Something not carried over** (see below) is named in the preview, so you
  can add it in Backspace yourself.

`--json` prints the plan as the JSON Backspace's `--add-destination` and
`--add-backup` read, to review it or feed it to your own script.

## What is carried over

| Duplicacy | Backspace |
|---|---|
| Repository folder (Web Edition: a backup's directory) | The backup's source folder |
| Snapshot id | The backup's name |
| Each storage | A destination beside it: a `Duplicacy` folder in the path becomes `Backspace`, otherwise the folder gets ` (Backspace)`. A storage that is a whole drive or share gets a `Backspace` folder in it. Dropbox uses Backspace's own app folder. |
| Storage on another drive | An external drive, matched by its name: read from the drive, or while it is unplugged from a run script's `wmic … VolumeName='…'` check |
| Filters (`e:`/`i:` and `+`/`-` lines) | restic rules with the same meaning, each under a `# was:` comment naming its line |
| Web Edition schedules | The backup's schedule: daily, on chosen days, or every so many hours. A backup in several schedules takes the most frequent |
| Web Edition prune jobs | Retention rules. Without any, `--apply` asks whether to keep everything or use Backspace's default cleanup |
| Web Edition copy jobs | A second destination: Backspace backs up to both storages |
| Web Edition: one folder backed up to several storages | One backup with several destinations, when the filters are the same |
| Web Edition options `-threads`, `-limit-rate` | Threads, speed limit |
| duplicacy-util yaml: threads, `vss`, prune `keep` | Threads, shadow copies, retention rules (Backspace reads `n:m` rules as they are) |

Not carried over: your existing Duplicacy snapshots, schedules outside Web
Edition (Backspace's default is daily at 20:00, change it in the backup),
check jobs (Backspace has its own checks), maximum run times, email, reports
and Healthchecks settings. Backspace has no destination for sftp, WebDAV, B2,
Azure, Google Cloud Storage and a few others, OneDrive for work or school,
Google shared drives, and MinIO without HTTPS. Its shortest interval is an
hour, and a backup that runs every so many hours does so every day of the
week. The tool names each thing it leaves out of a Web Edition setup, and each
storage it leaves out of any.

### How filters are converted

Duplicacy lets the first matching line decide, restic the last, so each run of
lines is written in restic's order. A rule tied to the top of the backed-up
folder (`^Apps/…`) becomes a rule from the top of the drive with the folder's
path (`?:/Users/me/Dropbox/Apps/…`); the others match at any depth. A line no
restic rule can express is named in a `# Not converted` comment rather than
guessed. Restic's rules cannot tell files from folders, so two cases differ: a
folder named like a file-only rule (such as `\.tmp$`) is skipped with its
contents, and files lying directly in a folder kept only to reach a subfolder
are kept. On Windows a line without `(?i)` ignores case too, as Backspace's
rules all do there.

Backspace's recommended exclusions are added only to a backup whose repository
had no filters; otherwise tick them in the backup's Filters tab.

## Building

```
dotnet test backspace-import.slnx
dotnet publish src/BackspaceImport -c Release
```

`tests/e2e/run.mjs` imports a Duplicacy repository and a Web Edition setup into
a real Backspace, backs them up and restores them; the Tests workflow runs it on Windows and Linux with the
latest Backspace release.

## License

BSD 2-Clause, as Backspace.
