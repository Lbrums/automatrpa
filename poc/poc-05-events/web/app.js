// PoC-05 page: the ADR-008 event layer over Server-Sent Events (ADR-009). Disposable (DEC-50).
// Data from the API and from logs is untrusted: it only ever reaches the page through textContent (T-09).
const messages = {
  title: 'Execuções em tempo real', queue: 'Fila', runs: 'Execuções', logs: 'Log da tentativa',
  id: 'Execução', flow: 'Fluxo', folder: 'Pasta', state: 'Estado',
  live: 'Ao vivo', degraded: 'Atualização reduzida', login: 'Sessão encerrada. Entre novamente.',
  degradedBanner: 'Sem canal de eventos: a tela é atualizada a cada 3 segundos.',
  queueText: (n) => `${n} execuções aguardando vaga`,
};
const $ = (id) => document.getElementById(id);
const poc = (window.__poc = {
  received: 0, byType: {}, latencies: [], resets: 0, refetches: 0, mode: 'starting', opens: 0, errors: 0,
  violations: [], sessionExpiredAt: null, logLines: [], logEvents: {}, lastId: null, polls: 0,
});
document.addEventListener('securitypolicyviolation', (e) => poc.violations.push(`${e.violatedDirective} ${e.blockedURI}`));

for (const [id, key] of [['title', 'title'], ['queue-title', 'queue'], ['runs-title', 'runs'], ['logs-title', 'logs'],
  ['h-id', 'id'], ['h-flow', 'flow'], ['h-folder', 'folder'], ['h-state', 'state'], ['login-text', 'login']]) $(id).textContent = messages[key];

const runs = new Map();   // id -> { version, row }
const background = { headers: { 'X-Arp-Background': '1' } };

async function api(path, opts) {
  const r = await fetch(path, { credentials: 'same-origin', ...opts });
  if (r.status === 401) { sessionEnded(); throw new Error('unauthorized'); }
  return r.json();
}

function upsertRun(item) {
  const cur = runs.get(item.id);
  if (cur && cur.version >= item.version) return;   // older notice or snapshot overlap: ignore
  let row = cur?.row;
  if (!row) {
    row = document.createElement('tr');
    for (let i = 0; i < 4; i++) row.appendChild(document.createElement('td'));
    $('runs').prepend(row);
    while ($('runs').rows.length > 200) { const last = $('runs').lastElementChild; runs.delete(Number(last.dataset.id)); last.remove(); }
  }
  row.dataset.id = item.id;
  const cells = row.children;
  cells[0].textContent = item.id; cells[1].textContent = item.flow; cells[2].textContent = item.folder; cells[3].textContent = item.state;
  runs.set(item.id, { version: item.version, row });
}

async function snapshot() {
  poc.refetches++;
  const s = await api('/api/v1/runs?limit=100', background);
  for (const item of s.items.reverse()) upsertRun(item);
  refreshQueue();
  return s.position;
}

let queueTimer = null;
function refreshQueue() {
  if (queueTimer) return;
  queueTimer = setTimeout(async () => { queueTimer = null; const q = await api('/api/v1/queue', background); $('queue').textContent = messages.queueText(q.total); }, 200);
}

function setMode(mode) {
  poc.mode = mode;
  $('mode').textContent = messages[mode] ?? mode;
  $('banner').hidden = mode !== 'degraded';
  $('banner').textContent = messages.degradedBanner;
}

let es = null, failures = 0, pollTimer = null, retryTimer = null;
const types = ['run.state', 'step.state', 'attempt.state', 'queue.changed', 'agent.state'];

function onEvent(e) {
  // System clock, as the core's commit time: performance.timeOrigin drifts from it (seen in Firefox on Windows).
  const now = Date.now();
  const d = JSON.parse(e.data);
  poc.received++; poc.byType[e.type] = (poc.byType[e.type] ?? 0) + 1; poc.lastId = e.lastEventId;
  if (poc.latencies.length < 200000) poc.latencies.push(now - d.committedUs / 1000);
  if (e.type === 'run.state') upsertRun({ id: d.run, flow: d.flow, folder: d.folder, state: d.state, version: d.version });
  else if (e.type === 'queue.changed') refreshQueue();
}

function connect(position) {
  const url = position ? `/api/v1/events?lastEventId=${encodeURIComponent(position)}` : '/api/v1/events';
  es = new EventSource(url);
  es.onopen = () => { poc.opens++; failures = 0; stopPolling(); setMode('live'); };
  for (const t of types) es.addEventListener(t, onEvent);
  es.addEventListener('reset', async (e) => { poc.resets++; poc.lastId = e.lastEventId; await snapshot(); });
  es.addEventListener('session-expired', () => { sessionEnded(); });
  es.onerror = () => {
    poc.errors++;
    // CONNECTING: the browser retries by itself with Last-Event-ID. CLOSED: the server refused (e.g. 503).
    if (es.readyState === EventSource.CLOSED) {
      es = null;
      failures++;
      if (failures >= 3) startPolling();
      retryTimer = setTimeout(() => connect(poc.lastId), failures >= 3 ? 30000 : 1000 + Math.random() * 2000);
    }
  };
}

function startPolling() {
  if (pollTimer) return;
  setMode('degraded');
  pollTimer = setInterval(async () => { poc.polls++; const s = await api('/api/v1/runs?limit=100', background); for (const item of s.items.reverse()) upsertRun(item); }, 3000);
}
function stopPolling() { if (pollTimer) { clearInterval(pollTimer); pollTimer = null; } }

function sessionEnded() {
  if (poc.sessionExpiredAt) return;
  poc.sessionExpiredAt = Date.now();
  es?.close(); es = null; stopPolling(); clearTimeout(retryTimer);
  setMode('ended');
  $('main').hidden = true; $('login').hidden = false;
}

function openLogs(attempt) {
  $('logs-section').hidden = false;
  const src = new EventSource(`/api/v1/attempts/${encodeURIComponent(attempt)}/logs/stream`);
  const known = ['log', 'log-skipped', 'log-end', 'session-expired', 'forbidden'];
  for (const t of known) src.addEventListener(t, (e) => {
    poc.logEvents[t] = (poc.logEvents[t] ?? 0) + 1;
    if (t === 'log') for (const line of JSON.parse(e.data).lines) {
      poc.logLines.push(line.text);
      const div = document.createElement('div');
      div.textContent = line.text;
      $('logs').appendChild(div);
    }
    if (t === 'log-end' || t === 'forbidden') src.close();
    if (t === 'session-expired') { src.close(); sessionEnded(); }
  });
  src.onmessage = () => { poc.logEvents.unnamed = (poc.logEvents.unnamed ?? 0) + 1; };
}

async function start() {
  try { await api('/api/v1/me'); } catch { return; }
  $('main').hidden = false;
  const position = await snapshot();
  connect(position);
  const attempt = new URLSearchParams(location.search).get('attempt');
  if (attempt) openLogs(attempt);
}
start();
