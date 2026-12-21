namespace IIGO.Linux.Server
{
    /// <summary>
    /// The "Server" section of the settings: where the system tools are. The defaults suit Debian and Ubuntu; nothing
    /// needs setting on a normal install.
    /// </summary>
    public sealed class ServerOptions
    {
        public const string Section = "Server";

        public string UfwExecutable { get; set; } = "/usr/sbin/ufw";

        /// <summary>ufw's settings, which hold the default policies while the firewall is off</summary>
        public string UfwDefaultsFile { get; set; } = "/etc/default/ufw";

        public string SshdConfigFile { get; set; } = "/etc/ssh/sshd_config";

        public string AptGetExecutable { get; set; } = "/usr/bin/apt-get";

        public string AptExecutable { get; set; } = "/usr/bin/apt";

        /// <summary>APT's downloaded package lists. Their age says when the server last checked for updates.</summary>
        public string AptListsDirectory { get; set; } = "/var/lib/apt/lists";

        /// <summary>Where an install's output goes while it runs. Set to the database's folder at startup.</summary>
        public string? UpgradeLogFile { get; set; }

        /// <summary>Written by Debian packages that need the server restarted</summary>
        public string RebootRequiredFile { get; set; } = "/var/run/reboot-required";

        /// <summary>Where APT's periodic settings live, such as 20auto-upgrades</summary>
        public string AptConfigDirectory { get; set; } = "/etc/apt/apt.conf.d";

        public string UnattendedUpgradesLog { get; set; } = "/var/log/unattended-upgrades/unattended-upgrades.log";

        public string UnattendedUpgradesExecutable { get; set; } = "/usr/bin/unattended-upgrade";

        /// <summary>The cron files listed read-only on the Scheduled Tasks page</summary>
        public string CrontabFile { get; set; } = "/etc/crontab";

        public string CronDirectory { get; set; } = "/etc/cron.d";

        public string UserCrontabDirectory { get; set; } = "/var/spool/cron/crontabs";
    }
}
