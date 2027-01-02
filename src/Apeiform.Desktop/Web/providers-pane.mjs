import {
  analyzeWorkflow, inspectWorkflowHealth, isBigIntegerField, parseWorkflowSafe,
  resolveWorkflowSlots, scanWorkflowRawIntegers, serializeWorkflowWithRawIntegers, workflowEndpoints,
} from './workflow-utils.mjs';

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
const openAiEndpoint = /^https:\/\/api\.openai\.com\/?$/i;
const openAiImages = (endpoint, submitPath) => openAiEndpoint.test(endpoint) && submitPath === 'v1/images/generations';
const tencentAi3dEndpoint = /^https:\/\/ai3d(?:\.[a-z0-9-]+)?\.tencentcloudapi\.com\/?$/i;
const tencentAi3d = (endpoint, submitPath) => tencentAi3dEndpoint.test(endpoint) || (submitPath || '').startsWith('SubmitHunyuan');

export const apiKeyPresets = {
  aliyun: {
    name: '阿里云百炼',
    url: 'https://dashscope.aliyuncs.com/compatible-mode/v1/',
    header: 'Authorization',
    submitPath: 'images/generations',
    modelsPath: 'models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: '.png',
    resultDataKey: 'b64_json',
    resultUrlKey: 'url',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      prompt: '{{prompt}}',
      image: '{{image}}',
      n: '{{count}}',
      size: '{{size|1024x1024}}',
    }, null, 2),
    models: 'wan2.7-image | 万相 2.7\nwan2.6-t2i | 万相 2.6',
  },
  qwen: {
    name: '通义千问图像',
    url: 'https://dashscope.aliyuncs.com/compatible-mode/v1/',
    header: 'Authorization',
    submitPath: 'images/generations',
    modelsPath: 'models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: '.png',
    resultDataKey: 'b64_json',
    resultUrlKey: 'url',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      prompt: '{{prompt}}',
      image: '{{image}}',
      n: '{{count}}',
      size: '{{size|1024x1024}}',
    }, null, 2),
    models: 'qwen-image-3.0 | 千问图像 3.0\nqwen-image-2.1-pro | 千问图像 2.1 Pro',
  },
  bytedance: {
    name: '火山方舟',
    url: 'https://ark.cn-beijing.volces.com/api/v3/',
    header: 'Authorization',
    submitPath: 'images/generations',
    modelsPath: 'models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: '.jpeg',
    resultDataKey: 'b64_json',
    resultUrlKey: 'url',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      prompt: '{{prompt}}',
      image: '{{image}}',
      size: '{{size|1K}}',
      response_format: 'b64_json',
      output_format: '{{outputFormat|jpeg}}',
      watermark: '{{watermark|false}}',
    }, null, 2),
    models: 'doubao-seedream-5-5-261028 | Seedream 5.5\ndoubao-seedream-5-0-flash-260915 | Seedream 5.0 Flash',
  },
  openai: {
    name: 'OpenAI Images',
    url: 'https://api.openai.com/',
    header: 'Authorization',
    submitPath: 'v1/images/generations',
    modelsPath: 'v1/models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: '.png',
    resultDataKey: 'b64_json',
    resultUrlKey: 'url',
    currency: 'USD',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      prompt: '{{prompt}}',
      image: '{{image}}',
      n: '{{count}}',
      size: '{{size|1024x1024}}',
      quality: '{{quality}}',
      output_format: '{{outputFormat|png}}',
    }, null, 2),
    models: 'gpt-image-1 | GPT Image 1',
  },
  google: {
    name: 'Google AI Studio',
    url: 'https://generativelanguage.googleapis.com/v1beta/openai/',
    header: 'Authorization',
    submitPath: 'images/generations',
    modelsPath: 'models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: '.png',
    resultDataKey: 'b64_json',
    resultUrlKey: 'url',
    currency: 'USD',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      prompt: '{{prompt}}',
      image: '{{image}}',
      n: '{{count}}',
      response_format: 'b64_json',
    }, null, 2),
    models: 'gemini-2.5-flash-image | Gemini 2.5 Flash Image\ngemini-3-pro-image-preview | Gemini 3 Pro Image',
  },
};

export const modelApiKeyPresets = {
  tripo: {
    name: 'Tripo3D',
    url: 'https://api.tripo3d.ai/v2/openapi/',
    header: 'Authorization',
    submitPath: 'task',
    modelsPath: null,
    modelListPath: null,
    jobIdPath: '/data/task_id',
    statusPath: 'task/{jobId}',
    statePath: '/data/status',
    successState: 'success',
    failureState: 'failed',
    resultPath: '/data/output',
    resultExtension: '.glb',
    resultDataKey: '',
    resultUrlKey: 'pbr_model,model,base_model,rigged_model',
    balancePath: 'user/balance',
    balanceValuePath: '/data/balance',
    currency: 'PTS',
    requestTemplate: JSON.stringify({
      type: '{{taskType|text_to_model}}',
      prompt: '{{prompt}}',
      model_version: '{{model}}',
      texture: '{{texture|true}}',
      face_limit: '{{faceLimit}}',
    }, null, 2),
    models: 'v3.0-20250812 | Tripo v3.0 (H3.0)\nv2.5-20250123 | Tripo v2.5\nv2.0-20240919 | Tripo v2.0\nTurbo-v1.0-20250506 | Tripo Turbo v1.0',
  },
  tripo_cn: {
    name: 'Tripo3D 国内版',
    url: 'https://api.tripo3d.com/v2/openapi/',
    header: 'Authorization',
    submitPath: 'task',
    modelsPath: null,
    modelListPath: null,
    jobIdPath: '/data/task_id',
    statusPath: 'task/{jobId}',
    statePath: '/data/status',
    successState: 'success',
    failureState: 'failed',
    resultPath: '/data/output',
    resultExtension: '.glb',
    resultDataKey: '',
    resultUrlKey: 'pbr_model,model,base_model,rigged_model',
    balancePath: 'user/balance',
    balanceValuePath: '/data/balance',
    currency: 'PTS',
    requestTemplate: JSON.stringify({
      type: '{{taskType|text_to_model}}',
      prompt: '{{prompt}}',
      model_version: '{{model}}',
      texture: '{{texture|true}}',
      face_limit: '{{faceLimit}}',
    }, null, 2),
    models: 'v3.0-20250812 | Tripo v3.0 (H3.0)\nv2.5-20250123 | Tripo v2.5\nv2.0-20240919 | Tripo v2.0\nTurbo-v1.0-20250506 | Tripo Turbo v1.0',
  },
  tencent_hy: {
    name: '腾讯 HY（混元 3D）',
    url: 'https://ai3d.tencentcloudapi.com/',
    header: 'X-TC-Credential',
    submitPath: 'SubmitHunyuanTo3DProJob',
    modelsPath: null,
    modelListPath: null,
    jobIdPath: '/Response/JobId',
    statusPath: 'QueryHunyuanTo3DProJob/{jobId}',
    statePath: '/Response/Status',
    successState: 'DONE',
    failureState: 'FAIL',
    resultPath: '/Response/ResultFile3Ds',
    resultExtension: '.glb',
    resultDataKey: '',
    resultUrlKey: 'Url',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      Model: '{{model}}',
      Prompt: '{{prompt}}',
      EnablePBR: '{{texture|true}}',
      FaceCount: '{{faceLimit}}',
      ResultFormat: '{{targetFormat|GLB}}',
    }, null, 2),
    models: 'hunyuan-3d-pro-3.1 | 混元 3D Pro 3.1\nhunyuan-3d-pro-3.0 | 混元 3D Pro 3.0\nhunyuan-3d-rapid | 混元 3D 极速版 (Rapid)',
  },
  meshy: {
    name: 'Meshy 3D',
    url: 'https://api.meshy.ai/openapi/v2/',
    header: 'Authorization',
    submitPath: 'text-to-3d',
    modelsPath: null,
    modelListPath: null,
    jobIdPath: '/result',
    statusPath: 'text-to-3d/{jobId}',
    statePath: '/status',
    successState: 'SUCCEEDED',
    failureState: 'FAILED',
    resultPath: '/model_urls',
    resultExtension: '.glb',
    resultDataKey: '',
    resultUrlKey: 'glb',
    currency: 'USD',
    requestTemplate: JSON.stringify({
      mode: 'preview',
      prompt: '{{prompt}}',
      art_style: 'realistic',
      topology: '{{topology|triangle}}',
      target_polycount: '{{faceLimit|30000}}',
    }, null, 2),
    models: 'meshy-5 | Meshy 5\nmeshy-4 | Meshy 4',
  },
};

