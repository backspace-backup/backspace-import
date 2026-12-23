using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BackspaceImport;
using Xunit;

namespace BackspaceImport.Tests;

/// <summary>
/// What the import asks Backspace to do, with Backspace's answers played by
/// <see cref="FakeBackspace"/>: what exists already is kept, passwords go on
/// standard input only, a locked vault is asked for once, and a backup whose
/// destinations all failed is not added.
/// </summary>
public sealed class BackspaceCommandsTests
{
    private sealed class FakeBackspace : BackspaceCommands
    {
        public readonly List<(string[] Args, JsonObject Stdin, JsonObject? File)> Calls = new();
        public JsonObject Existing = new() { ["backups"] = new JsonArray(), ["destinations"] = new JsonArray() };
        public Func<string[], JsonObject, JsonObject?, Result>? Answer;

        public FakeBackspace(TextWriter output, Func<string, string?> ask, Func<string, string?>? askShown = null) : base("Backspace", output, ask, _ => { }, askShown) { }

        public override Task<Result> RunAsync(JsonObject stdin, params string[] args)
        {
            var file = args.Length > 1 ? JsonNode.Parse(File.ReadAllText(args[1])) as JsonObject : null;
            Calls.Add((args, (JsonObject)stdin.DeepClone(), file));
            if (args[0] == "--backups") return Task.FromResult(new Result(0, Existing, ""));
            return Task.FromResult(Answer?.Invoke(args, stdin, file) ?? new Result(0, new JsonObject { ["added"] = file?.DeepClone() }, ""));
        }
    }

    private static ImportPlan Plan()
    {
        var plan = new ImportPlan { Folder = "x" };
        plan.Destinations.Add(new PlannedDestination { Name = "Dropbox - main", Kind = "DropboxAppScoped", PathOrSubpath = "main" });
        plan.Destinations.Add(new PlannedDestination { Name = "S3 - bucket/data", Kind = "S3Compatible", S3Endpoint = "s3.example.com", S3Bucket = "bucket", PathOrSubpath = "data" });
        var a = new PlannedBackup { Name = "docs" };
        a.SourcePaths.Add(@"C:\Docs");
        a.Targets.Add(("Dropbox - main", null));
        a.Targets.Add(("S3 - bucket/data", 4));
        plan.Backups.Add(a);
        var b = new PlannedBackup { Name = "offsite" };
        b.SourcePaths.Add(@"C:\Photos");
        b.Targets.Add(("S3 - bucket/data", null));
        plan.Backups.Add(b);
        return plan;
    }

