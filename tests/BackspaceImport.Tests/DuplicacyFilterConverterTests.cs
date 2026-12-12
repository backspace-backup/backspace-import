using System;
using System.IO;
using System.Linq;
using BackspaceImport;
using Xunit;

namespace BackspaceImport.Tests;

/// <summary>
/// A Duplicacy filters file becomes plain restic rules. Three real
/// duplicacy-util setups (a C: drive, a D: drive and a Dropbox folder; the
/// user name changed) were converted and the result approved line by line;
/// the conversion must still produce exactly that text.
/// </summary>
public sealed class DuplicacyFilterConverterTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)).Replace("\r\n", "\n");

    [Theory]
    [InlineData("local_c", @"C:\")]
    [InlineData("local_d", @"D:\")]
    [InlineData("local_dropbox", @"C:\Users\Chris\Dropbox\")]
    public void Real_setups_convert_to_the_approved_text_byte_for_byte(string setup, string source)
    {
        var converted = DuplicacyFilterConverter.Convert(Fixture(setup + ".filters"), new[] { source });
        Assert.Equal(Fixture(setup + ".restic"), converted);
        Assert.DoesNotContain("\ne:", converted);
        Assert.DoesNotContain("\ni:", converted);
    }

    [Fact]
    public void Rules_tied_to_the_backed_up_folder_start_at_the_drive_with_the_folder_s_path()
    {
        var text = "e:(?i)^Cache/\ne:(?i)/node_modules/\n";
        var converted = DuplicacyFilterConverter.Convert(text, new[] { @"C:\Users\me\Projects" });
        Assert.Contains("?:/Users/me/Projects/Cache/*", converted.Split('\n'));
        Assert.Contains("*/**/node_modules/*", converted.Split('\n'));
        // Two folders: the rooted rule once for each.
        var two = DuplicacyFilterConverter.Convert(text, new[] { @"C:\A", @"D:\B" }).Split('\n');
        Assert.Contains("?:/A/Cache/*", two);
        Assert.Contains("?:/B/Cache/*", two);
    }

    [Fact]
    public void Glob_characters_and_dollars_in_a_folder_name_are_literal()
    {
        var converted = DuplicacyFilterConverter.Convert("e:^x/\n", new[] { @"C:\My [old] $stuff" }).Split('\n');
        Assert.Contains("?:/My [[]old] $$stuff/x/*", converted);
    }

    [Fact]
    public void Linux_and_macOS_folders_are_written_as_full_paths()
    {
        var converted = DuplicacyFilterConverter.Convert("e:^cache/\n", new[] { "/home/me/data" }).Split('\n');
        Assert.Contains("/home/me/data/cache/*", converted);
    }

    [Fact]
    public void Wildcard_lines_are_converted()
    {
        var converted = DuplicacyFilterConverter.Convert("-*.tmp\n+keep/\n", new[] { @"C:\Work" }).Split('\n');
        Assert.Contains("# was: -*.tmp", converted);
        Assert.Contains("?:/Work/**/*.tmp", converted);
        Assert.Contains("!?:/Work/keep", converted);
    }

    [Fact]
    public void A_line_restic_cannot_express_is_named_rather_than_dropped_silently()
    {
        var converted = DuplicacyFilterConverter.Convert("e:(?i)\\d+\\.log$\n", new[] { @"C:\" });
        Assert.Contains("# was: e:(?i)\\d+\\.log$", converted);
        Assert.Contains("# Not converted", converted);
        Assert.Empty(ResticRules.ReadRules(converted));
    }

    [Fact]
    public void A_line_Duplicacy_ignores_is_named_and_not_turned_into_a_rule()
    {
        var converted = DuplicacyFilterConverter.Convert("node_modules\ne:(?i)\\.tmp$\n", new[] { @"C:\" });
        Assert.Contains("# was: node_modules", converted);
        Assert.DoesNotContain("node_modules", ResticRules.ReadRules(converted).Select(r => r.Pattern));
        Assert.Single(ResticRules.ReadRules(converted));
    }

    [Fact]
    public void An_empty_or_comment_only_file_gives_no_rules()
    {
        Assert.Equal("", DuplicacyFilterConverter.Convert("", new[] { @"C:\" }));
        Assert.Equal("", DuplicacyFilterConverter.Convert("# nothing yet\n\n", new[] { @"C:\" }));
    }
}
