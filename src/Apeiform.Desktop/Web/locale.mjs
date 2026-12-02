const strings = {
  'zh-CN': {
    project: '项目', assets: '资产', preferences: '设置', save: '保存', close: '关闭', cancel: '取消', create: '创建', browse: '浏览',
    welcomeTitle: '打开创作项目', welcomeHint: '从空白文件夹创建项目，或打开已有的 Apeiform 项目文件。',
    newProject: '新建项目', openProject: '打开项目', recent: '最近项目', noRecent: '暂无最近项目',
    projectName: '项目名称', projectFolder: '保存文件夹', selectEmptyFolder: '选择一个空文件夹', canvasTabs: '画布',
    canvasName: '画布名称', newCanvas: '新建画布', reload: '重新加载', emptyCanvas: '此画布尚未引用任何资产', openAssets: '打开项目资产',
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
  },
  en: {
    project: 'Project', assets: 'Assets', preferences: 'Settings', save: 'Save', close: 'Close', cancel: 'Cancel', create: 'Create', browse: 'Browse',
    welcomeTitle: 'Open a project', welcomeHint: 'Create a project in an empty folder or open an existing Apeiform project file.',
    newProject: 'New project', openProject: 'Open project', recent: 'Recent projects', noRecent: 'No recent projects',
    projectName: 'Project name', projectFolder: 'Project folder', selectEmptyFolder: 'Select an empty folder', canvasTabs: 'Canvases',
    canvasName: 'Canvas name', newCanvas: 'New canvas', reload: 'Reload', emptyCanvas: 'This canvas has no asset references', openAssets: 'Open project assets',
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
  for (const control of document.querySelectorAll('[data-placeholder]')) {
    const hint = translate(language, control.dataset.placeholder);
    control.placeholder = hint;
    if (control.type === 'search') control.setAttribute('aria-label', hint);
  }
}
