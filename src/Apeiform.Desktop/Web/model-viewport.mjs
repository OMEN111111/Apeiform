const SKY_VERT = `#version 300 es
precision highp float;
out vec2 vNdc;
void main() {
  vec2 pos = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
  vNdc = pos;
  gl_Position = vec4(pos, 0.9999, 1.0);
}`;

const SKY_FRAG = `#version 300 es
precision highp float;
in vec2 vNdc;
uniform mat4 uInvViewProj;
uniform int uBgMode;
uniform int uHdriPreset;
uniform float uHdriRot;
uniform float uHdriBright;
out vec4 outColor;

vec3 sampleHdri(vec3 dir, int preset, float rot, float bright) {
  float c = cos(rot), s = sin(rot);
  vec3 d = normalize(vec3(dir.x * c - dir.z * s, dir.y, dir.x * s + dir.z * c));
  float y = clamp(d.y, -1.0, 1.0);
  float az = atan(d.z, d.x);
  vec3 skyTop, horizon, ground;
  vec3 sunDir = normalize(vec3(0.65, 0.55, 0.45));
  vec3 sunCol = vec3(1.15, 1.02, 0.85);
  if (preset == 1) { // outdoor
    skyTop = vec3(0.16, 0.36, 0.66); horizon = vec3(0.66, 0.78, 0.88); ground = vec3(0.22, 0.20, 0.17);
  } else if (preset == 2) { // sunset
    skyTop = vec3(0.14, 0.16, 0.34); horizon = vec3(0.88, 0.46, 0.28); ground = vec3(0.14, 0.11, 0.12);
    sunDir = normalize(vec3(0.85, 0.20, 0.35)); sunCol = vec3(1.4, 0.68, 0.35);
  } else if (preset == 3) { // contrast
    skyTop = vec3(0.05, 0.07, 0.10); horizon = vec3(0.24, 0.28, 0.33); ground = vec3(0.04, 0.04, 0.05);
    sunCol = vec3(1.6, 1.6, 1.6);
  } else { // studio
    skyTop = vec3(0.26, 0.30, 0.34); horizon = vec3(0.46, 0.50, 0.54); ground = vec3(0.14, 0.16, 0.18);
  }
  vec3 col = y >= 0.0 ? mix(horizon, skyTop, pow(y, 0.55)) : mix(horizon * 0.65, ground, pow(-y, 0.5));
  float softBoxes = smoothstep(0.4, 0.9, sin(az * 2.0 + 0.4)) * smoothstep(0.1, 0.5, y) * (preset == 0 || preset == 3 ? 0.35 : 0.0);
  float sun = pow(max(dot(d, sunDir), 0.0), 48.0);
  return (col + vec3(softBoxes) + sunCol * sun * 0.75) * bright;
}

void main() {
  if (uBgMode == 1 || uBgMode == 2) {
    outColor = vec4(0.086, 0.102, 0.094, 1.0);
    return;
  }
  vec4 p0 = uInvViewProj * vec4(vNdc, -1.0, 1.0);
  vec4 p1 = uInvViewProj * vec4(vNdc, 1.0, 1.0);
  vec3 dir = normalize(p1.xyz / p1.w - p0.xyz / p0.w);
  vec3 col = sampleHdri(dir, uHdriPreset, uHdriRot, uHdriBright);
  outColor = vec4(pow(clamp(col, 0.0, 1.0), vec3(1.0 / 2.2)), 1.0);
}`;

const GRID_VERT = `#version 300 es
precision highp float;
layout(location = 0) in vec3 aPos;
uniform mat4 uViewProj;
out vec3 vWorld;
void main() {
  vWorld = aPos;
  gl_Position = uViewProj * vec4(aPos, 1.0);
}`;

const GRID_FRAG = `#version 300 es
precision highp float;
in vec3 vWorld;
uniform float uRadius;
out vec4 outColor;
void main() {
  float stepSize = max(0.1, uRadius * 0.25);
  vec2 coord = vWorld.xz / stepSize;
  vec2 grid = abs(fract(coord - 0.5) - 0.5) / max(fwidth(coord), vec2(0.001));
  float line = 1.0 - min(min(grid.x, grid.y), 1.0);
  float dist = length(vWorld.xz) / max(uRadius * 2.4, 0.001);
  float fade = clamp(1.0 - dist, 0.0, 1.0);
  vec3 col = mix(vec3(0.086, 0.102, 0.094), vec3(0.32, 0.42, 0.34), line * fade * 0.65);
  outColor = vec4(col, line * fade * 0.65);
}`;

const MESH_VERT = `#version 300 es
precision highp float;
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUv;
layout(location = 3) in vec3 aColor;
uniform mat4 uViewProj;
uniform mat4 uModel;
uniform mat3 uNormalMat;
out vec3 vWorldPos;
out vec3 vNormal;
out vec2 vUv;
out vec3 vColor;
void main() {
  vec4 wp = uModel * vec4(aPos, 1.0);
  vWorldPos = wp.xyz;
  vNormal = normalize(uNormalMat * aNormal);
  vUv = aUv;
  vColor = aColor;
  gl_Position = uViewProj * wp;
}`;

