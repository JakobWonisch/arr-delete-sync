// NOTE: verified via reflection probe against the installed Jellyfin.Common 10.11.11 package —
// MediaBrowser.Common.Api.Policies.RequiresElevation == "RequiresElevation". This is the standard
// policy name used by Jellyfin's own admin-only dashboard endpoints as of 10.11.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.ArrDeleteSync.Models;
using Jellyfin.Plugin.ArrDeleteSync.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ArrDeleteSync.Api;

// Class-level [Authorize] = any authenticated user. The delete-path actions then authorize
// per-item via RequireDeleteAccess (admin, or — when the AllowNonAdminDeletion setting is
// on — any user whose permissions cover the item, via BaseItem.CanDelete, i.e. the same check
// Jellyfin's own DELETE /Items endpoint runs). Admin-only surfaces re-declare RequiresElevation
// at method level.
[ApiController]
[Route("ArrDeleteSync")]
[Authorize]
public class ArrDeleteSyncController : ControllerBase
{
    private readonly IDeleteOrchestrator _orchestrator;
    private readonly IRetryQueueStore _retryQueueStore;
    private readonly IAuditLogStore _auditLogStore;
    private readonly ICircuitBreaker _circuitBreaker;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IUserManager _userManager;
    private readonly IJellyfinItemAccessor _itemAccessor;

    public ArrDeleteSyncController(
        IDeleteOrchestrator orchestrator,
        IRetryQueueStore retryQueueStore,
        IAuditLogStore auditLogStore,
        ICircuitBreaker circuitBreaker,
        IHttpClientFactory httpClientFactory,
        IUserManager userManager,
        IJellyfinItemAccessor itemAccessor)
    {
        _orchestrator = orchestrator;
        _retryQueueStore = retryQueueStore;
        _auditLogStore = auditLogStore;
        _circuitBreaker = circuitBreaker;
        _httpClientFactory = httpClientFactory;
        _userManager = userManager;
        _itemAccessor = itemAccessor;
    }

    // Single choke point for "may this user delete this item through the plugin". Admins always
    // pass (matching the plugin's original RequiresElevation gate). Non-admins pass only when the
    // AllowNonAdminDeletion setting is enabled AND every named item is deletable by them under
    // Jellyfin's own permission model (EnableContentDeletion / EnableContentDeletionFromFolders).
    // Returns the resolved User on success so callers can attribute the action.
    // Return type is ActionResult (not IActionResult) because ActionResult<T>'s implicit
    // conversion only accepts ActionResult — IActionResult would not compile in Resolve's
    // `return error;` path.
    private (User? User, ActionResult? Error) RequireDeleteAccess(IReadOnlyList<Guid> itemIds)
    {
        // Same resolution Jellyfin.Api's own controllers use (RequestHelpers.GetUser):
        // ClaimTypes.NameIdentifier carries the user id (N-format GUID), then IUserManager.
        var idClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = Guid.TryParse(idClaim, out var userId) ? _userManager.GetUserById(userId) : null;
        if (user == null)
        {
            return (null, Unauthorized());
        }

        if (user.HasPermission(PermissionKind.IsAdministrator))
        {
            return (user, null);
        }

        if (Plugin.Instance?.Configuration?.AllowNonAdminDeletion != true)
        {
            return (null, Forbid());
        }

        foreach (var itemId in itemIds)
        {
            if (!_itemAccessor.CanUserDelete(itemId, user))
            {
                return (null, Forbid());
            }
        }

        return (user, null);
    }

    // Serves the standalone Delete Manager page for non-admin users. jellyfin-web's
    // configurationpage route lives inside its admin-gated dashboard app (ConnectionRequired
    // level='admin'), so plugin pages are unreachable for non-admins no matter what auth the
    // page endpoint uses — this route is the only way to give them a UI without a third-party
    // plugin. The HTML is inert markup (no secrets); every data call it makes is separately
    // authorized, so AllowAnonymous here exposes nothing.
    [HttpGet("ui")]
    [AllowAnonymous]
    public ActionResult GetDeleteManagerUi()
    {
        var stream = GetType().Assembly.GetManifestResourceStream(
            $"{typeof(Plugin).Namespace}.Web.deleteManager.html");
        return stream == null ? NotFound() : File(stream, "text/html");
    }

