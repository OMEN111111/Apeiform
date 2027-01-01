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
  const compTemplate = byId('component-inline-template');
  const compHost = byId('settings-component-confirm-host');
  if (compTemplate?.content && compHost) {
    compHost.replaceChildren(...[...compTemplate.content.children].map((node) => node.cloneNode(true)));
    compTemplate.remove();
  }
  const dialog = byId('settings-dialog');
  const navButtons = [...dialog.querySelectorAll('[data-settings-tab]')];
  const panes = [...dialog.querySelectorAll('[data-settings-pane]')];
  const generalForm = byId('settings-form');

  // Agent channels pane elements
  const channelListEl = byId('settings-agent-list');
  const channelEmptyEl = byId('settings-agent-empty');
  const channelRefreshBtn = byId('settings-agent-refresh');
  const channelAddOpenBtn = byId('settings-agent-add-btn');
  const channelFeedbackEl = byId('settings-agent-feedback');

  // Apeiform MCP server & grants elements (inside Local Agent Channels tab)
  const mcpEnabledInput = byId('settings-mcp-enabled');
  const mcpMetaEl = byId('settings-mcp-meta');
  const mcpChannelsEl = byId('settings-mcp-channels');
  const mcpGrantsEl = byId('settings-mcp-grants');
  const mcpGrantsEmptyEl = byId('settings-mcp-grants-empty');
  const mcpRevokeAllBtn = byId('settings-mcp-revoke-all');

  // Blender 5.2 & Official MCP elements (inside Local Agent Channels tab)
  const blenderRefreshBtn = byId('settings-blender-refresh');
  const blenderMetaEl = byId('settings-blender-meta');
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
  const wizardError = byId('wizard-error');
  const wizardBackBtn = byId('wizard-back-btn');
  const wizardCancelBtn = byId('wizard-cancel-btn');
  const wizardNextBtn = byId('wizard-next-btn');

  // Providers summary elements
  const providerSummaryEl = byId('settings-providers-summary');

  // Storage & paths elements
  const ffmpegPathInput = byId('setting-ffmpeg-path');
  const pickFfmpegBtn = byId('pick-ffmpeg');
  const clearFfmpegBtn = byId('clear-ffmpeg');
  const saveStorageBtn = byId('settings-storage-save');
  const ffmpegStatusEl = byId('setting-ffmpeg-status');
  const dataDirTextEl = byId('settings-data-dir');
  const projectPathTextEl = byId('settings-project-path');

  // About & component updates elements
  const aboutVersionEl = byId('settings-about-version');
  const componentTableEl = byId('settings-components-list');
  const componentRefreshBtn = byId('settings-components-refresh');

  // Component confirm modal elements
  const compDialog = byId('settings-component-confirm-host');
  const compTitleEl = byId('comp-confirm-title');
  const compSourceEl = byId('comp-confirm-source');
  const compCurrentVerEl = byId('comp-confirm-version');
  const compCmdEl = byId('comp-confirm-command');
  const compNoteEl = byId('comp-confirm-note');
  const compDryRunCheck = byId('comp-confirm-dryrun');
  const compLogEl = byId('comp-confirm-log');
  const compStatusEl = byId('comp-confirm-status');
  const compRunBtn = byId('comp-confirm-run');
  const compRetryBtn = byId('comp-confirm-retry');

  let activeTab = 'general';
  let channels = [];
  let loadingChannels = false;
  let mcpStatus = null;
  let loadingMcp = false;
  let blenderStatus = null;
  let loadingBlender = false;

  // Wizard state
  let wizardOpen = false;
  let wizardStep = 1;
  let wizardChannelId = 't3-code';
  let wizardProbe = null;
  let wizardAccountId = '';
  let wizardDefaultModel = '';
  let wizardSetDefault = false;
  let wizardBusy = false;

  // Component confirm modal state
  let activePlan = null;
  let compRunning = false;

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
    aboutVersionEl.textContent = `Apeiform v${info.appVersion || '0.7.1'}`;
  }

  // ---- Blender 5.2 & Official Blender Lab MCP ----

  async function refreshBlenderStatus() {
    if (loadingBlender || !blenderMetaEl) return;
    loadingBlender = true;
    try {
      blenderStatus = await call('blender.status');
      renderBlenderSection();
      renderComponentsList();
    } catch (err) {
      if (blenderMetaEl) {
        blenderMetaEl.replaceChildren(element('span', 'settings-ch-warning', redactText(err?.message || text('genericError'))));
      }
    } finally {
      loadingBlender = false;
    }
  }

  function renderBlenderSection() {
    if (!blenderMetaEl || !blenderStatus) return;
    const b = blenderStatus;
    blenderMetaEl.replaceChildren();
    const pills = [
      { label: b.installed ? (b.version || text('settingsBlenderReady')) : text('settingsBlenderMissing'), tone: b.installed && b.meetsMinVersion ? 'ready' : (b.installed ? 'warning' : 'error') },
      { label: b.mcpServerInstalled ? text('settingsBlenderMcpInstalled') : text('settingsBlenderMcpMissing'), tone: b.mcpServerInstalled ? 'ready' : 'muted' },
      { label: b.liveBridgeReachable ? `${text('settingsBlenderBridgeOnline')} (${b.bridgeHost}:${b.bridgePort})` : text('settingsBlenderBridgeOffline'), tone: b.liveBridgeReachable ? 'ready' : 'muted' },
      { label: b.officialAddonDetectedInUserConfig ? text('settingsBlenderAddonPresent') : text('settingsBlenderAddonAbsent'), tone: b.officialAddonDetectedInUserConfig ? 'ready' : 'muted' },
    ];
    for (const p of pills) {
      const pill = element('span', 'agent-status-pill', p.label);
      pill.dataset.status = p.tone;
      blenderMetaEl.append(pill);
    }
    if (b.executablePath) {
      blenderMetaEl.append(element('span', 'subtle mf-mono settings-comp-path', b.executablePath));
    }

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

  async function saveBlenderConfig() {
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
      showChannelFeedback(text('settingsBlenderSavedNotice'), 'success');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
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
      if (mcpMetaEl) {
        mcpMetaEl.replaceChildren(element('span', 'settings-ch-warning', redactText(err?.message || text('genericError'))));
      }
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
      showChannelFeedback(enabled ? text('settingsMcpEnabledNotice') : text('settingsMcpDisabledNotice'), enabled ? 'success' : 'info');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
      await refreshMcpStatus();
    }
  }

  async function handleRevokeMcpGrant(tokenId) {
    try {
      mcpStatus = await call('mcp.revokeGrant', { tokenId });
      renderMcpSection();
      showChannelFeedback(text('settingsMcpGrantRevoked'), 'info');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
    }
  }

  async function handleRevokeAllMcpGrants() {
    try {
      mcpStatus = await call('mcp.revokeAllGrants');
      renderMcpSection();
      showChannelFeedback(text('settingsMcpAllRevoked'), 'info');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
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

  function showChannelFeedback(msg, tone = 'info') {
    if (!channelFeedbackEl) return;
    if (!msg) {
      channelFeedbackEl.hidden = true;
      channelFeedbackEl.textContent = '';
      return;
    }
    channelFeedbackEl.hidden = false;
    channelFeedbackEl.dataset.tone = tone;
    channelFeedbackEl.textContent = msg;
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
      showChannelFeedback(redactText(err?.message || text('agentProbeFailed')), 'error');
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
      const verifiedCount = (ch.models ?? []).filter((m) => m.verified !== false).length;
      infoParts.push(`${text('settingsChModelsCount')}: ${verifiedCount}`);
      if (ch.modelsSource) {
        infoParts.push(`${text('settingsChModelsSource')}: ${ch.modelsSource}`);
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

      // Honest warnings
      if (ch.warnings?.length) {
        card.append(element('p', 'settings-ch-warning', ch.warnings[0]));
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
        const hasConfirmed = (ch.models ?? []).some((m) => m.userConfirmed === true);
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
      verifyBtn.addEventListener('click', () => void handleVerifyChannel(ch));
      actions.append(verifyBtn);

      const updateBtn = element('button', 'quiet settings-sm-btn', ch.installed ? text('settingsCompCheckUpdate') : text('settingsCompInstall'));
      updateBtn.type = 'button';
      updateBtn.addEventListener('click', () => void openComponentModal(ch.id, ch.installed ? 'update' : 'install', updateBtn));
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
      showChannelFeedback(
        enabled ? text('settingsChEnabledNotice').replace('{name}', ch.displayName)
          : text('settingsChDisabledNotice').replace('{name}', ch.displayName),
        'info',
      );
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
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
      showChannelFeedback(
        text(confirmAll ? 'settingsChCatalogConfirmedNotice' : 'settingsChCatalogRevokedNotice').replace('{name}', ch.displayName),
        confirmAll ? 'success' : 'info',
      );
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
    }
  }

  async function handleUpdateChannelConfig(ch, patch) {
    try {
      await call('agents.channels.save', {
        id: ch.id,
        displayName: ch.displayName,
        added: true,
        enabled: ch.enabled,
        setAsDefault: ch.isDefault,
        accountId: patch.accountId ?? ch.accountId ?? null,
        defaultModelId: patch.defaultModelId ?? ch.defaultModelId ?? null,
      });
      await refreshChannels();
      showChannelFeedback(text('settingsChSavedNotice').replace('{name}', ch.displayName), 'success');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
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
      showChannelFeedback(text('settingsChDefaultSaved').replace('{name}', ch.displayName), 'success');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
    }
  }

  async function handleVerifyChannel(ch) {
    showChannelFeedback(text('settingsChVerifying').replace('{name}', ch.displayName), 'info');
    try {
      const res = await call('agents.channels.probe', { channelId: ch.id, accountId: ch.accountId || null });
      await refreshChannels();
      showChannelFeedback(res?.message || text('settingsChVerifyDone'), res?.reachable ? 'success' : 'warning');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
    }
  }

  async function handleRemoveChannel(ch) {
    try {
      await call('agents.channels.delete', { id: ch.id });
      await refreshChannels();
      showChannelFeedback(text('settingsChRemovedNotice').replace('{name}', ch.displayName), 'info');
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
    }
  }

  async function handleLaunchHost(channelId, btn = null) {
    if (btn) btn.disabled = true;
    showChannelFeedback(text('settingsChLaunchingT3'), 'info');
    try {
      const res = await call('agents.channels.launchHost', { channelId });
      await refreshChannels();
      showChannelFeedback(res?.message || '', res?.running ? 'success' : 'warning');
      if (wizardOpen && wizardChannelId === channelId) {
        await probeWizardChannel();
      }
    } catch (err) {
      showChannelFeedback(redactText(err?.message || text('genericError')), 'error');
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

  function renderWizard() {
    if (!wizardOpen) return;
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
          probeBox.append(element('p', 'settings-ch-warning', ch.warnings[0]));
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
      compBtn.addEventListener('click', () => void openComponentModal(wizardChannelId, installed ? 'update' : 'install', compBtn));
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
            showNotice?.(text('agentCopied'), 'info');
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
          : (ch?.warnings?.[0] || text('agentModelsUnavailable'))),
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
          } catch (err) {
            setWizardError(redactText(err?.message || text('genericError')));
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
        [text('settingsChDefaultModel'), wizardDefaultModel || text('paramDefault')],
        [text('settingsChDefaultBadge'), wizardSetDefault ? text('paramOn') : text('paramOff')],
      ];
      for (const [k, v] of rows) {
        dl.append(element('dt', '', k), element('dd', 'mf-mono', v));
      }
      box.append(dl);
      wizardBody.append(box);
    }

    wizardBackBtn.disabled = wizardBusy || wizardStep <= 1;
    wizardNextBtn.disabled = wizardBusy;
    wizardNextBtn.textContent = wizardStep >= WIZARD_TOTAL_STEPS ? text('wizardFinishBtn') : text('wizardNextBtn');
  }

  async function advanceWizard() {
    if (wizardBusy) return;
    setWizardError('');
    if (wizardStep < WIZARD_TOTAL_STEPS) {
      if (wizardStep === 3 && wizardChannelId === 'antigravity') {
        const t3Row = channels.find((c) => c.id === 't3-code');
        if (!t3Row?.added) {
          setWizardError(text('wizardAgyNeedT3Desc'));
          return;
        }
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
      await call('agents.channels.save', {
        id: wizardChannelId,
        displayName: ch?.displayName || null,
        added: true,
        enabled: Boolean(ch?.implemented ?? true),
        setAsDefault: wizardSetDefault,
        accountId: wizardAccountId || null,
        defaultModelId: wizardDefaultModel || null,
      });
      closeWizard();
      await refreshChannels();
      showChannelFeedback(text('settingsChAddedNotice').replace('{name}', ch?.displayName || wizardChannelId), 'success');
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
      btn.addEventListener('click', () => void openComponentModal(ch.id, ch.installed ? 'update' : 'install', btn));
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
      btn.addEventListener('click', () => void openComponentModal('blender-mcp', blenderStatus.mcpServerInstalled ? 'update' : 'install', btn));
      actions.append(statusPill, btn);
      row.append(left, actions);
      componentTableEl.append(row);
    }
  }

  async function openComponentModal(channelId, action, trigger = null) {
    activePlan = null;
    compLogEl.hidden = true;
    compLogEl.textContent = '';
    compStatusEl.hidden = true;
    compRetryBtn.hidden = true;
    compRunBtn.disabled = true;
    compDryRunCheck.checked = true; // Safe default: dry-run preview first unless user opts into live run

    try {
      const plan = await call('agents.components.plan', { channelId, action });
      activePlan = plan;
      compTitleEl.textContent = `${plan.componentName} · ${action === 'install' ? text('settingsCompInstall') : text('settingsCompCheckUpdate')}`;
      compSourceEl.textContent = plan.officialSource;
      compCurrentVerEl.textContent = plan.currentVersion || text('settingsCompNotDetected');
      compCmdEl.textContent = plan.commandSummary || '—';
      compNoteEl.textContent = plan.note || '';
      compRunBtn.disabled = !plan.allowed || !plan.canExecuteAutomatically;
      compDryRunCheck.disabled = !plan.allowed || !plan.canExecuteAutomatically;
      const triggerEl = trigger instanceof Element ? trigger : document.activeElement;
      const mount = triggerEl?.closest('.settings-group')
        ?? triggerEl?.closest('.settings-pane')
        ?? dialog.querySelector('.settings-pane:not([hidden])');
      if (compDialog && mount && compDialog.parentElement !== mount) mount.append(compDialog);
      if (compDialog) {
        compDialog.hidden = false;
        compDialog.scrollIntoView({ block: 'nearest' });
      }
    } catch (err) {
      showNotice?.(redactText(err?.message || text('genericError')), 'error');
    }
  }

  async function executeComponentPlan() {
    if (!activePlan || compRunning) return;
    compRunning = true;
    compRunBtn.disabled = true;
    compRetryBtn.hidden = true;
    compStatusEl.hidden = false;
    compStatusEl.dataset.tone = 'info';
    compStatusEl.textContent = compDryRunCheck.checked ? text('settingsCompRunningDryRun') : text('settingsCompRunningLive');

    try {
      // Native desktop confirmation happens in MainWindow.Bridge.cs (no forgeable frontend confirmed boolean).
      const res = await call('agents.components.execute', {
        channelId: activePlan.channelId,
        action: activePlan.action,
        dryRun: compDryRunCheck.checked,
      });
      compLogEl.hidden = false;
      compLogEl.textContent = res.log || '';
      compStatusEl.dataset.tone = res.succeeded ? 'success' : 'error';
      compStatusEl.textContent = res.succeeded
        ? (res.dryRun ? text('settingsCompDryRunOk') : text('settingsCompExecOk'))
        : (res.errorMessage || text('settingsCompExecFailed'));
      compRetryBtn.hidden = res.succeeded;
      if (res.succeeded && !res.dryRun) {
        await refreshChannels();
        if (wizardOpen) await probeWizardChannel();
      }
    } catch (err) {
      compStatusEl.dataset.tone = 'error';
      compStatusEl.textContent = redactText(err?.message || text('settingsCompExecFailed'));
      compRetryBtn.hidden = false;
    } finally {
      compRunning = false;
      compRunBtn.disabled = !activePlan?.canExecuteAutomatically;
    }
  }

  // ---- Wire DOM Events ----

  for (const btn of navButtons) {
    btn.addEventListener('click', () => setTab(btn.dataset.settingsTab));
  }
  for (const btn of compDialog?.querySelectorAll('[data-comp-close]') ?? []) {
    btn.addEventListener('click', () => { compDialog.hidden = true; });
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
      if (ok) showNotice?.(text('settingsSavedNotice'), 'success');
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
        showNotice?.(text('settingsSavedNotice'), 'success');
      }
    });
  });

  pickFfmpegBtn.addEventListener('click', () => {
    void request('desktop.pickFfmpeg').then((picked) => {
      if (picked) ffmpegPathInput.value = picked;
    }).catch((err) => showNotice?.(redactText(err?.message || text('genericError')), 'error'));
  });
  clearFfmpegBtn.addEventListener('click', () => { ffmpegPathInput.value = ''; });
  channelRefreshBtn.addEventListener('click', () => {
    void refreshChannels();
    void refreshMcpStatus();
    void refreshBlenderStatus();
  });
  blenderRefreshBtn?.addEventListener('click', () => void refreshBlenderStatus());
  blenderPickBtn?.addEventListener('click', () => {
    void request('desktop.pickBlender').then((picked) => {
      if (picked && blenderPathInput) blenderPathInput.value = picked;
    }).catch((err) => showNotice?.(redactText(err?.message || text('genericError')), 'error'));
  });
  blenderClearBtn?.addEventListener('click', () => {
    if (blenderPathInput) blenderPathInput.value = '';
    void saveBlenderConfig();
  });
  blenderSaveBtn?.addEventListener('click', () => void saveBlenderConfig());
  blenderInstallMcpBtn?.addEventListener('click', () => {
    const action = blenderStatus?.mcpServerInstalled ? 'update' : 'install';
    void openComponentModal('blender-mcp', action, blenderInstallMcpBtn);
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
  wizardNextBtn.addEventListener('click', () => void advanceWizard());

  componentRefreshBtn.addEventListener('click', () => void refreshChannels());
  compRunBtn.addEventListener('click', () => void executeComponentPlan());
  compRetryBtn.addEventListener('click', () => void executeComponentPlan());

  return {
    open(tabId = 'general') {
      populateGeneralForm();
      closeWizard();
      showChannelFeedback('');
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
