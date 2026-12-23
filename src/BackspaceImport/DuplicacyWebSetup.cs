using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BackspaceImport;

/// <summary>
/// Reads a Duplicacy Web Edition setup: <c>duplicacy.json</c> in its
/// <c>.duplicacy-web</c> folder, and one filters file per backup beside it
/// (<c>filters/&lt;computer&gt;/&lt;index&gt;</c>). Learned from what Web
/// Edition 1.8.3 writes and runs:
///
/// <list type="bullet">
/// <item>A backup (<c>repositories</c>) has one folder and one storage. The
/// same folder sent to two storages is two backups with the same id.</item>
/// <item>A backup job names its backup by <c>index</c>, not by position, and
/// goes to that backup's own storage: the job's <c>storage</c> is whatever
/// the page's hidden list held. The job's options replace the backup's.</item>
/// <item>A copy job copies every backup of <c>source</c> to <c>storage</c>,
/// unless its options name one with <c>-id</c>.</item>
/// <item><c>days</c> is seven digits, Sunday first and Monday last.</item>
/// </list>
///
/// Passwords in the file are encrypted with the person's own; they are not
/// read at all (<see cref="WebStorage"/> has no field for them).
/// </summary>
internal static class DuplicacyWebSetup
{
    internal const string FileName = "duplicacy.json";