const MESH_FRAG = `#version 300 es
precision highp float;
in vec3 vWorldPos;
in vec3 vNormal;
in vec2 vUv;
in vec3 vColor;

uniform vec3 uCamPos;
uniform int uMode; // 0:pbr, 1:clay, 2:wire, 3:shaded+wire, 4:normal, 5:uv, 6:channel, 7:vertexColor
uniform int uChannel; // 0:albedo, 1:metallic, 2:roughness, 3:ao, 4:emissive
uniform int uWirePass;
uniform vec4 uBaseColor;
uniform float uMetallic;
uniform float uRoughness;
uniform vec3 uEmissive;
uniform int uHasTex;
uniform sampler2D uTex;
uniform int uHasOrmTex;
uniform sampler2D uOrmTex;
uniform int uHasNormalTex;
uniform sampler2D uNormalTex;
uniform float uNormalScale;
uniform int uHasAoTex;
uniform sampler2D uAoTex;
uniform float uAoStrength;
uniform int uHasEmissiveTex;
uniform sampler2D uEmissiveTex;
uniform int uHasUv;
uniform int uHasVertexColor;
uniform int uHdriPreset;
uniform float uHdriRot;
uniform float uHdriBright;

out vec4 outColor;

vec3 toLinear(vec3 c) {
  return pow(max(c, vec3(0.0)), vec3(2.2));
}

vec3 toSrgb(vec3 c) {
  return pow(clamp(c, vec3(0.0), vec3(1.0)), vec3(1.0 / 2.2));
}

vec3 acesToneMap(vec3 x) {
  return (x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14);
}

vec3 perturbNormal(vec3 N, vec3 pos, vec2 uv) {
  vec3 mapN = texture(uNormalTex, uv).xyz * 2.0 - 1.0;
  mapN.xy *= uNormalScale;
  vec3 dp1 = dFdx(pos);
  vec3 dp2 = dFdy(pos);
  vec2 duv1 = dFdx(uv);
  vec2 duv2 = dFdy(uv);
  float det = duv1.x * duv2.y - duv1.y * duv2.x;
  if (abs(det) < 1e-7) return N;
  vec3 dp2perp = cross(dp2, N);
  vec3 dp1perp = cross(N, dp1);
  vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
  vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
  float invmax = inversesqrt(max(dot(T, T), dot(B, B)) + 1e-8);
  return normalize(mat3(T * invmax, B * invmax, N) * mapN);
}

vec3 envIrradiance(vec3 n, int preset, float rot, float bright) {
  float c = cos(rot), s = sin(rot);
  vec3 r = vec3(n.x * c - n.z * s, n.y, n.x * s + n.z * c);
  vec3 top = preset == 1 ? vec3(0.45, 0.65, 0.95) : preset == 2 ? vec3(0.75, 0.45, 0.35) : vec3(0.72, 0.76, 0.80);
  vec3 bot = preset == 1 ? vec3(0.20, 0.18, 0.15) : vec3(0.18, 0.20, 0.22);
  return mix(bot, top, r.y * 0.5 + 0.5) * bright;
}

void main() {
  if (uWirePass == 1) {
    vec3 wCol = uMode == 2 ? vec3(0.77, 0.94, 0.58) : vec3(0.08, 0.12, 0.10);
    outColor = vec4(wCol, 1.0);
    return;
  }

  vec3 geomN = normalize(gl_FrontFacing ? vNormal : -vNormal);
  vec3 N = (uHasNormalTex == 1 && uHasUv == 1 && uMode != 1) ? perturbNormal(geomN, vWorldPos, vUv) : geomN;
  vec3 V = normalize(uCamPos - vWorldPos);
  vec4 texCol = (uHasTex == 1 && uHasUv == 1) ? texture(uTex, vUv) : vec4(1.0);
  vec3 albedo = uBaseColor.rgb * (uHasTex == 1 ? toLinear(texCol.rgb) : vec3(1.0));
  if (uHasVertexColor == 1 && uHasTex == 0) albedo *= vColor;

  vec3 orm = (uHasOrmTex == 1 && uHasUv == 1) ? texture(uOrmTex, vUv).rgb : vec3(1.0);
  float metal = clamp(uMetallic * (uHasOrmTex == 1 ? orm.b : 1.0), 0.0, 1.0);
  float rough = clamp(uRoughness * (uHasOrmTex == 1 ? orm.g : 1.0), 0.045, 1.0);
  float aoSample = (uHasAoTex == 1 && uHasUv == 1) ? texture(uAoTex, vUv).r : (uHasOrmTex == 1 ? orm.r : 1.0);
  float ao = mix(1.0, aoSample, uAoStrength);
  vec3 emissiveCol = uEmissive * ((uHasEmissiveTex == 1 && uHasUv == 1) ? toLinear(texture(uEmissiveTex, vUv).rgb) : vec3(1.0));

  if (uMode == 1) { // clay
    vec3 l1 = normalize(vec3(0.6, 0.8, 0.5));
    vec3 l2 = normalize(vec3(-0.7, 0.3, -0.4));
    float d = max(dot(N, l1), 0.0) * 0.75 + max(dot(N, l2), 0.0) * 0.25 + 0.22;
    vec3 col = vec3(0.74, 0.72, 0.69) * d * clamp(uHdriBright, 0.4, 2.0);
    outColor = vec4(toSrgb(col), 1.0);
    return;
  }
  if (uMode == 4) { // normal
    outColor = vec4(N * 0.5 + 0.5, 1.0);
    return;
  }
  if (uMode == 5) { // uv
    if (uHasUv == 0) {
      outColor = vec4(0.35, 0.20, 0.20, 1.0);
      return;
    }
    vec2 cell = floor(fract(vUv) * 8.0);
    float checker = mod(cell.x + cell.y, 2.0) * 0.18 + 0.82;
    outColor = vec4(vec3(fract(vUv.x), fract(vUv.y), 0.25) * checker, 1.0);
    return;
  }
  if (uMode == 6) { // channel
    if (uChannel == 0) outColor = vec4(toSrgb(albedo), 1.0);
    else if (uChannel == 1) outColor = vec4(vec3(metal), 1.0);
    else if (uChannel == 2) outColor = vec4(vec3(rough), 1.0);
    else if (uChannel == 3) outColor = vec4(vec3(ao), 1.0);
    else outColor = vec4(toSrgb(emissiveCol), 1.0);
    return;
  }
  if (uMode == 7) { // vertex-color
    if (uHasVertexColor == 0) {
      vec2 p = floor(vWorldPos.xy * 6.0);
      float c = mod(p.x + p.y, 2.0) * 0.15 + 0.22;
      outColor = vec4(vec3(c), 1.0);
    } else {
      outColor = vec4(vColor, 1.0);
    }
    return;
  }

  // PBR & shaded+wireframe (GGX + Schlick Fresnel + ACES)
  float rot = uHdriRot;
  vec3 L = normalize(vec3(0.65 * cos(rot) - 0.45 * sin(rot), 0.72, 0.65 * sin(rot) + 0.45 * cos(rot)));
  vec3 L2 = normalize(vec3(-0.65 * cos(rot) + 0.35 * sin(rot), 0.35, -0.55));
  vec3 H = normalize(L + V);
  float ndotl = max(dot(N, L), 0.0);
  float ndotl2 = max(dot(N, L2), 0.0);
  float ndotv = max(dot(N, V), 0.001);
  float ndoth = max(dot(N, H), 0.0);
  float vdoth = max(dot(V, H), 0.0);

  vec3 F0 = mix(vec3(0.04), albedo, metal);
  vec3 F = F0 + (1.0 - F0) * pow(1.0 - vdoth, 5.0);
  float a = rough * rough;
  float a2 = a * a;
  float denom = ndoth * ndoth * (a2 - 1.0) + 1.0;
  float D = a2 / (3.14159265 * denom * denom + 1e-6);
  float k = (rough + 1.0) * (rough + 1.0) / 8.0;
  float G = (ndotv / (ndotv * (1.0 - k) + k)) * (ndotl / (ndotl * (1.0 - k) + k + 1e-5));
  vec3 spec = (D * G * F) / (4.0 * ndotv * ndotl + 1e-4);
  vec3 kD = (1.0 - F) * (1.0 - metal);

  vec3 direct = (kD * albedo / 3.14159265 + spec) * ndotl * uHdriBright * 2.4;
  vec3 fill = kD * albedo * (ndotl2 * 0.45 * uHdriBright);
  vec3 amb = envIrradiance(N, uHdriPreset, uHdriRot, uHdriBright) * albedo * (1.0 - metal * 0.65) * 0.52 * ao;
  vec3 reflSpec = envIrradiance(reflect(-V, N), uHdriPreset, uHdriRot, uHdriBright) * mix(F0, vec3(1.0), 0.25) * (1.0 - rough * 0.85) * 0.35 * ao;
  vec3 col = acesToneMap(direct + fill + amb + reflSpec + emissiveCol);
  outColor = vec4(toSrgb(col), 1.0);
}`;

function mat4Identity() {
  return new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
}

function mat4Multiply(a, b) {
  const out = new Float32Array(16);
  for (let c = 0; c < 4; c++) {
    for (let r = 0; r < 4; r++) {
      out[c * 4 + r] =
        a[0 * 4 + r] * b[c * 4 + 0] +
        a[1 * 4 + r] * b[c * 4 + 1] +
        a[2 * 4 + r] * b[c * 4 + 2] +
        a[3 * 4 + r] * b[c * 4 + 3];
    }
  }
  return out;
}

function mat4Perspective(fovY, aspect, near, far) {
  const f = 1 / Math.tan(fovY / 2);
  const nf = 1 / (near - far);
  return new Float32Array([
    f / aspect, 0, 0, 0,
    0, f, 0, 0,
    0, 0, (far + near) * nf, -1,
    0, 0, 2 * far * near * nf, 0,
  ]);
}

