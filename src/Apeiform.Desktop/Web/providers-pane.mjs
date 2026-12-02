const empty = '00000000-0000-0000-0000-000000000000';
const mappingFields = {
  submitPath: 'submit-path', requestTemplate: 'template', resultPath: 'result-path', resultExtension: 'extension',
  modelsPath: 'models-path', modelListPath: 'model-list', jobIdPath: 'job-id', statusPath: 'status-path', statePath: 'state-path',
  successState: 'success', failureState: 'failure', cancelPath: 'cancel-path', actualCostPath: 'actual-cost', currency: 'currency',
  resultDataKey: 'result-data', resultUrlKey: 'result-url', balancePath: 'balance-path', balanceValuePath: 'balance-value',
};
const credentialField = (key) => ['apikey', 'authorization', 'password', 'accesstoken', 'token', 'secret', 'credential', 'clientsecret']
  .includes(key.toLowerCase().replace(/[-_]/g, ''));
const nodeValues = (workflow) => Object.entries(JSON.parse(workflow ?? '{}'));
const option = (value, label) => new Option(label, value);

export function createProvidersPane({ byId, text, call, openDialog, onChange }) {
  let profiles = [], editing, pending = false, discovered = [], confirmingDelete = false;
  let workflows = [], workflowId = null;
  const get = (id) => byId(`provider-${id}`);
  const val = (id) => get(id).value;
  const io = async (operation) => {
    if (pending) return;
    pending = true;
    get('account').disabled = true;
    get('form').setAttribute('aria-busy', 'true');
    try { await operation(); }
    catch (error) { feedback(error.message || text('genericError'), true); }
    finally {
      pending = false;
      get('account').disabled = false;
      get('form').removeAttribute('aria-busy');
    }
  };
  function feedback(message, error = false) {
    const status = get('feedback');
    status.textContent = message;
    status.hidden = !message;
    status.classList.toggle('issue', error);
  }

  function renderProfiles(id = '') {
    get('account').replaceChildren(option('', text('newProvider')),
      ...profiles.map((profile) => option(profile.id, `${profile.name} · ${text(`generator-${profile.category}`)}`)));
    get('account').value = id;
  }

  function load(id) {
    editing = profiles.find((profile) => profile.id === id);
    confirmingDelete = false;
    get('remove').textContent = text('removeProvider');
    get('remove').hidden = !editing;
    get('openai-preset').hidden = !!editing;
    get('check').disabled = !editing;
    get('clear-label').hidden = !editing?.hasCredential;
    get('clear-secret').checked = false;
    get('credential').value = '';
    get('credential').placeholder = editing?.hasCredential ? text('credentialStored') : '';
    get('name').value = editing?.name ?? '';
    get('kind').value = editing?.kind ?? 'comfyui';
    get('category').value = editing?.category ?? 'image';
    get('url').value = editing?.endpoint ?? '';
    get('header').value = editing?.header ?? '';
    get('managed').checked = !!editing?.managed;
    get('python').value = editing?.managed?.pythonPath ?? '';
    get('main').value = editing?.managed?.entryPoint ?? '';
    get('packages').value = editing?.managed?.packagesDirectory ?? '';
    get('models-config').value = editing?.managed?.modelsConfig ?? '';
    get('idle').value = editing?.managed?.idleSeconds ?? 300;
    get('autostart').checked = editing?.managed?.startOnDemand ?? false;
    get('cpu').checked = editing?.managed?.cpu ?? false;
    get('offline').checked = editing?.managed?.offline ?? false;
    get('start').disabled = get('stop').disabled = !editing?.managed;
    get('managed-fields').hidden = !get('managed').checked;
    get('models').value = editing?.kind === 'json-api'
      ? editing.models.map((model) => `${model.id}${model.id === model.name ? '' : ` | ${model.name}`}`).join('\n') : '';
    for (const [property, id] of Object.entries(mappingFields)) get(id).value = editing?.api?.[property] ?? '';
    get('balance-low').value = editing?.api?.lowBalanceThreshold ?? '';
    get('prices').value = (editing?.models ?? []).filter((model) => model.price)
      .map(({ id, price }) => `${id} | ${price.currency} | ${price.perOutput} | ${price.version} | ${price.source}`).join('\n');
    discovered = [];
    get('use-models').hidden = true;
    workflows = ['comfyui', 'comfy-v2'].includes(editing?.kind) ? structuredClone(editing.models) : [];
    renderWorkflows(workflows[0]?.id);
    renderMode();
    feedback('');
  }

  function renderMode() {
    get('comfy').hidden = val('kind') === 'json-api';
    get('custom').hidden = val('kind') !== 'json-api';
    get('managed-section').hidden = val('kind') !== 'comfyui';
    get('browse-flows').hidden = editing?.kind !== 'comfyui' || val('kind') !== 'comfyui';
    get('select-flows').hidden = true;
  }

  function renderWorkflows(id) {
    get('workflow').replaceChildren(option('', text('chooseWorkflow')),
      ...workflows.map((model) => option(model.id, model.name)));
    get('workflow').value = id ?? '';
    workflowId = id ?? null;
    const current = workflows.find((model) => model.id === workflowId);
    get('workflow-name').disabled = !current;
    get('remove-flow').disabled = !current;
    get('workflow-name').value = current?.name ?? '';
    get('workflow-output').replaceChildren();
    const rows = get('workflow-bindings');
    rows.replaceChildren();
    if (!current?.workflow) return;
    for (const [nodeId, node] of nodeValues(current.workflow)) {
      if (node.class_type !== 'PreviewImage') {
        const choice = option(nodeId, `#${nodeId} · ${node.class_type}`);
        choice.selected = current.outputs?.includes(nodeId) ?? false;
        get('workflow-output').append(choice);
      }
      const fields = Object.entries(node.inputs ?? {}).filter(([key, value]) => !credentialField(key) && (value === null || typeof value !== 'object'));
      if (!fields.length) continue;
      const group = document.createElement('details');
      const summary = document.createElement('summary');
      summary.textContent = `#${nodeId} · ${node.class_type}`;
      group.append(summary);
      for (const [name] of fields) {
        const binding = current.bindings?.find((candidate) => candidate.node === nodeId && candidate.input === name);
        const row = document.createElement('label');
        row.className = 'provider-binding';
        const caption = document.createElement('span');
        caption.textContent = name;
        const source = document.createElement('select');
        source.dataset.bindingNode = nodeId;
        source.dataset.bindingInput = name;
        source.setAttribute('aria-label', `${name} · ${text('mappingSource')}`);
        source.append(option('', text('mappingLiteral')),
          ...[['text', 'prompt'], ['image', 'kindImage'], ['mask', 'kindMask'], ['model', 'kindModel'], ['video', 'kindVideo'], ['audio', 'kindAudio']]
            .map(([value, label]) => option(value, text(label))));
        source.value = binding?.source ?? '';
        const index = document.createElement('input');
        index.type = 'number';
        index.min = '1';
        index.max = '128';
        index.value = String((binding?.index ?? 0) + 1);
        index.disabled = !source.value;
        index.setAttribute('aria-label', `${name} · ${text('referenceNumber')}`);
        source.addEventListener('change', () => { index.disabled = !source.value; });
        row.append(caption, source, index);
        group.append(row);
      }
      rows.append(group);
    }
  }

  function captureWorkflow() {
    const current = workflows.find((model) => model.id === workflowId);
    if (!current) return;
    current.name = val('workflow-name').trim();
    current.outputs = [...get('workflow-output').selectedOptions].map((item) => item.value);
    current.bindings = [...get('workflow-bindings').querySelectorAll('select[data-binding-node]')].filter((select) => select.value)
      .map((select) => ({ node: select.dataset.bindingNode, input: select.dataset.bindingInput, source: select.value,
        index: Number(select.nextElementSibling.value) - 1 }));
  }

  async function refresh() { profiles = await call('providers.list'); onChange?.(); }

  get('account').addEventListener('change', () => load(val('account')));
  get('openai-preset').addEventListener('click', () => {
    if (editing || pending) return;
    get('name').value = 'OpenAI Images';
    get('kind').value = 'json-api';
    get('category').value = 'image';
    get('url').value = 'https://api.openai.com/';
    get('header').value = 'Authorization';
    get('submit-path').value = 'v1/images/generations';
    get('template').value = JSON.stringify({ model: '{{model}}', prompt: '{{prompt}}', n: '{{count}}', output_format: 'png' }, null, 2);
    get('result-path').value = '/data';
    get('extension').value = '.png';
    get('result-data').value = 'b64_json';
    get('models-path').value = 'v1/models';
    get('model-list').value = '/data';
    renderMode();
  });
  get('kind').addEventListener('change', () => {
    renderMode();
    if (val('kind') === 'comfy-v2') {
      if (!val('url')) get('url').value = 'https://cloud.comfy.org/';
      get('header').value = 'Authorization';
    }
  });
  get('managed').addEventListener('change', () => { get('managed-fields').hidden = !get('managed').checked; });
  get('workflow').addEventListener('change', () => {
    captureWorkflow();
    renderWorkflows(val('workflow') || null);
  });
  get('add-flow').addEventListener('click', () => {
    captureWorkflow();
    get('import-flow').click();
  });
  get('remove-flow').addEventListener('click', () => {
    workflows = workflows.filter((model) => model.id !== workflowId);
    renderWorkflows(workflows[0]?.id);
  });
  get('import-flow').addEventListener('change', () => void io(async () => {
    captureWorkflow();
    const files = [...get('import-flow').files];
    get('import-flow').value = '';
    const imported = [];
    for (const file of files) {
      if (file.size > 300000) throw new Error(text('invalidWorkflow'));
      const workflow = await file.text();
      const entries = nodeValues(workflow);
      if (!entries.length || !entries.every(([, node]) => typeof node?.class_type === 'string' && node.inputs && typeof node.inputs === 'object'))
        throw new Error(text('invalidWorkflow'));
      imported.push({ id: crypto.randomUUID(), name: file.name.replace(/\.json$/i, '').slice(0, 160), workflow, bindings: [], outputs: [] });
    }
    if (!imported.length) return;
    workflows.push(...imported);
    renderWorkflows(imported[0].id);
  }));
  get('browse-flows').addEventListener('click', () => void io(async () => {
    if (editing?.kind !== 'comfyui') return;
    const files = await call('providers.workflowFiles', { id: editing.id });
    get('remote-flow-list').replaceChildren(...files.map((file) => option(file, file)));
    get('select-flows').hidden = !files.length;
    feedback(files.length ? '' : text('noRemoteWorkflows'));
  }));
  get('use-flows').addEventListener('click', () => void io(async () => {
    if (editing?.kind !== 'comfyui') return;
    captureWorkflow();
    const names = [...get('remote-flow-list').selectedOptions].map((entry) => entry.value);
    const imported = [];
    for (const file of names) {
      const { name, graph } = await call('providers.readWorkflow', { id: editing.id, file });
      imported.push({ id: crypto.randomUUID(), name, workflow: graph, bindings: [], outputs: [] });
    }
    if (!imported.length) return;
    workflows.push(...imported);
    renderWorkflows(imported[0].id);
    get('select-flows').hidden = true;
  }));

  get('form').addEventListener('submit', (event) => {
    event.preventDefault();
    void io(async () => {
      captureWorkflow();
      const apiMode = val('kind') === 'json-api';
      const models = apiMode ? val('models').split('\n').map((line) => line.trim()).filter(Boolean).map((entry) => {
        const [id, name] = entry.split('|', 2).map((part) => part.trim());
        return { id, name: name || id };
      }) : workflows;
      const api = apiMode ? Object.fromEntries(Object.entries(mappingFields).map(([property, id]) =>
        [property, ['submitPath', 'requestTemplate', 'resultPath', 'resultExtension'].includes(property) ? val(id).trim() : val(id).trim() || null])) : null;
      if (apiMode) {
        api.lowBalanceThreshold = val('balance-low') === '' ? null : Number(val('balance-low'));
        const prices = new Map();
        for (const line of val('prices').split('\n').map((line) => line.trim()).filter(Boolean)) {
          const [model, currency, amount, version, source] = line.split('|', 5).map((part) => part.trim());
          if (!models.some((item) => item.id === model) || !currency || !amount || !Number.isFinite(Number(amount)) || !version || !source || prices.has(model))
            throw new Error(text('invalidPrices'));
          prices.set(model, { currency, perOutput: Number(amount), version, source });
        }
        for (const model of models) if (prices.has(model.id)) model.price = prices.get(model.id);
      }
      const managed = val('kind') === 'comfyui' && get('managed').checked ? {
        pythonPath: val('python').trim(), entryPoint: val('main').trim(), packagesDirectory: val('packages').trim() || null,
        modelsConfig: val('models-config').trim() || null, idleSeconds: Number(val('idle')),
        startOnDemand: get('autostart').checked, cpu: get('cpu').checked, offline: get('offline').checked,
      } : null;
      const profile = { id: editing?.id ?? empty, revision: editing?.revision ?? empty,
        name: val('name').trim(), kind: val('kind'), category: val('category'), endpoint: val('url').trim(),
        header: val('header').trim() || null, hasCredential: editing?.hasCredential ?? false, models, api, managed };
      const entered = val('credential');
      const bearer = val('kind') === 'comfy-v2' || (/^https:\/\/api\.openai\.com\/?$/i.test(profile.endpoint) && profile.header === 'Authorization');
      const credential = entered && bearer && !entered.startsWith('Bearer ') ? `Bearer ${entered}` : entered || null;
      get('credential').value = '';
      const saved = await call('providers.save', { profile, credential, clearCredential: get('clear-secret').checked });
      await refresh();
      renderProfiles(saved.id);
      load(saved.id);
      feedback(text('providerSaved'));
    });
  });

  get('check').addEventListener('click', () => void io(async () => {
    if (!editing) return;
    feedback(text('checkingProvider'));
    const result = await call('providers.diagnose', { id: editing.id });
    discovered = editing.endpoint === 'https://api.openai.com/' && editing.api?.submitPath === 'v1/images/generations'
      ? result.models.filter((model) => model.id.startsWith('gpt-image-')) : result.models;
    get('use-models').hidden = !discovered.length;
    const balance = result.balance;
    const observed = balance ? `${text(balance.low ? 'lowBalance' : 'balance')} ${balance.amount} ${balance.currency} (${new Date(balance.observedAt).toLocaleString()})` : '';
    feedback([text('providerReachable'), result.version, discovered.length ? `${discovered.length} ${text('discoveredModels')}` : '', observed].filter(Boolean).join(' · '));
  }));

  for (const action of ['start', 'stop']) get(action).addEventListener('click', () => void io(async () => {
    if (!editing?.managed) return;
    feedback(text('checkingProvider'));
    const status = await call(`providers.${action}`, { id: editing.id });
    feedback(text(status.owned ? 'managedInstanceReady' : status.reachable ? 'externalInstanceReady' : 'managedStopped'));
  }));

  get('use-models').addEventListener('click', () => {
    const all = [...val('models').split('\n').filter(Boolean)];
    const existing = new Set(all.map((line) => line.split('|', 1)[0].trim()));
    all.push(...discovered.filter((model) => !existing.has(model.id)).map((model) => `${model.id} | ${model.name}`));
    get('models').value = all.join('\n');
    get('use-models').hidden = true;
  });

  get('remove').addEventListener('click', () => void io(async () => {
    if (!editing) return;
    if (!confirmingDelete) {
      confirmingDelete = true;
      get('remove').textContent = text('confirmRemoveProvider');
      feedback(text('deleteProviderHint'));
      return;
    }
    await call('providers.delete', { id: editing.id });
    await refresh();
    renderProfiles();
    load('');
    feedback(text('providerDeleted'));
  }));
  byId('providers-dialog').addEventListener('close', () => { get('credential').value = ''; });

  return {
    refresh,
    canRun: (binding) => !binding || profiles.some((profile) => profile.id === binding.id && profile.revision === binding.revision),
    available: (category) => profiles.filter((profile) => profile.category === category),
    open: async () => { await refresh(); renderProfiles(); load(''); openDialog('providers-dialog'); },
  };
}

