using System.Globalization;
using System.Net.NetworkInformation;
using IIGO.Linux.Services;

namespace IIGO.Linux.Server
{
    /// <summary>CPU time since boot, in clock ticks, from the first line of /proc/stat</summary>
    public sealed record CpuTimes(long Busy, long Total)
    {
        /// <summary>The share of time spent busy between two readings, 0 to 100</summary>
        public static double? Percent(CpuTimes? before, CpuTimes? after)
        {
            if (before == null || after == null || after.Total <= before.Total)
                return null;
            return Math.Clamp(100.0 * (after.Busy - before.Busy) / (after.Total - before.Total), 0, 100);
        }
    }

    /// <summary>Memory in bytes, from /proc/meminfo</summary>
    public sealed record MemoryDetails(long Total, long Available, long Free, long Buffers, long Cached, long SwapTotal, long SwapFree)
    {
        public long Used => Total - Available;
        public double UsedPercent => Total == 0 ? 0 : 100.0 * Used / Total;
        public long SwapUsed => SwapTotal - SwapFree;
        public double SwapUsedPercent => SwapTotal == 0 ? 0 : 100.0 * SwapUsed / SwapTotal;
    }

    /// <summary>Bytes a network interface has received and sent since boot</summary>
    public sealed record NetworkCounters(string Name, long Received, long Sent);

    /// <summary>A mounted file system that holds data, with its size in bytes</summary>
    public sealed record MountUsage(string Device, string Mount, string Type, long Total, long Free)
    {
        public long Used => Total - Free;
        public double UsedPercent => Total == 0 ? 0 : 100.0 * Used / Total;
    }

    /// <summary>One line of /proc/mounts</summary>
    public sealed record MountEntry(string Device, string Mount, string Type);

    /// <summary>What /proc/&lt;pid&gt;/stat says about a process</summary>
    public sealed record ProcessStat(int Pid, string Name, char State, long CpuTicks, long ResidentPages, long StartTicks);

    /// <summary>A process as the Processes page shows it. Cpu is a percentage of one core over the sample.</summary>
    public sealed record ProcessInfo(int Pid, string Name, string User, char State, long MemoryBytes, double? Cpu, string CommandLine);

    /// <summary>
    /// Reads the server's live state from /proc. Each read is fresh; percentages and rates come from two reads, so the
    /// pages keep the previous one.
    /// </summary>
    public sealed class ProcStats(ILogger<ProcStats> logger)
    {
        // File systems that hold data. Others (proc, tmpfs, overlay layers, snaps) would only clutter the list.
        static readonly HashSet<string> DataFileSystems =
            ["ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "vfat", "exfat", "ntfs", "ntfs3", "f2fs", "jfs", "reiserfs", "nfs", "nfs4", "cifs", "9p", "virtiofs"];

        /// <summary>Clock ticks per second. Linux has used 100 on every common platform for decades.</summary>
        public const int TicksPerSecond = 100;

        public string ProcFolder { get; init; } = "/proc";

        public CpuTimes? ReadCpu() => Read("stat") is { } text ? ProcParsers.ParseCpuTimes(text) : null;

        public MemoryDetails? ReadMemory() => Read("meminfo") is { } text ? ProcParsers.ParseMemoryDetails(text) : null;

        public TimeSpan? ReadUptime() => Read("uptime") is { } text ? ProcParsers.ParseUptime(text) : null;

        public LoadAverage? ReadLoad() => Read("loadavg") is { } text ? ProcParsers.ParseLoadAverage(text) : null;

        public IReadOnlyList<NetworkCounters> ReadNetwork() => Read("net/dev") is { } text ? ProcParsers.ParseNetDev(text) : [];

        /// <summary>Each interface's addresses, by name. Empty where .NET can't list them.</summary>
        public Dictionary<string, List<string>> ReadAddresses()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces().ToDictionary(
                    x => x.Name,
                    x => x.GetIPProperties().UnicastAddresses.Select(a => a.Address.ToString()).ToList());
            }
            catch (NetworkInformationException ex)
            {
                logger.LogWarning(ex, "Could not list the network interfaces' addresses");
                return [];
            }
        }