    /// <summary>The folder holding duplicacy.json for what the person gave:
    /// that folder, the file itself, the folder <c>.duplicacy-web</c> is in,
    /// or one of the working folders Web Edition keeps below it (which look
    /// like command-line repositories, each with every storage).</summary>
    internal static string? Find(string given)
    {
        if (File.Exists(given))
            return string.Equals(Path.GetFileName(given), FileName, StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(Path.GetFullPath(given)) : null;
        if (File.Exists(Path.Combine(given, FileName))) return given;
        for (var dir = new DirectoryInfo(given); dir?.Parent is not null; dir = dir.Parent)
            if (dir.Name.Equals("repositories", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(dir.Parent.FullName, FileName)))
                return dir.Parent.FullName;
        return null;
    }

    /// <summary><c>.duplicacy-web</c> in the folder given (a home folder), or null.</summary>
    internal static string? FindBelow(string given)
    {
        var web = Path.Combine(given, ".duplicacy-web");
        return File.Exists(Path.Combine(web, FileName)) ? web : null;
    }

    internal static void Read(ImportPlan plan, string webDir, IDrives drives)
    {
        WebConfig config;
        try { config = JsonSerializer.Deserialize<WebConfig>(File.ReadAllText(Path.Combine(webDir, FileName))) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            plan.Errors.Add($"{FileName}: {ex.Message}");
            return;
        }

        var storages = (config.Storages ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        var schedules = config.Schedules ?? [];
        var destinations = new Dictionary<string, PlannedDestination?>(StringComparer.Ordinal);
        PlannedDestination? DestinationFor(string storage)
        {
            if (destinations.TryGetValue(storage, out var known)) return known;
            var url = storages.FirstOrDefault(s => s.Name == storage)?.Url;
            if (string.IsNullOrWhiteSpace(url)) plan.Notes.Add($"Storage «{storage}»: skipped, {FileName} doesn't say where it is.");
            return destinations[storage] = DuplicacySetup.PlanDestination(plan, url ?? "", webDir, drives);
        }

        var planned = new List<(WebRepository Repository, string Computer, string? Filters, PlannedBackup Backup)>();
        foreach (var computer in config.Computers ?? [])
            foreach (var repository in computer.Repositories ?? [])
            {
                try { PlanOne(computer.Name ?? "localhost", repository); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { plan.Errors.Add($"{repository.Id}: {ex.Message}"); }
            }
        if (planned.Count == 0 && plan.Errors.Count == 0 && plan.Notes.Count == 0)
            plan.Errors.Add("This Duplicacy Web Edition setup has no backups.");

        foreach (var s in storages.Where(s => !destinations.ContainsKey(s.Name!)))
            plan.Notes.Add($"Storage «{s.Name}»: left out, no backup goes to it.");
        foreach (var s in schedules)
        {
            if (s.EmailEnabled) plan.Notes.Add($"Schedule «{s.Name}»: its email report is left out. Backspace shows a notification when a backup fails, and can use Healthchecks.io for emails.");
            if (MaximumRunTime(s.Max) is { } max) plan.Notes.Add($"Schedule «{s.Name}»: its maximum run time ({max}) is left out.");
        }
        if (schedules.SelectMany(s => s.Jobs ?? []).Any(j => j.Type == "check"))
            plan.Notes.Add("Check jobs: left out. Backspace checks each backup on a schedule of its own, in the backup's settings.");
        return;

        void PlanOne(string computer, WebRepository r)
        {
            var label = string.IsNullOrWhiteSpace(r.Id) ? $"Backup {r.Index}" : r.Id;
            if (string.IsNullOrWhiteSpace(r.Path) || string.IsNullOrWhiteSpace(r.Storage))
            {
                plan.Notes.Add($"{label}: skipped, {FileName} names no folder or no storage for it.");
                return;
            }
            var targets = new List<PlannedDestination>();
            if (DestinationFor(r.Storage) is { } own) targets.Add(own);
            var copies = CopiesOf(schedules, r.Storage, r.Id);
            foreach (var copy in copies)
                if (DestinationFor(copy) is { } destination && !targets.Contains(destination))
                {
                    targets.Add(destination);
                    plan.Notes.Add($"{label}: a copy job copied it to storage «{copy}», so Backspace backs it up to «{destination.Name}» as well, on the backup's schedule.");
                }
            if (targets.Count == 0)
            {
                plan.Notes.Add($"{label} to storage «{r.Storage}»: skipped, Backspace has no destination for it.");
                return;
            }

            var filtersPath = Path.Combine(webDir, "filters", computer, r.Index.ToString(CultureInfo.InvariantCulture));
            var filters = File.Exists(filtersPath) ? File.ReadAllText(filtersPath) : null;
            if (filters is null && r.Filters) plan.Notes.Add($"{label}: its filters file ({filtersPath}) is missing, so its filters are left out.");

            // The jobs that run it, the most frequent schedule first.
            var runs = schedules
                .SelectMany(s => (s.Jobs ?? []).Where(j => j.Type == "backup" && j.Repository == r.Index && (j.Computer ?? "localhost") == computer).Select(j => (Schedule: s, Job: j)))
                .Where(x => PlannedSchedule.WeekDays(x.Schedule.Days) != 0)
                .OrderBy(x => x.Schedule.Frequency).ThenByDescending(x => (x.Schedule.Days ?? "").Count(c => c == '1'))
                .ToList();

            // The same folder and filters sent to another storage: one
            // Backspace backup with both destinations.
            var twin = planned.FirstOrDefault(p => p.Repository.Id == r.Id && p.Computer == computer && p.Repository.Path == r.Path && (p.Filters ?? "").Trim() == (filters ?? "").Trim());
            if (twin.Backup is { } first)
            {
                foreach (var t in targets.Where(t => first.Targets.All(x => x.Destination != t.Name))) first.Targets.Add((t.Name, null));
                plan.Notes.Add($"{label}: Duplicacy had it once per storage («{twin.Repository.Storage}» and «{r.Storage}»); here it is one backup with both destinations, with the schedule, cleanup and options of the one to «{twin.Repository.Storage}».");
                return;
            }

            var name = DuplicacySetup.SanitizeName(r.Id);
            var baseName = name;
            for (var n = 1; plan.Backups.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
                name = DuplicacySetup.SanitizeName($"{baseName}_{r.Storage}") + (n == 1 ? "" : $"_{n}");
            if (name != baseName) label = name;                           // two backups of one id: the notes say which
            var schedule = runs.Count > 0 ? PlannedSchedule.From(runs[0].Schedule, note => plan.Notes.Add($"{label}: {note}")) : null;
            var backup = new PlannedBackup { Name = name, DuplicacyFolder = webDir, Schedule = schedule };
            backup.SourcePaths.Add(r.Path);
            foreach (var t in targets) backup.Targets.Add((t.Name, null));
            DuplicacySetup.ApplyFilters(backup, filters);

            if (schedule is null)
                plan.Notes.Add($"{label}: no schedule ran it in Duplicacy. Backspace gives it its default, daily at 20:00.");
            foreach (var other in runs.Skip(1).Select(x => x.Schedule.Name).Distinct().Where(n => n != runs[0].Schedule.Name))
                plan.Notes.Add($"{label}: schedule «{other}» ran it too and is left out, a Backspace backup has one schedule (from «{runs[0].Schedule.Name}»).");

            ApplyRetention(backup, label, r, copies);
            ApplyOptions(backup, label, runs.Count > 0 ? runs[0].Job.Options : r.Options, runs.Count > 0 ? runs[0].Job.GlobalOptions : r.GlobalOptions, targets);
            if (r.ReportUrlEnabled) plan.Notes.Add($"{label}: the report it sent to a web address is left out. For Healthchecks.io, connect it in Backspace's settings.");
            if (!string.IsNullOrWhiteSpace(r.NoBackupFile)) plan.Notes.Add($"{label}: folders holding a «{r.NoBackupFile}» file were left out of it; Backspace has no such setting, add those folders to its filters.");
            if (r.ExcludeByAttribute) plan.Notes.Add($"{label}: files marked as excluded from backups by an attribute were left out of it; Backspace has no such setting, add them to its filters.");
            planned.Add((r, computer, filters, backup));
            plan.Backups.Add(backup);
        }

        void ApplyRetention(PlannedBackup backup, string label, WebRepository r, IReadOnlyList<string> copies)
        {
            var own = PruneRules(schedules, r.Storage!, r.Id);
            if (own.Count == 0)
                plan.Notes.Add($"{label}: no prune job thinned it in Duplicacy. Backspace gives it its default cleanup, which removes old snapshots; change it in the backup to keep all.");
            else backup.KeepPolicy = own[0];
            if (own.Count > 1)
                plan.Notes.Add($"{label}: several prune jobs thinned it; the first one's rules are used, {string.Join(" and ", own.Skip(1))} left out.");
            foreach (var copy in copies)
                foreach (var rules in PruneRules(schedules, copy, r.Id).Where(k => k != backup.KeepPolicy))
                    plan.Notes.Add($"{label}: storage «{copy}» had its own prune rules, {rules}, left out: Backspace keeps the same snapshots at each destination.");
        }

        void ApplyOptions(PlannedBackup backup, string label, string? options, string? globalOptions, List<PlannedDestination> targets)
        {
            var leftOut = new List<string>();
            foreach (var (option, value) in Options(options))
                switch (option)
                {
                    // What both programs choose by themselves (one for a
                    // folder, four for a cloud) stays Backspace's choice.
                    case "threads" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var threads) && threads > 0:
                        if (threads != (targets[0].Kind is "LocalFolder" or "ExternalDrive" or "NetworkShare" ? 1 : 4)) backup.Threads = threads;
                        break;
                    case "limit-rate" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var rate) && rate > 0:
                        backup.BandwidthLimitKBps = rate; break;
                    // Backspace uses shadow copies unless told not to.
                    case "vss" or "stats": break;
                    default: leftOut.Add("-" + option); break;
                }
            leftOut.AddRange(Options(globalOptions).Where(o => o.Name is not ("d" or "debug" or "v" or "verbose" or "log")).Select(o => "-" + o.Name));
            // Names only: a value may be a passphrase.
            if (leftOut.Count > 0) plan.Notes.Add($"{label}: its Duplicacy options {string.Join(", ", leftOut)} are left out.");
        }
    }

    /// <summary>The storages copy jobs carried a backup to, starting from its own.</summary>
    private static List<string> CopiesOf(List<WebSchedule> schedules, string storage, string? id)
    {
        var jobs = schedules.Where(s => PlannedSchedule.WeekDays(s.Days) != 0).SelectMany(s => s.Jobs ?? [])
            .Where(j => j.Type == "copy" && !string.IsNullOrWhiteSpace(j.Storage) && AppliesTo(j, id, unlessNamed: true)).ToList();
        var reached = new List<string> { storage };
        for (var i = 0; i < reached.Count; i++)
            foreach (var j in jobs.Where(j => j.Source == reached[i] && !reached.Contains(j.Storage!)))
                reached.Add(j.Storage!);
        return reached.Skip(1).ToList();
    }

    /// <summary>The <c>-keep</c> rules of each prune job for a backup in a
    /// storage, as Backspace writes them (<c>0:1800 7:30 1:7</c>).</summary>
    private static List<string> PruneRules(List<WebSchedule> schedules, string storage, string? id) =>
        schedules.Where(s => PlannedSchedule.WeekDays(s.Days) != 0).SelectMany(s => s.Jobs ?? [])
            .Where(j => j.Type == "prune" && j.Storage == storage && AppliesTo(j, id, unlessNamed: false))
            .Select(j => string.Join(" ", Options(j.Options).Where(o => o.Name == "keep" && Regex.IsMatch(o.Value ?? "", @"^\d+:\d+$")).Select(o => o.Value)))
            .Where(k => k.Length > 0).Distinct().ToList();

    /// <summary>Whether a job is for the backup <paramref name="id"/>: named
    /// with <c>-id</c>, or for all.</summary>
    private static bool AppliesTo(WebJob job, string? id, bool unlessNamed)
    {
        var options = Options(job.Options);
        var named = options.Where(o => o.Name == "id").Select(o => o.Value).ToList();
        if (named.Count > 0) return named.Contains(id);
        return unlessNamed || options.Any(o => o.Name is "a" or "all");
    }

    // Duplicacy's options that take a value, of those the jobs here can have.
    private static readonly HashSet<string> WithValue = new(StringComparer.Ordinal)
    {
        "threads", "limit-rate", "t", "vss-timeout", "max-in-memory-entries", "storage", "keep", "id", "r", "key", "key-passphrase",
        "upload-limit-rate", "download-limit-rate", "from", "to", "comment", "suppress", "profile",
    };

    internal static List<(string Name, string? Value)> Options(string? text)
    {
        var words = Regex.Matches(text ?? "", "\"([^\"]*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value).ToList();
        var options = new List<(string, string?)>();
        for (var i = 0; i < words.Count; i++)
        {
            if (words[i].Length < 2 || words[i][0] != '-') continue;
            var name = words[i].TrimStart('-');
            var equals = name.IndexOf('=');
            if (equals > 0) options.Add((name[..equals], name[(equals + 1)..]));
            else if (WithValue.Contains(name) && i + 1 < words.Count) options.Add((name, words[++i]));
            else options.Add((name, null));
        }
        return options;
    }

    /// <summary>A schedule's maximum run time (<c>hh:mm</c>), null for none (<c>00:00</c>).</summary>
    private static string? MaximumRunTime(string? max) => string.IsNullOrWhiteSpace(max) || max.All(c => c is '0' or ':') ? null : max;

    internal sealed class WebConfig
    {
        [JsonPropertyName("storages")] public List<WebStorage>? Storages { get; set; }
        [JsonPropertyName("computers")] public List<WebComputer>? Computers { get; set; }
        [JsonPropertyName("schedules")] public List<WebSchedule>? Schedules { get; set; }
    }

    /// <summary>Its <c>credentials</c> are left unread on purpose.</summary>
    internal sealed class WebStorage
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
    }

    internal sealed class WebComputer
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("repositories")] public List<WebRepository>? Repositories { get; set; }
    }

