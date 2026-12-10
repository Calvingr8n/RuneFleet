using System.Text;

namespace RuneFleet.Services
{
    /// <summary>
    /// Reads and replaces RuneLite's --profile option in an account's Arguments.
    /// Works on whole arguments, so text inside a quoted argument is left alone.
    /// </summary>
    internal static class LaunchArguments
    {
        public static string? GetProfile(string? arguments)
        {
            var tokens = Tokenize(arguments);
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].StartsWith("--profile=", StringComparison.Ordinal))
                    return Unquote(tokens[i]["--profile=".Length..]);
                if (tokens[i] == "--profile" && i + 1 < tokens.Count)
                    return Unquote(tokens[i + 1]);
            }
            return null;
        }

        public static string WithoutProfile(string? arguments)
        {
            var tokens = Tokenize(arguments);
            var kept = new List<string>();
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].StartsWith("--profile=", StringComparison.Ordinal))
                    continue;
                if (tokens[i] == "--profile")
                {
                    i++; // its value
                    continue;
                }
                kept.Add(tokens[i]);
            }
            return string.Join(" ", kept);
        }

        /// <summary>
        /// Builds Arguments from a profile name (empty for none) and the other options.
        /// </summary>
        public static string Combine(string? profile, string? otherArguments)
        {
            var rest = WithoutProfile(otherArguments);
            profile = profile?.Replace("\"", string.Empty).Trim();
            if (string.IsNullOrEmpty(profile))
                return rest;

            var option = "--profile=" + (profile.Any(char.IsWhiteSpace) ? $"\"{profile}\"" : profile);
            return rest.Length == 0 ? option : option + " " + rest;
        }

        // Splits on whitespace outside double quotes. Tokens keep their quotes.
        private static List<string> Tokenize(string? arguments)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            bool quoted = false;
            foreach (char c in arguments ?? string.Empty)
            {
                if (c == '"')
                {
                    quoted = !quoted;
                    current.Append(c);
                }
                else if (char.IsWhiteSpace(c) && !quoted)
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            if (current.Length > 0)
                tokens.Add(current.ToString());
            return tokens;
        }

        private static string Unquote(string value) => value.Replace("\"", string.Empty);
    }
}
