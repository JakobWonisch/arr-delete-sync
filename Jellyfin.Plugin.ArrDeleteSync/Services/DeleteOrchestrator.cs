using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.ArrDeleteSync.Models;

namespace Jellyfin.Plugin.ArrDeleteSync.Services;

public partial class DeleteOrchestrator : IDeleteOrchestrator
{
    private readonly IJellyfinItemAccessor _itemAccessor;
    private readonly IArrClientFactory _arrClientFactory;
    private readonly ISeerrClient _seerrClient;
    private readonly IRetryQueueStore _retryQueueStore;
    private readonly IAuditLogStore _auditLogStore;
    private readonly ICircuitBreaker _circuitBreaker;
    private readonly IReadOnlyList<string> _excludedLibraryNames;

    public DeleteOrchestrator(
        IJellyfinItemAccessor itemAccessor,
        IArrClientFactory arrClientFactory,
        ISeerrClient seerrClient,
        IRetryQueueStore retryQueueStore,
        IAuditLogStore auditLogStore,
        ICircuitBreaker circuitBreaker,
        IReadOnlyList<string>? excludedLibraryNames = null)
    {
        _itemAccessor = itemAccessor;
        _arrClientFactory = arrClientFactory;
        _seerrClient = seerrClient;
        _retryQueueStore = retryQueueStore;
        _auditLogStore = auditLogStore;
        _circuitBreaker = circuitBreaker;
        _excludedLibraryNames = excludedLibraryNames ?? Array.Empty<string>();
    }

    // Season/Episode items only carry their own bare Jellyfin name (e.g. "Season 2") -- meaningless
    // on its own in the Audit Log/Retry Queue once separated from the accordion's visual nesting.
    // A prior fix (commit 76e69dd) qualified this name, but only client-side in deleteManager.html's
    // ephemeral bulk-confirm/results screens -- the POST to /delete never sends a display name at
    // all, so the server independently resolved the bare name and persisted THAT into
    // AuditLogEntry/RetryQueueEntry.ItemDisplayName, which is what actually shows up on reload.
    // Building the qualified name here, once, means every persisted record gets it consistently,
    // regardless of which client asked for the delete. Same "-" separator as the JS version for
    // consistency, though the two are independent implementations, not shared code.
    private static string BuildQualifiedItemName(JellyfinItemInfo? item)
    {
        if (item == null)
        {
            return "(deleted)";
        }

        var ancestors = new List<string>();
        if (!string.IsNullOrEmpty(item.SeriesName))
        {
            ancestors.Add(item.SeriesName);
        }

        if (!string.IsNullOrEmpty(item.SeasonName))
        {
            ancestors.Add(item.SeasonName);
        }

        return ancestors.Count > 0 ? string.Join(" - ", ancestors) + " - " + item.Name : item.Name;
    }

    // Shared by ExecuteDeleteAsync's four failure branches, which otherwise each repeat the same
    // six common fields with only status/error/retry-timing differing.
    private static RetryQueueEntry MakeRetryEntry(
        Guid jellyfinItemId,
        string itemName,
        DeleteGranularity granularity,
        ResolutionResult resolution,
        string? lastError,
        DeleteStepStatus arrStatus = DeleteStepStatus.Pending,
        DeleteStepStatus jellyfinStatus = DeleteStepStatus.Pending,
        DeleteStepStatus seerrStatus = DeleteStepStatus.Pending,
        bool isStructuralFailure = false,
        bool requiresManualFileCleanup = false,
        string? filePath = null,
        DateTime? nextRetryAtUtc = null,
        int? seasonNumber = null,
        int? episodeNumber = null)
    {
        return new RetryQueueEntry
        {
            Id = Guid.NewGuid(),
            JellyfinItemId = jellyfinItemId,
            ItemDisplayName = itemName,
            Granularity = granularity,
            ProviderIdType = resolution.ProviderIdType,
            ProviderIdValue = resolution.ProviderIdValue,
            SeerrMediaId = resolution.SeerrMediaId,
            SeerrTmdbId = resolution.SeerrTmdbId,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            ArrDeleteStatus = arrStatus,
            JellyfinCleanupStatus = jellyfinStatus,
            SeerrUpdateStatus = seerrStatus,
            IsStructuralFailure = isStructuralFailure,
            LastError = lastError,
            NextRetryAtUtc = nextRetryAtUtc ?? DateTime.UtcNow.AddMinutes(5),
            RequiresManualFileCleanup = requiresManualFileCleanup,
            FilePath = filePath
        };
    }

    // Single choke point for "which arr delete call does this granularity need" -- shared by
    // ExecuteDeleteAsync's first attempt and ProcessRetryEntryAsync's general-branch retry, so
    // the two can never drift apart the way DeleteAsync's whole-series call used to get reused
    // for every granularity. Season/Episode without a resolvable number (e.g. a retry-queue entry
    // persisted before SeasonNumber/EpisodeNumber existed on the model) fails closed rather than
    // ever falling back to the whole-series/movie DeleteAsync -- callers of this method for
    // Season/Episode granularity are expected to have already blocked that case earlier when the
    // number is knowable up front (see ExecuteDeleteAsync's guard), so reaching the closed-fail
    // branch here should only happen for stale retry-queue entries from before this fix shipped.
    private static bool IsTv(DeleteGranularity granularity) =>
        granularity is DeleteGranularity.Series or DeleteGranularity.Season or DeleteGranularity.Episode or DeleteGranularity.AllEpisodesKeepSeries;