export function renderWorkflowParameters(container, model, overrides = null) {
  container.replaceChildren();
  container.hidden = !model?.workflow;
  if (container.hidden) return;
  const saved = JSON.parse(overrides ?? '{}');
  for (const [nodeId, node] of nodeValues(model.workflow)) {
    const fields = Object.entries(node.inputs ?? {}).filter(([key, value]) => ['number', 'string', 'boolean'].includes(typeof value) &&
      !credentialField(key) && !model.bindings?.some((binding) => binding.node === nodeId && binding.input === key));
    if (!fields.length) continue;
    const group = document.createElement('details');
    const summary = document.createElement('summary');
    summary.textContent = `#${nodeId} · ${node.class_type}`;
    group.append(summary);
    for (const [name, value] of fields) {
      const row = document.createElement('label');
      row.textContent = name;
      const input = document.createElement('input');
      input.dataset.parameterNode = nodeId;
      input.dataset.parameterName = name;
      input.dataset.parameterOriginal = JSON.stringify(value);
      input.type = typeof value === 'number' ? 'number' : typeof value === 'boolean' ? 'checkbox' : 'text';
      if (input.type === 'number') input.step = 'any';
      if (input.type === 'checkbox') input.checked = saved[nodeId]?.[name] ?? value;
      else input.value = saved[nodeId]?.[name] ?? value;
      row.append(input);
      group.append(row);
    }
    container.append(group);
  }
}

export function workflowParameters(container) {
  const changes = Object.create(null);
  for (const input of container.querySelectorAll('[data-parameter-node]')) {
    const { parameterNode: node, parameterName: name, parameterOriginal: original } = input.dataset;
    const value = input.type === 'checkbox' ? input.checked : input.type === 'number' ? input.valueAsNumber : input.value;
    if (Number.isNaN(value)) throw new Error(`Invalid workflow parameter: ${name}`);
    if (JSON.stringify(value) !== original) (changes[node] ??= Object.create(null))[name] = value;
  }
  return Object.keys(changes).length ? JSON.stringify(changes) : null;
}
