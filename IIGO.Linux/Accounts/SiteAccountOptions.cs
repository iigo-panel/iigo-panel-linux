namespace IIGO.Linux.Accounts
{
    /// <summary>The "SiteAccounts" section of the settings. Nothing needs setting on a normal install.</summary>
    public sealed class SiteAccountOptions
    {
        public const string Section = "SiteAccounts";

        /// <summary>Each account's folder goes here: /home/&lt;account&gt;, with the site's files in its www folder</summary>
        public string HomeDirectory { get; set; } = "/home";

        /// <summary>The program that adds accounts, by name (found on the path) or full path</summary>
        public string UserAddExecutable { get; set; } = "useradd";
    }
}
