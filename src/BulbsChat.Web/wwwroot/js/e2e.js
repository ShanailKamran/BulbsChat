// End-to-end encryption for DMs. Each user has one ECDH P-256 key pair. The private key is
// wrapped (AES-GCM) with a key derived from their password, so any device they sign in on can
// unwrap it; the server only stores the public key and the wrapped blob.
// A sealed message is "e2e1.<senderPub>.<recipientPub>.<iv>.<ciphertext>" (base64 parts).
window.E2E = (() => {
    const PREFIX = 'e2e1.';
    const enc = new TextEncoder(), dec = new TextDecoder();
    const b64 = (buf) => { let s = ''; for (const b of new Uint8Array(buf)) s += String.fromCharCode(b); return btoa(s); };
    const unb64 = (s) => Uint8Array.from(atob(s), c => c.charCodeAt(0));
    const ECDH = { name: 'ECDH', namedCurve: 'P-256' };

    function idb(mode, fn) {
        return new Promise((resolve, reject) => {
            const open = indexedDB.open('bulbschat-e2e', 1);
            open.onupgradeneeded = () => open.result.createObjectStore('keys');
            open.onerror = () => reject(open.error);
            open.onsuccess = () => {
                const tx = open.result.transaction('keys', mode);
                const req = fn(tx.objectStore('keys'));
                tx.oncomplete = () => { open.result.close(); resolve(req?.result); };
                tx.onerror = () => reject(tx.error);
            };
        });
    }

    // Login/register pages call this on submit; chat.js picks it up once and forgets it.
    // shortcut: fixed PBKDF2 salt (the login form may hold an email, not the user id); HKDF with the user id separates users after it.
    async function stashPassword(password) {
        const base = await crypto.subtle.importKey('raw', enc.encode(password), 'PBKDF2', false, ['deriveBits']);
        const bits = await crypto.subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt: enc.encode('bulbschat-e2e-v1'), iterations: 310000 }, base, 256);
        sessionStorage.setItem('e2eStash', b64(bits));
    }

    async function wrappingKey(userId, stash) {
        const k = await crypto.subtle.importKey('raw', unb64(stash), 'HKDF', false, ['deriveKey']);
        return crypto.subtle.deriveKey({ name: 'HKDF', hash: 'SHA-256', salt: enc.encode(userId), info: enc.encode('bulbschat-wrap') },
            k, { name: 'AES-GCM', length: 256 }, false, ['encrypt', 'decrypt']);
    }

    async function seal(aesKey, bytes) {
        const iv = crypto.getRandomValues(new Uint8Array(12));
        return { iv: b64(iv), ct: b64(await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, aesKey, bytes)) };
    }

    let me = null; // { priv: CryptoKey (non-extractable), pub: base64 raw }
    const peerKeys = new Map();   // userId -> base64 pub or null
    const shared = new Map();     // `${myPub}|${peerPub}` -> AES key
    const plain = new Map();      // sealed string -> plaintext | null (can't decrypt)
    let api, onDecrypted = () => {};

    async function storeLocal(userId, priv, pub) {
        // Re-import as non-extractable so script on the page can't read the raw private key back out.
        const pkcs8 = await crypto.subtle.exportKey('pkcs8', priv);
        const locked = await crypto.subtle.importKey('pkcs8', pkcs8, ECDH, false, ['deriveKey']);
        await idb('readwrite', s => s.put({ priv: locked, pub }, userId));
        me = { priv: locked, pub };
    }

    // Returns true when this device can encrypt and decrypt.
    async function init(userId, apiFn, onReady) {
        api = apiFn;
        onDecrypted = onReady;
        if (!window.crypto?.subtle || !window.indexedDB) return false;
        const stash = sessionStorage.getItem('e2eStash');
        sessionStorage.removeItem('e2eStash');
        const server = await api('/api/me/e2e');
        const saved = await idb('readonly', s => s.get(userId)).catch(() => null);
        if (saved && saved.pub === server.publicKey) { me = saved; return true; }
        if (!stash) return false; // signed in before E2E existed, or a new device without a fresh sign-in

        const wk = await wrappingKey(userId, stash);
        if (server.wrappedKey) {
            try {
                const [iv, ct] = server.wrappedKey.split('.');
                const pkcs8 = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: unb64(iv) }, wk, unb64(ct));
                const priv = await crypto.subtle.importKey('pkcs8', pkcs8, ECDH, true, ['deriveKey']);
                await storeLocal(userId, priv, server.publicKey);
                return true;
            } catch { /* password changed since the key was made: start a new key below */ }
        }
        const pair = await crypto.subtle.generateKey(ECDH, true, ['deriveKey']);
        const pub = b64(await crypto.subtle.exportKey('raw', pair.publicKey));
        const wrapped = await seal(wk, await crypto.subtle.exportKey('pkcs8', pair.privateKey));
        await api('/api/me/e2e', { method: 'PUT', body: JSON.stringify({ publicKey: pub, wrappedKey: `${wrapped.iv}.${wrapped.ct}` }) });
        await storeLocal(userId, pair.privateKey, pub);
        return true;
    }

    async function peerKey(userId) {
        if (!peerKeys.has(userId)) {
            const { publicKey } = await api(`/api/users/${userId}/e2e`);
            peerKeys.set(userId, publicKey || null);
        }
        return peerKeys.get(userId);
    }

    async function sharedKey(peerPub) {
        const id = `${me.pub}|${peerPub}`;
        if (!shared.has(id)) {
            const pub = await crypto.subtle.importKey('raw', unb64(peerPub), ECDH, false, []);
            shared.set(id, await crypto.subtle.deriveKey({ name: 'ECDH', public: pub }, me.priv, { name: 'AES-GCM', length: 256 }, false, ['encrypt', 'decrypt']));
        }
        return shared.get(id);
    }

    const isSealed = (s) => typeof s === 'string' && s.startsWith(PREFIX);

    // Plain text in, sealed text out; null when this DM can't be encrypted (no key here or on their side).
    async function encryptFor(peerUserId, text) {
        if (!me) return null;
        const peerPub = await peerKey(peerUserId);
        if (!peerPub) return null;
        const { iv, ct } = await seal(await sharedKey(peerPub), enc.encode(text));
        const sealed = `${PREFIX}${me.pub}.${peerPub}.${iv}.${ct}`;
        plain.set(sealed, text);
        return sealed;
    }

    async function open(sealed) {
        if (plain.has(sealed)) return plain.get(sealed);
        if (!me) return null; // not cached: the key may still be loading
        let text = null;
        try {
            const [senderPub, recipientPub, iv, ct] = sealed.slice(PREFIX.length).split('.');
            const peerPub = me?.pub === senderPub ? recipientPub : me?.pub === recipientPub ? senderPub : null;
            if (peerPub) text = dec.decode(await crypto.subtle.decrypt({ name: 'AES-GCM', iv: unb64(iv) }, await sharedKey(peerPub), unb64(ct)));
        } catch { text = null; }
        plain.set(sealed, text);
        return text;
    }

    // Sync view for rendering: cached plaintext, or a placeholder while it decrypts in the background.
    function peek(sealed) {
        if (!me) return '🔒 Encrypted message (sign out and back in on this device to read it)';
        if (plain.has(sealed)) return plain.get(sealed) ?? '🔒 Encrypted message (this device has no key for it)';
        open(sealed).then(() => onDecrypted());
        return '🔒 …';
    }

    const forget = () => idb('readwrite', s => s.clear()).catch(() => {});

    return { stashPassword, init, encryptFor, open, peek, isSealed, peerKey, forget, ready: () => !!me };
})();
