(() => {
    'use strict';

    const KINDS = { Video: 'Video', Audio: 'Audio', Subtitles: 'Subtitles' };
    const day = iso => new Date(iso).toLocaleDateString(undefined, { day: 'numeric', month: 'short' });
    const STATUS = {
        Queued: () => 'Report received. The fix starts when nobody is watching this.',
        Working: () => 'Looking for a better version.',
        Downloading: () => 'A replacement is downloading.',
        Fixed: r => `Fixed on ${day(r.Finished)}. Still wrong?`,
        SubtitlesReplaced: r => `New subtitles added on ${day(r.Finished)}. Still wrong?`,
        NeedsOwner: () => "Couldn't be fixed automatically. The server owner has been told.",
        Cancelled: () => 'Cancelled, because the issue was closed in Seerr.'
    };
    const OPEN = ['Queued', 'Working', 'Downloading'];

    const el = (tag, props, ...children) => {
        const node = Object.assign(document.createElement(tag), props);
        node.append(...children);
        return node;
    };

    const api = (path, body) => window.ApiClient.ajax({
        type: body ? 'POST' : 'GET',
        url: window.ApiClient.getUrl(`JellyFixer/${path}`),
        ...(body && { data: JSON.stringify(body), contentType: 'application/json' })
    }).then(r => (r && r.json ? (r.status === 204 ? null : r.json()) : r || null));

    const CSS = `
        .jellyfixer { background: #202020; color: #eee; border: 0; border-radius: .5em; padding: 1.5em; width: min(28em, 90vw); font: inherit; }
        .jellyfixer::backdrop { background: rgba(0, 0, 0, .7); }
        .jellyfixer h2 { margin: 0 0 1em; }
        .jellyfixer fieldset { border: 0; padding: 0; margin: 0 0 1em; }
        .jellyfixer legend { padding: 0; margin-bottom: .5em; }
        .jellyfixer .kind { display: inline-flex; align-items: center; gap: .4em; margin-right: 1.2em; min-height: 2.5em; }
        .jellyfixer textarea { width: 100%; box-sizing: border-box; margin-top: .4em; background: #111; color: inherit; border: 1px solid #777; border-radius: .25em; padding: .5em; font: inherit; }
        .jellyfixer .actions { display: flex; justify-content: flex-end; gap: .5em; margin-top: 1em; }
        .jellyfixer button { padding: .6em 1.2em; border: 0; border-radius: .25em; background: #444; color: #fff; font: inherit; cursor: pointer; }
        .jellyfixer button.send { background: #00749c; }
        .jellyfixer button:disabled { opacity: .5; }
        .jellyfixer :focus-visible { outline: 2px solid #fff; outline-offset: 2px; }`;

    function open(itemId, opener) {
        const body = el('div', {});
        const dialog = el('dialog', { className: 'jellyfixer' }, el('h2', { id: 'jellyfixerTitle', textContent: 'Report a problem' }), body);
        dialog.setAttribute('aria-labelledby', 'jellyfixerTitle');
        dialog.addEventListener('close', () => { dialog.remove(); opener.focus(); });
        // Jellyfin has global keyboard shortcuts that would otherwise react to typing.
        dialog.addEventListener('keydown', e => e.stopPropagation());
        const button = (text, onclick, className = '') => el('button', { type: 'button', textContent: text, className, onclick });
        const message = text => el('p', { textContent: text, role: 'status' });

        const showStatus = report => {
            const actions = el('div', { className: 'actions' }, button('Close', () => dialog.close()));
            if (!OPEN.includes(report.Status)) {
                actions.append(button('Report again', showForm, 'send'));
            }
            body.replaceChildren(message((STATUS[report.Status] || (() => report.Status))(report)), actions);
        };

        const showForm = () => {
            const kinds = el('fieldset', {}, el('legend', { textContent: "What's wrong?" }),
                ...Object.entries(KINDS).map(([value, label]) => el('label', { className: 'kind' },
                    el('input', { type: 'radio', name: 'kind', value, required: true }), label)));
            const note = el('textarea', { rows: 3, maxLength: 500 });
            const error = el('p', { role: 'alert' });
            const send = el('button', { type: 'submit', textContent: 'Send', className: 'send' });
            const form = el('form', {}, kinds, el('label', {}, 'Tell us more (optional)', note), error,
                el('div', { className: 'actions' }, button('Cancel', () => dialog.close()), send));
            form.addEventListener('submit', e => {
                e.preventDefault();
                send.disabled = true;
                error.textContent = '';
                api('Reports', { ItemId: itemId, Kind: new FormData(form).get('kind'), Note: note.value })
                    .then(showStatus)
                    .catch(() => {
                        send.disabled = false;
                        error.textContent = "The report couldn't be sent. Try again in a moment.";
                    });
            });
            body.replaceChildren(form);
            form.querySelector('input').focus();
        };

        body.append(message('Loading…'));
        document.body.append(dialog);
        dialog.showModal();
        api(`Reports/${itemId}`).then(r => (r ? showStatus(r) : showForm())).catch(showForm);
    }

    async function addButton() {
        const itemId = new URLSearchParams(location.hash.split('?')[1]).get('id');
        const row = document.querySelector('#itemDetailPage:not(.hide) .mainDetailButtons');
        if (!itemId || !row || !window.ApiClient) {
            return;
        }

        const current = row.querySelector('.btnJellyFixer');
        if (current && current.dataset.item === itemId) {
            return;
        }

        current?.remove();
        // Placed first and shown later, so a second call during the request below does not add another.
        const button = el('button', { type: 'button', title: 'Report a problem', className: 'button-flat btnJellyFixer detailButton emby-button hide' },
            el('div', { className: 'detailButton-content' }, el('span', { className: 'material-icons detailButton-icon flag' })));
        button.setAttribute('aria-label', 'Report a problem');
        button.querySelector('span').setAttribute('aria-hidden', 'true');
        button.dataset.item = itemId;
        // With several versions of a movie, report the one that is selected.
        button.onclick = () => open(button.closest('#itemDetailPage').querySelector('.selectSource')?.value || itemId, button);
        row.append(button);
        const item = await window.ApiClient.getItem(window.ApiClient.getCurrentUserId(), itemId).catch(() => null);
        if (item && ['Movie', 'Episode'].includes(item.Type) && item.LocationType !== 'Virtual') {
            button.classList.remove('hide');
        }
    }

    document.head.append(el('style', { textContent: CSS }));
    let queued = false;
    new MutationObserver(() => {
        if (!queued) {
            queued = true;
            requestAnimationFrame(() => { queued = false; addButton(); });
        }
    }).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
    window.addEventListener('hashchange', addButton);
})();
