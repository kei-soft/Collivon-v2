'use strict';
// Collivon phone page. It talks to the team server's SignalR hub over one WebSocket.
// All text from other people is written with textContent, never as HTML.

const $ = id => document.getElementById(id);
function el(tag, props, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props || {})) {
    if (value == null || value === false) continue;
    if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (key in node && key !== 'list') node[key] = value;
    else node.setAttribute(key, value);
  }
  node.append(...children.flat().filter(c => c != null && c !== false));
  return node;
}

// The theme stays on this device. Without a choice the page follows the phone's light or dark setting.
const themes = { Work: '작업', Document: '문서', Messenger: '메신저', Dark: '다크' };
const preferDark = matchMedia('(prefers-color-scheme: dark)');
function setTheme(name) {
  try { if (name) localStorage.setItem('collivon.theme', name); else name = localStorage.getItem('collivon.theme'); } catch { }
  if (!themes[name]) name = preferDark.matches ? 'Dark' : 'Work';
  document.documentElement.dataset.theme = name;
  document.querySelector('meta[name=theme-color]').content = getComputedStyle(document.documentElement).getPropertyValue('--bar').trim();
  return name;
}
setTheme();
preferDark.addEventListener('change', () => setTheme());

// Redraws a part only when its data changed. Replacing a button between touch and release would lose the tap.
const drawn = new WeakMap();
function fill(node, data, build) {
  const key = JSON.stringify(data);
  if (drawn.get(node) === key) return false;
  drawn.set(node, key);
  node.replaceChildren(...[build()].flat(9).filter(Boolean));
  return true;
}

let toastTimer;
function toast(text) {
  $('toast').textContent = text;
  $('toast').classList.add('on');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => $('toast').classList.remove('on'), 4000);
}

// Resolves with the chosen value, or null when dismissed.
function sheet(build) {
  const box = $('sheet');
  if (box.open) box.close();
  return new Promise(resolve => {
    let result = null;
    const done = value => { result = value; box.close(); };
    box.replaceChildren(...[build(done)].flat());
    box.addEventListener('close', () => { box.replaceChildren(); resolve(result); }, { once: true });
    box.onclick = e => { if (e.target === box) box.close(); };
    box.showModal();
  });
}
const ask = (text, yes, bad) => sheet(done => el('div', { className: 'stack' }, el('p', { className: 'text' }, text),
  el('div', { className: 'row end' }, el('button', { onclick: () => done(null) }, '취소'),
    el('button', { className: bad ? 'bad' : 'main', onclick: () => done(true) }, yes))));

// ---- Connection

const store = {
  get token() { try { return localStorage.getItem('collivon.token'); } catch { return memoryToken; } },
  set token(value) {
    memoryToken = value;
    try { value ? localStorage.setItem('collivon.token', value) : localStorage.removeItem('collivon.token'); } catch { }
  }
};
let memoryToken = null;
const END = '\u001e';
let socket = null, ready = false, lastHeard = 0, nextId = 0, tries = 0, retry = null;
const waiting = new Map();
let early = []; // Events that arrive before the join reply

function connect() {
  clearTimeout(retry);
  drop();
  if (!store.token) return showLogin();
  const ws = socket = new WebSocket(`${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/team?access_token=${encodeURIComponent(store.token)}`);
  let opened = false;
  lastHeard = Date.now();
  ws.onopen = () => { opened = true; ws.send(JSON.stringify({ protocol: 'json', version: 1 }) + END); };
  ws.onmessage = event => {
    if (ws !== socket) return;
    lastHeard = Date.now();
    for (const part of event.data.split(END)) if (part) receive(JSON.parse(part));
  };
  ws.onclose = () => { if (ws === socket) lost(opened); };
}

function drop() {
  const old = socket;
  socket = null;
  ready = false;
  early = [];
  if (old) { old.onclose = null; old.close(); }
  for (const wait of waiting.values()) wait.reject(new Error('서버 연결이 끊겼습니다. 다시 시도하세요.'));
  waiting.clear();
}

async function lost(opened) {
  drop();
  render();
  if (!opened) {
    // The browser hides why a WebSocket was refused, so ask the same address over HTTP.
    try {
      const reply = await fetch('/team', { headers: { Authorization: 'Bearer ' + store.token }, cache: 'no-store' });
      if (reply.status === 401) return logout('로그인이 만료됐습니다. 다시 로그인하세요.');
    } catch { }
  }
  schedule();
}

function schedule() {
  clearTimeout(retry);
  retry = setTimeout(connect, Math.min(15000, 1000 * 2 ** tries++));
}

function receive(message) {
  if (message.type === 1) {
    if (early) return early.push(message);
    const handler = events[message.target];
    if (handler) { handler(...message.arguments); render(); }
  } else if (message.type === 3) {
    const wait = waiting.get(message.invocationId);
    waiting.delete(message.invocationId);
    if (message.error) wait?.reject(new Error(message.error.replace(/^[\s\S]*?HubException: /, '')));
    else wait?.resolve(message.result);
  } else if (message.type === 7) socket?.close();
  else if (message.type === undefined) {
    if (message.error) return socket?.close();
    ready = true;
    join();
  }
}

function invoke(target, ...args) {
  if (!ready) return Promise.reject(new Error('서버에 연결하는 중입니다. 잠시 후 다시 시도하세요.'));
  const id = String(++nextId);
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { waiting.delete(id); reject(new Error('서버가 응답하지 않습니다.')); }, 40000);
    const end = f => value => { clearTimeout(timer); f(value); };
    waiting.set(id, { resolve: end(resolve), reject: end(reject) });
    socket.send(JSON.stringify({ type: 1, invocationId: id, target, arguments: args }) + END);
  });
}