export const videoApiKeyPresets = {
  bytedance_video: {
    name: 'Volcengine Seedance Video',
    url: 'https://ark.cn-beijing.volces.com/api/v3/',
    header: 'Authorization',
    submitPath: 'contents/generations/tasks',
    modelsPath: '',
    modelListPath: '',
    resultPath: '/content/video_url',
    resultExtension: '.mp4',
    resultDataKey: '',
    resultUrlKey: '',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      task_type: '{{taskType|text_to_video}}',
      prompt: '{{prompt}}',
      duration: '{{duration|5}}',
      resolution: '{{resolution|720p}}',
      ratio: '{{aspectRatio|16:9}}',
      generate_audio: '{{withAudio|false}}',
      first_frame: '{{firstFrame?}}',
      last_frame: '{{lastFrame?}}',
      video: '{{video?}}',
      mask: '{{mask?}}',
      audio: '{{audio?}}',
    }, null, 2),
    models: 'doubao-seedance-1-0-pro-250528 | Seedance 1.0 Pro\ndoubao-seedance-1-0-lite-t2v-250428 | Seedance 1.0 Lite T2V\ndoubao-seedance-1-0-lite-i2v-250428 | Seedance 1.0 Lite I2V',
  },
  aliyun_video: {
    name: 'Alibaba Wanx Video',
    url: 'https://dashscope.aliyuncs.com/api/v1/',
    header: 'Authorization',
    submitPath: 'services/aigc/video-generation/video-synthesis',
    modelsPath: '',
    modelListPath: '',
    resultPath: '/output/video_url',
    resultExtension: '.mp4',
    resultDataKey: '',
    resultUrlKey: '',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      task_type: '{{taskType|text_to_video}}',
      input: {
        prompt: '{{prompt}}',
        first_frame_url: '{{firstFrame?}}',
        last_frame_url: '{{lastFrame?}}',
        audio_url: '{{audio?}}',
      },
      parameters: {
        duration: '{{duration|5}}',
        resolution: '{{resolution|720p}}',
        audio: '{{withAudio|true}}',
      },
    }, null, 2),
    models: 'wan2.1-t2v-turbo | Wan 2.1 T2V Turbo\nwan2.1-i2v-turbo | Wan 2.1 I2V Turbo\nwan2.1-kf2v-plus | Wan 2.1 KF2V Plus',
  },
  kling: {
    name: 'Kling AI Video',
    url: 'https://api.klingai.com/v1/',
    header: 'Authorization',
    submitPath: 'videos/generations',
    modelsPath: '',
    modelListPath: '',
    resultPath: '/data/task_result/videos/0',
    resultExtension: '.mp4',
    resultDataKey: '',
    resultUrlKey: 'url',
    currency: 'CNY',
    requestTemplate: JSON.stringify({
      model_name: '{{model}}',
      task_type: '{{taskType|text_to_video}}',
      prompt: '{{prompt}}',
      duration: '{{duration|5}}',
      aspect_ratio: '{{aspectRatio|16:9}}',
      mode: '{{resolution|1080p}}',
      image: '{{firstFrame?}}',
      image_tail: '{{lastFrame?}}',
      video: '{{video?}}',
      mask: '{{mask?}}',
    }, null, 2),
    models: 'kling-v2-master | Kling v2 Master\nkling-v1-6 | Kling v1.6',
  },
  runway_custom: {
    name: 'Custom Video Gateway',
    url: '',
    header: 'Authorization',
    submitPath: 'videos/generations',
    modelsPath: 'models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: '.mp4',
    resultDataKey: 'base64',
    resultUrlKey: 'url',
    currency: 'USD',
    requestTemplate: JSON.stringify({
      model: '{{model}}',
      task_type: '{{taskType|text_to_video}}',
      prompt: '{{prompt}}',
      duration: '{{duration|5}}',
      resolution: '{{resolution|720p}}',
      aspect_ratio: '{{aspectRatio|16:9}}',
      fps: '{{fps|24}}',
      with_audio: '{{withAudio|false}}',
      motion_strength: '{{motionStrength|0.5}}',
      extend_direction: '{{extendDirection|forward}}',
      extend_seconds: '{{extendSeconds|5}}',
      extend_segments: '{{extendSegments|1}}',
      upscale_scale: '{{upscaleScale|2}}',
      target_fps: '{{targetFps|60}}',
      first_frame: '{{firstFrame?}}',
      last_frame: '{{lastFrame?}}',
      video: '{{video?}}',
      audio: '{{audio?}}',
      mask: '{{mask?}}',
    }, null, 2),
    models: 'gen-4-turbo | Gen-4 Turbo\nsora-video | Sora Video',
  },
};

function defaultApiMapping(category) {
  const isImage = category === 'image';
  const isModel = category === 'model';
  return {
    header: 'Authorization',
    submitPath: isImage ? 'images/generations' : 'generations',
    modelsPath: 'models',
    modelListPath: '/data',
    resultPath: '/data',
    resultExtension: isModel ? '.glb' : category === 'video' ? '.mp4' : '.png',
    resultDataKey: isModel ? 'base64' : 'b64_json',
    resultUrlKey: 'url',
    currency: '',
    requestTemplate: JSON.stringify(isImage
      ? { model: '{{model}}', prompt: '{{prompt}}', image: '{{image}}', n: '{{count}}', size: '{{size|1024x1024}}', output_format: '{{outputFormat|png}}' }
      : isModel
        ? { model: '{{model}}', type: '{{taskType|text_to_model}}', prompt: '{{prompt}}', texture: '{{texture|true}}', format: '{{targetFormat|glb}}', topology: '{{topology}}', face_limit: '{{faceLimit}}' }
        : { model: '{{model}}', prompt: '{{prompt}}', n: '{{count}}' }, null, 2),
  };
}

const CREDIT_CURRENCIES = new Set(['PTS', 'CRD', 'CRT', 'CR', 'CREDITS']);
const CURRENCY_SYMBOLS = { CNY: '¥', RMB: '¥', USD: '$', EUR: '€', GBP: '£', JPY: '¥', KRW: '₩', HKD: 'HK$' };

export function formatProviderBalance(balance, profile, text) {
  if (!balance) return '';
  let endpointHost = '';
  try { endpointHost = new URL(profile?.endpoint || '').hostname.toLowerCase(); } catch {}
  const cur = String(balance.currency || profile?.api?.currency || '').trim().toUpperCase();
  const isCreditHost = ['tripo3d.ai', 'tripo3d.com', 'tripo3d.cn', 'meshy.ai'].some(
    (s) => endpointHost === s || endpointHost.endsWith(`.${s}`),
  );
  const isCredits = balance.balanceKind === 'credits' || CREDIT_CURRENCIES.has(cur) || isCreditHost;
  const num = Number(balance.amount ?? 0);
  if (isCredits) {
    const label = text(balance.low ? 'lowCreditsBalance' : 'creditsBalance');
    const unit = text('creditsUnit');
    const valStr = Number.isInteger(num) ? String(num) : num.toFixed(2).replace(/\.?0+$/, '');
    return `${label} ${valStr} ${unit}`;
  }
  const label = text(balance.low ? 'lowCurrencyBalance' : 'currencyBalance');
  const code = cur || 'USD';
  const sym = CURRENCY_SYMBOLS[code] ?? `${code} `;
  return `${label} ${sym}${num.toFixed(2)} ${code}`;
}

export function canRunProviderBinding(binding, profiles) {
  return Boolean(binding) && profiles.some((profile) =>
    profile.enabled !== false && profile.id === binding.id && profile.revision === binding.revision);
}

