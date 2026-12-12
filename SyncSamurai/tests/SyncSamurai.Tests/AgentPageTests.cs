using System.Text.RegularExpressions;
using Acornima;

namespace SyncSamurai.Tests;

public class AgentPageTests
{
    private static string Page()
    {
        using var s = typeof(AgentPageTests).Assembly.GetManifestResourceStream("Agent.WebUi.html")!;
        return new StreamReader(s).ReadToEnd();
    }

    [Fact]
    public void Settings_page_script_has_no_syntax_errors()
    {
        var script = Regex.Match(Page(), "<script>(.*)</script>", RegexOptions.Singleline);
        Assert.True(script.Success);
        new Parser().ParseScript(script.Groups[1].Value); // throws, with the line number, on a syntax error
    }

    [Fact]
    public void Every_button_on_the_settings_page_does_something()
    {
        string page = Page();
        foreach (Match b in Regex.Matches(page, @"<button[^>]*\sid=""(\w+)"""))
            Assert.Matches($@"\$\(""{b.Groups[1].Value}""\)\.onclick", page);
    }
}
