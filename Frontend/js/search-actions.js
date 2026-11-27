(function () {
    'use strict';

    // Stream and Request buttons on the search results of Jellyfin Web (and the apps built on it:
    // Jellyfin Media Player, the Android and iOS apps). Stream opens the title and plays it from
    // the debrid addon, as Gelato always has. Request files it in Seerr as the signed-in user
    // (Gelato's /gelato/requests, which keeps Seerr's API key on the server), and Seerr hands it
    // to Radarr or Sonarr. Titles the library has as files get no buttons: they are downloaded.

    const MARK = 'gelatoActions';
    const STATUS = { UNKNOWN: 1, PENDING: 2, PROCESSING: 3, PARTIAL: 4, AVAILABLE: 5 };
    const AUTOPLAY_KEY = 'gelatoAutoplay';
    // Lookups already answered, by id, so a search typed again or a page revisited shows its
    // buttons at once. Kept briefly: Seerr's state moves on.
    const CACHE_MS = 60000;
    const known = new Map();
    let scanTimer = null;

    function api() { return window.ApiClient; }

    function onSearchPage() {
        return /#\/search\b|search\.html/i.test(window.location.hash || window.location.href);
    }

    function request(type, path, body) {
        const client = api();
        return client.ajax({
            type: type,
            url: client.getUrl(path),
            data: body === undefined ? undefined : JSON.stringify(body),
            contentType: 'application/json',
            dataType: 'json'
        });
    }

    function injectCss() {
        if (document.getElementById('gelato-actions-css')) return;
        const style = document.createElement('style');
        style.id = 'gelato-actions-css';
        style.textContent = `
            .gelato-actions { display: flex; flex-wrap: wrap; gap: .35em; padding: .3em .2em 0; }
            .gelato-actions button {
                flex: 1 1 auto; min-width: 0; padding: .35em .5em; font: inherit; font-size: .8em;
                border: 0; border-radius: .25em; cursor: pointer; white-space: nowrap;
                overflow: hidden; text-overflow: ellipsis;
                background: color-mix(in srgb, currentColor 14%, transparent); color: inherit;
            }
            .gelato-actions button:hover:not([disabled]) { background: color-mix(in srgb, currentColor 26%, transparent); }
            .gelato-actions button.gelato-request { background: #00a4dc; color: #fff; }
            .gelato-actions button.gelato-request:hover:not([disabled]) { filter: brightness(1.1); }
            .gelato-actions button[disabled] { cursor: default; opacity: .65; background: color-mix(in srgb, currentColor 8%, transparent); color: inherit; }
            .gelato-toast {
                position: fixed; left: 50%; bottom: 2em; transform: translateX(-50%); z-index: 100000;
                background: #202020; color: #fff; padding: .8em 1.2em; border-radius: .4em;
                box-shadow: 0 .3em 1em rgba(0,0,0,.4); max-width: 90vw; font-size: .95em;
            }
            .gelato-dialog-backdrop {
                position: fixed; inset: 0; z-index: 99999; background: rgba(0,0,0,.6);
                display: flex; align-items: center; justify-content: center; padding: 1em;
            }
            .gelato-dialog {
                background: #202020; color: #fff; border-radius: .5em; padding: 1.2em 1.4em;
                width: min(26em, 100%); max-height: 80vh; overflow: auto;
            }
            .gelato-dialog h3 { margin: 0 0 .8em; font-size: 1.15em; }
            .gelato-dialog label { display: flex; align-items: center; gap: .6em; padding: .35em 0; }
            .gelato-dialog label.gelato-taken { opacity: .55; }
            .gelato-dialog .gelato-dialog-buttons { display: flex; justify-content: flex-end; gap: .6em; margin-top: 1em; }
            .gelato-dialog button { font: inherit; padding: .5em 1em; border: 0; border-radius: .3em; cursor: pointer; }
            .gelato-dialog button.gelato-primary { background: #00a4dc; color: #fff; }
        `;
        document.head.appendChild(style);
    }

    function toast(text) {
        const el = document.createElement('div');
        el.className = 'gelato-toast';
        el.textContent = text;
        document.body.appendChild(el);
        setTimeout(() => el.remove(), 4500);
    }

    // What the Request button says for Seerr's status of the title.
    function requestState(info) {
        if (info.TmdbId == null) return { label: 'No TMDB id', disabled: true };
        // Seerr couldn't be asked: the button stays, and a request reports what is wrong.
        if (info.Status == null) return { label: '⬇ Request', disabled: false, hint: info.SeerrError };
        switch (info.Status) {
            case STATUS.AVAILABLE: return { label: '✓ Downloaded', disabled: true };
            case STATUS.PENDING: return { label: '⏳ Requested', disabled: true };
            case STATUS.PROCESSING: return { label: '⏳ Downloading', disabled: true };
            case STATUS.PARTIAL:
                return info.MediaType === 'tv'
                    ? { label: '⬇ Request more', disabled: false }
                    : { label: '✓ Downloaded', disabled: true };
            default: return { label: '⬇ Request', disabled: false };
        }
    }

    function stop(e) {
        e.preventDefault();
        e.stopPropagation();
        if (e.stopImmediatePropagation) e.stopImmediatePropagation();
    }

    function addButtons(card, info) {
        if (card.querySelector('.gelato-actions')) return;
        const box = card.querySelector('.cardBox') || card;

        const bar = document.createElement('div');
        bar.className = 'gelato-actions';
        // The card opens the title on any click inside it: keep ours to ourselves.
        ['click', 'mousedown', 'mouseup', 'touchstart', 'keydown'].forEach(t =>
            bar.addEventListener(t, e => e.stopPropagation()));

        const stream = document.createElement('button');
        stream.type = 'button';
        stream.textContent = '▶ Stream';
        stream.title = 'Play it now from your debrid service';
        stream.addEventListener('click', e => { stop(e); streamTitle(card); });

        const req = document.createElement('button');
        req.type = 'button';
        req.className = 'gelato-request';
        const state = requestState(info);
        req.textContent = state.label;
        req.disabled = state.disabled;
        req.title = state.hint || 'Request a download through Seerr';
        req.addEventListener('click', e => { stop(e); requestTitle(card, info, req); });

        bar.appendChild(stream);
        bar.appendChild(req);
        box.appendChild(bar);
    }

    // Opens the title's page and presses its Play button once it shows.
    function streamTitle(card) {
        const id = card.getAttribute('data-id');
        const serverId = card.getAttribute('data-serverid') || (api() && api().serverId());
        try { sessionStorage.setItem(AUTOPLAY_KEY, id); } catch (_) { /* private mode */ }
        window.location.hash = '#/details?id=' + encodeURIComponent(id) +
            (serverId ? '&serverId=' + encodeURIComponent(serverId) : '');
        waitAndPlay(id);
    }

    function waitAndPlay(id) {
        const started = Date.now();
        const timer = setInterval(() => {
            let wanted = null;
            try { wanted = sessionStorage.getItem(AUTOPLAY_KEY); } catch (_) { wanted = id; }
            if (wanted !== id || Date.now() - started > 20000) { clearInterval(timer); return; }
            if (!(window.location.hash || '').includes(id)) return;
            const page = document.querySelector('.itemDetailPage:not(.hide)');
            const play = page && page.querySelector('.btnPlay:not(.hide), .detailButton[data-action="resume"]:not(.hide), .btnResume:not(.hide)');
            if (play && !play.disabled) {
                clearInterval(timer);
                try { sessionStorage.removeItem(AUTOPLAY_KEY); } catch (_) { /* ignore */ }
                play.click();
            }
        }, 300);
    }

    async function requestTitle(card, info, button) {
        let seasons;
        if (info.MediaType === 'tv') {
            seasons = await pickSeasons(card, info);
            if (!seasons) return; // cancelled
        }

        button.disabled = true;
        const before = button.textContent;
        button.textContent = 'Requesting…';
        try {
            const result = await request('POST', 'gelato/requests/' + info.Id, { Seasons: seasons || null });
            toast(result.Message || (result.Ok ? 'Requested.' : 'Not requested.'));
            if (result.Ok) {
                known.delete(String(info.Id).toLowerCase());
                button.textContent = '⏳ Requested';
                return;
            }
        } catch (err) {
            toast('Request failed: ' + (await errorText(err)));
        }
        button.textContent = before;
        button.disabled = false;
    }

    async function errorText(err) {
        try {
            if (err && typeof err.text === 'function') return (await err.text()) || err.statusText || 'error';
        } catch (_) { /* fall through */ }
        return (err && (err.statusText || err.message)) || 'error';
    }

    // Asks which seasons to request; resolves to the numbers, or null when cancelled.
    async function pickSeasons(card, info) {
        let seasons;
        try {
            seasons = await request('GET', 'gelato/requests/' + info.Id + '/seasons');
        } catch (err) {
            toast('Could not load the seasons: ' + (await errorText(err)));
            return null;
        }

        const name = (card.querySelector('.cardText') || {}).textContent || 'Series';
        return new Promise(resolve => {
            const backdrop = document.createElement('div');
            backdrop.className = 'gelato-dialog-backdrop';
            const dialog = document.createElement('div');
            dialog.className = 'gelato-dialog';
            dialog.setAttribute('role', 'dialog');

            const title = document.createElement('h3');
            title.textContent = 'Request ' + name.trim();
            dialog.appendChild(title);

            const boxes = [];
            seasons.forEach(s => {
                const label = document.createElement('label');
                const box = document.createElement('input');
                box.type = 'checkbox';
                box.value = s.SeasonNumber;
                const taken = s.Status >= STATUS.PENDING;
                box.checked = !taken;
                box.disabled = taken;
                if (taken) label.className = 'gelato-taken';
                const text = document.createElement('span');
                const suffix = s.Status === STATUS.AVAILABLE ? ' · downloaded'
                    : s.Status === STATUS.PARTIAL ? ' · partly downloaded'
                    : taken ? ' · requested' : '';
                text.textContent = s.Name + (s.EpisodeCount ? ' (' + s.EpisodeCount + ' episodes)' : '') + suffix;
                label.appendChild(box);
                label.appendChild(text);
                dialog.appendChild(label);
                boxes.push(box);
            });

            const buttons = document.createElement('div');
            buttons.className = 'gelato-dialog-buttons';
            const cancel = document.createElement('button');
            cancel.type = 'button';
            cancel.textContent = 'Cancel';
            const ok = document.createElement('button');
            ok.type = 'button';
            ok.className = 'gelato-primary';
            ok.textContent = 'Request';
            buttons.appendChild(cancel);
            buttons.appendChild(ok);
            dialog.appendChild(buttons);

            const close = value => { backdrop.remove(); resolve(value); };
            cancel.addEventListener('click', () => close(null));
            backdrop.addEventListener('click', e => { if (e.target === backdrop) close(null); });
            ok.addEventListener('click', () => {
                const chosen = boxes.filter(b => b.checked && !b.disabled).map(b => Number(b.value));
                if (chosen.length === 0) { toast('Pick at least one season.'); return; }
                close(chosen);
            });

            backdrop.appendChild(dialog);
            document.body.appendChild(backdrop);
            ok.focus();
        });
    }

    function cardId(card) {
        return (card.getAttribute('data-id') || '').replace(/-/g, '').toLowerCase();
    }

    function cached(id) {
        const hit = known.get(id);
        return hit && Date.now() - hit.at < CACHE_MS ? hit : null;
    }

    // Puts the buttons on a card from its lookup answer (null: not a title of ours).
    function render(card, info) {
        card.dataset[MARK] = 'done';
        // Only Gelato's stream copies: a downloaded file is the title already.
        if (info && info.IsStreamCopy && !info.IsDownloaded) { addButtons(card, info); return true; }
        return false;
    }

    async function scan() {
        if (!onSearchPage() || !api()) return;
        const cards = Array.from(document.querySelectorAll('.page:not(.hide) .card[data-id]'))
            .filter(c => !c.dataset[MARK] && /^(Movie|Series)$/.test(c.getAttribute('data-type') || ''));
        if (cards.length === 0) return;

        // Answered before: at once, without asking the server.
        const ask = [];
        cards.forEach(card => {
            const hit = cached(cardId(card));
            if (hit) render(card, hit.info);
            else { card.dataset[MARK] = 'pending'; ask.push(card); }
        });
        if (ask.length === 0) return;

        const started = performance.now();
        let infos;
        try {
            infos = await request('POST', 'gelato/requests/lookup', { Ids: ask.map(c => c.getAttribute('data-id')) });
        } catch (err) {
            ask.forEach(c => { delete c.dataset[MARK]; });
            console.warn('[Gelato] search buttons: lookup failed:', await errorText(err));
            return;
        }

        const now = Date.now();
        const byId = new Map(infos.map(i => [i.Id, i]));
        let added = 0;
        ask.forEach(card => {
            const info = byId.get(cardId(card)) || null;
            known.set(cardId(card), { at: now, info: info });
            if (render(card, info)) added++;
        });
        const seerrError = infos.find(i => i.SeerrError);
        console.info('[Gelato] search buttons: ' + ask.length + ' cards looked up in ' +
            Math.round(performance.now() - started) + ' ms, ' + infos.length + ' known titles, ' + added +
            ' with buttons' + (seerrError ? '; ' + seerrError.SeerrError : ''));
    }

    function scheduleScan() {
        clearTimeout(scanTimer);
        // Short: the cards of one search arrive together, and the buttons should follow them.
        scanTimer = setTimeout(scan, 40);
    }

    console.info('[Gelato] search buttons loaded');
    injectCss();
    new MutationObserver(scheduleScan).observe(document.body, { childList: true, subtree: true });
    window.addEventListener('hashchange', scheduleScan);
    scheduleScan();
})();
