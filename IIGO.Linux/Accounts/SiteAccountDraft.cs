namespace IIGO.Linux.Accounts
{
    /// <summary>The "own system user" choice on the Add Website and Add Backend forms</summary>
    public sealed class SiteAccountDraft
    {
        string? typed;

        /// <summary>On unless the server or the signed-in user's permissions rule it out</summary>
        public bool Create { get; set; } = true;

        /// <summary>The site's or backend's name, which the account's name follows until someone types one</summary>
        public string? Source { get; set; }

        public string Name
        {
            get => typed ?? SiteAccountService.Suggest(Source);
            set => typed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        /// <summary>The version a PHP site's new pool runs</summary>
        public string? PhpVersion { get; set; }
    }
}
