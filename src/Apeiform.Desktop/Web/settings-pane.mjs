const WIZARD_CHANNEL_ORDER = ['t3-code', 'antigravity', 'dsh', 'codex', 'opencode', 'claude'];
const WIZARD_TOTAL_STEPS = 5;

function redactText(value) {
  return String(value ?? '')
    .replace(/Bearer\s+[A-Za-z0-9._\-~+/=]+/gi, 'Bearer [redacted]')
    .replace(/\b(?:sk-[A-Za-z0-9_\-]{12,}|AIza[0-9A-Za-z_\-]{20,})\b/g, '[redacted]')
    .replace(/(api[_-]?key|token|secret|authorization)\s*[:=]\s*[^\s,;"']+/gi, '$1=[redacted]');
}

function statusMeta(status, text) {
  switch (status) {
    case 'ready': return { tone: 'ready', label: text('agentStatusReady') };
    case 'catalog_confirmed': return { tone: 'warning', label: text('settingsChStatusCatalogConfirmed') };
    case 'not_running': return { tone: 'warning', label: text('settingsChStatusNotRunning') };
    case 'dependency_missing': return { tone: 'warning', label: text('settingsChStatusDepMissing') };
    case 'logged_out': return { tone: 'warning', label: text('agentStatusLoggedOut') };
    case 'auth_unknown': return { tone: 'warning', label: text('agentStatusAuthUnknown') };
    case 'not_implemented': return { tone: 'muted', label: text('agentStatusNotImplemented') };
    case 'not_installed': return { tone: 'error', label: text('agentStatusNotInstalled') };
    default: return { tone: 'muted', label: text('agentStatusUnknown') };
  }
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
    default: return source || '';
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
  showNotice,
  onChannelsChanged,
}) {
  const dialog = byId('settings-dialog');
  const navButtons = [...dialog.querySelectorAll('[data-settings-tab]')];
  const panes = [...dialog.querySelectorAll('[data-settings-pane]')];
  const generalForm = byId('settings-form');
  const generalFeedbackEl = byId('settings-general-feedback');
  const aboutFeedbackEl = byId('settings-about-feedback');

  // Agent channels pane elements
  const channelListEl = byId('settings-agent-list');
  const channelEmptyEl = byId('settings-agent-empty');
  const channelRefreshBtn = byId('settings-agent-refresh');
  const channelAddOpenBtn = byId('settings-agent-add-btn');
  const channelFeedbackEl = byId('settings-agent-feedback');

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
    aboutVersionEl.textContent = `Apeiform v${info.appVersion || '0.7.3'}`;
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
      b.officialAddonDetectedInUserConfig ? null : text('settingsBlenderConfigureBtn'),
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
    const ok = element('button', 'primary settings-sm-btn', text('continue'));
    ok.type = 'button';
    const cancel = element('button', 'quiet settings-sm-btn', text('cancel'));
    cancel.type = 'button';
    ok.addEventListener('click', async () => {
      box.remove();
      await launchBlender(ok);
    });
    cancel.addEventListener('click', () => box.remove());
    box.append(ok, cancel);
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
    target.hidden = false;
    const tone = typeof ok === 'string' ? ok : (ok ? 'success' : 'error');
    target.dataset.tone = tone;
    target.replaceChildren();
    const message = tone === 'success'
      ? text('settingsActionOk')
      : tone === 'warning'
        ? `${text('settingsNotReady')}${detail ? `：${detail}` : ''}`
        : `${text('settingsActionFailed')}${detail ? `：${detail}` : ''}`;
    target.append(element('span', 'settings-action-result-text', message));
    if (log) {
      const details = element('details', 'settings-action-log');
      details.append(element('summary', '', text('settingsActionDetails')));
      const pre = element('pre', 'settings-action-log-pre', '');
      pre.textContent = log;
      details.append(pre);
      target.append(details);
    }
  }

  function clearResult(target) {
    if (!target) return;
    target.hidden = true;
    target.replaceChildren();
  }

  function showChannelResult(ok, detail = '', log = '') { setResult(channelFeedbackEl, ok, detail, log); }
  function showMcpResult(ok, detail = '', log = '') { setResult(mcpFeedbackEl, ok, detail, log); }
  function showBlenderResult(ok, detail = '', log = '') { setResult(blenderFeedbackEl, ok, detail, log); }

  function showInlineResult(trigger, ok, detail = '', log = '') {
    if (activeTab === 'about') {
      setResult(aboutFeedbackEl, ok, detail, log);
      return;
    }
    const host = trigger instanceof Element && trigger.isConnected
      ? trigger.closest('.settings-channel-card, .settings-comp-row, .blender-status-row')
      : null;
    if (!host) {
      if (activeTab === 'mcp') showBlenderResult(ok, detail, log);
      else if (activeTab === 'about') setResult(aboutFeedbackEl, ok, detail, log);
      else showChannelResult(ok, detail, log);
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
      if (notify) onChannelsChanged?.(channels);
      return channels;
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('agentProbeFailed')));
      return channels;
    } finally {
      loadingChannels = false;
      channelRefreshBtn.disabled = false;
      componentRefreshBtn.disabled = false;
      renderChannelsList();
      renderComponentsList();
    }
  }

  function renderChannelsList() {
    if (!channelListEl) return;
    channelListEl.replaceChildren();
    const addedChannels = channels.filter((c) => c.added);
    channelEmptyEl.hidden = addedChannels.length > 0;

    for (const ch of addedChannels) {
      const meta = statusMeta(ch.status, text);
      const card = element('article', 'settings-channel-card');
      card.dataset.enabled = String(Boolean(ch.enabled));
      card.dataset.default = String(Boolean(ch.isDefault));
      card.dataset.channelId = ch.id;

      // Top row: Name + status + version + enable toggle
      const head = element('div', 'settings-ch-head');
      const left = element('div', 'settings-ch-title-group');
      const dot = element('span', 'agent-status-dot');
      dot.dataset.status = meta.tone;
      left.append(dot, element('strong', 'settings-ch-name', ch.displayName));
      if (ch.isDefault) {
        left.append(element('span', 'settings-ch-default-pill', text('settingsChDefaultBadge')));
      }
      const statusPill = element('span', 'agent-status-pill', meta.label);
      statusPill.dataset.status = meta.tone;
      left.append(statusPill);
      if (ch.componentVersion) {
        left.append(element('span', 'settings-ch-version mf-mono', ch.componentVersion));
      }

      const right = element('div', 'settings-ch-toggle-wrap');
      const toggleLabel = element('label', 'settings-switch');
      const toggleInput = document.createElement('input');
      toggleInput.type = 'checkbox';
      toggleInput.checked = Boolean(ch.enabled);
      toggleInput.disabled = !ch.implemented;
      toggleInput.setAttribute('aria-label', `${text('settingsChEnableToggle')} ${ch.displayName}`);
      toggleInput.addEventListener('change', () => void handleToggleEnabled(ch, toggleInput.checked));
      toggleLabel.append(toggleInput, element('span', 'settings-switch-slider'));
      right.append(toggleLabel);
      head.append(left, right);
      card.append(head);

      // Meta line: kind, account, model count, default model selector
      const infoRow = element('div', 'settings-ch-meta');
      const infoParts = [];
      if (ch.accountId && ch.accounts?.length) {
        const accObj = ch.accounts.find((a) => a.accountId === ch.accountId);
        infoParts.push(`${text('settingsChAccount')}: ${accObj ? accObj.displayName : ch.accountId}`);
      }
      const usableCount = (ch.models ?? []).filter((m) => m.verified !== false || m.userConfirmed === true).length;
      infoParts.push(`${text('settingsChModelsCount')}: ${usableCount}`);
      if (ch.modelsSource) {
        infoParts.push(`${text('settingsChModelsSource')}: ${modelsSourceLabel(ch.modelsSource, text)}`);
      }
      if (ch.defaultModelId) {
        infoParts.push(`${text('settingsChDefaultModel')}: ${ch.defaultModelId}`);
      }
      infoRow.append(element('span', 'subtle', infoParts.join(' · ')));
      card.append(infoRow);

      // Inline model/account quick selector for implemented & added channels
      if (ch.implemented && (ch.models?.length > 0 || ch.accounts?.length > 0)) {
        const cfgRow = element('div', 'settings-ch-config-row');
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
          cfgRow.append(accWrap);
        }

        if (ch.models?.length > 0) {
          const modWrap = element('label', 'settings-ch-inline-field');
          modWrap.append(element('span', '', text('settingsChDefaultModel')));
          const modSel = document.createElement('select');
          const selectable = (m) => m.verified !== false || m.userConfirmed === true;
          for (const m of ch.models) {
            const opt = new Option(m.displayName || m.modelId, m.modelId);
            if (!selectable(m)) opt.disabled = true;
            if (m.modelId === ch.defaultModelId && selectable(m)) opt.selected = true;
            modSel.append(opt);
          }
          modSel.disabled = !ch.models.some(selectable);
          modSel.addEventListener('change', () => void handleUpdateChannelConfig(ch, { defaultModelId: modSel.value }));
          modWrap.append(modSel);
          cfgRow.append(modWrap);
        }
        if (cfgRow.childElementCount > 0) card.append(cfgRow);
      }

      if (ch.id === 't3-code') {
        const manualWrap = element('div', 'settings-ch-inline-field settings-ch-manual-model');
        manualWrap.append(element('span', '', text('settingsChManualModel')));
        const manualInput = document.createElement('input');
        manualInput.type = 'text';
        manualInput.maxLength = 200;
        manualInput.placeholder = text('settingsChManualModelPlaceholder');
        manualInput.value = ch.manualModelId || '';
        const manualSave = element('button', 'secondary settings-sm-btn', text('save'));
        manualSave.type = 'button';
        manualSave.addEventListener('click', () => void handleUpdateChannelConfig(ch, {
          manualModelId: manualInput.value.trim(),
          defaultModelId: manualInput.value.trim() || null,
        }));
        manualWrap.append(manualInput, manualSave);
        card.append(manualWrap);
      }

      // Honest warnings
      if (ch.warnings?.length) {
        const warningsWrap = element('div', 'settings-ch-warnings');
        for (const warning of ch.warnings) {
          warningsWrap.append(element('p', 'settings-ch-warning', redactText(warning)));
        }
        card.append(warningsWrap);
      }

      // Action buttons
      const actions = element('div', 'settings-ch-actions');
      if (ch.id === 't3-code' && ch.installed && !ch.hostRunning) {
        const launchBtn = element('button', 'primary settings-sm-btn', text('settingsChLaunchT3'));
        launchBtn.type = 'button';
        launchBtn.addEventListener('click', () => void handleLaunchHost('t3-code', launchBtn));
        actions.append(launchBtn);
      }
      if (ch.id === 'antigravity' && !ch.dependencyReady) {
        const gotoT3Btn = element('button', 'secondary settings-sm-btn', text('settingsChSetupT3First'));
        gotoT3Btn.type = 'button';
        gotoT3Btn.addEventListener('click', () => openWizard('t3-code'));
        actions.append(gotoT3Btn);
      }
      if ((ch.id === 't3-code' || ch.id === 'antigravity') && ch.hostRunning && (ch.models ?? []).some((m) => m.verified === false)) {
        const hasUnconfirmed = (ch.models ?? []).some((m) => m.verified === false && !m.userConfirmed);
        const hasConfirmed = (ch.models ?? []).some((m) => m.userConfirmed === true && m.source !== 'manual-model');
        if (hasUnconfirmed) {
          const confirmBtn = element('button', 'secondary settings-sm-btn', text('settingsChConfirmCatalogBtn'));
          confirmBtn.type = 'button';
          confirmBtn.addEventListener('click', () => void handleConfirmCatalogModels(ch, true));
          actions.append(confirmBtn);
        }
        if (hasConfirmed) {
          const revokeBtn = element('button', 'quiet settings-sm-btn', text('settingsChRevokeCatalogBtn'));
          revokeBtn.type = 'button';
          revokeBtn.addEventListener('click', () => void handleConfirmCatalogModels(ch, false));
          actions.append(revokeBtn);
        }
      }
      if (ch.enabled && ch.implemented && !ch.isDefault) {
        const defBtn = element('button', 'secondary settings-sm-btn', text('settingsChSetDefault'));
        defBtn.type = 'button';
        defBtn.addEventListener('click', () => void handleSetDefault(ch));
        actions.append(defBtn);
      }
      const verifyBtn = element('button', 'quiet settings-sm-btn', text('settingsChVerify'));
      verifyBtn.type = 'button';
      verifyBtn.addEventListener('click', () => void handleVerifyChannel(ch, verifyBtn));
      actions.append(verifyBtn);

      const updateBtn = element('button', 'quiet settings-sm-btn', ch.installed ? text('settingsCompCheckUpdate') : text('settingsCompInstall'));
      updateBtn.type = 'button';
      updateBtn.addEventListener('click', () => void runComponentAction(ch.id, ch.installed ? 'update' : 'install', updateBtn));
      actions.append(updateBtn);

      const removeBtn = element('button', 'quiet settings-sm-btn settings-ch-remove-btn', text('settingsChRemove'));
      removeBtn.type = 'button';
      removeBtn.addEventListener('click', () => void handleRemoveChannel(ch));
      actions.append(removeBtn);

      card.append(actions);
      channelListEl.append(card);
    }
  }

  async function handleToggleEnabled(ch, enabled) {
    try {
      await call('agents.channels.setEnabled', { id: ch.id, enabled });
      await refreshChannels();
      showChannelResult(true);
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
      await refreshChannels({ notify: false });
    }
  }

  async function handleConfirmCatalogModels(ch, confirmAll) {
    try {
      await call('agents.channels.catalog.apply', {
        channelId: ch.id,
        accountId: ch.id === 'antigravity' ? (ch.accountId ?? null) : null,
        revoke: !confirmAll,
      });
      await refreshChannels();
      showChannelResult(true);
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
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
      showChannelResult(true);
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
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
        renderChannelsList();
      } else {
        await refreshChannels();
      }
      showChannelResult(true);
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
    }
  }

  async function handleVerifyChannel(ch, btn = null) {
    if (btn) btn.disabled = true;
    try {
      const res = await call('agents.channels.probe', { channelId: ch.id, accountId: ch.accountId || null });
      await refreshChannels();
      if (res?.reachable) showChannelResult(true);
      else showChannelResult(false, res?.message || text('settingsChVerifyFailed'));
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  async function handleRemoveChannel(ch) {
    try {
      await call('agents.channels.delete', { id: ch.id });
      await refreshChannels();
      showChannelResult(true);
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
    }
  }

  async function handleLaunchHost(channelId, btn = null) {
    if (btn) btn.disabled = true;
    try {
      const res = await call('agents.channels.launchHost', { channelId });
      await refreshChannels();
      if (res?.running) showChannelResult(true);
      else showChannelResult(false, res?.message || text('settingsChLaunchFailed'));
      if (wizardOpen && wizardChannelId === channelId) {
        await probeWizardChannel();
      }
    } catch (err) {
      showChannelResult(false, redactText(err?.message || text('genericError')));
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
      const models = ch.models ?? [];
      const usable = models.some((m) => m.verified !== false || m.userConfirmed === true);
      const manual = wizardChannelId === 't3-code' && wizardManualModel.trim();
      return usable || manual ? '' : text('wizardNeedModel');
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
        const meta = statusMeta(ch.status, text);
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
        const meta = statusMeta(ch?.status || 'unknown', text);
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
      // Step 4: Verify & pick default model
      const box = element('div', 'wizard-info-box');
      const models = ch?.models ?? [];
      const selectable = (m) => m.verified !== false || m.userConfirmed === true;
      const usableModels = models.filter(selectable);
      box.append(
        element('strong', '', text('wizardVerifyTitle')),
        element('p', 'subtle', usableModels.length > 0
          ? text('wizardVerifyModelsFound').replace('{count}', String(usableModels.length))
          : text('wizardNeedModel')),
      );
      if (models.length > 0) {
        const modField = element('label', 'field');
        modField.append(element('span', '', text('settingsChDefaultModel')));
        const modSel = document.createElement('select');
        for (const m of models) {
          const opt = new Option(m.displayName || m.modelId, m.modelId);
          if (!selectable(m)) opt.disabled = true;
          if (m.modelId === wizardDefaultModel && selectable(m)) opt.selected = true;
          modSel.append(opt);
        }
        modSel.disabled = usableModels.length === 0;
        modSel.addEventListener('change', () => { wizardDefaultModel = modSel.value; });
        modField.append(modSel);
        box.append(modField);
      }
      if (wizardChannelId === 't3-code') {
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
      if ((wizardChannelId === 't3-code' || wizardChannelId === 'antigravity') && ch?.hostRunning && models.some((m) => !selectable(m))) {
        const confirmBtn = element('button', 'secondary settings-sm-btn', text('settingsChConfirmCatalogBtn'));
        confirmBtn.type = 'button';
        confirmBtn.addEventListener('click', async () => {
          try {
            await call('agents.channels.catalog.apply', {
              channelId: wizardChannelId,
              accountId: wizardChannelId === 'antigravity' ? (wizardAccountId || ch?.accountId || null) : null,
              revoke: false,
            });
            await probeWizardChannel(wizardAccountId || null);
            showChannelResult(true);
          } catch (err) {
            const reason = redactText(err?.message || text('genericError'));
            setWizardError(reason);
            showChannelResult(false, reason);
          }
        });
        box.append(confirmBtn);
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
        [text('settingsChDefaultModel'), (wizardChannelId === 't3-code' && wizardManualModel) || wizardDefaultModel || text('paramDefault')],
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
      const manual = wizardChannelId === 't3-code' ? wizardManualModel.trim() : '';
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
      await call('agents.channels.save', payload);
      closeWizard();
      await refreshChannels();
      showChannelResult(true);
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
      clearResult(channelFeedbackEl);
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
