import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { newCanvasNode } from '../src/Apeiform.Desktop/Web/node-editor.mjs';
import {
  BUILDING_VIEWS, MODE1_VIEWS, MODE2_VIEWS, defaultMultiViewGenData, viewsForMode,
} from '../src/Apeiform.Desktop/Web/multiview-config.mjs';
import { translate } from '../src/Apeiform.Desktop/Web/locale.mjs';

const root = resolve(import.meta.dirname, '..');
const read = (path) => readFile(resolve(root, path), 'utf8');

const [
  appSource, canvasEditorSource, nodeEditorSource, tasksPaneSource, localeSource,
  styleSource, indexHtml, multiviewSource, schedulerSource, placementSource,
  contractsSource, buildProps, bridgeSource, mcpSource, settingsSource, readme, project, changelog,
] = await Promise.all([
  read('src/Apeiform.Desktop/Web/app.mjs'),
  read('src/Apeiform.Desktop/Web/canvas-editor.mjs'),
  read('src/Apeiform.Desktop/Web/node-editor.mjs'),
  read('src/Apeiform.Desktop/Web/tasks-pane.mjs'),
  read('src/Apeiform.Desktop/Web/locale.mjs'),
  read('src/Apeiform.Desktop/Web/style.css'),
  read('src/Apeiform.Desktop/Web/index.html'),
  read('src/Apeiform.Desktop/Web/multiview-config.mjs'),
  read('src/Apeiform.Backend/GenerationScheduler.cs'),
  read('src/Apeiform.Backend/GenerationPlacement.cs'),
  read('src/Apeiform.Contracts/Canvas.cs'),
  read('Directory.Build.props'),
  read('src/Apeiform.Desktop/MainWindow.Bridge.cs'),
  read('src/Apeiform.Mcp/Program.cs'),
  read('src/Apeiform.Desktop/Web/settings-pane.mjs'),
  read('README.md'),
  read('PROJECT.md'),
  read('CHANGELOG.md'),
]);