function mat4LookAt(eye, target, up) {
  let zx = eye[0] - target[0], zy = eye[1] - target[1], zz = eye[2] - target[2];
  let len = Math.hypot(zx, zy, zz) || 1;
  zx /= len; zy /= len; zz /= len;
  let xx = up[1] * zz - up[2] * zy;
  let xy = up[2] * zx - up[0] * zz;
  let xz = up[0] * zy - up[1] * zx;
  len = Math.hypot(xx, xy, xz) || 1;
  xx /= len; xy /= len; xz /= len;
  const yx = zy * xz - zz * xy;
  const yy = zz * xx - zx * xz;
  const yz = zx * xy - zy * xx;
  return new Float32Array([
    xx, yx, zx, 0,
    xy, yy, zy, 0,
    xz, yz, zz, 0,
    -(xx * eye[0] + xy * eye[1] + xz * eye[2]),
    -(yx * eye[0] + yy * eye[1] + yz * eye[2]),
    -(zx * eye[0] + zy * eye[1] + zz * eye[2]),
    1,
  ]);
}

function mat4Invert(m) {
  const inv = new Float32Array(16);
  inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
  inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
  inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
  inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];
  inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
  inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
  inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
  inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];
  inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
  inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
  inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
  inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];
  inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
  inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
  inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
  inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];
  let det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
  if (!det) return mat4Identity();
  det = 1 / det;
  for (let i = 0; i < 16; i++) inv[i] *= det;
  return inv;
}

function nodeTransform(node) {
  if (Array.isArray(node.matrix) && node.matrix.length === 16) return new Float32Array(node.matrix);
  const [tx, ty, tz] = node.translation ?? [0, 0, 0];
  const [qx, qy, qz, qw] = node.rotation ?? [0, 0, 0, 1];
  const [sx, sy, sz] = node.scale ?? [1, 1, 1];
  const x2 = qx + qx, y2 = qy + qy, z2 = qz + qz;
  const xx = qx * x2, xy = qx * y2, xz = qx * z2;
  const yy = qy * y2, yz = qy * z2, zz = qz * z2;
  const wx = qw * x2, wy = qw * y2, wz = qw * z2;
  return new Float32Array([
    (1 - (yy + zz)) * sx, (xy + wz) * sx, (xz - wy) * sx, 0,
    (xy - wz) * sy, (1 - (xx + zz)) * sy, (yz + wx) * sy, 0,
    (xz + wy) * sz, (yz - wx) * sz, (1 - (xx + yy)) * sz, 0,
    tx, ty, tz, 1,
  ]);
}

