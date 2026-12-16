// Run: node tests/js/render.test.js  (checks message rendering: links, XSS, emojis, @mentions)
const src = require('fs').readFileSync(require('path').join(__dirname, '../../src/BulbsChat.Web/wwwroot/js/chat.js'), 'utf8');
const pick = (start, endMarker) => { const i = src.indexOf(start); return src.slice(i, src.indexOf(endMarker, i)); };
const escapeHtml = s => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); // same as textContent->innerHTML
const state = { emojis: new Map([['bulb', '/u/b.png']]), users: new Map([['bob', {}]]), workspace: { currentUser: { userName: 'atla' } } };
const api = new Function('escapeHtml', 'state', pick('    function renderText', '    function dayLabel') + '; return { renderText, mentionsMe };')(escapeHtml, state); const { renderText, mentionsMe } = api; //pick('    function renderText', '    function dayLabel') + '; ({ renderText, mentionsMe })');
const assert = require('assert');
let out = renderText('see https://example.com/a?b=1&c=2. ok');
assert(out.includes('<a href="https://example.com/a?b=1&amp;c=2"'), out); assert(out.endsWith('</a>. ok'), out);
out = renderText('x https://evil.com/"onmouseover="alert(1) y');
assert(!/<a [^>]*onmouseover/.test(out) && out.includes('href="https://evil.com/"'), out);
out = renderText('<img src=x onerror=alert(1)> :bulb: @bob @nobody @atla');
assert(out.startsWith('&lt;img'), out); assert(out.includes('<img class="emoji" src="/u/b.png"'), out);
assert(out.includes('<span class="mention">@bob</span>') && out.includes('@nobody') && !out.includes('mention">@nobody') && out.includes('mention">@atla'), out);
assert(renderText('mail me a@bob.com').indexOf('mention') === -1);
assert(mentionsMe('hey @Atla!') && !mentionsMe('hey @atlantis') && !mentionsMe('x@atla.com'));
console.log('render tests passed');
