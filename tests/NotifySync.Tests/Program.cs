using System.Security.Claims;
using MediaBrowser.Controller.Library;
using NotifySync;

// Who may read whose bell, and what counts as a real file upgrade. A mistake in the first shows
// one account another's new titles (measured once in production); in the second, the bell
// announces a rename as an upgrade or misses a real one (the 5.5.9.2 regressions).
var failed = 0;

void Check(string name, bool ok)
{
    Console.WriteLine((ok ? "OK    " : "FAIL  ") + name);
    if (!ok)
    {
        failed++;
    }
}

// Claims as Jellyfin 12.4's CustomAuthenticationHandler sets them (read in Jellyfin.Api.dll).
static ClaimsPrincipal Caller(string name, string role, Guid userId, bool apiKey) =>
    new ClaimsPrincipal(new ClaimsIdentity(
        new[]
        {
            new Claim(ClaimTypes.Name, name),
            new Claim(ClaimTypes.Role, role),
            new Claim("Jellyfin-UserId", userId.ToString("N")),
            new Claim("Jellyfin-IsApiKey", apiKey.ToString()),
        },
        "Custom"));

var alice = Guid.NewGuid();
var bob = Guid.NewGuid();
var admin = Guid.NewGuid();
UserAccess Access(ClaimsPrincipal caller, Guid requested)
    => AccessRules.CheckUserAccess(caller, requested.ToString("N"), out _);

var aliceCaller = Caller("alice", "User", alice, false);
var adminCaller = Caller("admin", "Administrator", admin, false);
var apiKeyCaller = Caller(string.Empty, "Administrator", Guid.Empty, true);

// EXG-012: a bell route answers for the caller's own account, or for any as an administrator.
Check("EXG-012 account reads its own bell", Access(aliceCaller, alice) == UserAccess.Allowed);
Check("EXG-012 account reads its own bell, id with dashes", AccessRules.CheckUserAccess(aliceCaller, alice.ToString("D"), out _) == UserAccess.Allowed);
Check("EXG-012 account cannot read another account's bell", Access(aliceCaller, bob) == UserAccess.Denied);
Check("EXG-012 administrator reads any bell", Access(adminCaller, bob) == UserAccess.Allowed);
Check("EXG-012 API keys are not supported", Access(apiKeyCaller, alice) == UserAccess.NoIdentity);
var noId = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, bob.ToString("N")) }, "Custom"));
Check("EXG-012 a request without an account id is refused, whatever its name", Access(noId, bob) == UserAccess.NoIdentity);
// A user name is free text: it must never stand for an account id.
foreach (var format in new[] { "N", "D" })
{
    var renamed = Caller(bob.ToString(format), "User", alice, false);
    Check($"EXG-012 a name shaped like another account's id ({format}) opens nothing", Access(renamed, bob) == UserAccess.Denied);
    Check($"EXG-012 that account still reads its own bell ({format})", Access(renamed, alice) == UserAccess.Allowed);
}

// EXG-013: the admin routes (Refresh, ScanCollections, DeletedItems).
Check("EXG-013 account is not an administrator", !AccessRules.IsAdministrator(aliceCaller));
Check("EXG-013 administrator passes", AccessRules.IsAdministrator(adminCaller));
Check("EXG-013 API key passes", AccessRules.IsAdministrator(apiKeyCaller));
Check("EXG-013 anonymous is refused", !AccessRules.IsAdministrator(new ClaimsPrincipal(new ClaimsIdentity())));

// Clearing a tab takes every title of it, past the quota the bell is sent.
{
    static NotificationItem Film(int i) => new NotificationItem { Id = "f" + i, Category = "Films", DateCreated = DateTime.UtcNow.AddMinutes(-i) };
    var view = Enumerable.Range(0, 25).Select(Film).Append(new NotificationItem { Id = "s1", Category = "Séries", DateCreated = DateTime.UtcNow }).ToList();
    var favs = new HashSet<string> { "f24", "s1" };
    var cleared = CategoryClearRules.Select(view, favs, "Films", false);
    Check("clearing a tab takes all its titles, past the quota", cleared.Count == 25 && cleared.Contains("f24"));
    Check("clearing a tab leaves the other tabs", !cleared.Contains("s1"));
    Check("clearing \"Favorites\" takes every favorite and nothing else", CategoryClearRules.Select(view, favs, null, true).OrderBy(x => x).SequenceEqual(new[] { "f24", "s1" }));
    Check("an unknown tab clears nothing", CategoryClearRules.Select(view, favs, "Musique", false).Count == 0);
    Check("no tab named clears nothing", CategoryClearRules.Select(view, favs, null, false).Count == 0);
}