// Runs an action once, shows its error and returns whether it worked.
async function act(button, work) {
  if (button) button.disabled = true;
  try { await work(); return true; }
  catch (e) { toast(e.message); return false; }
  finally { if (button) button.disabled = false; render(); }
}

setInterval(() => {
  if (!socket || !ready) return;
  if (Date.now() - lastHeard > 40000) { drop(); connect(); return render(); }
  socket.send(JSON.stringify({ type: 6 }) + END);
}, 15000);

// Phones freeze the page in the background, so check the connection as soon as it is visible again.
document.addEventListener('visibilitychange', () => {
  if (document.hidden || !store.token) return;
  if (!ready || Date.now() - lastHeard > 20000) { tries = 0; connect(); }
  render();
});
addEventListener('online', () => { if (store.token && !ready) { tries = 0; connect(); } });

// ---- Team state

let S = null;
const view = { tab: 'rooms', room: false, pane: 'chat', past: null, reply: null, showArchived: false };

const mine = post => post.via == null && S.names.includes(post.author);
const me = () => S.roster.members.find(m => m.id === S.self);
const drives = () => S.roster.driver === S.self;
const viewer = () => me()?.role === 'viewer';
const running = () => S.run?.status === '실행 중';
const label = name => name === 'general' ? '전체 대화' : name.startsWith('🔒') ? name.slice(3).replace(/ · [0-9a-f]{8}$/, '') : name;
const agents = () => S.agents.filter(a => a.startsWith('Centaur · '));
const levels = agent => agent?.endsWith('Codex') ? ['minimal', 'low', 'medium', 'high', 'xhigh'] : ['low', 'medium', 'high', 'xhigh', 'max'];
const reading = () => view.room && view.pane === 'chat' && !document.hidden;

function apply(w) {
  const first = !S;
  const changed = first || S.channel !== w.channel;
  S = Object.assign(S || { unread: {}, prefs: null, drafts: {}, tasks: null, attention: null, names: [], typing: {} }, {
    self: w.self, roster: w.roster, posts: w.posts, run: w.run, feeds: new Map(w.feeds.map(f => [f.id, f])), agents: w.agents,
    board: new Map((w.board || []).map(c => [c.id, c])), team: w.roomId, channel: w.channel, space: w.spaceId,
    suggestions: w.suggestions || [], efforts: w.efforts || {}, more: w.posts.length >= 100
  });
  if (w.publicChannels) {
    S.channels = [...new Set(['general', ...w.publicChannels, ...(w.privateChannels || [])])];
    S.unread = w.unread || {};
    S.prefs = w.rooms;
    S.names = w.previousNames || [];
    for (const [name, text] of Object.entries(w.drafts || {})) S.drafts[name] ??= text;
  }
  if (!S.names.includes(me().name)) S.names.push(me().name);
  S.typing = {};
  if (changed) { view.past = null; view.reply = null; ui.room = null; }
  ui.stick = true;
}

async function join() {
  try {
    apply(await invoke('JoinWeb', S?.channel ?? null, S?.team ?? null));
    const held = early;
    early = null;
    held.forEach(receive);
    tries = 0;
    render();
    refreshAttention();
    if (view.tab === 'tasks') refreshTasks();
  } catch (e) {
    if (e.message.includes('다시 로그인')) return logout(e.message);
    toast(e.message);
    drop();
    schedule();
    render();
  }
}

const events = {
  Space: apply,
  Roster(r) { S.roster = r; },
  Chat(post) {
    if (post.channel !== S.channel || S.posts.some(p => p.id === post.id)) return;
    S.posts.push(post);
    delete S.typing[post.author];
    if (!reading() && !mine(post)) S.unread[post.channel] = (S.unread[post.channel] || 0) + 1;
  },
  Marked(post) { const i = S.posts.findIndex(p => p.id === post.id); if (i >= 0) S.posts[i] = post; },
  Typing(name) { S.typing[name] = Date.now() + 4000; setTimeout(render, 4100); },
  Incoming(name) { S.unread[name] = (S.unread[name] || 0) + 1; },
  Unread(counts) { S.unread = counts; },
  Rooms(prefs) { S.prefs = prefs; },
  PublicChannel: addChannel, PrivateChannel: addChannel,
  SpaceDeleted(name) {
    S.channels = S.channels.filter(c => c !== name);
    if (S.channel !== name) return;
    if (view.room) { history.back(); toast('방이 삭제됐습니다.'); }
    invoke('OpenSpace', 'general').catch(e => toast(e.message));
  },
  Run(run) { S.run = run; if (view.tab === 'tasks' && !view.room && run.status !== '실행 중') refreshTasks(); },
  Feed(feed) { S.feeds.set(feed.id, feed); },
  EndFeed(id) { S.feeds.delete(id); },
  Card(card) { S.board.set(card.id, card); },
  Suggestions(list) { S.suggestions = list; },
  Sandbox(state) { S.agents = state.agents; },
  Attention() { refreshAttention(); if (view.tab === 'tasks') refreshTasks(); },
  async ControlRequest(who) {
    const channel = S.channel;
    const yes = await sheet(done => el('div', { className: 'stack' }, el('p', { className: 'text' }, `${who.name}님이 ${label(channel)}의 실행 제어권을 요청했습니다.`),
      el('div', { className: 'row end' }, el('button', { onclick: () => done(false) }, '거절'), el('button', { className: 'main', onclick: () => done(true) }, '넘기기'))));
    if (yes === null || S.channel !== channel || !drives()) return;
    act(null, () => yes ? invoke('Transfer', who.id) : invoke('DeclineControl', who.id));
  }
};
function addChannel(name) { if (!S.channels.includes(name)) S.channels.push(name); }

