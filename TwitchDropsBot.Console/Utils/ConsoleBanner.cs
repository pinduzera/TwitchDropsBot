namespace TwitchDropsBot.Console.Utils;

public static class ConsoleBanner
{
    // Figlet "standard" rendering of the bot name. Printable ASCII only (0x20-0x7E) so the
    // banner survives terminals, Docker logs and log collectors that mangle other encodings.
    private const string Art = """
 _____          _ _       _     ____                      ____        _
|_   _|_      _(_) |_ ___| |__ |  _ \ _ __ ___  _ __  ___| __ )  ___ | |_
  | | \ \ /\ / / | __/ __| '_ \| | | | '__/ _ \| '_ \/ __|  _ \ / _ \| __|
  | |  \ V  V /| | || (__| | | | |_| | | | (_) | |_) \__ \ |_) | (_) | |_
  |_|   \_/\_/ |_|\__\___|_| |_|____/|_|  \___/| .__/|___/____/ \___/ \__|
                                               |_|
""";

    public static string Build(string uiVersion, string coreVersion)
    {
        var printable = new string(Art
            .Where(character => character is '\n' or '\r' or (>= ' ' and <= '~'))
            .ToArray());

        return printable +
               Environment.NewLine +
               $"  TwitchDropsBot {uiVersion}  |  Core {coreVersion}" +
               Environment.NewLine;
    }

    public static void Print(string uiVersion, string coreVersion)
    {
        System.Console.WriteLine(Build(uiVersion, coreVersion));
    }
}
