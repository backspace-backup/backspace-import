using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BackspaceImport;

/// <summary>
/// Converts a Duplicacy filters file into plain restic rules, the text
/// Backspace keeps as a backup's Filters and hands to restic unchanged.
///
/// <list type="bullet">
/// <item>Duplicacy lets the first matching line decide, restic the last, so
/// each uninterrupted group of <c>e:</c>/<c>i:</c> (and <c>-</c>/<c>+</c>)
/// lines is written in restic's order (<see cref="DuplicacyFilterTranslator"/>),
/// under a <c># was:</c> comment naming the line each rule came from.</item>
/// <item>A rule tied to the top of the backed-up folder (<c>^X</c>, or a
/// wildcard line) becomes a rule from the top of the drive:
/// <c>?:/Users/Chris/Dropbox/X</c> for C:\Users\Chris\Dropbox (<c>?:</c>
/// matches any drive: only a drive name holds ':'). On Linux and macOS the
/// folder's full path is used.</item>
/// <item>A literal <c>$</c> is written <c>$$</c>: restic expands <c>$NAME</c> in
/// an exclude file.</item>
/// <item>A line no restic rule can express is named in a comment, never
/// dropped silently.</item>
/// <item>Comments are dropped: they described the Duplicacy lines.</item>
/// </list>
/// </summary>
internal static class DuplicacyFilterConverter
{
    internal const string RunHeader1 = "# Your rules, converted from Duplicacy. restic lets the last matching rule decide,";
    internal const string RunHeader2 = "# so a rule starting with ! comes after the rules it overrides.";

    private static bool IsRegexLine(string line) => DuplicacyFilterTranslator.IsDuplicacyLine(line);
    private static bool IsWildcardLine(string line) => line.Length > 1 && line[0] is '+' or '-';

    /// <summary>The restic text for <paramref name="text"/>, a Duplicacy
    /// filters file, for a backup of <paramref name="sources"/>.</summary>
    internal static string Convert(string? text, IReadOnlyCollection<string>? sources)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();
        var prefixes = Prefixes(sources);

        var file = new List<string>();
        var run = new List<DuplicacyFilterTranslator.Line>();

        void Flush()
        {
            if (run.Count == 0) return;
            file.AddRange(ConvertRun(run, prefixes));
            file.Add("");
            run.Clear();
        }

        foreach (var line in lines)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            if (IsRegexLine(line)) { run.Add(DuplicacyFilterTranslator.Parse(line)); continue; }
            if (IsWildcardLine(line)) { run.Add(ParseWildcard(line)); continue; }
            // Anything else is no Duplicacy rule; Duplicacy ignores it too.
            Flush();
            file.Add("# was: " + line);
            file.Add("# Not converted: Duplicacy reads only lines starting with +, -, i: or e:.");
            file.Add("");
        }
        Flush();
        return file.Count == 0 ? "" : string.Join("\n", file).TrimEnd('\n') + "\n";
    }

    /// <summary>One group of Duplicacy lines in restic's order, each rule
    /// under a <c># was:</c> comment naming its line.</summary>
    private static List<string> ConvertRun(List<DuplicacyFilterTranslator.Line> run, IReadOnlyList<string> prefixes)
    {
        var untranslated = new List<string>();
        var rules = DuplicacyFilterTranslator.TranslateRun(run, untranslated);
        // The rules each line stands for on its own; a rule restic needs to
        // keep a folder empty around an include belongs to the include.
        var own = run.Select(l => (Line: l, Globs: Own(l))).ToList();
        var output = new List<string> { RunHeader1, RunHeader2 };
        DuplicacyFilterTranslator.Line? last = null;
        foreach (var rule in rules)
        {
            var text = (rule.Negated ? "!" : "") + rule.Glob;
            var owner = own.FirstOrDefault(o => o.Globs.Contains(text)).Line
                ?? own.FirstOrDefault(o => o.Line.Include && o.Globs.Any(g => text == g[1..] + "/*")).Line;
            if (owner is not null && !ReferenceEquals(owner, last)) { output.Add("# was: " + owner.Source); last = owner; }
            output.AddRange(Anchor(text, prefixes));
        }
        foreach (var line in untranslated)
        {
            output.Add("# was: " + line);
            output.Add("# Not converted: no restic rule means the same, so this line is left out.");
        }
        return output;
    }

    private static List<string> Own(DuplicacyFilterTranslator.Line line)
    {
        var globs = DuplicacyFilterTranslator.ToGlobs(line.Regex);
        if (globs is null) return new();
        return line.Include
            ? globs.Select(g => "!" + g.Glob.TrimEnd('/')).ToList()
            : globs.Select(g => g.Glob.EndsWith('/') ? g.Glob + "*" : g.Glob).ToList();
    }

    /// <summary>Duplicacy's <c>+</c>/<c>-</c> wildcard lines match the whole
    /// path from the top of the backed-up folder; <c>*</c> may cross folders.</summary>
    private static DuplicacyFilterTranslator.Line ParseWildcard(string line)
    {
        var regex = new StringBuilder("^");
        foreach (var c in line[1..])
        {
            if (c == '*') regex.Append(".*");
            else if (c == '?') regex.Append('.');
            else if (c is '(' or ')' or '[' or ']' or '\\' or '.' or '^' or '$' or '{' or '}' or '|' or '+') regex.Append('\\').Append(c);
            else regex.Append(c);
        }
        regex.Append('$');
        return new(line[0] == '+', false, regex.ToString(), line);
    }

    /// <summary>A rule tied to the top of the backed-up folder (<c>/X</c>)
    /// written from the top of the drive, once for each folder; any other
    /// rule unchanged. A literal <c>$</c> becomes <c>$$</c>.</summary>
    internal static IEnumerable<string> Anchor(string glob, IReadOnlyList<string> prefixes)
    {
        var negated = glob.StartsWith('!');
        var body = negated ? glob[1..] : glob;
        if (!body.StartsWith('/')) return new[] { Dollars(glob) };
        return prefixes.Select(p => Dollars((negated ? "!" : "") + p + body)).Distinct(StringComparer.Ordinal);
    }

    private static string Dollars(string rule) => rule.Replace("$", "$$");

    /// <summary>Where the backed-up folders start, as a restic rule writes it:
    /// <c>?:</c> for C:\, <c>?:/Users/Chris/Dropbox</c> for that folder,
    /// <c>/home/me</c> on Linux. Glob characters in the names are escaped.</summary>
    internal static IReadOnlyList<string> Prefixes(IReadOnlyCollection<string>? sources)
    {
        var result = new List<string>();
        foreach (var source in sources ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            var prefix = Prefix(source.Trim());
            if (!result.Contains(prefix, StringComparer.OrdinalIgnoreCase)) result.Add(prefix);
        }
        if (result.Count == 0) result.Add(OperatingSystem.IsWindows() ? "?:" : "");
        return result;
    }

    private static string Prefix(string source)
    {
        var path = source.Replace('\\', '/').TrimEnd('/');
        if (path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]))
            return "?:" + EscapeNames(path[2..]);
        if (path.StartsWith("//", StringComparison.Ordinal))
            return "//" + EscapeNames(path[2..]);
        return EscapeNames(path);
    }

    /// <summary>Folder names as literal text in a restic rule.</summary>
    internal static string EscapeNames(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (var c in path)
            sb.Append(c is '[' or '*' or '?' ? $"[{c}]" : c.ToString());
        return sb.ToString();
    }
}
