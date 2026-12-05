export const ALL_VIDEO_TASKS = [
  'text_to_video',
  'image_to_video',
  'first_last_frame',
  'video_edit',
  'video_extend',
  'video_upscale',
  'video_interpolate',
  'audio_driven',
];

function normalizeArgs(first, second) {
  if (first && typeof first === 'object') {
    return { profile: first, modelId: typeof second === 'string' ? second : '' };
  }
  if (second && typeof second === 'object') {
    return { profile: second, modelId: typeof first === 'string' ? first : '' };
  }
  return {
    profile: null,
    modelId: typeof first === 'string' ? first : (typeof second === 'string' ? second : ''),
  };
}

export function detectVideoFamily(first, second) {
  const { profile, modelId } = normalizeArgs(first, second);
  if (profile?.kind === 'comfyui') return 'comfyui';
  const id = (modelId || '').toLowerCase();
  const endpoint = (profile?.endpoint || '').toLowerCase();
  const name = (profile?.name || '').toLowerCase();
  const haystack = `${id} ${endpoint} ${name}`;

  if (/seedance|doubao|volces|ark\.cn-beijing/.test(haystack)) return 'seedance';
  if (/wanx|wan2\.|wan-2\.|dashscope|aliyuncs/.test(haystack)) return 'wan_video';
  if (/kling/.test(haystack)) return 'kling';
  if (/runway|gen-3|gen-4|gen3|gen4|sora|veo|luma|minimax|hailuo|topaz|rife/.test(haystack)) {
    return 'runway_sora';
  }
  return 'generic';
}

const FAMILY_CAPABILITIES = {
  seedance: {
    family: 'seedance',
    operations: ['text_to_video', 'image_to_video', 'first_last_frame', 'video_edit', 'video_extend', 'audio_driven'],
    durations: [5, 10],
    resolutions: ['480p', '720p', '1080p'],
    aspectRatios: ['16:9', '9:16', '1:1', '4:3', '3:4', '21:9'],
    fpsOptions: [24],
    supportsAudio: true,
    supportsMotionStrength: true,
    supportsExtend: true,
    supportsEdit: true,
    supportsMask: true,
    supportsAudioDriven: true,
    supportsUpscale: false,
    supportsInterpolate: false,
    defaults: {
      taskType: 'text_to_video',
      duration: 5,
      resolution: '720p',
      aspectRatio: '16:9',
      fps: 24,
      withAudio: false,
      motionStrength: 0.6,
      extendDirection: 'forward',
      extendSeconds: 5,
      extendSegments: 1,
      upscaleScale: 2,
      targetFps: 60,
    },
  },
  wan_video: {
    family: 'wan_video',
    operations: ['text_to_video', 'image_to_video', 'first_last_frame', 'video_edit', 'video_extend', 'audio_driven'],
    durations: [5, 10, 15],
    resolutions: ['480p', '720p', '1080p'],
    aspectRatios: ['16:9', '9:16', '1:1', '4:3', '3:4'],
    fpsOptions: [16, 24, 30],
    supportsAudio: true,
    supportsMotionStrength: true,
    supportsExtend: true,
    supportsEdit: true,
    supportsMask: true,
    supportsAudioDriven: true,
    supportsUpscale: false,
    supportsInterpolate: false,
    defaults: {
      taskType: 'text_to_video',
      duration: 5,
      resolution: '720p',
      aspectRatio: '16:9',
      fps: 24,
      withAudio: true,
      motionStrength: 0.5,
      extendDirection: 'forward',
      extendSeconds: 5,
      extendSegments: 1,
      upscaleScale: 2,
      targetFps: 60,
    },
  },
  kling: {
    family: 'kling',
    operations: ['text_to_video', 'image_to_video', 'first_last_frame', 'video_edit', 'video_extend'],
    durations: [5, 10],
    resolutions: ['720p', '1080p'],
    aspectRatios: ['16:9', '9:16', '1:1'],
    fpsOptions: [24, 30],
    supportsAudio: true,
    supportsMotionStrength: true,
    supportsExtend: true,
    supportsEdit: true,
    supportsMask: true,
    supportsAudioDriven: false,
    supportsUpscale: false,
    supportsInterpolate: false,
    defaults: {
      taskType: 'text_to_video',
      duration: 5,
      resolution: '1080p',
      aspectRatio: '16:9',
      fps: 30,
      withAudio: false,
      motionStrength: 0.5,
      extendDirection: 'forward',
      extendSeconds: 5,
      extendSegments: 1,
      upscaleScale: 2,
      targetFps: 60,
    },
  },
  runway_sora: {
    family: 'runway_sora',
    operations: ['text_to_video', 'image_to_video', 'first_last_frame', 'video_edit', 'video_extend', 'video_upscale', 'video_interpolate'],
    durations: [4, 5, 8, 10, 16],
    resolutions: ['720p', '1080p', '4k'],
    aspectRatios: ['16:9', '9:16', '1:1', '21:9'],
    fpsOptions: [24, 30, 48, 60],
    supportsAudio: true,
    supportsMotionStrength: true,
    supportsExtend: true,
    supportsEdit: true,
    supportsMask: true,
    supportsAudioDriven: false,
    supportsUpscale: true,
    supportsInterpolate: true,
    defaults: {
      taskType: 'text_to_video',
      duration: 5,
      resolution: '1080p',
      aspectRatio: '16:9',
      fps: 24,
      withAudio: false,
      motionStrength: 0.65,
      extendDirection: 'forward',
      extendSeconds: 5,
      extendSegments: 1,
      upscaleScale: 2,
      targetFps: 60,
    },
  },
  comfyui: {
    family: 'comfyui',
    operations: [...ALL_VIDEO_TASKS],
    durations: [3, 5, 8, 10],
    resolutions: ['480p', '720p', '1080p'],
    aspectRatios: ['16:9', '9:16', '1:1'],
    fpsOptions: [16, 24, 30, 48, 60],
    supportsAudio: true,
    supportsMotionStrength: true,
    supportsExtend: true,
    supportsEdit: true,
    supportsMask: true,
    supportsAudioDriven: true,
    supportsUpscale: true,
    supportsInterpolate: true,
    defaults: {
      taskType: 'text_to_video',
      duration: 5,
      resolution: '720p',
      aspectRatio: '16:9',
      fps: 24,
      withAudio: false,
      motionStrength: 0.6,
      extendDirection: 'forward',
      extendSeconds: 4,
      extendSegments: 1,
      upscaleScale: 2,
      targetFps: 60,
    },
  },
  generic: {
    family: 'generic',
    operations: [...ALL_VIDEO_TASKS],
    durations: [3, 5, 10],
    resolutions: ['480p', '720p', '1080p'],
    aspectRatios: ['16:9', '9:16', '1:1', '4:3', '3:4'],
    fpsOptions: [24, 30, 60],
    supportsAudio: true,
    supportsMotionStrength: true,
    supportsExtend: true,
    supportsEdit: true,
    supportsMask: true,
    supportsAudioDriven: true,
    supportsUpscale: true,
    supportsInterpolate: true,
    defaults: {
      taskType: 'text_to_video',
      duration: 5,
      resolution: '720p',
      aspectRatio: '16:9',
      fps: 24,
      withAudio: false,
      motionStrength: 0.5,
      extendDirection: 'forward',
      extendSeconds: 5,
      extendSegments: 1,
      upscaleScale: 2,
      targetFps: 60,
    },
  },
};