    [Fact]
    public async Task Everything_is_added_with_the_S3_keys_on_standard_input_only()
    {
        var output = new StringWriter();
        var answers = new Queue<string>(new[] { "AKIA-test", "secret-test" });
        var fake = new FakeBackspace(output, _ => answers.Dequeue());

        Assert.True(await fake.ApplyAsync(Plan()));

        Assert.Equal(new[] { "--backups", "--add-destination", "--add-destination", "--add-backup", "--add-backup" }, fake.Calls.Select(c => c.Args[0]));
        var s3 = fake.Calls[2];
        Assert.Equal("AKIA-test", s3.Stdin["s3AccessKey"]!.GetValue<string>());
        Assert.Equal("secret-test", s3.Stdin["s3SecretKey"]!.GetValue<string>());
        Assert.DoesNotContain("secret-test", s3.File!.ToJsonString());      // never in the file
        Assert.DoesNotContain("secret-test", string.Join(" ", s3.Args));    // nor on the command line
        Assert.DoesNotContain("secret-test", output.ToString());
        var docs = fake.Calls[3].File!;
        Assert.Equal(4, docs["targets"]![1]!["threadsOverride"]!.GetValue<int>());
        Assert.Equal("Dropbox - main", docs["targets"]![0]!["destinationId"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_network_shares_password_is_asked_for_and_sent_on_standard_input_only()
    {
        var output = new StringWriter();
        var plan = new ImportPlan();
        plan.Destinations.Add(new PlannedDestination { Name = "Network", Kind = "NetworkShare", PathOrSubpath = @"\\nas\share\Backspace", NetworkUsername = "me" });
        var fake = new FakeBackspace(output, _ => "share-secret");
        Assert.True(await fake.ApplyAsync(plan));
        Assert.Equal("share-secret", fake.Calls[1].Stdin["networkPassword"]!.GetValue<string>());
        Assert.DoesNotContain("share-secret", fake.Calls[1].File!.ToJsonString() + string.Join(" ", fake.Calls[1].Args) + output);
        // Not given: nothing is added.
        var none = new FakeBackspace(output, _ => "");
        Assert.False(await none.ApplyAsync(plan));
        Assert.Single(none.Calls);
    }

    [Theory]
    [InlineData("1", "")]
    [InlineData("", "")]
    [InlineData(null, "")]                                                  // nobody to answer: nothing is ever removed
    [InlineData("2", null)]                                                 // Backspace's default
    [InlineData("maybe,2", null)]                                           // asked again
    public async Task Whether_to_keep_everything_is_asked_once_for_the_backups_Duplicacy_never_thinned(string? answers, string? keepPolicy)
    {
        var plan = Plan();
        foreach (var b in plan.Backups) b.AskCleanup = true;
        var given = new Queue<string?>(answers is null ? new string?[] { null } : answers.Split(','));
        var fake = new FakeBackspace(new StringWriter(), _ => "key", _ => given.Dequeue());
        Assert.True(await fake.ApplyAsync(plan));
        Assert.Empty(given);
        Assert.All(fake.Calls.Where(c => c.Args[0] == "--add-backup"), c => Assert.Equal(keepPolicy, c.File!["keepPolicy"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Nothing_is_asked_about_cleanup_when_the_backup_exists_or_has_rules()
    {
        var plan = Plan();
        plan.Backups[0].AskCleanup = true;                                  // docs, in Backspace already
        plan.Backups[1].KeepPolicy = "0:90";
        var fake = new FakeBackspace(new StringWriter(), _ => "key", _ => throw new InvalidOperationException("nothing should be asked"));
        fake.Existing["backups"] = new JsonArray(new JsonObject { ["name"] = "docs" });
        Assert.True(await fake.ApplyAsync(plan));
        Assert.Equal("0:90", fake.Calls[^1].File!["keepPolicy"]!.GetValue<string>());
    }

    [Fact]
    public async Task What_Backspace_has_already_is_kept_so_a_second_run_adds_nothing()
    {
        var fake = new FakeBackspace(new StringWriter(), _ => throw new InvalidOperationException("nothing should be asked"));
        fake.Existing = new JsonObject
        {
            ["destinations"] = new JsonArray(new JsonObject { ["name"] = "dropbox - MAIN" }, new JsonObject { ["name"] = "S3 - bucket/data" }),
            ["backups"] = new JsonArray(new JsonObject { ["name"] = "docs" }, new JsonObject { ["name"] = "offsite" }),
        };
        Assert.True(await fake.ApplyAsync(Plan()));
        Assert.Equal(new[] { "--backups" }, fake.Calls.Select(c => c.Args[0]));
    }

    [Fact]
    public async Task A_backup_whose_destinations_all_failed_is_not_added_and_the_others_lose_only_that_target()
    {
        var output = new StringWriter();
        var fake = new FakeBackspace(output, _ => "");                       // no S3 keys given
        Assert.False(await fake.ApplyAsync(Plan()));
        Assert.Equal(new[] { "--backups", "--add-destination", "--add-backup" }, fake.Calls.Select(c => c.Args[0]));
        var docs = fake.Calls[2].File!;
        Assert.Single(docs["targets"]!.AsArray());
        Assert.Contains("offsite", output.ToString());
        Assert.Contains("none of its destinations could be added", output.ToString());
    }

    [Fact]
    public async Task Locked_saved_passwords_are_asked_for_once_and_sent_on_standard_input()
    {
        var asked = new List<string>();
        var answers = new Queue<string>(new[] { "vault-test", "AKIA-test", "secret-test" });
        var fake = new FakeBackspace(new StringWriter(), q => { asked.Add(q); return answers.Dequeue(); });
        fake.Answer = (args, stdin, file) => args[0] == "--add-destination" && stdin["vaultPassword"] is null
            ? new BackspaceCommands.Result(BackspaceCommands.Exit.Credentials, null, "Backspace's saved passwords haven't been opened on this computer yet. Give their password on standard input as {\"vaultPassword\": \"…\"}, or open Backspace once and enter it.")
            : null!;

        Assert.True(await fake.ApplyAsync(Plan()));

        Assert.Single(asked, q => q.Contains("saved passwords", StringComparison.Ordinal));
        var adds = fake.Calls.Where(c => c.Args[0] == "--add-destination").ToList();
        Assert.Equal(3, adds.Count);                                         // the first, refused, then again, then S3
        Assert.All(adds.Skip(1), c => Assert.Equal("vault-test", c.Stdin["vaultPassword"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_password_Backspace_made_is_shown_once_to_keep()
    {
        var output = new StringWriter();
        var plan = new ImportPlan();
        plan.Destinations.Add(new PlannedDestination { Name = "Local - D:\\B", Kind = "LocalFolder", PathOrSubpath = @"D:\B" });
        var fake = new FakeBackspace(output, _ => null);
        fake.Answer = (_, _, _) => new BackspaceCommands.Result(0, new JsonObject { ["generatedStoragePassword"] = "made-by-backspace" }, "");
        Assert.True(await fake.ApplyAsync(plan));
        Assert.Contains("made-by-backspace", output.ToString());
        Assert.Contains("Keep a copy somewhere safe", output.ToString());
    }

    [Fact]
    public void On_a_Mac_Backspace_is_found_in_Applications_without_being_named()
    {
        var apps = BackspaceCommands.MacApps("/Users/me");
        Assert.Equal("/Applications/Backspace.app/Contents/MacOS/Backspace", apps[0]);
        Assert.Equal(Path.Combine("/Users/me", "Applications", "Backspace.app", "Contents", "MacOS", "Backspace"), apps[1]);
        // A program given by name that does not exist is refused, not replaced by another.
        Assert.Null(BackspaceCommands.Find(Path.Combine(Path.GetTempPath(), "no-such-backspace-" + Guid.NewGuid().ToString("N"))));
    }
}
