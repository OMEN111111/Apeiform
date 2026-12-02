import { desktopEvents, request } from './bridge.mjs';
import { applyLanguage, translate } from './locale.mjs';

const byId = (id) => document.getElementById(id);
const state = {
  settings: { language: 'zh-CN', theme: 'dark', autoSaveSeconds: 30 },
  project: null, selectedCanvas: null, draft: null, recents: [],
  connected: null, working: false, conflict: false, timer: null,
};
const t = (key) => translate(state.settings.language, key);
const current = () => state.project?.canvases.find(({ canvasId }) => canvasId === state.selectedCanvas);
const panel = byId('asset-panel');

function isDirty() {
  const canvas = current();
  if (!canvas || !state.draft) return false;
  const { name, assetIds } = state.draft;
  return name.trim() !== canvas.name || assetIds.size !== canvas.assetIds.length || canvas.assetIds.some((id) => !assetIds.has(id));
}

function updateStatus() {
  byId('connection-status').textContent = t(state.connected === null ? 'starting' : state.connected ? 'connected' : 'disconnected');
  document.querySelector('.status-dot').dataset.offline = state.connected === false;
  byId('save-status').textContent = t(state.working ? 'saving' : !state.project ? 'noProject' : isDirty() ? 'unsaved' : 'saved');
  byId('save-button').disabled = state.working || !isDirty() || state.conflict;
  byId('save-button').dataset.dirty = isDirty();
  byId('canvas-name').readOnly = state.working;
  byId('asset-import').disabled = state.working;
  for (const input of byId('asset-list').querySelectorAll('input[type=checkbox]')) input.disabled = state.working;
}

function showError(error) {
  const conflictCodes = ['revision_conflict', 'project_conflict', 'outcome-unknown'];
  if (conflictCodes.includes(error.code)) state.conflict = true;
  const errors = {
    revision_conflict: 'conflict', project_conflict: 'conflict', 'outcome-unknown': 'conflict',
    local_io: 'localError', pending_jobs: 'closePending',
  };
  const message = errors[error.code] ? t(errors[error.code]) : error.message || t('genericError');
  byId('notice-message').textContent = message;
  byId('notice').hidden = false;
  const dialog = document.querySelector('dialog[open]');
  if (dialog) {
    let line = dialog.querySelector('.dialog-error');
    if (!line) {
      line = element('p', 'issue dialog-error');
      line.setAttribute('role', 'alert');
      dialog.append(line);
    }
    line.textContent = message;
  }
  updateStatus();
}

function clearError() {
  byId('notice').hidden = true;
  for (const line of document.querySelectorAll('.dialog-error')) line.remove();
}

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

async function call(method, payload) {
  try {
    const result = await request(method, payload);
    if (!method.startsWith('desktop.')) state.connected = true;
    return result;
  } catch (error) {
    if (!method.startsWith('desktop.') && ['service-start-failed', 'service-unavailable', 'service-disconnected', 'local_io', 'outcome-unknown'].includes(error.code)) state.connected = false;
    throw error;
  }
}

async function run(action) {
  if (state.working) return false;
  clearError();
  state.working = true;
  updateStatus();
  try {
    await action();
    return true;
  } catch (error) {
    showError(error);
    return false;
  } finally {
    state.working = false;
    updateStatus();
  }
}

function selectCanvas(id) {
  state.selectedCanvas = id;
  const canvas = current();
  state.draft = canvas ? { name: canvas.name, assetIds: new Set(canvas.assetIds) } : null;
  byId('canvas-name').value = state.draft?.name ?? '';
  renderProject();
}

function loadProject(project, preferredCanvas) {
  state.project = project;
  state.conflict = false;
  const exists = project?.canvases.some(({ canvasId }) => canvasId === preferredCanvas);
  selectCanvas(exists ? preferredCanvas : project?.canvases[0]?.canvasId ?? null);
}

function renderProject() {
  const { project, selectedCanvas } = state;
  byId('welcome').hidden = !!project;
  byId('canvas-view').hidden = !project;
  byId('tabs').hidden = !project;
  byId('assets-button').disabled = !project;
  const projectPath = byId('project-path');
  projectPath.textContent = project ? `${project.name} · ${project.manifestPath}` : '';
  projectPath.title = project?.manifestPath ?? '';
  if (!project) panel.hidden = true;
  const tabs = [];
  if (project) {
    for (const canvas of project.canvases) {
      const tab = element('button', 'tab', canvas.name);
      tab.type = 'button';
      tab.title = canvas.name;
      if (canvas.canvasId === selectedCanvas) tab.setAttribute('aria-current', 'page');
      tab.addEventListener('click', () => run(async () => {
        if (canvas.canvasId === state.selectedCanvas) return;
        await save();
        selectCanvas(canvas.canvasId);
      }));
      tabs.push(tab);
    }
    const add = element('button', 'tab tab-new', '+');
    add.type = 'button';
    add.title = t('newCanvas');
    add.setAttribute('aria-label', t('newCanvas'));
    add.addEventListener('click', () => {
      byId('new-canvas-name').value = '';
      openDialog('canvas-dialog');
    });
    tabs.push(add);
  }
  byId('tabs').replaceChildren(...tabs);
  renderCanvasAssets();
  renderLibrary();
  updateStatus();
}

