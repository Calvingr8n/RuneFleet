using RuneFleet.Models;
using CsvHelper;
using CsvHelper.Configuration;
using System.Globalization;
using System.Text;

namespace RuneFleet.Services
{
    /// <summary>
    /// accounts.csv changed on disk after RuneFleet read it (another RuneFleet, or a spreadsheet program).
    /// </summary>
    internal sealed class AccountsFileChangedException : IOException
    {
        public AccountsFileChangedException(string path)
            : base($"{path} was changed by another program after RuneFleet loaded it.") { }
    }

    /// <summary>
    /// Loads, edits and saves accounts.csv.
    /// </summary>
    internal class AccountManager
    {
        public const string CapturedGroup = "Captured";

        private static readonly string[] Header =
        {
            "JX_ACCESS_TOKEN", "JX_REFRESH_TOKEN", "JX_SESSION_ID", "JX_DISPLAY_NAME",
            "JX_CHARACTER_ID", "Group", "Client", "Arguments"
        };

        // The same list for the whole run. ClientProcessService keeps a reference to it,
        // so loading must refill it instead of replacing it (replacing it loses running PIDs).
        public List<Account> Accounts { get; } = new();

        public string FilePath { get; private set; } = Path.GetFullPath("accounts.csv");

        // Set when Import changed accounts that aren't saved yet.
        public bool HasUnsavedChanges { get; private set; }

        // Kept from the file so a save writes it back the same way.
        private string delimiter = ",";
        private List<string> extraColumns = new();
        // Last write time and size of the file as RuneFleet last read or wrote it.
        private (DateTime, long)? fileStamp;
        private bool backedUp;
        // False while the file couldn't be read, so saving can't replace it with an empty list.
        private bool readable = true;

        /// <summary>
        /// Loads accounts from path. Returns false when the file didn't exist and an empty one was created.
        /// Throws InvalidDataException when the file has none of the account columns.
        /// </summary>
        public bool Load(string path)
        {
            FilePath = Path.GetFullPath(path);
            Accounts.Clear();
            extraColumns = new List<string>();
            delimiter = ",";
            HasUnsavedChanges = false;
            fileStamp = null;
            if (!File.Exists(FilePath))
            {
                Save(overwriteExternalChanges: true);
                return false;
            }

            readable = false;
            var config = new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                // Excel saves with ';' in locales that use ',' as the decimal separator.
                DetectDelimiter = true,
                DetectDelimiterValues = new[] { ",", ";", "\t" },
                MissingFieldFound = null,
                HeaderValidated = null,
                BadDataFound = null
            };
            using var csv = new CsvReader(new StringReader(ReadText(FilePath)), config);
            if (csv.Read())
            {
                csv.ReadHeader();
                delimiter = csv.Parser.Delimiter;
                var header = csv.HeaderRecord ?? Array.Empty<string>();
                var columns = header
                    .Select(h => Array.FindIndex(Header, k => k.Equals(h.Trim().TrimStart('\uFEFF'), StringComparison.OrdinalIgnoreCase)))
                    .ToArray();
                if (!columns.Contains(3) && !columns.Contains(4))
                {
                    throw new InvalidDataException(
                        $"{FilePath} has no JX_DISPLAY_NAME or JX_CHARACTER_ID column. First line: {string.Join(delimiter, header)}");
                }
                var extraIndexes = Enumerable.Range(0, header.Length).Where(i => columns[i] < 0).ToArray();
                extraColumns = extraIndexes.Select(i => header[i]).ToList();

                while (csv.Read())
                {
                    string Field(int i) => i < csv.Parser.Count ? csv.GetField(i) ?? string.Empty : string.Empty;
                    var acc = new Account
                    {
                        Group = Array.Empty<string>(),
                        Extra = extraIndexes.Length > 0 ? extraIndexes.Select(Field).ToArray() : null
                    };
                    for (int i = 0; i < header.Length; i++)
                    {
                        if (columns[i] >= 0)
                            SetField(acc, columns[i], Field(i));
                    }
                    // Spreadsheet programs sometimes leave rows of empty cells behind.
                    if (!IsEmpty(acc))
                        Accounts.Add(acc);
                }
            }
            fileStamp = Stamp();
            readable = true;
            return true;
        }

