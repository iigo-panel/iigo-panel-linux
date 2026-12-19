namespace IIGO.Linux.Backends
{
    /// <summary>How the pages show backends</summary>
    public static class BackendStatusText
    {
        public static string Kind(BackendKind kind) => kind switch
        {
            BackendKind.Systemd => "Program",
            BackendKind.PhpFpm => "PHP-FPM pool",
            _ => "External",
        };

        /// <summary>The badge color, for states the shared badge doesn't know</summary>
        public static string? Variant(BackendStatus status) => status.State switch
        {
            "Reachable" => "success",
            "Unreachable" => "danger",
            "Unknown" => "secondary",
            _ => null,
        };

        public static string Memory(long bytes) => bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
            _ => $"{bytes / 1024.0:0} KB",
        };
    }
}
