using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace BackspaceImport;

/// <summary>
/// Creates the planned destinations and backups through Backspace's own
/// commands for scripts (<c>--backups</c>, <c>--add-destination</c>,
/// <c>--add-backup</c>, Backspace 1.7.0 and later). Backspace checks and
/// saves each one as if it had been made in its window; this tool never
/// writes Backspace's settings itself.
/// </summary>
public class BackspaceCommands
{
    /// <summary>Backspace's exit codes for its commands.</summary>
    public static class Exit
    {
        public const int Ok = 0;
        public const int Credentials = 4;
        public const int Rejected = 5;
    }

    public sealed record Result(int Code, JsonObject? Json, string Error);

    private readonly string _exe;
    private readonly TextWriter _out;
    private readonly Func<string, string?> _ask;
    private readonly Action<string> _openBrowser;
    private readonly Func<string, string?> _askShown;
    private string? _vaultPassword;

    /// <param name="exe">Backspace's program.</param>
    /// <param name="output">Where progress is written.</param>
    /// <param name="ask">Asks the person for a secret (hidden as it's typed); null when nobody can answer.</param>
    /// <param name="openBrowser">Opens a sign-in address.</param>
    /// <param name="askShown">Asks a question whose answer is shown as it's typed; null when nobody can answer.</param>
    public BackspaceCommands(string exe, TextWriter output, Func<string, string?> ask, Action<string> openBrowser, Func<string, string?>? askShown = null)
    {
        _askShown = askShown ?? (_ => null);
        _exe = exe; _out = output; _ask = ask; _openBrowser = openBrowser;
    }

