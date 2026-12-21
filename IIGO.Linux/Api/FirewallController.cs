using IIGO.Api;
using IIGO.Linux.Server;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// ufw firewall rules: the same actions as the Firewall page, on the Windows edition's routes. Turning the
    /// firewall on or off is only on the page.
    /// </summary>
    /// <remarks>
    /// ufw doesn't give rules an ID, so a rule is picked by name: its comment, or its ufw words (such as
    /// "allow 22/tcp") when it has none. Add direction=in or direction=out when several rules share a name. A name that
    /// still matches more than one rule gets 409 Conflict.
    /// </remarks>
    [ApiArea(ApiScopes.Firewall)]
    [Route("api/firewall/rules")]
    public class FirewallController(ILogger<FirewallController> logger, UfwFirewall firewall) : ApiControllerBase(logger)
    {
        /// <summary>Lists rules. Every word in <paramref name="search"/> has to match somewhere in the rule, like the page's filter.</summary>
        [HttpGet]
        public async Task<ActionResult<List<FirewallRuleDto>>> GetRules([FromQuery] string? search = null, CancellationToken cancellationToken = default)
        {
            if (!firewall.Installed)
                return ConflictProblem("ufw isn't installed on this server");
            try
            {
                var terms = (search ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return (await firewall.GetRulesAsync(cancellationToken)).Where(rule => terms.All(rule.SearchText.Contains)).Select(FirewallRuleDto.Of).ToList();
            }
            catch (FirewallException ex)
            {
                return ConflictProblem($"{ex.Message} {ex.Output}".Trim());
            }
            catch (Exception ex)
            {
                return Failed(ex, "loading firewall rules");
            }
        }

        [HttpPost]
        public async Task<ActionResult<FirewallRuleDto>> AddRule([FromBody] FirewallRuleModel model, CancellationToken cancellationToken)
        {
            if (!firewall.Installed)
                return ConflictProblem("ufw isn't installed on this server");
            if (Invalid(model) is { } invalid)
                return invalid;
            try
            {
                await firewall.AddRuleAsync(model, cancellationToken);
                Logger.LogWarning("API key {KeyName} added firewall rule ufw {Rule}", KeyName, UfwFirewall.Join(UfwFirewall.BuildArguments(model)));
                var added = (await firewall.GetRulesAsync(cancellationToken)).LastOrDefault(x => x.Arguments.SequenceEqual(UfwFirewall.BuildArguments(model)));
                return added == null ? StatusCode(StatusCodes.Status201Created) : StatusCode(StatusCodes.Status201Created, FirewallRuleDto.Of(added));
            }
            catch (FirewallException ex)
            {
                return ConflictProblem($"{ex.Message} {ex.Output}".Trim());
            }
            catch (Exception ex)
            {
                return Failed(ex, "adding a firewall rule");
            }
        }

        /// <summary>Replaces every setting of the rule named <paramref name="name"/> with the body.</summary>
        [HttpPut]
        public async Task<ActionResult<FirewallRuleDto>> UpdateRule([FromQuery, Required] string name, [FromQuery] string? direction, [FromBody] FirewallRuleModel model, CancellationToken cancellationToken)
        {
            var (rule, error) = await FindRuleAsync(name, direction, cancellationToken);
            if (rule == null)
                return error!;
            if (!rule.Editable)
                return ConflictProblem($"{rule.Name} can only be deleted here");
            if (Invalid(model) is { } invalid)
                return invalid;
            try
            {
                await firewall.UpdateRuleAsync(rule, model, cancellationToken);
                Logger.LogWarning("API key {KeyName} changed firewall rule ufw {Rule} to ufw {NewRule}", KeyName, rule.Spec, UfwFirewall.Join(UfwFirewall.BuildArguments(model)));
                var updated = (await firewall.GetRulesAsync(cancellationToken)).LastOrDefault(x => x.Arguments.SequenceEqual(UfwFirewall.BuildArguments(model)));
                return updated == null ? NoContent() : FirewallRuleDto.Of(updated);
            }
            catch (FirewallException ex)
            {
                return ConflictProblem($"{ex.Message} {ex.Output}".Trim());
            }
            catch (Exception ex)
            {
                return Failed(ex, $"changing firewall rule {name}");
            }
        }

        [HttpDelete]
        public async Task<IActionResult> DeleteRule([FromQuery, Required] string name, [FromQuery] string? direction, CancellationToken cancellationToken)
        {
            var (rule, error) = await FindRuleAsync(name, direction, cancellationToken);
            if (rule == null)
                return error!;
            try
            {
                await firewall.DeleteRuleAsync(rule, cancellationToken);
                Logger.LogWarning("API key {KeyName} deleted firewall rule ufw {Rule}", KeyName, rule.Spec);
                return NoContent();
            }
            catch (FirewallException ex)
            {
                return ConflictProblem($"{ex.Message} {ex.Output}".Trim());
            }
            catch (Exception ex)
            {
                return Failed(ex, $"deleting firewall rule {name}");
            }
        }

        ObjectResult? Invalid(FirewallRuleModel model)
        {
            var errors = UfwFirewall.Validate(model);
            if (errors.Count == 0)
                return null;
            foreach (var (field, message) in errors)
                ModelState.AddModelError(field, message);
            return ValidationProblem(ModelState) as ObjectResult;
        }

        async Task<(FirewallRule? Rule, ObjectResult? Error)> FindRuleAsync(string name, string? direction, CancellationToken cancellationToken)
        {
            if (!firewall.Installed)
                return (null, ConflictProblem("ufw isn't installed on this server"));
            var wanted = name.Trim();
            var matches = (await firewall.GetRulesAsync(cancellationToken))
                .Where(x => string.Equals(x.Name, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Spec, wanted, StringComparison.OrdinalIgnoreCase))
                .Where(x => direction == null || string.Equals(x.Direction, direction, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
                return (null, NotFoundProblem($"No firewall rule named {name}{(direction == null ? "" : $" ({direction})")} was found"));
            if (matches.Count > 1)
                return (null, ConflictProblem($"{matches.Count} firewall rules are named {name}{(direction == null ? ". Add direction=in or direction=out to pick one." : $" ({direction}). Change them on the Firewall page.")}"));
            return (matches[0], null);
        }

        /// <summary>
        /// The fields the request body also has keep their names, so a rule can be read, changed and sent back. Name is
        /// the comment, blank when there is none; Rule is ufw's words for it.
        /// </summary>
        public record FirewallRuleDto(
            string Name,
            string Action,
            string Direction,
            string Protocol,
            string Ports,
            string From,
            string To,
            string? Interface,
            string Rule,
            string? App,
            bool Routed,
            bool Editable)
        {
            public static FirewallRuleDto Of(FirewallRule rule) => new(
                rule.Comment, rule.Action, rule.Direction, rule.Protocol, rule.Ports, rule.From, rule.To, rule.Interface,
                rule.Spec, rule.App, rule.Route, rule.Editable);
        }
    }
}