    private static async Task<bool> DeleteArrContentAsync(
        IArrClient client,
        bool isSeries,
        int arrInternalId,
        DeleteGranularity granularity,
        int? seasonNumber,
        int? episodeNumber)
    {
        return granularity switch
        {
            DeleteGranularity.Season when seasonNumber.HasValue =>
                await client.DeleteSeasonFilesAsync(arrInternalId, seasonNumber.Value),
            DeleteGranularity.Episode when seasonNumber.HasValue && episodeNumber.HasValue =>
                await client.DeleteEpisodeFilesAsync(arrInternalId, seasonNumber.Value, episodeNumber.Value),
            DeleteGranularity.Season or DeleteGranularity.Episode => false,
            DeleteGranularity.AllEpisodesKeepSeries =>
                await client.DeleteAllEpisodeFilesKeepSeriesAsync(arrInternalId),
            _ => await client.DeleteAsync(arrInternalId, isSeries)
        };
    }

    // For a batch of season/episode deletes, finds each Sonarr series that would be left with zero
    // monitored episodes once the selected items are deleted (season/episode deletes unmonitor
    // what they remove). Read-only: it never changes anything. Any series whose lookup fails or
    // isn't tracked is simply left out, so the UI shows no remove-series option for it.
    public async Task<IReadOnlyList<SeriesImpact>> GetSeriesImpactAsync(IReadOnlyList<DeleteRequest> requests)
    {
        var bySeries = new Dictionary<string, List<(JellyfinItemInfo Item, DeleteGranularity Granularity)>>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (request.Granularity is not (DeleteGranularity.Series or DeleteGranularity.Season or DeleteGranularity.Episode))
            {
                continue;
            }

            var item = _itemAccessor.GetItem(request.JellyfinItemId);
            if (item == null)
            {
                continue;
            }

            var isSeriesItem = request.Granularity == DeleteGranularity.Series;
            var tvdbId = isSeriesItem ? (item.TvdbId ?? item.SeriesTvdbId) : (item.SeriesTvdbId ?? item.TvdbId);
            if (string.IsNullOrEmpty(tvdbId))
            {
                continue;
            }

            if (!isSeriesItem && (item.SeriesItemId == null || item.SeasonNumber == null
                || (request.Granularity == DeleteGranularity.Episode && item.EpisodeNumber == null)))
            {
                continue;
            }

            if (!bySeries.TryGetValue(tvdbId!, out var list))
            {
                bySeries[tvdbId!] = list = new List<(JellyfinItemInfo, DeleteGranularity)>();
            }

            list.Add((item, request.Granularity));
        }

        var client = _arrClientFactory.GetClient(true);
        var impacts = new List<SeriesImpact>();
        foreach (var (tvdbId, items) in bySeries)
        {
            var lookup = await client.FindByProviderIdAsync("tvdbId", tvdbId, isSeries: true);
            if (lookup.State != ArrTrackingState.Tracked || lookup.InternalId == null)
            {
                continue;
            }

            var state = await client.GetSeriesMonitorStateAsync(lookup.InternalId.Value);
            if (state == null)
            {
                continue;
            }

            var follows = state.SeriesMonitored && state.MonitorsNewSeasons;
            var whole = items.FirstOrDefault(i => i.Granularity == DeleteGranularity.Series);
            if (whole.Item != null)
            {
                impacts.Add(new SeriesImpact
                {
                    SeriesItemId = whole.Item.Id,
                    SeriesName = whole.Item.Name,
                    Ended = state.Ended,
                    FollowsNewSeasons = follows,
                    WholeSeries = true,
                    EmptiesSeries = true,
                    ItemIds = new List<Guid> { whole.Item.Id }
                });
                continue;
            }

            var selectedSeasons = items.Where(i => i.Granularity == DeleteGranularity.Season).Select(i => i.Item.SeasonNumber!.Value).ToHashSet();
            var selectedEpisodes = items.Where(i => i.Granularity == DeleteGranularity.Episode).Select(i => (i.Item.SeasonNumber!.Value, i.Item.EpisodeNumber!.Value)).ToHashSet();

            var remainingMonitored = state.SeriesMonitored && state.Episodes.Any(e =>
                e.Monitored
                && !selectedSeasons.Contains(e.SeasonNumber)
                && !selectedEpisodes.Contains((e.SeasonNumber, e.EpisodeNumber)));

            // Not emptied: only worth showing (as info, no tickbox) when the series has ended.
            if (remainingMonitored && !state.Ended)
            {
                continue;
            }

            impacts.Add(new SeriesImpact
            {
                SeriesItemId = items[0].Item.SeriesItemId!.Value,
                SeriesName = items[0].Item.SeriesName ?? state.Title,
                Ended = state.Ended,
                FollowsNewSeasons = follows,
                WholeSeries = false,
                EmptiesSeries = !remainingMonitored,
                ItemIds = items.Select(i => i.Item.Id).ToList()
            });
        }

