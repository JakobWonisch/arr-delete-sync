using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ArrDeleteSync.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public string RadarrUrl { get; set; } = string.Empty;
    public string RadarrApiKeyEncrypted { get; set; } = string.Empty;
    public string SonarrUrl { get; set; } = string.Empty;
    public string SonarrApiKeyEncrypted { get; set; } = string.Empty;
    public string SeerrUrl { get; set; } = string.Empty;
    public string SeerrApiKeyEncrypted { get; set; } = string.Empty;

    // Transient write-only fields: the config page sets these to a freshly-entered
    // plaintext API key when the admin saves settings. Plugin.UpdateConfiguration
    // intercepts the save, encrypts the value into the corresponding *ApiKeyEncrypted
    // field via IApiKeyProtector, and clears these back to empty before the base class
    // persists the configuration to PluginConfiguration.xml — so plaintext never reaches
    // disk. Not intended to ever hold a non-empty value outside of a single save request.
    public string RadarrApiKeyPlaintext { get; set; } = string.Empty;
    public string SonarrApiKeyPlaintext { get; set; } = string.Empty;
    public string SeerrApiKeyPlaintext { get; set; } = string.Empty;
    public int RetryBackoffBaseSeconds { get; set; } = 300;
    public int RetryMaxAttempts { get; set; } = 5;
    public int CircuitBreakerThreshold { get; set; } = 5;
    public int CircuitBreakerWindowMinutes { get; set; } = 15;
    public int AuditLogRetentionDays { get; set; } = 15;

    // Comma-separated library names (e.g. "Discover") to exclude from both the Delete Manager's
    // Movies/TV lists and server-side delete requests. Empty by default -- no exclusions until an
    // admin configures one.
    public string ExcludedLibraryNames { get; set; } = string.Empty;

    // When false (default), only Jellyfin admins may use the plugin's delete endpoints. When true,
    // any authenticated user whose own permissions allow deleting a given item (Jellyfin's
    // EnableContentDeletion flag, optionally restricted per library via
    // EnableContentDeletionFromFolders — enforced per item via BaseItem.CanDelete) may delete
    // through the plugin. Admin-only surfaces (retry queue, audit log, followed-series,
    // stop-following, connection test, breaker reset) stay elevation-gated either way.
    public bool AllowNonAdminDeletion { get; set; } = false;
}