// Collections: a card follows its collection through the settings and renames.
var colA = Guid.NewGuid();
var colB = Guid.NewGuid();
var onlyA = new HashSet<Guid> { colA };
string CardOf(Guid col) => $"col:{col:N}:{Guid.NewGuid()}";
Check("collection card of a monitored collection is shown", !CollectionRules.IsFromUnmonitoredCollection(CardOf(colA), onlyA));
Check("collection card of an unchecked collection is hidden", CollectionRules.IsFromUnmonitoredCollection(CardOf(colB), onlyA));
Check("no collection monitored hides every collection card", CollectionRules.IsFromUnmonitoredCollection(CardOf(colA), new HashSet<Guid>()));
Check("a library notification is never hidden by the rule", !CollectionRules.IsFromUnmonitoredCollection(Guid.NewGuid().ToString(), new HashSet<Guid>()));
Check("card belongs to its own collection", CollectionRules.BelongsTo(CardOf(colA), colA));
Check("card does not belong to another collection", !CollectionRules.BelongsTo(CardOf(colA), colB));
Check("settings ids that do not parse are ignored", CollectionRules.MonitoredSet(new[] { colA.ToString("N"), "not-a-guid" }).SetEquals(onlyA));

// Upgrade detection: what changed between the deleted file and the one that replaced it.
static NotificationItem MediaFile(string path, long? size = null) => new NotificationItem { FilePath = path, Size = size };
string? Kind(string oldPath, string newPath, long? oldSize = null, long? newSize = null)
    => MediaChangeDetector.ClassifyUpgrade(MediaFile(oldPath, oldSize), MediaFile(newPath, newSize));

Check("upgrade 1080p to 2160p is quality", Kind("/m/Film (2020) [WEBDL-1080p] [x264].mkv", "/m/Film (2020) [WEBDL-2160p] [x264].mkv") == "quality");
Check("upgrade x264 to x265 is codec", Kind("/m/Film [1080p] [x264].mkv", "/m/Film [1080p] [x265].mkv") == "codec");
Check("upgrade VOSTFR to MULTI is audio", Kind("/m/Film [VOSTFR] [1080p].mkv", "/m/Film [MULTI] [1080p].mkv") == "audio");
Check("upgrade with several changes lists them all", Kind("/m/Film [1080p] [x264].mkv", "/m/Film [2160p] [x265] [MULTI].mkv") == "quality,codec,audio");
Check("removing an audio track is no upgrade", Kind("/m/Film [MULTI] [1080p].mkv", "/m/Film [VOSTFR] [1080p].mkv") == null);
Check("plain rename is no upgrade", Kind("/m/Film [1080p].mkv", "/m/Film (2020) [1080p].mkv") == null);
Check("same size under another name is no upgrade", Kind("/m/Film [1080p] [x264].mkv", "/m/Film [2160p] [x265].mkv", 1000, 1000) == null);
Check("same path is no upgrade", Kind("/m/Film [1080p].mkv", "/m/Film [1080p].mkv") == null);
Check("no old path gives no signal", Kind(string.Empty, "/m/Film [2160p].mkv") == null);

// Moves: an identical size against a recent deletion means the file only moved.
Check("same size back again is a move", MediaChangeDetector.IsSameFileBackAgain(1234, 1234));
Check("different size is not a move", !MediaChangeDetector.IsSameFileBackAgain(1234, 1235));
Check("unknown size is not a move", !MediaChangeDetector.IsSameFileBackAgain(null, 1234));

// A monitored library typed by name (the admin's manual list) names the card's category.
var libA = Guid.NewGuid();
var libB = Guid.NewGuid();
var names = new Dictionary<Guid, string> { [libA] = "Films", [libB] = "Anime" };
string? NameOf(Guid g) => names.TryGetValue(g, out var n) ? n : null;
Check("source name from a library id", CollectionRules.MonitoredSourceName(new[] { libA.ToString() }, new[] { libA }, Guid.Empty, NameOf) == "Films");
Check("source name from a typed name", CollectionRules.MonitoredSourceName(new[] { "films" }, new[] { Guid.NewGuid(), libA }, Guid.Empty, NameOf) == "Films");
Check("a typed name that is no ancestor gives none", CollectionRules.MonitoredSourceName(new[] { "Anime" }, new[] { libA }, Guid.Empty, NameOf) == null);
Check("a blank entry is skipped", CollectionRules.MonitoredSourceName(new[] { " ", libB.ToString() }, new[] { libB }, Guid.Empty, NameOf) == "Anime");

// The card says what changed in the resolution, in the direction it went.
Check("1080p to 4K reads as such", MediaChangeDetector.ResolutionChange("/m/Film [1080p].mkv", "/m/Film [2160p].mkv") == "1080p → 4K");
Check("a drop keeps its real direction", MediaChangeDetector.ResolutionChange("/m/Film.2160p.mkv", "/m/Film.1080p.mkv") == "4K → 1080p");
Check("720p to 1080p", MediaChangeDetector.ResolutionChange("/m/Film.720p.mkv", "/m/Film.1080p.mkv") == "720p → 1080p");
Check("the same resolution says nothing", MediaChangeDetector.ResolutionChange("/m/Film.1080p.x264.mkv", "/m/Film.1080p.x265.mkv") == null);
Check("an unmarked name says nothing", MediaChangeDetector.ResolutionChange("/m/Film.mkv", "/m/Film.2160p.mkv") == null);

