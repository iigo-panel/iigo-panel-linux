using IIGO.Linux.Services;

namespace IIGO.Linux.Tests
{
    public class ProcParsersTests
    {
        [Fact]
        public void OsRelease_PrefersPrettyName()
        {
            const string text = """
                PRETTY_NAME="Ubuntu 24.04.1 LTS"
                NAME="Ubuntu"
                VERSION_ID="24.04"
                VERSION="24.04.1 LTS (Noble Numbat)"
                """;
            Assert.Equal("Ubuntu 24.04.1 LTS", ProcParsers.ParseOsRelease(text));
        }

        [Fact]
        public void OsRelease_FallsBackToNameAndVersion()
        {
            Assert.Equal("Rocky Linux 9.4 (Blue Onyx)", ProcParsers.ParseOsRelease("NAME=\"Rocky Linux\"\nVERSION=\"9.4 (Blue Onyx)\"\n"));
            Assert.Equal("Alpine", ProcParsers.ParseOsRelease("NAME=Alpine\n"));
            Assert.Null(ProcParsers.ParseOsRelease("garbage"));
        }

        [Fact]
        public void Uptime_ReadsSecondsSinceBoot()
        {
            Assert.Equal(TimeSpan.FromSeconds(350735.47), ProcParsers.ParseUptime("350735.47 234388.90\n"));
            Assert.Null(ProcParsers.ParseUptime(""));
        }

        [Fact]
        public void LoadAverage_ReadsThreeNumbers()
        {
            var load = ProcParsers.ParseLoadAverage("0.52 0.58 0.59 1/389 12345\n");
            Assert.Equal(new LoadAverage(0.52, 0.58, 0.59), load);
            Assert.Null(ProcParsers.ParseLoadAverage("0.52 0.58"));
        }

        [Fact]
        public void MemInfo_ReadsTotalAndAvailableInBytes()
        {
            const string text = """
                MemTotal:       16303428 kB
                MemFree:         1093092 kB
                MemAvailable:   10862504 kB
                Buffers:          399260 kB
                """;
            var memory = ProcParsers.ParseMemInfo(text);
            Assert.NotNull(memory);
            Assert.Equal(16303428L * 1024, memory.Total);
            Assert.Equal(10862504L * 1024, memory.Available);
            Assert.Equal(33.37, memory.UsedPercent, 2);
        }

        [Fact]
        public void MemInfo_WithoutMemAvailableIsNull()
        {
            Assert.Null(ProcParsers.ParseMemInfo("MemTotal: 100 kB\n"));
        }
    }
}
