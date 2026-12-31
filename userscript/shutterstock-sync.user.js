// ==UserScript==
// @name         Shutterstock Contributor Sync (WPF Bridge)
// @namespace    https://submit.shutterstock.com/
// @version      1.5.0
// @description  Syncs ALL Shutterstock portfolio tabs AND ALL pages (auto-pagination) in one click to the local ShutterstockUploader WPF app (127.0.0.1:47821).
// @author       Herghys
// @match        https://submit.shutterstock.com/*
// @grant        GM_xmlhttpRequest
// @grant        unsafeWindow
// @connect      127.0.0.1
// @run-at       document-start
// ==/UserScript==

(function () {
    'use strict';

    const PAGE_WIN = typeof unsafeWindow !== 'undefined' ? unsafeWindow : window;

    const BRIDGE_BASE = 'http://127.0.0.1:47821';
    const HEALTH_URL = `${BRIDGE_BASE}/api/health`;
    const SYNC_URL = `${BRIDGE_BASE}/api/sync`;

    const state = {
        online: false,
        lastSync: 'Never',
        lastError: '',
        capturedItems: new Map(), // key -> PortfolioSyncItem
        counts: {},
        collapsed: false,
        syncTimer: null
    };

    // ------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------
    function detectTabFromUrl(url = location.href) {
        const u = String(url).toLowerCase();
        if (u.includes('/not_submitted')) return 'not_submitted';
        if (u.includes('/pending')) return 'pending';
        if (u.includes('/reviewed') || u.includes('/recently_reviewed')) return 'reviewed';
        if (u.includes('/correction')) return 'correction';
        if (u.includes('/catalog') || u.includes('/marketplace')) return 'catalog';
        return 'unknown';
    }

    function normalizeTabState(rawStatus, fallbackTab) {
        const s = String(rawStatus || '').toLowerCase();
        if (s.includes('resubmitted') || s.includes('pending') || s.includes('in review') || s.includes('under review')) return 'pending';
        if (s.includes('correction needed') || s === 'returned') return 'correction';
        if (s.includes('reject') || s.includes('declin')) return 'rejected';
        if (s.includes('approv') || s.includes('accept') || s.includes('publish') || s.includes('live')) return 'accepted';
        if (s.includes('ready to submit') || s.includes('needs attention') || s.includes('draft') || s.includes('not submitted')) return 'not_submitted';
        if (fallbackTab === 'catalog') return 'catalog';
        if (fallbackTab === 'pending') return 'pending';
        if (fallbackTab === 'correction') return 'correction';
        if (fallbackTab === 'not_submitted') return 'not_submitted';
        return fallbackTab || 'unknown';
    }

    function normalizeWorkflowState(rawStatus, tabState) {
        const s = String(rawStatus || '').toLowerCase();
        if (s.includes('resubmitted')) return 'Resubmitted';
        if (s.includes('data licensing')) return 'DataLicensingOnly';
        if (tabState === 'correction' || s.includes('correction needed') || s === 'returned') return 'CorrectionNeeded';
        if (tabState === 'pending' || s.includes('pending') || s.includes('in review') || s.includes('under review')) return 'PendingReview';
        if (tabState === 'rejected' || s.includes('reject') || s.includes('declin') || s.includes('not approved')) return 'Rejected';
        if (tabState === 'accepted' || tabState === 'catalog' || s.includes('approv') || s.includes('accept') || s.includes('publish') || s.includes('live')) return 'Accepted';
        if (s.includes('ready to submit') || s.includes('ready_to_submit')) return 'ReadyToSubmit';
        if (s.includes('needs attention') || s.includes('needs_attention') || tabState === 'not_submitted') return 'NeedsAttention';
        return 'Draft';
    }

    function upsertCapturedItem(item) {
        if (!item) return;
        const fileName = (item.fileName || '').trim();
        const sid = (item.shutterstockId || '').toString().trim();
        if (!fileName && !sid) return;

        // Ignore obviously truncated filename if we already captured the full one for the same id
        const key = sid ? `id:${sid}` : `fn:${fileName.toLowerCase()}`;
        const prev = state.capturedItems.get(key) || {};

        const mergedFileName =
            fileName && (!fileName.includes('...') || !prev.fileName)
                ? fileName
                : (prev.fileName || fileName);

        const mergedTabState = item.tabState || prev.tabState || '';
        const mergedStatusText = item.statusText || prev.statusText || '';
        const workflowState = item.workflowState || normalizeWorkflowState(mergedStatusText, mergedTabState);

        state.capturedItems.set(key, {
            shutterstockId: sid || prev.shutterstockId || '',
            fileName: mergedFileName,
            tabState: mergedTabState,
            workflowState,
            statusText: mergedStatusText,
            rejectionReason: item.rejectionReason || prev.rejectionReason || '',
            mediaType: item.mediaType || prev.mediaType || (location.href.includes('video') ? 'video' : 'photo')
        });
    }

    // ------------------------------------------------------------------------
    // Passive read-only capture from Shutterstock's own JSON responses
    // ------------------------------------------------------------------------
    function inspectJsonObject(obj, hintTab) {
        if (!obj || typeof obj !== 'object') return;

        if (Array.isArray(obj)) {
            for (const entry of obj) inspectJsonObject(entry, hintTab);
            return;
        }

        // Heuristic: Shutterstock portfolio/media records typically have id + filename/original_filename/title + optional status/reason
        const fn = obj.original_filename || obj.originalFilename || obj.filename || obj.file_name || obj.fileName || '';
        const sid = obj.id || obj.media_id || obj.mediaId || obj.asset_id || obj.assetId || '';
        const rawStatus =
            obj.status ||
            obj.review_status ||
            obj.reviewStatus ||
            obj.submission_status ||
            obj.state ||
            '';
        const extractReasonArray = (arr) => {
            if (!Array.isArray(arr)) return '';
            return arr.map(r => {
                if (typeof r === 'string') return r.trim();
                if (!r || typeof r !== 'object') return '';
                const parts = [
                    r.title || r.category || r.type || r.name || '',
                    r.description || r.message || r.reason || r.detail || r.text || ''
                ].map(x => String(x || '').trim()).filter(Boolean);
                return parts.join(': ');
            }).filter(Boolean).join('; ');
        };

        const reason =
            obj.rejection_reason ||
            obj.rejectionReason ||
            obj.correction_reason ||
            obj.correctionReason ||
            obj.review_note ||
            obj.reviewNote ||
            obj.reason ||
            extractReasonArray(obj.rejection_reasons) ||
            extractReasonArray(obj.correction_reasons) ||
            extractReasonArray(obj.corrections) ||
            extractReasonArray(obj.review_notes) ||
            '';

        if (typeof fn === 'string' && fn.match(/\.(jpe?g|png|eps|tiff?|mp4|mov)$/i)) {
            upsertCapturedItem({
                shutterstockId: sid ? String(sid) : '',
                fileName: fn,
                tabState: normalizeTabState(rawStatus, hintTab),
                statusText: typeof rawStatus === 'string' ? rawStatus : '',
                rejectionReason: typeof reason === 'string' ? reason : '',
                mediaType: obj.media_type || obj.mediaType || (fn.match(/\.(mp4|mov)$/i) ? 'video' : 'photo')
            });
        }

        for (const val of Object.values(obj)) {
            if (val && typeof val === 'object') {
                inspectJsonObject(val, hintTab);
            }
        }
    }

    const origFetch = PAGE_WIN.fetch;
    if (origFetch) {
        PAGE_WIN.fetch = async function (...args) {
            const response = await origFetch.apply(this, args);
            try {
                const reqUrl = typeof args[0] === 'string' ? args[0] : (args[0]?.url || '');
                const ct = response.headers.get('content-type') || '';
                if (ct.includes('application/json') && (reqUrl.includes('shutterstock.com') || reqUrl.startsWith('/'))) {
                    response.clone().json().then(data => {
                        inspectJsonObject(data, detectTabFromUrl(location.href));
                        renderWidget();
                    }).catch(() => {});
                }
            } catch (_) {}
            return response;
        };
    }

    const XHRProto = PAGE_WIN.XMLHttpRequest.prototype;
    const origOpen = XHRProto.open;
    const origSend = XHRProto.send;
    XHRProto.open = function (method, url, ...rest) {
        this._ssUrl = url;
        return origOpen.call(this, method, url, ...rest);
    };
    XHRProto.send = function (...args) {
        this.addEventListener('load', () => {
            try {
                const ct = this.getResponseHeader('content-type') || '';
                const urlStr = String(this._ssUrl || '');
                if (ct.includes('application/json') && (urlStr.includes('shutterstock.com') || urlStr.startsWith('/'))) {
                    const data = JSON.parse(this.responseText);
                    inspectJsonObject(data, detectTabFromUrl(location.href));
                    renderWidget();
                }
            } catch (_) {}
        });
        return origSend.apply(this, args);
    };

    // ------------------------------------------------------------------------
    // DOM scraping fallback (reads tab counts + visible cards)
    // ------------------------------------------------------------------------
    function scrapeTabCounts() {
        const counts = {};
        const regex = /(Not submitted|Pending|Recently reviewed|Correction history|Marketplace catalog|All reviewed|Approved|Correction needed|Rejected|Eligible for data licensing only)\s*\((\d+)\)/i;

        // Only inspect navigation tabs/buttons/links so card headings like "Correction needed (1)" never overwrite tab counts
        const candidates = document.querySelectorAll('a, button, [role="tab"]');
        for (const el of candidates) {
            if (el.children.length > 3) continue;
            const text = (el.textContent || '').trim();
            if (text.length > 60) continue;
            const m = text.match(regex);
            if (!m) continue;

            const label = m[1].toLowerCase();
            const value = parseInt(m[2], 10);
            if (Number.isNaN(value)) continue;

            if (label.includes('not submitted')) counts.not_submitted = value;
            else if (label === 'pending') counts.pending = value;
            else if (label.includes('recently reviewed')) counts.recently_reviewed = value;
            else if (label.includes('correction history')) counts.correction_history = value;
            else if (label.includes('catalog')) counts.catalog = value;
            else if (label.includes('all reviewed')) counts.all_reviewed = value;
            else if (label === 'approved') counts.approved = value;
            else if (label.includes('correction needed')) counts.correction_needed = value;
            else if (label === 'rejected') counts.rejected = value;
            else if (label.includes('data licensing')) counts.data_licensing_only = value;
        }

        state.counts = counts;
        return counts;
    }

    function scrapeVisibleCards() {
        const tab = detectTabFromUrl(location.href);
        const fileExtRegex = /[\w\-().… ]+\.(?:jpe?g|png|eps|tiff?|mp4|mov)/i;

        const textNodes = document.querySelectorAll('p, span, div, h3, h4, a');
        for (const el of textNodes) {
            if (el.children.length > 1) continue;
            const visible = (el.textContent || '').trim();
            if (!visible || visible.length > 180) continue;
            if (!fileExtRegex.test(visible)) continue;

            const fullAttr =
                findFullFilenameFromDomOrReact(el, visible) ||
                visible;

            const fileNameRaw = fullAttr.trim();
            // Split "<id> - <filename>" format used on Correction History page (e.g. "4280223099 - Editorial_in...ing-sign.jpg")
            let extractedId = '';
            let fileName = fileNameRaw;
            const idPrefixMatch = fileNameRaw.match(/^(\d{6,})\s*[-–]\s*(.+)$/);
            if (idPrefixMatch) {
                extractedId = idPrefixMatch[1];
                fileName = idPrefixMatch[2].trim();
            }

            // Look inside nearest card/row container for badge text and correction/rejection notes
            const card = el.closest('[class*="card" i], [class*="item" i], [role="listitem"], article, li') || el.parentElement?.parentElement?.parentElement || el.parentElement?.parentElement;
            const cardTextRaw = (card?.innerText || '').trim();
            const cardText = cardTextRaw.toLowerCase();

            let statusText = '';
            let rejectionReason = '';
            if (cardText.includes('resubmitted')) statusText = 'Resubmitted';
            else if (cardText.includes('correction needed')) statusText = 'Correction needed';
            else if (cardText.includes('needs attention')) statusText = 'Needs attention';
            else if (cardText.includes('ready to submit')) statusText = 'Ready to submit';
            else if (cardText.includes('not approved') || cardText.includes('rejected') || cardText.includes('declined')) statusText = 'Rejected';
            else if (cardText.includes('approved') || cardText.includes('accepted') || cardText.includes('published') || cardText.includes('live')) statusText = 'Approved';
            else if (cardText.includes('pending') || cardText.includes('in review')) statusText = 'Pending';

            const reasonEl = card?.querySelector('[class*="reason" i], [class*="error" i], [class*="rejection" i], [class*="correction" i], [data-automation*="reason" i]');
            if (reasonEl) rejectionReason = (reasonEl.textContent || '').trim();

            // On Correction History page, grab lines containing requirement/correction notes
            if (tab === 'correction' && (!rejectionReason || rejectionReason.length < 15)) {
                const lines = cardTextRaw.split('\n').map(l => l.trim()).filter(Boolean);
                const noteLines = lines.filter(l =>
                    l.length > 20 &&
                    !fileExtRegex.test(l) &&
                    !/^\d+\s+keywords?$/i.test(l) &&
                    !/^correction needed/i.test(l) &&
                    !/^view corrections/i.test(l) &&
                    !/^you can view this asset/i.test(l)
                );
                if (noteLines.length > 0) {
                    rejectionReason = noteLines.join(' | ').slice(0, 600);
                }
            }

            // Merge the visible badge/note onto any API-captured record with matching ID or full/truncated filename
            const normVis = fileName.replace(/…/g, '...');
            const ellIdx = normVis.indexOf('...');
            let mergedToExisting = false;
            if ((statusText || rejectionReason) && (extractedId || ellIdx >= 4)) {
                const pref = ellIdx >= 4 ? normVis.slice(0, ellIdx).toLowerCase() : '';
                const suff = ellIdx >= 4 ? normVis.slice(ellIdx + 3).toLowerCase() : '';
                for (const existing of state.capturedItems.values()) {
                    const ef = (existing.fileName || '').toLowerCase();
                    const idMatch = extractedId && existing.shutterstockId && String(existing.shutterstockId) === extractedId;
                    const nameMatch = ellIdx >= 4 && ef.startsWith(pref) && ef.endsWith(suff);
                    if (idMatch || nameMatch) {
                        if (statusText) {
                            existing.statusText = statusText;
                            existing.tabState = normalizeTabState(statusText, tab);
                            existing.workflowState = normalizeWorkflowState(statusText, existing.tabState);
                        }
                        if (rejectionReason) existing.rejectionReason = rejectionReason;
                        mergedToExisting = true;
                    }
                }
            }

            if (!mergedToExisting) {
                upsertCapturedItem({
                    shutterstockId: extractedId,
                    fileName,
                    tabState: normalizeTabState(statusText, tab),
                    statusText,
                    rejectionReason,
                    mediaType: location.href.includes('video') ? 'video' : 'photo'
                });
            }
        }
    }

    function findFullFilenameFromDomOrReact(el, fallbackVisible) {
        const direct =
            el.getAttribute('title') ||
            el.getAttribute('aria-label') ||
            el.closest('[title]')?.getAttribute('title') ||
            el.closest('[aria-label]')?.getAttribute('aria-label');

        if (direct && !direct.includes('...') && !direct.includes('…'))
            return direct.trim();

        const card = el.closest('[class*="card" i], [class*="item" i], [role="listitem"], article') || el.parentElement?.parentElement;
        const imgAlt = card?.querySelector('img[alt]')?.getAttribute('alt');
        if (imgAlt && imgAlt.match(/\.(jpe?g|png|eps|tiff?|mp4|mov)$/i) && !imgAlt.includes('...') && !imgAlt.includes('…'))
            return imgAlt.trim();

        // Inspect React props / fiber on the element or nearby card for the untruncated original filename
        const nodesToCheck = [el, el.parentElement, card].filter(Boolean);
        for (const node of nodesToCheck) {
            const keys = Object.keys(node);
            for (const k of keys) {
                if (!k.startsWith('__reactProps$') && !k.startsWith('__reactFiber$')) continue;
                const found = findFilenameInObject(node[k], 0);
                if (found) return found;
            }
        }

        return direct || fallbackVisible;
    }

    function findFilenameInObject(obj, depth) {
        if (!obj || typeof obj !== 'object' || depth > 5) return '';
        const fn = obj.original_filename || obj.originalFilename || obj.filename || obj.file_name || obj.fileName || obj.title;
        if (typeof fn === 'string' && fn.match(/\.(jpe?g|png|eps|tiff?|mp4|mov)$/i) && !fn.includes('...') && !fn.includes('…'))
            return fn;

        if (obj.memoizedProps) {
            const f = findFilenameInObject(obj.memoizedProps, depth + 1);
            if (f) return f;
        }
        if (obj.item) {
            const f = findFilenameInObject(obj.item, depth + 1);
            if (f) return f;
        }
        if (obj.media) {
            const f = findFilenameInObject(obj.media, depth + 1);
            if (f) return f;
        }
        if (obj.data) {
            const f = findFilenameInObject(obj.data, depth + 1);
            if (f) return f;
        }
        return '';
    }

    function buildPayload() {
        scrapeTabCounts();
        scrapeVisibleCards();

        // Prune stale ghost not_submitted items when Shutterstock explicitly shows Not submitted (0)
        if (state.counts.not_submitted === 0) {
            for (const [k, v] of state.capturedItems.entries()) {
                if (v.tabState === 'not_submitted') {
                    state.capturedItems.delete(k);
                }
            }
        }

        return {
            pageUrl: location.href,
            capturedAt: new Date().toISOString(),
            tab: detectTabFromUrl(location.href),
            counts: state.counts,
            items: Array.from(state.capturedItems.values())
        };
    }

    // ------------------------------------------------------------------------
    // Bridge Communication (localhost WPF app)
    // ------------------------------------------------------------------------
    function checkHealth() {
        GM_xmlhttpRequest({
            method: 'GET',
            url: HEALTH_URL,
            timeout: 2500,
            onload: (res) => {
                state.online = res.status >= 200 && res.status < 300;
                state.lastError = state.online ? '' : `HTTP ${res.status}`;
                renderWidget();
            },
            onerror: () => {
                state.online = false;
                state.lastError = 'WPF app offline';
                renderWidget();
            },
            ontimeout: () => {
                state.online = false;
                state.lastError = 'Timeout';
                renderWidget();
            }
        });
    }

    function syncNow(manual = false) {
        const payload = buildPayload();
        renderWidget();

        GM_xmlhttpRequest({
            method: 'POST',
            url: SYNC_URL,
            headers: { 'Content-Type': 'application/json' },
            data: JSON.stringify(payload),
            timeout: 5000,
            onload: (res) => {
                if (res.status >= 200 && res.status < 300) {
                    state.online = true;
                    state.lastSync = new Date().toLocaleTimeString();
                    state.lastError = '';
                    if (manual) {
                        const btn = document.getElementById('ss-sync-btn');
                        if (btn) {
                            btn.textContent = `Synced (${payload.items.length})`;
                            setTimeout(() => { btn.textContent = 'Sync Tab'; }, 1800);
                        }
                    }
                } else {
                    state.online = false;
                    state.lastError = `HTTP ${res.status}`;
                }
                renderWidget();
            },
            onerror: () => {
                state.online = false;
                state.lastError = 'Start WPF app';
                renderWidget();
            }
        });
    }

    function downloadJson() {
        const payload = buildPayload();
        const blob = new Blob([JSON.stringify(payload, null, 2)], { type: 'application/json' });
        const a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = `shutterstock-portfolio-${payload.tab}-${Date.now()}.json`;
        a.click();
        URL.revokeObjectURL(a.href);
    }

    function scheduleAutoSync() {
        clearTimeout(state.syncTimer);
        state.syncTimer = setTimeout(() => {
            if (location.href.includes('/portfolio')) {
                syncNow(false);
            }
        }, 1200);
    }

    // ------------------------------------------------------------------------
    // Floating UI Widget
    // ------------------------------------------------------------------------
    function ensureWidget() {
        if (document.getElementById('ss-wpf-widget')) return;

        const savedPos = (() => {
            try { return JSON.parse(localStorage.getItem('ss_wpf_widget_pos') || 'null'); } catch (_) { return null; }
        })();

        const wrap = document.createElement('div');
        wrap.id = 'ss-wpf-widget';
        wrap.style.cssText = `
            position: fixed;
            ${savedPos && typeof savedPos.left === 'number' && typeof savedPos.top === 'number'
                ? `left: ${Math.max(8, Math.min(window.innerWidth - 248, savedPos.left))}px; top: ${Math.max(8, Math.min(window.innerHeight - 60, savedPos.top))}px;`
                : 'right: 16px; bottom: 16px;'}
            z-index: 99999;
            font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
            font-size: 12px;
            color: #111827;
            background: #ffffff;
            border: 1px solid #d1d5db;
            border-radius: 10px;
            box-shadow: 0 8px 24px rgba(0,0,0,0.14);
            width: 240px;
            overflow: hidden;
        `;

        wrap.innerHTML = `
            <div id="ss-wpf-header" style="display:flex;align-items:center;justify-content:space-between;padding:8px 10px;background:#111827;color:#fff;cursor:grab;user-select:none;">
                <div style="display:flex;align-items:center;gap:6px;font-weight:600;">
                    <span id="ss-wpf-dot" style="width:8px;height:8px;border-radius:50%;background:#9ca3af;display:inline-block;"></span>
                    <span>Uploader Sync</span>
                </div>
                <span id="ss-wpf-toggle" style="font-size:13px;line-height:1;padding:0 4px;cursor:pointer;opacity:0.85;" title="Collapse / expand">–</span>
            </div>
            <div id="ss-wpf-body" style="padding:10px;">
                <div id="ss-wpf-status" style="font-size:11px;color:#4b5563;margin-bottom:6px;">Checking WPF bridge…</div>
                <div id="ss-wpf-counts" style="display:grid;grid-template-columns:1fr 1fr;gap:4px;margin-bottom:8px;font-size:11px;"></div>
                <div style="display:flex;gap:6px;margin-bottom:6px;">
                    <button id="ss-sync-all-btn" style="flex:1;padding:6px 8px;background:#111827;color:#fff;border:none;border-radius:6px;font-weight:600;cursor:pointer;" title="Automatically visit & sync all 5 portfolio tabs">Sync All</button>
                    <button id="ss-sync-btn" style="flex:1;padding:6px 8px;background:#ee2b24;color:#fff;border:none;border-radius:6px;font-weight:600;cursor:pointer;" title="Sync current tab only">Sync Tab</button>
                    <button id="ss-dl-btn" style="padding:6px 8px;background:#f3f4f6;color:#111827;border:1px solid #d1d5db;border-radius:6px;cursor:pointer;" title="Export JSON">JSON</button>
                </div>
            </div>
        `;

        document.body.appendChild(wrap);

        const header = document.getElementById('ss-wpf-header');
        const toggle = document.getElementById('ss-wpf-toggle');
        toggle.addEventListener('click', (e) => {
            e.stopPropagation();
            state.collapsed = !state.collapsed;
            document.getElementById('ss-wpf-body').style.display = state.collapsed ? 'none' : 'block';
            toggle.textContent = state.collapsed ? '+' : '–';
        });

        // Drag support (remembers position in localStorage)
        let dragging = false;
        let offsetX = 0;
        let offsetY = 0;
        header.addEventListener('mousedown', (e) => {
            if (e.target === toggle) return;
            dragging = true;
            header.style.cursor = 'grabbing';
            const rect = wrap.getBoundingClientRect();
            offsetX = e.clientX - rect.left;
            offsetY = e.clientY - rect.top;
            wrap.style.right = 'auto';
            wrap.style.bottom = 'auto';
            wrap.style.left = `${rect.left}px`;
            wrap.style.top = `${rect.top}px`;
            e.preventDefault();
        });
        window.addEventListener('mousemove', (e) => {
            if (!dragging) return;
            const maxLeft = Math.max(0, window.innerWidth - wrap.offsetWidth - 4);
            const maxTop = Math.max(0, window.innerHeight - header.offsetHeight - 4);
            const left = Math.max(4, Math.min(maxLeft, e.clientX - offsetX));
            const top = Math.max(4, Math.min(maxTop, e.clientY - offsetY));
            wrap.style.left = `${left}px`;
            wrap.style.top = `${top}px`;
        });
        window.addEventListener('mouseup', () => {
            if (!dragging) return;
            dragging = false;
            header.style.cursor = 'grab';
            const rect = wrap.getBoundingClientRect();
            try { localStorage.setItem('ss_wpf_widget_pos', JSON.stringify({ left: Math.round(rect.left), top: Math.round(rect.top) })); } catch (_) {}
        });

        document.getElementById('ss-sync-all-btn').addEventListener('click', () => startSyncAll());
        document.getElementById('ss-sync-btn').addEventListener('click', () => syncNow(true));
        document.getElementById('ss-dl-btn').addEventListener('click', downloadJson);
    }

    function renderWidget() {
        ensureWidget();
        const dot = document.getElementById('ss-wpf-dot');
        const status = document.getElementById('ss-wpf-status');
        const countsDiv = document.getElementById('ss-wpf-counts');
        if (!dot || !status || !countsDiv) return;

        dot.style.background = state.online ? '#10b981' : '#9ca3af';
        status.textContent = state.online
            ? `Connected • Last: ${state.lastSync} • ${state.capturedItems.size} items`
            : `Offline (${state.lastError || 'port 47821'})`;

        const wfCounts = { NeedsAttention: 0, ReadyToSubmit: 0, PendingReview: 0, Accepted: 0, Rejected: 0 };
        for (const it of state.capturedItems.values()) {
            if (wfCounts[it.workflowState] !== undefined) wfCounts[it.workflowState]++;
        }

        const c = state.counts;
        countsDiv.innerHTML = `
            <div>Not sub: <b>${c.not_submitted ?? '—'}</b></div>
            <div>Pending: <b>${c.pending ?? wfCounts.PendingReview}</b></div>
            <div>Approved: <b>${c.approved ?? wfCounts.Accepted}</b></div>
            <div>Rejected: <b>${c.rejected ?? wfCounts.Rejected}</b></div>
            <div>Correction: <b>${c.correction_needed ?? c.correction_history ?? '—'}</b></div>
            <div>Catalog: <b>${c.catalog ?? '—'}</b></div>
        `;
    }

    // ------------------------------------------------------------------------
    // One-click Sync All (walks each real Shutterstock portfolio tab)
    // ------------------------------------------------------------------------
    const SYNC_ALL_URLS = [
        'https://submit.shutterstock.com/portfolio/not_submitted/photo',
        'https://submit.shutterstock.com/portfolio/pending/photo',
        'https://submit.shutterstock.com/portfolio/reviewed/photo',
        'https://submit.shutterstock.com/portfolio/correction_history/photo',
        'https://submit.shutterstock.com/portfolio/catalog/photo'
    ];

    function startSyncAll() {
        const queue = SYNC_ALL_URLS.slice();
        sessionStorage.setItem('ss_wpf_sync_all_queue', JSON.stringify(queue));
        sessionStorage.setItem('ss_wpf_sync_all_origin', location.href);
        sessionStorage.setItem('ss_wpf_sync_all_page', '1');
        runNextSyncAllStep();
    }

    function findNextPageButton() {
        // 1. Standard accessible next-page button/link
        const ariaCandidates = document.querySelectorAll(
            'button[aria-label*="next" i], a[aria-label*="next" i], [data-automation*="next" i]'
        );
        for (const el of ariaCandidates) {
            if (!el.disabled && el.getAttribute('aria-disabled') !== 'true' && el.offsetParent !== null) {
                return el;
            }
        }

        // 2. Fallback: Shutterstock pager "< [1] > of N" (find disabled-free button with › / > near "of N")
        const ofNodes = Array.from(document.querySelectorAll('span, div, p')).filter(el =>
            el.children.length === 0 && /^of\s+\d+$/i.test((el.textContent || '').trim())
        );
        for (const ofEl of ofNodes) {
            const pager = ofEl.parentElement?.parentElement || ofEl.parentElement;
            if (!pager) continue;
            const btns = Array.from(pager.querySelectorAll('button')).filter(b => b.offsetParent !== null);
            if (btns.length >= 2) {
                const nextBtn = btns[btns.length - 1];
                if (!nextBtn.disabled && nextBtn.getAttribute('aria-disabled') !== 'true') {
                    return nextBtn;
                }
            }
        }

        return null;
    }

    function syncCurrentTabPages(queue, onTabDone) {
        const pageNum = parseInt(sessionStorage.getItem('ss_wpf_sync_all_page') || '1', 10) || 1;
        const tabIdx = 5 - queue.length + 1;
        const btn = document.getElementById('ss-sync-all-btn');
        if (btn) btn.textContent = pageNum > 1 ? `Tab ${tabIdx}/5 p${pageNum}…` : `Syncing ${tabIdx}/5…`;

        setTimeout(() => {
            syncNow(false);

            // Auto-advance through all pages (safety cap: 15 pages per tab)
            const nextBtn = pageNum < 15 ? findNextPageButton() : null;
            if (nextBtn) {
                sessionStorage.setItem('ss_wpf_sync_all_page', String(pageNum + 1));
                nextBtn.click();
                setTimeout(() => syncCurrentTabPages(queue, onTabDone), 1800);
            } else {
                sessionStorage.setItem('ss_wpf_sync_all_page', '1');
                onTabDone();
            }
        }, 2200);
    }

    function runNextSyncAllStep() {
        const raw = sessionStorage.getItem('ss_wpf_sync_all_queue');
        if (!raw) return;

        let queue;
        try { queue = JSON.parse(raw); } catch (_) { sessionStorage.removeItem('ss_wpf_sync_all_queue'); return; }

        if (!Array.isArray(queue) || queue.length === 0) {
            sessionStorage.removeItem('ss_wpf_sync_all_queue');
            sessionStorage.removeItem('ss_wpf_sync_all_page');
            const origin = sessionStorage.getItem('ss_wpf_sync_all_origin');
            sessionStorage.removeItem('ss_wpf_sync_all_origin');
            const btn = document.getElementById('ss-sync-all-btn');
            if (btn) {
                btn.textContent = 'All Synced!';
                setTimeout(() => { btn.textContent = 'Sync All'; }, 2500);
            }
            if (origin && location.href !== origin) {
                location.href = origin;
            }
            return;
        }

        const nextUrl = queue[0];
        const nextTab = detectTabFromUrl(nextUrl);
        const curTab = detectTabFromUrl(location.href);

        if (curTab !== nextTab) {
            sessionStorage.setItem('ss_wpf_sync_all_page', '1');
            const tabLink = findTabLinkFor(nextTab);
            if (tabLink) {
                tabLink.click();
                syncCurrentTabPages(queue, () => {
                    queue.shift();
                    sessionStorage.setItem('ss_wpf_sync_all_queue', JSON.stringify(queue));
                    setTimeout(runNextSyncAllStep, 1000);
                });
            } else {
                location.href = nextUrl;
            }
            return;
        }

        syncCurrentTabPages(queue, () => {
            queue.shift();
            sessionStorage.setItem('ss_wpf_sync_all_queue', JSON.stringify(queue));
            setTimeout(runNextSyncAllStep, 1000);
        });
    }

    function findTabLinkFor(tabKey) {
        const keywords = {
            not_submitted: 'not submitted',
            pending: 'pending',
            reviewed: 'recently reviewed',
            correction: 'correction history',
            catalog: 'marketplace catalog'
        };
        const target = keywords[tabKey];
        if (!target) return null;

        const links = document.querySelectorAll('a, button, [role="tab"]');
        for (const el of links) {
            const text = (el.textContent || '').trim().toLowerCase();
            if (text.startsWith(target)) return el;
        }
        return null;
    }

    // Watch SPA navigation / DOM updates once document.body exists
    function bootUi() {
        if (!document.body) {
            document.addEventListener('DOMContentLoaded', bootUi, { once: true });
            return;
        }
        let lastUrl = location.href;
        const observer = new MutationObserver(() => {
            if (location.href !== lastUrl) {
                lastUrl = location.href;
                renderWidget();
            }
        });
        observer.observe(document.body, { childList: true, subtree: true });

        ensureWidget();
        checkHealth();
        setInterval(checkHealth, 30000);

        // Resume Sync All queue if mid-walk after navigation; otherwise sync current tab once on startup
        if (sessionStorage.getItem('ss_wpf_sync_all_queue')) {
            runNextSyncAllStep();
        } else {
            setTimeout(() => {
                if (location.href.includes('/portfolio'))
                    syncNow(false);
            }, 2500);
        }
    }

    bootUi();
})();