export function createProvidersPane({ byId, text, call, onChange, onBalanceChange }) {
  const providerDialog = byId('providers-inline-template');
  const inlineHost = byId('settings-providers-inline-host');
  if (providerDialog && inlineHost) {
    const source = providerDialog.content ?? providerDialog;
    const moved = [...source.children].filter((child) => !child.matches('.channel-header'));
    inlineHost.replaceChildren(...moved);
    providerDialog.remove();
  }
  let profiles = [], editing, pending = false, discovered = [];
  let pendingDelete = null, pendingDeleteTimer = null;
  let workflows = [], workflowId = null;
  let category = 'image', method = null, nameAuto = false;
  const balanceCache = new Map();
  const balancePending = new Map();
  const BALANCE_TTL_MS = 60000;

  function getBalanceState(providerId) {
    return providerId ? (balanceCache.get(providerId) ?? null) : null;
  }

  function ensureBalance(providerId, force = false) {
    if (!providerId) return Promise.resolve(null);
    const profile = profiles.find((p) => p.id === providerId);
    if (!profile || profile.kind !== 'json-api' || !profile.api?.balancePath) {
      balanceCache.set(providerId, { status: 'none', balance: null, fetchedAt: Date.now() });
      return Promise.resolve(null);
    }
    const cached = balanceCache.get(providerId);
    if (!force && cached && (cached.status === 'loading' || (Date.now() - (cached.fetchedAt || 0) < BALANCE_TTL_MS))) {
      return balancePending.get(providerId) ?? Promise.resolve(cached.balance ?? null);
    }
    if (balancePending.has(providerId)) return balancePending.get(providerId);
    balanceCache.set(providerId, { status: 'loading', balance: cached?.balance ?? null, fetchedAt: cached?.fetchedAt ?? 0 });
    onBalanceChange?.(providerId);
    const p = (async () => {
      try {
        const bal = await call('providers.balance', { id: providerId });
        balanceCache.set(providerId, { status: bal ? 'ok' : 'none', balance: bal ?? null, fetchedAt: Date.now() });
        return bal ?? null;
      } catch (err) {
        balanceCache.set(providerId, { status: 'error', balance: cached?.balance ?? null, error: err?.message || '', fetchedAt: Date.now() });
        return null;
      } finally {
        balancePending.delete(providerId);
        onBalanceChange?.(providerId);
      }
    })();
    balancePending.set(providerId, p);
    return p;
  }
  const get = (id) => byId(`provider-${id}`);
  const val = (id) => get(id).value;
  const categories = [...document.querySelectorAll('[data-channel-category]')];
  const methodLabel = { login: 'subscriptionChannel', api: 'apiKeyChannel', comfy: 'localWorkflowChannel' };
  const adapter = () => method === 'comfy' ? 'comfyui' : val('kind');
  const io = async (operation) => {
    if (pending) return;
    pending = true;
    for (const tab of categories) tab.disabled = true;
    get('back').disabled = true;
    get('form').setAttribute('aria-busy', 'true');
    try { await operation(); }
    catch (error) { feedback(error.message || text('genericError'), true); }
    finally {
      pending = false;
      for (const tab of categories) tab.disabled = false;
      get('back').disabled = false;
      get('form').removeAttribute('aria-busy');
    }
  };
  let feedbackTimer = null;
  let listFeedbackTimer = null;
  function renderFeedbackBox(box, message, tone, timerSetter) {
    if (!box) return;
    if (!message) {
      box.hidden = true;
      box.replaceChildren();
      return;
    }
    const resolvedTone = tone === true ? 'error' : tone === false ? 'success' : (tone || 'success');
    const displayText = resolvedTone === 'error' && !message.startsWith(text('settingsActionFailed'))
      ? `${text('settingsActionFailed')}：${message}`
      : message;
    box.hidden = false;
    box.classList.toggle('issue', resolvedTone === 'error');
    box.dataset.tone = resolvedTone;
    box.replaceChildren();
    const row = document.createElement('div');
    row.className = 'settings-feedback-row';
    const span = document.createElement('span');
    span.className = 'settings-action-result-text';
    span.textContent = displayText;
    const closeBtn = document.createElement('button');
    closeBtn.type = 'button';
    closeBtn.className = 'icon-button settings-feedback-close';
    closeBtn.textContent = '×';
    closeBtn.setAttribute('aria-label', text('close'));
    closeBtn.addEventListener('click', () => {
      box.hidden = true;
      box.replaceChildren();
    });
    row.append(span, closeBtn);
    box.append(row);
    if (resolvedTone === 'success') {
      timerSetter(setTimeout(() => {
        box.hidden = true;
        box.replaceChildren();
      }, 8000));
    }
  }

  function feedback(message, tone = 'success') {
    clearTimeout(feedbackTimer);
    renderFeedbackBox(get('feedback'), message, tone, (t) => { feedbackTimer = t; });
  }

  function setListFeedback(message, tone = 'success') {
    clearTimeout(listFeedbackTimer);
    renderFeedbackBox(get('list-feedback'), message, tone, (t) => { listFeedbackTimer = t; });
  }

  function clearFeedback() {
    clearTimeout(feedbackTimer);
    clearTimeout(listFeedbackTimer);
    const fb = get('feedback');
    if (fb) { fb.hidden = true; fb.replaceChildren(); }
    const lfb = get('list-feedback');
    if (lfb) { lfb.hidden = true; lfb.replaceChildren(); }
    const loginFb = get('login-feedback');
    if (loginFb) { loginFb.hidden = true; loginFb.textContent = ''; }
  }

  function clearPendingDelete() {
    if (pendingDeleteTimer) clearTimeout(pendingDeleteTimer);
    pendingDeleteTimer = null;
    if (pendingDelete) {
      if (pendingDelete.button.isConnected) pendingDelete.button.textContent = text('removeProvider');
      pendingDelete.cancel?.remove();
      pendingDelete = null;
    }
  }

  function armDelete(profileId, button, confirm) {
    if (pendingDelete?.profileId === profileId) {
      clearPendingDelete();
      void confirm();
      return;
    }
    clearPendingDelete();
    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.className = 'quiet settings-sm-btn provider-delete-cancel';
    cancel.textContent = text('cancel');
    cancel.addEventListener('click', () => {
      clearPendingDelete();
      if (get('overview') && !get('overview').hidden) renderProfiles();
    });
    button.textContent = text('confirmRemoveProvider');
    button.insertAdjacentElement('afterend', cancel);
    pendingDelete = { profileId, button, cancel };
    pendingDeleteTimer = setTimeout(() => {
      clearPendingDelete();
      if (get('overview') && !get('overview').hidden) renderProfiles();
    }, 8000);
  }

  function renderProfiles() {
    const rows = profiles.filter((profile) => profile.category === category).map((profile) => {
      const item = document.createElement('li');
      item.className = 'settings-provider-row';
      const info = document.createElement('div');
      info.className = 'settings-provider-info';
      const button = document.createElement('button');
      const title = document.createElement('strong');
      const description = document.createElement('span');
      button.type = 'button';
      button.className = 'channel-entry secondary';
      button.dataset.profileId = profile.id;
      title.textContent = profile.name;
      description.textContent = text(profile.kind === 'comfyui' ? 'localWorkflowChannel' :
        profile.kind === 'comfy-v2' ? 'comfyCloudTrial' : 'apiKeyChannel');
      button.append(title, description);
      button.addEventListener('click', () => showEditor(profile.kind === 'comfyui' ? 'comfy' : 'api', profile.id));
      info.append(button);
      if (profile.enabled === false) {
        const badge = document.createElement('span');
        badge.className = 'agent-status-pill';
        badge.dataset.status = 'muted';
        badge.textContent = text('providerDisabledBadge');
        info.append(badge);
      }
      const actions = document.createElement('div');
      actions.className = 'settings-provider-actions';
      const edit = document.createElement('button');
      edit.type = 'button';
      edit.className = 'secondary settings-sm-btn';
      edit.textContent = text('editNode');
      edit.addEventListener('click', () => showEditor(profile.kind === 'comfyui' ? 'comfy' : 'api', profile.id));
      const toggle = document.createElement('button');
      toggle.type = 'button';
      toggle.className = 'secondary settings-sm-btn';
      toggle.textContent = profile.enabled === false ? text('settingsChEnableToggle') : text('providerDisableBtn');
      toggle.addEventListener('click', () => void toggleProvider(profile));
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'secondary settings-sm-btn settings-ch-remove-btn';
      remove.textContent = text('removeProvider');
      remove.addEventListener('click', () => armDelete(profile.id, remove, () => deleteProvider(profile)));
      actions.append(edit, toggle, remove);
      item.append(info, actions);
      return item;
    });
    get('list').replaceChildren(...rows);
    get('empty').hidden = !!rows.length;
  }

  async function toggleProvider(profile) {
    await io(async () => {
      try {
        await call('providers.save', {
          profile: { ...profile, enabled: profile.enabled === false },
          credential: null,
          clearCredential: false,
        });
        await refresh();
        showOverview(text('settingsActionOk'));
      } catch (error) {
        showOverview(`${text('settingsActionFailed')}：${error.message || text('genericError')}`);
      }
    });
  }

  async function deleteProvider(profile) {
    await io(async () => {
      try {
        await call('providers.delete', { id: profile.id });
        await refresh();
        showOverview(text('settingsActionOk'));
      } catch (error) {
        showOverview(`${text('settingsActionFailed')}：${error.message || text('genericError')}`);
      }
    });
  }

  function showMethods(visible) {
    get('methods').hidden = !visible;
    get('add').setAttribute('aria-expanded', String(visible));
  }

  function showOverview(message = '') {
    clearPendingDelete();
    method = null;
    editing = null;
    get('credential').value = '';
    get('form').hidden = true;
    get('subscriptions').hidden = true;
    get('back').hidden = true;
    get('overview').hidden = false;
    showMethods(false);
    for (const tab of categories) tab.setAttribute('aria-pressed', String(tab.dataset.channelCategory === category));
    setListFeedback(message, message && message.startsWith(text('settingsActionFailed')) ? 'error' : 'success');
    renderProfiles();
  }

  function showEditor(mode, id) {
    if (pending) return;
    clearPendingDelete();
    method = mode;
    get('overview').hidden = true;
    get('back').hidden = false;
    get('form').hidden = mode === 'login';
    get('subscriptions').hidden = mode !== 'login';
    if (mode === 'login') {
      get('chatgpt-hint').textContent = text(category === 'image' ? 'chatgptImageChannelHint' : 'chatgptOtherChannelHint');
      get('login-feedback').hidden = true;
      get('back').focus({ preventScroll: true });
      return;
    }
    load(id);
    if (!id && method === 'api') get('url').focus({ preventScroll: true });
    else get('name').focus({ preventScroll: true });
    if (!id && method === 'comfy') void detectLocalComfy(true);
  }

  async function detectLocalComfy(silent = false) {
    try {
      const info = await call('providers.detectComfy');
      if (method !== 'comfy') return;
      if (!val('url').trim() || val('url').trim() === 'http://127.0.0.1:8188/') get('url').value = info.endpoint || 'http://127.0.0.1:8188/';
      if (!val('name').trim()) get('name').value = '本地 ComfyUI';
      if (info.pythonPath) get('python').value = info.pythonPath;
      if (info.entryPoint) get('main').value = info.entryPoint;
      if (info.packagesDirectory) get('packages').value = info.packagesDirectory;
      if (info.modelsConfig) get('models-config').value = info.modelsConfig;
      get('idle').value = info.idleSeconds ?? 300;
      get('autostart').checked = info.startOnDemand ?? true;
      get('cpu').checked = !!info.cpu;
      get('offline').checked = !!info.offline;
      if (info.pythonPath && info.entryPoint) {
        get('managed').checked = true;
        get('managed-fields').hidden = false;
      }
      if (!silent) feedback(text(info.pythonPath && info.entryPoint ? 'managedInstanceReady' : 'providerReachable'));
    } catch (error) {
      if (!silent) feedback(error.message || text('genericError'), true);
    }
  }

  async function syncWorkflowSchema(model, silent = false) {
    if (!model?.workflow || adapter() !== 'comfyui') return;
    const classTypes = [...new Set(nodeValues(model.workflow).map(([, n]) => n?.class_type).filter(Boolean))];
    if (!classTypes.length) return;
    try {
      const schema = await call('providers.nodeInfo', {
        id: editing?.id ?? null,
        endpoint: val('url').trim() || null,
        classTypes,
      });
      if (schema && Object.keys(schema).length) {
        model.schema = { ...(model.schema ?? {}), ...schema };
        if (model.id === workflowId) renderWorkflows(model.id);
        if (!silent) feedback(text('workflowSchemaSynced'));
      } else if (!silent) {
        feedback(text('providerNoDiscoveredModels'));
      }
    } catch (error) {
      if (!silent) feedback(error.message || text('genericError'), true);
    }
  }

  function applyApiDefaults(presetKey = 'custom', { focusCredential = false } = {}) {
    const presetMap = category === 'model' ? modelApiKeyPresets : category === 'video' ? videoApiKeyPresets : apiKeyPresets;
    const preset = presetKey === 'custom' ? null : presetMap[presetKey];
    const defaults = preset ?? defaultApiMapping(category);
    nameAuto = !preset;
    get('name').value = preset?.name ?? '';
    get('kind').value = 'json-api';
    get('url').value = preset?.url ?? '';
    get('header').value = defaults.header;
    get('submit-path').value = defaults.submitPath;
    get('template').value = defaults.requestTemplate;
    get('result-path').value = defaults.resultPath;
    get('extension').value = defaults.resultExtension;
    get('result-data').value = defaults.resultDataKey;
    get('result-url').value = defaults.resultUrlKey;
    get('models-path').value = defaults.modelsPath ?? '';
    get('model-list').value = defaults.modelListPath ?? '';
    get('job-id').value = preset?.jobIdPath ?? '';
    get('status-path').value = preset?.statusPath ?? '';
    get('state-path').value = preset?.statePath ?? '';
    get('success').value = preset?.successState ?? '';
    get('failure').value = preset?.failureState ?? '';
    get('currency').value = defaults.currency ?? '';
    get('balance-path').value = defaults.balancePath ?? '';
    get('balance-value').value = defaults.balanceValuePath ?? '';
    get('models').value = preset?.models ?? '';
    get('custom').open = false;
    get('auth').open = false;
    get('model-config').open = true;
    discovered = [];
    get('discovered-panel').hidden = true;
    renderMode();
    if (focusCredential) get('credential').focus();
  }

  function load(id) {
    editing = profiles.find((profile) => profile.id === id && profile.category === category);
    clearPendingDelete();
    nameAuto = !editing;
    get('remove').textContent = text('removeProvider');
    get('remove').hidden = !editing;
    get('editor-title').textContent = text(methodLabel[method]);
    get('preset').value = 'custom';
    get('check').disabled = !editing;
    get('clear-label').hidden = !editing?.hasCredential;
    get('clear-secret').checked = false;
    get('credential').value = '';
    const keyMode = method === 'api';
    const keySlot = get('key-slot');
    keySlot.hidden = !keyMode;
    if (keyMode) keySlot.append(get('credential-field'));
    else get('auth-fields').prepend(get('credential-field'));
    get('credential-label').textContent = text(keyMode ? 'apiKeyLabel' : 'credential');
    get('clear-text').textContent = text(keyMode ? 'clearApiKey' : 'clearCredential');
    get('credential').placeholder = text(editing?.hasCredential ? 'credentialStored' : keyMode ? 'pasteApiKey' : 'enterCredential');
    get('name').value = editing?.name ?? '';
    get('kind').value = editing?.kind === 'comfy-v2' ? 'comfy-v2' : 'json-api';
    get('kind').disabled = !!editing;
    get('api-kind').hidden = method !== 'api';
    get('url').value = editing?.endpoint ?? (method === 'comfy' ? 'http://127.0.0.1:8188/' : '');
    get('url').placeholder = method === 'comfy' ? 'http://127.0.0.1:8188/' : 'https://';
    get('auth').open = false;
    get('custom').open = false;
    get('model-config').open = keyMode;
    get('header').value = editing?.header ?? (keyMode ? 'Authorization' : '');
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
    if (!editing && keyMode) applyApiDefaults('custom');
    discovered = [];
    get('discovered-panel').hidden = true;
    get('discovered-filter').value = '';
    get('discovered-list').replaceChildren();
    get('use-models').hidden = true;
    workflows = ['comfyui', 'comfy-v2'].includes(editing?.kind) ? structuredClone(editing.models) : [];
    renderWorkflows(workflows[0]?.id);
    renderMode();
    feedback('');
  }

  function renderMode() {
    const kind = adapter();
    const isPresetCat = category === 'image' || category === 'model' || category === 'video';
    get('preset-field').hidden = !!editing || method !== 'api' || !isPresetCat || kind !== 'json-api';
    if (!get('preset-field').hidden) {
      const sel = get('preset');
      const items = category === 'model'
        ? [['custom', text('presetCustom')], ['tripo', 'Tripo3D'], ['tripo_cn', text('presetTripoCn')], ['tencent_hy', text('presetTencentHy')], ['meshy', 'Meshy 3D']]
        : category === 'video'
          ? [['custom', text('presetCustom')], ['bytedance_video', text('presetBytedanceVideo')], ['aliyun_video', text('presetAliyunVideo')], ['kling', text('presetKling')], ['runway_custom', text('presetRunwayCustom')]]
          : [['custom', text('presetCustom')], ['aliyun', text('presetAliyun')], ['qwen', text('presetQwen')],
             ['bytedance', text('presetBytedance')], ['openai', text('presetOpenai')], ['google', text('presetGoogle')]];
      if (sel.options.length !== items.length || items.some(([id], idx) => sel.options[idx].value !== id)) {
        sel.replaceChildren(...items.map(([id, label]) => option(id, label)));
      }
    }
    get('comfy').hidden = kind === 'json-api';
    get('custom').hidden = kind !== 'json-api';
    get('model-config').hidden = kind !== 'json-api';
    get('managed-section').hidden = kind !== 'comfyui';
    get('register-hint').hidden = kind !== 'comfyui';
    get('browse-flows').hidden = editing?.kind !== 'comfyui';
    get('select-flows').hidden = true;
    updateOpenAiHelp();
  }

  function updateOpenAiHelp() {
    const isApi = adapter() === 'json-api';
    const ep = val('url').trim();
    const sp = val('submit-path').trim();
    get('openai-help').hidden = !isApi || !openAiImages(ep, sp);
    get('tencent-help').hidden = !isApi || !tencentAi3d(ep, sp);
  }

  function renderWorkflowEndpoints(current, analysis) {
    const listEl = get('workflow-endpoints');
    const candSelect = get('workflow-output');
    listEl.replaceChildren();
    candSelect.replaceChildren();
    if (!current?.workflow) return;
    const endpoints = workflowEndpoints(current);
    const chosenIds = new Set(endpoints.map((ep) => ep.node));
    for (const [nodeId, node] of analysis.entries) {
      if (node.class_type === 'PreviewImage' || chosenIds.has(nodeId)) continue;
      candSelect.append(option(nodeId, `#${nodeId} · ${node.class_type}`));
    }
    get('add-endpoint').disabled = !candSelect.options.length;

    endpoints.forEach((ep, idx) => {
      const node = analysis.graph[ep.node];
      const row = document.createElement('div');
      row.className = 'workflow-endpoint-row';
      row.dataset.endpointNode = ep.node;
      const badge = document.createElement('span');
      badge.textContent = `#${ep.node} · ${node?.class_type ?? '?'}`;

      const labelInput = document.createElement('input');
      labelInput.type = 'text';
      labelInput.maxLength = 120;
      labelInput.value = ep.label ?? '';
      labelInput.placeholder = text('wfEndpointLabel');
      labelInput.setAttribute('aria-label', `${ep.node} ${text('wfEndpointLabel')}`);

      const countInput = document.createElement('input');
      countInput.type = 'number';
      countInput.min = '1';
      countInput.max = '8';
      countInput.step = '1';
      countInput.value = ep.expectedCount ?? '';
      countInput.placeholder = '1';
      countInput.title = text('wfEndpointCount');
      countInput.setAttribute('aria-label', `${ep.node} ${text('wfEndpointCount')}`);

      const makeBtn = (labelKey, disabled, onClick) => {
        const b = document.createElement('button');
        b.type = 'button';
        b.className = 'quiet workflow-reset-btn';
        b.textContent = text(labelKey);
        b.disabled = disabled;
        b.addEventListener('click', onClick);
        return b;
      };
      const upBtn = makeBtn('wfMoveUp', idx === 0, () => {
        captureWorkflow();
        const eps = workflowEndpoints(current);
        [eps[idx - 1], eps[idx]] = [eps[idx], eps[idx - 1]];
        current.outputEndpoints = eps.map((e) => ({ node: e.node, label: e.label || null, expectedCount: e.expectedCount || null }));
        current.outputs = eps.map((e) => e.node);
        renderWorkflowEndpoints(current, analyzeWorkflow(current.workflow));
      });
      const downBtn = makeBtn('wfMoveDown', idx === endpoints.length - 1, () => {
        captureWorkflow();
        const eps = workflowEndpoints(current);
        [eps[idx], eps[idx + 1]] = [eps[idx + 1], eps[idx]];
        current.outputEndpoints = eps.map((e) => ({ node: e.node, label: e.label || null, expectedCount: e.expectedCount || null }));
        current.outputs = eps.map((e) => e.node);
        renderWorkflowEndpoints(current, analyzeWorkflow(current.workflow));
      });
      const rmBtn = makeBtn('wfRemoveEndpoint', false, () => {
        captureWorkflow();
        const eps = workflowEndpoints(current).filter((_, i) => i !== idx);
        current.outputEndpoints = eps.map((e) => ({ node: e.node, label: e.label || null, expectedCount: e.expectedCount || null }));
        current.outputs = eps.map((e) => e.node);
        renderWorkflowEndpoints(current, analyzeWorkflow(current.workflow));
      });

      row.append(badge, labelInput, countInput, upBtn, downBtn, rmBtn);
      listEl.append(row);
    });
  }

  function renderWorkflows(id) {
    get('workflow').replaceChildren(option('', text('chooseWorkflow')),
      ...workflows.map((model) => option(model.id, model.name)));
    get('workflow').value = id ?? '';
    workflowId = id ?? null;
    const current = workflows.find((model) => model.id === workflowId);
    get('workflow-name').disabled = !current;
    get('remove-flow').disabled = !current;
    get('sync-schema').disabled = !current || adapter() !== 'comfyui';
    get('workflow-name').value = current?.name ?? '';
    get('workflow-output').replaceChildren();
    get('workflow-endpoints').replaceChildren();
    get('add-endpoint').disabled = true;
    const isLegacy = !!current && (!current.bindingVersion || current.bindingVersion < 2) && (current.bindings?.length ?? 0) > 0;
    get('legacy-binding-bar').hidden = !isLegacy;

    const rows = get('workflow-bindings');
    rows.replaceChildren();
    if (!current?.workflow) return;

    const analysis = analyzeWorkflow(current.workflow);
    renderWorkflowEndpoints(current, analysis);

    const ignoredSet = new Set(current.ignored ?? []);
    const pinnedSet = new Set(current.pinned ?? []);
    const defaultsOnlySet = new Set(current.defaultsOnly ?? []);
    const schema = current.schema ?? {};

    for (const [nodeId, node] of analysis.entries) {
      const nodeIgnored = ignoredSet.has(nodeId);
      const group = document.createElement('details');
      group.dataset.ignored = String(nodeIgnored);
      const summary = document.createElement('summary');
      const header = document.createElement('div');
      header.className = 'workflow-node-summary';
      const title = document.createElement('span');
      title.textContent = `#${nodeId} · ${node.class_type}`;
      const ignoreNodeLabel = document.createElement('label');
      ignoreNodeLabel.className = 'check-label';
      const ignoreNodeCheck = document.createElement('input');
      ignoreNodeCheck.type = 'checkbox';
      ignoreNodeCheck.dataset.ignoreNode = nodeId;
      ignoreNodeCheck.checked = nodeIgnored;
      ignoreNodeCheck.addEventListener('click', (event) => event.stopPropagation());
      ignoreNodeCheck.addEventListener('change', () => { group.dataset.ignored = String(ignoreNodeCheck.checked); });
      ignoreNodeLabel.append(ignoreNodeCheck, document.createTextNode(text('ignoreWorkflowNode')));
      header.append(title, ignoreNodeLabel);
      summary.append(header);
      group.append(summary);

      for (const [name, value] of Object.entries(node.inputs ?? {})) {
        if (credentialField(name)) continue;
        const fieldKey = `${nodeId}.${name}`;
        const linkInfo = analysis.links.get(fieldKey);
        if (linkInfo) {
          const row = document.createElement('div');
          row.className = 'provider-binding';
          const caption = document.createElement('span');
          caption.textContent = name;
          const badge = document.createElement('span');
          badge.className = `${linkInfo.missing ? 'issue' : 'subtle'} binding-span-full`;
          badge.textContent = linkInfo.missing
            ? `${text('wfMissingLink')} #${linkInfo.fromNode}`
            : `${text('wfLinkedFrom')}: #${linkInfo.fromNode} · ${linkInfo.fromClass} [${linkInfo.fromSlot}]`;
          row.append(caption, badge);
          group.append(row);
          continue;
        }

        const spec = schema[node.class_type]?.[name];
        const isPrimitive = ['number', 'string', 'boolean'].includes(typeof value);
        const isUnknownCustom = !isPrimitive || spec?.type === 'unknown';
        if (isUnknownCustom) {
          const row = document.createElement('div');
          row.className = 'provider-binding';
          const caption = document.createElement('span');
          caption.textContent = name;
          const desc = document.createElement('span');
          desc.className = 'subtle binding-span-full';
          const valPreview = typeof value === 'object' ? JSON.stringify(value) : String(value ?? '');
          desc.textContent = `${valPreview} · ${text('wfUnknownType')}${spec?.rawType ? ` (${spec.rawType})` : ''}`;
          row.append(caption, desc);
          group.append(row);
          continue;
        }

        const fieldIgnored = ignoredSet.has(fieldKey);
        const binding = current.bindings?.find((candidate) => candidate.node === nodeId && candidate.input === name);
        const isDefaultsOnly = !binding && defaultsOnlySet.has(fieldKey);
        const modeValue = binding ? 'bind' : isDefaultsOnly ? 'default' : 'edit';
        const rawIntToken = analysis.rawIntegers.get(fieldKey);
        const bigInt = isBigIntegerField(name, rawIntToken, spec);
        const choiceMissing = spec?.type === 'choice' && Array.isArray(spec.choices) &&
          (spec.choices.length > 0 || String(value ?? '') !== '') && !spec.choices.includes(String(value ?? ''));

        const row = document.createElement('div');
        row.className = 'provider-binding';
        row.dataset.ignored = String(fieldIgnored);
        const caption = document.createElement('span');
        caption.textContent = name;
        if (choiceMissing) caption.className = 'issue';

        const sourceMode = document.createElement('select');
        sourceMode.dataset.workflowSourceNode = nodeId;
        sourceMode.dataset.workflowSourceInput = name;
        sourceMode.setAttribute('aria-label', `${name} source mode`);
        sourceMode.append(
          option('edit', text('wfSourceEdit')),
          option('bind', text('wfSourceBind')),
          option('default', text('wfSourceDefault')),
        );
        sourceMode.value = modeValue;

        let valueControl;
        if (spec?.choices?.length) {
          valueControl = document.createElement('select');
          const list = value !== null && value !== undefined && !spec.choices.includes(String(value))
            ? [String(value), ...spec.choices] : spec.choices;
          valueControl.append(...list.map((c) => option(c, c)));
          valueControl.value = String(value ?? list[0] ?? '');
          valueControl.dataset.workflowValueType = typeof value;
        } else if (typeof value === 'boolean' || spec?.type === 'boolean') {
          valueControl = document.createElement('input');
          valueControl.type = 'checkbox';
          valueControl.checked = !!value;
        } else if (bigInt) {
          valueControl = document.createElement('input');
          valueControl.type = 'text';
          valueControl.inputMode = 'numeric';
          valueControl.value = rawIntToken ?? String(value ?? 0);
          valueControl.dataset.workflowValueType = 'bigint';
        } else if (typeof value === 'number' || spec?.type === 'int' || spec?.type === 'float') {
          valueControl = document.createElement('input');
          valueControl.type = 'number';
          valueControl.step = spec?.type === 'int' ? '1' : 'any';
          if (spec?.min !== null && spec?.min !== undefined) valueControl.min = String(spec.min);
          if (spec?.max !== null && spec?.max !== undefined) valueControl.max = String(spec.max);
          valueControl.value = String(value ?? 0);
        } else {
          valueControl = document.createElement('input');
          valueControl.type = 'text';
          valueControl.value = String(value ?? '');
        }
        valueControl.dataset.workflowDefaultNode = nodeId;
        valueControl.dataset.workflowDefaultInput = name;
        valueControl.setAttribute('aria-label', name);

        const extra = document.createElement('div');
        extra.className = 'binding-extra-controls';

        // Edit-mode flags (pin + ignore)
        const pinLabel = document.createElement('label');
        pinLabel.className = 'check-label';
        const pinCheck = document.createElement('input');
        pinCheck.type = 'checkbox';
        pinCheck.dataset.pinField = fieldKey;
        pinCheck.checked = pinnedSet.has(fieldKey);
        pinLabel.append(pinCheck, document.createTextNode(text('wfPinned')));

        const ignoreFieldLabel = document.createElement('label');
        ignoreFieldLabel.className = 'check-label';
        const ignoreFieldCheck = document.createElement('input');
        ignoreFieldCheck.type = 'checkbox';
        ignoreFieldCheck.dataset.ignoreField = fieldKey;
        ignoreFieldCheck.checked = fieldIgnored;
        ignoreFieldCheck.addEventListener('change', () => { row.dataset.ignored = String(ignoreFieldCheck.checked); });
        ignoreFieldLabel.append(ignoreFieldCheck, document.createTextNode(text('ignoreWorkflowField')));

        // Bind-mode controls (source category + index + required)
        const source = document.createElement('select');
        source.dataset.bindingNode = nodeId;
        source.dataset.bindingInput = name;
        source.setAttribute('aria-label', `${name} · ${text('mappingSource')}`);
        source.append(...[['positive', 'mappingPositive'], ['negative', 'mappingNegative'], ['text', 'prompt'],
          ['image', 'kindImage'], ['mask', 'kindMask'], ['model', 'kindModel'], ['video', 'kindVideo'], ['audio', 'kindAudio']]
          .map(([valKey, label]) => option(valKey, text(label))));
        source.value = binding?.source ?? 'positive';

        const index = document.createElement('input');
        index.type = 'number';
        index.min = '1';
        index.max = '128';
        index.value = String((binding?.index ?? 0) + 1);
        index.setAttribute('aria-label', `${name} · ${text('referenceNumber')}`);

        const reqLabel = document.createElement('label');
        reqLabel.className = 'check-label';
        const reqCheck = document.createElement('input');
        reqCheck.type = 'checkbox';
        reqCheck.dataset.bindingRequired = fieldKey;
        reqCheck.checked = binding ? binding.required !== false : true;
        reqLabel.append(reqCheck, document.createTextNode(text('wfRequired')));

        const syncModeUi = () => {
          const m = sourceMode.value;
          pinLabel.hidden = ignoreFieldLabel.hidden = m !== 'edit';
          source.hidden = index.hidden = reqLabel.hidden = m !== 'bind';
          extra.hidden = m === 'default';
          if (m !== 'edit') row.dataset.ignored = 'false';
          else row.dataset.ignored = String(ignoreFieldCheck.checked);
        };
        sourceMode.addEventListener('change', syncModeUi);
        syncModeUi();

        extra.append(pinLabel, ignoreFieldLabel, source, index, reqLabel);
        row.append(caption, sourceMode, valueControl, document.createElement('span'), extra);
        if (choiceMissing) {
          const warn = document.createElement('span');
          warn.className = 'issue';
          warn.textContent = `${text('wfMissingChoice')}: ${value}`;
          row.children[3].replaceWith(warn);
        } else if (bigInt) {
          const tag = document.createElement('span');
          tag.className = 'subtle';
          tag.textContent = text('wfBigIntHint');
          row.children[3].replaceWith(tag);
        } else {
          row.children[3].remove();
        }
        group.append(row);
      }
      rows.append(group);
    }
  }

  function captureWorkflow() {
    const current = workflows.find((model) => model.id === workflowId);
    if (!current) return;
    current.name = val('workflow-name').trim();

    const endpoints = [];
    for (const row of get('workflow-endpoints').querySelectorAll('[data-endpoint-node]')) {
      const node = row.dataset.endpointNode;
      const [labelInput, countInput] = row.querySelectorAll('input');
      const label = labelInput.value.trim() || null;
      const exp = countInput.value.trim() === '' ? null : Number(countInput.value);
      endpoints.push({ node, label, expectedCount: Number.isInteger(exp) && exp >= 1 ? exp : null });
    }
    current.outputEndpoints = endpoints.length ? endpoints : null;
    current.outputs = endpoints.map((e) => e.node);

    const { graph: parsedGraph, rawIntegers } = parseWorkflowSafe(current.workflow);
    for (const control of get('workflow-bindings').querySelectorAll('[data-workflow-default-node]')) {
      const { workflowDefaultNode: nodeId, workflowDefaultInput: inputName, workflowValueType: valType } = control.dataset;
      const inputs = parsedGraph[nodeId]?.inputs;
      if (!inputs) continue;
      const key = `${nodeId}.${inputName}`;
      if (control.type === 'checkbox') {
        inputs[inputName] = control.checked;
        rawIntegers.delete(key);
      } else if (valType === 'bigint') {
        const digits = control.value.trim();
        if (/^-?(?:0|[1-9]\d{0,30})$/.test(digits)) {
          rawIntegers.set(key, digits);
          inputs[inputName] = Number(digits);
        }
      } else if (control.type === 'number') {
        if (!Number.isNaN(control.valueAsNumber)) {
          inputs[inputName] = control.valueAsNumber;
          rawIntegers.delete(key);
        }
      } else if (control.tagName === 'SELECT' && valType === 'number') {
        const num = Number(control.value);
        if (!Number.isNaN(num)) {
          inputs[inputName] = num;
          rawIntegers.delete(key);
        }
      } else {
        inputs[inputName] = control.value;
        rawIntegers.delete(key);
      }
    }
    current.workflow = serializeWorkflowWithRawIntegers(parsedGraph, rawIntegers);

    const bindings = [];
    const defaultsOnly = [];
    const ignored = [];
    const pinned = [];

    for (const box of get('workflow-bindings').querySelectorAll('[data-ignore-node]')) {
      if (box.checked) ignored.push(box.dataset.ignoreNode);
    }
    for (const modeSel of get('workflow-bindings').querySelectorAll('[data-workflow-source-node]')) {
      const { workflowSourceNode: nodeId, workflowSourceInput: inputName } = modeSel.dataset;
      const fieldKey = `${nodeId}.${inputName}`;
      const row = modeSel.closest('.provider-binding');
      const mode = modeSel.value;
      if (mode === 'bind') {
        const srcSel = row.querySelector('select[data-binding-node]');
        const idxInput = srcSel.nextElementSibling;
        const reqCheck = row.querySelector('[data-binding-required]');
        bindings.push({
          node: nodeId,
          input: inputName,
          source: srcSel.value,
          index: Math.max(0, Number(idxInput.value) - 1),
          required: reqCheck ? reqCheck.checked : true,
        });
      } else if (mode === 'default') {
        defaultsOnly.push(fieldKey);
      } else {
        if (row.querySelector('[data-ignore-field]')?.checked) ignored.push(fieldKey);
        if (row.querySelector('[data-pin-field]')?.checked) pinned.push(fieldKey);
      }
    }
    current.bindings = bindings;
    current.ignored = ignored.length ? ignored : null;
    current.pinned = pinned.length ? pinned : null;
    current.defaultsOnly = defaultsOnly.length ? defaultsOnly : null;
    if (!current.bindingVersion) current.bindingVersion = bindings.length ? 1 : 2;
  }

  async function refresh() {
    profiles = await call('providers.list');
    onChange?.();
    if (get('overview') && !get('overview').hidden) renderProfiles();
  }

  for (const tab of categories) tab.addEventListener('click', () => {
    if (pending || category === tab.dataset.channelCategory) return;
    category = tab.dataset.channelCategory;
    showOverview();
  });
  get('add').addEventListener('click', () => showMethods(get('methods').hidden));
  get('back').addEventListener('click', () => { showOverview(); get('add').focus(); });
  for (const button of get('methods').querySelectorAll('[data-channel-method]')) {
    button.addEventListener('click', () => showEditor(button.dataset.channelMethod));
  }
  for (const button of get('subscriptions').querySelectorAll('[data-account-page]')) {
    button.addEventListener('click', () => void call('desktop.openSubscription', { action: button.dataset.accountPage }).catch((error) => {
      get('login-feedback').textContent = error.message || text('genericError');
      get('login-feedback').hidden = false;
    }));
  }
  get('preset').addEventListener('change', () => {
    if (editing || pending || method !== 'api' || adapter() !== 'json-api') return;
    const key = val('preset');
    applyApiDefaults(key, { focusCredential: key !== 'custom' });
  });
  get('name').addEventListener('input', () => { nameAuto = !val('name').trim(); });
  get('url').addEventListener('input', () => {
    updateOpenAiHelp();
    if (!editing && nameAuto) {
      try { get('name').value = new URL(val('url').trim()).hostname; }
      catch { get('name').value = ''; }
    }
  });
  get('submit-path').addEventListener('input', updateOpenAiHelp);
  get('kind').addEventListener('change', () => {
    renderMode();
    if (adapter() === 'comfy-v2') {
      if (!val('url')) get('url').value = 'https://cloud.comfy.org/';
      get('header').value = 'Authorization';
    } else if (val('url') === 'https://cloud.comfy.org/') {
      get('url').value = '';
      get('header').value = method === 'api' ? 'Authorization' : '';
    }
  });
  get('managed').addEventListener('change', () => { get('managed-fields').hidden = !get('managed').checked; });
  get('detect-comfy').addEventListener('click', () => void detectLocalComfy(false));
  get('sync-schema').addEventListener('click', () => {
    captureWorkflow();
    const current = workflows.find((model) => model.id === workflowId);
    if (current) void syncWorkflowSchema(current, false);
  });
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
  get('add-endpoint').addEventListener('click', () => {
    captureWorkflow();
    const current = workflows.find((model) => model.id === workflowId);
    const nodeId = val('workflow-output');
    if (!current || !nodeId) return;
    const eps = workflowEndpoints(current);
    if (!eps.some((e) => e.node === nodeId)) eps.push({ node: nodeId, label: null, expectedCount: null });
    current.outputEndpoints = eps.map((e) => ({ node: e.node, label: e.label || null, expectedCount: e.expectedCount || null }));
    current.outputs = eps.map((e) => e.node);
    renderWorkflowEndpoints(current, analyzeWorkflow(current.workflow));
  });
  get('upgrade-binding').addEventListener('click', () => {
    captureWorkflow();
    const current = workflows.find((model) => model.id === workflowId);
    if (!current) return;
    current.bindingVersion = 2;
    renderWorkflows(current.id);
  });
  get('import-flow').addEventListener('change', () => void io(async () => {
    captureWorkflow();
    const files = [...get('import-flow').files];
    get('import-flow').value = '';
    const imported = [];
    for (const file of files) {
      if (file.size > 300000) throw new Error(text('invalidWorkflow'));
      const workflow = await file.text();
      const analysis = analyzeWorkflow(workflow);
      if (!analysis.entries.length) throw new Error(text('invalidWorkflow'));
      const eps = analysis.candidateOutputs.length === 1
        ? [{ node: analysis.candidateOutputs[0].node, label: null, expectedCount: null }] : [];
      imported.push({
        id: crypto.randomUUID(),
        name: file.name.replace(/\.json$/i, '').slice(0, 160),
        workflow,
        bindings: analysis.inferredBindings,
        outputs: eps.map((e) => e.node),
        outputEndpoints: eps.length ? eps : null,
        bindingVersion: 2,
      });
    }
    if (!imported.length) return;
    workflows.push(...imported);
    renderWorkflows(imported[0].id);
    if (adapter() === 'comfyui') void syncWorkflowSchema(imported[0], true);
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
      const analysis = analyzeWorkflow(graph);
      const eps = analysis.candidateOutputs.length === 1
        ? [{ node: analysis.candidateOutputs[0].node, label: null, expectedCount: null }] : [];
      imported.push({
        id: crypto.randomUUID(),
        name,
        workflow: graph,
        bindings: analysis.inferredBindings,
        outputs: eps.map((e) => e.node),
        outputEndpoints: eps.length ? eps : null,
        bindingVersion: 2,
      });
    }
    if (!imported.length) return;
    workflows.push(...imported);
    renderWorkflows(imported[0].id);
    get('select-flows').hidden = true;
    void syncWorkflowSchema(imported[0], true);
  }));

  let selectedDiscovered = new Set();

  function parseModelIds() {
    return new Set(val('models').split('\n').map((line) => line.split('|', 1)[0].trim()).filter(Boolean));
  }

  function renderDiscoveredList() {
    const list = get('discovered-list');
    list.replaceChildren();
    const panel = get('discovered-panel');
    if (!discovered.length) {
      panel.hidden = true;
      return;
    }
    panel.hidden = false;
    const existing = parseModelIds();
    const filter = get('discovered-filter').value.trim().toLowerCase();
    for (const item of discovered) {
      if (filter && !item.id.toLowerCase().includes(filter) && !item.name.toLowerCase().includes(filter)) continue;
      const row = document.createElement('div');
      row.className = 'provider-discovered-item';
      const label = document.createElement('label');
      const box = document.createElement('input');
      box.type = 'checkbox';
      box.value = item.id;
      box.checked = selectedDiscovered.has(item.id);
      box.addEventListener('change', () => {
        if (box.checked) selectedDiscovered.add(item.id);
        else selectedDiscovered.delete(item.id);
      });
      const textSpan = document.createElement('span');
      textSpan.textContent = item.name && item.name !== item.id ? `${item.id} (${item.name})` : item.id;
      textSpan.title = textSpan.textContent;
      label.append(box, textSpan);
      row.append(label);
      if (existing.has(item.id)) {
        const tag = document.createElement('span');
        tag.className = 'provider-discovered-tag';
        tag.textContent = text('modelAlreadyAdded');
        row.append(tag);
      }
      list.append(row);
    }
  }

  function presentDiagnostic(result, endpoint, submitPath) {
    discovered = openAiImages(endpoint, submitPath)
      ? result.models.filter((model) => model.id.startsWith('gpt-image-')) : result.models;
    const existing = parseModelIds();
    selectedDiscovered = new Set(discovered.filter((m) => !existing.has(m.id)).map((m) => m.id));
    get('use-models').hidden = !discovered.length;
    if (discovered.length) {
      get('model-config').open = true;
      renderDiscoveredList();
    } else {
      renderDiscoveredList();
    }
    const balance = result.balance;
    if (balance && editing?.id) {
      balanceCache.set(editing.id, { status: 'ok', balance, fetchedAt: Date.now() });
      onBalanceChange?.(editing.id);
    }
    const observed = balance ? `${formatProviderBalance(balance, editing, text)} (${new Date(balance.observedAt).toLocaleString()})` : '';
    const modelStatus = discovered.length ? `${discovered.length} ${text('discoveredModels')}` : text('providerNoDiscoveredModels');
    const statusLabel = result.reachable === false ? text('providerUnreachable') : text('providerReachable');
    return [statusLabel, result.version, modelStatus, observed].filter(Boolean).join(' · ');
  }

  function applyDiscoveredIds(targetSet) {
    const all = [...val('models').split('\n').filter(Boolean)];
    const existing = new Set(all.map((line) => line.split('|', 1)[0].trim()));
    const previousCount = all.length;
    for (const { id, name } of discovered) {
      if ((targetSet && !targetSet.has(id)) || existing.has(id) || all.length >= 128) continue;
      all.push(name && name !== id ? `${id} | ${name}` : id);
      existing.add(id);
    }
    get('models').value = all.join('\n');
    get('use-models').hidden = true;
    get('model-config').open = true;
    selectedDiscovered.clear();
    renderDiscoveredList();
    feedback(text(all.length > previousCount ? 'providerModelsStaged' : 'providerNoNewModels'));
  }

  function buildSavePayload(allowDraftDefaults = false) {
    captureWorkflow();
    const kind = adapter();
    const apiMode = kind === 'json-api';
    const models = apiMode ? val('models').split('\n').map((line) => line.trim()).filter(Boolean).map((entry) => {
      const [id, name] = entry.split('|', 2).map((part) => part.trim());
      return { id, name: name || id };
    }) : workflows;
    const fallbackApi = defaultApiMapping(category);
    const api = apiMode ? Object.fromEntries(Object.entries(mappingFields).map(([property, id]) => {
      const raw = val(id).trim();
      if (['submitPath', 'requestTemplate', 'resultPath', 'resultExtension'].includes(property)) {
        return [property, raw || (allowDraftDefaults ? fallbackApi[property] : '')];
      }
      return [property, raw || null];
    })) : null;
    if (apiMode) {
      if (!api.submitPath || !api.requestTemplate || !api.resultExtension) {
        get('custom').open = true;
        throw new Error(text('apiRequestRequired'));
      }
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
    const managed = kind === 'comfyui' && get('managed').checked ? {
      pythonPath: val('python').trim(), entryPoint: val('main').trim(), packagesDirectory: val('packages').trim() || null,
      modelsConfig: val('models-config').trim() || null, idleSeconds: Number(val('idle')),
      startOnDemand: get('autostart').checked, cpu: get('cpu').checked, offline: get('offline').checked,
    } : null;
    const entered = method === 'api' ? val('credential').trim() : val('credential');
    const header = val('header').trim() || (entered && method === 'api' ? 'Authorization' : null);
    const profile = { id: editing?.id ?? empty, revision: editing?.revision ?? empty,
      name: val('name').trim(), kind, category, endpoint: val('url').trim(),
      header, hasCredential: editing?.hasCredential ?? false, models, api, managed,
      enabled: editing?.enabled ?? true };
    const bearer = kind === 'comfy-v2' || (method === 'api' && header?.toLowerCase() === 'authorization');
    const credential = entered && bearer && !/^(Bearer|Basic|Token)\s+/i.test(entered) ? `Bearer ${entered}` : entered || null;
    return { profile, credential, clearCredential: get('clear-secret').checked };
  }

  get('form').addEventListener('submit', (event) => {
    event.preventDefault();
    void io(async () => {
      const payload = buildSavePayload(false);
      const saved = await call('providers.save', payload);
      get('credential').value = '';
      await refresh();
      renderProfiles();
      load(saved.id);
      if (saved.kind === 'json-api' && !saved.models.length) {
        feedback(text(saved.api?.modelsPath ? 'providerSavedCheckModels' : 'providerSavedManualModels'));
        return;
      }
      feedback(text('settingsActionOk'));
    });
  });

  byId('settings-providers-inline')?.addEventListener('toggle', (event) => {
    if (event.target.open) void refresh().catch((error) => feedback(error.message || text('genericError'), true));
  });

  void refresh().catch((error) => feedback(error.message || text('genericError'), true));

  get('discover-models').addEventListener('click', () => void io(async () => {
    if (!val('url').trim()) throw new Error(text('discoverNeedsUrl'));
    feedback(text('checkingProvider'), 'info');
    const payload = buildSavePayload(true);
    const result = await call('providers.discoverModels', payload);
    const message = presentDiagnostic(result, payload.profile.endpoint, payload.profile.api?.submitPath);
    feedback(message, result.reachable === false ? 'error' : 'success');
  }));

  get('discovered-filter').addEventListener('input', renderDiscoveredList);
  get('discovered-all').addEventListener('click', () => {
    const filter = get('discovered-filter').value.trim().toLowerCase();
    for (const item of discovered) {
      if (!filter || item.id.toLowerCase().includes(filter) || item.name.toLowerCase().includes(filter)) {
        selectedDiscovered.add(item.id);
      }
    }
    renderDiscoveredList();
  });
  get('discovered-none').addEventListener('click', () => {
    selectedDiscovered.clear();
    renderDiscoveredList();
  });
  get('discovered-apply').addEventListener('click', () => applyDiscoveredIds(selectedDiscovered));

  get('check').addEventListener('click', () => void io(async () => {
    if (!editing) return;
    feedback(text('checkingProvider'), 'info');
    const result = await call('providers.diagnose', { id: editing.id });
    const message = presentDiagnostic(result, editing.endpoint, editing.api?.submitPath);
    feedback(message, result.reachable === false ? 'error' : 'success');
  }));

  for (const action of ['start', 'stop']) get(action).addEventListener('click', () => void io(async () => {
    if (!editing?.managed) return;
    feedback(text('checkingProvider'), 'info');
    const status = await call(`providers.${action}`, { id: editing.id });
    feedback(text(status.owned ? 'managedInstanceReady' : status.reachable ? 'externalInstanceReady' : 'managedStopped'));
  }));

  get('use-models').addEventListener('click', () => applyDiscoveredIds(null));

  get('remove').addEventListener('click', () => {
    if (!editing) return;
    armDelete(editing.id, get('remove'), () => deleteProvider(editing));
  });
  return {
    refresh: async () => {
      balanceCache.clear();
      return refresh();
    },
    clearFeedback,
    getBalanceState,
    ensureBalance,
    canRun: (binding) => canRunProviderBinding(binding, profiles),
    available: (category) => profiles.filter((profile) => profile.category === category && profile.enabled !== false),
    localWorkflows: () => profiles.filter((profile) => profile.enabled !== false && profile.kind === 'comfyui')
      .flatMap((profile) => profile.models.map((model) => ({ profile, model }))),
    open: async () => {
      await refresh();
      category = 'image';
      showOverview();
      const details = byId('settings-providers-inline');
      if (details) {
        details.open = true;
      }
      get('credential').value = '';
    },
  };
}

