// DevOps Assistant — minimal vanilla-JS client.
//
// Talks to the API in /api/* and renders SSE deltas to the transcript.
// Approval prompts surface in a <dialog> modal; the decision is POSTed back
// to /approvals and the SSE continuation streams the final assistant text.

const els = {
  user:        document.getElementById('user-id'),
  newChat:     document.getElementById('new-chat'),
  list:        document.getElementById('conversations'),
  title:       document.getElementById('chat-title'),
  status:      document.getElementById('chat-status'),
  transcript:  document.getElementById('transcript'),
  composer:    document.getElementById('composer'),
  input:       document.getElementById('input'),
  modal:       document.getElementById('approval-modal'),
  modalList:   document.getElementById('approval-list'),
  reason:      document.getElementById('approval-reason'),
  approve:     document.getElementById('approve'),
  reject:      document.getElementById('reject'),
  prompts:     document.querySelectorAll('#prompt-strip button'),
  activityLog: document.getElementById('activity-log'),
  timeline:    document.getElementById('run-timeline'),
  metricTrace: document.getElementById('metric-trace'),
  metricModel: document.getElementById('metric-model'),
  metricIn:    document.getElementById('metric-in'),
  metricOut:   document.getElementById('metric-out'),
  metricTotal: document.getElementById('metric-total'),
  metricPiiIn: document.getElementById('metric-pii-in'),
  metricPiiOut: document.getElementById('metric-pii-out'),
  citationsSection: document.getElementById('citations-section'),
  citations: document.getElementById('citations'),
  approvalHistorySection: document.getElementById('approval-history-section'),
  approvalHistory: document.getElementById('approval-history'),
  exportBtn: document.getElementById('export-data'),
  deleteBtn: document.getElementById('delete-data'),
  udStatus: document.getElementById('ud-status'),
};

let activeConv = null;
let activeAssistantEl = null;
// Map of tool callId → timeline <li>, so tool-result events can update the
// matching tool-call item rather than appending a separate row.
let toolCallEls = new Map();

// --- User-id persistence ---
els.user.value = localStorage.getItem('user-id') || 'alice';
els.user.addEventListener('change', () => {
  localStorage.setItem('user-id', els.user.value || 'anonymous');
  refreshConversations();
});

function userHeader() {
  return { 'X-User-Id': (els.user.value || 'anonymous').trim() };
}

// --- API calls ---
async function api(path, init = {}) {
  const res = await fetch(path, {
    ...init,
    headers: {
      ...(init.body ? { 'Content-Type': 'application/json' } : {}),
      ...userHeader(),
      ...(init.headers || {}),
    },
  });
  if (!res.ok) throw new Error(`${res.status} ${res.statusText}: ${await res.text()}`);
  return res;
}

async function refreshConversations() {
  els.list.innerHTML = '';
  try {
    const res = await api('/api/conversations');
    const items = await res.json();
    for (const c of items) renderConvListItem(c);
    if (!items.length) appendActivity('No conversations yet');
  } catch (e) {
    setStatus(`Failed to list conversations: ${e.message}`, 'error');
  }
}

function renderConvListItem(c) {
  const li = document.createElement('li');
  li.dataset.id = c.id;
  if (activeConv?.id === c.id) li.classList.add('active');
  li.innerHTML = `
    <div>
      <div>${escapeHtml(c.title)}</div>
      <div class="meta">${c.turns} turns · ${formatTime(c.createdAtUtc)}</div>
    </div>
  `;
  const del = document.createElement('button');
  del.textContent = 'x';
  del.title = 'Delete';
  del.addEventListener('click', async (ev) => {
    ev.stopPropagation();
    if (!confirm('Delete this conversation?')) return;
    await api(`/api/conversations/${c.id}`, { method: 'DELETE' });
    if (activeConv?.id === c.id) clearTranscript();
    await refreshConversations();
  });
  li.appendChild(del);
  li.addEventListener('click', () => loadConversation(c.id));
  els.list.appendChild(li);
}

async function loadConversation(id) {
  const res = await api(`/api/conversations/${id}`);
  const c = await res.json();
  activeConv = c;
  els.title.textContent = c.title;
  setStatus('');
  els.transcript.innerHTML = '';
  for (const t of c.transcript) appendMessage(t.role, t.text);
  for (const li of els.list.children) li.classList.toggle('active', li.dataset.id === id);
  appendActivity(`Loaded ${c.title}`);
  els.input.focus();
  await refreshApprovalHistory(id);
}