// Scheduled tasks speak the server's language: French, Portuguese, English for any other.
foreach (var task in Enum.GetValues<TaskTexts.Task>())
{
    foreach (var (culture, language) in new (string?, string)[] { ("fr-FR", "fr"), ("pt-BR", "pt"), ("en-US", "en"), ("de-DE", "en"), (null, "en") })
    {
        Check($"task {task} name in {language} ({culture ?? "none"})", TaskTexts.Language(culture) == language && !string.IsNullOrWhiteSpace(TaskTexts.Name(task, culture)));
    }

    var taskNames = new[] { "fr-FR", "pt-PT", "en-GB" }.Select(c => TaskTexts.Name(task, c)).ToArray();
    var descriptions = new[] { "fr", "pt", "en" }.Select(c => TaskTexts.Description(task, c)).ToArray();
    Check($"task {task}: three different names", taskNames.Distinct().Count() == 3);
    Check($"task {task}: three different descriptions", descriptions.Distinct().Count() == 3);
}

Check("English names start with the plugin name", TaskTexts.Name(TaskTexts.Task.HistoryScan, "en") == "NotifySync: History Scan");
Check("French description of the history scan is French", TaskTexts.Description(TaskTexts.Task.HistoryScan, "fr").StartsWith("Analyse la bibliothèque", StringComparison.Ordinal));
Check("an English server no longer gets French text", !TaskTexts.Description(TaskTexts.Task.CollectionScan, "en-US").StartsWith("Analyse", StringComparison.Ordinal));
Check("language ignores case and underscore", TaskTexts.Language("PT_br") == "pt");

// Music by a favorite artist counts as a favorite, by name without regard to case.
var favArtists = FavoriteRules.NameSet(new string?[] { "Daft Punk", " ", null });
Check("a track by a favorite artist is a favorite", FavoriteRules.IsByFavoriteArtist(new[] { "daft punk" }, favArtists));
Check("an album artist counts too", FavoriteRules.IsByFavoriteArtist(new[] { "Someone", "Daft Punk" }, favArtists));
Check("another artist is no favorite", !FavoriteRules.IsByFavoriteArtist(new[] { "Justice" }, favArtists));
Check("no favorite artist means no favorite track", !FavoriteRules.IsByFavoriteArtist(new[] { "Daft Punk" }, FavoriteRules.NameSet(Array.Empty<string?>())));
Check("a track without artists is no favorite", !FavoriteRules.IsByFavoriteArtist(null, favArtists));
Check("blank names never match", favArtists.Count == 1);
Check("favorites are off in a fresh configuration", !new PluginConfiguration().FavoritesInBell);

// The plugin page's description follows the server language, and the catalogs and meta.json say the same.
Check("description in French", PluginDescription.For("fr-FR") == PluginDescription.French);
Check("description in Portuguese", PluginDescription.For("pt-BR") == PluginDescription.Portuguese && PluginDescription.For("pt_PT") == PluginDescription.Portuguese);
Check("description in English for any other language", PluginDescription.For("de-DE") == PluginDescription.English && PluginDescription.For(null) == PluginDescription.English);
var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
var threeTexts = string.Join("\n\n", PluginDescription.French, PluginDescription.English, PluginDescription.Portuguese);
foreach (var file in new[] { "meta.json", "repository.json", "repository-12-beta.json" })
{
    var path = Path.Combine(repoRoot, file);
    Check($"{file} carries the three texts of the plugin page", System.IO.File.Exists(path) && System.IO.File.ReadAllText(path).Contains(threeTexts.Replace("\n", "\\n"), StringComparison.Ordinal));
}

