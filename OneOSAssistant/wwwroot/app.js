const els = {
  user: document.getElementById('user-id'),
  role: document.getElementById('role'),
  newChat: document.getElementById('new-chat'),
  conversations: document.getElementById('conversations'),
  modules: document.getElementById('module-list'),
  module: document.getElementById('context-module'),
  entity: document.getElementById('context-entity'),
  route: document.getElementById('context-route'),
  title: document.getElementById('chat-title'),
  status: document.getElementById('chat-status'),
  transcript: document.getElementById('transcript'),
  composer: document.getElementById('composer'),
  input: document.getElementById('input'),
  prompts: document.querySelectorAll('#prompt-strip button'),
  trace: document.getElementById('metric-trace'),
  run: document.getElementById('metric-run'),
  intent: document.getElementById('metric-intent'),
  mode: document.getElementById('metric-mode'),
  tenant: document.getElementById('metric-tenant'),
  region: document.getElementById('metric-region'),
  graph: document.getElementById('agent-graph'),
  timeline: document.getElementById('run-timeline'),
  policy: document.getElementById('policy-list'),
  citationsSection: document.getElementById('citations-section'),
  citations: document.getElementById('citations'),
  modal: document.getElementById('approval-modal'),
  approvalList: document.getElementById('approval-list'),
  approvalReason: document.getElementById('approval-reason'),
  approve: document.getElementById('approve'),
  reject: document.getElementById('reject'),
  exportData: document.getElementById('export-data'),
  deleteData: document.getElementById('delete-data'),
  dataStatus: document.getElementById('data-status'),
};

let activeConversation = null;
let activeAssistant = null;
let architecture = null;
let toolRows = new Map();
let pendingApprovalCount = 0;

const storagePrefix = 'oneos-assistant:';
els.user.value = localStorage.getItem(storagePrefix + 'user') || els.user.value;
els.role.value = localStorage.getItem(storagePrefix + 'role') || els.role.value;
els.module.value = localStorage.getItem(storagePrefix + 'module') || els.module.value;

els.user.addEventListener('change', () => {
  localStorage.setItem(storagePrefix + 'user', els.user.value);
  refreshConversations();
});
els.role.addEventListener('change', () => {
  localStorage.setItem(storagePrefix + 'role', els.role.value);
  refreshConversations();
});
els.module.addEventListener('change', () => {
  localStorage.setItem(storagePrefix + 'module', els.module.value);
});

function headers(hasBody = false) {
  return {
    ...(hasBody ? { 'Content-Type': 'application/json' } : {}),
    'X-User-Id': els.user.value.trim() || 'maria.ops',
    'X-User-Role': els.role.value,
    'X-Tenant-Id': 'demo-rental-de',
  };
}

async function api(path, init = {}) {
  const res = await fetch(path, {
    ...init,
    headers: {
      ...headers(Boolean(init.body)),
      ...(init.headers || {}),
    },
  });
  if (!res.ok) throw new Error(`${res.status} ${res.statusText}: ${await res.text()}`);
  return res;
}

async function loadArchitecture() {
  const res = await api('/api/architecture');
  architecture = await res.json();
  renderModuleList(architecture.modules || []);
  renderGraph({ nodes: architecture.nodes || [], edges: architecture.edges || [] });
}

function renderModuleList(modules) {
  els.modules.innerHTML = '';
  for (const m of modules.filter(x => x.key !== 'orchestrator' && x.key !== 'policy')) {
    const li = document.createElement('li');
    li.innerHTML = `
      <span class="module-dot" style="background:${m.color}"></span>
      <div>
        <strong></strong>
        <small></small>
      </div>
    `;
    li.querySelector('strong').textContent = m.displayName;
    li.querySelector('small').textContent = m.agentName;
    els.modules.appendChild(li);
  }
}

async function refreshConversations() {
  els.conversations.innerHTML = '';
  try {
    const res = await api('/api/conversations');
    const items = await res.json();
    for (const c of items) renderConversation(c);
    if (items.length === 0) {
      const li = document.createElement('li');
      li.className = 'empty';
      li.textContent = 'No conversations yet';
      els.conversations.appendChild(li);
    }
  } catch (e) {
    setStatus(e.message, 'error');
  }
}