function buildParameterRow(nodeId, node, name, value, currentValue, rawIntToken, spec, t) {
  const row = document.createElement('div');
  row.className = 'workflow-field-row';
  const label = document.createElement('label');
  const nameSpan = document.createElement('span');
  nameSpan.textContent = name;
  nameSpan.title = name;
  const bigInt = isBigIntegerField(name, rawIntToken, spec);
  const origString = bigInt ? (rawIntToken ?? String(value)) : JSON.stringify(value);
  const choiceMissing = spec?.type === 'choice' && Array.isArray(spec.choices) &&
    (spec.choices.length > 0 || String(currentValue ?? '') !== '') && !spec.choices.includes(String(currentValue ?? ''));
  if (choiceMissing) {
    nameSpan.className = 'issue';
    nameSpan.title = `${t('wfMissingChoice')}: ${currentValue}`;
  }

  let control;
  if (spec?.choices?.length) {
    control = document.createElement('select');
    const list = currentValue !== null && currentValue !== undefined && !spec.choices.includes(String(currentValue))
      ? [String(currentValue), ...spec.choices] : spec.choices;
    control.append(...list.map((choice) => option(choice, choice)));
    control.value = String(currentValue ?? list[0] ?? '');
    control.dataset.parameterType = typeof value;
  } else if (bigInt) {
    control = document.createElement('input');
    control.type = 'text';
    control.inputMode = 'numeric';
    control.value = typeof currentValue === 'string' ? currentValue : (rawIntToken && currentValue === value ? rawIntToken : String(currentValue ?? value));
    control.dataset.parameterType = 'bigint';
  } else {
    control = document.createElement('input');
    control.type = typeof value === 'number' ? 'number' : typeof value === 'boolean' ? 'checkbox' : 'text';
    if (control.type === 'number') {
      control.step = spec?.type === 'int' ? '1' : 'any';
      if (spec?.min !== null && spec?.min !== undefined) control.min = String(spec.min);
      if (spec?.max !== null && spec?.max !== undefined) control.max = String(spec.max);
    }
    if (control.type === 'checkbox') control.checked = !!currentValue;
    else control.value = currentValue;
  }
  control.dataset.parameterNode = nodeId;
  control.dataset.parameterName = name;
  control.dataset.parameterOriginal = origString;
  label.append(nameSpan, control);

  const resetBtn = document.createElement('button');
  resetBtn.type = 'button';
  resetBtn.className = 'quiet workflow-reset-btn';
  resetBtn.textContent = '↺';
  resetBtn.title = t('wfResetField');
  resetBtn.setAttribute('aria-label', `${name} ${t('wfResetField')}`);
  const isDirty = () => {
    if (bigInt) return control.value.trim() !== origString;
    if (control.type === 'checkbox') return JSON.stringify(control.checked) !== origString;
    if (control.type === 'number') return JSON.stringify(control.valueAsNumber) !== origString;
    if (control.tagName === 'SELECT' && control.dataset.parameterType === 'number') return JSON.stringify(Number(control.value)) !== origString;
    return JSON.stringify(control.value) !== origString;
  };
  const syncClean = () => {
    const clean = !isDirty();
    resetBtn.dataset.clean = String(clean);
    resetBtn.disabled = clean;
  };
  syncClean();
  control.addEventListener('input', syncClean);
  control.addEventListener('change', syncClean);
  resetBtn.addEventListener('click', () => {
    if (bigInt) control.value = origString;
    else if (control.type === 'checkbox') control.checked = JSON.parse(origString);
    else if (control.tagName === 'SELECT' || control.type === 'number' || control.type === 'text') control.value = String(JSON.parse(origString));
    syncClean();
    control.dispatchEvent(new Event('change', { bubbles: true }));
  });
  row.append(label, resetBtn);
  return row;
}

