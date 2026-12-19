(() => {
    const state = {
        workspace: null,
        activeChannel: null,
        messages: [],
        hasMore: false,
        nextBeforeSentAt: null,
        nextBeforeId: null,
        replyTo: null,          // message being replied to
        users: new Map(),       // userName (lowercase) -> user, for @mentions
        online: new Set(),      // user ids with the app open
        connection: null,
        typingTimer: null,
        avatars: new Map(),
        emojis: new Map(),      // name -> url (global + my servers)
        pickerFor: null         // message id whose reaction picker is open
    };
    const QUICK_REACTIONS = ['👍', '❤️', '😂', '😮', '😢', '🔥', '🎉', '👀'];
    const GROUP_GAP_MS = 5 * 60 * 1000;

    const $ = (id) => document.getElementById(id);
    const IMAGE_ONLY = '\u{1F4F7}'; // must match ChatApiEndpoints.ImageOnlyContent
    const GIPHY_URL = /^https:\/\/media\d*\.giphy\.com\/\S+$/;
    const MEDIA_TYPE = /^(image|video|audio)\//;

    // Text to show for a message: DMs may hold E2E ciphertext, decrypted (and cached) in the background.
    const txt = (m) => E2E.isSealed(m.content) ? E2E.peek(m.content) : m.content;
    const dmPeer = (ch) => ch?.channelType === 'dm' ? state.users.get((ch.topic || '').replace(/^@/, '').toLowerCase()) : null;

    // Encrypts DM text when both sides have keys. "/chat" stays readable so BulbsBot can answer it.
    async function sealFor(ch, text) {
        const peer = dmPeer(ch);
        if (!peer || text.startsWith('/chat')) return text;
        const sealed = await E2E.encryptFor(peer.id, text);
        if (sealed && sealed.length > 4000) throw new Error('Too long for an encrypted message (about 2,800 characters max).');
        return sealed ?? text;
    }

    async function e2eStatus(ch) {
        if (!E2E.ready()) return '🔓 Not encrypted: sign out and back in to turn on encryption';
        const peer = dmPeer(ch);
        if (!peer) return '🔓 Not encrypted';
        return await E2E.peerKey(peer.id).catch(() => null) ? '🔒 End-to-end encrypted' : `🔓 Not encrypted until ${ch.name} signs in again`;
    }

    // crypto.randomUUID only exists on HTTPS/localhost; plain http://LAN-IP needs this fallback.
    const uuid = () => crypto.randomUUID?.() ??
        ([1e7] + -1e3 + -4e3 + -8e3 + -1e11).replace(/[018]/g, c =>
            (c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> c / 4).toString(16));

    const els = {
        sidebar: $('sidebar'),
        sidebarBackdrop: $('sidebarBackdrop'),
        openSidebarBtn: $('openSidebarBtn'),
        closeSidebarBtn: $('closeSidebarBtn'),
        workspaceList: $('workspaceList'),
        currentUserName: $('currentUserName'),
        avatarBtn: $('avatarBtn'),
        avatarInput: $('avatarInput'),
        myAvatar: $('myAvatar'),
        currentUserRegion: $('currentUserRegion'),
        activeChannelName: $('activeChannelName'),
        activeChannelTopic: $('activeChannelTopic'),
        connDot: $('connDot'),
        connStatus: $('connStatus'),
        messagesWrap: $('messagesWrap'),
        messagesList: $('messagesList'),
        loadMoreRow: $('loadMoreRow'),
        loadMoreBtn: $('loadMoreBtn'),
        typingIndicator: $('typingIndicator'),
        composerForm: $('composerForm'),
        messageInput: $('messageInput'),
        sendBtn: $('sendBtn'),
        attachBtn: $('attachBtn'),
        attachInput: $('attachInput'),
        gifBtn: $('gifBtn'),
        closeChatBtn: $('closeChatBtn'),
        jumpBtn: $('jumpBtn'),
        replyBar: $('replyBar'),
        replyText: $('replyText'),
        toast: $('toast'),
        newServerDialog: $('newServerDialog'),
        newServerForm: $('newServerForm'),
        newChannelDialog: $('newChannelDialog'),
        newChannelForm: $('newChannelForm'),
        newDmDialog: $('newDmDialog'),
        newDmForm: $('newDmForm'),
        dmUserSelect: $('dmUserSelect'),
        searchForm: $('searchForm'),
        searchInput: $('searchInput'),
        searchResults: $('searchResults'),
        editMessageDialog: $('editMessageDialog'),
        editMessageForm: $('editMessageForm')
    };

    function showToast(text) {
        els.toast.textContent = text;
        els.toast.hidden = false;
        clearTimeout(showToast._t);
        showToast._t = setTimeout(() => { els.toast.hidden = true; }, 3500);
    }

    async function api(url, options = {}) {
        const res = await fetch(url, {
            headers: { 'Content-Type': 'application/json', ...(options.headers || {}) },
            ...options
        });
        if (!res.ok) {
            let msg = `Request failed (${res.status})`;
            try {
                const body = await res.json();
                if (body?.error) msg = body.error;
            } catch { /* ignore */ }
            throw new Error(msg);
        }
        // Ok() with no body is common (join/leave/read); res.json() would throw on it.
        const text = await res.text();
        return text ? JSON.parse(text) : null;
    }

    function toggleSidebar(open) {
        els.sidebar.classList.toggle('open', open);
        els.sidebarBackdrop.hidden = !open;
        els.openSidebarBtn?.setAttribute('aria-expanded', String(open));
    }

    function escapeHtml(str) {
        const div = document.createElement('div');
        div.textContent = str ?? '';
        return div.innerHTML;
    }

    function avatarHtml(userId, name) {
        const url = state.avatars.get(userId);
        if (url) return `<img class="avatar" src="${escapeHtml(url)}" alt="" loading="lazy">`;
        const initial = (name || '?').trim().charAt(0).toUpperCase() || '?';
        return `<span class="avatar" aria-hidden="true">${escapeHtml(initial)}</span>`;
    }

    async function loadUsers() {
        const users = await api('/api/users');
        for (const u of users) {
            state.avatars.set(u.id, u.avatarUrl || null);
            state.users.set(u.userName.toLowerCase(), u);
        }
        return users;
    }

    // Escaped text with :custom_emoji: names turned into images.
    // Escaped text with links, :custom_emoji: images and @mentions. Order matters: links first so
    // emoji/mention markup never lands inside an href.
    function renderText(str) {
        const parts = escapeHtml(str).split(/(https?:\/\/[^\s<"']+[^\s<"'.,;:!?)\]])/g);
        return parts.map((part, i) => i % 2
            ? `<a href="${part}" target="_blank" rel="noopener noreferrer">${part}</a>`
            : part
                .replace(/:([a-z0-9_]{2,32}):/g, (m, name) => {
                    const url = state.emojis.get(name);
                    return url ? `<img class="emoji" src="${escapeHtml(url)}" alt=":${name}:" title=":${name}:">` : m;
                })
                .replace(/(^|[^\w@])@([A-Za-z0-9_.-]{2,50})/g, (m, pre, name) =>
                    state.users.has(name.toLowerCase()) || name.toLowerCase() === myUserName() ? `${pre}<span class="mention">@${name}</span>` : m)
        ).join('');
    }

    const myUserName = () => (state.workspace?.currentUser?.userName || '').toLowerCase();
    const mentionsMe = (text) => !!myUserName() && new RegExp(`(^|[^\\w@])@${myUserName().replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\b`, 'i').test(text);

    function dayLabel(iso) {
        const d = new Date(iso), today = new Date();
        const yesterday = new Date(); yesterday.setDate(today.getDate() - 1);
        if (d.toDateString() === today.toDateString()) return 'Today';
        if (d.toDateString() === yesterday.toDateString()) return 'Yesterday';
        return d.toLocaleDateString([], { weekday: 'long', day: 'numeric', month: 'long', year: d.getFullYear() === today.getFullYear() ? undefined : 'numeric' });
    }

    const isNearBottom = () => els.messagesWrap.scrollHeight - els.messagesWrap.scrollTop - els.messagesWrap.clientHeight < 120;

    function serverOfChannel(channelId) {
        return state.workspace?.servers.find(s => s.channels.some(c => c.id === channelId)) || null;
    }

    function canManage(server) {
        return state.workspace?.isGlobalAdmin || server?.myRole === 'owner' || server?.myRole === 'admin';
    }

    const maxUploadBytes = () => (state.workspace?.maxUploadMb || 2) * 1024 * 1024;

    async function upload(url, fd) {
        const res = await fetch(url, { method: 'POST', body: fd });
        const body = await res.json().catch(() => ({}));
        if (!res.ok) throw new Error(body.error || `Upload failed (${res.status})`);
        return body;
    }

    function formatTime(iso) {
        if (!iso) return '';
        const d = new Date(iso);
        return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    }

    function sortMessagesChronologically(list) {
        return list.sort((a, b) => {
            const ta = new Date(a.clientSentAt).getTime();
            const tb = new Date(b.clientSentAt).getTime();
            if (ta !== tb) return ta - tb;
            return a.id.localeCompare(b.id);
        });
    }

    function upsertMessage(msg) {
        const idx = state.messages.findIndex(m => m.id === msg.id);
        if (idx >= 0) {
            // edits come back without attachments/reactions; keep the ones we have
            if (!msg.attachments?.length) msg.attachments = state.messages[idx].attachments;
            if (!msg.reactions?.length) msg.reactions = state.messages[idx].reactions;
            state.messages[idx] = msg;
        } else {
            state.messages.push(msg);
        }
        sortMessagesChronologically(state.messages);
    }

    function renderMessages(scrollToBottom = false) {
        const myId = state.workspace?.currentUser?.id;
        els.loadMoreRow.hidden = !state.hasMore;

        if (!state.messages.length) {
            els.messagesList.innerHTML = '<p class="muted">No messages yet. Say hello!</p>';
            return;
        }

        const canMod = canManage(serverOfChannel(state.activeChannel?.id)) || state.workspace?.isGlobalAdmin;
        // Re-rendering replaces the list; keep the existing <video>/<audio> nodes so playback isn't cut off.
        const players = new Map([...els.messagesList.querySelectorAll('video,audio')].map(v => [v.dataset.key, v]));
        els.messagesList.innerHTML = state.messages.map((m, i) => {
            const isOwn = m.senderId === myId;
            const prev = state.messages[i - 1];
            const newDay = !prev || new Date(prev.clientSentAt).toDateString() !== new Date(m.clientSentAt).toDateString();
            const cont = !newDay && prev.senderId === m.senderId && !m.replyToMessageId &&
                new Date(m.clientSentAt) - new Date(prev.clientSentAt) < GROUP_GAP_MS;
            const divider = newDay ? `<div class="day-divider" role="separator">${escapeHtml(dayLabel(m.clientSentAt))}</div>` : '';
            const editedTag = m.editedAt ? '<span class="msg-edited">(edited)</span>' : '';
            const actions = `<div class="msg-actions">
                       <button type="button" class="tiny-btn" data-react-open="${m.id}" title="React" aria-label="React">😀</button>
                       <button type="button" class="tiny-btn" data-reply="${m.id}">Reply</button>
                       ${isOwn ? `<button type="button" class="tiny-btn" data-edit="${m.id}">Edit</button>` : ''}
                       <button type="button" class="tiny-btn" data-hide="${m.id}">Delete for me</button>
                       ${isOwn || canMod ? `<button type="button" class="tiny-btn danger" data-delete="${m.id}">Delete for everyone</button>` : ''}
                   </div>`;
            const picker = state.pickerFor === m.id ? `<div class="react-picker" role="menu">
                       ${QUICK_REACTIONS.map(e => `<button type="button" data-react="${e}" data-msg="${m.id}">${e}</button>`).join('')}
                       ${[...state.emojis].map(([n, u]) => `<button type="button" data-react=":${n}:" data-msg="${m.id}" title=":${n}:"><img class="emoji" src="${escapeHtml(u)}" alt=":${n}:"></button>`).join('')}
                   </div>` : '';
            const reactions = (m.reactions || []).length ? `<div class="reactions">${m.reactions.map(r =>
                `<button type="button" class="reaction ${r.userIds.includes(myId) ? 'mine' : ''}" data-react="${escapeHtml(r.emoji)}" data-msg="${m.id}">${renderText(r.emoji)} ${r.userIds.length}</button>`).join('')}</div>` : '';
            const text = txt(m);
            const images = (m.attachments || []).map(a => {
                const u = escapeHtml(a.url), key = `${m.id}|${u}`;
                return a.contentType?.startsWith('image/') ? `<a href="${u}" target="_blank" rel="noopener"><img class="msg-image" src="${u}" alt="${escapeHtml(a.fileName)}" loading="lazy"></a>`
                    : a.contentType?.startsWith('video/') ? `<video class="msg-image" src="${u}" data-key="${key}" controls playsinline preload="metadata"></video>`
                    : a.contentType?.startsWith('audio/') ? `<audio class="msg-audio" src="${u}" data-key="${key}" controls preload="none"></audio>` : '';
            }).join('');
            const gif = GIPHY_URL.test(text) ? `<img class="msg-image" src="${escapeHtml(text)}" alt="GIF" loading="lazy">` : '';
            const body = gif || (images && m.content === IMAGE_ONLY) ? gif : `<div class="msg-body">${renderText(text)}</div>`;
            const parent = m.replyToMessageId && state.messages.find(p => p.id === m.replyToMessageId);
            const replyHint = parent ? `<div class="msg-reply" data-jump-to="${parent.id}">↪ ${escapeHtml(parent.senderDisplayName)}: ${escapeHtml(txt(parent).slice(0, 80))}</div>`
                : m.replyToMessageId ? '<div class="msg-reply">↪ an earlier message</div>' : '';
            const meta = cont ? '' : `<div class="msg-meta">
                        <span class="msg-sender">${escapeHtml(m.senderDisplayName)}</span>
                        <span class="msg-time">${formatTime(m.clientSentAt)}${editedTag}</span>
                    </div>`;
            return `${divider}<article class="msg-card ${isOwn ? 'own' : ''} ${cont ? 'cont' : ''} ${!isOwn && mentionsMe(text) ? 'mentions-me' : ''}" data-msg-id="${m.id}" title="${cont ? formatTime(m.clientSentAt) : ''}">
                ${cont ? '<span class="avatar-spacer"></span>' : avatarHtml(m.senderId, m.senderDisplayName)}
                <div class="msg-main">
                    ${replyHint}
                    ${meta}
                    ${body}
                    ${cont && m.editedAt ? editedTag : ''}
                    ${images}
                    ${reactions}
                </div>
                ${actions}
                ${picker}
            </article>`;
        }).join('');
        for (const v of els.messagesList.querySelectorAll('video,audio')) {
            const old = players.get(v.dataset.key);
            if (old) v.replaceWith(old);
        }

        if (scrollToBottom) {
            els.messagesWrap.scrollTop = els.messagesWrap.scrollHeight;
            els.jumpBtn.hidden = true;
        }
    }

    const unreadPill = (n) => n > 0 ? `<span class="unread-pill">${n > 99 ? '99+' : n}</span>` : '';

    function updateTitle() {
        const ws = state.workspace;
        const total = ws ? [...ws.servers.flatMap(s => s.channels), ...ws.directMessages].reduce((t, c) => t + (c.unreadCount || 0), 0) : 0;
        document.title = total ? `(${total > 99 ? '99+' : total}) BulbsChat` : 'BulbsChat';
    }

    function renderWorkspace() {
        const ws = state.workspace;
        if (!ws) return;
        updateTitle();
        $('currentUserStatus').textContent = ws.currentUser.statusText || '';

        els.currentUserName.textContent = ws.currentUser.displayName;
        state.avatars.set(ws.currentUser.id, ws.currentUser.avatarUrl || null);
        els.myAvatar.outerHTML = avatarHtml(ws.currentUser.id, ws.currentUser.displayName).replace('class="avatar"', 'class="avatar" id="myAvatar"');
        els.myAvatar = $('myAvatar');
        els.currentUserRegion.textContent = `@${ws.currentUser.userName} · ${ws.currentUser.homeRegion}`;
        state.emojis = new Map((ws.emojis || []).map(e => [e.name, e.url]));
        $('openAdminBtn').hidden = !ws.isGlobalAdmin;
        els.gifBtn.hidden = !ws.gifsEnabled;

        let html = '';
        for (const srv of ws.servers) {
            const leaveBtn = srv.myRole !== 'owner'
                ? `<button type="button" class="tiny-btn" data-leave-server="${srv.id}" title="Leave server">Leave</button>`
                : '';
            html += `<div class="section-group">
                <div class="section-header">
                    <span>${srv.iconUrl ? `<img class="server-icon" src="${escapeHtml(srv.iconUrl)}" alt="">` : ''}${escapeHtml(srv.name)} (${srv.regionCode})</span>
                    <div class="section-controls">
                        ${canManage(srv) ? `<button type="button" class="tiny-btn" data-server-settings="${srv.id}" title="Server settings" aria-label="Server settings">⚙</button>` : ''}
                        <button type="button" class="tiny-btn" data-new-channel="${srv.id}" title="New channel">+</button>
                        ${leaveBtn}
                    </div>
                </div>`;
            for (const ch of srv.channels) {
                const active = state.activeChannel?.id === ch.id ? 'active' : '';
                const badge = unreadPill(ch.unreadCount);
                const prefix = ch.channelType === 'announcement' ? '📢' : '#';
                html += `<button type="button" class="channel-item ${active}" data-channel-id="${ch.id}">
                    <span>${prefix} ${escapeHtml(ch.name)}</span>
                    ${badge}
                </button>`;
            }
            html += '</div>';
        }

        html += `<div class="section-group">
            <div class="section-header"><span>Direct Messages</span></div>`;
        if (!ws.directMessages.length) {
            html += '<p class="muted" style="padding:0 0.5rem">No DMs yet.</p>';
        } else {
            for (const dm of ws.directMessages) {
                const active = state.activeChannel?.id === dm.id ? 'active' : '';
                const badge = unreadPill(dm.unreadCount);
                const other = state.users.get((dm.topic || '').replace(/^@/, '').toLowerCase());
                const dot = other ? `<span class="presence ${state.online.has(other.id) ? 'on' : ''}" title="${state.online.has(other.id) ? 'Online' : 'Offline'}"></span>` : '';
                html += `<div class="dm-row"><button type="button" class="channel-item ${active}" data-channel-id="${dm.id}">
                    <span>${dot}@ ${escapeHtml(dm.name)}</span>
                    ${badge}
                </button><button type="button" class="tiny-btn dm-close" data-close-dm="${dm.id}" title="Close chat" aria-label="Close chat with ${escapeHtml(dm.name)}">✕</button></div>`;
            }
        }
        html += '</div>';

        if (ws.discoverableServers.length) {
            html += `<div class="section-group">
                <div class="section-header"><span>Discover Public Servers</span></div>`;
            for (const pub of ws.discoverableServers) {
                html += `<div class="channel-item">
                    <span>${escapeHtml(pub.name)} (${pub.regionCode})</span>
                    <button type="button" class="tiny-btn" data-join-server="${pub.id}">Join</button>
                </div>`;
            }
            html += '</div>';
        }

        els.workspaceList.innerHTML = html;
    }

    function findChannelById(id) {
        if (!state.workspace) return null;
        for (const s of state.workspace.servers) {
            const c = s.channels.find(x => x.id === id);
            if (c) return c;
        }
        return state.workspace.directMessages.find(x => x.id === id) || null;
    }

    let e2eStarted = false, e2eRender;
    async function loadWorkspace(autoSelect = false) {
        state.workspace = await api('/api/workspace');
        if (!e2eStarted) {
            e2eStarted = true;
            const redraw = () => { clearTimeout(e2eRender); e2eRender = setTimeout(() => renderMessages(isNearBottom()), 30); };
            await E2E.init(state.workspace.currentUser.id, api, redraw).catch(err => console.warn('E2E off:', err));
        }
        renderWorkspace();
        if (autoSelect && !state.activeChannel) {
            const first = state.workspace.servers[0]?.channels[0] || state.workspace.directMessages[0];
            if (first) await selectChannel(first.id);
        }
    }

    async function selectChannel(channelId) {
        const ch = findChannelById(channelId);
        if (!ch) return;

        if (state.activeChannel && state.connection?.state === signalR.HubConnectionState.Connected) {
            await state.connection.invoke('LeaveChannel', state.activeChannel.id).catch(() => {});
        }

        state.activeChannel = ch;
        state.messages = [];
        state.hasMore = false;
        state.nextBeforeSentAt = null;
        state.nextBeforeId = null;

        els.activeChannelName.textContent = ch.channelType === 'dm' ? `@ ${ch.name}` : `# ${ch.name}`;
        els.activeChannelTopic.textContent = ch.topic || `${ch.regionCode} region`;
        if (ch.channelType === 'dm') e2eStatus(ch).then(t => { if (state.activeChannel?.id === ch.id) els.activeChannelTopic.textContent = `${ch.topic} · ${t}`; });
        els.messageInput.disabled = false;
        els.sendBtn.disabled = false;
        els.attachBtn.disabled = false;
        els.gifBtn.disabled = false;
        els.closeChatBtn.hidden = false;
        toggleSidebar(false);
        renderWorkspace();

        if (state.connection?.state === signalR.HubConnectionState.Connected) {
            await state.connection.invoke('JoinChannel', ch.id).catch(() => {});
        }

        const page = await api(`/api/channels/${ch.id}/messages?limit=50`);
        state.messages = page.messages;
        sortMessagesChronologically(state.messages);
        state.hasMore = page.hasMore;
        state.nextBeforeSentAt = page.nextBeforeSentAt;
        state.nextBeforeId = page.nextBeforeId;
        renderMessages(true);

        const lastMsg = state.messages.at(-1);
        await markChannelRead(ch.id, lastMsg?.id ?? null);
    }

    async function markChannelRead(channelId, lastReadMessageId) {
        try {
            if (state.connection?.state === signalR.HubConnectionState.Connected) {
                await state.connection.invoke('MarkRead', channelId, lastReadMessageId);
            } else {
                await api(`/api/channels/${channelId}/read`, {
                    method: 'POST',
                    body: JSON.stringify({ lastReadMessageId })
                });
            }
            const ch = findChannelById(channelId);
            if (ch && ch.unreadCount > 0) {
                ch.unreadCount = 0;
                renderWorkspace();
            }
        } catch { /* non-fatal */ }
    }

    async function sendPayload(payload) {
        let result;
        if (state.connection?.state === signalR.HubConnectionState.Connected) {
            result = await state.connection.invoke('SendMessage', payload);
        } else {
            result = await api(`/api/channels/${payload.channelId}/messages`, {
                method: 'POST',
                body: JSON.stringify(payload)
            });
        }

        if (result.wasDuplicate) {
            showToast('That message was already sent.');
        } else {
            upsertMessage(result.message);
            renderMessages(true);
            await markChannelRead(payload.channelId, result.message.id);
        }
        return result;
    }

    async function initSignalR() {
        const conn = new signalR.HubConnectionBuilder()
            .withUrl('/hubs/chat')
            // keep retrying forever (phones sleep, servers redeploy): 1s, 2s, 4s ... capped at 30s
            .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (ctx) => Math.min(30000, 1000 * 2 ** ctx.previousRetryCount) })
            .build();

        conn.on('MessageReceived', async (msg) => {
            if (!state.avatars.has(msg.senderId)) await loadUsers().catch(() => {});
            notifyIfNeeded(msg).catch(() => {});
            if (state.activeChannel?.id === msg.channelId) {
                const mine = msg.senderId === state.workspace?.currentUser?.id;
                const follow = mine || isNearBottom();
                upsertMessage(msg);
                renderMessages(follow);
                if (!follow) els.jumpBtn.hidden = false;
                if (!document.hidden) await markChannelRead(msg.channelId, msg.id);
                else { const ch = findChannelById(msg.channelId); if (ch) { ch.unreadCount += 1; updateTitle(); } }
            } else {
                const ch = findChannelById(msg.channelId);
                if (ch) {
                    ch.unreadCount += 1;
                    renderWorkspace();
                } else {
                    await loadWorkspace(false);
                }
            }
        });

        conn.on('MessageEdited', (msg) => {
            if (state.activeChannel?.id === msg.channelId) {
                upsertMessage(msg);
                renderMessages(false);
            }
        });

        conn.on('PresenceChanged', ({ userId, online }) => {
            if (online) state.online.add(userId); else state.online.delete(userId);
            renderWorkspace();
        });

        conn.on('ReactionsChanged', ({ channelId, messageId, reactions }) => {
            const msg = state.activeChannel?.id === channelId && state.messages.find(m => m.id === messageId);
            if (msg) { msg.reactions = reactions; renderMessages(false); }
        });

        conn.on('MessageDeleted', ({ channelId, messageId }) => {
            if (state.activeChannel?.id === channelId) {
                state.messages = state.messages.filter(m => m.id !== messageId);
                renderMessages(false);
            }
        });

        conn.on('UserTyping', ({ channelId, displayName }) => {
            if (state.activeChannel?.id !== channelId) return;
            els.typingIndicator.textContent = `${displayName} is typing…`;
            clearTimeout(state.typingTimer);
            state.typingTimer = setTimeout(() => { els.typingIndicator.textContent = ''; }, 2000);
        });

        conn.onreconnecting(() => {
            els.connDot.className = 'brand-dot';
            els.connStatus.textContent = 'Reconnecting…';
        });

        conn.onreconnected(async () => {
            state.online = new Set(await api('/api/presence').catch(() => []));
            els.connDot.className = 'brand-dot online';
            els.connStatus.textContent = 'Live';
            if (state.activeChannel) {
                await conn.invoke('JoinChannel', state.activeChannel.id).catch(() => {});
                await selectChannel(state.activeChannel.id);
            }
        });

        conn.onclose(() => {
            els.connDot.className = 'brand-dot offline';
            els.connStatus.textContent = 'Offline';
        });

        await conn.start();
        state.connection = conn;
        els.connDot.className = 'brand-dot online';
        els.connStatus.textContent = 'Live';
        if (state.activeChannel) {
            await conn.invoke('JoinChannel', state.activeChannel.id).catch(() => {});
        }
    }

    // Event Wiring
    els.openSidebarBtn?.addEventListener('click', () => toggleSidebar(true));
    els.closeSidebarBtn?.addEventListener('click', () => toggleSidebar(false));
    els.sidebarBackdrop?.addEventListener('click', () => toggleSidebar(false));

    document.querySelectorAll('dialog [data-close]').forEach(btn => {
        btn.addEventListener('click', () => btn.closest('dialog')?.close());
    });

    $('openNewServerBtn').addEventListener('click', () => els.newServerDialog.showModal());
    $('openNewDmBtn').addEventListener('click', async () => {
        const users = await loadUsers();
        els.dmUserSelect.innerHTML = users.map(u =>
            `<option value="${u.id}">${state.online.has(u.id) ? '● ' : ''}${escapeHtml(u.displayName)} (@${escapeHtml(u.userName)})</option>`
        ).join('');
        els.newDmDialog.showModal();
    });

    els.workspaceList.addEventListener('click', (e) => {
        onWorkspaceClick(e).catch(err => showToast(err.message));
    });

    async function onWorkspaceClick(e) {
        const chBtn = e.target.closest('[data-channel-id]');
        if (chBtn) {
            await selectChannel(chBtn.dataset.channelId);
            return;
        }
        const newChBtn = e.target.closest('[data-new-channel]');
        if (newChBtn) {
            els.newChannelForm.elements.serverId.value = newChBtn.dataset.newChannel;
            els.newChannelDialog.showModal();
            return;
        }
        const joinBtn = e.target.closest('[data-join-server]');
        if (joinBtn) {
            await api(`/api/servers/${joinBtn.dataset.joinServer}/join`, { method: 'POST' });
            showToast('Joined server!');
            await loadWorkspace(false);
            return;
        }
        const settingsBtn = e.target.closest('[data-server-settings]');
        if (settingsBtn) {
            await openServerSettings(settingsBtn.dataset.serverSettings);
            return;
        }
        const leaveBtn = e.target.closest('[data-leave-server]');
        if (leaveBtn) {
            if (!confirm('Leave this server?')) return;
            await api(`/api/servers/${leaveBtn.dataset.leaveServer}/leave`, { method: 'POST' });
            showToast('Left server.');
            clearActiveChannel();
            await loadWorkspace(true);
            return;
        }
        const closeDm = e.target.closest('[data-close-dm]');
        if (closeDm) await closeChat(closeDm.dataset.closeDm);
    }

    function clearActiveChannel() {
        if (state.activeChannel && state.connection?.state === signalR.HubConnectionState.Connected)
            state.connection.invoke('LeaveChannel', state.activeChannel.id).catch(() => {});
        state.activeChannel = null;
        state.messages = [];
        setReply(null);
        els.activeChannelName.textContent = 'Select a channel';
        els.activeChannelTopic.textContent = '';
        els.messagesList.innerHTML = '';
        els.loadMoreRow.hidden = true;
        els.messageInput.disabled = true;
        els.sendBtn.disabled = true;
        els.attachBtn.disabled = true;
        els.gifBtn.disabled = true;
        els.closeChatBtn.hidden = true;
    }

    // Closing a DM hides it from the sidebar until a new message arrives; closing a channel just leaves the view.
    async function closeChat(channelId) {
        if (findChannelById(channelId)?.channelType === 'dm')
            await api(`/api/channels/${channelId}/close`, { method: 'POST' });
        if (state.activeChannel?.id === channelId) clearActiveChannel();
        await loadWorkspace(false);
    }
    els.closeChatBtn.addEventListener('click', () => {
        if (state.activeChannel) closeChat(state.activeChannel.id).catch(err => showToast(err.message));
    });

    els.composerForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        if (!state.activeChannel) return;
        const content = els.messageInput.value.trim();
        if (!content) return;
        askNotificationPermission();

        els.messageInput.value = '';
        autosize();
        try {
            await sendText(content);
        } catch (err) {
            els.messageInput.value = content; // don't lose what they typed
            autosize();
            showToast(err.message);
        }
    });

    async function sendText(content) {
        const payload = {
            channelId: state.activeChannel.id,
            clientMessageId: uuid(),
            content: await sealFor(state.activeChannel, content),
            replyToMessageId: state.replyTo?.id ?? null,
            clientSentAt: new Date().toISOString()
        };
        setReply(null);
        await sendPayload(payload);
    }

    // GIPHY picker: search through /api/gifs, send the picked GIF's URL as the message.
    const gifDialog = $('gifDialog'), gifSearch = $('gifSearch'), gifResults = $('gifResults');
    let gifTimer;
    async function loadGifs() {
        const list = await api(`/api/gifs?q=${encodeURIComponent(gifSearch.value.trim())}`);
        gifResults.innerHTML = list.map(g => `<button type="button" class="gif-pick" data-gif="${escapeHtml(g.url)}" title="${escapeHtml(g.title || 'GIF')}">
            <img src="${escapeHtml(g.preview)}" alt="${escapeHtml(g.title || 'GIF')}" loading="lazy"></button>`).join('') || '<p class="muted">No GIFs found.</p>';
    }
    els.gifBtn.addEventListener('click', () => {
        gifSearch.value = '';
        gifResults.innerHTML = '<p class="muted">Loading…</p>';
        gifDialog.showModal();
        loadGifs().catch(err => showToast(err.message));
    });
    gifSearch.addEventListener('input', () => {
        clearTimeout(gifTimer);
        gifTimer = setTimeout(() => loadGifs().catch(err => showToast(err.message)), 350);
    });
    gifResults.addEventListener('click', (e) => {
        const pick = e.target.closest('[data-gif]');
        if (!pick || !state.activeChannel || !GIPHY_URL.test(pick.dataset.gif)) return;
        gifDialog.close();
        sendText(pick.dataset.gif).catch(err => showToast(err.message));
    });

    els.messageInput.addEventListener('input', () => {
        if (state.activeChannel && state.connection?.state === signalR.HubConnectionState.Connected) {
            state.connection.invoke('Typing', state.activeChannel.id).catch(() => {});
        }
    });

    // Enter sends, Shift+Enter adds a line, Up on an empty box edits your last message.
    function autosize() {
        const el = els.messageInput, max = 144; // ~6 lines, then it scrolls
        el.style.height = 'auto';
        const h = el.scrollHeight + el.offsetHeight - el.clientHeight; // include borders
        el.style.height = `${Math.min(h, max)}px`;
        el.style.overflowY = h > max ? 'auto' : 'hidden';
    }
    els.messageInput.addEventListener('input', autosize);
    els.messageInput.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
            e.preventDefault();
            els.composerForm.requestSubmit();
        } else if (e.key === 'ArrowUp' && !els.messageInput.value) {
            const mine = [...state.messages].reverse().find(m => m.senderId === state.workspace?.currentUser?.id);
            if (mine) { e.preventDefault(); openEdit(mine); }
        } else if (e.key === 'Escape' && state.replyTo) {
            setReply(null);
        }
    });

    function setReply(msg) {
        state.replyTo = msg;
        els.replyBar.hidden = !msg;
        if (msg) {
            els.replyText.textContent = `Replying to ${msg.senderDisplayName}: ${txt(msg).slice(0, 80)}`;
            els.messageInput.focus();
        }
    }
    $('cancelReplyBtn').addEventListener('click', () => setReply(null));

    els.jumpBtn.addEventListener('click', () => {
        els.messagesWrap.scrollTop = els.messagesWrap.scrollHeight;
        els.jumpBtn.hidden = true;
    });
    els.messagesWrap.addEventListener('scroll', () => { if (isNearBottom()) els.jumpBtn.hidden = true; }, { passive: true });

    document.addEventListener('visibilitychange', () => {
        // a failed first connect never auto-retries; try again when the user comes back
        if (!document.hidden && state.connection?.state === signalR.HubConnectionState.Disconnected) {
            state.connection.start().then(() => {
                els.connDot.className = 'brand-dot online';
                els.connStatus.textContent = 'Live';
                if (state.activeChannel) selectChannel(state.activeChannel.id);
            }).catch(() => {});
        }
        if (!document.hidden && state.activeChannel) {
            const last = state.messages.at(-1);
            markChannelRead(state.activeChannel.id, last?.id ?? null).then(updateTitle);
        }
    });

    // Browser notifications for DMs and @mentions while the tab is in the background (HTTPS only).
    function askNotificationPermission() {
        if ('Notification' in window && Notification.permission === 'default' && window.isSecureContext)
            Notification.requestPermission().catch(() => {});
    }
    async function notifyIfNeeded(msg) {
        if (!document.hidden || msg.senderId === state.workspace?.currentUser?.id) return;
        if (!('Notification' in window) || Notification.permission !== 'granted') return;
        const isDm = state.workspace?.directMessages.some(d => d.id === msg.channelId);
        const text = E2E.isSealed(msg.content) ? (await E2E.open(msg.content)) ?? '🔒 Encrypted message' : msg.content;
        if (!isDm && !mentionsMe(text)) return;
        const n = new Notification(msg.senderDisplayName, { body: text.slice(0, 140), tag: msg.channelId });
        n.onclick = () => { window.focus(); selectChannel(msg.channelId); n.close(); };
    }

    els.loadMoreBtn.addEventListener('click', async () => {
        if (!state.activeChannel || !state.hasMore) return;
        const qs = new URLSearchParams({
            limit: '50',
            beforeSentAt: state.nextBeforeSentAt,
            beforeId: state.nextBeforeId
        });
        const page = await api(`/api/channels/${state.activeChannel.id}/messages?${qs}`);
        for (const m of page.messages) upsertMessage(m);
        state.hasMore = page.hasMore;
        state.nextBeforeSentAt = page.nextBeforeSentAt;
        state.nextBeforeId = page.nextBeforeId;
        renderMessages(false);
    });

    els.messagesList.addEventListener('click', async (e) => {
        const openPicker = e.target.closest('[data-react-open]');
        if (openPicker) {
            state.pickerFor = state.pickerFor === openPicker.dataset.reactOpen ? null : openPicker.dataset.reactOpen;
            renderMessages(false);
            return;
        }
        const reactBtn = e.target.closest('[data-react]');
        if (reactBtn) {
            state.pickerFor = null;
            try {
                const reactions = await api(`/api/messages/${reactBtn.dataset.msg}/reactions`, {
                    method: 'POST', body: JSON.stringify({ emoji: reactBtn.dataset.react })
                });
                const msg = state.messages.find(m => m.id === reactBtn.dataset.msg);
                if (msg) msg.reactions = reactions;
            } catch (err) { showToast(err.message); }
            renderMessages(false);
            return;
        }
        const replyBtn = e.target.closest('[data-reply]');
        if (replyBtn) {
            setReply(state.messages.find(m => m.id === replyBtn.dataset.reply) || null);
            replyBtn.closest('.msg-card')?.classList.remove('show-actions');
            return;
        }
        const jump = e.target.closest('[data-jump-to]');
        if (jump) {
            const card = els.messagesList.querySelector(`[data-msg-id="${jump.dataset.jumpTo}"]`);
            card?.scrollIntoView({ behavior: 'smooth', block: 'center' });
            card?.classList.add('flash');
            setTimeout(() => card?.classList.remove('flash'), 1200);
            return;
        }
        const editBtn = e.target.closest('[data-edit]');
        if (editBtn) {
            const msg = state.messages.find(m => m.id === editBtn.dataset.edit);
            if (msg) openEdit(msg);
            return;
        }
        const hideBtn = e.target.closest('[data-hide]');
        if (hideBtn) {
            try {
                await api(`/api/messages/${hideBtn.dataset.hide}/hide`, { method: 'POST' });
                state.messages = state.messages.filter(m => m.id !== hideBtn.dataset.hide);
                renderMessages(false);
            } catch (err) {
                showToast(err.message);
            }
            return;
        }
        const delBtn = e.target.closest('[data-delete]');
        if (delBtn) {
            if (!confirm('Delete this message for everyone?')) return;
            try {
                if (state.connection?.state === signalR.HubConnectionState.Connected) {
                    await state.connection.invoke('DeleteMessage', delBtn.dataset.delete);
                } else {
                    await api(`/api/messages/${delBtn.dataset.delete}`, { method: 'DELETE' });
                }
                showToast('Message deleted for everyone.');
            } catch (err) {
                showToast(err.message);
            }
        }
    });

    // Touch: long-press a message to show its actions; tapping elsewhere hides them.
    let pressTimer = null;
    const clearActions = (except) => els.messagesList.querySelectorAll('.show-actions').forEach(c => c !== except && c.classList.remove('show-actions'));
    els.messagesList.addEventListener('touchstart', (e) => {
        const card = e.target.closest('.msg-card');
        if (!card || e.target.closest('.msg-actions, .react-picker, .reaction')) return;
        pressTimer = setTimeout(() => {
            clearActions(card);
            card.classList.add('show-actions');
            navigator.vibrate?.(15);
        }, 450);
    }, { passive: true });
    ['touchend', 'touchmove', 'touchcancel'].forEach(t => els.messagesList.addEventListener(t, () => clearTimeout(pressTimer), { passive: true }));
    document.addEventListener('click', (e) => {
        if (!e.target.closest('.msg-actions, .react-picker')) {
            clearActions(null);
            if (state.pickerFor && !e.target.closest('.msg-card')) { state.pickerFor = null; renderMessages(false); }
        }
    });

    function openEdit(msg) {
        els.editMessageForm.elements.messageId.value = msg.id;
        els.editMessageForm.elements.content.value = txt(msg);
        els.editMessageDialog.showModal();
    }

    els.editMessageForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const messageId = els.editMessageForm.elements.messageId.value;
        try {
            const content = await sealFor(state.activeChannel, els.editMessageForm.elements.content.value.trim());
            if (state.connection?.state === signalR.HubConnectionState.Connected) {
                await state.connection.invoke('EditMessage', messageId, content);
            } else {
                await api(`/api/messages/${messageId}`, { method: 'PUT', body: JSON.stringify({ content }) });
            }
            els.editMessageDialog.close();
            showToast('Message edited.');
        } catch (err) {
            showToast(err.message);
        }
    });

    els.newServerForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const f = els.newServerForm.elements;
        try {
            const res = await api('/api/servers', {
                method: 'POST',
                body: JSON.stringify({
                    name: f.name.value,
                    slug: f.slug.value,
                    description: f.description.value,
                    regionCode: f.regionCode.value,
                    isPublic: f.isPublic.checked
                })
            });
            els.newServerForm.reset();
            els.newServerDialog.close();
            await loadWorkspace(false);
            await selectChannel(res.defaultChannelId);
            showToast('Server created!');
        } catch (err) {
            showToast(err.message);
        }
    });

    els.newChannelForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const f = els.newChannelForm.elements;
        try {
            const ch = await api(`/api/servers/${f.serverId.value}/channels`, {
                method: 'POST',
                body: JSON.stringify({
                    name: f.name.value,
                    topic: f.topic.value,
                    channelType: f.channelType.value
                })
            });
            els.newChannelForm.reset();
            els.newChannelDialog.close();
            await loadWorkspace(false);
            await selectChannel(ch.id);
        } catch (err) {
            showToast(err.message);
        }
    });

    els.newDmForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const targetUserId = els.dmUserSelect.value;
        try {
            const dm = await api('/api/dms', {
                method: 'POST',
                body: JSON.stringify({ targetUserId })
            });
            els.newDmDialog.close();
            await loadWorkspace(false);
            await selectChannel(dm.id);
        } catch (err) {
            showToast(err.message);
        }
    });

    function showSearch(on) {
        els.searchResults.hidden = !on;
        els.workspaceList.hidden = on;
    }

    els.searchInput.addEventListener('input', () => {
        if (!els.searchInput.value.trim()) showSearch(false);
    });

    els.searchForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const q = els.searchInput.value.trim();
        if (!q) { showSearch(false); return; }
        showSearch(true);
        els.searchResults.innerHTML = '<p class="muted-pad">Searching…</p>';
        let hits;
        try {
            hits = await api(`/api/search?q=${encodeURIComponent(q)}`);
        } catch (err) {
            els.searchResults.innerHTML = `<p class="muted-pad">${escapeHtml(err.message)}</p>`;
            return;
        }
        if (!hits.length) {
            els.searchResults.innerHTML = '<p class="muted-pad">No matching messages.</p>';
            return;
        }
        els.searchResults.innerHTML = hits.map(h => `
            <button type="button" class="search-hit" data-jump-channel="${h.channelId}">
                <div class="msg-meta">
                    <span class="msg-sender">${escapeHtml(h.senderDisplayName)} in ${escapeHtml(h.serverName)} / #${escapeHtml(h.channelName)}</span>
                    <span class="msg-time">${formatTime(h.clientSentAt)}</span>
                </div>
                <div class="msg-body">${escapeHtml(h.content)}</div>
            </button>`).join('');
    });

    els.searchResults.addEventListener('click', async (e) => {
        const hit = e.target.closest('[data-jump-channel]');
        if (!hit) return;
        els.searchInput.value = '';
        showSearch(false);
        await selectChannel(hit.dataset.jumpChannel);
    });

    els.attachBtn.addEventListener('click', () => els.attachInput.click());
    els.attachInput.addEventListener('change', () => {
        const file = els.attachInput.files[0];
        els.attachInput.value = '';
        shareImage(file);
    });
    els.messageInput.addEventListener('paste', (e) => {
        const file = [...(e.clipboardData?.files || [])].find(f => MEDIA_TYPE.test(f.type));
        if (file) { e.preventDefault(); shareImage(file); }
    });
    const chatMain = document.querySelector('.chat-main');
    let dragDepth = 0;
    chatMain.addEventListener('dragenter', (e) => { if (e.dataTransfer?.types.includes('Files') && state.activeChannel) { dragDepth++; chatMain.classList.add('drop-target'); } });
    chatMain.addEventListener('dragleave', () => { if (--dragDepth <= 0) { dragDepth = 0; chatMain.classList.remove('drop-target'); } });
    chatMain.addEventListener('dragover', (e) => { if (e.dataTransfer?.types.includes('Files')) e.preventDefault(); });
    chatMain.addEventListener('drop', (e) => {
        e.preventDefault();
        dragDepth = 0;
        chatMain.classList.remove('drop-target');
        const file = [...(e.dataTransfer?.files || [])].find(f => MEDIA_TYPE.test(f.type));
        if (file) shareImage(file);
    });

    async function shareImage(file) {
        if (!file || !state.activeChannel) return;
        if (file.size > maxUploadBytes()) { showToast(`Files must be ${state.workspace.maxUploadMb} MB or smaller.`); return; }
        els.attachBtn.disabled = true;
        try {
            const fd = new FormData();
            fd.append('file', file);
            const caption = els.messageInput.value.trim();
            fd.append('caption', caption && await sealFor(state.activeChannel, caption));
            const res = await fetch(`/api/channels/${state.activeChannel.id}/images`, { method: 'POST', body: fd });
            const body = await res.json().catch(() => ({}));
            if (!res.ok) throw new Error(body.error || `Upload failed (${res.status})`);
            els.messageInput.value = '';
            autosize();
            upsertMessage(body.message);
            renderMessages(true);
        } catch (err) {
            showToast(err.message);
        } finally {
            els.attachBtn.disabled = false;
        }
    }

    els.avatarBtn.addEventListener('click', () => els.avatarInput.click());
    els.avatarInput.addEventListener('change', async () => {
        const file = els.avatarInput.files[0];
        els.avatarInput.value = '';
        if (!file) return;
        if (file.size > maxUploadBytes()) { showToast(`Image must be ${state.workspace.maxUploadMb} MB or smaller.`); return; }
        const fd = new FormData();
        fd.append('file', file);
        try {
            const res = await fetch('/api/me/avatar', { method: 'POST', body: fd });
            const body = await res.json().catch(() => ({}));
            if (!res.ok) throw new Error(body.error || `Upload failed (${res.status})`);
            state.avatars.set(state.workspace.currentUser.id, body.avatarUrl);
            state.workspace.currentUser.avatarUrl = body.avatarUrl;
            renderWorkspace();
            renderMessages(false);
            showToast('Profile picture updated.');
        } catch (err) {
            showToast(err.message);
        }
    });

    // ---- Server settings (owner/admins) ----
    let ssServerId = null;

    async function openServerSettings(serverId) {
        ssServerId = serverId;
        const srv = state.workspace.servers.find(s => s.id === serverId);
        $('serverSettingsTitle').textContent = `${srv.name} settings`;
        $('ssIcon').hidden = !srv.iconUrl;
        if (srv.iconUrl) $('ssIcon').src = srv.iconUrl;
        const f = $('ssDetailsForm').elements;
        f.name.value = srv.name;
        f.description.value = srv.description || '';
        f.isPublic.checked = srv.isPublic;
        $('ssDeleteServerBtn').hidden = !(srv.myRole === 'owner' || state.workspace.isGlobalAdmin);
        await refreshServerSettings();
        $('serverSettingsDialog').showModal();
    }

    async function refreshServerSettings() {
        const srv = state.workspace.servers.find(s => s.id === ssServerId);
        const isOwner = srv.myRole === 'owner' || state.workspace.isGlobalAdmin;
        const [members, users] = await Promise.all([api(`/api/servers/${ssServerId}/members`), loadUsers()]);
        const memberIds = new Set(members.map(m => m.userId));
        $('ssAddMemberSelect').innerHTML = users.filter(u => !memberIds.has(u.id)).map(u =>
            `<option value="${u.id}">${escapeHtml(u.displayName)} (@${escapeHtml(u.userName)})</option>`).join('');
        const me = state.workspace.currentUser.id;
        $('ssMembers').innerHTML = members.map(m => `<li>
            <span><span class="presence ${state.online.has(m.userId) ? 'on' : ''}"></span>${escapeHtml(m.displayName)} <span class="muted">@${escapeHtml(m.userName)} · ${m.role}</span></span>
            <span class="inline-row">
                ${isOwner && m.role !== 'owner' ? `<button type="button" class="tiny-btn" data-set-role="${m.userId}" data-role="${m.role === 'admin' ? 'member' : 'admin'}">${m.role === 'admin' ? 'Remove admin' : 'Make admin'}</button>` : ''}
                ${m.role !== 'owner' && m.userId !== me && (isOwner || m.role === 'member') ? `<button type="button" class="tiny-btn danger" data-kick="${m.userId}" data-name="${escapeHtml(m.displayName)}">Remove</button>` : ''}
            </span>
        </li>`).join('');
        $('ssChannels').innerHTML = srv.channels.map(c => `<li>
            <span># ${escapeHtml(c.name)}</span>
            ${srv.channels.length > 1 ? `<button type="button" class="tiny-btn danger" data-delete-channel="${c.id}" data-name="${escapeHtml(c.name)}">Delete</button>` : ''}
        </li>`).join('');
        $('ssEmojis').innerHTML = emojiListHtml(state.workspace.emojis.filter(e => e.serverId === ssServerId));
    }

    function emojiListHtml(list) {
        return list.map(e => `<li><span><img class="emoji" src="${escapeHtml(e.url)}" alt=""> :${escapeHtml(e.name)}:</span>
            <button type="button" class="tiny-btn danger" data-delete-emoji="${e.id}">Delete</button></li>`).join('');
    }

    async function afterEmojiChange() {
        await loadWorkspace(false);
        renderMessages(false);
        if ($('serverSettingsDialog').open) await refreshServerSettings();
        if ($('adminDialog').open) $('adminEmojis').innerHTML = emojiListHtml(state.workspace.emojis.filter(e => !e.serverId));
    }

    const guard = (fn) => (e) => { e.preventDefault?.(); fn(e).catch(err => showToast(err.message)); };

    $('ssIconInput').addEventListener('change', guard(async () => {
        const file = $('ssIconInput').files[0];
        $('ssIconInput').value = '';
        if (!file) return;
        const fd = new FormData(); fd.append('file', file);
        const { iconUrl } = await upload(`/api/servers/${ssServerId}/icon`, fd);
        $('ssIcon').src = iconUrl; $('ssIcon').hidden = false;
        await loadWorkspace(false);
        showToast('Icon updated.');
    }));

    $('ssAddMemberForm').addEventListener('submit', guard(async () => {
        const userId = $('ssAddMemberSelect').value;
        if (!userId) return;
        await api(`/api/servers/${ssServerId}/members`, { method: 'POST', body: JSON.stringify({ userId }) });
        showToast('Member added.');
        await refreshServerSettings();
    }));

    $('ssMembers').addEventListener('click', guard(async (e) => {
        const kick = e.target.closest('[data-kick]');
        if (kick) {
            if (!confirm(`Remove ${kick.dataset.name} from this server?`)) return;
            await api(`/api/servers/${ssServerId}/members/${kick.dataset.kick}`, { method: 'DELETE' });
            await refreshServerSettings();
            return;
        }
        const btn = e.target.closest('[data-set-role]');
        if (!btn) return;
        await api(`/api/servers/${ssServerId}/members/${btn.dataset.setRole}/role`, { method: 'PUT', body: JSON.stringify({ role: btn.dataset.role }) });
        await refreshServerSettings();
    }));

    $('ssDetailsForm').addEventListener('submit', guard(async (e) => {
        const f = e.target.elements;
        await api(`/api/servers/${ssServerId}`, { method: 'PUT', body: JSON.stringify({ name: f.name.value, description: f.description.value, isPublic: f.isPublic.checked }) });
        await loadWorkspace(false);
        $('serverSettingsTitle').textContent = `${f.name.value} settings`;
        showToast('Server updated.');
    }));

    $('ssChannels').addEventListener('click', guard(async (e) => {
        const btn = e.target.closest('[data-delete-channel]');
        if (!btn || !confirm(`Delete #${btn.dataset.name} and all its messages? This can't be undone.`)) return;
        await api(`/api/channels/${btn.dataset.deleteChannel}`, { method: 'DELETE' });
        if (state.activeChannel?.id === btn.dataset.deleteChannel) state.activeChannel = null;
        await loadWorkspace(!state.activeChannel);
        await refreshServerSettings();
    }));

    $('ssDeleteServerBtn').addEventListener('click', guard(async () => {
        const srv = state.workspace.servers.find(s => s.id === ssServerId);
        if (!confirm(`Delete "${srv.name}" with all its channels and messages? This can't be undone.`)) return;
        await api(`/api/servers/${ssServerId}`, { method: 'DELETE' });
        $('serverSettingsDialog').close();
        if (serverOfChannel(state.activeChannel?.id)?.id === ssServerId) state.activeChannel = null;
        await loadWorkspace(!state.activeChannel);
        showToast('Server deleted.');
    }));

    // ---- Profile ----
    const openProfile = () => {
        const f = $('profileForm').elements;
        f.displayName.value = state.workspace.currentUser.displayName;
        f.statusText.value = state.workspace.currentUser.statusText || '';
        $('profileDialog').showModal();
    };
    $('openProfileBtn').addEventListener('click', openProfile);
    $('openProfileBtn').addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); openProfile(); } });
    $('profileForm').addEventListener('submit', guard(async (e) => {
        const f = e.target.elements;
        const saved = await api('/api/me/profile', { method: 'PUT', body: JSON.stringify({ displayName: f.displayName.value, statusText: f.statusText.value }) });
        Object.assign(state.workspace.currentUser, saved);
        renderWorkspace();
        $('profileDialog').close();
        showToast('Profile saved.');
    }));

    async function addEmoji(form, url) {
        const fd = new FormData(form);
        await upload(url, fd);
        form.reset();
        showToast('Emoji added.');
        await afterEmojiChange();
    }
    $('ssEmojiForm').addEventListener('submit', guard(async (e) => addEmoji(e.target, `/api/servers/${ssServerId}/emojis`)));
    $('adminEmojiForm').addEventListener('submit', guard(async (e) => addEmoji(e.target, '/api/admin/emojis')));

    const onDeleteEmoji = guard(async (e) => {
        const btn = e.target.closest('[data-delete-emoji]');
        if (!btn || !confirm('Delete this emoji?')) return;
        await api(`/api/emojis/${btn.dataset.deleteEmoji}`, { method: 'DELETE' });
        await afterEmojiChange();
    });
    $('ssEmojis').addEventListener('click', onDeleteEmoji);
    $('adminEmojis').addEventListener('click', onDeleteEmoji);

    // ---- Global admin ----
    async function refreshAdmin() {
        const [users, servers, settings] = await Promise.all([api('/api/admin/users'), api('/api/admin/servers'), api('/api/admin/settings')]);
        $('adminMaxUpload').value = settings.maxUploadMb;
        $('adminUsers').innerHTML = users.map(u => `<li>
            <span>${escapeHtml(u.displayName)} <span class="muted">@${escapeHtml(u.userName)}${u.isGlobalAdmin ? ' · global admin' : ''}${u.isActive ? '' : ' · banned'}</span></span>
            ${u.isGlobalAdmin ? '' : `<button type="button" class="tiny-btn ${u.isActive ? 'danger' : ''}" data-ban="${u.id}" data-banned="${u.isActive}">${u.isActive ? 'Ban' : 'Unban'}</button>`}
        </li>`).join('');
        $('adminServers').innerHTML = servers.map(s => `<li>
            <span>${escapeHtml(s.name)} <span class="muted">${s.isPublic ? 'public' : 'private'} · ${s.memberCount} members</span></span>
            <button type="button" class="tiny-btn danger" data-delete-server="${s.id}" data-name="${escapeHtml(s.name)}">Delete</button>
        </li>`).join('');
        $('adminEmojis').innerHTML = emojiListHtml(state.workspace.emojis.filter(e => !e.serverId));
    }

    $('openAdminBtn').addEventListener('click', guard(async () => {
        await refreshAdmin();
        $('adminDialog').showModal();
    }));

    $('adminSettingsForm').addEventListener('submit', guard(async () => {
        const maxUploadMb = Number($('adminMaxUpload').value);
        await api('/api/admin/settings', { method: 'PUT', body: JSON.stringify({ maxUploadMb }) });
        state.workspace.maxUploadMb = maxUploadMb;
        showToast(`Max upload set to ${maxUploadMb} MB.`);
    }));

    $('adminUsers').addEventListener('click', guard(async (e) => {
        const btn = e.target.closest('[data-ban]');
        if (!btn) return;
        const banned = btn.dataset.banned === 'true';
        if (banned && !confirm('Ban this account? They are signed out within a minute.')) return;
        await api(`/api/admin/users/${btn.dataset.ban}/ban`, { method: 'POST', body: JSON.stringify({ banned }) });
        await refreshAdmin();
    }));

    $('adminServers').addEventListener('click', guard(async (e) => {
        const btn = e.target.closest('[data-delete-server]');
        if (!btn) return;
        if (!confirm(`Delete "${btn.dataset.name}" with all its channels and messages? This can't be undone.`)) return;
        await api(`/api/admin/servers/${btn.dataset.deleteServer}`, { method: 'DELETE' });
        showToast('Server deleted.');
        if (serverOfChannel(state.activeChannel?.id)?.id === btn.dataset.deleteServer) state.activeChannel = null;
        await loadWorkspace(!state.activeChannel);
        await refreshAdmin();
    }));

    // Boot
    (async () => {
        try {
            await loadUsers().catch(() => {});
            state.online = new Set(await api('/api/presence').catch(() => []));
            await loadWorkspace(true);
            await initSignalR();
        } catch (err) {
            showToast(err.message);
        }
    })();
})();