function renderConversation(c) {
  const li = document.createElement('li');
  li.dataset.id = c.id;
  if (activeConversation?.id === c.id) li.classList.add('active');
  li.innerHTML = `
    <div>
      <strong></strong>
      <small></small>
    </div>
    <button type="button" title="Delete">x</button>
  `;
  li.querySelector('strong').textContent = c.title;
  li.querySelector('small').textContent = `${c.turns} turns · ${c.runs} runs`;
  li.querySelector('button').addEventListener('click', async (ev) => {
    ev.stopPropagation();
    if (!confirm('Delete this conversation?')) return;
    await api(`/api/conversations/${c.id}`, { method: 'DELETE' });
    if (activeConversation?.id === c.id) clearConversation();
    await refreshConversations();
  });
  li.addEventListener('click', () => loadConversation(c.id));
  els.conversations.appendChild(li);
}

async function loadConversation(id) {
  const res = await api(`/api/conversations/${id}`);
  const c = await res.json();
  activeConversation = c;
  els.title.textContent = c.title;
  els.transcript.innerHTML = '';
  for (const item of c.transcript || []) appendMessage(item.role, item.text);
  for (const row of els.conversations.children) {
    row.classList.toggle('active', row.dataset.id === id);
  }
  setStatus('');
  els.input.focus();
}

function clearConversation() {
  activeConversation = null;
  els.title.textContent = 'Create a conversation';
  els.transcript.innerHTML = '';
}

els.newChat.addEventListener('click', createConversation);

async function createConversation() {
  const res = await api('/api/conversations', {
    method: 'POST',
    body: JSON.stringify({ title: `OneOS ${els.module.value} assistant` }),
  });
  const c = await res.json();
  await refreshConversations();
  await loadConversation(c.id);
}

for (const button of els.prompts) {
  button.addEventListener('click', () => {
    els.input.value = button.dataset.prompt || '';
    els.input.focus();
  });
}

els.composer.addEventListener('submit', async (ev) => {
  ev.preventDefault();
  if (!activeConversation) {
    await createConversation();
  }
  const message = els.input.value.trim();
  if (!message || !activeConversation) return;

  els.input.value = '';
  appendMessage('user', message);
  setSending(true);
  await streamPost(`/api/conversations/${activeConversation.id}/messages`, {
    message,
    context: currentContext(),
  });
  setSending(false);
});

function currentContext() {
  const module = els.module.value;
  return {
    route: els.route.value,
    module,
    entityType: module === 'vehicle' ? 'vehicle' : module === 'invoice' ? 'invoice' : 'subscription',
    entityId: els.entity.value,
    locale: 'de-DE',
    role: els.role.value,
  };
}

async function streamPost(url, body) {
  let res;
  try {
    res = await fetch(url, {
      method: 'POST',
      headers: headers(true),
      body: JSON.stringify(body),
    });
  } catch (e) {
    setStatus(`Network error: ${e.message}`, 'error');
    return;
  }

  if (!res.ok) {
    setStatus(`${res.status} ${res.statusText}`, 'error');
    return;
  }

  startAssistantBubble();
  setStatus('streaming...', 'streaming');

  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';

  while (true) {
    const { value, done } = await reader.read();
    if (done) break;
    buffer += decoder.decode(value, { stream: true });
    let idx;
    while ((idx = buffer.indexOf('\n\n')) !== -1) {
      const frame = buffer.slice(0, idx);
      buffer = buffer.slice(idx + 2);
      handleSseFrame(frame);
    }
  }

  setStatus('');
  await refreshConversations();
}

