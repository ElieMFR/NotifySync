using System;
using System.Collections.Generic;
using System.Linq;

namespace NotifySync
{
    /// <summary>
    /// What clearing one tab of the bell takes.
    /// </summary>
    public static class CategoryClearRules
    {
        /// <summary>
        /// The ids of every title of a tab, whatever the quota sends to the bell.
        /// </summary>
        /// <param name="view">Everything the account's bell may show, before the quota.</param>
        /// <param name="favoriteIds">The ids the account counts as favorites.</param>
        /// <param name="category">The category of the tab.</param>
        /// <param name="favorites">True for the "Favorites" tab.</param>
        /// <returns>The notification ids to dismiss.</returns>
        public static IReadOnlyList<string> Select(IEnumerable<NotificationItem> view, ISet<string> favoriteIds, string? category, bool favorites)
            => view.Where(n => favorites ? favoriteIds.Contains(n.Id) : string.Equals(n.Category, category, StringComparison.Ordinal))
                .Select(n => n.Id)
                .Distinct()
                .ToList();
    }
}
