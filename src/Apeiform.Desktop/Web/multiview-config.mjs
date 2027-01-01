export const BUILDING_VIEWS = ['front', 'back', 'left', 'right', 'top', 'left45', 'right45'];

export const MODE1_VIEWS = ['front', 'back', 'left', 'right', 'top'];

export const MODE2_VIEWS = [
  ...BUILDING_VIEWS,
  'top45', 'bottom', 'bottom45',
];

export const ALL_VIEWS = MODE2_VIEWS;

// Grid placements forming an unfolded cube net so adjacent camera angles stay spatially intuitive.
export const MODE1_LAYOUT = [
  { view: 'top', col: 2, row: 1 },
  { view: 'left', col: 1, row: 2 },
  { view: 'front', col: 2, row: 2 },
  { view: 'right', col: 3, row: 2 },
  { view: 'back', col: 2, row: 3 },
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

export const UNIFIED_LAYOUT = MODE2_LAYOUT;

const VIEW_PROMPTS = {
  front: 'single standalone orthographic front view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  top: 'single standalone orthographic top-down view from directly above of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  bottom: 'single standalone orthographic bottom-up view from directly underneath of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  left: 'single standalone orthographic left side profile view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  right: 'single standalone orthographic right side profile view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  back: 'single standalone orthographic back view from directly behind of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  left45: 'single standalone three-quarter 45-degree front-left view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  right45: 'single standalone three-quarter 45-degree front-right view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  top45: 'single standalone elevated 45-degree top-front angle view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
  bottom45: 'single standalone low 45-degree bottom-front angle view of the exact same subject, consistent proportions and textures, clean neutral studio background, one view only, not a collage, no grid, no split panels, no labels, no text, no watermark',
};

export function viewsForMode(_mode = 'mode2') {
  return ALL_VIEWS;
}

export function layoutForMode(_mode = 'mode2') {
  return UNIFIED_LAYOUT;
}

export function viewPromptFor(view) {
  return VIEW_PROMPTS[view] ?? VIEW_PROMPTS.front;
}

export function defaultMultiViewData(_mode = 'mode2') {
  return {
    mode: 'mode2',
    slots: ALL_VIEWS.map((view) => ({ view, assetId: null, taskId: null })),
  };
}

export function normalizeMultiViewData(multiView, _nextMode = null) {
  const prevByView = new Map((multiView?.slots ?? []).map((s) => [s.view, s]));
  const slots = ALL_VIEWS.map((view) => {
    const cur = prevByView.get(view);
    return { view, assetId: cur?.assetId ?? null, taskId: cur?.taskId ?? null };
  });
  return { mode: 'mode2', slots };
}

export function getMultiViewSlot(multiView, view) {
  return (multiView?.slots ?? []).find((s) => s.view === view) ?? null;
}

export function setMultiViewSlot(multiView, view, assetId, taskId = null) {
  const base = normalizeMultiViewData(multiView);
  return {
    mode: 'mode2',
    slots: base.slots.map((slot) => (slot.view === view ? { view, assetId, taskId } : slot)),
  };
}

export function clearMultiViewSlotData(multiView, view) {
  const base = normalizeMultiViewData(multiView);
  return {
    mode: 'mode2',
    slots: base.slots.map((slot) => (slot.view === view ? { view, assetId: null, taskId: null } : slot)),
  };
}

export function filledMultiViewSlots(multiView) {
  if (!multiView) return [];
  const byView = new Map((multiView.slots ?? []).map((s) => [s.view, s]));
  const ordered = [];
  for (const view of ALL_VIEWS) {
    const slot = byView.get(view);
    if (slot?.assetId) ordered.push(slot);
  }
  return ordered;
}

export function defaultMultiViewGenData(modeOrTarget = null, maybeTarget = null) {
  const targetNodeId = modeOrTarget === 'mode1' || modeOrTarget === 'mode2' || modeOrTarget === 'all'
    ? maybeTarget
    : modeOrTarget ?? maybeTarget;
  return {
    mode: 'mode2',
    views: [...MODE1_VIEWS],
    ...(targetNodeId ? { targetNodeId } : {}),
  };
}
