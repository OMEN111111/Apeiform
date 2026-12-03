export const ALL_MODEL_TASKS = [
  'text_to_model',
  'image_to_model',
  'texture',
  'retopo',
  'rig',
  'animate',
  'segment',
  'smart_uv',
  'highpoly',
  'convert',
];

const COMMON_FORMATS = ['glb', 'obj', 'fbx', 'usdz', 'stl'];
const RIG_ANIM_FORMATS = ['glb', 'fbx'];
const TEXTURE_SIZES = ['1024', '2048', '4096'];
const RIG_TYPES = ['biped', 'quadruped', 'hexapod', 'octopod', 'avian', 'serpentine', 'aquatic'];
const RIG_SPECS = ['tripo', 'mixamo'];
const ANIMATIONS = [
  'preset:idle',
  'preset:walk',
  'preset:run',
  'preset:jump',
  'preset:climb',
  'preset:slash',
  'preset:turn',
  'preset:dance',
  'preset:quadruped:walk',
];
const MESHY_ANIMATIONS = ['preset:idle', 'preset:walk', 'preset:run', 'preset:jump'];

function hostOf(endpoint) {
  try {
    return new URL(endpoint).hostname.toLowerCase();
  } catch {
    return '';
  }
}

function hostMatches(host, suffix) {
  return host === suffix || host.endsWith(`.${suffix}`);
}

export function detectModelFamily(profile, modelId) {
  if (!profile || profile.kind !== 'json-api') return 'generic';
  const host = hostOf(profile.endpoint);
  const idLower = (modelId || '').toLowerCase();
  if (hostMatches(host, 'tripo3d.ai') || hostMatches(host, 'tripo3d.com') || hostMatches(host, 'tripo3d.cn') ||
      (profile.api?.submitPath === 'task' && profile.api?.jobIdPath === '/data/task_id')) {
    if (idLower.includes('turbo')) return 'tripo_turbo';
    if (idLower.startsWith('v2.0') || idLower.startsWith('v1.')) return 'tripo_v20';
    if (idLower.startsWith('v2.5')) return 'tripo_v25';
    return 'tripo_v3';
  }
  if (host === 'ai3d.tencentcloudapi.com' || (host.startsWith('ai3d.') && host.endsWith('.tencentcloudapi.com')) ||
      profile.api?.submitPath?.startsWith('SubmitHunyuan')) {
    return idLower.includes('rapid') ? 'tencent_hy_rapid' : 'tencent_hy_pro';
  }
  if (hostMatches(host, 'meshy.ai') || (profile.api?.submitPath === 'text-to-3d' && profile.api?.resultPath === '/model_urls')) {
    return 'meshy';
  }
  return 'generic';
}

const CAPABILITY_TABLE = {
  tripo_v3: {
    tasks: ALL_MODEL_TASKS,
    multiView: true,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS, rig: RIG_ANIM_FORMATS, animate: RIG_ANIM_FORMATS },
    rigTypes: RIG_TYPES,
    rigSpecs: RIG_SPECS,
    animations: ANIMATIONS,
    uvBake: true,
    partOptions: false,
    segmentOptions: true,
    segmentGranularities: ['simple', 'balanced', 'detailed'],
  },
  tripo_v25: {
    tasks: ALL_MODEL_TASKS,
    multiView: true,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS, rig: RIG_ANIM_FORMATS, animate: RIG_ANIM_FORMATS },
    rigTypes: RIG_TYPES,
    rigSpecs: RIG_SPECS,
    animations: ANIMATIONS,
    uvBake: true,
    partOptions: false,
    segmentOptions: true,
    segmentGranularities: ['simple', 'balanced', 'detailed'],
  },
  tripo_v20: {
    tasks: ALL_MODEL_TASKS.filter((t) => t !== 'segment' && t !== 'smart_uv'),
    multiView: true,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS, rig: RIG_ANIM_FORMATS, animate: RIG_ANIM_FORMATS },
    rigTypes: RIG_TYPES,
    rigSpecs: RIG_SPECS,
    animations: ANIMATIONS,
    uvBake: false,
    partOptions: false,
    segmentOptions: false,
    segmentGranularities: [],
  },
  tripo_turbo: {
    tasks: ['text_to_model', 'image_to_model', 'texture', 'convert'],
    multiView: false,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS },
    rigTypes: [],
    rigSpecs: [],
    animations: [],
    uvBake: false,
    partOptions: false,
    segmentOptions: false,
    segmentGranularities: [],
  },
  tencent_hy_pro: {
    tasks: ['text_to_model', 'image_to_model', 'texture', 'retopo', 'segment', 'smart_uv'],
    multiView: true,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS, retopo: ['glb', 'obj', 'fbx'] },
    rigTypes: [],
    rigSpecs: [],
    animations: [],
    uvBake: false,
    partOptions: true,
    segmentOptions: false,
    segmentGranularities: [],
  },
  tencent_hy_rapid: {
    tasks: ['text_to_model', 'image_to_model'],
    multiView: false,
    textureSizes: [],
    supportsHdTexture: true,
    formatsByTask: { _default: ['glb', 'obj', 'stl', 'usdz'] },
    rigTypes: [],
    rigSpecs: [],
    animations: [],
    uvBake: false,
    partOptions: false,
    segmentOptions: false,
    segmentGranularities: [],
  },
  meshy: {
    tasks: ['text_to_model', 'image_to_model', 'texture', 'retopo', 'rig', 'animate'],
    multiView: true,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS, rig: RIG_ANIM_FORMATS, animate: RIG_ANIM_FORMATS },
    rigTypes: [],
    rigSpecs: [],
    animations: MESHY_ANIMATIONS,
    uvBake: false,
    partOptions: false,
    segmentOptions: false,
    segmentGranularities: [],
  },
  generic: {
    tasks: ALL_MODEL_TASKS,
    multiView: true,
    textureSizes: TEXTURE_SIZES,
    supportsHdTexture: true,
    formatsByTask: { _default: COMMON_FORMATS, rig: RIG_ANIM_FORMATS, animate: RIG_ANIM_FORMATS },
    rigTypes: RIG_TYPES,
    rigSpecs: RIG_SPECS,
    animations: ANIMATIONS,
    uvBake: true,
    partOptions: false,
    segmentOptions: true,
    segmentGranularities: ['simple', 'balanced', 'detailed'],
  },
};