async function refreshAttention() {
  try { S.attention = await invoke('Attention'); render(); } catch { }
}
async function refreshTasks() {
  try { S.tasks = await invoke('AgentTasks'); render(); } catch (e) { toast(e.message); }
}

async function openRoom(name, pane = 'chat', job = null) {
  try {
    if (S.channel !== name) await invoke('OpenSpace', name);
    if (S.channel !== name) return false;
    addChannel(name);
    view.pane = pane;
    view.past = null;
    if (!view.room) { view.room = true; history.pushState('room', ''); }
    ui.stick = true;
    if (job && S.run?.id !== job) view.past = (await invoke('Runs')).find(r => r.id === job) || null;
    if (job && S.run?.id !== job && !view.past) toast('이 작업 기록은 보관 기간이 지났습니다.');
    render();
    return true;
  } catch (e) { toast(e.message); return false; }
}
addEventListener('popstate', () => { view.room = false; render(); });

async function follow(link) {
  const [, team, kind, id] = link.match(LINK);
  if (team.toUpperCase() !== S.team.toUpperCase()) return toast('다른 팀의 링크입니다.');
  await act(null, async () => {
    const place = await invoke('Locate', kind === 'run', id);
    if (!await openRoom(place.channel, place.run ? 'ai' : 'chat', place.run) || !place.message) return;
    for (let i = 0; i < 20 && S.more && !S.posts.some(p => p.id === place.message); i++) await earlier();
    ui.stick = false;
    render();
    const row = document.querySelector(`[data-post="${place.message}"]`);
    if (!row) return toast('메시지를 찾을 수 없습니다.');
    row.scrollIntoView({ block: 'center' });
    row.classList.add('flash');
    setTimeout(() => row.classList.remove('flash'), 1500);
  });
}

async function earlier() {
  const first = S.posts[0]?.id;
  if (!first) { S.more = false; return; }
  const batch = await invoke('Earlier', first);
  if (S.posts[0]?.id !== first) return;
  S.posts.unshift(...batch);
  S.more = batch.length >= 100;
}

// ---- Screens

const app = $('app');
const ui = { screen: '', home: null, room: null, stick: true };

function logout(message) {
  store.token = null;
  drop();
  clearTimeout(retry);
  S = null;
  ui.home = ui.room = null;
  Object.assign(view, { tab: 'rooms', room: false, pane: 'chat', past: null, reply: null });
  if ($('sheet').open) $('sheet').close();
  showLogin(message);
}

function showLogin(message) {
  ui.screen = 'login';
  const name = el('input', { autocomplete: 'username', autocapitalize: 'none', spellcheck: false, maxLength: 32, 'aria-label': '아이디', placeholder: '아이디' });
  const password = el('input', { type: 'password', autocomplete: 'current-password', maxLength: 128, 'aria-label': '비밀번호', placeholder: '비밀번호' });
  const error = el('p', { className: 'small state bad', role: 'alert' }, message || '');
  const submit = el('button', { className: 'main', type: 'submit' }, '로그인');
  app.replaceChildren(el('form', { className: 'login stack', onsubmit: async e => {
    e.preventDefault();
    submit.disabled = true;
    error.textContent = '';
    try {
      const reply = await fetch('/account', { method: 'POST', headers: { 'Content-Type': 'application/json' }, cache: 'no-store',
        body: JSON.stringify({ name: name.value.trim(), password: password.value }) });
      if (reply.ok) {
        store.token = (await reply.json()).token;
        password.value = '';
        tries = 0;
        ui.screen = '';
        app.replaceChildren(el('p', { className: 'login small' }, '연결하는 중…'));
        return connect();
      }
      error.textContent = reply.status === 429 ? '로그인 시도가 많습니다. 5분 뒤에 다시 시도하세요.' : '아이디 또는 비밀번호를 확인하세요.';
    } catch { error.textContent = '서버에 연결할 수 없습니다.'; }
    submit.disabled = false;
  } }, el('img', { src: '/icon.svg', alt: '' }), el('h1', {}, 'Collivon'), name, password, error, submit,
    el('p', { className: 'small' }, '가입과 비밀번호 변경은 PC 앱에서 할 수 있습니다.'),
    el('a', { className: 'small', href: 'https://github.com/kei-soft/Collivon-v2', target: '_blank', rel: 'noopener noreferrer' }, '소스 코드')));
}

function render() {
  if (!S || ui.screen === 'login') return;
  view.room ? renderRoom() : renderHome();
}

const count = n => n > 0 ? el('span', { className: 'badge' }, n > 99 ? '99+' : String(n)) : null;
const when = time => new Date(time).toLocaleString('ko-KR', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false });
const tokens = u => !u ? null : u.input + u.output === 0 ? `토큰 ${u.total.toLocaleString()}` :
  `토큰 입력 ${u.input.toLocaleString()}${u.cached ? ` (캐시 ${u.cached.toLocaleString()})` : ''} · 출력 ${u.output.toLocaleString()}`;

