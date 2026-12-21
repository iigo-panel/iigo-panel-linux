using System.Globalization;
using System.Runtime.InteropServices;

namespace IIGO.Linux.Services
{
    /// <summary>A reading of the server's basic state, for the dashboard</summary>
    public sealed record SystemSnapshot(
        string HostName,
        string OperatingSystem,
        string? Kernel,
        TimeSpan? Uptime,
        LoadAverage? Load,
        int ProcessorCount,
        MemoryUsage? Memory,
        DiskUsage? RootDisk);

    public sealed record LoadAverage(double OneMinute, double FiveMinutes, double FifteenMinutes);

    /// <summary>Bytes. Available is what new programs can use without swapping (MemAvailable).</summary>
    public sealed record MemoryUsage(long Total, long Available)
    {
        public long Used => Total - Available;
        public double UsedPercent => Total == 0 ? 0 : 100.0 * Used / Total;
    }

    /// <summary>Bytes</summary>
    public sealed record DiskUsage(string Mount, long Total, long Free)
    {
        public long Used => Total - Free;
        public double UsedPercent => Total == 0 ? 0 : 100.0 * Used / Total;
    }

    /// <summary>
    /// Reads /proc and /etc/os-release. Anything that can't be read comes back as null, so the panel still starts
    /// on a development machine that isn't Linux.
    /// </summary>
    public sealed class SystemInfo(ILogger<SystemInfo> logger)
    {
        public SystemSnapshot Read()
        {
            var osRelease = ReadText("/etc/os-release");
            var kernel = ReadText("/proc/sys/kernel/osrelease");
            var uptime = ReadText("/proc/uptime");
            var load = ReadText("/proc/loadavg");
            var memory = ReadText("/proc/meminfo");

            return new(
                Environment.MachineName,
                (osRelease == null ? null : ProcParsers.ParseOsRelease(osRelease)) ?? RuntimeInformation.OSDescription,
                kernel?.Trim(),
                uptime == null ? null : ProcParsers.ParseUptime(uptime),
                load == null ? null : ProcParsers.ParseLoadAverage(load),
                Environment.ProcessorCount,
                memory == null ? null : ProcParsers.ParseMemInfo(memory),
                ReadRootDisk());
        }

        string? ReadText(string path)
        {
            if (!File.Exists(path))
                return null;
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not read {Path}", path);
                return null;
            }
        }

        DiskUsage? ReadRootDisk()
        {
            if (!OperatingSystem.IsLinux())
                return null;
            try
            {
                var drive = new DriveInfo("/");
                return new DiskUsage("/", drive.TotalSize, drive.AvailableFreeSpace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not read the size of /");
                return null;
            }
        }
    }

    /// <summary>Parsers for the /proc files, kept apart so tests can feed them sample text</summary>
    internal static partial class ProcParsers
    {
        /// <summary>PRETTY_NAME from /etc/os-release, such as "Ubuntu 24.04.1 LTS"</summary>
        public static string? ParseOsRelease(string text)
        {
            string? name = null, version = null;
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Trim().Split('=', 2);
                if (parts.Length != 2)
                    continue;
                var value = parts[1].Trim().Trim('"', '\'');
                switch (parts[0])
                {
                    case "PRETTY_NAME" when value.Length > 0:
                        return value;
                    case "NAME":
                        name = value;
                        break;
                    case "VERSION":
                        version = value;
                        break;
                }
            }
            return name == null ? null : version == null ? name : $"{name} {version}";
        }

        /// <summary>The first number in /proc/uptime: seconds since boot</summary>
        public static TimeSpan? ParseUptime(string text)
        {
            var first = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : null;
        }

        /// <summary>The first three numbers in /proc/loadavg</summary>
        public static LoadAverage? ParseLoadAverage(string text)
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                return null;
            var values = new double[3];
            for (var i = 0; i < 3; i++)
            {
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                    return null;
            }
            return new LoadAverage(values[0], values[1], values[2]);
        }

        /// <summary>MemTotal and MemAvailable from /proc/meminfo, which gives them in kB</summary>
        public static MemoryUsage? ParseMemInfo(string text)
        {
            long? total = null, available = null;
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split(':', 2);
                if (parts.Length != 2)
                    continue;
                var number = parts[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                    continue;
                if (parts[0] == "MemTotal")
                    total = kb * 1024;
                else if (parts[0] == "MemAvailable")
                    available = kb * 1024;
            }
            return total is { } t && available is { } a ? new MemoryUsage(t, a) : null;
        }
    }
}
