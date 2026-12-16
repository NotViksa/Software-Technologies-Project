namespace BoardGameCafe.Web.Presentation.Common;

public static class GameArt
{
    private const string Fallback = "/images/hero.jpg";

    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Catan"] = "catan.jpg",
        ["Ticket to Ride"] = "ticket-to-ride.jpg",
        ["Codenames"] = "codenames.jpg",
        ["Dixit"] = "dixit.jpg",
        ["Carcassonne"] = "carcassonne.jpg",
        ["Azul"] = "azul.jpg",
        ["Pandemic"] = "pandemic.jpg",
        ["Terraforming Mars"] = "terraforming-mars.jpg",
        ["7 Wonders"] = "7-wonders.jpg",
        ["Splendor"] = "splendor.jpg",
    };

    public static string For(string title) =>
        Files.TryGetValue(title.Trim(), out var file) ? $"/images/games/{file}" : Fallback;
}
