using System.Text;

namespace WRSM.Server.Updates;

// Reads the two Steam texts the update check needs. Both use Valve's KeyValues format: "key" "value" pairs and "key" { } blocks.
public static class SteamManifest
{
    // The build that is installed, from the app manifest SteamCMD or the Steam client wrote. Null when there is none.
    public static string? ReadInstalledBuildId(string gameDirectory, string appId)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return null;
        }

        // SteamCMD with force_install_dir keeps the manifest inside the install; a Steam library keeps it two folders up
        // (steamapps\common\<install>). An install that both have written to has two, and build ids only go up.
        var fileName = $"appmanifest_{appId}.acf";
        var candidates = new List<string> { Path.Combine(gameDirectory, "steamapps", fileName) };
        var parent = Directory.GetParent(gameDirectory);
        if (parent is { Parent: { } library } && parent.Name.Equals("common", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(Path.Combine(library.FullName, fileName));
        }

        return candidates
            .Select(ReadBuildIdFromFile)
            .Where(static id => id is not null)
            .OrderByDescending(static id => ulong.Parse(id!, System.Globalization.CultureInfo.InvariantCulture))
            .FirstOrDefault();
    }

    // The build of the public branch, from "steamcmd +app_info_print". Null when the output does not contain it.
    public static string? ParsePublicBuildId(string appInfo, string appId)
    {
        return AsBuildId(ReadValue(appInfo, [appId, "depots", "branches", "public", "buildid"]));
    }

    private static string? ReadBuildIdFromFile(string path)
    {
        try
        {
            return File.Exists(path) ? AsBuildId(ReadValue(File.ReadAllText(path), ["AppState", "buildid"])) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? AsBuildId(string? value)
    {
        return ulong.TryParse(value, out var id) && id > 0 ? value : null;
    }

    private static string? ReadValue(string text, string[] path)
    {
        var blocks = new Stack<string>();
        string? key = null;
        foreach (var token in Tokenize(text))
        {
            switch (token)
            {
                case { Quoted: false, Text: "{" }:
                    blocks.Push(key ?? "");
                    key = null;
                    break;
                case { Quoted: false, Text: "}" }:
                    if (blocks.Count > 0)
                    {
                        blocks.Pop();
                    }

                    key = null;
                    break;
                default:
                    if (key is null)
                    {
                        key = token.Text;
                        break;
                    }

                    if (blocks.Count == path.Length - 1 &&
                        string.Equals(key, path[^1], StringComparison.OrdinalIgnoreCase) &&
                        blocks.Reverse().SequenceEqual(path[..^1], StringComparer.OrdinalIgnoreCase))
                    {
                        return token.Text;
                    }

                    key = null;
                    break;
            }
        }

        return null;
    }

    // Anything outside quotes other than braces is SteamCMD's own progress output and is skipped.
    private static IEnumerable<(string Text, bool Quoted)> Tokenize(string text)
    {
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index++];
            if (character is '{' or '}')
            {
                yield return (character.ToString(), false);
                continue;
            }

            if (character != '"')
            {
                continue;
            }

            var value = new StringBuilder();
            while (index < text.Length && text[index] != '"')
            {
                if (text[index] == '\\' && index + 1 < text.Length)
                {
                    index++;
                }

                value.Append(text[index++]);
            }

            index++;
            yield return (value.ToString(), true);
        }
    }
}
