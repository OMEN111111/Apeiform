export function prepareDialogWindow(dialog) {
  if (!dialog) return;
  delete dialog.dataset.positioned;
  delete dialog.dataset.resized;
  dialog.style.left = '';
  dialog.style.top = '';
  dialog.style.margin = '';
  dialog.style.width = '';
  dialog.style.height = '';
  dialog.style.maxWidth = '';
  dialog.style.maxHeight = '';
}

function clamp(val, min, max) {
  return Math.max(min, Math.min(max, val));
}

function ensureDialogHandle(dialog) {
  if (dialog.dataset.winInit === 'true') return;
  dialog.dataset.winInit = 'true';
  dialog.classList.add('dialog-window');

  const header = dialog.querySelector(':scope > .channel-header, :scope > form > .channel-header, :scope > h2, :scope > form > h2');
  if (header) {
    header.classList.add('dialog-drag-handle');
    header.addEventListener('pointerdown', (e) => {
      if (e.button !== 0) return;
      if (e.target instanceof Element && e.target.closest('button, input, select, textarea, a')) return;
      e.preventDefault();
      const rect = dialog.getBoundingClientRect();
      dialog.dataset.positioned = 'true';
      dialog.style.margin = '0';
      dialog.style.left = `${Math.round(rect.left)}px`;
      dialog.style.top = `${Math.round(rect.top)}px`;
      const startX = e.clientX;
      const startY = e.clientY;
      const baseLeft = rect.left;
      const baseTop = rect.top;

      const onMove = (mv) => {
        const vw = window.innerWidth || 1280;
        const vh = window.innerHeight || 720;
        const minLeft = Math.min(8, 80 - rect.width);
        const maxLeft = Math.max(8, vw - 80);
        const nextLeft = clamp(baseLeft + (mv.clientX - startX), minLeft, maxLeft);
        const nextTop = clamp(baseTop + (mv.clientY - startY), 4, Math.max(4, vh - 44));
        dialog.style.left = `${Math.round(nextLeft)}px`;
        dialog.style.top = `${Math.round(nextTop)}px`;
      };
      const onUp = () => {
        window.removeEventListener('pointermove', onMove);
        window.removeEventListener('pointerup', onUp);
        window.removeEventListener('pointercancel', onUp);
      };
      window.addEventListener('pointermove', onMove);
      window.addEventListener('pointerup', onUp);
      window.addEventListener('pointercancel', onUp);
    });

    header.addEventListener('dblclick', (e) => {
      if (e.target instanceof Element && e.target.closest('button, input, select, textarea, a')) return;
      prepareDialogWindow(dialog);
    });
  }

  let resizeHandle = dialog.querySelector(':scope > .dialog-resize-handle');
  if (!resizeHandle) {
    resizeHandle = document.createElement('div');
    resizeHandle.className = 'dialog-resize-handle';
    resizeHandle.setAttribute('aria-hidden', 'true');
    dialog.append(resizeHandle);
  }

  resizeHandle.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    e.preventDefault();
    e.stopPropagation();
    const rect = dialog.getBoundingClientRect();
    dialog.dataset.positioned = 'true';
    dialog.dataset.resized = 'true';
    dialog.style.margin = '0';
    dialog.style.left = `${Math.round(rect.left)}px`;
    dialog.style.top = `${Math.round(rect.top)}px`;
    dialog.style.maxWidth = 'none';
    dialog.style.maxHeight = 'none';
    dialog.style.width = `${Math.round(rect.width)}px`;
    dialog.style.height = `${Math.round(rect.height)}px`;

    const startX = e.clientX;
    const startY = e.clientY;
    const baseW = rect.width;
    const baseH = rect.height;

    const onMove = (mv) => {
      const vw = window.innerWidth || 1280;
      const vh = window.innerHeight || 720;
      const maxW = Math.max(360, vw - rect.left - 8);
      const maxH = Math.max(240, vh - rect.top - 8);
      const nextW = clamp(baseW + (mv.clientX - startX), 360, maxW);
      const nextH = clamp(baseH + (mv.clientY - startY), 240, maxH);
      dialog.style.width = `${Math.round(nextW)}px`;
      dialog.style.height = `${Math.round(nextH)}px`;
    };
    const onUp = () => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
      window.removeEventListener('pointercancel', onUp);
    };
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
    window.addEventListener('pointercancel', onUp);
  });
}

export function initDialogWindows(root = document) {
  for (const dialog of root.querySelectorAll('dialog')) {
    ensureDialogHandle(dialog);
  }
}
