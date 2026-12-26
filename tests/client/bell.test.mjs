// The bell's labels and grouping, run on client.js itself: the functions are cut out of the
// file by their surrounding markers and evaluated with stand-in strings, without a browser.
// Usage: node tests/client/bell.test.mjs [path/to/client.js]
import fs from 'node:fs';
const src = fs.readFileSync(process.argv[2] || new URL('../../client.js', import.meta.url), 'utf8');
const grab = (start, end) => { const a = src.indexOf(start); const b = src.indexOf(end, a); if (a < 0 || b < 0) throw new Error('missing ' + start); return src.slice(a, b); };
const code = [
  grab('    const episodeSpan', '    // "Quota per Category"'),
  grab('    const upgradeKindLabel', '    const formatEpisodeTitle'),
].join('\n');
const T = { badgeNew: 'NEW', badgeUpgrade: 'UPD', badgeAdded: 'ADDED', badgeAddedTo: 'ADDED TO', kindQuality: 'Quality', kindCodec: 'Codec', kindAudio: 'Audio', kindAll: 'All' };
const mk = new Function('T', 'state', `let activeFilter = state.f; let currentData = []; ${code}; return { processGrouping, upgradeBadgeText, unreadSeen, isUnreadCard, showsBadge, mergeCollectionTwins, twinIdsOf, collectionBadgeTexts, cardStyle: typeof cardStyle === 'function' ? cardStyle : () => 'style-new', setData: d => { currentData = d; }, setF: f => { activeFilter = f; } };`);
const api = mk(T, { f: 'All' });
let fail = 0; const check = (n, ok) => { console.log((ok ? 'OK    ' : 'FAIL  ') + n); if (!ok) fail++; };
const now = Date.now();
// Issue #12: a title added to a monitored collection is not new to the server.
const film = { Id: 'col:aaa:111', RealItemId: '111', Type: 'Movie', Category: 'Marvel', DateCreated: new Date(now).toISOString() };
check('collection film in All says ADDED TO Marvel', api.upgradeBadgeText(film) === 'ADDED TO Marvel');
api.setF('Marvel');
check('collection film in its tab says ADDED', api.upgradeBadgeText(film) === 'ADDED');
api.setF('All');
check('library film still says NEW', api.upgradeBadgeText({ Id: '222', Type: 'Movie', Category: 'Movie' }) === 'NEW');
const ep = (id, cat) => ({ Id: id, Type: 'Episode', SeriesId: 'S1', SeriesName: 'Show', Category: cat, IndexNumber: 1, ParentIndexNumber: 1, DateCreated: new Date(now - 1000).toISOString() });
const cards = api.processGrouping([ep('e1', 'Series'), ep('e2', 'Series'), ep('col:bbb:e3', 'Anime picks')]);
check('collection episode keeps its own card', cards.length === 2 && cards.some(c => c.Category === 'Anime picks' && !c.IsGroup));
const grp = cards.find(c => c.IsGroup);
check('library group card still says NEW', grp && api.upgradeBadgeText(grp) === 'NEW');
// Opening the bell marks everything read; NEW must outlive that until the panel closes.
check('unseen card is unread', api.isUnreadCard({ Id: 'a', IsNew: true }));
check('seen card is not unread', !api.isUnreadCard({ Id: 'b', IsNew: false }));
api.unreadSeen.add('a2');
check('card marked read while open is still unread', api.isUnreadCard({ Id: 'a2', IsNew: false }));
check('group card is unread through a member', api.isUnreadCard({ Id: 'S1', IsNew: false, MemberIds: ['x', 'a2'] }));
check('unseen library card shows its badge', api.showsBadge({ Id: 'a', IsNew: true }));
api.unreadSeen.clear();
check('once seen and closed, a library card has no badge', !api.showsBadge({ Id: 'a2', IsNew: false }));
check('seen upgrade keeps its badge', api.showsBadge({ Id: 'u', IsNew: false, IsUpgrade: true }));
check('seen collection card keeps its badge', api.showsBadge({ Id: 'col:aaa:111', IsNew: false }));
// A title announced by its library and by a collection holding it: one card in "All".
const lib = { Id: 'aaaa1111-0000-0000-0000-000000000001', Type: 'Movie', Category: 'Films', IsNew: true, DateCreated: new Date(now).toISOString() };
const colTwin = { Id: 'col:bbb:aaaa1111-0000-0000-0000-000000000001', RealItemId: 'AAAA1111-0000-0000-0000-000000000001', Type: 'Movie', Category: 'Classiques', IsNew: true, DateCreated: new Date(now).toISOString() };
const colAlone = { Id: 'col:bbb:cccc3333-0000-0000-0000-000000000003', RealItemId: 'cccc3333-0000-0000-0000-000000000003', Type: 'Movie', Category: 'Classiques', IsNew: true, DateCreated: new Date(now - 1000).toISOString() };
api.setData([lib, colTwin, colAlone]);
const merged = api.mergeCollectionTwins(api.processGrouping([lib, colTwin, colAlone]));
check('twin collection card is merged into the library card', merged.length === 2 && !merged.some(c => c.Id === colTwin.Id));
check('library card carries the collection name', merged.find(c => c.Id === lib.Id).AlsoIn.join() === 'Classiques');
check('collection card without a library twin stays', merged.some(c => c.Id === colAlone.Id));
check('the bell counts the title once', merged.filter(c => c.IsNew).length === 2);
check('merged card shows ADDED TO next to NEW', api.collectionBadgeTexts(merged.find(c => c.Id === lib.Id)).join() === 'ADDED TO Classiques');
check('three collections show two names and a count', api.collectionBadgeTexts({ AlsoIn: ['A', 'B', 'C', 'D'] }).join() === 'ADDED TO A,ADDED TO B,+2');
check('dismissing the library card takes its twin too', api.twinIdsOf([lib.Id]).join() === colTwin.Id);
check('a library card without twin takes nothing more', api.twinIdsOf(['zzzz']).length === 0);
const seenLib = { ...lib, IsNew: false };
api.setData([seenLib, colTwin]);
const seenMerged = api.mergeCollectionTwins(api.processGrouping([seenLib, colTwin]));
check('a seen merged card has no NEW but keeps the collection badge', !api.showsBadge(seenMerged[0]) && api.collectionBadgeTexts(seenMerged[0]).length === 1);
api.setData([]);
check('with no collection notification nothing changes', api.mergeCollectionTwins([lib]).length === 1);
// Episodes: a library group and a collection group for the same series merge as well.
const mkEp = (id, cat, extra = {}) => ({ Id: id, Type: 'Episode', SeriesId: 'S1', SeriesName: 'Show', Category: cat, IndexNumber: 1, ParentIndexNumber: 1, IsNew: true, DateCreated: new Date(now - 500).toISOString(), ...extra });
const eps = [mkEp('e0000001-0000-0000-0000-000000000001', 'Séries'), mkEp('e0000002-0000-0000-0000-000000000002', 'Séries'),
    mkEp('col:ccc:e0000001-0000-0000-0000-000000000001', 'Classiques', { RealItemId: 'e0000001-0000-0000-0000-000000000001' }),
    mkEp('col:ccc:e0000002-0000-0000-0000-000000000002', 'Classiques', { RealItemId: 'e0000002-0000-0000-0000-000000000002' })];