function renderHome() {
  ui.room = null;
  ui.screen = 'home';
  if (!ui.home) {
    ui.home = { head: el('header'), offline: el('div', { className: 'offline', role: 'status' }, '서버에 다시 연결하는 중…'), body: el('div', { className: 'scroll' }), nav: el('nav', { 'aria-label': '화면' }) };
  }
  const h = ui.home;
  if (h.head.parentNode !== app) app.replaceChildren(h.head, h.offline, h.body, h.nav);
  h.offline.hidden = ready;
  const attention = (S.attention || []).filter(a => a.attention).length;
  const muted = S.prefs?.muted || [];
  const unread = S.channels.reduce((sum, c) => sum + (muted.includes(c) ? 0 : S.unread[c] || 0), 0);
  fill(h.head, [view.tab, me().name], () => [el('h1', { className: 'grow' }, { rooms: '대화방', tasks: 'AI 작업', attention: '확인할 일' }[view.tab]),
    el('button', { className: 'flat clip', onclick: account }, me().name)]);
  const tab = (id, text, badge) => el('button', { 'aria-current': String(view.tab === id), onclick: () => {
    view.tab = id;
    h.body.scrollTop = 0;
    if (id === 'tasks') refreshTasks();
    if (id === 'attention') refreshAttention();
    render();
  } }, text, count(badge));
  fill(h.nav, [view.tab, unread, attention], () => [tab('rooms', '대화', unread), tab('tasks', 'AI 작업'), tab('attention', '확인할 일', attention)]);
  const top = h.body.scrollTop;
  if (view.tab === 'rooms') fill(h.body, ['rooms', S.channels, S.prefs, S.unread, view.showArchived], homeRooms);
  else if (view.tab === 'tasks') fill(h.body, ['tasks', S.tasks], homeTasks);
  else fill(h.body, ['attention', S.attention], homeAttention);
  h.body.scrollTop = top;
}

async function account() {
  const picks = Object.entries(themes).map(([key, name]) => el('button', { className: 'theme', 'aria-pressed': String(document.documentElement.dataset.theme === key), onclick: e => {
    setTheme(key);
    picks.forEach(p => p.setAttribute('aria-pressed', String(p === e.currentTarget)));
  } }, el('span', { className: `look t-${key}`, 'aria-hidden': 'true' }), name));
  if (await sheet(done => el('div', { className: 'stack' }, el('h1', {}, me().name), el('b', {}, '테마'), picks, el('p', { className: 'small' }, '테마와 로그아웃은 이 기기에만 적용됩니다.'),
    el('button', { className: 'bad', onclick: () => done(true) }, '로그아웃')))) logout();
}

function homeRooms() {
  const { muted = [], pinned = [], archived = [] } = S.prefs || {};
  const rank = c => archived.includes(c) ? 2 : pinned.includes(c) ? 0 : 1;
  const hidden = S.channels.filter(c => archived.includes(c)).length;
  const rows = S.channels.filter(c => view.showArchived || !archived.includes(c)).sort((a, b) => rank(a) - rank(b)).map(c =>
    el('button', { className: 'item row' + (archived.includes(c) ? ' off' : ''), onclick: e => act(e.currentTarget, () => openRoom(c)) },
      el('span', { className: 'grow clip' }, (c.startsWith('🔒') ? '🔒 ' : c === 'general' ? '' : '# ') + label(c)),
      el('span', { className: 'small' }, [pinned.includes(c) && '고정', muted.includes(c) && '알림 꺼짐', archived.includes(c) && '보관'].filter(Boolean).join(' · ')),
      muted.includes(c) ? null : count(S.unread[c])));
  if (hidden) rows.push(el('button', { className: 'flat', onclick: () => { view.showArchived = !view.showArchived; render(); } },
    view.showArchived ? '보관한 방 숨기기' : `보관한 방 ${hidden}개 보기`));
  return rows;
}

const active = t => t.status === '실행 중' || t.status === '응답 대기';
function homeTasks() {
  if (!S.tasks) return el('p', { className: 'small' }, '불러오는 중…');
  const groups = [['확인 필요', t => t.attention], ['실행 중', t => !t.attention && active(t)], ['최근', t => !t.attention && !active(t)]];
  const parts = groups.flatMap(([title, match]) => {
    const list = S.tasks.filter(match);
    return !list.length ? [] : [el('h2', {}, title), ...list.slice(0, 100).map(t => el('button', { className: 'item', onclick: e => act(e.currentTarget, () => openRoom(t.channel, 'ai', active(t) ? null : t.id)) },
      el('div', { className: 'clip' }, t.command), el('div', { className: 'small' }, `${label(t.channel)} · ${t.agent.replace('Centaur · ', '')} · ${t.author} · ${active(t) ? t.status : `${when(t.time)} · ${t.status}`}`)))];
  });
  return parts.length ? parts : el('p', { className: 'small' }, 'AI 작업이 없습니다. 방을 열고 ‘AI’에서 시작하세요.');
}

function homeAttention() {
  if (!S.attention) return el('p', { className: 'small' }, '불러오는 중…');
  if (!S.attention.length) return el('p', { className: 'small' }, '확인할 일이 없습니다.');
  return [el('div', { className: 'row end' }, el('button', { className: 'flat', onclick: e => act(e.currentTarget, async () => {
    await invoke('ReadAll'); S.unread = {}; await refreshAttention();
  }) }, '모두 읽음')), ...S.attention.map(a => el('button', { className: 'item' + (a.unread || a.attention ? '' : ' off'), onclick: e =>
    act(e.currentTarget, () => openRoom(a.channel, ['멘션', '비공개 대화', '답글'].includes(a.kind) ? 'chat' : 'ai')) },
  el('div', { className: 'row' }, el('span', { className: 'grow state' + (a.attention ? ' bad' : '') }, a.kind), el('span', { className: 'small' }, when(a.time))),
  el('div', { className: 'clip' }, a.text), el('div', { className: 'small clip' }, `${label(a.channel)} · ${a.author}`)))];
}

// ---- Room

