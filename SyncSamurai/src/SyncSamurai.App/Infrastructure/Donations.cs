using System.IO;
using System.Text.RegularExpressions;

namespace SyncSamurai.App.Infrastructure;

/// <summary>One "send to" address the developer accepts donations at.</summary>
public sealed record DonationAddress(string Coin, string ButtonText, string Address, string? Memo = null);

/// <summary>
/// The developer's donation addresses. They are read from a copy built into the program at build time (never from a
/// file on disk), so they can't be edited after installation; each one is checked against its coin's address format.
/// </summary>
public static class Donations
{
    public const string Developer = "H.R.S. (aka: Suzukii)";

    /// <summary>The "About the Developer" text, as the developer wrote it.</summary>
    public const string AboutText =
        "Developed by H.R.S. (aka: Suzukii),\n" +
        "\"Just a humble, financially challenged, developer at the time of the this idea for an app becoming a reality\",\n" +
        "Currently free, just needing an \"AttaBoy\" compliment, if and when, you see 'em.\n\n" +
        "No sharing of this app or any of its contents without explicit, written consent from the developer, " +
        "H.R.S. (aka: Suzukii), 2026 thru 3000.";

    public const string DonationText =
        "If you feel the need to buy me a coffee or make a small donation, please feel free to do so.\n" +
        "Send donations to the Cryptocurrency addresses list after this message.";

    private static IReadOnlyList<DonationAddress>? _all;

    public static IReadOnlyList<DonationAddress> All => _all ??= Load();

    private static IReadOnlyList<DonationAddress> Load()
    {
        string text;
        try
        {
            using var s = typeof(Donations).Assembly.GetManifestResourceStream("SyncSamurai.App.d");
            if (s is null) return Array.Empty<DonationAddress>();
            text = new StreamReader(s).ReadToEnd();
        }
        catch { return Array.Empty<DonationAddress>(); }
        return Parse(text);
    }

    private const string Base58 = "[1-9A-HJ-NP-Za-km-z]";

    /// <summary>Finds each coin's address after its label; anything that isn't a valid-looking address is left out.</summary>
    public static IReadOnlyList<DonationAddress> Parse(string text)
    {
        text = text.Replace(' ', ' ');
        var list = new List<DonationAddress>();
        void Add(string coin, string button, string labelPattern, string addressPattern, string? memo = null)
        {
            var m = Regex.Match(text, labelPattern + @"[^\r\n]*\r?\n(?:\s*-+\s*\r?\n)?\s*(" + addressPattern + @")(?![1-9A-Za-z])",
                RegexOptions.IgnoreCase);
            if (m.Success) list.Add(new DonationAddress(coin, button, m.Groups[1].Value, memo));
        }

        Add("ETH", "Send Ethereum (ETH) address:", @"\bETH address:", "0x[0-9a-fA-F]{40}");
        Add("BASE", "Send BASE address:", @"\bBASE address:", "0x[0-9a-fA-F]{40}");
        Add("BTC", "Send Bitcoin (BTC) address:", @"\bBTC address:", $"(?:[13]{Base58}{{25,34}}|bc1[0-9a-z]{{20,90}})");
        Add("SOL", "Send Solana (SOL) address:", @"\bSolana address:", $"{Base58}{{32,44}}");
        var memo = Regex.Match(text, @"XRP\s+Memo:\s*(\d+)", RegexOptions.IgnoreCase);
        // XRP to an exchange account only arrives with its memo, so without a memo it isn't offered at all.
        if (memo.Success)
            Add("XRP", "Send XRP address (memo required):", @"\bXRP\s+\w+\s+address:", $"r{Base58}{{24,34}}", memo.Groups[1].Value);
        return list;
    }
}
