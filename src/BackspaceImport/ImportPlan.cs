using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace BackspaceImport;

/// <summary>What an import would create in Backspace, before anything is
/// created: each destination and backup as the JSON Backspace's
/// <c>--add-destination</c> and <c>--add-backup</c> commands read.</summary>
public sealed class ImportPlan
{
    public string Folder { get; init; } = "";
    public List<PlannedDestination> Destinations { get; } = new();
    public List<PlannedBackup> Backups { get; } = new();
    /// <summary>Folders or storages deliberately not imported, with the reason.</summary>
    public List<string> Notes { get; } = new();
    public List<string> Errors { get; } = new();
}

/// <summary>A destination for <c>Backspace --add-destination</c>.</summary>
public sealed class PlannedDestination
{
    public string Name { get; set; } = "";
    /// <summary>Backspace's destination kind: LocalFolder, ExternalDrive,
    /// NetworkShare, S3Compatible, DropboxAppScoped, GoogleDrive, OneDrivePersonal.</summary>
    public string Kind { get; set; } = "LocalFolder";
    public string PathOrSubpath { get; set; } = "";
    public string? S3Region { get; set; }
    public string? S3Endpoint { get; set; }
    public string? S3Bucket { get; set; }
    /// <summary>The user a network share is opened as.</summary>
    public string? NetworkUsername { get; set; }
    public string? ExpectedDriveLetter { get; set; }
    public string? ExpectedVolumeLabel { get; set; }
    /// <summary>The Duplicacy storage it stands beside, as Duplicacy wrote it.</summary>
    public string DuplicacyStorage { get; set; } = "";

    public bool NeedsSignIn => Kind is "DropboxAppScoped" or "GoogleDrive" or "OneDrivePersonal";
    public bool NeedsS3Keys => Kind == "S3Compatible";
    public bool NeedsNetworkPassword => NetworkUsername is { Length: > 0 };

    /// <summary>Same place, same destination: a second storage URL naming it
    /// adds nothing.</summary>
    internal string Key => $"{Kind}|{S3Endpoint}|{S3Bucket}|{PathOrSubpath}".ToLowerInvariant();

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["name"] = Name, ["kind"] = Kind };
        if (PathOrSubpath.Length > 0) json["pathOrSubpath"] = PathOrSubpath;
        if (S3Region is { Length: > 0 }) json["s3Region"] = S3Region;
        if (S3Endpoint is { Length: > 0 }) json["s3Endpoint"] = S3Endpoint;
        if (S3Bucket is { Length: > 0 }) json["s3Bucket"] = S3Bucket;
        if (NetworkUsername is { Length: > 0 }) json["networkUsername"] = NetworkUsername;
        if (Kind == "ExternalDrive")
        {
            if (ExpectedDriveLetter is { Length: > 0 }) json["expectedDriveLetter"] = ExpectedDriveLetter;
            if (ExpectedVolumeLabel is { Length: > 0 }) json["expectedVolumeLabel"] = ExpectedVolumeLabel;
        }
        return json;
    }
}

/// <summary>A backup for <c>Backspace --add-backup</c>. Everything not listed
/// here (checks, cleanup times) or null gets what a backup made in
/// Backspace's window gets.</summary>
public sealed class PlannedBackup
{
    public string Name { get; set; } = "";
    public string DuplicacyFolder { get; set; } = "";
    public List<string> SourcePaths { get; } = new();
    /// <summary>Destination names, with Duplicacy's per-storage thread count.</summary>
    public List<(string Destination, int? Threads)> Targets { get; } = new();
    public int? Threads { get; set; }
    /// <summary>Duplicacy's <c>-limit-rate</c>, in KB/s.</summary>
    public int? BandwidthLimitKBps { get; set; }
    /// <summary>Null leaves Backspace's default, daily at 20:00.</summary>
    public PlannedSchedule? Schedule { get; set; }
    public bool UseVss { get; set; } = true;
    /// <summary>Duplicacy's <c>-keep</c> rules (<c>0:365 30:90 7:30 1:7</c>),
    /// which Backspace reads as they are; null leaves Backspace's default.</summary>
    public string? KeepPolicy { get; set; }
    /// <summary>Duplicacy is known to have removed none of its snapshots, so
    /// the person chooses: keep everything, or Backspace's default cleanup.</summary>
    public bool AskCleanup { get; set; }
    /// <summary>The choice was to keep every snapshot.</summary>
    public bool KeepEverything { get; set; }
    /// <summary>The Duplicacy filters converted to restic rules; null when
    /// the repository had none, so Backspace adds its recommended exclusions.</summary>
    public string? FiltersText { get; set; }
    /// <summary>Lines of the filters file no restic rule can express.</summary>
    public int UnconvertedFilterLines { get; set; }

    public JsonObject ToJson()
    {
        var targets = new JsonArray();
        foreach (var (destination, threads) in Targets)
        {
            var t = new JsonObject { ["destinationId"] = destination };
            if (threads is { } n) t["threadsOverride"] = n;
            targets.Add(t);
        }
        var sources = new JsonArray();
        foreach (var s in SourcePaths) sources.Add(s);
        var json = new JsonObject { ["name"] = Name, ["sourcePaths"] = sources, ["targets"] = targets };
        if (Threads is { } count) json["threads"] = count;
        if (BandwidthLimitKBps is { } rate) json["bandwidthLimitKBps"] = rate;
        if (Schedule is not null) json["schedule"] = Schedule.ToJson();
        if (!UseVss) { json["useVss"] = false; json["vssDisabledAcknowledged"] = true; }
        if (KeepEverything) json["keepPolicy"] = "";                      // no rules: nothing is removed
        else if (KeepPolicy is { Length: > 0 }) json["keepPolicy"] = KeepPolicy;
        if (FiltersText is not null) json["filtersText"] = FiltersText;
        return json;
    }
}