const kindKey = { image: 'kindImage', model: 'kindModel', video: 'kindVideo', audio: 'kindAudio', mask: 'kindMask' };

function addAssetInfo(container, asset) {
  container.append(element('span', 'asset-kind', t(kindKey[asset.kind] ?? asset.kind)));
  container.append(element('strong', '', asset.name));
  if (asset.missing || asset.changedOnDisk) container.append(element('span', 'issue', t(asset.missing ? 'missing' : 'changed')));
  container.title = asset.relativePath;
}

function renderCanvasAssets() {
  const refs = state.project?.assets.filter(({ assetId }) => state.draft?.assetIds.has(assetId)) ?? [];
  const cards = refs.map((asset) => {
    const card = element('li', 'canvas-asset');
    addAssetInfo(card, asset);
    return card;
  });
  byId('canvas-assets-grid').replaceChildren(...cards);
  byId('canvas-assets-grid').hidden = !cards.length;
  byId('canvas-empty').hidden = !!cards.length;
}

function renderLibrary() {
  const search = byId('asset-search').value.trim().toLocaleLowerCase(state.settings.language);
  const assets = (state.project?.assets ?? []).filter(({ name, relativePath }) =>
    `${name} ${relativePath}`.toLocaleLowerCase(state.settings.language).includes(search));
  const entries = assets.map((asset) => {
    const entry = element('li', 'asset-entry');
    const checkbox = element('input');
    checkbox.type = 'checkbox';
    checkbox.id = `asset-${asset.assetId}`;
    checkbox.checked = state.draft?.assetIds.has(asset.assetId) ?? false;
    checkbox.disabled = state.working || !state.draft;
    checkbox.addEventListener('change', () => {
      if (!state.draft || state.working) return;
      if (checkbox.checked) state.draft.assetIds.add(asset.assetId);
      else state.draft.assetIds.delete(asset.assetId);
      renderCanvasAssets();
      draftChanged();
    });
    const label = element('label');
    label.htmlFor = checkbox.id;
    addAssetInfo(label, asset);
    entry.append(checkbox, label);
    return entry;
  });
  byId('asset-list').replaceChildren(...entries);
  byId('asset-empty').hidden = !!entries.length;
}

function renderRecents() {
  const rows = state.recents.map((recent) => {
    const button = element('button', 'recent-item');
    button.type = 'button';
    button.title = recent.manifestPath;
    button.append(element('strong', '', recent.name), element('span', 'path', recent.manifestPath));
    button.addEventListener('click', () => run(() => openProject(recent.manifestPath)));
    return button;
  });
  byId('recent-list').replaceChildren(...(rows.length ? rows : [element('p', 'subtle', t('noRecent'))]));
}

function setSettings(settings) {
  state.settings = settings;
  applyLanguage(settings.language);
  document.documentElement.dataset.theme = settings.theme;
  renderProject();
  renderRecents();
  draftChanged();
}

async function save() {
  if (!isDirty()) return;
  if (state.conflict) throw new Error(t('conflict'));
  const canvas = current();
  const name = state.draft.name.trim();
  if (!name) throw new Error(t('unnamed'));
  const project = await call('canvases.save', {
    manifestPath: state.project.manifestPath,
    canvasId: canvas.canvasId,
    expectedRevision: canvas.revision,
    name,
    assetIds: [...state.draft.assetIds],
  });
  loadProject(project, canvas.canvasId);
}

function draftChanged() {
  clearTimeout(state.timer);
  updateStatus();
  if (state.settings.autoSaveSeconds && isDirty() && !state.conflict) {
    state.timer = setTimeout(function autoSave() {
      if (state.working) state.timer = setTimeout(autoSave, 500);
      else run(save);
    }, state.settings.autoSaveSeconds * 1000);
  }
}

function openDialog(id) {
  clearError();
  const dialog = byId(id);
  if (!dialog.open) dialog.showModal();
}

async function openProject(path) {
  await save();
  const project = await call('projects.open', { manifestPath: path });
  loadProject(project);
}

async function chooseProject() {
  const selected = await request('desktop.pickProject');
  if (selected) await openProject(selected);
}

function createProjectDialog() {
  byId('project-name').value = '';
  byId('project-folder').value = '';
  openDialog('create-dialog');
}

async function home() {
  await save();
  const recents = await call('projects.recent');
  loadProject(null);
  state.recents = recents;
  renderRecents();
}

function toggleAssets(show = panel.hidden) {
  panel.hidden = !show;
  if (show) byId('asset-search').focus();
  else byId('assets-button').focus();
}

async function reload() {
  const project = await call('projects.open', { manifestPath: state.project.manifestPath });
  loadProject(project, state.selectedCanvas);
}

