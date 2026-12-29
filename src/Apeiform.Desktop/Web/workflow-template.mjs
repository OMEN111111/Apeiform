export const WORKFLOW_STAGE_TYPES = [
  'reference',
  'concept',
  'orthographic',
  'modular_split',
  'asset_production',
  'material',
  'assembly_preview',
];

export const WORKFLOW_STAGE_STATUSES = [
  'pending',
  'in_progress',
  'awaiting_review',
  'completed',
  'blocked',
];

export const CONFIRMATION_GATE_CODES = ['G1', 'G2', 'G3', 'G4', 'G5', 'G6', 'G7', 'G8'];

export const CONFIRMATION_GATE_STATUSES = ['pending', 'approved', 'rejected'];

function defaultId() {
  return globalThis.crypto?.randomUUID?.()
    ?? `${Date.now().toString(16)}-${Math.random().toString(16).slice(2, 10)}-4000-8000-${Math.random().toString(16).slice(2, 14)}`;
}

/**
 * Builds an isolated, non-overlapping modular modeling production workflow template instance:
 * Row 1: 参考图 → G1 → 概念图 → G2 → 三视图 → G3 → 模块拆分
 * Row 2: 资产清单 Manifest → G4 清单审批 → 资产获取/定制建模 → G6 单模块质检 → 材质 → 拼装预览 → G7 拼装确认
 *
 * Every call generates brand-new independent UUIDs for templateInstanceId, groupId, nodes and edges,
 * bound to its own manifestId so multiple instances never pollute each other.
 */