        return impacts;
    }

    // Admin left "remove the whole series" unticked for a series the delete leaves with nothing
    // monitored: switch Sonarr to monitor it and its new seasons, and record that in the Audit Log.
    public async Task<bool> KeepFollowingAsync(Guid seriesItemId, string? performedBy = null)
    {
        var item = _itemAccessor.GetItem(seriesItemId);
        var tvdbId = item?.TvdbId ?? item?.SeriesTvdbId;
        if (item == null || string.IsNullOrEmpty(tvdbId))
        {
            return false;
        }

        var client = _arrClientFactory.GetClient(true);
        var lookup = await client.FindByProviderIdAsync("tvdbId", tvdbId!, isSeries: true);
        if (lookup.State != ArrTrackingState.Tracked || lookup.InternalId == null)
        {
            await LogAsync(seriesItemId, item.Name, DeleteGranularity.Series, "FollowNewSeasons", "Failed", "Series not found in Sonarr", false, null, performedBy);
            return false;
        }

        var ok = await client.SetFollowNewSeasonsAsync(lookup.InternalId.Value);
        await LogAsync(seriesItemId, item.Name, DeleteGranularity.Series, "FollowNewSeasons", ok ? "Success" : "Failed",
            ok ? null : "Sonarr rejected the update to monitor new seasons", false, null, performedBy);
        return ok;
    }

    // Monitored Sonarr series with no episode files and no Jellyfin entry -- what's left after a
    // keep-series delete. Empty list on any Sonarr failure.
    public async Task<IReadOnlyList<FollowedSeries>> GetFollowedEmptySeriesAsync()
    {
        var all = await _arrClientFactory.GetClient(true).GetAllSeriesAsync();
        if (all == null)
        {
            return Array.Empty<FollowedSeries>();
        }

        return all
            .Where(s => s.Monitored && s.EpisodeFileCount == 0 && !string.IsNullOrEmpty(s.TvdbId) && !_itemAccessor.SeriesExistsWithTvdbId(s.TvdbId!))
            .OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // "Stop following" a series from the followed list: remove it from Sonarr and reset its Seerr
    // entry. Only ever for a series with no files -- re-checked here, server-side, so this can
    // never be used to delete a series that still has content (that goes through the normal flow).
    public async Task<StopFollowingOutcome> StopFollowingAsync(int arrSeriesId)
    {
        if (_circuitBreaker.IsTripped)
        {
            return new StopFollowingOutcome { Ok = false, Message = "Deletes are disabled until the circuit breaker is reset in Settings." };
        }

        var client = _arrClientFactory.GetClient(true);
        var series = await client.GetSeriesSummaryAsync(arrSeriesId);
        if (series == null)
        {
            return new StopFollowingOutcome { Ok = false, Message = "Couldn't find this series in Sonarr." };
        }

        if (series.EpisodeFileCount > 0)
        {
            await LogAsync(Guid.Empty, series.Title, DeleteGranularity.Series, "StopFollowing", "Failed", "Series has episode files; use the normal delete", false, null);
            return new StopFollowingOutcome { Ok = false, Message = "This series has episodes on disk — delete it from the TV list instead." };
        }

        if (!await client.DeleteAsync(arrSeriesId, isSeries: true))
        {
            _circuitBreaker.RecordFailure();
            await LogAsync(Guid.Empty, series.Title, DeleteGranularity.Series, "StopFollowing", "Failed", "Sonarr rejected the delete", false, null);
            return new StopFollowingOutcome { Ok = false, Message = "Sonarr rejected the delete — see Audit Log." };
        }

        _circuitBreaker.RecordSuccess();

        var seerrNote = (string?)null;
        if (series.TmdbId.HasValue)
        {
            var seerr = await _seerrClient.FindByTmdbIdAsync(series.TmdbId.Value, isTv: true);
            if (seerr.State == ArrTrackingState.Tracked && seerr.MediaId.HasValue && !await _seerrClient.UpdateAvailabilityAsync(seerr.MediaId.Value))
            {
                seerrNote = "Removed from Sonarr, but the Seerr reset failed";
            }
        }

        await LogAsync(Guid.Empty, series.Title, DeleteGranularity.Series, "StopFollowing", seerrNote == null ? "Success" : "Partial", seerrNote, false, null);
        return new StopFollowingOutcome { Ok = true, Message = seerrNote };
    }

    // Season/Episode deletes only remove part of a series' content -- routing them through
    // UpdateAvailabilityAsync (Jellyseerr's whole-record DELETE) would wipe the entire series'
    // Seerr availability even though other seasons are untouched. Single choke point mirroring
    // DeleteArrContentAsync's reasoning, so this and any future call site can't drift apart.
    private static async Task<bool> UpdateSeerrAvailabilityAsync(ISeerrClient client, DeleteGranularity granularity, int seerrMediaId)
    {
        return granularity switch
        {
            DeleteGranularity.Season or DeleteGranularity.Episode => await client.MarkPartiallyAvailableAsync(seerrMediaId),
            _ => await client.UpdateAvailabilityAsync(seerrMediaId)
        };
    }

    public async Task<ResolutionResult> ResolveAsync(Guid jellyfinItemId, DeleteGranularity granularity)
    {
        var item = _itemAccessor.GetItem(jellyfinItemId);
        if (item == null)
        {
            return new ResolutionResult { State = ArrTrackingState.ConfirmedNotTracked, HasUsableProviderId = false };
        }

        var isSeries = IsTv(granularity);
        var tvdbId = granularity == DeleteGranularity.Movie ? null : (item.SeriesTvdbId ?? item.TvdbId);
        var tmdbId = isSeries ? (item.SeriesTmdbId ?? item.TmdbId) : item.TmdbId;

        if (isSeries && string.IsNullOrEmpty(tmdbId) && !string.IsNullOrEmpty(tvdbId))
        {
            return await ResolveWithSeerrFallbackAsync(item, tvdbId!);
        }

        if (string.IsNullOrEmpty(tmdbId) && string.IsNullOrEmpty(tvdbId))
        {
            return new ResolutionResult { State = ArrTrackingState.ConfirmedNotTracked, HasUsableProviderId = false };
        }

        var providerIdType = isSeries ? "tvdbId" : "tmdbId";
        var providerIdValue = isSeries ? tvdbId! : tmdbId!;

        var arrResult = await _arrClientFactory.GetClient(isSeries).FindByProviderIdAsync(providerIdType, providerIdValue, isSeries);

        var result = new ResolutionResult
        {
            State = arrResult.State,
            ArrInternalId = arrResult.InternalId,
            ArrTitle = arrResult.Title,
            ArrYear = arrResult.Year,
            ProviderIdType = providerIdType,
            ProviderIdValue = providerIdValue,
            HasUsableProviderId = true
        };

        if (arrResult.State != ArrTrackingState.Indeterminate && int.TryParse(tmdbId, out var tmdbInt))
        {
            var seerrResult = await _seerrClient.FindByTmdbIdAsync(tmdbInt, isTv: isSeries);
            if (seerrResult.State == ArrTrackingState.Tracked)
            {
                result.SeerrMediaId = seerrResult.MediaId;
            }
            else if (seerrResult.State == ArrTrackingState.Indeterminate && _seerrClient.IsConfigured)
            {
                // Couldn't reach Seerr (or it errored). That's not "not in Seerr": the Seerr step is
                // still owed, so the delete must end Partial and retry the lookup later.
                result.SeerrUnreachable = true;
                result.SeerrTmdbId = tmdbInt;
            }
        }

        return result;
    }

    private async Task<ResolutionResult> ResolveWithSeerrFallbackAsync(JellyfinItemInfo item, string tvdbId)
    {
        var arrResult = await _arrClientFactory.GetClient(true).FindByProviderIdAsync("tvdbId", tvdbId, isSeries: true);

        var result = new ResolutionResult
        {
            State = arrResult.State,
            ArrInternalId = arrResult.InternalId,
            ArrTitle = arrResult.Title,
            ArrYear = arrResult.Year,
            ProviderIdType = "tvdbId",
            ProviderIdValue = tvdbId,
            HasUsableProviderId = true
        };

        if (int.TryParse(tvdbId, out var tvdbInt))
        {
            var seerrMatch = await _seerrClient.SearchByTitleAsync(item.Name, null, isTv: true);
            if (seerrMatch?.TmdbId != null)
            {
                var verified = await _seerrClient.VerifyTvdbIdAsync(seerrMatch.TmdbId.Value, tvdbInt);
                if (verified)
                {
                    var confirmed = await _seerrClient.FindByTmdbIdAsync(seerrMatch.TmdbId.Value, isTv: true);
                    if (confirmed.State == ArrTrackingState.Tracked)
                    {
                        result.SeerrMediaId = confirmed.MediaId;
                        result.SeerrMatchFromFallback = true;
                    }
                }
                // Unverified match: leave SeerrMediaId null — logged as "skipped, no
                // verified TMDB match" by the caller (Task 8), not treated as an error here.
            }
        }

        return result;
    }

    public async Task<DeleteOutcome> ExecuteDeleteAsync(DeleteRequest request)
    {
        // Resolved up front (independent of arr/Seerr resolution below) so the circuit-breaker
        // block below can log the actual item name instead of a hardcoded placeholder -- this
        // used to run before the item was ever looked up, showing "unknown" for every entry
        // blocked by a tripped breaker.
        var itemInfo = _itemAccessor.GetItem(request.JellyfinItemId);
        var itemName = BuildQualifiedItemName(itemInfo);

        if (_circuitBreaker.IsTripped)
        {
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Circuit breaker is tripped", false, null, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "Circuit breaker is tripped — repeated failures detected. An admin must manually reset it." };
        }

        // Server-side enforcement of the Delete Manager's excluded-library filter: the UI only
        // hides these items from its list, which doesn't stop a direct call here for one of their
        // item ids. Only checked when at least one exclusion is configured, so the common
        // (nothing excluded) case never pays for a library lookup.
        if (_excludedLibraryNames.Count > 0)
        {
            var libraryName = _itemAccessor.GetLibraryName(request.JellyfinItemId);
            if (libraryName != null && _excludedLibraryNames.Contains(libraryName, StringComparer.OrdinalIgnoreCase))
            {
                await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Item belongs to an excluded library", false, null, request.PerformedBy);
                return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = $"This item is in the excluded library \"{libraryName}\" and can't be deleted through ArrDeleteSync." };
            }
        }

        var resolution = await ResolveAsync(request.JellyfinItemId, request.Granularity);

        if (!resolution.HasUsableProviderId && !request.Force)
        {
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "No usable provider ID; force flag required", false, null, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "This item isn't identified (no usable provider ID). Use force-delete to remove it — arr won't be touched, and the file will remain on disk (see the untracked-content limitation)." };
        }

        if (request.Granularity == DeleteGranularity.Season && itemInfo != null && !itemInfo.HasPhysicalPath)
        {
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Virtual season, no physical layout", false, null, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "Season-level delete isn't available for this show's layout (no physical per-season folder)." };
        }

        // Season 0 ("Specials" in Sonarr) is a legitimate, common value -- this must check
        // HasValue/null, never a falsy/truthy check, or every Specials delete would wrongly block
        // (or worse, fall through with a null season number toward the arr-delete switch below).
        if (request.Granularity == DeleteGranularity.Season && itemInfo?.SeasonNumber == null)
        {
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Could not determine season number for this item", false, null, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "Could not determine this item's season number — blocking rather than risk deleting the wrong content." };
        }

        if (request.Granularity == DeleteGranularity.Episode && (itemInfo?.SeasonNumber == null || itemInfo?.EpisodeNumber == null))
        {
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Could not determine season/episode number for this item", false, null, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "Could not determine this item's season/episode number — blocking rather than risk deleting the wrong content." };
        }

        if (request.Granularity == DeleteGranularity.Episode)
        {
            if (resolution.State != ArrTrackingState.Tracked)
            {
                await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Episode-level delete requires arr tracking to verify file boundary", false, null, request.PerformedBy);
                return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "Episode-level delete requires arr tracking to verify file boundary; use series/season-level or force-delete for untracked content." };
            }

            if (resolution.ArrInternalId.HasValue && itemInfo?.SeasonNumber != null && itemInfo.EpisodeNumber != null)
            {
                var coverageCount = await _arrClientFactory.GetClient(true).GetEpisodeFileCoverageCountAsync(resolution.ArrInternalId.Value, itemInfo.SeasonNumber.Value, itemInfo.EpisodeNumber.Value);
                if (coverageCount <= 0)
                {
                    await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", "Could not verify episode file layout", false, null, request.PerformedBy);
                    return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = "Could not verify this episode's file layout (arr lookup failed) — blocking conservatively. Try again or verify manually before force-deleting." };
                }

                if (coverageCount > 1)
                {
                    await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "Blocked", "Failed", $"File covers {coverageCount} episodes", false, null, request.PerformedBy);
                    return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, BlockedReason = $"This file also contains {coverageCount - 1} other episode(s) — not supported at single-episode granularity." };
                }
            }
        }

        var isUntracked = resolution.State == ArrTrackingState.ConfirmedNotTracked || (!resolution.HasUsableProviderId && request.Force);

        if (resolution.State == ArrTrackingState.Indeterminate)
        {
            const string indeterminateError = "Could not verify arr status; queued for retry";
            var pendingEntry = MakeRetryEntry(request.JellyfinItemId, itemName, request.Granularity, resolution, indeterminateError, seasonNumber: itemInfo?.SeasonNumber, episodeNumber: itemInfo?.EpisodeNumber);
            await _retryQueueStore.UpsertAsync(pendingEntry);
            _circuitBreaker.RecordFailure();
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "SyncedDelete", "Partial", indeterminateError, false, null, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, QueuedForRetry = true, CircuitBreakerTripped = _circuitBreaker.IsTripped };
        }

        // Tracked content: *arr owns the actual file + record deletion (deleteFiles=true) — the
        // only component in this stack with write access to media. This must happen before any
        // Jellyfin action, so a failure here leaves nothing else touched.
        bool arrDeleted = false; // untracked content: nothing to delete via arr, so vacuously not "deleted by arr"
        if (!isUntracked && resolution.State == ArrTrackingState.Tracked && resolution.ArrInternalId.HasValue)
        {
            var isSeries = IsTv(request.Granularity);
            var client = _arrClientFactory.GetClient(isSeries);
            arrDeleted = await DeleteArrContentAsync(client, isSeries, resolution.ArrInternalId.Value, request.Granularity, itemInfo?.SeasonNumber, itemInfo?.EpisodeNumber);

            if (!arrDeleted)
            {
                const string arrDeleteError = "arr delete call failed";
                var entry = MakeRetryEntry(request.JellyfinItemId, itemName, request.Granularity, resolution, arrDeleteError, arrStatus: DeleteStepStatus.Failed, seasonNumber: itemInfo?.SeasonNumber, episodeNumber: itemInfo?.EpisodeNumber);
                await _retryQueueStore.UpsertAsync(entry);
                _circuitBreaker.RecordFailure();
                await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "SyncedDelete", "Partial", arrDeleteError, false, null, request.PerformedBy);
                return new DeleteOutcome { ArrDeleted = false, JellyfinCleanedUp = false, SeerrUpdated = false, QueuedForRetry = true, CircuitBreakerTripped = _circuitBreaker.IsTripped };
            }
        }

        // Only record a breaker success when an arr call was actually made (same gating
        // condition as the arr-delete block above) — untracked/force-deleted content never calls
        // arr at all, so recording a "success" for it would spuriously reset the
        // consecutive-failure counter and could mask a genuinely broken arr/Seerr integration
        // during a batch of force-deletes.
        if (!isUntracked && resolution.State == ArrTrackingState.Tracked && resolution.ArrInternalId.HasValue)
        {
            _circuitBreaker.RecordSuccess();
        }

        // Jellyfin catalog cleanup — metadata-only (DeleteFileLocation=false inside the accessor),
        // runs for both tracked (after arr already removed the file) and untracked content.
        var cleanedUp = _itemAccessor.DeleteItem(request.JellyfinItemId, out var isStructural, out var cleanupError);

        var requiresManualFileCleanup = isUntracked;
        var filePath = requiresManualFileCleanup ? itemInfo?.Path : null;

        if (!cleanedUp)
        {
            var entry = MakeRetryEntry(
                request.JellyfinItemId, itemName, request.Granularity, resolution,
                SecretScrubber.Scrub(cleanupError, GetKnownSecrets()),
                arrStatus: DeleteStepStatus.Succeeded,
                jellyfinStatus: DeleteStepStatus.Failed,
                isStructuralFailure: isStructural,
                requiresManualFileCleanup: requiresManualFileCleanup,
                filePath: filePath,
                nextRetryAtUtc: isStructural ? DateTime.MaxValue : DateTime.UtcNow.AddMinutes(5),
                seasonNumber: itemInfo?.SeasonNumber,
                episodeNumber: itemInfo?.EpisodeNumber);
            await _retryQueueStore.UpsertAsync(entry);
            _circuitBreaker.RecordFailure();
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "SyncedDelete", isStructural ? "Failed" : "Partial", entry.LastError, requiresManualFileCleanup, filePath, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = arrDeleted, JellyfinCleanedUp = false, SeerrUpdated = false, QueuedForRetry = !isStructural, RequiresManualFileCleanup = requiresManualFileCleanup, FilePath = filePath, CircuitBreakerTripped = _circuitBreaker.IsTripped };
        }

        bool seerrUpdated = true;
        string seerrError = "Seerr update failed";
        // Keeping the series means its Seerr request stays as it is (new seasons still belong to it).
        var keepsSeries = request.Granularity == DeleteGranularity.AllEpisodesKeepSeries;
        if (resolution.SeerrMediaId.HasValue && !keepsSeries)
        {
            seerrUpdated = await UpdateSeerrAvailabilityAsync(_seerrClient, request.Granularity, resolution.SeerrMediaId.Value);
        }
        else if (resolution.SeerrUnreachable && !keepsSeries)
        {
            seerrUpdated = false;
            seerrError = "Seerr unreachable";
        }

        if (!seerrUpdated)
        {
            var entry = MakeRetryEntry(
                request.JellyfinItemId, itemName, request.Granularity, resolution, seerrError,
                arrStatus: DeleteStepStatus.Succeeded,
                jellyfinStatus: DeleteStepStatus.Succeeded,
                seerrStatus: DeleteStepStatus.Failed,
                seasonNumber: itemInfo?.SeasonNumber,
                episodeNumber: itemInfo?.EpisodeNumber);
            await _retryQueueStore.UpsertAsync(entry);
            _circuitBreaker.RecordFailure();
            await LogAsync(request.JellyfinItemId, itemName, request.Granularity, "SyncedDelete", "Partial", seerrError, requiresManualFileCleanup, filePath, request.PerformedBy);
            return new DeleteOutcome { ArrDeleted = arrDeleted, JellyfinCleanedUp = true, SeerrUpdated = false, QueuedForRetry = true, RequiresManualFileCleanup = requiresManualFileCleanup, FilePath = filePath, CircuitBreakerTripped = _circuitBreaker.IsTripped };
        }

        await LogAsync(request.JellyfinItemId, itemName, request.Granularity, request.Force ? "Forced" : (isUntracked ? "JellyfinCatalogOnly" : "SyncedDelete"), "Success", null, requiresManualFileCleanup, filePath, request.PerformedBy);
        return new DeleteOutcome { ArrDeleted = arrDeleted, JellyfinCleanedUp = true, SeerrUpdated = seerrUpdated, RequiresManualFileCleanup = requiresManualFileCleanup, FilePath = filePath };
    }

    // Ordering (arr → Jellyfin cleanup → Seerr) is preserved on retry, not just on first attempt:
    // each step only runs once the step before it is confirmed succeeded, exactly like
    // ExecuteDeleteAsync itself.
    public async Task<bool> ProcessRetryEntryAsync(RetryQueueEntry entry)
    {
        if (entry.ArrDeleteStatus == DeleteStepStatus.Pending)
        {
            // Nothing was attempted at all (this entry came from an indeterminate result before
            // confirmation completed) — the Jellyfin item is untouched, safe to re-run everything.
            // ExecuteDeleteAsync records its own circuit-breaker outcomes internally, so this
            // branch doesn't need to (unlike the general branch below, which calls arr/Jellyfin/
            // Seerr directly and must record for itself — see the end of this method).
            var outcome = await ExecuteDeleteAsync(new DeleteRequest { JellyfinItemId = entry.JellyfinItemId, Granularity = entry.Granularity });
            // ArrDeleted is correctly false for untracked/force-delete content (Task 8's
            // RequiresManualFileCleanup flag identifies this) — the arr step was never applicable
            // there, not a failure, so it shouldn't gate whether this retry counts as resolved.
            var arrStepOk = outcome.ArrDeleted || outcome.RequiresManualFileCleanup;
            var resolved = arrStepOk && outcome.JellyfinCleanedUp && outcome.SeerrUpdated;

            if (!resolved)
            {
                // ExecuteDeleteAsync already wrote its OWN fresh, granular RetryQueueEntry (new Id,
                // accurate per-step status) if anything failed — RetryQueueStore dedupes by
                // JellyfinItemId, so that write already landed correctly. But the caller
                // (RetryQueueTask) still holds this ORIGINAL entry object, still showing every
                // step as "Pending", and will re-upsert IT with a bumped attempt count on our
                // return — which would clobber the more accurate entry ExecuteDeleteAsync just
                // wrote. Pull the fresh state back onto this entry object so that re-upsert
                // preserves it instead of regressing it back to "everything Pending" (which would
                // otherwise cause every subsequent retry to redo the whole flow from scratch, and
                // — worse — cause an already-correctly-deleted item to be misclassified as
                // "untracked, needs manual cleanup" on the next full re-resolve).
                var freshEntry = await _retryQueueStore.FindByItemIdAsync(entry.JellyfinItemId);
                if (freshEntry != null)
                {
                    entry.ItemDisplayName = freshEntry.ItemDisplayName;
                    entry.ArrDeleteStatus = freshEntry.ArrDeleteStatus;
                    entry.JellyfinCleanupStatus = freshEntry.JellyfinCleanupStatus;
                    entry.SeerrUpdateStatus = freshEntry.SeerrUpdateStatus;
                    entry.ProviderIdType = freshEntry.ProviderIdType;
                    entry.ProviderIdValue = freshEntry.ProviderIdValue;
                    entry.SeasonNumber = freshEntry.SeasonNumber;
                    entry.EpisodeNumber = freshEntry.EpisodeNumber;
                    entry.IsStructuralFailure = freshEntry.IsStructuralFailure;
                    entry.RequiresManualFileCleanup = freshEntry.RequiresManualFileCleanup;
                    entry.FilePath = freshEntry.FilePath;
                }
            }

            return resolved;
        }

        var isSeries = IsTv(entry.Granularity);

        var arrOk = entry.ArrDeleteStatus == DeleteStepStatus.Succeeded;
        if (!arrOk)
        {
            if (!string.IsNullOrEmpty(entry.ProviderIdType) && !string.IsNullOrEmpty(entry.ProviderIdValue))
            {
                // arr's delete call failed previously — re-resolve using the snapshotted provider
                // ID (never the Jellyfin item; this plugin never touches it until arr succeeds).
                var lookup = await _arrClientFactory.GetClient(isSeries).FindByProviderIdAsync(entry.ProviderIdType, entry.ProviderIdValue, isSeries);
                if (lookup.State == ArrTrackingState.ConfirmedNotTracked)
                {
                    arrOk = true; // already gone — counts as success
                }
                else if (lookup.State == ArrTrackingState.Tracked && lookup.InternalId.HasValue)
                {
                    arrOk = await DeleteArrContentAsync(_arrClientFactory.GetClient(isSeries), isSeries, lookup.InternalId.Value, entry.Granularity, entry.SeasonNumber, entry.EpisodeNumber);
                }
            }
            else
            {
                // No provider ID at all — an untracked/force-delete entry; arr never had
                // anything to do here, so this step is vacuously fine.
                arrOk = true;
            }
        }

        var jellyfinOk = entry.JellyfinCleanupStatus == DeleteStepStatus.Succeeded;
        if (arrOk && !jellyfinOk)
        {
            jellyfinOk = _itemAccessor.DeleteItem(entry.JellyfinItemId, out _, out _);
        }

        var seerrOk = entry.SeerrUpdateStatus == DeleteStepStatus.Succeeded;
        if (entry.Granularity == DeleteGranularity.AllEpisodesKeepSeries)
        {
            seerrOk = true; // Seerr is never touched when the series is kept
        }

        if (arrOk && jellyfinOk && !seerrOk)
        {
            // Regression fix: this used to re-derive a Seerr lookup key from entry.ProviderIdType,
            // gated on it equaling "tmdbId" -- but Series/Season/Episode entries always carry
            // "tvdbId" (the *arr*-side provider id; see ResolveAsync), so that check could never
            // match any TV content and this branch was dead code for every series/season/episode
            // retry, silently marking seerrOk=true below without ever calling Seerr. SeerrMediaId
            // is captured once, directly on the entry, at the point resolution first ran (see
            // MakeRetryEntry) -- no need to re-derive anything from a snapshotted provider id.
            if (entry.SeerrMediaId.HasValue)
            {
                seerrOk = await UpdateSeerrAvailabilityAsync(_seerrClient, entry.Granularity, entry.SeerrMediaId.Value);
            }
            else if (entry.SeerrTmdbId.HasValue)
            {
                // Seerr was unreachable during the delete: look the item up now.
                var seerrLookup = await _seerrClient.FindByTmdbIdAsync(entry.SeerrTmdbId.Value, isSeries);
                if (seerrLookup.State == ArrTrackingState.ConfirmedNotTracked)
                {
                    seerrOk = true;
                }
                else if (seerrLookup.State == ArrTrackingState.Tracked && seerrLookup.MediaId.HasValue)
                {
                    entry.SeerrMediaId = seerrLookup.MediaId;
                    seerrOk = await UpdateSeerrAvailabilityAsync(_seerrClient, entry.Granularity, seerrLookup.MediaId.Value);
                }
            }
            else if (entry.ProviderIdType == "tmdbId" && int.TryParse(entry.ProviderIdValue, out var tmdbInt))
            {
                // Movie entries queued before SeerrMediaId existed: look the id up as before.
                var seerrLookup = await _seerrClient.FindByTmdbIdAsync(tmdbInt, isSeries);
                if (seerrLookup.State == ArrTrackingState.ConfirmedNotTracked)
                {
                    seerrOk = true;
                }
                else if (seerrLookup.State == ArrTrackingState.Tracked && seerrLookup.MediaId.HasValue)
                {
                    seerrOk = await UpdateSeerrAvailabilityAsync(_seerrClient, entry.Granularity, seerrLookup.MediaId.Value);
                }
            }
            else
            {
                // No Seerr id was ever resolved (untracked content), or this is a legacy entry
                // persisted before SeerrMediaId existed on the model — nothing further to retry.
                seerrOk = true;
            }
        }

        entry.ArrDeleteStatus = arrOk ? DeleteStepStatus.Succeeded : DeleteStepStatus.Failed;
        entry.JellyfinCleanupStatus = jellyfinOk ? DeleteStepStatus.Succeeded : DeleteStepStatus.Failed;
        entry.SeerrUpdateStatus = seerrOk ? DeleteStepStatus.Succeeded : DeleteStepStatus.Failed;

        var fullyResolved = arrOk && jellyfinOk && seerrOk;

        // This branch calls arr/Jellyfin/Seerr directly (unlike the Pending branch, which
        // delegates to ExecuteDeleteAsync and gets breaker recording for free) — without this,
        // a dependency that only ever fails during retries (never during a first attempt) could
        // never trip the breaker at all.
        if (fullyResolved)
        {
            _circuitBreaker.RecordSuccess();
            // The first attempt logged "Partial"; record that a retry finished the job. Still-failing
            // retries aren't logged each time -- they stay visible in the Retry Queue instead.
            await LogAsync(entry.JellyfinItemId, entry.ItemDisplayName ?? entry.JellyfinItemId.ToString(), entry.Granularity, "Retry", "Success", null, entry.RequiresManualFileCleanup, entry.FilePath);
        }
        else
        {
            _circuitBreaker.RecordFailure();
        }

        return fullyResolved;
    }

    private async Task LogAsync(Guid itemId, string itemName, DeleteGranularity granularity, string action, string outcome, string? error, bool requiresManualFileCleanup, string? filePath, string? performedBy = null)
    {
        await _auditLogStore.AppendAsync(new AuditLogEntry
        {
            Id = Guid.NewGuid(),
            TimestampUtc = DateTime.UtcNow,
            JellyfinItemId = itemId,
            ItemDisplayName = itemName,
            Granularity = granularity,
            Action = action,
            Outcome = outcome,
            ErrorDetail = error,
            RequiresManualFileCleanup = requiresManualFileCleanup,
            FilePath = filePath,
            PerformedBy = performedBy
        });
    }

    // Task 5/6's ArrClient/SeerrClient never surface raw exception text up to the orchestrator
    // today (they collapse failures to an enum/bool), and API keys are header-only, never
    // embedded in a URL a caught exception could echo back (verified by Task 5's
    // ApiKey_IsSentAsHeader_NeverAsQueryString test) — so this is defense-in-depth for a future
    // change to ArrClient/SeerrClient that surfaces raw HTTP exception text here. Resolved via
    // the static Plugin.Instance singleton (the same mechanism ServiceRegistrator already uses
    // to reach configuration/KeyProtector) rather than adding constructor parameters, since
    // DeleteOrchestrator has no other need for plugin configuration. Plugin.Instance is null in
    // unit tests (the real Plugin/BasePlugin is never constructed there), which this tolerates.
    private static string[] GetKnownSecrets()
    {
        var plugin = Plugin.Instance;
        if (plugin?.Configuration == null)
        {
            return Array.Empty<string>();
        }

        var config = plugin.Configuration;
        var keys = new[]
        {
            plugin.KeyProtector.Unprotect(config.RadarrApiKeyEncrypted),
            plugin.KeyProtector.Unprotect(config.SonarrApiKeyEncrypted),
            plugin.KeyProtector.Unprotect(config.SeerrApiKeyEncrypted)
        };

        return Array.FindAll(keys, key => !string.IsNullOrEmpty(key));
    }
}