function parseGlbBuffer(buffer) {
  const view = new DataView(buffer);
  if (view.byteLength < 20 || view.getUint32(0, true) !== 0x46546c67) throw new Error('Invalid GLB header');
  let offset = 12, jsonBytes = null, binBytes = new Uint8Array(0);
  while (offset + 8 <= view.byteLength) {
    const len = view.getUint32(offset, true);
    const type = view.getUint32(offset + 4, true);
    offset += 8;
    if (type === 0x4e4f534a && !jsonBytes) jsonBytes = new Uint8Array(buffer, offset, len);
    else if (type === 0x004e4942 && binBytes.length === 0) binBytes = new Uint8Array(buffer, offset, len);
    offset += len;
  }
  const doc = JSON.parse(new TextDecoder().decode(jsonBytes));
  const views = doc.bufferViews ?? [];
  const accessors = doc.accessors ?? [];

  const readAttr = (accIdx, comps) => {
    const acc = accessors[accIdx];
    if (!acc) return null;
    const count = acc.count ?? 0;
    const bv = views[acc.bufferView];
    if (!bv) return new Float32Array(count * comps);
    const compType = acc.componentType ?? 5126;
    const compBytes = compType === 5126 ? 4 : (compType === 5123 || compType === 5122) ? 2 : 1;
    const norm = !!acc.normalized;
    const stride = bv.byteStride ?? compBytes * comps;
    const start = binBytes.byteOffset + (bv.byteOffset ?? 0) + (acc.byteOffset ?? 0);
    if (compType === 5126 && stride === comps * 4) {
      if (start % 4 === 0) return new Float32Array(binBytes.buffer, start, count * comps);
      const copy = new Uint8Array(count * comps * 4);
      copy.set(new Uint8Array(binBytes.buffer, start, copy.length));
      return new Float32Array(copy.buffer);
    }
    const dv = new DataView(binBytes.buffer, start);
    const out = new Float32Array(count * comps);
    for (let i = 0; i < count; i++) {
      const row = i * stride;
      for (let c = 0; c < comps; c++) {
        const off = row + c * compBytes;
        let v = 0;
        if (compType === 5126) v = dv.getFloat32(off, true);
        else if (compType === 5123) { v = dv.getUint16(off, true); if (norm) v /= 65535; }
        else if (compType === 5122) { v = dv.getInt16(off, true); if (norm) v = Math.max(-1, v / 32767); }
        else if (compType === 5121) { v = dv.getUint8(off); if (norm) v /= 255; }
        else if (compType === 5120) { v = dv.getInt8(off); if (norm) v = Math.max(-1, v / 127); }
        out[i * comps + c] = v;
      }
    }
    return out;
  };

  const readIndices = (accIdx, vCount) => {
    if (accIdx === undefined || accIdx === null) {
      const seq = new Uint32Array(vCount);
      for (let i = 0; i < vCount; i++) seq[i] = i;
      return seq;
    }
    const acc = accessors[accIdx];
    const bv = views[acc.bufferView];
    const compType = acc.componentType ?? 5123;
    const compBytes = compType === 5125 ? 4 : compType === 5123 ? 2 : 1;
    const stride = bv.byteStride ?? compBytes;
    const start = binBytes.byteOffset + (bv.byteOffset ?? 0) + (acc.byteOffset ?? 0);
    if (compType === 5125 && stride === 4 && start % 4 === 0) {
      return new Uint32Array(binBytes.buffer, start, acc.count);
    }
    if (compType === 5123 && stride === 2 && start % 2 === 0) {
      const u16 = new Uint16Array(binBytes.buffer, start, acc.count);
      const out = new Uint32Array(acc.count);
      out.set(u16);
      return out;
    }
    const dv = new DataView(binBytes.buffer, start);
    const out = new Uint32Array(acc.count);
    for (let i = 0; i < acc.count; i++) {
      const off = i * stride;
      out[i] = compType === 5125 ? dv.getUint32(off, true) : compType === 5123 ? dv.getUint16(off, true) : dv.getUint8(off);
    }
    return out;
  };

  const referencedImages = new Set();
  const resolveImg = (texRef) => {
    const texIdx = texRef?.index;
    const imgIdx = texIdx !== undefined ? doc.textures?.[texIdx]?.source : undefined;
    if (imgIdx !== undefined && imgIdx !== null) referencedImages.add(imgIdx);
    return imgIdx ?? null;
  };

  const materials = (doc.materials ?? []).map((m) => {
    const pbr = m.pbrMetallicRoughness ?? {};
    return {
      baseColor: pbr.baseColorFactor ?? [1, 1, 1, 1],
      metallic: pbr.metallicFactor ?? 0.1,
      roughness: pbr.roughnessFactor ?? 0.6,
      emissive: m.emissiveFactor ?? [0, 0, 0],
      imageIndex: resolveImg(pbr.baseColorTexture),
      ormImageIndex: resolveImg(pbr.metallicRoughnessTexture),
      normalImageIndex: resolveImg(m.normalTexture),
      normalScale: m.normalTexture?.scale ?? 1,
      aoImageIndex: resolveImg(m.occlusionTexture),
      aoStrength: m.occlusionTexture?.strength ?? 1,
      emissiveImageIndex: resolveImg(m.emissiveTexture),
    };
  });
  if (!materials.length) {
    materials.push({
      baseColor: [0.8, 0.8, 0.8, 1], metallic: 0.1, roughness: 0.65, emissive: [0, 0, 0],
      imageIndex: null, ormImageIndex: null, normalImageIndex: null, normalScale: 1, aoImageIndex: null, aoStrength: 1, emissiveImageIndex: null,
    });
  }

  const texturesRaw = [];
  (doc.images ?? []).forEach((img, idx) => {
    if (!referencedImages.has(idx) || img.bufferView === undefined) { texturesRaw.push(null); return; }
    const bv = views[img.bufferView];
    const bytes = binBytes.subarray(bv.byteOffset ?? 0, (bv.byteOffset ?? 0) + bv.byteLength);
    texturesRaw.push({ bytes, mime: img.mimeType || 'image/png' });
  });

  const instances = [];
  const visit = (nodeIdx, parentMat) => {
    const node = doc.nodes?.[nodeIdx];
    if (!node) return;
    const world = mat4Multiply(parentMat, nodeTransform(node));
    if (node.mesh !== undefined) instances.push({ meshIdx: node.mesh, world });
    for (const c of node.children ?? []) visit(c, world);
  };
  const rootScene = doc.scenes?.[doc.scene ?? 0];
  if (rootScene?.nodes?.length) {
    for (const r of rootScene.nodes) visit(r, mat4Identity());
  } else {
    (doc.meshes ?? []).forEach((_, idx) => instances.push({ meshIdx: idx, world: mat4Identity() }));
  }

  const primitives = [];
  let minX = Infinity, minY = Infinity, minZ = Infinity, maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;
  for (const { meshIdx, world } of instances) {
    const mesh = doc.meshes?.[meshIdx];
    if (!mesh) continue;
    for (const prim of mesh.primitives ?? []) {
      const posIdx = prim.attributes?.POSITION;
      if (posIdx === undefined) continue;
      const pos = readAttr(posIdx, 3);
      const vCount = pos.length / 3;
      const indices = readIndices(prim.indices, vCount);
      let nrm = prim.attributes.NORMAL !== undefined ? readAttr(prim.attributes.NORMAL, 3) : null;
      if (!nrm) {
        nrm = new Float32Array(pos.length);
        for (let i = 0; i + 2 < indices.length; i += 3) {
          const a = indices[i] * 3, b = indices[i + 1] * 3, c = indices[i + 2] * 3;
          const ux = pos[b] - pos[a], uy = pos[b + 1] - pos[a + 1], uz = pos[b + 2] - pos[a + 2];
          const vx = pos[c] - pos[a], vy = pos[c + 1] - pos[a + 1], vz = pos[c + 2] - pos[a + 2];
          const nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
          for (const k of [a, b, c]) { nrm[k] += nx; nrm[k + 1] += ny; nrm[k + 2] += nz; }
        }
        for (let i = 0; i < nrm.length; i += 3) {
          const l = Math.hypot(nrm[i], nrm[i + 1], nrm[i + 2]) || 1;
          nrm[i] /= l; nrm[i + 1] /= l; nrm[i + 2] /= l;
        }
      }
      const hasUv = prim.attributes.TEXCOORD_0 !== undefined;
      const uvs = hasUv ? readAttr(prim.attributes.TEXCOORD_0, 2) : new Float32Array(vCount * 2);
      const colAcc = prim.attributes.COLOR_0 !== undefined ? accessors[prim.attributes.COLOR_0] : null;
      const hasVertexColor = !!colAcc;
      let cols;
      if (colAcc) {
        const comps = colAcc.type === 'VEC4' ? 4 : 3;
        const rawCols = readAttr(prim.attributes.COLOR_0, comps);
        if (comps === 3) cols = rawCols;
        else {
          cols = new Float32Array(vCount * 3);
          for (let i = 0; i < vCount; i++) { cols[i * 3] = rawCols[i * 4]; cols[i * 3 + 1] = rawCols[i * 4 + 1]; cols[i * 3 + 2] = rawCols[i * 4 + 2]; }
        }
      } else {
        cols = new Float32Array(vCount * 3).fill(1);
      }
      for (let i = 0; i < vCount; i++) {
        const x = pos[i * 3], y = pos[i * 3 + 1], z = pos[i * 3 + 2];
        const wx = world[0] * x + world[4] * y + world[8] * z + world[12];
        const wy = world[1] * x + world[5] * y + world[9] * z + world[13];
        const wz = world[2] * x + world[6] * y + world[10] * z + world[14];
        if (wx < minX) minX = wx; if (wy < minY) minY = wy; if (wz < minZ) minZ = wz;
        if (wx > maxX) maxX = wx; if (wy > maxY) maxY = wy; if (wz > maxZ) maxZ = wz;
      }
      const mat = materials[prim.material ?? 0] ?? materials[0];
      primitives.push({ pos, nrm, uvs, cols, indices, hasUv, hasVertexColor, world, mat });
    }
  }
  const center = Number.isFinite(minX) ? [(minX + maxX) / 2, (minY + maxY) / 2, (minZ + maxZ) / 2] : [0, 0, 0];
  const radius = Number.isFinite(minX) ? Math.max(0.25, Math.hypot(maxX - minX, maxY - minY, maxZ - minZ) * 0.5) : 1;
  return { primitives, texturesRaw, center, radius };
}