export function buildModularWorkflowTemplate({
  manifestId,
  manifestName = '模块化资产清单',
  existingNodes = [],
  instanceNumber = 1,
  text = (k) => k,
  createId = defaultId,
}) {
  const templateInstanceId = createId();
  const groupId = createId();

  let baseX = 80;
  let baseY = 96;
  if (Array.isArray(existingNodes) && existingNodes.length > 0) {
    let maxBottom = -Infinity;
    let minLeft = Infinity;
    for (const n of existingNodes) {
      if (!n || typeof n.x !== 'number' || typeof n.y !== 'number') continue;
      minLeft = Math.min(minLeft, n.x);
      maxBottom = Math.max(maxBottom, n.y + (n.height || 160));
    }
    if (Number.isFinite(maxBottom)) {
      baseX = Number.isFinite(minLeft) ? Math.max(60, Math.round(minLeft)) : 80;
      baseY = Math.round(maxBottom + 110);
    }
  }

  const stageW = 236;
  const stageH = 180;
  const gateW = 236;
  const gateH = 204;
  const manifestW = 320;
  const manifestH = 248;
  const gapX = 44;
  const rowGapY = 86;

  const row1Y = baseY + 52;
  const row2Y = row1Y + Math.max(stageH, gateH) + rowGapY;

  const idRef = createId();
  const idG1 = createId();
  const idConcept = createId();
  const idG2 = createId();
  const idOrtho = createId();
  const idG3 = createId();
  const idSplit = createId();

  const idManifest = createId();
  const idG4 = createId();
  const idProd = createId();
  const idG6 = createId();
  const idMat = createId();
  const idAsm = createId();
  const idG7 = createId();

  const step1 = stageW + gapX;
  const x = (col, extra = 0) => Math.round(baseX + 28 + col * step1 + extra);

  const stageNode = (id, col, y, stageType, titleKey, notesKey) => ({
    id,
    kind: 'stage',
    groupId,
    x: x(col),
    y,
    width: stageW,
    height: stageH,
    title: text(titleKey),
    stageTag: stageType,
    stage: {
      stageType,
      status: stageType === 'reference' ? 'in_progress' : 'pending',
      manifestId,
      notes: text(notesKey),
      templateInstanceId,
    },
  });

  const gateNode = (id, px, y, gateCode, titleKey) => ({
    id,
    kind: 'gate',
    groupId,
    x: px,
    y,
    width: gateW,
    height: gateH,
    title: text(titleKey),
    stageTag: `gate-${gateCode.toLowerCase()}`,
    gate: {
      gateCode,
      status: 'pending',
      manifestId,
      notes: '',
      lastDecidedAt: null,
      lastDecidedBy: null,
      templateInstanceId,
    },
  });

  const row1Nodes = [
    stageNode(idRef, 0, row1Y, 'reference', 'stage_reference', 'stageHint_reference'),
    gateNode(idG1, x(1), row1Y, 'G1', 'gateTitle_G1'),
    stageNode(idConcept, 2, row1Y, 'concept', 'stage_concept', 'stageHint_concept'),
    gateNode(idG2, x(3), row1Y, 'G2', 'gateTitle_G2'),
    stageNode(idOrtho, 4, row1Y, 'orthographic', 'stage_orthographic', 'stageHint_orthographic'),
    gateNode(idG3, x(5), row1Y, 'G3', 'gateTitle_G3'),
    stageNode(idSplit, 6, row1Y, 'modular_split', 'stage_modular_split', 'stageHint_modular_split'),
  ];

  const mShift = manifestW - stageW;
  const row2Nodes = [
    {
      id: idManifest,
      kind: 'manifest',
      groupId,
      x: x(0),
      y: row2Y,
      width: manifestW,
      height: manifestH,
      title: manifestName,
      stageTag: 'manifest',
      manifest: { manifestId },
    },
    gateNode(idG4, x(1, mShift), row2Y, 'G4', 'gateTitle_G4'),
    {
      ...stageNode(idProd, 2, row2Y, 'asset_production', 'stage_asset_production', 'stageHint_asset_production'),
      x: x(2, mShift),
    },
    gateNode(idG6, x(3, mShift), row2Y, 'G6', 'gateTitle_G6'),
    {
      ...stageNode(idMat, 4, row2Y, 'material', 'stage_material', 'stageHint_material'),
      x: x(4, mShift),
    },
    {
      ...stageNode(idAsm, 5, row2Y, 'assembly_preview', 'stage_assembly_preview', 'stageHint_assembly_preview'),
      x: x(5, mShift),
    },
    gateNode(idG7, x(6, mShift), row2Y, 'G7', 'gateTitle_G7'),
  ];

  const contentNodes = [...row1Nodes, ...row2Nodes];
  let minX = Infinity;
  let minY = Infinity;
  let maxR = -Infinity;
  let maxB = -Infinity;
  for (const n of contentNodes) {
    minX = Math.min(minX, n.x);
    minY = Math.min(minY, n.y);
    maxR = Math.max(maxR, n.x + n.width);
    maxB = Math.max(maxB, n.y + n.height);
  }

  const groupNode = {
    id: groupId,
    kind: 'group',
    title: `${text('workflowTemplateGroupTitle')} #${instanceNumber}`,
    x: minX - 28,
    y: minY - 56,
    width: (maxR - minX) + 56,
    height: (maxB - minY) + 84,
    collapsed: false,
  };

  const edges = [
    { from: idRef, to: idG1, kind: 'gate' },
    { from: idG1, to: idConcept, kind: 'workflow' },
    { from: idConcept, to: idG2, kind: 'gate' },
    { from: idG2, to: idOrtho, kind: 'workflow' },
    { from: idOrtho, to: idG3, kind: 'gate' },
    { from: idG3, to: idSplit, kind: 'workflow' },
    { from: idSplit, to: idManifest, kind: 'workflow' },
    { from: idManifest, to: idG4, kind: 'gate' },
    { from: idG4, to: idProd, kind: 'workflow' },
    { from: idProd, to: idG6, kind: 'gate' },
    { from: idG6, to: idMat, kind: 'workflow' },
    { from: idMat, to: idAsm, kind: 'workflow' },
    { from: idAsm, to: idG7, kind: 'gate' },
  ];

  return {
    templateInstanceId,
    manifestId,
    groupId,
    manifestNodeId: idManifest,
    nodes: [groupNode, ...contentNodes],
    edges,
  };
}