export function updateWorkflowSlotPreview(container, model, context = {}) {
  if (!container) return;
  let slotBox = container.querySelector(':scope > .workflow-slot-preview');
  if (!model?.bindings?.length) {
    slotBox?.remove();
    return;
  }
  const t = context.text ?? ((k) => k);
  const slotInfo = resolveWorkflowSlots(model, context.selectedNodes ?? [], context.assetsById ?? new Map());
  if (!slotBox) {
    slotBox = document.createElement('div');
    slotBox.className = 'workflow-slot-preview';
    const banner = container.querySelector(':scope > .workflow-warning-banner');
    const pinned = container.querySelector(':scope > .workflow-pinned-card');
    if (banner) banner.after(slotBox);
    else if (pinned) pinned.after(slotBox);
    else container.prepend(slotBox);
  }
  const items = [];
  const head = document.createElement('span');
  head.className = 'workflow-section-title';
  head.textContent = t('wfBindingsSection');
  items.push(head);
  const sourceLabel = {
    positive: t('mappingPositive'), negative: t('mappingNegative'), text: t('prompt'),
    image: t('kindImage'), mask: t('kindMask'), model: t('kindModel'), video: t('kindVideo'), audio: t('kindAudio'),
  };
  for (const slot of slotInfo.slots) {
    const row = document.createElement('div');
    row.className = 'workflow-slot-row';
    row.dataset.state = slot.status;
    const left = document.createElement('span');
    left.textContent = `#${slot.node}.${slot.input} ← ${sourceLabel[slot.source] ?? slot.source} #${slot.index + 1}${slot.required ? '' : ' (可选)'}`;
    const right = document.createElement('strong');
    right.textContent = slot.chosen ? slot.chosen.label
      : slot.status === 'default' ? t('wfUsingDefault')
      : slot.status === 'type-mismatch' ? t('wfSlotMismatch')
      : t('wfUnassigned');
    row.append(left, right);
    items.push(row);
  }
  if (slotInfo.unmapped.length) {
    const extra = document.createElement('div');
    extra.className = 'issue';
    extra.textContent = `${t('wfUnmappedInput')}: ${slotInfo.unmapped.map((u) => u.label).join(', ')}`;
    items.push(extra);
  }
  slotBox.replaceChildren(...items);
}

