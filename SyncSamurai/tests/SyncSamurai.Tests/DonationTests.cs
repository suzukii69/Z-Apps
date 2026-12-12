using SyncSamurai.App.Infrastructure;

namespace SyncSamurai.Tests;

public class DonationTests
{
    [Fact]
    public void BuiltInAddressesAreReadExactly()
    {
        var all = Donations.All;
        if (all.Count == 0) return; // built without the developer's file (e.g. on another machine)

        Assert.Equal(new[] { "ETH", "BASE", "BTC", "SOL", "XRP" }, all.Select(a => a.Coin));
        string A(string coin) => all.Single(a => a.Coin == coin).Address;
        Assert.Equal("0x2EfAFCcCBF0E4bED8AD3c53833F377170F18c4E9", A("ETH"));
        Assert.Equal("0x2EfAFCcCBF0E4bED8AD3c53833F377170F18c4E9", A("BASE"));
        Assert.Equal("3F6kD2hQwnw2LsU6BATV3mYBLAqhUgLrQR", A("BTC"));
        Assert.Equal("4VFcjTH773DRoZ16tuV2MkdvQKGa57wWMLCXMJBwtceS", A("SOL")); // the trailing "." in the file is not part of it
        Assert.Equal("rw2ciyaNshpHe7bCHo4bRWq6pqqynnWKQg", A("XRP"));
        Assert.Equal("3716129166", all.Single(a => a.Coin == "XRP").Memo);
        Assert.All(all.Where(a => a.Coin != "XRP"), a => Assert.Null(a.Memo));
    }

    [Fact]
    public void BadOrMissingAddressesAreLeftOut()
    {
        const string text = "ETH address:\n0x1234\nBTC address:\n3F6kD2hQwnw2LsU6BATV3mYBLAqhUgLrQR\nXRP Ledger address:\nrw2ciyaNshpHe7bCHo4bRWq6pqqynnWKQg\n";
        var list = Donations.Parse(text);
        Assert.Equal("BTC", Assert.Single(list).Coin); // ETH too short; XRP has no memo, so it isn't offered
    }
}
