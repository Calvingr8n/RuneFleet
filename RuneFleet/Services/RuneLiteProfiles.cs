using System.Text.Json;

namespace RuneFleet.Services
{
    /// <summary>
    /// Profile names from RuneLite's profile manager (%USERPROFILE%\.runelite\profiles2\profiles.json).
    /// </summary>
    internal static class RuneLiteProfiles
    {
        public static List<string> Load()
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".runelite", "profiles2", "profiles.json");
            return Parse(path);
        }

        public static List<string> Parse(string path)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.GetProperty("profiles").EnumerateArray()
                    .Select(p => p.TryGetProperty("name", out var name) ? name.GetString() : null)
                    // Names starting with $ are RuneLite's internal profiles.
                    .Where(n => !string.IsNullOrWhiteSpace(n) && !n.StartsWith('$'))
                    .Select(n => n!)
                    .Distinct()
                    .ToList();
            }
            catch (Exception)
            {
                // No RuneLite install or an unreadable file: the profile box stays free text.
                return new List<string>();
            }
        }
    }
}
