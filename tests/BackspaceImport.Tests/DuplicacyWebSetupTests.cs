using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using BackspaceImport;
using Xunit;

namespace BackspaceImport.Tests;

/// <summary>
/// A Duplicacy Web Edition setup. Fixtures/web is what Web Edition 1.8.3
/// itself wrote for three storages, three backups and five schedules, with
/// only folders, storage addresses and encrypted values replaced by made-up
/// ones. Tests change it in a copy.
/// </summary>
public sealed class DuplicacyWebSetupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bsi-web-").FullName;
    private readonly string _web;
    private readonly JsonObject _json;

    public DuplicacyWebSetupTests()
    {
        _web = Path.Combine(_root, ".duplicacy-web");
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "web");
        Directory.CreateDirectory(Path.Combine(_web, "filters", "localhost"));
        foreach (var file in new[] { "duplicacy.json", "filters/localhost/0", "filters/localhost/2" })
            File.Copy(Path.Combine(fixture, file), Path.Combine(_web, file));
        _json = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(_web, "duplicacy.json")))!;
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private sealed class Drives(bool networkPaths = true) : IDrives
    {
        public string? Label(string letter) => letter == "D:" ? "Data" : null;
        public bool IsSystemDrive(string letter) => letter == "C:";
        public bool HasNetworkPaths => networkPaths;
    }

    private JsonArray Repositories => _json["computers"]![0]!["repositories"]!.AsArray();
    private JsonObject Repository(int index) => Repositories.Single(r => r!["index"]!.GetValue<int>() == index)!.AsObject();
    private JsonObject Schedule(string name) => _json["schedules"]!.AsArray().Single(s => s!["name"]!.GetValue<string>() == name)!.AsObject();
    private JsonObject Storage(string name) => _json["storages"]!.AsArray().Single(s => s!["name"]!.GetValue<string>() == name)!.AsObject();
    private void KeepOnly(int index) { foreach (var r in Repositories.Where(r => r!["index"]!.GetValue<int>() != index).ToList()) Repositories.Remove(r); }

    private ImportPlan Read(string? given = null, bool networkPaths = true)
    {
        File.WriteAllText(Path.Combine(_web, "duplicacy.json"), _json.ToJsonString());
        return DuplicacySetup.Read(given ?? _web, new Drives(networkPaths));
    }

    [Fact]
    public void The_setup_Web_Edition_wrote_is_planned_whole()
    {
        var plan = Read();

        Assert.Empty(plan.Errors);
        Assert.Equal(new[] { @"D:\Backups\Backspace\docs", @"E:\offsite (Backspace)", "backups (Backspace)" }, plan.Destinations.Select(d => d.PathOrSubpath));
        var (local, offsite, bucket) = (plan.Destinations[0], plan.Destinations[1], plan.Destinations[2]);
        Assert.Equal(("ExternalDrive", "Data"), (local.Kind, local.ExpectedVolumeLabel));
        Assert.Equal(("us-east-1", "s3.amazonaws.com", "bucket"), (bucket.S3Region, bucket.S3Endpoint, bucket.S3Bucket));
        Assert.True(bucket.NeedsS3Keys);

        Assert.Equal(new[] { "docs", "work", "docs_Bucket" }, plan.Backups.Select(b => b.Name));
        var docs = plan.Backups[0];
        Assert.Equal(new[] { @"C:\Users\jane\Documents" }, docs.SourcePaths);
        Assert.Equal(new[] { local.Name, offsite.Name }, docs.Targets.Select(t => t.Destination));   // its own, and the copy job's
        Assert.Contains("# was: e:(?i)\\.tmp$", docs.FiltersText);
        Assert.Equal("daily at 21:30", docs.Schedule!.ToString());
        Assert.Equal(8, docs.Threads);                                    // the job's options, not the backup's own
        // The second "docs" has no filters, so it isn't the same backup.
        Assert.All(plan.Backups, b => Assert.True(b.AskCleanup));          // no prune job for their storages
        Assert.Null(plan.Backups[2].FiltersText);
        Assert.Equal(bucket.Name, Assert.Single(plan.Backups[2].Targets).Destination);
    }

    /// <summary>A backup job says which backup by its index; the storage in
    /// the job is leftover, and the list isn't in index order.</summary>
    [Fact]
    public void Jobs_and_filters_go_by_index_not_by_position()
    {
        Assert.Equal(new[] { 0, 2, 1 }, Repositories.Select(r => r!["index"]!.GetValue<int>()));
        var plan = Read();
        var work = plan.Backups.Single(b => b.Name == "work");
        Assert.Contains("# was: -w-only/", work.FiltersText);
        Assert.Equal("every hour from 00:00", work.Schedule!.ToString());
        Assert.Contains(plan.Notes, n => n.StartsWith("work:", StringComparison.Ordinal) && n.Contains("every 15 minutes", StringComparison.Ordinal));
        Assert.Contains(plan.Notes, n => n.StartsWith("work:", StringComparison.Ordinal) && n.Contains("only on Mon, Tue, Wed, Thu, Fri;", StringComparison.Ordinal));
        var json = plan.Backups.Single(b => b.Name == "docs_Bucket").ToJson()["schedule"]!;
        Assert.Equal("Weekly", json["frequency"]!.GetValue<string>());
        Assert.Equal("12:15:00", json["timeOfDay"]!.GetValue<string>());
        Assert.Equal(2, json["weeklyDaysBitmask"]!.GetValue<int>());      // Monday, the last digit
    }

    [Theory]
    [InlineData("1000000", 1)]     // Sunday first
    [InlineData("0100000", 64)]    // then Saturday
    [InlineData("0000001", 2)]     // Monday last
    [InlineData("0011111", 62)]    // weekdays
    [InlineData("1111111", 127)]
    [InlineData("0000000", 0)]
    public void Days_are_Backspaces_bits(string days, int bits) => Assert.Equal(bits, PlannedSchedule.WeekDays(days));

    [Fact]
    public void A_schedule_every_few_hours_keeps_its_interval_and_start()
    {
        Schedule("Nightly")["frequency"] = 21600;
        Schedule("Nightly")["start"] = "01:00AM";
        var json = Read().Backups[0].ToJson()["schedule"]!;
        Assert.Equal(("Hourly", "01:00:00", 6), (json["frequency"]!.GetValue<string>(), json["timeOfDay"]!.GetValue<string>(), json["hourlyInterval"]!.GetValue<int>()));
    }

    [Fact]
    public void A_backup_nothing_ran_gets_Backspaces_default_and_says_so()
    {
        Schedule("Nightly")["days"] = "0000000";
        var plan = Read();
        Assert.Null(plan.Backups[0].ToJson()["schedule"]);
        Assert.Single(plan.Backups[0].Targets);                           // its copy job never ran either
        Assert.Contains(plan.Notes, n => n.StartsWith("docs: no schedule ran it", StringComparison.Ordinal));
    }

    [Fact]
    public void Prune_rules_of_the_backups_own_storage_are_kept_and_those_of_a_copy_named()
    {
        Assert.Null(Read().Backups[0].KeepPolicy);
        Schedule("Nightly")["jobs"]![3]!["storage"] = "Local";
        var plan = Read();
        Assert.Equal("0:1800 7:30 1:7", plan.Backups[0].KeepPolicy);
        Assert.False(plan.Backups[0].AskCleanup);
        Assert.Contains(plan.Notes, n => n.StartsWith("docs:", StringComparison.Ordinal) && n.Contains("0:365 7:30 1:7, left out", StringComparison.Ordinal));
        // For one backup only.
        Schedule("Nightly")["jobs"]![3]!["options"] = "-id work -keep 0:90";
        plan = Read();
        Assert.Null(plan.Backups[0].KeepPolicy);
        Assert.Equal("0:90", plan.Backups[1].KeepPolicy);
    }

    [Fact]
    public void The_same_folder_sent_to_two_storages_is_one_backup_with_two_destinations()
    {
        File.Copy(Path.Combine(_web, "filters", "localhost", "0"), Path.Combine(_web, "filters", "localhost", "1"));
        var plan = Read();
        Assert.Equal(new[] { "docs", "work" }, plan.Backups.Select(b => b.Name));
        Assert.Equal(3, plan.Backups[0].Targets.Count);
        Assert.Contains(plan.Notes, n => n.Contains("once per storage («Local» and «Bucket»)", StringComparison.Ordinal));
    }

    [Fact]
    public void What_is_left_out_is_named_without_its_values()
    {
        var docs = Repository(0);
        docs["report_url_enabled"] = true; docs["report_url"] = "https://example.com/private-ping";
        docs["nobackup_file"] = ".nobackup"; docs["exclude_by_attribute"] = true;
        Schedule("Nightly")["jobs"]![0]!["options"] = "-limit-rate 500 -vss -hash -key-passphrase private-phrase";
        var plan = Read();
        var notes = string.Join("\n", plan.Notes);
        foreach (var expected in new[] { "email report", "maximum run time (02:00)", "Check jobs", "report it sent", ".nobackup", "attribute", "-hash, -key-passphrase are left out" })
            Assert.Contains(expected, notes);
        Assert.Equal(500, plan.Backups[0].ToJson()["bandwidthLimitKBps"]!.GetValue<int>());

        var shown = new StringWriter();
        Program.Describe(plan, shown);
        var all = shown + Program.PlanJson(plan).ToJsonString();
        Assert.DoesNotContain("private", all);
        Assert.DoesNotContain("a1a1a1", all);                             // the encrypted passwords
        Assert.DoesNotContain("b1b1b1", all);
    }

    [Theory]
    [InlineData("sftp://me@host/dir", "no destination of this kind")]
    [InlineData("b2://bucket", "no destination of this kind")]
    [InlineData("webdav://me@host/dir", "no destination of this kind")]
    [InlineData("minio://us-east-1@nas:9000/bucket/dir", "HTTPS only")]
    [InlineData("gcd://0ABCdrive@Backups", "shared drives")]
    [InlineData("smb://me@nas:1445/share/dir", "can't open this share")]
    public void A_storage_Backspace_cannot_use_is_named_and_its_backup_too(string url, string reason)
    {
        KeepOnly(1);
        Storage("Bucket")["url"] = url;
        var plan = Read();
        Assert.Empty(plan.Backups);
        Assert.Empty(plan.Destinations);
        Assert.Contains(plan.Notes, n => n.Contains(url, StringComparison.Ordinal) && n.Contains(reason, StringComparison.Ordinal));
        Assert.Contains(plan.Notes, n => n.StartsWith("docs to storage «Bucket»: skipped", StringComparison.Ordinal));
        Assert.Contains(plan.Notes, n => n.StartsWith("Storage «Local»: left out", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("wasabi://us-east-1@s3.wasabisys.com/bucket/dir", "us-east-1", "s3.wasabisys.com")]
    [InlineData("minios://us-east-1@nas.example.com:9000/bucket/dir", "us-east-1", "nas.example.com:9000")]
    [InlineData("s3://e2@k0a1.par.idrivee2-4.com/bucket/dir", null, "k0a1.par.idrivee2-4.com")]
    public void Other_S3_storages_are_S3_destinations(string url, string? region, string endpoint)
    {
        KeepOnly(1);
        Storage("Bucket")["url"] = url;
        var d = Assert.Single(Read().Destinations);
        Assert.Equal(("S3Compatible", region, endpoint, "bucket", "dir (Backspace)"), (d.Kind, d.S3Region, d.S3Endpoint, d.S3Bucket, d.PathOrSubpath));
    }

    [Fact]
    public void A_Samba_share_is_a_network_share_that_asks_for_its_password()
    {
        KeepOnly(1);
        Storage("Bucket")["url"] = "smb://me@nas/share/";
        var d = Assert.Single(Read().Destinations);
        Assert.Equal(("NetworkShare", @"\\nas\share\Backspace", "me"), (d.Kind, d.PathOrSubpath, d.NetworkUsername));
        Assert.True(d.NeedsNetworkPassword);
        Assert.Equal("me", d.ToJson()["networkUsername"]!.GetValue<string>());
        Assert.Empty(Read(networkPaths: false).Destinations);             // Mac and Linux: a mounted folder instead
    }

    [Fact]
    public void It_is_found_from_the_home_folder_the_file_or_a_folder_below()
    {
        Assert.Equal(3, Read(_root).Backups.Count);
        Assert.Equal(3, Read(Path.Combine(_web, "duplicacy.json")).Backups.Count);
        // Its working folders look like command-line repositories.
        var work = Directory.CreateDirectory(Path.Combine(_web, "repositories", "localhost", "0", ".duplicacy")).FullName;
        File.WriteAllText(Path.Combine(work, "preferences"), """[{"name":"Local","id":"docs","repository":"C:\\x","storage":"D:\\y"}]""");
        Assert.Equal(3, Read(Path.Combine(_web, "repositories", "localhost", "0")).Backups.Count);
        Assert.Equal(3, Read(Path.Combine(_web, "repositories", "localhost")).Backups.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"storages":null,"computers":[{"name":"localhost","repositories":null}],"schedules":null}""")]
    [InlineData("not json")]
    public void An_empty_or_unreadable_setup_says_so(string text)
    {
        File.WriteAllText(Path.Combine(_web, "duplicacy.json"), text);
        var plan = DuplicacySetup.Read(_web, new Drives());
        Assert.Single(plan.Errors);
        Assert.Empty(plan.Backups);
    }
}
