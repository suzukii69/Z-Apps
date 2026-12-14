using System.Text;
using SyncSamurai.Core;
using Xunit;

namespace SyncSamurai.Tests;

public class PinnedShortcutTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ss-pins-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Pin(string name, byte[] content)
    {
        string file = Path.Combine(_dir, name);
        File.WriteAllBytes(file, content);
        return file;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_pin_under_another_name_is_recognised_by_the_program_it_starts(int shift)
    {
        var content = new byte[shift].Concat(Encoding.Unicode.GetBytes(@"C:\Program Files\SyncSamurai\SyncSamurai.exe")).ToArray();
        Assert.True(PinnedShortcut.IsSyncSamurai(Pin("Open after setup.lnk", content)));
    }

    [Fact]
    public void Plain_text_paths_count_and_other_programs_do_not()
    {
        Assert.True(PinnedShortcut.IsSyncSamurai(Pin("x.lnk", Encoding.Latin1.GetBytes(@"D:\Apps\SyncSamurai.exe"))));
        Assert.False(PinnedShortcut.IsSyncSamurai(Pin("GoodSync.lnk", Encoding.Unicode.GetBytes(@"C:\Apps\GoodSync.exe"))));
        Assert.True(PinnedShortcut.IsSyncSamurai(Pin("SyncSamurai Pro.lnk", Array.Empty<byte>())));
    }
}