        /// <summary>
        /// Rewrites accounts.csv. The first save of a run copies the old file to accounts.csv.bak.
        /// Throws AccountsFileChangedException if the file changed on disk since it was read,
        /// unless overwriteExternalChanges is set.
        /// </summary>
        public void Save(bool overwriteExternalChanges = false)
        {
            if (!readable)
                throw new InvalidOperationException($"{FilePath} couldn't be read, so RuneFleet won't overwrite it.");
            if (!overwriteExternalChanges && fileStamp != null && File.Exists(FilePath) && Stamp() != fileStamp)
                throw new AccountsFileChangedException(FilePath);

            if (!backedUp && File.Exists(FilePath))
            {
                File.Copy(FilePath, FilePath + ".bak", true);
                backedUp = true;
            }

            var temp = FilePath + ".tmp";
            try
            {
                var config = new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = delimiter };
                using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true)))
                using (var csv = new CsvWriter(writer, config))
                {
                    foreach (var name in Header.Concat(extraColumns))
                        csv.WriteField(name);
                    csv.NextRecord();

                    foreach (var acc in Accounts)
                    {
                        for (int i = 0; i < Header.Length; i++)
                            csv.WriteField(GetField(acc, i));
                        for (int i = 0; i < extraColumns.Count; i++)
                            csv.WriteField(acc.Extra != null && i < acc.Extra.Length ? acc.Extra[i] : string.Empty);
                        csv.NextRecord();
                    }
                }
                File.Move(temp, FilePath, true);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            fileStamp = Stamp();
            HasUnsavedChanges = false;
        }

        /// <summary>
        /// Adds characters found by Import to the "Captured" group. Rows whose character ID is already
        /// in the list get the new session instead of a second row: after a password change the stored
        /// session stops working, and re-importing used to add duplicates (issue #54).
        /// </summary>
        public (List<Account> Added, List<Account> Updated) MergeCaptured(IEnumerable<Account> captured)
        {
            var added = new List<Account>();
            var updated = new List<Account>();
            foreach (var c in captured)
            {
                if (string.IsNullOrWhiteSpace(c.CharacterId))
                    continue;

                // The same character can have several rows, e.g. one per RuneLite profile.
                var existing = Accounts.Where(a => a.CharacterId == c.CharacterId).ToList();
                if (existing.Count == 0)
                {
                    c.Group = new[] { CapturedGroup };
                    Accounts.Add(c);
                    added.Add(c);
                    continue;
                }

                foreach (var row in existing)
                {
                    bool changed = false;
                    if (!string.IsNullOrWhiteSpace(c.SessionId) && row.SessionId != c.SessionId)
                    {
                        row.SessionId = c.SessionId;
                        changed = true;
                    }
                    if (string.IsNullOrWhiteSpace(row.DisplayName) && !string.IsNullOrWhiteSpace(c.DisplayName))
                    {
                        row.DisplayName = c.DisplayName;
                        changed = true;
                    }
                    if (changed && !updated.Contains(row))
                        updated.Add(row);
                }
            }
            if (added.Count + updated.Count > 0)
                HasUnsavedChanges = true;
            return (added, updated);
        }

        public IEnumerable<string> GetGroups()
        {
            return Accounts
                .Where(a => a.Group != null)
                .SelectMany(a => a.Group!)
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Distinct();
        }

        public IEnumerable<Account> GetAccounts(string? group)
        {
            group ??= "All";
            return group == "All"
                ? Accounts
                : Accounts.Where(a => a.Group != null && a.Group.Contains(group));
        }

        public Account? GetAccountByCharacterId(string characterId)
        {
            return Accounts.FirstOrDefault(a => a.CharacterId == characterId);
        }

        // UTF-8 when the bytes are valid UTF-8 (with or without BOM), otherwise the Windows ANSI code page,
        // which is what Excel uses for "CSV (Comma delimited)".
        private static string ReadText(string path)
        {
            var bytes = File.ReadAllBytes(path);
            try
            {
                var text = new UTF8Encoding(false, true).GetString(bytes);
                return text.TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(bytes);
            }
        }

        private (DateTime, long) Stamp()
        {
            var info = new FileInfo(FilePath);
            return (info.LastWriteTimeUtc, info.Length);
        }

        private static void SetField(Account a, int column, string value)
        {
            switch (column)
            {
                case 0: a.AccessToken = value; break;
                case 1: a.RefreshToken = value; break;
                case 2: a.SessionId = value; break;
                case 3: a.DisplayName = value; break;
                case 4: a.CharacterId = value; break;
                case 5: a.Group = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                case 6: a.Client = value; break;
                case 7: a.Arguments = value; break;
            }
        }

        private static string GetField(Account a, int column)
        {
            return column switch
            {
                0 => a.AccessToken,
                1 => a.RefreshToken,
                2 => a.SessionId,
                3 => a.DisplayName,
                4 => a.CharacterId,
                5 => a.Group == null ? null : string.Join(";", a.Group),
                6 => a.Client,
                7 => a.Arguments,
                _ => null
            } ?? string.Empty;
        }

        private static bool IsEmpty(Account a) =>
            Enumerable.Range(0, Header.Length).All(i => string.IsNullOrWhiteSpace(GetField(a, i))) &&
            (a.Extra == null || a.Extra.All(string.IsNullOrWhiteSpace));
    }
}
