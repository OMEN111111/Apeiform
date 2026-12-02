const strings = {
  'zh-CN': {
    project: '项目', assets: '资产', preferences: '设置', save: '保存', close: '关闭', cancel: '取消', create: '创建', browse: '浏览',
    welcomeTitle: '打开创作项目', welcomeHint: '从空白文件夹创建项目，或打开已有的 Apeiform 项目文件。',
    newProject: '新建项目', openProject: '打开项目', recent: '最近项目', noRecent: '暂无最近项目',
    projectName: '项目名称', projectFolder: '保存文件夹', selectEmptyFolder: '选择一个空文件夹', canvasTabs: '画布',
    canvasName: '画布名称', newCanvas: '新建画布', reload: '重新加载', openAssets: '打开项目资产',
    findAsset: '搜索名称或路径', assetType: '导入类型', importAsset: '导入文件', noAssets: '暂无匹配的资产',
    kindImage: '图片', kindModel: '模型', kindVideo: '视频', kindAudio: '音频', kindMask: '遮罩',
    language: '语言', theme: '主题', dark: '深色', light: '浅色', autoSave: '自动保存间隔（秒）', autoSaveHint: '使用 5 至 3600 秒。输入 0 可关闭。',
    exit: '退出 Apeiform', starting: '正在连接后台', connected: '本地后台已连接', disconnected: '本地后台连接中断',
    noProject: '没有打开项目', saving: '正在处理', saved: '已保存', unsaved: '有未保存的更改',
    missing: '文件缺失', changed: '文件已在外部修改', unnamed: '请输入名称。', pickEmptyFolder: '请先选择一个空文件夹。',
    discardHint: '重新加载会放弃此画布尚未保存的更改。', discardAndReload: '放弃更改并重新加载',
    conflict: '文件已改动或保存结果未确认。请重新加载项目，检查最新内容。',
    closePending: '仍有后台任务。请等待任务完成后退出。',
    localError: '无法访问本地文件或后台。请检查文件权限、文件占用或后台连接后重试。',
    genericError: '无法完成此操作。',
    addNode: '添加节点', editNode: '编辑', nodeTitle: '显示名称', 'node-text': '文本节点', 'node-group': '分组',
    prompt: '文本', 'generator-image': '图片生成器', 'generator-model': '三维生成器', 'generator-video': '视频生成器',
    generate: '生成', simulation: '本地模拟', channel: '渠道', model: '模型', chooseModel: '请选择模型',
    scenario: '模拟情景', scenarioSuccess: '正常完成', scenarioOffline: '断网', scenarioRate: '限流',
    scenarioBalance: '额度不足', scenarioPartial: '部分成功', scenarioCancel: '拒绝取消', scenarioUnknown: '结果未知',
    count: '数量', canvasStage: '画布工作区', undo: '撤销', redo: '重做', emptyCanvas: '添加文本、资产或生成器节点',
    fitView: '适应视图', zoomIn: '放大画布', zoomOut: '缩小画布', removeNodes: '移除节点',
    groupNodes: '创建分组', multiView: '多视图分组', collapseGroup: '折叠', expandGroup: '展开',
    connections: '来源连线', linesAll: '全部连线', linesNone: '隐藏连线', linesSelected: '所选节点连线',
    linesText: '文本来源', linesReference: '参考来源', nodeSelected: '选中',
    queue: '任务', history: '历史', pauseQueue: '暂停排队', resumeQueue: '恢复排队',
    queueEmpty: '此画布暂无任务', historyEmpty: '暂无完成记录', simulationCost: '模拟费用',
    locateTask: '定位结果', retryTask: '重试', runAgain: '重跑', cancelTask: '取消任务',
    restoreInputs: '恢复输入', raisePriority: '提高优先级', lowerPriority: '降低优先级',
    'status-queued': '排队中', 'status-waiting': '等待依赖', 'status-running': '执行中', 'status-pending': '待执行',
    'status-succeeded': '已完成', 'status-success': '已完成', 'status-ready': '已完成', 'status-failed': '失败',
    'status-cancelled': '已取消', 'status-unknown': '结果未知', 'status-interrupted': '已中断',
    'status-blocked': '依赖失败', 'status-partial': '部分完成', 'status-partial-success': '部分完成',
    mismatchGenerators: '请只选择同一类别的生成器。', generatorNeeded: '请先选择至少一个生成器。',
    modelNeeded: '请为所选生成器手动选择模型。', missingOutput: '结果节点已移除。原任务保留在历史记录中。',
    inputsUnavailable: '历史记录中有不可用的输入。已恢复可用内容。',
  },
  en: {
    project: 'Project', assets: 'Assets', preferences: 'Settings', save: 'Save', close: 'Close', cancel: 'Cancel', create: 'Create', browse: 'Browse',
    welcomeTitle: 'Open a project', welcomeHint: 'Create a project in an empty folder or open an existing Apeiform project file.',
    newProject: 'New project', openProject: 'Open project', recent: 'Recent projects', noRecent: 'No recent projects',
    projectName: 'Project name', projectFolder: 'Project folder', selectEmptyFolder: 'Select an empty folder', canvasTabs: 'Canvases',
    canvasName: 'Canvas name', newCanvas: 'New canvas', reload: 'Reload', openAssets: 'Open project assets',
    findAsset: 'Search names and paths', assetType: 'Import type', importAsset: 'Import file', noAssets: 'No matching assets',
    kindImage: 'Image', kindModel: 'Model', kindVideo: 'Video', kindAudio: 'Audio', kindMask: 'Mask',
    language: 'Language', theme: 'Theme', dark: 'Dark', light: 'Light', autoSave: 'Auto-save interval (seconds)', autoSaveHint: 'Use 5 to 3600 seconds. Enter 0 to turn auto-save off.',
    exit: 'Exit Apeiform', starting: 'Connecting to background service', connected: 'Local service connected', disconnected: 'Local service disconnected',
    noProject: 'No project open', saving: 'Working', saved: 'Saved', unsaved: 'Unsaved changes',
    missing: 'File missing', changed: 'File changed on disk', unnamed: 'Enter a name.', pickEmptyFolder: 'Choose an empty folder first.',
    discardHint: 'Reloading will discard the unsaved changes on this canvas.', discardAndReload: 'Discard and reload',
    conflict: 'The file changed or the save outcome is unknown. Reload the project to check the latest version.',
    closePending: 'Background work is still running. Wait for it to finish before exiting.',
    localError: 'Could not reach a local file or the background service. Check access, file locks, or the service connection and try again.',
    genericError: 'Apeiform could not complete this action.',
    addNode: 'Add node', editNode: 'Edit', nodeTitle: 'Display name', 'node-text': 'Text node', 'node-group': 'Group',
    prompt: 'Text', 'generator-image': 'Image generator', 'generator-model': '3D generator', 'generator-video': 'Video generator',
    generate: 'Generate', simulation: 'Local simulation', channel: 'Channel', model: 'Model', chooseModel: 'Select a model',
    scenario: 'Simulation scenario', scenarioSuccess: 'Success', scenarioOffline: 'Offline', scenarioRate: 'Rate limit',
    scenarioBalance: 'Insufficient balance', scenarioPartial: 'Partial success', scenarioCancel: 'Cancellation rejected', scenarioUnknown: 'Unknown outcome',
    count: 'Count', canvasStage: 'Canvas workspace', undo: 'Undo', redo: 'Redo', emptyCanvas: 'Add text, assets, or a generator',
    fitView: 'Fit', zoomIn: 'Zoom in', zoomOut: 'Zoom out', removeNodes: 'Remove nodes',
    groupNodes: 'Group', multiView: 'Multi-view group', collapseGroup: 'Collapse', expandGroup: 'Expand',
    connections: 'Source connections', linesAll: 'All connections', linesNone: 'Hide connections', linesSelected: 'Selected connections',
    linesText: 'Text sources', linesReference: 'Reference sources', nodeSelected: 'selected',
    queue: 'Tasks', history: 'History', pauseQueue: 'Pause queue', resumeQueue: 'Resume queue',
    queueEmpty: 'No tasks on this canvas', historyEmpty: 'No task history', simulationCost: 'Simulated cost',
    locateTask: 'Locate results', retryTask: 'Retry', runAgain: 'Run again', cancelTask: 'Cancel task',
    restoreInputs: 'Restore inputs', raisePriority: 'Raise priority', lowerPriority: 'Lower priority',
    'status-queued': 'Queued', 'status-waiting': 'Waiting for inputs', 'status-running': 'Running', 'status-pending': 'Pending',
    'status-succeeded': 'Complete', 'status-success': 'Complete', 'status-ready': 'Complete', 'status-failed': 'Failed',
    'status-cancelled': 'Cancelled', 'status-unknown': 'Unknown result', 'status-interrupted': 'Interrupted',
    'status-blocked': 'Dependency failed', 'status-partial': 'Partially complete', 'status-partial-success': 'Partially complete',
    mismatchGenerators: 'Select generators of one type.', generatorNeeded: 'Select at least one generator.',
    modelNeeded: 'Choose a model for each selected generator.', missingOutput: 'The result nodes were removed. The tasks remain in history.',
    inputsUnavailable: 'Some historical inputs are unavailable. Available inputs were restored.',
  },
};

export function translate(language, key) {
  return strings[language]?.[key] ?? strings.en[key] ?? key;
}

export function applyLanguage(language) {
  document.documentElement.lang = language;
  for (const element of document.querySelectorAll('[data-i18n]')) {
    element.textContent = translate(language, element.dataset.i18n);
  }
  for (const element of document.querySelectorAll('[data-label]')) {
    element.setAttribute('aria-label', translate(language, element.dataset.label));
  }
  for (const element of document.querySelectorAll('[data-title]')) element.title = translate(language, element.dataset.title);
  for (const control of document.querySelectorAll('[data-placeholder]')) {
    const hint = translate(language, control.dataset.placeholder);
    control.placeholder = hint;
    if (control.type === 'search') control.setAttribute('aria-label', hint);
  }
}