function renderRoom() {
  ui.screen = 'room';
  if (!ui.room) ui.room = buildRoom();
  const r = ui.room;
  if (r.root[0].parentNode !== app) app.replaceChildren(...r.root);
  r.offline.hidden = ready;
  r.title.textContent = (S.channel === 'general' ? '' : S.channel.startsWith('🔒') ? '🔒 ' : '# ') + label(S.channel);
  r.sub.textContent = `접속 ${S.roster.members.length}명 · ` + (running() ? 'AI 작업 중' : S.roster.driver ? `제어권 ${drives() ? '나' : S.roster.members.find(m => m.id === S.roster.driver)?.name ?? ''}` : '제어권 없음');
  const open = S.suggestions.filter(s => s.status === '대기').length;
  r.chatTab.setAttribute('aria-selected', String(view.pane === 'chat'));
  r.aiTab.setAttribute('aria-selected', String(view.pane === 'ai'));
  const todo = (S.run?.pending ? 1 : 0) + open;
  fill(r.aiTab, todo, () => ['AI 작업', count(todo)]);
  r.chat.hidden = r.chatBox.hidden = view.pane !== 'chat';
  r.ai.hidden = r.aiBox.hidden = view.pane !== 'ai';
  if (view.pane === 'chat') drawChat(r); else drawAi(r);
}

function grow(area) { area.style.height = 'auto'; area.style.height = Math.min(160, area.scrollHeight + area.offsetHeight - area.clientHeight) + 'px'; }

function buildRoom() {
  const r = {};
  const pane = id => () => { view.pane = id; ui.stick = true; render(); };
  r.title = el('h1', { className: 'clip' });
  r.sub = el('div', { className: 'small clip' });
  r.offline = el('div', { className: 'offline', role: 'status' }, '서버에 다시 연결하는 중…');
  r.chatTab = el('button', { role: 'tab', onclick: pane('chat') }, '대화');
  r.aiTab = el('button', { role: 'tab', onclick: pane('ai') });
  r.more = el('button', { className: 'flat', onclick: e => act(e.currentTarget, async () => {
    const height = r.chat.scrollHeight;
    await earlier();
    ui.stick = false;
    render();
    r.chat.scrollTop += r.chat.scrollHeight - height;
  }) }, '이전 대화 더 보기');
  r.posts = el('div');
  r.chat = el('div', { className: 'scroll', onscroll: () => { ui.stick = r.chat.scrollHeight - r.chat.scrollTop - r.chat.clientHeight < 60; if (ui.stick) read(); } }, r.more, r.posts);
  r.reply = el('div', { className: 'row small' });
  r.typing = el('div', { className: 'small clip', 'aria-live': 'polite' });
  const channel = S.channel;
  let typed = 0, saving;
  r.text = el('textarea', { rows: 1, maxLength: 2000, placeholder: '메시지', 'aria-label': '메시지', value: S.drafts[channel] || '', oninput: () => {
    grow(r.text);
    S.drafts[channel] = r.text.value;
    clearTimeout(saving);
    saving = setTimeout(() => invoke('SaveDraft', channel, S?.drafts[channel] || '').catch(() => { }), 1000);
    if (r.text.value && Date.now() - typed > 2500) { typed = Date.now(); invoke('Typing').catch(() => { }); }
  }, onkeydown: e => {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && matchMedia('(pointer: fine)').matches) { e.preventDefault(); r.send.click(); }
  } });
  r.send = el('button', { className: 'strong', onclick: () => {
    const text = r.text.value.trim();
    if (!text) return;
    if (/^@(codex|claude)(\s|$)/i.test(text)) {
      const agent = agents().find(a => a.toLowerCase().endsWith(text.slice(1, 7).toLowerCase()));
      r.order.value = text.replace(/^@\w+\s*/, '');
      if (agent) r.agent.value = agent;
      view.pane = 'ai';
      render();
      grow(r.order);
      return toast('AI 요청은 여기에서 확인하고 보냅니다.');
    }
    act(r.send, async () => {
      await invoke('PostMessage', text, channel, view.reply?.id ?? null);
      typed = 0;
      clearTimeout(saving);
      if (r.text.value.trim() === text) { r.text.value = ''; S.drafts[channel] = ''; grow(r.text); }
      view.reply = null;
      ui.stick = true;
    });
  } }, '전송');
  r.chatBox = el('div', { className: 'compose' }, r.reply, r.typing, el('div', { className: 'row' }, el('div', { className: 'grow' }, r.text), r.send));

  r.ask = el('div');
  r.queue = el('div');
  r.back = el('button', { className: 'flat', onclick: () => { view.past = null; render(); } }, '현재 작업 보기');
  r.run = el('div');
  r.output = el('pre');
  r.log = el('details', { className: 'card' }, el('summary', {}, '기록'), r.output);
  r.live = el('div');
  r.ai = el('div', { className: 'scroll' }, r.back, r.run, r.ask, r.queue, r.live, r.log);
  r.agent = el('select', { 'aria-label': 'AI', onchange: () => render() });
  r.effort = el('select', { 'aria-label': '추론 강도', onchange: () => {
    const agent = r.agent.value, level = r.effort.value;
    act(r.effort, async () => { await invoke('SetEffort', agent, level); if (level) S.efforts[agent] = level; else delete S.efforts[agent]; });
  } });
  r.pick = el('div', { className: 'row' }, el('div', { className: 'grow' }, r.agent), el('div', { className: 'grow' }, r.effort));
  r.order = el('textarea', { rows: 1, maxLength: 2000, 'aria-label': 'AI 지시', oninput: () => grow(r.order) });
  r.go = el('button', { className: 'main', onclick: order });
  r.seat = el('button', { onclick: () => act(r.seat, async () => {
    if (S.roster.driver) { await invoke('RequestControl'); toast('제어권을 요청했습니다.'); } else await invoke('Transfer', S.self);
  }) });
  r.aiNote = el('div', { className: 'small' });
  r.aiBox = el('div', { className: 'compose stack' }, r.aiNote, r.pick, el('div', { className: 'row' }, el('div', { className: 'grow' }, r.order), r.go), r.seat);
  r.root = [el('header', {}, el('button', { className: 'flat', 'aria-label': '뒤로', onclick: () => history.back() }, '‹ 목록'), el('div', { className: 'grow' }, r.title, r.sub)),
    r.offline, el('div', { className: 'tabs', role: 'tablist' }, r.chatTab, r.aiTab), r.chat, r.chatBox, r.ai, r.aiBox];
  requestAnimationFrame(() => grow(r.text));
  return r;
}

