using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace NotifySync
{
    /// <summary>
    /// API Controller for NotifySync notifications.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("NotifySync")]
    public class NotifyController : ControllerBase
    {
        /// <summary>
        /// How long a notification may stay hidden while Jellyfin is still identifying the item.
        /// A ceiling, not a delay: the moment the metadata lands the notification appears on the
        /// next refresh. Past it the item is shown whatever state it is in — being told late
        /// beats never being told.
        /// <para>
        /// Five minutes, from two sequences measured on a live server the same evening: one
        /// metadata pass landed about a minute after the items were created, another only
        /// thirteen minutes later because it rode on a subsequent scan. Too short releases items
        /// while they are still raw, which is the very thing this avoids; too long delays a title
        /// Jellyfin will never identify. Nothing is lost either way, only postponed.
        /// </para>
        /// </summary>
        private const int ResolveGraceMinutes = 5;

        // Ceiling on a list of ids sent by the bell: room for some 25,000 of them.
        private const long MaxIdListBytes = 1024 * 1024;

        /// <summary>
        /// Fragments Jellyfin leaves in a title while the item is still named after its folder.
        /// Their presence means the metadata has not been applied yet.
        /// </summary>
        private static readonly string[] UnresolvedNameMarkers =
        {
            "{tmdb-", "{tmdbid-", "[tmdb-", "[tmdbid-",
            "{tvdb-", "{tvdbid-", "[tvdb-", "[tvdbid-",
            "{imdb-", "{imdbid-", "[imdb-", "[imdbid-",
            "{anidb-", "[anidb-"
        };

        private static readonly ConcurrentDictionary<string, byte[]> UserViewCache = new ();
        private static readonly ConcurrentDictionary<string, long> UserActionThrottle = new ();
        private static readonly Lazy<string?> _clientJsLazy = new (() =>
        {
            var assembly = typeof(NotifyController).Assembly;
            const string ResourceName = "NotifySync.client.js";
            using var stream = assembly.GetManifestResourceStream(ResourceName);
            if (stream == null)
            {
                return null;
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });

        private static long _lastRefreshTime;
        private static long _lastCollectionScanTime;
        private static ILogger<NotifyController>? _staticLogger;

        private readonly IUserManager _userManager;
        private readonly ILibraryManager _libraryManager;
        private readonly IUserDataManager _userDataManager;
        private readonly ILogger<NotifyController> _logger;
        private static readonly object _refreshLock = new ();

        /// <summary>
        /// Initializes a new instance of the <see cref="NotifyController"/> class.
        /// </summary>
        /// <param name="userManager">The user manager.</param>
        /// <param name="libraryManager">The library manager.</param>
        /// <param name="userDataManager">The user data manager.</param>
        /// <param name="logger">The logger.</param>
        public NotifyController(
            IUserManager userManager,
            ILibraryManager libraryManager,
            IUserDataManager userDataManager,
            ILogger<NotifyController> logger)
        {
            _userManager = userManager;
            _libraryManager = libraryManager;
            _userDataManager = userDataManager;
            _logger = logger;
            Interlocked.CompareExchange(ref _staticLogger, logger, null);
        }

        /// <summary>
        /// Triggers a manual refresh of the notification history.
        /// </summary>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("Refresh")]
        public ActionResult Refresh()
        {
            if (!AccessRules.IsAdministrator(User))
            {
                return Forbid();
            }

            _logger.LogInformation("NotifySync: Manual refresh requested from the interface.");
            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(_refreshLock, TimeSpan.FromSeconds(5), ref lockTaken);
                if (!lockTaken)
                {
                    _logger.LogWarning("NotifySync: Refresh skipped, lock is busy.");
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, "System busy.");
                }

                var now = DateTime.UtcNow;
                if ((now - new DateTime(_lastRefreshTime)).TotalSeconds < 30)
                {
                    _logger.LogWarning("NotifySync: Refresh rate-limited.");
                    return StatusCode(429, "Please wait 30 seconds.");
                }

                _lastRefreshTime = now.Ticks;
            }
            finally
            {
                if (lockTaken)
                {
                    Monitor.Exit(_refreshLock);
                }
            }

            if (NotificationManager.Instance != null)
            {
                _logger.LogInformation("NotifySync: Starting manual history scan...");
                UserViewCache.Clear();
                _ = Task.Run(() =>
                {
                    try
                    {
                        NotificationManager.Instance!.ManualHistoryScan(new Progress<double>(), CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _staticLogger?.LogError(ex, "NotifySync: Manual history scan failed.");
                    }
                });
                return Ok(new { Message = "Refresh started" });
            }

            _logger.LogError("NotifySync: NotificationManager.Instance is null during refresh!");
            return StatusCode(500, "Manager not initialized.");
        }

        /// <summary>
        /// Triggers a manual scan of monitored collections (BoxSets) for newly added items.
        /// Useful when the admin just added a collection to monitor and doesn't want to
        /// wait for the 15-minute interval trigger of <see cref="CollectionScanTask"/>.
        /// Admin-only and rate-limited like the history refresh endpoint.
        /// </summary>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("ScanCollections")]
        public ActionResult ScanCollectionsNow()
        {
            if (!AccessRules.IsAdministrator(User))
            {
                return Forbid();
            }

            _logger.LogInformation("NotifySync: Manual collection scan requested from the interface.");

            if (NotificationManager.Instance == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Manager not initialized.");
            }

            // Tell the caller upfront when no collection is monitored, so the UI can
            // explain "nothing to scan" instead of silently claiming success.
            var enabledCollections = Plugin.Instance?.Configuration?.EnabledCollections;
            if (enabledCollections == null || enabledCollections.Count == 0)
            {
                return Ok(new { Message = "No collections monitored", NoCollections = true });
            }

            var nowTicks = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref _lastCollectionScanTime);
            if (new TimeSpan(nowTicks - last).TotalSeconds < 30
                || Interlocked.CompareExchange(ref _lastCollectionScanTime, nowTicks, last) != last)
            {
                _logger.LogWarning("NotifySync: Collection scan rate-limited.");
                return StatusCode(429, "Please wait 30 seconds.");
            }

            _ = Task.Run(() =>
            {
                try
                {
                    NotificationManager.Instance.ScanCollections(new Progress<double>(), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _staticLogger?.LogError(ex, "NotifySync: Manual collection scan failed.");
                }
            });
            return Ok(new { Message = "Collection scan started" });
        }

        /// <summary>
        /// Serves the client-side script for NotifySync.
        /// </summary>
        /// <returns>The javascript file.</returns>
        [HttpGet("Client.js")]
        [AllowAnonymous]
        [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any)]
        public ActionResult GetClientJs()
        {
            var js = _clientJsLazy.Value;
            if (js == null)
            {
                _logger.LogError("NotifySync: Embedded resource client.js not found!");
                return NotFound();
            }

            return Content(js, "application/javascript");
        }

        /// <summary>
        /// Gets notification data for a specific user.
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        /// <returns>An ActionResult containing the notification data.</returns>
        [HttpGet("Data")]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public ActionResult GetData([FromQuery] string userId)
        {
            if (NotificationManager.Instance == null)
            {
                return Ok(Array.Empty<object>());
            }

            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out _))
            {
                return BadRequest("Invalid UserId");
            }

            if (!IsAuthorizedForUser(userId))
            {
                _logger.LogWarning("NotifySync: GetData access denied for user {UserId}.", userId);
                return Forbid();
            }

            _logger.LogDebug("NotifySync: GetData requested for {UserId}.", userId);

            try
            {
                var normalizedId = NormalizeId(userId);
                var hash = NotificationManager.Instance.GetVersionHash(normalizedId);

                // Holding an item back until Jellyfin has identified it is a time-based decision
                // and the cache key is not: without this the view would stay frozen in the hidden
                // state until something else in the library changed, and the ceiling meant to
                // release it would never fire. Deliberately coarser than the real test — which
                // needs the live item — because a key that rotates too often costs one render,
                // while one that rotates too rarely would keep a title out of the bell for good.
                if (NotificationManager.Instance.HasNotificationNewerThan(DateTime.UtcNow.AddMinutes(-ResolveGraceMinutes)))
                {
                    hash += "-w" + (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute).ToString(CultureInfo.InvariantCulture);
                }

                // ETag 304 support: if client already has this version, skip serialization
                // Sent quoted, as HTTP requires: a proxy compressing on the fly (nginx with gzip)
                // drops an unquoted ETag, and the bell then never got a 304 behind it. Read back
                // without the quotes or a weak marker, so a client still holding an old bare
                // value keeps matching.
                var ifNoneMatch = Request.Headers["If-None-Match"].ToString().Trim();
                if (ifNoneMatch.StartsWith("W/", StringComparison.Ordinal))
                {
                    ifNoneMatch = ifNoneMatch.Substring(2);
                }

                ifNoneMatch = ifNoneMatch.Trim('"');
                if (!string.IsNullOrEmpty(ifNoneMatch) && ifNoneMatch == hash)
                {
                    return StatusCode(304);
                }

                string cacheKey = normalizedId + "_" + hash;

                if (UserViewCache.TryGetValue(cacheKey, out var cachedData))
                {
                    Response.Headers["ETag"] = "\"" + hash + "\"";
                    return new FileContentResult(cachedData, "application/json");
                }

                var allNotifs = NotificationManager.Instance.GetRecentNotifications();
                var user = _userManager.GetUserById(Guid.Parse(userId));
                if (user == null)
                {
                    return NotFound();
                }

                // Load per-user read/dismissed states
                var userStates = NotificationManager.Instance.Db.GetUserStates(normalizedId);
                var (filtered, favoriteIds, itemNotFound, filteredNotVisible) = FilterForUser(allNotifs, user, userId, userStates);

                // Clone only the filtered items and apply per-user read state
                var categoryOrder = BuildCategoryOrder(Plugin.Instance?.Configuration);
                int maxItems = Plugin.Instance?.Configuration?.MaxItems ?? 10;
                var filteredClones = new List<NotificationItem>(filtered.Count);
                foreach (var n in filtered)
                {
                    var clone = n.Clone();
                    userStates.TryGetValue(clone.Id, out var readState);
                    clone.IsRead = readState.IsRead && !IsBumpedSinceRead(n, readState.ReadAt);
                    clone.IsFavorite = favoriteIds.Contains(clone.Id);
                    clone.CategoryOrder = categoryOrder.TryGetValue(clone.Category, out var rank) ? rank : null;
                    clone.CardQuota = maxItems;
                    filteredClones.Add(clone);
                }

                var filteredList = filteredClones.OrderByDescending(n => n.DateCreated).ToList();
                var quotaResult = CategoryQuotaService.ApplyCategoryQuotas(filteredList, maxItems);
                filteredList = quotaResult.Kept.ToList();

                _logger.LogDebug(
                    "NotifySync GetData: Total={Total}, NotFound={NotFound}, NotVisible={NotVisible}, Result: {Cats}",
                    allNotifs.Count,
                    itemNotFound,
                    filteredNotVisible,
                    string.Join(", ", filteredList.GroupBy(n => n.Category).Select(g => $"{g.Key}={g.Count()}")));

                byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(filteredList, PluginJsonContext.Default.ListNotificationItem);

                // Evict stale entries for this user before inserting new one
                InvalidateUserCache(normalizedId);
                UserViewCache[cacheKey] = serialized;

                // Purge cache if it grows too large (safety net)
                if (UserViewCache.Count > 500)
                {
                    UserViewCache.Clear();
                    UserViewCache[cacheKey] = serialized;
                }

                Response.Headers["ETag"] = "\"" + hash + "\"";
                return new FileContentResult(serialized, "application/json");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NotifySync: Error retrieving data for user {UserId}.", userId);
                return StatusCode(500, "Internal error.");
            }
        }

        /// <summary>
        /// Sets the cleared timestamp for a user.
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        /// <param name="date">The ISO date string (optional, defaults to now).</param>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("Clear/{userId}")]
        public ActionResult SetCleared([FromRoute] string userId, [FromQuery] string? date)
        {
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out _))
            {
                return BadRequest("Invalid UserId");
            }

            if (!IsAuthorizedForUser(userId))
            {
                return Forbid();
            }

            DateTime dt = string.IsNullOrEmpty(date) || !DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsedDate)
                ? DateTime.UtcNow
                : parsedDate;

            // A future date would permanently suppress the user's own notifications
            // (every new item would be "older" than the cleared cutoff). Clamp to now.
            var utcNow = DateTime.UtcNow;
            if (dt.ToUniversalTime() > utcNow)
            {
                dt = utcNow;
            }

            long timestamp = dt.Ticks;

            var normalizedId = NormalizeId(userId);
            NotificationManager.Instance?.SetUserCleared(userId, timestamp);

            // Bump the per-user state version like MarkRead/Dismiss do — without this,
            // the user's OTHER devices keep an ETag that still matches and receive 304,
            // so the cleared notifications never disappear on them.
            NotificationManager.Instance?.IncrementUserStateVersion(normalizedId);
            InvalidateUserCache(normalizedId);

            return Ok();
        }

        /// <summary>
        /// Marks notifications as read for a user (server-side persistent state).
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("MarkRead")]
        [RequestSizeLimit(MaxIdListBytes)]
        public async Task<ActionResult> MarkRead([FromQuery] string userId)
        {
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out _))
            {
                return BadRequest("Invalid UserId");
            }

            if (!IsAuthorizedForUser(userId))
            {
                return Forbid();
            }

            try
            {
                using var reader = new StreamReader(Request.Body);
                var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                var itemIds = JsonSerializer.Deserialize(body, PluginJsonContext.Default.ListString);
                if (itemIds == null || itemIds.Count == 0)
                {
                    return BadRequest("Empty item list");
                }

                if (NotificationManager.Instance == null)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, "Manager not initialized.");
                }

                var normalizedUserId = NormalizeId(userId);
                if (IsUserThrottled(normalizedUserId + ":read"))
                {
                    return StatusCode(429, "Too many requests.");
                }

                var knownIds = NotificationManager.Instance.ResolveNotificationIds(itemIds);
                if (knownIds.Count > 0)
                {
                    NotificationManager.Instance.Db.BulkSetRead(normalizedUserId, knownIds);
                    NotificationManager.Instance.IncrementUserStateVersion(normalizedUserId);
                    InvalidateUserCache(normalizedUserId);
                }

                return Ok();
            }
            catch (BadHttpRequestException ex)
            {
                // The body passed the size limit: 413, not an error of ours.
                return StatusCode(ex.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NotifySync: Error in MarkRead for user {UserId}.", userId);
                return StatusCode(500, "Internal error.");
            }
        }

        /// <summary>
        /// Dismisses a single notification for a user.
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        /// <param name="itemId">The notification item identifier.</param>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("Dismiss/{userId}/{itemId}")]
        public ActionResult Dismiss([FromRoute] string userId, [FromRoute] string itemId)
        {
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out _)
                || string.IsNullOrEmpty(itemId))
            {
                return BadRequest("Invalid UserId or ItemId");
            }

            if (!IsAuthorizedForUser(userId))
            {
                return Forbid();
            }

            if (NotificationManager.Instance == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Manager not initialized.");
            }

            // Each action has its own clock, and dismissing allows a quick succession. Sharing
            // one 500 ms window with MarkRead turned two swipes in a row — or a swipe right
            // after opening the bell, which marks everything read — into a 429, and the card
            // the user had just swiped away came back.
            var normalizedUserId = NormalizeId(userId);
            if (IsUserThrottled(normalizedUserId + ":dismiss", 150))
            {
                return StatusCode(429, "Too many requests.");
            }

            // Resolve group dismiss: if itemId is a SeriesId, find all episode IDs (no clone overhead).
            // One transaction for the lot rather than a connection per episode.
            var idsToDismiss = NotificationManager.Instance.ResolveNotificationIds(new[] { itemId });
            if (idsToDismiss.Count > 0)
            {
                NotificationManager.Instance.Db.BulkSetDismissed(normalizedUserId, idsToDismiss);
            }

            NotificationManager.Instance.IncrementUserStateVersion(normalizedUserId);
            InvalidateUserCache(normalizedUserId);
            return Ok();
        }

        /// <summary>
        /// Dismisses multiple notifications for a user in a single request.
        /// Bypasses the per-item throttle by using a bulk database operation.
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("BulkDismiss/{userId}")]
        [RequestSizeLimit(MaxIdListBytes)]
        public async Task<ActionResult> BulkDismiss([FromRoute] string userId)
        {
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out _))
            {
                return BadRequest("Invalid UserId");
            }

            if (!IsAuthorizedForUser(userId))
            {
                return Forbid();
            }

            if (NotificationManager.Instance == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Manager not initialized.");
            }

            try
            {
                using var reader = new StreamReader(Request.Body);
                var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                var itemIds = JsonSerializer.Deserialize(body, PluginJsonContext.Default.ListString);
                if (itemIds == null || itemIds.Count == 0)
                {
                    return BadRequest("Empty item list");
                }

                // Cap to a reasonable maximum to prevent abuse
                if (itemIds.Count > 500)
                {
                    return BadRequest("Too many items (max 500).");
                }

                var normalizedUserId = NormalizeId(userId);

                // Resolve group IDs: each itemId might be a SeriesId that maps to multiple episode IDs.
                // Nothing known is not an error: the card may have left the bell meanwhile, and a
                // refusal would put it back on screen.
                var allIds = NotificationManager.Instance.ResolveNotificationIds(itemIds);
                if (allIds.Count > 0)
                {
                    NotificationManager.Instance.Db.BulkSetDismissed(normalizedUserId, allIds);
                    NotificationManager.Instance.IncrementUserStateVersion(normalizedUserId);
                    InvalidateUserCache(normalizedUserId);
                }

                _logger.LogDebug("NotifySync : BulkDismiss {Count} items for user {UserId}.", allIds.Count, userId);
                return Ok();
            }
            catch (BadHttpRequestException ex)
            {
                return StatusCode(ex.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NotifySync: Error in BulkDismiss for user {UserId}.", userId);
                return StatusCode(500, "Internal error.");
            }
        }

        /// <summary>
        /// Dismisses every notification of one tab of a user's bell, including the older ones the
        /// quota does not send: left alone, they would step up into the emptied tab.
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        /// <param name="category">The category of the tab.</param>
        /// <param name="favorites">True for the "Favorites" tab, which has no category of its own.</param>
        /// <returns>An ActionResult indicating the status.</returns>
        [HttpPost("ClearCategory/{userId}")]
        public ActionResult ClearCategory([FromRoute] string userId, [FromQuery] string? category, [FromQuery] bool favorites = false)
        {
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var userGuid)
                || (string.IsNullOrEmpty(category) && !favorites))
            {
                return BadRequest("Invalid UserId or category");
            }

            if (!IsAuthorizedForUser(userId))
            {
                return Forbid();
            }

            if (NotificationManager.Instance == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Manager not initialized.");
            }

            try
            {
                var user = _userManager.GetUserById(userGuid);
                if (user == null)
                {
                    return NotFound();
                }

                var normalizedUserId = NormalizeId(userId);
                var userStates = NotificationManager.Instance.Db.GetUserStates(normalizedUserId);
                var view = FilterForUser(NotificationManager.Instance.GetRecentNotifications(), user, userId, userStates);
                var ids = CategoryClearRules.Select(view.Filtered, view.FavoriteIds, category, favorites);
                if (ids.Count > 0)
                {
                    NotificationManager.Instance.Db.BulkSetDismissed(normalizedUserId, ids);
                    NotificationManager.Instance.IncrementUserStateVersion(normalizedUserId);
                    InvalidateUserCache(normalizedUserId);
                }

                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NotifySync: Error in ClearCategory for user {UserId}.", userId);
                return StatusCode(500, "Internal error.");
            }
        }

        /// <summary>
        /// Gets the list of recently deleted items (admin only, shown in config page).
        /// </summary>
        /// <param name="limit">Maximum number of records to return.</param>
        /// <param name="offset">Number of records to skip.</param>
        /// <returns>An ActionResult containing the list of deleted items.</returns>
        [HttpGet("DeletedItems")]
        public ActionResult GetDeletedItems([FromQuery] int limit = 200, [FromQuery] int offset = 0)
        {
            if (!AccessRules.IsAdministrator(User))
            {
                return Forbid();
            }

            // Cap parameters to safe bounds
            limit = Math.Clamp(limit, 1, 500);
            offset = Math.Max(offset, 0);

            if (NotificationManager.Instance == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Manager not initialized.");
            }

            var items = NotificationManager.Instance.Db.GetDeletedItems(limit, offset);
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(items, PluginJsonContext.Default.ListDeletedItemRecord);
            return new FileContentResult(serialized, "application/json");
        }

        private static string NormalizeId(string userId) => IdHelper.NormalizeId(userId);

        // What one account's bell may show, before the quota, with the ids it counts as
        // favorites. The last two numbers only serve the debug log.
        private (List<NotificationItem> Filtered, HashSet<string> FavoriteIds, int NotFound, int NotVisible) FilterForUser(
            IEnumerable<NotificationItem> allNotifs,
            User user,
            string userId,
            Dictionary<string, (bool IsRead, bool IsDismissed, DateTime? ReadAt)> userStates)
        {
            long clearedUntil = NotificationManager.Instance!.GetUserCleared(userId);

            // A collection taken out of the settings keeps its rows in the database until the
            // next regeneration: hidden here, with its tab, as soon as it is unchecked.
            var monitoredCollections = CollectionRules.MonitoredSet(Plugin.Instance?.Configuration?.EnabledCollections);

            var filtered = new List<NotificationItem>();
            int filteredNotVisible = 0;
            int itemNotFound = 0;

            // Phase 1: cheap filters (no DB/library calls) to reduce N+1 impact
            var candidates = new List<NotificationItem>();
            foreach (var n in allNotifs)
            {
                userStates.TryGetValue(n.Id, out var state);
                if (state.IsDismissed)
                {
                    continue;
                }

                if (n.DateCreated.ToUniversalTime().Ticks <= clearedUntil)
                {
                    continue;
                }

                if (CollectionRules.IsFromUnmonitoredCollection(n.Id, monitoredCollections))
                {
                    continue;
                }

                candidates.Add(n);
            }

            // Per-request favorites lookup: an item is "favorite" when the user
            // favorited the item itself OR its parent series/album — marking the
            // series is enough to light up all its episodes. The series check is
            // cached so each unique series costs at most one extra lookup.
            var favoriteIds = new HashSet<string>(StringComparer.Ordinal);
            var seriesFavCache = new Dictionary<string, bool>(StringComparer.Ordinal);

            // One admin switch for every favorite: with it off nothing is starred and the
            // "Favorites" filter never appears. Music by a favorite artist counts too: the
            // artists the user favorited are listed with one read-only query, on the first
            // track met: reading each artist by name would go through GetArtist, which
            // creates the artist item when the library has none.
            bool favoritesOn = Plugin.Instance?.Configuration?.FavoritesInBell == true;
            HashSet<string>? favoriteArtists = null;

            // A collection card also needs its collection to be visible: one lookup per collection.
            var collectionAccess = new Dictionary<Guid, bool>();
            bool CanSeeCollection(Guid id)
            {
                if (!collectionAccess.TryGetValue(id, out var visible))
                {
                    // IsVisible, not IsVisibleStandalone: the rating and the tags. The latter would
                    // hide every collection from an account limited to some libraries.
                    var collection = _libraryManager.GetItemById(id);
                    visible = collection != null && collection.IsVisible(user);
                    collectionAccess[id] = visible;
                }

                return visible;
            }

            // Phase 2: library lookups only on remaining candidates
            foreach (var n in candidates)
            {
                // A collection notification carries a synthetic id — "col:{collection}:{item}" —
                // and the real Jellyfin item in RealItemId. The string overload of GetItemById
                // is `GetItemById(new Guid(id))`, so handing it the synthetic id threw
                // FormatException and the catch below turned the WHOLE response into a 500:
                // one monitored collection was enough to take the bell down for every user,
                // permanently, because the row survives restarts. Never call it with an id
                // that is not a GUID.
                BaseItem? item = null;
                if (IsResolvableId(n.RealItemId))
                {
                    item = _libraryManager.GetItemById(n.RealItemId);
                }
                else if (IsResolvableId(n.Id))
                {
                    item = _libraryManager.GetItemById(n.Id);
                }

                if (item == null)
                {
                    // Item was deleted from Jellyfin but the notification is still in DB.
                    // We cannot enforce the visibility check on a missing item, so showing
                    // the notification would leak its metadata (title, year, series, etc.)
                    // to every user — including those who never had access to that library.
                    // Skip orphans entirely.
                    itemNotFound++;
                    continue;
                }

                // IsVisibleStandalone, not IsVisible. IsVisible only weighs the parental rating
                // and the tags; whether this user may open the library the item lives in is
                // decided by IsVisibleStandalone — the rule Jellyfin itself applies before it
                // hands an item to a user. With IsVisible, an account denied a library still
                // found that library's new titles in its bell: measured on a production server,
                // three restricted accounts received 137 to 402 such notifications, each one a
                // 404 for that same account in Jellyfin.
                if (!item.IsVisibleStandalone(user) || CollectionRules.IsFromHiddenCollection(n.Id, CanSeeCollection))
                {
                    filteredNotVisible++;
                    continue;
                }

                if (IsStillResolving(n, item, NotificationManager.Instance!.FirstSeen(n.Id)))
                {
                    continue;
                }

                var userData = _userDataManager.GetUserData(user, item);
                if (userData != null && userData.Played && !IsUpgradeSincePlay(n, userData))
                {
                    continue;
                }

                bool isFav = favoritesOn && userData?.IsFavorite == true;
                // IsNullOrEmpty is not enough: rows written before 5.7.19 can hold an
                // all-zeros GUID (an episode scanned before its series was linked), a
                // non-empty string that GetItemById rejects with ArgumentException —
                // which aborted the whole response during library scans.
                if (favoritesOn && !isFav && IsResolvableId(n.SeriesId))
                {
                    if (!seriesFavCache.TryGetValue(n.SeriesId, out isFav))
                    {
                        var seriesItem = _libraryManager.GetItemById(n.SeriesId);
                        isFav = seriesItem != null && _userDataManager.GetUserData(user, seriesItem)?.IsFavorite == true;
                        seriesFavCache[n.SeriesId] = isFav;
                    }
                }

                if (favoritesOn && !isFav && item is Audio track)
                {
                    favoriteArtists ??= FavoriteRules.NameSet(
                        _libraryManager.GetItemList(new InternalItemsQuery(user)
                        {
                            IncludeItemTypes = new[] { BaseItemKind.MusicArtist },
                            IsFavorite = true,
                            Recursive = true,
                        }).Select(a => a.Name));
                    isFav = FavoriteRules.IsByFavoriteArtist(track.Artists.Concat(track.AlbumArtists), favoriteArtists);
                }

                if (isFav)
                {
                    favoriteIds.Add(n.Id);
                }

                filtered.Add(n);
            }

            return (filtered, favoriteIds, itemNotFound, filteredNotVisible);
        }

        /// <summary>
        /// Position of each category in the admin's category list — the order the up and down
        /// arrows set, which the bell follows for its filters. A name used by several mappings
        /// keeps its first position. Read at every render rather than stored, so a new order
        /// applies to notifications that already exist.
        /// </summary>
        /// <param name="config">The plugin configuration.</param>
        /// <returns>Category name to position, from 0.</returns>
        private static Dictionary<string, int> BuildCategoryOrder(PluginConfiguration? config)
        {
            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var map in config?.CategoryMappings ?? Enumerable.Empty<CategoryMapping>())
            {
                if (!string.IsNullOrEmpty(map.CategoryName))
                {
                    order.TryAdd(map.CategoryName, order.Count);
                }
            }

            return order;
        }

        /// <summary>
        /// True when the identifier can actually be resolved by the library manager —
        /// i.e. a real GUID, not null/empty and not the all-zeros GUID.
        /// </summary>
        /// <param name="id">The identifier to test.</param>
        /// <returns><c>true</c> when the id is usable.</returns>
        private static bool IsResolvableId([NotNullWhen(true)] string? id)
            => !string.IsNullOrEmpty(id) && Guid.TryParse(id, out var g) && g != Guid.Empty;

        /// <summary>
        /// True while Jellyfin is still working out what an item is, and recent enough that the
        /// answer is plausibly still coming.
        /// <para>
        /// A scan creates items before it identifies them. An episode arrives before it is linked
        /// to its series — measured at about a minute apart — so the bell has nothing to group it
        /// by. A film arrives named after its folder, "… (2002) {tmdb-672}", with no poster. Both
        /// look broken for a moment and then fix themselves.
        /// </para>
        /// <para>
        /// Nothing is lost by waiting: the notification exists throughout, it is only held back
        /// from display, and the ceiling releases it even if the metadata never lands.
        /// </para>
        /// </summary>
        /// <param name="n">The notification to test.</param>
        /// <param name="item">The live Jellyfin item, already resolved for the visibility check.</param>
        /// <param name="firstSeenUtc">When the bell first saw it; null for one loaded at startup.</param>
        /// <returns><c>true</c> while it should stay out of the bell.</returns>
        private static bool IsStillResolving(NotificationItem n, BaseItem item, DateTime? firstSeenUtc)
        {
            // Past the ceiling nothing is held back any longer, whatever state it is in. Counted
            // from when the bell first saw the item, not from the item's own date: that one is
            // the file's creation time, often older than the scan that finds it — a download
            // finished an hour earlier was released at once, half identified.
            var since = firstSeenUtc ?? n.DateCreated.ToUniversalTime();
            if (DateTime.UtcNow - since >= TimeSpan.FromMinutes(ResolveGraceMinutes))
            {
                return false;
            }

            // An episode with no series yet cannot be grouped and has no artwork to show. Once
            // linked, its title can still be its file's name — "Breaking Bad - S02E07" — until
            // Jellyfin's metadata pass reaches the episode itself, moments later.
            if (string.Equals(n.Type, "Episode", StringComparison.Ordinal))
            {
                return string.IsNullOrEmpty(n.SeriesId) || IsNamedAfterItsFile(n);
            }

            // No external id means Jellyfin has not matched this against a provider yet — the
            // authoritative signal, except where the id is written into the folder name, which
            // Jellyfin reads at once and where the next test takes over. Films only: music is
            // matched by a provider only when one is configured for it, which many libraries
            // never do, and requiring an id there would delay every track to the ceiling.
            if (string.Equals(n.Type, "Movie", StringComparison.Ordinal)
                && (item.ProviderIds == null || item.ProviderIds.Count == 0))
            {
                return true;
            }

            // A title still named after its folder — "Harry Potter and the Chamber of Secrets
            // (2002) {tmdb-672}" — is one Jellyfin has not applied metadata to. Showing it spells
            // a provider id out to every user and is replaced by the real title minutes later.
            if (LooksLikeAnUnresolvedFolderName(n.Name))
            {
                return true;
            }

            // No artwork yet: the card would be a grey placeholder that fills in shortly.
            return !item.ImageInfos.Any(i => i.Type == ImageType.Primary);
        }

        /// <summary>
        /// True when the title the bell would show is still the file's name, which a new episode
        /// carries until Jellyfin applies its metadata. Read from the notification, not from the
        /// live item: the notification is what the bell displays, and it is refreshed only once
        /// Jellyfin has saved the item.
        /// </summary>
        /// <param name="n">The notification to test.</param>
        /// <returns><c>true</c> while the title is the file's name.</returns>
        private static bool IsNamedAfterItsFile(NotificationItem n)
            => !string.IsNullOrEmpty(n.FilePath)
                && string.Equals(n.Name, Path.GetFileNameWithoutExtension(n.FilePath), StringComparison.Ordinal);

        /// <summary>
        /// True when a title still carries the provider id its folder is named with, which
        /// Jellyfin drops once it has identified the item.
        /// </summary>
        /// <param name="name">The title as it currently stands.</param>
        /// <returns><c>true</c> when the name is still the raw folder name.</returns>
        private static bool LooksLikeAnUnresolvedFolderName(string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            foreach (var marker in UnresolvedNameMarkers)
            {
                if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when the notification carries an upgrade that landed *after* the user last
        /// played the item — the only case where a watched item should stay in the bell.
        /// <para>
        /// Upgrade detection bumps <c>DateCreated</c> to the moment the replacement was
        /// spotted, so comparing it to the last play date separates the two cases the flag
        /// alone cannot: watched then upgraded (still worth showing) from upgraded then
        /// watched (already consumed, hide it). When Jellyfin has no play date — an item
        /// marked played by hand — the upgrade is kept visible rather than silently dropped.
        /// </para>
        /// </summary>
        /// <param name="n">The notification being filtered.</param>
        /// <param name="userData">The current user's data for the underlying item.</param>
        /// <returns><c>true</c> when the item must survive the played filter.</returns>
        private static bool IsUpgradeSincePlay(NotificationItem n, UserItemData userData)
        {
            if (!n.IsUpgrade)
            {
                return false;
            }

            return userData.LastPlayedDate == null
                || n.DateCreated.ToUniversalTime() > userData.LastPlayedDate.Value.ToUniversalTime();
        }

        /// <summary>
        /// True when the notification was bumped to the top *after* the user last read it,
        /// which makes it unread again so the bell counter lights up for the upgrade.
        /// </summary>
        /// <param name="n">The notification being filtered.</param>
        /// <param name="readAt">When the user last marked it read, if ever.</param>
        /// <returns><c>true</c> when the stored read state is stale.</returns>
        private static bool IsBumpedSinceRead(NotificationItem n, DateTime? readAt)
            => readAt.HasValue && n.DateCreated.ToUniversalTime() > readAt.Value.ToUniversalTime();

        private bool IsAuthorizedForUser(string userId)
        {
            var access = AccessRules.CheckUserAccess(User, userId, out var currentUserId);
            switch (access)
            {
                case UserAccess.Allowed:
                    return true;
                case UserAccess.NoIdentity:
                    _logger.LogWarning("NotifySync: No user identity found in the request principal.");
                    return false;
                default:
                    _logger.LogWarning("NotifySync: Authorization denied. Current: {Current}, Requested: {Requested}.", currentUserId, userId);
                    return false;
            }
        }

        private static bool IsUserThrottled(string userId, int minIntervalMs = 500)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool throttled = false;
            UserActionThrottle.AddOrUpdate(
                userId,
                now,
                (_, last) =>
                {
                    if ((now - last) < minIntervalMs)
                    {
                        throttled = true;
                        return last;
                    }

                    return now;
                });

            // Periodic purge: remove stale entries older than 60 seconds
            if (UserActionThrottle.Count > 100)
            {
                foreach (var kvp in UserActionThrottle)
                {
                    if ((now - kvp.Value) > 60_000)
                    {
                        UserActionThrottle.TryRemove(kvp.Key, out _);
                    }
                }
            }

            return throttled;
        }

        /// <summary>
        /// Invalidates the view cache for a specific user.
        /// </summary>
        /// <param name="userId">The user identifier.</param>
        internal static void InvalidateUserCache(string userId)
        {
            var prefix = userId + "_";
            // Enumerate the dictionary itself, never a ToList() copy: ToList sizes its array from
            // Count, then copies, and another request writing in between made the copy fail —
            // ArgumentException or NullReferenceException, and the bell got a 500 (three times in
            // three days on a 12.2 server). The enumerator is safe while others add and remove.
            foreach (var kvp in UserViewCache)
            {
                if (kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    UserViewCache.TryRemove(kvp.Key, out _);
                }
            }
        }
    }
}
