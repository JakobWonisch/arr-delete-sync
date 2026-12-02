using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.ArrDeleteSync.Api;
using Jellyfin.Plugin.ArrDeleteSync.Configuration;
using Jellyfin.Plugin.ArrDeleteSync.Models;
using Jellyfin.Plugin.ArrDeleteSync.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ArrDeleteSync.Tests.Api;

// All tests that touch Plugin.Instance (the toggle-on cases construct a real Plugin, and
// PluginTests does the same) share the "PluginInstance" collection so xUnit never runs them
// concurrently — the singleton would otherwise race between test classes.
[Collection("PluginInstance")]
public class ArrDeleteSyncControllerTests
{
    private static ArrDeleteSyncController MakeController(
        out Mock<IDeleteOrchestrator> orchestrator,
        out Mock<IRetryQueueStore> queue,
        out Mock<IAuditLogStore> audit,
        out Mock<ICircuitBreaker> breaker,
        out Mock<IUserManager> userManager,
        out Mock<IJellyfinItemAccessor> itemAccessor)
    {
        orchestrator = new Mock<IDeleteOrchestrator>();
        queue = new Mock<IRetryQueueStore>();
        audit = new Mock<IAuditLogStore>();
        breaker = new Mock<ICircuitBreaker>();
        userManager = new Mock<IUserManager>();
        itemAccessor = new Mock<IJellyfinItemAccessor>();
        var controller = new ArrDeleteSyncController(
            orchestrator.Object, queue.Object, audit.Object, breaker.Object,
            new Mock<IHttpClientFactory>().Object,
            userManager.Object, itemAccessor.Object);
        // ControllerContext (and therefore User/Request) must exist for RequireDeleteAccessAsync.
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static User MakeUser(string username, bool isAdmin)
    {
        var user = new User(username, "auth-provider", "password-reset-provider");
        user.SetPermission(PermissionKind.IsAdministrator, isAdmin);
        return user;
    }

    // Sets the ClaimsPrincipal the way Jellyfin's auth middleware does — the user id goes in
    // ClaimTypes.NameIdentifier (N-format GUID) — and points IUserManager at the same entity.
    private static void AuthenticateAs(ArrDeleteSyncController controller, Mock<IUserManager> userManager, User? user)
    {
        controller.ControllerContext.HttpContext.User = user == null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("N")) }));
        userManager.Setup(m => m.GetUserById(It.IsAny<Guid>())).Returns(user);
    }

    // Endpoints that must stay admin-only regardless of the AllowNonAdminDeletion setting —
    // shared state (retry queue), global history (audit log), arr-record operations with no
    // Jellyfin item to scope (followed/stop-following), the SSRF-prone test endpoint, and the
    // breaker reset.
    [Theory]
    [InlineData(nameof(ArrDeleteSyncController.GetRetryQueue))]
    [InlineData(nameof(ArrDeleteSyncController.RetryEntry))]
    [InlineData(nameof(ArrDeleteSyncController.DismissEntry))]
    [InlineData(nameof(ArrDeleteSyncController.GetAuditLog))]
    [InlineData(nameof(ArrDeleteSyncController.ResetCircuitBreaker))]
    [InlineData(nameof(ArrDeleteSyncController.TestConnection))]
    [InlineData(nameof(ArrDeleteSyncController.FollowedSeries))]
    [InlineData(nameof(ArrDeleteSyncController.StopFollowing))]
    public void AdminOnlyActions_RequireElevation(string methodName)
    {
        var method = typeof(ArrDeleteSyncController).GetMethod(methodName);
        Assert.NotNull(method);

        var hasElevation = method!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>()
            .Any(a => a.Policy == "RequiresElevation");

        Assert.True(hasElevation, $"{methodName} lost its admin gate");
    }

    // The delete-path endpoints deliberately carry no RequiresElevation — per-item authorization
    // happens inside each action via RequireDeleteAccessAsync (admin, or non-admin + the
    // AllowNonAdminDeletion setting + item.CanDelete(user)). RequiresElevation on any of these
    // would re-break non-admin deleters.
    [Theory]
    [InlineData(nameof(ArrDeleteSyncController.Resolve))]
    [InlineData(nameof(ArrDeleteSyncController.Delete))]
    [InlineData(nameof(ArrDeleteSyncController.SeriesImpact))]
    [InlineData(nameof(ArrDeleteSyncController.KeepFollowing))]
    [InlineData(nameof(ArrDeleteSyncController.GetCircuitBreakerStatus))]
    [InlineData(nameof(ArrDeleteSyncController.GetLibraryScope))]
    [InlineData(nameof(ArrDeleteSyncController.GetDeleteManagerUi))]
    public void DeletePathActions_DoNotRequireElevation(string methodName)
    {
        var method = typeof(ArrDeleteSyncController).GetMethod(methodName);
        Assert.NotNull(method);

        var methodHasElevation = method!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>()
            .Any(a => a.Policy == "RequiresElevation");
        var classHasElevation = typeof(ArrDeleteSyncController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>()
            .Any(a => a.Policy == "RequiresElevation");

        Assert.False(methodHasElevation || classHasElevation, $"{methodName} is still admin-gated");
    }

    [Fact]
    public async Task Delete_ReturnsOkWithOutcome_OnSuccess()
    {
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("admin", isAdmin: true));
        orchestrator.Setup(o => o.ExecuteDeleteAsync(It.IsAny<DeleteRequest>()))
            .ReturnsAsync(new DeleteOutcome { ArrDeleted = true, JellyfinCleanedUp = true, SeerrUpdated = true });

        var result = await controller.Delete(new DeleteRequest { JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie });

        var okResult = Assert.IsType<OkObjectResult>(result);
        var outcome = Assert.IsType<DeleteOutcome>(okResult.Value);
        Assert.True(outcome.ArrDeleted);
    }

    [Fact]
    public async Task Delete_AttributesRequest_ToAuthenticatedUser()
    {
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("admin", isAdmin: true));
        DeleteRequest? captured = null;
        orchestrator.Setup(o => o.ExecuteDeleteAsync(It.IsAny<DeleteRequest>()))
            .Callback<DeleteRequest>(r => captured = r)
            .ReturnsAsync(new DeleteOutcome { ArrDeleted = true, JellyfinCleanedUp = true, SeerrUpdated = true });

        // A spoofed client-supplied PerformedBy must be replaced, never trusted.
        var request = new DeleteRequest { JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie, PerformedBy = "spoofed" };
        await controller.Delete(request);

        Assert.NotNull(captured);
        Assert.Equal("admin", captured!.PerformedBy);
    }

    [Fact]
    public async Task Delete_ForbidsNonAdmin_WhenNonAdminDeletionDisabled()
    {
        // Plugin.Instance is null in this test host unless a test creates one — the
        // AllowNonAdminDeletion setting therefore resolves to its default (false).
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("user", isAdmin: false));

        var result = await controller.Delete(new DeleteRequest { JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie });

        Assert.IsType<ForbidResult>(result);
        orchestrator.Verify(o => o.ExecuteDeleteAsync(It.IsAny<DeleteRequest>()), Times.Never);
    }

    [Fact]
    public async Task Delete_ForbidsNonAdmin_WhenItemNotDeletableByUser()
    {
        using var pluginScope = new PluginInstanceScope(new PluginConfiguration { AllowNonAdminDeletion = true });
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out var itemAccessor);
        var user = MakeUser("user", isAdmin: false);
        AuthenticateAs(controller, userManager, user);
        var itemId = Guid.NewGuid();
        itemAccessor.Setup(a => a.CanUserDelete(itemId, user)).Returns(false);

        var result = await controller.Delete(new DeleteRequest { JellyfinItemId = itemId, Granularity = DeleteGranularity.Movie });

        Assert.IsType<ForbidResult>(result);
        orchestrator.Verify(o => o.ExecuteDeleteAsync(It.IsAny<DeleteRequest>()), Times.Never);
    }

    [Fact]
    public async Task Delete_AllowsNonAdmin_WhenEnabledAndItemDeletable()
    {
        using var pluginScope = new PluginInstanceScope(new PluginConfiguration { AllowNonAdminDeletion = true });
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out var itemAccessor);
        var user = MakeUser("user", isAdmin: false);
        AuthenticateAs(controller, userManager, user);
        var itemId = Guid.NewGuid();
        itemAccessor.Setup(a => a.CanUserDelete(itemId, user)).Returns(true);
        orchestrator.Setup(o => o.ExecuteDeleteAsync(It.IsAny<DeleteRequest>()))
            .ReturnsAsync(new DeleteOutcome { ArrDeleted = true, JellyfinCleanedUp = true, SeerrUpdated = true });

        var result = await controller.Delete(new DeleteRequest { JellyfinItemId = itemId, Granularity = DeleteGranularity.Movie });

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Delete_ReturnsUnauthorized_WhenNoUserResolved()
    {
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, null);

        var result = await controller.Delete(new DeleteRequest { JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie });

        Assert.IsType<UnauthorizedResult>(result);
        orchestrator.Verify(o => o.ExecuteDeleteAsync(It.IsAny<DeleteRequest>()), Times.Never);
    }

    [Fact]
    public async Task Resolve_ForbidsNonAdmin_WhenNonAdminDeletionDisabled()
    {
        var controller = MakeController(out _, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("user", isAdmin: false));

        var result = await controller.Resolve(Guid.NewGuid(), DeleteGranularity.Movie);

        Assert.IsType<ForbidResult>(result.Result!);
    }

    [Fact]
    public async Task SeriesImpact_ForbidsNonAdmin()
    {
        var controller = MakeController(out _, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("user", isAdmin: false));

        var result = await controller.SeriesImpact(new[] { new DeleteRequest { JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Season } });

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task SeriesImpact_ReturnsOrchestratorResult()
    {
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("admin", isAdmin: true));
        var seriesId = Guid.NewGuid();
        var impacts = new[] { new SeriesImpact { SeriesItemId = seriesId, SeriesName = "FROM", Ended = true, ItemIds = new() { Guid.NewGuid() } } };
        orchestrator.Setup(o => o.GetSeriesImpactAsync(It.IsAny<System.Collections.Generic.IReadOnlyList<DeleteRequest>>())).ReturnsAsync(impacts);

        var result = await controller.SeriesImpact(new[] { new DeleteRequest { JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Season } });

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Same(impacts, ok.Value);
    }

    [Fact]
    public async Task KeepFollowing_ForbidsNonAdmin()
    {
        var controller = MakeController(out _, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("user", isAdmin: false));

        var result = await controller.KeepFollowing(Guid.NewGuid());

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task KeepFollowing_PassesUsername_ToOrchestrator()
    {
        var controller = MakeController(out var orchestrator, out _, out _, out _, out var userManager, out _);
        AuthenticateAs(controller, userManager, MakeUser("admin", isAdmin: true));
        orchestrator.Setup(o => o.KeepFollowingAsync(It.IsAny<Guid>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        var result = await controller.KeepFollowing(Guid.NewGuid());

        Assert.IsType<OkObjectResult>(result);
        orchestrator.Verify(o => o.KeepFollowingAsync(It.IsAny<Guid>(), "admin"), Times.Once);
    }

    [Fact]
    public void GetLibraryScope_ReturnsEmpty_WhenNoPluginInstance()
    {
        var controller = MakeController(out _, out _, out _, out _, out _, out _);

        var result = controller.GetLibraryScope();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Empty(Assert.IsAssignableFrom<System.Collections.Generic.IReadOnlyList<string>>(ok.Value!));
    }

    [Fact]
    public void GetLibraryScope_ReturnsConfiguredExcludedNames()
    {
        using var pluginScope = new PluginInstanceScope(new PluginConfiguration { ExcludedLibraryNames = "Discover, Test" });
        var controller = MakeController(out _, out _, out _, out _, out _, out _);

        var result = controller.GetLibraryScope();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(new[] { "Discover", "Test" }, ok.Value);
    }

    [Fact]
    public void GetDeleteManagerUi_ServesEmbeddedHtml()
    {
        var controller = MakeController(out _, out _, out _, out _, out _, out _);

        var result = controller.GetDeleteManagerUi();

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("text/html", file.ContentType);
        file.FileStream.Dispose();
    }

    [Fact]
    public async Task DismissEntry_RemovesFromQueue_AndAuditLogs()
    {
        var entryId = Guid.NewGuid();
        var controller = MakeController(out _, out var queue, out var audit, out _, out _, out _);
        queue.Setup(q => q.GetAllAsync()).ReturnsAsync(new[] { new RetryQueueEntry
        {
            Id = entryId, JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie,
            ArrDeleteStatus = DeleteStepStatus.Succeeded, JellyfinCleanupStatus = DeleteStepStatus.Failed,
            NextRetryAtUtc = DateTime.UtcNow
        }});

        var result = await controller.DismissEntry(entryId);

        // Must be a real JSON body, not a bare 200 -- the Delete Manager UI's fetchJson() forces
        // dataType: "json" on every call, and jQuery throws a client-side "unexpected end of
        // data" parse error trying to JSON.parse an empty response body, even though the dismiss
        // itself succeeded server-side. Reproduced live: clicking "Give up" threw exactly that
        // error and the UI never refreshed to reflect the removal.
        Assert.IsType<OkObjectResult>(result);
        queue.Verify(q => q.RemoveAsync(entryId), Times.Once);
        audit.Verify(a => a.AppendAsync(It.Is<AuditLogEntry>(e => e.Action == "Dismissed")), Times.Once);
    }

    [Fact]
    public async Task RetryEntry_AppliesExponentialBackoff_OnFailure()
    {
        var entryId = Guid.NewGuid();
        var controller = MakeController(out var orchestrator, out var queue, out _, out _, out _, out _);
        queue.Setup(q => q.GetAllAsync()).ReturnsAsync(new[] { new RetryQueueEntry
        {
            Id = entryId, JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie,
            ArrDeleteStatus = DeleteStepStatus.Succeeded, JellyfinCleanupStatus = DeleteStepStatus.Failed,
            AttemptCount = 0,
            NextRetryAtUtc = DateTime.UtcNow
        }});
        orchestrator.Setup(o => o.ProcessRetryEntryAsync(It.IsAny<RetryQueueEntry>())).ReturnsAsync(false);

        var beforeCall = DateTime.UtcNow;
        var result = await controller.RetryEntry(entryId);

        Assert.IsType<OkObjectResult>(result);
        queue.Verify(q => q.UpsertAsync(It.Is<RetryQueueEntry>(e =>
            e.Id == entryId &&
            e.AttemptCount == 1 &&
            e.NextRetryAtUtc > beforeCall)), Times.Once);
        queue.Verify(q => q.RemoveAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task RetryEntry_FlagsMaxAttemptsExceeded_WhenFallbackLimitReached()
    {
        // Plugin.Instance is null in this test host, so the controller falls back to its
        // documented default of 5 -- AttemptCount=4 means this failure is the 5th.
        var entryId = Guid.NewGuid();
        var controller = MakeController(out var orchestrator, out var queue, out _, out _, out _, out _);
        queue.Setup(q => q.GetAllAsync()).ReturnsAsync(new[] { new RetryQueueEntry
        {
            Id = entryId, JellyfinItemId = Guid.NewGuid(), Granularity = DeleteGranularity.Movie,
            ArrDeleteStatus = DeleteStepStatus.Succeeded, JellyfinCleanupStatus = DeleteStepStatus.Failed,
            AttemptCount = 4,
            NextRetryAtUtc = DateTime.UtcNow
        }});
        orchestrator.Setup(o => o.ProcessRetryEntryAsync(It.IsAny<RetryQueueEntry>())).ReturnsAsync(false);

        var result = await controller.RetryEntry(entryId);

        Assert.IsType<OkObjectResult>(result);
        queue.Verify(q => q.UpsertAsync(It.Is<RetryQueueEntry>(e =>
            e.Id == entryId &&
            e.AttemptCount == 5 &&
            e.MaxAttemptsExceeded &&
            e.NextRetryAtUtc == DateTime.MaxValue)), Times.Once);
    }

    [Fact]
    public async Task ResetCircuitBreaker_CallsReset()
    {
        var controller = MakeController(out _, out _, out _, out var breaker, out _, out _);

        var result = await controller.ResetCircuitBreaker();

        Assert.IsType<OkResult>(result);
        breaker.Verify(b => b.Reset(), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetCircuitBreakerStatus_ReturnsCurrentIsTrippedValue(bool isTripped)
    {
        var controller = MakeController(out _, out _, out _, out var breaker, out _, out _);
        breaker.Setup(b => b.IsTripped).Returns(isTripped);

        var result = controller.GetCircuitBreakerStatus();

        var okResult = Assert.IsType<OkObjectResult>(result);
        var isTrippedProperty = okResult.Value!.GetType().GetProperty("IsTripped");
        Assert.NotNull(isTrippedProperty);
        Assert.Equal(isTripped, isTrippedProperty.GetValue(okResult.Value));
    }

    // Sets Plugin.Instance to a real Plugin carrying the given configuration for the duration
    // of the test, restoring the previous singleton (usually null) on dispose.
    private sealed class PluginInstanceScope : IDisposable
    {
        private readonly Plugin? _previous;
        private readonly string _dataPath;

        public PluginInstanceScope(PluginConfiguration config)
        {
            _previous = Plugin.Instance;
            _dataPath = Path.Combine(Path.GetTempPath(), "arrdeletesync-ctrltests-" + Guid.NewGuid());
            Directory.CreateDirectory(_dataPath);

            var applicationPaths = new Mock<IApplicationPaths>();
            applicationPaths.Setup(p => p.DataPath).Returns(_dataPath);
            applicationPaths.Setup(p => p.PluginConfigurationsPath).Returns(_dataPath);
            applicationPaths.Setup(p => p.PluginsPath).Returns(_dataPath);

            var plugin = new Plugin(applicationPaths.Object, new Mock<IXmlSerializer>(MockBehavior.Loose).Object);
            plugin.UpdateConfiguration(config);
        }

        public void Dispose()
        {
            Plugin.SetInstance(_previous);
            try
            {
                Directory.Delete(_dataPath, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