function compileProgram(gl, vsSrc, fsSrc) {
  const vs = gl.createShader(gl.VERTEX_SHADER);
  gl.shaderSource(vs, vsSrc); gl.compileShader(vs);
  if (!gl.getShaderParameter(vs, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(vs));
  const fs = gl.createShader(gl.FRAGMENT_SHADER);
  gl.shaderSource(fs, fsSrc); gl.compileShader(fs);
  if (!gl.getShaderParameter(fs, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(fs));
  const prog = gl.createProgram();
  gl.attachShader(prog, vs); gl.attachShader(prog, fs); gl.linkProgram(prog);
  if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(prog));
  gl.deleteShader(vs); gl.deleteShader(fs);
  return prog;
}

const MODE_INDEX = { pbr: 0, clay: 1, wireframe: 2, 'shaded-wireframe': 3, normal: 4, uv: 5, channel: 6, 'vertex-color': 7 };
const CHANNEL_INDEX = { albedo: 0, metallic: 1, roughness: 2, ao: 3, emissive: 4 };
const HDRI_INDEX = { studio: 0, outdoor: 1, sunset: 2, contrast: 3 };
const BG_INDEX = { hdri: 0, solid: 1, grid: 2 };

export function defaultModelViewState() {
  return {
    yaw: 0.55,
    pitch: 0.32,
    distanceFactor: 2.75,
    pan: [0, 0, 0],
    shading: 'pbr',
    channel: 'albedo',
    hdriPreset: 'studio',
    hdriRotation: 0,
    hdriBrightness: 1,
    bgMode: 'grid',
    previewTextureAssetId: null,
  };
}

export function createModelViewportEngine({ call, getManifest, getKeymap, getAssets, text, onOpenInspector }) {
  const offscreen = document.createElement('canvas');
  offscreen.width = 512;
  offscreen.height = 512;
  const gl = offscreen.getContext('webgl2', { antialias: true, preserveDrawingBuffer: true, alpha: false });
  const cache = new Map();
  const textureOverrides = new Map();
  const thumbCache = new Map();
  let thumbQueue = Promise.resolve();
  let programs = null;
  let gridVao = null;

  if (gl) {
    try {
      const skyProg = compileProgram(gl, SKY_VERT, SKY_FRAG);
      const gridProg = compileProgram(gl, GRID_VERT, GRID_FRAG);
      const meshProg = compileProgram(gl, MESH_VERT, MESH_FRAG);
      programs = {
        sky: skyProg,
        skyVao: gl.createVertexArray(),
        grid: gridProg,
        mesh: meshProg,
        locSkyInvVp: gl.getUniformLocation(skyProg, 'uInvViewProj'),
        locSkyBg: gl.getUniformLocation(skyProg, 'uBgMode'),
        locSkyPreset: gl.getUniformLocation(skyProg, 'uHdriPreset'),
        locSkyRot: gl.getUniformLocation(skyProg, 'uHdriRot'),
        locSkyBright: gl.getUniformLocation(skyProg, 'uHdriBright'),
        locGridVp: gl.getUniformLocation(gridProg, 'uViewProj'),
        locGridRad: gl.getUniformLocation(gridProg, 'uRadius'),
        locVp: gl.getUniformLocation(meshProg, 'uViewProj'),
        locModel: gl.getUniformLocation(meshProg, 'uModel'),
        locNormal: gl.getUniformLocation(meshProg, 'uNormalMat'),
        locCam: gl.getUniformLocation(meshProg, 'uCamPos'),
        locMode: gl.getUniformLocation(meshProg, 'uMode'),
        locChannel: gl.getUniformLocation(meshProg, 'uChannel'),
        locWire: gl.getUniformLocation(meshProg, 'uWirePass'),
        locBase: gl.getUniformLocation(meshProg, 'uBaseColor'),
        locMetal: gl.getUniformLocation(meshProg, 'uMetallic'),
        locRough: gl.getUniformLocation(meshProg, 'uRoughness'),
        locEmissive: gl.getUniformLocation(meshProg, 'uEmissive'),
        locHasTex: gl.getUniformLocation(meshProg, 'uHasTex'),
        locTex: gl.getUniformLocation(meshProg, 'uTex'),
        locHasOrmTex: gl.getUniformLocation(meshProg, 'uHasOrmTex'),
        locOrmTex: gl.getUniformLocation(meshProg, 'uOrmTex'),
        locHasNormalTex: gl.getUniformLocation(meshProg, 'uHasNormalTex'),
        locNormalTex: gl.getUniformLocation(meshProg, 'uNormalTex'),
        locNormalScale: gl.getUniformLocation(meshProg, 'uNormalScale'),
        locHasAoTex: gl.getUniformLocation(meshProg, 'uHasAoTex'),
        locAoTex: gl.getUniformLocation(meshProg, 'uAoTex'),
        locAoStrength: gl.getUniformLocation(meshProg, 'uAoStrength'),
        locHasEmissiveTex: gl.getUniformLocation(meshProg, 'uHasEmissiveTex'),
        locEmissiveTex: gl.getUniformLocation(meshProg, 'uEmissiveTex'),
        locHasUv: gl.getUniformLocation(meshProg, 'uHasUv'),
        locHasCol: gl.getUniformLocation(meshProg, 'uHasVertexColor'),
        locPreset: gl.getUniformLocation(meshProg, 'uHdriPreset'),
        locRot: gl.getUniformLocation(meshProg, 'uHdriRot'),
        locBright: gl.getUniformLocation(meshProg, 'uHdriBright'),
      };
      gridVao = gl.createVertexArray();
      gl.bindVertexArray(gridVao);
      const gb = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, gb);
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, -1, 1, 0, 1, -1, 0, 1]), gl.STATIC_DRAW);
      gl.enableVertexAttribArray(0);
      gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);
      gl.bindVertexArray(null);
    } catch {
      programs = null;
    }
  }

  const anisoExt = gl ? gl.getExtension('EXT_texture_filter_anisotropic') : null;
  const maxAniso = anisoExt ? Math.min(8, gl.getParameter(anisoExt.MAX_TEXTURE_MAX_ANISOTROPY_EXT) || 1) : 1;

  function configureTextureParams(tex) {
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.REPEAT);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    if (anisoExt && maxAniso > 1) gl.texParameterf(gl.TEXTURE_2D, anisoExt.TEXTURE_MAX_ANISOTROPY_EXT, maxAniso);
  }

  async function loadAssetEntry(asset) {
    const key = `${asset.assetId}:${asset.sha256}`;
    if (cache.has(key)) return cache.get(key);
    const pending = (async () => {
      const manifestPath = getManifest();
      if (!manifestPath) throw new Error('No open project');
      const isGlb = (asset.name || '').toLowerCase().endsWith('.glb');
      let inspect = null;
      let buffer = null;
      if (isGlb) {
        try {
          const resp = await fetch(`https://media.apeiform.local.invalid/${asset.assetId}?v=${encodeURIComponent(asset.sha256 || '')}`);
          if (resp.ok) buffer = await resp.arrayBuffer();
        } catch {}
      }
      if (!buffer) {
        const preview = await call('models.preview', { manifestPath, assetId: asset.assetId });
        inspect = preview.inspect;
        if (!preview.inspect.previewSupported) {
          return { inspect: preview.inspect, gpu: null };
        }
        if (preview.previewGlbBase64) {
          const binStr = atob(preview.previewGlbBase64);
          const bytes = new Uint8Array(binStr.length);
          for (let i = 0; i < binStr.length; i++) bytes[i] = binStr.charCodeAt(i);
          buffer = bytes.buffer;
        } else if (preview.useMediaUrl) {
          const resp = await fetch(`https://media.apeiform.local.invalid/${asset.assetId}?v=${encodeURIComponent(asset.sha256 || '')}`);
          if (!resp.ok) throw new Error('Failed to load GLB binary');
          buffer = await resp.arrayBuffer();
        } else {
          return { inspect: preview.inspect, gpu: null };
        }
      }
      const parsed = parseGlbBuffer(buffer);
      if (!gl || !programs) return { inspect, gpu: null, parsed };

      const gpuTextures = await Promise.all(parsed.texturesRaw.map(async (item) => {
        if (!item) return null;
        try {
          const bmp = await createImageBitmap(new Blob([item.bytes], { type: item.mime }));
          const t = gl.createTexture();
          gl.bindTexture(gl.TEXTURE_2D, t);
          gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, bmp);
          gl.generateMipmap(gl.TEXTURE_2D);
          configureTextureParams(t);
          bmp.close();
          return t;
        } catch { return null; }
      }));

      const gpuPrims = parsed.primitives.map((p) => {
        const vao = gl.createVertexArray();
        gl.bindVertexArray(vao);
        const makeBuf = (loc, data, size) => {
          const buf = gl.createBuffer();
          gl.bindBuffer(gl.ARRAY_BUFFER, buf);
          gl.bufferData(gl.ARRAY_BUFFER, data, gl.STATIC_DRAW);
          gl.enableVertexAttribArray(loc);
          gl.vertexAttribPointer(loc, size, gl.FLOAT, false, 0, 0);
          return buf;
        };
        const bufPos = makeBuf(0, p.pos, 3);
        const bufNrm = makeBuf(1, p.nrm, 3);
        const bufUv = makeBuf(2, p.uvs, 2);
        const bufCol = makeBuf(3, p.cols, 3);

        const ibo = gl.createBuffer();
        gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, ibo);
        gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, p.indices, gl.STATIC_DRAW);
        gl.bindVertexArray(null);

        const w = p.world;
        const nMat = new Float32Array([w[0], w[1], w[2], w[4], w[5], w[6], w[8], w[9], w[10]]);
        const pickTex = (idx) => (idx !== null && idx !== undefined ? gpuTextures[idx] ?? null : null);
        return {
          vao, wireVao: null, bufPos, bufNrm, bufUv, bufCol,
          rawIndices: p.indices, count: p.indices.length, wireCount: 0,
          hasUv: p.hasUv, hasVertexColor: p.hasVertexColor, world: p.world, normalMat: nMat,
          mat: p.mat,
          tex: pickTex(p.mat.imageIndex),
          ormTex: pickTex(p.mat.ormImageIndex),
          normalTex: pickTex(p.mat.normalImageIndex),
          aoTex: pickTex(p.mat.aoImageIndex),
          emissiveTex: pickTex(p.mat.emissiveImageIndex),
        };
      });
      return { inspect, gpu: { center: parsed.center, radius: parsed.radius, prims: gpuPrims } };
    })();
    cache.set(key, pending);
    try { return await pending; } catch (err) { cache.delete(key); throw err; }
  }

  function ensureWireVao(p) {
    if (p.wireVao || !gl || !p.rawIndices) return;
    const indices = p.rawIndices;
    const wireIndices = new Uint32Array(indices.length * 2);
    for (let i = 0; i + 2 < indices.length; i += 3) {
      const k = i * 2;
      wireIndices[k] = indices[i]; wireIndices[k + 1] = indices[i + 1];
      wireIndices[k + 2] = indices[i + 1]; wireIndices[k + 3] = indices[i + 2];
      wireIndices[k + 4] = indices[i + 2]; wireIndices[k + 5] = indices[i];
    }
    const wireVao = gl.createVertexArray();
    gl.bindVertexArray(wireVao);
    const bindExisting = (loc, buf, size) => {
      gl.bindBuffer(gl.ARRAY_BUFFER, buf);
      gl.enableVertexAttribArray(loc);
      gl.vertexAttribPointer(loc, size, gl.FLOAT, false, 0, 0);
    };
    bindExisting(0, p.bufPos, 3);
    bindExisting(1, p.bufNrm, 3);
    bindExisting(2, p.bufUv, 2);
    bindExisting(3, p.bufCol, 3);
    const wireIbo = gl.createBuffer();
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, wireIbo);
    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, wireIndices, gl.STATIC_DRAW);
    gl.bindVertexArray(null);
    p.wireVao = wireVao;
    p.wireCount = wireIndices.length;
    p.rawIndices = null;
  }

  async function getPreviewTexture(assetId) {
    if (!assetId || !gl) return null;
    const asset = getAssets?.().get(assetId);
    if (!asset || asset.missing) return null;
    const cacheKey = `${assetId}:${asset.sha256}`;
    if (textureOverrides.has(cacheKey)) return textureOverrides.get(cacheKey);
    const promise = (async () => {
      const resp = await fetch(`https://media.apeiform.local.invalid/${assetId}?v=${encodeURIComponent(asset.sha256)}`);
      if (!resp.ok) return null;
      const bmp = await createImageBitmap(await resp.blob());
      const tex = gl.createTexture();
      gl.bindTexture(gl.TEXTURE_2D, tex);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, bmp);
      gl.generateMipmap(gl.TEXTURE_2D);
      configureTextureParams(tex);
      bmp.close();
      return tex;
    })();
    textureOverrides.set(cacheKey, promise);
    return promise;
  }

  function syncCanvasResolution(targetCanvas, maxDim = 1536, minDim = 320) {
    const rect = targetCanvas.getBoundingClientRect();
    const dpr = Math.min(Math.max(window.devicePixelRatio || 1, 1.5), 2.5);
    const cssW = rect.width > 16 ? rect.width : (targetCanvas.clientWidth || 320);
    const cssH = rect.height > 16 ? rect.height : (targetCanvas.clientHeight || 240);
    const w = Math.max(minDim, Math.min(maxDim, Math.round(cssW * dpr)));
    const h = Math.max(Math.round(minDim * 0.75), Math.min(maxDim, Math.round(cssH * dpr)));
    if (targetCanvas.width !== w) targetCanvas.width = w;
    if (targetCanvas.height !== h) targetCanvas.height = h;
    return [w, h];
  }

  async function renderToTarget(targetCanvas, gpu, state, previewTex = null, maxDim = 1536) {
    const ctx2d = targetCanvas.getContext('2d');
    if (!ctx2d || !gl || !programs || !gpu) return;
    const [w, h] = syncCanvasResolution(targetCanvas, maxDim);
    if (offscreen.width !== w || offscreen.height !== h) { offscreen.width = w; offscreen.height = h; }

    gl.viewport(0, 0, w, h);
    gl.enable(gl.DEPTH_TEST);
    gl.clearColor(0.086, 0.102, 0.094, 1);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);

    const { center, radius } = gpu;
    const target = [center[0] + state.pan[0], center[1] + state.pan[1], center[2] + state.pan[2]];
    const dist = Math.max(0.15 * radius, radius * state.distanceFactor);
    const cp = Math.cos(state.pitch);
    const eye = [
      target[0] + dist * cp * Math.sin(state.yaw),
      target[1] + dist * Math.sin(state.pitch),
      target[2] + dist * cp * Math.cos(state.yaw),
    ];
    const view = mat4LookAt(eye, target, [0, 1, 0]);
    const proj = mat4Perspective(42 * Math.PI / 180, w / h, Math.max(0.005, dist * 0.02), Math.max(50, dist * 40));
    const vp = mat4Multiply(proj, view);
    const invVp = mat4Invert(vp);
    const presetIdx = HDRI_INDEX[state.hdriPreset] ?? 0;
    const bgIdx = BG_INDEX[state.bgMode] ?? 2;
    const rotRad = (state.hdriRotation || 0) * Math.PI / 180;
    const bright = state.hdriBrightness ?? 1;

    // Skybox pass
    gl.depthMask(false);
    gl.useProgram(programs.sky);
    gl.bindVertexArray(programs.skyVao);
    gl.uniformMatrix4fv(programs.locSkyInvVp, false, invVp);
    gl.uniform1i(programs.locSkyBg, bgIdx);
    gl.uniform1i(programs.locSkyPreset, presetIdx);
    gl.uniform1f(programs.locSkyRot, rotRad);
    gl.uniform1f(programs.locSkyBright, bright);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
    gl.depthMask(true);

    // Optional studio floor grid
    if (bgIdx === 2 && gridVao) {
      gl.enable(gl.BLEND);
      gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
      const gridScale = radius * 3.0;
      const floorY = center[1] - radius * 0.72;
      const gridMvp = mat4Multiply(vp, new Float32Array([
        gridScale, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, gridScale, 0,
        center[0], floorY, center[2], 1,
      ]));
      gl.useProgram(programs.grid);
      gl.bindVertexArray(gridVao);
      gl.uniformMatrix4fv(programs.locGridVp, false, gridMvp);
      gl.uniform1f(programs.locGridRad, radius);
      gl.drawArrays(gl.TRIANGLES, 0, 6);
      gl.disable(gl.BLEND);
    }

    // Mesh pass
    const modeIdx = MODE_INDEX[state.shading] ?? 0;
    const chIdx = CHANNEL_INDEX[state.channel] ?? 0;
    gl.useProgram(programs.mesh);
    gl.uniformMatrix4fv(programs.locVp, false, vp);
    gl.uniform3fv(programs.locCam, eye);
    gl.uniform1i(programs.locMode, modeIdx);
    gl.uniform1i(programs.locChannel, chIdx);
    gl.uniform1i(programs.locPreset, presetIdx);
    gl.uniform1f(programs.locRot, rotRad);
    gl.uniform1f(programs.locBright, bright);
    gl.uniform1i(programs.locTex, 0);
    gl.uniform1i(programs.locOrmTex, 1);
    gl.uniform1i(programs.locNormalTex, 2);
    gl.uniform1i(programs.locAoTex, 3);
    gl.uniform1i(programs.locEmissiveTex, 4);

    for (const p of gpu.prims) {
      gl.uniformMatrix4fv(programs.locModel, false, p.world);
      gl.uniformMatrix3fv(programs.locNormal, false, p.normalMat);
      gl.uniform4fv(programs.locBase, p.mat.baseColor);
      gl.uniform1f(programs.locMetal, p.mat.metallic);
      gl.uniform1f(programs.locRough, p.mat.roughness);
      gl.uniform3fv(programs.locEmissive, p.mat.emissive);
      gl.uniform1f(programs.locNormalScale, p.mat.normalScale ?? 1);
      gl.uniform1f(programs.locAoStrength, p.mat.aoStrength ?? 1);
      gl.uniform1i(programs.locHasUv, p.hasUv ? 1 : 0);
      gl.uniform1i(programs.locHasCol, p.hasVertexColor ? 1 : 0);

      const tex = previewTex || p.tex;
      gl.uniform1i(programs.locHasTex, tex ? 1 : 0);
      if (tex) { gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, tex); }

      gl.uniform1i(programs.locHasOrmTex, p.ormTex ? 1 : 0);
      if (p.ormTex) { gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, p.ormTex); }

      gl.uniform1i(programs.locHasNormalTex, p.normalTex ? 1 : 0);
      if (p.normalTex) { gl.activeTexture(gl.TEXTURE2); gl.bindTexture(gl.TEXTURE_2D, p.normalTex); }

      gl.uniform1i(programs.locHasAoTex, p.aoTex ? 1 : 0);
      if (p.aoTex) { gl.activeTexture(gl.TEXTURE3); gl.bindTexture(gl.TEXTURE_2D, p.aoTex); }

      gl.uniform1i(programs.locHasEmissiveTex, p.emissiveTex ? 1 : 0);
      if (p.emissiveTex) { gl.activeTexture(gl.TEXTURE4); gl.bindTexture(gl.TEXTURE_2D, p.emissiveTex); }

      if (modeIdx !== 2) {
        gl.uniform1i(programs.locWire, 0);
        if (modeIdx === 3) { gl.enable(gl.POLYGON_OFFSET_FILL); gl.polygonOffset(1, 1); }
        gl.bindVertexArray(p.vao);
        gl.drawElements(gl.TRIANGLES, p.count, gl.UNSIGNED_INT, 0);
        if (modeIdx === 3) gl.disable(gl.POLYGON_OFFSET_FILL);
      }
      if (modeIdx === 2 || modeIdx === 3) {
        ensureWireVao(p);
        gl.uniform1i(programs.locWire, 1);
        gl.bindVertexArray(p.wireVao);
        gl.drawElements(gl.LINES, p.wireCount, gl.UNSIGNED_INT, 0);
      }
    }
    gl.bindVertexArray(null);
    gl.flush();
    ctx2d.clearRect(0, 0, targetCanvas.width, targetCanvas.height);
    ctx2d.drawImage(offscreen, 0, 0, w, h, 0, 0, targetCanvas.width, targetCanvas.height);
  }

  function bindOrbitControls(element, canvas, getGpu, viewState, maxDim = 1536, onStateChange = null) {
    let drag = null, rafId = 0, rendering = false, dirty = false;
    const render = async () => {
      const gpu = getGpu();
      if (!gpu) return;
      if (rendering) { dirty = true; return; }
      rendering = true;
      try {
        const tex = viewState.previewTextureAssetId ? await getPreviewTexture(viewState.previewTextureAssetId) : null;
        await renderToTarget(canvas, gpu, viewState, tex, maxDim);
      } finally {
        rendering = false;
        if (dirty) {
          dirty = false;
          scheduleRender();
        }
      }
    };
    const scheduleRender = () => {
      if (rafId) return;
      rafId = requestAnimationFrame(() => {
        rafId = 0;
        void render();
      });
    };
    const actionFor = (e) => {
      const km = getKeymap?.() || 'maya';
      if (km === 'max') {
        if (e.button === 1 && e.altKey && e.ctrlKey) return 'zoom';
        if ((e.button === 1 && e.altKey) || (e.button === 0 && !e.altKey)) return 'orbit';
        if (e.button === 1) return 'pan';
        return e.button === 2 && e.altKey ? 'zoom' : 'orbit';
      }
      if (km === 'blender') {
        if (e.button === 1 && e.shiftKey) return 'pan';
        if (e.button === 1 && e.ctrlKey) return 'zoom';
        if (e.button === 1 || e.button === 0) return 'orbit';
        return null;
      }
      // maya (default)
      if (e.button === 1) return 'pan';
      if (e.button === 2 && e.altKey) return 'zoom';
      if (e.button === 0) return 'orbit';
      return null;
    };

    const detachWindowDrag = () => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
      window.removeEventListener('pointercancel', onUp);
    };
    const onDown = (e) => {
      if (e.target instanceof Element && e.target.closest('.model-viewport-toolbar')) return;
      const action = actionFor(e);
      if (!action) return;
      e.preventDefault();
      e.stopPropagation();
      drag = { pointerId: e.pointerId, action, x: e.clientX, y: e.clientY };
      try { element.setPointerCapture?.(e.pointerId); } catch {}
      window.addEventListener('pointermove', onMove);
      window.addEventListener('pointerup', onUp);
      window.addEventListener('pointercancel', onUp);
      element.focus?.({ preventScroll: true });
    };
    const onMove = (e) => {
      if (!drag || drag.pointerId !== e.pointerId) return;
      e.stopPropagation();
      const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
      if (dx === 0 && dy === 0) return;
      drag.x = e.clientX; drag.y = e.clientY;
      const gpu = getGpu();
      const rad = gpu?.radius || 1;
      if (drag.action === 'orbit') {
        viewState.yaw -= dx * 0.012;
        viewState.pitch = Math.max(-1.48, Math.min(1.48, viewState.pitch + dy * 0.012));
      } else if (drag.action === 'pan') {
        const s = rad * viewState.distanceFactor * 0.0022;
        const cy = Math.cos(viewState.yaw), sy = Math.sin(viewState.yaw);
        viewState.pan = [
          viewState.pan[0] - dx * s * cy,
          viewState.pan[1] + dy * s,
          viewState.pan[2] + dx * s * sy,
        ];
      } else if (drag.action === 'zoom') {
        viewState.distanceFactor = Math.max(0.5, Math.min(10, viewState.distanceFactor * Math.exp(dy * 0.008)));
      }
      onStateChange?.();
      scheduleRender();
    };
    const onUp = (e) => {
      if (!drag || drag.pointerId !== e.pointerId) return;
      try { element.releasePointerCapture?.(e.pointerId); } catch {}
      drag = null;
      detachWindowDrag();
    };
    const onWheel = (e) => {
      e.preventDefault();
      e.stopPropagation();
      viewState.distanceFactor = Math.max(0.5, Math.min(10, viewState.distanceFactor * Math.exp(e.deltaY * 0.0012)));
      onStateChange?.();
      scheduleRender();
    };
    const onKeyDown = (e) => {
      if (e.key.toLowerCase() === 'f') {
        e.preventDefault();
        Object.assign(viewState, { yaw: 0.55, pitch: 0.32, distanceFactor: 2.75, pan: [0, 0, 0] });
        onStateChange?.();
        scheduleRender();
      }
    };

    element.addEventListener('pointerdown', onDown);
    element.addEventListener('wheel', onWheel, { passive: false });
    element.addEventListener('keydown', onKeyDown);
    return {
      render,
      destroy() {
        if (rafId) { cancelAnimationFrame(rafId); rafId = 0; }
        drag = null;
        detachWindowDrag();
        element.removeEventListener('pointerdown', onDown);
        element.removeEventListener('wheel', onWheel);
        element.removeEventListener('keydown', onKeyDown);
      },
    };
  }

  function mountCardViewport(container, asset, savedState) {
    const viewState = { ...defaultModelViewState(), ...(savedState || {}) };
    container.replaceChildren();
    container.tabIndex = 0;
    container.dataset.active = 'false';

    const canvas = document.createElement('canvas');
    canvas.className = 'model-card-canvas';
    canvas.width = 320;
    canvas.height = 240;

    const toolbar = document.createElement('div');
    toolbar.className = 'model-viewport-toolbar';
    const shadeSelect = document.createElement('select');
    shadeSelect.setAttribute('aria-label', text?.('modelShading') || 'Shading');
    for (const [val, key] of [
      ['pbr', 'shadePbr'], ['clay', 'shadeClay'], ['wireframe', 'shadeWire'], ['shaded-wireframe', 'shadeWireShaded'],
      ['normal', 'shadeNormal'], ['uv', 'shadeUv'], ['channel', 'shadeChannel'], ['vertex-color', 'shadeVertexColor'],
    ]) shadeSelect.append(new Option(text?.(key) || val, val));
    shadeSelect.value = viewState.shading;

    const resetBtn = document.createElement('button');
    resetBtn.type = 'button'; resetBtn.className = 'quiet'; resetBtn.textContent = '⌖';
    resetBtn.title = text?.('modelResetView') || 'Reset view';
    const infoBtn = document.createElement('button');
    infoBtn.type = 'button'; infoBtn.className = 'quiet'; infoBtn.textContent = 'ℹ';
    infoBtn.title = text?.('modelInfoBtn') || 'Model info';
    toolbar.append(shadeSelect, resetBtn, infoBtn);

    const badge = document.createElement('span');
    badge.className = 'model-viewport-badge';
    badge.textContent = (asset.name.split('.').pop() || '3D').toUpperCase();

    const fallback = document.createElement('div');
    fallback.className = 'model-viewport-fallback';
    fallback.hidden = true;

    const loading = document.createElement('div');
    loading.className = 'model-viewport-loading';
    loading.textContent = text?.('modelLoading') || 'Loading 3D…';

    container.append(canvas, badge, toolbar, fallback, loading);

    let gpu = null;
    let alive = true;
    let resizeRaf = 0;
    const ctrl = bindOrbitControls(container, canvas, () => gpu, viewState, 1536);
    const ro = typeof ResizeObserver === 'function' ? new ResizeObserver(() => {
      if (!alive || !gpu || resizeRaf) return;
      resizeRaf = requestAnimationFrame(() => { resizeRaf = 0; if (alive && gpu) void ctrl.render(); });
    }) : null;
    ro?.observe(container);

    shadeSelect.addEventListener('change', () => {
      viewState.shading = shadeSelect.value;
      void ctrl.render();
    });
    resetBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      Object.assign(viewState, { yaw: 0.55, pitch: 0.32, distanceFactor: 2.75, pan: [0, 0, 0] });
      void ctrl.render();
    });
    infoBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      onOpenInspector?.(asset, viewState);
    });

    const onEnter = () => { container.dataset.active = 'true'; };
    const onLeave = () => { container.dataset.active = 'false'; };
    container.addEventListener('pointerenter', onEnter);
    container.addEventListener('pointerleave', onLeave);

    void loadAssetEntry(asset).then(async (entry) => {
      if (!alive) return;
      loading.hidden = true;
      if (!entry.gpu) {
        canvas.hidden = true;
        fallback.hidden = false;
        fallback.textContent = entry.inspect?.previewSupported
          ? (text?.('modelWebglUnavailable') || 'WebGL2 unavailable')
          : `${(entry.inspect?.format || '3D').toUpperCase()} · ${text?.('modelNoLocalPreview') || 'External format (no local 3D preview)'}`;
        return;
      }
      gpu = entry.gpu;
      await ctrl.render();
    }).catch((err) => {
      if (!alive) return;
      loading.hidden = true;
      canvas.hidden = true;
      fallback.hidden = false;
      fallback.textContent = err?.message || '3D preview error';
    });

    return {
      viewState,
      render: ctrl.render,
      destroy() {
        alive = false;
        if (resizeRaf) cancelAnimationFrame(resizeRaf);
        ro?.disconnect();
        ctrl.destroy();
        container.removeEventListener('pointerenter', onEnter);
        container.removeEventListener('pointerleave', onLeave);
      },
    };
  }

  function mountDialogViewport(canvasEl, asset, viewState) {
    let gpu = null;
    let alive = true;
    let resizeRaf = 0;
    const ctrl = bindOrbitControls(canvasEl, canvasEl, () => gpu, viewState, 2048);
    const ro = typeof ResizeObserver === 'function' ? new ResizeObserver(() => {
      if (!alive || !gpu || resizeRaf) return;
      resizeRaf = requestAnimationFrame(() => { resizeRaf = 0; if (alive && gpu) void ctrl.render(); });
    }) : null;
    ro?.observe(canvasEl);
    const loaded = loadAssetEntry(asset).then(async (entry) => {
      if (!alive) return entry;
      gpu = entry.gpu;
      if (gpu) await ctrl.render();
      return entry;
    });
    return {
      loaded,
      render: ctrl.render,
      destroy() {
        alive = false;
        if (resizeRaf) cancelAnimationFrame(resizeRaf);
        ro?.disconnect();
        ctrl.destroy();
      },
    };
  }

  function renderThumbnail(asset, size = 192) {
    if (!asset?.assetId || !gl || !programs) return Promise.resolve(null);
    const key = `${asset.assetId}:${asset.sha256 ?? asset.sizeBytes ?? ''}:${asset.missing ? 1 : 0}:${asset.changedOnDisk ? 1 : 0}`;
    if (thumbCache.has(key)) return thumbCache.get(key);
    const task = thumbQueue.then(async () => {
      try {
        const entry = await loadAssetEntry(asset);
        if (!entry?.gpu || !gl || !programs) return null;
        const scratch = document.createElement('canvas');
        scratch.width = size;
        scratch.height = size;
        const thumbState = { ...defaultModelViewState(), yaw: 0.62, pitch: 0.34, distanceFactor: 2.55, bgMode: 'solid' };
        await renderToTarget(scratch, entry.gpu, thumbState, null, size);
        return scratch.toDataURL('image/png');
      } catch {
        return null;
      }
    });
    thumbQueue = task.catch(() => null);
    thumbCache.set(key, task);
    return task;
  }

  return { mountCardViewport, mountDialogViewport, loadAssetEntry, renderThumbnail };
}