const LINK = /collivon:\/\/([0-9A-Fa-f]{32})\/(message|run)\/([0-9a-f]{32})/;
function linked(text) {
  return text.split(/(https?:\/\/[^\s<>"']+|collivon:\/\/[0-9A-Fa-f]{32}\/(?:message|run)\/[0-9a-f]{32})/).map((part, i) => {
    if (i % 2 === 0) return part;
    if (LINK.test(part)) return el('button', { className: 'flat', onclick: () => follow(part) }, '링크 열기');
    return el('a', { href: part, target: '_blank', rel: 'noopener noreferrer' }, part);
  });
}

function drawChat(r) {
  const parents = new Set(S.posts.map(p => p.parent).filter(Boolean));
  const byId = new Map(S.posts.map(p => [p.id, p]));
  r.more.hidden = !S.more;
  const top = r.chat.scrollTop;
  const changed = fill(r.posts, S.posts, () => S.posts.filter(p => !p.deleted || parents.has(p.id)).map(p => {
    const quoted = p.parent && byId.get(p.parent);
    return el('div', { className: 'post' + (mine(p) ? ' mine' : '') + (p.deleted ? ' gone' : ''), 'data-post': p.id },
      el('div', { className: 'head' }, el('b', { className: 'clip' }, p.via ? `${p.author} · ${p.via} 요청` : p.author), el('span', {}, when(p.time) + (p.edited && !p.deleted ? ' · 수정됨' : '')),
        p.deleted ? null : el('button', { className: 'more', 'aria-label': '메시지 메뉴', onclick: () => postMenu(p) }, '⋯')),
      p.parent ? el('div', { className: 'quote small clip' }, quoted ? `${quoted.author} · ${quoted.deleted ? '삭제된 메시지' : quoted.text}` : '이전 메시지에 답글') : null,
      el('div', { className: 'text' }, p.deleted ? '삭제된 메시지입니다.' : linked(p.text)),
      p.file ? el('button', { className: 'file', onclick: e => act(e.currentTarget, () => download(p)) }, '내려받기') : null,
      p.feedback ? el('div', { className: 'small' }, p.feedback) : null);
  }));
  if (ui.stick) r.chat.scrollTop = r.chat.scrollHeight;
  else if (changed) r.chat.scrollTop = top;
  r.reply.hidden = !view.reply;
  if (view.reply) fill(r.reply, view.reply, () => [el('span', { className: 'grow clip' }, `답글 · ${view.reply.author} · ${view.reply.text}`),
    el('button', { className: 'flat', onclick: () => { view.reply = null; render(); } }, '취소')]);
  const names = Object.keys(S.typing).filter(n => S.typing[n] > Date.now());
  r.typing.textContent = !names.length ? '' : names.length > 2 ? '여러 명이 입력 중…' : names.join(', ') + '님이 입력 중…';
  r.send.disabled = !ready;
  if (ui.stick) read();
}

let readId = null;
function read() {
  const last = S.posts.at(-1);
  if (!reading() || !ready || !last || readId === last.id) return;
  readId = last.id;
  const channel = S.channel;
  invoke('ReadThrough', S.space, last.id).then(() => { if (S?.unread[channel]) { delete S.unread[channel]; } }).catch(() => { readId = null; });
}

async function postMenu(post) {
  const choice = await sheet(done => el('div', { className: 'stack menu' }, ['답글', '복사', ...(mine(post) ? [...(post.file ? [] : ['수정']), '삭제'] : [])].map(name =>
    el('button', { className: name === '삭제' ? 'bad' : '', onclick: () => done(name) }, name))));
  if (choice === '답글') { view.reply = post.parent ? S.posts.find(p => p.id === post.parent) || post : post; if (view.reply.parent) { view.reply = null; toast('원래 메시지를 먼저 불러오세요.'); } render(); ui.room?.text.focus(); }
  if (choice === '복사') navigator.clipboard?.writeText(post.text).then(() => toast('복사했습니다.'), () => toast('복사하지 못했습니다.'));
  if (choice === '삭제' && await ask('이 메시지를 삭제할까요? 모든 참여자의 화면에서 사라지며 되돌릴 수 없습니다.', '삭제', true)) act(null, () => invoke('EditMessage', post.id, null));
  if (choice === '수정') {
    const area = el('textarea', { rows: 4, maxLength: 2000, value: post.text, 'aria-label': '수정할 내용' });
    const text = await sheet(done => el('div', { className: 'stack' }, area, el('div', { className: 'row end' }, el('button', { onclick: () => done(null) }, '취소'),
      el('button', { className: 'main', onclick: () => done(area.value.trim() || null) }, '저장'))));
    if (text && text !== post.text) act(null, () => invoke('EditMessage', post.id, text));
  }
}

async function download(post) {
  const bytes = Uint8Array.from(atob(await invoke('DownloadFile', S.space, post.id)), c => c.charCodeAt(0));
  const url = URL.createObjectURL(new Blob([bytes], { type: 'application/octet-stream' }));
  const a = el('a', { href: url, download: post.file.name });
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 60000);
}

// ---- Agent work

