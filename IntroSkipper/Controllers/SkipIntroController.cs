// SPDX-FileCopyrightText: 2022-2023 ConfusedPolarBear
// SPDX-FileCopyrightText: 2023 Péter Tombor
// SPDX-FileCopyrightText: 2024-2026 rlauuzo
// SPDX-FileCopyrightText: 2024-2026 AbandonedCart
// SPDX-FileCopyrightText: 2024-2026 Kilian von Pflugk
// SPDX-FileCopyrightText: 2024 CasuallyFilthy
// SPDX-FileCopyrightText: 2024 Xameon42
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Mime;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.Helper;
using IntroSkipper.Manager;
using IntroSkipper.SegmentChanges;
using MediaBrowser.Common.Api;
using MediaBrowser.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace IntroSkipper.Controllers;

/// <summary>
/// Skip intro controller.
/// </summary>
[Authorize]
[ApiController]
[Produces(MediaTypeNames.Application.Json)]
public partial class SkipIntroController(
    ISegmentEraser eraser,
    IntroSkipperDatabase database) : ControllerBase
{
    private readonly ISegmentEraser _eraser = eraser;
    private readonly IntroSkipperDatabase _database = database;

    /// <summary>
    /// Legacy compatibility endpoint for clients expecting the old IntroSkipper API.
    /// Returns intro/credits timestamps in seconds from stored segments.
    /// </summary>
    /// <param name="id">Episode or movie id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Legacy timestamp payload.</returns>
    [HttpGet("Episode/{id}/IntroTimestamps/v1")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<object>> GetIntroTimestamps([FromRoute] Guid id, CancellationToken cancellationToken = default)
    {
        if (MediaItemHelper.FindSupported(id) is null)
        {
            return NotFound();
        }

        var segments = await _database.GetSegmentsAsync(id, includeSuppressed: false, cancellationToken).ConfigureAwait(false);
        var intro = segments.Where(s => s.Type == AnalysisMode.Introduction).OrderBy(s => s.StartTicks).FirstOrDefault();
        var credits = segments.Where(s => s.Type == AnalysisMode.Credits).OrderBy(s => s.StartTicks).FirstOrDefault();

        object? Map(DbSegment? seg)
        {
            if (seg is null)
            {
                return null;
            }

            var start = seg.StartTicks / (double)TimeSpan.TicksPerSecond;
            var end = seg.EndTicks / (double)TimeSpan.TicksPerSecond;
            return new
            {
                EpisodeId = id,
                Start = start,
                End = end,
                ShowSkipPromptAt = start,
                HideSkipPromptAt = end,
                IntroStart = start,
                IntroEnd = end,
                Valid = end > start,
            };
        }

        var introObj = Map(intro);
        var creditsObj = Map(credits);
        var hasIntro = intro is not null;
        var hasCredits = credits is not null;
        return Ok(new
        {
            EpisodeId = id,
            HasIntro = hasIntro,
            HasCredits = hasCredits,
            IntroStart = intro is null ? 0 : intro.StartTicks / (double)TimeSpan.TicksPerSecond,
            IntroEnd = intro is null ? 0 : intro.EndTicks / (double)TimeSpan.TicksPerSecond,
            CreditsStart = credits is null ? 0 : credits.StartTicks / (double)TimeSpan.TicksPerSecond,
            CreditsEnd = credits is null ? 0 : credits.EndTicks / (double)TimeSpan.TicksPerSecond,
            Introduction = introObj,
            Credits = creditsObj,
            ShowSkipPromptAt = intro is null ? 0 : intro.StartTicks / (double)TimeSpan.TicksPerSecond,
            HideSkipPromptAt = intro is null ? 0 : intro.EndTicks / (double)TimeSpan.TicksPerSecond,
        });
    }

    /// <summary>
    /// Legacy compatibility endpoint alias.
    /// </summary>
    /// <param name="id">Episode or movie id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Legacy timestamp payload.</returns>
    [HttpGet("Episode/{id}/IntroSkipperSegments")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<object>> GetIntroSkipperSegments([FromRoute] Guid id, CancellationToken cancellationToken = default)
        => await GetIntroTimestamps(id, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Erases a mode's automatic segments and its analyzed-episode lists so the next scan
    /// re-detects, and converges the affected items' Jellyfin mirrors. User segments are
    /// kept.
    /// </summary>
    /// <param name="mode">Mode.</param>
    /// <param name="eraseCache">Erase cache.</param>
    /// <param name="eraseTombstones">Also erase tombstones (deleted automatic segments), which otherwise keep refusing re-detections of the ranges the user deleted. User segments are kept either way. Defaults to true.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="204">Operation successful.</response>
    /// <returns>No content.</returns>
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpPost("Intros/EraseTimestamps")]
    public async Task<ActionResult> ResetIntroTimestamps([FromQuery] AnalysisMode mode, [FromQuery] bool eraseCache = false, [FromQuery] bool eraseTombstones = true, CancellationToken cancellationToken = default)
    {
        await _eraser.EraseModeAsync(mode, eraseCache, eraseTombstones, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Rebuilds the database.
    /// </summary>
    /// <param name="forceCleanOnBackupFailure">
    /// When <c>true</c> and the existing database cannot be fully read for backup, the file is
    /// recreated with only the tables read before the failure, so stored timestamps can be lost.
    /// When <c>false</c>, such a rebuild aborts with 409 so no data is lost without explicit consent.
    /// </param>
    /// <response code="204">Database rebuilt.</response>
    /// <response code="409">The existing database could not be read for backup; repeat with forceCleanOnBackupFailure=true to discard what cannot be read and rebuild.</response>
    /// <returns>No content.</returns>
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpPost("Intros/RebuildDatabase")]
    public async Task<ActionResult> RebuildDatabase([FromQuery] bool forceCleanOnBackupFailure = false)
    {
        try
        {
            // Database rebuild is destructive and must run to completion — do not bind to HttpContext.RequestAborted.
            await _database.RebuildDatabaseAsync(forceCleanOnBackupFailure).ConfigureAwait(false);
        }
        catch (DatabaseRebuildBackupException)
        {
            return Conflict(new { message = "The existing database could not be read for backup. Repeat the request with forceCleanOnBackupFailure=true to discard what cannot be read and rebuild." });
        }

        return NoContent();
    }
}
