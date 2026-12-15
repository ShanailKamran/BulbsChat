(() => {
    const state = {
        workspace: null,
        activeChannel: null,
        messages: [],
        hasMore: false,
        nextBeforeSentAt: null,
        nextBeforeId: null,
        lastSentPayload: null,
        connection: null,
        typingTimer: null,
        avatars: new Map()
    };

    const $ = (id) => document.getElementById(id);
    const IMAGE_ONLY = '\u{1F4F7}'; // must match ChatApiEndpoints.ImageOnlyContent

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
        testIdempotencyBtn: $('testIdempotencyBtn'),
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
        for (const u of users) state.avatars.set(u.id, u.avatarUrl || null);
        return users;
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
            // edits come back without attachments; keep the ones we have
            if (!msg.attachments?.length) msg.attachments = state.messages[idx].attachments;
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

        els.messagesList.innerHTML = state.messages.map(m => {
            const isOwn = m.senderId === myId;
            const editedTag = m.editedAt ? '<span class="msg-edited">(edited)</span>' : '';
            const actions = `<div class="msg-actions">
                       ${isOwn ? `<button type="button" class="tiny-btn" data-edit="${m.id}">Edit</button>` : ''}
                       <button type="button" class="tiny-btn" data-hide="${m.id}">Delete for me</button>
                       ${isOwn ? `<button type="button" class="tiny-btn danger" data-delete="${m.id}">Delete for everyone</button>` : ''}
                   </div>`;
            const images = (m.attachments || []).filter(a => a.contentType?.startsWith('image/')).map(a =>
                `<a href="${escapeHtml(a.url)}" target="_blank" rel="noopener"><img class="msg-image" src="${escapeHtml(a.url)}" alt="${escapeHtml(a.fileName)}" loading="lazy"></a>`).join('');
            const body = images && m.content === IMAGE_ONLY ? '' : `<div class="msg-body">${escapeHtml(m.content)}</div>`;
            return `<article class="msg-card ${isOwn ? 'own' : ''}" data-msg-id="${m.id}">
                ${avatarHtml(m.senderId, m.senderDisplayName)}
                <div class="msg-main">
                    <div class="msg-meta">
                        <span class="msg-sender">${escapeHtml(m.senderDisplayName)}</span>
                        <span class="msg-time">${formatTime(m.clientSentAt)}${editedTag}</span>
                    </div>
                    ${body}
                    ${images}
                    ${actions}
                </div>
            </article>`;
        }).join('');

        if (scrollToBottom) {
            els.messagesWrap.scrollTop = els.messagesWrap.scrollHeight;
        }
    }

    function renderWorkspace() {
        const ws = state.workspace;
        if (!ws) return;

        els.currentUserName.textContent = ws.currentUser.displayName;
        state.avatars.set(ws.currentUser.id, ws.currentUser.avatarUrl || null);
        els.myAvatar.outerHTML = avatarHtml(ws.currentUser.id, ws.currentUser.displayName).replace('class="avatar"', 'class="avatar" id="myAvatar"');
        els.myAvatar = $('myAvatar');
        els.currentUserRegion.textContent = `@${ws.currentUser.userName} · ${ws.currentUser.homeRegion}`;

        let html = '';
        for (const srv of ws.servers) {
            const leaveBtn = srv.myRole !== 'owner'
                ? `<button type="button" class="tiny-btn" data-leave-server="${srv.id}" title="Leave server">Leave</button>`
                : '';
            html += `<div class="section-group">
                <div class="section-header">
                    <span>${escapeHtml(srv.name)} (${srv.regionCode})</span>
                    <div class="section-controls">
                        <button type="button" class="tiny-btn" data-new-channel="${srv.id}" title="New channel">+</button>
                        ${leaveBtn}
                    </div>
                </div>`;
            for (const ch of srv.channels) {
                const active = state.activeChannel?.id === ch.id ? 'active' : '';
                const badge = ch.unreadCount > 0 ? `<span class="unread-pill">${ch.unreadCount}</span>` : '';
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
                const badge = dm.unreadCount > 0 ? `<span class="unread-pill">${dm.unreadCount}</span>` : '';
                html += `<button type="button" class="channel-item ${active}" data-channel-id="${dm.id}">
                    <span>@ ${escapeHtml(dm.name)}</span>
                    ${badge}
                </button>`;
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

    async function loadWorkspace(autoSelect = false) {
        state.workspace = await api('/api/workspace');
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
        els.messageInput.disabled = false;
        els.sendBtn.disabled = false;
        els.attachBtn.disabled = false;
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
            showToast('Duplicate clientMessageId rejected by PostgreSQL idempotency constraint.');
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
            .withAutomaticReconnect()
            .build();

        conn.on('MessageReceived', async (msg) => {
            if (!state.avatars.has(msg.senderId)) await loadUsers().catch(() => {});
            if (state.activeChannel?.id === msg.channelId) {
                upsertMessage(msg);
                renderMessages(true);
                await markChannelRead(msg.channelId, msg.id);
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
            `<option value="${u.id}">${escapeHtml(u.displayName)} (@${escapeHtml(u.userName)} · ${u.homeRegion})</option>`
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
        const leaveBtn = e.target.closest('[data-leave-server]');
        if (leaveBtn) {
            if (!confirm('Leave this server?')) return;
            await api(`/api/servers/${leaveBtn.dataset.leaveServer}/leave`, { method: 'POST' });
            showToast('Left server.');
            state.activeChannel = null;
            els.activeChannelName.textContent = 'Select a channel';
            els.activeChannelTopic.textContent = '';
            els.messagesList.innerHTML = '';
            els.messageInput.disabled = true;
            els.sendBtn.disabled = true;
            els.attachBtn.disabled = true;
            await loadWorkspace(true);
        }
    }

    els.composerForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        if (!state.activeChannel) return;
        const content = els.messageInput.value.trim();
        if (!content) return;

        const payload = {
            channelId: state.activeChannel.id,
            clientMessageId: uuid(),
            content,
            replyToMessageId: null,
            clientSentAt: new Date().toISOString()
        };
        state.lastSentPayload = payload;
        els.testIdempotencyBtn.hidden = false;
        els.messageInput.value = '';
        try {
            await sendPayload(payload);
        } catch (err) {
            showToast(err.message);
        }
    });

    els.messageInput.addEventListener('input', () => {
        if (state.activeChannel && state.connection?.state === signalR.HubConnectionState.Connected) {
            state.connection.invoke('Typing', state.activeChannel.id).catch(() => {});
        }
    });

    els.testIdempotencyBtn.addEventListener('click', async () => {
        if (!state.lastSentPayload) return;
        try {
            await sendPayload(state.lastSentPayload);
        } catch (err) {
            showToast(err.message);
        }
    });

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
        const editBtn = e.target.closest('[data-edit]');
        if (editBtn) {
            const msg = state.messages.find(m => m.id === editBtn.dataset.edit);
            if (!msg) return;
            els.editMessageForm.elements.messageId.value = msg.id;
            els.editMessageForm.elements.content.value = msg.content;
            els.editMessageDialog.showModal();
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

    els.editMessageForm.addEventListener('submit', async (e) => {
        e.preventDefault();
        const messageId = els.editMessageForm.elements.messageId.value;
        const content = els.editMessageForm.elements.content.value.trim();
        try {
            if (state.connection?.state === signalR.HubConnectionState.Connected) {
                await state.connection.invoke('EditMessage', messageId, content);
            } else {
                await api(`/api/messages/${messageId}`, { method: 'PUT', body: JSON.stringify({ content }) });
            }
            els.editMessageDialog.close();
            showToast('Message edited (logged to audit_log).');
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
    els.attachInput.addEventListener('change', async () => {
        const file = els.attachInput.files[0];
        els.attachInput.value = '';
        if (!file || !state.activeChannel) return;
        if (file.size > 2 * 1024 * 1024) { showToast('Image must be 2 MB or smaller.'); return; }
        const fd = new FormData();
        fd.append('file', file);
        fd.append('caption', els.messageInput.value.trim());
        els.attachBtn.disabled = true;
        try {
            const res = await fetch(`/api/channels/${state.activeChannel.id}/images`, { method: 'POST', body: fd });
            const body = await res.json().catch(() => ({}));
            if (!res.ok) throw new Error(body.error || `Upload failed (${res.status})`);
            els.messageInput.value = '';
            upsertMessage(body.message);
            renderMessages(true);
        } catch (err) {
            showToast(err.message);
        } finally {
            els.attachBtn.disabled = false;
        }
    });

    els.avatarBtn.addEventListener('click', () => els.avatarInput.click());
    els.avatarInput.addEventListener('change', async () => {
        const file = els.avatarInput.files[0];
        els.avatarInput.value = '';
        if (!file) return;
        if (file.size > 2 * 1024 * 1024) { showToast('Image must be 2 MB or smaller.'); return; }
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

    // Boot
    (async () => {
        try {
            await loadUsers().catch(() => {});
            await loadWorkspace(true);
            await initSignalR();
        } catch (err) {
            showToast(err.message);
        }
    })();
})();
