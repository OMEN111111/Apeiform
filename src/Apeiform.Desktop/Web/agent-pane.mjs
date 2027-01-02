import { renderSafeMarkdown } from './markdown-safe.mjs';

const MIN_PANEL_WIDTH = 340;
const MAX_PANEL_WIDTH = 720;
const DEFAULT_PANEL_WIDTH = 420;
const POLL_INTERVAL_MS = 150;
const MAX_ATTACHED_NODES = 12;
const MAX_KIND_CHARS = 40;
const MAX_TITLE_CHARS = 80;
const MAX_SUMMARY_CHARS = 300;
const MAX_CONTEXT_JSON_BYTES = 8000;
const MAX_TOOL_PREVIEW_CHARS = 1200;
const DEFAULT_PERMISSION_TIMEOUT_MS = 120000;
const PERMISSION_MODES = ['plan', 'ask', 'auto-safe'];
const HISTORY_RECONCILE_RETRIES = 3;
const HISTORY_RECONCILE_DELAY_MS = 120;
const utf8Encoder = new TextEncoder();

const CONFIRMED_PERMISSION_REJECT_CODES = new Set([
  'permission-hash-mismatch',
  'permission-session-mismatch',
  'permission-project-mismatch',
  'permission-option-mismatch',
  'invalid-permission-decision',
  'invalid-payload',
  'access_denied',
]);

const UNKNOWN_PERMISSION_OUTCOME_CODES = new Set([
  'outcome-unknown',
  'service-disconnected',
  'service-unavailable',
  'service-start-failed',
  'local_io',
]);

const HIGH_RISK_PATTERN = /(?:^|[\W_])(exec|execute|eval|python|shell|bash|powershell|cmd|run_script|delete|remove|rm|unlink|write_file|delete_nodes)(?:$|[\W_])/i;
const WRITE_RISK_PATTERN = /(?:^|[\W_])(write|create|update|edit|modify|patch|place|bind|import|export|save|connect|disconnect|instantiate)(?:$|[\W_])/i;

function truncateText(value, maxChars) {
  const clean = String(value ?? '').replace(/\s+/g, ' ').trim();
  if (clean.length <= maxChars) return clean;
  return `${clean.slice(0, Math.max(0, maxChars - 1))}…`;
}

