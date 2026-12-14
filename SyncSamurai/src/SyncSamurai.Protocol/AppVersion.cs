using System.Reflection;

namespace SyncSamurai.Protocol;

/// <summary>
/// The SyncSamurai Pro version as people see it ("1.1.0(Beta)"), from &lt;Version&gt; and &lt;ReleaseStage&gt; in Directory.Build.props.
/// Numbering rule: major.minor.patch, patch 0-9 and minor 0-4 (1.4.9, then 2.0.0); tools\Bump-Version.ps1 applies it.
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
        return v is null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }
}
