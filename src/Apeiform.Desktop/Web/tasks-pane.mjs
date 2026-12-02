export const activeTask = (task) => ['queued', 'waiting', 'running'].includes(task.status);
const failedTask = (task) => ['failed', 'blocked', 'cancelled', 'unknown', 'interrupted', 'partial', 'partial-success'].includes(task.status);

export function createTasksPane({ byId, text, element, call, run, scope, busy, onTasks, onShow, onLocate, onRestore, canRun, openDialog }) {
  const panel = byId('task-panel');
  let queue = { tasks: [], paused: false };
  let key = null, history = false, signature = '', reading = null, epoch = 0;
  let timer = null;
  let costRows = [];

  function taskAction(label, action, disabled = false) {
    const button = element('button', 'quiet', text(label));
    button.type = 'button';
    button.disabled = disabled;
    button.addEventListener('click', action);
    return button;
  }

  function runUpdate(method, payload) {
    return run(async () => {
      const context = scope();
      if (!context) return;
      const activeKey = key;
      const incoming = await call(method, { ...context, ...payload });
      if (activeKey === key) update(incoming);
    });
  }

  function renderCosts() {
    const canvas = byId('cost-canvas').value;
    const rows = costRows.filter((row) => !canvas || canvas === row.canvasId);
    const amount = (value, unknown, row) => {
      const known = unknown === row.count ? '—' : `${value} ${row.currency ?? ''}`.trim();
      return unknown ? `${known} · ${unknown} ${text('costUnavailable')}` : known;
    };
    byId('cost-summary-empty').hidden = rows.length > 0;
    byId('cost-summary-table').hidden = rows.length === 0;
    byId('cost-summary-rows').replaceChildren(...rows.map((row) => {
      const tableRow = document.createElement('tr');
      for (const value of [row.canvasName, row.accountName || text('simulation'), row.modelName, row.count,
        amount(row.estimated, row.unestimated, row), amount(row.actual, row.unconfirmed, row)]) tableRow.append(element('td', '', value));
      return tableRow;
    }));
  }

  byId('cost-canvas').addEventListener('change', renderCosts);
  byId('task-cost-summary').addEventListener('click', () => run(async () => {
    const context = scope();
    if (!context) return;
    costRows = await call('tasks.costSummary', { manifestPath: context.manifestPath });
    const canvases = new Map(costRows.map((row) => [row.canvasId, row.canvasName]));
    const select = byId('cost-canvas');
    select.replaceChildren(new Option(text('allCanvases'), ''), ...[...canvases].map(([id, name]) => new Option(name, id)));
    select.value = canvases.has(context.canvasId) ? context.canvasId : '';
    renderCosts();
    openDialog('task-cost-dialog');
  }));

  function render() {
    const pending = queue.tasks.filter(activeTask).length;
    const badge = byId('task-count');
    badge.hidden = !pending;
    badge.textContent = pending ? String(pending) : '';
    const pause = byId('pause-tasks');
    pause.textContent = text(queue.paused ? 'resumeQueue' : 'pauseQueue');
    pause.disabled = busy() || !key;
    byId('queue-active').setAttribute('aria-pressed', String(!history));
    byId('queue-history').setAttribute('aria-pressed', String(history));
    byId('queue-empty').textContent = text(history ? 'historyEmpty' : 'queueEmpty');
    const tasks = queue.tasks.filter((task) => history ? !activeTask(task) : true).sort(
      (a, b) => Number(activeTask(b)) - Number(activeTask(a)) ||
        (activeTask(a) && activeTask(b) ? b.priority - a.priority : 0) ||
        (activeTask(a) ? a.createdAt.localeCompare(b.createdAt) : b.createdAt.localeCompare(a.createdAt)),
    );
    const nodes = tasks.map((task) => {
      const card = element('li', 'task-card');
      card.dataset.taskId = task.taskId;
      const title = element('p', 'task-title', text(`generator-${task.settings.category}`));
      const state = element('span', 'task-state', text(`status-${task.status}`));
      state.dataset.error = failedTask(task);
      const result = task.outputs.filter((output) => output.assetId).length;
      const tags = element('p', 'task-tags');
      tags.append(state, element('span', '', task.provider?.modelName ?? task.settings.model ?? ''), element('span', '', `${result}/${task.outputs.length}`));
      if (task.provider) {
        tags.append(element('span', '', task.provider.name),
          element('span', '', `${text('estimatedCost')} ${task.estimatedCost == null ? '—' : `${task.estimatedCost} ${task.provider.price?.currency ?? task.provider.currency ?? ''}`.trim()}`),
          element('span', '', `${text('actualCost')} ${task.actualCost == null ? '—' : `${task.actualCost} ${task.provider.currency ?? ''}`.trim()}`));
      } else tags.append(element('span', '', `${text('simulationCost')} ${task.actualCost ?? '—'}`));
      card.append(title, tags);
      const progress = queue.progress?.find((item) => item.taskId === task.taskId);
      if (progress) {
        if (progress.node) card.append(element('p', 'subtle', `${text('runningNode')} #${progress.node}`));
        if (progress.maximum > 0 && progress.value != null) {
          const gauge = document.createElement('progress');
          gauge.max = progress.maximum;
          gauge.value = progress.value;
          gauge.setAttribute('aria-label', text('taskProgress'));
          card.append(gauge);
        }
        if (progress.preview && /^data:image\/(png|jpeg);base64,[A-Za-z0-9+/=]+$/.test(progress.preview)) {
          const preview = document.createElement('img');
          preview.className = 'task-preview';
          preview.alt = text('livePreview');
          preview.src = progress.preview;
          card.append(preview);
        }
      }
      if (task.error) card.append(element('p', 'issue', task.error));
      const actions = element('div', 'task-actions');
      actions.append(taskAction('locateTask', () => onLocate(task), !task.outputs.length));
      if (activeTask(task)) {
        actions.append(taskAction('cancelTask', () => runUpdate('tasks.cancel', { taskId: task.taskId }), busy()));
        if (['queued', 'waiting'].includes(task.status)) {
          actions.append(
            taskAction('raisePriority', () => runUpdate('tasks.priority', { taskId: task.taskId, priority: task.priority + 1 }), busy() || task.priority >= 100),
            taskAction('lowerPriority', () => runUpdate('tasks.priority', { taskId: task.taskId, priority: task.priority - 1 }), busy() || task.priority <= -100),
          );
        }
      } else {
        const runnable = canRun(task);
        if (task.status === 'unknown' && task.remoteTaskId && runnable)
          actions.append(taskAction('queryRemote', () => runUpdate('tasks.queryRemote', { taskId: task.taskId }), busy()));
        actions.append(
          taskAction('restoreInputs', () => onRestore(task), busy()),
          taskAction(runnable ? (task.status === 'succeeded' ? 'runAgain' : 'retryTask') : 'unavailableProvider',
            () => runUpdate('tasks.retry', { taskId: task.taskId, requestId: crypto.randomUUID() }), busy() || !runnable),
        );
      }
      card.append(actions);
      return card;
    });
    byId('task-list').replaceChildren(...nodes);
    byId('queue-empty').hidden = !!nodes.length;
  }

  function update(incoming) {
    const updated = JSON.stringify(incoming);
    if (updated !== signature) {
      signature = updated;
      queue = incoming;
      epoch++;
      onTasks(queue.tasks);
      render();
    }
  }

  function refresh() {
    const context = scope();
    if (!context) return Promise.resolve();
    if (reading?.key === key) return reading.promise;
    const operation = { key, promise: read(context, key, epoch) };
    reading = operation;
    return operation.promise.finally(() => { if (reading === operation) reading = null; });
  }

  async function read(context, before, version) {
    const errorLine = byId('queue-error');
    try {
      const response = await call('tasks.list', context);
      if (key === before) {
        errorLine.hidden = true;
        if (version === epoch) update(response);
      }
    } catch (error) {
      if (key === before) {
        errorLine.textContent = error.message || text('genericError');
        errorLine.hidden = false;
      }
    }
  }

  function schedule() {
    clearTimeout(timer);
    if (!key) return;
    timer = setTimeout(async () => {
      if (!busy()) await refresh();
      schedule();
    }, 1000);
  }

  function bind(newKey) {
    if (newKey !== key) {
      key = newKey;
      signature = '';
      queue = { tasks: [], paused: false };
      epoch++;
      onTasks([]);
      byId('queue-error').hidden = true;
      if (!newKey) show(false);
      render();
      void refresh();
    }
    schedule();
  }

  function show(visible, historic = false) {
    if (visible && !key) return;
    history = historic;
    panel.hidden = !visible;
    byId('queue-button').setAttribute('aria-expanded', String(visible));
    if (visible) {
      onShow();
      render();
      void refresh();
    }
  }

  byId('queue-button').addEventListener('click', () => show(panel.hidden));
  byId('task-panel-close').addEventListener('click', () => show(false));
  byId('queue-active').addEventListener('click', () => { history = false; render(); });
  byId('queue-history').addEventListener('click', () => { history = true; render(); });
  byId('pause-tasks').addEventListener('click', () => runUpdate('tasks.pause', { paused: !queue.paused }));

  return {
    bind, refresh, show, render,
    tasks: () => queue.tasks,
    ingest: (tasks) => {
      const existing = new Map(queue.tasks.map((task) => [task.taskId, task]));
      for (const task of tasks) existing.set(task.taskId, task);
      update({ ...queue, tasks: [...existing.values()] });
    },
  };
}