function redactLocalText(value) {
  return String(value ?? '')
    .replace(/Bearer\s+[A-Za-z0-9._\-~+/=]+/gi, 'Bearer [redacted]')
    .replace(/\b(?:sk-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z_\-]{20,})\b/g, '[redacted]')
    .replace(/(api[_-]?key|token|secret|authorization)\s*[:=]\s*[^\s,;"']+/gi, '$1=[redacted]');
}

function formatJsonPreview(raw) {
  if (raw == null || raw === '') return '';
  let text = typeof raw === 'string' ? raw : JSON.stringify(raw, null, 2);
  try {
    const parsed = typeof raw === 'string' ? JSON.parse(raw) : raw;
    text = JSON.stringify(parsed, null, 2);
  } catch {
    // Keep raw text if not valid JSON
  }
  text = redactLocalText(text);
  if (text.length > MAX_TOOL_PREVIEW_CHARS) {
    return `${text.slice(0, MAX_TOOL_PREVIEW_CHARS)}\n… (+${text.length - MAX_TOOL_PREVIEW_CHARS} chars)`;
  }
  return text;
}

export function inferToolRisk(toolName, title) {
  const name = String(toolName ?? '').trim();
  if (name === 'apeiform_blender_execute_python') return 'L3';
  if (name === 'apeiform_delete_nodes') return 'L2';
  const l2BlenderTools = new Set([
    'apeiform_blender_model_item',
    'apeiform_blender_model_items',
    'apeiform_blender_assemble_models',
    'apeiform_blender_apply_materials',
    'apeiform_blender_acceptance_export',
  ]);
  if (l2BlenderTools.has(name) && /覆盖|已确认|生成.*贴图|PBR 贴图|overwrite|confirmed|generate.*texture/i.test(String(title ?? ''))) return 'L2';
  if (
    name.startsWith('apeiform_get_')
    || name.startsWith('apeiform_list_')
    || name === 'apeiform_blender_status'
    || name === 'apeiform_blender_inspect_blend'
    || name === 'apeiform_blender_list_tasks'
  ) return 'L0';
  if (name.startsWith('apeiform_')) return 'L1';
  const combined = `${toolName ?? ''} ${title ?? ''}`;
  if (HIGH_RISK_PATTERN.test(combined)) return 'L3';
  if (WRITE_RISK_PATTERN.test(combined)) return 'L1';
  return 'L0';
}

function formatCountdown(msRemaining) {
  const secs = Math.max(0, Math.ceil(msRemaining / 1000));
  const m = Math.floor(secs / 60);
  const s = secs % 60;
  return m > 0 ? `${m}:${String(s).padStart(2, '0')}` : `${s}s`;
}

export function extractNodeContext(node, assetsById, text) {
  if (!node || !node.id) return null;
  const kind = node.kind || 'node';
  const asset = node.assetId ? assetsById?.get(node.assetId) : null;
  let title = truncateText(node.title || '', MAX_TITLE_CHARS);
  let summary = '';

  if (kind === 'text') {
    const role = node.textRole || 'normal';
    if (!title) title = text('node-text');
    const rolePrefix = role !== 'normal' ? `[${role}] ` : '';
    summary = truncateText(`${rolePrefix}${node.text || ''}`, MAX_SUMMARY_CHARS);
  } else if (kind === 'asset' || kind === 'task-output') {
    const assetName = asset?.name || '';
    if (!title) title = truncateText(assetName || text(`node-${kind}`), MAX_TITLE_CHARS);
    const parts = [];
    if (asset?.kind) parts.push(`type=${asset.kind}`);
    if (assetName) parts.push(`file=${truncateText(assetName, 60)}`);
    if (asset?.relativePath) parts.push(`path=${truncateText(asset.relativePath, 100)}`);
    if (node.outputStatus) parts.push(`status=${node.outputStatus}`);
    summary = truncateText(parts.join(', '), MAX_SUMMARY_CHARS);
  } else if (kind === 'generator') {
    const g = node.generator || {};
    const cat = g.category || 'image';
    if (!title) title = text(`generator-${cat}`);
    const parts = [`category=${cat}`];
    if (g.channel) parts.push(`channel=${g.channel}`);
    if (g.model) parts.push(`model=${truncateText(g.model, 60)}`);
    if (g.count != null) parts.push(`count=${g.count}`);
    if (g.parameters) parts.push(`params=${truncateText(g.parameters, 140)}`);
    summary = truncateText(parts.join(', '), MAX_SUMMARY_CHARS);
  } else if (kind === 'multiview') {
    if (!title) title = text('node-multiview');
    const filled = (node.multiView?.slots ?? []).filter((s) => s?.assetId).map((s) => s.view);
    summary = truncateText(`slots=${filled.length}/10 (${filled.join(', ')})`, MAX_SUMMARY_CHARS);
  } else if (kind === 'keyframe-pair') {
    if (!title) title = text('node-keyframe-pair');
    const kf = node.keyframes || {};
    const filled = [kf.firstAssetId ? 'first' : null, kf.lastAssetId ? 'last' : null].filter(Boolean);
    summary = `keyframes=${filled.join(', ') || 'empty'}`;
  } else if (kind === 'manifest') {
    if (!title) title = text('node-manifest');
    const ov = node._manifestOverview;
    if (ov) {
      const cats = ov.categoryCounts || {};
      const parts = [
        `items=${ov.totalItems ?? 0}`,
        `A=${cats.A ?? 0}/B=${cats.B ?? 0}/M=${cats.M ?? 0}`,
      ];
      if (ov.pendingApprovalCount > 0) parts.push(`pendingApproval=${ov.pendingApprovalCount}`);
      summary = truncateText(parts.join(', '), MAX_SUMMARY_CHARS);
    } else {
      summary = node.manifest?.manifestId ? `manifestId=${node.manifest.manifestId}` : 'unbound manifest';
    }
  } else if (kind === 'stage') {
    const st = node.stage || {};
    if (!title) title = text(`stage_${st.stageType || 'reference'}`);
    const parts = [`stage=${st.stageType || 'reference'}`, `status=${st.status || 'pending'}`];
    if (st.notes) parts.push(`notes=${truncateText(st.notes, 160)}`);
    summary = truncateText(parts.join(', '), MAX_SUMMARY_CHARS);
  } else if (kind === 'gate') {
    const gt = node.gate || {};
    if (!title) title = `${gt.gateCode || 'G4'} ${text('node-gate')}`;
    const parts = [`gate=${gt.gateCode || 'G4'}`, `status=${gt.status || 'pending'}`];
    if (gt.notes) parts.push(`notes=${truncateText(gt.notes, 160)}`);
    summary = truncateText(parts.join(', '), MAX_SUMMARY_CHARS);
  } else if (kind === 'group') {
    if (!title) title = text('node-group');
    summary = `group (collapsed=${Boolean(node.collapsed)})`;
  } else {
    if (!title) title = kind;
    summary = truncateText(node.text || '', MAX_SUMMARY_CHARS);
  }

  return {
    nodeId: String(node.id),
    kind: truncateText(redactLocalText(String(kind)).replace(/[\[\]]/g, ' '), MAX_KIND_CHARS) || 'node',
    title: redactLocalText(title),
    summary: redactLocalText(summary),
  };
}

export function extractManifestItemContext(item, manifestName = '') {
  if (!item || !item.itemId) return null;
  const dims = item.dimensions ? `${item.dimensions.length}x${item.dimensions.width}x${item.dimensions.height}${item.dimensions.unit || 'm'}` : '';
  const pivot = item.pivot?.convention || 'bottom_center';
  const route = item.source?.route || 'custom_modeling';
  const lic = item.source?.licenseType ? `(${item.source.licenseType})` : '';
  const deps = Array.isArray(item.dependsOnCodes) && item.dependsOnCodes.length ? `deps=[${item.dependsOnCodes.join(',')}]` : '';
  const tr = item.transform?.position ? `pos=[${item.transform.position.join(',')}]` : '';
  const pending = item.pendingApproval ? 'pendingApproval=true' : '';
  const parts = [
    manifestName ? `manifest=${truncateText(manifestName, 40)}` : '',
    `cat=${item.category}`,
    `status=${item.status}`,
    dims ? `dim=${dims}` : '',
    `pivot=${pivot}`,
    `source=${route}${lic}`,
    item.materialSlots?.length ? `matSlots=${item.materialSlots.length}` : '',
    deps,
    tr,
    pending,
    item.notes ? `notes=${truncateText(item.notes, 80)}` : '',
  ].filter(Boolean);
  return {
    nodeId: `manifest-item:${String(item.itemId)}`,
    kind: 'manifest-item',
    title: truncateText(redactLocalText(`${item.code} ${item.name}`), MAX_TITLE_CHARS),
    summary: truncateText(redactLocalText(parts.join(', ')), MAX_SUMMARY_CHARS),
  };
}

export function serializeAttachedContext(items) {
  if (!Array.isArray(items) || items.length === 0) return null;
  const trimmed = [];
  for (const raw of items.slice(0, MAX_ATTACHED_NODES)) {
    const entry = {
      nodeId: String(raw.nodeId ?? '').slice(0, 128),
      kind: truncateText(redactLocalText(String(raw.kind ?? 'node')).replace(/[\[\]]/g, ' '), MAX_KIND_CHARS) || 'node',
      title: truncateText(redactLocalText(raw.title ?? ''), MAX_TITLE_CHARS),
      summary: truncateText(redactLocalText(raw.summary ?? ''), MAX_SUMMARY_CHARS),
    };
    const candidate = JSON.stringify([...trimmed, entry]);
    if (utf8Encoder.encode(candidate).length > MAX_CONTEXT_JSON_BYTES) break;
    trimmed.push(entry);
  }
  return trimmed.length ? JSON.stringify(trimmed) : null;
}

export function classifyProviderStatus(provider) {
  if (!provider) return 'unknown';
  if (!provider.installed) return 'not-installed';
  if (!provider.implemented) return 'not-implemented';
  const auth = String(provider.authState || 'Unknown');
  if (auth === 'LoggedIn') return 'ready';
  if (auth === 'LoggedOut') return 'logged-out';
  return 'auth-unknown';
}

export function createAgentPane({
  byId,
  text,
  element,
  call,
  getProject,
  getCanvasId,
  getAssets,
  getSelectedNodes,
  getCanvasNode,
  getManifestOverview,
  getPanelWidth,
  savePanelWidth,
  openDialog,
  onOpenAgentSettings,
  onAgentCanvasMutated,
  onAgentCanvasUndone,
  onLocateCanvasNode,
  showNotice,
}) {
  const panel = byId('agent-panel');
  const resizeHandle = byId('agent-resize-handle');
  const topbarBtn = byId('topbar-agent-button');
  const floatingBtn = byId('agent-button');
  const closeBtn = byId('agent-close-btn');
  const sessionSelect = byId('agent-session-select');
  const sessionNewBtn = byId('agent-session-new');
  const sessionRenameBtn = byId('agent-session-rename');
  const sessionDeleteBtn = byId('agent-session-delete');
  const renameRow = byId('agent-rename-row');
  const renameInput = byId('agent-rename-input');
  const renameSaveBtn = byId('agent-rename-save');
  const renameCancelBtn = byId('agent-rename-cancel');
  const channelBanner = byId('agent-channel-banner');
  const noChannelBar = byId('agent-no-channel-bar');
  const openSettingsBtn = byId('agent-open-settings-btn');
  const composerPickers = byId('agent-composer-pickers');
  const channelSelect = byId('agent-composer-channel');
  const modelSelect = byId('agent-composer-model');
  const effortSelect = byId('agent-composer-effort');
  const permModeSelect = byId('agent-perm-mode-select');
  const messagesEl = byId('agent-messages');
  const permSlot = byId('agent-perm-slot');
  const contextBar = byId('agent-context-bar');
  const attachBtn = byId('agent-attach-btn');
  const chipsEl = byId('agent-context-chips');
  const promptInput = byId('agent-prompt-input');
  const sendBtn = byId('agent-send-btn');
  const stopBtn = byId('agent-stop-btn');
  const composerNote = byId('agent-composer-note');
  const deleteDialog = byId('agent-delete-dialog');
  const deleteTitleEl = byId('agent-delete-session-title');
  const deleteConfirmBtn = byId('agent-delete-confirm');

  let open = false;
  let panelWidth = clampWidth(getPanelWidth?.() ?? DEFAULT_PANEL_WIDTH);
  let channels = []; // Full registry list from agents.channels.list
  let channelsLoading = false;
  let channelsLoaded = false;
  let selectedChannelId = '';
  let selectedModelId = '';
  let selectedReasoningEffort = '';
  let pendingPermissionMode = 'ask';
  let sessions = [];
  let activeSessionId = null;
  let messages = [];
  let attachedNodes = [];
  let selectedCanvasNodes = [];

  // Runtime turn & event state isolated per sessionId -> turnState
  const activeTurnsBySession = new Map(); // sessionId -> { sessionId, turnId, assistantMessageId, content, thinking, toolCalls: Map, plan: [], status, errorCode, errorMessage }
  const completedTurnArtifacts = new Map(); // `${sessionId}:${turnId}` -> { toolCalls: Array, plan: Array }
  const turnCanvasSummaries = new Map(); // `${sessionId}:${turnId}` -> AgentTurnCanvasChangeRecord
  const undoingTurns = new Set();
  const pendingPermissions = new Map(); // requestId -> { info, state, expiresAtMs, errorText, decision }
  const submittedPermissionIds = new Set();
  let lastSequenceBySession = new Map();
  let pollTimer = null;
  let polling = false;
  let countdownTimer = null;
  let sending = false;
  let lastUserPromptBySession = new Map();
  let lastOpener = null;

  function getActiveTurn(sessionId = activeSessionId) {
    if (!sessionId) return null;
    return activeTurnsBySession.get(sessionId) ?? null;
  }

  function artifactKey(sessionId, turnId) {
    return `${sessionId || ''}:${turnId || ''}`;
  }

  function clampWidth(w) {
    const num = Number(w);
    if (!Number.isFinite(num) || num <= 0) return DEFAULT_PANEL_WIDTH;
    return Math.round(Math.min(MAX_PANEL_WIDTH, Math.max(MIN_PANEL_WIDTH, num)));
  }

  function applyWidth(w) {
    panelWidth = clampWidth(w);
    panel.style.setProperty('--agent-panel-width', `${panelWidth}px`);
  }

  function getEnabledChannels() {
    return channels.filter((c) => c.added && c.enabled);
  }

  function getSelectedChannel() {
    const enabled = getEnabledChannels();
    return enabled.find((c) => c.id === selectedChannelId) ?? enabled[0] ?? null;
  }

  function getAnyChannelById(id) {
    return channels.find((c) => c.id === id) ?? null;
  }

  function getSelectedProvider() {
    return getSelectedChannel();
  }

  function getActiveSession() {
    return sessions.find((s) => s.sessionId === activeSessionId) ?? null;
  }

  function copyToClipboard(str) {
    if (!str) return;
    if (navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(str).then(() => {
        showNotice?.(text('agentCopied'), 'info');
      }).catch(() => {});
    }
  }

  function isCurrentSessionStreaming() {
    const turn = getActiveTurn(activeSessionId);
    return Boolean(turn && turn.status === 'streaming');
  }

  function updateEntryBadges() {
    let anyRunning = false;
    for (const turn of activeTurnsBySession.values()) {
      if (turn.status === 'streaming') {
        anyRunning = true;
        break;
      }
    }
    let pendingCount = 0;
    for (const entry of pendingPermissions.values()) {
      if (entry.state === 'pending') pendingCount++;
    }
    for (const btn of [topbarBtn, floatingBtn]) {
      if (!btn) continue;
      btn.setAttribute('aria-expanded', String(open));
      btn.dataset.running = String(anyRunning);
      const badge = btn.querySelector('.agent-badge-count');
      if (badge) {
        badge.hidden = pendingCount === 0;
        badge.textContent = pendingCount > 0 ? String(pendingCount) : '';
      }
      const dot = btn.querySelector('.agent-running-dot');
      if (dot) dot.hidden = !anyRunning;
    }
  }

  function setOpen(nextOpen, { returnFocus = false, opener = null } = {}) {
    open = Boolean(nextOpen);
    if (open && opener) lastOpener = opener;
    panel.dataset.open = String(open);
    panel.setAttribute('aria-hidden', String(!open));
    panel.inert = !open;
    updateEntryBadges();
    if (open) {
      applyWidth(panelWidth);
      if (!channelsLoaded && !channelsLoading) {
        void refreshChannels();
      }
      if (getProject() && sessions.length === 0) {
        void refreshSessions();
      }
    } else if (returnFocus) {
      const target = (lastOpener && !lastOpener.hidden && !lastOpener.disabled) ? lastOpener : topbarBtn;
      target?.focus({ preventScroll: true });
    }
  }

  function toggle(opener = null) {
    setOpen(!open, { returnFocus: open, opener });
  }

  // ---- Channel Registry Sync (Settings-owned; Composer bottom switcher) ----

  function applyChannelsList(list) {
    channels = Array.isArray(list) ? list : [];
    channelsLoaded = true;
    const enabled = getEnabledChannels();
    if (!enabled.some((c) => c.id === selectedChannelId)) {
      const preferred = enabled.find((c) => c.isDefault)
        ?? enabled.find((c) => c.status === 'ready')
        ?? enabled[0]
        ?? null;
      selectedChannelId = preferred?.id ?? '';
      selectedModelId = preferred?.defaultModelId || preferred?.models?.[0]?.modelId || '';
    } else {
      const ch = getSelectedChannel();
      const models = ch?.models ?? [];
      if (models.length && !models.some((m) => m.modelId === selectedModelId)) {
        selectedModelId = ch?.defaultModelId || models.find((m) => m.isDefault)?.modelId || models[0].modelId;
      }
    }
    renderChannelControls();
    renderSessionControls();
    renderComposerState();
  }

  async function refreshChannels() {
    if (channelsLoading) return;
    channelsLoading = true;
    renderChannelControls();
    try {
      const list = await call('agents.channels.list');
      applyChannelsList(list);
    } catch (err) {
      channels = [];
      renderChannelBannerError(redactLocalText(err?.message || text('agentProbeFailed')));
    } finally {
      channelsLoading = false;
      renderChannelControls();
      renderComposerState();
    }
  }

  function channelStatusText(ch) {
    if (typeof ch === 'object' && ch !== null) {
      return ch.available ? text('settingsChStatusAvailable') : text('settingsChStatusUnavailable');
    }
    return ch === 'ready' ? text('settingsChStatusAvailable') : text('settingsChStatusUnavailable');
  }

  function getPermissionModeSupport() {
    const ch = getSelectedChannel();
    return ch?.permissionModes ?? null;
  }

  function activeSessionMode() {
    const session = getActiveSession();
    return session?.permissionMode || null;
  }

  function modeLabel(mode) {
    switch (mode) {
      case 'plan': return text('agentPermModePlan');
      case 'auto-safe': return text('agentPermModeAutoSafe');
      default: return text('agentPermModeAsk');
    }
  }

  function isModeSupported(support, mode) {
    if (!support) return mode === 'ask';
    return mode === 'plan' ? Boolean(support.plan)
      : mode === 'auto-safe' ? Boolean(support.autoSafe)
        : Boolean(support.ask);
  }

  function renderPermissionModeControls() {
    const ch = getSelectedChannel();
    const support = getPermissionModeSupport();
    const sessionMode = activeSessionMode();
    let effectiveMode = sessionMode || pendingPermissionMode || 'ask';
    if (support && !isModeSupported(support, effectiveMode)) {
      effectiveMode = isModeSupported(support, 'ask') ? 'ask' : 'plan';
    }
    const channelRunnable = Boolean(ch?.installed && ch?.implemented);
    const streaming = isCurrentSessionStreaming() || sending;

    permModeSelect.replaceChildren();
    for (const mode of PERMISSION_MODES) {
      const supported = isModeSupported(support, mode);
      const label = supported ? modeLabel(mode) : `${modeLabel(mode)} (${text('agentPermModeUnsupported')})`;
      const opt = new Option(label, mode);
      opt.disabled = !supported;
      if (mode === effectiveMode) opt.selected = true;
      permModeSelect.append(opt);
    }
    permModeSelect.disabled = !channelRunnable || !support || streaming;
    permModeSelect.title = text('agentPermModeLabel');
  }

  async function changePermissionMode(mode) {
    if (!PERMISSION_MODES.includes(mode)) return;
    const session = getActiveSession();
    const project = getProject();
    if (session && project?.manifestPath) {
      if (isCurrentSessionStreaming() || sending) {
        renderPermissionModeControls();
        showNotice?.(text('agentPermModeBusyHint'), 'warning');
        return;
      }
      try {
        const updated = await call('agents.sessions.mode', {
          manifestPath: project.manifestPath,
          sessionId: session.sessionId,
          permissionMode: mode,
          channelId: selectedChannelId || null,
          modelId: (modelSelect.disabled ? '' : (modelSelect.value || '')) || null,
        });
        const idx = sessions.findIndex((s) => s.sessionId === updated.sessionId);
        if (idx >= 0) sessions[idx] = updated;
        renderSessionControls();
        pendingPermissionMode = mode;
      } catch (err) {
        // I3: Restore all selectors back to authoritative persisted session state on failure.
        if (session.channelId) selectedChannelId = session.channelId;
        if (session.modelId) selectedModelId = session.modelId;
        renderChannelControls();
        renderPermissionModeControls();
        showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
      }
    } else {
      pendingPermissionMode = mode;
    }
    renderPermissionModeControls();
    renderComposerState();
  }

  async function persistChannelOrModelSwitch() {
    const session = getActiveSession();
    const project = getProject();
    const ch = getSelectedChannel();
    if (!session || !project?.manifestPath || !ch) return;
    if (isCurrentSessionStreaming() || sending) {
      renderChannelControls();
      showNotice?.(text('agentPermModeBusyHint'), 'warning');
      return;
    }
    const nextModel = modelSelect.disabled ? '' : (modelSelect.value || '');
    const support = ch.permissionModes;
    let nextMode = session.permissionMode || pendingPermissionMode || 'ask';
    if (support && !isModeSupported(support, nextMode)) {
      nextMode = isModeSupported(support, 'ask') ? 'ask' : 'plan';
    }
    try {
      const updated = await call('agents.sessions.mode', {
        manifestPath: project.manifestPath,
        sessionId: session.sessionId,
        permissionMode: nextMode,
        channelId: ch.id,
        modelId: nextModel || null,
      });
      const idx = sessions.findIndex((s) => s.sessionId === updated.sessionId);
      if (idx >= 0) sessions[idx] = updated;
      renderSessionControls();
      renderPermissionModeControls();
      showNotice?.(text('agentSwitchedTurnHint'), 'info');
    } catch (err) {
      // I3: Roll back dropdowns to authoritative persisted session channel/model/mode on backend gate rejection.
      if (session.channelId) selectedChannelId = session.channelId;
      if (session.modelId) selectedModelId = session.modelId;
      renderChannelControls();
      renderPermissionModeControls();
      renderComposerState();
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
    }
  }

  function renderChannelBannerError(msg) {
    channelBanner.replaceChildren();
    channelBanner.dataset.tone = 'error';
    channelBanner.hidden = false;
    channelBanner.append(element('span', 'agent-banner-text', msg));
  }

  function renderChannelControls() {
    const enabled = getEnabledChannels();
    const hasChannels = enabled.length > 0;
    noChannelBar.hidden = channelsLoading || hasChannels;
    composerPickers.hidden = !hasChannels && !channelsLoading;

    channelSelect.replaceChildren();
    if (channelsLoading && !channelsLoaded) {
      channelSelect.append(new Option(text('agentProbing'), ''));
      channelSelect.disabled = true;
      modelSelect.replaceChildren(new Option(text('agentModelsLoading'), ''));
      modelSelect.disabled = true;
      channelBanner.hidden = true;
      return;
    }

    if (!hasChannels) {
      channelSelect.append(new Option(text('agentNoProviders'), ''));
      channelSelect.disabled = true;
      modelSelect.replaceChildren(new Option(text('agentModelsUnavailable'), ''));
      modelSelect.disabled = true;
      channelBanner.hidden = true;
      renderPermissionModeControls();
      return;
    }

    const streaming = isCurrentSessionStreaming() || sending;
    channelSelect.disabled = streaming;
    for (const ch of enabled) {
      const suffix = !ch.available ? ` · ${channelStatusText(ch)}` : '';
      const opt = new Option(`${ch.displayName}${suffix}`, ch.id);
      if (ch.id === selectedChannelId) opt.selected = true;
      channelSelect.append(opt);
    }

    // Compact warning banner only when the currently chosen enabled channel is unavailable.
    const active = getSelectedChannel();
    channelBanner.replaceChildren();
    const bannerReasons = active && !active.available
      ? [active.unavailableReason, ...(active.warnings ?? [])].filter(Boolean)
      : [];
    if (bannerReasons.length) {
      channelBanner.hidden = false;
      channelBanner.dataset.tone = active.status === 'not_installed' ? 'error' : 'warning';
      channelBanner.append(element('span', 'agent-banner-text', [...new Set(bannerReasons)].join(' · ')));
      const cfgBtn = element('button', 'quiet agent-mini-btn', text('agentGoToSettingsBtn'));
      cfgBtn.type = 'button';
      cfgBtn.addEventListener('click', () => onOpenAgentSettings?.());
      channelBanner.append(cfgBtn);
    } else {
      channelBanner.hidden = true;
    }

    renderModelControls();
    renderPermissionModeControls();
  }

  function renderEffortControls() {
    if (!effortSelect) return;
    const active = getSelectedChannel();
    const streaming = isCurrentSessionStreaming() || sending;
    const modelObj = (active?.models ?? []).find((m) => m.modelId === selectedModelId) ?? null;
    const efforts = active?.modelParamCapabilities?.supportsReasoningEffort && Array.isArray(modelObj?.reasoningEfforts)
      ? modelObj.reasoningEfforts
      : [];
    if (!efforts.length) {
      effortSelect.hidden = true;
      effortSelect.replaceChildren();
      selectedReasoningEffort = '';
      return;
    }
    effortSelect.hidden = false;
    effortSelect.replaceChildren();
    if (!efforts.includes(selectedReasoningEffort)) {
      selectedReasoningEffort = efforts.includes(modelObj?.defaultReasoningEffort) ? modelObj.defaultReasoningEffort : efforts[0];
    }
    for (const tier of efforts) {
      const opt = new Option(`${text('agentReasoningEffortLabel')}: ${tier}`, tier);
      if (tier === selectedReasoningEffort) opt.selected = true;
      effortSelect.append(opt);
    }
    effortSelect.disabled = streaming;
  }

  function renderModelControls() {
    const active = getSelectedChannel();
    const streaming = isCurrentSessionStreaming() || sending;
    if (!active || !active.implemented || !active.installed) {
      modelSelect.replaceChildren(new Option(text('agentModelsUnsupported'), ''));
      modelSelect.disabled = true;
      renderEffortControls();
      return;
    }

    const list = active.models ?? [];
    const usableList = list.filter(isModelSelectable);
    if (usableList.length > 0) {
      modelSelect.replaceChildren();
      for (const m of usableList) {
        const label = m.displayName || m.modelId;
        modelSelect.append(new Option(label, m.modelId));
      }
      const fallback = (usableList.some((m) => m.modelId === active.defaultModelId) ? active.defaultModelId : null)
        || usableList.find((m) => m.verified !== false && m.isDefault)?.modelId
        || usableList.find((m) => m.verified !== false)?.modelId
        || usableList[0].modelId;
      const wanted = selectedModelId || fallback;
      const chosen = usableList.some((m) => m.modelId === wanted) ? wanted : fallback;
      selectedModelId = chosen;
      modelSelect.value = chosen;
      modelSelect.disabled = streaming;
    } else {
      selectedModelId = '';
      modelSelect.replaceChildren(new Option(text('agentModelsUnavailable'), ''));
      modelSelect.disabled = true;
      if (channelBanner.hidden) {
        channelBanner.replaceChildren();
        channelBanner.hidden = false;
        channelBanner.dataset.tone = 'warning';
        channelBanner.append(element('span', 'agent-banner-text', text('agentModelsEmptyGoSettings')));
        const cfgBtn = element('button', 'quiet agent-mini-btn', text('agentGoToSettingsBtn'));
        cfgBtn.type = 'button';
        cfgBtn.addEventListener('click', () => onOpenAgentSettings?.());
        channelBanner.append(cfgBtn);
      }
    }
    renderEffortControls();
  }

  // ---- Sessions (SQLite Project-Bound) ----

  async function refreshSessions(preferredSessionId = null) {
    const project = getProject();
    if (!project?.manifestPath) {
      sessions = [];
      activeSessionId = null;
      messages = [];
      stopPolling();
      renderSessionControls();
      renderMessages();
      renderComposerState();
      return;
    }

    try {
      const list = await call('agents.sessions.list', { manifestPath: project.manifestPath });
      sessions = Array.isArray(list) ? list : [];
      const targetId = preferredSessionId && sessions.some((s) => s.sessionId === preferredSessionId)
        ? preferredSessionId
        : (activeSessionId && sessions.some((s) => s.sessionId === activeSessionId)
          ? activeSessionId
          : sessions[0]?.sessionId ?? null);
      renderSessionControls();
      if (targetId) {
        await selectSession(targetId);
      } else {
        activeSessionId = null;
        messages = [];
        stopPolling();
        renderMessages();
        renderPermissions();
        renderComposerState();
      }
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
    }
  }

  async function selectSession(sessionId) {
    const project = getProject();
    if (!project?.manifestPath || !sessionId) return;
    stopPolling();
    activeSessionId = sessionId;
    renameRow.hidden = true;
    renderSessionControls();
    try {
      const history = await call('agents.sessions.history', {
        manifestPath: project.manifestPath,
        sessionId,
      });
      if (activeSessionId !== sessionId) return;
      messages = Array.isArray(history?.messages) ? history.messages : [];
      if (history?.session) {
        const idx = sessions.findIndex((s) => s.sessionId === sessionId);
        if (idx >= 0) sessions[idx] = history.session;
        const enabled = getEnabledChannels();
        if (history.session.channelId && enabled.some((c) => c.id === history.session.channelId)) {
          selectedChannelId = history.session.channelId;
          if (history.session.modelId) selectedModelId = history.session.modelId;
          renderChannelControls();
        }
      }
      // Check if this session has live events / active turn
      const batch = await call('agents.sessions.events', {
        manifestPath: project.manifestPath,
        sessionId,
        afterSequence: lastSequenceBySession.get(sessionId) ?? 0,
      });
      if (activeSessionId !== sessionId) return;
      if (batch) {
        ingestEventBatch(batch, sessionId);
        if (batch.active) startPolling(sessionId);
      }
      await refreshCanvasHistoryForSession(sessionId);
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
    }
    renderMessages();
    renderPermissions();
    renderPermissionModeControls();
    renderComposerState();
    updateEntryBadges();
  }

  function isModelSelectable(m) {
    return Boolean(m) && m.lastVerifiedOk !== false
      && (m.verified !== false || m.lastVerifiedOk === true || m.userConfirmed === true || m.isUserAdded === true);
  }

  function isChannelRunnable(ch) {
    if (!ch || !ch.added || !ch.enabled || !ch.implemented || !ch.installed) return false;
    if (!ch.hostRunning || !ch.dependencyReady) return false;
    const statusOk = Boolean(ch.available) || ch.status === 'ready';
    if (!statusOk) return false;
    const needsUsableModel = ['T3CodeCli', 'AntigravityViaT3', 'DshHeadless', 'CodexAppServer'].includes(ch.kind);
    if (needsUsableModel) {
      const usable = (ch.models ?? []).filter(isModelSelectable);
      if (usable.length === 0) return false;
    }
    return true;
  }

  function channelModeNoteFor(ch, mode) {
    const s = ch?.permissionModes;
    if (!s) return '';
    if (mode === 'plan') return s.planNote || '';
    if (mode === 'auto-safe') return s.autoSafeNote || '';
    return s.askNote || '';
  }

  async function createNewSession() {
    const project = getProject();
    if (!project?.manifestPath) return null;
    const ch = getSelectedChannel();
    if (!isChannelRunnable(ch)) {
      showNotice?.(ch?.warnings?.[0] || text('agentCannotCreateSession'), 'warning');
      return null;
    }
    const modelId = modelSelect.disabled ? '' : (modelSelect.value || ch.defaultModelId || '');
    const count = sessions.length + 1;
    const title = `${ch.displayName} ${text('agentSessionDefaultTitle')} #${count}`;
    try {
      const created = await call('agents.sessions.create', {
        manifestPath: project.manifestPath,
        channelId: ch.id,
        title,
        canvasId: getCanvasId?.() || null,
        modelId,
        permissionMode: permModeSelect.value || (ch.kind === 'DshHeadless' ? 'plan' : pendingPermissionMode) || 'ask',
      });
      sessions = [created, ...sessions];
      activeSessionId = created.sessionId;
      messages = [];
      lastSequenceBySession.set(created.sessionId, 0);
      renderSessionControls();
      renderMessages();
      renderPermissions();
      renderComposerState();
      promptInput.focus();
      return created;
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
      return null;
    }
  }

  function openRenameInline() {
    const session = getActiveSession();
    if (!session) return;
    renameInput.value = session.title || '';
    renameRow.hidden = false;
    renameInput.focus();
    renameInput.select();
  }

  async function commitRename() {
    const project = getProject();
    const session = getActiveSession();
    const nextTitle = renameInput.value.trim();
    if (!project?.manifestPath || !session || !nextTitle) {
      renameRow.hidden = true;
      return;
    }
    try {
      const updated = await call('agents.sessions.rename', {
        manifestPath: project.manifestPath,
        sessionId: session.sessionId,
        title: nextTitle,
      });
      const idx = sessions.findIndex((s) => s.sessionId === updated.sessionId);
      if (idx >= 0) sessions[idx] = updated;
      renameRow.hidden = true;
      renderSessionControls();
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
    }
  }

  function requestDeleteSession() {
    const session = getActiveSession();
    if (!session) return;
    deleteTitleEl.textContent = session.title || session.sessionId;
    openDialog(deleteDialog);
  }

  async function confirmDeleteSession() {
    const project = getProject();
    const session = getActiveSession();
    if (!project?.manifestPath || !session) return;
    const targetId = session.sessionId;
    try {
      await call('agents.sessions.delete', {
        manifestPath: project.manifestPath,
        sessionId: targetId,
      });
      deleteDialog.close();
      activeTurnsBySession.delete(targetId);
      for (const [reqId, item] of pendingPermissions) {
        if (item.info.sessionId === targetId) pendingPermissions.delete(reqId);
      }
      lastSequenceBySession.delete(targetId);
      sessions = sessions.filter((s) => s.sessionId !== targetId);
      activeSessionId = null;
      await refreshSessions(sessions[0]?.sessionId ?? null);
      showNotice?.(text('agentSessionDeleted'), 'info');
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
    }
  }

  function renderSessionControls() {
    const project = getProject();
    const provider = getSelectedProvider();
    const canCreate = Boolean(project && isChannelRunnable(provider));
    sessionNewBtn.disabled = !canCreate;
    sessionSelect.replaceChildren();

    if (!project) {
      sessionSelect.append(new Option(text('agentNeedProjectShort'), ''));
      sessionSelect.disabled = true;
      sessionRenameBtn.disabled = true;
      sessionDeleteBtn.disabled = true;
      return;
    }

    if (sessions.length === 0) {
      sessionSelect.append(new Option(text('agentNoSessions'), ''));
      sessionSelect.disabled = true;
      sessionRenameBtn.disabled = true;
      sessionDeleteBtn.disabled = true;
      return;
    }

    sessionSelect.disabled = false;
    for (const s of sessions) {
      const opt = new Option(s.title, s.sessionId);
      if (s.sessionId === activeSessionId) opt.selected = true;
      sessionSelect.append(opt);
    }
    const hasActive = Boolean(getActiveSession());
    sessionRenameBtn.disabled = !hasActive;
    sessionDeleteBtn.disabled = !hasActive;
  }

  // ---- Turn Execution, Event Polling & Cancellation ----

  async function sendPrompt(overridePrompt = null, options = {}) {
    const project = getProject();
    if (!project?.manifestPath || sending) return;

    const provider = options.channelId
      ? channels.find((item) => item.id === options.channelId) ?? null
      : getSelectedProvider();
    if (!isChannelRunnable(provider)) {
      showNotice?.(provider?.warnings?.[0] || text('agentCannotRunChannel'), 'warning');
      return;
    }

    const promptText = (overridePrompt !== null ? overridePrompt : promptInput.value).trim();
    if (!promptText) return;

    let session = getActiveSession();
    if (!session) {
      session = await createNewSession();
      if (!session) return;
    }

    const attachedContextJson = overridePrompt === null && !options.channelId ? serializeAttachedContext(attachedNodes) : null;
    const modelOverride = options.modelId ?? (modelSelect.disabled ? null : (modelSelect.value || null));
    const channelOverride = provider.id;

    sending = true;
    renderComposerState();
    try {
      const res = await call('agents.sessions.send', {
        manifestPath: project.manifestPath,
        sessionId: session.sessionId,
        prompt: promptText,
        channelOverride,
        modelOverride,
        attachedContextJson,
        waitForCompletion: false,
        reasoningEffort: options.reasoningEffort ?? (selectedReasoningEffort || null),
      });

      lastUserPromptBySession.set(session.sessionId, promptText);
      if (overridePrompt === null) {
        promptInput.value = '';
        autoSizeTextarea();
        attachedNodes = [];
        renderContextChips();
      }

      const nowIso = new Date().toISOString();
      messages = [
        ...messages,
        {
          messageId: res.userMessageId,
          sessionId: session.sessionId,
          turnId: res.turnId,
          sequence: messages.length + 1,
          role: 'user',
          contentMarkdown: promptText,
          attachedContextJson,
          status: 'completed',
          createdAt: nowIso,
          channelId: provider.id,
          channelName: provider.displayName,
          modelId: modelOverride || session.modelId,
        },
        {
          messageId: res.assistantMessageId,
          sessionId: session.sessionId,
          turnId: res.turnId,
          sequence: messages.length + 2,
          role: 'assistant',
          contentMarkdown: res.contentMarkdown || '',
          thinkingText: res.thinkingText || null,
          status: res.status || 'streaming',
          errorCode: res.errorCode || null,
          errorMessage: res.errorMessage || null,
          createdAt: nowIso,
          channelId: provider.id,
          channelName: provider.displayName,
          modelId: modelOverride || session.modelId,
        },
      ];

      const newTurn = {
        sessionId: session.sessionId,
        turnId: res.turnId,
        assistantMessageId: res.assistantMessageId,
        content: res.contentMarkdown || '',
        thinking: res.thinkingText || '',
        toolCalls: new Map(),
        plan: [],
        status: res.status || 'streaming',
        errorCode: res.errorCode || null,
        errorMessage: res.errorMessage || null,
      };
      activeTurnsBySession.set(session.sessionId, newTurn);

      if (Array.isArray(res.events) && res.events.length) {
        for (const evt of res.events) applyStreamEvent(evt, session.sessionId);
      }

      renderMessages(true);
      renderPermissions();
      updateEntryBadges();
      startPolling(session.sessionId);
      return { sessionId: session.sessionId, turnId: res.turnId };
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
      return null;
    } finally {
      sending = false;
      renderComposerState();
    }
  }

  async function cancelActiveTurn() {
    const project = getProject();
    const turn = getActiveTurn(activeSessionId);
    if (!project?.manifestPath || !turn) return;
    stopBtn.disabled = true;
    try {
      await call('agents.sessions.cancel', {
        manifestPath: project.manifestPath,
        sessionId: turn.sessionId,
        turnId: turn.turnId,
      });
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
    } finally {
      stopBtn.disabled = false;
    }
  }

  function startPolling(sessionId) {
    stopPolling();
    const tick = async () => {
      if (polling || activeSessionId !== sessionId) return;
      const project = getProject();
      if (!project?.manifestPath) {
        stopPolling();
        return;
      }
      polling = true;
      try {
        const afterSeq = lastSequenceBySession.get(sessionId) ?? 0;
        const batch = await call('agents.sessions.events', {
          manifestPath: project.manifestPath,
          sessionId,
          afterSequence: afterSeq,
        });
        if (activeSessionId !== sessionId) return;
        const hadEvents = Boolean(batch?.events?.length);
        if (batch) ingestEventBatch(batch, sessionId);

        if (batch && !batch.active) {
          stopPolling();
          const finishedTurnId = getActiveTurn(sessionId)?.turnId ?? null;
          await reconcileHistoryAfterTurn(sessionId, finishedTurnId);
          return;
        }
        if (hadEvents) {
          renderMessages(true);
          renderPermissions();
          updateEntryBadges();
        }
      } catch {
        // Transient poll error: stop only if session gone
      } finally {
        polling = false;
      }
      if (activeSessionId === sessionId && pollTimer !== null) {
        pollTimer = setTimeout(tick, POLL_INTERVAL_MS);
      }
    };
    pollTimer = setTimeout(tick, POLL_INTERVAL_MS);
    ensureCountdownTimer();
  }

  function stopPolling() {
    if (pollTimer !== null) {
      clearTimeout(pollTimer);
      pollTimer = null;
    }
  }

  function ensureCountdownTimer() {
    if (countdownTimer !== null) return;
    countdownTimer = setInterval(() => {
      let hasPending = false;
      let changed = false;
      const now = Date.now();
      for (const entry of pendingPermissions.values()) {
        if (entry.state === 'pending') {
          if (now >= entry.expiresAtMs) {
            entry.state = 'timeout';
            submittedPermissionIds.add(entry.info.requestId);
            changed = true;
          } else {
            hasPending = true;
          }
        }
      }
      if (changed || hasPending) {
        renderPermissions();
        updateEntryBadges();
      }
      if (!hasPending) {
        clearInterval(countdownTimer);
        countdownTimer = null;
      }
    }, 1000);
  }

  function ingestEventBatch(batch, expectedSessionId = null) {
    if (!batch) return;
    const sid = batch.sessionId;
    if (expectedSessionId && sid && sid !== expectedSessionId) return;
    if (typeof batch.lastSequence === 'number') {
      const prev = lastSequenceBySession.get(sid) ?? 0;
      lastSequenceBySession.set(sid, Math.max(prev, batch.lastSequence));
    }
    if (Array.isArray(batch.events)) {
      for (const evt of batch.events) applyStreamEvent(evt, expectedSessionId || sid);
    }
  }

  function ensureTurnState(evt, targetSessionId) {
    const sid = evt.sessionId || targetSessionId;
    if (!sid) return null;
    let turn = activeTurnsBySession.get(sid) ?? null;
    if (!turn || (evt.turnId && turn.turnId && turn.turnId !== evt.turnId)) {
      const msg = sid === activeSessionId
        ? (messages.findLast?.((m) => m.role === 'assistant' && (!evt.turnId || m.turnId === evt.turnId)) ?? null)
        : null;
      turn = {
        sessionId: sid,
        turnId: evt.turnId,
        assistantMessageId: msg?.messageId ?? null,
        content: msg?.contentMarkdown || '',
        thinking: msg?.thinkingText || '',
        toolCalls: new Map(),
        plan: [],
        status: 'streaming',
        errorCode: null,
        errorMessage: null,
      };
      activeTurnsBySession.set(sid, turn);
    }
    return turn;
  }

  function matchesTargetTurn(turn, evt) {
    if (!turn) return false;
    if (evt.sessionId && turn.sessionId && evt.sessionId !== turn.sessionId) return false;
    if (evt.turnId && turn.turnId && evt.turnId !== turn.turnId) return false;
    return true;
  }

  function applyStreamEvent(evt, expectedSessionId = null) {
    if (!evt) return;
    const sid = evt.sessionId || expectedSessionId;
    if (expectedSessionId && evt.sessionId && evt.sessionId !== expectedSessionId) return;
    if (!sid) return;

    const kind = evt.kind;
    if (kind === 'TextDelta' && evt.deltaText) {
      const turn = ensureTurnState(evt, sid);
      if (!turn) return;
      turn.content += evt.deltaText;
      syncStreamingMessage(turn);
    } else if (kind === 'ThinkingDelta' && evt.deltaText) {
      const turn = ensureTurnState(evt, sid);
      if (!turn) return;
      turn.thinking += evt.deltaText;
      syncStreamingMessage(turn);
    } else if (kind === 'ToolCallStart' || kind === 'ToolCallUpdate' || kind === 'ToolCallResult') {
      if (evt.toolCall) {
        const turn = ensureTurnState(evt, sid);
        if (!turn) return;
        const prev = turn.toolCalls.get(evt.toolCall.callId) || {};
        turn.toolCalls.set(evt.toolCall.callId, {
          callId: evt.toolCall.callId,
          toolName: evt.toolCall.toolName || prev.toolName || 'tool',
          kind: evt.toolCall.kind || prev.kind || null,
          title: evt.toolCall.title || prev.title || null,
          status: evt.toolCall.status || (kind === 'ToolCallStart' ? 'running' : prev.status || 'running'),
          argumentsJson: evt.toolCall.argumentsJson ?? prev.argumentsJson ?? null,
          resultJson: evt.toolCall.resultJson ?? prev.resultJson ?? null,
          canvasChange: evt.canvasChange ?? prev.canvasChange ?? null,
        });
        if (evt.canvasChange) {
          mergeLiveCanvasChange(sid, turn.turnId, evt.canvasChange);
          onAgentCanvasMutated?.(evt.canvasChange);
        }
      }
    } else if (kind === 'Plan' && Array.isArray(evt.plan)) {
      const turn = ensureTurnState(evt, sid);
      if (!turn) return;
      turn.plan = evt.plan;
    } else if (kind === 'PermissionRequest' && evt.permission) {
      const p = evt.permission;
      if (p.sessionId && p.sessionId !== sid) return;
      if (!pendingPermissions.has(p.requestId)) {
        const expiresAtMs = p.expiresAt ? Date.parse(p.expiresAt) : (Date.now() + DEFAULT_PERMISSION_TIMEOUT_MS);
        pendingPermissions.set(p.requestId, {
          info: { ...p, sessionId: p.sessionId || sid },
          state: 'pending',
          expiresAtMs: Number.isFinite(expiresAtMs) ? expiresAtMs : (Date.now() + DEFAULT_PERMISSION_TIMEOUT_MS),
          errorText: null,
          decision: null,
        });
        ensureCountdownTimer();
      }
    } else if (kind === 'Status') {
      if ((evt.stopReason === 'timeout' || evt.deltaText === 'permission_timeout') && evt.permission?.requestId) {
        const existing = pendingPermissions.get(evt.permission.requestId);
        if (existing && existing.info.sessionId === sid && existing.state === 'pending') {
          existing.state = 'timeout';
          submittedPermissionIds.add(evt.permission.requestId);
        }
      } else if (evt.deltaText === 'waiting_for_input' || evt.stopReason === 'waiting_for_input') {
        const turn = activeTurnsBySession.get(sid);
        if (matchesTargetTurn(turn, evt)) {
          turn.status = 'waiting';
          turn.errorCode = evt.errorCode || 't3-waiting-for-input';
          turn.errorMessage = redactLocalText(evt.errorMessage || text('agentWaitingHint'));
          syncStreamingMessage(turn);
          snapshotTurnArtifacts(turn);
        }
      } else if (evt.deltaText === 'cancelled') {
        const turn = activeTurnsBySession.get(sid);
        if (matchesTargetTurn(turn, evt)) {
          turn.status = 'cancelled';
          syncStreamingMessage(turn);
          snapshotTurnArtifacts(turn);
        }
      }
    } else if (kind === 'Completed') {
      const turn = activeTurnsBySession.get(sid);
      if (matchesTargetTurn(turn, evt)) {
        turn.status = evt.stopReason === 'cancelled' ? 'cancelled'
          : evt.stopReason === 'waiting_for_input' ? 'waiting'
          : 'completed';
        syncStreamingMessage(turn);
        snapshotTurnArtifacts(turn);
      }
    } else if (kind === 'Error') {
      const existing = activeTurnsBySession.get(sid);
      if (existing && evt.turnId && existing.turnId && existing.turnId !== evt.turnId) return;
      const turn = ensureTurnState(evt, sid);
      if (!turn) return;
      turn.status = 'error';
      turn.errorCode = evt.errorCode || 'agent-error';
      turn.errorMessage = redactLocalText(evt.errorMessage || text('genericError'));
      syncStreamingMessage(turn);
      snapshotTurnArtifacts(turn);
    }
  }

  function snapshotTurnArtifacts(turn) {
    if (!turn?.turnId) return;
    const tools = [...turn.toolCalls.values()];
    const plan = [...(turn.plan || [])];
    if (tools.length || plan.length) {
      completedTurnArtifacts.set(artifactKey(turn.sessionId, turn.turnId), { toolCalls: tools, plan });
    }
  }

  function syncStreamingMessage(turn) {
    if (!turn || turn.sessionId !== activeSessionId) return;
    const idx = messages.findIndex((m) =>
      (turn.assistantMessageId && m.messageId === turn.assistantMessageId) ||
      (m.role === 'assistant' && m.turnId === turn.turnId));
    if (idx >= 0) {
      messages[idx] = {
        ...messages[idx],
        contentMarkdown: turn.content,
        thinkingText: turn.thinking || null,
        status: turn.status,
        errorCode: turn.errorCode,
        errorMessage: turn.errorMessage,
      };
    }
  }

  async function reconcileHistoryAfterTurn(sessionId, completedTurnId = null) {
    const turn = activeTurnsBySession.get(sessionId);
    if (turn) {
      snapshotTurnArtifacts(turn);
      activeTurnsBySession.delete(sessionId);
    }
    const project = getProject();
    if (project?.manifestPath && activeSessionId === sessionId) {
      for (let attempt = 0; attempt <= HISTORY_RECONCILE_RETRIES; attempt++) {
        try {
          const history = await call('agents.sessions.history', {
            manifestPath: project.manifestPath,
            sessionId,
          });
          if (activeSessionId !== sessionId) return;
          if (Array.isArray(history?.messages)) {
            messages = history.messages;
            const stillStreaming = completedTurnId
              ? messages.some((m) => m.role === 'assistant' && m.turnId === completedTurnId && m.status === 'streaming')
              : false;
            if (!stillStreaming || attempt === HISTORY_RECONCILE_RETRIES) break;
          } else {
            break;
          }
        } catch {
          break;
        }
        await new Promise((r) => setTimeout(r, HISTORY_RECONCILE_DELAY_MS));
      }
      await refreshCanvasHistoryForSession(sessionId);
    }
    renderMessages(true);
    renderPermissions();
    renderComposerState();
    updateEntryBadges();
  }

  function mergeLiveCanvasChange(sessionId, turnId, change) {
    if (!sessionId || !turnId || !change) return;
    const key = artifactKey(sessionId, turnId);
    const existing = turnCanvasSummaries.get(key);
    if (!existing) {
      turnCanvasSummaries.set(key, {
        sessionId,
        turnId,
        canvasId: change.canvasId,
        createdNodeIds: [...(change.addedNodeIds ?? [])],
        modifiedNodeIds: [...(change.modifiedNodeIds ?? [])],
        deletedNodeIds: [...(change.deletedNodeIds ?? [])],
        addedEdgesCount: change.addedEdges ?? 0,
        removedEdgesCount: change.removedEdges ?? 0,
        manifestItemsChangedCount: change.manifestItemsChanged ?? 0,
        undone: false,
        invalidated: false,
        createdManifestIds: [...(change.createdManifestIds ?? [])],
        affectedManifestIds: [...(change.affectedManifestIds ?? [])],
      });
      return;
    }
    const created = new Set(existing.createdNodeIds ?? []);
    const modified = new Set(existing.modifiedNodeIds ?? []);
    const deleted = new Set(existing.deletedNodeIds ?? []);
    for (const id of change.addedNodeIds ?? []) { created.add(id); deleted.delete(id); }
    for (const id of change.modifiedNodeIds ?? []) { if (!created.has(id)) modified.add(id); }
    for (const id of change.deletedNodeIds ?? []) {
      if (created.delete(id)) modified.delete(id);
      else { modified.delete(id); deleted.add(id); }
    }
    turnCanvasSummaries.set(key, {
      ...existing,
      canvasId: change.canvasId || existing.canvasId,
      createdNodeIds: [...created],
      modifiedNodeIds: [...modified],
      deletedNodeIds: [...deleted],
      addedEdgesCount: (existing.addedEdgesCount ?? 0) + (change.addedEdges ?? 0),
      removedEdgesCount: (existing.removedEdgesCount ?? 0) + (change.removedEdges ?? 0),
      manifestItemsChangedCount: (existing.manifestItemsChangedCount ?? 0) + (change.manifestItemsChanged ?? 0),
      createdManifestIds: [...new Set([...(existing.createdManifestIds ?? []), ...(change.createdManifestIds ?? [])])],
      affectedManifestIds: [...new Set([...(existing.affectedManifestIds ?? []), ...(change.affectedManifestIds ?? [])])],
    });
  }

  async function refreshCanvasHistoryForSession(sessionId) {
    const project = getProject();
    if (!project?.manifestPath || !sessionId) return;
    try {
      const history = await call('agents.canvas.history', {
        manifestPath: project.manifestPath,
        sessionId,
        limit: 40,
      });
      if (Array.isArray(history?.turns)) {
        for (const rec of history.turns) {
          turnCanvasSummaries.set(artifactKey(rec.sessionId, rec.turnId), rec);
        }
      }
    } catch {
      // Non-fatal if history query fails during transition
    }
  }

  async function handleUndoTurnCanvas(sessionId, turnId, forceIfModified = false) {
    const project = getProject();
    if (!project?.manifestPath || !sessionId || !turnId) return;
    const key = artifactKey(sessionId, turnId);
    if (undoingTurns.has(key)) return;
    undoingTurns.add(key);
    renderMessages();
    try {
      const res = await call('agents.canvas.undoTurn', {
        manifestPath: project.manifestPath,
        sessionId,
        turnId,
        forceIfModified,
      });
      if (res?.turnSummary) {
        turnCanvasSummaries.set(key, res.turnSummary);
      }
      onAgentCanvasUndone?.(res);
      // Undoing an older turn (forced) invalidates every later turn on this canvas; re-sync their badges.
      await refreshCanvasHistoryForSession(sessionId);
      showNotice?.(text('agentCanvasUndoDone'), 'success');
    } catch (err) {
      if (err?.code === 'agent_undo_conflict' && !forceIfModified) {
        showNotice?.(redactLocalText(err.message || text('agentCanvasUndoConflict')), 'warning');
      } else {
        showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
      }
    } finally {
      undoingTurns.delete(key);
      renderMessages();
    }
  }

  // ---- Permission Request Approval (GUID + ArgumentsSha256, Anti-Duplicate) ----

  async function respondPermission(requestId, decision, optionId = null) {
    const project = getProject();
    const entry = pendingPermissions.get(requestId);
    if (!project?.manifestPath || !entry || entry.state !== 'pending') return;
    if (submittedPermissionIds.has(requestId)) return; // Hard anti-duplicate guard
    if (Date.now() >= entry.expiresAtMs) {
      entry.state = 'timeout';
      submittedPermissionIds.add(requestId);
      renderPermissions();
      updateEntryBadges();
      return;
    }

    submittedPermissionIds.add(requestId);
    entry.state = 'submitting';
    entry.decision = decision;
    renderPermissions();

    try {
      const ok = await call('agents.sessions.permission', {
        manifestPath: project.manifestPath,
        sessionId: entry.info.sessionId,
        requestId: entry.info.requestId,
        decision,
        argumentsSha256: entry.info.argumentsSha256 || '',
        optionId,
      });
      if (ok) {
        entry.state = decision === 'Deny' ? 'denied' : 'approved';
      } else {
        entry.state = 'timeout';
      }
    } catch (err) {
      const code = String(err?.code || '');
      if (CONFIRMED_PERMISSION_REJECT_CODES.has(code)) {
        entry.state = 'error';
        entry.errorText = redactLocalText(err?.message || text('agentPermVerifyFailed'));
      } else if (UNKNOWN_PERMISSION_OUTCOME_CODES.has(code) || !code) {
        entry.state = 'unknown';
        entry.errorText = text('agentPermOutcomeUnknownHint');
      } else {
        entry.state = 'unknown';
        entry.errorText = `${text('agentPermOutcomeUnknownHint')} (${redactLocalText(err?.message || code)})`;
      }
    }
    renderPermissions();
    updateEntryBadges();
  }

  function renderPermissions() {
    permSlot.replaceChildren();
    const visible = [...pendingPermissions.values()].filter((e) => e.info.sessionId === activeSessionId);
    permSlot.hidden = visible.length === 0;
    if (!visible.length) return;

    for (const entry of visible) {
      const { info, state, expiresAtMs, errorText } = entry;
      const risk = inferToolRisk(info.toolName, info.title);
      const card = element('section', 'agent-perm-card');
      card.dataset.risk = risk;
      card.dataset.state = state;

      const head = element('div', 'agent-perm-head');
      const titleGroup = element('div', 'agent-perm-title-group');
      const riskPill = element('span', 'agent-risk-pill', risk);
      riskPill.dataset.risk = risk;
      titleGroup.append(
        riskPill,
        element('span', 'agent-perm-tool', info.toolName || 'tool'),
      );
      if (info.title && info.title !== info.toolName) {
        titleGroup.append(element('span', 'agent-perm-subtitle', risk === 'L3' ? String(info.title) : truncateText(info.title, 60)));
      }

      const meta = element('div', 'agent-perm-meta');
      if (state === 'pending') {
        const timerBadge = element('span', 'agent-perm-timer', `${text('agentPermCountdown')} ${formatCountdown(expiresAtMs - Date.now())}`);
        meta.append(timerBadge);
      } else {
        const statusText = state === 'approved' ? text('agentPermApproved')
          : state === 'denied' ? text('agentPermDenied')
          : state === 'timeout' ? text('agentPermTimedOut')
          : state === 'submitting' ? text('agentPermSubmitting')
          : state === 'unknown' ? text('agentPermOutcomeUnknown')
          : text('agentPermRejectedError');
        const pill = element('span', 'agent-status-pill', statusText);
        pill.dataset.status = state === 'approved' ? 'ready'
          : state === 'unknown' ? 'auth-unknown'
          : 'error';
        meta.append(pill);
      }
      head.append(titleGroup, meta);
      card.append(head);

      // Hash binding display
      const hashLine = element('div', 'agent-perm-hash');
      const shortReq = String(info.requestId || '').slice(0, 8);
      const shortHash = String(info.argumentsSha256 || '').slice(0, 12);
      hashLine.append(
        element('span', '', `REQ ${shortReq}`),
        element('span', '', `SHA256 ${shortHash || '—'}`),
      );
      card.append(hashLine);

      // Arguments summary (L3 unrestricted Python: show privilege boundary, static risk hits, and FULL untruncated code)
      if (info.argumentsJson) {
        let parsedArgs = null;
        if (info.toolName === 'apeiform_blender_execute_python' || risk === 'L3') {
          try { parsedArgs = JSON.parse(info.argumentsJson); } catch { parsedArgs = null; }
        }
        if (parsedArgs && typeof parsedArgs === 'object' && typeof parsedArgs.code === 'string') {
          const boundaryBox = element('div', 'agent-perm-boundary-box');
          boundaryBox.append(
            element('strong', '', text('agentPermL3BoundaryTitle')),
            element('p', '', parsedArgs.privilegeBoundary || text('agentPermL3BoundaryBody')),
          );
          if (parsedArgs.staticScanNotice) {
            boundaryBox.append(element('p', '', parsedArgs.staticScanNotice));
          }
          if (parsedArgs.liveBridgeTimeoutNotice) {
            boundaryBox.append(element('p', '', parsedArgs.liveBridgeTimeoutNotice));
          }
          card.append(boundaryBox);

          if (Array.isArray(parsedArgs.staticRiskWarnings) && parsedArgs.staticRiskWarnings.length > 0) {
            const hitsBox = element('div', 'agent-perm-danger-hits');
            hitsBox.append(element('strong', '', text('agentPermL3StaticHitsTitle')));
            for (const hit of parsedArgs.staticRiskWarnings) {
              hitsBox.append(element('div', '', `• ${String(hit)}`));
            }
            card.append(hitsBox);
          }

          const metaObj = {
            blendRelativePath: parsedArgs.blendRelativePath ?? null,
            useLiveBridge: Boolean(parsedArgs.useLiveBridge),
            saveBlendAfter: Boolean(parsedArgs.saveBlendAfter),
            reason: parsedArgs.reason ?? null,
          };
          card.append(
            element('pre', 'agent-perm-args', JSON.stringify(metaObj, null, 2)),
            element('div', 'agent-tool-sec-label', `${text('agentPermL3FullCodeLabel')} (${parsedArgs.code.length} chars)`),
            element('pre', 'agent-perm-args agent-perm-code-full', parsedArgs.code),
          );
        } else {
          const pre = element('pre', 'agent-perm-args', formatJsonPreview(info.argumentsJson));
          card.append(pre);
        }
      }

      if (errorText) {
        card.append(element('p', state === 'unknown' ? 'agent-perm-warn' : 'agent-perm-error', errorText));
      }

      // Action buttons (strictly only when pending, and strictly matched to ACP option kinds)
      if (state === 'pending') {
        const options = Array.isArray(info.options) ? info.options : [];
        const allowAlwaysOpt = options.find((o) => String(o.kind || '').toLowerCase() === 'allow_always');
        const allowOnceOpt = options.find((o) => String(o.kind || '').toLowerCase() === 'allow_once');
        const rejectOpt = options.find((o) => {
          const k = String(o.kind || '').toLowerCase();
          return k === 'reject_once' || k === 'reject_always';
        });

        if (!allowOnceOpt) {
          card.append(element('p', 'agent-perm-warn', text('agentPermNoAllowOnceHint')));
        }

        const actions = element('div', 'agent-perm-actions');
        const denyBtn = element('button', 'quiet', text('agentPermDeny'));
        denyBtn.type = 'button';
        denyBtn.addEventListener('click', () => void respondPermission(info.requestId, 'Deny', rejectOpt?.optionId ?? null));
        actions.append(denyBtn);

        if (allowAlwaysOpt && risk !== 'L3') {
          const sessionBtn = element('button', 'secondary', text('agentPermAllowSession'));
          sessionBtn.type = 'button';
          sessionBtn.addEventListener('click', () => void respondPermission(info.requestId, 'AllowForSession', allowAlwaysOpt.optionId));
          actions.append(sessionBtn);
        }

        if (allowOnceOpt) {
          const approveBtn = element('button', risk === 'L3' ? 'danger' : 'primary', text('agentPermAllowOnce'));
          approveBtn.type = 'button';
          approveBtn.addEventListener('click', () => void respondPermission(info.requestId, 'AllowOnce', allowOnceOpt.optionId));
          actions.append(approveBtn);
        }

        card.append(actions);
      } else if (state !== 'submitting') {
        const dismissRow = element('div', 'agent-perm-actions');
        const dismissBtn = element('button', 'quiet agent-mini-btn', text('close'));
        dismissBtn.type = 'button';
        dismissBtn.addEventListener('click', () => {
          pendingPermissions.delete(info.requestId);
          renderPermissions();
          updateEntryBadges();
        });
        dismissRow.append(dismissBtn);
        card.append(dismissRow);
      }

      permSlot.append(card);
    }
  }

  // ---- Message Stream Rendering ----

  function buildToolCallCard(tc) {
    const details = document.createElement('details');
    details.className = 'agent-tool-card';
    details.dataset.status = tc.status || 'running';

    const summary = document.createElement('summary');
    summary.className = 'agent-tool-summary';

    const statusDot = element('span', 'agent-tool-status-dot');
    statusDot.dataset.status = tc.status || 'running';

    const isApeiformMcp = tc.kind === 'mcp' || String(tc.toolName || '').startsWith('apeiform_');
    const nameEl = element('span', 'agent-tool-name', tc.toolName || 'tool');
    const risk = inferToolRisk(tc.toolName, tc.title);
    const riskBadge = element('span', 'agent-risk-pill', risk);
    riskBadge.dataset.risk = risk;

    const stateLabel = tc.status === 'completed' ? text('agentToolDone')
      : tc.status === 'failed' || tc.status === 'error' ? text('agentToolFailed')
      : tc.status === 'denied' ? text('agentToolDenied')
      : text('agentToolRunning');
    const stateBadge = element('span', 'agent-tool-state', stateLabel);
    stateBadge.dataset.status = tc.status || 'running';

    summary.append(statusDot);
    if (isApeiformMcp) {
      summary.append(element('span', 'agent-tool-mcp-pill', 'MCP'));
    }
    summary.append(nameEl, riskBadge);
    if (tc.canvasChange?.summaryText) {
      summary.append(element('span', 'agent-tool-delta-pill', tc.canvasChange.summaryText));
    }
    summary.append(stateBadge);
    details.append(summary);

    const body = element('div', 'agent-tool-body');
    if (tc.title && tc.title !== tc.toolName) {
      body.append(element('p', 'agent-tool-title-line', tc.title));
    }
    if (tc.argumentsJson) {
      body.append(
        element('div', 'agent-tool-sec-label', text('agentToolArgs')),
        element('pre', 'agent-tool-code', formatJsonPreview(tc.argumentsJson)),
      );
    }
    if (tc.resultJson) {
      body.append(
        element('div', 'agent-tool-sec-label', text('agentToolResult')),
        element('pre', 'agent-tool-code', formatJsonPreview(tc.resultJson)),
      );
    }
    if (!tc.argumentsJson && !tc.resultJson) {
      body.append(element('p', 'subtle', text('agentToolNoPayload')));
    }
    details.append(body);
    return details;
  }

  function buildPlanCard(entries) {
    const card = element('section', 'agent-plan-card');
    const head = element('div', 'agent-plan-head');
    head.append(element('strong', '', text('agentPlanTitle')), element('span', 'subtle', `${entries.length}`));
    const list = element('ul', 'agent-plan-list');
    for (const item of entries) {
      const li = element('li', 'agent-plan-item');
      const status = String(item.status || 'pending').toLowerCase();
      li.dataset.status = status;
      const mark = status === 'completed' ? '✓' : status === 'in_progress' ? '●' : '○';
      li.append(
        element('span', 'agent-plan-mark', mark),
        element('span', 'agent-plan-text', item.content || ''),
      );
      if (item.priority) {
        li.append(element('span', 'agent-plan-priority', item.priority));
      }
      list.append(li);
    }
    card.append(head, list);
    return card;
  }

  function buildCanvasChangeSummaryCard(summary, msgStatus) {
    const created = summary.createdNodeIds ?? [];
    const modified = summary.modifiedNodeIds ?? [];
    const deleted = summary.deletedNodeIds ?? [];
    const addedEdges = summary.addedEdgesCount ?? 0;
    const removedEdges = summary.removedEdgesCount ?? 0;
    const manifestItems = summary.manifestItemsChangedCount ?? 0;
    // Manifest-only turns are undoable too: count created manifests (e.g. an empty template manifest with no items
    // yet) and every manifest the turn wrote into, not just item mutations.
    const createdManifests = summary.createdManifestIds ?? [];
    const affectedManifests = summary.affectedManifestIds ?? [];
    const manifestWork = manifestItems > 0 || createdManifests.length > 0 || affectedManifests.length > 0;
    if (!created.length && !modified.length && !deleted.length && !addedEdges && !removedEdges && !manifestWork) {
      return null;
    }

    const card = element('section', 'agent-canvas-summary');
    const isUndone = Boolean(summary.undone);
    const isInvalidated = !isUndone && Boolean(summary.invalidated);
    card.dataset.undone = String(isUndone);
    card.dataset.invalidated = String(isInvalidated);

    const head = element('div', 'agent-canvas-summary-head');
    head.append(element('strong', 'agent-canvas-summary-title', text('agentCanvasChangeTitle')));
    const statePill = element('span', 'agent-status-pill',
      isUndone ? text('agentCanvasUndoneBadge') : isInvalidated ? text('agentCanvasInvalidatedBadge') : text('agentCanvasAppliedBadge'));
    statePill.dataset.status = (isUndone || isInvalidated) ? 'muted' : 'ready';
    head.append(statePill);
    card.append(head);
    if (isInvalidated) {
      card.append(element('p', 'agent-canvas-summary-note', text('agentCanvasInvalidatedNote')));
    }

    const stats = element('div', 'agent-canvas-summary-stats');
    if (created.length) stats.append(element('span', 'agent-change-stat agent-change-added mf-mono', `${text('agentChangeAddedNodes')} +${created.length}`));
    if (modified.length) stats.append(element('span', 'agent-change-stat agent-change-modified mf-mono', `${text('agentChangeModifiedNodes')} ~${modified.length}`));
    if (deleted.length) stats.append(element('span', 'agent-change-stat agent-change-deleted mf-mono', `${text('agentChangeDeletedNodes')} -${deleted.length}`));
    if (addedEdges || removedEdges) {
      const edgeStr = `${addedEdges ? `+${addedEdges}` : ''}${addedEdges && removedEdges ? '/' : ''}${removedEdges ? `-${removedEdges}` : ''}`;
      stats.append(element('span', 'agent-change-stat mf-mono', `${text('agentChangeEdges')} ${edgeStr}`));
    }
    if (manifestItems) {
      stats.append(element('span', 'agent-change-stat mf-mono', `${text('agentChangeManifestItems')} ${manifestItems}`));
    }
    if (!manifestItems && manifestWork) {
      stats.append(element('span', 'agent-change-stat mf-mono', `${text('agentChangeManifests')} ${Math.max(createdManifests.length, affectedManifests.length)}`));
    }
    card.append(stats);

    const clickableIds = [...created, ...modified].slice(0, 12);
    if (clickableIds.length && !isUndone && !isInvalidated) {
      const chips = element('div', 'agent-canvas-node-links');
      for (const nid of clickableIds) {
        const node = getCanvasNode?.(nid);
        const label = node?.title || (node?.kind ? text(`node-${node.kind}`) : nid.slice(0, 8));
        const chipBtn = element('button', 'quiet agent-node-jump-btn', label);
        chipBtn.type = 'button';
        chipBtn.title = text('agentLocateNodeHint');
        chipBtn.addEventListener('click', () => onLocateCanvasNode?.(nid));
        chips.append(chipBtn);
      }
      card.append(chips);
    }

    if (!isUndone && msgStatus !== 'streaming' && (created.length || modified.length || deleted.length || addedEdges || removedEdges || manifestWork)) {
      const key = artifactKey(summary.sessionId, summary.turnId);
      const isUndoing = undoingTurns.has(key);
      const actions = element('div', 'agent-canvas-summary-actions');
      const undoBtn = element('button', 'secondary agent-mini-btn',
        isInvalidated ? text('agentCanvasUndoInvalidatedBtn') : isUndoing ? text('agentCanvasUndoing') : text('agentCanvasUndoBtn'));
      undoBtn.type = 'button';
      undoBtn.disabled = isUndoing || isInvalidated;
      undoBtn.title = isInvalidated ? text('agentCanvasInvalidatedNote') : text('agentCanvasUndoBtn');
      if (!isInvalidated) {
        undoBtn.addEventListener('click', () => void handleUndoTurnCanvas(summary.sessionId, summary.turnId, false));
      }
      actions.append(undoBtn);
      card.append(actions);
    }
    return card;
  }

  function renderMessages(scrollToBottom = false) {
    const project = getProject();
    messagesEl.replaceChildren();

    if (!project) {
      const empty = element('div', 'agent-empty-state');
      empty.append(
        element('strong', '', text('agentEmptyNoProjectTitle')),
        element('p', 'subtle', text('agentEmptyNoProjectHint')),
      );
      messagesEl.append(empty);
      return;
    }

    if (!activeSessionId || messages.length === 0) {
      const empty = element('div', 'agent-empty-state');
      empty.append(
        element('strong', '', text('agentEmptyTitle')),
        element('p', 'subtle', text('agentEmptyHint')),
      );
      messagesEl.append(empty);
      return;
    }

    for (const msg of messages) {
      const article = element('article', `agent-msg agent-msg-${msg.role}`);
      article.dataset.status = msg.status || 'completed';

      if (msg.role === 'user') {
        if (msg.attachedContextJson) {
          try {
            const ctxItems = JSON.parse(msg.attachedContextJson);
            if (Array.isArray(ctxItems) && ctxItems.length) {
              const chipList = element('div', 'agent-msg-context-chips');
              for (const item of ctxItems) {
                const chip = element('span', 'agent-chip agent-chip-readonly');
                const dot = element('span', 'agent-chip-dot');
                dot.dataset.kind = item.kind || 'text';
                chip.append(dot, element('span', 'agent-chip-label', item.title || item.kind || 'node'));
                if (item.summary) chip.title = item.summary;
                chipList.append(chip);
              }
              article.append(chipList);
            }
          } catch {
            // Ignore malformed legacy context JSON
          }
        }
        const body = element('div', 'agent-user-text', msg.contentMarkdown || '');
        article.append(body);
      } else {
        // Assistant / System message — always preserve per-turn channel/model attribution in history
        const activeSess = getActiveSession();
        const attrChannel = msg.channelName || getAnyChannelById(msg.channelId)?.displayName || activeSess?.channelName || '';
        const attrModel = msg.modelId || activeSess?.modelId || '';
        if (attrChannel || attrModel) {
          const metaBadge = element('div', 'agent-msg-channel-meta');
          if (attrChannel) metaBadge.append(element('span', 'agent-msg-ch-pill', attrChannel));
          if (attrModel) metaBadge.append(element('span', 'agent-msg-model-pill mf-mono', attrModel));
          article.append(metaBadge);
        }

        const liveTurn = getActiveTurn(msg.sessionId);
        const isLiveTurn = Boolean(liveTurn && liveTurn.turnId === msg.turnId);
        const artifacts = isLiveTurn
          ? { toolCalls: [...liveTurn.toolCalls.values()], plan: liveTurn.plan || [] }
          : completedTurnArtifacts.get(artifactKey(msg.sessionId, msg.turnId));

        // Collapsible thinking block
        if (msg.thinkingText) {
          const thought = document.createElement('details');
          thought.className = 'agent-thought';
          if (msg.status === 'streaming') thought.open = true;
          const summary = document.createElement('summary');
          summary.textContent = msg.status === 'streaming' ? text('agentThinkingLive') : text('agentThinkingDone');
          const pre = element('div', 'agent-thought-body', msg.thinkingText);
          thought.append(summary, pre);
          article.append(thought);
        }

        // Plan card
        if (artifacts?.plan?.length) {
          article.append(buildPlanCard(artifacts.plan));
        }

        // Tool call cards
        if (artifacts?.toolCalls?.length) {
          const toolsWrap = element('div', 'agent-tools-wrap');
          for (const tc of artifacts.toolCalls) {
            toolsWrap.append(buildToolCallCard(tc));
          }
          article.append(toolsWrap);
        }

        // Turn-level canvas change summary + one-click undo
        const canvasSummary = turnCanvasSummaries.get(artifactKey(msg.sessionId, msg.turnId));
        if (canvasSummary) {
          const summaryCard = buildCanvasChangeSummaryCard(canvasSummary, msg.status);
          if (summaryCard) article.append(summaryCard);
        }

        // Markdown content (pure-DOM, zero innerHTML, XSS safe)
        if (msg.contentMarkdown) {
          const mdWrap = element('div', 'agent-md-content');
          mdWrap.append(renderSafeMarkdown(msg.contentMarkdown, {
            copyLabel: text('agentCopyCode'),
            copiedLabel: text('agentCopied'),
            onCopy: copyToClipboard,
          }));
          article.append(mdWrap);
        } else if (msg.status === 'streaming') {
          const pulse = element('div', 'agent-streaming-indicator', text('agentStreamingWait'));
          article.append(pulse);
        }

        // Waiting / Blocked on remote T3 interactive approval (never rendered as completed)
        if (msg.status === 'waiting') {
          const waitBox = element('div', 'agent-waiting-banner');
          waitBox.append(
            element('strong', 'agent-waiting-title', text('agentWaitingTitle')),
            element('p', 'agent-waiting-msg', redactLocalText(msg.errorMessage || text('agentWaitingHint'))),
          );
          article.append(waitBox);
        }

        // Cancelled state
        if (msg.status === 'cancelled') {
          const tag = element('div', 'agent-turn-notice', text('agentTurnCancelled'));
          tag.dataset.tone = 'muted';
          article.append(tag);
        }

        // Error / Partial failure / Timeout state with Retry + Auth Guide
        if (msg.status === 'error' || msg.status === 'partial') {
          const errBox = element('div', 'agent-error-banner');
          const isTimeout = msg.errorCode === 'agent-handshake-timeout' || msg.errorCode === 'agent-prompt-timeout';
          const titleKey = msg.status === 'partial' ? 'agentPartialTitle' : (isTimeout ? 'agentTimeoutTitle' : 'agentErrorTitle');
          errBox.append(
            element('strong', 'agent-error-title', text(titleKey)),
            element('p', 'agent-error-msg', redactLocalText(msg.errorMessage || text('genericError'))),
          );
          const errActions = element('div', 'agent-error-actions');
          const retryPrompt = lastUserPromptBySession.get(msg.sessionId)
            || messages.findLast?.((m) => m.role === 'user' && m.turnId === msg.turnId)?.contentMarkdown
            || null;
          if (retryPrompt && !isCurrentSessionStreaming()) {
            const retryBtn = element('button', 'secondary agent-mini-btn', text('agentRetry'));
            retryBtn.type = 'button';
            retryBtn.addEventListener('click', () => void sendPrompt(retryPrompt));
            errActions.append(retryBtn);
          }
          const provider = getSelectedProvider();
          if ((isTimeout || String(msg.errorMessage || '').includes('auth login')) && provider?.loginCommandHint) {
            const copyLoginBtn = element('button', 'quiet agent-mini-btn', `${text('agentCopyCmd')}: ${provider.loginCommandHint}`);
            copyLoginBtn.type = 'button';
            copyLoginBtn.addEventListener('click', () => copyToClipboard(provider.loginCommandHint));
            errActions.append(copyLoginBtn);
          }
          if (errActions.childElementCount > 0) errBox.append(errActions);
          article.append(errBox);
        }
      }

      messagesEl.append(article);
    }

    if (scrollToBottom) {
      messagesEl.scrollTop = messagesEl.scrollHeight;
    }
  }

  // ---- Canvas Context Attachment ----

  function attachSelectedCanvasNodes() {
    const project = getProject();
    if (!project) return;
    const nodes = getSelectedNodes?.() ?? selectedCanvasNodes;
    if (!nodes?.length) return;
    const assetsById = getAssets?.();
    const existingIds = new Set(attachedNodes.map((n) => n.nodeId));
    let added = 0;
    for (const node of nodes) {
      if (attachedNodes.length >= MAX_ATTACHED_NODES) break;
      if (existingIds.has(node.id)) continue;
      const enriched = node.kind === 'manifest' && node.manifest?.manifestId
        ? { ...node, _manifestOverview: getManifestOverview?.(node.manifest.manifestId) }
        : node;
      const item = extractNodeContext(enriched, assetsById, text);
      if (item) {
        attachedNodes.push(item);
        existingIds.add(item.nodeId);
        added++;
      }
    }
    if (added > 0) renderContextChips();
  }

  function renderContextChips() {
    const count = selectedCanvasNodes.length;
    const hasProject = Boolean(getProject());
    attachBtn.disabled = !hasProject || count === 0;
    attachBtn.textContent = count > 0
      ? `${text('agentAttachSelected')} (${count})`
      : text('agentAttachSelected');

    chipsEl.replaceChildren();
    chipsEl.hidden = attachedNodes.length === 0;
    for (const item of attachedNodes) {
      const chip = element('span', 'agent-chip');
      const dot = element('span', 'agent-chip-dot');
      dot.dataset.kind = item.kind || 'text';
      const label = element('span', 'agent-chip-label', item.title || item.kind);
      if (item.summary) chip.title = item.summary;
      const removeBtn = element('button', 'quiet agent-chip-remove', '×');
      removeBtn.type = 'button';
      removeBtn.setAttribute('aria-label', `${text('remove')} ${item.title}`);
      removeBtn.addEventListener('click', () => {
        attachedNodes = attachedNodes.filter((n) => n.nodeId !== item.nodeId);
        renderContextChips();
      });
      chip.append(dot, label, removeBtn);
      chipsEl.append(chip);
    }
  }

  function autoSizeTextarea() {
    promptInput.style.height = 'auto';
    promptInput.style.height = `${Math.min(160, Math.max(44, promptInput.scrollHeight))}px`;
  }

  function renderComposerState() {
    const project = getProject();
    const ch = getSelectedChannel();
    const isRunning = isCurrentSessionStreaming();
    const channelRunnable = isChannelRunnable(ch);
    const canSend = Boolean(project && channelRunnable && !isRunning && !sending);
    const supportsCancel = ch?.supportsCancel !== false;

    promptInput.disabled = !project || !channelRunnable || sending;
    sendBtn.hidden = isRunning;
    sendBtn.disabled = !canSend || !promptInput.value.trim();
    stopBtn.hidden = !isRunning;
    stopBtn.disabled = !isRunning || !supportsCancel;
    stopBtn.title = supportsCancel ? text('agentStopTurn') : text('agentCancelUnsupportedHint');

    const activeMode = permModeSelect.value || activeSessionMode() || 'ask';
    const modeHint = channelModeNoteFor(ch, activeMode);
    if (!project) {
      composerNote.textContent = text('agentNeedProjectShort');
    } else if (!ch) {
      composerNote.textContent = text('agentNoEnabledChannelsHint');
    } else if (!channelRunnable) {
      composerNote.textContent = ch.warnings?.[0] || text('agentCannotRunChannel');
    } else if (isRunning && !supportsCancel) {
      composerNote.textContent = text('agentCancelUnsupportedHint');
    } else if (modeHint) {
      composerNote.textContent = modeHint;
    } else {
      composerNote.textContent = text('agentComposerHint');
    }

    if (!permModeSelect.hidden) renderPermissionModeControls();
    channelSelect.disabled = isRunning || sending || getEnabledChannels().length === 0;
    const hasUsableModel = (ch?.models ?? []).some(isModelSelectable);
    modelSelect.disabled = !channelRunnable || !hasUsableModel || isRunning || sending;
    renderContextChips();
  }

  // ---- Drag-to-Resize Panel Width ----

  let dragState = null;
  resizeHandle.addEventListener('pointerdown', (e) => {
    if (e.button !== 0 || !open) return;
    e.preventDefault();
    resizeHandle.setPointerCapture(e.pointerId);
    dragState = { pointerId: e.pointerId, startX: e.clientX, startWidth: panelWidth };
    panel.dataset.resizing = 'true';
  });
  resizeHandle.addEventListener('pointermove', (e) => {
    if (!dragState || e.pointerId !== dragState.pointerId) return;
    const isNarrow = window.innerWidth <= 760;
    const reserve = isNarrow ? 48 : 320;
    const minForViewport = Math.min(MIN_PANEL_WIDTH, Math.max(260, window.innerWidth - reserve));
    const maxForViewport = Math.max(minForViewport, window.innerWidth - reserve);
    const next = Math.min(Math.min(MAX_PANEL_WIDTH, maxForViewport), Math.max(minForViewport, dragState.startWidth + (dragState.startX - e.clientX)));
    applyWidth(next);
  });
  const finishResize = (e) => {
    if (!dragState || e.pointerId !== dragState.pointerId) return;
    dragState = null;
    delete panel.dataset.resizing;
    void savePanelWidth?.(panelWidth);
  };
  resizeHandle.addEventListener('pointerup', finishResize);
  resizeHandle.addEventListener('pointercancel', finishResize);

  // ---- Event Listeners ----

  topbarBtn?.addEventListener('click', () => toggle(topbarBtn));
  floatingBtn?.addEventListener('click', () => toggle(floatingBtn));
  closeBtn?.addEventListener('click', () => setOpen(false, { returnFocus: true }));
  openSettingsBtn?.addEventListener('click', () => onOpenAgentSettings?.());
  channelSelect.addEventListener('change', () => {
    selectedChannelId = channelSelect.value;
    const ch = getSelectedChannel();
    selectedModelId = ch?.defaultModelId || ch?.models?.find((m) => m.isDefault)?.modelId || ch?.models?.[0]?.modelId || '';
    pendingPermissionMode = 'ask';
    renderChannelControls();
    renderSessionControls();
    renderComposerState();
    void persistChannelOrModelSwitch();
  });
  permModeSelect.addEventListener('change', () => void changePermissionMode(permModeSelect.value));
  modelSelect.addEventListener('change', () => {
    selectedModelId = modelSelect.value || '';
    selectedReasoningEffort = '';
    renderEffortControls();
    void persistChannelOrModelSwitch();
  });
  effortSelect?.addEventListener('change', () => {
    selectedReasoningEffort = effortSelect.value || '';
  });
  sessionSelect.addEventListener('change', () => {
    if (sessionSelect.value) void selectSession(sessionSelect.value);
  });
  sessionNewBtn.addEventListener('click', () => void createNewSession());
  sessionRenameBtn.addEventListener('click', openRenameInline);
  renameSaveBtn.addEventListener('click', () => void commitRename());
  renameCancelBtn.addEventListener('click', () => { renameRow.hidden = true; });
  renameInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') { e.preventDefault(); void commitRename(); }
    else if (e.key === 'Escape') { e.preventDefault(); renameRow.hidden = true; }
  });
  sessionDeleteBtn.addEventListener('click', requestDeleteSession);
  deleteConfirmBtn.addEventListener('click', () => void confirmDeleteSession());
  attachBtn.addEventListener('click', attachSelectedCanvasNodes);
  promptInput.addEventListener('input', () => {
    autoSizeTextarea();
    renderComposerState();
  });
  promptInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
      e.preventDefault();
      if (!sendBtn.disabled && !sendBtn.hidden) void sendPrompt();
    }
  });
  sendBtn.addEventListener('click', () => void sendPrompt());
  stopBtn.addEventListener('click', () => void cancelActiveTurn());

  // Initialize default width & inert closed state
  panel.inert = true;
  applyWidth(panelWidth);
  renderComposerState();

  function attachManifestItems(items, manifestName = '') {
    if (!Array.isArray(items) || !items.length) return;
    const byKey = new Map(attachedNodes.map((n) => [n.nodeId, n]));
    for (const item of items) {
      const ctx = extractManifestItemContext(item, manifestName);
      if (ctx) byKey.set(ctx.nodeId, ctx);
    }
    attachedNodes = [...byKey.values()].slice(0, MAX_ATTACHED_NODES);
    renderContextChips();
    if (!open) setOpen(true);
  }

  async function runNodeTask({ channelId, modelId = '', reasoningEffort = '', prompt, title = '' }) {
    const project = getProject();
    const channel = channels.find((item) => item.id === channelId);
    if (!project?.manifestPath || !channel || !isChannelRunnable(channel) || !channel.supportsMcpInjection) return null;
    const resolvedModelId = modelId || channel.defaultModelId || channel.models?.find((item) => item.isDefault)?.modelId || channel.models?.[0]?.modelId || '';
    try {
      const created = await call('agents.sessions.create', {
        manifestPath: project.manifestPath,
        channelId,
        title: title || `${channel.displayName} · Agent 节点`,
        canvasId: getCanvasId?.() || null,
        modelId: resolvedModelId,
        permissionMode: permModeSelect.value || 'ask',
      });
      sessions = [created, ...sessions];
      activeSessionId = created.sessionId;
      messages = [];
      lastSequenceBySession.set(created.sessionId, 0);
      renderSessionControls();
      renderMessages();
      renderPermissions();
      renderComposerState();
      setOpen(true);
      return await sendPrompt(prompt, { channelId, modelId: resolvedModelId, reasoningEffort: reasoningEffort || null });
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
      return null;
    }
  }

  async function stopNodeTask(sessionId, turnId = null) {
    const project = getProject();
    if (!project?.manifestPath || !sessionId) return false;
    try {
      await call('agents.sessions.cancel', {
        manifestPath: project.manifestPath,
        sessionId,
        turnId,
      });
      return true;
    } catch (err) {
      showNotice?.(redactLocalText(err?.message || text('genericError')), 'error');
      return false;
    }
  }

  return {
    isOpen: () => open,
    setOpen,
    toggle,
    applyWidth,
    refreshProviders: refreshChannels,
    setChannels: applyChannelsList,
    getChannels: () => channels,
    getCurrentChannelId: () => selectedChannelId,
    getCurrentModelId: () => selectedModelId,
    getCurrentPermissionMode: () => permModeSelect.value || 'ask',
    runNodeTask,
    stopNodeTask,
    attachManifestItems,
    onProjectChanged: () => {
      attachedNodes = [];
      activeTurnsBySession.clear();
      pendingPermissions.clear();
      submittedPermissionIds.clear();
      completedTurnArtifacts.clear();
      turnCanvasSummaries.clear();
      undoingTurns.clear();
      lastSequenceBySession.clear();
      stopPolling();
      renderSessionControls();
      renderContextChips();
      renderPermissions();
      renderComposerState();
      updateEntryBadges();
      if (getProject()) {
        void refreshSessions();
      } else {
        sessions = [];
        activeSessionId = null;
        messages = [];
        renderMessages();
      }
    },
    onSelectionChanged: (nodes) => {
      selectedCanvasNodes = Array.isArray(nodes) ? nodes : [];
      renderContextChips();
    },
    onLanguageChanged: () => {
      renderChannelControls();
      renderSessionControls();
      renderMessages();
      renderPermissions();
      renderPermissionModeControls();
      renderComposerState();
    },
    closeIfOpen: (returnFocus = false) => {
      if (open) {
        setOpen(false, { returnFocus });
        return true;
      }
      return false;
    },
  };
}
