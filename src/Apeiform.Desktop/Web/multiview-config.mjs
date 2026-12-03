export const MODE1_VIEWS = ['front', 'top', 'bottom', 'left', 'right'];

export const MODE2_VIEWS = [
  'front', 'top', 'bottom', 'left', 'right',
  'back', 'left45', 'right45', 'top45', 'bottom45',
];

// Grid placements forming an unfolded cube net so adjacent camera angles stay spatially intuitive.
export const MODE1_LAYOUT = [
  { view: 'top', col: 2, row: 1 },
  { view: 'left', col: 1, row: 2 },
  { view: 'front', col: 2, row: 2 },
  { view: 'right', col: 3, row: 2 },
  { view: 'bottom', col: 2, row: 3 },
];

export const MODE2_LAYOUT = [
  { view: 'top45', col: 2, row: 1 },
  { view: 'top', col: 3, row: 1 },
  { view: 'left45', col: 1, row: 2 },
  { view: 'left', col: 2, row: 2 },
  { view: 'front', col: 3, row: 2 },
  { view: 'right', col: 4, row: 2 },
  { view: 'right45', col: 5, row: 2 },
  { view: 'bottom45', col: 2, row: 3 },
  { view: 'bottom', col: 3, row: 3 },
  { view: 'back', col: 4, row: 3 },
];

const VIEW_PROMPTS = {
  front: 'orthographic front view of the exact same subject, consistent proportions and textures, clean neutral studio background',
  top: 'orthographic top-down view from directly above of the exact same subject, consistent proportions and textures, clean neutral studio background',
  bottom: 'orthographic bottom-up view from directly underneath of the exact same subject, consistent proportions and textures, clean neutral studio background',
  left: 'orthographic left side profile view of the exact same subject, consistent proportions and textures, clean neutral studio background',
  right: 'orthographic right side profile view of the exact same subject, consistent proportions and textures, clean neutral studio background',
  back: 'orthographic back view from directly behind of the exact same subject, consistent proportions and textures, clean neutral studio background',
  left45: 'three-quarter 45-degree front-left view of the exact same subject, consistent proportions and textures, clean neutral studio background',
  right45: 'three-quarter 45-degree front-right view of the exact same subject, consistent proportions and textures, clean neutral studio background',
  top45: 'elevated 45-degree top-front angle view of the exact same subject, consistent proportions and textures, clean neutral studio background',
  bottom45: 'low 45-degree bottom-front angle view of the exact same subject, consistent proportions and textures, clean neutral studio background',
};

export function viewsForMode(mode) {
  return mode === 'mode2' ? MODE2_VIEWS : MODE1_VIEWS;
}

export function layoutForMode(mode) {
  return mode === 'mode2' ? MODE2_LAYOUT : MODE1_LAYOUT;
}

export function viewPromptFor(view) {
  return VIEW_PROMPTS[view] ?? VIEW_PROMPTS.front;
}

export function defaultMultiViewData(mode = 'mode1') {
  return {
    mode: mode === 'mode2' ? 'mode2' : 'mode1',
    slots: viewsForMode(mode).map((view) => ({ view, assetId: null, taskId: null })),
  };
}

export function normalizeMultiViewData(multiView, nextMode = null) {
  const mode = (nextMode ?? multiView?.mode) === 'mode2' ? 'mode2' : 'mode1';
  const prevByView = new Map((multiView?.slots ?? []).map((s) => [s.view, s]));
  const allowed = new Set(viewsForMode(mode));
  const slots = viewsForMode(mode).map((view) => {
    const cur = prevByView.get(view);
    return { view, assetId: cur?.assetId ?? null, taskId: cur?.taskId ?? null };
  });
  for (const [view, cur] of prevByView) {
    if (!allowed.has(view) && cur?.assetId) {
      // Preserve out-of-mode filled slots? Storage requires valid view keys for current mode only,
      // Wait: MultiViewCatalog.IsValidView allows all Mode2 keys, and ValidateGraph only checks IsValidView!
      // Keep only current mode's views in canonical order unless keeping mode2 data; wait — keep canonical mode views so counts & UI match.
    }
  }
  return { mode, slots };
}

export function getMultiViewSlot(multiView, view) {
  return (multiView?.slots ?? []).find((s) => s.view === view) ?? null;
}

export function setMultiViewSlot(multiView, view, assetId, taskId = null) {
  const mode = multiView?.mode === 'mode2' || !MODE1_VIEWS.includes(view) ? 'mode2' : 'mode1';
  const base = normalizeMultiViewData(multiView, mode);
  return {
    mode,
    slots: base.slots.map((slot) => (slot.view === view ? { view, assetId, taskId } : slot)),
  };
}

export function clearMultiViewSlotData(multiView, view) {
  const base = normalizeMultiViewData(multiView);
  return {
    mode: base.mode,
    slots: base.slots.map((slot) => (slot.view === view ? { view, assetId: null, taskId: null } : slot)),
  };
}

export function filledMultiViewSlots(multiView) {
  if (!multiView) return [];
  const byView = new Map((multiView.slots ?? []).map((s) => [s.view, s]));
  const ordered = [];
  for (const view of viewsForMode(multiView.mode)) {
    const slot = byView.get(view);
    if (slot?.assetId) ordered.push(slot);
  }
  return ordered;
}

export function defaultMultiViewGenData(mode = 'mode1', targetNodeId = null) {
  return {
    mode: mode === 'mode2' ? 'mode2' : 'mode1',
    views: [...viewsForMode(mode)],
    ...(targetNodeId ? { targetNodeId } : {}),
  };
}
