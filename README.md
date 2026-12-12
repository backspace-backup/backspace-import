# backspace-import

Moves a [Duplicacy](https://duplicacy.com/) setup into
[Backspace](https://github.com/backspace-backup/backspace): each repository
becomes a Backspace backup of the same folder, each storage a Backspace
destination beside it, with the filters converted to restic rules that mean
the same thing.

Your Duplicacy storages and their history are left as they are. Backspace
starts new backups beside them, so both keep working until you decide to
remove Duplicacy.

## Download

From [Releases](https://github.com/backspace-backup/backspace-import/releases):
one program per system. The Windows one needs the .NET 10 runtime, which
Backspace for Windows installs too.

It works with Backspace 1.7.0 or later on Windows, and 1.8.0 or later on Linux and macOS (earlier Linux and macOS downloads could not run a backup).

## Use

Look first. This changes nothing:

```
backspace-import C:\Users\me\Documents
```

The folder is a Duplicacy repository (the one holding `.duplicacy`), or a
folder holding several, as duplicacy-util sets them up. The tool lists each
destination and backup it would create.

It reads the command-line Duplicacy and duplicacy-util. The Web Edition keeps its
setup in `duplicacy.json`, which the tool doesn't read: add those backups in
Backspace by hand.

Then create them:

```
backspace-import C:\Users\me\Documents --apply
```

It finds Backspace beside itself or on the PATH; otherwise give it with
`--backspace C:\path\to\Backspace.exe`. It creates everything through
Backspace's own commands for scripts, so Backspace checks each one as if you
had made it in its window. Running it again adds only what is missing.

- **Cloud destinations** (Dropbox, Google Drive, OneDrive): your browser opens
  to sign in, as when you add one in Backspace.
- **S3 destinations**: the tool asks for the access key and secret key. They go
  straight to Backspace's saved passwords and are never written to a file.
- **Encryption**: Backspace makes each new destination's password and saves it.
  The tool prints it once: keep a copy somewhere safe.

`--json` prints the plan as the JSON Backspace's `--add-destination` and
`--add-backup` read, to review it or feed it to your own script.

## What is carried over

| Duplicacy | Backspace |
|---|---|
| Repository folder | The backup's source folder |
| Snapshot id | The backup's name |
| Each storage | A destination beside it: a `Duplicacy` folder in the path becomes `Backspace`, otherwise the folder gets ` (Backspace)`. Dropbox uses Backspace's own app folder. |
| Storage on another drive | An external drive, matched by its name: read from the drive, or while it is unplugged from a run script's `wmic … VolumeName='…'` check |
| Filters (`e:`/`i:` and `+`/`-` lines) | restic rules with the same meaning, each under a `# was:` comment naming its line |
| duplicacy-util yaml: threads, `vss`, prune `keep` | Threads, shadow copies, retention rules (Backspace reads `n:m` rules as they are) |

Not carried over: schedules (Backspace's default is daily at 20:00, change it
in the backup), email and Healthchecks settings, sftp, B2, Azure, Wasabi and
other storages Backspace has no destination for, and OneDrive for work or
school. The tool names each one it leaves out.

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

`tests/e2e/run.mjs` imports a Duplicacy repository into a real Backspace, backs
it up and restores it; the Tests workflow runs it on Windows and Linux with the
latest Backspace release.

## License

BSD 2-Clause, as Backspace.