function handleSseFrame(frame) {
  const lines = frame.split('\n');
  let event = 'message';
  let data = '';
  for (const line of lines) {
    if (line.startsWith('event:')) event = line.slice(6).trim();
    if (line.startsWith('data:')) data += line.slice(5).trim();
  }

  let payload = {};
  try { payload = JSON.parse(data); } catch { payload = {}; }

  switch (event) {
    case 'start':
      onStart(payload);
      break;
    case 'route':
      onRoute(payload);
      break;
    case 'graph':
      renderGraph(payload);
      break;
    case 'policy':
      renderPolicy(payload.decisions || []);
      break;
    case 'tool-call':
      onToolCall(payload);
      break;
    case 'tool-result':
      onToolResult(payload);
      break;
    case 'citations':
      renderCitations(payload.items || []);
      break;
    case 'privacy':
      addTimeline('Privacy', `${payload.inbound || 0} inbound redaction(s), mode: ${payload.mode || 'n/a'}`, 'privacy');
      break;
    case 'usage':
      addTimeline('Cost', `tokens ${payload.totalTokens || '-'} · ${payload.estimatedCostEur || 'demo'}`, 'cost');
      break;
    case 'approval':
      showApproval(payload.requests || []);
      break;
    case 'approval-decision':
      addTimeline('Approval decision', payload.approved ? 'approved' : 'rejected', payload.approved ? 'ok' : 'blocked');
      break;
    case 'delta':
      if (payload.text) appendDelta(payload.text);
      break;
    case 'done':
      activeAssistant = null;
      break;
  }
}

function onStart(p) {
  toolRows = new Map();
  els.timeline.innerHTML = '';
  els.policy.innerHTML = '';
  els.citations.innerHTML = '';
  els.citationsSection.hidden = true;
  els.trace.textContent = p.traceId ? p.traceId.slice(0, 8) + '...' : '-';
  els.trace.title = p.traceId || '';
  els.run.textContent = p.runId || '-';
  els.tenant.textContent = p.tenantId || '-';
  els.region.textContent = p.region || '-';
  addTimeline('Start', `tenant ${p.tenantId || 'n/a'} · ${p.model || 'simulator'}`, 'start');
}

function onRoute(p) {
  els.intent.textContent = p.intent || '-';
  els.mode.textContent = p.executionMode || '-';
  addTimeline('Route', `${p.intent} · ${(p.moduleKeys || []).join(', ')}`, 'route');
}

function onToolCall(p) {
  const row = addTimeline(`Tool: ${p.name}`, JSON.stringify(p.arguments || {}, null, 2), 'tool');
  if (p.callId) toolRows.set(p.callId, row);
}

function onToolResult(p) {
  const row = p.callId ? toolRows.get(p.callId) : null;
  if (row) {
    row.classList.add(p.status === 'ok' ? 'ok' : 'blocked');
    const detail = row.querySelector('pre');
    if (detail) detail.textContent += `\n\nresult:\n${p.result || p.error || ''}`;
  } else {
    addTimeline('Tool result', p.result || p.error || '', p.status === 'ok' ? 'ok' : 'blocked');
  }
}

function renderGraph(graph) {
  const nodes = graph.nodes || [];
  const edges = graph.edges || [];
  els.graph.innerHTML = '';

  const nodeWrap = document.createElement('div');
  nodeWrap.className = 'graph-nodes';
  for (const n of nodes) {
    const div = document.createElement('div');
    div.className = `graph-node ${n.kind} ${n.status || 'idle'}`;
    div.innerHTML = `<strong></strong><small></small>`;
    div.querySelector('strong').textContent = n.label;
    div.querySelector('small').textContent = `${n.kind} · ${n.moduleKey}`;
    nodeWrap.appendChild(div);
  }

  const edgeList = document.createElement('ul');
  edgeList.className = 'graph-edges';
  for (const e of edges) {
    const li = document.createElement('li');
    li.textContent = `${e.from} -> ${e.to}${e.label ? ` · ${e.label}` : ''}`;
    edgeList.appendChild(li);
  }

  els.graph.appendChild(nodeWrap);
  els.graph.appendChild(edgeList);
}

function renderPolicy(decisions) {
  els.policy.innerHTML = '';
  if (!decisions.length) {
    const li = document.createElement('li');
    li.textContent = 'No tool policy decisions yet';
    els.policy.appendChild(li);
    return;
  }
  for (const d of decisions) {
    const li = document.createElement('li');
    li.className = d.requiresApproval ? 'requires' : 'allows';
    li.innerHTML = `<strong></strong><small></small>`;
    li.querySelector('strong').textContent = `${d.outcome} · ${d.toolName}`;
    li.querySelector('small').textContent = `${d.ruleName}: ${d.reason}`;
    els.policy.appendChild(li);
  }
}