function mode() {
  if (viewer()) return S.run?.agent?.startsWith('Centaur · ') ? 'suggest' : 'none';
  if (!S.roster.driver) return 'none';
  if (!drives()) return S.run?.agent?.startsWith('Centaur · ') ? 'suggest' : 'none';
  if (running()) return S.run.canSteer ? 'steer' : 'wait';
  return agents().length ? 'start' : 'off';
}

async function order() {
  const r = ui.room, text = r.order.value.trim(), kind = mode(), channel = S.channel, agent = r.agent.value;
  if (!text) return toast('내용을 입력하세요.');
  const sent = await act(r.go, async () => {
    if (kind === 'suggest') { await invoke('Suggest', text); toast('제안을 보냈습니다. 제어권자가 확인합니다.'); }
    else if (kind === 'steer') await invoke('Direct', S.run.id, text);
    else if (kind === 'start') { if (!await start(text, agent, channel)) throw new Error('작업을 시작하지 않았습니다.'); }
    else throw new Error('지금은 보낼 수 없습니다.');
  });
  if (sent && r.order.value.trim() === text) { r.order.value = ''; grow(r.order); }
}

const consent = (n, agent) => `${label(S.channel)}의 공유 파일 ${n}개, 접속자 이름, 최근 대화와 이 요청을 ${agent}에 전송해 작업을 시작할까요? 작업 중 이 방에 새로 올라오는 대화도 전달됩니다.`;
async function start(text, agent, channel) {
  const versions = await invoke('Versions', channel);
  if (!await ask(consent(Object.keys(versions).length, agent), '시작') || S.channel !== channel) return false;
  await invoke('CentaurRun', channel, agent, text, versions, null);
  view.past = null;
  return true;
}

function drawAi(r) {
  const kind = mode();
  const list = agents();
  if (r.agents !== list.join()) {
    r.agents = list.join();
    const keep = r.agent.value;
    r.agent.replaceChildren(...list.map(a => el('option', { value: a }, a.replace('Centaur · ', ''))));
    if (list.includes(keep)) r.agent.value = keep;
  }
  const state = r.agent.value + '|' + (S.efforts[r.agent.value] || '');
  if (r.level !== state) {
    r.level = state;
    r.effort.replaceChildren(el('option', { value: '' }, '강도 기본'), ...levels(r.agent.value).map(l => el('option', { value: l }, '강도 ' + l)));
    r.effort.value = S.efforts[r.agent.value] || '';
  }
  r.pick.hidden = kind !== 'start';
  r.order.hidden = r.go.hidden = kind === 'none' || kind === 'off';
  r.order.placeholder = { start: 'AI에게 시킬 일', steer: '추가 지시', suggest: '제어권자에게 제안할 지시', wait: '지시 전달 중' }[kind] || '';
  r.go.textContent = { start: '시작', steer: '지시', suggest: '제안', wait: '지시' }[kind] || '';
  r.go.disabled = !ready || kind === 'wait';
  r.seat.hidden = viewer() || drives();
  r.seat.textContent = S.roster.driver ? '제어권 요청' : '제어권 가져오기';
  r.aiNote.hidden = !(kind === 'none' || kind === 'off' || kind === 'suggest');
  r.aiNote.textContent = kind === 'off' ? '서버에서 Centaur 작업이 꺼져 있습니다.' : kind === 'suggest' ? `실행 제어권 · ${S.roster.members.find(m => m.id === S.roster.driver)?.name ?? '없음'}` :
    viewer() ? '열람 권한입니다. 이 방에서 AI 작업이 시작되면 지시를 제안할 수 있습니다.' : S.roster.driver ? 'AI 작업을 시작하려면 제어권을 요청하세요.' : 'AI 작업을 시작하려면 제어권을 가져오세요.';

  const ask = S.run?.pending;
  fill(r.ask, [ask, drives()], () => ask ? question(ask) : null);
  const waitingList = S.suggestions.filter(s => s.status === '대기');
  fill(r.queue, [waitingList, drives(), running()], () => waitingList.length ? [el('h2', {}, '팀원 제안'), waitingList.map(suggestion)] : null);
  r.back.hidden = !view.past;
  const shown = view.past || S.run;
  const card = shown?.cardId > 0 ? S.board.get(shown.cardId) : null;
  fill(r.run, [shown && { ...shown, output: '' }, shown && steps(shown, card)?.textContent, card, drives()], () => shown ? runCard(shown, card) : el('p', { className: 'small' }, '이 방에서 시작한 작업이 없습니다.'));
  const live = shown?.status === '실행 중';
  r.log.hidden = !shown?.output;
  if (r.logged !== `${shown?.id}|${live}`) { r.logged = `${shown?.id}|${live}`; r.log.open = live || !card; }
  if (r.output.textContent !== (shown?.output || '')) {
    const end = r.output.scrollHeight - r.output.scrollTop - r.output.clientHeight < 40;
    r.output.textContent = shown?.output || '';
    if (end) r.output.scrollTop = r.output.scrollHeight;
  }
  const feeds = view.past ? [] : [...S.feeds.values()].filter(f => f.text);
  fill(r.live, feeds, () => feeds.map(f => el('div', { className: 'card' }, el('div', { className: 'small' }, `${f.agent} · ${f.author} · ${f.state || '실시간'}`), el('div', { className: 'text' }, f.text))));
}

function question(ask) {
  const input = el('textarea', { rows: 2, maxLength: 4000, 'aria-label': '응답', placeholder: '응답', hidden: !ask.question || !drives() });
  const reply = text => e => act(e.currentTarget, () => invoke('Answer', ask.id, text()));
  return el('div', { className: 'card warn stack' }, el('b', {}, ask.title), el('div', { className: 'text' }, ask.detail), input,
    !drives() ? el('div', { className: 'small' }, '제어권자의 응답을 기다리고 있습니다.') : el('div', { className: 'row end' }, el('button', { onclick: reply(() => null) }, '거절'),
      el('button', { className: 'strong', onclick: e => ask.question && !input.value.trim() ? toast('응답을 입력하세요.') : reply(() => input.value)(e) }, ask.question ? '응답' : '한 번 허용')));
}

