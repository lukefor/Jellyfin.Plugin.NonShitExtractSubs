using System;
using System.Threading;
using Jellyfin.Plugin.NonShitExtractSubs.Commands;
using Jellyfin.Plugin.NonShitExtractSubs.Tasks;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NonShitExtractSubs.Api;

/// <summary>
/// Admin endpoints for the plugin page.
/// </summary>
[ApiController]
[Route("NonShitExtractSubs")]
[Authorize(Policy = Policies.RequiresElevation)]
public class NonShitExtractSubsController : ControllerBase
{
    private readonly FfmpegCommandBuilder _builder;
    private readonly ITaskManager _taskManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="NonShitExtractSubsController"/> class.
    /// </summary>
    /// <param name="builder">The command builder.</param>
    /// <param name="taskManager">The task manager.</param>
    public NonShitExtractSubsController(FfmpegCommandBuilder builder, ITaskManager taskManager)
    {
        _builder = builder;
        _taskManager = taskManager;
    }

    /// <summary>
    /// Lists the ffmpeg commands needed to extract every subtitle that is not already cached.
    /// </summary>
    /// <param name="hours">Only include items added in the last N hours; 0 or omitted for the whole library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The command listing.</returns>
    [HttpGet("Commands")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<CommandListing> GetCommands([FromQuery] int? hours, CancellationToken cancellationToken)
    {
        DateTime? since = hours is > 0 ? DateTime.UtcNow.AddHours(-hours.Value) : null;
        return _builder.Build(since, cancellationToken);
    }

    /// <summary>
    /// Queues the "Register Existing Subtitle Cache" task.
    /// </summary>
    /// <returns>No content.</returns>
    [HttpPost("Register")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Register()
    {
        _taskManager.QueueScheduledTask<RegisterSubtitleCacheTask>();
        return NoContent();
    }
}
