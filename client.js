/* NOTIFYSYNC V6.1.3.0 (Jellyfin 12) */
(function () {
    let currentData = [];
    let groupedData = [];
    // Every card, before the quota: what clearing, dismissing and the Favorites filter work on.
    let allCards = [];
    let firstLoadDone = false;
    let isFetching = false;
    let retryDelay = 2000;
    let activeFilter = 'All';
    let observerInstance = null;
    let pollTimeout = null;
    let lastFetchTime = 0;
    let eventsRegistered = false;
    let lastPulseTime = 0;
    let previousDataIds = new Set();
    // The account the list in memory belongs to.
    let dataOwner = null;
    let lazyImageObserver = null;
    // The HTML we last drew into the list. updateList used to compare against
    // container.innerHTML read back from the DOM, which never matches what was written:
    // the browser normalises it on the way out — measured, "&bull;" comes back as "•", and
    // every card carries that separator. So the guard never held and the list was rebuilt
    // on every refresh, recreating every <img> with it, several times an hour.
    let lastRenderedHtml = null;

    // Where the server's API lives. In a browser the page comes from the server itself, so this
    // is the address the bell always called; in a TV app the page ships inside the app, and a
    // bare path would never reach Jellyfin.
    const serverUrl = (path) => {
        const client = window.ApiClient;
        const base = client && client.serverAddress ? (client.serverAddress() || '') : '';
        return base.replace(/\/+$/, '') + path;
    };

    const markReadOnServer = async (itemIds) => {
        const userId = getUserId();
        if (!userId || !itemIds || itemIds.length === 0) return;
        try {
            const res = await fetch(serverUrl(`/NotifySync/MarkRead?userId=${userId}`), {
                method: 'POST', headers: getAuthHeaders(), body: JSON.stringify(itemIds)
            });
            // On failure (e.g. 429 when a late fill re-marks within the server's 500ms
            // throttle) the server still has these items unread while local state says
            // read. Drop the ETag so the next poll refetches and reconciles instead of
            // 304-ing on the stale assumption.
            if (!res.ok) localStorage.removeItem(nsKey('etag'));
        } catch (e) { localStorage.removeItem(nsKey('etag')); }
    };

    const dismissOnServer = async (itemId) => {
        const userId = getUserId();
        if (!userId || !itemId) return false;
        try {
            const res = await fetch(serverUrl(`/NotifySync/Dismiss/${userId}/${itemId}`), {
                method: 'POST', headers: getAuthHeaders()
            });
            return res.ok;
        } catch (e) { return false; }
    };

    const bulkDismissOnServer = async (itemIds) => {
        const userId = getUserId();
        if (!userId || !itemIds || itemIds.length === 0) return false;
        try {
            const res = await fetch(serverUrl(`/NotifySync/BulkDismiss/${userId}`), {
                method: 'POST', headers: getAuthHeaders(), body: JSON.stringify(itemIds)
            });
            return res.ok;
        } catch (e) { return false; }
    };

    let userLang = navigator.language || 'en';
    const strings = {
        fr: { header: "Quoi de neuf ?", empty: "Vous êtes à jour !", loading: "Chargement…", clearAll: "Vider la liste", bellLabel: "Notifications", clearCat: "Vider", clearFav: "Vider cet onglet", dismiss: "Retirer", badgeNew: "NOUVEAU", badgeAdded: "AJOUTÉ", badgeAddedTo: "AJOUTÉ À", badgeUpgrade: "MAJ", eps: "épisodes", eps1: "épisode", epPrefix: "Ép.", tracks: "pistes", tracks1: "piste", filterAll: "Tout", filterMovie: "Films", filterSeries: "Séries", filterMusic: "Musique", filterOther: "Autre", filterFav: "Favoris", kindQuality: "Qualité", kindCodec: "Codec", kindAudio: "Audio", season: "Saison", secToday: "Aujourd'hui", secWeek: "Cette semaine", secOlder: "Plus ancien" },
        en: { header: "What's New?", empty: "You're all caught up!", loading: "Loading…", clearAll: "Clear list", bellLabel: "Notifications", clearCat: "Clear", clearFav: "Clear this tab", dismiss: "Dismiss", badgeNew: "NEW", badgeAdded: "ADDED", badgeAddedTo: "ADDED TO", badgeUpgrade: "UPD", eps: "episodes", eps1: "episode", epPrefix: "Ep.", tracks: "tracks", tracks1: "track", filterAll: "All", filterMovie: "Movies", filterSeries: "Series", filterMusic: "Music", filterOther: "Other", filterFav: "Favorites", kindQuality: "Quality", kindCodec: "Codec", kindAudio: "Audio", season: "Season", secToday: "Today", secWeek: "This week", secOlder: "Earlier" },
        pt: { header: "Novidades", empty: "Você está em dia!", loading: "Carregando…", clearAll: "Limpar lista", bellLabel: "Notificações", clearCat: "Limpar", clearFav: "Limpar esta aba", dismiss: "Dispensar", badgeNew: "NOVO", badgeAdded: "ADICIONADO", badgeAddedTo: "ADICIONADO A", badgeUpgrade: "ATUAL.", eps: "episódios", eps1: "episódio", epPrefix: "Ep.", tracks: "faixas", tracks1: "faixa", filterAll: "Tudo", filterMovie: "Filmes", filterSeries: "Séries", filterMusic: "Música", filterOther: "Outros", filterFav: "Favoritos", kindQuality: "Qualidade", kindCodec: "Codec", kindAudio: "Áudio", season: "Temporada", secToday: "Hoje", secWeek: "Esta semana", secOlder: "Mais antigos" }
    };
    // A locale ("pt-BR", "fr-FR", "en-US"…) to a table above; English otherwise.
    const langKey = (lang) => {
        const l = (lang || '').toLowerCase();
        if (l.startsWith('pt')) return 'pt';
        if (l.startsWith('fr')) return 'fr';
        return 'en';
    };
    let T = strings[langKey(userLang)];

    // Locale-aware date/time formatters, rebuilt when the Jellyfin language changes.
    // Intl picks the right convention per locale (FR → "14:30" 24h, EN → "2:30 PM").
    // A tag Intl rejects ("pt_BR" with its underscore, "C", garbage from a headless browser) throws
    // a RangeError, which here stopped the whole bell from starting: take the tag with hyphens, else English.
    const buildFormatters = (tag) => {
        const lang = [tag, String(tag || '').replace(/_/g, '-'), 'en'].find((l) => { try { return !!new Intl.DateTimeFormat(l); } catch (e) { return false; } });
        return {
            time: new Intl.DateTimeFormat(lang, { hour: '2-digit', minute: '2-digit' }),
            day: new Intl.DateTimeFormat(lang, { weekday: 'short' }),
            date: new Intl.DateTimeFormat(lang, { day: 'numeric', month: 'short' }),
            dateYear: new Intl.DateTimeFormat(lang, { day: 'numeric', month: 'short', year: 'numeric' })
        };
    };
    let fmt = buildFormatters(userLang);

    const detectJellyfinLang = () => {
        try {
            const userId = getUserId();
            if (!userId) return;
            // An account with no language of its own takes the browser's, not the previous account's.
            const jfLang = localStorage.getItem(userId + '-language') || navigator.language || 'en';
            if (jfLang !== userLang) {
                T = strings[langKey(jfLang)];
                userLang = jfLang;
                fmt = buildFormatters(userLang);
                updateBadge();
                // The names set when the bell and the panel were built.
                const bell = document.getElementById('netflix-bell');
                if (bell) bell.setAttribute('aria-label', T.bellLabel);
                const drop = document.getElementById('notification-dropdown');
                if (!drop) return;
                drop.setAttribute('aria-label', T.header);
                const title = drop.querySelector('.header-title');
                if (title) title.textContent = T.header;
                if (drop.style.display === 'flex') updateList(drop);
            }
        } catch (e) { /* silently use browser fallback */ }
    };

    // Absolute timestamp that complements the recency sections instead of repeating
    // them: clock time for today (the section already says "Today"), weekday for
    // this week, date for older. Boundaries mirror sectionLabel exactly.
    const timeAgo = (date) => {
        const d = new Date(date);
        if (isNaN(d.getTime())) return '';
        const now = new Date();
        const midnight = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
        const t = d.getTime();
        if (t >= midnight) return fmt.time.format(d);
        if (t >= midnight - 6 * 86400000) return fmt.day.format(d);
        return (d.getFullYear() === now.getFullYear() ? fmt.date : fmt.dateYear).format(d);
    };

    // Recency bucket for the dropdown's section separators (streaming-style).
    // Items are already sorted newest-first, so sections render in order.
    // Boundaries are CALENDAR-based, not a rolling window: "Today" means since
    // local midnight (an item from yesterday evening reads as "This week", not
    // "Today", even if it's less than 24h old).
    const sectionLabel = (date) => {
        const t = new Date(date).getTime();
        const now = new Date();
        const midnight = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
        if (t >= midnight) return T.secToday;
        if (t >= midnight - 6 * 86400000) return T.secWeek; // within the last 7 calendar days
        return T.secOlder;
    };

    const escapeHtml = (unsafe) => {
        if (!unsafe) return "";
        return unsafe
            .replace(/&/g, "&amp;")
            .replace(/</g, "&lt;")
            .replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;")
            .replace(/'/g, "&#039;");
    };

    const getAuthHeaders = () => {
        if (!window.ApiClient) return {};
        const token = window.ApiClient.accessToken();
        return {
            'Content-Type': 'application/json',
            // The token alone: Jellyfin then takes the client, device and version from
            // the device the token belongs to. Naming our own ("Web", our version) made
            // it overwrite the user's browser in Dashboard > Devices, and rewrite that
            // device in its database each time the browser and the bell took turns.
            'Authorization': 'MediaBrowser Token="' + token + '"'
        };
    };

    const injectStyles = () => {
        if (document.getElementById('notifysync-css')) return;
        const css = `
            :root { --ns-red: #e50914; --ns-upgrade: #1976D2; --ns-collection: #7e57c2; --ns-glass: rgba(20, 20, 20, 0.98); --ns-blur: 16px; --ns-border: rgba(255,255,255,0.15); }
            #netflix-bell { background:0 0;border:none;cursor:pointer;color:inherit;position:relative; transition: transform 0.2s; width:35px;height:35px;overflow:visible;display:inline-flex!important;align-items:center;justify-content:center; }
            #netflix-bell:active { transform: scale(0.9); }
            .ns-badge {
                position: absolute!important; top: 4px; right: 4px; margin: 0!important;
                background: var(--ns-red); color: white;
                font-size: 10px; font-weight: bold;
                padding: 1px 5px; border-radius: 10px;
                box-shadow: 0 2px 5px rgba(0,0,0,0.5);
                opacity: 0; transition: opacity 0.3s, transform 0.3s;
                transform: scale(0.5); pointer-events: none;
            }
            .ns-badge.visible { opacity: 1; transform: scale(1); }
            #notify-backdrop { position: fixed; top: 0; right: 0; bottom: 0; left: 0; z-index: 999998; display: none; }
            #notification-dropdown {
                position: fixed; top: 70px; right: 20px; width: 380px; max-width: 90vw;
                background: var(--ns-glass); backdrop-filter: blur(var(--ns-blur)); -webkit-backdrop-filter: blur(var(--ns-blur));
                border: 1px solid var(--ns-border); border-radius: 12px;
                box-shadow: 0 20px 60px rgba(0,0,0,0.6);
                z-index: 999999; display: none;
                font-family: inherit; color: rgba(255,255,255,0.87);
                animation: slideDown 0.25s cubic-bezier(0.2, 0.8, 0.2, 1);
                overflow: hidden;
                flex-direction: column;
                max-height: 80vh; 
            }
            @media (max-width: 600px) { #notification-dropdown { top: 60px; right: 10px; left: 10px; width: auto; max-width: none; } }
            @media (max-height: 500px) {
                #notification-dropdown { top: 10px; bottom: 10px; right: 20px; left: auto; width: 400px; max-height: none; }
                #notification-dropdown .hero-section { height: 110px !important; flex-shrink: 0; }
                #notification-dropdown .list-container { flex: 1; overflow-y: auto; max-height: none !important; }
            }
            @media (max-height: 500px) and (max-width: 600px) { #notification-dropdown { left: 10px; right: 10px; width: auto; } }
            @keyframes slideDown { from { opacity:0; transform:translateY(-10px); } to { opacity:1; transform:translateY(0); } }
            @keyframes bellPulse { 0%, 100% { transform: scale(1); } 15% { transform: scale(1.3) rotate(-10deg); } 30% { transform: scale(1.3) rotate(10deg); } 45% { transform: scale(1.2) rotate(-5deg); } 60% { transform: scale(1.1); } }
            .ns-pulse { animation: bellPulse 0.8s ease-in-out; }
            @keyframes badgeBounce { 0% { transform: scale(1.5); } 100% { transform: scale(1); } }
            .ns-pulse .ns-badge { animation: badgeBounce 0.5s ease-out; }
            .dismiss-btn { position:absolute; top:6px; right:6px; background:rgba(255,255,255,0.1); border:none; color:#888; cursor:pointer; width:24px; height:24px; border-radius:50%; display:flex; align-items:center; justify-content:center; font-size:16px; line-height:1; opacity:0; transition:opacity 0.2s, background 0.2s; z-index:2; padding:0; font-family:'Material Icons'; }
            .dropdown-item:hover .dismiss-btn { opacity:1; }
            .dismiss-btn:hover { background:rgba(255,255,255,0.2); color:#fff; }
            @media (pointer: coarse) { .dismiss-btn { opacity:1; color:#bbb; } .dismiss-btn::after { content:''; position:absolute; top:-10px; right:-10px; bottom:-10px; left:-10px; border-radius:50%; } }
            .dismiss-btn:focus-visible { opacity:1; outline:2px solid #fff; outline-offset:2px; }
            @keyframes dismissSlide { to { opacity:0; transform:translateX(50px); height:0; padding:0; margin:0; overflow:hidden; } }
            .dismissing { animation: dismissSlide 0.3s ease-out forwards; }
            .dropdown-item .swipe-delete { position:absolute; right:0; top:0; bottom:0; width:80px; background:var(--ns-red); color:#fff; display:flex; align-items:center; justify-content:center; font-size:12px; font-weight:700; opacity:0; pointer-events:none; border-radius:0 0 0 0; }
            .dropdown-item.swiping .swipe-delete { opacity:1; pointer-events:auto; }
            .dropdown-header { display:flex; justify-content:space-between; padding:16px 20px; border-bottom: 1px solid var(--ns-border); background: rgba(0,0,0,0.3); align-items:center; flex-shrink: 0; }
            .header-title { font-weight: 700; font-size: 15px; letter-spacing: 0.5px; }
            .filter-bar { padding: 10px 20px; display: flex; border-bottom: 1px solid var(--ns-border); overflow-x: auto; scrollbar-width: none; flex-shrink: 0; }
            .filter-bar > * + * { margin-left: 8px; }
            .filter-pill { font-size: 11px; padding: 4px 12px; border-radius: 20px; background: rgba(255,255,255,0.05); cursor: pointer; transition: all 0.2s; border: 1px solid transparent; white-space: nowrap; position: relative; user-select: none; -webkit-user-select: none; }
            #notification-dropdown .filter-pill:hover:not(.active) { background: rgba(255,255,255,0.12); }
            .filter-pill.active { background: #fff; color: #000; font-weight: 700; box-shadow: 0 0 10px rgba(255,255,255,0.2); }
            .list-container { max-height: 500px; overflow-y: auto; -webkit-overflow-scrolling: touch; content-visibility: auto; contain-intrinsic-size: 500px; flex: 1; }
            .dropdown-item { display:flex; padding:12px 20px; border-bottom:1px solid var(--ns-border); cursor:pointer; transition: background .2s; position: relative; overflow: hidden; }
            .dropdown-item:hover { background: rgba(255,255,255,0.08); }
            .ns-badge-row { display: flex; flex-wrap: wrap; margin-bottom: -2px; margin-right: -4px; min-width: 0; }
            .ns-badge-row .item-badge { margin: 0 4px 4px 0; }
            .dropdown-item .item-badge.collection { display: block; background: var(--ns-collection); box-shadow: 0 1px 3px rgba(126,87,194,0.5); }
            .item-badge { display: none; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 9px; font-weight: bold; padding: 2px 5px; border-radius: 3px; color: #fff; line-height: 1; letter-spacing: 0.5px; width: fit-content; margin-bottom: 2px; box-shadow: 0 2px 5px rgba(0,0,0,0.5); text-transform: uppercase; }
            .style-new .item-badge { display: block; background: var(--ns-red); box-shadow: 0 1px 3px rgba(229,9,20,0.5); }
            .style-new { box-shadow: inset 3px 0 0 var(--ns-red); }
            .style-upgrade .item-badge { display: block; background: var(--ns-upgrade); box-shadow: 0 1px 3px rgba(25,118,210,0.5); }
            .style-upgrade { box-shadow: inset 3px 0 0 var(--ns-upgrade); }
            .style-collection .item-badge { display: block; background: var(--ns-collection); box-shadow: 0 1px 3px rgba(126,87,194,0.5); }
            .style-collection { box-shadow: inset 3px 0 0 var(--ns-collection); }
            .thumb-wrapper { width:90px; height:50px; margin-right:15px; flex-shrink:0; background:#222; border-radius:6px; overflow:hidden; display:flex; justify-content:center; align-items:center; box-shadow: 0 2px 5px rgba(0,0,0,0.3); position:relative; }
            .dropdown-thumb { width:100%; height:100%; object-fit:cover; opacity:0; transition:opacity 0.3s; position:absolute; top:0; right:0; bottom:0; left:0; z-index:1; }
            .dropdown-thumb.music { object-fit:contain; }
            .dropdown-thumb.loaded { opacity:1; }
            .dropdown-info { flex:1; display:flex; flex-direction:column; justify-content:center; min-width: 0; padding-right: 12px; }
            .dropdown-title { font-weight:600; font-size:13px; margin-bottom:2px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; line-height: 1.2; }
            .dropdown-subtitle { font-size:11px; color:#aaa; white-space: nowrap; overflow: hidden; line-height: 1.2; display: flex; }
            .dropdown-subtitle .sub-text { overflow: hidden; text-overflow: ellipsis; flex: 1; min-width: 0; margin-left: 4px; }
            .dropdown-subtitle .sub-time { flex-shrink: 0; }
            .hero-section { height: 160px; position: relative; cursor: pointer; display: flex; align-items: flex-end; margin-bottom: -1px; flex-shrink: 0; }
            .hero-section .dismiss-btn { top:10px; right:10px; background:rgba(0,0,0,0.5); color:#fff; z-index:3; }
            .hero-section:hover .dismiss-btn { opacity:1; }
            .hero-section .dismiss-btn:hover { background:rgba(229,9,20,0.8); }
            .hero-bg { position: absolute; top: 0; right: 0; bottom: 0; left: 0; background-color: #1a1a2e; }
            .hero-overlay { position: absolute; top: 0; right: 0; bottom: 0; left: 0; background: linear-gradient(to top, var(--ns-glass) 5%, transparent 100%); }
            .hero-content { position: relative; z-index: 2; padding: 20px; width: 100%; }
            .hero-badge { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; vertical-align: top; background: var(--ns-red); color: #fff; font-size: 10px; font-weight: bold; padding: 2px 6px; border-radius: 3px; display: inline-block; margin-bottom: 5px; box-shadow: 0 2px 5px rgba(0,0,0,0.5); text-transform: uppercase; }
            /* One line each, cut with an ellipsis: a long episode title used to grow upward out of the 160px banner and push the badge off its top edge. */
            .hero-content { box-sizing: border-box; min-width: 0; }
            .hero-title { font-size: 18px; font-weight: 700; text-shadow: 0 2px 4px #000; line-height: 1.2; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .hero-sub { font-size: 12px; opacity: 0.8; margin-top: 4px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .ns-hero-badges { display: flex; flex-wrap: wrap; align-items: flex-start; margin-bottom: 1px; margin-right: -4px; }
            .ns-hero-badges .hero-badge, .ns-hero-badges .hero-badge-upgrade { margin: 0 4px 4px 0; line-height: 1.3; }
            .hero-badge.collection { background: var(--ns-collection); }
            .hero-badge-upgrade { background: var(--ns-upgrade); color: #fff; font-size: 10px; font-weight: bold; padding: 2px 6px; border-radius: 3px; display: inline-block; margin-bottom: 5px; box-shadow: 0 2px 5px rgba(0,0,0,0.5); text-transform: uppercase; }
            .footer-tools { padding: 10px; text-align: center; border-top: 1px solid var(--ns-border); font-size: 11px; color: #888; cursor: pointer; transition: color 0.2s; flex-shrink: 0; }
            .footer-tools:hover { color: #fff; text-decoration: underline; }
            .ns-section { font-size: 11px; color: #999; letter-spacing: 1.1px; text-transform: uppercase; padding: 12px 20px 4px; display: flex; align-items: center; user-select: none; }
            .ns-section::after { content: ''; margin-left: 8px; flex: 1; height: 1px; background: var(--ns-border); }
            .ns-fav { color: #f0a92d; font-size: 11px; vertical-align: 1px; }
            /* Keyboard: the browser's own ring is a thin line, cut at the sides of a card. The TV rules below weigh more and keep their 3 px. */
            #notification-dropdown .hero-section:focus-visible, #notification-dropdown .dropdown-item:focus-visible { outline: none; }
            #notification-dropdown .hero-section:focus-visible::after, #notification-dropdown .dropdown-item:focus-visible::after { content: ''; position: absolute; top: 0; right: 0; bottom: 0; left: 0; border: 2px solid #fff; pointer-events: none; z-index: 4; }
            #notification-dropdown .dropdown-item:focus-visible .dismiss-btn, #notification-dropdown .hero-section:focus-visible .dismiss-btn { opacity: 0.8; }
            #notification-dropdown .filter-pill:focus-visible, #notification-dropdown .footer-tools:focus-visible { outline: 2px solid #fff; outline-offset: -2px; }
            #notification-dropdown .filter-pill.active:focus-visible { outline-offset: 2px; }
            /* Read from a sofa: the panel is scaled 1.5 times, so these are 22 and 21px on screen. */
            .layout-tv #notification-dropdown .dropdown-title { font-size: 15px; }
            .layout-tv #notification-dropdown .dropdown-subtitle, .layout-tv #notification-dropdown .hero-sub { font-size: 14px; }
            .layout-tv #netflix-bell { width: auto; height: auto; }
            .layout-tv #netflix-bell .ns-badge { top: calc(50% - 1.2em); right: calc(50% - 1.2em); font-size: 0.6em; line-height: 1.3; min-width: 1.3em; padding: 0 0.4em; box-sizing: border-box; text-align: center; border-radius: 1em; }
            .layout-tv #notification-dropdown { transform: scale(1.5); transform-origin: top right; max-height: calc(80vh / 1.5); animation-name: nsSlideDownTv; }
            @keyframes nsSlideDownTv { from { opacity:0; transform:translateY(-10px) scale(1.5); } to { opacity:1; transform:scale(1.5); } }
            /* The bell itself, reached by the remote: the same white 3 px outline as the cards. The page sets outline: none !important on header buttons, so this one needs !important too. */
            .layout-tv #netflix-bell:focus:not(.ns-themed-focus) { outline: 3px solid #fff !important; outline-offset: 2px; }
            .layout-tv #notification-dropdown .filter-pill:focus, .layout-tv #notification-dropdown .footer-tools:focus { outline: 3px solid #fff; outline-offset: -3px; }
            .layout-tv #notification-dropdown .filter-pill.active:focus { outline-offset: 2px; }
            .layout-tv #notification-dropdown .hero-section:focus, .layout-tv #notification-dropdown .dropdown-item:focus { outline: none; }
            .layout-tv #notification-dropdown .hero-section:focus::after, .layout-tv #notification-dropdown .dropdown-item:focus::after, .layout-tv #notification-dropdown .ns-framed::after { content: ''; position: absolute; top: 0; right: 0; bottom: 0; left: 0; border: 3px solid #fff; pointer-events: none; z-index: 4; }
            .layout-tv #notification-dropdown .dropdown-item:focus, .layout-tv #notification-dropdown .footer-tools:focus { background: rgba(255,255,255,0.12); color: #fff; }
            .layout-tv #notification-dropdown .dropdown-item:focus .dismiss-btn, .layout-tv #notification-dropdown .hero-section:focus .dismiss-btn { opacity: 0.8; }
            .layout-tv #notification-dropdown .dismiss-btn:focus { opacity: 1; background: #fff; color: #000; outline: none; }
            @media (prefers-reduced-motion: reduce) {
                #notification-dropdown, .layout-tv #notification-dropdown, .ns-pulse, .ns-pulse .ns-badge { animation: none; }
                .dismissing { animation-duration: 0.01ms; }
                .dropdown-item { transition: none; }
                .ns-badge, .filter-pill, #netflix-bell { transition: none; }
            }
        `;
        const style = document.createElement('style'); style.id = 'notifysync-css'; style.textContent = css; document.head.appendChild(style);
    };

    const getUserId = () => {
        if (!window.ApiClient) return null;
        const userId = window.ApiClient.getCurrentUserId();
        return (userId && userId !== 'null' && userId !== 'undefined') ? userId : null;
    };

    const nsKey = (key) => { const uid = getUserId(); return uid ? `ns-${uid}-${key}` : `ns-${key}`; };

    // Formats a sorted set of season numbers into a compact label.
    //   [4]             → "Saison 4"    (single season: full word, locale-aware)
    //   [1,2,3,4,5]     → "S1-S5"       (consecutive range, no comma)
    //   [1,2,4]         → "S1-S2, S4"   (mixed: range + singleton, comma-separated)
    //   [1,3,5,6,7]     → "S1, S3, S5-S7"
    // Specials (season 0) and non-integers are filtered out — they shouldn't
    // appear in a season summary label.
    const formatSeasons = (seasons) => {
        if (!seasons || seasons.length === 0) return null;
        const sorted = [...new Set(seasons.filter(s => Number.isInteger(s) && s > 0))].sort((a, b) => a - b);
        if (sorted.length === 0) return null;
        if (sorted.length === 1) return `${T.season} ${sorted[0]}`;
        const runs = [[sorted[0]]];
        for (let i = 1; i < sorted.length; i++) {
            const last = runs[runs.length - 1];
            if (sorted[i] === last[last.length - 1] + 1) { last.push(sorted[i]); }
            else { runs.push([sorted[i]]); }
        }
        return runs.map(r => r.length === 1 ? `S${r[0]}` : `S${r[0]}-S${r[r.length - 1]}`).join(', ');
    };

    // Same run-length encoding as formatSeasons, but for episode numbers within
    // a single season, with a localized prefix once at the front:
    //   [1..10] → "Ép. 1-10", [1,8] → "Ép. 1, 8", [1,2,4] → "Ép. 1-2, 4".
    // Only meaningful when a group covers ONE season — across seasons an episode
    // number alone is ambiguous, so the caller falls back to a plain count.
    const formatEpisodes = (episodes) => {
        if (!episodes || episodes.length === 0) return null;
        const sorted = [...new Set(episodes.filter(e => Number.isInteger(e) && e > 0))].sort((a, b) => a - b);
        if (sorted.length === 0) return null;
        const runs = [[sorted[0]]];
        for (let i = 1; i < sorted.length; i++) {
            const last = runs[runs.length - 1];
            if (sorted[i] === last[last.length - 1] + 1) { last.push(sorted[i]); }
            else { runs.push([sorted[i]]); }
        }
        const body = runs.map(r => r.length === 1 ? `${r[0]}` : `${r[0]}-${r[r.length - 1]}`).join(', ');
        return `${T.epPrefix} ${body}`;
    };

    // Builds the subtitle for a grouped card. Single-season groups show the exact
    // episode range ("Saison 4 • E1-E10"); multi-season groups keep the season
    // span + count ("S1-S5 • 120 épisodes"); music keeps a plain track count.
    const groupSubtitle = (g) => {
        const isMusic = g.Type === 'Audio';
        const count = g.GroupCount;
        const lbl = isMusic ? (count > 1 ? T.tracks : T.tracks1) : (count > 1 ? T.eps : T.eps1);
        if (isMusic) return `${count} ${lbl}`;
        const seasonsLabel = formatSeasons(g.Seasons);
        const uniqSeasons = g.Seasons ? [...new Set(g.Seasons.filter(s => Number.isInteger(s) && s > 0))] : [];
        let detail = `${count} ${lbl}`;
        // A special (season 0) numbers its episodes apart: beside a season, a range would mix them.
        if (uniqSeasons.length === 1 && g.Seasons.indexOf(0) === -1) {
            const epRange = formatEpisodes(g.Episodes);
            if (epRange) detail = epRange;
        }
        return seasonsLabel ? `${seasonsLabel} • ${detail}` : detail;
    };

    // An upgrade says what changed in the file when the names told: "1080p → 4K".
    const withUpgradeDetail = (item, sub) => (item.IsUpgrade && item.UpgradeDetail ? (sub ? sub + ' • ' : '') + escapeHtml(item.UpgradeDetail) : sub);

    // Every episode number a file holds: one, or a run for a file named "S01E01-E02",
    // which Jellyfin keeps as a single episode with an end number.
    const episodeSpan = (e) => {
        const a = e.IndexNumber, b = e.IndexNumberEnd;
        if (!Number.isInteger(a) || !Number.isInteger(b) || b <= a || b - a > 50) return [a];
        const run = [];
        for (let n = a; n <= b; n++) run.push(n);
        return run;
    };

    const BATCH_GAP_MS = 60 * 60 * 1000;
    const processGrouping = (items) => {
        const seriesMap = new Map();
        const result = [];
        for (let i = 0; i < items.length; i++) {
            const item = items[i];
            if ((item.Type === 'Episode' && item.SeriesId) || (item.Type === 'Audio' && item.SeriesId)) {
                // Keyed by category too: a series a monitored collection holds would otherwise
                // pour its collection episodes into the library's card for the same series.
                const key = item.Category + '|' + item.SeriesId;
                let group = seriesMap.get(key);
                if (!group) { group = []; seriesMap.set(key, group); }
                group.push(item);
            } else { result.push(item); }
        }
        seriesMap.forEach((eps) => {
            eps.sort((a, b) => new Date(b.DateCreated) - new Date(a.DateCreated));
            if (eps.length === 0) return;
            // Separate new episodes from upgrades, and split upgrades by UpgradeKind
            // so a series with mixed UPD reasons (e.g. one Codec + one Audio) renders
            // as two distinct group cards instead of merging into one ambiguous group.
            const newEps = eps.filter(e => !e.IsUpgrade);
            const upgradesByKind = new Map();
            eps.filter(e => e.IsUpgrade).forEach(e => {
                const kind = e.UpgradeKind || '_nokind';
                if (!upgradesByKind.has(kind)) upgradesByKind.set(kind, []);
                upgradesByKind.get(kind).push(e);
            });
            // Keyed subsets: a series can occupy several cards at once (its new episodes,
            // plus one per upgrade reason). Each card needs an identity of its own — they
            // used to share the series id, so removing one took the others down with it and
            // only one of them left the screen.
            // Only what arrived together shares a card: a gap of more than an hour starts a new
            // one. A weekly show left unwatched for three weeks read "Ep. 1-3" at the time of
            // the third, as if three episodes had just landed (seen on a 12.2 server); a whole
            // season imported at once still makes a single card.
            const batches = [];
            [['new', newEps], ...Array.from(upgradesByKind.entries())].forEach(([kindKey, list]) => {
                let batch = null;
                list.forEach(e => {
                    const t = new Date(e.DateCreated).getTime();
                    if (!batch || batch.oldest - t > BATCH_GAP_MS) {
                        batch = { key: kindKey + '#' + e.Id, items: [], oldest: t };
                        batches.push([batch.key, batch.items]);
                    }
                    batch.items.push(e);
                    batch.oldest = t;
                });
            });
            batches.forEach(([subsetKey, subset]) => {
                if (subset.length === 0) return;
                const latest = subset[0];
                const hasNew = subset.some(e => e.IsNew);
                if (subset.length > 1) {
                    // Label covers the whole group: badges no longer fade, so every
                    // member is current. The count is the episodes the files hold, a
                    // double-episode file counting for two.
                    const seasons = subset.map(e => e.ParentIndexNumber);
                    const episodes = [];
                    subset.forEach(e => episodes.push(...episodeSpan(e)));
                    const seriesKey = latest.SeriesId || latest.Id;
                    // Open what the card actually announces. "Season 4 • Ep. 1-12" should land
                    // on that season, not on the series — which is what music already did, a
                    // track's container being its album. A batch spanning two seasons keeps
                    // the series, because that is what it describes.
                    const oneSeason = latest.SeasonId && subset.every(e => e.SeasonId === latest.SeasonId);
                    // Id stays the series id — grouping and the favorite lookup key on it.
                    // CardId addresses this card alone, MemberIds says exactly what it stands
                    // for, and NavId is where a click goes.
                    result.push(Object.assign({}, latest, { IsGroup: true, GroupCount: episodes.length, Name: latest.SeriesName || latest.Name, Id: seriesKey, NavId: oneSeason ? latest.SeasonId : seriesKey, CardId: seriesKey + '#' + subsetKey, MemberIds: subset.map(e => e.Id), IsNew: hasNew, Seasons: seasons, Episodes: episodes, IsFavorite: subset.some(e => e.IsFavorite), UpgradeDetail: subset.every(e => e.UpgradeDetail === latest.UpgradeDetail) ? latest.UpgradeDetail : undefined }));
                } else { result.push(latest); }
            });
        });
        return result.sort((a, b) => new Date(b.DateCreated) - new Date(a.DateCreated));
    };

    // "Quota per Category" reads as what the bell shows: that many cards per category. The
    // server keeps that many titles, and a series split into one card per arrival can hold
    // several, so 10 titles drew 14 cards. The newest cards stay; the rest wait on the server
    // and come back as cards are dismissed. A server that sends no quota cuts nothing.
    const capCardsPerCategory = (cards) => {
        const quota = cards.length > 0 ? cards[0].CardQuota : null;
        if (!Number.isInteger(quota) || quota < 1) return cards;
        const shown = new Map();
        return cards.filter(c => {
            const n = (shown.get(c.Category) || 0) + 1;
            shown.set(c.Category, n);
            return n <= quota;
        });
    };

    // The categories present, in the order the bell shows its filters: first the ones the
    // admin listed, in the order set with the arrows of the Categories tab — the server sends
    // each item's position as CategoryOrder — then the rest (a library without a mapping, a
    // collection, "Other") newest first, which is the order they first appear in the list.
    const orderedCategories = (items) => {
        const rank = new Map();
        items.forEach(i => {
            if (!rank.has(i.Category)) rank.set(i.Category, Number.isInteger(i.CategoryOrder) ? i.CategoryOrder : Infinity);
        });
        return Array.from(rank.keys())
            .filter(c => c !== 'All')
            .sort((a, b) => (rank.get(a) === rank.get(b) ? 0 : (rank.get(a) < rank.get(b) ? -1 : 1)));
    };

    // Stamp of the stored list this tab holds. localStorage is shared between tabs: another tab can
    // store a newer list and its ETag, and this tab's 304 would then vouch for a list it no longer holds.
    let ownStamp = '';
    const stampData = () => { ownStamp = Date.now().toString(); localStorage.setItem(nsKey('data-ts'), ownStamp); };

    // A list the server built before a removal (dismiss, "Clear") may still hold what was removed.
    // Removals are counted when they start and when they end, so fetchData can tell such a list apart.
    let removalStamp = 0, removalsPending = 0, listDropped = false;
    const removalStarts = () => { removalStamp++; removalsPending++; };
    const removalEnds = () => {
        removalStamp++;
        removalsPending--;
        if (removalsPending === 0 && listDropped) { listDropped = false; lastFetchTime = 0; fetchData(); }
    };

    const clearAllNotifications = async () => {
        const userId = getUserId();
        if (!userId) return;

        removalStarts();
        try {
            // No date sent: the server clears up to its own clock. The device's could be behind
            // and leave recent additions visible.
            const res = await fetch(serverUrl(`/NotifySync/Clear/${userId}`), { method: 'POST', headers: getAuthHeaders() });
            if (!res.ok) return;
        } catch (e) { return; } finally { removalEnds(); }

        currentData = [];
        groupedData = [];
        allCards = [];
        previousDataIds = new Set();
        lastFetchTime = 0;
        // The stored copy goes too: left behind, it is read back on the next load as if the
        // cleared cards were still there.
        localStorage.removeItem(nsKey('etag'));
        localStorage.removeItem(nsKey('data'));
        localStorage.removeItem(nsKey('data-ts'));
        updateBadge();
        const drop = document.getElementById('notification-dropdown');
        if (drop) updateList(drop);
    };

    const clearCategoryNotifications = async (category) => {
        const userId = getUserId();
        if (!userId) return;

        // '__fav' is the virtual favorites filter, not a real category.
        const matches = category === '__fav' ? (i) => i.IsFavorite : (i) => i.Category === category;
        // Dismiss each card's own members, as dismissing a single card does. A group card's
        // id is its series id, which the server expands to every notification of that series,
        // including one filed under another category (a monitored collection): clearing one
        // tab took cards out of another. Sent in batches, under the server's 500-id cap.
        // Every card of the category, not only the ones on screen: the quota hides the older
        // ones, and clearing must take them too or they would step up into the emptied tab.
        const idsToDismiss = [];
        allCards.filter(matches).forEach(c => {
            if (c.MemberIds && c.MemberIds.length) idsToDismiss.push(...c.MemberIds);
            else idsToDismiss.push(c.Id);
        });
        if (idsToDismiss.length === 0) return;

        removalStarts();
        for (let at = 0; at < idsToDismiss.length; at += 500) {
            const success = await bulkDismissOnServer(idsToDismiss.slice(at, at + 500));
            if (!success) { removalEnds(); return; }
        }

        // The server keeps more titles than it sends: it takes the rest of the tab itself, or
        // the older ones would step up on the next refresh. A server without this route still
        // got the titles above.
        const tab = category === '__fav' ? 'favorites=true' : `category=${encodeURIComponent(category)}`;
        try {
            await fetch(serverUrl(`/NotifySync/ClearCategory/${userId}?${tab}`), { method: 'POST', headers: getAuthHeaders() });
        } catch (e) { }
        removalEnds();

        // Remove from local data: every member just dismissed, as a favorite card also holds
        // episodes that are not favorites themselves.
        const gone = new Set(idsToDismiss);
        currentData = currentData.filter(i => !gone.has(i.Id) && !matches(i));
        localStorage.setItem(nsKey('data'), JSON.stringify(currentData)); stampData();
        localStorage.removeItem(nsKey('etag'));
        lastFetchTime = 0;
        recalculateNewStatus();
        selectFilter('All');
    };

    // Takes one card out of the open list without rebuilding it. A full re-render rewrites
    // the container's innerHTML, which destroys and recreates every <img> and re-arms the
    // lazy loader — on a phone that reads as the whole panel reloading for a second.
    // Returns false when the surrounding structure would break, and the caller falls back
    // to a real re-render: a section heading left with nothing under it, or an emptied list.
    const removeCardInPlace = (itemId) => {
        const el = document.querySelector(`.dropdown-item[data-item-id="${CSS.escape(itemId)}"]`);
        if (!el || !el.parentElement) return false;

        const container = el.parentElement;
        const before = el.previousElementSibling;
        const after = el.nextElementSibling;

        // Last card of its section: the heading above goes with it, in the same breath.
        // Leaving it for the re-render to clean up showed "Today" hanging over an empty
        // gap for the length of the animation.
        const orphanedHeading = before && before.classList.contains('ns-section')
            && (!after || !after.classList.contains('dropdown-item'))
            ? before
            : null;

        el.remove();
        if (orphanedHeading) orphanedHeading.remove();

        // Nothing left: let the caller re-render so the empty state is drawn properly.
        return !!container.querySelector('.dropdown-item');
    };

    const recalculateNewStatus = () => {
        // IsNew = unread; drives the red bell counter (cleared on open). The NEW/UPD
        // pill itself no longer fades on a timer — recency is carried by the
        // Today/This week/Earlier sections and the timestamp — so it's a pure type
        // marker shown on every item, no per-item flag needed.
        currentData.forEach(item => { item.IsNew = !item.IsRead; });
        allCards = processGrouping(currentData);
        groupedData = capCardsPerCategory(allCards);
        updateBadge();
    };

    // Marks what the open panel shows as read on the server and updates the bell counter.
    // Called on explicit open, when a late fetch fills an already-open dropdown (so items
    // that arrived after the click don't linger in the counter) and on a tab change.
    // A closed panel shows nothing, and a tab only its own titles: the rest stays unread.
    const markVisibleAsRead = () => {
        const drop = document.getElementById('notification-dropdown');
        if (!drop || drop.style.display !== 'flex') return;
        // "Favorites" is picked card by card: a card shows all of its members.
        const favIds = new Set();
        if (activeFilter === '__fav') allCards.filter(c => c.IsFavorite).forEach(c => (c.MemberIds || [c.Id]).forEach(id => favIds.add(id)));
        const onScreen = (i) => activeFilter === 'All' || (activeFilter === '__fav' ? favIds.has(i.Id) : i.Category === activeFilter);
        const unreadIds = [];
        currentData.forEach(i => {
            if (!i.IsRead && onScreen(i)) { i.IsRead = true; unreadSeen.add(i.Id); unreadIds.push(i.Id); }
        });
        if (unreadIds.length > 0) {
            recalculateNewStatus();
            markReadOnServer(unreadIds);
        }
    };

    const selectFilter = (filter) => {
        activeFilter = filter;
        const drop = document.getElementById('notification-dropdown');
        if (drop) updateList(drop);
        markVisibleAsRead();
    };

    const fetchData = async () => {
        if (isFetching) return;

        // Throttle: minimum 3 seconds between successful fetches
        const now = Date.now();
        if (now - lastFetchTime < 3000) return;

        forgetOtherAccount();
        const userId = getUserId();
        if (!userId) {
            // No user ID yet (e.g. not logged in fully), retry with backoff
            if (pollTimeout) clearTimeout(pollTimeout);
            pollTimeout = setTimeout(fetchData, retryDelay);
            retryDelay = Math.min(retryDelay * 1.5, 60000); // 2s, 3s, 4.5s... max 60s
            return;
        }

        isFetching = true;
        // The account changed while the server was answering: ask again for the new one.
        const askAgain = () => {
            lastFetchTime = 0;
            if (pollTimeout) clearTimeout(pollTimeout);
            pollTimeout = setTimeout(fetchData, 50);
        };
        // A removal on its way, or one that ran while the server was answering: leave this list.
        const removalsBefore = removalStamp;
        const outdated = () => {
            if (removalsPending === 0 && removalStamp === removalsBefore) return false;
            if (removalsPending > 0) listDropped = true; // removalEnds asks again
            else askAgain();
            return true;
        };
        try {
            const lastEtag = localStorage.getItem(nsKey('etag')) || '';
            const headers = getAuthHeaders();
            if (lastEtag) headers['If-None-Match'] = lastEtag;

            const res = await fetch(serverUrl(`/NotifySync/Data?userId=${userId}`), { headers: headers });
            if (getUserId() !== userId) { askAgain(); return; }
            if (outdated()) return;

            if (res.status === 304 && currentData.length === 0 && !firstLoadDone) {
                // "Nothing changed" only means something if we still hold what it refers to.
                // After a restart the list starts empty, and an event-driven fetch — a
                // reconnect, the app coming back to the foreground — can land before the
                // cached copy is restored, or the cache can expire moments later and be
                // wiped. Believing the 304 then paints "You're all caught up" over a bell
                // that simply never loaded, and nothing asks again for five minutes.
                // Reported after an app crash, and this is the only path that produces it.
                localStorage.removeItem(nsKey('etag'));
                lastFetchTime = 0;
                if (pollTimeout) clearTimeout(pollTimeout);
                pollTimeout = setTimeout(fetchData, 50); // isFetching clears in finally first
                // Leaving now keeps lastFetchTime at 0: stamped below, it made the 3 s throttle
                // swallow this very retry.
                return;
            }
            else if (res.status === 304) {
                // Data unchanged for the ETag in storage, which another tab may have written for a
                // list this tab does not hold: take that list when its stamp is not ours.
                try {
                    const storedStamp = localStorage.getItem(nsKey('data-ts'));
                    const storedData = localStorage.getItem(nsKey('data'));
                    if (storedStamp && storedData && storedStamp !== ownStamp) {
                        currentData = JSON.parse(storedData);
                        ownStamp = storedStamp;
                    }
                } catch (se) { localStorage.removeItem(nsKey('etag')); }
                firstLoadDone = true;
                recalculateNewStatus();
            }
            else if (res.ok) {
                const json = await res.json();
                if (getUserId() !== userId) { askAgain(); return; }
                if (outdated()) return;
                // Detect new items for pulse animation
                const newIds = new Set(json.map(i => i.Id));
                const hasNewItems = json.some(i => !previousDataIds.has(i.Id));

                currentData = json;
                // Data before the ETag, never the reverse: the ETag is a claim about what we
                // have stored, so storing it first leaves a window where it vouches for data
                // that was never written.
                localStorage.setItem(nsKey('data'), JSON.stringify(currentData)); stampData();
                const newEtag = res.headers.get('ETag');
                if (newEtag) localStorage.setItem(nsKey('etag'), newEtag);

                // Server already filters out played items in GetData().
                firstLoadDone = true;
                recalculateNewStatus();
                retryDelay = 2000;

                // Pulse animation if new items arrived and dropdown is closed
                if (hasNewItems && previousDataIds.size > 0) {
                    const drop = document.getElementById('notification-dropdown');
                    const dropdownOpen = drop && drop.style.display === 'flex';
                    const now = Date.now();
                    if (!dropdownOpen && (now - lastPulseTime > 30000)) {
                        lastPulseTime = now;
                        const bell = document.getElementById('netflix-bell');
                        if (bell) {
                            bell.classList.add('ns-pulse');
                            setTimeout(() => bell.classList.remove('ns-pulse'), 2000);
                        }
                    }
                }
                previousDataIds = newIds;
            } else {
                console.error("NotifySync: Fetch failed", res.status, res.statusText);
                // A server that is starting or busy: ask again, as after a network error. Not
                // stamped below, or the throttle would swallow that retry.
                if (res.status >= 500 || res.status === 429) {
                    lastFetchTime = 0;
                    if (pollTimeout) clearTimeout(pollTimeout);
                    pollTimeout = setTimeout(fetchData, retryDelay);
                    retryDelay = Math.min(retryDelay * 2, 60000);
                    return;
                }
            }

            const drop = document.getElementById('notification-dropdown');
            if (drop && drop.style.display === 'flex') { updateList(drop); markVisibleAsRead(); }

            lastFetchTime = Date.now();
        } catch (e) {
            console.error("NotifySync: Error in fetchData", e);
            if (pollTimeout) clearTimeout(pollTimeout);
            pollTimeout = setTimeout(fetchData, retryDelay);
            retryDelay = Math.min(retryDelay * 2, 60000);
        } finally { isFetching = false; }
    };

    // A sign-out and a sign-in keep this page: without this, the next account would be shown
    // the previous one's list until the server answered, or for good on a "not modified".
    const forgetOtherAccount = () => {
        const userId = getUserId();
        if (!userId || userId === dataOwner) return;
        const changed = dataOwner !== null;
        dataOwner = userId;
        if (!changed) return;
        currentData = [];
        groupedData = [];
        allCards = [];
        previousDataIds = new Set();
        unreadSeen.clear();
        activeFilter = 'All';
        firstLoadDone = false;
        lastFetchTime = 0;
        lastRenderedHtml = null;
        updateBadge();
    };

    const loadFromCache = () => {
        forgetOtherAccount();
        try {
            // Check TTL (1 hour max)
            const cachedTime = parseInt(localStorage.getItem(nsKey('data-ts')) || '0');
            if (Date.now() - cachedTime > 3600000) {
                localStorage.removeItem(nsKey('data'));
                localStorage.removeItem(nsKey('etag'));
                localStorage.removeItem(nsKey('data-ts'));
                return;
            }

            const cached = localStorage.getItem(nsKey('data'));
            if (cached) {
                try {
                    currentData = JSON.parse(cached);
                    ownStamp = String(localStorage.getItem(nsKey('data-ts')) || '');
                    previousDataIds = new Set(currentData.map(i => i.Id));
                    recalculateNewStatus();
                } catch (pe) { localStorage.removeItem(nsKey('data')); localStorage.removeItem(nsKey('etag')); localStorage.removeItem(nsKey('data-ts')); }
            } else {
                // Same invariant as everywhere else: an ETag with no stored list vouches for
                // nothing, and would earn a 304 that leaves the bell empty.
                localStorage.removeItem(nsKey('etag'));
            }
        } catch (e) { }
    };

    const updateBadge = () => {
        const bell = document.getElementById('netflix-bell');
        if (!bell) return;
        let badge = bell.querySelector('.ns-badge');
        if (!badge) { badge = document.createElement('div'); badge.className = 'ns-badge'; bell.appendChild(badge); }
        // Titles, not cards: a title a collection also announces is counted once, as in "All".
        const count = mergeCollectionTwins(groupedData).filter(i => i.IsNew).length;
        if (count > 0) { badge.innerText = count > 9 ? '9+' : count; badge.classList.add('visible'); }
        else { badge.classList.remove('visible'); }
    };

    // Returns a localized label for the upgrade kind(s) — hybrid format:
    //   1 kind  → full word         "Quality" / "Codec" / "Audio"
    //   2 kinds → full words + "&"  "Codec & Audio" / "Quality & Audio"
    //   3 kinds → no suffix          "UPD" alone ("UPD All" said nothing)
    // The full-words form for 2 kinds reads naturally and still fits in the badge
    // width (longest case "Quality & Codec" = 15 chars).
    const upgradeKindLabel = (item) => {
        if (!item.IsUpgrade || !item.UpgradeKind) return '';
        const fullMap = { quality: T.kindQuality, codec: T.kindCodec, audio: T.kindAudio };
        const kinds = String(item.UpgradeKind).split(',').map(k => k.trim()).filter(k => fullMap[k]);
        if (kinds.length === 0) return '';
        if (kinds.length === 1) return fullMap[kinds[0]];
        if (kinds.length === 2) return `${fullMap[kinds[0]]} & ${fullMap[kinds[1]]}`;
        return '';
    };

    // Opening the bell marks everything read at once, which would wipe any sign of what was
    // new before the user had looked. The ids marked read during this opening are kept here
    // until the panel closes, so their cards keep their NEW badge for as long as they are on screen.
    const unreadSeen = new Set();
    const isUnreadCard = (item) => !!item.IsNew || (item.MemberIds || [item.Id]).some(id => unreadSeen.has(id));

    // A title a monitored collection announces carries a synthetic id ("col:{collection}:{item}");
    // a group card keeps its members' ids in MemberIds.
    const isCollectionCard = (item) => (item.MemberIds || [String(item.Id)]).some(id => String(id).startsWith('col:'));

    // The NEW badge says "you have not seen this yet" (issue #12), so it goes once the card has
    // been seen in the bell. The badges that describe an event — an upgrade, an addition to a
    // collection — stay: they remain true after the look.
    const showsBadge = (item) => !!item.IsUpgrade || isCollectionCard(item) || isUnreadCard(item);
    // The stripe on a card's left edge: a library title already seen has none, like its badge.
    const cardStyle = (item) => item.IsUpgrade ? 'style-upgrade' : (isCollectionCard(item) ? 'style-collection' : (showsBadge(item) ? 'style-new' : ''));

    // Returns the full badge text including the upgrade kind suffix when applicable.
    // Examples: "MAJ Qualité", "UPD Codec", or just "MAJ"/"UPD"/"NOUVEAU"/"NEW".
    // A collection title is not new to the server, only to the collection: "ADDED TO Marvel"
    // where the collection is not already the open tab, "ADDED" inside it (issue #12).
    const upgradeBadgeText = (item) => {
        if (!item.IsUpgrade && isCollectionCard(item)) {
            return activeFilter === item.Category ? T.badgeAdded : `${T.badgeAddedTo} ${item.Category}`;
        }
        if (!item.IsUpgrade) return T.badgeNew;
        const kind = upgradeKindLabel(item);
        return kind ? `${T.badgeUpgrade} ${kind}` : T.badgeUpgrade;
    };

    // A title announced twice — by its library, and by a monitored collection that holds it —
    // is one card in "All": the library's, which says what happened to the server, carrying the
    // collection's name as a second badge. The collection's own tab keeps its card. Hidden only
    // when every title of the collection card has its library card on screen.
    const normId = (id) => String(id).replace(/-/g, '').toLowerCase();
    const mergeCollectionTwins = (cards) => {
        const collectionOf = new Map();
        currentData.forEach(i => {
            if (String(i.Id).startsWith('col:') && i.RealItemId) collectionOf.set(i.Id, { real: normId(i.RealItemId), name: i.Category });
        });
        if (collectionOf.size === 0) return cards;
        const libraryCardOf = new Map();
        cards.forEach(c => {
            if (!isCollectionCard(c)) (c.MemberIds || [c.Id]).forEach(id => libraryCardOf.set(normId(id), c));
        });
        const alsoIn = new Map();
        const kept = cards.filter(c => {
            if (!isCollectionCard(c)) return true;
            const members = (c.MemberIds || [c.Id]).map(id => collectionOf.get(id));
            if (!members.every(m => m && libraryCardOf.has(m.real))) return true;
            members.forEach(m => {
                const twin = libraryCardOf.get(m.real);
                if (!alsoIn.has(twin)) alsoIn.set(twin, []);
                if (alsoIn.get(twin).indexOf(m.name) === -1) alsoIn.get(twin).push(m.name);
            });
            return false;
        });
        return kept.map(c => (alsoIn.has(c) ? Object.assign({}, c, { AlsoIn: alsoIn.get(c) }) : c));
    };

    // The collection notifications that stand for the same titles as these library ones:
    // dismissing the library card in "All" takes them too, or they would come back as a card
    // of their own.
    const twinIdsOf = (memberIds) => {
        const wanted = new Set(memberIds.map(normId));
        return currentData
            .filter(i => String(i.Id).startsWith('col:') && i.RealItemId && wanted.has(normId(i.RealItemId)))
            .map(i => i.Id);
    };

    // The collection badges of a merged card: the first two by name, the rest as a count.
    const collectionBadgeTexts = (item) => {
        const names = item.AlsoIn || [];
        const texts = names.slice(0, 2).map(n => `${T.badgeAddedTo} ${n}`);
        if (names.length > 2) texts.push(`+${names.length - 2}`);
        return texts;
    };

    const formatEpisodeTitle = (item) => {
        const s = item.ParentIndexNumber ? `S${item.ParentIndexNumber.toString().padStart(2, '0')}` : '';
        const end = Number.isInteger(item.IndexNumberEnd) && item.IndexNumberEnd > item.IndexNumber
            ? `-E${item.IndexNumberEnd.toString().padStart(2, '0')}` : '';
        const e = item.IndexNumber ? `E${item.IndexNumber.toString().padStart(2, '0')}${end}` : '';
        const se = (s || e) ? `${s}${e}` : '';
        if (se && item.Name.indexOf(se) !== -1) return item.Name;
        return se ? `${se} - ${item.Name}` : item.Name;
    };

    // ---- TV remote ----------------------------------------------------------
    // In Jellyfin's TV mode the remote moves the focus with the arrows, and Jellyfin's own
    // navigation knows nothing of the open bell: it carries the focus to the page behind, and
    // Back leaves the page. While the bell is open in TV mode it takes the remote itself: up
    // and down through the list, left and right along the categories or to a card's ✕, OK to
    // open, Back to close. Outside TV mode none of this runs.
    const isTvLayout = () => document.documentElement.classList.contains('layout-tv');
    const TV_BACK_KEYS = [10009, 461, 27]; // Tizen, webOS, Escape
    // The banner is 380 × 160 CSS px, and the TV panel is scaled 1.5 times: ask the server for the pixels
    // the screen draws, three times the banner at most.
    const heroSize = () => {
        const s = Math.min(3, Math.max(1, (window.devicePixelRatio || 1) * (isTvLayout() ? 1.5 : 1)));
        return `fillWidth=${Math.round(380 * s)}&fillHeight=${Math.round(160 * s)}`;
    };

    // One row per stop, top to bottom: the categories when there is a choice, the large card,
    // each card, the footer.
    const tvRows = (drop) => {
        const rows = [];
        const pills = Array.from(drop.querySelectorAll('.filter-pill'));
        if (pills.length > 1) rows.push(pills);
        drop.querySelectorAll('.hero-section, .dropdown-item, .footer-tools').forEach(el => rows.push([el]));
        // Caught up, "All" is the only thing left: the remote still has to get into the panel.
        if (!rows.length && pills.length) rows.push(pills);
        return rows;
    };
    let tvFocusRow = null; // null = the first card, where the bell opens
    let tvFocusCard = null; // the card chosen with the arrows, found again after a redraw
    let tvFocusFooter = null; // the footer button the cursor was on, if it was on one
    const tvCardId = (el) => { const x = el && el.querySelector ? el.querySelector('[data-dismiss]') : null; return x ? x.dataset.dismiss : null; };
    let panelOpenedAt = 0; // when the panel last opened, to tell a held OK's echo from a choice
    let framedCard = null; // the card whose ✕ has the focus: its frame stays
    const focusTv = (el) => {
        if (!el) return;
        if (framedCard) framedCard.classList.remove('ns-framed');
        framedCard = el.classList && el.classList.contains('dismiss-btn') ? el.parentElement : null;
        if (framedCard) framedCard.classList.add('ns-framed');
        try { el.focus({ preventScroll: true }); } catch (e) { el.focus(); }
        el.scrollIntoView({ block: 'nearest' });
    };

    // Which footer button an element is, or null.
    const tvFooterAction = (el) => el && el.classList && el.classList.contains('footer-tools') ? el.dataset.action : null;

    // Which row takes the focus back. A footer button empties cards: a stray OK on it must not
    // be possible unless the focus was already on that very button. Taking the last card out,
    // or emptying a category, stops on the card above it instead.
    const tvRestoreIndex = (rows, wanted, first, footer) => {
        let i = Math.min(wanted === null ? first : wanted, rows.length - 1);
        const action = i > 0 ? tvFooterAction(rows[i][0]) : null;
        if (action && action !== footer) i--;
        return i;
    };

    // A redraw replaces the elements under the focus: put it back on the same card, wherever
    // it moved, else on the same row or the nearest one left.
    const restoreTvFocus = (drop) => {
        if (!drop || drop.style.display !== 'flex' || !isTvLayout() || drop.contains(document.activeElement)) return;
        const rows = tvRows(drop);
        if (!rows.length) return;
        const first = rows.length > 1 && rows[0].length > 1 ? 1 : 0;
        const same = tvFocusCard ? rows.findIndex(r => tvCardId(r[0]) === tvFocusCard) : -1;
        const to = same !== -1 ? same : tvRestoreIndex(rows, tvFocusRow, first, tvFocusFooter);
        // Once the arrows have moved, the card that takes the focus is the one to follow.
        if (tvFocusRow !== null) { tvFocusRow = to; tvFocusCard = tvCardId(rows[to][0]); tvFocusFooter = tvFooterAction(rows[to][0]); }
        focusTv(rows[to].find(p => p.classList.contains('active')) || rows[to][0]);
    };

    // Outside TV mode the panel is a dialog: Escape closes it and gives the focus back to the
    // bell; Enter and Space act on a card or the footer as a click does (the pills and the ✕
    // buttons answer for themselves).
    const panelKeys = (e) => {
        if (e.keyCode === 27 || e.key === 'Escape') {
            e.preventDefault();
            closeDropdown();
            const bell = document.getElementById('netflix-bell');
            if (bell) bell.focus();
            return;
        }
        const t = e.target;
        if ((e.key === 'Enter' || e.key === ' ') && t && t.matches && t.matches('.hero-section, .dropdown-item, .footer-tools')) {
            e.preventDefault();
            if (!e.repeat) t.click();
        }
    };

    window.addEventListener('keydown', (e) => {
        const drop = document.getElementById('notification-dropdown');
        if (!drop || drop.style.display !== 'flex') return;
        if (!isTvLayout()) { panelKeys(e); return; }
        const key = e.keyCode;
        const back = TV_BACK_KEYS.indexOf(key) !== -1;
        if (!back && [13, 37, 38, 39, 40].indexOf(key) === -1) return;
        const rows = back ? null : tvRows(drop);
        // Nothing to choose (no card, at most one tab): OK closes. The arrows are kept all the
        // same, or they would walk the page behind the open panel.
        const empty = rows && !rows.some(row => row.length > 1 || !row[0].classList.contains('filter-pill'));
        e.preventDefault();
        e.stopImmediatePropagation();
        if (back || (empty && key === 13)) {
            closeDropdown();
            const bell = document.getElementById('netflix-bell');
            if (bell) bell.focus();
            return;
        }
        const active = document.activeElement;
        if (key === 13) {
            // A held OK repeats: it opens or dismisses once, not once per repeat.
            if (!e.repeat && active && drop.contains(active)) active.click();
            return;
        }
        const r = rows.findIndex(row => row.some(el => el === active || el.contains(active)));
        if (r === -1) { restoreTvFocus(drop); return; }
        const row = rows[r];
        const onDismiss = active.classList.contains('dismiss-btn');
        if (key === 37 || key === 39) {
            if (row.length > 1) focusTv(row[row.indexOf(active) + (key === 39 ? 1 : -1)]);
            else if (key === 39 && !onDismiss) focusTv(row[0].querySelector('.dismiss-btn'));
            else if (key === 37 && onDismiss) focusTv(row[0]);
            return;
        }
        const to = r + (key === 40 ? 1 : -1);
        if (!rows[to]) return;
        tvFocusRow = to;
        tvFocusCard = tvCardId(rows[to][0]);
        tvFocusFooter = tvFooterAction(rows[to][0]);
        focusTv(rows[to].find(p => p.classList.contains('active')) || rows[to][0]);
    }, true);

    // syncOnly: recompute and record what the list *should* look like without touching the
    // DOM. Used after a card is taken out in place, so the next refresh recognises the DOM
    // as current instead of rebuilding it.
    const updateList = (drop, syncOnly) => {
        if (!drop) return;
        const container = drop.querySelector('.list-container');
        // The cards and the footer take the focus, so the remote and the keyboard can reach them.
        const cardStop = ' tabindex="0"';
        // The chosen filter outlives its cards: once the last one of the category, or the last
        // favorite, is watched or dismissed, its button leaves the bar but the bell went on
        // filtering on it and read "You're all caught up!" over other categories' cards.
        if (activeFilter === '__fav' ? !allCards.some(i => i.IsFavorite)
            : activeFilter !== 'All' && !groupedData.some(i => i.Category === activeFilter)) {
            activeFilter = 'All';
        }
        let filtered = groupedData || [];
        if (activeFilter === 'All') filtered = mergeCollectionTwins(filtered);
        // Favorites are picked from every card, not from those the quota left on screen: an
        // older favorite pushed out of its category by newer titles still belongs here.
        if (activeFilter === '__fav') filtered = capCardsPerCategory(allCards.filter(i => i.IsFavorite));
        else if (activeFilter !== 'All') filtered = filtered.filter(i => i.Category === activeFilter);
        const filterBar = drop.querySelector('.filter-bar');
        // Category pills only earn their place when they add a distinction:
        //   - 2+ distinct categories → show them all.
        //   - a single USER-NAMED category → show it (the user created it on
        //     purpose and expects to see it).
        //   - a single "Other" (left for items whose library cannot be identified —
        //     an unmapped library now shows under its own name) → hide it: it's an
        //     exact duplicate of "All" (same list).
        const realCats = orderedCategories(groupedData);
        const showCats = realCats.length > 1 || (realCats.length === 1 && realCats[0] !== 'Other');
        const catList = showCats ? ['All', ...realCats] : ['All'];
        let pillsHtml = catList.map(c => `<div class="filter-pill ${activeFilter === c ? 'active' : ''}" data-category="${escapeHtml(c)}" tabindex="0" role="button" onkeydown="if(event.key==='Enter'||event.key===' '){event.preventDefault();this.click()}">${T['filter' + c] || escapeHtml(c)}</div>`).join('');
        // Favorites pill — only rendered when the list actually contains favorites,
        // so users who never favorite anything don't get a dead filter.
        if (allCards.some(i => i.IsFavorite)) {
            pillsHtml += `<div class="filter-pill ${activeFilter === '__fav' ? 'active' : ''}" data-category="__fav" tabindex="0" role="button" onkeydown="if(event.key==='Enter'||event.key===' '){event.preventDefault();this.click()}">${T.filterFav}</div>`;
        }
        // The pills are rewritten on every redraw: the cursor stays on the tab it was on.
        const onPill = filterBar.contains(document.activeElement) ? document.activeElement.dataset.category : null;
        filterBar.innerHTML = pillsHtml;
        if (onPill) focusTv(Array.from(filterBar.querySelectorAll('.filter-pill')).find(p => p.dataset.category === onPill));

        // Wire filter pills now — must stay clickable even when the current category becomes empty,
        // otherwise the user is trapped in the empty state and has to close/reopen the dropdown.
        filterBar.querySelectorAll('.filter-pill').forEach(pill => {
            pill.onclick = () => document.dispatchEvent(new CustomEvent('ns-filter', { detail: pill.dataset.category }));
        });
        // The chosen filter stays in view when the bar overflows.
        const activePill = filterBar.querySelector('.filter-pill.active');
        if (activePill && filterBar.scrollWidth > filterBar.clientWidth) {
            const bar = filterBar.getBoundingClientRect(), pill = activePill.getBoundingClientRect();
            // The TV layout scales the dropdown: screen pixels back to the bar's own pixels.
            const scale = bar.width / filterBar.offsetWidth || 1;
            if (pill.left < bar.left || pill.right > bar.right) {
                filterBar.scrollLeft += ((pill.left - bar.left) - (bar.width - pill.width) / 2) / scale;
            }
        }

        if (filtered.length === 0) {
            const emptyHtml = `<div style="padding:60px 20px;text-align:center;color:#9a9a9a;font-style:italic;">${firstLoadDone ? T.empty : T.loading}</div>`;
            if (syncOnly) { lastRenderedHtml = emptyHtml; return; }
            // A leftover card in the DOM means it is not showing the empty state at all,
            // whatever we last recorded — draw it.
            if (lastRenderedHtml !== emptyHtml || container.querySelector('.dropdown-item')) {
                container.innerHTML = emptyHtml;
                lastRenderedHtml = emptyHtml;
            }

            return;
        }

        const htmlParts = [];
        const client = window.ApiClient;
        const hero = filtered[0];

        if (hero) {
            const isGroup = !!hero.IsGroup;
            // Same rule as the list cards: a collection card's own Id is synthetic, so images go
            // through RealItemId — except on a group, whose Id is the series it stands for.
            const heroItemId = isGroup ? hero.Id : (hero.RealItemId || hero.Id);
            let heroImg = (hero.BackdropImageTags && hero.BackdropImageTags[0]) ? client.getUrl(`Items/${encodeURIComponent(heroItemId)}/Images/Backdrop/0?tag=${encodeURIComponent(hero.BackdropImageTags[0])}&quality=70&${heroSize()}&format=webp`) : client.getUrl(`Items/${encodeURIComponent(hero.SeriesId || heroItemId)}/Images/Primary?quality=70&${heroSize()}&format=webp`);
            if (isGroup && hero.SeriesId) heroImg = client.getUrl(`Items/${encodeURIComponent(hero.Id)}/Images/Backdrop/0?quality=70&${heroSize()}&format=webp`);

            let heroTitle = escapeHtml(hero.Name), heroSub = '';
            if (!isGroup && hero.Type === 'Episode') {
                heroTitle = escapeHtml(formatEpisodeTitle(hero)); heroSub = escapeHtml(hero.SeriesName);
            } else {
                // A lone track names its album: a year alone says nothing of what arrived.
                heroSub = escapeHtml(hero.Type === 'Audio' && hero.SeriesName ? hero.SeriesName : String(hero.ProductionYear == null ? '' : hero.ProductionYear));
            }
            if (isGroup) {
                heroSub = groupSubtitle(hero);
            }
            heroSub = withUpgradeDetail(hero, heroSub);

            // The badges share one row of their own: set inline above the title they sat on a line
            // box as tall as the page's text (taller still on TV), and left a gap under the pill.
            const heroBadgeList = (showsBadge(hero) ? [`<span class="${hero.IsUpgrade ? 'hero-badge-upgrade' : (isCollectionCard(hero) ? 'hero-badge collection' : 'hero-badge')}" title="${escapeHtml(upgradeBadgeText(hero))}">${escapeHtml(upgradeBadgeText(hero))}</span>`] : [])
                .concat(collectionBadgeTexts(hero).map(t => `<span class="hero-badge collection" title="${escapeHtml(t)}">${escapeHtml(t)}</span>`));
            const heroBadges = heroBadgeList.length ? `<div class="ns-hero-badges">${heroBadgeList.join('')}</div>` : '';
            const safeHeroId = escapeHtml(hero.CardId || hero.Id);
            const heroNavId = escapeHtml(hero.NavId || hero.RealItemId || hero.Id);
            const heroFallbackImg = client.getUrl(`Items/${encodeURIComponent(hero.SeriesId || heroItemId)}/Images/Primary?quality=70&${heroSize()}&format=webp`);
            htmlParts.push(`<div class="hero-section"${cardStop} data-nav="${heroNavId}"><div class="hero-bg"><img src="${escapeHtml(heroImg)}" alt="" style="width:100%;height:100%;object-fit:cover;" onerror="if(this.dataset.fb){this.src=this.dataset.fb;this.removeAttribute('data-fb')}else{this.style.display='none'}" data-fb="${escapeHtml(heroFallbackImg)}"></div><div class="hero-overlay"></div><button class="dismiss-btn" title="${T.dismiss}" aria-label="${T.dismiss}" data-dismiss="${safeHeroId}">close</button><div class="hero-content">${heroBadges}<div class="hero-title">${heroTitle}${hero.IsFavorite ? ` <span class="ns-fav" role="img" aria-label="${T.filterFav}">★</span>` : ''}</div><div class="hero-sub">${timeAgo(hero.DateCreated)}${heroSub ? ` &bull; ${heroSub}` : ''}</div></div></div>`);
        }

        let curSection = null;
        filtered.filter(x => x !== hero).forEach(item => {
            const sec = sectionLabel(item.DateCreated);
            if (sec !== curSection) { curSection = sec; htmlParts.push(`<div class="ns-section">${sec}</div>`); }
            const isMusic = item.Type === 'Audio';
            const isGroup = !!item.IsGroup;
            // A collection card's Id is synthetic ("col:{collection}:{item}") and Jellyfin
            // answers 400 for it; the item itself is in RealItemId. Groups keep their Id — it is
            // the series, while RealItemId on a group is merely its latest episode's.
            const imgItemId = isGroup ? item.Id : (item.RealItemId || item.Id);
            const imgUrl = client.getUrl(`Items/${encodeURIComponent(imgItemId)}/Images/Primary?tag=${encodeURIComponent(item.PrimaryImageTag || '')}&${isMusic ? 'fillHeight=100&fillWidth=100' : 'fillHeight=112&fillWidth=200'}&quality=80&format=webp`);
            const fallbackUrl = item.SeriesId ? client.getUrl(`Items/${encodeURIComponent(item.SeriesId)}/Images/Primary?${isMusic ? 'fillHeight=100&fillWidth=100' : 'fillHeight=112&fillWidth=200'}&quality=80&format=webp`) : '';

            let title = escapeHtml(item.Name), sub = escapeHtml(isMusic && item.SeriesName ? item.SeriesName : String(item.ProductionYear == null ? '' : item.ProductionYear));
            if (!isGroup && item.Type === 'Episode') { title = escapeHtml(formatEpisodeTitle(item)); sub = escapeHtml(item.SeriesName); }
            if (isGroup) { sub = groupSubtitle(item); }
            sub = withUpgradeDetail(item, sub);

            const safeId = escapeHtml(item.CardId || item.Id);
            const navId = escapeHtml(item.NavId || item.RealItemId || item.Id);
            const badgeText = escapeHtml(upgradeBadgeText(item));
            const ownBadge = showsBadge(item) ? `<span class="item-badge" title="${badgeText}">${badgeText}</span>` : '';
            const collectionBadges = collectionBadgeTexts(item).map(t => `<span class="item-badge collection" title="${escapeHtml(t)}">${escapeHtml(t)}</span>`).join('');
            const badgeHtml = collectionBadges ? `<div class="ns-badge-row">${ownBadge}${collectionBadges}</div>` : ownBadge;
            htmlParts.push(`<div class="dropdown-item ${cardStyle(item)}" data-item-id="${safeId}"${cardStop} data-nav="${navId}"><button class="dismiss-btn" title="${T.dismiss}" aria-label="${T.dismiss}" data-dismiss="${safeId}">close</button><div class="swipe-delete" aria-hidden="true">${T.dismiss}</div><div class="thumb-wrapper"><img data-src="${imgUrl}" alt="" decoding="async" class="dropdown-thumb ${isMusic ? 'music' : ''}" loading="lazy" onerror="if(this.dataset.fallback){this.src=this.dataset.fallback;this.removeAttribute('data-fallback')}else{this.style.display='none'}" data-fallback="${fallbackUrl}"><span class="material-icons" aria-hidden="true" style="color:#555;font-size:24px;">${isMusic ? 'album' : 'movie'}</span></div><div class="dropdown-info">${badgeHtml}<div class="dropdown-title" title="${title}">${title}${item.IsFavorite ? ` <span class="ns-fav" role="img" aria-label="${T.filterFav}">★</span>` : ''}</div><div class="dropdown-subtitle" title="${sub}"><span class="sub-time">${timeAgo(item.DateCreated)}${sub ? ' &bull;' : ''}</span><span class="sub-text">${sub}</span></div></div></div>`);
        });

        if (activeFilter === 'All') {
            htmlParts.push(`<div class="footer-tools"${cardStop} data-action="clearall">${T.clearAll}</div>`);
        } else {
            // "Clear Favorites" read as dropping the favorites themselves.
            const label = activeFilter === '__fav' ? T.clearFav : `${T.clearCat} ${T['filter' + activeFilter] || escapeHtml(activeFilter)}`;
            htmlParts.push(`<div class="footer-tools"${cardStop} data-action="clearcat" data-category="${escapeHtml(activeFilter)}">${label}</div>`);
        }
        const finalHtml = htmlParts.join('');

        // The DOM is left alone only when it is provably still what we drew: same HTML, and
        // the same number of cards actually present. That second check is what makes a
        // desync self-healing — anything that edited the list behind our back forces a real
        // render on the next pass, rather than freezing the bell on stale content.
        const expectedCards = finalHtml.split('class="dropdown-item').length - 1;
        const upToDate = lastRenderedHtml === finalHtml
            && container.querySelectorAll('.dropdown-item').length === expectedCards;

        if (syncOnly) {
            lastRenderedHtml = finalHtml;
        } else if (!upToDate) {
            container.innerHTML = finalHtml;
            lastRenderedHtml = finalHtml;
            if (lazyImageObserver) lazyImageObserver.disconnect();
            lazyImageObserver = new IntersectionObserver((entries, o) => { entries.forEach(e => { if (e.isIntersecting) { const i = e.target; i.onload = () => i.classList.add('loaded'); i.src = i.dataset.src; o.unobserve(i); } }); });
            container.querySelectorAll('img[data-src]').forEach(i => lazyImageObserver.observe(i));
            initSwipeToDismiss(container);
        }

        // Wire footer "Clear" button via data attributes
        const footer = container.querySelector('.footer-tools');
        if (footer) {
            footer.onclick = () => {
                if (footer.dataset.action === 'clearall') {
                    document.dispatchEvent(new Event('ns-clearall'));
                } else if (footer.dataset.action === 'clearcat') {
                    document.dispatchEvent(new CustomEvent('ns-clearcat', { detail: footer.dataset.category }));
                }
            };
        }
        if (!syncOnly) restoreTvFocus(drop);
    };

    let _swipeHandlers = null;
    const initSwipeToDismiss = (container) => {
        // Remove previous listeners to prevent accumulation
        if (_swipeHandlers) {
            container.removeEventListener('touchstart', _swipeHandlers.start);
            container.removeEventListener('touchmove', _swipeHandlers.move);
            container.removeEventListener('touchend', _swipeHandlers.end);
        }
        let startX = 0, startY = 0, currentX = 0, swiping = null, sideways = false;
        const threshold = 70;

        const onStart = (e) => {
            const item = e.target.closest('.dropdown-item');
            if (!item || e.target.closest('.dismiss-btn')) return;
            startX = e.touches[0].clientX;
            startY = e.touches[0].clientY;
            currentX = startX;
            swiping = item;
            sideways = false;
            swiping.style.transition = 'none';
        };
        const onMove = (e) => {
            if (!swiping) return;
            const x = e.touches[0].clientX;
            const dx = x - startX;
            if (!sideways) {
                // The first 10px say what the finger is doing: only a clearly leftward start is a
                // swipe. A scroll that drifts left used to remove the card it started on.
                const dy = e.touches[0].clientY - startY;
                if (Math.abs(dx) < 10 && Math.abs(dy) < 10) return;
                if (!(-dx > 2 * Math.abs(dy))) {
                    swiping.style.transition = '';
                    swiping = null;
                    return;
                }
                sideways = true;
            }
            e.preventDefault();
            currentX = x;
            swiping.style.transform = `translateX(${Math.min(0, Math.max(dx, -120))}px)`;
            swiping.classList.toggle('swiping', dx < -30);
        };
        const onEnd = () => {
            if (!swiping) return;
            const dx = currentX - startX;
            swiping.style.transition = 'transform 0.2s ease';
            if (dx < -threshold) {
                const itemId = swiping.dataset.itemId;
                swiping.style.transform = 'translateX(-100%)';
                swiping.style.opacity = '0';
                setTimeout(() => {
                    document.dispatchEvent(new CustomEvent('ns-dismiss', { detail: itemId }));
                }, 200);
            } else {
                swiping.style.transform = '';
                swiping.classList.remove('swiping');
            }
            swiping = null;
        };

        container.addEventListener('touchstart', onStart, { passive: true });
        container.addEventListener('touchmove', onMove, { passive: false });
        container.addEventListener('touchend', onEnd, { passive: true });
        _swipeHandlers = { start: onStart, move: onMove, end: onEnd };
    };


    // Anchor the dropdown directly below the bell so it doesn't overlap or
    // float above the Jellyfin header — header heights vary by version, theme,
    // zoom level, and DPI, so hard-coded `top` values in the CSS would always
    // be wrong for some setup. Called at open time AND on resize/rotation:
    // the position is viewport-dependent, so an open dropdown must follow
    // when the phone rotates or the window is resized.
    const positionDropdown = (drop) => {
        const bell = document.getElementById('netflix-bell');
        if (!bell || !drop) return;
        const rect = bell.getBoundingClientRect();
        drop.style.top = (rect.bottom + 8) + 'px';
        if (window.innerWidth > 600) {
            // Desktop: pin the right edge under the bell's right edge.
            drop.style.right = Math.max(0, window.innerWidth - rect.right) + 'px';
            drop.style.left = 'auto';
        } else {
            // Mobile: clear inline horizontal pins so the @media full-width
            // rule (left:10px; right:10px) takes over.
            drop.style.right = '';
            drop.style.left = '';
        }
    };

    const closeDropdown = () => {
        if (lazyImageObserver) { lazyImageObserver.disconnect(); }
        const drop = document.getElementById('notification-dropdown');
        const back = document.getElementById('notify-backdrop');
        if (drop) drop.style.display = 'none';
        if (back) back.style.display = 'none';
        const bell = document.getElementById('netflix-bell');
        if (bell) bell.setAttribute('aria-expanded', 'false');
        unreadSeen.clear();
        recalculateNewStatus(); // Clear badges for next open
    };

    const toggleDropdown = () => {
        let drop = document.getElementById('notification-dropdown');
        const backdrop = document.getElementById('notify-backdrop');

        if (!drop) {
            drop = document.createElement('div'); drop.id = 'notification-dropdown';
            drop.setAttribute('role', 'dialog');
            drop.setAttribute('aria-label', T.header);
            document.body.appendChild(drop);
            // Space and Enter stop at the panel: the video player listens on the document and
            // paused on a key meant for a card, a tab or a ✕. Stopped on the way up: on window
            // capture, in panelKeys, the key would never reach the button it was pressed on.
            drop.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') e.stopPropagation(); });

            if (!eventsRegistered) {
                document.addEventListener('ns-filter', (e) => { selectFilter(e.detail); });
                document.addEventListener('ns-clearall', () => { clearAllNotifications(); });
                document.addEventListener('ns-clearcat', (e) => { clearCategoryNotifications(e.detail); });
                document.addEventListener('ns-navigate', (e) => {
                    const id = e.detail;
                    closeDropdown();
                    const sid = window.ApiClient && window.ApiClient.serverId ? window.ApiClient.serverId() : '';
                    const dest = '#!/details?id=' + id + (sid ? '&serverId=' + sid : '');
                    // Use Jellyfin's internal router so theme music and page lifecycle trigger correctly
                    if (window.Emby && window.Emby.Page && window.Emby.Page.show) {
                        window.Emby.Page.show(dest);
                    } else {
                        window.location.hash = dest;
                    }
                });
                document.addEventListener('ns-dismiss', async (e) => {
                    const cardId = e.detail;
                    // Optimistic UI: animate out immediately
                    const el = document.querySelector(`.dropdown-item[data-item-id="${CSS.escape(cardId)}"]`);
                    if (el) el.classList.add('dismissing');

                    // What this card actually stands for. A group carries its members; a
                    // single card is its own member. Removing by series id instead — which
                    // is what this did — also removed the OTHER cards of the same series,
                    // on the server as well: dismissing a batch of new episodes silently
                    // took away the upgrade card the user had deliberately left alone.
                    const card = (allCards || []).find(c => (c.CardId || c.Id) === cardId);
                    // Gone already: a second press on the X while the card was leaving. Sending its
                    // CardId would dismiss the whole series, as everything after "#" is cut from the URL.
                    if (!card) return;
                    let memberIds = (card.MemberIds && card.MemberIds.length) ? card.MemberIds : [cardId];
                    // In "All" a library card also stands for the collection cards merged into it.
                    if (activeFilter === 'All' && !isCollectionCard(card)) memberIds = memberIds.concat(twinIdsOf(memberIds));

                    // Drop it from local state now instead of after the round-trip, so the
                    // list settles at the speed of the animation rather than the network's.
                    // The previous state is kept to put the card back if the server refuses:
                    // a card that vanishes here but survives on the server would come back
                    // on the next poll, which is more confusing than a card that never left.
                    const previousData = currentData;
                    removalStarts();
                    let refused = false;
                    currentData = currentData.filter(i => memberIds.indexOf(i.Id) === -1);
                    recalculateNewStatus();

                    // A card the quota kept back steps into the freed place, and only a real
                    // redraw shows it: taking the card out in place left the list one short
                    // until the next refresh.
                    const stepsUp = allCards.length > groupedData.length;

                    setTimeout(() => {
                        if (refused) return; // the card is back: leave it on screen
                        const d = document.getElementById('notification-dropdown');
                        if (!stepsUp && removeCardInPlace(cardId)) {
                            // The DOM is now one card ahead of what we recorded. Bring the
                            // record in line without redrawing, so the next refresh sees the
                            // list as current instead of rebuilding it.
                            if (d) { updateList(d, true); restoreTvFocus(d); }
                            return;
                        }

                        if (d) updateList(d);
                    }, 300); // Wait for animation to finish

                    // Send the members themselves, never the series id: the server expands a
                    // series id to every episode it holds, which is the over-reach this fix
                    // exists to stop. Each episode id resolves to itself.
                    const success = memberIds.length > 1
                        ? await bulkDismissOnServer(memberIds)
                        : await dismissOnServer(memberIds[0]);
                    removalEnds();
                    if (success) {
                        localStorage.setItem(nsKey('data'), JSON.stringify(currentData)); stampData();
                        localStorage.removeItem(nsKey('etag')); // Force fresh fetch next time
                    } else {
                        refused = true;
                        // Only what this dismiss took: the whole previous list would also bring
                        // back a card another dismiss removed meanwhile.
                        const left = new Set(currentData.map(i => i.Id));
                        currentData = currentData.concat(previousData.filter(i => memberIds.indexOf(i.Id) !== -1 && !left.has(i.Id)));
                        recalculateNewStatus();
                        if (el) el.classList.remove('dismissing');
                        const d = document.getElementById('notification-dropdown');
                        lastRenderedHtml = null; // a swiped card keeps the styles that hid it
                        if (d) updateList(d);
                    }
                });
                eventsRegistered = true;
            }

            drop.innerHTML = `<div class="dropdown-header"><span class="header-title">${T.header}</span></div><div class="filter-bar"></div><div class="list-container"></div>`;
            lastRenderedHtml = null; // the list container is brand new — nothing drawn yet
            // A mouse wheel only scrolls up and down: with many categories the filter bar
            // overflows sideways, and a mouse alone could not reach the last ones.
            // One listener for every card. The ids used to sit inside onclick="…'id'…"
            // strings: HTML-escaping does not protect a JavaScript string there, since the
            // browser decodes &#039; back into a quote before running it. Data attributes
            // carry them as plain text.
            const listEl = drop.querySelector('.list-container');
            listEl.addEventListener('click', (e) => {
                const dismissBtn = e.target.closest('[data-dismiss]');
                if (dismissBtn && listEl.contains(dismissBtn)) {
                    e.stopPropagation();
                    document.dispatchEvent(new CustomEvent('ns-dismiss', { detail: dismissBtn.dataset.dismiss }));
                    return;
                }
                const card = e.target.closest('[data-nav]');
                // Held OK: the bell opens the panel and the focus lands on the first card, then the
                // system's long-press click (no key event reaches the page) opens that card. A
                // click this soon after the panel opened is that echo, not a choice.
                if (card && isTvLayout() && Date.now() - panelOpenedAt < 600) return;
                if (card && listEl.contains(card)) {
                    document.dispatchEvent(new CustomEvent('ns-navigate', { detail: card.dataset.nav }));
                }
            });
            const filterBarEl = drop.querySelector('.filter-bar');
            filterBarEl.addEventListener('wheel', (e) => {
                if (Math.abs(e.deltaY) <= Math.abs(e.deltaX) || filterBarEl.scrollWidth <= filterBarEl.clientWidth) return;
                e.preventDefault();
                filterBarEl.scrollLeft += e.deltaMode === 1 ? e.deltaY * 16 : e.deltaY;
            }, { passive: false });
        }
        if (!backdrop) { const b = document.createElement('div'); b.id = 'notify-backdrop'; b.onclick = closeDropdown; document.body.appendChild(b); }

        if (drop.style.display !== 'flex') {
            // Opening is the one moment the user is certainly looking: redraw from scratch
            // rather than trust the record. It also bounds any desync to a single session
            // of the panel being open.
            lastRenderedHtml = null;
            lastFetchTime = 0; // Bypass throttle on explicit user click
            retryDelay = 1000; // Explicit open = "load now": keep the auth retry snappy
                               // instead of letting the click grow the backoff.
            // Draw before asking the server, not after. The panel used to appear and stay
            // blank for as long as the request took — with a cached copy already in hand,
            // which it simply did not show. Now the list is there at once, or "Loading…"
            // when there is genuinely nothing yet, and the response only redraws if it
            // actually differs.
            // Every opening starts on "All": a tab left selected the last time would hide
            // what has arrived since.
            forgetOtherAccount();
            activeFilter = 'All';
            updateList(drop);
            fetchData().then(() => {
                updateList(drop);
                markVisibleAsRead();
            });
            positionDropdown(drop);
            document.getElementById('notify-backdrop').style.display = 'block';
            drop.style.display = 'flex';
            const bellBtn = document.getElementById('netflix-bell');
            if (bellBtn) bellBtn.setAttribute('aria-expanded', 'true');
            panelOpenedAt = Date.now();
            tvFocusRow = null;
            tvFocusCard = null;
            tvFocusFooter = null;
            restoreTvFocus(drop);
        } else { closeDropdown(); }
    };

    // ---- Bell installation --------------------------------------------------
    // Two worlds:
    //  * Legacy header (Jellyfin <=10.11 and legacy pages): a VISIBLE .headerRight
    //    exists -> prepend the bell inside it (safe, non-React DOM).
    //  * Jellyfin 12 React/MUI app bar: the legacy containers still exist in the
    //    DOM but are hidden (0x0), and the visible bar is React-managed. The bell is
    //    inserted into the bar just before the search icon (installBell, further down),
    //    with the classes of that neighbour so MUI styles it the same, and the observer
    //    puts it back if React re-renders the bar. The dropdown lives in <body>.
    // offsetParent is null for position:fixed elements (the app bar IS fixed), so
    // visibility is checked via computed display/visibility + a real rect.
    const isVisible = (el) => {
        if (!el) return false;
        const r = el.getBoundingClientRect();
        if (r.height <= 0 || r.width <= 0) return false;
        const cs = getComputedStyle(el);
        return cs.display !== 'none' && cs.visibility !== 'hidden';
    };

    const findVisibleLegacyHeader = () => {
        const sels = ['.headerRight'];
        for (const s of sels) {
            const el = document.querySelector(s);
            if (el && el.offsetParent !== null) return el;
        }
        return null;
    };

    // Leftmost icon button of the bar's right-hand cluster — the bell is inserted
    // just before it. Scan ICON buttons only: a generic button/a scan also catches
    // the nav links (Favoris, library tabs), which sit past the viewport midpoint
    // on wide screens and would drag the anchor far too far left.
    const findRightIconAnchor = (bar) => {
        const vw = document.documentElement.clientWidth || window.innerWidth;
        let controls = bar.querySelectorAll('.MuiIconButton-root, .paper-icon-button-light');
        if (!controls.length) controls = bar.querySelectorAll('button, a');
        let best = null, bestLeft = null;
        controls.forEach(el => {
            if (el.id === 'netflix-bell') return;
            const q = el.getBoundingClientRect();
            if (!q.width || !q.height || q.left <= vw / 2) return;
            if (bestLeft === null || q.left < bestLeft) { bestLeft = q.left; best = el; }
        });
        return best;
    };

    // Which bar should host the bell right now.
    //  - legacy visible header (<=10.11 and legacy pages)
    //  - during playback: the video OSD header ONLY (never the app bar, which stays
    //    mounted behind the video). When the controls are auto-hidden we return null
    //    so the bell simply stays inside the hidden OSD and rides along with it.
    //  - otherwise: the main app bar.
    const findBellHost = () => {
        const legacy = findVisibleLegacyHeader();
        if (legacy) return { kind: 'legacy', container: legacy, anchor: null };
        const osds = Array.from(document.querySelectorAll('.osdHeader'));
        if (osds.length) {
            const osd = osds.find(isVisible);
            if (!osd) return null;
            const a = findRightIconAnchor(osd);
            return a ? { kind: 'osd', anchor: a } : null;
        }
        const appBar = document.querySelector('.MuiAppBar-root');
        if (isVisible(appBar)) {
            const a = findRightIconAnchor(appBar);
            if (a) return { kind: 'appbar', anchor: a };
        }
        return null;
    };

    const currentHostKind = (bell) => {
        if (!bell || !bell.isConnected) return null;
        if (bell.closest('.osdHeader')) return 'osd';
        if (bell.closest('.MuiAppBar-root')) return 'appbar';
        return 'legacy';
    };

    const isAdminRoute = () => {
        // The query is left out: searching for "metadata" or "dashboard" is not an admin page.
        const route = (location.hash.split('?')[0] + ' ' + location.pathname).toLowerCase();
        // The metadata manager is a TOP-LEVEL route in 12, not a child of /dashboard —
        // verified in the web bundle's route table, where it is rendered right after
        // the "admin-dashboard-link" entry of the admin menu. It was the only admin
        // page the bell still installed on.
        return route.indexOf('dashboard') !== -1
            || route.indexOf('metadata') !== -1
            || route.indexOf('configurationpage') !== -1;
    };

    // The pages for someone not signed in: the list Jellyfin's own app bar uses to drop its
    // buttons (PUBLIC_PATHS in the 12 web client's router).
    const PUBLIC_ROUTES = ['/addserver', '/selectserver', '/login', '/forgotpassword', '/forgotpasswordpin',
        '/wizardremoteaccess', '/wizardfinish', '/wizardlibrary', '/wizardsettings', '/wizardstart', '/wizarduser'];
    const isPublicRoute = () => PUBLIC_ROUTES.indexOf(location.hash.replace(/^#!?/, '').split('?')[0].toLowerCase()) !== -1;

    const installBell = () => {
        const existing = document.getElementById('netflix-bell');

        // No bell on admin pages — on <=10.11 this is implicit (.headerRight is absent from
        // the admin area) — nor on a public page, nor without a signed-in user. The app bar
        // keeps its right-hand box mounted on the login page and only takes its own buttons
        // out of it, so the bell a signed-in page had placed there stayed behind: alone on
        // the login screen after a sign-out or an expired session (seen on a 12.1 server).
        if (isAdminRoute() || isPublicRoute() || !getUserId()) {
            if (existing) existing.remove();
            const openDrop = document.getElementById('notification-dropdown');
            if (openDrop && openDrop.style.display === 'flex') closeDropdown();
            return;
        }

        // Cheap early-exit — this runs on every observer tick, so it must not force
        // layout when there's nothing to do. Only an app-bar <-> player-OSD swap
        // requires a real re-install; the anchor scan below (getBoundingClientRect)
        // is skipped otherwise.
        if (existing && existing.isConnected) {
            const inPlayer = !!document.querySelector('.osdHeader');
            const kind = currentHostKind(existing);
            if (inPlayer ? kind === 'osd' : kind !== 'osd') return;
        }

        const host = findBellHost();
        // Nothing to host it right now (e.g. player controls auto-hidden): leave the
        // bell exactly where it is — inside the hidden bar it hides along with it.
        if (!host) return;
        // Already sitting in the right bar: nothing to do.
        if (existing && currentHostKind(existing) === host.kind) return;
        if (existing) existing.remove();

        injectStyles();
        const bellBtn = document.createElement('button');
        bellBtn.id = 'netflix-bell';
        bellBtn.type = 'button';
        bellBtn.setAttribute('aria-label', T.bellLabel);
        bellBtn.setAttribute('aria-haspopup', 'dialog');
        bellBtn.setAttribute('aria-expanded', 'false');
        bellBtn.onclick = (e) => {
            e.preventDefault(); e.stopPropagation(); toggleDropdown();
            // Opened from the keyboard (a click with no pointer): the focus goes into the panel.
            const drop = document.getElementById('notification-dropdown');
            const first = e.detail === 0 && !isTvLayout() && drop && drop.style.display === 'flex' ? drop.querySelector('.hero-section, .dropdown-item') : null;
            if (first) first.focus();
        };
        // A theme that already marks a focused header button (ElegantFin's white disc) raises its
        // z-index above 0, a property that is not animated: read it on focus and leave the outline to the
        // theme, so the bell looks like its neighbours.
        bellBtn.addEventListener('focus', () => bellBtn.classList.toggle('ns-themed-focus', (parseInt(getComputedStyle(bellBtn).zIndex, 10) || 0) > 0));

        if (host.kind === 'legacy') {
            bellBtn.className = 'paper-icon-button-light headerButton headerButtonRight';
            bellBtn.innerHTML = '<span class="material-icons notifications"></span>';
            host.container.prepend(bellBtn);
        } else {
            // Inserted INTO the bar, like the legacy path — the bell then flows with
            // the other icons: native alignment, no positioning math, and it shows or
            // hides exactly when its bar does (including the player's auto-hiding
            // OSD). Copy the neighbouring icon button's classes so MUI styles and
            // sizes it identically (emotion class names are hashed, so they can't be
            // hardcoded), and let those dimensions win over our own 35px rule.
            bellBtn.className = host.anchor.className;
            bellBtn.style.width = 'auto';
            bellBtn.style.height = 'auto';
            // Inline SVG (same glyph as the sidebar swap): React pages may not ship
            // the Material Icons ligature font, an SVG always renders. Reuse the
            // neighbour's SvgIcon classes so MUI sizes the glyph exactly like the
            // other icons — a hardcoded 24px box made the button 48px against their
            // 46px and left the narrow bell glyph looking loosely spaced.
            const refSvg = host.anchor.querySelector('svg');
            const svgCls = refSvg ? (refSvg.getAttribute('class') || '') : '';
            bellBtn.innerHTML = svgCls
                ? '<svg class="' + svgCls + '" viewBox="0 0 24 24" aria-hidden="true" focusable="false"><path d="' + NS_NOTIFICATIONS_PATH + '"/></svg>'
                : '<svg viewBox="0 0 24 24" width="24" height="24" style="fill:currentColor;display:block;" aria-hidden="true"><path d="' + NS_NOTIFICATIONS_PATH + '"/></svg>';
            host.anchor.parentElement.insertBefore(bellBtn, host.anchor);
        }
        loadFromCache();

        // Initial fetch attempt
        fetchData();
    };

    // Swap Jellyfin's default folder icon next to NotifySync in the admin sidebar for a bell.
    // Modern Jellyfin (10.11+) uses Material-UI (React) which renders icons as inline <svg><path>
    // rather than <span class="material-icons">. We rewrite the path data, which is the cleanest
    // way to replace the glyph in place (no extra DOM nodes, no duplicate icons, re-applied
    // automatically by the MutationObserver if React re-renders).
    const NS_NOTIFICATIONS_PATH = 'M12 22c1.1 0 2-.9 2-2h-4c0 1.1.9 2 2 2zm6-6v-5c0-3.07-1.63-5.64-4.5-6.32V4c0-.83-.67-1.5-1.5-1.5s-1.5.67-1.5 1.5v.68C7.64 5.36 6 7.92 6 11v5l-2 2v1h16v-1l-2-2z';
    const installAdminSidebarIcon = () => {
        const links = document.querySelectorAll('a[href*="configurationpage"]');
        for (let i = 0; i < links.length; i++) {
            const link = links[i];
            const href = (link.getAttribute('href') || '').toLowerCase();
            if (href.indexOf('notifysync') < 0) continue;
            // Idempotent check — re-runs cheaply on every MutationObserver tick, only
            // touches the DOM when the path actually differs.
            const path = link.querySelector('svg path');
            if (path && path.getAttribute('d') !== NS_NOTIFICATIONS_PATH) {
                path.setAttribute('d', NS_NOTIFICATIONS_PATH);
                continue;
            }
            // Fallback for older themes that still render <span class="material-icons">…</span>
            const iconSpan = link.querySelector('.material-icons');
            if (iconSpan && iconSpan.textContent.trim() !== 'notifications') {
                iconSpan.textContent = 'notifications';
            }
        }
    };

    let _installThrottle = null;
    const startMainObserver = () => {
        observerInstance = new MutationObserver(() => {
            // Throttle (fixed 50ms window), NOT a trailing debounce. React mounts the
            // bar's icons one by one during boot (search, then cast once a device is
            // detected, then the avatar); a trailing debounce was rearmed by each of
            // them, so the bell only landed ~200ms after the LAST icon and visibly
            // trailed the others. A throttle runs on schedule instead of waiting for
            // silence, so the bell appears alongside them.
            if (_installThrottle) return;
            _installThrottle = setTimeout(() => {
                _installThrottle = null;
                installBell();
                installAdminSidebarIcon();
            }, 50);
        });
        // childList: catches node add/remove (SPA navigation, lazy renders).
        // attributes + attributeFilter[d]: catches in-place SVG path updates when
        // React/MUI re-renders the sidebar icon on resize without replacing the node.
        // Without this, the folder glyph re-appears whenever React patches the existing
        // <svg><path> instead of remounting it.
        observerInstance.observe(document.body, {
            childList: true,
            subtree: true,
            attributes: true,
            attributeFilter: ['d']
        });
        installBell();
        installAdminSidebarIcon();
    };

    // --- NEW: WebSockets Real-Time Sync ---
    let wsDebounceTimeout = null;
    let wsFollowUp1 = null;
    const onWebSocketMessage = (e, msg) => {
        if (!msg || !msg.MessageType) return;

        // Listen to relevant real-time server events
        if (msg.MessageType === "LibraryChanged" || msg.MessageType === "UserDataChanged") {
            // Reset all timers on each event
            if (wsDebounceTimeout) clearTimeout(wsDebounceTimeout);
            if (wsFollowUp1) clearTimeout(wsFollowUp1);

            wsDebounceTimeout = setTimeout(() => {
                retryDelay = 2000;
                fetchData();
                // Jellyfin propagates Played to episodes one-by-one (~15s for a season).
                // Single follow-up at 8s catches stragglers without spamming the server
                // (the next viewshow/visibilitychange will catch any final propagation).
                wsFollowUp1 = setTimeout(() => fetchData(), 8000);
            }, 2000);
        }
    };

    // --- Real-time socket ----------------------------------------------------
    // Jellyfin 12 removed the legacy `api_key` query auth on /socket: the old
    // apiclient's own websocket is REFUSED by the server (observed
    // NS_ERROR_WEBSOCKET_CONNECTION_REFUSED), while the modern SDK connects fine
    // with the `ApiKey` parameter (observed HTTP 101). On <=10.11 the legacy
    // socket opens by itself and feeds window.Events — nothing to do there. A 12
    // client that offers subscribe() is listened to instead (see ensureWs). Only
    // when neither exists, open OUR OWN socket with the accepted parameter and
    // feed the same handler — including the KeepAlive protocol (the server
    // closes clients that don't answer ForceKeepAlive).
    let nsWs = null;
    let nsWsKeepAlive = null;
    const openOwnWebSocket = () => {
        if (nsWs && (nsWs.readyState === WebSocket.CONNECTING || nsWs.readyState === WebSocket.OPEN)) return;
        const token = window.ApiClient && window.ApiClient.accessToken && window.ApiClient.accessToken();
        if (!token) return;
        try {
            const base = (window.ApiClient.serverAddress ? window.ApiClient.serverAddress() : location.origin).replace(/^http/i, 'ws');
            const ws = new WebSocket(base + '/socket?ApiKey=' + encodeURIComponent(token));
            nsWs = ws;
            ws.onmessage = (ev) => {
                let msg = null;
                try { msg = JSON.parse(ev.data); } catch (e) { return; }
                if (!msg) return;
                if (msg.MessageType === 'ForceKeepAlive') {
                    if (nsWsKeepAlive) clearInterval(nsWsKeepAlive);
                    const period = Math.max(5, (msg.Data || 60) / 2) * 1000;
                    nsWsKeepAlive = setInterval(() => {
                        try { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ MessageType: 'KeepAlive' })); } catch (e) { /* dropped */ }
                    }, period);
                    return;
                }
                onWebSocketMessage(null, msg);
            };
            ws.onclose = () => {
                if (nsWsKeepAlive) { clearInterval(nsWsKeepAlive); nsWsKeepAlive = null; }
                if (nsWs === ws) nsWs = null;
                // Reconnection happens via ensureWs() callers (authenticated,
                // visibilitychange, 5-min poll).
            };
        } catch (e) { nsWs = null; }
    };

    // The 12 web client receives server messages on its own socket and hands them out
    // through apiClient.subscribe(). Listen there whenever it exists, and never open a
    // second socket next to it: the server sends a session's messages to ONE socket only,
    // the most recently active (WebSocketController.SendMessage in 12.2), so with ours
    // open, SyncPlay updates and remote commands kept landing on the bell's socket and
    // were lost — the app never learned it had joined a group (seen on a 12.2 server).
    const subscribedClients = new WeakSet();
    const ensureWs = () => {
        try {
            const client = window.ApiClient;
            if (client && typeof client.subscribe === 'function') {
                if (!subscribedClients.has(client)) {
                    subscribedClients.add(client);
                    ['LibraryChanged', 'UserDataChanged'].forEach(type => {
                        client.subscribe([type], (msg) => onWebSocketMessage(null, { MessageType: type, Data: msg && msg.Data }));
                    });
                }
                if (nsWs) nsWs.close();
                return;
            }
            if (client && typeof client.isWebSocketOpen === 'function' && client.isWebSocketOpen()) return;
            openOwnWebSocket();
        } catch (e) { /* non-critical */ }
    };

    const setupEvents = () => {
        if (window.Events && window.ApiClient) {
            // Jellyfin's web client announces every server message as 'message' — the event its
            // own components listen to. The 10.11 client never emits 'websocketmessage': measured
            // on a 10.11.11 server, two messages arrived as 'message' and none under the other
            // name, so the bell only refreshed on navigation, focus or its 5-minute poll. Both
            // are listened to; the handler debounces, so a client emitting both costs one fetch.
            window.Events.on(window.ApiClient, "message", onWebSocketMessage);
            window.Events.on(window.ApiClient, "websocketmessage", onWebSocketMessage);
            ensureWs();

            // Detect Jellyfin user language preference
            detectJellyfinLang();

            // Re-fetch data instantly when user logs in or reconnects
            window.Events.on(window.ApiClient, "authenticated", () => {
                retryDelay = 1000;
                ensureWs();
                detectJellyfinLang();
                fetchData();
            });

        } else {
            setTimeout(setupEvents, 2000);
        }
    };

    document.addEventListener('viewshow', () => {
        retryDelay = 1000;
        detectJellyfinLang();
        fetchData();
    });

    // Background polling every 5 min to catch metadata updates (images, etc.)
    // Also re-ensures the websocket (auto-heal if the connection dropped).
    setInterval(() => { if (!document.hidden && !isFetching) { ensureWs(); fetchData(); } }, 300000);

    // Handle SPA navigation visibility changes
    document.addEventListener("visibilitychange", () => {
        if (!document.hidden) {
            retryDelay = 1000;
            ensureWs();
            detectJellyfinLang();
            fetchData();
        }
    });

    // Keep an open dropdown anchored to the bell when the phone rotates or the
    // window is resized (its position is computed from the bell's bounding rect,
    // which moves with the layout). 'resize' also fires on orientation change.
    window.addEventListener('resize', () => {
        const drop = document.getElementById('notification-dropdown');
        if (drop && drop.style.display === 'flex') positionDropdown(drop);
    });

    // Route changes: re-evaluate the bell and close an open dropdown (standard
    // notification-panel UX). React Router navigates via history.pushState, which
    // fires NEITHER hashchange NOR popstate — no event covers every path, so a
    // cheap 500ms URL watcher is the only deterministic hook. hashchange is kept
    // for the paths that do fire it (back/forward, manual URL edits) to react
    // instantly.
    const onRouteChange = () => {
        installBell();
        // The new page's bar is mounted by React a few frames later; without a short
        // burst of re-checks the bell lands visibly after the other icons.
        [50, 150, 300, 600].forEach(d => setTimeout(installBell, d));
        const drop = document.getElementById('notification-dropdown');
        if (drop && drop.style.display === 'flex') closeDropdown();
    };
    window.addEventListener('hashchange', onRouteChange);
    // URL watcher only — entering/leaving the player mounts/unmounts the OSD header,
    // which the MutationObserver already catches (childList), so no layout polling
    // is needed on top of it.
    let _lastHref = location.href;
    setInterval(() => {
        if (location.href !== _lastHref) { _lastHref = location.href; onRouteChange(); }
    }, 500);

    setupEvents();
    startMainObserver();
})();