export function renderWorkflowParameters(container, model, overrides = null, context = {}) {
  const t = context.text ?? ((k) => k);
  const openGroups = new Set([...container.querySelectorAll('details[data-workflow-group][open]')].map((d) => d.dataset.workflowGroup));
  container.replaceChildren();
  container.hidden = !model?.workflow;
  if (container.hidden) return;

  let saved = {};
  try { saved = JSON.parse(overrides ?? '{}') || {}; } catch { saved = {}; }
  const { rawIntegers, links, entries } = analyzeWorkflow(model.workflow);
  const ignoredSet = new Set(model.ignored ?? []);
  const pinnedSet = new Set(model.pinned ?? []);
  const defaultsOnlySet = new Set(model.defaultsOnly ?? []);
  const schema = model.schema ?? {};

  // 1. Health warnings (missing links / missing enum choices)
  const warnings = inspectWorkflowHealth(model, overrides);
  if (warnings.length) {
    const warnBox = document.createElement('div');
    warnBox.className = 'workflow-warning-banner';
    warnBox.textContent = warnings.map((w) => w.kind === 'missing-link'
      ? `${t('wfMissingLink')}: #${w.targetKey} <- #${w.fromNode}`
      : `#${w.nodeId} (${w.classType}).${w.inputName}: ${t('wfMissingChoice')} (${w.value})`).join(' · ');
    container.append(warnBox);
  }

  // 2. Binding slots live preview (never duplicate-editable here)
  updateWorkflowSlotPreview(container, model, context);

  const pinnedRows = [];
  const readonlyLines = [];

  for (const [nodeId, node] of entries) {
    if (ignoredSet.has(nodeId)) continue;
    const nodeGroups = [];
    for (const [name, value] of Object.entries(node.inputs ?? {})) {
      if (credentialField(name)) continue;
      const fieldKey = `${nodeId}.${name}`;
      const linkInfo = links.get(fieldKey);
      if (linkInfo) {
        readonlyLines.push(`#${nodeId}.${name} ← ${linkInfo.missing ? `${t('wfMissingLink')} #${linkInfo.fromNode}` : `#${linkInfo.fromNode} · ${linkInfo.fromClass} [${linkInfo.fromSlot}]`}`);
        continue;
      }
      if (ignoredSet.has(fieldKey) || defaultsOnlySet.has(fieldKey) ||
        model.bindings?.some((b) => b.node === nodeId && b.input === name)) continue;
      const spec = schema[node.class_type]?.[name];
      if (!['number', 'string', 'boolean'].includes(typeof value) || spec?.type === 'unknown') {
        readonlyLines.push(`#${nodeId}.${name} = ${typeof value === 'object' ? JSON.stringify(value) : value} (${t('wfUnknownType')}${spec?.rawType ? `: ${spec.rawType}` : ''})`);
        continue;
      }
      const rawIntToken = rawIntegers.get(fieldKey);
      const currentValue = saved[nodeId]?.[name] ?? (rawIntToken ?? value);
      const row = buildParameterRow(nodeId, node, name, value, currentValue, rawIntToken, spec, t);
      if (pinnedSet.has(fieldKey)) pinnedRows.push(row);
      else nodeGroups.push(row);
    }
    if (nodeGroups.length) {
      const group = document.createElement('details');
      group.dataset.workflowGroup = nodeId;
      if (openGroups.has(nodeId)) group.open = true;
      const summary = document.createElement('summary');
      summary.textContent = `#${nodeId} · ${node.class_type}`;
      group.append(summary, ...nodeGroups);
      container.append(group);
    }
  }

  if (pinnedRows.length) {
    const pinnedBox = document.createElement('div');
    pinnedBox.className = 'workflow-pinned-card';
    const title = document.createElement('span');
    title.className = 'workflow-section-title';
    title.textContent = t('wfPinnedSection');
    pinnedBox.append(title, ...pinnedRows);
    container.prepend(pinnedBox);
  }

  if (readonlyLines.length) {
    const meta = document.createElement('details');
    meta.dataset.workflowGroup = '__links__';
    if (openGroups.has('__links__')) meta.open = true;
    const summary = document.createElement('summary');
    summary.textContent = `${t('wfLinksSection')} (${readonlyLines.length})`;
    meta.append(summary);
    for (const line of readonlyLines) {
      const p = document.createElement('div');
      p.className = 'subtle workflow-note-xs';
      p.textContent = line;
      meta.append(p);
    }
    container.append(meta);
  }
}

export function workflowParameters(container) {
  const changes = Object.create(null);
  for (const control of container.querySelectorAll('[data-parameter-node]')) {
    const { parameterNode: node, parameterName: name, parameterOriginal: original, parameterType: paramType } = control.dataset;
    let value;
    if (paramType === 'bigint') {
      const digits = control.value.trim();
      if (!/^-?(?:0|[1-9]\d{0,30})$/.test(digits)) throw new Error(`Invalid integer workflow parameter: ${name}`);
      if (digits !== original) (changes[node] ??= Object.create(null))[name] = digits;
      continue;
    }
    value = control.tagName === 'SELECT'
      ? (paramType === 'number' ? Number(control.value) : control.value)
      : control.type === 'checkbox' ? control.checked
      : control.type === 'number' ? control.valueAsNumber : control.value;
    if (Number.isNaN(value)) throw new Error(`Invalid workflow parameter: ${name}`);
    if (JSON.stringify(value) !== original) (changes[node] ??= Object.create(null))[name] = value;
  }
  return Object.keys(changes).length ? JSON.stringify(changes) : null;
}