        /// <summary>The mounted file systems that hold data, each mount point once</summary>
        public IReadOnlyList<MountUsage> ReadMounts()
        {
            if (Read("mounts") is not { } text)
                return [];
            var result = new List<MountUsage>();
            foreach (var mount in DistinctDevices(ProcParsers.ParseMounts(text).Where(x => DataFileSystems.Contains(x.Type))))
            {
                try
                {
                    var drive = new DriveInfo(mount.Mount);
                    if (drive.TotalSize > 0)
                        result.Add(new MountUsage(mount.Device, mount.Mount, mount.Type, drive.TotalSize, drive.AvailableFreeSpace));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    logger.LogDebug(ex, "Could not read the size of {Mount}", mount.Mount);
                }
            }
            return [.. result.OrderBy(x => x.Mount, StringComparer.Ordinal)];
        }

        /// <summary>
        /// Each device once, at its shortest mount path: bind mounts and the like show the same disk again under
        /// other folders
        /// </summary>
        internal static IEnumerable<MountEntry> DistinctDevices(IEnumerable<MountEntry> mounts) =>
            mounts.DistinctBy(x => x.Mount)
                .GroupBy(x => x.Device)
                .Select(x => x.OrderBy(m => m.Mount.Length).ThenBy(m => m.Mount, StringComparer.Ordinal).First());

