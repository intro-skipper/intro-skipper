// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Mime;
using IntroSkipper.Data;
using IntroSkipper.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace IntroSkipper.Controllers;

/// <summary>
/// Explains analysis results to the dashboard.
/// </summary>
/// <param name="reporter">Builds the report from saved data.</param>
[Authorize(Policy = Policies.RequiresElevation)]
[ApiController]
[Produces(MediaTypeNames.Application.Json)]
[Route("Intros")]
public sealed class AnalysisReportController(IntroductionReporter reporter) : ControllerBase
{
    /// <summary>
    /// Explains why an episode or movie has no introduction, from the current settings and saved
    /// data. Changes nothing and extracts no fingerprint.
    /// </summary>
    /// <param name="itemId">Episode or movie id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Report built.</response>
    /// <response code="404">The id is not an episode or movie.</response>
    /// <returns>The report.</returns>
    [HttpGet("AnalysisReport/{ItemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IntroductionReport>> GetAnalysisReport([FromRoute] Guid itemId, CancellationToken cancellationToken = default)
        => await reporter.BuildAsync(itemId, cancellationToken).ConfigureAwait(false) is { } report ? report : NotFound();
}
