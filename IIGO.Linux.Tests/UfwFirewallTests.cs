using IIGO.Linux.Server;
using IIGO.Linux.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Tests
{
    /// <summary>Reading ufw's rules and building new ones, against a fake ufw</summary>
    public class UfwFirewallTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly UfwFirewall firewall;
        string added = "Added user rules (see 'ufw status' for running firewall):\n(None)\n";

        static CancellationToken Ct => TestContext.Current.CancellationToken;

        public UfwFirewallTests()
        {
            var ufw = Path.Combine(folder.Path, "ufw");
            File.WriteAllText(ufw, "");
            File.WriteAllText(Path.Combine(folder.Path, "sshd_config"), "# Port 2222\nPort 22\n");
            var options = Options.Create(new ServerOptions { UfwExecutable = ufw, SshdConfigFile = Path.Combine(folder.Path, "sshd_config") });
            firewall = new UfwFirewall(commands, options, NullLogger<UfwFirewall>.Instance);
            commands.Respond = command => command.EndsWith(" show added", StringComparison.Ordinal)
                ? new CommandResult(0, added, "")
                : new CommandResult(0, "Rule added\nRule added (v6)\n", "");
        }

        public void Dispose() => folder.Dispose();

        [Fact]
        public void ShowAdded_ReadsShortAndFullRules()
        {
            const string output = "Added user rules (see 'ufw status' for running firewall):\n" +
                "ufw allow 22/tcp\n" +
                "ufw allow 'Nginx Full'\n" +
                "ufw limit in on eth0 proto tcp from 10.0.0.0/8 to any port 3306 comment 'MySQL from the office'\n" +
                "ufw deny out 25\n" +
                "ufw route allow in on eth1 out on eth2\n" +
                "ufw allow proto udp from 203.0.113.5 port 53 to any\n";

            var rules = UfwFirewall.ParseAdded(output);

            Assert.Equal(6, rules.Count);
            Assert.Equal(("allow", "in", "tcp", "22", "any"), (rules[0].Action, rules[0].Direction, rules[0].Protocol, rules[0].Ports, rules[0].From));
            Assert.Equal("allow 22/tcp", rules[0].Name);
            Assert.True(rules[0].Editable);

            Assert.Equal("Nginx Full", rules[1].App);
            Assert.False(rules[1].Editable);
            Assert.Equal("allow 'Nginx Full'", rules[1].Spec);

            var mysql = rules[2];
            Assert.Equal(("limit", "eth0", "tcp", "10.0.0.0/8", "3306"), (mysql.Action, mysql.Interface, mysql.Protocol, mysql.From, mysql.Ports));
            Assert.Equal("MySQL from the office", mysql.Name);
            Assert.True(mysql.Editable);

            Assert.Equal(("deny", "out", "25"), (rules[3].Action, rules[3].Direction, rules[3].Ports));
            Assert.True(rules[4].Route);
            Assert.False(rules[4].Editable);
            Assert.Equal("53", rules[5].FromPort);
            Assert.False(rules[5].Editable);
        }

        [Fact]
        public void ShowAdded_NoneMeansNoRules() => Assert.Empty(UfwFirewall.ParseAdded(added));

        [Fact]
        public void Status_ReadsStateAndDefaults()
        {
            const string output = "Status: active\nLogging: on (low)\nDefault: deny (incoming), allow (outgoing), disabled (routed)\nNew profiles: skip\n";

            Assert.Equal((true, "deny", "allow", "disabled"), UfwFirewall.ParseStatus(output));
            Assert.False(UfwFirewall.ParseStatus("Status: inactive\n").Active);
            Assert.Equal(("deny", "allow", "deny"),
                UfwFirewall.ParseDefaultsFile("IPV6=yes\nDEFAULT_INPUT_POLICY=\"DROP\"\nDEFAULT_OUTPUT_POLICY=\"ACCEPT\"\nDEFAULT_FORWARD_POLICY=\"DROP\"\n"));
        }

        [Fact]
        public void BuildArguments_UsesTheFullSyntax()
        {
            var model = new FirewallRuleModel { Name = "Web", Action = "allow", Direction = "in", Protocol = "tcp", Ports = "80, 443", From = "any", To = "any", Interface = "eth0" };

            Assert.Equal(["allow", "in", "on", "eth0", "proto", "tcp", "from", "any", "to", "any", "port", "80,443", "comment", "Web"], UfwFirewall.BuildArguments(model));
        }

        [Fact]
        public void BuildArguments_ReadsBackAsTheSameRule()
        {
            var model = new FirewallRuleModel { Name = "Office", Action = "limit", Protocol = "tcp", Ports = "22", From = "198.51.100.0/24" };

            var rule = UfwFirewall.ParseRule(UfwFirewall.Tokenize(UfwFirewall.Join(UfwFirewall.BuildArguments(model))))!;

            Assert.Equal(("limit", "in", "tcp", "22", "198.51.100.0/24", "Office"), (rule.Action, rule.Direction, rule.Protocol, rule.Ports, rule.From, rule.Comment));
            Assert.Equal(model.Ports, FirewallRuleModel.Of(rule).Ports);
        }

        [Theory]
        [InlineData("Ports", "0")]
        [InlineData("Ports", "70000")]
        [InlineData("Ports", "8000:7000")]
        [InlineData("Ports", "80;reboot")]
        [InlineData("Protocol", "80,443", "any")]
        [InlineData("From", "80", "tcp", "not-an-address")]
        [InlineData("From", "80", "tcp", "10.0.0.0/99")]
        [InlineData("Name", "80", "tcp", "any", "it's")]
        [InlineData("Action", "80", "tcp", "any", "", "limit", "out")]
        [InlineData("Interface", "80", "tcp", "any", "", "allow", "in", "eth0; ls")]
        public void Validate_RefusesBadValues(string field, string ports, string protocol = "tcp", string from = "any", string name = "", string action = "allow", string direction = "in", string? iface = null)
        {
            var model = new FirewallRuleModel { Name = name, Ports = ports, Protocol = protocol, From = from, Action = action, Direction = direction, Interface = iface };

            Assert.Contains(field, UfwFirewall.Validate(model).Keys);
            Assert.Throws<FirewallException>(() => UfwFirewall.BuildArguments(model));
        }

        [Fact]
        public void Validate_AcceptsIpv6()
        {
            Assert.Empty(UfwFirewall.Validate(new FirewallRuleModel { Ports = "443", From = "2001:db8::/32" }));
        }

        [Fact]
        public async Task Delete_LeavesTheCommentOut()
        {
            var rule = UfwFirewall.ParseAdded("ufw allow from 10.0.0.0/8 to any port 22 proto tcp comment 'Office SSH'\n").Single();

            await firewall.DeleteRuleAsync(rule, Ct);

            Assert.EndsWith(" delete allow from 10.0.0.0/8 to any port 22 proto tcp", commands.Commands.Last());
        }

        [Fact]
        public async Task Add_AnExistingRuleIsRefused()
        {
            commands.Respond = _ => new CommandResult(0, "Skipping adding existing rule\nSkipping adding existing rule (v6)\n", "");

            var error = await Assert.ThrowsAsync<FirewallException>(() => firewall.AddRuleAsync(new FirewallRuleModel { Ports = "22" }, Ct));

            Assert.Equal("That rule is already there.", error.Message);
        }

        [Fact]
        public async Task Update_PutsTheOldRuleBackWhenTheNewOneFails()
        {
            var rule = UfwFirewall.ParseAdded("ufw allow 8080/tcp\n").Single();
            commands.Respond = command => command.Contains(" allow in ", StringComparison.Ordinal)
                ? new CommandResult(1, "", "ERROR: Bad port")
                : new CommandResult(0, "Rule deleted\n", "");

            await Assert.ThrowsAsync<FirewallException>(() => firewall.UpdateRuleAsync(rule, new FirewallRuleModel { Ports = "8081" }, Ct));

            Assert.EndsWith(" allow 8080/tcp", commands.Commands.Last());
            Assert.Contains(commands.Commands, x => x.EndsWith(" delete allow 8080/tcp", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Update_WithNothingChanged_LeavesUfwAlone()
        {
            var rule = UfwFirewall.ParseAdded("ufw allow 22/tcp comment SSH\n").Single();
            Assert.Equal("allow 22/tcp", rule.Rule);

            await firewall.UpdateRuleAsync(rule, FirewallRuleModel.Of(rule), Ct);

            Assert.Empty(commands.Commands);
        }

        [Fact]
        public async Task TurningOn_IsRefusedWhileNoRuleLetsInSsh()
        {
            var error = await Assert.ThrowsAsync<FirewallException>(() => firewall.SetActiveAsync(true, Ct));

            Assert.Contains("SSH (port 22)", error.Message);
            Assert.DoesNotContain(commands.Commands, x => x.EndsWith("enable", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("ufw allow 22/tcp\n")]
        [InlineData("ufw allow OpenSSH\n")]
        [InlineData("ufw limit in proto tcp from any to any port 20:25\n")]
        [InlineData("ufw allow 22\n")]
        public async Task TurningOn_WorksOnceSshIsAllowed(string rule)
        {
            added = rule;

            await firewall.SetActiveAsync(true, Ct);

            Assert.EndsWith(" --force enable", commands.Commands.Last());
        }

        [Theory]
        [InlineData("ufw allow from 10.0.0.0/8 to any port 22\n")]
        [InlineData("ufw allow 22/udp\n")]
        [InlineData("ufw deny 22/tcp\n")]
        [InlineData("ufw allow out 22/tcp\n")]
        public async Task TurningOn_RulesThatDontLetEveryoneInDontCount(string rule)
        {
            added = rule;

            await Assert.ThrowsAsync<FirewallException>(() => firewall.SetActiveAsync(true, Ct));
        }

        [Fact]
        public async Task AddAccessRules_AddsWhatsMissing()
        {
            await firewall.AddAccessRulesAsync(Ct);

            Assert.EndsWith(" allow in proto tcp from any to any port 22 comment SSH", commands.Commands.Last());
        }

        [Fact]
        public void SshPorts_ReadEveryPortLine()
        {
            Assert.Equal([22, 2222], UfwFirewall.ParseSshPorts("Port 22\n#Port 23\nPort 2222\nListenAddress 0.0.0.0\n"));
        }
    }
}