function renderCitations(items) {
  els.citations.innerHTML = '';
  els.citationsSection.hidden = items.length === 0;
  for (const item of items) {
    const li = document.createElement('li');
    li.innerHTML = `<strong></strong><small></small><p></p>`;
    li.querySelector('strong').textContent = `${item.source}: ${item.title}`;
    li.querySelector('small').textContent = `${item.moduleKey} · score ${item.score} · ${item.url}`;
    li.querySelector('p').textContent = item.snippet || '';
    els.citations.appendChild(li);
  }
  if (items.length) addTimeline('Citations', `${items.length} support source(s) attached`, 'citation');
}

function addTimeline(label, detail, kind) {
  const li = document.createElement('li');
  li.className = `tl ${kind || ''}`;
  li.innerHTML = `<strong></strong><pre></pre>`;
  li.querySelector('strong').textContent = label;
  li.querySelector('pre').textContent = detail || '';
  els.timeline.appendChild(li);
  return li;
}

function startAssistantBubble() {
  activeAssistant = appendMessage('assistant', '');
}

function appendDelta(text) {
  if (!activeAssistant) startAssistantBubble();
  activeAssistant.querySelector('.body').textContent += text;
  els.transcript.scrollTop = els.transcript.scrollHeight;
}

function appendMessage(role, text) {
  const div = document.createElement('div');
  div.className = `msg ${role}`;
  div.innerHTML = `<div class="role"></div><div class="body"></div>`;
  div.querySelector('.role').textContent = role;
  div.querySelector('.body').textContent = text;
  els.transcript.appendChild(div);
  els.transcript.scrollTop = els.transcript.scrollHeight;
  return div;
}

function showApproval(requests) {
  pendingApprovalCount = requests.length;
  els.approvalList.innerHTML = '';
  for (const r of requests) {
    const li = document.createElement('li');
    li.textContent = `${r.tool} · ${r.module} · ${r.reason}`;
    els.approvalList.appendChild(li);
  }
  addTimeline('Approval required', `${requests.length} request(s) waiting`, 'approval');
  els.approvalReason.value = '';
  els.modal.showModal();
}

els.approve.addEventListener('click', () => submitApproval(true));
els.reject.addEventListener('click', () => submitApproval(false));

async function submitApproval(approved) {
  if (!activeConversation) return;
  els.modal.close();
  appendMessage('system', `${approved ? 'Approved' : 'Rejected'} ${pendingApprovalCount} request(s).`);
  setSending(true);
  await streamPost(`/api/conversations/${activeConversation.id}/approvals`, {
    approved,
    reason: els.approvalReason.value || null,
  });
  setSending(false);
}

els.exportData.addEventListener('click', async () => {
  setDataStatus('Exporting...');
  try {
    const res = await api('/api/users/me/export');
    const data = await res.json();
    const blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `oneos-${els.user.value || 'user'}-export.json`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
    setDataStatus(`Exported ${data.conversations?.length || 0} conversation(s).`);
  } catch (e) {
    setDataStatus(`Export failed: ${e.message}`);
  }
});

els.deleteData.addEventListener('click', async () => {
  if (!confirm('Delete all conversations for this demo user?')) return;
  setDataStatus('Deleting...');
  try {
    const res = await api('/api/users/me', { method: 'DELETE' });
    const out = await res.json();
    clearConversation();
    await refreshConversations();
    setDataStatus(`Deleted ${out.conversationsDeleted} conversation(s).`);
  } catch (e) {
    setDataStatus(`Delete failed: ${e.message}`);
  }
});

function setStatus(text, cls = '') {
  els.status.textContent = text || '';
  els.status.className = cls;
}

function setDataStatus(text) {
  els.dataStatus.textContent = text || '';
}

function setSending(sending) {
  els.composer.querySelector('button').disabled = sending;
}

loadArchitecture();
refreshConversations();