api.setData(eps);
const epCards = api.mergeCollectionTwins(api.processGrouping(eps));
check('two groups of the same episodes become one card', epCards.length === 1 && epCards[0].IsGroup && epCards[0].AlsoIn.join() === 'Classiques');
// The banner image: as many pixels as the screen draws (it was 380 × 160 everywhere, blurred on a TV).
check('no banner image is asked at a fixed size', !src.includes('fillWidth=380&'));
const sizeAt = (devicePixelRatio, tv) => new Function('window', 'isTvLayout', `${grab('    const heroSize', '    // One row per stop')}; return heroSize();`)({ devicePixelRatio }, () => tv);
check('banner on a PC at 100 %', sizeAt(1, false) === 'fillWidth=380&fillHeight=160');
check('banner on a TV counts the 1.5 scale', sizeAt(1, true) === 'fillWidth=570&fillHeight=240');
check('banner on a dense TV screen', sizeAt(2, true) === 'fillWidth=1140&fillHeight=480');
check('banner size is capped at three times', sizeAt(4, false) === 'fillWidth=1140&fillHeight=480');
// Fetch and Clear, run on client.js with a stand-in localStorage and fetch.
const fcode = [grab('    // Stamp of the stored list', '    const clearAllNotifications'), grab('    const clearAllNotifications', '    const clearCategoryNotifications'), grab('    const fetchData', '    const loadFromCache')].join('\n');
const mkFetch = (res) => {
    const store = new Map(); const calls = [];
    const ls = { getItem: k => store.has(k) ? store.get(k) : null, setItem: (k, v) => store.set(k, String(v)), removeItem: k => store.delete(k) };
    const f = new Function('S', `let isFetching = false, lastFetchTime = 0, firstLoadDone = S.firstLoadDone, currentData = S.currentData, groupedData = [], allCards = [], previousDataIds = new Set(), pollTimeout = null, retryDelay = 2000, lastPulseTime = 0, dataOwner = null, activeFilter = 'All', lastRenderedHtml = null;
        const unreadSeen = new Set();
        const localStorage = S.ls, document = { getElementById: () => null, querySelector: () => null }, setTimeout = (fn, ms) => { S.calls.push('retry'); return 1; }, clearTimeout = () => {};
        const nsKey = k => 'ns-' + k, getUserId = () => S.user, serverUrl = p => p, getAuthHeaders = () => ({}), updateBadge = () => {}, updateList = () => {}, markVisibleAsRead = () => {}, recalculateNewStatus = () => {};
        const fetch = async () => { if (S.during) S.during(); return S.res; }; ${fcode}; return { resetThrottle: () => { lastFetchTime = 0; }, fetchData, clearAllNotifications, get firstLoadDone() { return firstLoadDone; }, get data() { return currentData; } };`);
    const S = { ls, calls, res, firstLoadDone: false, currentData: [], user: 'u1', during: null };
    return { store, calls, S, api: f(S) };
};
{
    const r = mkFetch({ status: 304, ok: false, headers: { get: () => null } });
    r.store.set('ns-etag', '"x"');
    await r.api.fetchData();
    check('a 304 on a never-loaded bell asks again', r.calls.includes('retry') && !r.store.has('ns-etag'));
    // An empty list that did load: its 304 is the answer, not a reason to refetch.
    const r2 = mkFetch({ status: 200, ok: true, json: async () => [], headers: { get: () => '"e1"' } });
    await r2.api.fetchData();
    r2.S.res = { status: 304, ok: false, headers: { get: () => null } }; r2.api.resetThrottle(); r2.calls.length = 0;
    await r2.api.fetchData();
    check('a 304 after an empty list was loaded does not loop', !r2.calls.includes('retry') && r2.store.has('ns-etag'));
    const r3 = mkFetch({ ok: true, status: 200 });
    r3.store.set('ns-data', '[{"Id":"a"}]'); r3.store.set('ns-data-ts', '1'); r3.store.set('ns-etag', '"x"');
    await r3.api.clearAllNotifications();
    check('Clear also empties the stored list', !r3.store.has('ns-data') && !r3.store.has('ns-data-ts') && !r3.store.has('ns-etag'));
}
// Another account signs in on the same page: nothing of the previous one's bell stays.
{
    const list = (id) => ({ status: 200, ok: true, json: async () => [{ Id: id }], headers: { get: () => '"' + id + '"' } });
    const r = mkFetch(list('of-u1'));
    await r.api.fetchData();
    r.S.user = 'u2'; r.api.resetThrottle(); r.calls.length = 0;
    r.S.res = { status: 304, ok: false, headers: { get: () => null } };
    await r.api.fetchData();
    check('after an account change, the previous list is dropped and asked again', r.api.data.length === 0 && r.calls.includes('retry'));
    const r2 = mkFetch(list('of-u1'));
    r2.S.during = () => { r2.S.user = 'u2'; };
    await r2.api.fetchData();
    check('a list that arrives after the account changed is ignored', r2.api.data.length === 0 && !r2.store.has('ns-data') && r2.calls.includes('retry'));
    check('opening the panel forgets another account before drawing', /forgetOtherAccount\(\);\s+activeFilter = 'All';\s+updateList\(drop\);/.test(src));
}
// Two tabs share localStorage: the ETag another tab wrote must not make this tab keep a stale list (D14).
{
    const r = mkFetch({ status: 200, ok: true, json: async () => [{ Id: 'a' }], headers: { get: () => '"e1"' } });
    await r.api.fetchData();
    // The other tab received a newer list and stored it with its own ETag and stamp.
    r.store.set('ns-data', '[{"Id":"a"},{"Id":"b"}]'); r.store.set('ns-data-ts', String(Date.now() + 5000)); r.store.set('ns-etag', '"e2"');
    r.S.res = { status: 304, ok: false, headers: { get: () => null } }; r.api.resetThrottle();
    await r.api.fetchData();
    check('a 304 after another tab stored a newer list shows that list', r.api.data.length === 2);
    r.api.resetThrottle(); r.calls.length = 0;
    await r.api.fetchData();
    check('a 304 with nothing newer stored keeps the list', r.api.data.length === 2 && !r.calls.includes('retry'));
}
// TV: the remote's focus after the last card goes, and syntax the Chromium 56 of older TVs rejects.
const restore = new Function(grab('    const tvFooterAction', '    // A redraw replaces the elements') + '; return tvRestoreIndex;')();
const row = (cls) => [{ classList: { contains: c => c === cls }, dataset: { action: 'clearall' } }];
const rowsNow = [row('filter-pill'), row('dropdown-item'), row('dropdown-item'), row('footer-tools')];
check('after the last card goes, focus stops on a card, not on "Clear list"', restore(rowsNow, 4, 1) === 2);
check('a focus left on the footer stays there', restore(rowsNow, 3, 1, 'clearall') === 3);
check('focus on a middle card stays', restore(rowsNow, 2, 1) === 2);
check('first open lands on the first card', restore(rowsNow, null, 1) === 1);
// The panel's keyboard handler, cut out of client.js and run against stand-in elements.
const keysCode = grab('    const isTvLayout', '    // syncOnly');
const mkKeys = ({ tv, display = 'flex', els = [], pills = [], active = null }) => {
    const S = { closed: 0, bellFocus: 0, handler: null, active };
    const bell = { focus() { S.bellFocus++; } };
    const drop = { style: { display }, contains: x => els.indexOf(x) !== -1 || pills.indexOf(x) !== -1, querySelectorAll: sel => sel === '.filter-pill' ? pills : (sel.indexOf('.hero-section') === 0 ? els : []) };
    const doc = { documentElement: { classList: { contains: () => tv } }, getElementById: id => id === 'notification-dropdown' ? drop : (id === 'netflix-bell' ? bell : null), get activeElement() { return S.active; } };
    new Function('S', 'window', 'document', 'closeDropdown', keysCode)(S, { addEventListener: (t, fn) => { S.handler = fn; } }, doc, () => { S.closed++; });
    S.press = (keyCode, extra) => {
        const e = Object.assign({ keyCode, key: keyCode === 13 ? 'Enter' : (keyCode === 32 ? ' ' : ''), repeat: false, target: S.active, prevented: false, stopped: false, preventDefault() { this.prevented = true; }, stopImmediatePropagation() { this.stopped = true; } }, extra);
        S.handler(e);
        return e;
    };
    return S;
};
const mkCard = (cls) => ({ clicks: 0, click() { this.clicks++; }, contains(x) { return x === this; }, classList: { contains: c => c === cls }, matches(s) { return s.split(', ').indexOf('.' + cls) !== -1; }, focus() {}, scrollIntoView() {}, querySelector: () => null });
{
    const empty = mkKeys({ tv: true });
    const down = empty.press(40);
    check('TV, empty panel: the arrows do not reach the page behind', down.prevented && down.stopped && empty.closed === 0);
    const ok = empty.press(13);
    check('TV, empty panel: OK closes it and returns the focus to the bell', empty.closed === 1 && empty.bellFocus === 1 && ok.prevented);
}
{
    // Caught up: only the "All" tab is left. The remote enters the panel on it and stays there.
    const pill = mkCard('filter-pill');
    const k = mkKeys({ tv: true, pills: [pill] });
    let focused = 0; pill.focus = () => { focused++; k.active = pill; };
    const down = k.press(40);
    check('TV, caught up: Down enters the panel on "All"', down.prevented && down.stopped && focused === 1);
    k.press(40); k.press(38); k.press(37); k.press(39);
    check('TV, caught up: the arrows stay in the panel', k.closed === 0);
    k.press(13);
    check('TV, caught up: OK still closes the panel', k.closed === 1 && k.bellFocus === 1);
}
const withCard = (tv) => { const c = mkCard('dropdown-item'); const k = mkKeys({ tv, els: [c], active: c }); k.card = c; return k; };
check('TV, a card: the arrows are still taken by the panel', withCard(true).press(40).prevented);
{
    const k = withCard(true);
    const held = k.press(13, { repeat: true });
    check('TV, a held OK does not click again', k.card.clicks === 0 && held.prevented);
    k.press(13);
    check('TV, OK opens the focused card once', k.card.clicks === 1);
}
// The system's long-press click (seen on the Philips, no key event reaches the page) lands on the first
// card right after the panel opened: the card click is ignored in TV mode for a moment after opening.
check('TV, a card click right after the panel opened is ignored (held OK echo)',
    /panelOpenedAt = Date\.now\(\)/.test(src) && /isTvLayout\(\) && Date\.now\(\) - panelOpenedAt < 600\) return;/.test(src));
// Keyboard on a computer: Escape closes the panel, Enter and Space act on a card, and the cards can be reached.
{
    const k = withCard(false);
    const esc = k.press(27, { key: 'Escape' });
    check('PC, Escape closes the panel and returns the focus to the bell', k.closed === 1 && k.bellFocus === 1 && esc.prevented);
    k.press(13);
    check('PC, Enter on a card clicks it', k.card.clicks === 1);
    const sp = k.press(32);
    check('PC, Space on a card clicks it without scrolling the page', k.card.clicks === 2 && sp.prevented);
    k.press(13, { repeat: true });
    check('PC, a held Enter clicks once', k.card.clicks === 2);
    const pill = mkCard('filter-pill');
    const onPill = k.press(13, { target: pill });
    check('PC, Enter on a pill is left to the pill', pill.clicks === 0 && !onPill.prevented);
    const shut = mkKeys({ tv: false, display: 'none' });
    shut.press(27, { key: 'Escape' });
    check('PC, Escape does nothing while the panel is closed', shut.closed === 0);
}
check('TV, Escape still closes the panel', (() => { const k = withCard(true); k.press(27); return k.closed === 1 && k.bellFocus === 1; })());
check('cards and footer take the focus on every layout', /const cardStop = ' tabindex="0"';/.test(src) && !/tvStop/.test(src) && src.includes('class="footer-tools"${cardStop}') && src.includes('class="hero-section"${cardStop}'));
check('the panel is a labelled dialog', src.includes("drop.setAttribute('role', 'dialog')") && src.includes("drop.setAttribute('aria-label', T.header)"));
check('the bell says it opens a dialog and whether it is open', src.includes("bellBtn.setAttribute('aria-haspopup', 'dialog')") && src.includes("bell.setAttribute('aria-expanded', 'false')") && src.includes("bellBtn.setAttribute('aria-expanded', 'true')"));
check('a keyboard click on the bell moves the focus into the panel', /e\.detail === 0 && !isTvLayout\(\)/.test(src));
// Screen readers: decoration is hidden, the favorite star is named, in the three languages.
check('the favorite star is an image named "Favorites" on the cards and the large card', (src.match(/<span class="ns-fav" role="img" aria-label="\$\{T\.filterFav\}">★<\/span>/g) || []).length === 2 && !/<span class="ns-fav">/.test(src));
check('the star label exists in fr, en and pt', ['Favoris', 'Favorites', 'Favoritos'].every(t => src.includes('filterFav: "' + t + '"')));
check('the swipe-delete strip and the placeholder icon are hidden from screen readers', src.includes('<div class="swipe-delete" aria-hidden="true">') && src.includes('<span class="material-icons" aria-hidden="true" style="color:#555;font-size:24px;">'));
check('the thumbnail has an empty alt', /<img data-src="\$\{imgUrl\}" alt="" /.test(src));
const codeOnly = src.split('\n').filter(l => !/^\s*\/\//.test(l)).join('\n')
    .replace(/'(?:[^'\\\n]|\\.)*'|"(?:[^"\\\n]|\\.)*"|`(?:[^`\\]|\\.)*`/g, '""').replace(/\/\/[^\n]*/g, '');
