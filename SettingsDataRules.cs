namespace NotifySync
{
    /// <summary>
    /// What the settings allow to drop from the database. Settings that could not be read are the
    /// defaults, not the administrator's choices.
    /// </summary>
    internal static class SettingsDataRules
    {
        /// <summary>
        /// Forgets the member lists of the collections that are no longer monitored.
        /// </summary>
        /// <param name="db">The database.</param>
        /// <param name="config">The settings in memory.</param>
        /// <param name="settingsRead">False when they are the defaults for want of a readable file.</param>
        internal static void ForgetUncheckedCollections(NotificationDatabase db, PluginConfiguration config, bool settingsRead)
        {
            if (settingsRead)
            {
                db.RemoveStaleCollectionSnapshots(config.EnabledCollections);
            }
        }

        /// <summary>
        /// Drops the deletion log entries older than the retention set.
        /// </summary>
        /// <param name="db">The database.</param>
        /// <param name="config">The settings in memory.</param>
        /// <param name="settingsRead">False when they are the defaults for want of a readable file.</param>
        internal static void PurgeDeletionLog(NotificationDatabase db, PluginConfiguration config, bool settingsRead)
        {
            if (settingsRead)
            {
                db.PurgeExpiredDeletedItems(config.DeletedRetentionDays);
            }
        }
    }
}
