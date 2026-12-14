namespace SyncSamurai.Core;

/// <summary>The logos the PC app and the computer agent can wear. The pictures are in assets/logos, named by id.</summary>
public static class Logos
{
    /// <param name="Group">The sub-menu it is listed in; "" puts it directly in Logo Selection.</param>
    public sealed record Logo(string Id, string Name, string Group);

    public const string Default = "black-window";

    public static IReadOnlyList<Logo> All { get; } =
    [
        new("black-window", "Black window glass (standard)", "Dark glass"),
        new("smoke", "Smoke glass", "Dark glass"),
        new("wine", "Wine glass", "Dark glass"),
        new("brushed-steel", "Brushed steel", "Dark glass"),
        new("black-rings", "Black with red rings", "Dark glass"),
        new("ruby", "Ruby gloss", "Ruby"),
        new("cut-ruby", "Cut ruby", "Ruby"),
        new("deep-ruby", "Deep ruby", "Ruby"),
        new("scarlet", "Scarlet glow", "Ruby"),
        new("triple-ring", "Ruby triple ring", "Ruby"),
        new("sapphire", "Sapphire gloss", "Blue"),
        new("cut-sapphire", "Cut sapphire", "Blue"),
        new("midnight-blue", "Midnight blue", "Blue"),
        new("ice-blue", "Ice blue", "Blue"),
        new("steel-blue", "Steel blue", "Blue"),
        new("crimson-gold", "Crimson with a gold S", "Crimson and gold"),
        new("ruby-gold", "Gold rings on crimson", "Crimson and gold"),
        new("black-gold", "Black and gold", "Crimson and gold"),
        new("gold-crimson", "Gold with a crimson S", "Crimson and gold"),
        new("classic", "Classic", ""),
    ];

    /// <summary>The id to use for a saved choice: the standard logo when nothing, or something unknown, was saved.</summary>
    public static string Find(string? id) => All.Any(l => l.Id == id) ? id! : Default;
}