// A replaced movie that Jellyfin names or dates differently must still be matched to its deleted file
// (measured 2026-11-23 on a real server: Radarr upgraded two films, both stayed "new" in the bell).
// Values below are the ones read from that server: same folder, new name and/or new year.
{
    var dbDir = Path.Combine(Path.GetTempPath(), "notifysync-test-" + Guid.NewGuid().ToString("N"));
    var db = new NotificationDatabase(dbDir, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    const string zw = "​";
    db.SaveDeletedItem("i-lilo", "Lilo et Stitch", "Movie", null, 2002, null, null, "/disk/Film/" + zw + "Lilo and Stitch (2002) {tmdb-11544}/Lilo and Stitch (2002) [MULTI VFF] [Bluray-1080p] [x264] [FR+EN].mkv", null);
    db.SaveDeletedItem("i-snow", "Blanche-Neige et les Sept Nains", "Movie", null, 1938, null, null, "/disk/Film/" + zw + "Snow White and the Seven Dwarfs (1938) {tmdb-408}/Snow White and the Seven Dwarfs (1938) [MULTI VFF] [Bluray-1080p] [x264] [EN+FR].mkv", null);
    db.SaveDeletedItem("i-other", "Autre film", "Movie", null, 2001, null, null, "/disk/Film/" + zw + "Autre film (2001) {tmdb-1}/Autre film (2001) [x264].mkv", null);
    Check("a replaced movie is matched when its name and year are unchanged", db.TryGetDeletedMatch("Autre film", "Movie", 2001) != null);
    Check("a replaced movie is matched by its folder when Jellyfin changed the name and the year (Lilo)",
        db.TryGetDeletedMatch("Lilo & Stitch", "Movie", 2025, null, null, null, "/disk/Film/" + zw + "Lilo and Stitch (2002) {tmdb-11544}/Lilo and Stitch (2002) [MULTI VFF] [Bluray-1080p] [x265] [FR+EN].mkv") is { ItemId: "i-lilo" });
    Check("a replaced movie is matched by its folder when Jellyfin changed the year (Snow White)",
        db.TryGetDeletedMatch("Blanche-Neige et les sept nains", "Movie", 1937, null, null, null, "/disk/Film/" + zw + "Snow White and the Seven Dwarfs (1938) {tmdb-408}/Snow White and the Seven Dwarfs (1938) [MULTI VFF] [Bluray-1080p] [x265] [FR+EN].mkv") is { ItemId: "i-snow" });
    Check("another film in another folder is not matched", db.TryGetDeletedMatch("Un autre titre", "Movie", 1999, null, null, null, "/disk/Film/Un autre titre (1999) {tmdb-9}/Un autre titre (1999) [x265].mkv") == null);
    Check("a folder shared by many films proves nothing", db.TryGetDeletedMatch("Un autre titre", "Movie", 1999, null, null, null, "/disk/Film/Un autre titre.mkv") == null);
    Check("without a path the movie is still matched by name and year only", db.TryGetDeletedMatch("Un autre titre", "Movie", 1999) == null);
    Check("an episode is never matched by its folder", db.TryGetDeletedMatch("Lilo & Stitch", "Episode", 2025, "Serie", 1, 1, "/disk/Film/" + zw + "Lilo and Stitch (2002) {tmdb-11544}/Lilo and Stitch (2002) [x265].mkv") == null);
    Check("movie folder key ignores the invisible characters and the case", MediaChangeDetector.MovieFolderKey("/d/" + zw + "Lilo and Stitch (2002) {TMDB-11544}/f.mkv") == "lilo and stitch (2002) {tmdb-11544}");
    Check("movie folder key is null for a plain shared folder", MediaChangeDetector.MovieFolderKey("/d/Films/f.mkv") == null);
    Check("movie folder key reads Windows paths", MediaChangeDetector.MovieFolderKey(@"D:\Films\Heat (1995)\Heat.mkv") == "heat (1995)");
    try { Directory.Delete(dbDir, true); } catch { /* the pooled connection may still hold the file */ }
}

// The late recovery of an upgrade is for a title that has just arrived: on an older card, a deleted
// duplicate of the same name turned the kept copy into a false "upgrade".
{
    var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    Check("an upgrade is recovered on a card that has just arrived", MediaChangeDetector.IsFreshArrival(now.AddMinutes(-4), now));
    Check("an upgrade is not recovered on a card older than 30 minutes", !MediaChangeDetector.IsFreshArrival(now.AddMinutes(-31), now));
    Check("an upgrade is not recovered on a card loaded at startup", !MediaChangeDetector.IsFreshArrival(null, now));
}

// A collection card follows its title's name, year, series and pictures, and nothing else.
{
    var added = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    var card = new NotificationItem { Id = "col:c:i", RealItemId = "i", Name = "raw.file.name", Category = "Saga", DateCreated = added, Type = "Movie", FilePath = "/old.mkv", Size = 1 };
    var library = new NotificationItem { Id = "i", Name = "Real Title", Category = "Films", Type = "Movie" };
    var other = new NotificationItem { Id = "col:c:j", RealItemId = "j", Name = "Other", Category = "Saga", Type = "Movie" };
    var cards = new List<NotificationItem> { card, library, other };
    var fresh = new NotificationItem { Id = "col:x:i", RealItemId = "i", Name = "Real Title", Category = string.Empty, DateCreated = added.AddDays(5), Type = "Movie", ProductionYear = 2001, PrimaryImageTag = "p2", BackdropImageTags = new List<string> { "b2" }, FilePath = "/new.mkv", Size = 2 };
    var changed = CollectionRules.RefreshCards(cards, fresh);
    Check("a renamed title renames its collection card", changed.Count == 1 && cards[0].Name == "Real Title" && cards[0].ProductionYear == 2001);
    Check("a collection card takes the new pictures", cards[0].PrimaryImageTag == "p2" && cards[0].BackdropImageTags.SequenceEqual(new[] { "b2" }));
    Check("a refreshed collection card keeps its id, tab, date and file", cards[0].Id == "col:c:i" && cards[0].Category == "Saga" && cards[0].DateCreated == added && cards[0].FilePath == "/old.mkv" && cards[0].Size == 1);
    Check("only the cards of that title are touched", ReferenceEquals(cards[1], library) && ReferenceEquals(cards[2], other));
    Check("the card held by a reader is not modified in place", card.Name == "raw.file.name");
    Check("an unchanged title rewrites nothing", CollectionRules.RefreshCards(cards, fresh).Count == 0);
}

// A collection's name is shown as a tab: an account that may not see the collection must not get its cards.
{
    var shown = Guid.NewGuid(); var hidden = Guid.NewGuid(); var item = Guid.NewGuid();
    Func<Guid, bool> canSee = id => id == shown;
    Check("a card of a collection hidden from the account is left out", CollectionRules.IsFromHiddenCollection($"col:{hidden:N}:{item}", canSee));
    Check("a card of a collection the account sees stays", !CollectionRules.IsFromHiddenCollection($"col:{shown:N}:{item}", canSee));
    Check("a library card is never concerned", !CollectionRules.IsFromHiddenCollection(item.ToString(), _ => false));
    Check("a collection card whose collection cannot be read is left out", CollectionRules.IsFromHiddenCollection("col:garbage", _ => true));
}

// Blocking a title is an edit by hand: the cached views must be rebuilt then.
{
    Check("an edit by hand rebuilds the views", CollectionRules.IsManualEdit(ItemUpdateType.MetadataEdit));
    Check("an edit by hand that also saves images rebuilds the views", CollectionRules.IsManualEdit(ItemUpdateType.MetadataEdit | ItemUpdateType.ImageUpdate));
    Check("a library refresh does not", !CollectionRules.IsManualEdit(ItemUpdateType.MetadataImport) && !CollectionRules.IsManualEdit(ItemUpdateType.MetadataDownload) && !CollectionRules.IsManualEdit(ItemUpdateType.None));
}

// Removing a folder named like many others ("videos") must not take the cards, or the new titles,
// of every folder of that name: it took 26 cards of a library that had not moved.
{
    var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    var gone = new[] { new DeletedFolder("/temp/trial/videos", "Folder") };
    var card = new NotificationItem { Id = "a", FilePath = "/home/u/Videos/a.mp4" };
    Check("an old card in another folder of the same name stays", !MediaChangeDetector.IsTwinFromDeletedFolder(card, gone, null, now, out _) && !MediaChangeDetector.IsTwinFromDeletedFolder(card, gone, now.AddMinutes(-31), now, out _));
    Check("a copy that has just arrived is still recognised as moved", MediaChangeDetector.IsTwinFromDeletedFolder(card, gone, now.AddMinutes(-1), now, out var from) && from == "/temp/trial/videos");
    Check("an upgrade is never taken for a moved copy", !MediaChangeDetector.IsTwinFromDeletedFolder(new NotificationItem { Id = "b", FilePath = "/home/u/Videos/b.mp4", IsUpgrade = true }, gone, now, now, out _));
    Check("a folder still on disk has not moved: nothing new is silenced for it", MediaChangeDetector.FoldersThatLeft(gone, _ => true).Length == 0);
    Check("a folder gone from disk can still explain a move", MediaChangeDetector.FoldersThatLeft(gone, _ => false).Length == 1);
    var series = new[] { new DeletedFolder("/tv/Show (2020)", "Series") };
    Check("a series folder left behind still explains a move", MediaChangeDetector.FoldersThatLeft(series, _ => true).Length == 1);
    var library = new[] { new DeletedFolder("/config/root/default/Films", "CollectionFolder") };
    Check("a library definition taken away never explains a move", MediaChangeDetector.FoldersThatLeft(library, _ => false).Length == 0);
}

// Deleting one of two byte-identical copies must not take the card of the copy that is kept.
{
    var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    var removed = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "Title", ProductionYear = 2001, Size = 10 };
    var kept = new NotificationItem { Id = "kept", Type = "Movie", Name = "Title", ProductionYear = 2001, Size = 10 };
    Check("an old card of an identical copy stays when the other copy is deleted", !MediaChangeDetector.IsTwinOfRemovedFile(kept, removed, null, now) && !MediaChangeDetector.IsTwinOfRemovedFile(kept, removed, now.AddMinutes(-31), now));
    Check("a copy that has just arrived is still the tail of a move", MediaChangeDetector.IsTwinOfRemovedFile(kept, removed, now.AddMinutes(-1), now));
    Check("a copy of another size is never taken for it", !MediaChangeDetector.IsTwinOfRemovedFile(new NotificationItem { Id = "o", Type = "Movie", Name = "Title", ProductionYear = 2001, Size = 11 }, removed, now, now));
}