export function getModelCapabilities(profile, modelId) {
  const family = detectModelFamily(profile, modelId);
  return { family, ...(CAPABILITY_TABLE[family] ?? CAPABILITY_TABLE.generic) };
}

export function formatsForModelTask(caps, taskType) {
  const byTask = caps?.formatsByTask ?? {};
  return byTask[taskType] ?? byTask._default ?? COMMON_FORMATS;
}

export function getVisibleModelFields(caps, taskType, textureEnabled = true) {
  const uiTask = taskType === 'generate' ? 'text_to_model' : taskType === 'multiview_to_model' ? 'image_to_model' : (taskType || 'text_to_model');
  const texOn = textureEnabled !== false;
  const hasTexSize = (caps?.textureSizes?.length ?? 0) > 0;
  const hasHdTex = !!caps?.supportsHdTexture;
  const hasFormats = formatsForModelTask(caps, uiTask).length > 0;

  const base = {
    multiView: false,
    targetFormat: false,
    topology: false,
    faceLimit: false,
    texture: false,
    textureSize: false,
    hdTexture: false,
    rigType: false,
    rigSpec: false,
    animation: false,
    bakeUv: false,
    stagedGeneration: false,
    postProcess: false,
    segmentGranularity: false,
    splitByConnectivity: false,
  };

  switch (uiTask) {
    case 'text_to_model':
      return {
        ...base,
        targetFormat: hasFormats,
        topology: true,
        faceLimit: true,
        texture: true,
        textureSize: texOn && hasTexSize,
        hdTexture: texOn && hasHdTex,
      };
    case 'image_to_model':
      return {
        ...base,
        multiView: !!caps?.multiView,
        targetFormat: hasFormats,
        topology: true,
        faceLimit: true,
        texture: true,
        textureSize: texOn && hasTexSize,
        hdTexture: texOn && hasHdTex,
      };
    case 'texture':
      return {
        ...base,
        textureSize: hasTexSize,
        hdTexture: hasHdTex,
      };
    case 'retopo':
      return {
        ...base,
        targetFormat: hasFormats,
        topology: true,
        faceLimit: true,
      };
    case 'rig':
      return {
        ...base,
        targetFormat: hasFormats,
        rigType: (caps?.rigTypes?.length ?? 0) > 0,
        rigSpec: (caps?.rigSpecs?.length ?? 0) > 0,
      };
    case 'animate':
      return {
        ...base,
        targetFormat: hasFormats,
        animation: (caps?.animations?.length ?? 0) > 0,
      };
    case 'segment':
      return {
        ...base,
        segmentGranularity: !!caps?.segmentOptions,
        splitByConnectivity: !!caps?.segmentOptions,
        stagedGeneration: !!caps?.partOptions,
        postProcess: !!caps?.partOptions,
      };
    case 'smart_uv':
      return {
        ...base,
        bakeUv: !!caps?.uvBake,
      };
    case 'highpoly':
      return base;
    case 'convert':
      return {
        ...base,
        targetFormat: hasFormats,
        topology: true,
        faceLimit: true,
        textureSize: hasTexSize,
      };
    default:
      return base;
  }
}
