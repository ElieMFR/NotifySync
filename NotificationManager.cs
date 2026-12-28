using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace NotifySync
{
    /// <summary>
    /// Manages notifications and their persistence in SQLite.
    /// </summary>
    public sealed class NotificationManager : IDisposable
    {
        private const int DatabaseCategoryLimit = 100;
        private const int GlobalRetentionLimit = 2000;

        /// <summary>
        /// A removed folder counts as a move candidate if it disappeared during the scan that is
        /// still running, or within the last few minutes, and never beyond the hard cap.
        /// <para>
        /// The scan boundary is the honest bound — both halves of a move happen inside one scan,
        /// however long that scan takes on a multi-terabyte library. The few minutes cover the
        /// case where the two libraries are scanned in SEPARATE runs, which the scan boundary
        /// alone would cut between. The cap is a safety net: if the end-of-scan hook never fires,
        /// records must still expire, because the failure that matters is not missing a move —
        /// that shows one card too many — but swallowing a genuine addition in silence.
        /// </para>
        /// </summary>
        private const int MovedFolderWindowMinutes = 5;

        /// <summary>
        /// Upper bound on a move candidate's age, whatever the scan boundary says.
        /// </summary>
        private const int MovedFolderCapHours = 24;

        /// <summary>
        /// Stored in a collection's snapshot next to its members, to tell "scanned, and empty"
        /// apart from "never scanned". Cannot collide with a member, whose id is a GUID.
        /// </summary>
        private const string CollectionScannedMarker = "#scanned";

        private readonly ILibraryManager _libraryManager;
        private readonly IUserDataManager _userDataManager;
        private readonly ILogger<NotificationManager> _logger;
        private readonly IUserManager _userManager;
        private readonly string _jsonPath;
        private readonly string _clearedPath;
        private readonly NotificationDatabase _db;
        private readonly ConcurrentDictionary<string, long> _userClearedCache = new ();
        private readonly object _clearedLock = new ();
        private readonly ConcurrentQueue<BaseItem> _eventBuffer = new ();
        private readonly Timer _bufferProcessTimer;
        private readonly ReaderWriterLockSlim _dataLock = new ();
        private readonly CancellationTokenSource _disposeCts = new ();

        private readonly ConcurrentDictionary<string, long> _userStateVersion = new ();

        /// <summary>
        /// Notifications that left with their item a moment ago, with every user's state, keyed by
        /// that item's id. Moving a title to another library makes Jellyfin remove the old copy and
        /// add a new one under a new id: when the new copy arrives, the notification follows it
        /// instead of being lost. Memory only — a move that spans a restart is not followed.
        /// </summary>
        private readonly ConcurrentDictionary<string, (NotificationItem Notification, IReadOnlyList<NotificationUserState> States, DateTime RemovedAtUtc)> _movedAway = new (StringComparer.Ordinal);

        /// <summary>
        /// Notifications that have just followed their title, and when. The rest of that move's
        /// removals — the episode, the season, the series folder — must not take them for copies
        /// to drop.
        /// </summary>
        private readonly ConcurrentDictionary<string, DateTime> _followedMove = new (StringComparer.Ordinal);

        /// <summary>
        /// When each notification first reached the list in this session. The bell holds a title
        /// back while Jellyfin is still identifying it, a few minutes at most, counted from here:
        /// the item's own date is its file's creation time, often older than the scan that finds
        /// it, and counting from that one released half-scanned titles at once.
        /// </summary>
        private readonly ConcurrentDictionary<string, DateTime> _firstSeen = new (StringComparer.Ordinal);
        private int _isClearedDirty;
        private List<NotificationItem> _notifications = new List<NotificationItem>();
        private long _versionCounter = DateTime.UtcNow.Ticks;
        private int _isProcessingBuffer;
        private int _isDisposed;
        private long _lastPurgeTicks;
        private long _lastScanCompletedTicks;

        /// <summary>
        /// Initializes a new instance of the <see cref="NotificationManager"/> class.
        /// </summary>
        /// <param name="libraryManager">The library manager.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="userDataManager">The user data manager.</param>
        /// <param name="userManager">The user manager.</param>
        public NotificationManager(ILibraryManager libraryManager, ILogger<NotificationManager> logger, IUserDataManager userDataManager, IUserManager userManager)
        {
            _userManager = userManager;
            _libraryManager = libraryManager;
            _logger = logger;
            _userDataManager = userDataManager;

            // Stable data path to avoid losing data when plugin version (folder name) changes
            var stableDataPath = Plugin.Instance!.PluginDataFolderPath;
            Directory.CreateDirectory(stableDataPath);

            _jsonPath = Path.Combine(stableDataPath, "notifications.json");
            _clearedPath = Path.Combine(stableDataPath, "users_cleared.json");
            _logger.LogDebug("NotifySync: Data paths — DataPath={Path}, ClearedPath={ClearedPath}.", stableDataPath, _clearedPath);

            _db = new NotificationDatabase(stableDataPath, _logger);
            LoadUserCleared();
            Instance = this;

            LoadAndMigrate();

            _bufferProcessTimer = new Timer(ProcessBuffer, null, 2000, Timeout.Infinite);

            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _libraryManager.ItemUpdated += OnItemUpdated;
            _userDataManager.UserDataSaved += OnUserDataSaved;
            _userManager.OnUserUpdated += OnUserUpdated;
        }

        /// <summary>
        /// Gets the singleton instance.
        /// </summary>
        public static NotificationManager? Instance { get; private set; }

        /// <summary>
        /// Gets the notification database.
        /// </summary>
        public NotificationDatabase Db => _db;

        /// <summary>
        /// Triggers a manual history scan.
        /// </summary>
        /// <param name="progress">The progress object.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void ManualHistoryScan(IProgress<double> progress, CancellationToken cancellationToken)
        {
            PopulateInitialHistory(progress, cancellationToken);
        }

        /// <summary>
        /// Gets the current version hash, optionally including per-user state version.
        /// </summary>
        /// <param name="normalizedUserId">The normalized user ID to include user-specific state, or null for global only.</param>
        /// <returns>A string representation of the version.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string GetVersionHash(string? normalizedUserId = null)
        {
            var global = Interlocked.Read(ref _versionCounter).ToString(CultureInfo.InvariantCulture);
            if (normalizedUserId != null && _userStateVersion.TryGetValue(normalizedUserId, out var userVer))
            {
                return global + "_" + userVer.ToString(CultureInfo.InvariantCulture);
            }

            return global;
        }

        /// <summary>
        /// Increments the user-specific state version (called after MarkRead/Dismiss).
        /// </summary>
        /// <param name="normalizedUserId">The normalized user identifier.</param>
        public void IncrementUserStateVersion(string normalizedUserId)
        {
            _userStateVersion.AddOrUpdate(normalizedUserId, 1, (_, v) => v + 1);
        }

        /// <summary>
        /// Called when the plugin configuration is saved. What the bell shows depends on it — the
        /// quota per category, the order of the filters — while every cached view is keyed on the
        /// notifications alone, so a save used to reach the bell only once the library next
        /// changed. Moving the version on makes it reach every user at their next refresh.
        /// </summary>
        public void OnConfigurationChanged()
        {
            Interlocked.Increment(ref _versionCounter);
        }

        // An account's rights (the libraries it may see, its parental rating) decide which cards
        // it gets, while the cached view is keyed on the notifications alone: without this, a
        // change made in the dashboard reached the bell only once a library next changed.
        private void OnUserUpdated(object? sender, Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User> e)
        {
            OnConfigurationChanged();
        }

        /// <summary>
        /// Returns the IDs of the notifications held for the given item or series IDs (without
        /// cloning). Used by the read and dismiss endpoints: an unknown ID gives nothing.
        /// </summary>
        /// <param name="itemIds">The item IDs or series IDs to match.</param>
        /// <returns>A list of matching notification IDs.</returns>
        public IReadOnlyList<string> ResolveNotificationIds(IEnumerable<string> itemIds)
        {
            try
            {
                _dataLock.EnterReadLock();
                return NotificationIdRules.Resolve(_notifications, itemIds);
            }
            finally
            {
                if (_dataLock.IsReadLockHeld)
                {
                    _dataLock.ExitReadLock();
                }
            }
        }

        /// <summary>
        /// When a notification first reached the list in this session, or null for one loaded from
        /// the database at startup.
        /// </summary>
        /// <param name="notificationId">The notification.</param>
        /// <returns>The moment, in UTC, or null.</returns>
        public DateTime? FirstSeen(string notificationId)
            => _firstSeen.TryGetValue(notificationId, out var at) ? at : null;

        /// <summary>
        /// True when at least one notification was created, or first reached the list, after the
        /// given moment.
        /// <para>
        /// Answers the only question the "not modified" path needs, without the copy that
        /// <see cref="GetRecentNotifications"/> makes: that call sits before the 304 shortcut and
        /// would allocate a snapshot of the whole list on every poll, only to answer yes or no.
        /// </para>
        /// </summary>
        /// <param name="cutoffUtc">The moment to compare against, in UTC.</param>
        /// <returns><c>true</c> when something is newer.</returns>
        public bool HasNotificationNewerThan(DateTime cutoffUtc)
        {
            try
            {
                _dataLock.EnterReadLock();
                foreach (var n in _notifications)
                {
                    if (n.DateCreated.ToUniversalTime() > cutoffUtc)
                    {
                        return true;
                    }
                }

                foreach (var seen in _firstSeen)
                {
                    if (seen.Value > cutoffUtc)
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                if (_dataLock.IsReadLockHeld)
                {
                    _dataLock.ExitReadLock();
                }
            }
        }

        /// <summary>
        /// Returns all recent notifications as read-only references (no cloning).
        /// Callers that need mutable copies should clone only the items they keep.
        /// </summary>
        /// <returns>A snapshot list of notification item references.</returns>
        public IReadOnlyList<NotificationItem> GetRecentNotifications()
        {
            try
            {
                _dataLock.EnterReadLock();
                return _notifications.ToList();
            }
            finally
            {
                if (_dataLock.IsReadLockHeld)
                {
                    _dataLock.ExitReadLock();
                }
            }
        }

        /// <summary>
        /// Gets the cleared timestamp for a user.
        /// </summary>
        /// <param name="userId">The user unique identifier.</param>
        /// <returns>The ticks until which notifications are cleared.</returns>
        public long GetUserCleared(string userId)
        {
            var normalized = NormalizeUserId(userId);
            return _userClearedCache.TryGetValue(normalized, out var ts) ? ts : 0;
        }

        /// <summary>
        /// Sets the cleared timestamp for a user and persists it.
        /// </summary>
        /// <param name="userId">The user unique identifier.</param>
        /// <param name="timestamp">The ticks timestamp to set.</param>
        public void SetUserCleared(string userId, long timestamp)
        {
            var normalized = NormalizeUserId(userId);
            _userClearedCache[normalized] = timestamp;
            Interlocked.Exchange(ref _isClearedDirty, 1);
            SaveUserCleared();
            _logger.LogDebug("NotifySync: User {User} cleared until {Ts}.", normalized, timestamp);
        }

        private string NormalizeUserId(string userId) => IdHelper.NormalizeId(userId);

        /// <summary>
        /// Returns null for an unusable item reference — an empty/all-zeros GUID.
        /// During a library scan Jellyfin creates episodes before linking them to their
        /// series, so <c>Episode.SeriesId</c> can still be <see cref="Guid.Empty"/>;
        /// <c>ToString()</c> then yields "00000000-0000-0000-0000-000000000000", a
        /// NON-empty string that passes IsNullOrEmpty checks and reaches
        /// <c>GetItemById</c>, which rejects an empty GUID with ArgumentException.
        /// Storing it also made every such episode share one bogus series group.
        /// </summary>
        private static string? UsableIdOrNull(string? id)
            => (!string.IsNullOrEmpty(id) && Guid.TryParse(id, out var g) && g != Guid.Empty) ? id : null;

        /// <summary>
        /// Called by <see cref="LibraryScanCompletedTask"/> when Jellyfin has finished validating
        /// the media library. Everything removed before this point belongs to a finished scan and
        /// stops being a move candidate, except for the few minutes of grace that cover libraries
        /// scanned in separate runs.
        /// </summary>
        public void OnLibraryScanCompleted()
        {
            Interlocked.Exchange(ref _lastScanCompletedTicks, DateTime.UtcNow.Ticks);
            _logger.LogDebug("NotifySync: library scan finished — move candidates recorded before it expire now.");
        }

        /// <summary>
        /// The oldest removal still eligible for move detection: the start of the scan in
        /// progress (i.e. the end of the previous one), widened to a few minutes so a move split
        /// across two separate scans is still caught, and never older than the hard cap.
        /// </summary>
        /// <returns>The cutoff, in UTC.</returns>
        private DateTime MoveCandidateCutoffUtc()
        {
            var now = DateTime.UtcNow;
            var grace = now.AddMinutes(-MovedFolderWindowMinutes);

            long scanTicks = Interlocked.Read(ref _lastScanCompletedTicks);
            if (scanTicks == 0)
            {
                // No end-of-scan ever observed. Stay on the narrow rule rather than widening to
                // the cap: a hook that never fires must not quietly make the plugin more willing
                // to swallow genuine additions.
                return grace;
            }

            var sinceScan = new DateTime(scanTicks, DateTimeKind.Utc);
            var cutoff = sinceScan < grace ? sinceScan : grace;
            var cap = now.AddHours(-MovedFolderCapHours);
            return cutoff < cap ? cap : cutoff;
        }

        /// <summary>
        /// Returns the most recent matching deleted record (or null) when DeletedItems
        /// tracking is enabled. Used by both <see cref="ProcessBuffer"/> (new-item path)
        /// and <see cref="OnItemUpdated"/> (metadata-refresh recovery) so ClassifyUpgrade
        /// can compare the new file against the path of the file that was just deleted.
        /// </summary>
        private DeletedItemRecord? TryGetDeletedMatchRecord(string name, string type, int? year, string? seriesName, int? indexNumber, int? parentIndexNumber, string? filePath = null)
        {
            if (Plugin.Instance?.Configuration?.EnableDeletedTracking != true)
            {
                return null;
            }

            return _db.TryGetDeletedMatch(name, type, year, seriesName, indexNumber, parentIndexNumber, filePath);
        }

        /// <summary>
        /// Takes back the notification a moved title had before the move, from those that left a
        /// moment ago with their item: by the removed item's id when the deletion log names it,
        /// otherwise by the file itself. A notification follows its title once.
        /// </summary>
        /// <param name="current">The notification of the copy that arrived elsewhere.</param>
        /// <param name="removedItemId">The id of the copy that left, when known.</param>
        /// <returns>The old notification and its users' states, or null when the title was not in the bell.</returns>
        private (NotificationItem Notification, IReadOnlyList<NotificationUserState> States)? TakeMovedAway(NotificationItem current, string? removedItemId)
        {
            var cutoff = MoveCandidateCutoffUtc();
            foreach (var kvp in _movedAway)
            {
                if (kvp.Value.RemovedAtUtc < cutoff)
                {
                    _movedAway.TryRemove(kvp.Key, out _);
                }
            }

            if (removedItemId != null
                && _movedAway.TryGetValue(removedItemId, out var named)
                && MediaChangeDetector.IsSameTitleMoved(named.Notification, current)
                && _movedAway.TryRemove(removedItemId, out var taken))
            {
                return (taken.Notification, taken.States);
            }

            foreach (var kvp in _movedAway)
            {
                if (MediaChangeDetector.IsSameTitleMoved(kvp.Value.Notification, current)
                    && _movedAway.TryRemove(kvp.Key, out var found))
                {
                    return (found.Notification, found.States);
                }
            }

            return null;
        }

        /// <summary>
        /// Takes back the notification of a file that has just been replaced by another.
        /// </summary>
        /// <param name="removedItemId">The id of the item that left.</param>
        /// <returns>The old notification and its users' states, or null when it was not in the bell.</returns>
        private (NotificationItem Notification, IReadOnlyList<NotificationUserState> States)? TakeReplaced(string removedItemId)
            => _movedAway.TryRemove(removedItemId, out var taken) && taken.RemovedAtUtc >= MoveCandidateCutoffUtc()
                ? (taken.Notification, taken.States)
                : null;

        /// <summary>
        /// The notification a title left behind in a folder Jellyfin reported gone without the
        /// files in it: still in the list, pointing at an item that no longer exists.
        /// </summary>
        /// <param name="current">The notification of the copy that arrived elsewhere.</param>
        /// <param name="folder">The folder Jellyfin reported gone.</param>
        /// <param name="taken">Notifications already taken over in this batch.</param>
        /// <returns>The notification, or null when the title was not in the bell.</returns>
        private NotificationItem? FindLeftBehind(NotificationItem current, string folder, List<string> taken)
        {
            try
            {
                _dataLock.EnterReadLock();
                return _notifications.FirstOrDefault(o => !taken.Contains(o.Id)
                    && MediaChangeDetector.IsInside(o.FilePath, folder)
                    && MediaChangeDetector.IsSameTitleMoved(o, current));
            }
            finally
            {
                if (_dataLock.IsReadLockHeld)
                {
                    _dataLock.ExitReadLock();
                }
            }
        }

        /// <summary>
        /// Gives a moved title's new notification what the old one had: its date — its place in
        /// the bell — and its upgrade badge. The category stays the new library's.
        /// </summary>
        /// <param name="current">The new copy's notification.</param>
        /// <param name="previous">The notification the title had before the move.</param>
        private void FollowMove(NotificationItem current, NotificationItem previous)
        {
            current.DateCreated = previous.DateCreated;
            current.IsUpgrade = previous.IsUpgrade;
            current.UpgradeKind = previous.UpgradeKind;
            current.UpgradeDetail = previous.UpgradeDetail;

            var cutoff = MoveCandidateCutoffUtc();
            foreach (var kvp in _followedMove)
            {
                if (kvp.Value < cutoff)
                {
                    _followedMove.TryRemove(kvp.Key, out _);
                }
            }

            _followedMove[current.Id] = DateTime.UtcNow;
        }

        /// <summary>
        /// True when a notification has just followed its title to another library: a copy in
        /// appearance only, to keep.
        /// </summary>
        /// <param name="notificationId">The notification.</param>
        /// <returns><c>true</c> when it followed a move within the move window.</returns>
        private bool HasJustFollowedMove(string notificationId)
            => _followedMove.TryGetValue(notificationId, out var at) && at >= MoveCandidateCutoffUtc();

        // A collection card has an id of its own and follows its collection, not the move.
        private void KeepSilent(NotificationItem card)
        {
            if (card.RealItemId == null)
            {
                _db.AddUnannounced(card.Id, card.FilePath);
            }
        }

        private void LoadUserCleared()
        {
            if (!File.Exists(_clearedPath))
            {
                return;
            }

            try
            {
                var json = File.ReadAllText(_clearedPath);
                var data = JsonSerializer.Deserialize(json, PluginJsonContext.Default.DictionaryStringInt64);
                if (data != null)
                {
                    foreach (var kvp in data)
                    {
                        var normalized = NormalizeUserId(kvp.Key);
                        _userClearedCache[normalized] = kvp.Value;
                    }

                    _logger.LogDebug("NotifySync: Cleared state loaded for {Count} users.", data.Count);
                }
                else
                {
                    _logger.LogWarning("NotifySync: Deserialization returned null for {Path}.", _clearedPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NotifySync: Error loading users_cleared.json from {Path}.", _clearedPath);
            }
        }

        private void SaveUserCleared()
        {
            lock (_clearedLock)
            {
                if (Interlocked.CompareExchange(ref _isClearedDirty, 0, 1) == 0)
                {
                    return;
                }

                try
                {
                    var snapshot = _userClearedCache.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                    var json = JsonSerializer.Serialize(snapshot, PluginJsonContext.Default.DictionaryStringInt64);
                    File.WriteAllText(_clearedPath + ".tmp", json);
                    File.Move(_clearedPath + ".tmp", _clearedPath, true);
                    _logger.LogDebug("NotifySync: Cleared state saved for {Count} users.", snapshot.Count);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "NotifySync: Error saving users_cleared.json.");
                }
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) == 1)
            {
                return;
            }

            // Unsubscribe from library events FIRST: a late ItemUpdated/ItemRemoved
            // firing after the lock/db below are disposed would hit disposed objects
            // (EnterWriteLock on a disposed ReaderWriterLockSlim throws).
            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemRemoved -= OnItemRemoved;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _userDataManager.UserDataSaved -= OnUserDataSaved;
            _userManager.OnUserUpdated -= OnUserUpdated;

            _disposeCts.Cancel();
            SaveUserCleared();
            _bufferProcessTimer?.Dispose();
            _dataLock?.Dispose();
            _disposeCts.Dispose();
            _db?.Dispose();

            GC.SuppressFinalize(this);
        }

        private void LoadAndMigrate()
        {
            var diskNotifs = _db.GetAllNotifications().ToList();
            _logger.LogInformation("NotifySync Startup: {Count} notifications loaded from SQLite database.", diskNotifs.Count);

            if (diskNotifs.Count == 0 && File.Exists(_jsonPath))
            {
                _logger.LogInformation("JSON to SQLite notification migration detected...");
                try
                {
                    using (var fs = new FileStream(_jsonPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var oldNotifs = JsonSerializer.Deserialize(fs, PluginJsonContext.Default.ListNotificationItem) ?? new List<NotificationItem>();
                        if (oldNotifs.Count > 0)
                        {
                            _db.SaveNotifications(oldNotifs);
                            diskNotifs = oldNotifs;
                            _logger.LogInformation("{Count} notifications migrated successfully.", oldNotifs.Count);
                        }
                    }

                    File.Move(_jsonPath, _jsonPath + ".bak");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during JSON to SQLite migration.");
                }
            }

            // Enforce Quota even on startup to trim any bloat from before
            var quotaResult = CategoryQuotaService.ApplyCategoryQuotas(diskNotifs, DatabaseCategoryLimit);
            var finalNotifications = quotaResult.Kept;
            var itemsToDelete = quotaResult.RemovedIds;

            var newNotifs = finalNotifications.OrderByDescending(n => n.DateCreated).ToList();
            _logger.LogInformation("NotifySync Startup: {Count} notifications kept after applying quotas ({Deleted} removed).", newNotifs.Count, itemsToDelete.Count);

            if (itemsToDelete.Count > 0)
            {
                _db.DeleteNotifications(itemsToDelete);
            }

            // Purge orphaned user states on startup
            _db.PurgeOrphanedStates();

            try
            {
                _dataLock.EnterWriteLock();
                _notifications = newNotifs;
            }
            finally
            {
                if (_dataLock.IsWriteLockHeld)
                {
                    _dataLock.ExitWriteLock();
                }
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            // A playback position saved every few seconds changes nothing the bell shows —
            // played, unplayed and favorites arrive under their own reasons. Reacting to it
            // threw the user's view away throughout playback, and the next request rebuilt it
            // from the library.
            if (e.SaveReason == UserDataSaveReason.PlaybackProgress)
            {
                return;
            }

            // A played/unplayed/favorite change only affects THIS user's view of the
            // bell (played items drop out, favorites light up). Bump only this user's
            // state version — NOT the global counter — so we don't invalidate every
            // other user's cached view and force a server-wide N+1 recompute on each
            // play event. The global counter stays reserved for real library changes
            // (add/remove/update) that genuinely affect everyone.
            var normalizedUserId = NormalizeUserId(e.UserId.ToString("N"));
            IncrementUserStateVersion(normalizedUserId);
            NotifyController.InvalidateUserCache(normalizedUserId);
        }

        private void OnItemAdded(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item == null || (e.Item.GetType().Name != "Movie" && e.Item.GetType().Name != "Episode" && e.Item.GetType().Name != "Audio"))
            {
                return;
            }

            // Note: we intentionally do NOT pre-filter by IsItemInEnabledLibrary here.
            // At ItemAdded time, the item's parent chain (GetAncestorIds) may not yet be
            // fully resolved — the library root can be missing from the ancestor list,
            // causing valid items to be rejected and never reach ProcessBuffer.
            // The library check is performed downstream in CreateNotificationFromItem
            // where the ancestry is reliable, even if the cost is one extra dequeue.
            _eventBuffer.Enqueue(e.Item);
            if (!_disposeCts.IsCancellationRequested)
            {
                try
                {
                    _bufferProcessTimer.Change(500, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                    // Timer already disposed during plugin shutdown — safe to ignore
                }
            }
        }

        /// <summary>
        /// True for a removal the deletion log can ever use: a film, episode or track that had a
        /// file — a replacement is recognised by comparing against that file's name and size — or
        /// a container that move detection matches on by its path.
        /// <para>
        /// Everything else used to be recorded as well, and can never be matched to anything.
        /// Measured on a test server, all 217 rows of the log were channel content with no file —
        /// XFusion films, episodes, replays and live channels. On a production server, 37 of
        /// 2,043: episodes with no file, studios and playlists. Keep the list of types in step
        /// with the startup purge in NotificationDatabase.
        /// </para>
        /// </summary>
        /// <param name="item">The item Jellyfin is removing.</param>
        /// <returns><c>true</c> when the removal is worth a row in the log.</returns>
        private static bool IsWorthRecording(BaseItem item)
        {
            if (string.IsNullOrEmpty(item.Path))
            {
                return false;
            }

            return item.GetType().Name is "Movie" or "Episode" or "Audio"
                or "Series" or "Season" or "Folder" or "MusicAlbum" or "MusicArtist";
        }

        private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item == null)
            {
                return;
            }

            // Live TV recordings/programs cycle naturally (recording ends, viewer dismisses, etc.)
            // and they don't carry a meaningful file path nor any "upgrade" semantics — tracking
            // their deletions just pollutes the admin Deletions tab without serving any purpose.
            if (e.Item.GetType().Name == "LiveTvProgram")
            {
                return;
            }

            // Log deleted item if tracking is enabled.
            // Note: we intentionally do NOT filter by IsItemInEnabledLibrary here — at remove time
            // the item is already detached from its library hierarchy, so GetAncestorIds() may
            // return an incomplete list. Filtering at this point breaks upgrade detection for the
            // delete+re-import scenario (scenario 2) where the new file lands with a different ID.
            var config = Plugin.Instance?.Configuration;

            // Folders used to be skipped outright. They cannot be: when a series is moved to
            // another library, Jellyfin announces the SERIES FOLDER and never its episodes —
            // measured on a live server, one removal for the folder, none for the four episodes
            // that then arrived as adds. The folder's own path is the only trace left of where
            // those files came from, and its last segment survives the move unchanged.
            // What is kept is decided by IsWorthRecording: only what detection can ever match.
            bool isFolderItem = e.Item.IsFolder || e.Item is Folder;
            if (config != null && config.EnableDeletedTracking && IsWorthRecording(e.Item))
            {
                try
                {
                    var item = e.Item;
                    string type = item.GetType().Name;
                    string? seriesName = (item as Episode)?.SeriesName;
                    int? year = item.ProductionYear;
                    int? indexNum = item.IndexNumber;
                    int? parentIndexNum = item.ParentIndexNumber;
                    string? filePath = item.Path;
                    long? size = item.Size;

                    _db.SaveDeletedItem(item.Id.ToString(), item.Name ?? "Unknown", type, seriesName, year, indexNum, parentIndexNum, filePath, size);

                    // Purge at most once per day to avoid unnecessary DB writes
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var lastPurge = Interlocked.Read(ref _lastPurgeTicks);
                    if ((nowTicks - lastPurge) > TimeSpan.TicksPerDay)
                    {
                        Interlocked.Exchange(ref _lastPurgeTicks, nowTicks);
                        SettingsDataRules.PurgeDeletionLog(_db, config, Plugin.Instance!.ConfigurationRead);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "NotifySync: Error tracking deletion of {Name}.", e.Item.Name);
                }
            }

            var itemId = e.Item.Id.ToString();
            _db.RemoveUnannounced(itemId, isFolderItem ? e.Item.Path : null);
            var removedIds = new List<string>();
            var follows = new List<(NotificationItem To, string FromId)>();
            var explained = new List<string>();
            int movedCount = 0;
            string movedFromPath = e.Item.Path ?? string.Empty;
            bool trackMoves = config != null && config.EnableDeletedTracking;

            // A folder leaving is the only announcement Jellyfin makes when a series is
            // relocated. If its episodes were re-added first, their notifications already
            // exist and this is the last chance to recognise them. Asked of the disk before the
            // write lock: a share that is asleep makes Directory.Exists wait, and every reader
            // of the list would wait behind it.
            var goneFolder = trackMoves && isFolderItem && !string.IsNullOrEmpty(e.Item.Path)
                ? MediaChangeDetector.FoldersThatLeft(new[] { new DeletedFolder(e.Item.Path!, e.Item.GetType().Name) }, Directory.Exists)
                : Array.Empty<DeletedFolder>();

            try
            {
                _dataLock.EnterWriteLock();

                // Match both the direct notification (n.Id) and synthetic collection
                // notifications (Id = "col:{collectionId}:{itemId}", RealItemId = itemId).
                // Without the RealItemId check, collection entries for a deleted media
                // linger as zombies: GetData skips them (item unresolvable) but they
                // still consume category-quota slots in memory and in the DB.
                // Mirror of the move guard in ProcessBuffer. Which of the two fires depends
                // on the order Jellyfin happens to scan the source and destination libraries
                // in: if the add lands first, the notification already exists by the time the
                // deletion reaches us, and only this side can catch it. Without both, the
                // guard would work about one migration in two.
                // The removed item's own notification, and the copies already re-added elsewhere.
                // When the title was in the bell, a move hands the first to the second: the
                // notification follows its title instead of both being dropped.
                NotificationItem? leaving = null;
                var twins = new List<NotificationItem>();
                var folderTwins = new List<(NotificationItem Twin, string From)>();
                foreach (var n in _notifications)
                {
                    if (n.Id == itemId || n.RealItemId == itemId)
                    {
                        removedIds.Add(n.Id);
                        if (n.Id == itemId)
                        {
                            leaving = n;
                        }
                    }
                    else if (trackMoves && MediaChangeDetector.IsTwinOfRemovedFile(n, e.Item, FirstSeen(n.Id), DateTime.UtcNow))
                    {
                        twins.Add(n);
                    }
                    else if (MediaChangeDetector.IsTwinFromDeletedFolder(n, goneFolder, FirstSeen(n.Id), DateTime.UtcNow, out var leftFolder))
                    {
                        folderTwins.Add((n, leftFolder));
                    }
                }

                foreach (var twin in twins)
                {
                    if (leaving != null && twin.RealItemId == null)
                    {
                        FollowMove(twin, leaving);
                        follows.Add((twin, leaving.Id));
                        explained.Add(twin.Id);
                        leaving = null;
                        continue;
                    }

                    if (HasJustFollowedMove(twin.Id))
                    {
                        // The old copy of a title that has already followed: this removal is
                        // the end of that move.
                        explained.Add(twin.Id);
                        continue;
                    }

                    _logger.LogDebug(
                        "NotifySync Move Detected: {Name} | already re-added elsewhere with an identical size ({Size} bytes).",
                        twin.Name,
                        twin.Size);
                    movedCount++;
                    removedIds.Add(twin.Id);
                    KeepSilent(twin);
                }

                foreach (var (twin, from) in folderTwins)
                {
                    // Jellyfin reports the season or series folder before the episodes in it, so
                    // the old copy's notification, if the title was in the bell, is still here,
                    // inside the folder that is leaving.
                    var previous = _notifications.FirstOrDefault(o => !removedIds.Contains(o.Id)
                        && MediaChangeDetector.IsInside(o.FilePath, e.Item.Path)
                        && MediaChangeDetector.IsSameTitleMoved(o, twin));
                    if (previous != null)
                    {
                        FollowMove(twin, previous);
                        follows.Add((twin, previous.Id));
                        removedIds.Add(previous.Id);
                        continue;
                    }

                    if (HasJustFollowedMove(twin.Id))
                    {
                        continue;
                    }

                    _logger.LogDebug(
                        "NotifySync Move Detected: {Name} — already re-added elsewhere before {From} was reported gone.",
                        twin.Name,
                        from);
                    movedCount++;
                    movedFromPath = from;
                    removedIds.Add(twin.Id);
                    KeepSilent(twin);
                }

                // Gone for good unless the same file turns up in another library in a moment —
                // then ProcessBuffer hands this notification to it. Kept with every user's
                // state, which is deleted below.
                if (leaving != null && trackMoves && leaving.RealItemId == null)
                {
                    _movedAway[itemId] = (leaving, _db.GetStatesForNotification(leaving.Id), DateTime.UtcNow);
                }

                if (removedIds.Count > 0 || follows.Count > 0)
                {
                    var doomed = new HashSet<string>(removedIds, StringComparer.Ordinal);
                    _notifications.RemoveAll(n => doomed.Contains(n.Id));
                    if (follows.Count > 0)
                    {
                        // A notification that followed its title took back its old date: put it
                        // back in its place.
                        _notifications = _notifications.OrderByDescending(n => n.DateCreated).ToList();
                    }

                    Interlocked.Increment(ref _versionCounter);
                }
            }
            finally
            {
                if (_dataLock.IsWriteLockHeld)
                {
                    _dataLock.ExitWriteLock();
                }
            }

            // States first: each user's read or dismissed state passes to the notification that
            // followed its title, before the old notification's rows are deleted below.
            foreach (var (to, fromId) in follows)
            {
                _db.MergeStates(to.Id, _db.GetStatesForNotification(fromId));
            }

            if (follows.Count > 0)
            {
                _db.SaveNotifications(follows.Select(f => f.To).ToList());
            }

            // The removed item's own row of the deletion log, written at the top of this method,
            // now points at the copy that took its place.
            foreach (var notificationId in explained)
            {
                _db.MarkDeletedItemMatched(itemId, notificationId);
            }

            if (removedIds.Count > 0)
            {
                _db.DeleteNotifications(removedIds);
                foreach (var removedId in removedIds)
                {
                    _db.DeleteStatesForNotification(removedId);
                }
            }

            if (follows.Count > 0)
            {
                _logger.LogInformation(
                    "NotifySync: {Count} notification(s) followed their title out of \"{From}\" to another library.",
                    follows.Count,
                    e.Item.Path ?? string.Empty);
            }

            if (movedCount > 0)
            {
                // One line per batch rather than per episode: a library migration would
                // otherwise write thousands of them into everyone's log. The per-item detail
                // is a level below, for when someone asks why a title was not announced.
                _logger.LogInformation(
                    "NotifySync: {Count} notification(s) dropped — those titles moved out of \"{From}\" and were already re-added elsewhere.",
                    movedCount,
                    movedFromPath);
            }
        }

        private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
        {
            // Before the type filter: a tag on a series or on a collection hides titles too.
            if (CollectionRules.IsManualEdit(e.UpdateReason))
            {
                Interlocked.Increment(ref _versionCounter);
            }

            if (e.Item == null || (e.Item.GetType().Name != "Movie" && e.Item.GetType().Name != "Episode" && e.Item.GetType().Name != "Audio"))
            {
                return;
            }

            bool dbNeedsUpdate = false;
            NotificationItem? updatedNotif = null;
            bool isGhostItemRescue = false;
            bool movedElsewhere = false;
            IReadOnlyList<NotificationUserState>? followedStates = null;
            string? followedFromId = null;
            long? replacedDeletionId = null;
            List<NotificationItem>? refreshedCards = null;

            // Written once: inside the searches below it would be rebuilt for every card.
            var itemId = e.Item.Id.ToString();

            try
            {
                _dataLock.EnterWriteLock();
                if (_notifications.Exists(n => n.RealItemId == itemId))
                {
                    var fresh = CreateNotificationFromCollectionItem(e.Item, string.Empty, Guid.Empty);
                    if (fresh != null)
                    {
                        refreshedCards = CollectionRules.RefreshCards(_notifications, fresh);
                        if (refreshedCards.Count > 0)
                        {
                            Interlocked.Increment(ref _versionCounter);
                        }
                    }
                }

                var existingIndex = _notifications.FindIndex(n => n.Id == itemId);
                if (existingIndex >= 0)
                {
                    var existing = _notifications[existingIndex];
                    updatedNotif = CreateNotificationFromItem(e.Item);
                    if (updatedNotif != null)
                    {
                        // Path change is the ONLY upgrade signal we trust. Size, date,
                        // bitrate, container variations without a path change are too
                        // noisy (Sonarr atomic moves, metadata refreshes, transcoder
                        // pipelines all touch them without a meaningful media change).
                        bool pathChanged = !string.IsNullOrEmpty(existing.FilePath)
                            && !string.IsNullOrEmpty(updatedNotif.FilePath)
                            && !string.Equals(existing.FilePath, updatedNotif.FilePath, StringComparison.Ordinal);

                        _logger.LogDebug(
                            "NotifySync Upgrade Check: {Name} | pathChanged={PathChanged}",
                            updatedNotif.Name,
                            pathChanged);

                        if (pathChanged)
                        {
                            var kind = MediaChangeDetector.ClassifyUpgrade(existing, updatedNotif);
                            if (kind != null)
                            {
                                updatedNotif.IsUpgrade = true;
                                updatedNotif.UpgradeKind = kind;
                                updatedNotif.UpgradeDetail = MediaChangeDetector.ResolutionChange(existing.FilePath, updatedNotif.FilePath);
                                updatedNotif.DateCreated = DateTime.UtcNow; // remonter en tête de liste
                                _logger.LogInformation(
                                    "NotifySync Upgrade Detected: {Name} | kind={Kind} | old={OldPath} new={NewPath}",
                                    updatedNotif.Name,
                                    kind,
                                    existing.FilePath ?? "NULL",
                                    updatedNotif.FilePath ?? "NULL");
                            }
                            else
                            {
                                // Path changed but no Quality/Codec/Audio token signal —
                                // probably a file move or rename without a real upgrade.
                                // Keep the item where it is, no badge change.
                                updatedNotif.DateCreated = existing.DateCreated;
                                updatedNotif.IsUpgrade = existing.IsUpgrade;
                                updatedNotif.UpgradeKind = existing.UpgradeKind;
                                updatedNotif.UpgradeDetail = existing.UpgradeDetail;
                                _logger.LogDebug(
                                    "NotifySync Upgrade Skipped: {Name} | path changed but no token signal",
                                    updatedNotif.Name);
                            }
                        }
                        else if (!existing.IsUpgrade && MediaChangeDetector.IsFreshArrival(FirstSeen(existing.Id), DateTime.UtcNow))
                        {
                            // ProcessBuffer may have missed a deletion match at ItemAdded
                            // time (e.g. null SeriesName before metadata was filled in).
                            // Try once more now that the metadata is complete — compare the
                            // current file against the deleted record's path, not against
                            // itself.
                            var deletedRecord = TryGetDeletedMatchRecord(
                                updatedNotif.Name,
                                updatedNotif.Type,
                                updatedNotif.ProductionYear,
                                updatedNotif.SeriesName,
                                updatedNotif.IndexNumber,
                                updatedNotif.ParentIndexNumber,
                                updatedNotif.FilePath);

                            // The old copy of a title whose notification followed it here: that
                            // deletion is already explained, by this very notification.
                            if (deletedRecord != null && string.Equals(deletedRecord.MatchedNotificationId, updatedNotif.Id, StringComparison.Ordinal))
                            {
                                deletedRecord = null;
                            }

                            if (deletedRecord != null)
                            {
                                var deletedAsNotif = new NotificationItem { FilePath = deletedRecord.FilePath, Size = deletedRecord.Size };
                                var kind = MediaChangeDetector.ClassifyUpgrade(deletedAsNotif, updatedNotif);
                                if (kind != null)
                                {
                                    updatedNotif.IsUpgrade = true;
                                    updatedNotif.UpgradeKind = kind;
                                    updatedNotif.UpgradeDetail = MediaChangeDetector.ResolutionChange(deletedAsNotif.FilePath, updatedNotif.FilePath);
                                    updatedNotif.DateCreated = DateTime.UtcNow;
                                    _db.MarkDeletedAsMatched(deletedRecord.Id, updatedNotif.Id);
                                    _logger.LogInformation(
                                        "NotifySync Upgrade Check: {Name} | kind={Kind} | deletedMatch=True (recovered on metadata refresh)",
                                        updatedNotif.Name,
                                        kind);
                                }
                                else if (MediaChangeDetector.IsSameFileBackAgain(deletedRecord.Size, updatedNotif.Size))
                                {
                                    // Same recovery, for the move guard. At ItemAdded time an
                                    // episode has no SeriesName yet — Jellyfin links it to its
                                    // series afterwards — so the lookup in ProcessBuffer finds
                                    // nothing and the notification gets created as brand new.
                                    // Now that the metadata is complete the deletion matches,
                                    // and an identical size means the file merely moved.
                                    var previous = TakeMovedAway(updatedNotif, deletedRecord.ItemId);
                                    if (previous != null)
                                    {
                                        // It was in the bell before the move: it stays, as it was.
                                        FollowMove(updatedNotif, previous.Value.Notification);
                                        followedStates = previous.Value.States;
                                        followedFromId = previous.Value.Notification.Id;
                                        _logger.LogInformation(
                                            "NotifySync Move Detected (recovered on metadata refresh): {Name} | its notification follows it to its new library.",
                                            updatedNotif.Name);
                                    }
                                    else
                                    {
                                        movedElsewhere = true;
                                        _db.AddUnannounced(updatedNotif.Id, updatedNotif.FilePath);
                                        _logger.LogInformation(
                                            "NotifySync Move Detected (recovered on metadata refresh): {Name} | identical size ({Size} bytes) as a recently deleted copy — dropping its notification.",
                                            updatedNotif.Name,
                                            updatedNotif.Size);
                                    }
                                }
                                else if (MediaChangeDetector.IsReplacement(deletedRecord, updatedNotif, MoveCandidateCutoffUtc()))
                                {
                                    // Replaced at equal quality: the old card carries on, and
                                    // without one there is nothing to announce.
                                    var previous = TakeReplaced(deletedRecord.ItemId);
                                    if (previous != null)
                                    {
                                        FollowMove(updatedNotif, previous.Value.Notification);
                                        followedStates = previous.Value.States;
                                        followedFromId = previous.Value.Notification.Id;
                                    }
                                    else
                                    {
                                        movedElsewhere = true;
                                        replacedDeletionId = deletedRecord.Id;
                                        _db.AddUnannounced(updatedNotif.Id, updatedNotif.FilePath);
                                    }
                                }
                                else
                                {
                                    updatedNotif.DateCreated = existing.DateCreated;
                                    updatedNotif.IsUpgrade = existing.IsUpgrade;
                                    updatedNotif.UpgradeKind = existing.UpgradeKind;
                                    updatedNotif.UpgradeDetail = existing.UpgradeDetail;
                                }
                            }
                            else
                            {
                                updatedNotif.DateCreated = existing.DateCreated;
                                updatedNotif.IsUpgrade = existing.IsUpgrade;
                                updatedNotif.UpgradeKind = existing.UpgradeKind;
                                updatedNotif.UpgradeDetail = existing.UpgradeDetail;
                            }
                        }
                        else
                        {
                            updatedNotif.DateCreated = existing.DateCreated;
                            updatedNotif.IsUpgrade = existing.IsUpgrade;
                            updatedNotif.UpgradeKind = existing.UpgradeKind;
                            updatedNotif.UpgradeDetail = existing.UpgradeDetail;
                        }

                        // A metadata refresh reports every item it touches, most of them
                        // unchanged for the bell: each one used to rewrite its row and move the
                        // version on, which threw away every user's cached view.
                        bool changed = true;
                        if (movedElsewhere)
                        {
                            // Leaving updatedNotif null makes the persistence step below
                            // delete the row instead of saving it.
                            _notifications.RemoveAt(existingIndex);
                            updatedNotif = null;
                        }
                        else
                        {
                            changed = followedStates != null || !IsSameNotification(existing, updatedNotif);
                            _notifications[existingIndex] = updatedNotif;
                            if (followedStates != null)
                            {
                                _notifications = _notifications.OrderByDescending(n => n.DateCreated).ToList();
                            }
                        }

                        if (changed)
                        {
                            dbNeedsUpdate = true;
                            Interlocked.Increment(ref _versionCounter);
                        }
                    }
                    else
                    {
                        // No longer passes filters
                        _notifications.RemoveAt(existingIndex);
                        dbNeedsUpdate = true;
                        Interlocked.Increment(ref _versionCounter);
                    }
                }
                else
                {
                    isGhostItemRescue = true;
                }
            }
            finally
            {
                if (_dataLock.IsWriteLockHeld)
                {
                    _dataLock.ExitWriteLock();
                }
            }

            // Only a recent item can be one the add path turned away for missing metadata. A
            // full metadata refresh touches the whole library, and queueing every old title
            // it reports only had it saved, then cut straight away by the quota.
            if (isGhostItemRescue && e.Item.DateCreated.ToUniversalTime() >= DateTime.UtcNow.AddDays(-7))
            {
                var notifCheck = CreateNotificationFromItem(e.Item);
                if (notifCheck != null)
                {
                    _eventBuffer.Enqueue(e.Item);
                    if (!_disposeCts.IsCancellationRequested)
                    {
                        try
                        {
                            _bufferProcessTimer.Change(500, Timeout.Infinite);
                        }
                        catch (ObjectDisposedException)
                        {
                            // Timer already disposed during plugin shutdown — safe to ignore
                        }
                    }
                }
            }

            if (refreshedCards is { Count: > 0 })
            {
                _db.SaveNotifications(refreshedCards);
            }

            if (dbNeedsUpdate)
            {
                if (updatedNotif != null)
                {
                    _db.SaveNotifications(new[] { updatedNotif });
                    if (followedStates != null && followedFromId != null)
                    {
                        _db.MergeStates(updatedNotif.Id, followedStates);
                        _db.MarkDeletedItemMatched(followedFromId, updatedNotif.Id);
                    }
                }
                else
                {
                    var goneId = e.Item.Id.ToString();
                    _db.DeleteNotifications(new[] { goneId });

                    // Drop the per-user read/dismissed rows too, otherwise a stale "already
                    // read" state would silently apply if this id ever came back.
                    _db.DeleteStatesForNotification(goneId);

                    // After the delete, which clears the marks pointing at that notification.
                    if (replacedDeletionId.HasValue)
                    {
                        _db.MarkDeletedAsMatched(replacedDeletionId.Value, goneId);
                    }
                }
            }
        }

        /// <summary>
        /// True when two notifications for the same item would read the same in the bell and
        /// in the database: everything the client receives, plus the file fields kept for
        /// upgrade detection, which the client never sees.
        /// </summary>
        /// <param name="a">The notification held so far.</param>
        /// <param name="b">The one rebuilt from the library.</param>
        /// <returns><c>true</c> when nothing worth saving changed.</returns>
        private static bool IsSameNotification(NotificationItem a, NotificationItem b)
        {
            return string.Equals(a.FilePath, b.FilePath, StringComparison.Ordinal)
                && a.Size == b.Size
                && string.Equals(JsonSerializer.Serialize(a), JsonSerializer.Serialize(b), StringComparison.Ordinal);
        }

        private void ProcessBuffer(object? state)
        {
            if (Interlocked.CompareExchange(ref _isProcessingBuffer, 1, 0) != 0)
            {
                return;
            }

            try
            {
                var newItems = new List<NotificationItem>();
                var followed = new List<(NotificationItem Notification, IReadOnlyList<NotificationUserState> States, string FromId)>();

                // Jellyfin reports an added item more than once in a batch, first without its
                // series, then complete. A later report of an item that has just followed its
                // title replaces the earlier one, with the date and badge the follow gave it.
                var followedInBatch = new Dictionary<string, NotificationItem>(StringComparer.Ordinal);

                // The same repeated report matches the same deleted file again: it is marked and
                // logged once per batch.
                var upgradedInBatch = new Dictionary<string, long>(StringComparer.Ordinal);

                // Notifications left behind in a folder reported gone, taken over in this batch.
                var leftBehind = new List<string>();
                int movedIn = 0;
                string movedInFrom = string.Empty;

                // Fetched once for the whole batch: a scan can hand us hundreds of adds and
                // this list changes only when a folder disappears.
                var deletedFolders = Plugin.Instance?.Configuration?.EnableDeletedTracking == true
                    ? MediaChangeDetector.FoldersThatLeft(_db.GetDeletedFolderPathsSince(MoveCandidateCutoffUtc()), Directory.Exists)
                    : Array.Empty<DeletedFolder>();

                while (_eventBuffer.TryDequeue(out var item))
                {
                    if (item == null)
                    {
                        continue;
                    }

                    var notif = CreateNotificationFromItem(item);
                    if (notif != null)
                    {
                        // Skip items that already exist in notifications (library rescan noise).
                        // OnItemUpdated handles upgrade detection for existing items, so we
                        // can skip the DB query here entirely.
                        bool alreadyExists = false;
                        try
                        {
                            _dataLock.EnterReadLock();
                            alreadyExists = _notifications.Any(n => n.Id == notif.Id);
                        }
                        finally
                        {
                            if (_dataLock.IsReadLockHeld)
                            {
                                _dataLock.ExitReadLock();
                            }
                        }

                        if (!alreadyExists && _db.IsUnannounced(notif.Id))
                        {
                            continue;
                        }

                        if (alreadyExists)
                        {
                            _logger.LogDebug(
                                "NotifySync ProcessBuffer: skipping existing item {Name}",
                                notif.Name);
                            continue;
                        }

                        if (followedInBatch.TryGetValue(notif.Id, out var followedFrom))
                        {
                            FollowMove(notif, followedFrom);
                            newItems.RemoveAll(n => n.Id == notif.Id);
                            newItems.Add(notif);
                            int at = followed.FindIndex(f => f.Notification.Id == notif.Id);
                            if (at >= 0)
                            {
                                followed[at] = (notif, followed[at].States, followed[at].FromId);
                            }

                            continue;
                        }

                        // New item — check deleted history for upgrade detection.
                        // We fetch the actual record (not just a bool) so ClassifyUpgrade
                        // can compare the new filename against the deleted file's filename.
                        var deletedRecord = TryGetDeletedMatchRecord(
                            notif.Name,
                            notif.Type,
                            notif.ProductionYear,
                            notif.SeriesName,
                            notif.IndexNumber,
                            notif.ParentIndexNumber,
                            notif.FilePath);

                        _logger.LogDebug(
                            "NotifySync ProcessBuffer: {Name} | type={Type} | series={Series} | S{Season}E{Episode} | size={Size} | deletedMatch={Match}",
                            notif.Name,
                            notif.Type,
                            notif.SeriesName ?? "NULL",
                            notif.ParentIndexNumber,
                            notif.IndexNumber,
                            notif.Size,
                            deletedRecord != null);

                        // Folder rule LAST, and only when no deleted file matched. A file that
                        // replaced another is a replacement, whatever folder it landed in — and
                        // a real quality upgrade dropped into a series that has just been moved
                        // would otherwise be swallowed as if it were part of the move.
                        if (deletedRecord == null && MediaChangeDetector.CameFromDeletedFolder(notif.FilePath, deletedFolders, out var movedFrom))
                        {
                            var previous = TakeMovedAway(notif, null);
                            if (previous != null)
                            {
                                // It was in the bell before the move: it follows the title.
                                FollowMove(notif, previous.Value.Notification);
                                followed.Add((notif, previous.Value.States, previous.Value.Notification.Id));
                                followedInBatch[notif.Id] = previous.Value.Notification;
                                newItems.Add(notif);
                                continue;
                            }

                            // Jellyfin can report only the folder that left, never the files in it
                            // — with music, the artist folder and none of its tracks. Their
                            // notifications are then still here, pointing at items that no longer
                            // exist, which the bell cannot show: the copy takes one over.
                            var stayed = FindLeftBehind(notif, movedFrom, leftBehind);
                            if (stayed != null)
                            {
                                FollowMove(notif, stayed);
                                followed.Add((notif, _db.GetStatesForNotification(stayed.Id), stayed.Id));
                                followedInBatch[notif.Id] = stayed;
                                leftBehind.Add(stayed.Id);
                                newItems.Add(notif);
                                continue;
                            }

                            _logger.LogDebug(
                                "NotifySync Move Detected: {Name} — its folder left {From} moments ago.",
                                notif.Name,
                                movedFrom);
                            movedIn++;
                            movedInFrom = movedFrom;
                            _db.AddUnannounced(notif.Id, notif.FilePath);
                            continue;
                        }

                        if (!notif.IsUpgrade && deletedRecord != null)
                        {
                            var deletedAsNotif = new NotificationItem { FilePath = deletedRecord.FilePath, Size = deletedRecord.Size };
                            var kind = MediaChangeDetector.ClassifyUpgrade(deletedAsNotif, notif);
                            if (kind != null)
                            {
                                notif.IsUpgrade = true;
                                notif.UpgradeKind = kind;
                                notif.UpgradeDetail = MediaChangeDetector.ResolutionChange(deletedAsNotif.FilePath, notif.FilePath);
                                if (!upgradedInBatch.TryGetValue(notif.Id, out var matchedId) || matchedId != deletedRecord.Id)
                                {
                                    upgradedInBatch[notif.Id] = deletedRecord.Id;
                                    _db.MarkDeletedAsMatched(deletedRecord.Id, notif.Id);
                                    _logger.LogInformation(
                                        "NotifySync Upgrade Detected (ProcessBuffer): {Name} | kind={Kind} | oldPath={Old} | newPath={New}",
                                        notif.Name,
                                        kind,
                                        deletedRecord.FilePath ?? "NULL",
                                        notif.FilePath ?? "NULL");
                                }
                            }
                            else if (MediaChangeDetector.IsSameFileBackAgain(deletedRecord.Size, notif.Size))
                            {
                                // Moving a file between libraries (or between disks) makes
                                // Jellyfin delete the old item and create a new one with a new
                                // id, so it reaches us as a fresh add. A byte-for-byte identical
                                // size against a recent deletion of the same episode is the
                                // signature of that move — nothing was actually added, so
                                // notifying would push real news out of everyone's bell. Unless
                                // the title was in the bell before the move: then its
                                // notification follows it, with its date and every user's state.
                                var previous = TakeMovedAway(notif, deletedRecord.ItemId);
                                if (previous != null)
                                {
                                    FollowMove(notif, previous.Value.Notification);
                                    followed.Add((notif, previous.Value.States, previous.Value.Notification.Id));
                                    followedInBatch[notif.Id] = previous.Value.Notification;
                                    newItems.Add(notif);
                                    continue;
                                }

                                _logger.LogDebug(
                                    "NotifySync Move Detected: {Name} | identical size ({Size} bytes) as a recently deleted copy.",
                                    notif.Name,
                                    notif.Size);
                                movedIn++;
                                _db.AddUnannounced(notif.Id, notif.FilePath);
                                continue;
                            }
                            else if (MediaChangeDetector.IsReplacement(deletedRecord, notif, MoveCandidateCutoffUtc()))
                            {
                                // Replaced at equal quality: not a new title. The old card, when
                                // there was one, carries on under the new item.
                                var previous = TakeReplaced(deletedRecord.ItemId);
                                if (previous != null)
                                {
                                    FollowMove(notif, previous.Value.Notification);
                                    followed.Add((notif, previous.Value.States, previous.Value.Notification.Id));
                                    followedInBatch[notif.Id] = previous.Value.Notification;
                                    newItems.Add(notif);
                                    continue;
                                }

                                _logger.LogDebug("NotifySync: {Name} replaced a file at equal quality — not announced.", notif.Name);
                                _db.MarkDeletedAsMatched(deletedRecord.Id, notif.Id);
                                _db.AddUnannounced(notif.Id, notif.FilePath);
                                continue;
                            }
                            else
                            {
                                _logger.LogDebug(
                                    "NotifySync Upgrade Skipped (ProcessBuffer): {Name} | deleted match found but no Quality/Codec/Audio token signal",
                                    notif.Name);
                            }
                        }

                        newItems.Add(notif);
                    }
                }

                if (newItems.Count > 0)
                {
                    MergeAndPersistNotifications(newItems);
                }

                foreach (var (notification, states, fromId) in followed)
                {
                    _db.MergeStates(notification.Id, states);
                    _db.MarkDeletedItemMatched(fromId, notification.Id);
                }

                if (leftBehind.Count > 0)
                {
                    // Taken over: the left-behind notifications go, now that their users' states
                    // live on the copies.
                    try
                    {
                        _dataLock.EnterWriteLock();
                        var gone = new HashSet<string>(leftBehind, StringComparer.Ordinal);
                        _notifications.RemoveAll(n => gone.Contains(n.Id));
                        Interlocked.Increment(ref _versionCounter);
                    }
                    finally
                    {
                        if (_dataLock.IsWriteLockHeld)
                        {
                            _dataLock.ExitWriteLock();
                        }
                    }

                    _db.DeleteNotifications(leftBehind);
                    foreach (var id in leftBehind)
                    {
                        _db.DeleteStatesForNotification(id);
                    }
                }

                if (followed.Count > 0)
                {
                    _logger.LogInformation(
                        "NotifySync: {Count} notification(s) followed their title to another library.",
                        followed.Count);
                }

                if (movedIn > 0)
                {
                    // One line per batch rather than per episode: a library migration would
                    // otherwise write thousands of them into everyone's log. The per-item
                    // detail sits a level below, for when someone asks why a title was never
                    // announced.
                    if (movedInFrom.Length > 0)
                    {
                        _logger.LogInformation(
                            "NotifySync: {Count} item(s) recognised as moved from {From} — no notifications created.",
                            movedIn,
                            movedInFrom);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "NotifySync: {Count} item(s) recognised as moved — no notifications created.",
                            movedIn);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing notification buffer.");
            }
            finally
            {
                Interlocked.Exchange(ref _isProcessingBuffer, 0);

                // An item queued while this pass was running had its timer fire into the
                // guard above and return: without a new pass it waited for the next library
                // event, however long that took.
                if (!_eventBuffer.IsEmpty && !_disposeCts.IsCancellationRequested)
                {
                    try
                    {
                        _bufferProcessTimer.Change(500, Timeout.Infinite);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Timer already disposed during plugin shutdown — safe to ignore
                    }
                }
            }
        }

        /// <summary>
        /// Gives the cards of a collection its current name. A card keeps the name the collection
        /// had when the card was made, so a renamed collection filled the bell with two tabs, the
        /// old name and the new one.
        /// </summary>
        /// <param name="collectionId">The collection.</param>
        /// <param name="name">Its name now.</param>
        private void RenameCollectionCards(Guid collectionId, string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            var renamed = new List<NotificationItem>();
            try
            {
                _dataLock.EnterWriteLock();
                foreach (var n in _notifications)
                {
                    if (CollectionRules.BelongsTo(n.Id, collectionId) && !string.Equals(n.Category, name, StringComparison.Ordinal))
                    {
                        n.Category = name;
                        renamed.Add(n);
                    }
                }

                if (renamed.Count > 0)
                {
                    Interlocked.Increment(ref _versionCounter);
                }
            }
            finally
            {
                if (_dataLock.IsWriteLockHeld)
                {
                    _dataLock.ExitWriteLock();
                }
            }

            if (renamed.Count > 0)
            {
                _db.SaveNotifications(renamed);
                _logger.LogInformation("NotifySync: {Count} cards renamed with their collection to \"{Name}\".", renamed.Count, name);
            }
        }

        /// <summary>
        /// Merges new notifications into the in-memory list, applies quotas, and persists to DB.
        /// </summary>
        private void MergeAndPersistNotifications(List<NotificationItem> newItems)
        {
            var itemsToDelete = new List<string>();

            try
            {
                _dataLock.EnterWriteLock();
                var now = DateTime.UtcNow;
                foreach (var ni in newItems)
                {
                    _notifications.RemoveAll(n => n.Id == ni.Id);
                    _notifications.Add(ni);
                    _firstSeen.TryAdd(ni.Id, now);
                }

                // Only the last few minutes matter to the bell's hold-back.
                foreach (var kvp in _firstSeen)
                {
                    if (now - kvp.Value > TimeSpan.FromMinutes(30))
                    {
                        _firstSeen.TryRemove(kvp.Key, out _);
                    }
                }

                var quotaResult = CategoryQuotaService.ApplyCategoryQuotas(_notifications, DatabaseCategoryLimit);
                itemsToDelete.AddRange(quotaResult.RemovedIds);

                _notifications = quotaResult.Kept.OrderByDescending(n => n.DateCreated).ToList();

                if (_notifications.Count > GlobalRetentionLimit)
                {
                    var overLimit = _notifications.Skip(GlobalRetentionLimit).Select(n => n.Id).ToList();
                    itemsToDelete.AddRange(overLimit!);
                    _notifications = _notifications.Take(GlobalRetentionLimit).ToList();
                }

                Interlocked.Increment(ref _versionCounter);
            }
            finally
            {
                if (_dataLock.IsWriteLockHeld)
                {
                    _dataLock.ExitWriteLock();
                }
            }

            _db.SaveNotifications(newItems);
            if (itemsToDelete.Count > 0)
            {
                _db.DeleteNotifications(itemsToDelete);
            }
        }

        private void PopulateInitialHistory(IProgress<double> progress, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting manual NotifySync history scan...");

            // What reaches the list from here on comes from library events, not from this scan.
            var scanStartUtc = DateTime.UtcNow;

            var config = Plugin.Instance?.Configuration;

            // diagnostic
            if (config != null)
            {
                var enabledStr = config.EnabledLibraries != null ? string.Join(", ", config.EnabledLibraries) : "null";
                var manualStr = config.ManualLibraryIds != null ? string.Join(", ", config.ManualLibraryIds) : "null";
                _logger.LogInformation("NotifySync Config: EnabledLibraries=[{Libs}], ManualLibraryIds=[{Manual}]", enabledStr, manualStr);
            }

            var validLibraryIds = new HashSet<Guid>();
            bool hasExplicit = false;

            if (config != null)
            {
                if (config.EnabledLibraries != null)
                {
                    foreach (var id in config.EnabledLibraries)
                    {
                        if (Guid.TryParse(id, out var g))
                        {
                            validLibraryIds.Add(g);
                            hasExplicit = true;
                        }
                    }
                }

                if (config.ManualLibraryIds != null)
                {
                    foreach (var manualId in config.ManualLibraryIds)
                    {
                        if (Guid.TryParse(manualId, out var g))
                        {
                            validLibraryIds.Add(g);
                            hasExplicit = true;
                        }
                        else if (!string.IsNullOrWhiteSpace(manualId) && _libraryManager != null)
                        {
                            // Try to look up by name among the library items
                            var rootChildren = _libraryManager.GetItemList(new InternalItemsQuery
                            {
                                Parent = _libraryManager.RootFolder,
                                IsFolder = true
                            });

                            foreach (var lib in rootChildren)
                            {
                                if (string.Equals(lib.Name, manualId.Trim(), StringComparison.OrdinalIgnoreCase))
                                {
                                    validLibraryIds.Add(lib.Id);
                                    hasExplicit = true;
                                }
                            }
                        }
                    }
                }

                if (!hasExplicit && config.CategoryMappings != null)
                {
                    foreach (var map in config.CategoryMappings)
                    {
                        if (Guid.TryParse(map.LibraryId, out var g))
                        {
                            validLibraryIds.Add(g);
                        }
                    }
                }
            }

            var ancestorIdsArray = validLibraryIds.Count > 0 ? validLibraryIds.ToArray() : null;

            var qMovie = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie },
                Recursive = true,
                OrderBy = new[] { (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Descending) },
                Limit = 1000, // Safe hard limit for initial history scan
                DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false)
            };

            var qEpisode = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true,
                OrderBy = new[] { (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Descending) },
                Limit = 2000, // Safe hard limit for initial history scan
                DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false)
            };

            var qAudio = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Audio },
                Recursive = true,
                OrderBy = new[] { (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Descending) },
                Limit = 2000, // Safe hard limit for initial history scan
                DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false)
            };

            var qChannel = new InternalItemsQuery
            {
                // Uniquement requêter les éléments du Channel (VOD/IPTV) sans limiter le type,
                // car le plugin cible (ex: XFusion) gère ses propres types virtuels.
                Recursive = true,
                OrderBy = new[] { (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Descending) },
                MediaTypes = new[] { MediaType.Video, MediaType.Audio },
                Limit = 2000, // Safe hard limit for initial history scan
                DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false)
            };

            if (ancestorIdsArray != null && ancestorIdsArray.Length > 0)
            {
                qMovie.AncestorIds = ancestorIdsArray;
                qEpisode.AncestorIds = ancestorIdsArray;
                qAudio.AncestorIds = ancestorIdsArray;
                // Attention: Les éléments de Channel (XFusion) ignorent souvent AncestorIds.
                // Leur filtrage se fera via ChannelId dans IsItemInEnabledLibrary plus bas.
                // On peut occasionnellement forcer ChannelIds si l'API le supporte.
                qChannel.ChannelIds = ancestorIdsArray;
            }

            var queriesList = new List<InternalItemsQuery> { qMovie, qEpisode, qAudio };

            // Ne chercher dans les chaînes (VOD/Séries) que si l'utilisateur a configuré des bibliothèques actives.
            if (validLibraryIds.Count > 0 || config?.CategoryMappings?.Count > 0)
            {
                queriesList.Add(qChannel);
            }

            var queries = queriesList.ToArray();

            var items = new List<BaseItem>();
            foreach (var q in queries)
            {
                if (_libraryManager != null)
                {
                    var resultList = _libraryManager.GetItemList(q);
                    if (resultList != null)
                    {
                        items.AddRange(resultList);
                    }
                }
            }

            // Re-sort everything combined globally by DateCreated Descending
            items = items.OrderByDescending(i => i.DateCreated).ToList();

            var results = new List<NotificationItem>();
            int count = 0;
            int skippedNotEnabled = 0;
            int skippedNull = 0;
            var typeCounts = new Dictionary<string, int>();

            _logger.LogInformation("NotifySync Scan: {Total} items returned by combined queries.", items.Count);

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var typeName = item.GetType().Name;
                typeCounts[typeName] = typeCounts.GetValueOrDefault(typeName) + 1;

                var notif = CreateNotificationFromItem(item);
                if (notif != null)
                {
                    results.Add(notif);
                }
                else
                {
                    if (!IsItemInEnabledLibrary(item))
                    {
                        skippedNotEnabled++;
                    }
                    else
                    {
                        skippedNull++;
                    }
                }

                count++;
                if (items.Count > 0)
                {
                    progress?.Report((double)count / items.Count * 100);
                }
            }

            // Log diagnostics
            _logger.LogInformation("NotifySync Scan Diagnostics: Types found: {Types}.", string.Join(", ", typeCounts.Select(kv => $"{kv.Key}={kv.Value}")));
            _logger.LogInformation("NotifySync Scan Diagnostics: Skipped (not in enabled library): {Skipped}, Skipped (null/error): {Null}.", skippedNotEnabled, skippedNull);

            // Carry forward what the cards held already know. The scan recreates items from the
            // library, which knows nothing about past upgrade detections — without this, a manual
            // "Regenerate history" silently wipes every UPD/MAJ badge. The date is carried for
            // every card: NotifyController compares it against "Clear list", the last play date
            // and the last read date, so a newer file date would resurrect cards a user removed.
            var held = new Dictionary<string, NotificationItem>(StringComparer.Ordinal);
            try
            {
                _dataLock.EnterReadLock();
                foreach (var n in _notifications)
                {
                    held[n.Id] = n;
                }
            }
            finally
            {
                if (_dataLock.IsReadLockHeld)
                {
                    _dataLock.ExitReadLock();
                }
            }

            int carried = 0;
            foreach (var notif in results)
            {
                if (held.TryGetValue(notif.Id, out var old))
                {
                    notif.DateCreated = old.DateCreated;
                    if (old.IsUpgrade)
                    {
                        notif.IsUpgrade = true;
                        notif.UpgradeKind = old.UpgradeKind;
                        notif.UpgradeDetail = old.UpgradeDetail;
                        carried++;
                    }
                }
            }

            _logger.LogInformation("NotifySync Scan: {Count} UPD badge(s) carried over from the previous state.", carried);
            results.RemoveAll(n => !held.ContainsKey(n.Id) && _db.IsUnannounced(n.Id));

            // The library queries above never return collection notifications, and the collection
            // snapshot already counts their titles as known: dropped here, they never came back.
            // Same for an item added while the scan ran, which the queries may have missed.
            // Only for a collection still monitored: one taken out of the settings loses its
            // cards here, as every collection card did before.
            var scanned = new HashSet<string>(results.Select(n => n.Id), StringComparer.Ordinal);
            var monitored = CollectionRules.MonitoredSet(config?.EnabledCollections);

            var oldDbIds = new List<string>();

            try
            {
                _dataLock.EnterReadLock();
                oldDbIds = _notifications.Select(n => n.Id).ToList();
                foreach (var n in _notifications)
                {
                    if (!scanned.Contains(n.Id)
                        && (n.RealItemId != null
                            ? CollectionRules.IsFromMonitoredCollection(n.Id, monitored)
                            : _firstSeen.TryGetValue(n.Id, out var seen) && seen >= scanStartUtc))
                    {
                        results.Add(n);
                    }
                }
            }
            finally
            {
                if (_dataLock.IsReadLockHeld)
                {
                    _dataLock.ExitReadLock();
                }
            }

            var quotaResult = CategoryQuotaService.ApplyCategoryQuotas(results, DatabaseCategoryLimit);
            var newNotifs = quotaResult.Kept.OrderByDescending(n => n.DateCreated).ToList();

            // Discard old, insert new into DB directly
            if (newNotifs.Count == 0 && oldDbIds.Count > 0)
            {
                _logger.LogWarning("History scan returned 0 items (likely because the server is starting and the library is not ready yet). The existing database will not be cleared.");
                return;
            }

            _db.ReplaceAllNotifications(oldDbIds!, newNotifs);
            _db.PurgeOrphanedStates();

            try
            {
                _dataLock.EnterWriteLock();

                // Added between the read above and now: already saved by their own pass, and
                // not in the ids just replaced, so only the in-memory list could lose them.
                var before = new HashSet<string>(oldDbIds, StringComparer.Ordinal);
                var kept = new HashSet<string>(newNotifs.Select(n => n.Id), StringComparer.Ordinal);
                newNotifs.AddRange(_notifications.Where(n => !before.Contains(n.Id) && !kept.Contains(n.Id)));
                _notifications = newNotifs.OrderByDescending(n => n.DateCreated).ToList();
                Interlocked.Increment(ref _versionCounter);
                _logger.LogInformation("Scan complete. {Count} items indexed.", _notifications.Count);
            }
            finally
            {
                if (_dataLock.IsWriteLockHeld)
                {
                    _dataLock.ExitWriteLock();
                }
            }
        }

        private bool IsItemInEnabledLibrary(BaseItem item)
        {
            // Universally filter out virtual/ghost items (uninstalled plugins, missing metadata episodes)
            // Exception: Les éléments provenant de Channels (XFusion VOD) sont virtuels car ce sont des flux.
            if (item.IsVirtualItem && item.ChannelId == Guid.Empty)
            {
                return false;
            }

            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return false;
            }

            // If no libraries are explicitly checked AND no manual IDs
            // The user explicitly requested to only search in active libraries.
            // If neither is configured, we must not track anything (strict confinement).
            if ((config.EnabledLibraries == null || config.EnabledLibraries.Count == 0) &&
                (config.ManualLibraryIds == null || config.ManualLibraryIds.Count == 0))
            {
                // Uniquement autoriser via CategoryMappings s'ils existent et s'ils définissent des LibraryIds valides
                if (config.CategoryMappings != null && config.CategoryMappings.Count > 0)
                {
                    var mapOwners = item.GetAncestorIds().ToArray();
                    foreach (var map in config.CategoryMappings)
                    {
                        if (Guid.TryParse(map.LibraryId, out var mapGuid) && mapOwners.Contains(mapGuid))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            var owners = item.GetAncestorIds().ToArray();

            // Check EnabledLibraries Checkboxes
            if (config.EnabledLibraries != null)
            {
                foreach (var libId in config.EnabledLibraries)
                {
                    if (Guid.TryParse(libId, out var libGuid) && owners.Contains(libGuid))
                    {
                        return true;
                    }
                }
            }

            // Check ManualLibraryIds (can be ID or plain Name)
            if (config.ManualLibraryIds != null && config.ManualLibraryIds.Count > 0)
            {
                foreach (var manualId in config.ManualLibraryIds)
                {
                    if (Guid.TryParse(manualId, out var manualGuid))
                    {
                        if (owners.Contains(manualGuid))
                        {
                            return true;
                        }

                        // Support for Channels (like XFusion VOD/Series)
                        if (item.ChannelId != Guid.Empty && item.ChannelId == manualGuid)
                        {
                            return true;
                        }
                    }
                    else
                    {
                        // Allow exact name matching for folders by checking the ancestors names through the library manager
                        // Since owners contains IDs, let's just query the manager
                        if (_libraryManager != null)
                        {
                            foreach (var ownerId in owners)
                            {
                                var ownerItem = _libraryManager.GetItemById(ownerId);
                                if (ownerItem != null && ownerItem.Name != null && ownerItem.Name.Equals(manualId, StringComparison.OrdinalIgnoreCase))
                                {
                                    return true;
                                }
                            }
                        }
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// The films, episodes and tracks a collection holds: its linked members, and for a member
        /// that is itself a folder — a series, a season, an album — everything under it. Jellyfin's
        /// own walk of a folder adds the linked members but does not descend into them, so a series
        /// placed in a collection would otherwise contribute nothing.
        /// </summary>
        /// <param name="collection">The collection (BoxSet).</param>
        /// <returns>Its members that a notification can be made of.</returns>
        private static List<BaseItem> CollectionMembers(Folder collection)
        {
            static bool Announceable(BaseItem i) => i.GetBaseItemKind() is BaseItemKind.Movie or BaseItemKind.Episode or BaseItemKind.Audio;

            var members = new Dictionary<Guid, BaseItem>();
            foreach (var item in collection.GetRecursiveChildren(Announceable, true))
            {
                members[item.Id] = item;
            }

            foreach (var folder in collection.GetLinkedChildren().OfType<Folder>())
            {
                foreach (var item in folder.GetRecursiveChildren(Announceable, false))
                {
                    members[item.Id] = item;
                }
            }

            return members.Values.ToList();
        }

        /// <summary>
        /// Scans all monitored collections (BoxSets) for newly added items and creates notifications.
        /// Called by <see cref="CollectionScanTask"/> on a periodic schedule.
        /// </summary>
        /// <param name="progress">The progress reporter.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void ScanCollections(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.EnabledCollections == null)
            {
                return;
            }

            if (config.EnabledCollections.Count == 0)
            {
                // Nothing to scan, but the last collection just unchecked must be forgotten: kept,
                // its old member list would announce everything added since when it is checked again.
                SettingsDataRules.ForgetUncheckedCollections(_db, config, Plugin.Instance!.ConfigurationRead);
                return;
            }

            _logger.LogInformation("NotifySync: Starting collection scan ({Count} configured).", config.EnabledCollections.Count);

            int created = 0;
            int idx = 0;

            foreach (var collectionIdStr in config.EnabledCollections)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!Guid.TryParse(collectionIdStr, out var collectionGuid))
                {
                    continue;
                }

                var boxSet = _libraryManager.GetItemById(collectionGuid);
                if (boxSet == null)
                {
                    _logger.LogWarning("NotifySync: Collection {CollectionId} not found, skipped.", collectionIdStr);
                    continue;
                }

                RenameCollectionCards(collectionGuid, boxSet.Name);

                // Read the members through the collection itself. The scan used to look for items
                // with the collection among their ancestors, and Jellyfin never records one there:
                // an item's ancestors are its folders and its library, while collection membership
                // is kept as linked children. Measured on a live 12.1 server, a collection holding
                // one film was scanned as empty — no collection had ever announced anything.
                var children = boxSet is Folder collection ? CollectionMembers(collection) : new List<BaseItem>();

                var currentIds = new HashSet<string>(children.Select(c => c.Id.ToString()), StringComparer.Ordinal);
                var snapshot = _db.GetCollectionSnapshot(collectionIdStr);

                // Stored with the members so a collection that was empty at its first scan is not
                // taken for a new one at every scan after: each title added to it later would be
                // filed as part of the baseline and never announced.
                var toStore = currentIds.Append(CollectionScannedMarker).ToList();

                if (snapshot.Count == 0)
                {
                    // First scan: store the baseline without creating notifications
                    _logger.LogInformation("NotifySync: First scan of collection \"{Name}\" — {Count} items recorded as baseline.", boxSet.Name, currentIds.Count);
                    _db.UpdateCollectionSnapshot(collectionIdStr, toStore);
                }
                else
                {
                    var newIds = currentIds.Except(snapshot).ToList();
                    if (newIds.Count > 0)
                    {
                        var newIdSet = new HashSet<string>(newIds, StringComparer.Ordinal);
                        var newNotifications = new List<NotificationItem>();
                        foreach (var child in children.Where(c => newIdSet.Contains(c.Id.ToString())))
                        {
                            var notif = CreateNotificationFromCollectionItem(child, boxSet.Name, collectionGuid);
                            if (notif != null)
                            {
                                newNotifications.Add(notif);
                            }
                        }

                        // Saved before the snapshot that counts these titles as known: the other
                        // way round, a scan stopped in between lost them for good.
                        if (newNotifications.Count > 0)
                        {
                            MergeAndPersistNotifications(newNotifications);
                            created += newNotifications.Count;
                        }

                        _logger.LogInformation("NotifySync: {Count} new items detected in collection \"{Name}\".", newIds.Count, boxSet.Name);
                    }

                    // Every 15 minutes, an unchanged collection used to be rewritten row by row.
                    if (!snapshot.SetEquals(toStore))
                    {
                        _db.UpdateCollectionSnapshot(collectionIdStr, toStore);
                    }
                }

                idx++;
                progress?.Report((double)idx / config.EnabledCollections.Count * 100);
            }

            // Clean up snapshots for collections removed from configuration
            _db.RemoveStaleCollectionSnapshots(config.EnabledCollections);

            _logger.LogInformation("NotifySync: Collection scan complete. {Count} new notifications.", created);
        }

        /// <summary>
        /// True for the material neither path should ever announce: declared extras, and the
        /// openings, endings and theme tracks Jellyfin files as season-zero episodes or as
        /// audio named after the show.
        /// <para>
        /// Shared because it used to live only in <see cref="CreateNotificationFromItem"/>.
        /// The collection path was a near-copy that had drifted, so a monitored collection
        /// would announce a generic as a new episode — invisible until 5.8.2 made collection
        /// notifications work at all.
        /// </para>
        /// </summary>
        /// <param name="item">The library item under consideration.</param>
        /// <returns><c>true</c> when it must never produce a notification.</returns>
        private static bool IsFillerContent(BaseItem item)
        {
            if (item.ExtraType.HasValue)
            {
                return true;
            }

            // Openings and endings Jellyfin could not classify: they land as season 0, or
            // episode 0, and carry the giveaway in their title.
            if (item is Episode ep && (ep.ParentIndexNumber == 0 || ep.IndexNumber == 0))
            {
                string itemName = ep.Name ?? string.Empty;
                if (itemName.Contains("opening", StringComparison.OrdinalIgnoreCase) || itemName.Contains("ending", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("ncop", StringComparison.OrdinalIgnoreCase) || itemName.Contains("nced", StringComparison.OrdinalIgnoreCase) ||
                    itemName.StartsWith("op ", StringComparison.OrdinalIgnoreCase) || itemName.StartsWith("ed ", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Equals("op", StringComparison.OrdinalIgnoreCase) || itemName.Equals("ed", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("theme", StringComparison.OrdinalIgnoreCase) || itemName.Contains("thème", StringComparison.OrdinalIgnoreCase) ||
                    itemName.Contains("credit", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // Audio tracks used as a series' or film's theme (often Theme.mp3).
            if (item is MediaBrowser.Controller.Entities.Audio.Audio && item.Name != null)
            {
                string itemName = item.Name;
                if (itemName.Equals("theme", StringComparison.OrdinalIgnoreCase) || itemName.Equals("thème", StringComparison.OrdinalIgnoreCase) || itemName.Contains("theme song", StringComparison.OrdinalIgnoreCase) || itemName.Contains("main theme", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Creates a notification from an item found in a monitored collection.
        /// Unlike <see cref="CreateNotificationFromItem"/>, this does NOT check library membership.
        /// </summary>
        private NotificationItem? CreateNotificationFromCollectionItem(BaseItem item, string collectionName, Guid collectionId)
        {
            // Ignorer les dossiers
            if (item.IsFolder || item is Folder)
            {
                return null;
            }

            if (IsFillerContent(item))
            {
                return null;
            }

            try
            {
                var notif = new NotificationItem
                {
                    Id = $"col:{collectionId:N}:{item.Id}",
                    RealItemId = item.Id.ToString(),
                    Name = item.Name ?? "Unknown",
                    Category = collectionName,
                    SeriesName = (item as Episode)?.SeriesName,
                    SeriesId = UsableIdOrNull((item as Episode)?.SeriesId.ToString()),
                    SeasonId = UsableIdOrNull((item as Episode)?.SeasonId.ToString()),

                    // When it joined the collection — which is now, give or take the 15-minute
                    // scan — not when it joined the library. It used to take the item's own
                    // DateCreated, so a film owned for two years and added to a collection today
                    // was born two years old: deleted on creation once the store sits at its
                    // 2000-entry cap, hidden from anyone who had cleared their list since, and
                    // otherwise sorted to the bottom. That is the curated-collection case, the one
                    // where this feature is the only announcement a title will ever get.
                    DateCreated = DateTime.UtcNow,
                    Type = item.GetType().Name,
                    ProductionYear = item.ProductionYear,
                    BackdropImageTags = item.ImageInfos.Where(i => i.Type == ImageType.Backdrop).Select(i => i.DateModified.Ticks.ToString(CultureInfo.InvariantCulture)).ToList(),
                    PrimaryImageTag = item.ImageInfos.Where(i => i.Type == ImageType.Primary).Select(i => i.DateModified.Ticks.ToString(CultureInfo.InvariantCulture)).FirstOrDefault(),
                    IndexNumber = item.IndexNumber,
                    IndexNumberEnd = (item as Episode)?.IndexNumberEnd,
                    ParentIndexNumber = item.ParentIndexNumber,
                    FilePath = item.Path,
                    Size = item.Size
                };

                if (item.GetBaseItemKind() == BaseItemKind.Audio && item is MediaBrowser.Controller.Entities.Audio.Audio audioItem)
                {
                    notif.SeriesName = audioItem.Album;
                    notif.SeriesId = UsableIdOrNull(audioItem.ParentId.ToString());
                }

                return notif;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NotifySync: Failed to create collection notification for item {ItemName}.", item?.Name);
                return null;
            }
        }

        /// <summary>
        /// Name of the monitored library — or channel — an item was picked up through, which
        /// becomes its category when no category mapping claims it.
        /// </summary>
        /// <param name="item">The library item.</param>
        /// <param name="owners">Its ancestor ids, already resolved by the caller.</param>
        /// <param name="config">The plugin configuration.</param>
        /// <returns>The library or channel name, or <c>null</c> when none applies.</returns>
        private string? MonitoredSourceName(BaseItem item, Guid[] owners, PluginConfiguration? config)
        {
            if (config == null)
            {
                return null;
            }

            var monitored = (config.EnabledLibraries ?? Enumerable.Empty<string>())
                .Concat(config.ManualLibraryIds ?? Enumerable.Empty<string>());
            return CollectionRules.MonitoredSourceName(monitored, owners, item.ChannelId, id => _libraryManager.GetItemById(id)?.Name);
        }

        private NotificationItem? CreateNotificationFromItem(BaseItem item)
        {
            if (!IsItemInEnabledLibrary(item))
            {
                return null;
            }

            // Ignore folders (e.g. root VOD/Series categories from XFusion)
            if (item.IsFolder || item is Folder)
            {
                return null;
            }

            if (IsFillerContent(item))
            {
                return null;
            }

            try
            {
                string? category = null;
                var owners = item.GetAncestorIds().ToArray();
                var config = Plugin.Instance?.Configuration;

                if (config != null)
                {
                    foreach (var map in config.CategoryMappings)
                    {
                        if (Guid.TryParse(map.LibraryId, out var libGuid))
                        {
                            if (owners.Contains(libGuid))
                            {
                                category = map.CategoryName;
                                break;
                            }

                            if (item.ChannelId != Guid.Empty && item.ChannelId == libGuid)
                            {
                                category = map.CategoryName;
                                break;
                            }
                        }
                    }
                }

                // No category of its own: file it under the library it was picked up from. It used
                // to fall into one shared "Other" instead — no filters in the bell and a single
                // quota for everything, the opposite of what the quota setting describes. A
                // mapping still wins, so naming and grouping stay the admin's choice.
                category ??= MonitoredSourceName(item, owners, config) ?? "Other";

                var notif = new NotificationItem
                {
                    Id = item.Id.ToString(),
                    Name = item.Name ?? "Unknown",
                    Category = category,
                    SeriesName = (item as Episode)?.SeriesName,
                    SeriesId = UsableIdOrNull((item as Episode)?.SeriesId.ToString()),
                    SeasonId = UsableIdOrNull((item as Episode)?.SeasonId.ToString()),
                    // Never later than now: a date in the future, from a server or NAS clock
                    // set ahead, stayed newer than every read date and kept the badge lit.
                    DateCreated = item.DateCreated.ToUniversalTime() > DateTime.UtcNow ? DateTime.UtcNow : item.DateCreated.ToUniversalTime(),
                    Type = item.GetType().Name,
                    ProductionYear = item.ProductionYear,
                    BackdropImageTags = item.ImageInfos.Where(i => i.Type == ImageType.Backdrop).Select(i => i.DateModified.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList(),
                    PrimaryImageTag = item.ImageInfos.Where(i => i.Type == ImageType.Primary).Select(i => i.DateModified.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault(),
                    IndexNumber = item.IndexNumber,
                    IndexNumberEnd = (item as Episode)?.IndexNumberEnd,
                    ParentIndexNumber = item.ParentIndexNumber,
                    FilePath = item.Path,
                    Size = item.Size
                };

                if (item.GetBaseItemKind() == BaseItemKind.Audio && item is MediaBrowser.Controller.Entities.Audio.Audio audioItem)
                {
                    notif.SeriesName = audioItem.Album;
                    notif.SeriesId = UsableIdOrNull(audioItem.ParentId.ToString());
                }

                return notif;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NotifySync: Failed to create notification for item {ItemName}.", item?.Name);
                return null;
            }
        }
    }
}
