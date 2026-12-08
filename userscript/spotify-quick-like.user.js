// ==UserScript==
// @name         Spotify 网页快速喜欢
// @namespace    local.spotify-quick-like
// @version      1.2.0
// @description  点按 Spotify 底部播放栏中的喜欢按钮，并向本地悬浮按钮同步当前曲目。
// @match        https://open.spotify.com/*
// @run-at       document-idle
// @noframes
// @sandbox      DOM
// @grant        GM_info
// @grant        GM_registerMenuCommand
// @grant        GM_unregisterMenuCommand
// ==/UserScript==

(() => {
    'use strict';
    if (location.origin !== 'https://open.spotify.com' || top !== window) return;

    const ENDPOINT = 'ws://127.0.0.1:17890';
    const BAR_SEL = '[data-testid="now-playing-bar"], #now-playing-bar, .now-playing-bar';
    const WIDGET_SEL = '[data-testid="now-playing-widget"]';
    const MARKER_SEL = `[data-testid="player-controls"], .player-controls, [data-testid="control-button-playpause"], ${WIDGET_SEL}`;
    const LIKE_IDS = new Set(['add-button', 'control-button-heart', 'remove-from-liked-songs-button']);
    const LIKE_LABELS = [
        /^(?:add(?: .+)? to|remove(?: .+)? from) (?:your )?liked songs$/i,
        /^(?:save to|remove from) your library$/i,
        /^(?:新增|加入|添加|加到|加進|加进)(?:至|到)?(?:你的)?(?:「|『|“|")?(?:已按讚的歌曲|已按赞的歌曲|已点赞的歌曲|我喜歡的歌曲|我喜欢的歌曲)(?:」|』|”|")?$/,
        /^[從从](?:你的)?(?:「|『|“|")?(?:已按讚的歌曲|已按赞的歌曲|已点赞的歌曲|我喜歡的歌曲|我喜欢的歌曲)(?:」|』|”|")?(?:中)?(?:移除|刪除|删除)$/,
        /(?:좋아요 표시한 곡|내 라이브러리)(?:에 추가|에 저장|에서 삭제|에서 제거)/,
        /(?:お気に入りの曲|マイライブラリ)(?:に追加|に保存|から削除)/,
    ];
    const BADGE_ID = 'spotify-quick-like-status', DISPOSE_EV = 'spotify-quick-like:dispose';

    const prev = document.getElementById(BADGE_ID);
    prev?.dispatchEvent(new Event(DISPOSE_EV));
    prev?.remove();

    const ac = new AbortController(), opt = { signal: ac.signal };
    const host = Object.assign(document.createElement('div'), { id: BADGE_ID });
    Object.assign(host.style, {
        display: 'block', position: 'fixed', zIndex: '1000', pointerEvents: 'none',
        left: 'max(12px, env(safe-area-inset-left, 0px))',
        bottom: 'calc(104px + env(safe-area-inset-bottom, 0px))',
    });
    const btn = Object.assign(document.createElement('button'), { type: 'button', title: '点按重连本地桌面程序' });
    btn.setAttribute('aria-label', '重新连接本地桌面程序');
    btn.setAttribute('aria-describedby', 'quick-like-connection-status');
    Object.assign(btn.style, {
        display: 'block', minHeight: '28px', padding: '5px 10px', border: '1px solid #444f56',
        borderRadius: '999px', backgroundColor: '#161d21', font: '500 12px/1.4 system-ui, sans-serif',
        whiteSpace: 'nowrap', cursor: 'pointer', pointerEvents: 'auto',
    });
    const badge = Object.assign(document.createElement('span'), { id: 'quick-like-connection-status' });
    badge.setAttribute('role', 'status');
    badge.setAttribute('aria-atomic', 'true');
    btn.append(badge);
    host.attachShadow({ mode: 'open' }).append(btn);
    document.body.append(host);

    let ws = null, retryT = 0, fbT = 0, reportT = 0, active = true, warnLogged = false, scope = null, lastMsg = null;

    const showStatus = (t, c) => { badge.textContent = `快赞 · ${t}`; badge.style.color = c; };
    const showConn = () => {
        clearTimeout(fbT); fbT = 0;
        const s = ws?.readyState;
        showStatus(s === 1 ? '已连接' : s === 0 ? '正在连接' : '断开重连', s === 1 ? '#a9efd4' : '#ffd095');
    };

    const playerBars = () => {
        const bars = [...document.querySelectorAll(BAR_SEL)];
        return bars.length ? bars : [...document.querySelectorAll('footer')].filter(f => f.querySelector(MARKER_SEL));
    };

    const cleanTitle = el => (el.textContent.trim() || el.getAttribute('title') || '')
        .replace(/[\s\u0000-\u001f\u007f]+/g, ' ').trim().slice(0, 160).replace(/[\uD800-\uDBFF]$/, '');

    function readTrack(root) {
        const pref = root.querySelector('[data-testid="context-item-info-title"], [data-testid="context-item-link"]');
        const prefA = pref?.closest('a') ?? pref?.querySelector('a');
        const links = [...root.querySelectorAll('a[href*="/track/"], a[href*="/episode/"]')];
        if (prefA) links.unshift(prefA);
        for (const a of links) {
            const m = a.origin === location.origin && a.pathname.match(/^\/(?:intl-[\w-]+\/)?(track|episode)\/([\w-]+)\/?$/);
            const title = m && cleanTitle(a);
            if (title) return { id: `${m[1]}:${m[2]}`, title };
        }
        const title = pref ? cleanTitle(pref) : '';
        return title ? { id: `title:${title}`, title } : null;
    }

    function reportTrack() {
        reportT = 0;
        if (ws?.readyState !== 1) return;
        if (!scope?.isConnected) { watchPlayback(); return; }
        const track = readTrack(scope);
        if (!track) return;
        const msg = JSON.stringify({ event: 'track', ...track });
        if (msg !== lastMsg) { ws.send(msg); lastMsg = msg; }
    }

    const observer = new MutationObserver(() => {
        if (ws?.readyState !== 1) return;
        if (!scope?.isConnected) watchPlayback();
        else { clearTimeout(reportT); reportT = setTimeout(reportTrack, 120); }
    });

    function watchPlayback() {
        const next = playerBars().map(b => b.querySelector(WIDGET_SEL) ?? b).find(b => b.getClientRects().length > 0) ?? null;
        if (next === scope && next?.isConnected) return;
        observer.disconnect();
        clearTimeout(reportT);
        scope = next;
        if (scope) {
            observer.observe(scope, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['href', 'title'] });
            reportTrack();
        } else if (ws?.readyState === 1) {
            observer.observe(document.body, { subtree: true, childList: true });
        }
    }

    function stopWatch() {
        observer.disconnect();
        clearTimeout(reportT);
        reportT = 0; scope = null; lastMsg = null;
    }

    function findLikeButton() {
        let idMatch = null;
        for (const bar of playerBars()) {
            for (const b of bar.querySelectorAll('button[aria-label], button[data-testid]')) {
                if (b.matches(':disabled') || b.closest('a, [role="link"], [inert], [aria-hidden="true"], [aria-disabled="true"]')) continue;
                const label = (b.getAttribute('aria-label') || '').normalize('NFKC').replace(/\s+/g, ' ').trim();
                const byLabel = LIKE_LABELS.some(re => re.test(label));
                const byId = LIKE_IDS.has(b.getAttribute('data-testid'));
                if ((!byLabel && !byId) || (!b.offsetParent && b.getClientRects().length === 0) || getComputedStyle(b).visibility !== 'visible') continue;
                if (byLabel) return b;
                idMatch ??= b;
            }
        }
        return idMatch;
    }

    const isLikeCmd = data => {
        if (typeof data !== 'string') return false;
        const s = data.trim();
        if (s === 'like') return true;
        try { const p = JSON.parse(s); return p === 'like' || p?.cmd === 'like'; } catch { return false; }
    };

    function connect() {
        if (!active || ws) return;
        let sock;
        try { sock = new WebSocket(ENDPOINT); }
        catch (err) {
            if (!warnLogged) { console.warn(`[${GM_info.script.name}] 无法打开本机 WebSocket`, err); warnLogged = true; }
            if (active && !retryT) retryT = setTimeout(() => { retryT = 0; connect(); }, 2000);
            return;
        }
        ws = sock;
        showConn();
        sock.addEventListener('open', () => {
            if (ws !== sock) return;
            warnLogged = false; showConn(); watchPlayback();
        });
        sock.addEventListener('message', e => {
            if (ws !== sock || !isLikeCmd(e.data)) return;
            const b = findLikeButton();
            b?.click();
            showStatus(b ? '已点喜欢' : '未找到按钮', b ? '#a9efd4' : '#ffd095');
            clearTimeout(fbT); fbT = setTimeout(showConn, 1800);
        });
        sock.addEventListener('close', () => {
            if (ws !== sock) return;
            ws = null; stopWatch(); showConn();
            if (active && !retryT) retryT = setTimeout(() => { retryT = 0; connect(); }, 2000);
        });
    }

    function disconnect() {
        clearTimeout(retryT); retryT = 0;
        const sock = ws; ws = null;
        sock?.close(1000);
        stopWatch(); showConn();
    }

    const reconnectNow = () => { if (active) { disconnect(); connect(); } };
    const menuId = GM_registerMenuCommand('重新连接本地桌面程序', reconnectNow);
    btn.addEventListener('click', e => { e.stopPropagation(); reconnectNow(); }, opt);
    host.addEventListener(DISPOSE_EV, () => {
        active = false; disconnect(); ac.abort(); GM_unregisterMenuCommand(menuId); host.remove();
    }, { once: true });
    window.addEventListener('pagehide', () => { active = false; disconnect(); }, opt);
    window.addEventListener('pageshow', () => { if (!active) { active = true; connect(); } }, opt);

    showConn();
    connect();
})();