// The read and dismiss routes write only ids the bell holds: an account could fill the database
// with invented ones, as an unknown id was stored as sent.
{
    var series = Guid.NewGuid().ToString("N");
    var held = new List<NotificationItem>
    {
        new NotificationItem { Id = "e1", SeriesId = series },
        new NotificationItem { Id = "e2", SeriesId = series },
        new NotificationItem { Id = "m1" },
        new NotificationItem { Id = "col:c:i", RealItemId = "i" },
    };
    IReadOnlyList<string> Ids(params string[] asked) => NotificationIdRules.Resolve(held, asked);
    Check("an invented id is not written", Ids("invented", Guid.NewGuid().ToString()).Count == 0);
    Check("an invented id does not take the known ones with it", Ids("m1", "invented").SequenceEqual(new[] { "m1" }));
    Check("a collection card id is kept", Ids("col:c:i").SequenceEqual(new[] { "col:c:i" }));
    Check("a series id stands for its episodes", Ids(series).SequenceEqual(new[] { "e1", "e2" }));
    Check("an id asked twice is written once", Ids("e1", series, "e1").OrderBy(x => x).SequenceEqual(new[] { "e1", "e2" }));
    Check("empty ids are ignored", Ids(string.Empty).Count == 0);
    var many = Enumerable.Range(0, 2000).Select(i => new NotificationItem { Id = "n" + i }).ToList();
    Check("more than 500 known ids are all kept", NotificationIdRules.Resolve(many, many.Select(n => n.Id)).Count == 2000);
}

