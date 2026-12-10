namespace RuneFleet.Models
{
    // This class represents an account with various properties related to RuneScape accounts.
    internal class Account
    {
        public string? AccessToken { get; set; }
        public string? RefreshToken { get; set; }
        public string? SessionId { get; set; }
        public string? DisplayName { get; set; }
        public string? CharacterId { get; set; }
        public string[]? Group { get; set; }
        public string? Client { get; set; }
        public string? Arguments { get; set; }
        public int? Pid { get; set; }
        // Values of columns RuneFleet doesn't use, kept so saving doesn't drop them.
        public string[]? Extra { get; set; }

        // Name shown in the list: display name, else character ID.
        public string Name =>
            !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName :
            !string.IsNullOrWhiteSpace(CharacterId) ? CharacterId : "(no name)";

        public Account Clone() => (Account)MemberwiseClone();

        // Copies the fields the edit dialog changes.
        public void CopyEditableFrom(Account other)
        {
            DisplayName = other.DisplayName;
            Group = other.Group;
            Client = other.Client;
            Arguments = other.Arguments;
        }
    }
}