    internal sealed class WebRepository
    {
        [JsonPropertyName("index")] public int Index { get; set; }
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("path")] public string? Path { get; set; }
        [JsonPropertyName("storage")] public string? Storage { get; set; }
        [JsonPropertyName("global_options")] public string? GlobalOptions { get; set; }
        [JsonPropertyName("options")] public string? Options { get; set; }
        [JsonPropertyName("report_url_enabled")] public bool ReportUrlEnabled { get; set; }
        [JsonPropertyName("nobackup_file")] public string? NoBackupFile { get; set; }
        [JsonPropertyName("exclude_by_attribute")] public bool ExcludeByAttribute { get; set; }
        [JsonPropertyName("filters")] public bool Filters { get; set; }
    }

    internal sealed class WebSchedule
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("start")] public string? Start { get; set; }
        [JsonPropertyName("max")] public string? Max { get; set; }
        [JsonPropertyName("frequency")] public int Frequency { get; set; }
        [JsonPropertyName("days")] public string? Days { get; set; }
        [JsonPropertyName("jobs")] public List<WebJob>? Jobs { get; set; }
        [JsonPropertyName("email_enabled")] public bool EmailEnabled { get; set; }
    }

    internal sealed class WebJob
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("computer")] public string? Computer { get; set; }
        [JsonPropertyName("repository")] public int Repository { get; set; }
        [JsonPropertyName("source")] public string? Source { get; set; }
        [JsonPropertyName("storage")] public string? Storage { get; set; }
        [JsonPropertyName("options")] public string? Options { get; set; }
        [JsonPropertyName("global_options")] public string? GlobalOptions { get; set; }
    }
}
