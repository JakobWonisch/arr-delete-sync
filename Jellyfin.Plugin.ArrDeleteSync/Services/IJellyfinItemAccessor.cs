using System;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ArrDeleteSync.Models;

namespace Jellyfin.Plugin.ArrDeleteSync.Services;

public interface IJellyfinItemAccessor
{
    JellyfinItemInfo? GetItem(Guid itemId);
    bool DeleteItem(Guid itemId, out bool isStructuralFailure, out string? error);
    string? GetLibraryName(Guid itemId);
    bool SeriesExistsWithTvdbId(string tvdbId);

    // Per-item permission gate mirroring Jellyfin's own DELETE /Items endpoint: delegates to
    // BaseItem.CanDelete(user), which covers admins, the global EnableContentDeletion flag, and
    // per-library EnableContentDeletionFromFolders restrictions in one check.
    bool CanUserDelete(Guid itemId, User user);
}
