using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackspaceImport;

/// <summary>
/// Reads a Duplicacy setup and plans the Backspace
/// destinations and backups that replace it. Three layouts:
///
/// 1. **One repository**: the folder holds <c>.duplicacy/preferences</c>
///    itself (anyone who ran <c>duplicacy init</c> in it).
/// 2. **A parent of several** (duplicacy-util): one subfolder per repository,
///    each with its own <c>.duplicacy</c>, and the per-repository
///    <c>&lt;name&gt;.yaml</c> files beside them.
///
/// 3. **Web Edition**: its <c>duplicacy.json</c>, read by
///    <see cref="DuplicacyWebSetup"/>.
///
/// Nothing is written. Duplicacy's storages are left as they are: Backspace
/// starts new restic backups beside them.
/// </summary>
public static class DuplicacySetup
{
    /// <summary>Plans the import of <paramref name="folder"/>.
    /// <paramref name="drives"/> answers questions about drive letters
    /// (tests give their own).</summary>
    public static ImportPlan Read(string folder, IDrives? drives = null)
    {
        drives ??= new SystemDrives();
        if (DuplicacyWebSetup.Find(folder) is { } webDir)
        {
            var web = new ImportPlan { Folder = webDir };
            DuplicacyWebSetup.Read(web, webDir, drives);
            return web;
        }
        var plan = new ImportPlan { Folder = folder };
        if (!Directory.Exists(folder))
        {
            plan.Errors.Add($"{folder} does not exist.");
            return plan;
        }

        var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var selfIsRepo = PreferencesDirectory(folder) is not null;
        var repoDirs = selfIsRepo
            ? new List<string> { trimmed }
            : Directory.GetDirectories(folder).Where(d => PreferencesDirectory(d) is not null).ToList();
        // duplicacy-util keeps the yaml files beside the repositories.
        var yamlDir = selfIsRepo ? Path.GetDirectoryName(trimmed) ?? folder : folder;

        if (repoDirs.Count == 0)
        {
            if (DuplicacyWebSetup.FindBelow(folder) is { } below) return Read(below, drives);
            plan.Errors.Add("No Duplicacy repositories found. Give the folder that contains your .duplicacy folder, a parent folder that contains several, or Duplicacy Web Edition's .duplicacy-web folder.");
            return plan;
        }

        // A restore profile (duplicacy-util users keep e.g. local_c_restored
        // next to local_c) reuses the snapshot id and storage of the backup
        // it restores. The folder named after its snapshot id is the backup.
        repoDirs = repoDirs
            .OrderBy(d => string.Equals(Path.GetFileName(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), PeekSnapshotId(d), StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repoDir in repoDirs)
        {
            var rawName = Path.GetFileName(repoDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!;
            try
            {
                var id = PeekSnapshotId(repoDir);
                if (id is not null && !ids.Add(id))
                {
                    plan.Notes.Add($"{rawName}: skipped, it uses the same snapshot id «{id}» as a repository already planned (likely a restore profile).");
                    continue;
                }
                PlanOne(plan, yamlDir, repoDir, SanitizeName(rawName), drives);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                plan.Errors.Add($"{rawName}: {ex.Message}");
            }
        }
        return plan;
    }

    /// <summary>A backup name Backspace accepts everywhere it uses one:
    /// letters, digits, <c>-</c> and <c>_</c>.</summary>
    public static string SanitizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "imported";
        var chars = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') chars.Append(ch);
            else if (char.IsWhiteSpace(ch)) chars.Append('_');
        }
        var name = chars.ToString().Trim('_', '-');
        return name.Length == 0 ? "imported" : name;
    }