async function refreshApprovalHistory(convId) {
  els.approvalHistory.innerHTML = '';
  els.approvalHistorySection.hidden = true;
  try {
    const r = await api(`/api/conversations/${convId}/approvals/history`);
    const items = await r.json();
    if (!Array.isArray(items) || items.length === 0) return;
    for (const e of items) {
      const li = document.createElement('li');
      li.className = `ah ${e.approved ? 'ok' : 'rej'}`;
      const reason = e.reason ? ` — ${escapeHtml(e.reason)}` : '';
      li.innerHTML = `
        <div class="ah-head"></div>
        <div class="ah-tools"></div>
      `;
      li.querySelector('.ah-head').textContent =
        `${e.approved ? '✓ Approved' : '✗ Rejected'} · ${formatTime(e.at)}`;
      li.querySelector('.ah-tools').textContent =
        (Array.isArray(e.tools) ? e.tools.join(', ') : '') + (e.reason ? ` — ${e.reason}` : '');
      els.approvalHistory.appendChild(li);
    }
    els.approvalHistorySection.hidden = false;
  } catch { /* ignore */ }
}

function clearTranscript() {
  activeConv = null;
  els.title.textContent = 'Pick or create a conversation';
  els.transcript.innerHTML = '';
}

// --- New conversation ---
els.newChat.addEventListener('click', async () => {
  const title = prompt('Title (optional):', 'New conversation') || undefined;
  const res = await api('/api/conversations', {
    method: 'POST',
    body: JSON.stringify({ title }),
  });
  const c = await res.json();
  await refreshConversations();
  await loadConversation(c.id);
  appendActivity(`Created ${c.title}`);
});

// --- Send message ---
els.composer.addEventListener('submit', async (ev) => {
  ev.preventDefault();
  if (!activeConv) { alert('Pick or create a conversation first.'); return; }
  const text = els.input.value.trim();
  if (!text) return;
  els.input.value = '';
  appendMessage('user', text);
  appendActivity('User message sent');
  setSending(true);
  await streamPost(`/api/conversations/${activeConv.id}/messages`, { message: text });
  setSending(false);
});

for (const promptButton of els.prompts) {
  promptButton.addEventListener('click', () => {
    els.input.value = promptButton.dataset.prompt || '';
    els.input.focus();
  });
}

async function streamPost(url, body) {
  // Fetch with text/event-stream isn't natively typed in EventSource, but
  // ReadableStream handles SSE just fine.
  let res;
  try {
    res = await fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', ...userHeader() },
      body: JSON.stringify(body),
    });
  } catch (e) {
    setStatus(`Network error: ${e.message}`, 'error');
    return;
  }
  if (!res.ok) {
    if (res.status === 429) setStatus('Rate limit hit — wait a moment.', 'error');
    else setStatus(`${res.status} ${res.statusText}`, 'error');
    return;
  }

  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';

  setStatus('streaming…', 'streaming');
  appendActivity('Streaming started');
  startAssistantBubble();

  while (true) {
    const { value, done } = await reader.read();
    if (done) break;
    buffer += decoder.decode(value, { stream: true });

    // Parse SSE frames split by blank lines.
    let idx;
    while ((idx = buffer.indexOf('\n\n')) !== -1) {
      const frame = buffer.slice(0, idx);
      buffer = buffer.slice(idx + 2);
      handleSseFrame(frame);
    }
  }
  setStatus('', '');
  appendActivity('Streaming ended');
}

function handleSseFrame(frame) {
  const lines = frame.split('\n');
  let event = 'message';
  let data = '';
  for (const line of lines) {
    if (line.startsWith('event:')) event = line.slice(6).trim();
    else if (line.startsWith('data:')) data += line.slice(5).trim();
  }
  let parsed = null;
  try { parsed = JSON.parse(data); } catch { /* ignore */ }
  switch (event) {
    case 'start':
      onRunStart(parsed);
      break;
    case 'tool-call':
      onToolCall(parsed);
      break;
    case 'tool-result':
      onToolResult(parsed);
      break;
    case 'usage':
      onUsage(parsed);
      break;
    case 'privacy':
      onPrivacy(parsed);
      break;
    case 'citations':
      onCitations(parsed);
      break;
    case 'delta':
      if (parsed?.text) appendDelta(parsed.text);
      break;
    case 'approval':
      showApprovalModal(parsed.requests || []);
      appendActivity('Approval requested');
      addTimelineItem({ kind: 'approval', label: `Approval requested (${(parsed.requests || []).length})` });
      break;
    case 'error':
      setStatus(parsed?.message || 'error', 'error');
      appendActivity(parsed?.message || 'Stream error');
      addTimelineItem({ kind: 'error', label: parsed?.message || 'Stream error' });
      break;
    case 'done':
      finishAssistantBubble();
      refreshConversations();
      break;
  }
}

// --- Inspector: run timeline + metrics ---
function onRunStart(p) {
  toolCallEls = new Map();
  els.timeline.innerHTML = '';
  resetMetrics();
  resetCitations();
  if (p?.traceId) {
    els.metricTrace.textContent = p.traceId.slice(0, 8) + '…';
    els.metricTrace.title = p.traceId;
  }
  if (p?.model) els.metricModel.textContent = p.model;
  addTimelineItem({ kind: 'start', label: 'Run started' });
}

