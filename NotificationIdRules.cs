using System;
using System.Collections.Generic;
using System.Linq;

namespace NotifySync
{
    /// <summary>
    /// Turns the ids a client sends into the ids whose state may be written.
    /// </summary>
    internal static class NotificationIdRules
    {
        /// <summary>
        /// The notifications the requested ids stand for. An id the bell does not hold is left
        /// out: stored as sent, invented ids let any account fill the database.
        /// </summary>
        /// <param name="notifications">The notifications held.</param>
        /// <param name="requested">Notification ids or series ids.</param>
        /// <returns>The ids to write, each once.</returns>
        internal static IReadOnlyList<string> Resolve(IReadOnlyList<NotificationItem> notifications, IEnumerable<string> requested)
        {
            var wanted = new HashSet<string>(requested.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
            return notifications
                .Where(n => wanted.Contains(n.Id) || (n.SeriesId != null && wanted.Contains(n.SeriesId)))
                .Select(n => n.Id)
                .Distinct()
                .ToList();
        }
    }
}