    private static string? PeekSnapshotId(string repoDir)
    {
        try
        {
            var dir = PreferencesDirectory(repoDir);
            if (dir is null) return null;
            var prefs = ReadPreferences(Path.Combine(dir, "preferences"));
            return prefs.Count > 0 && !string.IsNullOrWhiteSpace(prefs[0].Id) ? prefs[0].Id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static List<Preference> ReadPreferences(string path) =>
        JsonSerializer.Deserialize<List<Preference>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

    /// <summary>
    /// Where a repository keeps its preferences and filters. Plain Duplicacy
    /// uses a <c>.duplicacy</c> folder. With <c>-pref-dir</c>, which
    /// duplicacy-util setups use, <c>.duplicacy</c> is a one-line file naming
    /// the folder that holds them, often the repository folder itself.
    /// </summary>
    internal static string? PreferencesDirectory(string repoDir)
    {
        var marker = Path.Combine(repoDir, ".duplicacy");
        if (File.Exists(Path.Combine(marker, "preferences"))) return marker;
        if (File.Exists(marker))
        {
            try
            {
                var named = File.ReadAllText(marker).Trim().Trim('"');
                if (named.Length > 0)
                {
                    var target = Path.IsPathRooted(named) ? named : Path.GetFullPath(Path.Combine(repoDir, named));
                    if (File.Exists(Path.Combine(target, "preferences"))) return target;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            // A copied setup still names the original folder; its own files win.
            if (File.Exists(Path.Combine(repoDir, "preferences"))) return repoDir;
        }
        return null;
    }

    private static void PlanOne(ImportPlan plan, string yamlDir, string repoDir, string fallbackName, IDrives drives)
    {
        var prefsDir = PreferencesDirectory(repoDir) ?? repoDir;
        var prefs = ReadPreferences(Path.Combine(prefsDir, "preferences"));
        if (prefs.Count == 0)
        {
            plan.Notes.Add($"{fallbackName}: skipped, its preferences name no storage.");
            return;
        }

        // The snapshot id is the name Duplicacy itself uses; for
        // duplicacy-util layouts it usually equals the folder name.
        var name = !string.IsNullOrWhiteSpace(prefs[0].Id) ? SanitizeName(prefs[0].Id) : fallbackName;
        if (plan.Backups.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = SanitizeName(name + "_" + fallbackName);

        var yaml = ReadFirstExistingYaml(yamlDir, name, fallbackName);
        var backup = new PlannedBackup { Name = name, DuplicacyFolder = repoDir };
        var source = prefs[0].Repository;
        if (string.IsNullOrWhiteSpace(source) || source == ".") source = repoDir;
        backup.SourcePaths.Add(source);

        var filtersPath = Path.Combine(prefsDir, "filters");
        ApplyFilters(backup, File.Exists(filtersPath) ? File.ReadAllText(filtersPath) : null);

        foreach (var p in prefs)
        {
            var destination = PlanDestination(plan, p.Storage ?? "", yamlDir, drives);
            if (destination is null) continue;
            if (backup.Targets.Any(t => t.Destination == destination.Name)) continue;
            backup.Targets.Add((destination.Name, LookupThreads(yaml, p.Name)));
        }
        if (backup.Targets.Count == 0)
        {
            plan.Notes.Add($"{name}: skipped, none of its storages can be a Backspace destination.");
            return;
        }

        var firstStorage = yaml.Storage?.FirstOrDefault();
        backup.Threads = firstStorage?.Threads;
        backup.UseVss = firstStorage?.Vss ?? true;
        backup.KeepPolicy = yaml.Prune?.FirstOrDefault()?.Keep;
        plan.Backups.Add(backup);
    }

    internal static void ApplyFilters(PlannedBackup backup, string? filters)
    {
        if (filters is null) return;
        var converted = DuplicacyFilterConverter.Convert(filters, backup.SourcePaths);
        // Nothing to convert: Backspace's recommended exclusions instead.
        backup.FiltersText = converted.Length == 0 ? null : converted;
        backup.UnconvertedFilterLines = Regex.Matches(converted, "^# Not converted", RegexOptions.Multiline).Count;
    }

    /// <summary>The destination beside the storage at <paramref name="url"/>,
    /// added to the plan once; null, with a note, when Backspace has none
    /// for it.</summary>
    internal static PlannedDestination? PlanDestination(ImportPlan plan, string url, string scriptDir, IDrives drives)
    {
        if (url.Length == 0) return null;
        var (kind, subpath) = Split(url);
        if (kind is null)
        {
            plan.Notes.Add($"Storage «{url}»: skipped, Backspace has no destination of this kind.");
            return null;
        }
        if (kind == "OneDriveBusiness")
        {
            plan.Notes.Add($"Storage «{url}»: skipped, Backspace doesn't support OneDrive for work or school yet.");
            return null;
        }

        if (kind == "PlainHttpS3")
        {
            plan.Notes.Add($"Storage «{url}»: skipped, Backspace connects to S3 storages over HTTPS only.");
            return null;
        }
        if (kind == "GoogleDrive" && subpath.Split('/')[0].Contains('@'))
        {
            plan.Notes.Add($"Storage «{url}»: skipped, Backspace doesn't support Google shared drives.");
            return null;
        }

        var d = new PlannedDestination { Kind = kind, PathOrSubpath = subpath, DuplicacyStorage = url };
        if (url.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
        {
            // Backspace opens shares by their Windows path; elsewhere a share is a mounted folder.
            if (!drives.HasNetworkPaths || SmbShare(subpath) is not { } share)
            {
                plan.Notes.Add($"Storage «{url}»: skipped, Backspace can't open this share by its address. Connect the share and add its folder in Backspace.");
                return null;
            }
            (d.NetworkUsername, d.PathOrSubpath) = share;
        }
        if (kind == "S3Compatible") ApplyS3Url(d, subpath);
        if (kind == "LocalFolder" && url.Length >= 2 && url[1] == ':')
        {
            var letter = url[..2].ToUpperInvariant();
            d.ExpectedDriveLetter = letter;
            var label = drives.Label(letter);
            if (label is not null)
            {
                d.ExpectedVolumeLabel = label;
                if (!drives.IsSystemDrive(letter)) d.Kind = "ExternalDrive";
            }
            // A letter not connected while importing is almost always a
            // removable drive: as an external drive, its backup is skipped
            // while it is unplugged.
            else if (!drives.IsSystemDrive(letter)) d.Kind = "ExternalDrive";
            // Duplicacy has no drive-name setting; run scripts often checked the drive themselves.
            if (d.ExpectedVolumeLabel is null && VolumeLabelFromScripts(scriptDir, letter) is { } scripted)
                d.ExpectedVolumeLabel = scripted;
        }

        // Backspace starts a new restic repository and must never write into
        // Duplicacy's storage, which stays usable. Only Dropbox is safe as
        // is: each app has its own folder there.
        if (kind != "DropboxAppScoped" && d.PathOrSubpath.Length > 0)
            d.PathOrSubpath = BesideDuplicacyStorage(d.PathOrSubpath);
        else if (kind == "S3Compatible" && d.PathOrSubpath.Length == 0)
            d.PathOrSubpath = "backspace";
        d.Name = DisplayName(d);

        var existing = plan.Destinations.FirstOrDefault(x => x.Key == d.Key);
        if (existing is not null) return existing;
        var baseName = d.Name;
        for (var n = 2; plan.Destinations.Any(x => string.Equals(x.Name, d.Name, StringComparison.OrdinalIgnoreCase)); n++)
            d.Name = $"{baseName} ({n})";
        plan.Destinations.Add(d);
        return d;
    }

    /// <summary>Backspace's destination kind for a Duplicacy storage URL and
    /// the part after its scheme; null kind for storages Backspace has no
    /// destination for (sftp, b2, azure…).</summary>
    internal static (string? Kind, string Subpath) Split(string url)
    {
        static bool Has(string url, string scheme) => url.StartsWith(scheme, StringComparison.OrdinalIgnoreCase);
        if (Has(url, "dropbox://")) return ("DropboxAppScoped", url["dropbox://".Length..]);
        if (Has(url, "one://")) return ("OneDrivePersonal", url["one://".Length..]);
        if (Has(url, "odb://")) return ("OneDriveBusiness", url["odb://".Length..]);
        if (Has(url, "gcd://")) return ("GoogleDrive", url["gcd://".Length..]);
        if (Has(url, "s3://")) return ("S3Compatible", url["s3://".Length..]);
        if (Has(url, "wasabi://")) return ("S3Compatible", url["wasabi://".Length..]);
        if (Has(url, "minios://")) return ("S3Compatible", url["minios://".Length..]);
        if (Has(url, "minio://")) return ("PlainHttpS3", url["minio://".Length..]);
        if (Has(url, "smb://")) return ("NetworkShare", url["smb://".Length..]);
        if (url.StartsWith(@"\\", StringComparison.Ordinal)) return ("NetworkShare", url);
        if (Regex.IsMatch(url, "^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase)) return (null, url);
        return ("LocalFolder", url);
    }

    /// <summary>
    /// Duplicacy packs region, endpoint, bucket and folder into one URL:
    /// <c>s3://region@endpoint/bucket/folder</c>; region and endpoint are
    /// optional (<c>bucket/folder</c>).
    /// </summary>
    internal static void ApplyS3Url(PlannedDestination d, string subpath)
    {
        if (subpath.Length == 0) return;
        var rest = subpath;
        var at = rest.IndexOf('@');
        // Web Edition writes "e2" there for IDrive e2: a marker, not a region.
        if (at > 0) { d.S3Region = rest[..at] is "e2" ? null : rest[..at]; rest = rest[(at + 1)..]; }
        var slash = rest.IndexOf('/');
        if (slash < 0) { d.S3Bucket = rest; d.PathOrSubpath = ""; return; }
        var first = rest[..slash];
        var afterFirst = rest[(slash + 1)..];
        // An endpoint is a host name, so it has a dot.
        if (first.Contains('.'))
        {
            d.S3Endpoint = first;
            var next = afterFirst.IndexOf('/');
            if (next < 0) { d.S3Bucket = afterFirst; d.PathOrSubpath = ""; }
            else { d.S3Bucket = afterFirst[..next]; d.PathOrSubpath = afterFirst[(next + 1)..]; }
        }
        else
        {
            d.S3Bucket = first;
            d.PathOrSubpath = afterFirst;
        }
    }

    /// <summary><c>me@nas/share/folder</c>, as in <c>smb://me@nas/share/folder</c>:
    /// the user and <c>\\nas\share\folder</c>. Null when it names no share, or
    /// a port, which a Windows path can't hold.</summary>
    internal static (string? User, string Path)? SmbShare(string subpath)
    {
        var parts = subpath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var at = parts[0].LastIndexOf('@');
        var user = at > 0 ? parts[0][..at] : null;
        var server = parts[0][(at + 1)..];
        if (server.EndsWith(":445", StringComparison.Ordinal)) server = server[..^4];
        if (server.Length == 0 || server.Contains(':')) return null;
        return (user, @"\\" + string.Join('\\', parts.Skip(1).Prepend(server)));
    }

    /// <summary>
    /// Where Backspace keeps its own backup next to a Duplicacy storage:
    /// a "Duplicacy" folder in the path becomes "Backspace"
    /// (<c>M:\Backup\Duplicacy\local_dropbox</c> becomes
    /// <c>M:\Backup\Backspace\local_dropbox</c>); otherwise the last folder
    /// gets a " (Backspace)" suffix. Restic refuses a folder that already
    /// holds a repository, and Duplicacy's storage has a config file too. A
    /// storage that is a whole drive or share has nothing beside it: a
    /// "Backspace" folder in it, which Duplicacy ignores.
    /// </summary>
    internal static string BesideDuplicacyStorage(string path)
    {
        var separator = path.Contains('\\') ? '\\' : '/';
        if (Regex.IsMatch(path, @"^([A-Za-z]:[\\/]?|\\\\[^\\]+\\[^\\]+\\?|/)$"))
            return path.TrimEnd('\\', '/') + (path.StartsWith('/') ? '/' : '\\') + "Backspace";
        var parts = path.TrimEnd('\\', '/').Split(separator);
        for (var i = parts.Length - 1; i >= 0; i--)
            if (string.Equals(parts[i], "Duplicacy", StringComparison.OrdinalIgnoreCase))
            {
                parts[i] = "Backspace";
                return string.Join(separator, parts);
            }
        parts[^1] += " (Backspace)";
        return string.Join(separator, parts);
    }

    private static string DisplayName(PlannedDestination d) => d.Kind switch
    {
        "DropboxAppScoped" => $"Dropbox - {d.PathOrSubpath}",
        "OneDrivePersonal" => $"OneDrive - {d.PathOrSubpath}",
        "GoogleDrive" => $"Google Drive - {d.PathOrSubpath}",
        "S3Compatible" => $"S3 - {d.S3Bucket}/{d.PathOrSubpath}".TrimEnd('/'),
        "NetworkShare" => $"Network - {d.PathOrSubpath}",
        "ExternalDrive" => $"External - {d.PathOrSubpath}",
        _ => $"Local - {d.PathOrSubpath}",
    };

    // wmic logicaldisk where "VolumeName='My Passport' and Name='M:'", in either order.
    private static readonly Regex[] ScriptVolumeChecks =
    {
        new(@"VolumeName\s*=\s*'(?<label>[^']+)'\s+and\s+(?:Name|DeviceID)\s*=\s*'(?<letter>[A-Za-z]:)'", RegexOptions.IgnoreCase),
        new(@"(?:Name|DeviceID)\s*=\s*'(?<letter>[A-Za-z]:)'\s+and\s+VolumeName\s*=\s*'(?<label>[^']+)'", RegexOptions.IgnoreCase),
    };

    /// <summary>The drive name a Duplicacy run script required for
    /// <paramref name="letter"/> before backing up, or null.</summary>
    internal static string? VolumeLabelFromScripts(string dir, string letter)
    {
        try
        {
            foreach (var script in Directory.EnumerateFiles(dir)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".bat" or ".cmd" or ".ps1"))
            {
                var text = File.ReadAllText(script);
                foreach (var check in ScriptVolumeChecks)
                    foreach (Match m in check.Matches(text))
                        if (string.Equals(m.Groups["letter"].Value, letter, StringComparison.OrdinalIgnoreCase))
                            return m.Groups["label"].Value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static SimpleYaml.Root ReadFirstExistingYaml(string yamlDir, params string[] names)
    {
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var path = Path.Combine(yamlDir, name + ".yaml");
            if (File.Exists(path)) return SimpleYaml.Parse(File.ReadAllText(path));
        }
        return new SimpleYaml.Root();
    }

    private static int? LookupThreads(SimpleYaml.Root yaml, string? storageName)
    {
        if (yaml.Storage is null || storageName is null) return null;
        foreach (var s in yaml.Storage)
            if (string.Equals(s.Name, storageName, StringComparison.OrdinalIgnoreCase))
                return s.Threads;
        return null;
    }

    private sealed class Preference
    {
        public string? Name { get; set; }
        public string? Id { get; set; }
        public string? Repository { get; set; }
        public string? Storage { get; set; }
        public bool Encrypted { get; set; }
    }
}

/// <summary>What the import asks about drive letters.</summary>
public interface IDrives
{
    /// <summary>The drive's name (volume label) when it is connected and has one.</summary>
    string? Label(string letter);
    bool IsSystemDrive(string letter);
    /// <summary>Whether this computer opens a share by its path (<c>\\nas\share</c>): Windows.</summary>
    bool HasNetworkPaths => OperatingSystem.IsWindows();
}

internal sealed class SystemDrives : IDrives
{
    public string? Label(string letter)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var drive = new DriveInfo(letter);
            return drive.IsReady && !string.IsNullOrEmpty(drive.VolumeLabel) ? drive.VolumeLabel : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    public bool IsSystemDrive(string letter)
    {
        var system = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System));
        return !string.IsNullOrEmpty(system) && system.StartsWith(letter, StringComparison.OrdinalIgnoreCase);
    }
}
