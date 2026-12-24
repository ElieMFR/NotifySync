using System;

namespace NotifySync
{
    /// <summary>
    /// A container item that disappeared from the library, kept only to recognise a move.
    /// The type matters as much as the path: a series folder is identified by its own name,
    /// a season folder only together with its parent.
    /// </summary>
    public sealed class DeletedFolder
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="DeletedFolder"/> class.
        /// </summary>
        /// <param name="path">Where the folder was.</param>
        /// <param name="type">Jellyfin's type for it — Series, Season or Folder.</param>
        /// <param name="deletedAt">When it left, in UTC; null for the removal being processed.</param>
        public DeletedFolder(string path, string type, DateTime? deletedAt = null)
        {
            Path = path;
            Type = type;
            DeletedAt = deletedAt;
        }

        /// <summary>
        /// Gets when it left, in UTC.
        /// </summary>
        public DateTime? DeletedAt { get; }

        /// <summary>
        /// Gets where the folder was.
        /// </summary>
        public string Path { get; }

        /// <summary>
        /// Gets Jellyfin's type for it.
        /// </summary>
        public string Type { get; }
    }
}