        public int CountProcesses()
        {
            try
            {
                return Directory.EnumerateDirectories(ProcFolder).Count(x => int.TryParse(Path.GetFileName(x), out _));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }

        /// <summary>Every process's counters, by PID. Processes that end while being read are left out.</summary>
        public Dictionary<int, ProcessStat> ReadProcessStats()
        {
            var result = new Dictionary<int, ProcessStat>();
            foreach (var pid in ProcessIds())
            {
                if (Read($"{pid}/stat", quiet: true) is { } text && ProcParsers.ParseProcessStat(text) is { } stat)
                    result[pid] = stat;
            }
            return result;
        }

        /// <summary>
        /// The processes, with CPU worked out between <paramref name="before"/> and now. Pass the time the earlier
        /// sample took, so the percentage is per core over that time.
        /// </summary>
        public List<ProcessInfo> ListProcesses(Dictionary<int, ProcessStat>? before, TimeSpan elapsed)
        {
            var users = ReadUserNames();
            var now = ReadProcessStats();
            var pageSize = Environment.SystemPageSize;
            var result = new List<ProcessInfo>(now.Count);
            foreach (var (pid, stat) in now)
            {
                double? cpu = null;
                // The same PID with the same start time is the same process
                if (before != null && before.TryGetValue(pid, out var earlier) && earlier.StartTicks == stat.StartTicks && elapsed > TimeSpan.Zero)
                    cpu = Math.Max(0, (stat.CpuTicks - earlier.CpuTicks) / (double)TicksPerSecond / elapsed.TotalSeconds * 100);

                var uid = Read($"{pid}/status", quiet: true) is { } status ? ProcParsers.ParseUid(status) : null;
                var user = uid == null ? "" : users.GetValueOrDefault(uid.Value, uid.Value.ToString(CultureInfo.InvariantCulture));
                var commandLine = Read($"{pid}/cmdline", quiet: true) is { } cmdline ? ProcParsers.ParseCommandLine(cmdline) : "";
                // Kernel threads have no command line; ps shows their name in brackets
                result.Add(new ProcessInfo(pid, stat.Name, user, stat.State, stat.ResidentPages * pageSize, cpu,
                    commandLine.Length > 0 ? commandLine : $"[{stat.Name}]"));
            }
            return result;
        }

        /// <summary>Account names by user ID, from /etc/passwd</summary>
        public Dictionary<int, string> ReadUserNames()
        {
            try
            {
                return File.Exists(PasswdFile) ? ProcParsers.ParsePasswd(File.ReadAllText(PasswdFile)) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        public string PasswdFile { get; init; } = "/etc/passwd";

        IEnumerable<int> ProcessIds()
        {
            IEnumerable<string> folders;
            try
            {
                folders = Directory.EnumerateDirectories(ProcFolder).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var folder in folders)
            {
                if (int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                    yield return pid;
            }
        }

        string? Read(string relativePath, bool quiet = false)
        {
            var path = Path.Combine(ProcFolder, relativePath);
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A process can end between listing and reading; that's normal
                if (!quiet)
                    logger.LogWarning(ex, "Could not read {Path}", path);
                return null;
            }
        }
    }
}

namespace IIGO.Linux.Services
{
    using IIGO.Linux.Server;

    internal static partial class ProcParsers
    {
        /// <summary>The "cpu" line of /proc/stat: user nice system idle iowait irq softirq steal ...</summary>
        public static CpuTimes? ParseCpuTimes(string text)
        {
            var line = text.Split('\n').FirstOrDefault(x => x.StartsWith("cpu ", StringComparison.Ordinal));
            if (line == null)
                return null;
            var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .Select(x => long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0).ToArray();
            if (values.Length < 4)
                return null;
            // guest and guest_nice (9th and 10th) are already counted in user and nice
            var total = values.Take(8).Sum();
            var idle = values[3] + (values.Length > 4 ? values[4] : 0);
            return new CpuTimes(total - idle, total);
        }

        public static MemoryDetails? ParseMemoryDetails(string text)
        {
            var values = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split(':', 2);
                if (parts.Length != 2)
                    continue;
                var number = parts[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                    values[parts[0].Trim()] = kb * 1024;
            }
            if (!values.TryGetValue("MemTotal", out var total))
                return null;
            var free = values.GetValueOrDefault("MemFree");
            var buffers = values.GetValueOrDefault("Buffers");
            var cached = values.GetValueOrDefault("Cached") + values.GetValueOrDefault("SReclaimable");
            // Kernels before 3.14 have no MemAvailable
            var available = values.TryGetValue("MemAvailable", out var a) ? a : free + buffers + cached;
            return new MemoryDetails(total, available, free, buffers, cached, values.GetValueOrDefault("SwapTotal"), values.GetValueOrDefault("SwapFree"));
        }

        /// <summary>/proc/net/dev: two header lines, then "name: rx_bytes rx_packets ... tx_bytes ..."</summary>
        public static List<NetworkCounters> ParseNetDev(string text)
        {
            var result = new List<NetworkCounters>();
            foreach (var line in text.Split('\n').Skip(2))
            {
                var parts = line.Split(':', 2);
                if (parts.Length != 2)
                    continue;
                var values = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (values.Length < 9)
                    continue;
                if (long.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var received)
                    && long.TryParse(values[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sent))
                    result.Add(new NetworkCounters(parts[0].Trim(), received, sent));
            }
            return result;
        }

        /// <summary>/proc/mounts: device, mount point, type, options. Spaces in paths are written as \040.</summary>
        public static List<MountEntry> ParseMounts(string text)
        {
            var result = new List<MountEntry>();
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3)
                    result.Add(new MountEntry(Unescape(parts[0]), Unescape(parts[1]), parts[2]));
            }
            return result;
        }

        static string Unescape(string value) =>
            value.Contains('\\') ? System.Text.RegularExpressions.Regex.Replace(value, @"\\([0-7]{3})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString()) : value;

        /// <summary>
        /// /proc/&lt;pid&gt;/stat. The name sits in brackets and can hold spaces and brackets itself, so the fields
        /// are counted from the last ")".
        /// </summary>
        public static ProcessStat? ParseProcessStat(string text)
        {
            var open = text.IndexOf('(');
            var close = text.LastIndexOf(')');
            if (open < 0 || close < open || !int.TryParse(text.AsSpan(0, open).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                return null;
            var name = text[(open + 1)..close];
            // After ")": state(3) ppid ... utime(14) stime(15) ... starttime(22) vsize(23) rss(24); the state is index 0 here
            var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 22)
                return null;
            static long Number(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            return new ProcessStat(pid, name, fields[0].Length > 0 ? fields[0][0] : '?',
                Number(fields[11]) + Number(fields[12]), Number(fields[21]), Number(fields[19]));
        }

        /// <summary>The real user ID: the first number on the Uid: line of /proc/&lt;pid&gt;/status</summary>
        public static int? ParseUid(string text)
        {
            var line = text.Split('\n').FirstOrDefault(x => x.StartsWith("Uid:", StringComparison.Ordinal));
            var first = line?[4..].Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? uid : null;
        }

        /// <summary>/proc/&lt;pid&gt;/cmdline: the arguments, each ending in a NUL</summary>
        public static string ParseCommandLine(string text) =>
            string.Join(' ', text.Split('\0', StringSplitOptions.RemoveEmptyEntries)).Trim();

        /// <summary>name:password:uid:... lines</summary>
        public static Dictionary<int, string> ParsePasswd(string text)
        {
            var result = new Dictionary<int, string>();
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split(':');
                if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                    result.TryAdd(uid, parts[0]);
            }
            return result;
        }
    }
}
