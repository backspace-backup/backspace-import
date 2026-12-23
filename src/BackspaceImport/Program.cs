using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace BackspaceImport;

public static class Program
{
    private const string Usage = """
        backspace-import: moves a Duplicacy setup to Backspace.

        Usage:
          backspace-import <folder>                 Shows what would be created. Changes nothing.
          backspace-import <folder> --apply         Creates it in Backspace.
          backspace-import <folder> --json          The plan as JSON (the input of Backspace's --add-destination and --add-backup).

        <folder> is a Duplicacy repository (it holds .duplicacy), or a folder
        holding several (a duplicacy-util setup), or Duplicacy Web Edition's
        .duplicacy-web folder (it holds duplicacy.json).

        Options:
          --backspace <path>   Backspace's program, when it isn't beside this tool or on the PATH.

        Duplicacy's storages are left as they are. Backspace starts new backups
        beside them, so both keep working until you remove Duplicacy.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string? folder = null, backspace = null;
        bool apply = false, json = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--apply": apply = true; break;
                case "--json": json = true; break;
                case "--backspace" when i + 1 < args.Length: backspace = args[++i]; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                case "--version":
                    Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0");
                    return 0;
                default:
                    if (folder is null && !args[i].StartsWith("--", StringComparison.Ordinal)) { folder = args[i]; break; }
                    Console.Error.WriteLine($"Unknown argument {args[i]}.\n");
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        if (folder is null) { Console.WriteLine(Usage); return 2; }

        var plan = DuplicacySetup.Read(Path.GetFullPath(folder));
        if (json)
        {
            Console.WriteLine(PlanJson(plan).ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
            return plan.Errors.Count > 0 && plan.Backups.Count == 0 ? 1 : 0;
        }
        Describe(plan, Console.Out);
        if (plan.Backups.Count == 0) return 1;
        if (!apply)
        {
            Console.WriteLine();
            Console.WriteLine("Nothing was changed. Run again with --apply to create these in Backspace.");
            return 0;
        }

        var exe = BackspaceCommands.Find(backspace);
        if (exe is null)
        {
            Console.Error.WriteLine(backspace is null
                ? "Backspace wasn't found beside this tool or on the PATH: give it with --backspace <path to Backspace>."
                : $"{backspace} doesn't exist.");
            return 2;
        }
        Console.WriteLine();
        Console.WriteLine($"Creating them with {exe}:");
        var commands = new BackspaceCommands(exe, Console.Out, AskHidden, OpenBrowser, Ask);
        var ok = await commands.ApplyAsync(plan);
        Console.WriteLine();
        Console.WriteLine(ok
            ? "Done. Open Backspace to see the backups; each runs at its schedule, or start one with Run now."
            : "Some of it wasn't created (see above). Running this again adds only what is missing.");
        return ok ? 0 : 1;
    }

    /// <summary>The plan in words, as a person checks it before applying it.</summary>
    public static void Describe(ImportPlan plan, TextWriter o)
    {
        o.WriteLine($"Duplicacy setup in {plan.Folder}");
        foreach (var error in plan.Errors) o.WriteLine("  Problem: " + error);
        if (plan.Destinations.Count > 0)
        {
            o.WriteLine();
            o.WriteLine("Destinations:");
            foreach (var d in plan.Destinations)
            {
                o.WriteLine($"  {d.Name}");
                o.WriteLine($"    beside Duplicacy's storage {d.DuplicacyStorage}");
                if (d.Kind == "ExternalDrive")
                    o.WriteLine($"    an external drive{(d.ExpectedVolumeLabel is { } label ? $" named «{label}»" : "")}: its backups wait while it is unplugged");
                if (d.NeedsSignIn) o.WriteLine("    needs a sign-in in your browser");
                if (d.NeedsNetworkPassword) o.WriteLine($"    needs the password of {d.NetworkUsername} (asked for, never saved by this tool)");
                if (d.NeedsS3Keys) o.WriteLine("    needs its access key and secret key (asked for, never saved by this tool)");
            }
        }
        if (plan.Backups.Count > 0)
        {
            o.WriteLine();
            o.WriteLine("Backups:");
            foreach (var b in plan.Backups)
            {
                o.WriteLine($"  {b.Name}");
                o.WriteLine($"    backs up {string.Join(", ", b.SourcePaths)}");
                o.WriteLine($"    to {string.Join(", ", b.Targets.Select(t => t.Destination))}");
                if (b.Schedule is { } schedule) o.WriteLine($"    runs {schedule}");
                if (b.Threads is { } threads) o.WriteLine($"    with {threads} threads");
                if (b.BandwidthLimitKBps is { } rate) o.WriteLine($"    at no more than {rate} KB/s");
                if (b.KeepPolicy is { } keep) o.WriteLine($"    keeps snapshots by Duplicacy's rules {keep}");
                if (b.AskCleanup) o.WriteLine("    Duplicacy removed none of its snapshots: --apply asks whether to keep everything or use Backspace's default cleanup");
                if (!b.UseVss) o.WriteLine("    without a shadow copy (Duplicacy ran without -vss)");
                if (b.FiltersText is null)
                    o.WriteLine("    no Duplicacy filters: Backspace adds its recommended exclusions");
                else
                {
                    var rules = b.FiltersText.Split('\n').Count(l => l.Length > 0 && l[0] != '#');
                    o.WriteLine($"    {rules} exclusion rules converted from Duplicacy's filters"
                        + (b.UnconvertedFilterLines > 0 ? $"; {b.UnconvertedFilterLines} line(s) have no restic equivalent and are left out (named in the rules as \"# Not converted\")" : ""));
                }
            }
        }
        if (plan.Notes.Count > 0)
        {
            o.WriteLine();
            foreach (var note in plan.Notes) o.WriteLine("Note: " + note);
        }
    }

    public static JsonObject PlanJson(ImportPlan plan) => new()
    {
        ["folder"] = plan.Folder,
        ["destinations"] = new JsonArray(plan.Destinations.Select(d => (JsonNode)d.ToJson()).ToArray()),
        ["backups"] = new JsonArray(plan.Backups.Select(b => (JsonNode)b.ToJson()).ToArray()),
        ["notes"] = new JsonArray(plan.Notes.Select(n => (JsonNode)n).ToArray()),
        ["errors"] = new JsonArray(plan.Errors.Select(n => (JsonNode)n).ToArray()),
    };

    private static string? Ask(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine();
    }

    private static string? AskHidden(string prompt)
    {
        if (Console.IsInputRedirected) return Console.In.ReadLine();
        Console.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; continue; }
            if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start("open", url);
            else Process.Start("xdg-open", url);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