    /// <summary>Runs one Backspace command: <paramref name="stdin"/> is the
    /// JSON object of passwords (never on the command line). Sign-in
    /// addresses Backspace writes on standard error are opened and shown.</summary>
    public virtual async Task<Result> RunAsync(JsonObject stdin, params string[] args)
    {
        var start = new ProcessStartInfo(_exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{_exe} did not start.");
        var errors = new List<string>();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (e.Data.StartsWith('{'))
            {
                try
                {
                    if (JsonNode.Parse(e.Data) is JsonObject line && line["signInUrl"]?.GetValue<string>() is { } url)
                    {
                        lock (_out)
                        {
                            _out.WriteLine("  Sign in to the cloud account in your browser (it opens now). If it doesn't, open:");
                            _out.WriteLine("  " + url);
                        }
                        _openBrowser(url);
                        return;
                    }
                }
                catch (JsonException) { }
            }
            lock (errors) errors.Add(e.Data);
        };
        process.BeginErrorReadLine();
        var reading = process.StandardOutput.ReadToEndAsync();
        await process.StandardInput.WriteAsync(stdin.ToJsonString()).ConfigureAwait(false);
        process.StandardInput.Close();
        var text = await reading.ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        JsonObject? json = null;
        try { json = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        string error;
        lock (errors) error = string.Join("\n", errors);
        if (json?["error"]?.GetValue<string>() is { } message) error = message;
        return new Result(process.ExitCode, json, error);
    }

    /// <summary>Creates what <paramref name="plan"/> lists and Backspace
    /// doesn't have yet (by name), so running it again adds nothing.
    /// Returns true when everything planned exists afterwards.</summary>
    public async Task<bool> ApplyAsync(ImportPlan plan)
    {
        var listed = await RunAsync(new JsonObject(), "--backups").ConfigureAwait(false);
        if (listed.Code != Exit.Ok || listed.Json is null)
        {
            _out.WriteLine($"Backspace --backups failed (exit code {listed.Code}): {listed.Error}");
            return false;
        }
        var destinations = Names(listed.Json["destinations"]);
        var backups = Names(listed.Json["backups"]);
        var ok = true;
        ChooseCleanup(plan.Backups.Where(b => b.AskCleanup && !backups.Contains(b.Name)).ToList());
        var scratch = Directory.CreateTempSubdirectory("backspace-import-");
        try
        {
            var failedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in plan.Destinations)
            {
                if (destinations.Contains(d.Name))
                {
                    _out.WriteLine($"Destination «{d.Name}»: already in Backspace, kept as it is.");
                    continue;
                }
                _out.WriteLine($"Destination «{d.Name}»: adding…");
                var secrets = new JsonObject();
                if (d.NeedsS3Keys)
                {
                    var access = _ask($"  Access key for {d.S3Endpoint}/{d.S3Bucket}: ");
                    var secret = _ask("  Secret key: ");
                    if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(secret))
                    {
                        _out.WriteLine("  Skipped: an S3 destination needs its access key and secret key.");
                        failedDestinations.Add(d.Name); ok = false; continue;
                    }
                    secrets["s3AccessKey"] = access; secrets["s3SecretKey"] = secret;
                }
                if (d.NeedsNetworkPassword)
                {
                    var password = _ask($"  Password of {d.NetworkUsername} for {d.PathOrSubpath}: ");
                    if (string.IsNullOrEmpty(password))
                    {
                        _out.WriteLine("  Skipped: this network share needs its password.");
                        failedDestinations.Add(d.Name); ok = false; continue;
                    }
                    secrets["networkPassword"] = password;
                }
                var file = Path.Combine(scratch.FullName, "destination.json");
                await File.WriteAllTextAsync(file, d.ToJson().ToJsonString()).ConfigureAwait(false);
                var added = await WithSavedPasswordsAsync(secrets, "--add-destination", file).ConfigureAwait(false);
                if (added.Code != Exit.Ok)
                {
                    _out.WriteLine($"  Not added (exit code {added.Code}): {added.Error}");
                    failedDestinations.Add(d.Name); ok = false; continue;
                }
                _out.WriteLine("  Added.");
                if (added.Json?["generatedStoragePassword"]?.GetValue<string>() is { } generated)
                {
                    _out.WriteLine("  Backspace made this backup's encryption password and saved it. Keep a copy somewhere safe:");
                    _out.WriteLine("  " + generated);
                }
            }
            foreach (var b in plan.Backups)
            {
                if (backups.Contains(b.Name))
                {
                    _out.WriteLine($"Backup «{b.Name}»: already in Backspace, kept as it is.");
                    continue;
                }
                var missing = b.Targets.Where(t => failedDestinations.Contains(t.Destination)).Select(t => t.Destination).ToList();
                if (missing.Count == b.Targets.Count)
                {
                    _out.WriteLine($"Backup «{b.Name}»: not added, none of its destinations could be added.");
                    ok = false; continue;
                }
                b.Targets.RemoveAll(t => missing.Contains(t.Destination));
                _out.WriteLine($"Backup «{b.Name}»: adding…");
                var file = Path.Combine(scratch.FullName, "backup.json");
                await File.WriteAllTextAsync(file, b.ToJson().ToJsonString()).ConfigureAwait(false);
                var added = await RunAsync(new JsonObject(), "--add-backup", file).ConfigureAwait(false);
                if (added.Code != Exit.Ok)
                {
                    _out.WriteLine($"  Not added (exit code {added.Code}): {added.Error}");
                    ok = false; continue;
                }
                var schedule = added.Json?["schedule"]?["detail"]?.GetValue<string>();
                _out.WriteLine("  Added." + (schedule is null ? "" : " Schedule: " + schedule));
                if (missing.Count > 0) { _out.WriteLine("  Without " + string.Join(", ", missing) + ", which could not be added."); ok = false; }
            }
        }
        finally
        {
            try { scratch.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return ok;
    }

    /// <summary>One question for all the backups Duplicacy removed nothing
    /// from. Without an answer everything is kept, as in Duplicacy.</summary>
    private void ChooseCleanup(List<PlannedBackup> backups)
    {
        if (backups.Count == 0) return;
        _out.WriteLine($"Duplicacy removed no old snapshots of {string.Join(", ", backups.Select(b => b.Name))}. In Backspace:");
        _out.WriteLine("  1  Keep everything, as in Duplicacy (takes more and more space)");
        _out.WriteLine("  2  Backspace's default cleanup: all for a week, then one a day up to 30 days, one a week up to 90 days, one a month up to a year, then none");
        string? answer;
        do answer = _askShown("Choose 1 or 2 (Enter for 1): ")?.Trim();
        while (answer is not (null or "" or "1" or "2"));
        foreach (var b in backups) b.KeepEverything = answer != "2";
        _out.WriteLine(answer == "2" ? "  Backspace's default cleanup." : "  Everything is kept.");
        _out.WriteLine("  You can change it in each backup.");
    }

    /// <summary>Runs the command; when Backspace's saved passwords are
    /// locked on this computer, asks for their password once and runs it again.</summary>
    private async Task<Result> WithSavedPasswordsAsync(JsonObject secrets, params string[] args)
    {
        if (_vaultPassword is not null) secrets["vaultPassword"] = _vaultPassword;
        var result = await RunAsync(secrets, args).ConfigureAwait(false);
        if (result.Code != Exit.Credentials || _vaultPassword is not null || !result.Error.Contains("vaultPassword", StringComparison.Ordinal))
            return result;
        var password = _ask("  Backspace's saved passwords are locked on this computer. Their password: ");
        if (string.IsNullOrEmpty(password)) return result;
        _vaultPassword = password;
        var retry = (JsonObject)secrets.DeepClone();
        retry["vaultPassword"] = password;
        return await RunAsync(retry, args).ConfigureAwait(false);
    }

    private static HashSet<string> Names(JsonNode? list) =>
        new((list as JsonArray ?? new JsonArray()).Select(n => n?["name"]?.GetValue<string>()).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Backspace's program: the one given, else one beside this
    /// tool, else one on the PATH, else, on a Mac, Backspace.app in
    /// Applications.</summary>
    public static string? Find(string? given)
    {
        if (!string.IsNullOrEmpty(given)) return File.Exists(given) ? Path.GetFullPath(given) : null;
        var name = OperatingSystem.IsWindows() ? "Backspace.exe" : "Backspace";
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(beside)) return beside;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim('"'), name);
            if (File.Exists(candidate)) return candidate;
        }
        if (OperatingSystem.IsMacOS())
            foreach (var app in MacApps(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
                if (File.Exists(app)) return app;
        return null;
    }

    /// <summary>Where a Mac keeps Backspace's program once Backspace.app is
    /// dragged to Applications: the computer's, or the person's own.</summary>
    internal static string[] MacApps(string home) =>
    [
        "/Applications/Backspace.app/Contents/MacOS/Backspace",
        Path.Combine(home, "Applications", "Backspace.app", "Contents", "MacOS", "Backspace"),
    ];
}
