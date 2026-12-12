using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace BackspaceImport;

/// <summary>
/// A tiny parser for the shape of duplicacy-util repository yaml files
/// (storage, prune and check lists). No YAML library for one format with a
/// 4-key vocabulary.
/// </summary>
internal static class SimpleYaml
{
    // Example input:
    //   repository: .
    //   storage:
    //       -   name: dropbox
    //           threads: 1
    //           vss: true
    //   prune:
    //       -   storage: dropbox
    //           keep: "0:700 30:365 7:90 1:14"
    //           threads: 6
    //   check:
    //       -   storage: dropbox

    public sealed class Root
    {
        public string? Repository { get; set; }
        public List<StorageEntry>? Storage { get; set; }
        public List<PruneEntry>? Prune { get; set; }
        public List<CheckEntry>? Check { get; set; }
    }

    public sealed class StorageEntry
    {
        public string? Name { get; set; }
        public int? Threads { get; set; }
        public bool? Vss { get; set; }
    }

    public sealed class PruneEntry
    {
        public string? Storage { get; set; }
        public string? Keep { get; set; }
        public int? Threads { get; set; }
    }

    public sealed class CheckEntry
    {
        public string? Storage { get; set; }
    }

    public static Root Parse(string text)
    {
        var root = new Root();
        string? currentList = null;            // "storage" | "prune" | "check"
        Dictionary<string, string>? currentItem = null;

        void Flush()
        {
            if (currentList is null || currentItem is null) return;
            switch (currentList)
            {
                case "storage":
                    (root.Storage ??= new()).Add(new StorageEntry
                    {
                        Name = currentItem.GetValueOrDefault("name"),
                        Threads = int.TryParse(currentItem.GetValueOrDefault("threads"), out var t) ? t : null,
                        Vss = bool.TryParse(currentItem.GetValueOrDefault("vss"), out var v) ? v : null,
                    });
                    break;
                case "prune":
                    (root.Prune ??= new()).Add(new PruneEntry
                    {
                        Storage = currentItem.GetValueOrDefault("storage"),
                        Keep = currentItem.GetValueOrDefault("keep"),
                        Threads = int.TryParse(currentItem.GetValueOrDefault("threads"), out var tp) ? tp : null,
                    });
                    break;
                case "check":
                    (root.Check ??= new()).Add(new CheckEntry
                    {
                        Storage = currentItem.GetValueOrDefault("storage"),
                    });
                    break;
            }
            currentItem = null;
        }

        var listHeader = new Regex(@"^\s*(storage|prune|check)\s*:\s*$", RegexOptions.IgnoreCase);
        var itemStart = new Regex(@"^\s*-\s*(?<k>[\w-]+)\s*:\s*(?<v>.*?)\s*$");
        var kvPair = new Regex(@"^\s{2,}(?<k>[\w-]+)\s*:\s*(?<v>.*?)\s*$");
        var rootKv = new Regex(@"^(?<k>[\w-]+)\s*:\s*(?<v>.*?)\s*$");

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#")) continue;

            var hm = listHeader.Match(line);
            if (hm.Success) { Flush(); currentList = hm.Groups[1].Value.ToLowerInvariant(); continue; }

            var im = itemStart.Match(line);
            if (im.Success && currentList is not null)
            {
                Flush();
                currentItem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [im.Groups["k"].Value] = TrimQuotes(im.Groups["v"].Value),
                };
                continue;
            }

            var km = kvPair.Match(line);
            if (km.Success && currentItem is not null)
            {
                currentItem[km.Groups["k"].Value] = TrimQuotes(km.Groups["v"].Value);
                continue;
            }

            // Root-level key (e.g. "repository: .")
            var rm = rootKv.Match(line);
            if (rm.Success && currentList is null)
            {
                if (string.Equals(rm.Groups["k"].Value, "repository", StringComparison.OrdinalIgnoreCase))
                    root.Repository = TrimQuotes(rm.Groups["v"].Value);
            }
        }
        Flush();
        return root;
    }

    private static string TrimQuotes(string s)
    {
        if (s.Length >= 2 && (s[0] == '"' && s[^1] == '"' || s[0] == '\'' && s[^1] == '\''))
            return s.Substring(1, s.Length - 2);
        return s;
    }
}