    // The excluded-library names, for the Delete Manager's client-side library filtering. Lives
    // here (not via GET /Plugins/{id}/Configuration) because that endpoint is elevation-gated —
    // non-admin users couldn't resolve the exclusion scope at all. Excluded names aren't secret.
    [HttpGet("library-scope")]
    public ActionResult<IReadOnlyList<string>> GetLibraryScope()
    {
        var names = (Plugin.Instance?.Configuration?.ExcludedLibraryNames ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Ok(names);
    }

    [HttpGet("resolve")]
    public async Task<ActionResult<ResolutionResult>> Resolve([FromQuery] Guid itemId, [FromQuery] DeleteGranularity granularity)
    {
        var (_, error) = RequireDeleteAccess(new[] { itemId });
        if (error != null)
        {
            return error;
        }

        var result = await _orchestrator.ResolveAsync(itemId, granularity);
        return Ok(result);
    }

    [HttpPost("delete")]
    public async Task<ActionResult> Delete([FromBody] DeleteRequest request)
    {
        var (user, error) = RequireDeleteAccess(new[] { request.JellyfinItemId });
        if (error != null)
        {
            return error;
        }

        request.PerformedBy = user?.Username;
        var outcome = await _orchestrator.ExecuteDeleteAsync(request);
        return Ok(outcome);
    }

    // Read-only pre-delete check: which series would be left with no monitored episodes by this
    // batch of season/episode deletes. The Delete Manager uses it to offer a remove-series tickbox.
    [HttpPost("series-impact")]
    public async Task<ActionResult> SeriesImpact([FromBody] DeleteRequest[] requests)
    {
        var itemIds = (requests ?? Array.Empty<DeleteRequest>()).Select(r => r.JellyfinItemId).ToList();
        var (_, error) = RequireDeleteAccess(itemIds);
        if (error != null)
        {
            return error;
        }

        var impacts = await _orchestrator.GetSeriesImpactAsync(requests ?? Array.Empty<DeleteRequest>());
        return Ok(impacts);
    }

    // Used when the user keeps following a series a delete leaves with nothing monitored.
    [HttpPost("keep-following")]
    public async Task<ActionResult> KeepFollowing([FromQuery] Guid seriesItemId)
    {
        var (user, error) = RequireDeleteAccess(new[] { seriesItemId });
        if (error != null)
        {
            return error;
        }

        var ok = await _orchestrator.KeepFollowingAsync(seriesItemId, user?.Username);
        return Ok(new { ok });
    }

    // Monitored Sonarr series with no files and no Jellyfin entry ("followed, no episodes yet").
    [HttpGet("followed-series")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> FollowedSeries()
    {
        return Ok(await _orchestrator.GetFollowedEmptySeriesAsync());
    }

    // Removes a followed series that has no files from Sonarr (and resets its Seerr entry).
    // Admin-only: it operates on an arr record, not a Jellyfin item, so there is nothing
    // BaseItem.CanDelete can scope it to — and it deletes by arr id, which a non-admin could
    // point at any Sonarr series.
    [HttpPost("stop-following")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> StopFollowing([FromQuery] int arrSeriesId)
    {
        return Ok(await _orchestrator.StopFollowingAsync(arrSeriesId));
    }

    [HttpGet("retry-queue")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> GetRetryQueue()
    {
        var entries = await _retryQueueStore.GetAllAsync();
        return Ok(entries);
    }

    [HttpPost("retry-queue/{id}/retry")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> RetryEntry(Guid id)
    {
        var entry = (await _retryQueueStore.GetAllAsync()).FirstOrDefault(e => e.Id == id);
        if (entry == null)
        {
            return NotFound();
        }

        var resolved = await _orchestrator.ProcessRetryEntryAsync(entry);
        if (resolved)
        {
            await _retryQueueStore.RemoveAsync(id);
        }
        else
        {
            var maxAttempts = Plugin.Instance?.Configuration?.RetryMaxAttempts ?? 5;
            RetryBackoffCalculator.RecordFailedAttempt(entry, maxAttempts);
            await _retryQueueStore.UpsertAsync(entry);
        }

        return Ok(new { resolved });
    }

    [HttpPost("retry-queue/{id}/dismiss")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> DismissEntry(Guid id)
    {
        var entry = (await _retryQueueStore.GetAllAsync()).FirstOrDefault(e => e.Id == id);
        if (entry == null)
        {
            return NotFound();
        }

        await _retryQueueStore.RemoveAsync(id);
        await _auditLogStore.AppendAsync(new AuditLogEntry
        {
            Id = Guid.NewGuid(),
            TimestampUtc = DateTime.UtcNow,
            JellyfinItemId = entry.JellyfinItemId,
            ItemDisplayName = "(dismissed retry entry)",
            Granularity = entry.Granularity,
            Action = "Dismissed",
            Outcome = "Partial",
            ErrorDetail = entry.ArrDeleteStatus != DeleteStepStatus.Succeeded
                ? "Dismissed before arr deletion completed — the file was never removed; safe to leave as-is."
                : (entry.JellyfinCleanupStatus != DeleteStepStatus.Succeeded || entry.SeerrUpdateStatus != DeleteStepStatus.Succeeded
                    ? "Dismissed with Jellyfin catalog/Seerr sync still incomplete after arr already deleted the file."
                    : null)
        });

        return Ok(new { dismissed = true });
    }

    public record TestConnectionRequest(string Service, string Url, string ApiKey);

    // Admin-only: probes an arbitrary URL with an arbitrary API key — an open proxy/SSRF vector
    // in non-admin hands.
    [HttpPost("test")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> TestConnection([FromBody] TestConnectionRequest body)
    {
        string testPath = body.Service?.ToLowerInvariant() switch
        {
            "radarr" or "sonarr" => "/api/v3/system/status",
            "seerr" => "/api/v1/settings/main",
            _ => null!
        };

        if (testPath == null)
            return Ok(new { ok = false, message = "Unknown service." });

        var baseUrl = body.Url?.TrimEnd('/') ?? "";
        if (string.IsNullOrEmpty(baseUrl))
            return Ok(new { ok = false, message = "URL is required." });

        if (string.IsNullOrEmpty(body.ApiKey))
            return Ok(new { ok = false, message = "API key is required." });

        try
        {
            var httpClient = _httpClientFactory.CreateClient("ArrDeleteSync-Test");
            httpClient.Timeout = TimeSpan.FromSeconds(10);
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + testPath);
            request.Headers.Add("X-Api-Key", body.ApiKey);
            using var response = await httpClient.SendAsync(request);
            return response.IsSuccessStatusCode
                ? Ok(new { ok = true, message = $"Connected ({(int)response.StatusCode})" })
                : Ok(new { ok = false, message = $"HTTP {(int)response.StatusCode}" });
        }
        catch (TaskCanceledException)
        {
            return Ok(new { ok = false, message = "Connection timed out." });
        }
        catch (Exception ex)
        {
            return Ok(new { ok = false, message = ex.Message });
        }
    }

    [HttpGet("audit-log")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> GetAuditLog()
    {
        var entries = await _auditLogStore.GetAllAsync();
        return Ok(entries);
    }

    [HttpPost("circuit-breaker/reset")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<ActionResult> ResetCircuitBreaker()
    {
        _circuitBreaker.Reset();
        return Task.FromResult<ActionResult>(Ok());
    }

    // Read-only tripped flag the Delete Manager checks on page load — safe for any
    // authenticated user (the delete banner needs it even when deleters are non-admin).
    [HttpGet("circuit-breaker/status")]
    public ActionResult GetCircuitBreakerStatus()
    {
        return Ok(new { IsTripped = _circuitBreaker.IsTripped });
    }
}
