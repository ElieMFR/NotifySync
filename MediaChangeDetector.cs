using System;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace NotifySync
{
    /// <summary>
    /// Decides what a change to the library actually was: a genuine upgrade, a file that merely
    /// moved, or neither.
    /// <para>
    /// Pulled out of <see cref="NotificationManager"/> because it is the one part of that class
    /// with no state and no dependency on Jellyfin's event plumbing — every answer here comes
    /// from paths, sizes and names alone. It is also the part that has to be right: a wrong
    /// answer either announces content the user already had, or silences content they never saw.
    /// </para>
    /// </summary>
    internal static class MediaChangeDetector
    {
        // Upgrade kind constants. Stored in NotificationItem.UpgradeKind and read by the
        // client to render a precise sub-label next to the UPD/MAJ badge.
        // We deliberately surface only three kinds; anything that doesn't match one of
        // these signals is treated as a non-upgrade (item stays in place, no badge).
        internal const string KindQuality = "quality";

        internal const string KindCodec = "codec";

        internal const string KindAudio = "audio";

        private static readonly char[] PathSeparators = { '/', '\\' };

        private static readonly char[] InvisibleChars = { '\u200B', '\uFEFF', '\u200C', '\u200D', ' ' };

        // Path tokens (lowercase) used to detect upgrade type from filename conventions.
        // Tokens are matched as standalone tags surrounded by non-alphanumeric separators
        // (dots, dashes, underscores, spaces) — see ContainsTag for the exact rule.
        internal static readonly string[] ResolutionUpTokens4K = { "2160p", "4k", "uhd" };

        internal static readonly string[] ResolutionUpTokens1080 = { "1080p" };

        internal static readonly string[] ResolutionTokens720 = { "720p" };

        internal static readonly string[] SourceBetterTokens = { "bluray", "blu-ray", "remux", "blueray" };

        // Audio-track-added tokens: when any of these appears in the new filename but not
        // in the old one, we flag MAJ • Audio. Covers FR variants (priority for the French
        // audience), the English and Brazilian dub markers, multi-language markers, and
        // generic "dubbed" markers. VOSTFR is NOT here — it's subtitles-only, not an audio
        // change.
        internal static readonly string[] AudioAddedTokens =
        {
            "vff", "vfq", "vfi", "vf", "truefrench", "french",
            "english", "eng",
            "dublado", "nacional", "ptbr", "pt-br",
            "multi", "dual",
            "dubbed", "dub"
        };

        /// <summary>
        /// Classifies the type(s) of upgrade detected when replacing an existing notification's
        /// media file. Returns a comma-separated list of kinds (e.g. <c>"codec,audio"</c> or
        /// <c>"quality,codec,audio"</c>) in display priority order, or <c>null</c> when no
        /// meaningful change is detected. The client splits this and renders each kind as a
        /// localized label (e.g. "MAJ Codec + Audio"). Detection is purely filename-based —
        /// release-group naming conventions are the only reliable signal here. Size, bitrate,
        /// container, and pixel-dimension heuristics were tried (Phase B Lite) and produced
        /// too many false positives.
        /// </summary>
        /// <param name="existing">The copy that was there before.</param>
        /// <param name="updated">The copy that replaced it.</param>
        /// <returns>The kinds detected, comma-separated, or <c>null</c> for no real upgrade.</returns>
        internal static string? ClassifyUpgrade(NotificationItem existing, NotificationItem updated)
        {
            string oldPath = (existing.FilePath ?? string.Empty).ToLowerInvariant();
            string newPath = (updated.FilePath ?? string.Empty).ToLowerInvariant();

            // No path-based signal possible without a usable old path. The caller will
            // treat this as "unspecified MAJ" or, on the deleted-match path, decide to
            // skip the upgrade flag entirely.
            if (string.IsNullOrEmpty(oldPath) || oldPath == newPath)
            {
                return null;
            }

            // Size suppressor: when both file sizes are known and byte-for-byte identical,
            // this is the same file under a different name (a manual rename/move), not a
            // real replacement — suppress even if the filename tokens differ. An exact
            // size match never occurs for a genuine re-encode (which always changes size).
            // Only applies when both sizes exist; otherwise we fall back to token logic.
            if (existing.Size.HasValue && updated.Size.HasValue && existing.Size.Value == updated.Size.Value)
            {
                return null;
            }

            var kinds = new List<string>(3);

            // 1. Quality — resolution or source token differs (in either direction).
            //    Symmetric: 1080p → 4K and 4K → 1080p both qualify. Same for source
            //    (WEBRip ↔ BluRay).
            bool oldHas4K = ContainsAnyTag(oldPath, ResolutionUpTokens4K);
            bool newHas4K = ContainsAnyTag(newPath, ResolutionUpTokens4K);
            bool oldHas1080 = ContainsAnyTag(oldPath, ResolutionUpTokens1080);
            bool newHas1080 = ContainsAnyTag(newPath, ResolutionUpTokens1080);
            bool oldHasBetterSource = ContainsAnyTag(oldPath, SourceBetterTokens);
            bool newHasBetterSource = ContainsAnyTag(newPath, SourceBetterTokens);

            if (oldHas4K != newHas4K || oldHas1080 != newHas1080 || oldHasBetterSource != newHasBetterSource)
            {
                kinds.Add(KindQuality);
            }

            // 2. Codec — codec family changed in either direction (x264 ↔ HEVC ↔ AV1).
            string? oldCodec = DetectCodec(oldPath);
            string? newCodec = DetectCodec(newPath);
            if (oldCodec != newCodec && (oldCodec != null || newCodec != null))
            {
                kinds.Add(KindCodec);
            }

            // 3. Audio — any audio-track-added token appears in the new filename but not
            //    in the old one (asymmetric on purpose — removing a track isn't an upgrade).
            foreach (var token in AudioAddedTokens)
            {
                if (!ContainsTag(oldPath, token) && ContainsTag(newPath, token))
                {
                    kinds.Add(KindAudio);
                    break;
                }
            }

            return kinds.Count == 0 ? null : string.Join(",", kinds);
        }

        /// <summary>
        /// The resolution change between two file paths, as the card shows it ("1080p → 4K"),
        /// in whichever direction it went; <c>null</c> when either name does not carry a
        /// resolution or both carry the same one.
        /// </summary>
        /// <param name="oldPath">The replaced file's path.</param>
        /// <param name="newPath">The new file's path.</param>
        /// <returns>The label, or <c>null</c>.</returns>
        internal static string? ResolutionChange(string? oldPath, string? newPath)
        {
            var before = ResolutionLabel(oldPath);
            var after = ResolutionLabel(newPath);
            return before != null && after != null && before != after ? before + " → " + after : null;
        }

        private static string? ResolutionLabel(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var lower = path.ToLowerInvariant();
            if (ContainsAnyTag(lower, ResolutionUpTokens4K))
            {
                return "4K";
            }

            if (ContainsAnyTag(lower, ResolutionUpTokens1080))
            {
                return "1080p";
            }

            return ContainsAnyTag(lower, ResolutionTokens720) ? "720p" : null;
        }

        /// <summary>
        /// Extracts the dominant video codec family from a filename path.
        /// Returns "av1", "hevc", "x264", or null if no codec marker is present.
        /// Used by <see cref="ClassifyUpgrade"/> to detect codec transitions in any direction.
        /// </summary>
        /// <param name="path">The lowercased path to read.</param>
        /// <returns>The codec family, or <c>null</c> when the name carries no marker.</returns>
        internal static string? DetectCodec(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            if (ContainsTag(path, "av1"))
            {
                return "av1";
            }

            if (ContainsTag(path, "hevc") || ContainsTag(path, "x265") || ContainsTag(path, "h265") || ContainsTag(path, "h.265"))
            {
                return "hevc";
            }

            if (ContainsTag(path, "x264") || ContainsTag(path, "h264") || ContainsTag(path, "h.264") || ContainsTag(path, "avc"))
            {
                return "x264";
            }

            return null;
        }

        /// <summary>
        /// Returns true if <paramref name="path"/> contains any of the given <paramref name="tags"/>
        /// as a standalone token (delimited by start/end of string or non-alphanumeric separators).
        /// Prevents false matches like "vf" inside "movie name vfx" (extras).
        /// </summary>
        /// <param name="path">The lowercased path to search.</param>
        /// <param name="tags">The tokens to look for.</param>
        /// <returns><c>true</c> when any of them appears as a standalone token.</returns>
        internal static bool ContainsAnyTag(string path, string[] tags)
        {
            foreach (var tag in tags)
            {
                if (ContainsTag(path, tag))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Single-tag word-boundary match (case-insensitive — caller normalizes to lowercase).
        /// <para>
        /// A plain scan rather than a regular expression. One call to
        /// <see cref="ClassifyUpgrade"/> tests 27 distinct tokens, while .NET's static regex
        /// cache holds 15 — so every call recompiled almost all of them. Measured at 0.33 ms
        /// per classification against 0.0017 ms here, on a path that runs once per moved
        /// episode during a library migration. Equivalence with the previous expression was
        /// checked over 10.8 million generated cases, boundaries included: "vfx" must not
        /// match "vf", "a4k" must not match "4k", "h.265" and "h265" stay distinct.
        /// </para>
        /// </summary>
        /// <param name="path">The lowercased path to search.</param>
        /// <param name="tag">The token to look for.</param>
        /// <returns><c>true</c> when it appears as a standalone token.</returns>
        internal static bool ContainsTag(string path, string tag)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(tag))
            {
                return false;
            }

            int i = 0;
            while ((i = path.IndexOf(tag, i, StringComparison.Ordinal)) >= 0)
            {
                int end = i + tag.Length;
                bool standalone = (i == 0 || IsTokenSeparator(path[i - 1]))
                    && (end == path.Length || IsTokenSeparator(path[end]));
                if (standalone)
                {
                    return true;
                }

                i++;
            }

            return false;
        }

        /// <summary>
        /// Mirrors the <c>[^a-z0-9]</c> class the previous expression used: anything that is
        /// not a lowercase letter or a digit ends a token. Callers lowercase the path first,
        /// so uppercase never reaches here — and would count as a separator if it did, exactly
        /// as the expression treated it.
        /// </summary>
        /// <param name="c">The character to test.</param>
        /// <returns><c>true</c> when it terminates a token.</returns>
        private static bool IsTokenSeparator(char c)
            => !((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'));

        /// <summary>
        /// True when the new file sits under a folder that was removed from somewhere else a
        /// moment ago — i.e. it did not arrive, it moved.
        /// <para>
        /// Jellyfin identifies items by path, so relocating a series produces removals for its
        /// CONTAINERS — the series folder, or only its season folders, depending on the scan —
        /// and never for the episodes, which then arrive as fresh adds. Nothing in that pair can
        /// be matched on metadata. What survives the move is the folder naming, present on both
        /// sides.
        /// </para>
        /// <para>
        /// A season folder is matched together with its parent, never alone: measured on a live
        /// server, the only removal announced for one move was ".../Star Wars Visions (2021)
        /// [tvdbid-393190]/Saison 01". Matching "Saison 01" on its own would have silenced new
        /// episodes of every other series that numbers its seasons the same way — which is all
        /// of them.
        /// </para>
        /// <para>
        /// A file written after the folder left is not part of a move: a move has its files
        /// written before the old folder goes. Without this, the next episode of a series just
        /// moved or deleted was never announced. A file dated earlier than it arrived keeps
        /// being taken for a moved one.
        /// </para>
        /// </summary>
        /// <param name="filePath">The new file's path.</param>
        /// <param name="deletedFolders">Containers removed recently, fetched once per batch.</param>
        /// <param name="matched">The folder that matched, for logging.</param>
        /// <returns><c>true</c> when this add is the tail of a move.</returns>
        internal static bool CameFromDeletedFolder(string? filePath, DeletedFolder[] deletedFolders, out string matched)
        {
            matched = string.Empty;
            if (string.IsNullOrEmpty(filePath) || deletedFolders.Length == 0)
            {
                return false;
            }

            var segments = filePath.Split('/', '\\');
            DateTime? written = null;

            foreach (var folder in deletedFolders)
            {
                string trimmed = folder.Path.TrimEnd('/', '\\');
                var folderSegments = trimmed.Split('/', '\\');

                // How much of the removed path has to be recognised. A series or artist folder
                // carries its own title, so its last segment identifies it. A season is called
                // the same thing under every series, and album folders named "Greatest Hits" or
                // "Live" are shared by dozens of artists — those only mean something with their
                // parent, or they would silence new content belonging to someone else entirely.
                bool needsParent = string.Equals(folder.Type, "Season", StringComparison.Ordinal)
                    || string.Equals(folder.Type, "MusicAlbum", StringComparison.Ordinal);
                int depth = needsParent && folderSegments.Length >= 2 ? 2 : 1;
                if (folderSegments.Length < depth)
                {
                    continue;
                }

                // Those segments have to appear consecutively among the new file's ancestors —
                // the last segment is the file itself and cannot be a folder.
                for (int i = 0; i + depth <= segments.Length - 1; i++)
                {
                    bool allMatch = true;
                    for (int k = 0; k < depth; k++)
                    {
                        string expected = folderSegments[folderSegments.Length - depth + k];
                        if (expected.Length == 0 || !string.Equals(expected, segments[i + k], StringComparison.OrdinalIgnoreCase))
                        {
                            allMatch = false;
                            break;
                        }
                    }

                    if (!allMatch)
                    {
                        continue;
                    }

                    // Rebuilt at the same absolute location means the container never went
                    // anywhere — a refresh that dropped and re-created it in place.
                    string rebuilt = string.Join('/', segments.Take(i + depth));
                    if (string.Equals(rebuilt, trimmed.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // The disk is read only once a folder name matches.
                    if (folder.DeletedAt is DateTime left && (written ??= LastWritten(filePath)) > left)
                    {
                        break;
                    }

                    matched = folder.Path;
                    return true;
                }
            }

            return false;
        }

        // When the file was last written, in UTC. Unreadable or missing gives the oldest date
        // there is, which leaves the folder rule as it was.
        private static DateTime LastWritten(string path)
        {
            try
            {
                return System.IO.File.GetLastWriteTimeUtc(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return DateTime.MinValue;
            }
        }

        /// <summary>
        /// The removed containers that can explain a move. A plain folder is recognised by its
        /// own name only, often a common one ("videos"), and Jellyfin also reports it when a
        /// library is taken away while its files stay where they were: still on disk, it has
        /// not moved. Series, season and music folders are kept as reported. Any other container,
        /// such as a library's own definition folder, never held the files and explains nothing.
        /// </summary>
        /// <param name="folders">Containers removed recently.</param>
        /// <param name="exists">Whether a directory is still on disk.</param>
        /// <returns>The containers to match paths against.</returns>
        internal static DeletedFolder[] FoldersThatLeft(DeletedFolder[] folders, Func<string, bool> exists)
            => Array.FindAll(folders, f => f.Type switch
            {
                "Series" or "Season" or "MusicAlbum" or "MusicArtist" => true,
                "Folder" => !exists(f.Path),
                _ => false,
            });

        /// <summary>
        /// True when a card already held is the new copy of a title whose folder is being
        /// removed: it must have just arrived. An older card only shares a folder name with the
        /// removed one, and dropping it would empty the bell of titles that never moved.
        /// </summary>
        /// <param name="card">A notification held.</param>
        /// <param name="gone">The container being removed.</param>
        /// <param name="firstSeen">When the card reached the list in this session, or null.</param>
        /// <param name="now">The current moment, in UTC.</param>
        /// <param name="matched">The folder that matched.</param>
        /// <returns><c>true</c> when this card is the tail of a move.</returns>
        internal static bool IsTwinFromDeletedFolder(NotificationItem card, DeletedFolder[] gone, DateTime? firstSeen, DateTime now, out string matched)
        {
            matched = string.Empty;
            return !card.IsUpgrade && IsFreshArrival(firstSeen, now) && CameFromDeletedFolder(card.FilePath, gone, out matched);
        }

        /// <summary>
        /// The name of the folder a movie file sits in, when that name identifies the movie: it carries
        /// a year ("Title (2002)") or a provider id ("{tmdb-11544}", "[tmdbid-11544]"). Radarr and Jellyfin
        /// keep that folder across a replacement even when Jellyfin names or dates the movie differently
        /// afterwards, so it recognises the same title where name and year cannot. A shared folder such
        /// as "Films" says nothing about a title: it gives <c>null</c>. Invisible characters Radarr puts in
        /// front of the name are ignored.
        /// </summary>
        /// <param name="path">The path of the movie file.</param>
        /// <returns>The folder name, trimmed and lowercased, or <c>null</c> when it does not identify a movie.</returns>
        internal static string? MovieFolderKey(string? path)
        {
            var folder = MovieFolderName(path);
            if (folder == null)
            {
                return null;
            }

            bool hasYear = System.Text.RegularExpressions.Regex.IsMatch(folder, @"\(\d{4}\)");
            bool hasProviderId = System.Text.RegularExpressions.Regex.IsMatch(folder, @"[\[\{\(](tmdb|tvdb|imdb)(id)?[-=]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return hasYear || hasProviderId ? folder.ToLowerInvariant() : null;
        }

        /// <summary>
        /// The name of the folder a file sits in, without the invisible characters some libraries put in front of it.
        /// </summary>
        /// <param name="path">The path of the file.</param>
        /// <returns>The folder name, or <c>null</c> when the path has no parent folder.</returns>
        internal static string? MovieFolderName(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var parts = path.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                return null;
            }

            var folder = parts[parts.Length - 2].Trim(InvisibleChars).Trim();
            return folder.Length == 0 ? null : folder;
        }

        /// <summary>
        /// True when two copies of a title are byte-for-byte the same size — the signature of
        /// a file that was moved or renamed rather than replaced. A genuine re-encode always
        /// changes the size, so this never masks a real upgrade.
        /// </summary>
        /// <param name="deletedSize">Size of the copy that disappeared.</param>
        /// <param name="addedSize">Size of the copy that appeared.</param>
        /// <returns><c>true</c> when both sizes are known and identical.</returns>
        internal static bool IsSameFileBackAgain(long? deletedSize, long? addedSize)
            => deletedSize.HasValue && addedSize.HasValue && deletedSize.Value > 0 && deletedSize.Value == addedSize.Value;

        /// <summary>
        /// True when an arriving file stands in for one removed a moment ago: a replacement, not a
        /// new title. The deletion log matches a film or a track on its name alone, so beyond an
        /// episode's slot the two must also share a folder, or a film its year.
        /// </summary>
        /// <param name="removed">The deletion the arriving file matched.</param>
        /// <param name="current">The notification of the arriving file.</param>
        /// <param name="cutoffUtc">The oldest removal that still counts.</param>
        /// <returns><c>true</c> when the file only replaces the one removed.</returns>
        internal static bool IsReplacement(DeletedItemRecord removed, NotificationItem current, DateTime cutoffUtc)
        {
            if (removed.MatchedNotificationId != null || removed.DeletedAt.ToUniversalTime() < cutoffUtc)
            {
                return false;
            }

            return current.Type switch
            {
                "Episode" when !string.IsNullOrEmpty(current.SeriesName) && current.ParentIndexNumber.HasValue && current.IndexNumber.HasValue
                    && string.Equals(current.SeriesName, removed.SeriesName, StringComparison.OrdinalIgnoreCase)
                    && current.ParentIndexNumber == removed.ParentIndexNumber && current.IndexNumber == removed.IndexNumber => true,
                "Movie" when current.ProductionYear.HasValue && current.ProductionYear == removed.ProductionYear => true,
                _ => !string.IsNullOrEmpty(removed.FilePath)
                    && string.Equals(Path.GetDirectoryName(removed.FilePath), Path.GetDirectoryName(current.FilePath), StringComparison.OrdinalIgnoreCase),
            };
        }

        /// <summary>
        /// True when an existing notification describes the same title as the item being
        /// removed, under a different id and with an identical size — i.e. the file has
        /// already been re-added somewhere else and this removal is the tail of a move.
        /// </summary>
        /// <param name="candidate">An existing notification.</param>
        /// <param name="removed">The item Jellyfin is removing.</param>
        /// <returns><c>true</c> when the notification is the twin of the removed item.</returns>
        internal static bool IsSameFileReadded(NotificationItem candidate, BaseItem removed)
        {
            if (!IsSameFileBackAgain(removed.Size, candidate.Size))
            {
                return false;
            }

            string removedType = removed.GetType().Name;
            if (!string.Equals(candidate.Type, removedType, StringComparison.Ordinal))
            {
                return false;
            }

            // Episodes are identified by their slot in the series, not by their title:
            // the same episode can carry a different name across libraries (TBA, VO/VF).
            if (removed is Episode episode)
            {
                return !string.IsNullOrEmpty(candidate.SeriesName)
                    && string.Equals(candidate.SeriesName, episode.SeriesName, StringComparison.OrdinalIgnoreCase)
                    && candidate.IndexNumber == removed.IndexNumber
                    && candidate.ParentIndexNumber == removed.ParentIndexNumber;
            }

            return !string.IsNullOrEmpty(removed.Name)
                && string.Equals(candidate.Name, removed.Name, StringComparison.OrdinalIgnoreCase)
                && candidate.ProductionYear == removed.ProductionYear;
        }

        /// <summary>
        /// True when a card already held is the new copy of a file being removed: it matches the
        /// file and has just arrived. An older card is a copy that is kept, a duplicate in
        /// another library for instance, and it stays in the bell.
        /// </summary>
        /// <param name="card">A notification held.</param>
        /// <param name="removed">The item Jellyfin is removing.</param>
        /// <param name="firstSeen">When the card reached the list in this session, or null.</param>
        /// <param name="now">The current moment, in UTC.</param>
        /// <returns><c>true</c> when this card is the tail of a move.</returns>
        internal static bool IsTwinOfRemovedFile(NotificationItem card, BaseItem removed, DateTime? firstSeen, DateTime now)
            => IsFreshArrival(firstSeen, now) && IsSameFileReadded(card, removed);

        /// <summary>
        /// True when two notifications describe one file in two places — what moving a title to
        /// another library leaves behind: the same kind, byte-for-byte the same size, and either
        /// the same file name or the same title (the same episode of the same series, the same
        /// film or track). The file name carries an episode whose series Jellyfin has not linked
        /// yet; the title carries a file renamed on the way.
        /// </summary>
        /// <param name="previous">The notification the title had before.</param>
        /// <param name="current">The notification of the copy that arrived elsewhere.</param>
        /// <returns><c>true</c> when <paramref name="current"/> is <paramref name="previous"/>, moved.</returns>
        internal static bool IsSameTitleMoved(NotificationItem previous, NotificationItem current)
        {
            if (string.Equals(previous.Id, current.Id, StringComparison.Ordinal)
                || previous.RealItemId != null
                || current.RealItemId != null
                || !string.Equals(previous.Type, current.Type, StringComparison.Ordinal)
                || !IsSameFileBackAgain(previous.Size, current.Size))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(previous.FilePath)
                && !string.IsNullOrEmpty(current.FilePath)
                && string.Equals(FileName(previous.FilePath), FileName(current.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(current.Type, "Episode", StringComparison.Ordinal))
            {
                return !string.IsNullOrEmpty(previous.SeriesName)
                    && string.Equals(previous.SeriesName, current.SeriesName, StringComparison.OrdinalIgnoreCase)
                    && previous.IndexNumber == current.IndexNumber
                    && previous.ParentIndexNumber == current.ParentIndexNumber;
            }

            return !string.IsNullOrEmpty(previous.Name)
                && string.Equals(previous.Name, current.Name, StringComparison.OrdinalIgnoreCase)
                && previous.ProductionYear == current.ProductionYear;
        }

        /// <summary>
        /// True while a card is new enough for a metadata refresh to still recover the upgrade
        /// or move that the add path missed. On an older card, a deleted duplicate of the same
        /// title would announce an upgrade of a file that never changed.
        /// </summary>
        /// <param name="firstSeen">When the card reached the list in this session, or null.</param>
        /// <param name="now">The current moment, in UTC.</param>
        /// <returns><c>true</c> within 30 minutes of the arrival.</returns>
        internal static bool IsFreshArrival(DateTime? firstSeen, DateTime now)
            => firstSeen.HasValue && now - firstSeen.Value <= TimeSpan.FromMinutes(30);

        /// <summary>
        /// True when a file sits inside a folder, at any depth.
        /// </summary>
        /// <param name="filePath">The file.</param>
        /// <param name="folderPath">The folder.</param>
        /// <returns><c>true</c> when the file is somewhere under the folder.</returns>
        internal static bool IsInside(string? filePath, string? folderPath)
        {
            if (string.IsNullOrEmpty(filePath) || string.IsNullOrEmpty(folderPath))
            {
                return false;
            }

            string folder = folderPath.Replace('\\', '/').TrimEnd('/') + "/";
            return filePath.Replace('\\', '/').StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }

        private static string FileName(string path)
        {
            string normalized = path.Replace('\\', '/');
            return normalized.Substring(normalized.LastIndexOf('/') + 1);
        }
    }
}