function suggestion(s) {
  return el('div', { className: 'card stack' }, el('div', { className: 'small' }, `${s.author} · ${when(s.time)}`), el('div', { className: 'text' }, s.text),
    drives() ? el('div', { className: 'row end' },
      el('button', { onclick: async e => {
        const button = e.currentTarget, note = el('input', { maxLength: 500, placeholder: '사유 (선택)', 'aria-label': '거절 사유' });
        const text = await sheet(done => el('div', { className: 'stack' }, el('p', {}, '제안을 거절할까요?'), note, el('div', { className: 'row end' },
          el('button', { onclick: () => done(null) }, '취소'), el('button', { className: 'main', onclick: () => done(note.value) }, '거절'))));
        if (text !== null) act(button, () => invoke('ResolveSuggestion', s.id, false, null, text, null));
      } }, '거절'),
      el('button', { className: 'main', onclick: async e => {
        const button = e.currentTarget, channel = S.channel, area = el('textarea', { rows: 4, maxLength: 2000, value: s.text, 'aria-label': '보낼 지시' });
        await act(button, async () => {
          const versions = running() ? null : await invoke('Versions', channel);
          const text = await sheet(done => el('div', { className: 'stack' }, el('p', { className: 'small text' }, versions ? consent(Object.keys(versions).length, S.run?.agent) : '실행 중인 AI에 이 지시를 보냅니다.'), area,
            el('div', { className: 'row end' }, el('button', { onclick: () => done(null) }, '취소'), el('button', { className: 'main', onclick: () => done(area.value.trim() || null) }, '보내기'))));
          if (text && S.channel === channel) await invoke('ResolveSuggestion', s.id, true, text, null, versions);
        });
      } }, '보내기')) : null);
}

// The same steps as the PC app, read from the work log.
function steps(run, card) {
  if (!run.agent?.startsWith('Centaur · ')) return null;
  const log = run.output || '';
  const edits = log.split('파일 변경 · ').length - 1;
  const checks = [...log.matchAll(/독립 검증 \d\/\d/g)];
  const worked = Math.max(log.lastIndexOf('에이전트 작업 중'), log.lastIndexOf('파일 변경 · '));
  const checking = checks.length > 0 && checks.at(-1).index > worked;
  const live = run.status === '실행 중' || run.status === '응답 대기';
  const review = card?.files > 0;
  const broken = !live && !review && /실패|중지|중단|오류|한도|끊김/.test(run.status);
  const at = live || broken ? checking ? 2 : worked >= 0 || run.pending ? 1 : 0 : review ? 3 : 4;
  const state = i => i < at ? 'done' : i > at ? 'next' : broken || run.pending || i === 3 ? 'wait' : 'now';
  const rows = [
    ['준비', at === 0 && live ? '작업 공간 여는 중' : '작업 공간'],
    ['작업', run.pending ? '답을 기다림' : at === 1 && broken ? run.status : edits ? `변경 ${edits}회` : at === 1 ? '진행 중' : ''],
    ['검증', at === 2 && broken ? run.status : checks.length ? `${checks.length}회 확인` : at > 2 ? '자동 검증 없음' : ''],
    ['팀 검토', review ? `작업 #${card.id}` : card?.stage === '완료' ? '반영됨' : at === 4 ? '바뀐 파일 없음' : '']];
  return el('ol', { className: 'steps' }, rows.map(([name, detail], i) => el('li', { className: state(i) }, el('b', {}, name), el('span', {}, detail))));
}

function runCard(run, card) {
  const live = run.status === '실행 중';
  const bad = /실패|거절|시간 초과|중단|오류/.test(run.status);
  return el('div', { className: 'card run' }, el('div', { className: 'row' }, el('span', { className: 'grow state' + (live ? '' : bad ? ' bad' : /완료|통과|성공/.test(run.status) ? ' good' : '') }, live && run.pending ? '응답 대기' : run.status),
    live && drives() ? el('button', { className: 'bad', onclick: async e => {
      const button = e.currentTarget;
      if (await ask('실행 중인 작업을 중지할까요?', '중지', true)) act(button, () => invoke('Cancel'));
    } }, '중지') : null),
  el('h2', { className: 'text' }, run.command),
  el('div', { className: 'small' }, [run.author, run.agent || 'Shell', run.effort && '강도 ' + run.effort, tokens(run.usage)].filter(Boolean).join(' · ')),
  steps(run, card),
  run.queuedInstruction ? el('div', { className: 'small' }, '전달 중 · ' + run.queuedInstruction) : null,
  card ? el('div', { className: 'stack' }, el('div', { className: 'text' }, card.detail), el('button', { onclick: e => act(e.currentTarget, () => changes(card)) }, `변경 파일 ${card.files}개 보기`),
    el('div', { className: 'small' }, `작업 보드 #${card.id} · ${card.stage}. 반영은 PC 앱의 작업 보드에서 합니다.`)) : null);
}

async function changes(card) {
  const files = await invoke('Changes', card.id, card.version);
  sheet(done => el('div', { className: 'stack' }, el('h1', {}, `변경 파일 ${files.length}개`), files.map(f => el('details', {}, el('summary', {}, f.name), el('pre', {}, f.text))),
    el('button', { onclick: () => done(null) }, '닫기')));
}

if (store.token) { app.replaceChildren(el('p', { className: 'login small' }, '연결하는 중…')); connect(); } else showLogin();