// A series moved or deleted: an episode written after its folder left is new, not part of the move.
{
    var root = Path.Combine(Path.GetTempPath(), "notifysync-test-" + Guid.NewGuid().ToString("N"));
    var db = new NotificationDatabase(Path.Combine(root, "db"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    db.SaveDeletedItem("s1", "Show", "Series", null, 2020, null, null, "/tv/Show (2020)", null);
    var folders = db.GetDeletedFolderPathsSince(DateTime.UtcNow.AddHours(-1));
    var season = Directory.CreateDirectory(Path.Combine(root, "tv2", "Show (2020)", "Saison 01")).FullName;
    string Episode(string name, DateTime written)
    {
        var path = Path.Combine(season, name);
        System.IO.File.WriteAllText(path, name);
        System.IO.File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    // EXG-027: a move keeps the file's date, or writes it before the old folder is removed.
    Check("an episode written before its folder left is still recognised as moved", MediaChangeDetector.CameFromDeletedFolder(Episode("moved.mkv", DateTime.UtcNow.AddDays(-30)), folders, out _));
    Check("an episode written after its folder left is new", !MediaChangeDetector.CameFromDeletedFolder(Episode("new.mkv", DateTime.UtcNow.AddMinutes(1)), folders, out _));
    Check("a file whose date cannot be read is still recognised as moved", MediaChangeDetector.CameFromDeletedFolder(Path.Combine(season, "absent.mkv"), folders, out _));
    try { Directory.Delete(root, true); } catch { /* the pooled connection may still hold the file */ }
}

// The log tells an absent File Transformation from a registration that failed.
{
    async Task<string> StartupLog()
    {
        var log = new ListLogger();
        await new NotifySyncEntryPoint(log).StartAsync(CancellationToken.None);
        return string.Join("\n", log.Lines);
    }

    var absent = await StartupLog();
    Check("without File Transformation the log says it is not installed", absent.Contains("is not installed", StringComparison.Ordinal));

    // An assembly of that name without the expected type: installed, and the registration fails.
    System.Reflection.Emit.AssemblyBuilder
        .DefineDynamicAssembly(new System.Reflection.AssemblyName("Jellyfin.Plugin.FileTransformation"), System.Reflection.Emit.AssemblyBuilderAccess.Run)
        .DefineDynamicModule("m");
    var broken = await StartupLog();
    Check("a failed registration is not reported as not installed", !broken.Contains("is not installed", StringComparison.Ordinal));
    Check("a failed registration says so and gives the manual line", broken.Contains("registration failed", StringComparison.Ordinal) && broken.Contains("/NotifySync/client.js", StringComparison.Ordinal));
}

// Settings that could not be read are the defaults: nothing stored may be dropped on their word.
{
    var root = Path.Combine(Path.GetTempPath(), "notifysync-test-" + Guid.NewGuid().ToString("N"));
    var db = new NotificationDatabase(root, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    var defaults = new PluginConfiguration();
    db.UpdateCollectionSnapshot("col", new[] { "film" });
    db.SaveDeletedItem("old", "Old", "Movie", null, 2020, null, null, "/films/Old.mkv", null);
    using (var sql = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "notifications.db")))
    {
        sql.Open();
        using var cmd = sql.CreateCommand();
        cmd.CommandText = "UPDATE DeletedItems SET DeletedAt = @d";
        cmd.Parameters.AddWithValue("@d", DateTime.UtcNow.AddDays(-100).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    SettingsDataRules.ForgetUncheckedCollections(db, defaults, settingsRead: false);
    SettingsDataRules.PurgeDeletionLog(db, defaults, settingsRead: false);
    Check("unread settings keep the collection member lists", db.GetCollectionSnapshot("col").Count == 1);
    Check("unread settings keep the deletion log", db.GetDeletedItems().Count == 1);

    SettingsDataRules.ForgetUncheckedCollections(db, defaults, settingsRead: true);
    SettingsDataRules.PurgeDeletionLog(db, defaults, settingsRead: true);
    Check("read settings with no collection forget the member lists", db.GetCollectionSnapshot("col").Count == 0);
    Check("read settings purge the entries past the retention", db.GetDeletedItems().Count == 0);
    try { Directory.Delete(root, true); } catch { /* the pooled connection may still hold the file */ }
}

// D72: a file replaced at equal quality is not a new title. Jellyfin removes the old item and adds
// another one; the card, when there was one, keeps its place and each account's state.
{
    using var server = new FakeServer();
    var old = server.Film("Film", "/m/Film [1080p].mkv", 1000, minutesAgo: 600);
    server.Add(old);
    server.Manager.Db.BulkSetDismissed("u1", new[] { old.Id.ToString() });
    var date = server.Card(old)!.DateCreated;
    server.Remove(old);
    var copy = server.Film("Film", "/m/Film (2001) [1080p].mkv", 1100);
    server.Add(copy);
    Check("D72 a file replaced at equal quality keeps the card's date", server.Card(copy)?.DateCreated == date);
    Check("D72 it stays removed for the account that removed it", server.Manager.Db.GetUserStates("u1").TryGetValue(copy.Id.ToString(), out var state) && state.IsDismissed);
}

{
    // Not in the bell before the replacement: nothing to announce.
    using var server = new FakeServer();
    var old = server.Film("Film", "/m/Film [1080p].mkv", 1000, minutesAgo: 600);
    server.Remove(old);
    var copy = server.Film("Film", "/m/Film (2001) [1080p].mkv", 1100);
    server.Add(copy);
    server.Update(copy);
    Check("D72 a replaced file that had no card is not announced", server.Card(copy) == null);
}

{
    // An episode arrives before Jellyfin links it to its series: the match comes with the update.
    using var server = new FakeServer();
    var old = server.Episode("Show", 1, 1, "/tv/Show/S01E01 [1080p].mkv", 1000, minutesAgo: 600);
    server.Add(old);
    var date = server.Card(old)!.DateCreated;
    server.Remove(old);
    var copy = server.Episode("Show", 1, 1, "/tv/Show/S01E01 v2 [1080p].mkv", 1100);
    copy.SeriesName = null;
    server.Add(copy);
    copy.SeriesName = "Show";
    server.Update(copy);
    Check("D72 an episode linked to its series late still takes the old card's date", server.Card(copy)?.DateCreated == date);
}

{
    using var server = new FakeServer();
    var old = server.Film("Film", "/m/Film [1080p].mkv", 1000, minutesAgo: 600);
    server.Add(old);
    server.Remove(old);
    var better = server.Film("Film", "/m/Film [2160p].mkv", 3000);
    server.Add(better);
    Check("D72 a better file is still announced as an upgrade", server.Card(better)?.IsUpgrade == true);
    var track = server.Film("Intro", "/music/A/Intro.mp3", 10, minutesAgo: 600);
    server.Remove(track);
    var other = server.Film("Other", "/m/Other.mkv", 20);
    server.Add(other);
    Check("D72 an unrelated addition after a removal is announced", server.Card(other) != null);
}

// D73: "Regenerate history" keeps the date of the cards held: it decides what "Clear list" hides.
{
    using var server = new FakeServer();
    var film = server.Film("Film", "/m/Film.mkv", 1000, minutesAgo: 600);
    server.Add(film);
    var date = server.Card(film)!.DateCreated;
    film.DateCreated = DateTime.UtcNow; // the file was touched since
    server.Manager.ManualHistoryScan(new Progress<double>(), CancellationToken.None);
    Check("D73 regenerating keeps the date of a card", server.Card(film)?.DateCreated == date);
}

// D74: a moved series that was not in the bell is not announced later on.
{
    using var server = new FakeServer();
    var old = server.Episode("Show", 1, 1, "/tv/Show/S01E01.mkv", 1000, minutesAgo: 600);
    server.Remove(old);
    var moved = server.Episode("Show", 1, 1, "/anime/Show/S01E01.mkv", 1000);
    server.Add(moved);
    Check("D74 a moved title that was not in the bell is not announced", server.Card(moved) == null);

    // Days later the deletion log no longer explains it, and a metadata refresh reports the item.
    using (var sql = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(server.Plugin.PluginDataFolderPath, "notifications.db")))
    {
        sql.Open();
        using var cmd = sql.CreateCommand();
        cmd.CommandText = "DELETE FROM DeletedItems";
        cmd.ExecuteNonQuery();
    }

    server.Update(moved);
    Thread.Sleep(900);
    Check("D74 nor at a later metadata refresh", server.Card(moved) == null);
    var kept = server.Film("Film", "/m/Film.mkv", 500);
    server.Add(kept);
    server.Manager.ManualHistoryScan(new Progress<double>(), CancellationToken.None);
    Check("D74 nor by regenerating the history", server.Card(moved) == null && server.Card(kept) != null);

    // Removed from the library: the memory of the move goes with the item.
    server.Remove(moved);
    Check("D74 a removed item is judged afresh if it comes back", !server.Manager.Db.IsUnannounced(moved.Id.ToString()));
}

// D79: the injected tag does not hold the page back, and an older hand-added tag is not doubled.
{
    string Injected(string html) => NotifySyncTransformation.Transform(new FileTransformationPayload { Contents = html });
    Check("D79 the script loads without blocking the page", Injected("<body></body>").Contains("<script defer src=\"/NotifySync/client.js\"></script>", StringComparison.Ordinal));
    var manual = "<body><script src=\"/NotifySync/client.js\"></script></body>";
    Check("D79 a tag already there, the old form included, is left as it is", Injected(manual) == manual);
    Check("D79 a second pass adds nothing", Injected(Injected("<body></body>")) == Injected("<body></body>"));
}

// A series that leaves whole is reported as its folder alone: what was remembered under it is
// forgotten too, or the same paths, which give the same ids, are never announced again.
foreach (var (tv, sep) in new[] { ("/tv", "/"), (@"D:\tv", @"\") })
{
    using var server = new FakeServer();
    MediaBrowser.Controller.Entities.TV.Episode Moved(string series, long size)
    {
        var old = server.Episode(series, 1, 1, string.Join(sep, "/old", series, "S01E01.mkv"), size, minutesAgo: 600);
        server.Remove(old);
        var moved = server.Episode(series, 1, 1, string.Join(sep, tv, series, "S01", "S01E01.mkv"), size);
        server.Add(moved);
        return moved;
    }

    var gone = Moved("Serie", 1000);
    var neighbour = Moved("Serie 2", 2000);
    server.Remove(new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Name = "Serie", Path = tv + sep + "Serie" });
    Check($"a folder removed forgets the episodes under it ({sep})", !server.Manager.Db.IsUnannounced(gone.Id.ToString()));
    Check($"a folder removed leaves its neighbour of a longer name ({sep})", server.Manager.Db.IsUnannounced(neighbour.Id.ToString()));
}

// The table as the 6.1.3.1 beta created it, without the path.
{
    var root = Path.Combine(Path.GetTempPath(), "notifysync-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    using var sql = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "notifications.db"));
    sql.Open();
    using var cmd = sql.CreateCommand();
    cmd.CommandText = "CREATE TABLE UnannouncedItems (ItemId TEXT PRIMARY KEY); INSERT INTO UnannouncedItems VALUES ('kept')";
    cmd.ExecuteNonQuery();
    var db = new NotificationDatabase(root, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('UnannouncedItems') WHERE name = 'FilePath'";
    Check("a 6.1.3.1 database gets the path column", (long)cmd.ExecuteScalar()! == 1);
    Check("a 6.1.3.1 database keeps what it remembered", db.IsUnannounced("kept"));
    try { Directory.Delete(root, true); } catch { /* the pooled connection may still hold the file */ }
}

// An episode without a number matches a deletion on its name alone: another series of the same
// episode name, elsewhere, is not the file being replaced.
{
    var now = DateTime.UtcNow;
    DeletedItemRecord Gone(string? series, int? season, int? number) => new DeletedItemRecord { Name = "Pilot", Type = "Episode", SeriesName = series, ParentIndexNumber = season, IndexNumber = number, DeletedAt = now, FilePath = "/tv/A/Pilot.mkv" };
    NotificationItem Come(string? series, int? season, int? number, string path = "/tv/B/Pilot.mkv") => new NotificationItem { Name = "Pilot", Type = "Episode", SeriesName = series, ParentIndexNumber = season, IndexNumber = number, FilePath = path };
    bool Replaces(DeletedItemRecord gone, NotificationItem come) => MediaChangeDetector.IsReplacement(gone, come, now.AddMinutes(-10));

    Check("an episode without a number from another series is no replacement", !Replaces(Gone("A", null, null), Come("B", null, null)));
    Check("an episode whose series is not linked yet, elsewhere, is no replacement", !Replaces(Gone("A", 1, 1), Come(null, 1, 1)));
    Check("an episode without a season, elsewhere, is no replacement", !Replaces(Gone("A", null, 1), Come("A", null, 1)));
    Check("the same series, season and number is a replacement in any folder", Replaces(Gone("A", 1, 1), Come("A", 1, 1)));
    Check("an episode without a number in the same folder is a replacement", Replaces(Gone("A", null, null), Come("A", null, null, "/tv/A/Pilot v2.mkv")));
}

// The deletion log as 5.5.0.0 created it: the columns an index needs come with the migrations.
{
    var root = Path.Combine(Path.GetTempPath(), "notifysync-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    using var sql = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "notifications.db"));
    sql.Open();
    using var cmd = sql.CreateCommand();
    cmd.CommandText = "CREATE TABLE DeletedItems (Id INTEGER PRIMARY KEY AUTOINCREMENT, ItemId TEXT NOT NULL, Name TEXT NOT NULL, Type TEXT NOT NULL, SeriesName TEXT, ProductionYear INTEGER, DeletedAt TEXT NOT NULL)";
    cmd.ExecuteNonQuery();
    var db = new NotificationDatabase(root, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    db.SaveDeletedItem("e", "Pilot", "Episode", "Show", 2020, 1, 1, "/tv/Show/S01E01.mkv", 10);
    Check("a 5.5.0.0 database records a deletion", db.GetDeletedItems().Count == 1);
    cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('idx_deleted_date', 'idx_deleted_episode', 'idx_deleted_name', 'idx_deleted_matched', 'idx_deleted_item')";
    Check("a 5.5.0.0 database gets every index of the deletion log", (long)cmd.ExecuteScalar()! == 5);
    try { Directory.Delete(root, true); } catch { /* the pooled connection may still hold the file */ }
}

// A replacement recognised only at a metadata refresh marks its deletion too, or the settings
// page lists the old file as orphaned.
{
    using var server = new FakeServer();
    var old = server.Film("Film", "/a/Film [1080p].mkv", 1000, minutesAgo: 600);
    server.Remove(old);
    var copy = server.Film("Raw.File.Name", "/b/Film [1080p].mkv", 1100);
    server.Add(copy);
    copy.Name = "Film";
    server.Update(copy);
    Check("a replacement found at a refresh drops the new card", server.Card(copy) == null);
    Check("a replacement found at a refresh marks the deletion as replaced", server.Manager.Db.GetDeletedItems().Single().MatchedNotificationId == copy.Id.ToString());
}

Console.WriteLine(failed == 0 ? "All tests passed." : failed + " test(s) failed.");
return failed == 0 ? 0 : 1;

internal sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<NotifySyncEntryPoint>
{
    public List<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Add(formatter(state, exception));
}
