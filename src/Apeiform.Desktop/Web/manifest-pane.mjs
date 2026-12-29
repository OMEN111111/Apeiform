const CATEGORIES = ['A', 'B', 'M'];
const UNITS = ['m', 'cm', 'mm'];
const PIVOT_CONVENTIONS = ['bottom_center', 'bottom_left_back', 'center', 'origin', 'custom'];
const MATERIAL_MODES = ['tileable', 'trim_sheet', 'unique'];
const SOURCE_ROUTES = ['local_library', 'online', 'cc0', 'custom_modeling', 'image_to_3d'];
const ITEM_STATUSES = ['planned', 'concept', 'orthographic', 'generating', 'modeling', 'review', 'approved', 'assembled', 'exported'];

function parseNum(raw, fallback = 0) {
  const s = String(raw ?? '').trim();
  if (!s) return fallback;
  const n = Number(s);
  return Number.isFinite(n) ? n : NaN;
}

function formatNum(v, fallback = 0) {
  return Number.isFinite(v) ? String(v) : String(fallback);
}

function parseList(raw) {
  return String(raw ?? '')
    .split(/[\n,;]+/)
    .map((s) => s.trim())
    .filter(Boolean);
}

export function createManifestPane({
  byId,
  text,
  element,
  call,
  getProject,
  getCanvasId,
  getAssets,
  openDialog,
  showNotice,
  onManifestChanged,
  onAttachItemsToAgent,
}) {
  const dialog = byId('manifest-dialog');
  const titleInput = byId('mf-name-input');
  const gridInput = byId('mf-grid-input');
  const presetSelect = byId('mf-preset-select');
  const saveMetaBtn = byId('mf-save-meta-btn');
  const exportBtn = byId('mf-export-btn');
  const importOpenBtn = byId('mf-import-open-btn');
  const auditToggleBtn = byId('mf-audit-toggle-btn');

  const summaryBar = byId('mf-summary-bar');
  const searchInput = byId('mf-search');
  const filterCatSelect = byId('mf-filter-cat');
  const filterStatusSelect = byId('mf-filter-status');
  const addItemBtn = byId('mf-add-item-btn');
  const attachSelectedBtn = byId('mf-attach-agent-btn');
  const itemListEl = byId('mf-item-list');
  const itemListEmpty = byId('mf-item-list-empty');

  const detailEmpty = byId('mf-detail-empty');
  const detailForm = byId('mf-detail-form');
  const detailHeading = byId('mf-detail-heading');
  const detailPendingBanner = byId('mf-pending-banner');
  const detailPendingText = byId('mf-pending-text');
  const detailApproveBtn = byId('mf-item-approve-btn');
  const detailRejectBtn = byId('mf-item-reject-btn');
  const detailError = byId('mf-detail-error');

  const fCategory = byId('mf-f-category');
  const fCode = byId('mf-f-code');
  const fAutoCodeBtn = byId('mf-f-autocode-btn');
  const fName = byId('mf-f-name');
  const fSubCat = byId('mf-f-subcat');
  const fStatus = byId('mf-f-status');

  const fLen = byId('mf-f-len');
  const fWid = byId('mf-f-wid');
  const fHei = byId('mf-f-hei');
  const fUnit = byId('mf-f-unit');

  const fPivotConv = byId('mf-f-pivot-conv');
  const fPivotX = byId('mf-f-pivot-x');
  const fPivotY = byId('mf-f-pivot-y');
  const fPivotZ = byId('mf-f-pivot-z');

  const fRoute = byId('mf-f-route');
  const fLicenseHint = byId('mf-f-license-hint');
  const fOriginNote = byId('mf-f-origin-note');
  const fLicenseType = byId('mf-f-license-type');
  const fAuthor = byId('mf-f-author');
  const fSourceUrl = byId('mf-f-source-url');
  const fLicenseUrl = byId('mf-f-license-url');

  const fMatSlotsList = byId('mf-mat-slots-list');
  const fMatSlotAddBtn = byId('mf-mat-slot-add');

  const fDepsInput = byId('mf-f-deps');
  const fDepsHelp = byId('mf-f-deps-help');
  const fDependentsNote = byId('mf-f-dependents-note');

  const fPosX = byId('mf-f-pos-x');
  const fPosY = byId('mf-f-pos-y');
  const fPosZ = byId('mf-f-pos-z');
  const fRotX = byId('mf-f-rot-x');
  const fRotY = byId('mf-f-rot-y');
  const fRotZ = byId('mf-f-rot-z');
  const fSclX = byId('mf-f-scl-x');
  const fSclY = byId('mf-f-scl-y');
  const fSclZ = byId('mf-f-scl-z');

  const fAssetSelect = byId('mf-f-asset');
  const fLinkedNodes = byId('mf-f-linked-nodes');
  const fFileRefs = byId('mf-f-file-refs');
  const fNotes = byId('mf-f-notes');

  const detailAttachBtn = byId('mf-detail-attach-btn');
  const detailDeleteBtn = byId('mf-detail-delete-btn');
  const detailSaveBtn = byId('mf-detail-save-btn');

  const auditPanel = byId('mf-audit-panel');
  const auditListEl = byId('mf-audit-list');

  // Delete confirmation dialog
  const delDialog = byId('manifest-delete-dialog');
  const delItemLabel = byId('mfd-item-label');
  const delDepsWarn = byId('mfd-deps-warn');
  const delDepsList = byId('mfd-deps-list');
  const delDetachRow = byId('mfd-detach-row');
  const delDetachCheck = byId('mfd-detach-check');
  const delError = byId('mfd-error');
  const delConfirmBtn = byId('mfd-confirm-btn');

  // Import/Export JSON dialog
  const ioDialog = byId('manifest-import-dialog');
  const ioTitle = byId('mfio-title');
  const ioStrategyWrap = byId('mfio-strategy-wrap');
  const ioStrategy = byId('mfio-strategy');
  const ioFileInput = byId('mfio-file-input');
  const ioFileBtn = byId('mfio-file-btn');
  const ioTextarea = byId('mfio-json');
  const ioError = byId('mfio-error');
  const ioCopyBtn = byId('mfio-copy-btn');
  const ioDownloadBtn = byId('mfio-download-btn');
  const ioRunImportBtn = byId('mfio-run-import-btn');

  // Gate history dialog
  const gateDialog = byId('gate-history-dialog');
  const gateDialogTitle = byId('gh-title');
  const gateDialogMeta = byId('gh-meta');
  const gateDialogList = byId('gh-list');

  // Cached overviews/documents by manifestId for canvas cards and agent context
  const cache = new Map(); // manifestId -> ManifestSummary | ManifestDocument
  let activeDoc = null;
  let selectedItemId = null; // null when creating a new unsaved item, or Guid string
  let creatingNew = false;
  let checkedItemIds = new Set();
  let currentMatSlots = [];
  let pendingDeleteContext = null; // { item, dependents }
  let ioMode = 'import';
  let auditVisible = false;

  function manifestPath() {
    return getProject()?.manifestPath ?? null;
  }

  function computeSummaryFields(doc) {
    if (!doc) return null;
    if (Array.isArray(doc.items)) {
      const categoryCounts = { A: 0, B: 0, M: 0 };
      const statusCounts = {};
      let pendingApprovalCount = 0;
      for (const item of doc.items) {
        categoryCounts[item.category] = (categoryCounts[item.category] ?? 0) + 1;
        statusCounts[item.status] = (statusCounts[item.status] ?? 0) + 1;
        if (item.pendingApproval) pendingApprovalCount++;
      }
      return {
        ...doc,
        totalItems: doc.items.length,
        categoryCounts,
        statusCounts,
        pendingApprovalCount,
      };
    }
    return doc;
  }

  function cacheDoc(doc) {
    if (!doc?.manifestId) return;
    cache.set(doc.manifestId, computeSummaryFields(doc));
  }

  function getOverview(manifestId) {
    return manifestId ? cache.get(manifestId) ?? null : null;
  }

  async function refreshAll() {
    const path = manifestPath();
    cache.clear();
    if (!path) {
      activeDoc = null;
      return;
    }
    try {
      const list = await call('manifest.list', { manifestPath: path });
      for (const summary of list ?? []) {
        cache.set(summary.manifestId, summary);
      }
      // Hydrate full items for manifests so canvas cards can show item preview rows immediately
      for (const summary of (list ?? []).slice(0, 8)) {
        try {
          const full = await call('manifest.get', { manifestPath: path, manifestId: summary.manifestId });
          if (full) cacheDoc(full);
        } catch {
          // Keep summary if individual get fails
        }
      }
      onManifestChanged?.();
    } catch {
      // Non-fatal on project load
    }
  }

  async function createManifest(name, canvasId = getCanvasId()) {
    const path = manifestPath();
    if (!path) throw new Error(text('noProject'));
    const doc = await call('manifest.create', {
      manifestPath: path,
      name,
      canvasId,
      gridUnitMeters: 0.25,
      coordinatePreset: 'blender',
      source: 'ui',
    });
    cacheDoc(doc);
    onManifestChanged?.();
    return doc;
  }

  async function openForManifest(manifestId, focusItemId = null) {
    const path = manifestPath();
    if (!path) return;
    let doc;
    if (manifestId) {
      doc = await call('manifest.get', { manifestPath: path, manifestId });
    } else {
      const existing = [...cache.values()];
      if (existing.length > 0) {
        doc = await call('manifest.get', { manifestPath: path, manifestId: existing[0].manifestId });
      } else {
        doc = await createManifest(text('manifestDefaultName'));
      }
    }
    activeDoc = doc;
    cacheDoc(doc);
    checkedItemIds.clear();
    creatingNew = false;
    auditVisible = false;
    auditPanel.hidden = true;
    auditToggleBtn?.setAttribute('aria-pressed', 'false');
    if (focusItemId && doc.items.some((i) => i.itemId === focusItemId)) {
      selectedItemId = focusItemId;
    } else {
      selectedItemId = doc.items[0]?.itemId ?? null;
    }
    renderAll();
    openDialog(dialog);
  }

  async function reloadActive() {
    const path = manifestPath();
    if (!path || !activeDoc?.manifestId) return;
    const doc = await call('manifest.get', { manifestPath: path, manifestId: activeDoc.manifestId });
    activeDoc = doc;
    cacheDoc(doc);
    if (selectedItemId && !doc.items.some((i) => i.itemId === selectedItemId)) {
      selectedItemId = doc.items[0]?.itemId ?? null;
    }
    renderAll();
    onManifestChanged?.();
  }

  function setDetailError(msg = '') {
    detailError.textContent = msg;
    detailError.hidden = !msg;
  }

  function renderAll() {
    if (!activeDoc) return;
    titleInput.value = activeDoc.name ?? '';
    gridInput.value = formatNum(activeDoc.gridUnitMeters, 0.25);
    presetSelect.value = activeDoc.coordinatePreset || 'blender';
    renderSummaryBar();
    renderItemList();
    renderDetailForm();
    if (auditVisible) renderAuditList();
  }

  function renderSummaryBar() {
    if (!activeDoc) return;
    const items = activeDoc.items ?? [];
    const counts = { A: 0, B: 0, M: 0 };
    const st = { planned: 0, active: 0, review: 0, approved: 0, assembled: 0 };
    let pendingCount = 0;
    for (const item of items) {
      counts[item.category] = (counts[item.category] ?? 0) + 1;
      if (['planned', 'concept', 'orthographic'].includes(item.status)) st.planned++;
      else if (['generating', 'modeling'].includes(item.status)) st.active++;
      else if (item.status === 'review') st.review++;
      else if (item.status === 'approved') st.approved++;
      else if (['assembled', 'exported'].includes(item.status)) st.assembled++;
      if (item.pendingApproval) pendingCount++;
    }

    const pills = [
      element('span', 'mf-metric-pill', `${text('manifestTotalLabel')}: ${items.length}`),
      element('span', 'mf-metric-pill mf-cat-a', `A: ${counts.A}`),
      element('span', 'mf-metric-pill mf-cat-b', `B: ${counts.B}`),
      element('span', 'mf-metric-pill mf-cat-m', `M: ${counts.M}`),
      element('span', 'mf-stat-chip', `${text('manifestSt_planned')} ${st.planned}`),
      element('span', 'mf-stat-chip', `${text('manifestSt_generating')} ${st.active}`),
      element('span', 'mf-stat-chip', `${text('manifestSt_review')} ${st.review}`),
      element('span', 'mf-stat-chip', `${text('manifestSt_approved')} ${st.approved}`),
      element('span', 'mf-stat-chip', `${text('manifestSt_assembled')} ${st.assembled}`),
    ];
    pills[4].dataset.tone = 'planned';
    pills[5].dataset.tone = 'active';
    pills[6].dataset.tone = 'review';
    pills[7].dataset.tone = 'approved';
    pills[8].dataset.tone = 'assembled';
    if (pendingCount > 0) {
      const p = element('span', 'mf-pending-pill', text('manifestPendingBadge').replace('{count}', String(pendingCount)));
      pills.push(p);
    }
    summaryBar.replaceChildren(...pills);
  }

  function renderItemList() {
    if (!activeDoc) return;
    const query = (searchInput.value || '').trim().toLowerCase();
    const cat = filterCatSelect.value || 'all';
    const st = filterStatusSelect.value || 'all';
    const filtered = (activeDoc.items ?? []).filter((item) => {
      if (cat !== 'all' && item.category !== cat) return false;
      if (st !== 'all' && item.status !== st) return false;
      if (query) {
        const hay = `${item.code} ${item.name} ${item.subCategory ?? ''} ${item.source?.route ?? ''} ${item.notes ?? ''}`.toLowerCase();
        if (!hay.includes(query)) return false;
      }
      return true;
    });

    const rows = filtered.map((item) => {
      const row = element('div', 'mf-list-item');
      row.dataset.selected = String(!creatingNew && item.itemId === selectedItemId);
      row.dataset.itemId = item.itemId;

      const check = document.createElement('input');
      check.type = 'checkbox';
      check.className = 'mf-list-check';
      check.checked = checkedItemIds.has(item.itemId);
      check.setAttribute('aria-label', `${text('manifestSelectForAgent')} ${item.code}`);
      check.addEventListener('click', (e) => e.stopPropagation());
      check.addEventListener('change', () => {
        if (check.checked) checkedItemIds.add(item.itemId);
        else checkedItemIds.delete(item.itemId);
        updateAttachSelectedBtn();
      });

      const body = element('div', 'mf-list-body');
      const top = element('div', 'mf-list-top');
      const codePill = element('span', 'mf-code-pill', item.code);
      codePill.dataset.cat = item.category;
      const nameEl = element('strong', 'mf-list-name', item.name);
      const stPill = element('span', 'mf-status-pill', text(`manifestSt_${item.status}`));
      stPill.dataset.status = item.pendingApproval ? 'review' : item.status;
      top.append(codePill, nameEl, stPill);

      const meta = element('div', 'mf-list-meta');
      const dimText = `${item.dimensions.length}×${item.dimensions.width}×${item.dimensions.height}${item.dimensions.unit}`;
      const routeText = text(`manifestRoute_${item.source?.route || 'custom_modeling'}`);
      meta.append(element('span', 'mf-mono', dimText), element('span', '', routeText));
      if (item.dependsOnCodes?.length) {
        meta.append(element('span', 'mf-dep-tag', `← ${item.dependsOnCodes.join(', ')}`));
      }
      if (item.pendingApproval) {
        const badge = element('span', 'mf-pending-mini', text('manifestAgentPendingShort'));
        meta.append(badge);
      }

      body.append(top, meta);
      row.append(check, body);
      row.addEventListener('click', () => {
        creatingNew = false;
        selectedItemId = item.itemId;
        renderItemList();
        renderDetailForm();
      });
      return row;
    });

    itemListEl.replaceChildren(...rows);
    itemListEmpty.hidden = rows.length > 0;
    updateAttachSelectedBtn();
  }

  function updateAttachSelectedBtn() {
    if (!attachSelectedBtn) return;
    const n = checkedItemIds.size;
    attachSelectedBtn.disabled = n === 0;
    attachSelectedBtn.textContent = n > 0
      ? `${text('manifestAttachToAgent')} (${n})`
      : text('manifestAttachToAgent');
  }

  function renderAssetOptions(selectedAssetId) {
    const assetsMap = getAssets?.() ?? new Map();
    const opts = [new Option(text('manifestNoAsset'), '')];
    for (const asset of assetsMap.values()) {
      opts.push(new Option(`[${asset.kind}] ${asset.name}`, asset.assetId));
    }
    fAssetSelect.replaceChildren(...opts);
    fAssetSelect.value = selectedAssetId ?? '';
  }

  function renderMaterialSlotRows() {
    const rows = currentMatSlots.map((slot, index) => {
      const row = element('div', 'mf-slot-row');
      const nameIn = document.createElement('input');
      nameIn.type = 'text';
      nameIn.maxLength = 100;
      nameIn.placeholder = text('manifestMatSlotName');
      nameIn.value = slot.slotName ?? '';
      nameIn.addEventListener('input', () => { currentMatSlots[index].slotName = nameIn.value; });

      const modeSel = document.createElement('select');
      for (const m of MATERIAL_MODES) {
        modeSel.append(new Option(text(`manifestMatMode_${m}`), m));
      }
      modeSel.value = slot.mode || 'tileable';
      modeSel.addEventListener('change', () => { currentMatSlots[index].mode = modeSel.value; });

      const linkIn = document.createElement('input');
      linkIn.type = 'text';
      linkIn.maxLength = 8;
      linkIn.className = 'mf-slot-code-input';
      linkIn.placeholder = 'M01';
      linkIn.value = slot.linkedCode ?? '';
      linkIn.addEventListener('input', () => { currentMatSlots[index].linkedCode = linkIn.value.trim().toUpperCase(); });

      const uvIn = document.createElement('input');
      uvIn.type = 'number';
      uvIn.step = '0.1';
      uvIn.min = '0.01';
      uvIn.className = 'mf-slot-uv-input';
      uvIn.placeholder = 'UV(m)';
      uvIn.value = slot.uvScaleMeters != null ? String(slot.uvScaleMeters) : '';
      uvIn.addEventListener('input', () => {
        const val = uvIn.value.trim();
        currentMatSlots[index].uvScaleMeters = val ? Number(val) : null;
      });

      const delBtn = element('button', 'quiet mf-slot-del', '×');
      delBtn.type = 'button';
      delBtn.setAttribute('aria-label', text('remove'));
      delBtn.addEventListener('click', () => {
        currentMatSlots.splice(index, 1);
        renderMaterialSlotRows();
      });

      row.append(nameIn, modeSel, linkIn, uvIn, delBtn);
      return row;
    });
    fMatSlotsList.replaceChildren(...rows);
  }

  function updateLicenseHint() {
    const route = fRoute.value;
    if (route === 'online') {
      fLicenseHint.textContent = text('manifestLicenseRequiredOnline');
      fLicenseHint.hidden = false;
    } else if (route === 'cc0') {
      fLicenseHint.textContent = text('manifestLicenseRequiredCc0');
      fLicenseHint.hidden = false;
    } else {
      fLicenseHint.hidden = true;
    }
  }

  function renderDetailForm() {
    setDetailError('');
    const item = creatingNew ? null : (activeDoc?.items ?? []).find((i) => i.itemId === selectedItemId) ?? null;
    if (!creatingNew && !item) {
      detailEmpty.hidden = false;
      detailForm.hidden = true;
      return;
    }
    detailEmpty.hidden = true;
    detailForm.hidden = false;

    detailHeading.textContent = creatingNew
      ? text('manifestNewItemTitle')
      : `${item.code} · ${item.name}`;

    const showPending = !creatingNew && (item.pendingApproval || item.status === 'review');
    detailPendingBanner.hidden = !showPending;
    if (showPending) {
      detailPendingText.textContent = item.pendingApproval
        ? (item.pendingApprovalNote || text('manifestPendingDefaultNote'))
        : text('manifestReviewHint');
    }

    fCategory.value = item?.category ?? 'A';
    fCode.value = item?.code ?? '';
    fName.value = item?.name ?? '';
    fSubCat.value = item?.subCategory ?? '';
    fStatus.value = item?.status ?? 'planned';

    const dims = item?.dimensions ?? { length: 2.0, width: 0.4, height: 3.0, unit: 'm' };
    fLen.value = formatNum(dims.length, 2.0);
    fWid.value = formatNum(dims.width, 0.4);
    fHei.value = formatNum(dims.height, 3.0);
    fUnit.value = dims.unit || 'm';

    const piv = item?.pivot ?? { convention: 'bottom_center', offset: [0, 0, 0] };
    fPivotConv.value = piv.convention || 'bottom_center';
    fPivotX.value = formatNum(piv.offset?.[0], 0);
    fPivotY.value = formatNum(piv.offset?.[1], 0);
    fPivotZ.value = formatNum(piv.offset?.[2], 0);

    const src = item?.source ?? { route: 'custom_modeling', originNote: '', licenseType: '', author: '', sourceUrl: '', licenseUrl: '' };
    fRoute.value = src.route || 'custom_modeling';
    fOriginNote.value = src.originNote ?? '';
    fLicenseType.value = src.licenseType ?? '';
    fAuthor.value = src.author ?? '';
    fSourceUrl.value = src.sourceUrl ?? '';
    fLicenseUrl.value = src.licenseUrl ?? '';
    updateLicenseHint();

    currentMatSlots = (item?.materialSlots ?? []).map((s) => ({ ...s }));
    renderMaterialSlotRows();

    fDepsInput.value = (item?.dependsOnCodes ?? []).join(', ');
    const availableCodes = (activeDoc?.items ?? [])
      .filter((other) => other.itemId !== item?.itemId)
      .map((other) => other.code);
    fDepsHelp.textContent = availableCodes.length
      ? `${text('manifestAvailableCodes')}: ${availableCodes.join(', ')}`
      : text('manifestNoOtherCodes');

    const dependents = item
      ? (activeDoc?.items ?? [])
        .filter((other) => other.itemId !== item.itemId &&
          ((other.dependsOnCodes ?? []).includes(item.code) ||
           (other.materialSlots ?? []).some((s) => (s?.linkedCode || '').toUpperCase() === item.code)))
        .map((other) => other.code)
      : [];
    if (dependents.length > 0) {
      fDependentsNote.textContent = text('manifestDependedBy').replace('{codes}', dependents.join(', '));
      fDependentsNote.hidden = false;
    } else {
      fDependentsNote.hidden = true;
    }

    const tr = item?.transform ?? { position: [0, 0, 0], rotationDeg: [0, 0, 0], scale: [1, 1, 1] };
    fPosX.value = formatNum(tr.position?.[0], 0);
    fPosY.value = formatNum(tr.position?.[1], 0);
    fPosZ.value = formatNum(tr.position?.[2], 0);
    fRotX.value = formatNum(tr.rotationDeg?.[0], 0);
    fRotY.value = formatNum(tr.rotationDeg?.[1], 0);
    fRotZ.value = formatNum(tr.rotationDeg?.[2], 0);
    fSclX.value = formatNum(tr.scale?.[0], 1);
    fSclY.value = formatNum(tr.scale?.[1], 1);
    fSclZ.value = formatNum(tr.scale?.[2], 1);

    renderAssetOptions(item?.assetId ?? null);
    fLinkedNodes.value = (item?.linkedNodeIds ?? []).join(', ');
    fFileRefs.value = (item?.fileRefs ?? []).join('\n');
    fNotes.value = item?.notes ?? '';

    detailDeleteBtn.hidden = creatingNew;
    detailAttachBtn.hidden = creatingNew;
    detailSaveBtn.textContent = creatingNew ? text('manifestCreateItemBtn') : text('manifestSaveItemBtn');
  }

  function buildItemPayload() {
    const length = parseNum(fLen.value, NaN);
    const width = parseNum(fWid.value, NaN);
    const height = parseNum(fHei.value, NaN);
    if (!Number.isFinite(length) || length <= 0 || !Number.isFinite(width) || width <= 0 || !Number.isFinite(height) || height <= 0) {
      throw new Error(text('manifestErrDimensions'));
    }

    const pivotOffset = [parseNum(fPivotX.value, 0), parseNum(fPivotY.value, 0), parseNum(fPivotZ.value, 0)];
    if (pivotOffset.some((v) => !Number.isFinite(v))) throw new Error(text('manifestErrTransform'));

    const position = [parseNum(fPosX.value, 0), parseNum(fPosY.value, 0), parseNum(fPosZ.value, 0)];
    const rotationDeg = [parseNum(fRotX.value, 0), parseNum(fRotY.value, 0), parseNum(fRotZ.value, 0)];
    const scale = [parseNum(fSclX.value, 1), parseNum(fSclY.value, 1), parseNum(fSclZ.value, 1)];
    if ([...position, ...rotationDeg, ...scale].some((v) => !Number.isFinite(v)) || scale.some((v) => v <= 0)) {
      throw new Error(text('manifestErrTransform'));
    }

    const route = fRoute.value;
    const licenseType = fLicenseType.value.trim() || null;
    const author = fAuthor.value.trim() || null;
    const sourceUrl = fSourceUrl.value.trim() || null;
    const licenseUrl = fLicenseUrl.value.trim() || null;
    if (route === 'online' && (!licenseType || !author || (!sourceUrl && !licenseUrl))) {
      throw new Error(text('manifestLicenseRequiredOnline'));
    }
    if (route === 'cc0' && (!licenseType || (!sourceUrl && !licenseUrl))) {
      throw new Error(text('manifestLicenseRequiredCc0'));
    }

    const materialSlots = currentMatSlots
      .filter((s) => (s.slotName ?? '').trim().length > 0)
      .map((s) => ({
        slotName: s.slotName.trim(),
        mode: s.mode || 'tileable',
        linkedCode: s.linkedCode?.trim() ? s.linkedCode.trim().toUpperCase() : null,
        uvScaleMeters: Number.isFinite(s.uvScaleMeters) && s.uvScaleMeters > 0 ? s.uvScaleMeters : null,
      }));

    const dependsOnCodes = parseList(fDepsInput.value).map((c) => c.toUpperCase());
    const linkedNodeIds = parseList(fLinkedNodes.value);
    const fileRefs = parseList(fFileRefs.value);

    return {
      code: fCode.value.trim() ? fCode.value.trim().toUpperCase() : null,
      name: fName.value.trim(),
      category: fCategory.value,
      subCategory: fSubCat.value.trim() || null,
      dimensions: { length, width, height, unit: fUnit.value },
      pivot: { convention: fPivotConv.value, offset: pivotOffset },
      materialSlots,
      source: {
        route,
        originNote: fOriginNote.value.trim() || null,
        licenseType,
        author,
        licenseUrl,
        sourceUrl,
      },
      status: fStatus.value,
      dependsOnCodes,
      transform: { position, rotationDeg, scale },
      linkedNodeIds,
      assetId: fAssetSelect.value || null,
      fileRefs,
      notes: fNotes.value.trim() || null,
    };
  }

  function renderAuditList() {
    if (!activeDoc) return;
    const entries = activeDoc.recentAudit ?? [];
    if (!entries.length) {
      auditListEl.replaceChildren(element('p', 'subtle', text('manifestAuditEmpty')));
      return;
    }
    auditListEl.replaceChildren(...entries.map((entry) => buildAuditRow(entry)));
  }

  function buildAuditRow(entry) {
    const row = element('div', 'mf-audit-row');
    const head = element('div', 'mf-audit-head');
    const actor = element('span', 'mf-actor-pill', entry.actorSource === 'agent' ? 'Agent' : 'UI');
    actor.dataset.actor = entry.actorSource;
    const actionEl = element('strong', '', text(`auditAction_${entry.action}`) || entry.action);
    const codeEl = entry.itemCode ? element('span', 'mf-mono', entry.itemCode) : null;
    const timeEl = element('span', 'subtle mf-mono', new Date(entry.createdAt).toLocaleString());
    head.append(actor, actionEl);
    if (codeEl) head.append(codeEl);
    head.append(timeEl);

    const sub = element('div', 'mf-audit-sub');
    if (entry.fromStatus || entry.toStatus) {
      sub.append(element('span', 'mf-transition-pill', `${entry.fromStatus || '—'} → ${entry.toStatus || '—'}`));
    }
    if (entry.note) {
      sub.append(element('span', 'mf-audit-note', entry.note));
    }
    row.append(head, sub);
    return row;
  }

  async function saveCurrentItem(e) {
    e?.preventDefault();
    const path = manifestPath();
    if (!path || !activeDoc) return;
    setDetailError('');
    try {
      const payload = buildItemPayload();
      if (!payload.name) throw new Error(text('unnamed'));
      let saved;
      if (creatingNew) {
        saved = await call('manifest.item.create', {
          manifestPath: path,
          manifestId: activeDoc.manifestId,
          item: payload,
        });
        creatingNew = false;
        selectedItemId = saved.itemId;
        showNotice?.(text('manifestItemCreated').replace('{code}', saved.code), 'success');
      } else {
        const currentItem = (activeDoc.items ?? []).find((i) => i.itemId === selectedItemId);
        saved = await call('manifest.item.update', {
          manifestPath: path,
          manifestId: activeDoc.manifestId,
          itemId: selectedItemId,
          expectedRevision: currentItem?.revision ?? 0,
          item: payload,
        });
        showNotice?.(text('manifestItemSaved').replace('{code}', saved.code), 'success');
      }
      await reloadActive();
    } catch (err) {
      if (err?.code === 'revision_conflict') {
        await reloadActive();
      }
      setDetailError(err?.message || text('genericError'));
    }
  }

  async function decideCurrentItem(decision) {
    const path = manifestPath();
    if (!path || !activeDoc || !selectedItemId) return;
    const currentItem = (activeDoc.items ?? []).find((i) => i.itemId === selectedItemId);
    if (!currentItem) return;
    setDetailError('');
    try {
      const updated = await call('manifest.item.decide', {
        manifestPath: path,
        manifestId: activeDoc.manifestId,
        itemId: selectedItemId,
        expectedRevision: currentItem.revision ?? 0,
        expectedContentSha256: currentItem.contentSha256 ?? '',
        decision,
      });
      showNotice?.(
        text(decision === 'approve' ? 'manifestItemApproved' : 'manifestItemRejected').replace('{code}', updated.code),
        decision === 'approve' ? 'success' : 'warning',
      );
      await reloadActive();
    } catch (err) {
      if (err?.code === 'approval_stale' || err?.code === 'revision_conflict') {
        await reloadActive();
      }
      setDetailError(err?.message || text('genericError'));
    }
  }

  async function requestDeleteCurrentItem() {
    const path = manifestPath();
    if (!path || !activeDoc || !selectedItemId) return;
    const item = (activeDoc.items ?? []).find((i) => i.itemId === selectedItemId);
    if (!item) return;
    try {
      const detail = await call('manifest.item.get', {
        manifestPath: path,
        manifestId: activeDoc.manifestId,
        itemId: item.itemId,
      });
      const dependents = detail?.dependentCodes ?? [];
      pendingDeleteContext = { item: detail?.item ?? item, dependents };
      delItemLabel.textContent = `${item.code} · ${item.name}`;
      delError.hidden = true;
      delError.textContent = '';
      if (dependents.length > 0) {
        delDepsWarn.hidden = false;
        delDepsWarn.textContent = text('manifestDeleteHasDepsWarn').replace('{count}', String(dependents.length));
        delDepsList.hidden = false;
        delDepsList.replaceChildren(...dependents.map((code) => element('li', 'mf-mono', code)));
        delDetachRow.hidden = false;
        delDetachCheck.checked = false;
        delConfirmBtn.disabled = true;
      } else {
        delDepsWarn.hidden = true;
        delDepsList.hidden = true;
        delDetachRow.hidden = true;
        delDetachCheck.checked = false;
        delConfirmBtn.disabled = false;
      }
      openDialog(delDialog);
    } catch (err) {
      setDetailError(err?.message || text('genericError'));
    }
  }

  async function confirmDeleteItem() {
    const path = manifestPath();
    if (!path || !activeDoc || !pendingDeleteContext) return;
    const { item, dependents } = pendingDeleteContext;
    const detachDependents = dependents.length > 0 && delDetachCheck.checked;
    try {
      const res = await call('manifest.item.delete', {
        manifestPath: path,
        manifestId: activeDoc.manifestId,
        itemId: item.itemId,
        expectedRevision: item.revision ?? 0,
        detachDependents,
      });
      pendingDeleteContext = null;
      delDialog.close();
      showNotice?.(text('manifestItemDeleted').replace('{code}', res.deletedCode), 'info');
      await reloadActive();
    } catch (err) {
      delError.textContent = err?.message || text('genericError');
      delError.hidden = false;
    }
  }

  async function openExportModal() {
    const path = manifestPath();
    if (!path || !activeDoc) return;
    try {
      const res = await call('manifest.exportJson', {
        manifestPath: path,
        manifestId: activeDoc.manifestId,
      });
      ioMode = 'export';
      ioTitle.textContent = text('manifestExportTitle');
      ioStrategyWrap.hidden = true;
      ioFileBtn.hidden = true;
      ioCopyBtn.hidden = false;
      ioDownloadBtn.hidden = false;
      ioRunImportBtn.hidden = true;
      ioTextarea.readOnly = true;
      ioTextarea.value = res.json ?? '';
      ioError.hidden = true;
      openDialog(ioDialog);
    } catch (err) {
      setDetailError(err?.message || text('genericError'));
    }
  }

  function openImportModal() {
    if (!activeDoc) return;
    ioMode = 'import';
    ioTitle.textContent = text('manifestImportTitle');
    ioStrategyWrap.hidden = false;
    ioStrategy.value = 'reject';
    ioFileBtn.hidden = false;
    ioCopyBtn.hidden = true;
    ioDownloadBtn.hidden = true;
    ioRunImportBtn.hidden = false;
    ioTextarea.readOnly = false;
    ioTextarea.value = '';
    ioError.hidden = true;
    openDialog(ioDialog);
  }

  async function runImportJson() {
    const path = manifestPath();
    if (!path || !activeDoc) return;
    ioError.hidden = true;
    try {
      const res = await call('manifest.importJson', {
        manifestPath: path,
        targetManifestId: activeDoc.manifestId,
        json: ioTextarea.value,
        conflictStrategy: ioStrategy.value,
        source: 'ui',
      });
      ioDialog.close();
      showNotice?.(
        text('manifestImportDone')
          .replace('{imported}', String(res.importedCount))
          .replace('{updated}', String(res.updatedCount))
          .replace('{skipped}', String(res.skippedCount))
          .replace('{renamed}', String(res.renamedCount)),
        'success',
      );
      await reloadActive();
    } catch (err) {
      ioError.textContent = err?.message || text('genericError');
      ioError.hidden = false;
    }
  }

  async function openGateHistory(gateNode) {
    const path = manifestPath();
    if (!path || !gateNode) return;
    const gt = gateNode.gate ?? {};
    const code = gt.gateCode || 'Gate';
    const rawTitle = gateNode.title || text('node-gate');
    gateDialogTitle.textContent = rawTitle.startsWith(code) ? rawTitle : `${code} · ${rawTitle}`;
    gateDialogMeta.textContent = `${text('gateCurrentStatus')}: ${text(`gateStatus_${gt.status || 'pending'}`)}`;
    try {
      const rows = await call('manifest.audit.list', {
        manifestPath: path,
        gateNodeId: gateNode.id,
        limit: 80,
      });
      if (!rows?.length) {
        gateDialogList.replaceChildren(element('p', 'subtle', text('gateAuditEmpty')));
      } else {
        gateDialogList.replaceChildren(...rows.map((entry) => buildAuditRow(entry)));
      }
      openDialog(gateDialog);
    } catch (err) {
      showNotice?.(err?.message || text('genericError'), 'error');
    }
  }

  function attachItems(items) {
    if (!items?.length || !activeDoc) return;
    onAttachItemsToAgent?.(items, activeDoc.name);
    showNotice?.(text('manifestAttachedToAgent').replace('{count}', String(items.length)), 'info');
  }

  // ---- Wire Events ----

  saveMetaBtn?.addEventListener('click', async () => {
    const path = manifestPath();
    if (!path || !activeDoc) return;
    setDetailError('');
    try {
      const updated = await call('manifest.update', {
        manifestPath: path,
        manifestId: activeDoc.manifestId,
        expectedRevision: activeDoc.revision,
        name: titleInput.value.trim(),
        gridUnitMeters: parseNum(gridInput.value, 0.25),
        coordinatePreset: presetSelect.value,
        notes: activeDoc.notes,
        source: 'ui',
      });
      activeDoc = updated;
      cacheDoc(updated);
      renderAll();
      onManifestChanged?.();
      showNotice?.(text('manifestMetaSaved'), 'success');
    } catch (err) {
      setDetailError(err?.message || text('genericError'));
    }
  });

  exportBtn?.addEventListener('click', () => void openExportModal());
  importOpenBtn?.addEventListener('click', () => openImportModal());
  auditToggleBtn?.addEventListener('click', () => {
    auditVisible = !auditVisible;
    auditPanel.hidden = !auditVisible;
    auditToggleBtn.setAttribute('aria-pressed', String(auditVisible));
    if (auditVisible) renderAuditList();
  });

  searchInput?.addEventListener('input', renderItemList);
  filterCatSelect?.addEventListener('change', renderItemList);
  filterStatusSelect?.addEventListener('change', renderItemList);

  addItemBtn?.addEventListener('click', async () => {
    creatingNew = true;
    selectedItemId = null;
    renderItemList();
    renderDetailForm();
    const path = manifestPath();
    if (path) {
      try {
        const next = await call('manifest.nextCode', { manifestPath: path, category: fCategory.value || 'A' });
        if (creatingNew && next?.code) fCode.value = next.code;
      } catch {
        // User can type code manually
      }
    }
    fName.focus();
  });

  attachSelectedBtn?.addEventListener('click', () => {
    if (!activeDoc) return;
    const selected = (activeDoc.items ?? []).filter((i) => checkedItemIds.has(i.itemId));
    attachItems(selected);
  });

  fCategory?.addEventListener('change', async () => {
    if (!creatingNew) return;
    const path = manifestPath();
    if (!path) return;
    try {
      const next = await call('manifest.nextCode', { manifestPath: path, category: fCategory.value });
      if (next?.code) fCode.value = next.code;
    } catch {}
  });

  fAutoCodeBtn?.addEventListener('click', async () => {
    const path = manifestPath();
    if (!path) return;
    try {
      const next = await call('manifest.nextCode', { manifestPath: path, category: fCategory.value });
      if (next?.code) fCode.value = next.code;
    } catch (err) {
      setDetailError(err?.message || text('genericError'));
    }
  });

  fRoute?.addEventListener('change', updateLicenseHint);
  fMatSlotAddBtn?.addEventListener('click', () => {
    currentMatSlots.push({ slotName: '', mode: 'tileable', linkedCode: null, uvScaleMeters: 1.0 });
    renderMaterialSlotRows();
  });

  detailForm?.addEventListener('submit', (e) => void saveCurrentItem(e));
  detailApproveBtn?.addEventListener('click', () => void decideCurrentItem('approve'));
  detailRejectBtn?.addEventListener('click', () => void decideCurrentItem('reject'));
  detailDeleteBtn?.addEventListener('click', () => void requestDeleteCurrentItem());
  detailAttachBtn?.addEventListener('click', () => {
    if (!activeDoc || !selectedItemId) return;
    const item = (activeDoc.items ?? []).find((i) => i.itemId === selectedItemId);
    if (item) attachItems([item]);
  });

  delDetachCheck?.addEventListener('change', () => {
    if (!pendingDeleteContext) return;
    delConfirmBtn.disabled = pendingDeleteContext.dependents.length > 0 && !delDetachCheck.checked;
  });
  delConfirmBtn?.addEventListener('click', () => void confirmDeleteItem());

  ioFileBtn?.addEventListener('click', () => ioFileInput?.click());
  ioFileInput?.addEventListener('change', () => {
    const file = ioFileInput.files?.[0];
    if (!file) return;
    const reader = new FileReader();
    reader.onload = () => {
      ioTextarea.value = typeof reader.result === 'string' ? reader.result : '';
      ioFileInput.value = '';
    };
    reader.readAsText(file);
  });
  ioCopyBtn?.addEventListener('click', () => {
    if (navigator.clipboard?.writeText && ioTextarea.value) {
      void navigator.clipboard.writeText(ioTextarea.value).then(() => showNotice?.(text('agentCopied'), 'info')).catch(() => {});
    }
  });
  ioDownloadBtn?.addEventListener('click', () => {
    if (!ioTextarea.value || !activeDoc) return;
    const blob = new Blob([ioTextarea.value], { type: 'application/json;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `${(activeDoc.name || 'manifest').replace(/[^\w\u4e00-\u9fa5-]+/g, '_')}.manifest.json`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  });
  ioRunImportBtn?.addEventListener('click', () => void runImportJson());

  return {
    refreshAll,
    createManifest,
    openForManifest,
    openGateHistory,
    getOverview,
    cacheDoc,
    listCached: () => [...cache.values()],
  };
}