check('no ?? (Chromium 56)', !/\?\?/.test(codeOnly));
check('no ?. (Chromium 56)', !/\?\.[A-Za-z_$[(]/.test(codeOnly));
check('no object spread (Chromium 56)', !/\{\s*\.\.\.[A-Za-z_$]/.test(codeOnly));
// An upgrade card says what changed: "1080p → 4K" joins its subtitle.
const wud = new Function('escapeHtml', grab('    const withUpgradeDetail', '    // Every episode number') + '; return withUpgradeDetail;')(s => String(s).replace(/</g, '&lt;'));
check('an upgrade with a detail adds it to the subtitle', wud({ IsUpgrade: true, UpgradeDetail: '1080p → 4K' }, '2020') === '2020 • 1080p → 4K');
check('with no subtitle the detail stands alone', wud({ IsUpgrade: true, UpgradeDetail: '1080p → 4K' }, '') === '1080p → 4K');
check('a new card never shows a detail', wud({ IsUpgrade: false, UpgradeDetail: '1080p → 4K' }, '2020') === '2020');
check('an upgrade without detail is unchanged', wud({ IsUpgrade: true }, '2020') === '2020');
const upEp = (id, d) => ({ Id: id, Type: 'Episode', SeriesId: 'S9', SeriesName: 'Show', Category: 'Séries', IndexNumber: 1, ParentIndexNumber: 1, IsUpgrade: true, UpgradeKind: 'quality', UpgradeDetail: d, DateCreated: new Date(now - 100).toISOString() });
const same = api.processGrouping([upEp('a1', '1080p → 4K'), upEp('a2', '1080p → 4K')]);
check('a group of identical upgrades keeps the detail', same.length === 1 && same[0].UpgradeDetail === '1080p → 4K');
const mixed = api.processGrouping([upEp('b1', '1080p → 4K'), upEp('b2', '720p → 1080p')]);
check('a group of different upgrades shows none', mixed.length === 1 && !mixed[0].UpgradeDetail);
// The large card keeps its title and subtitle on one line each, cut with an ellipsis.
const heroRule = (cls) => (src.match(new RegExp('\.' + cls + ' \{[^}]*\}')) || [''])[0];
check('hero title stays on one line with an ellipsis', /white-space: nowrap/.test(heroRule('hero-title')) && /text-overflow: ellipsis/.test(heroRule('hero-title')));
check('hero subtitle stays on one line with an ellipsis', /white-space: nowrap/.test(heroRule('hero-sub')) && /text-overflow: ellipsis/.test(heroRule('hero-sub')));
check('hero markup uses those classes', src.includes('class="hero-title"') && src.includes('class="hero-sub"'));
// The admin page carries the single "favorites in the bell" switch, in the three languages, saved and loaded.
const page = fs.readFileSync(new URL('../../ConfigurationPage.html', import.meta.url), 'utf8');
check('the one favorites switch is on the admin page', (page.match(/id="favoritesToggle"/g) || []).length === 1);
check('the switch is translated in fr, en and pt', ['Favoris dans la cloche', 'Favorites in the Bell', 'Favoritos no sino'].every(t => page.includes('favTitle: "' + t + '"')));
check('the switch is loaded and saved', page.includes('this.config.FavoritesInBell === true') && page.includes('this.config.FavoritesInBell = '));
// The panel takes the page's font, and the bell shows a focus outline on TV only.
const dropRule = (src.match(/#notification-dropdown \{[^}]*\}/) || [''])[0];
check('the panel follows the font of the page', /font-family: inherit;/.test(dropRule) && !src.includes("Noto Sans"));
check('the bell has a white 3px outline on focus in the TV layout', /\.layout-tv #netflix-bell:focus:not\(\.ns-themed-focus\) \{ outline: 3px solid #fff !important;/.test(src)); // !important: Jellyfin sets outline: none !important on .paper-icon-button-light
check('a theme that marks the focused button itself (raised z-index) keeps the outline off', src.includes("classList.toggle('ns-themed-focus', (parseInt(getComputedStyle(bellBtn).zIndex, 10) || 0) > 0)"));
check('that outline is for the TV layout only', !/(^|[^-])#netflix-bell:focus/m.test(src.replace(/\.layout-tv #netflix-bell:focus:not\(\.ns-themed-focus\)/g, '')));
// D40: by keyboard, the browser's own ring was a thin line, lost at the sides of a card.
check('a card reached by keyboard gets a full white frame outside TV too', /\n\s*#notification-dropdown \.hero-section:focus-visible::after, #notification-dropdown \.dropdown-item:focus-visible::after \{[^}]*border: 2px solid #fff;/.test(src));
check('tabs and the footer reached by keyboard get a white outline', /\n\s*#notification-dropdown \.filter-pill:focus-visible, #notification-dropdown \.footer-tools:focus-visible \{ outline: 2px solid #fff;/.test(src));
// D15 to D17: switches by keyboard, labels in the language, clear without the device clock.
check('Clear sends no date from the device clock', !/NotifySync\/Clear\/[^`]*\?date=/.test(src) && !/Clear[^\n]*toISOString/.test(src));
for (const id of ['favoritesToggle', 'enableDeletedToggle']) {
    const tag = (page.match(new RegExp('<div id="' + id + '"[^>]*>')) || [''])[0];
    check(id + ' is a keyboard switch', /role="switch"/.test(tag) && /tabindex="0"/.test(tag) && /aria-labelledby="/.test(tag) && /event\.key==='Enter'\|\|event\.key===' '/.test(tag));
}
check('switches show a focus outline', /\.ns-toggle:focus-visible \{ outline: 2px solid var\(--ns-focus\)/.test(page));
check('the page has no hard-coded English accessible name left', !/aria-label="(Move up|Move down|Delete)"/.test(page) && /aria-label="' \+ CT\.moveUp/.test(page));
check('the three languages carry the page labels', ['Monter', 'Move up', 'Subir'].every(t => page.includes('moveUp: "' + t + '"')) && ['Supprimer', 'Delete', 'Excluir'].every(t => page.includes('removeLabel: "' + t + '"')));
check('the bell label comes from the dictionary', src.includes("setAttribute('aria-label', T.bellLabel)") && ['Notifications', 'Notificações'].every(t => src.includes('bellLabel: "' + t + '"')));
// The hero's badges sit in their own row, not inline above the title (a gap showed under the pill).
check('hero badges are in a flex row of their own', /\.ns-hero-badges \{ display: flex;/.test(src) && src.includes('<div class="ns-hero-badges">'));
check('the hero markup no longer sets badges inline before the title', !/<div class="hero-content">\$\{showsBadge/.test(src));
// Admin page a11y: the quota slider shows its focus and is named, its value is an <output>.
check('quota slider thumb shows a focus ring (webkit and moz)', /\.ns-slider:focus-visible::-webkit-slider-thumb \{[^}]*outline: 2px solid var\(--ns-focus\)/.test(page) && /\.ns-slider:focus-visible::-moz-range-thumb \{[^}]*outline: 2px solid var\(--ns-focus\)/.test(page));
check('quota slider is named by the setting title', /<input type="range" id="maxItemsSlider"[^>]*aria-labelledby="i18n-quotaTitle"/.test(page) && page.includes('id="i18n-quotaTitle"'));
check('quota value is an <output> tied to the slider', /<output id="maxItemsValue"[^>]*for="maxItemsSlider"/.test(page));
// Admin page a11y: tabs say which one is selected and what they control.
const tabNames = ['settings', 'libraries', 'collections', 'categories', 'deletions'];
check('each tab has aria-selected and aria-controls to its panel', tabNames.every(n => new RegExp('<button type="button" class="ns-tab[^"]*" data-tab="' + n + '" role="tab" aria-selected="(true|false)" aria-controls="ns-panel-' + n + '"').test(page) && new RegExp('<div class="ns-panel[^"]*" data-panel="' + n + '" id="ns-panel-' + n + '" role="tabpanel"').test(page)));
check('only the first tab starts selected', (page.match(/class="ns-tab[^"]*"[^>]*aria-selected="true"/g) || []).length === 1 && /class="ns-tab active" data-tab="settings" role="tab" aria-selected="true"/.test(page));
check('switching tabs moves aria-selected with the active class', /classList\.toggle\('active', on\);\s*t\.setAttribute\('aria-selected', on\)/.test(page));
// Admin page a11y: the toast is announced.
check('the toast is a polite live region', /<div id="ns-toast" class="ns-toast" role="status" aria-live="polite"/.test(page));
const grab2 = (start, end) => { const a = page.indexOf(start); const b = page.indexOf(end, a); if (a < 0 || b < 0) throw new Error('missing ' + start); return page.slice(a, b); };
// Admin page a11y: the confirmation window is a dialog, focus goes in on Cancel, Escape closes, focus comes back.
check('the confirmation window is a modal dialog named by its title', /<div class="ns-modal" role="dialog" aria-modal="true" aria-labelledby="ns-modal-title"/.test(page));
const confirmFn = grab2('function showConfirm', 'const NotifySyncConf');
check('the dialog opens on Cancel', /page\.querySelector\('#ns-modal-cancel'\)\.focus\(\)/.test(confirmFn));
check('Escape closes the dialog', /backdrop\.onkeydown = [^;]*'Escape'/.test(confirmFn.replace(/\s+/g, ' ')));
check('focus returns to the element that opened it', /const opener = document\.activeElement/.test(confirmFn) && /opener\.focus\(\)/.test(confirmFn));
// Admin page a11y: the history columns sort by keyboard and say how they are sorted.
const renderFn = grab2('renderDeletedItems: function', 'pageItems.forEach((item, i)');
check('every sortable header is focusable and carries aria-sort', (renderFn.match(/<th [^\n]*data-col="/g) || []).length === 7 && (renderFn.match(/<th [^\n]*data-col="[^\n]*' \+ sortAttrs\(/g) || []).length === 7 && /aria-sort="' \+ \(c === col \? \(dir === 'asc' \? 'ascending' : 'descending'\) : 'none'\)/.test(renderFn) && /tabindex="0"/.test(renderFn));
const wireFn = grab2("// Wire sort handlers", '// Pagination handlers');
check('Enter and Space sort a header', /th\.onkeydown = [^;]*'Enter'[^;]*' '/.test(wireFn.replace(/\s+/g, ' ')) && /th\.click\(\)/.test(wireFn));
check('focus stays on the header after the table is redrawn', /th\[data-col="' \+ newCol/.test(wireFn) && /again\.focus\(\)/.test(wireFn));
check('sortable headers show a focus outline', /\.ns-table th:focus-visible \{ outline: 2px solid var\(--ns-focus\)/.test(page));
// Reduced motion and unshared names (audit 2026-11-22).
check('settings page: reduced motion switches the panel animation and the transitions off',
    /@media \(prefers-reduced-motion: reduce\)[^}]*\.ns-panel \{ animation: none; \}/.test(page));
check('settings page: its keyframes are not named like the fadein of jellyfin-web', /@keyframes ns-fadein/.test(page) && !/@keyframes fadein/.test(page));
check('the short-screen rules apply to the panel only, not to any page element with these classes',
    /#notification-dropdown \.hero-section \{ height: 110px !important/.test(src) && /#notification-dropdown \.list-container \{ flex: 1/.test(src) && !/^\s*\.hero-section \{ height: 110px/m.test(src));
check('bell: reduced motion also covers the badge, the pills and the bell', /\.ns-badge, \.filter-pill, #netflix-bell \{ transition: none; \}/.test(src));
// A language tag the browser rejects (an underscore as in "pt_BR", a bare "C", garbage from a headless
// browser) made new Intl.DateTimeFormat throw a RangeError while the script started: no bell at all.
const buildFormatters = new Function(grab('    const buildFormatters', '    let fmt = buildFormatters') + '; return buildFormatters;')();
for (const tag of ['en-US', 'fr-FR', 'pt_BR', 'C', 'en-US@posix', 'xx-invalid-tag-toolongsubtag']) {
    let ok = true; try { const f = buildFormatters(tag); ok = typeof f.time.format(new Date()) === 'string' && typeof f.dateYear.format(new Date()) === 'string'; } catch { ok = false; }
    check('formatters build for the language tag "' + tag + '"', ok);
}
check('an underscore tag keeps its language', new Intl.DateTimeFormat(buildFormatters('fr_FR').time.resolvedOptions().locale).resolvedOptions().locale.startsWith('fr'));
// The panel's background is a fixed dark glass: its text colour must not follow a light theme's dark text.
check('panel sets its own light text colour (readable in a light theme)', /#notification-dropdown \{[^}]*color: rgba\(255,255,255,0\.87\)/.test(src));
// Opening, closing and the tabs, cut out of client.js: nothing is marked read that was not on screen.
const readCode = [grab('    const markVisibleAsRead', '    const fetchData'), grab('    const toggleDropdown', '    // ---- Bell installation')].join('\n');
const mkPanel = ({ filter = 'All', data }) => {
    const S = { marked: [], views: [], data, filter, answer: null };
    const drop = { style: { display: '' } };
    const els = { 'notification-dropdown': drop, 'notify-backdrop': { style: {} }, 'netflix-bell': { setAttribute() {} } };
    const doc = { getElementById: id => els[id] || null, querySelector: () => null };
    Object.assign(S, new Function('S', 'document', `let activeFilter = S.filter, currentData = S.data, allCards = S.data, lastRenderedHtml = null, lastFetchTime = 0, retryDelay = 0, panelOpenedAt = 0, tvFocusRow = null, tvFocusCard = null, eventsRegistered = true;
        const forgetOtherAccount = () => {};
        const unreadSeen = new Set(), recalculateNewStatus = () => {}, markReadOnServer = ids => S.marked.push(...ids), updateList = () => S.views.push(activeFilter), positionDropdown = () => {}, restoreTvFocus = () => {};
        const fetchData = () => new Promise(done => { S.answer = done; }), closeDropdown = () => { document.getElementById('notification-dropdown').style.display = 'none'; };
        ${readCode};
        return { toggle: toggleDropdown, pick: typeof selectFilter === 'function' ? selectFilter : (f) => { activeFilter = f; updateList(); } };`)(S, doc));
    S.reply = async () => { S.answer(); await new Promise(r => setImmediate(r)); };
    return S;
};
const unread = (Id, Category) => ({ Id, Category, IsRead: false });
{
    const p = mkPanel({ filter: 'Series', data: [unread('s1', 'Series'), unread('m1', 'Movies')] });
    p.toggle(); await p.reply();
    check('opening after a tab was left selected shows every new title', p.views[0] === 'All' && p.marked.includes('m1'));
}
{
    const data = [unread('s1', 'Series')];
    const p = mkPanel({ data });
    p.toggle(); p.pick('Series'); data.push(unread('m1', 'Movies')); await p.reply();
    check('a title arriving outside the open tab stays unread', p.marked.includes('s1') && !p.marked.includes('m1'));
    p.pick('All');
    check('going back to "All" marks it read', p.marked.includes('m1'));
}
{
    const p = mkPanel({ data: [{ Id: 'e1', Category: 'Series', IsRead: false, IsFavorite: true }, unread('m1', 'Movies')] });
    p.toggle(); p.pick('__fav'); p.marked.length = 0; p.data.push(unread('m2', 'Movies')); await p.reply();
    check('in "Favorites" a new title that is no favorite stays unread', !p.marked.includes('m2'));
}
{
    const p = mkPanel({ data: [unread('m1', 'Movies')] });
    p.toggle(); p.toggle(); await p.reply();
    check('a bell closed before the server answered marks nothing read', p.marked.length === 0);
    p.toggle(); await p.reply();
    check('the next opening marks it read', p.marked.includes('m1'));
}
// Clearing a tab: the server keeps more titles than it sends, and none of them may step up.
const clearCode = grab('    const clearCategoryNotifications', '    // Takes one card out');
const clearTab = async (tab, { oldServer = false } = {}) => {
    const kept = Array.from({ length: 25 }, (_, i) => ({ Id: 'f' + i, Category: 'Movies', IsFavorite: i % 2 === 0 })).concat([{ Id: 's1', Category: 'Series', IsFavorite: false }]);
    const gone = new Set();
    const view = () => { const left = kept.filter(i => !gone.has(i.Id)); return left.filter(i => i.Category === 'Movies').slice(0, 10).concat(left.filter(i => i.Category !== 'Movies')); };
    const S = { cards: view(), bulk: ids => { ids.forEach(id => gone.add(id)); return true; } };
    S.fetch = async (url) => {
        const u = new URL(url, 'http://server');
        if (oldServer || !u.pathname.startsWith('/NotifySync/ClearCategory/')) return { ok: false, status: 404 };
        kept.filter(i => u.searchParams.get('favorites') === 'true' ? i.IsFavorite : i.Category === u.searchParams.get('category')).forEach(i => gone.add(i.Id));
        return { ok: true, status: 200 };
    };
    const run = new Function('S', `let allCards = S.cards, currentData = S.cards, activeFilter = 'All', lastFetchTime = 0;
        const removalStarts = () => {}, removalEnds = () => {}, getUserId = () => 'u1', serverUrl = p => p, getAuthHeaders = () => ({}), nsKey = k => k, stampData = () => {}, localStorage = { setItem() {}, removeItem() {} }, document = { getElementById: () => null }, recalculateNewStatus = () => {}, selectFilter = () => {};
        const bulkDismissOnServer = async ids => S.bulk(ids), fetch = S.fetch; ${clearCode}; return clearCategoryNotifications;`)(S);
    await run(tab);
    return view();
};
check('clearing a tab leaves none of its older titles to come back', !(await clearTab('Movies')).some(i => i.Category === 'Movies'));
check('clearing a tab leaves the other tabs alone', (await clearTab('Movies')).some(i => i.Id === 's1'));
check('clearing "Favorites" leaves no older favorite to come back', !(await clearTab('__fav')).some(i => i.IsFavorite));
check('against a server without that route, the titles on screen are still cleared', !(await clearTab('Movies', { oldServer: true })).some(i => i.Category === 'Movies' && Number(i.Id.slice(1)) < 10));
{
    // The panel goes back to "All" after the clear: what it then shows has been seen.
    const S = { marked: [], data: [unread('m1', 'Movies')] };
    const drop = { style: { display: 'flex' } };
    const p = new Function('S', 'drop', `let activeFilter = 'Movies', currentData = S.data, allCards = S.data, lastFetchTime = 0;
        const unreadSeen = new Set(), recalculateNewStatus = () => {}, markReadOnServer = ids => S.marked.push(...ids), updateList = () => {};
        const removalStarts = () => {}, removalEnds = () => {}, getUserId = () => 'u1', serverUrl = p => p, getAuthHeaders = () => ({}), nsKey = k => k, stampData = () => {}, localStorage = { setItem() {}, removeItem() {} }, document = { getElementById: () => drop };
        const bulkDismissOnServer = async () => true, fetch = async () => ({ ok: true });
        ${grab('    const markVisibleAsRead', '    const fetchData')}
        ${clearCode};
        return { clear: clearCategoryNotifications, add: i => currentData.push(i) };`)(S, drop);
    p.add(unread('s1', 'Series'));
    await p.clear('Movies');
    check('after a tab is cleared, the titles then shown in "All" are marked read', S.marked.includes('s1'));
}
// TV: after a redraw the focus stays on the same title, not on the same rank.
const keysOf = grab('    const isTvLayout', '    // syncOnly');
const mkTv = () => {
    const S = { els: [], active: null, handler: null };
    const drop = { style: { display: 'flex' }, contains: x => S.els.indexOf(x) !== -1, querySelectorAll: sel => sel.indexOf('.hero-section') === 0 ? S.els : [] };
    const doc = { documentElement: { classList: { contains: () => true } }, getElementById: id => id === 'notification-dropdown' ? drop : null, get activeElement() { return S.active; } };
    const restore = new Function('window', 'document', 'closeDropdown', keysOf + '; return restoreTvFocus;')({ addEventListener: (t, fn) => { S.handler = fn; } }, doc, () => {});
    const card = (id) => ({ id, classList: { contains: c => c === 'dropdown-item' }, contains(x) { return x === this; }, focus() { S.active = this; }, scrollIntoView() {}, querySelector: sel => sel === '[data-dismiss]' ? { dataset: { dismiss: id } } : null });
    S.draw = (...ids) => { S.els = ids.map(card); S.active = null; restore(drop); return S.active && S.active.id; };
    S.down = () => { S.handler({ keyCode: 40, preventDefault() {}, stopImmediatePropagation() {} }); return S.active.id; };
    return S;
};
{
    const tv = mkTv(); tv.draw('a', 'b', 'c'); tv.down();
    check('TV, a new card on top: the focus stays on the same title', tv.draw('n', 'a', 'b', 'c') === 'b');
}
{
    const tv = mkTv(); tv.draw('a', 'b', 'c'); tv.down();
    check('TV, the focused card gone: the focus takes its place', tv.draw('a', 'c') === 'c');
    check('TV, and then follows that title', tv.draw('n', 'a', 'c') === 'c');
}
{
    const tv = mkTv(); tv.draw('a', 'b');
    check('TV, before any move the focus stays on the first card', tv.draw('n', 'a', 'b') === 'n');
}
// Audit 2026-12-20. A retention typed outside 7-365 is bounded, and the field shows the value saved.
{
    const run = (typed) => {
        const field = { value: typed }, config = {};
        new Function('page', grab2("const retentionField", "const manualStr").replace(/this\.config/g, 'config').replace(/^/, 'const config = page.config;'))({ config, querySelector: () => field });
        return [config.DeletedRetentionDays, String(field.value)];
    };
    check('a retention over 365 is saved and shown as 365', run('900').join() === '365,365');
    check('a retention under 7 is saved and shown as 7', run('1').join() === '7,7');
    check('an empty retention is saved and shown as 30', run('').join() === '30,30');
}
check('the arrows of a mapping do not hover red like the bin', /\.ns-move-controls \.ns-icon-btn:hover:not\(:disabled\) \{[^}]*color: var\(--ns-text\)/.test(page));
// One focus on the settings page: white, as in ElegantFin and in the bell.
check('the settings page marks focus in white only', !/:focus(-visible)?[^{}]*\{[^}]*(outline|border-color):[^;}]*var\(--ns-accent\)/.test(page));
check('buttons, tabs and arrows of the settings page show a focus outline', /\.ns-root button:focus-visible[^{]*\{ outline: 2px solid var\(--ns-focus\);/.test(page));
check('a card reached by keyboard shows its cross, as on TV', /\n\s*#notification-dropdown \.dropdown-item:focus-visible \.dismiss-btn, #notification-dropdown \.hero-section:focus-visible \.dismiss-btn \{ opacity: 0\.8; \}/.test(src));
check('a tab of the bell answers the mouse', /\.filter-pill:hover:not\(\.active\) \{ background:/.test(src));
// Rules of the server side, read in the sources (these classes need a running server).
const cs = (f) => fs.readFileSync(new URL('../../' + f, import.meta.url), 'utf8');
const scan = cs('NotifyController.cs').split('ScanCollectionsNow()')[1].split('[HttpGet("Client.js")]')[0];
check('"Scan collections" with none checked does not use up the 30 seconds', scan.indexOf('NoCollections = true') > 0 && scan.indexOf('NoCollections = true') < scan.indexOf('_lastCollectionScanTime'));
const scanFn = cs('NotificationManager.cs').split('public void ScanCollections(')[1].split('foreach (var collectionIdStr')[0];
check('with the last collection unchecked, the stored member lists are dropped', /Count == 0\)\s*\{[^}]*ForgetUncheckedCollections\(/.test(scanFn));
check('the weekly task purges the deletion log', /PurgeDeletionLog\(/.test(cs('DatabaseMaintenanceTask.cs')));
// A configuration that could not be read is never written back; one save says so once.
{
    const run = async (loaded) => {
        const S = { sent: 0, toasts: [], jellyfin: 0 };
        const fields = { '#maxItemsSlider': { value: '10' }, '#deletedRetentionDays': { value: '30' }, '#manualLibraryIds': { value: '' } };
        const page = { querySelector: s => fields[s] || { classList: { contains: () => false } }, querySelectorAll: () => [] };
        const conf = new Function('Dashboard', 'showToast', 'CT', 'ApiClient', 'const o = {' + grab2('save: async function', 'window.NotifySyncConf = NotifySyncConf') + 'return o;')(
            { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() { S.jellyfin++; } },
            (m, type) => S.toasts.push(type), {}, { updatePluginConfiguration: async () => { S.sent++; return {}; } });
        Object.assign(conf, { config: {}, configLoaded: loaded, pageEl: () => page });
        S.result = await conf.save();
        return S;
    };
    const unread = await run(false), ok = await run(true);
    check('settings that could not be read are not overwritten by Save', unread.sent === 0 && unread.result === false && unread.toasts.join() === 'error');
    check('a save shows one confirmation, not two', ok.sent === 1 && ok.toasts.length + ok.jellyfin === 1);
    check('the page records that the configuration was read', /this\.configLoaded = false;[\s\S]*?getPluginConfiguration[\s\S]*?this\.configLoaded = true;/.test(page));
}
// TV: taking the last card out leaves the cursor on a card, never on a button that clears.
{
    const run = (footerWas, footerNow) => {
        const els = [], pill = mkCard('filter-pill');
        const k = mkKeys({ tv: true, els, pills: [pill, mkCard('filter-pill')] });
        const make = (cls, action) => { const c = mkCard(cls); c.dataset = { action }; c.focus = () => { k.active = c; }; return c; };
        const hero = make('hero-section'), card = make('dropdown-item'), last = make('dropdown-item'), footer = make('footer-tools', footerWas);
        els.push(hero, card, last, footer);
        k.active = hero;
        k.press(40); k.press(40);
        if (footerWas !== footerNow) {
            // "Clear <category>" was pressed: its footer is replaced by another one.
            k.press(40);
            els.splice(0, els.length, hero, card, last, make('footer-tools', footerNow));
        } else els.splice(2, 1);
        k.active = null;
        k.press(40);
        return { k, card, footer: els[els.length - 1] };
    };
    const a = run('clearall', 'clearall');
    check('TV, last card dismissed: the cursor stops on the card above, not on "Clear list"', a.k.active === a.card);
    const b = run('clearcat', 'clearall');
    check('TV, category cleared: the cursor does not move onto "Clear list"', b.k.active !== b.footer);
}
// A second press on the X of a card already on its way out must not reach the server.
{
    const handlerCode = grab("                document.addEventListener('ns-dismiss'", '                eventsRegistered = true;');
    const sent = [];
    const press = new Function('sent', `let handler, activeFilter = 'All';
        const group = { Id: 'aaaaaaaa', CardId: 'aaaaaaaa#new#e1', MemberIds: ['e1', 'e2'] };
        let currentData = [{ Id: 'e1' }, { Id: 'e2' }, { Id: 'e3' }], allCards = [group], groupedData = [];
        const document = { addEventListener: (t, fn) => { handler = fn; }, querySelector: () => null, getElementById: () => null };
        const CSS = { escape: s => s }, setTimeout = () => 0, localStorage = { setItem() {}, removeItem() {} }, nsKey = k => k, stampData = () => {};
        const removalStarts = () => {}, removalEnds = () => {}, isCollectionCard = () => false, twinIdsOf = () => [], removeCardInPlace = () => false, updateList = () => {}, restoreTvFocus = () => {};
        const recalculateNewStatus = () => { allCards = currentData.some(i => i.Id === 'e1') ? [group] : []; };
        const bulkDismissOnServer = async ids => { sent.push(ids.join()); return true; };
        const dismissOnServer = async id => { sent.push(id); return true; };
        ${handlerCode}; return id => handler({ detail: id });`)(sent);
    await press('aaaaaaaa#new#e1');
    await press('aaaaaaaa#new#e1');
    check('a second press on a dismissed group card sends nothing more', sent.join('|') === 'e1,e2');
}
// A redraw rewrites the filter pills: the cursor stays on the tab it was on.
{
    const code = grab('    const updateList = (drop, syncOnly)', '        // Wire filter pills now') + '};';
    const doc = { activeElement: null };
    const mkPill = (category) => ({ dataset: { category }, focus() { doc.activeElement = this; }, scrollIntoView() {} });
    let pills = [];
    const bar = {
        contains: x => pills.indexOf(x) !== -1,
        querySelectorAll: () => pills,
        set innerHTML(html) { pills = [...html.matchAll(/data-category="([^"]*)"/g)].map(m => mkPill(m[1])); },
    };
    const draw = new Function('document', 'bar', `let activeFilter = 'All';
        const groupedData = [{ Category: 'Movie' }, { Category: 'Series' }], allCards = [], T = {};
        const mergeCollectionTwins = c => c, capCardsPerCategory = c => c, orderedCategories = () => ['Movie', 'Series'], escapeHtml = s => s;
        const focusTv = el => el && el.focus();
        ${code}; return () => updateList({ querySelector: s => s === '.filter-bar' ? bar : {} });`)(doc, bar);
    draw();
    const movies = pills[1];
    movies.focus();
    draw();
    check('a redraw keeps the cursor on the same filter tab', doc.activeElement !== movies && doc.activeElement === pills[1] && pills[1].dataset.category === 'Movie');
}
// A list already on its way when something is removed: client.js's fetch, Clear and dismiss run together.
const tick = () => new Promise(r => setImmediate(r));
const mkBell = (start) => {
    const S = { gets: [], posts: [], timers: [], inPlace: [], drawn: [], drop: null, store: new Map(), handler: null };
    S.fetch = (url, opt) => { let done; const p = new Promise(r => { done = r; }); (opt.method === 'POST' ? S.posts : S.gets).push({ url, done }); return p; };
    const code = [
        grab('    const dismissOnServer', '    let userLang'),
        grab('    // Stamp of the stored list', '    // Takes one card out'),
        grab('    const fetchData', '    const loadFromCache'),
        grab("                document.addEventListener('ns-dismiss'", '                eventsRegistered = true;'),
    ].join('\n');
    S.api = new Function('S', 'start', `let isFetching = false, lastFetchTime = 0, firstLoadDone = false, currentData = start, groupedData = start, allCards = start, previousDataIds = new Set(), pollTimeout = null, retryDelay = 2000, lastPulseTime = 0, dataOwner = null, activeFilter = 'All', lastRenderedHtml = null;
        const unreadSeen = new Set(), console = { error() {} }, CSS = { escape: s => s };
        const localStorage = { getItem: k => S.store.has(k) ? S.store.get(k) : null, setItem: (k, v) => S.store.set(k, String(v)), removeItem: k => S.store.delete(k) };
        const document = { addEventListener: (t, fn) => { S.handler = fn; }, getElementById: () => S.drop, querySelector: () => null };
        const setTimeout = (fn, ms) => { S.timers.push({ fn, ms }); return S.timers.length; }, clearTimeout = () => {};
        const nsKey = k => 'ns-' + k, getUserId = () => 'u1', serverUrl = p => p, getAuthHeaders = () => ({}), fetch = S.fetch;
        const updateBadge = () => {}, updateList = (d, syncOnly) => { if (d && !syncOnly) S.drawn.push(lastRenderedHtml); }, markVisibleAsRead = () => {}, selectFilter = () => {}, restoreTvFocus = () => {};
        const isCollectionCard = () => false, twinIdsOf = () => [], removeCardInPlace = id => { S.inPlace.push(id); return false; };
        const recalculateNewStatus = () => { allCards = currentData.slice(); groupedData = allCards; };
        ${code};
        return { fetchData, clearAllNotifications, clearCategoryNotifications, dismiss: id => S.handler({ detail: id }), resetThrottle: () => { lastFetchTime = 0; }, drawnAs: h => { lastRenderedHtml = h; }, get data() { return currentData; } };`)(S, start);
    S.ids = () => S.api.data.map(i => i.Id).sort().join();
    S.list = async (i, items, status = 200) => { if (!S.gets[i]) return; S.gets[i].done({ status, ok: status === 200, statusText: '', json: async () => items.map(x => Object.assign({}, x)), headers: { get: () => '"e' + i + '"' } }); await tick(); };
    S.post = async (i, ok = true) => { S.posts[i].done({ ok, status: ok ? 200 : 500 }); await tick(); };
    S.run = async () => { S.timers.splice(0).forEach(t => t.fn()); await tick(); };
    return S;
};
const A = { Id: 'a', Category: 'Movies' }, B = { Id: 'b', Category: 'Movies' }, C = { Id: 'c', Category: 'Series' };
{
    const s = mkBell([A, B]);
    s.api.fetchData(); s.api.dismiss('a'); await s.post(0); await s.list(0, [A, B]);
    check('a list asked for before a dismiss does not bring the card back', s.ids() === 'b');
    await s.run();
    check('and the list is asked again', s.gets.length === 2);
}
{
    const s = mkBell([A, B]);
    s.api.fetchData(); s.api.dismiss('a'); await s.list(0, [A, B]);
    check('a list answered while a dismiss is on its way does not bring the card back', s.ids() === 'b');
    await s.post(0); await s.run();
    check('and the list is asked again once the dismiss is done', s.gets.length === 2);
    await s.list(1, [B, C]);
    check('that new list is taken', s.ids() === 'b,c');
}
{
    const s = mkBell([A, B]);
    s.api.fetchData(); s.api.clearAllNotifications(); await s.post(0); await s.list(0, [A, B]);
    await s.run();
    check('a list asked for before "Clear list" does not bring the cards back', s.ids() === '' && s.gets.length === 2);
}
{
    const s = mkBell([A, B, C]);
    s.api.fetchData(); s.api.clearCategoryNotifications('Movies'); await tick(); await s.post(0); await s.post(1); await s.list(0, [A, B, C]);
    await s.run();
    check('a list asked for before "Clear <tab>" does not bring the cards back', s.ids() === 'c' && s.gets.length === 2);
}
{
    const s = mkBell([A, B, C]);
    s.api.dismiss('a'); s.api.dismiss('b'); await s.post(1); await s.post(0, false);
    check('a refused dismiss puts back its own card, not one another dismiss took', s.ids() === 'a,c');
    s.api.resetThrottle(); s.api.fetchData(); await s.list(0, [A, C]);
    check('after a refused dismiss the next list is taken', s.gets.length === 1 && s.ids() === 'a,c');
}
{
    const s = mkBell([A, B]);
    s.api.dismiss('a'); await s.post(0, false); await s.run();
    check('a dismiss refused before the card has slid out leaves it on screen', s.inPlace.length === 0);
}
{
    // A swiped card carries inline styles that hide it: the same list must be drawn anew.
    const s = mkBell([A, B]);
    s.drop = { style: { display: 'flex' } }; s.api.drawnAs('same list');
    s.api.dismiss('a'); await s.post(0, false);
    check('a refused dismiss draws the list anew', s.drawn.length === 1 && s.drawn[0] === null);
}
{
    const s = mkBell([A, B]);
    s.api.clearCategoryNotifications('Movies'); await tick(); await s.post(0, false);
    s.api.fetchData(); await s.list(0, [C]);
    check('after a refused "Clear <tab>" the next list is taken', s.ids() === 'c');
}
// /Data answering with a server error while nothing is cached: asked again, further apart each time.
for (const status of [500, 503]) {
    const s = mkBell([]);
    s.api.fetchData(); await s.list(0, [], status);
    const first = s.timers.length ? s.timers[0].ms : 0;
    await s.run();
    check('a ' + status + ' on /Data is asked again', first > 0 && s.gets.length === 2);
    if (s.gets.length === 2) await s.list(1, [], status);
    check('and after a second ' + status + ' the wait is longer', s.timers.length === 1 && s.timers[0].ms > first);
}
// Keys pressed in the open panel outside TV mode: the video player listens on the document.
{
    const node = () => ({ style: {}, listeners: [], addEventListener(t, fn) { this.listeners.push([t, fn]); }, setAttribute() {} });
    const parts = { '.list-container': node(), '.filter-bar': node() };
    let drop = null, win = null;
    const els = { 'notify-backdrop': node(), 'netflix-bell': { setAttribute() {}, focus() {} } };
    const doc = { getElementById: id => id === 'notification-dropdown' ? drop : els[id] || null, createElement: () => Object.assign(node(), { querySelector: s => parts[s] || null }), body: { appendChild: el => { drop = el; } }, documentElement: { classList: { contains: () => false } }, activeElement: null };
    const open = new Function('window', 'document', `let activeFilter = 'All', lastRenderedHtml = null, lastFetchTime = 0, retryDelay = 0, eventsRegistered = true;
        const T = {}, forgetOtherAccount = () => {}, updateList = () => {}, markVisibleAsRead = () => {}, positionDropdown = () => {}, closeDropdown = () => {}, fetchData = () => Promise.resolve();
        ${grab('    const isTvLayout', '    // syncOnly')}
        ${grab('    const toggleDropdown', '    // ---- Bell installation')}
        return toggleDropdown;`)({ addEventListener: (t, fn) => { win = fn; } }, doc);
    open();
    const press = (cls, key, own) => {
        const target = { matches: s => s.split(', ').indexOf('.' + cls) !== -1, click() {} };
        let stopped = false, reached = false;
        const e = { key, keyCode: key === 'Enter' ? 13 : (key === ' ' ? 32 : 9), target, repeat: false, preventDefault() {}, stopPropagation() { stopped = true; }, stopImmediatePropagation() { stopped = true; } };
        win(e);
        if (!stopped) {
            reached = true; // the target's own handler, or the button's click
            drop.listeners.filter(l => l[0] === 'keydown').forEach(l => l[1](e));
        }
        return { target: reached, page: !stopped };
    };
    for (const [cls, name] of [['dropdown-item', 'a card'], ['filter-pill', 'a tab'], ['dismiss-btn', 'a cross']]) {
        const space = press(cls, ' '), enter = press(cls, 'Enter');
        check('PC, Space and Enter on ' + name + ' reach it and not the player behind', space.target && enter.target && !space.page && !enter.page);
    }
    check('PC, the other keys still reach the page', press('dropdown-item', 'Tab').page);
}
// A search for "metadata" or "dashboard" is not an admin page.
{
    const location = { hash: '', pathname: '/web/' };
    const isAdminRoute = new Function('location', grab('    const isAdminRoute', '    // The pages for someone not signed in') + 'return isAdminRoute;')(location);
    const at = (hash) => { location.hash = hash; return isAdminRoute(); };
    check('a search for "metadata" keeps the bell', !at('#/search?query=metadata') && !at('#/search?query=dashboard'));
    check('admin pages still have no bell', at('#/metadata') && at('#/dashboard/plugins') && at('#!/configurationpage?name=NotifySync'));
}
// Another account, or another language, on the same page.
{
    const attrs = {}, stored = { 'u1-language': 'pt-br' };
    let user = 'u1';
    const title = { textContent: 'What\'s New?' };
    const els = {
        'netflix-bell': { setAttribute: (k, v) => { attrs.bell = v; } },
        'notification-dropdown': { style: { display: '' }, setAttribute: (k, v) => { attrs.panel = v; }, querySelector: s => s === '.header-title' ? title : null },
    };
    const lang = new Function('navigator', 'localStorage', 'document', 'getUserId', 'updateBadge', 'updateList', grab('    let userLang = navigator.language', '    // Absolute timestamp') + 'return { detect: detectJellyfinLang, get lang() { return userLang; } };')(
        { language: 'en-US' }, { getItem: k => stored[k] || null }, { getElementById: id => els[id] || null }, () => user, () => {}, () => {});
    lang.detect();
    check('a change of language renames the bell, the panel and its title', attrs.bell === 'Notificações' && attrs.panel === 'Novidades' && title.textContent === 'Novidades');
    user = 'u2'; lang.detect();
    check('an account with no language of its own gets the browser\'s, not the previous one', lang.lang === 'en-US' && title.textContent === 'What\'s New?' && attrs.panel === 'What\'s New?');
}
// The admin page's script, cut out of ConfigurationPage.html and run against stand-in elements.
const adminCode = 'const o = {' + grab2('load: async function', '// Version badge —') + grab2('renderCollections: async function', 'renderMap: function')
    + grab2('addMapping: function', 'delMap: function') + grab2('loadDeletedItems: async function', 'refreshHistory: async function')
    + grab2('save: async function', 'window.NotifySyncConf = NotifySyncConf;').replace(/\};\s*$/, '') + '}; return o;';
const mkAdmin = ({ language = null, api = {} } = {}) => {
    const S = { toasts: [], els: {}, tabs: [{ dataset: { tab: 'libraries' } }], rows: [] };
    const el = () => ({ value: '', innerHTML: '', textContent: '', classList: { toggle() {}, add() {}, contains: () => false }, setAttribute() {}, appendChild() {}, querySelector: () => null, querySelectorAll: () => [] });
    S.page = { querySelector: s => S.els[s] || (S.els[s] = el()), querySelectorAll: s => s === '.ns-tab' ? S.tabs : [] };
    S.page.querySelector('#deletedItemsTable').querySelectorAll = s => {
        if (s !== 'tbody tr') return [];
        const count = (S.els['#deletedItemsTable'].innerHTML.match(/<tr><td>/g) || []).length;
        S.rows = Array.from({ length: count }, () => {
            const cells = {}; const cell = k => cells[k] || (cells[k] = el());
            return { cells, children: [cell('name'), { querySelector: () => cell('type') }], querySelector: sel => cell(sel.replace('.ns-', '')) };
        });
        return S.rows;
    };
    const stored = { 'u1-language': language };
    const out = new Function('S', 'ApiClient', 'localStorage', `const navigator = { language: 'en-US' }, console = { error() {}, warn() {} };
        const Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {} }, applyTranslations = () => {}, showToast = (m, type) => S.toasts.push([m, type]);
        ${grab2('const cfgStrings', 'function applyTranslations')}
        const make = () => { ${adminCode} };
        return { conf: make(), get CT() { return CT; } };`)(S, Object.assign({ getCurrentUserId: () => 'u1', getUrl: p => p }, api), { getItem: k => stored[k] || null });
    S.conf = Object.assign(out.conf, { delSort: { col: 'DeletedAt', dir: 'desc' }, delPage: 1, delPageSize: 20, allDeleted: [], allCollections: [], config: {}, pluginId: 'p', pageEl: () => S.page, renderVersionBadge() {}, renderLibs: async () => {}, renderMap() {}, updateCounters() {}, filterList() {}, switchTab() {} });
    Object.defineProperty(S, 'CT', { get: () => out.CT });
    return S;
};
const html = (S, sel) => S.page.querySelector(sel).innerHTML;
{
    const s = mkAdmin({ api: { getPluginConfiguration: async () => { throw new Error('down'); } } });
    await s.conf.load(s.page);
    check('settings that cannot be read say so', s.toasts.some(t => t[0] === s.CT.errorMsg && t[1] === 'error')
        && ['#libraryCheckboxes', '#collectionCheckboxes', '#mappingList', '#deletedItemsTable'].every(sel => html(s, sel).indexOf(s.CT.errorMsg) !== -1));
    check('and the tabs still answer', typeof s.tabs[0].onclick === 'function');
    check('and nothing can be saved over them', s.conf.configLoaded === false);
}
{
    const s = mkAdmin({ api: { getItems: async () => { throw new Error('down'); } } });
    await s.conf.renderCollections(s.page);
    check('collections that could not be listed show an error, not "none"', html(s, '#collectionCheckboxes').indexOf(s.CT.errorMsg) !== -1 && html(s, '#collectionCheckboxes').indexOf(s.CT.noCollections) === -1);
}
{
    let fail503;
    const s = mkAdmin({ api: { ajax: () => new Promise((ok, ko) => { fail503 = ko; }) } });
    const loading = s.conf.loadDeletedItems(s.page);
    s.conf.renderDeletedItems(s.page); // a letter typed in the filter
    check('filtering while the deletions load keeps "Loading"', html(s, '#deletedItemsTable').indexOf(s.CT.fetching) !== -1);
    fail503(new Error('down')); await loading;
    s.conf.renderDeletedItems(s.page);
    check('filtering after they failed to load keeps the error', html(s, '#deletedItemsTable').indexOf(s.CT.errorMsg) !== -1);
    const none = mkAdmin({ api: { ajax: async () => [] } });
    await none.conf.loadDeletedItems(none.page);
    check('a log that loaded empty says there is no deletion', html(none, '#deletedItemsTable').indexOf(none.CT.delEmpty) !== -1);
}
{
    const s = mkAdmin();
    s.conf.config = { CategoryMappings: [{ LibraryId: 'aaaa-1111', CategoryName: 'Old' }, { LibraryId: 'bbbb2222', CategoryName: 'Kept' }] };
    s.page.querySelector('#mappingLibrarySelect').value = 'AAAA1111';
    s.page.querySelector('#mappingCategoryInput').value = 'New';
    s.conf.addMapping();
    check('a second category for a library replaces its line, in place', s.conf.config.CategoryMappings.map(m => m.CategoryName).join() === 'New,Kept');
    s.page.querySelector('#mappingLibrarySelect').value = 'cccc3333';
    s.page.querySelector('#mappingCategoryInput').value = 'Third';
    s.conf.addMapping();
    check('another library gets a line of its own', s.conf.config.CategoryMappings.map(m => m.CategoryName).join() === 'New,Kept,Third');
}
{
    const when = '2026-03-05T15:30:00Z';
    const rows = [{ Name: 'x', Type: 'Movie', DeletedAt: when }, { Name: 'y', Type: 'Episode', DeletedAt: when }, { Name: 'z', Type: 'Audio', DeletedAt: when }];
    const api = { getPluginConfiguration: async () => ({}), getItems: async () => ({ Items: [] }), ajax: async () => rows };
    const opts = { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' };
    for (const [language, types] of [['pt-br', 'Filme,Episódio,Música'], ['fr', 'Film,Épisode,Musique'], ['en-us', 'Movie,Episode,Music']]) {
        const s = mkAdmin({ language, api });
        await s.conf.load(s.page);
        check(language + ': the type column is translated', s.rows.map(r => r.cells.type.textContent).join() === types);
        check(language + ': the deletion date follows Jellyfin\'s language', s.rows.length === 3 && s.rows[0].cells.date.textContent === new Date(when).toLocaleString(language, opts));
        s.page.querySelector('#delSearch').value = types.split(',')[0];
        s.conf.renderDeletedItems(s.page);
        check(language + ': the filter finds a type by the word shown', s.rows.length === 1);
    }
    const s = mkAdmin({ language: 'xx_@bad', api });
    await s.conf.load(s.page);
    check('a language tag the browser rejects still draws the deletions', s.rows.length === 3 && s.rows[0].cells.date.textContent !== '');
}
// Design: seen cards lose the "new" stripe, and the panel and settings stay readable.
check('an unseen library card keeps its red stripe', api.cardStyle({ Id: 'n', IsNew: true }) === 'style-new');
check('a seen library card has no stripe', api.cardStyle({ Id: 's', IsNew: false }) === '');
check('a seen upgrade and a seen collection card keep theirs', api.cardStyle({ Id: 'u', IsNew: false, IsUpgrade: true }) === 'style-upgrade' && api.cardStyle({ Id: 'col:a:b', IsNew: false }) === 'style-collection');
check('on touch screens the X is fully visible', /@media \(pointer: coarse\) \{ \.dismiss-btn \{ opacity:1; color:#bbb; \}/.test(src));
check('the card text stops before the X', /\.dropdown-info \{[^}]*padding-right: ?12px/.test(src));
check('on TV, card titles and subtitles reach 20px on screen', /\.layout-tv #notification-dropdown \.dropdown-title \{ font-size: 15px; \}/.test(src) && /\.layout-tv #notification-dropdown \.dropdown-subtitle, \.layout-tv #notification-dropdown \.hero-sub \{ font-size: 14px; \}/.test(src));
check('the settings page takes its text colours from the theme', /--ns-text: var\(--jf-palette-text-primary, #f0f0f0\);/.test(page) && /--ns-text-dim: var\(--jf-palette-text-secondary, #9aa0a6\);/.test(page) && /--ns-focus: var\(--jf-palette-text-primary, #fff\);/.test(page) && !/rgba\(255, ?255, ?255/.test(page));
// D71: a card leaves under the finger only when the gesture starts clearly sideways.
{
    const swipe = (moves) => {
        const sent = [], handlers = {};
        const card = { dataset: { itemId: 'a' }, style: {}, classList: { toggle() {}, remove() {} } };
        const target = { closest: sel => sel === '.dropdown-item' ? card : null };
        const init = new Function('document', 'CustomEvent', 'setTimeout', `${grab('    let _swipeHandlers', '    // Anchor the dropdown')}; return initSwipeToDismiss;`)(
            { dispatchEvent: e => sent.push(e.detail) }, class { constructor(t, o) { this.detail = o.detail; } }, fn => fn());
        init({ addEventListener: (t, fn) => { handlers[t] = fn; }, removeEventListener() {} });
        const touch = (x, y) => ({ target, touches: [{ clientX: x, clientY: y }], preventDefault() {} });
        handlers.touchstart(touch(300, 300));
        moves.forEach(([dx, dy]) => handlers.touchmove(touch(300 + dx, 300 + dy)));
        handlers.touchend({});
        return sent.length;
    };
    check('D71 a swipe to the left removes the card', swipe([[-20, 2], [-90, 5], [-150, 10]]) === 1);
    check('D71 a scroll that drifts left keeps it', swipe([[-2, -40], [-90, -300]]) === 0);
    check('D71 a diagonal start keeps it', swipe([[-20, -18], [-90, -30]]) === 0);
    check('D71 once sideways, the finger may drift', swipe([[-30, 4], [-100, 120]]) === 1);
}
// D75: a special is numbered apart from the season: the card counts instead of giving a range.
{
    const sub = new Function('T', `${grab('    const formatSeasons', '    // An upgrade says what changed')}; return groupSubtitle;`)({ season: 'Season', eps: 'episodes', eps1: 'episode', epPrefix: 'Ep.' });
    check('D75 a special does not join the episode numbers of the season', sub({ Type: 'Episode', GroupCount: 3, Seasons: [4, 4, 0], Episodes: [3, 4, 1] }) === 'Season 4 • 3 episodes');
    check('D75 a single season keeps its range', sub({ Type: 'Episode', GroupCount: 2, Seasons: [4, 4], Episodes: [3, 4] }) === 'Season 4 • Ep. 3-4');
}
// D76: "Clear Favorites" takes off the screen every episode of the favorite cards, as on the server.
{
    const data = [{ Id: 'a', IsFavorite: true }, { Id: 'b', IsFavorite: false }, { Id: 'c', IsFavorite: false }];
    const S = { data };
    const clear = new Function('S', `let currentData = S.data, lastFetchTime = 1; const allCards = [{ Id: 's', IsFavorite: true, MemberIds: ['a', 'b'] }, { Id: 'c', IsFavorite: false }];
        const getUserId = () => 'u', bulkDismissOnServer = async () => true, removalStarts = () => {}, removalEnds = () => {}, fetch = async () => {}, serverUrl = p => p, getAuthHeaders = () => ({}), localStorage = { setItem() {}, removeItem() {} }, nsKey = k => k, stampData = () => {}, recalculateNewStatus = () => { S.left = currentData.map(i => i.Id); }, selectFilter = () => {};
        ${grab('    const clearCategoryNotifications', '    // Takes one card out')}; return clearCategoryNotifications;`)(S);
    await clear('__fav');
    check('D76 clearing Favorites removes the whole favorite cards from the screen', S.left.join() === 'c');
}
// D78: on TV the white frame stays on the card while its ✕ has the focus.
{
    const names = new Set();
    const card = { classList: { add: c => names.add(c), remove: c => names.delete(c) } };
    const cross = { parentElement: card, classList: { contains: c => c === 'dismiss-btn' }, focus() {}, scrollIntoView() {} };
    const other = { classList: { contains: () => false }, focus() {}, scrollIntoView() {} };
    const focusTv = new Function(`${grab('    let framedCard', '    // Which footer button')}; return focusTv;`)();
    focusTv(cross);
    check('D78 the card of the focused ✕ is framed', names.has('ns-framed'));
    focusTv(other);
    check('D78 the frame goes when the focus moves on', !names.has('ns-framed'));
    check('D78 the frame is drawn like the card focus', /\.layout-tv #notification-dropdown \.ns-framed::after[^}]*border: 3px solid #fff/.test(src));
}
// D80: Jellyfin 12 reads the Authorization header alone.
check('D80 the legacy token header is gone', !src.includes('X-Emby-Token'));
// D46: the settings say when nothing is tracked and when a category is not saved.
{
    const save = async (config, fields = {}) => {
        const s = mkAdmin({ api: { updatePluginConfiguration: async () => ({}) } });
        s.conf.config = config; s.conf.configLoaded = true;
        Object.entries(fields).forEach(([sel, value]) => { s.page.querySelector(sel).value = value; });
        await s.conf.save();
        return { s, last: s.toasts[s.toasts.length - 1] };
    };
    const tracked = { EnabledLibraries: ['a'], CategoryMappings: [], ManualLibraryIds: [], EnabledCollections: [] };
    let r = await save({ CategoryMappings: [] });
    check('D46 saving with nothing tracked warns', r.last[1] === 'warn' && r.last[0] === r.s.CT.warnNothingTracked);
    r = await save({ ...tracked }, { '#mappingCategoryInput': 'Anime' });
    check('D46 saving with a category typed but not added warns', r.last[1] === 'warn' && r.last[0].includes('Anime'));
    r = await save({ ...tracked });
    check('D46 an ordinary save just says saved', r.last[1] === 'success');
    const s = mkAdmin();
    s.conf.config = { CategoryMappings: [] };
    s.page.querySelector('#mappingCategoryInput').value = 'Anime';
    s.conf.addMapping();
    check('D46 "Add" without a library says so', s.toasts.length === 1 && s.toasts[0][1] === 'warn');
}
// D47 and D48: texts that said something else than what happens.
{
    check('D48 the Favorites tab clears "this tab"', /activeFilter === '__fav' \? T\.clearFav/.test(src));
    check('D47 an upgrade of all three kinds reads as a plain upgrade', api.upgradeBadgeText({ Id: 'u', IsUpgrade: true, UpgradeKind: 'quality,codec,audio' }) === 'UPD');
    const s = mkAdmin({ api: { ajax: async () => [{ Name: 'x', Type: 'Movie', DeletedAt: '2026-03-05T15:30:00Z' }] } });
    await s.conf.loadDeletedItems(s.page);
    s.page.querySelector('#delSearch').value = 'zzz';
    s.conf.renderDeletedItems(s.page);
    check('D47 a search with no result does not say the log is empty', html(s, '#deletedItemsTable').indexOf(s.CT.delNoMatch) !== -1);
    check('D47 the orphan status no longer promises a 7 day wait', !/7 (jours|days|dias)",\s*$/m.test(page.split('delStatusOrphanTitle')[1].split('\n')[0]));
}
// D77: the "Status" column sorts, and a search goes back to the first page.
{
    const rows = [{ Name: 'a', Type: 'Movie', DeletedAt: '2026-03-05T15:30:00Z' }, { Name: 'b', Type: 'Movie', DeletedAt: '2026-03-05T15:30:00Z', MatchedNotificationId: 'n' }];
    const s = mkAdmin({ api: { getPluginConfiguration: async () => ({}), getItems: async () => ({ Items: [] }), ajax: async () => rows } });
    await s.conf.load(s.page);
    s.conf.delSort = { col: 'Status', dir: 'desc' };
    s.conf.renderDeletedItems(s.page);
    const first = s.rows[0].cells.name.textContent;
    s.conf.delSort.dir = 'asc';
    s.conf.renderDeletedItems(s.page);
    check('D77 sorting by status reorders the rows', first !== s.rows[0].cells.name.textContent);
    s.conf.delPage = 3;
    s.page.querySelector('#delSearch').oninput();
    check('D77 a search starts on page 1', s.conf.delPage === 1);
}
// D35, D36: the deletions table fits the settings column, a long category name keeps its bin.
check('D35 the table no longer forces 1000px', !/min-width: 1000px/.test(page));
check('D35 a path is cut on one line', /\.ns-table td\.ns-path \{[^}]*text-overflow: ellipsis/.test(page));
check('D36 a long category name wraps', /\.ns-mapping-info \{[^}]*min-width: 0[^}]*overflow-wrap: anywhere/.test(page));
api.setData([]);
console.log(fail ? fail + ' test(s) failed.' : 'All tests passed.');
process.exit(fail ? 1 : 0);