export function getVideoCapabilities(first, second) {
  const family = detectVideoFamily(first, second);
  const template = FAMILY_CAPABILITIES[family] ?? FAMILY_CAPABILITIES.generic;
  return {
    ...template,
    operations: [...template.operations],
    durations: [...template.durations],
    resolutions: [...template.resolutions],
    aspectRatios: [...template.aspectRatios],
    fpsOptions: [...template.fpsOptions],
    defaults: { ...template.defaults },
  };
}

export function getVisibleVideoFields(first, second, third) {
  let caps;
  let taskType;
  if (first && typeof first === 'object' && Array.isArray(first.operations)) {
    caps = first;
    taskType = typeof second === 'string' && second ? second : caps.defaults.taskType;
  } else {
    caps = getVideoCapabilities(first, second);
    taskType = typeof third === 'string' && third ? third : caps.defaults.taskType;
  }
  const normalizedOp = caps.operations.includes(taskType) ? taskType : caps.operations[0];
  const isUpscale = normalizedOp === 'video_upscale';
  const isInterpolate = normalizedOp === 'video_interpolate';
  const isExtend = normalizedOp === 'video_extend';
  const isEdit = normalizedOp === 'video_edit';

  return {
    taskType: normalizedOp,
    capabilities: caps,
    showOperation: true,
    showDuration: !isUpscale && !isInterpolate && !isExtend && !isEdit && caps.durations.length > 0,
    showResolution: !isInterpolate && caps.resolutions.length > 0,
    showAspectRatio: !isUpscale && !isInterpolate && !isExtend && !isEdit && caps.aspectRatios.length > 0,
    showFps: !isUpscale && !isInterpolate && caps.fpsOptions.length > 0,
    showWithAudio: !isUpscale && !isInterpolate && !isEdit && caps.supportsAudio,
    showMotionStrength: !isUpscale && !isInterpolate && caps.supportsMotionStrength,
    showExtendDirection: isExtend,
    showExtendSeconds: isExtend,
    showExtendSegments: isExtend,
    showUpscaleScale: isUpscale,
    showTargetFps: isInterpolate,
  };
}
