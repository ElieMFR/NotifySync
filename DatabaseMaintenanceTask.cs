using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace NotifySync
{
    /// <summary>
    /// Periodic SQLite maintenance: compacts the notifications database (VACUUM)
    /// to reclaim free pages left behind by ongoing insert/delete churn. The DB is
    /// small, so the rebuild is quick; running it off the hot path (a background
    /// scheduled task) keeps it out of the request and event-handler paths.
    /// </summary>
    public class DatabaseMaintenanceTask : IScheduledTask
    {
        /// <inheritdoc />
        public string Name => TaskTexts.Name(TaskTexts.Task.DatabaseMaintenance, Plugin.Instance?.ServerLanguage);

        /// <inheritdoc />
        public string Key => "NotifySyncDatabaseMaintenanceTask";

        /// <inheritdoc />
        public string Description => TaskTexts.Description(TaskTexts.Task.DatabaseMaintenance, Plugin.Instance?.ServerLanguage);

        /// <inheritdoc />
        public string Category => "NotifySync";

        /// <inheritdoc />
        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var db = NotificationManager.Instance?.Db;
            if (db == null)
            {
                return Task.CompletedTask;
            }

            var retentionDays = Plugin.Instance?.Configuration?.DeletedRetentionDays;
            return Task.Run(
                () =>
                {
                    // Also purged when a title is deleted, but a library nothing leaves would keep
                    // its expired entries for good.
                    if (retentionDays is int days)
                    {
                        db.PurgeExpiredDeletedItems(days);
                    }

                    db.Vacuum();
                },
                cancellationToken);
        }

        /// <inheritdoc />
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // A fixed weekly slot rather than a 7-day interval: Jellyfin restarts an interval
            // from scratch at every server start, so a server restarted once a week never ran it.
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.WeeklyTrigger,
                    DayOfWeek = DayOfWeek.Sunday,
                    TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
                }
            };
        }
    }
}