function onCitations(p) {
  const items = Array.isArray(p?.items) ? p.items : [];
  els.citations.innerHTML = '';
  if (items.length === 0) {
    els.citationsSection.hidden = true;
    return;
  }
  for (const c of items) {
    const li = document.createElement('li');
    li.className = 'citation';
    li.innerHTML = `
      <div class="cite-head"></div>
      <div class="cite-body"></div>
    `;
    li.querySelector('.cite-head').textContent =
      `${c.title}${typeof c.score === 'number' ? `  · score ${c.score}` : ''}`;
    li.querySelector('.cite-body').textContent = c.snippet || '';
    els.citations.appendChild(li);
  }
  els.citationsSection.hidden = false;
  addTimelineItem({
    kind: 'citations',
    label: `RAG · ${items.length} runbook${items.length === 1 ? '' : 's'} cited`,
  });
  appendActivity(`Cited ${items.length} runbook(s)`);
}

function resetCitations() {
  els.citations.innerHTML = '';
  els.citationsSection.hidden = true;
}

function onToolCall(p) {
  const li = addTimelineItem({
    kind: 'tool-call',
    label: `Tool · ${p.name || 'unknown'}`,
    detail: p.arguments ? JSON.stringify(p.arguments, null, 2) : null,
  });
  if (p?.callId) toolCallEls.set(p.callId, li);
  appendActivity(`Tool call: ${p.name}`);
}

function onToolResult(p) {
  const li = p?.callId ? toolCallEls.get(p.callId) : null;
  if (li) {
    li.classList.add(p.status === 'ok' ? 'ok' : 'err');
    const status = li.querySelector('.tl-status');
    if (status) status.textContent = p.status === 'ok' ? '✓' : '✗';
    const detailBody = li.querySelector('.tl-detail-body');
    if (detailBody) {
      detailBody.textContent += '\n\n' + (p.status === 'ok'
        ? `result:\n${p.result ?? ''}`
        : `error: ${p.error ?? ''}`);
    } else if (p.result || p.error) {
      attachDetail(li, p.status === 'ok' ? `result:\n${p.result}` : `error: ${p.error}`);
    }
  } else {
    addTimelineItem({
      kind: p.status === 'ok' ? 'tool-result' : 'tool-result err',
      label: `Tool result · ${p.callId?.slice(0, 8) || ''}`,
      detail: p.status === 'ok' ? p.result : p.error,
    });
  }
  appendActivity(`Tool ${p.status === 'ok' ? 'returned' : 'errored'}`);
}

function onUsage(p) {
  if (typeof p?.inputTokens === 'number') els.metricIn.textContent = p.inputTokens.toLocaleString();
  if (typeof p?.outputTokens === 'number') els.metricOut.textContent = p.outputTokens.toLocaleString();
  if (typeof p?.totalTokens === 'number') els.metricTotal.textContent = p.totalTokens.toLocaleString();
}

function onPrivacy(p) {
  const inbound = p?.inbound ?? 0;
  const outbound = p?.outbound ?? 0;
  const injections = p?.injectionsBlocked ?? 0;
  els.metricPiiIn.textContent = String(inbound);
  els.metricPiiOut.textContent = String(outbound);
  els.metricPiiIn.classList.toggle('warn', inbound > 0);
  els.metricPiiOut.classList.toggle('warn', outbound > 0);

  if (inbound > 0 || outbound > 0) {
    addTimelineItem({
      kind: 'privacy',
      label: `Privacy: ${inbound} redacted in, ${outbound} redacted out`,
    });
    appendActivity(`PII redacted (${inbound} in, ${outbound} out)`);
  }
  if (injections > 0) {
    addTimelineItem({
      kind: 'privacy err',
      label: `Injection attempt blocked (${injections})`,
    });
    appendActivity('Injection blocked');
  }
}

function resetMetrics() {
  els.metricTrace.textContent = '—';
  els.metricTrace.title = '';
  els.metricModel.textContent = '—';
  els.metricIn.textContent = '—';
  els.metricOut.textContent = '—';
  els.metricTotal.textContent = '—';
  els.metricPiiIn.textContent = '—';
  els.metricPiiIn.classList.remove('warn');
  els.metricPiiOut.textContent = '—';
  els.metricPiiOut.classList.remove('warn');
}

function addTimelineItem({ kind, label, detail }) {
  const li = document.createElement('li');
  li.className = `tl ${kind}`;
  li.innerHTML = `
    <span class="tl-status" aria-hidden="true"></span>
    <span class="tl-label"></span>
  `;
  li.querySelector('.tl-label').textContent = label;
  if (detail) attachDetail(li, detail);
  els.timeline.appendChild(li);
  return li;
}