byId('project-button').addEventListener('click', () => openDialog('project-menu'));
byId('home-button').addEventListener('click', () => run(home));
byId('welcome-new').addEventListener('click', createProjectDialog);
byId('welcome-open').addEventListener('click', () => run(chooseProject));
byId('menu-new').addEventListener('click', () => { byId('project-menu').close(); createProjectDialog(); });
byId('menu-open').addEventListener('click', () => { byId('project-menu').close(); run(chooseProject); });
byId('menu-home').addEventListener('click', () => { byId('project-menu').close(); run(home); });
byId('menu-exit').addEventListener('click', () => {
  byId('project-menu').close();
  request('desktop.requestClose', { exit: true }).catch(showError);
});
byId('save-button').addEventListener('click', () => run(save));
byId('assets-button').addEventListener('click', () => toggleAssets());
byId('canvas-assets').addEventListener('click', () => toggleAssets(true));
byId('asset-panel-close').addEventListener('click', () => toggleAssets(false));
byId('notice-close').addEventListener('click', clearError);
byId('asset-search').addEventListener('input', renderLibrary);
byId('refresh-button').addEventListener('click', () => isDirty() ? openDialog('reload-dialog') : run(reload));
byId('reload-dialog').addEventListener('close', (event) => {
  if (event.currentTarget.returnValue === 'reload') run(reload);
  event.currentTarget.returnValue = '';
});
byId('canvas-name').addEventListener('input', (event) => {
  if (!state.draft) return;
  state.draft.name = event.target.value;
  draftChanged();
});
byId('pick-folder').addEventListener('click', () => run(async () => {
  byId('project-folder').value = await request('desktop.pickFolder') ?? '';
}));
byId('project-create-form').addEventListener('submit', (event) => {
  event.preventDefault();
  run(async () => {
    const directory = byId('project-folder').value;
    const name = byId('project-name').value.trim();
    if (!directory) throw new Error(t('pickEmptyFolder'));
    if (!name) throw new Error(t('unnamed'));
    await save();
    const project = await call('projects.create', { directory, name });
    loadProject(project);
    byId('create-dialog').close();
  });
});
byId('canvas-create-form').addEventListener('submit', (event) => {
  event.preventDefault();
  run(async () => {
    const name = byId('new-canvas-name').value.trim();
    if (!name) throw new Error(t('unnamed'));
    await save();
    const old = new Set(state.project.canvases.map(({ canvasId }) => canvasId));
    const project = await call('canvases.create', { manifestPath: state.project.manifestPath, name });
    loadProject(project, project.canvases.find(({ canvasId }) => !old.has(canvasId))?.canvasId);
    byId('canvas-dialog').close();
  });
});
byId('asset-import').addEventListener('click', () => run(async () => {
  const kind = byId('asset-kind').value;
  const sourcePath = await request('desktop.pickAsset', { kind });
  if (!sourcePath) return;
  await save();
  const project = await call('assets.import', { manifestPath: state.project.manifestPath, sourcePath, kind });
  loadProject(project, state.selectedCanvas);
}));
byId('preferences-button').addEventListener('click', () => {
  byId('setting-language').value = state.settings.language;
  byId('setting-theme').value = state.settings.theme;
  byId('setting-auto-save').value = state.settings.autoSaveSeconds;
  openDialog('settings-dialog');
});
byId('settings-form').addEventListener('submit', (event) => {
  event.preventDefault();
  run(async () => {
    const autoSaveSeconds = Number(byId('setting-auto-save').value);
    if (autoSaveSeconds > 0 && autoSaveSeconds < 5) throw new Error(t('autoSaveHint'));
    setSettings(await request('desktop.savePreferences', {
      language: byId('setting-language').value,
      theme: byId('setting-theme').value,
      autoSaveSeconds,
    }));
    byId('settings-dialog').close();
  });
});
for (const dismiss of document.querySelectorAll('[data-dismiss]')) {
  dismiss.addEventListener('click', () => byId(dismiss.dataset.dismiss).close());
}

document.addEventListener('keydown', (event) => {
  if (!event.ctrlKey || event.altKey || event.metaKey || document.querySelector('dialog[open]')) return;
  const key = event.key.toLowerCase();
  if (!['s', 'n', 'o'].includes(key)) return;
  event.preventDefault();
  if (key === 's') run(save);
  if (key === 'n') createProjectDialog();
  if (key === 'o') run(chooseProject);
});

desktopEvents.addEventListener('prepareClose', async ({ detail }) => {
  const approved = await run(save);
  try {
    await request('desktop.finishClose', { exit: detail.exit, approved });
  } catch (error) {
    showError(error);
  }
});

setSettings(state.settings);
run(async () => {
  const { initialProject, settings } = await request('desktop.ready');
  setSettings(settings);
  state.recents = await call('projects.recent');
  renderRecents();
  if (initialProject) await openProject(initialProject);
}).then((ok) => {
  if (!ok && state.connected === null) {
    state.connected = false;
    updateStatus();
  }
});
