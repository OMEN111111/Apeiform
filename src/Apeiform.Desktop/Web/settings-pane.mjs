const WIZARD_CHANNEL_ORDER = ['t3-code', 'antigravity', 'dsh', 'codex', 'opencode', 'claude'];
const WIZARD_TOTAL_STEPS = 5;
const ALL_REASONING_EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'];

function redactText(value) {
  return String(value ?? '')
    .replace(/Bearer\s+[A-Za-z0-9._\-~+/=]+/gi, 'Bearer [redacted]')
    .replace(/\b(?:sk-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z_\-]{20,})\b/g, '[redacted]')
    .replace(/(api[_-]?key|token|secret|authorization)\s*[:=]\s*[^\s,;"']+/gi, '$1=[redacted]');
}

function statusMeta(ch, text) {
  if (typeof ch === 'string') {
    const avail = ch === 'ready';
    return {
      tone: avail ? 'ready' : 'error',
      label: avail ? text('settingsChStatusAvailable') : text('settingsChStatusUnavailable'),
    };
  }
  const avail = Boolean(ch?.available);
  return {
    tone: avail ? 'ready' : 'error',
    label: avail
      ? text('settingsChStatusAvailable')
      : `${text('settingsChStatusUnavailable')}${ch?.unavailableReason ? `：${ch.unavailableReason}` : ''}`,
  };
}

function channelDescription(id, text) {
  switch (id) {
    case 't3-code': return text('settingsChDescT3');
    case 'antigravity': return text('settingsChDescAntigravity');
    case 'dsh': return text('settingsChDescDsh');
    case 'codex': return text('settingsChDescCodex');
    case 'opencode': return text('settingsChDescOpenCode');
    case 'claude': return text('settingsChDescClaude');
    default: return '';
  }
}

function modelsSourceLabel(source, text) {
  switch (source) {
    case 't3-thread-observed': return text('settingsChSourceObserved');
    case 'manual-model': return text('settingsChSourceManual');
    case 'catalog-confirmed': return text('settingsChSourceRecognized');
    case 'catalog-unverified': return text('settingsChSourcePending');
    case 'registry-cache': return text('settingsChSourceCache');
    case 'codex-app-server': return text('settingsChSourceCodex');
    case 'dsh-dump-config': return text('settingsChSourceDsh');
    case 'opencode-models': return text('settingsChSourceOpenCode');
    default: return '';
  }
}

export function createSettingsPane({
  byId,
  text,
  element,
  call,
  request,
  openDialog,
  getSettings,
  saveSettings,
  getAppInfo,
  getProject,
  getProviderSummary,
  onProvidersTabOpened,
  onTabChanged,
  showNotice,
  onChannelsChanged,
}) {
  const dialog = byId('settings-dialog');
  const navButtons = [...dialog.querySelectorAll('[data-settings-tab]')];
  const panes = [...dialog.querySelectorAll('[data-settings-pane]')];
  const generalForm = byId('settings-form');
  const generalFeedbackEl = byId('settings-general-feedback');
  const aboutFeedbackEl = byId('settings-about-feedback');

  // Agent channels pane elements (no top verify banner; per-card feedback renders inside each card)
  const channelListErrorEl = byId('settings-agent-list-error');
  const channelListEl = byId('settings-agent-list');
  const channelEmptyEl = byId('settings-agent-empty');
  const channelRefreshBtn = byId('settings-agent-refresh');
  const channelAddOpenBtn = byId('settings-agent-add-btn');

  // Apeiform MCP server & grants elements (MCP & Modelling tab)
  const mcpEnabledInput = byId('settings-mcp-enabled');
  const mcpFeedbackEl = byId('settings-mcp-feedback');
  const mcpMetaEl = byId('settings-mcp-meta');
  const mcpChannelsEl = byId('settings-mcp-channels');
  const mcpGrantsEl = byId('settings-mcp-grants');
  const mcpGrantsEmptyEl = byId('settings-mcp-grants-empty');
  const mcpRevokeAllBtn = byId('settings-mcp-revoke-all');

  // Blender 5.2 & Official MCP elements (MCP & Modelling tab)
  const blenderRefreshBtn = byId('settings-blender-refresh');
  const blenderMetaEl = byId('settings-blender-meta');
  const blenderFeedbackEl = byId('settings-blender-feedback');
  const blenderPathInput = byId('settings-blender-path');
  const blenderPickBtn = byId('settings-blender-pick');
  const blenderClearBtn = byId('settings-blender-clear');
  const blenderModeSelect = byId('settings-blender-mode');
  const blenderHostInput = byId('settings-blender-host');
  const blenderPortInput = byId('settings-blender-port');
  const blenderSaveBtn = byId('settings-blender-save');
  const blenderInstallMcpBtn = byId('settings-blender-install-mcp');
  const blenderManualNoteEl = byId('settings-blender-manual-note');
  const blenderWarningsEl = byId('settings-blender-warnings');

  // 5-step wizard elements
  const wizardWrap = byId('settings-agent-wizard');
  const wizardStepBar = byId('wizard-step-bar');
  const wizardBody = byId('wizard-body');
  const wizardFeedbackEl = byId('wizard-feedback');
  const wizardHintEl = byId('wizard-hint');
  const wizardError = byId('wizard-error');
  const wizardBackBtn = byId('wizard-back-btn');
  const wizardCancelBtn = byId('wizard-cancel-btn');
  const wizardSaveOnlyBtn = byId('wizard-save-only-btn');
  const wizardNextBtn = byId('wizard-next-btn');

  // Providers summary elements
  const providerSummaryEl = byId('settings-providers-summary');

  // Storage & paths elements
  const ffmpegPathInput = byId('setting-ffmpeg-path');
  const pickFfmpegBtn = byId('pick-ffmpeg');
  const clearFfmpegBtn = byId('clear-ffmpeg');
  const saveStorageBtn = byId('settings-storage-save');
  const ffmpegStatusEl = byId('setting-ffmpeg-status');
  const storageFeedbackEl = byId('settings-storage-feedback');
  const dataDirTextEl = byId('settings-data-dir');
  const projectPathTextEl = byId('settings-project-path');
  const dataCopyBtn = byId('settings-data-copy');
  const dataOpenBtn = byId('settings-data-open');
  const projectCopyBtn = byId('settings-project-copy');
  const projectOpenBtn = byId('settings-project-open');

  // About & component updates elements
  const aboutVersionEl = byId('settings-about-version');
  const componentTableEl = byId('settings-components-list');
  const componentRefreshBtn = byId('settings-components-refresh');

  let activeTab = 'general';
  let channels = [];
  let loadingChannels = false;
  let mcpStatus = null;
  let loadingMcp = false;
  let blenderStatus = null;
  let loadingBlender = false;
  let savingBlender = false;

  // Per-card expand state, busy state, and inline feedback (with auto-dismiss + close button)
  const expandedChannelIds = new Set();
  const expandedModelKeys = new Set();
  const verifyingKeys = new Set();
  const cardFeedbackMap = new Map(); // channelId -> { tone, message, log, timer }
  const modelFeedbackMap = new Map(); // `${channelId}::${modelId}` -> { tone, message, timer }
  const modelParamDrafts = new Map(); // `${channelId}::${modelId}` -> { contextWindow, maxOutputTokens, imageChecked, efforts, defaultEffort, dirty }
  const resultTimers = new WeakMap();

  // Wizard state
  let wizardOpen = false;
  let wizardStep = 1;
  let wizardChannelId = 't3-code';
  let wizardProbe = null;
  let wizardAccountId = '';
  let wizardDefaultModel = '';
  let wizardManualModel = '';
  let wizardSetDefault = false;
  let wizardBusy = false;

  function setTab(tabId) {
    activeTab = tabId;
    clearResult(generalFeedbackEl);
    clearResult(mcpFeedbackEl);
    clearResult(blenderFeedbackEl);
    clearResult(storageFeedbackEl);
    clearResult(aboutFeedbackEl);
    clearResult(wizardFeedbackEl);
    clearResult(channelListErrorEl);
    onTabChanged?.(tabId);
    for (const btn of navButtons) {
      btn.setAttribute('aria-selected', String(btn.dataset.settingsTab === tabId));
    }
    for (const pane of panes) {
      pane.hidden = pane.dataset.settingsPane !== tabId;
    }
    if (tabId === 'agents') {
      if (!channels.length && !loadingChannels) void refreshChannels();
      else renderChannelsList();
    } else if (tabId === 'mcp') {
      void refreshMcpStatus();
      void refreshBlenderStatus();
    } else if (tabId === 'providers') {
      renderProviderSummary();
      onProvidersTabOpened?.();
    } else if (tabId === 'storage') {
      renderPaths();
      void refreshFfmpegStatus();
    } else if (tabId === 'about') {
      renderAbout();
      if (!channels.length && !loadingChannels) void refreshChannels();
      else renderComponentsList();
      void refreshBlenderStatus();
    }
  }

  function populateGeneralForm() {
    const s = getSettings();
    byId('setting-language').value = s.language;
    byId('setting-theme').value = 'dark';
    byId('setting-auto-save').value = s.autoSaveSeconds;
    byId('setting-edit-aux-nodes').checked = !!s.createEditAuxNodes;
    byId('setting-model-keymap').value = s.modelKeymap || 'maya';
    byId('setting-video-playback').value = s.videoPlayback || 'manual';
    ffmpegPathInput.value = s.ffmpegPath || '';
  }

  function renderPaths() {
    const info = getAppInfo?.() ?? {};
    const project = getProject?.();
    dataDirTextEl.textContent = info.dataDirectory || '—';
    projectPathTextEl.textContent = project?.manifestPath || text('noProject');
  }

  function renderAbout() {
    const info = getAppInfo?.() ?? {};
    aboutVersionEl.textContent = `Apeiform v${info.appVersion || '0.7.5'}`;
  }

  // ---- Blender 5.2 & Official Blender Lab MCP ----

  function blenderReadiness(status = blenderStatus) {
    if (!status) return { ready: false, reasons: [text('settingsCompNotDetected')] };
    const reasons = [];
    if (!status.installed || !status.meetsMinVersion)
      reasons.push(status.installed ? text('settingsBlenderVersionLow') : text('settingsBlenderMissing'));
    if (!status.mcpServerInstalled) reasons.push(text('settingsBlenderMcpMissing'));
    if (!status.liveBridgeReachable) reasons.push(text('settingsBlenderBridgeOffline'));
    if (!status.officialAddonDetectedInUserConfig) reasons.push(text('settingsBlenderAddonAbsent'));
    return { ready: reasons.length === 0, reasons };
  }

  function showBlenderReadiness() {
    const readiness = blenderReadiness();
    if (readiness.ready) showBlenderResult(true);
    else showBlenderResult('warning', readiness.reasons.join('、'));
  }

  async function refreshBlenderStatus(notify = false) {
    if (loadingBlender || !blenderMetaEl) return false;
    loadingBlender = true;
    try {
      blenderStatus = await call('blender.status');
      renderBlenderSection();
      renderComponentsList();
      if (notify) showBlenderReadiness();
      return true;
    } catch (err) {
      showBlenderResult(false, redactText(err?.message || text('genericError')));
      return false;
    } finally {
      loadingBlender = false;
    }
  }

  function renderBlenderSection() {
    if (!blenderMetaEl || !blenderStatus) return;
    const b = blenderStatus;
    blenderMetaEl.replaceChildren();

    const addRow = (title, label, tone, actionLabel, action) => {
      const row = element('div', 'blender-status-row');
      const info = element('div', 'blender-status-info');
      const state = element('span', 'agent-status-pill', label);
      state.dataset.status = tone;
      info.append(element('strong', '', title), state);
      row.append(info);
      if (actionLabel && action) {
        const btn = element('button', 'secondary settings-sm-btn', actionLabel);
        btn.type = 'button';
        btn.addEventListener('click', () => void action(btn, row));
        row.append(btn);
      }
      blenderMetaEl.append(row);
      return row;
    };

    const versionReady = b.installed && b.meetsMinVersion;
    addRow(text('settingsBlenderVersionLabel'),
      versionReady ? (b.version || text('settingsBlenderReady')) : (b.installed ? text('settingsBlenderVersionLow') : text('settingsBlenderMissing')),
      versionReady ? 'ready' : 'error',
      versionReady ? null : text('settingsBlenderPickBtn'),
      async (btn) => {
        try {
          const picked = await request('desktop.pickBlender');
          if (!picked) return;
          if (blenderPathInput) blenderPathInput.value = picked;
          await saveBlenderConfig(btn);
        } catch (err) {
          showBlenderResult(false, redactText(err?.message || text('genericError')));
        }
      });

    addRow(text('settingsBlenderMcpLabel'),
      b.mcpServerInstalled ? text('settingsBlenderMcpInstalled') : text('settingsBlenderMcpMissing'),
      b.mcpServerInstalled ? 'ready' : 'error',
      b.mcpServerInstalled ? text('settingsCompCheckUpdate') : text('settingsCompInstall'),
      async (btn) => runComponentAction('blender-mcp', b.mcpServerInstalled ? 'update' : 'install', btn));

    addRow(text('settingsBlenderBridgeLabel'),
      b.liveBridgeReachable ? `${text('settingsBlenderBridgeOnline')} (${b.bridgeHost}:${b.bridgePort})` : text('settingsBlenderBridgeOffline'),
      b.liveBridgeReachable ? 'ready' : 'error',
      b.liveBridgeReachable ? null : text('settingsBlenderLaunchBtn'),
      async (btn) => launchBlender(btn));

    const addonRow = addRow(text('settingsBlenderAddonLabel'),
      b.officialAddonDetectedInUserConfig ? text('settingsBlenderAddonPresent') : text('settingsBlenderAddonAbsent'),
      b.officialAddonDetectedInUserConfig ? 'ready' : 'warning',
      text('settingsBlenderConfigureBtn'),
      async () => showExtensionConfirm(addonRow));

    if (b.executablePath) blenderMetaEl.append(element('span', 'subtle mf-mono settings-comp-path', b.executablePath));

    if (blenderPathInput) blenderPathInput.value = b.customExecutablePath || b.executablePath || '';
    if (blenderModeSelect && b.executionMode) blenderModeSelect.value = b.executionMode;
    if (blenderHostInput) blenderHostInput.value = b.bridgeHost || '127.0.0.1';
    if (blenderPortInput) blenderPortInput.value = String(b.bridgePort || 9876);
    if (blenderManualNoteEl) blenderManualNoteEl.textContent = b.manualAddonHint || '';
    if (blenderWarningsEl) {
      blenderWarningsEl.replaceChildren();
      for (const w of (b.warnings ?? [])) {
        blenderWarningsEl.append(element('p', 'settings-ch-warning', redactText(w)));
      }
    }
  }

  function showExtensionConfirm(row) {
    const existing = row.querySelector('.settings-inline-confirm');
    if (existing) { existing.remove(); return; }
    const box = element('div', 'settings-inline-confirm');
    box.append(element('span', '', text('settingsBlenderExtensionConfirm')));
    const launchBtn = element('button', 'primary settings-sm-btn', text('settingsBlenderLaunchBtn'));
    launchBtn.type = 'button';
    const recheckBtn = element('button', 'secondary settings-sm-btn', text('settingsChReprobe'));
    recheckBtn.type = 'button';
    const closeBtn = element('button', 'quiet settings-sm-btn', text('close'));
    closeBtn.type = 'button';
    launchBtn.addEventListener('click', () => void launchBlender(launchBtn));
    recheckBtn.addEventListener('click', () => void refreshBlenderStatus(true));
    closeBtn.addEventListener('click', () => box.remove());
    box.append(launchBtn, recheckBtn, closeBtn);
    row.append(box);
  }

  async function launchBlender(btn = null) {
    if (btn) btn.disabled = true;
    try {
      const launched = await call('blender.launch');
      if (!launched) throw new Error(text('settingsBlenderLaunchFailed'));
      const refreshed = await refreshBlenderStatus();
      if (refreshed) showBlenderReadiness();
    } catch (err) {
      showBlenderResult(false, redactText(err?.message || text('genericError')));
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  async function saveBlenderConfig(btn = null) {
    if (savingBlender) return;
    savingBlender = true;
    if (btn instanceof HTMLButtonElement) btn.disabled = true;
    if (blenderSaveBtn) blenderSaveBtn.disabled = true;
    try {
      const portNum = Number(blenderPortInput?.value || 9876);
      blenderStatus = await call('blender.config.save', {
        executablePath: (blenderPathInput?.value ?? '').trim(),
        bridgeHost: (blenderHostInput?.value ?? '127.0.0.1').trim(),
        bridgePort: Number.isInteger(portNum) ? portNum : 9876,
        executionMode: blenderModeSelect?.value || 'auto',
      });
      renderBlenderSection();
      renderComponentsList();
      showBlenderReadiness();
    } catch (err) {
      showBlenderResult(false, redactText(err?.message || text('genericError')));
    } finally {
      savingBlender = false;
      if (btn instanceof HTMLButtonElement) btn.disabled = false;
      if (blenderSaveBtn) blenderSaveBtn.disabled = false;
    }
  }

  // ---- Apeiform MCP Server & Active Session Grants ----

  async function refreshMcpStatus() {
    if (loadingMcp || !mcpMetaEl) return;
    loadingMcp = true;
    try {
      mcpStatus = await call('mcp.status');
      renderMcpSection();
    } catch (err) {
      showMcpResult(false, redactText(err?.message || text('genericError')));
    } finally {
      loadingMcp = false;
    }
  }

  function renderMcpSection() {
    if (!mcpMetaEl || !mcpStatus) return;
    if (mcpEnabledInput) mcpEnabledInput.checked = Boolean(mcpStatus.enabled);

    mcpMetaEl.replaceChildren();
    const pills = [
      { label: mcpStatus.enabled ? text('settingsMcpStateOn') : text('settingsMcpStateOff'), tone: mcpStatus.enabled ? 'ready' : 'muted' },
      { label: text('settingsMcpTransportStdio'), tone: 'ready' },
      { label: mcpStatus.executableAvailable ? text('settingsMcpBinaryReady') : text('settingsMcpBinaryMissing'), tone: mcpStatus.executableAvailable ? 'ready' : 'error' },
    ];
    for (const p of pills) {
      const pill = element('span', 'agent-status-pill', p.label);
      pill.dataset.status = p.tone;
      mcpMetaEl.append(pill);
    }
    if (mcpStatus.executablePath) {
      mcpMetaEl.append(element('span', 'subtle mf-mono settings-comp-path', mcpStatus.executablePath));
    }

    if (mcpChannelsEl) {
      mcpChannelsEl.replaceChildren();
      const supportList = Array.isArray(mcpStatus.channelSupport) ? mcpStatus.channelSupport : [];
      for (const item of supportList) {
        const row = element('div', 'settings-mcp-ch-row');
        const head = element('div', 'settings-mcp-ch-head');
        const badge = element('span', 'agent-status-pill', item.statusLabel || '');
        badge.dataset.status = item.supported ? 'ready' : 'muted';
        head.append(
          element('strong', 'settings-mcp-ch-name', item.displayName || item.channelId),
          badge,
          element('span', 'subtle mf-mono', item.transport || ''),
        );
        row.append(head);
        if (item.note) row.append(element('p', 'subtle settings-mcp-ch-note', item.note));
        mcpChannelsEl.append(row);
      }
    }

    if (mcpGrantsEl) {
      mcpGrantsEl.replaceChildren();
      const grants = Array.isArray(mcpStatus.activeGrants) ? mcpStatus.activeGrants : [];
      if (mcpGrantsEmptyEl) mcpGrantsEmptyEl.hidden = grants.length > 0;
      if (mcpRevokeAllBtn) mcpRevokeAllBtn.hidden = grants.length === 0;
      for (const g of grants) {
        const row = element('div', 'settings-mcp-grant-row');
        const info = element('div', 'settings-mcp-grant-info');
        const expText = g.expiresAt ? new Date(g.expiresAt).toLocaleTimeString() : '—';
        info.append(
          element('strong', '', `${g.projectName || 'Project'} · ${g.channelId || 'codex'} · ${g.permissionMode || 'ask'}`),
          element('span', 'subtle mf-mono', `${g.tokenId} · ${text('settingsMcpExpiresAt')} ${expText}`),
        );
        const revokeBtn = element('button', 'quiet settings-sm-btn settings-ch-remove-btn', text('settingsMcpRevokeOne'));
        revokeBtn.type = 'button';
        revokeBtn.addEventListener('click', () => void handleRevokeMcpGrant(g.tokenId));
        row.append(info, revokeBtn);
        mcpGrantsEl.append(row);
      }
    }
  }

  async function handleToggleMcpEnabled(enabled) {
    try {
      mcpStatus = await call('mcp.setEnabled', { enabled });
      renderMcpSection();
      showMcpResult(true);
    } catch (err) {
      showMcpResult(false, redactText(err?.message || text('genericError')));
      await refreshMcpStatus();
    }
  }

  async function handleRevokeMcpGrant(tokenId) {
    try {
      mcpStatus = await call('mcp.revokeGrant', { tokenId });
      renderMcpSection();
      showMcpResult(true);
    } catch (err) {
      showMcpResult(false, redactText(err?.message || text('genericError')));
    }
  }

  async function handleRevokeAllMcpGrants() {
    try {
      mcpStatus = await call('mcp.revokeAllGrants');
      renderMcpSection();
      showMcpResult(true);
    } catch (err) {
      showMcpResult(false, redactText(err?.message || text('genericError')));
    }
  }

  function renderProviderSummary() {
    if (!providerSummaryEl) return;
    const summary = getProviderSummary?.() ?? { image: 0, model: 0, video: 0 };
    providerSummaryEl.replaceChildren();
    const cards = [
      [text('kindImage'), summary.image],
      [text('kindModel'), summary.model],
      [text('kindVideo'), summary.video],
    ];
    for (const [label, count] of cards) {
      const card = element('div', 'settings-stat-card');
      card.append(
        element('span', 'settings-stat-label', label),
        element('strong', 'settings-stat-value mf-mono', String(count)),
      );
      providerSummaryEl.append(card);
    }
  }

  async function refreshFfmpegStatus() {
    if (!ffmpegStatusEl) return;
    try {
      const s = await call('media.ffmpegStatus');
      ffmpegStatusEl.textContent = s?.available
        ? text('ffmpegConfiguredSummary')
          .replace('{version}', s.version || 'FFmpeg')
          .replace('{encoder}', s.preferredH264Encoder || s.preferredHwAccel || 'CPU')
          .replace('{gpl}', s.gpl ? 'YES' : 'NO')
        : text('ffmpegMissingSummary');
    } catch {
      ffmpegStatusEl.textContent = text('ffmpegMissingSummary');
    }
  }

  function setResult(target, ok, detail = '', log = '') {
    if (!target) return;
    const prevTimer = resultTimers.get(target);
    if (prevTimer) clearTimeout(prevTimer);
    target.hidden = false;
    const tone = typeof ok === 'string' ? ok : (ok ? 'success' : 'error');
    target.dataset.tone = tone;
    target.replaceChildren();
    const row = element('div', 'settings-feedback-row');
    const message = tone === 'success'
      ? (detail || text('settingsActionOk'))
      : tone === 'warning'
        ? `${text('settingsNotReady')}${detail ? `：${detail}` : ''}`
        : `${text('settingsActionFailed')}${detail ? `：${detail}` : ''}`;
    row.append(element('span', 'settings-action-result-text', message));
    const closeBtn = element('button', 'icon-button settings-feedback-close', '×');
    closeBtn.type = 'button';
    closeBtn.setAttribute('aria-label', text('close'));
    closeBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      clearResult(target);
    });
    row.append(closeBtn);
    target.append(row);
    if (log) {
      const details = element('details', 'settings-action-log');
      details.append(element('summary', '', text('settingsActionDetails')));
      const pre = element('pre', 'settings-action-log-pre', '');
      pre.textContent = log;
      details.append(pre);
      target.append(details);
    }
    if (tone === 'success') {
      const timer = setTimeout(() => clearResult(target), 8000);
      resultTimers.set(target, timer);
    }
  }

  function clearResult(target) {
    if (!target) return;
    const prevTimer = resultTimers.get(target);
    if (prevTimer) clearTimeout(prevTimer);
    resultTimers.delete(target);
    target.hidden = true;
    target.replaceChildren();
  }

  function setCardFeedback(channelId, channelName, ok, detail = '', log = '') {
    if (!channelId) return;
    const prev = cardFeedbackMap.get(channelId);
    if (prev?.timer) clearTimeout(prev.timer);
    const tone = typeof ok === 'string' ? ok : (ok ? 'success' : 'error');
    const prefix = channelName ? `${channelName}：` : '';
    const body = detail || (tone === 'success' ? text('settingsActionOk') : text('settingsActionFailed'));
    const entry = {
      tone,
      message: body.startsWith(channelName || '\u0000') ? body : `${prefix}${body}`,
      log: log || '',
      timer: null,
    };
    if (tone === 'success') {
      entry.timer = setTimeout(() => {
        if (cardFeedbackMap.get(channelId) === entry) {
          cardFeedbackMap.delete(channelId);
          renderChannelsList();
        }
      }, 8000);
    }
    cardFeedbackMap.set(channelId, entry);
    renderChannelsList();
  }

  function clearCardFeedback(channelId) {
    const prev = cardFeedbackMap.get(channelId);
    if (prev?.timer) clearTimeout(prev.timer);
    cardFeedbackMap.delete(channelId);
    renderChannelsList();
  }

  function setModelFeedback(channelId, modelId, ok, detail = '') {
    const key = `${channelId}::${modelId}`;
    const prev = modelFeedbackMap.get(key);
    if (prev?.timer) clearTimeout(prev.timer);
    const tone = typeof ok === 'string' ? ok : (ok ? 'success' : 'error');
    const entry = {
      tone,
      message: detail || (tone === 'success' ? text('settingsActionOk') : text('settingsActionFailed')),
      timer: null,
    };
    if (tone === 'success') {
      entry.timer = setTimeout(() => {
        if (modelFeedbackMap.get(key) === entry) {
          modelFeedbackMap.delete(key);
          renderChannelsList();
        }
      }, 8000);
    }
    modelFeedbackMap.set(key, entry);
    renderChannelsList();
  }

  function clearModelFeedback(channelId, modelId) {
    const key = `${channelId}::${modelId}`;
    const prev = modelFeedbackMap.get(key);
    if (prev?.timer) clearTimeout(prev.timer);
    modelFeedbackMap.delete(key);
    renderChannelsList();
  }

  function showMcpResult(ok, detail = '', log = '') { setResult(mcpFeedbackEl, ok, detail, log); }
  function showBlenderResult(ok, detail = '', log = '') { setResult(blenderFeedbackEl, ok, detail, log); }

  function showInlineResult(trigger, ok, detail = '', log = '') {
    const host = trigger instanceof Element && trigger.isConnected
      ? trigger.closest('.settings-channel-card, .settings-comp-row, .blender-status-row')
      : null;
    if (host?.classList.contains('settings-channel-card') && host.dataset.channelId) {
      const ch = channels.find((c) => c.id === host.dataset.channelId);
      setCardFeedback(host.dataset.channelId, ch?.displayName || host.dataset.channelId, ok, detail, log);
      return;
    }
    if (!host) {
      if (activeTab === 'mcp') showBlenderResult(ok, detail, log);
      else if (activeTab === 'about') setResult(aboutFeedbackEl, ok, detail, log);
      return;
    }
    let box = host.querySelector(':scope > .settings-action-result');
    if (!box) {
      box = element('div', 'settings-action-result');
      host.append(box);
    }
    setResult(box, ok, detail, log);
  }

  async function refreshChannels({ notify = true } = {}) {
    if (loadingChannels) return channels;
    loadingChannels = true;
    channelRefreshBtn.disabled = true;
    componentRefreshBtn.disabled = true;
    try {
      const list = await call('agents.channels.list');
      channels = Array.isArray(list) ? list : [];
      clearResult(channelListErrorEl);
      if (notify) onChannelsChanged?.(channels);
      return channels;
    } catch (err) {
      setResult(channelListErrorEl, false, redactText(err?.message || text('agentProbeFailed')));
      return channels;
    } finally {
      loadingChannels = false;
      channelRefreshBtn.disabled = false;
      componentRefreshBtn.disabled = false;
      renderChannelsList();
      renderComponentsList();
    }
  }

  function toModelConfigPayload(m) {
    return {
      modelId: m.modelId,
      displayName: m.displayName || m.modelId,
      isUserAdded: Boolean(m.isUserAdded),
      contextWindow: m.contextWindow ?? null,
      maxOutputTokens: m.maxOutputTokens ?? null,
      inputTypes: Array.isArray(m.inputTypes) && m.inputTypes.length ? [...m.inputTypes] : null,
      reasoningEfforts: Array.isArray(m.reasoningEfforts) ? [...m.reasoningEfforts] : null,
      defaultReasoningEffort: m.defaultReasoningEffort ?? null,
      lastVerifiedOk: m.lastVerifiedOk ?? null,
      lastVerifiedReason: m.lastVerifiedReason ?? null,
      lastVerifiedAt: m.lastVerifiedAt ?? null,
    };
  }

  function renderChannelsList() {
    if (!channelListEl) return;
    channelListEl.replaceChildren();
    const addedChannels = channels.filter((c) => c.added);
    channelEmptyEl.hidden = addedChannels.length > 0;

    for (const ch of addedChannels) {
      const expanded = expandedChannelIds.has(ch.id);
      const available = Boolean(ch.available);
      const caps = ch.modelParamCapabilities ?? {
        supportsContextWindow: true,
        supportsMaxOutputTokens: false,
        supportsImageInput: false,
        supportsReasoningEffort: false,
      };
      const chVerifyKey = `ch:${ch.id}`;
      const isVerifyingCh = verifyingKeys.has(chVerifyKey);

      const card = element('article', 'settings-channel-card');
      card.dataset.enabled = String(Boolean(ch.enabled));
      card.dataset.default = String(Boolean(ch.isDefault));
      card.dataset.available = String(available);
      card.dataset.expanded = String(expanded);
      card.dataset.channelId = ch.id;

      // Collapsed rounded rectangle card header: strictly status dot, channel name, verify button, delete button, enable switch
      const head = element('div', 'settings-ch-head');
      const toggleExpand = () => {
        if (expandedChannelIds.has(ch.id)) expandedChannelIds.delete(ch.id);
        else expandedChannelIds.add(ch.id);
        renderChannelsList();
      };

      const titleTrigger = element('div', 'settings-ch-title-group');
      titleTrigger.setAttribute('role', 'button');
      titleTrigger.tabIndex = 0;
      titleTrigger.setAttribute('aria-expanded', String(expanded));
      const statusTooltip = available
        ? text('settingsChStatusAvailable')
        : `${text('settingsChStatusUnavailable')}${ch.unavailableReason ? `：${ch.unavailableReason}` : ''}`;

      const dot = element('span', 'agent-status-dot');
      dot.dataset.status = available ? 'ready' : 'error';
      dot.dataset.available = String(available);
      dot.title = statusTooltip;
      dot.setAttribute('aria-label', statusTooltip);

      const nameEl = element('strong', 'settings-ch-name', ch.displayName);
      titleTrigger.append(dot, nameEl);
      titleTrigger.addEventListener('click', toggleExpand);
      titleTrigger.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          toggleExpand();
        }
      });

      const controls = element('div', 'settings-ch-card-controls');
      const verifyBtn = element('button', 'secondary settings-sm-btn settings-ch-verify-btn',
        isVerifyingCh ? text('settingsChVerifyingShort') : text('settingsChVerify'));
      verifyBtn.type = 'button';
      verifyBtn.disabled = isVerifyingCh || !ch.supportsRealVerify;
      verifyBtn.title = ch.supportsRealVerify ? text('settingsChVerifyCostNote') : text('settingsChVerifyUnsupported');
      verifyBtn.addEventListener('click', (e) => {
        e.stopPropagation();
        void handleVerifyChannel(ch, null);
      });

      const removeBtn = element('button', 'quiet settings-sm-btn settings-ch-remove-btn', text('settingsChRemove'));
      removeBtn.type = 'button';
      removeBtn.addEventListener('click', (e) => {
        e.stopPropagation();
        void handleRemoveChannel(ch);
      });

      const toggleLabel = element('label', 'settings-switch');
      toggleLabel.addEventListener('click', (e) => e.stopPropagation());
      const toggleInput = document.createElement('input');
      toggleInput.type = 'checkbox';
      toggleInput.checked = Boolean(ch.enabled);
      toggleInput.disabled = !ch.implemented;
      toggleInput.setAttribute('aria-label', `${text('settingsChEnableToggle')} ${ch.displayName}`);
      toggleInput.addEventListener('change', () => void handleToggleEnabled(ch, toggleInput.checked));
      toggleLabel.append(toggleInput, element('span', 'settings-switch-slider'));

      controls.append(verifyBtn, removeBtn, toggleLabel);
      head.append(titleTrigger, controls);
      card.append(head);

      // Inline card-scoped feedback (with channel name, close button, and auto-dismiss on success)
      const cardFb = cardFeedbackMap.get(ch.id);
      if (cardFb) {
        const fbBox = element('div', 'settings-action-result settings-card-feedback');
        fbBox.dataset.tone = cardFb.tone;
        fbBox.setAttribute('role', 'status');
        const fbRow = element('div', 'settings-feedback-row');
        fbRow.append(element('span', 'settings-action-result-text', cardFb.message));
        const fbClose = element('button', 'icon-button settings-feedback-close', '×');
        fbClose.type = 'button';
        fbClose.setAttribute('aria-label', text('close'));
        fbClose.addEventListener('click', (e) => {
          e.stopPropagation();
          clearCardFeedback(ch.id);
        });
        fbRow.append(fbClose);
        fbBox.append(fbRow);
        if (cardFb.log) {
          const det = element('details', 'settings-action-log');
          det.append(element('summary', '', text('settingsActionDetails')));
          const pre = element('pre', 'settings-action-log-pre', '');
          pre.textContent = cardFb.log;
          det.append(pre);
          fbBox.append(det);
        }
        card.append(fbBox);
      }

      // Expanded internal configuration drawer
      if (expanded) {
        const drawer = element('div', 'settings-ch-drawer');

        // Honest availability summary + verify cost note + quick channel actions
        const statusBar = element('div', 'settings-ch-drawer-status');
        const statusBadge = element('span', 'agent-status-pill', statusTooltip);
        statusBadge.dataset.status = available ? 'ready' : 'error';
        statusBar.append(statusBadge);
        if (ch.isDefault) {
          statusBar.append(element('span', 'settings-ch-default-pill', text('settingsChDefaultBadge')));
        }
        if (ch.componentVersion) {
          statusBar.append(element('span', 'settings-ch-version mf-mono', ch.componentVersion));
        }
        if (ch.enabled && ch.implemented && !ch.isDefault) {
          const defBtn = element('button', 'quiet settings-sm-btn', text('settingsChSetDefault'));
          defBtn.type = 'button';
          defBtn.addEventListener('click', () => void handleSetDefault(ch));
          statusBar.append(defBtn);
        }
        if (ch.id === 't3-code' && ch.installed && !ch.hostRunning) {
          const launchBtn = element('button', 'primary settings-sm-btn', text('settingsChLaunchT3'));
          launchBtn.type = 'button';
          launchBtn.addEventListener('click', () => void handleLaunchHost('t3-code', launchBtn));
          statusBar.append(launchBtn);
        }
        if (ch.id === 'antigravity' && !ch.dependencyReady) {
          const gotoT3Btn = element('button', 'secondary settings-sm-btn', text('settingsChSetupT3First'));
          gotoT3Btn.type = 'button';
          gotoT3Btn.addEventListener('click', () => openWizard('t3-code'));
          statusBar.append(gotoT3Btn);
        }
        drawer.append(statusBar);

        if (ch.supportsRealVerify) {
          drawer.append(element('p', 'subtle settings-ch-cost-note', text('settingsChVerifyCostNote')));
        }

        // Antigravity account picker when multiple accounts exist
        if (ch.id === 'antigravity' && ch.accounts?.length > 0) {
          const accWrap = element('label', 'settings-ch-inline-field');
          accWrap.append(element('span', '', text('settingsChAccount')));
          const accSel = document.createElement('select');
          for (const a of ch.accounts) {
            const label = a.summary ? `${a.displayName} (${a.summary})` : a.displayName;
            const opt = new Option(label, a.accountId);
            if (a.accountId === ch.accountId) opt.selected = true;
            accSel.append(opt);
          }
          accSel.addEventListener('change', () => void handleUpdateChannelConfig(ch, { accountId: accSel.value }));
          accWrap.append(accSel);
          drawer.append(accWrap);
        }

        // Models section (only for implemented channels)
        if (ch.implemented) {
          const modelsSec = element('div', 'settings-ch-models-section');
          const modelsHead = element('div', 'settings-ch-models-head');
          modelsHead.append(element('strong', '', text('settingsChModelsHeading')));
          const fetchBtn = element('button', 'secondary settings-sm-btn', text('settingsChFetchModels'));
          fetchBtn.type = 'button';
          fetchBtn.addEventListener('click', () => void handleFetchChannelModels(ch, fetchBtn));
          modelsHead.append(fetchBtn);
          modelsSec.append(modelsHead);

          // Add model inline form
          const addRow = element('div', 'settings-model-add-row');
          const addIdInput = document.createElement('input');
          addIdInput.type = 'text';
          addIdInput.maxLength = 200;
          addIdInput.placeholder = text('settingsChAddModelIdPlaceholder');
          addIdInput.setAttribute('aria-label', text('settingsChAddModelIdPlaceholder'));
          const addNameInput = document.createElement('input');
          addNameInput.type = 'text';
          addNameInput.maxLength = 120;
          addNameInput.placeholder = text('settingsChAddModelNamePlaceholder');
          addNameInput.setAttribute('aria-label', text('settingsChAddModelNamePlaceholder'));
          const addModelBtn = element('button', 'secondary settings-sm-btn', text('settingsChAddModelBtn'));
          addModelBtn.type = 'button';
          addModelBtn.addEventListener('click', () => {
            const rawId = addIdInput.value.trim();
            const rawName = addNameInput.value.trim();
            if (!rawId) {
              setCardFeedback(ch.id, ch.displayName, false, text('settingsChModelIdRequired'));
              return;
            }
            const existing = ch.models ?? [];
            if (existing.some((m) => m.modelId.toLowerCase() === rawId.toLowerCase())) {
              setCardFeedback(ch.id, ch.displayName, false, text('settingsChModelDuplicate'));
              return;
            }
            const nextConfigs = [
              ...existing.map(toModelConfigPayload),
              {
                modelId: rawId,
                displayName: rawName || rawId,
                isUserAdded: true,
                contextWindow: null,
                maxOutputTokens: null,
                inputTypes: caps.supportsImageInput ? ['text', 'image'] : ['text'],
                reasoningEfforts: caps.supportsReasoningEffort ? ['low', 'medium', 'high'] : null,
                defaultReasoningEffort: caps.supportsReasoningEffort ? 'medium' : null,
              },
            ];
            void handleSaveChannelModels(
              ch,
              nextConfigs,
              ch.defaultModelId || rawId,
              text('settingsChModelAdded').replace('{name}', rawName || rawId),
            );
          });
          addRow.append(addIdInput, addNameInput, addModelBtn);
          modelsSec.append(addRow);

          // Model list
          const modelsListEl = element('div', 'settings-model-list');
          const models = ch.models ?? [];
          if (!models.length) {
            modelsListEl.append(element('p', 'subtle settings-model-empty', text('settingsChNoModelsYet')));
          } else {
            for (const m of models) {
              const mKey = `${ch.id}::${m.modelId}`;
              const mExpanded = expandedModelKeys.has(mKey);
              const mVerifying = verifyingKeys.has(`m:${mKey}`);
              const mStatusState = m.lastVerifiedOk === true
                ? 'ready'
                : m.lastVerifiedOk === false
                  ? 'error'
                  : 'untested';
              const mAvail = mStatusState !== 'error';
              const mStatusTitle = mStatusState === 'ready'
                ? text('settingsChModelVerifiedLive')
                : mStatusState === 'untested'
                  ? text('settingsChModelUntested')
                  : `${text('settingsChStatusUnavailable')}${m.lastVerifiedReason ? `：${m.lastVerifiedReason}` : ''}`;
              const isDefModel = ch.defaultModelId && ch.defaultModelId.toLowerCase() === m.modelId.toLowerCase();

              const mRow = element('div', 'settings-model-item');
              mRow.dataset.modelId = m.modelId;
              mRow.dataset.available = String(mAvail);
              mRow.dataset.verifyState = mStatusState;

              const mTop = element('div', 'settings-model-row');
              const mLeft = element('div', 'settings-model-info');
              const mDot = element('span', 'agent-status-dot');
              mDot.dataset.status = mStatusState;
              mDot.title = mStatusTitle;
              mDot.setAttribute('aria-label', mStatusTitle);
              mLeft.append(mDot, element('span', 'settings-model-name', m.displayName || m.modelId));
              if (m.displayName && m.displayName !== m.modelId) {
                mLeft.append(element('span', 'subtle mf-mono settings-model-id', m.modelId));
              }
              if (isDefModel) {
                mLeft.append(element('span', 'settings-ch-default-pill', text('settingsChDefaultBadge')));
              }

              const mActions = element('div', 'settings-model-actions');
              if (!isDefModel) {
                const setDefModelBtn = element('button', 'quiet settings-xs-btn', text('settingsChSetDefault'));
                setDefModelBtn.type = 'button';
                setDefModelBtn.addEventListener('click', () => {
                  const configs = models.map(toModelConfigPayload);
                  void handleSaveChannelModels(ch, configs, m.modelId, text('settingsChDefaultSaved').replace('{name}', m.displayName || m.modelId));
                });
                mActions.append(setDefModelBtn);
              }

              const mVerifyBtn = element('button', 'secondary settings-xs-btn',
                mVerifying ? text('settingsChVerifyingShort') : text('settingsChVerify'));
              mVerifyBtn.type = 'button';
              mVerifyBtn.disabled = mVerifying || !ch.supportsRealVerify;
              mVerifyBtn.title = text('settingsChVerifyCostNote');
              mVerifyBtn.addEventListener('click', () => void handleVerifyChannel(ch, m.modelId));
              mActions.append(mVerifyBtn);

              const hasAnyEditableParam = caps.supportsContextWindow || caps.supportsMaxOutputTokens || caps.supportsImageInput || caps.supportsReasoningEffort;
              if (hasAnyEditableParam) {
                const mParamBtn = element('button', 'quiet settings-xs-btn', text('settingsChModelParamsBtn'));
                mParamBtn.type = 'button';
                mParamBtn.setAttribute('aria-expanded', String(mExpanded));
                mParamBtn.addEventListener('click', () => {
                  if (expandedModelKeys.has(mKey)) expandedModelKeys.delete(mKey);
                  else expandedModelKeys.add(mKey);
                  renderChannelsList();
                });
                mActions.append(mParamBtn);
              }

              const mDelBtn = element('button', 'quiet settings-xs-btn settings-ch-remove-btn', text('settingsChRemove'));
              mDelBtn.type = 'button';
              mDelBtn.addEventListener('click', () => {
                const remaining = models.filter((item) => item.modelId !== m.modelId).map(toModelConfigPayload);
                const nextDefault = isDefModel ? (remaining[0]?.modelId || '') : (ch.defaultModelId || '');
                void handleSaveChannelModels(
                  ch,
                  remaining,
                  nextDefault,
                  text('settingsChModelDeleted').replace('{name}', m.displayName || m.modelId),
                );
              });
              mActions.append(mDelBtn);

              mTop.append(mLeft, mActions);
              mRow.append(mTop);

              // Per-model inline feedback
              const mFb = modelFeedbackMap.get(mKey);
              if (mFb) {
                const mFbBox = element('div', 'settings-action-result settings-model-feedback');
                mFbBox.dataset.tone = mFb.tone;
                const mFbRow = element('div', 'settings-feedback-row');
                mFbRow.append(element('span', 'settings-action-result-text', mFb.message));
                const mFbClose = element('button', 'icon-button settings-feedback-close', '×');
                mFbClose.type = 'button';
                mFbClose.setAttribute('aria-label', text('close'));
                mFbClose.addEventListener('click', () => clearModelFeedback(ch.id, m.modelId));
                mFbRow.append(mFbClose);
                mFbBox.append(mFbRow);
                mRow.append(mFbBox);
              }

              // Per-model parameter editor (only genuinely wired parameters for this channel; preserves unsaved drafts across re-renders)
              if (mExpanded && hasAnyEditableParam) {
                const draft = modelParamDrafts.get(mKey) ?? null;
                const pBox = element('div', 'settings-model-params');
                const pGrid = element('div', 'settings-model-params-grid');
                const saveParamsBtn = element('button', 'primary settings-xs-btn', text('settingsChModelSaveParamsBtn'));
                saveParamsBtn.type = 'button';

                let ctxInput = null;
                let maxOutInput = null;
                let imageCheck = null;
                let currentEfforts = caps.supportsReasoningEffort
                  ? [...(draft?.efforts ?? (Array.isArray(m.reasoningEfforts) ? m.reasoningEfforts : ['low', 'medium', 'high']))]
                  : null;
                let chosenDefault = caps.supportsReasoningEffort
                  ? (draft?.defaultEffort ?? m.defaultReasoningEffort ?? currentEfforts?.[0] ?? '')
                  : '';

                const persistDraft = () => {
                  modelParamDrafts.set(mKey, {
                    contextWindow: ctxInput ? ctxInput.value : (m.contextWindow != null ? String(m.contextWindow) : ''),
                    maxOutputTokens: maxOutInput ? maxOutInput.value : (m.maxOutputTokens != null ? String(m.maxOutputTokens) : ''),
                    imageChecked: imageCheck ? imageCheck.checked : (Array.isArray(m.inputTypes) ? m.inputTypes.includes('image') : true),
                    efforts: currentEfforts ? [...currentEfforts] : null,
                    defaultEffort: chosenDefault,
                    dirty: true,
                  });
                  saveParamsBtn.textContent = `${text('settingsChModelSaveParamsBtn')} *`;
                };
                if (draft?.dirty) saveParamsBtn.textContent = `${text('settingsChModelSaveParamsBtn')} *`;

                if (caps.supportsContextWindow) {
                  const f = element('label', 'settings-ch-inline-field');
                  f.append(element('span', '', text('settingsChModelContextWindow')));
                  ctxInput = document.createElement('input');
                  ctxInput.type = 'number';
                  ctxInput.min = '1024';
                  ctxInput.max = '10000000';
                  ctxInput.step = '1024';
                  ctxInput.placeholder = '128000';
                  ctxInput.value = draft ? draft.contextWindow : (m.contextWindow != null ? String(m.contextWindow) : '');
                  ctxInput.addEventListener('input', persistDraft);
                  f.append(ctxInput);
                  pGrid.append(f);
                }

                if (caps.supportsMaxOutputTokens) {
                  const f = element('label', 'settings-ch-inline-field');
                  f.append(element('span', '', text('settingsChModelMaxOutput')));
                  maxOutInput = document.createElement('input');
                  maxOutInput.type = 'number';
                  maxOutInput.min = '64';
                  maxOutInput.max = '2000000';
                  maxOutInput.step = '256';
                  maxOutInput.placeholder = '16384';
                  maxOutInput.value = draft ? draft.maxOutputTokens : (m.maxOutputTokens != null ? String(m.maxOutputTokens) : '');
                  maxOutInput.addEventListener('input', persistDraft);
                  f.append(maxOutInput);
                  pGrid.append(f);
                }

                if (caps.supportsImageInput) {
                  const f = element('div', 'settings-ch-inline-field');
                  f.append(element('span', '', text('settingsChModelInputTypes')));
                  const checks = element('div', 'settings-model-input-checks');
                  const textLbl = element('label', 'check-label');
                  const textCb = document.createElement('input');
                  textCb.type = 'checkbox';
                  textCb.checked = true;
                  textCb.disabled = true;
                  textLbl.append(textCb, element('span', '', text('settingsChModelInputText')));
                  const imgLbl = element('label', 'check-label');
                  imageCheck = document.createElement('input');
                  imageCheck.type = 'checkbox';
                  imageCheck.checked = draft ? Boolean(draft.imageChecked) : (Array.isArray(m.inputTypes) ? m.inputTypes.includes('image') : true);
                  imageCheck.addEventListener('change', persistDraft);
                  imgLbl.append(imageCheck, element('span', '', text('settingsChModelInputImage')));
                  checks.append(textLbl, imgLbl);
                  f.append(checks);
                  pGrid.append(f);
                }

                pBox.append(pGrid);

                // Reasoning effort tiers (add/remove tiers from low/medium/high/xhigh/max + default tier)
                let defaultEffortSel = null;
                if (caps.supportsReasoningEffort) {
                  const effWrap = element('div', 'settings-model-efforts');
                  effWrap.append(element('span', 'settings-model-efforts-label', text('settingsChModelReasoningEfforts')));
                  const chipRow = element('div', 'settings-effort-chips');
                  const addRowEff = element('div', 'settings-effort-add-row');
                  const defWrap = element('label', 'settings-ch-inline-field settings-effort-default-field');
                  defWrap.append(element('span', '', text('settingsChModelDefaultEffort')));
                  defaultEffortSel = document.createElement('select');
                  defWrap.append(defaultEffortSel);

                  const renderEffortControls = () => {
                    chipRow.replaceChildren();
                    if (!currentEfforts.length) {
                      chipRow.append(element('span', 'subtle', text('settingsChModelNoEfforts')));
                    } else {
                      for (const tier of currentEfforts) {
                        const chip = element('span', 'settings-effort-chip');
                        chip.dataset.tier = tier;
                        chip.append(element('span', '', tier));
                        const rm = element('button', 'settings-effort-chip-rm', '×');
                        rm.type = 'button';
                        rm.setAttribute('aria-label', `${text('settingsChRemove')} ${tier}`);
                        rm.addEventListener('click', () => {
                          currentEfforts = currentEfforts.filter((t) => t !== tier);
                          if (chosenDefault === tier) chosenDefault = currentEfforts[0] || '';
                          persistDraft();
                          renderEffortControls();
                        });
                        chip.append(rm);
                        chipRow.append(chip);
                      }
                    }

                    addRowEff.replaceChildren();
                    const remainingTiers = ALL_REASONING_EFFORTS.filter((t) => !currentEfforts.includes(t));
                    for (const tier of remainingTiers) {
                      const addTierBtn = element('button', 'quiet settings-xs-btn settings-effort-add-btn', `+ ${tier}`);
                      addTierBtn.type = 'button';
                      addTierBtn.addEventListener('click', () => {
                        currentEfforts = ALL_REASONING_EFFORTS.filter((t) => currentEfforts.includes(t) || t === tier);
                        if (!chosenDefault) chosenDefault = tier;
                        persistDraft();
                        renderEffortControls();
                      });
                      addRowEff.append(addTierBtn);
                    }

                    defaultEffortSel.replaceChildren();
                    if (!currentEfforts.length) {
                      defaultEffortSel.append(new Option('—', ''));
                      defaultEffortSel.disabled = true;
                    } else {
                      defaultEffortSel.disabled = false;
                      if (!currentEfforts.includes(chosenDefault)) chosenDefault = currentEfforts[0];
                      for (const tier of currentEfforts) {
                        const opt = new Option(tier, tier);
                        if (tier === chosenDefault) opt.selected = true;
                        defaultEffortSel.append(opt);
                      }
                    }
                  };
                  defaultEffortSel.addEventListener('change', () => {
                    chosenDefault = defaultEffortSel.value;
                    persistDraft();
                  });
                  renderEffortControls();
                  effWrap.append(chipRow, addRowEff, defWrap);
                  pBox.append(effWrap);
                }

                const saveRow = element('div', 'settings-model-save-row');
                saveParamsBtn.addEventListener('click', () => {
                  const ctxVal = ctxInput && ctxInput.value.trim() !== '' ? Math.round(Number(ctxInput.value)) : null;
                  const maxOutVal = maxOutInput && maxOutInput.value.trim() !== '' ? Math.round(Number(maxOutInput.value)) : null;
                  const nextInputs = caps.supportsImageInput
                    ? (imageCheck?.checked ? ['text', 'image'] : ['text'])
                    : ['text'];
                  const updatedConfigs = models.map((item) => {
                    const base = toModelConfigPayload(item);
                    if (item.modelId !== m.modelId) return base;
                    return {
                      ...base,
                      contextWindow: Number.isFinite(ctxVal) && ctxVal >= 1024 ? ctxVal : null,
                      maxOutputTokens: Number.isFinite(maxOutVal) && maxOutVal >= 64 ? maxOutVal : null,
                      inputTypes: nextInputs,
                      reasoningEfforts: caps.supportsReasoningEffort ? [...(currentEfforts ?? [])] : null,
                      defaultReasoningEffort: caps.supportsReasoningEffort ? (defaultEffortSel?.value || null) : null,
                    };
                  });
                  modelParamDrafts.delete(mKey);
                  void handleSaveChannelModels(ch, updatedConfigs, ch.defaultModelId || null, text('settingsChModelParamsSaved'), m.modelId);
                });
                saveRow.append(saveParamsBtn);
                pBox.append(saveRow);
                mRow.append(pBox);
              }

              modelsListEl.append(mRow);
            }
          }
          modelsSec.append(modelsListEl);
          drawer.append(modelsSec);
        }

        card.append(drawer);
      }

      channelListEl.append(card);
    }
  }

  async function handleToggleEnabled(ch, enabled) {
    try {
      await call('agents.channels.setEnabled', { id: ch.id, enabled });
      await refreshChannels();
      setCardFeedback(
        ch.id,
        ch.displayName,
        true,
        text(enabled ? 'settingsChEnabledNotice' : 'settingsChDisabledNotice').replace('{name}', ch.displayName),
      );
    } catch (err) {
      setCardFeedback(ch.id, ch.displayName, false, redactText(err?.message || text('genericError')));
      await refreshChannels({ notify: false });
    }
  }

  async function handleUpdateChannelConfig(ch, patch) {
    try {
      const payload = {
        id: ch.id,
        displayName: ch.displayName,
        added: true,
        enabled: ch.enabled,
        setAsDefault: ch.isDefault,
        accountId: patch.accountId ?? ch.accountId ?? null,
        defaultModelId: 'defaultModelId' in patch ? patch.defaultModelId : (ch.defaultModelId ?? null),
      };
      if ('manualModelId' in patch) payload.manualModelId = patch.manualModelId;
      await call('agents.channels.save', payload);
      await refreshChannels();
      setCardFeedback(ch.id, ch.displayName, true, text('settingsChSavedNotice').replace('{name}', ch.displayName));
    } catch (err) {
      setCardFeedback(ch.id, ch.displayName, false, redactText(err?.message || text('genericError')));
    }
  }

  async function handleSaveChannelModels(ch, modelConfigs, defaultModelId, successMessage, targetModelId = null) {
    try {
      const updated = await call('agents.channels.models.save', {
        channelId: ch.id,
        models: modelConfigs,
        defaultModelId: defaultModelId ?? null,
      });
      if (updated?.id) {
        const idx = channels.findIndex((c) => c.id === updated.id);
        if (idx >= 0) channels[idx] = updated;
        onChannelsChanged?.(channels);
      } else {
        await refreshChannels();
      }
      if (targetModelId) setModelFeedback(ch.id, targetModelId, true, successMessage);
      else setCardFeedback(ch.id, ch.displayName, true, successMessage);
    } catch (err) {
      const msg = redactText(err?.message || text('genericError'));
      if (targetModelId) setModelFeedback(ch.id, targetModelId, false, msg);
      else setCardFeedback(ch.id, ch.displayName, false, msg);
    }
  }

  async function handleFetchChannelModels(ch, btn = null) {
    if (btn) btn.disabled = true;
    try {
      const res = await call('agents.channels.probe', { channelId: ch.id, accountId: ch.accountId || null });
      await refreshChannels();
      const count = res?.channel?.models?.length ?? 0;
      if (count > 0) {
        setCardFeedback(ch.id, ch.displayName, true, text('settingsChModelsFetched').replace('{count}', String(count)));
      } else {
        setCardFeedback(ch.id, ch.displayName, false, res?.message || text('settingsChNoModelsYet'));
      }
    } catch (err) {
      setCardFeedback(ch.id, ch.displayName, false, redactText(err?.message || text('genericError')));
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  async function handleSetDefault(ch) {
    try {
      const updated = await call('agents.channels.setDefault', {
        id: ch.id,
        defaultModelId: ch.defaultModelId || null,
      });
      if (Array.isArray(updated)) {
        channels = updated;
        onChannelsChanged?.(channels);
      } else {
        await refreshChannels();
      }
      setCardFeedback(ch.id, ch.displayName, true, text('settingsChDefaultSaved').replace('{name}', ch.displayName));
    } catch (err) {
      setCardFeedback(ch.id, ch.displayName, false, redactText(err?.message || text('genericError')));
    }
  }

  async function handleVerifyChannel(ch, modelId = null) {
    const busyKey = modelId ? `m:${ch.id}::${modelId}` : `ch:${ch.id}`;
    if (verifyingKeys.has(busyKey)) return;
    verifyingKeys.add(busyKey);
    renderChannelsList();
    try {
      const res = await call('agents.channels.verify', {
        channelId: ch.id,
        modelId: modelId || null,
        accountId: ch.accountId || null,
      });
      if (res?.channel?.id) {
        const idx = channels.findIndex((c) => c.id === res.channel.id);
        if (idx >= 0) channels[idx] = res.channel;
        onChannelsChanged?.(channels);
      } else {
        await refreshChannels();
      }
      const msg = res?.message || (res?.available ? text('settingsChStatusAvailable') : text('settingsChVerifyFailed'));
      const fullMsg = res?.costNote ? `${msg}（${res.costNote}）` : msg;
      if (modelId) setModelFeedback(ch.id, modelId, Boolean(res?.available), fullMsg);
      else setCardFeedback(ch.id, ch.displayName, Boolean(res?.available), fullMsg);
    } catch (err) {
      const msg = redactText(err?.message || text('genericError'));
      if (modelId) setModelFeedback(ch.id, modelId, false, msg);
      else setCardFeedback(ch.id, ch.displayName, false, msg);
    } finally {
      verifyingKeys.delete(busyKey);
      renderChannelsList();
    }
  }

  async function handleRemoveChannel(ch) {
    try {
      await call('agents.channels.delete', { id: ch.id });
      expandedChannelIds.delete(ch.id);
      cardFeedbackMap.delete(ch.id);
      await refreshChannels();
    } catch (err) {
      setCardFeedback(ch.id, ch.displayName, false, redactText(err?.message || text('genericError')));
    }
  }

  async function handleLaunchHost(channelId, btn = null) {
    if (btn) btn.disabled = true;
    const ch = channels.find((c) => c.id === channelId);
    const inWizard = wizardOpen && wizardChannelId === channelId;
    try {
      const res = await call('agents.channels.launchHost', { channelId });
      await refreshChannels();
      const msg = res?.message || text('settingsChLaunchFailed');
      if (inWizard) {
        setResult(wizardFeedbackEl, Boolean(res?.running), msg);
        await probeWizardChannel();
      } else {
        setCardFeedback(channelId, ch?.displayName || channelId, Boolean(res?.running), msg);
      }
    } catch (err) {
      const msg = redactText(err?.message || text('genericError'));
      if (inWizard) setResult(wizardFeedbackEl, false, msg);
      else setCardFeedback(channelId, ch?.displayName || channelId, false, msg);
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  // ---- 5-Step Channel Add Wizard ----

  function openWizard(preferredChannelId = null) {
    const firstNotAdded = channels.find((c) => !c.added && WIZARD_CHANNEL_ORDER.includes(c.id))?.id;
    wizardChannelId = preferredChannelId || firstNotAdded || 't3-code';
    wizardStep = 1;
    wizardProbe = null;
    wizardAccountId = '';
    wizardDefaultModel = '';
    wizardManualModel = '';
    wizardSetDefault = false;
    wizardOpen = true;
    wizardWrap.hidden = false;
    channelAddOpenBtn.hidden = true;
    setWizardError('');
    renderWizard();
    void probeWizardChannel();
  }

  function closeWizard() {
    wizardOpen = false;
    wizardWrap.hidden = true;
    channelAddOpenBtn.hidden = false;
    setWizardError('');
  }

  function setWizardError(msg) {
    if (!msg) {
      wizardError.hidden = true;
      wizardError.textContent = '';
    } else {
      wizardError.hidden = false;
      wizardError.textContent = msg;
    }
  }

  async function probeWizardChannel(accountOverride = null) {
    wizardBusy = true;
    setWizardError('');
    renderWizard();
    try {
      const res = await call('agents.channels.probe', {
        channelId: wizardChannelId,
        accountId: accountOverride ?? (wizardAccountId || null),
      });
      wizardProbe = res;
      const ch = res?.channel;
      if (ch) {
        if (ch.accountId) wizardAccountId = ch.accountId;
        else if (ch.accounts?.length) wizardAccountId = ch.accounts[0].accountId;
        const models = ch.models ?? [];
        if (models.length && !models.some((m) => m.modelId === wizardDefaultModel)) {
          wizardDefaultModel = ch.defaultModelId || models.find((m) => m.isDefault)?.modelId || models[0].modelId;
        }
      }
    } catch (err) {
      setWizardError(redactText(err?.message || text('agentProbeFailed')));
    } finally {
      wizardBusy = false;
      renderWizard();
    }
  }

  function wizardStepBlockReason(ch) {
    if (!ch) return text('wizardNeedProbe');
    if (wizardStep === 1) {
      if (!ch.implemented) return text('wizardChannelUnsupported');
      return '';
    }
    if (wizardStep === 2) {
      return ch.installed ? '' : text('wizardNeedInstall');
    }
    if (wizardStep === 3) {
      if (wizardChannelId === 'antigravity' && !channels.find((c) => c.id === 't3-code')?.added)
        return text('wizardNeedT3Added');
      if (!ch.hostRunning) return text('wizardNeedHost');
      if (ch.dependencyReady === false) return text('wizardNeedDependency');
      if (ch.authState === 'loggedOut') return text('wizardNeedLogin');
      if (wizardChannelId !== 'opencode' && ch.authState === 'unknown' && ch.status !== 'ready' && ch.status !== 'catalog_confirmed')
        return text('wizardNeedLoginCheck');
      return '';
    }
    if (wizardStep === 4) {
      // Allow proceeding with any model or after adding; user can also add/verify models inside the channel card
      return '';
    }
    return '';
  }

  function syncWizardFooter(ch) {
    const reason = wizardBusy || wizardStep >= WIZARD_TOTAL_STEPS ? '' : wizardStepBlockReason(ch);
    if (wizardHintEl) {
      wizardHintEl.hidden = !reason;
      wizardHintEl.textContent = reason;
    }
    wizardBackBtn.disabled = wizardBusy || wizardStep <= 1;
    wizardNextBtn.disabled = wizardBusy || Boolean(reason);
    wizardNextBtn.textContent = wizardStep >= WIZARD_TOTAL_STEPS ? text('wizardSaveEnableBtn') : text('wizardNextBtn');
    if (wizardSaveOnlyBtn) {
      wizardSaveOnlyBtn.hidden = wizardStep !== WIZARD_TOTAL_STEPS;
      wizardSaveOnlyBtn.disabled = wizardBusy;
      wizardSaveOnlyBtn.textContent = text('wizardSaveOnlyBtn');
    }
  }

  function renderWizard() {
    if (!wizardOpen) return;
    clearResult(wizardFeedbackEl);
    const stepLabels = [
      text('wizardStep1'),
      text('wizardStep2'),
      text('wizardStep3'),
      text('wizardStep4'),
      text('wizardStep5'),
    ];
    wizardStepBar.replaceChildren();
    stepLabels.forEach((label, idx) => {
      const n = idx + 1;
      const pill = element('span', 'wizard-step-pill', `${n}. ${label}`);
      pill.dataset.state = n < wizardStep ? 'done' : n === wizardStep ? 'active' : 'pending';
      wizardStepBar.append(pill);
    });

    wizardBody.replaceChildren();
    const ch = wizardProbe?.channel ?? channels.find((c) => c.id === wizardChannelId) ?? null;

    if (wizardStep === 1) {
      // Step 1: Select channel & zero-quota detection
      const grid = element('div', 'wizard-channel-grid');
      for (const cid of WIZARD_CHANNEL_ORDER) {
        const existing = channels.find((c) => c.id === cid);
        const btn = element('button', 'wizard-channel-option');
        btn.type = 'button';
        btn.dataset.selected = String(cid === wizardChannelId);
        const head = element('div', 'wizard-ch-opt-head');
        head.append(element('strong', '', existing?.displayName || cid));
        if (existing?.added) {
          head.append(element('span', 'agent-status-pill', text('settingsChAlreadyAdded')));
        }
        btn.append(head, element('span', 'subtle wizard-ch-opt-desc', channelDescription(cid, text)));
        btn.addEventListener('click', () => {
          wizardChannelId = cid;
          wizardAccountId = '';
          wizardDefaultModel = '';
          wizardManualModel = '';
          void probeWizardChannel();
        });
        grid.append(btn);
      }
      wizardBody.append(grid);

      const probeBox = element('div', 'wizard-probe-box');
      if (wizardBusy) {
        probeBox.append(element('p', 'subtle', text('agentProbing')));
      } else if (ch) {
        const meta = statusMeta(ch, text);
        const row = element('div', 'wizard-probe-head');
        const pill = element('span', 'agent-status-pill', meta.label);
        pill.dataset.status = meta.tone;
        row.append(
          element('strong', '', ch.displayName),
          pill,
          element('span', 'mf-mono subtle', ch.componentVersion || text('settingsCompNotDetected')),
        );
        const recheckBtn = element('button', 'quiet settings-sm-btn', text('settingsChReprobe'));
        recheckBtn.type = 'button';
        recheckBtn.addEventListener('click', () => void probeWizardChannel());
        row.append(recheckBtn);
        probeBox.append(row);
        if (ch.executablePath) {
          probeBox.append(element('p', 'subtle mf-mono wizard-path-line', ch.executablePath));
        }
        if (ch.warnings?.length) {
          for (const warning of ch.warnings) {
            probeBox.append(element('p', 'settings-ch-warning', redactText(warning)));
          }
        }
      }
      wizardBody.append(probeBox);
    } else if (wizardStep === 2) {
      // Step 2: Component check & install/update (allowlisted)
      const box = element('div', 'wizard-info-box');
      const installed = Boolean(ch?.installed);
      box.append(
        element('strong', '', installed ? text('wizardCompInstalledTitle') : text('wizardCompMissingTitle')),
        element('p', 'subtle', installed
          ? text('wizardCompInstalledDesc').replace('{ver}', ch?.componentVersion || '—')
          : text('wizardCompMissingDesc')),
      );
      if (ch?.installSourceHint) {
        box.append(element('code', 'wizard-cmd-box', ch.installSourceHint));
      }
      const actions = element('div', 'wizard-inline-actions');
      const compBtn = element('button', installed ? 'secondary settings-sm-btn' : 'primary settings-sm-btn',
        installed ? text('settingsCompCheckUpdate') : text('settingsCompInstall'));
      compBtn.type = 'button';
      compBtn.addEventListener('click', () => void runComponentAction(wizardChannelId, installed ? 'update' : 'install', compBtn));
      const reprobeBtn = element('button', 'quiet settings-sm-btn', text('settingsChReprobe'));
      reprobeBtn.type = 'button';
      reprobeBtn.addEventListener('click', () => void probeWizardChannel());
      actions.append(compBtn, reprobeBtn);
      box.append(actions);
      wizardBody.append(box);
    } else if (wizardStep === 3) {
      // Step 3: Login / Host running / Account picker
      const box = element('div', 'wizard-info-box');
      if (wizardChannelId === 't3-code') {
        box.append(
          element('strong', '', ch?.hostRunning ? text('wizardT3RunningTitle') : text('wizardT3StoppedTitle')),
          element('p', 'subtle', ch?.hostRunning ? text('wizardT3RunningDesc') : text('wizardT3StoppedDesc')),
        );
        if (!ch?.hostRunning) {
          const actions = element('div', 'wizard-inline-actions');
          const launchBtn = element('button', 'primary settings-sm-btn', text('settingsChLaunchT3'));
          launchBtn.type = 'button';
          launchBtn.addEventListener('click', () => void handleLaunchHost('t3-code', launchBtn));
          const recheckBtn = element('button', 'quiet settings-sm-btn', text('settingsChReprobe'));
          recheckBtn.type = 'button';
          recheckBtn.addEventListener('click', () => void probeWizardChannel());
          actions.append(launchBtn, recheckBtn);
          box.append(actions);
        }
      } else if (wizardChannelId === 'antigravity') {
        const t3Row = channels.find((c) => c.id === 't3-code');
        if (!t3Row?.added || !ch?.hostRunning) {
          box.append(
            element('strong', '', text('wizardAgyNeedT3Title')),
            element('p', 'settings-ch-warning', text('wizardAgyNeedT3Desc')),
          );
          const actions = element('div', 'wizard-inline-actions');
          const switchT3 = element('button', 'primary settings-sm-btn', text('settingsChSetupT3First'));
          switchT3.type = 'button';
          switchT3.addEventListener('click', () => {
            wizardChannelId = 't3-code';
            wizardStep = 1;
            void probeWizardChannel();
          });
          actions.append(switchT3);
          box.append(actions);
        } else {
          box.append(
            element('strong', '', text('wizardAgySelectAccountTitle')),
            element('p', 'subtle', text('wizardAgySelectAccountDesc')),
          );
          const accField = element('label', 'field');
          accField.append(element('span', '', text('settingsChAccount')));
          const accSel = document.createElement('select');
          for (const a of (ch?.accounts ?? [])) {
            const label = a.summary ? `${a.displayName} — ${a.summary}` : a.displayName;
            const opt = new Option(label, a.accountId);
            if (a.accountId === wizardAccountId) opt.selected = true;
            accSel.append(opt);
          }
          accSel.addEventListener('change', () => {
            wizardAccountId = accSel.value;
            void probeWizardChannel(wizardAccountId);
          });
          accField.append(accSel);
          box.append(accField);
        }
      } else {
        const meta = statusMeta(ch || 'unknown', text);
        box.append(
          element('strong', '', `${ch?.displayName || wizardChannelId} · ${meta.label}`),
          element('p', 'subtle', text('wizardLoginPrivacyNote')),
        );
        if (ch?.loginCommandHint) {
          const cmdRow = element('div', 'wizard-cmd-row');
          cmdRow.append(element('code', 'wizard-cmd-box', ch.loginCommandHint));
          const copyBtn = element('button', 'quiet settings-sm-btn', text('agentCopyCmd'));
          copyBtn.type = 'button';
          copyBtn.addEventListener('click', () => {
            void navigator.clipboard?.writeText(ch.loginCommandHint);
            setResult(wizardFeedbackEl, true);
          });
          cmdRow.append(copyBtn);
          box.append(cmdRow);
        }
        const recheckBtn = element('button', 'secondary settings-sm-btn', text('settingsChReprobe'));
        recheckBtn.type = 'button';
        recheckBtn.addEventListener('click', () => void probeWizardChannel());
        box.append(recheckBtn);
      }
      wizardBody.append(box);
    } else if (wizardStep === 4) {
      // Step 4: Pick default model or add manual model ID
      const box = element('div', 'wizard-info-box');
      const models = (ch?.models ?? []).filter((m) => m && m.lastVerifiedOk !== false);
      box.append(
        element('strong', '', text('wizardVerifyTitle')),
        element('p', 'subtle', models.length > 0
          ? text('wizardVerifyModelsFound').replace('{count}', String(models.length))
          : text('wizardNeedModel')),
      );
      if (models.length > 0) {
        const modField = element('label', 'field');
        modField.append(element('span', '', text('settingsChDefaultModel')));
        const modSel = document.createElement('select');
        for (const m of models) {
          const opt = new Option(m.displayName || m.modelId, m.modelId);
          if (m.modelId === wizardDefaultModel) opt.selected = true;
          modSel.append(opt);
        }
        modSel.addEventListener('change', () => { wizardDefaultModel = modSel.value; });
        modField.append(modSel);
        box.append(modField);
      }
      if (wizardChannelId === 't3-code' || models.length === 0) {
        const manualField = element('label', 'field');
        manualField.append(element('span', '', text('settingsChManualModel')));
        const manualInput = document.createElement('input');
        manualInput.type = 'text';
        manualInput.maxLength = 200;
        manualInput.placeholder = text('settingsChManualModelPlaceholder');
        manualInput.value = wizardManualModel;
        const manualHint = element('span', 'subtle', text('settingsChManualModelHint'));
        manualInput.addEventListener('input', () => {
          wizardManualModel = manualInput.value.trim();
          if (wizardManualModel) wizardDefaultModel = wizardManualModel;
          syncWizardFooter(ch);
        });
        manualField.append(manualInput, manualHint);
        box.append(manualField);
      }
      const defLabel = element('label', 'check-label');
      const defCheck = document.createElement('input');
      defCheck.type = 'checkbox';
      defCheck.checked = wizardSetDefault;
      defCheck.addEventListener('change', () => { wizardSetDefault = defCheck.checked; });
      defLabel.append(defCheck, element('span', '', text('wizardSetDefaultCheck')));
      box.append(defLabel);
      wizardBody.append(box);
    } else if (wizardStep === 5) {
      // Step 5: Complete summary
      const box = element('div', 'wizard-info-box');
      box.append(element('strong', '', text('wizardFinishTitle')));
      const dl = element('dl', 'wizard-summary-list');
      const rows = [
        [text('channel'), ch?.displayName || wizardChannelId],
        [text('settingsChVersionCol'), ch?.componentVersion || '—'],
        ...(wizardAccountId ? [[text('settingsChAccount'), wizardAccountId]] : []),
        [text('settingsChDefaultModel'), wizardManualModel || wizardDefaultModel || text('paramDefault')],
        [text('settingsChDefaultBadge'), wizardSetDefault ? text('paramOn') : text('paramOff')],
      ];
      for (const [k, v] of rows) {
        dl.append(element('dt', '', k), element('dd', 'mf-mono', v));
      }
      box.append(dl);
      box.append(element('p', 'subtle', text('wizardFinishChoiceHint')));
      wizardBody.append(box);
    }

    syncWizardFooter(ch);
  }

  async function advanceWizard(enable = true) {
    if (wizardBusy) return;
    setWizardError('');
    if (wizardStep < WIZARD_TOTAL_STEPS) {
      const current = wizardProbe?.channel ?? channels.find((c) => c.id === wizardChannelId) ?? null;
      const reason = wizardStepBlockReason(current);
      if (reason) {
        if (wizardHintEl) { wizardHintEl.hidden = false; wizardHintEl.textContent = reason; }
        return;
      }
      wizardStep += 1;
      if (wizardStep === 4) {
        await probeWizardChannel();
      } else {
        renderWizard();
      }
      return;
    }

    // Step 5: Persist into SQLite channel registry
    wizardBusy = true;
    renderWizard();
    try {
      const ch = wizardProbe?.channel ?? channels.find((c) => c.id === wizardChannelId);
      const manual = wizardManualModel.trim();
      const payload = {
        id: wizardChannelId,
        displayName: ch?.displayName || null,
        added: true,
        enabled: enable,
        setAsDefault: enable && wizardSetDefault,
        accountId: wizardAccountId || null,
        defaultModelId: manual || wizardDefaultModel || null,
      };
      if (manual) payload.manualModelId = manual;
      const addedChannelId = wizardChannelId;
      const addedName = ch?.displayName || wizardChannelId;
      await call('agents.channels.save', payload);
      closeWizard();
      expandedChannelIds.add(addedChannelId);
      await refreshChannels();
      setCardFeedback(addedChannelId, addedName, true, text('settingsChAddedNotice').replace('{name}', addedName));
    } catch (err) {
      setWizardError(redactText(err?.message || text('genericError')));
    } finally {
      wizardBusy = false;
      if (wizardOpen) renderWizard();
    }
  }

  // ---- Component Version & Official Install / Update Confirmation Modal ----

  function renderComponentsList() {
    if (!componentTableEl) return;
    componentTableEl.replaceChildren();
    for (const ch of channels) {
      const row = element('div', 'settings-comp-row');
      const left = element('div', 'settings-comp-info');
      left.append(
        element('strong', '', ch.displayName),
        element('span', 'mf-mono subtle', ch.componentVersion || text('settingsCompNotDetected')),
      );
      if (ch.executablePath) {
        left.append(element('span', 'mf-mono subtle settings-comp-path', ch.executablePath));
      }
      const actions = element('div', 'settings-comp-actions');
      const statusPill = element('span', 'agent-status-pill', ch.installed ? text('settingsCompInstalled') : text('settingsCompMissing'));
      statusPill.dataset.status = ch.installed ? 'ready' : 'error';
      const btn = element('button', 'secondary settings-sm-btn', ch.installed ? text('settingsCompCheckUpdate') : text('settingsCompInstall'));
      btn.type = 'button';
      btn.addEventListener('click', () => void runComponentAction(ch.id, ch.installed ? 'update' : 'install', btn));
      actions.append(statusPill, btn);
      row.append(left, actions);
      componentTableEl.append(row);
    }
    if (blenderStatus) {
      const row = element('div', 'settings-comp-row');
      const left = element('div', 'settings-comp-info');
      left.append(
        element('strong', '', 'Blender Lab 官方 MCP (blender-mcp)'),
        element('span', 'mf-mono subtle', blenderStatus.mcpServerVersion || text('settingsCompNotDetected')),
      );
      if (blenderStatus.mcpServerPath) {
        left.append(element('span', 'mf-mono subtle settings-comp-path', blenderStatus.mcpServerPath));
      }
      const actions = element('div', 'settings-comp-actions');
      const statusPill = element('span', 'agent-status-pill', blenderStatus.mcpServerInstalled ? text('settingsCompInstalled') : text('settingsCompMissing'));
      statusPill.dataset.status = blenderStatus.mcpServerInstalled ? 'ready' : 'muted';
      const btn = element('button', 'secondary settings-sm-btn', blenderStatus.mcpServerInstalled ? text('settingsCompCheckUpdate') : text('settingsCompInstall'));
      btn.type = 'button';
      btn.addEventListener('click', () => void runComponentAction('blender-mcp', blenderStatus.mcpServerInstalled ? 'update' : 'install', btn));
      actions.append(statusPill, btn);
      row.append(left, actions);
      componentTableEl.append(row);
    }
  }

  async function runComponentAction(channelId, action, trigger = null) {
    const inWizard = wizardOpen && trigger instanceof Element && !!trigger.closest('#settings-agent-wizard');
    if (trigger instanceof HTMLButtonElement) trigger.disabled = true;
    try {
      const res = await call('agents.components.execute', {
        channelId,
        action,
        dryRun: false,
      });
      if (res?.succeeded) {
        await refreshChannels();
        await refreshBlenderStatus();
        if (wizardOpen) await probeWizardChannel();
        if (inWizard) setResult(wizardFeedbackEl, true, '', res.log || '');
        else if (channelId === 'blender-mcp' && activeTab === 'mcp') showBlenderReadiness();
        else {
          const host = activeTab !== 'agents' || channelId === 'blender-mcp'
            ? null
            : [...document.querySelectorAll('.settings-channel-card')].find((card) => card.dataset.channelId === channelId) ?? null;
          if (host) showInlineResult(host, true, '', res.log || '');
          else showInlineResult(trigger, true, '', res.log || '');
        }
      } else {
        const detail = redactText(res?.errorMessage || text('settingsCompExecFailed'));
        if (inWizard) setResult(wizardFeedbackEl, false, detail, res?.log || '');
        else showInlineResult(trigger, false, detail, res?.log || '');
      }
    } catch (err) {
      const detail = redactText(err?.message || text('genericError'));
      if (inWizard) setResult(wizardFeedbackEl, false, detail);
      else showInlineResult(trigger, false, detail);
    } finally {
      if (trigger instanceof HTMLButtonElement) trigger.disabled = false;
    }
  }

  async function copyPath(value) {
    if (!value) {
      setResult(storageFeedbackEl, false, text('noProject'));
      return;
    }
    try {
      await navigator.clipboard.writeText(value);
      setResult(storageFeedbackEl, true);
    } catch (err) {
      setResult(storageFeedbackEl, false, redactText(err?.message || text('genericError')));
    }
  }

  async function openFolder(method) {
    try {
      await call(method);
      setResult(storageFeedbackEl, true);
    } catch (err) {
      setResult(storageFeedbackEl, false, redactText(err?.message || text('genericError')));
    }
  }

  // ---- Wire DOM Events ----

  for (const btn of navButtons) {
    btn.addEventListener('click', () => setTab(btn.dataset.settingsTab));
  }
  generalForm.addEventListener('submit', (event) => {
    event.preventDefault();
    void saveSettings({
      language: byId('setting-language').value,
      theme: 'dark',
      autoSaveSeconds: Number(byId('setting-auto-save').value),
      createEditAuxNodes: byId('setting-edit-aux-nodes').checked,
      modelKeymap: byId('setting-model-keymap').value,
      videoPlayback: byId('setting-video-playback').value,
      ffmpegPath: ffmpegPathInput.value.trim() || null,
    }).then((ok) => {
      setResult(generalFeedbackEl, Boolean(ok), ok ? '' : text('settingsSaveFailed'));
    });
  });

  saveStorageBtn?.addEventListener('click', () => {
    const s = getSettings();
    void saveSettings({
      ...s,
      theme: 'dark',
      ffmpegPath: ffmpegPathInput.value.trim() || null,
    }).then((ok) => {
      if (ok) {
        void refreshFfmpegStatus();
        setResult(storageFeedbackEl, true);
      }
      else setResult(storageFeedbackEl, false, text('settingsSaveFailed'));
    });
  });

  pickFfmpegBtn.addEventListener('click', () => {
    void request('desktop.pickFfmpeg').then((picked) => {
      if (picked) ffmpegPathInput.value = picked;
    }).catch((err) => setResult(storageFeedbackEl, false, redactText(err?.message || text('genericError'))));
  });
  clearFfmpegBtn.addEventListener('click', () => { ffmpegPathInput.value = ''; });
  dataCopyBtn?.addEventListener('click', () => void copyPath(getAppInfo?.().dataDirectory || ''));
  dataOpenBtn?.addEventListener('click', () => void openFolder('desktop.openDataFolder'));
  projectCopyBtn?.addEventListener('click', () => void copyPath(getProject?.()?.manifestPath || ''));
  projectOpenBtn?.addEventListener('click', () => void openFolder('desktop.openProjectFolder'));
  channelRefreshBtn.addEventListener('click', () => {
    void refreshChannels();
  });
  blenderRefreshBtn?.addEventListener('click', () => {
    void refreshBlenderStatus(true);
  });
  blenderPickBtn?.addEventListener('click', () => {
    void request('desktop.pickBlender').then((picked) => {
      if (picked && blenderPathInput) blenderPathInput.value = picked;
    }).catch((err) => showBlenderResult(false, redactText(err?.message || text('genericError'))));
  });
  blenderClearBtn?.addEventListener('click', () => {
    if (blenderPathInput) blenderPathInput.value = '';
    void saveBlenderConfig();
  });
  blenderSaveBtn?.addEventListener('click', () => void saveBlenderConfig(blenderSaveBtn));
  blenderInstallMcpBtn?.addEventListener('click', () => {
    const action = blenderStatus?.mcpServerInstalled ? 'update' : 'install';
    void runComponentAction('blender-mcp', action, blenderInstallMcpBtn);
  });
  mcpEnabledInput?.addEventListener('change', () => void handleToggleMcpEnabled(mcpEnabledInput.checked));
  mcpRevokeAllBtn?.addEventListener('click', () => void handleRevokeAllMcpGrants());
  channelAddOpenBtn.addEventListener('click', () => openWizard());
  wizardBackBtn.addEventListener('click', () => {
    if (wizardStep > 1 && !wizardBusy) {
      wizardStep -= 1;
      renderWizard();
    }
  });
  wizardCancelBtn.addEventListener('click', closeWizard);
  wizardNextBtn.addEventListener('click', () => void advanceWizard(true));
  wizardSaveOnlyBtn?.addEventListener('click', () => void advanceWizard(false));

  componentRefreshBtn.addEventListener('click', () => {
    void refreshChannels();
    void refreshBlenderStatus();
  });

  return {
    open(tabId = 'general') {
      populateGeneralForm();
      closeWizard();
      clearResult(mcpFeedbackEl);
      clearResult(blenderFeedbackEl);
      clearResult(generalFeedbackEl);
      clearResult(aboutFeedbackEl);
      clearResult(wizardFeedbackEl);
      clearResult(storageFeedbackEl);
      setTab(tabId);
      openDialog('settings-dialog');
    },
    refreshChannels,
    refreshProviderSummary: renderProviderSummary,
    getChannels: () => channels,
    onLanguageChanged() {
      if (dialog.open) {
        renderChannelsList();
        renderComponentsList();
        renderProviderSummary();
        renderPaths();
        renderAbout();
        renderMcpSection();
        renderBlenderSection();
        if (wizardOpen) renderWizard();
      }
    },
  };
}