function attachDetail(li, detail) {
  const toggle = document.createElement('button');
  toggle.type = 'button';
  toggle.className = 'tl-toggle';
  toggle.textContent = 'details';
  const body = document.createElement('pre');
  body.className = 'tl-detail-body';
  body.textContent = detail;
  body.hidden = true;
  toggle.addEventListener('click', () => {
    body.hidden = !body.hidden;
    toggle.textContent = body.hidden ? 'details' : 'hide';
  });
  li.appendChild(toggle);
  li.appendChild(body);
}

function startAssistantBubble() {
  activeAssistantEl = appendMessage('assistant', '');
}

function appendDelta(text) {
  if (!activeAssistantEl) startAssistantBubble();
  activeAssistantEl.querySelector('.body').textContent += text;
  els.transcript.scrollTop = els.transcript.scrollHeight;
}

function finishAssistantBubble() {
  activeAssistantEl = null;
}

function appendMessage(role, text) {
  const div = document.createElement('div');
  div.className = `msg ${role}`;
  div.innerHTML = `<div class="role">${role}</div><div class="body"></div>`;
  div.querySelector('.body').textContent = text;
  els.transcript.appendChild(div);
  els.transcript.scrollTop = els.transcript.scrollHeight;
  return div;
}

// --- Approval modal ---
let approvalRequests = [];
function showApprovalModal(requests) {
  approvalRequests = requests;
  els.modalList.innerHTML = '';
  for (const r of requests) {
    const li = document.createElement('li');
    li.textContent = `${r.tool}(${formatArgs(r.arguments)})`;
    els.modalList.appendChild(li);
  }
  els.reason.value = '';
  els.modal.showModal();
}

els.approve.addEventListener('click', (ev) => {
  ev.preventDefault();
  els.modal.close();
  submitApproval(true, els.reason.value || null);
});
els.reject.addEventListener('click', (ev) => {
  ev.preventDefault();
  els.modal.close();
  submitApproval(false, els.reason.value || null);
});

async function submitApproval(approved, reason) {
  setSending(true);
  appendMessage('system', approved
    ? `User approved ${approvalRequests.length} tool call(s).`
    : `User rejected ${approvalRequests.length} tool call(s).`);
  appendActivity(approved ? 'Approval granted' : 'Approval rejected');
  await streamPost(`/api/conversations/${activeConv.id}/approvals`, { approved, reason });
  setSending(false);
  if (activeConv) await refreshApprovalHistory(activeConv.id);
}

// --- GDPR rights controls (Phase E) ---
els.exportBtn.addEventListener('click', async () => {
  setUdStatus('Exporting…');
  try {
    const r = await api('/api/users/me/export');
    const json = await r.json();
    const blob = new Blob([JSON.stringify(json, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `user-data-${(els.user.value || 'anonymous').trim()}.json`;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    URL.revokeObjectURL(url);
    setUdStatus(`Exported ${json.conversations?.length ?? 0} conversation(s).`);
    appendActivity('Exported user data');
  } catch (e) {
    setUdStatus(`Export failed: ${e.message}`);
  }
});

els.deleteBtn.addEventListener('click', async () => {
  if (!confirm('Delete all conversations and approval history for this user? This cannot be undone.')) return;
  setUdStatus('Deleting…');
  try {
    const r = await api('/api/users/me', { method: 'DELETE' });
    const out = await r.json();
    setUdStatus(`Deleted ${out.conversationsDeleted} conversation(s) and ${out.approvalsDeleted} approval record(s).`);
    appendActivity('Deleted user data');
    clearTranscript();
    await refreshConversations();
    els.approvalHistorySection.hidden = true;
    els.approvalHistory.innerHTML = '';
  } catch (e) {
    setUdStatus(`Delete failed: ${e.message}`);
  }
});

function setUdStatus(text) {
  els.udStatus.textContent = text || '';
}

// --- Helpers ---
function formatArgs(args) {
  if (!args) return '';
  return Object.entries(args).map(([k, v]) => `${k}=${JSON.stringify(v)}`).join(', ');
}
function escapeHtml(s) {
  return (s || '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
function formatTime(iso) {
  try { return new Date(iso).toLocaleString(); } catch { return iso; }
}
function setStatus(text, cls = '') {
  els.status.textContent = text || '';
  els.status.className = cls;
}
function setSending(sending) {
  els.composer.querySelector('button').disabled = sending;
}
function appendActivity(text) {
  if (!els.activityLog) return;
  const li = document.createElement('li');
  li.textContent = `${new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}  ${text}`;
  els.activityLog.prepend(li);
  while (els.activityLog.children.length > 8) {
    els.activityLog.lastElementChild.remove();
  }
}

// Initial load.
refreshConversations();
