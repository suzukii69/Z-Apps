using System.Reflection;

namespace SyncSamurai.Protocol;

/// <summary>
/// The SyncSamurai version as people see it ("1.0"), from &lt;Version&gt; in Directory.Build.props.
/// Numbering rule: 1.0, 1.1 … 1.5, then 2.0 (six releases per whole number); tools\Bump-Version.ps1 applies it.
/// </summary>
public static class AppVersion
{
    public static string Text { get; } = Read();

    private static string Read()
    {
        var asm = typeof(AppVersion).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
        var v = asm.GetName().Version;
        return v is null ? "1.0" : $"{v.Major}.{v.Minor}";
    }
}
