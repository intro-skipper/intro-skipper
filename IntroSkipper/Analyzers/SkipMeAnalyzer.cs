// SPDX-FileCopyrightText: 2026 Intro Skipper contributors
// SPDX-License-Identifier: GPL-3.0-only

using IntroSkipper.Data;
using IntroSkipper.Db;

namespace IntroSkipper.Analyzers;

/// <summary>
/// Stores authoritative SkipMe ranges without local boundary adjustments. Rejected ranges
/// still settle the mode, so local detection cannot resurrect a user-suppressed match.
/// </summary>
internal sealed class SkipMeAnalyzer(IntroSkipperDatabase database) : IMediaFileAnalyzer
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<QueuedEpisode>> AnalyzeMediaFiles(
        IReadOnlyList<QueuedEpisode> analysisQueue,
        AnalysisMode mode,
        CancellationToken cancellationToken)
    {
        foreach (var episode in analysisQueue)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!episode.NeedsAnalysis(mode) || episode.SkipMe?.HasSegments(mode) != true)
            {
                continue;
            }

            await database.CleanStaleAutomaticSegmentsAsync(
                [episode.EpisodeId], mode, episode.AnalysisConfigHash, cancellationToken).ConfigureAwait(false);

            if (mode == AnalysisMode.Preview)
            {
                await database.ClearCreditsDerivedPreviewsAsync([episode.EpisodeId], cancellationToken).ConfigureAwait(false);
            }

            var written = await database.ReplaceSkipMeSegmentsAsync(
                episode.EpisodeId,
                mode,
                episode.SkipMe.GetSegments(mode),
                episode.AnalysisConfigHash,
                cancellationToken).ConfigureAwait(false);
            var hasSegments = written > 0 || (await database.GetSegmentsAsync(episode.EpisodeId, cancellationToken: cancellationToken).ConfigureAwait(false))
                .Any(segment => segment.Type == mode);
            episode.SetAnalyzed(mode, hasSegments ? EpisodeState.Analyzed : EpisodeState.NoSegments);
        }

        return analysisQueue;
    }
}
