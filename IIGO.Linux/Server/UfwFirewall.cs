using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using IIGO.Linux.Services;
using IIGO.Linux.WebServers;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Server
{
    /// <summary>
    /// A ufw rule, read from "ufw show added". <see cref="Arguments"/> are ufw's own words for it, which is also how it
    /// is deleted: one rule there covers both its IPv4 and IPv6 versions.
    /// </summary>
    public sealed record FirewallRule(
        IReadOnlyList<string> Arguments,
        string Action,
        string Direction,
        string Protocol,
        string From,
        string FromPort,
        string To,
        string Ports,
        string? Interface,
        string? App,
        bool Route,
        bool Log,
        string Comment)
    {
        /// <summary>What ufw prints for it, without "ufw"</summary>
        public string Spec => UfwFirewall.Join(Arguments);

        /// <summary>The rule without its comment</summary>
        public string Rule => UfwFirewall.Join(UfwFirewall.DeleteArguments(this));

        /// <summary>The comment, or the rule itself when it has none</summary>
        public string Name => Comment.Length > 0 ? Comment : Spec;

        /// <summary>The form can show and change it. Route, app and source-port rules can only be deleted.</summary>
        public bool Editable => !Route && App == null && FromPort.Length == 0;

        public string SearchText => $"{Name} {Spec} {Action} {Direction}".ToLowerInvariant();

        /// <summary>Lets in TCP traffic to <paramref name="port"/> from anywhere</summary>
        public bool AllowsIncomingTcp(int port, string? appName = null)
        {
            if (Action is not ("allow" or "limit") || Direction != "in" || Route || From != "any" || Interface != null)
                return false;
            if (App != null)
                return appName != null && App.Equals(appName, StringComparison.OrdinalIgnoreCase);
            if (Protocol is not ("any" or "tcp"))
                return false;
            return Ports.Length == 0 || UfwFirewall.PortsContain(Ports, port);
        }
    }

    /// <summary>What the form sends: a rule in plain terms, turned into ufw's words by the service</summary>
    public sealed class FirewallRuleModel
    {
        /// <summary>Saved as the rule's comment. Shown as its name.</summary>
        public string Name { get; set; } = "";

        /// <summary>allow, deny, reject or limit (allow, but block addresses that connect 6 times in 30 seconds)</summary>
        public string Action { get; set; } = "allow";

        /// <summary>in or out</summary>
        public string Direction { get; set; } = "in";

        /// <summary>any, tcp or udp</summary>
        public string Protocol { get; set; } = "tcp";

        /// <summary>Blank for every port. One port, a list (80,443) or a range (6000:6007).</summary>
        public string Ports { get; set; } = "";

        /// <summary>"any", or an address or network such as 203.0.113.5 or 10.0.0.0/8</summary>
        public string From { get; set; } = "any";

        /// <summary>"any", or one of this server's addresses</summary>
        public string To { get; set; } = "any";

        /// <summary>Blank for every network interface</summary>
        public string? Interface { get; set; }

        public static FirewallRuleModel Of(FirewallRule rule) => new()
        {
            Name = rule.Comment,
            Action = rule.Action,
            Direction = rule.Direction,
            Protocol = rule.Protocol,
            Ports = rule.Ports,
            From = rule.From,
            To = rule.To,
            Interface = rule.Interface,
        };
    }

    /// <summary>The firewall's state: whether it's on, and what happens to traffic no rule matches</summary>
    public sealed record FirewallStatus(bool Installed, bool Active, string DefaultIncoming, string DefaultOutgoing, string DefaultRouted, string? OtherFirewall);

    /// <summary>
    /// The firewall through ufw, Ubuntu's front end for iptables and nftables. Values are checked before they reach
    /// ufw, and go to it as separate arguments.
    /// </summary>
    public sealed partial class UfwFirewall(ICommandRunner commands, IOptions<ServerOptions> options, ILogger<UfwFirewall> logger, IServer? server = null)
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

        public static readonly IReadOnlyList<string> Actions = ["allow", "deny", "reject", "limit"];

        ServerOptions Options => options.Value;

        public bool Installed => File.Exists(Options.UfwExecutable);

        public async Task<FirewallStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            if (!Installed)
                return new FirewallStatus(false, false, "", "", "", File.Exists("/usr/bin/firewall-cmd") ? "firewalld" : null);

            var result = await Ufw(["status", "verbose"], cancellationToken);
            if (!result.Succeeded)
                throw new FirewallException("ufw didn't say whether the firewall is on.", FileWebServer.CommandOutput(result));
            var (active, incoming, outgoing, routed) = ParseStatus(result.Output);
            // While it's off, ufw doesn't print the defaults; its settings file has them
            if (!active && File.Exists(Options.UfwDefaultsFile))
                (incoming, outgoing, routed) = ParseDefaultsFile(await File.ReadAllTextAsync(Options.UfwDefaultsFile, cancellationToken));
            return new FirewallStatus(true, active, incoming, outgoing, routed, null);
        }

        public async Task<List<FirewallRule>> GetRulesAsync(CancellationToken cancellationToken = default)
        {
            if (!Installed)
                return [];
            var result = await Ufw(["show", "added"], cancellationToken);
            if (!result.Succeeded)
                throw new FirewallException("ufw didn't list its rules.", FileWebServer.CommandOutput(result));
            return ParseAdded(result.Output);
        }

        public async Task AddRuleAsync(FirewallRuleModel model, CancellationToken cancellationToken = default)
        {
            var arguments = BuildArguments(model);
            var result = await Ufw(arguments, cancellationToken);
            if (!result.Succeeded || result.Output.Contains("Skipping adding existing rule", StringComparison.Ordinal))
                throw new FirewallException(result.Succeeded ? "That rule is already there." : "ufw refused the rule.", FileWebServer.CommandOutput(result));
            logger.LogInformation("Added firewall rule: ufw {Rule}", Join(arguments));
        }

        /// <summary>Replaces the rule. ufw can't change a rule, so the old one is deleted and the new one added; if the new one fails, the old one is put back.</summary>
        public async Task UpdateRuleAsync(FirewallRule rule, FirewallRuleModel model, CancellationToken cancellationToken = default)
        {
            var arguments = BuildArguments(model);
            // ufw stores rules in its short form (allow 22/tcp), so compare what they mean, not their words
            if (arguments.SequenceEqual(rule.Arguments) || (rule.Editable && arguments.SequenceEqual(BuildArguments(FirewallRuleModel.Of(rule)))))
                return;
            await DeleteRuleAsync(rule, cancellationToken);
            try
            {
                await AddRuleAsync(model, cancellationToken);
            }
            catch (FirewallException)
            {
                var restore = await Ufw(rule.Arguments, CancellationToken.None);
                if (!restore.Succeeded)
                    logger.LogError("Could not put back firewall rule ufw {Rule}: {Output}", rule.Spec, FileWebServer.CommandOutput(restore));
                throw;
            }
        }

        public async Task DeleteRuleAsync(FirewallRule rule, CancellationToken cancellationToken = default)
        {
            var result = await Ufw(["delete", .. DeleteArguments(rule)], cancellationToken);
            if (!result.Succeeded || result.Output.Contains("Could not delete non-existent rule", StringComparison.Ordinal))
                throw new FirewallException(result.Succeeded ? "ufw no longer has that rule." : "ufw didn't delete the rule.", FileWebServer.CommandOutput(result));
            logger.LogInformation("Deleted firewall rule: ufw {Rule}", rule.Spec);
        }

        /// <summary>
        /// Turns the firewall on or off. Turning it on is refused while no rule lets in SSH and the panel's own port,
        /// since the default denies incoming traffic and would cut off the people managing the server.
        /// </summary>
        public async Task SetActiveAsync(bool active, CancellationToken cancellationToken = default)
        {
            if (active)
            {
                var missing = await MissingAccessRulesAsync(cancellationToken);
                if (missing.Count > 0)
                    throw new FirewallException($"Add rules for {string.Join(" and ", missing.Select(x => x.Name))} first, or the firewall would block them.");
            }
            // --force skips ufw's "may disrupt existing ssh connections" question, which the check above stands in for
            var result = await Ufw(active ? ["--force", "enable"] : ["disable"], cancellationToken);
            if (!result.Succeeded)
                throw new FirewallException($"ufw didn't turn the firewall {(active ? "on" : "off")}.", FileWebServer.CommandOutput(result));
        }

        /// <summary>The ports people reach the server on: SSH, and the panel itself</summary>
        public IReadOnlyList<(string Name, int Port, string? App)> AccessPorts()
        {
            var ports = new List<(string, int, string?)>();
            foreach (var port in SshPorts())
                ports.Add(($"SSH (port {port})", port, port == 22 ? "OpenSSH" : null));
            foreach (var port in PanelPorts())
                ports.Add(($"this panel (port {port})", port, null));
            return ports;
        }

        /// <summary>The access ports no rule lets in</summary>
        public async Task<List<(string Name, int Port, string? App)>> MissingAccessRulesAsync(CancellationToken cancellationToken = default)
        {
            var rules = await GetRulesAsync(cancellationToken);
            return [.. AccessPorts().Where(x => !rules.Any(r => r.AllowsIncomingTcp(x.Port, x.App)))];
        }

        /// <summary>Adds an allow rule for each access port no rule lets in yet</summary>
        public async Task AddAccessRulesAsync(CancellationToken cancellationToken = default)
        {
            foreach (var (name, port, _) in await MissingAccessRulesAsync(cancellationToken))
            {
                await AddRuleAsync(new FirewallRuleModel
                {
                    Name = name.StartsWith("SSH", StringComparison.Ordinal) ? "SSH" : "IIGO Panel",
                    Action = "allow",
                    Direction = "in",
                    Protocol = "tcp",
                    Ports = port.ToString(CultureInfo.InvariantCulture),
                }, cancellationToken);
            }
        }

        /// <summary>The Port lines of sshd_config, or 22</summary>
        IEnumerable<int> SshPorts()
        {
            try
            {
                if (File.Exists(Options.SshdConfigFile))
                {
                    var ports = ParseSshPorts(File.ReadAllText(Options.SshdConfigFile));
                    if (ports.Count > 0)
                        return ports;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not read {File}", Options.SshdConfigFile);
            }
            return [22];
        }

        IEnumerable<int> PanelPorts()
        {
            var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            return addresses
                .Select(x => Uri.TryCreate(x.Replace("://*", "://localhost").Replace("://+", "://localhost"), UriKind.Absolute, out var uri) ? uri.Port : 0)
                .Where(x => x > 0)
                .Distinct();
        }

        Task<CommandResult> Ufw(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            commands.RunAsync(Options.UfwExecutable, arguments, Timeout, cancellationToken);

        // ---- Building rules ----

        [GeneratedRegex(@"^\d{1,5}([:,]\d{1,5}){0,14}$")]
        private static partial Regex PortsPattern();

        [GeneratedRegex(@"^[A-Za-z0-9_.:@-]{1,15}$")]
        private static partial Regex InterfacePattern();

        /// <summary>Problems with the rule, by field. Empty means ufw can be given it.</summary>
        public static Dictionary<string, string> Validate(FirewallRuleModel model)
        {
            var errors = new Dictionary<string, string>();
            var name = model.Name.Trim();
            if (name.Length > 80 || name.Any(c => char.IsControl(c) || c is '\'' or '"' or '\\'))
                errors["Name"] = "Up to 80 characters, without quotes or backslashes.";
            if (!Actions.Contains(model.Action))
                errors["Action"] = "Allow, deny, reject or limit.";
            if (model.Direction is not ("in" or "out"))
                errors["Direction"] = "In or out.";
            if (model.Action == "limit" && model.Direction != "in")
                errors["Action"] = "Limit only works on incoming traffic.";
            if (model.Protocol is not ("any" or "tcp" or "udp"))
                errors["Protocol"] = "Any, TCP or UDP.";

            var ports = model.Ports.Replace(" ", "");
            if (ports.Length > 0)
            {
                if (!PortsPattern().IsMatch(ports) || !PortsValid(ports))
                    errors["Ports"] = "A port from 1 to 65535, a list such as 80,443 (up to 15), or a range such as 6000:6007.";
                else if ((ports.Contains(',') || ports.Contains(':')) && model.Protocol == "any")
                    errors["Protocol"] = "Pick TCP or UDP for a list or range of ports.";
            }
            if (!AddressValid(model.From))
                errors["From"] = "\"any\", or an address or network such as 203.0.113.5 or 10.0.0.0/8.";
            if (!AddressValid(model.To))
                errors["To"] = "\"any\", or one of this server's addresses.";
            if (!string.IsNullOrWhiteSpace(model.Interface) && !InterfacePattern().IsMatch(model.Interface.Trim()))
                errors["Interface"] = "A network interface name, such as eth0.";
            return errors;
        }

        static bool PortsValid(string ports)
        {
            foreach (var part in ports.Split(','))
            {
                var range = part.Split(':');
                if (range.Length > 2 || range.Any(x => !int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535))
                    return false;
                if (range.Length == 2 && int.Parse(range[0], CultureInfo.InvariantCulture) >= int.Parse(range[1], CultureInfo.InvariantCulture))
                    return false;
            }
            return true;
        }

        static bool AddressValid(string value)
        {
            var address = value.Trim();
            if (address.Equals("any", StringComparison.OrdinalIgnoreCase))
                return true;
            return address.Contains('/') ? IPNetwork.TryParse(address, out _) : IPAddress.TryParse(address, out _) && !address.Contains('%');
        }

        /// <summary>The model in ufw's full syntax: action, direction, interface, protocol, from, to, ports, comment</summary>
        public static List<string> BuildArguments(FirewallRuleModel model)
        {
            var errors = Validate(model);
            if (errors.Count > 0)
                throw new FirewallException(string.Join(" ", errors.Values.Distinct()));

            var arguments = new List<string> { model.Action, model.Direction };
            if (!string.IsNullOrWhiteSpace(model.Interface))
                arguments.AddRange(["on", model.Interface.Trim()]);
            if (model.Protocol != "any")
                arguments.AddRange(["proto", model.Protocol]);
            arguments.AddRange(["from", NormalizeAddress(model.From), "to", NormalizeAddress(model.To)]);
            var ports = model.Ports.Replace(" ", "");
            if (ports.Length > 0)
                arguments.AddRange(["port", ports]);
            if (model.Name.Trim().Length > 0)
                arguments.AddRange(["comment", model.Name.Trim()]);
            return arguments;
        }

        static string NormalizeAddress(string value) => value.Trim().Equals("any", StringComparison.OrdinalIgnoreCase) ? "any" : value.Trim();

        /// <summary>The rule without its comment, which ufw doesn't match on when deleting</summary>
        internal static IEnumerable<string> DeleteArguments(FirewallRule rule)
        {
            var arguments = rule.Arguments.ToList();
            var comment = arguments.IndexOf("comment");
            return comment >= 0 ? arguments.Take(comment) : arguments;
        }

        internal static bool PortsContain(string ports, int port) =>
            ports.Split(',').Any(part => part.Split(':') is [var from, var to]
                ? int.TryParse(from, out var a) && int.TryParse(to, out var b) && port >= a && port <= b
                : int.TryParse(part, out var single) && single == port);

        // ---- Parsing ----

        /// <summary>"Status: active" and "Default: deny (incoming), allow (outgoing), disabled (routed)"</summary>
        internal static (bool Active, string Incoming, string Outgoing, string Routed) ParseStatus(string output)
        {
            var active = false;
            string incoming = "", outgoing = "", routed = "";
            foreach (var line in output.Split('\n'))
            {
                var text = line.Trim();
                if (text.StartsWith("Status:", StringComparison.Ordinal))
                    active = text[7..].Trim() == "active";
                else if (text.StartsWith("Default:", StringComparison.Ordinal))
                {
                    foreach (Match match in DefaultPattern().Matches(text))
                    {
                        switch (match.Groups[2].Value)
                        {
                            case "incoming": incoming = match.Groups[1].Value; break;
                            case "outgoing": outgoing = match.Groups[1].Value; break;
                            case "routed": routed = match.Groups[1].Value; break;
                        }
                    }
                }
            }
            return (active, incoming, outgoing, routed);
        }

        [GeneratedRegex(@"([a-z-]+) \((incoming|outgoing|routed)\)")]
        private static partial Regex DefaultPattern();

        /// <summary>DEFAULT_INPUT_POLICY="DROP" and the like from /etc/default/ufw, in ufw's words</summary>
        internal static (string Incoming, string Outgoing, string Routed) ParseDefaultsFile(string text)
        {
            string Policy(string key)
            {
                var line = text.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith(key + "=", StringComparison.Ordinal));
                return line?[(key.Length + 1)..].Trim('"', '\'', ' ') switch
                {
                    "DROP" => "deny",
                    "ACCEPT" => "allow",
                    "REJECT" => "reject",
                    _ => "",
                };
            }
            return (Policy("DEFAULT_INPUT_POLICY"), Policy("DEFAULT_OUTPUT_POLICY"), Policy("DEFAULT_FORWARD_POLICY"));
        }

        /// <summary>Port lines in sshd_config, which may repeat</summary>
        internal static List<int> ParseSshPorts(string text) =>
            [.. text.Split('\n')
                .Select(x => x.Trim().Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                .Where(x => x.Length == 2 && x[0].Equals("Port", StringComparison.OrdinalIgnoreCase))
                .Select(x => int.TryParse(x[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0)
                .Where(x => x is > 0 and < 65536)
                .Distinct()];

        /// <summary>"ufw show added": a header, then one "ufw ..." line per rule, or "(None)"</summary>
        internal static List<FirewallRule> ParseAdded(string output)
        {
            var rules = new List<FirewallRule>();
            foreach (var line in output.Split('\n'))
            {
                var text = line.Trim();
                if (!text.StartsWith("ufw ", StringComparison.Ordinal))
                    continue;
                if (ParseRule(Tokenize(text[4..])) is { } rule)
                    rules.Add(rule);
            }
            return rules;
        }

        /// <summary>
        /// One rule in ufw's words. Either the short form ("allow 22/tcp", "allow 'Nginx Full'") or the full form
        /// ("allow in on eth0 proto tcp from 10.0.0.0/8 port 1234 to any port 80,443 comment 'web'").
        /// </summary>
        internal static FirewallRule? ParseRule(List<string> tokens)
        {
            var i = 0;
            string? Next() => i < tokens.Count ? tokens[i] : null;

            var route = Next() == "route";
            if (route)
                i++;
            var action = Next();
            if (action == null || !Actions.Contains(action))
                return null;
            i++;
            var direction = "in";
            if (Next() is "in" or "out")
                direction = tokens[i++];
            string? iface = null;
            var log = false;
            while (Next() is "on" or "log" or "log-all")
            {
                if (tokens[i] == "on" && i + 1 < tokens.Count)
                {
                    iface = tokens[i + 1];
                    i += 2;
                }
                else
                {
                    log = true;
                    i++;
                }
            }

            string protocol = "any", from = "any", fromPort = "", to = "any", ports = "", comment = "";
            string? app = null;
            var target = "";
            while (i < tokens.Count)
            {
                var word = tokens[i];
                var value = i + 1 < tokens.Count ? tokens[i + 1] : "";
                switch (word)
                {
                    case "proto": protocol = value; i += 2; break;
                    case "from": from = value; target = "from"; i += 2; break;
                    case "to": to = value; target = "to"; i += 2; break;
                    case "port" when target == "from": fromPort = value; i += 2; break;
                    case "port": ports = value; i += 2; break;
                    case "app" when target == "from": app = value; fromPort = "app"; i += 2; break;
                    case "app": app = value; i += 2; break;
                    case "comment": comment = value; i += 2; break;
                    default:
                        // The short form: a port with an optional protocol, or an app profile's name
                        if (target.Length == 0 && word.Split('/') is [var port, var proto] && PortsPattern().IsMatch(port))
                            (ports, protocol) = (port, proto);
                        else if (target.Length == 0 && PortsPattern().IsMatch(word))
                            ports = word;
                        else if (target.Length == 0)
                            app = word;
                        i++;
                        break;
                }
            }
            return new FirewallRule(tokens, action, direction, protocol, from, fromPort, to, ports, iface, app, route, log, comment);
        }

        /// <summary>Splits a line as a shell would for ufw's output: spaces separate words, and quotes group them</summary>
        internal static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            var inToken = false;
            char quote = '\0';
            foreach (var c in text)
            {
                if (quote != '\0')
                {
                    if (c == quote)
                        quote = '\0';
                    else
                        current.Append(c);
                }
                else if (c is '\'' or '"')
                {
                    quote = c;
                    inToken = true;
                }
                else if (char.IsWhiteSpace(c))
                {
                    if (inToken)
                        tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                else
                {
                    current.Append(c);
                    inToken = true;
                }
            }
            if (inToken)
                tokens.Add(current.ToString());
            return tokens;
        }

        /// <summary>The words back as one line, quoting any with spaces</summary>
        internal static string Join(IEnumerable<string> arguments) =>
            string.Join(' ', arguments.Select(x => x.Length == 0 || x.Any(char.IsWhiteSpace) ? $"'{x}'" : x));
    }

    /// <summary>ufw refused or failed. Output is what it printed.</summary>
    public sealed class FirewallException(string message, string? output = null) : Exception(message)
    {
        public string? Output { get; } = output;
    }
}
