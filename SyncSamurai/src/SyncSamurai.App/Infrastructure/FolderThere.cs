using SyncSamurai.Core;
using SyncSamurai.Core.Automation;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// "Is this folder there?" for the screen thread. It never waits more than a moment: an offline NAS takes 10 to 20 seconds
/// to say no, and the whole window would freeze meanwhile. No answer in time counts as not there.
/// </summary>
internal static class FolderThere
{
    private static readonly PathProbe Probe = new(wait: TimeSpan.FromMilliseconds(1500));

    public static bool Now(string path) => VolumePath.TryResolve(path) is { } real && Probe.IsReachable(real);
}