// A01 selection governance
assert.match(styleSource, /\.canvas-stage \{[\s\S]*?user-select: none;[\s\S]*?\}/);
assert.match(styleSource, /\.canvas-stage input,[\s\S]*?user-select: text;/);
assert.match(canvasEditorSource, /const clearDomSelection = \(\) => \{[\s\S]*?removeAllRanges\(\)/);
assert.match(canvasEditorSource, /function choose\(ids\) \{\s*clearDomSelection\(\);/);
assert.match(canvasEditorSource, /surface\.addEventListener\('pointerdown', \(event\) => \{\s*clearDomSelection\(\);/);
assert.match(canvasEditorSource, /key === 'escape'\) \{\s*choose\(\[\]\);/);
assert.match(nodeEditorSource, /else onClearSelection\?\.\(\);/);
assert.match(appSource, /else editor\.choose\(\[\]\);/);
assert.match(appSource, /onClearSelection: \(\) => editor\.choose\(\[\]\)/);

// Node information minimalism
assert.match(nodeEditorSource, /const compactNode = new Set\(\['text', 'generator', 'asset', 'task-output', 'multiview', 'keyframe-pair', 'agent'\]\)/);
assert.match(nodeEditorSource, /card\.dataset\.compact = String\(compactNode\)/);
assert.match(nodeEditorSource, /markDetail\(detailFull\)/);
assert.match(nodeEditorSource, /markDetail\(prompt\)/);
assert.match(nodeEditorSource, /markDetail\(card\.querySelector\('\[data-node-control="generator-fields"\]'\)\)/);
assert.match(nodeEditorSource, /detailsBtn\?\.addEventListener\('click'/);
assert.match(nodeEditorSource, /setDetailsOpen\(card\.dataset\.detailsOpen !== 'true'\)/);
assert.match(nodeEditorSource, /if \(card\.dataset\.detailsOpen !== 'true'\) setDetailsOpen\(true\);/);
assert.match(nodeEditorSource, /if \(generatorNode\) \{\s*markDetail\(card\.querySelector\('\[data-node-control="generator-fields"\]'\)\);\s*markDetail\(countSplitPreview\);/);
assert.match(indexHtml, /data-node-control="details-btn"[^>]*aria-expanded="false"/);
assert.match(indexHtml, /data-node-control="summary"/);
assert.match(styleSource, /\.canvas-node-card\[data-compact="true"\]:not\(\[data-details-open="true"\]\) \[data-node-detail="true"\] \{[\s\S]*?display: none !important;/);
assert.match(styleSource, /\.canvas-node-card\[data-details-open="true"\] > \.canvas-node-fields \{[\s\S]*?position: absolute;/);
assert.match(styleSource, /\.canvas-node-card\[data-selected="true"\] > \.canvas-node-header \.node-details-btn:not\(\[hidden\]\)/);

// A04/A05 empty prompt blocking and failure recovery
assert.match(schedulerSource, /RequiresPositivePrompt\(gen, prof, inputs\)/);
assert.match(schedulerSource, /throw Error\("missing-prompt", "缺少提示词，未提交。"\)/);
assert.match(schedulerSource, /throw Error\("missing-prompt", "缺少提示词，未提交。请先编辑参数补充提示词。"\)/);
assert.match(schedulerSource, /private static bool RequiresPositivePrompt\(GeneratorSettings settings, ProviderProfile profile, FrozenInput\[\] inputs\)/);
assert.match(schedulerSource, /ResolveImageTaskType\(settings\.Parameters\) != "text_to_image"/);
assert.match(schedulerSource, /ResolveVideoTaskType\(settings\.Parameters\) != "text_to_video"/);
assert.match(appSource, /function validatePromptInputs\(generators, nodes\)/);
assert.match(appSource, /validatePromptInputs\(generators, nodes\);/);
assert.match(appSource, /editor\.choose\(\[empty\.id\]\);/);
assert.match(appSource, /editor\.reveal\(empty, nodeControlZoom\);/);
assert.match(appSource, /if \(editor\.selection\(\)\[0\] === empty\.id\) nodeEditor\.focus\(empty\.id\);/);
assert.match(appSource, /if \(hasReference && taskType && taskType !== 'text_to_image' && taskType !== 'generate'\) return false;/);
assert.match(appSource, /if \(hasReference && taskType && taskType !== 'text_to_video' && taskType !== 'generate'\) return false;/);
assert.match(appSource, /missingPromptNode/);
assert.match(nodeEditorSource, /function friendlyFailure\(raw\)/);
assert.match(nodeEditorSource, /failedMissingPrompt/);
assert.match(nodeEditorSource, /failedInvalidParameters/);
assert.match(nodeEditorSource, /failedTimeout/);
assert.match(nodeEditorSource, /failedNetwork/);
assert.match(indexHtml, /data-node-control="failure-actions"/);
assert.match(indexHtml, /data-node-control="task-retry-btn"[^>]*data-i18n="retryTask"/);
assert.match(indexHtml, /data-node-control="task-edit-btn"[^>]*data-i18n="editParams"/);
assert.match(indexHtml, /data-node-control="task-view-btn"[^>]*data-i18n="viewTask"/);
assert.match(indexHtml, /data-node-control="failure-note"[^>]*class="node-failure-note subtle"/);
assert.match(appSource, /onRetryTask: \(task\) => void tasks\.retryTask\(task\.taskId\)/);
assert.match(appSource, /canRunTask: \(task\) => providers\.canRun\(task\.provider\)/);
assert.match(appSource, /onEditTask: \(task\) => editTaskParameters\(task\)/);
assert.match(appSource, /onViewTask: \(task\) => tasks\.focusTask\(task\.taskId\)/);
assert.match(appSource, /function editTaskParameters\(task\)/);
assert.match(tasksPaneSource, /function focusTask\(taskId\)/);
assert.match(tasksPaneSource, /function retryTask\(taskId\)/);
assert.match(tasksPaneSource, /if \(!task \|\| !task\.provider \|\| !canRun\(task\)\) return Promise\.resolve\(\);/);
assert.match(nodeEditorSource, /taskRetryBtn\.disabled = !retryAllowed \|\| !canEdit\(\);/);
assert.match(nodeEditorSource, /failedRetryUnavailable/);

// A02 empty asset node import
assert.match(indexHtml, /data-node-control="asset-import-btn"[^>]*data-i18n="importAsset"/);
assert.match(appSource, /async function importAssetIntoNode\(nodeId, kind = 'all'\)/);
assert.match(appSource, /request\('desktop\.pickAsset', \{ kind: requestedKind \}\)/);
assert.match(appSource, /call\('assets\.importFile'/);
assert.match(nodeEditorSource, /onImportAssetNode\?\.\(id, current\?\.assetKind \|\| 'all'\)/);
assert.match(appSource, /state\.project = imported\.project;/);
assert.match(appSource, /state\.assetsById = new Map\(\(imported\.project\.assets \?\? \[\]\)\.map/);
assert.doesNotMatch(appSource, /importAssetIntoNode[\s\S]{0,1400}loadProject\(imported\.project/);

// A06 notice auto hide with details reopen
assert.match(appSource, /const noticeAutoHideMs = 8000;/);
assert.match(appSource, /const isError = !noticeEl\.dataset\.kind \|\| noticeEl\.dataset\.kind === 'error';/);
assert.match(appSource, /if \(isError && noticeReopenEl && lastNoticeText\)/);
assert.match(appSource, /const noticeObserver = new MutationObserver\(scheduleNoticeAutoHide\);/);
assert.match(indexHtml, /id="notice-reopen"[^>]*data-i18n="errorDetails"/);
assert.match(styleSource, /\.notice-reopen \{/);
assert.match(styleSource, /\.notice \{[\s\S]*?left: 50%;[\s\S]*?bottom: 64px;[\s\S]*?transform: translateX\(-50%\);/);
assert.match(styleSource, /\.notice-reopen \{[\s\S]*?left: 50%;[\s\S]*?bottom: 64px;[\s\S]*?transform: translateX\(-50%\);/);

// A07 output placement collision avoidance
assert.match(placementSource, /var candidates = new List<\(double X, double Y\)>/);
assert.match(placementSource, /if \(occupied\.Any\(area => area\.Overlaps\(new Area\(candidate\.X, candidate\.Y, footprintWidth, footprintHeight\)\)\)\)/);
assert.match(placementSource, /double bottom = occupied\.Count > 0/);

// A08 multi-view default angles
assert.deepEqual([...MODE1_VIEWS], ['front', 'back', 'left', 'right', 'top']);
assert.equal(MODE1_VIEWS.includes('bottom'), false);
assert.equal(MODE1_VIEWS.includes('back'), true);
assert.deepEqual([...BUILDING_VIEWS], ['front', 'back', 'left', 'right', 'top', 'left45', 'right45']);
assert.deepEqual([...MODE2_VIEWS], [...BUILDING_VIEWS, 'top45', 'bottom', 'bottom45']);
assert.deepEqual(defaultMultiViewGenData().views, [...MODE1_VIEWS]);
assert.deepEqual(viewsForMode('mode2'), [...MODE2_VIEWS]);
assert.match(contractsSource, /Mode1Views = \["front", "back", "left", "right", "top"\]/);
assert.match(contractsSource, /"front", "back", "left", "right", "top", "left45", "right45"/);
assert.match(multiviewSource, /export const BUILDING_VIEWS = \['front', 'back', 'left', 'right', 'top', 'left45', 'right45'\];/);
assert.match(indexHtml, /data-node-control="mv-gen-building"[^>]*data-i18n="mvViewsBuilding"/);
assert.match(nodeEditorSource, /mvGenBuilding\?\.addEventListener\('click'/);

// A09 count split preview
assert.match(indexHtml, /data-node-control="count-split-preview"/);
assert.match(nodeEditorSource, /function countSplitInfo\(node, count\)/);
assert.match(nodeEditorSource, /function syncCountSplitPreview\(node\)/);
assert.match(nodeEditorSource, /markDetail\(countSplitPreview\);/);
assert.match(nodeEditorSource, /countSplitReady/);
assert.match(nodeEditorSource, /countSplitWarning/);
assert.match(nodeEditorSource, /countSplitWarningNoPrompt/);
assert.match(styleSource, /\.node-split-preview\[data-state="ready"\]/);
assert.match(styleSource, /\.node-split-preview\[data-state="warning"\]/);
assert.match(styleSource, /\.canvas-node-card\[data-details-open="true"\] > \.canvas-node-fields \{[\s\S]*?max-height: min\(560px, calc\(100vh - 120px\)\);/);
assert.ok(schedulerSource.includes('Regex.Match(trimmed, @"^(\\d+)[.)、]\\s*(.+)$")'));

// A12 zoom hint and locate selected
assert.match(indexHtml, /id="zoom-hint"[^>]*data-i18n="zoomReadOnlyHint"/);
assert.match(indexHtml, /id="locate-selected"[^>]*data-i18n="locateSelectedNode"/);
assert.match(appSource, /zoomHint\.hidden = graph\.viewport\.zoom >= nodeControlZoom/);
assert.match(appSource, /byId\('locate-selected'\)\.addEventListener\('click'/);
assert.match(styleSource, /\.zoom-hint \{/);

// A13 long title tooltip
assert.match(nodeEditorSource, /titleText\.title = display;/);
assert.match(nodeEditorSource, /details\.title = fullDetail \|\| detail;/);
assert.match(nodeEditorSource, /summaryEl\.title = summary;/);
assert.match(nodeEditorSource, /option\.title = label;/);
assert.match(nodeEditorSource, /function outputMetadata\(node, info, task\)/);
assert.match(nodeEditorSource, /const detailFullText = failed \? fullDetail : \(outputMetadata\(node, info, currentTask\) \|\| fullDetail\);/);
assert.match(nodeEditorSource, /nodeFile/);
assert.match(nodeEditorSource, /nodeTaskId/);
assert.match(nodeEditorSource, /historyChannel/);
assert.match(nodeEditorSource, /historyModel/);
assert.match(styleSource, /\.canvas-node-card\[data-selected="true"\] > \.canvas-node-header \.node-details-btn:not\(\[hidden\]\) \{[\s\S]*?margin-right: 14px;/);
assert.match(styleSource, /\.node-failure-note \{/);

// A21 undoable deletion and irreversible confirmations
assert.match(localeSource, /removeNodes: '移除节点（可撤销）'/);
assert.match(localeSource, /nodesRemovedUndoable: '已移除 \{count\} 个节点，可按 Ctrl\+Z 撤销。'/);
assert.match(canvasEditorSource, /if \(notify\) onNodesRemoved\?\.\(count\);/);
assert.match(appSource, /onNodesRemoved: \(count\) => \{/);
assert.match(localeSource, /deleteProviderHint: '[^']*此操作不可撤销。'/);
assert.match(localeSource, /agentDeleteSessionHint: '[^']*此操作不可撤销。'/);
assert.match(localeSource, /assetDeleteManagedNote: '[^']*此操作不可撤销。'/);
assert.match(localeSource, /assetDeleteExternalNote: '[^']*此操作不可撤销。'/);
assert.match(localeSource, /deleteProviderHint: '[^']*This action cannot be undone\.'/);
assert.match(localeSource, /agentDeleteSessionHint: '[^']*This action cannot be undone\.'/);

// A20 empty history actions
assert.match(indexHtml, /id="queue-empty-actions"/);
assert.match(indexHtml, /id="queue-empty-active"[^>]*data-i18n="viewActiveTasks"/);
assert.match(indexHtml, /id="queue-empty-generator"[^>]*data-i18n="openGeneratorNode"/);
assert.match(tasksPaneSource, /if \(emptyActions\) emptyActions\.hidden = !\(history && nodes\.length === 0\);/);
assert.match(appSource, /function openGeneratorForTasks\(\)/);

// Node defaults
assert.equal(newCanvasNode('image-asset', (key) => key).assetKind, 'image');
assert.equal(newCanvasNode('video-asset', (key) => key).assetKind, 'video');
assert.equal(newCanvasNode('model-asset', (key) => key).assetKind, 'model');

// Locale keys present in both languages
const localeKeys = [
  'mvViewsBuilding', 'zoomReadOnlyHint', 'locateSelectedNode', 'nodeDetails', 'nodeSummaryEmptyPrompt',
  'nodeFile', 'nodeTaskId', 'failedRetryLegacy', 'failedRetryUnavailable',
  'nodeSummaryEmptyAsset', 'nodeSummaryUnconfigured', 'nodeSummaryAgent', 'nodeCountUnit',
  'countSplitSummaryReady', 'countSplitSummaryWarning', 'countSplitReady', 'countSplitWarning',
  'countSplitWarningNoPrompt', 'editParams', 'viewTask', 'failedMissingPrompt', 'failedInvalidParameters',
  'failedTimeout', 'failedNetwork', 'failedReasonUnknown', 'errorDetails', 'nodesRemovedUndoable',
  'viewActiveTasks', 'openGeneratorNode', 'missingPromptNode', 'missingPromptPrompt', 'importAsset',
];
for (const language of ['zh-CN', 'en-US']) {
  for (const key of localeKeys) {
    const value = translate(language, key);
    assert.ok(value && value !== key, `${language} is missing locale key ${key}`);
  }
}

// Version 0.7.3 synchronized in the four version anchors and docs
assert.match(buildProps, /<Version>0\.7\.3<\/Version>/);
assert.match(mcpSource, /\?\? "0\.7\.3"/);
assert.match(bridgeSource, /\?\? "0\.7\.3"/);
assert.match(settingsSource, /\|\| '0\.7\.3'/);
assert.match(appSource, /appVersion: '0\.7\.3'/);
assert.match(appSource, /appVersion \|\| '0\.7\.3'/);
assert.match(indexHtml, /Apeiform v0\.7\.3/);
assert.match(readme, /`v0\.7\.3`/);
assert.match(project, /`v0\.7\.3`/);
assert.match(changelog, /^# 更新日志\s+## v0\.7\.3/m);

console.log('verify-v073.mjs: selection, minimal nodes, failure recovery, A02/A06/A07/A08/A09/A12/A13/A21, locale, and version assertions passed.');
