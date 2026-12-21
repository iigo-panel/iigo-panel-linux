using IIGO.Api;
using IIGO.Linux.Server;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// Available package updates, on the Windows edition's routes. Read-only: updates can only be installed from the
    /// Check Updates page.
    /// </summary>
    [ApiArea(ApiScopes.Updates)]
    [Route("api/updates")]
    public class UpdatesController(ILogger<UpdatesController> logger, AptUpdateService updateService) : ApiControllerBase(logger)
    {
        /// <summary>
        /// The last check's result. Updates is null until the first listing finishes, shortly after the panel starts.
        /// </summary>
        [HttpGet]
        public ActionResult<UpdateStatus> GetUpdates() =>
            updateService.Available ? CurrentStatus() : ConflictProblem("APT isn't on this server");

        /// <summary>
        /// Downloads the package lists and lists the updates, or joins the check already running, and returns at once
        /// with 202 Accepted. Poll GET /api/updates until IsChecking is false.
        /// </summary>
        [HttpPost("check"), ApiAccessLevel(ApiAccess.Operate)]
        public ActionResult<UpdateStatus> CheckForUpdates()
        {
            if (!updateService.Available)
                return ConflictProblem("APT isn't on this server");
            Logger.LogInformation("API key {KeyName} started an update check", KeyName);
            _ = updateService.CheckNowAsync();
            return Accepted(CurrentStatus());
        }

        UpdateStatus CurrentStatus()
        {
            var (rebootRequired, rebootPackages) = updateService.RebootRequired();
            return new(
                updateService.IsChecking,
                updateService.IsInstalling,
                updateService.LastChecked,
                updateService.LastError,
                updateService.Updates,
                rebootRequired,
                rebootPackages,
                updateService.GetAutomaticUpdates());
        }

        /// <summary>
        /// The first five fields match the Windows edition. LastChecked is UTC: when the package lists were last
        /// downloaded, by the panel or the server's own daily APT job.
        /// </summary>
        public record UpdateStatus(
            bool IsChecking,
            bool IsInstalling,
            DateTime? LastChecked,
            string? LastError,
            IReadOnlyList<PackageUpdate>? Updates,
            bool RebootRequired,
            IReadOnlyList<string> RebootPackages,
            AutomaticUpdates AutomaticUpdates);
    }
}
