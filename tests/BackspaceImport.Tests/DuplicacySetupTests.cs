using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BackspaceImport;
using Xunit;

namespace BackspaceImport.Tests;

/// <summary>
/// Both layouts the import reads: a folder that is one Duplicacy repository,
/// and a duplicacy-util folder holding several plus their yaml files. Drive
/// letters are answered by <see cref="Drives"/>, so the tests decide which
/// drives are connected.
/// </summary>
public sealed class DuplicacySetupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("backspace-import-test-").FullName;
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private sealed class Drives(Dictionary<string, string>? labels = null, string system = "C:") : IDrives
    {
        public string? Label(string letter) => labels?.GetValueOrDefault(letter.ToUpperInvariant());
        public bool IsSystemDrive(string letter) => string.Equals(letter, system, StringComparison.OrdinalIgnoreCase);
    }

    private static void Preferences(string dir, params object[] storages) =>
        File.WriteAllText(Path.Combine(dir, "preferences"), JsonSerializer.Serialize(storages));

    private string Repo(string folder, string id, string storage, string repository = ".", bool encrypted = true)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        var dot = Directory.CreateDirectory(Path.Combine(repo, ".duplicacy")).FullName;
        Preferences(dot, new { name = "default", id, repository, storage, encrypted });
        return repo;
    }

    [Fact]
    public void One_repository_plans_its_backup_and_destination()
    {
        var repo = Repo("docs", "my-laptop", "dropbox://Apps/Backups/me", repository: @"C:\Users\jane\Documents");
        File.WriteAllText(Path.Combine(repo, ".duplicacy", "filters"), "+*.txt\n-*.log\n");

        var plan = DuplicacySetup.Read(repo, new Drives());

        Assert.Empty(plan.Errors);
        var backup = Assert.Single(plan.Backups);
        Assert.Equal("my-laptop", backup.Name);                       // the snapshot id, not the folder
        Assert.Equal(new[] { @"C:\Users\jane\Documents" }, backup.SourcePaths);
        Assert.Contains("# was: +*.txt", backup.FiltersText);
        Assert.Contains("?:/Users/jane/Documents/**/*.log", backup.FiltersText!.Split('\n'));
        var dest = Assert.Single(plan.Destinations);
        Assert.Equal("DropboxAppScoped", dest.Kind);
        Assert.Equal("Apps/Backups/me", dest.PathOrSubpath);           // Dropbox: Backspace has its own app folder
        Assert.True(dest.NeedsSignIn);
        Assert.Equal(dest.Name, Assert.Single(backup.Targets).Destination);

        var json = backup.ToJson();
        Assert.Equal(dest.Name, json["targets"]![0]!["destinationId"]!.GetValue<string>());
        Assert.Null(json["useVss"]);                                    // Backspace's default
        Assert.Null(json["keepPolicy"]);
    }

    [Fact]
    public void A_local_storage_gets_a_new_folder_beside_it_never_inside()
    {
        var storage = Path.Combine(_root, "storage");
        var repo = Repo("docs", "docs", storage, encrypted: false);

        var plan = DuplicacySetup.Read(repo, new Drives());

        var dest = Assert.Single(plan.Destinations);
        Assert.Equal(storage + " (Backspace)", dest.PathOrSubpath);
        Assert.Equal(storage, dest.DuplicacyStorage);
        // "." is the repository folder itself.
        Assert.Equal(repo, Assert.Single(Assert.Single(plan.Backups).SourcePaths));
    }

    [Fact]
    public void A_duplicacy_util_folder_plans_every_repository_with_its_yaml_settings()
    {
        Repo("local_c", "local_c", @"D:\Backups\c", encrypted: false);
        Repo("dropbox", "dropbox", "dropbox://Apps/dupli/main");
        File.WriteAllText(Path.Combine(_root, "dropbox.yaml"), """
            repository: .
            storage:
                -   name: default
                    threads: 4
                    vss: false
            prune:
                -   storage: default
                    keep: "0:180 30:60 7:14"
                    threads: 6
            check:
                -   storage: default
            """);

        var plan = DuplicacySetup.Read(_root, new Drives(new() { ["D:"] = "Data" }));

        Assert.Equal(new[] { "dropbox", "local_c" }, plan.Backups.Select(b => b.Name).OrderBy(n => n));
        var dropbox = plan.Backups.Single(b => b.Name == "dropbox");
        Assert.Equal(4, dropbox.Threads);
        Assert.Equal(4, Assert.Single(dropbox.Targets).Threads);
        Assert.False(dropbox.UseVss);
        Assert.Equal("0:180 30:60 7:14", dropbox.KeepPolicy);
        var json = dropbox.ToJson();
        Assert.False(json["useVss"]!.GetValue<bool>());
        Assert.True(json["vssDisabledAcknowledged"]!.GetValue<bool>()); // Backspace asks for both
        Assert.Equal("0:180 30:60 7:14", json["keepPolicy"]!.GetValue<string>());

        var local = plan.Backups.Single(b => b.Name == "local_c");
        Assert.Null(local.KeepPolicy);
        Assert.Null(local.FiltersText);                                 // no filters: Backspace's recommended ones
        Assert.Null(local.ToJson()["filtersText"]);
        // D: is connected, named and not the system drive: an external drive.
        var d = plan.Destinations.Single(x => x.DuplicacyStorage == @"D:\Backups\c");
        Assert.Equal("ExternalDrive", d.Kind);
        Assert.Equal("D:", d.ExpectedDriveLetter);
        Assert.Equal("Data", d.ExpectedVolumeLabel);
        Assert.Equal(@"D:\Backups\c (Backspace)", d.PathOrSubpath);
    }

    [Fact]
    public void A_storage_on_the_system_drive_is_a_local_folder()
    {
        Repo("docs", "docs", @"C:\Backups\docs");
        var d = Assert.Single(DuplicacySetup.Read(_root, new Drives(new() { ["C:"] = "Windows" })).Destinations);
        Assert.Equal("LocalFolder", d.Kind);
        Assert.Null(d.ToJson()["expectedDriveLetter"]);                 // only external drives carry one
    }

    [Fact]
    public void A_storage_on_an_unconnected_drive_letter_is_an_external_drive()
    {
        Repo("local_dropbox", "local_dropbox", @"M:\Backup\Duplicacy\local_dropbox");
        var d = Assert.Single(DuplicacySetup.Read(_root, new Drives()).Destinations);
        Assert.Equal("ExternalDrive", d.Kind);
        Assert.Equal("M:", d.ExpectedDriveLetter);
        Assert.Equal(@"M:\Backup\Backspace\local_dropbox", d.PathOrSubpath);
        Assert.Equal("M:", d.ToJson()["expectedDriveLetter"]!.GetValue<string>());
    }

    /// <summary>Duplicacy has no drive-name setting, so run scripts checked the
    /// drive's name themselves. That check becomes the destination's expected
    /// drive name, even with the drive unplugged.</summary>
    [Fact]
    public void The_drive_name_a_run_script_required_becomes_the_expected_drive_name()
    {
        Repo("local_dropbox", "local_dropbox", @"M:\Backup\Duplicacy\local_dropbox");
        File.WriteAllText(Path.Combine(_root, "run-backup-local_dropbox.bat"),
            "@echo off\r\nfor /f %%I in (\r\n    '2^>NUL wmic logicaldisk where \"VolumeName='My Passport' and Name='M:'\" get Name /value ^| find \"=\"'\r\n) do set \"%%I\"\r\n");
        // A check for another letter must not be taken.
        File.WriteAllText(Path.Combine(_root, "run-backup-other.bat"), "wmic logicaldisk where \"VolumeName='Other' and Name='B:'\"");

        var d = Assert.Single(DuplicacySetup.Read(_root, new Drives()).Destinations);
        Assert.Equal("ExternalDrive", d.Kind);
        Assert.Equal("My Passport", d.ExpectedVolumeLabel);
        Assert.Null(DuplicacySetup.VolumeLabelFromScripts(_root, "N:"));
        Assert.Equal("Other", DuplicacySetup.VolumeLabelFromScripts(_root, "b:"));
    }

    [Theory]
    [InlineData("s3://us-east-1@s3.amazonaws.com/my-bucket/path/to/data", "us-east-1", "s3.amazonaws.com", "my-bucket", "path/to/data (Backspace)")]
    [InlineData("s3://s3.eu-west-1.amazonaws.com/bucket-only/sub", null, "s3.eu-west-1.amazonaws.com", "bucket-only", "sub (Backspace)")]
    [InlineData("s3://just-the-bucket", null, null, "just-the-bucket", "backspace")]
    public void S3_urls_are_split_into_region_endpoint_bucket_and_folder(string url, string? region, string? endpoint, string bucket, string folder)
    {
        Repo("s3", "s3", url);
        var d = Assert.Single(DuplicacySetup.Read(_root, new Drives()).Destinations);
        Assert.Equal("S3Compatible", d.Kind);
        Assert.Equal(region, d.S3Region);
        Assert.Equal(endpoint, d.S3Endpoint);
        Assert.Equal(bucket, d.S3Bucket);
        Assert.Equal(folder, d.PathOrSubpath);
        Assert.True(d.NeedsS3Keys);
    }

    [Theory]
    [InlineData("sftp://me@host/backups")]
    [InlineData("b2://bucket")]
    [InlineData("odb://Backups")]
    public void Storages_Backspace_has_no_destination_for_are_named_and_left_out(string url)
    {
        Repo("docs", "docs", url);
        var plan = DuplicacySetup.Read(_root, new Drives());
        Assert.Empty(plan.Destinations);
        Assert.Empty(plan.Backups);
        Assert.Contains(plan.Notes, n => n.Contains(url, StringComparison.Ordinal));
    }

    /// <summary>duplicacy-util setups made with -pref-dir keep a one-line
    /// .duplicacy file naming the folder that holds preferences and filters,
    /// and a restore profile shares the snapshot id of the backup it restores.</summary>
    [Fact]
    public void A_pref_dir_layout_is_found_and_a_restore_profile_does_not_replace_the_backup()
    {
        void PrefDirRepo(string folder, string id, string repository, string? filters)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
            File.WriteAllText(Path.Combine(dir, ".duplicacy"), dir);
            Preferences(dir, new { name = "dropbox", id, repository, storage = "dropbox://chris_" + id, encrypted = true });
            if (filters is not null) File.WriteAllText(Path.Combine(dir, "filters"), filters);
        }
        PrefDirRepo("local_c", "local_c", @"C:\", "e:(?i)^Windows/\ne:(?i)/node_modules/\n");
        PrefDirRepo("local_c_restored", "local_c", @"C:\local_c", null);

        var plan = DuplicacySetup.Read(_root, new Drives());

        var backup = Assert.Single(plan.Backups);
        Assert.Equal("local_c", backup.Name);
        Assert.Equal(new[] { @"C:\" }, backup.SourcePaths);
        Assert.Contains(plan.Notes, n => n.StartsWith("local_c_restored", StringComparison.Ordinal) && n.Contains("restore profile", StringComparison.Ordinal));
        var lines = backup.FiltersText!.Split('\n');
        Assert.Contains("?:/Windows/*", lines);
        Assert.Contains("# was: e:(?i)/node_modules/", lines);
        Assert.Contains("*/**/node_modules/*", lines);
    }

    [Fact]
    public void Two_storages_of_one_repository_are_two_targets_and_a_shared_storage_one_destination()
    {
        var a = Directory.CreateDirectory(Path.Combine(_root, "a")).FullName;
        Preferences(Directory.CreateDirectory(Path.Combine(a, ".duplicacy")).FullName,
            new { name = "default", id = "a", repository = ".", storage = "dropbox://shared", encrypted = true },
            new { name = "offsite", id = "a", repository = ".", storage = "gcd://Backups/a", encrypted = true });
        Repo("b", "b", "dropbox://shared");

        var plan = DuplicacySetup.Read(_root, new Drives());

        Assert.Equal(2, plan.Destinations.Count);
        Assert.Equal(new[] { "Dropbox - shared", "Google Drive - Backups/a (Backspace)" }, plan.Backups.Single(b => b.Name == "a").Targets.Select(t => t.Destination));
        Assert.Equal("Dropbox - shared", Assert.Single(plan.Backups.Single(b => b.Name == "b").Targets).Destination);
    }

    [Fact]
    public void A_folder_without_Duplicacy_says_what_to_give()
    {
        var plan = DuplicacySetup.Read(_root, new Drives());
        Assert.Contains(".duplicacy", Assert.Single(plan.Errors));
        Assert.Empty(plan.Backups);
        var missing = DuplicacySetup.Read(Path.Combine(_root, "nope"), new Drives());
        Assert.Contains("does not exist", Assert.Single(missing.Errors));
    }

    [Theory]
    [InlineData(@"M:\Backup\Duplicacy\local_dropbox", @"M:\Backup\Backspace\local_dropbox")]
    [InlineData(@"D:\Backups\c", @"D:\Backups\c (Backspace)")]
    [InlineData("Backups/duplicacy/main", "Backups/Backspace/main")]
    public void Backspace_never_writes_into_Duplicacys_storage(string duplicacy, string backspace)
        => Assert.Equal(backspace, DuplicacySetup.BesideDuplicacyStorage(duplicacy));

    [Theory]
    [InlineData("My Laptop (old)", "My_Laptop_old")]
    [InlineData("local_c", "local_c")]
    [InlineData("  ", "imported")]
    public void Backup_names_keep_letters_digits_dashes_and_underscores(string raw, string name)
        => Assert.Equal(name, DuplicacySetup.SanitizeName(raw));

    [Fact]
    public void A_Web_Edition_folder_is_named_and_not_read()
    {
        var root = Directory.CreateTempSubdirectory("bsi-web-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "duplicacy.json"), "{}");
            var plan = DuplicacySetup.Read(root);
            Assert.Contains(plan.Errors, e => e.Contains("Web Edition", StringComparison.Ordinal));
            Assert.Empty(plan.Backups);
            // Without it, the usual message.
            File.Delete(Path.Combine(root, "duplicacy.json"));
            Assert.DoesNotContain(DuplicacySetup.Read(root).Errors, e => e.Contains("Web Edition", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }
}
