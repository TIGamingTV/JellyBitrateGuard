using System.Net.Mime;
using Jellyfin.Plugin.JellyBitrateGuard.Network;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Measures the upload speed for the settings page.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("JellyBitrateGuard")]
[Produces(MediaTypeNames.Application.Json)]
public class SpeedTestController : ControllerBase
{
    private readonly UploadSpeedTest _test;
    private readonly StreamLedger _ledger;
    private readonly ILogger<SpeedTestController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SpeedTestController"/> class.
    /// </summary>
    /// <param name="test">The speed test.</param>
    /// <param name="ledger">The ledger.</param>
    /// <param name="logger">The logger.</param>
    public SpeedTestController(UploadSpeedTest test, StreamLedger ledger, ILogger<SpeedTestController> logger)
    {
        _test = test;
        _ledger = ledger;
        _logger = logger;
    }

    /// <summary>
    /// Measures how fast the server can upload to the internet. Takes about as long as <see cref="UploadSpeedTest.Duration"/>.
    /// </summary>
    /// <response code="200">Speed measured.</response>
    /// <response code="409">A test is already running.</response>
    /// <response code="502">The test endpoint could not be reached.</response>
    /// <returns>The result.</returns>
    [HttpPost("SpeedTest")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<SpeedTestDto>> RunSpeedTest()
    {
        try
        {
            var upload = await _test.RunAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            if (upload is null)
            {
                return Problem("A speed test is already running.", statusCode: StatusCodes.Status409Conflict);
            }

            return new SpeedTestDto(upload.Value, _ledger.Snapshot().Sum(s => s.Bitrate));
        }
        catch (SpeedTestException e)
        {
            _logger.LogWarning(e, "Upload speed test failed");
            return Problem(e.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

/// <summary>
/// The result of a speed test.
/// </summary>
/// <param name="Upload">The measured upload speed in bits per second.</param>
/// <param name="InUse">The bitrate of the streams running at the end of the test, which competed with it.</param>
public sealed record SpeedTestDto(long Upload, long InUse);
