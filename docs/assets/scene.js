// The gate: a small WebGL2 scene written for this page. No library.
// A sheet of paper goes through a frame. Left of the frame it shows the real text, right of it what leaves the PC.
// `s` runs from 0 to 4 with the chapters of the page: cover, find, take out, tunnel, answer.

const RED = [0.639, 0.086, 0.161], INK = [0.082, 0.071, 0.075];

/* ---------- small maths ---------- */
const mix = (a, b, t) => a + (b - a) * t;
const clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));
const ease = (x) => { x = clamp(x); return x * x * (3 - 2 * x); };
const part = (s, a, b) => ease((s - a) / (b - a));
const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const unit = (a) => { const l = Math.hypot(...a) || 1; return a.map((v) => v / l); };
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
function mul(a, b) {
  const o = new Float32Array(16);
  for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) for (let k = 0; k < 4; k++) o[c * 4 + r] += a[k * 4 + r] * b[c * 4 + k];
  return o;
}
function look(eye, at) {
  const z = unit(sub(eye, at)), x = unit(cross([0, 1, 0], z)), y = cross(z, x);
  return new Float32Array([x[0], y[0], z[0], 0, x[1], y[1], z[1], 0, x[2], y[2], z[2], 0, -dot(x, eye), -dot(y, eye), -dot(z, eye), 1]);
}
function persp(fov, aspect, n, f, sx, sy) {
  const t = 1 / Math.tan(fov / 2);
  return new Float32Array([t / aspect, 0, 0, 0, 0, t, 0, 0, -sx, -sy, (f + n) / (n - f), -1, 0, 0, 2 * f * n / (n - f), 0]);
}
const ortho = (w, h, n, f) => new Float32Array([1 / w, 0, 0, 0, 0, 1 / h, 0, 0, 0, 0, 2 / (n - f), 0, 0, 0, (f + n) / (n - f), 1]);
function place(p, r = [0, 0, 0], k = [1, 1, 1]) {
  const [a, b, c] = r, ca = Math.cos(a), sa = Math.sin(a), cb = Math.cos(b), sb = Math.sin(b), cc = Math.cos(c), sc = Math.sin(c);
  return new Float32Array([
    cb * cc * k[0], (sa * sb * cc + ca * sc) * k[0], (-ca * sb * cc + sa * sc) * k[0], 0,
    -cb * sc * k[1], (-sa * sb * sc + ca * cc) * k[1], (ca * sb * sc + sa * cc) * k[1], 0,
    sb * k[2], -sa * cb * k[2], ca * cb * k[2], 0, p[0], p[1], p[2], 1]);
}

/* ---------- shapes: position 3, normal 3, uv 2 ---------- */
function grid(nx, ny) {
  const v = [], i = [];
  for (let y = 0; y <= ny; y++) for (let x = 0; x <= nx; x++) v.push(x / nx - 0.5, 0.5 - y / ny, 0, 0, 0, 1, x / nx, y / ny);
  for (let y = 0; y < ny; y++) for (let x = 0; x < nx; x++) { const a = y * (nx + 1) + x, b = a + nx + 1; i.push(a, b, a + 1, a + 1, b, b + 1); }
  return [v, i];
}
function roundPath(w, h, r, n) { // points and outward normals of a rounded rectangle
  const out = [];
  [[1, 1, 0], [-1, 1, 1], [-1, -1, 2], [1, -1, 3]].forEach(([sx, sy, q]) => {
    for (let k = 0; k <= n; k++) { const a = (q + k / n) * Math.PI / 2, c = Math.cos(a), s = Math.sin(a); out.push([sx * (w / 2 - r) + c * r, sy * (h / 2 - r) + s * r, c, s]); }
  });
  return out;
}
function frame(depth, height, bar, width) { // a rounded bar swept round a rounded opening, standing in the y/z plane
  const path = roundPath(depth, height, 0.34, 14), cut = roundPath(bar, width, 0.045, 5), v = [], i = [], m = cut.length, n = path.length;
  path.forEach(([z, y, nz, ny]) => cut.forEach(([a, x, na, nx]) => v.push(x, y + ny * a, z + nz * a, nx, ny * na, nz * na, 0, 0)));
  for (let p = 0; p < n; p++) for (let c = 0; c < m; c++) { const a = p * m + c, b = p * m + (c + 1) % m, d = ((p + 1) % n) * m + c, e = ((p + 1) % n) * m + (c + 1) % m; i.push(a, d, b, b, d, e); }
  return [v, i];
}
function slab() { // a box of size 1 whose front carries the words
  const v = [], i = [];
  [[0, 0, 1], [0, 0, -1], [1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0]].forEach((n, f) => {
    const u = n[1] ? [1, 0, 0] : [n[2] || 0, 0, -n[0]], w = cross(n, u), o = f * 4;
    [[-1, 1], [1, 1], [-1, -1], [1, -1]].forEach(([a, b]) => v.push(...[0, 1, 2].map((k) => (n[k] + u[k] * a + w[k] * b) / 2), ...n, f ? -1 : (a + 1) / 2, f ? -1 : (1 - b) / 2));
    i.push(o, o + 2, o + 1, o + 1, o + 2, o + 3);
  });
  return [v, i];
}

/* ---------- what is printed on the sheets (everything is made up) ---------- */
const W = 1024, H = 1400, FONT = '"Anek","Segoe UI",sans-serif', MONO = '"Cascadia Mono",Consolas,ui-monospace,monospace';
const SECRET = [ // text, x, baseline, size, weight, placeholder
  ['27AABCB1234F1Z5', 80, 400, 38, 400, '[GSTIN_1]'], ['accounts@example.com', 80, 468, 38, 400, '[EMAIL_1]'], ['+91 98765 43210', 80, 536, 38, 400, '[MOBILE_1]'],
  ['Asha Verma', 560, 332, 44, 600, '[NAME_1]'], ['14 Garden Road, Pune', 560, 400, 38, 400, '[ADDRESS_1]'], ['PQRPV6789K', 560, 468, 38, 400, '[PAN_1]'],
  ['asha.verma@example.com', 560, 536, 38, 400, '[EMAIL_2]'], ['001234567890', 560, 1236, 38, 600, '[BANK_AC_1]'],
];
const PLAIN = [
  ['Invoice', 80, 180, 104, 600], ['INV-2041', 944, 132, 38, 600, 1], ['12 June 2026', 944, 184, 34, 400, 1],
  ['Bluebird Tea', 80, 332, 44, 600], ['Item', 80, 756, 32, 400], ['Amount', 944, 756, 32, 400, 1],
  ['Darjeeling first flush, 100 g', 80, 832, 38, 400], ['11,040.00', 944, 832, 38, 400, 1], ['Masala chai, 250 g', 80, 908, 38, 400], ['14,400.00', 944, 908, 38, 400, 1],
  ['Gift box, wood', 80, 984, 38, 400], ['10,680.00', 944, 984, 38, 400, 1], ['Total', 80, 1068, 46, 600], ['36,120.00', 944, 1068, 46, 600, 1],
  ['Pay to account', 80, 1236, 38, 400], ['within 14 days', 80, 1296, 38, 400],
];
function paper(w, h) {
  const c = document.createElement('canvas'); c.width = w; c.height = h;
  const g = c.getContext('2d'); g.fillStyle = '#fbfaf7'; g.fillRect(0, 0, w, h); return [c, g];
}
function write(g, t, x, y, size, weight, right, font = FONT) { g.font = `${weight} ${size}px ${font}`; g.textAlign = right ? 'right' : 'left'; g.fillText(t, x, y); }
function box(g, x, y, w, h, r) { g.beginPath(); g.roundRect(x, y, w, h, r); g.fill(); }
function chip(g, t, x, y, size) {
  const s = size * 0.86; g.font = `600 ${s}px ${MONO}`; const w = g.measureText(t).width + 24;
  g.fillStyle = '#f6d9dc'; box(g, x - 4, y - size * 0.92, w, size * 1.24, 8); g.fillStyle = '#9d1a2b'; write(g, t, x + 8, y - 1, s, 600, 0, MONO); return w - 4;
}
function invoice(mode) {
  const [c, g] = paper(W, H), spots = [];
  g.fillStyle = '#b01f31'; g.fillRect(0, 0, W, 20);
  g.fillStyle = '#dcd8d2'; [776, 1008].forEach((y) => g.fillRect(80, y, 864, 2));
  g.fillStyle = '#241f20'; PLAIN.forEach((p) => write(g, ...p));
  SECRET.forEach(([t, x, y, size, weight, token]) => {
    g.font = `${weight} ${size}px ${FONT}`;
    const w = g.measureText(t).width, r = [x - 8, y - size * 0.92, w + 16, size * 1.24]; spots.push(r);
    if (mode === 'tokens') return chip(g, token, x, y, size);
    if (mode === 'gap') { g.fillStyle = '#ece7df'; return box(g, ...r, 6); }
    if (mode === 'found') { g.fillStyle = '#ffd34d'; g.fillRect(...r); }
    if (mode === 'bars') { g.fillStyle = '#141112'; return box(g, ...r, 4); }
    g.fillStyle = '#241f20'; write(g, t, x, y, size, weight);
  });
  return [c, spots];
}
function answer(real) {
  const [c, g] = paper(1200, 760); let x = 72;
  g.fillStyle = '#b01f31'; g.fillRect(0, 0, 1200, 16);
  g.fillStyle = '#6d6467'; write(g, 'Who owes what, and by when?', 72, 124, 44, 400);
  g.fillStyle = '#241f20';
  const line = (bits, y) => { x = 72; bits.forEach(([t, token]) => {
    if (token && !real) { x += chip(g, token, x + 4, y, 58) + 18; g.fillStyle = '#241f20'; return; }
    write(g, t, x, y, 58, token ? 600 : 400); x += g.measureText(`${t} `).width; }); };
  line([['Asha Verma', '[NAME_1]'], ['owes 36,120.00 to']], 272);
  line([['account'], ['001234567890', '[BANK_AC_1]']], 364); line([['by 26 June 2026.']], 456);
  g.fillStyle = '#dcd8d2'; g.fillRect(72, 544, 1056, 2);
  g.fillStyle = '#6d6467'; write(g, 'Found on page 1', 72, 626, 40, 400);
  return c;
}
function ground(t) {
  const c = document.createElement('canvas'); c.width = 1024; c.height = 256; const g = c.getContext('2d');
  g.fillStyle = '#fff'; g.textBaseline = 'middle'; g.textAlign = 'center'; g.font = `600 200px ${FONT}`; g.fillText(t, 512, 148); return c;
}

/* ---------- shaders ---------- */
const VS = `#version 300 es
layout(location=0) in vec3 p; layout(location=1) in vec3 n; layout(location=2) in vec2 t;
uniform mat4 M, V, L; uniform float bend; uniform vec3 inv; out vec3 wp, wn; out vec2 uv; out vec4 lp;
void main(){ vec3 q=p, m=n*inv; if(bend!=0.){ q.z+=bend*sin(p.x*3.1416+.6)*.5; m=vec3(-bend*cos(p.x*3.1416+.6)*1.5708,0.,1.); }
 vec4 w=M*vec4(q,1.); wp=w.xyz; wn=mat3(M)*m; uv=t; lp=L*w; gl_Position=V*w; }`;
const FS = `#version 300 es
precision highp float; precision highp sampler2DShadow;
in vec3 wp, wn; in vec2 uv; in vec4 lp; out vec4 o;
uniform sampler2DShadow S; uniform sampler2D A, B, C, D; uniform int kind; uniform vec3 col, eye, sun, ground; uniform vec4 cut; uniform float left, right, gate, alpha;
float shade(float b){ vec3 q=lp.xyz*.5+.5; if(q.x<0.||q.x>1.||q.y<0.||q.y>1.||q.z>1.) return 1.;
 float a=6.2832*fract(52.9829*fract(dot(gl_FragCoord.xy,vec2(.06711,.00584)))), s=0.;
 for(int i=0;i<16;i++){ float r=sqrt((float(i)+.5)/16.)*.0048, f=float(i)*2.39996+a; s+=texture(S,vec3(q.xy+r*vec2(cos(f),sin(f)),q.z-b)); } return s/16.; }
vec3 lin(vec3 c){ return pow(c,vec3(2.2)); }
void main(){
 if(kind==0){ float s=shade(.002); o=vec4(ground*mix(.52,1.,s),1.); return; }
 if(kind==4){ o=vec4(vec3(1.),texture(A,uv).a*alpha); return; }
 vec3 n=normalize(wn), v=normalize(eye-wp); if(dot(n,v)<0.) n=-n;
 vec3 c=lin(col);
 if(kind==2){ bool past=wp.x>gate; vec3 a=past?mix(texture(C,uv).rgb,texture(D,uv).rgb,right):mix(texture(A,uv).rgb,texture(B,uv).rgb,left);
  if(!gl_FrontFacing) a=vec3(.93,.92,.9); c=lin(a); }
 if(kind==3 && uv.x>=0.) c=lin(texture(A,cut.xy+uv*cut.zw).rgb);
 float d=max(dot(n,sun),0.), s=d>0.?shade(.0035):0.;
 vec3 h=normalize(sun+v); float sp=kind==1?pow(max(dot(n,h),0.),46.)*.32:0., rim=kind==1?pow(1.-max(dot(n,v),0.),3.)*.10:0.;
 vec3 r=c*(mix(.42,.54,n.y*.5+.5)+.72*d*s)+sp*s+rim;
 o=vec4(pow(clamp(r,0.,1.),vec3(1./2.2)),1.);
}`;
const VD = `#version 300 es
layout(location=0) in vec3 p; uniform mat4 M, L; uniform float bend; void main(){ vec3 q=p; q.z+=bend*sin(p.x*3.1416+.6)*.5; gl_Position=L*M*vec4(q,1.); }`;
const FD = `#version 300 es
void main(){}`;

/* ---------- the scene ---------- */
export async function scene(canvas, { onColour = () => {} } = {}) {
  const gl = canvas.getContext('webgl2', { antialias: true, alpha: false, powerPreference: 'low-power' });
  if (!gl) return null;
  await Promise.allSettled([document.fonts.load('400 40px Anek'), document.fonts.load('600 40px Anek')]);

  const program = (v, f) => {
    const p = gl.createProgram();
    [[gl.VERTEX_SHADER, v], [gl.FRAGMENT_SHADER, f]].forEach(([k, src]) => { const s = gl.createShader(k); gl.shaderSource(s, src); gl.compileShader(s); if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw Error(gl.getShaderInfoLog(s)); gl.attachShader(p, s); });
    gl.linkProgram(p); if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(p));
    const u = {}; for (let i = 0; i < gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS); i++) { const { name } = gl.getActiveUniform(p, i); u[name] = gl.getUniformLocation(p, name); }
    return { p, u };
  };
  const main = program(VS, FS), depth = program(VD, FD);
  const mesh = ([v, i]) => {
    const a = gl.createVertexArray(); gl.bindVertexArray(a);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer()); gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(v), gl.STATIC_DRAW);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, gl.createBuffer()); gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, new Uint16Array(i), gl.STATIC_DRAW);
    [3, 3, 2].forEach((n, k) => { gl.enableVertexAttribArray(k); gl.vertexAttribPointer(k, n, gl.FLOAT, false, 32, [0, 12, 24][k]); });
    return { a, n: i.length };
  };
  const aniso = gl.getExtension('EXT_texture_filter_anisotropic');
  const texture = (c) => {
    const t = gl.createTexture(); gl.bindTexture(gl.TEXTURE_2D, t); gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, c); gl.generateMipmap(gl.TEXTURE_2D);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    if (aniso) gl.texParameterf(gl.TEXTURE_2D, aniso.TEXTURE_MAX_ANISOTROPY_EXT, 8);
    return t;
  };
  const sheetMesh = mesh(grid(40, 4)), floorMesh = mesh(grid(1, 1)), gateMesh = mesh(frame(1.5, 3.5, 0.15, 0.2)), slabMesh = mesh(slab());
  const [foundC, spots] = invoice('found');
  const T = { raw: texture(invoice('raw')[0]), gap: texture(invoice('gap')[0]), bars: texture(invoice('bars')[0]), tokens: texture(invoice('tokens')[0]), found: texture(foundC), real: texture(answer(true)), coded: texture(answer(false)), home: texture(ground('Your PC')), ai: texture(ground('The AI')) };

  const SIZE = 2048, shadow = gl.createTexture(), fb = gl.createFramebuffer();
  gl.bindTexture(gl.TEXTURE_2D, shadow); gl.texStorage2D(gl.TEXTURE_2D, 1, gl.DEPTH_COMPONENT24, SIZE, SIZE);
  [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_COMPARE_MODE, gl.COMPARE_REF_TO_TEXTURE], [gl.TEXTURE_COMPARE_FUNC, gl.LEQUAL], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]].forEach(([k, v]) => gl.texParameteri(gl.TEXTURE_2D, k, v));
  gl.bindFramebuffer(gl.FRAMEBUFFER, fb); gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.DEPTH_ATTACHMENT, gl.TEXTURE_2D, shadow, 0); gl.drawBuffers([gl.NONE]); gl.readBuffer(gl.NONE);

  const FLOOR = -1.9, SH = 2.05, SHH = SH * H / W, sun = unit([-0.42, 0.95, 0.72]);
  // Camera for each chapter: what it looks at, how far away, turned sideways, height
  const wide = [{ at: [0.05, -0.12, 0], d: 7.3, yaw: 0.4, up: 0.17 }, { at: [-2.95, -0.2, 0.3], d: 6.3, yaw: 0.52, up: 0.14 }, { at: [0.1, -0.4, 0.2], d: 8.6, yaw: 0.3, up: 0.3 }, { at: [3.25, -0.3, 0], d: 10.6, yaw: 0.7, up: 0.22 }, { at: [-1.35, -0.3, 0], d: 7.9, yaw: 0.3, up: 0.17 }];
  const narrow = [{ ...wide[0], d: 8.4 }, { ...wide[1], d: 7.4 }, { at: [0.35, -0.4, 0.2], d: 12.2, yaw: 0.3, up: 0.3 }, { at: [2.9, -0.3, 0], d: 13.6, yaw: 0.75, up: 0.22 }, { at: [-1.5, -0.3, 0], d: 10.6, yaw: 0.22, up: 0.17 }];

  function things(s, pull) {
    const lift = part(s, 0.6, 1), fall = part(s, 1.15, 1.75), go = part(s, 2.2, 3), back = part(s, 3.1, 3.8), list = [];
    // the sheet: half through on the cover, before the frame, behind it, out of the tunnel
    let x = mix(pull, -2.95, part(s, 0.08, 0.62)); x = mix(x, 1.5, part(s, 1.2, 1.95)); x = mix(x, 5.0, go); x = mix(x, 10.5, back);
    const near = 1 - part(s, 0.08, 0.62);
    list.push({ mesh: sheetMesh, kind: 2, m: place([x, FLOOR + 0.14 + SHH / 2, 0], [0, 0, 0], [SH, SHH, 1]), bend: mix(0.0001, 0.26, Math.max(near, go * 0.6)), tex: [T.raw, T.gap, T.bars, T.tokens], left: lift, right: part(s, 2.05, 2.5) });
    if (go > 0 && back < 1) list.push({ mesh: sheetMesh, kind: 2, m: place([mix(-4.5, 1.85, go) + back * 9, FLOOR + 0.14 + SHH / 2, 0], [0, 0, 0], [SH, SHH, 1]), bend: 0.2, tex: [T.raw, T.gap, T.bars, T.tokens], left: 0, right: 1 });
    // the private words, as slabs: they rise off the sheet and stay on this side of the frame
    const gone = 1 - part(s, 2.15, 2.6);
    if (lift > 0 && gone > 0) spots.forEach(([a, b, w, h], k) => {
      const up = part(s, 0.6 + k * 0.035, 0.76 + k * 0.03), f = ease((fall * 1.5 - k * 0.1)), sw = w / W * SH, sh = h / W * SH;
      const px = -2.95 + ((a + w / 2) / W - 0.5) * SH, py = FLOOR + 0.14 + SHH - (b + h / 2) / W * SH;
      const lie = [[-2.9, 0.75, 0.25], [-2.1, 1.35, -0.18], [-1.5, 0.5, 0.5], [-3.2, 1.5, 0.12], [-1.15, 1.15, -0.42], [-2.35, 0.2, -0.1], [-1.5, 1.85, 0.16], [-0.95, 0.1, 0.9]][k];
      list.push({ mesh: slabMesh, kind: 3, tex: [T.found], cut: [a / W, b / H, w / W, h / H], col: [0.93, 0.7, 0.18], size: [sw, sh, 0.07],
        m: place([mix(px + (k < 3 ? -0.1 : 0.06) * up, lie[0], f), mix(py, FLOOR + 0.045, f * f), mix(0.02 + up * (0.3 + (k % 3) * 0.12), lie[1], f)], [-f * Math.PI / 2, 0, lie[2] * f], [sw * gone, sh * gone, 0.07 * gone]) });
    });
    // the frame, and three more that slide out of it and make a tunnel
    const red = part(s, 2.1, 2.7), tone = [mix(0.82, 0.8, red), mix(0.17, 0.13, red), mix(0.25, 0.21, red)];
    for (let k = 0; k < 4; k++) {
      const out = k ? part(s, 2.0, 2.7 + k * 0.06) * (1 - part(s, 3.02, 3.5)) : 1;
      if (out > 0) list.push({ mesh: gateMesh, kind: 1, col: tone, m: place([k * 1.25 * out, FLOOR + 1.825, 0]) });
    }
    // the answer comes back the other way
    if (back > 0) list.push({ mesh: sheetMesh, kind: 2, m: place([mix(7.5, -1.72 + pull * 0.6, back), FLOOR + 1.72, 0], [0, 0, 0], [3.0, 1.9, 1]), bend: 0.16, tex: [T.real, T.real, T.coded, T.coded], left: 0, right: 0 });
    return list;
  }

  const state = { s: 0, pull: -1.2, turn: 0 };
  function draw() {
    const r = canvas.getBoundingClientRect(), q = Math.min(devicePixelRatio || 1, 2), w = Math.round(r.width * q), h = Math.round(r.height * q);
    if (!w || !h) return;
    if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
    const { s, pull, turn } = state, tall = r.width <= 960, cams = tall ? narrow : wide, k = Math.min(3, Math.floor(s)), t = ease(s - k), a = cams[k], b = cams[k + 1];
    const at = a.at.map((v, i) => mix(v, b.at[i], t)), d = mix(a.d, b.d, t) * (tall ? 1 : Math.max(1, 1.62 / (r.width / r.height))), yaw = mix(a.yaw, b.yaw, t) + turn, up = mix(a.up, b.up, t);
    const eye = [at[0] + Math.sin(yaw) * Math.cos(up) * d, at[1] + Math.sin(up) * d, at[2] + Math.cos(yaw) * Math.cos(up) * d];
    const fov = tall ? 2 * Math.atan(Math.tan(0.31) * Math.max(1, r.height / r.width * 0.62)) : 0.62;
    const V = mul(persp(fov, r.width / r.height, 0.5, 60, tall ? 0 : 0.36, tall ? 0.42 : 0.02), look(eye, at));
    const c = [at[0], -0.4, 0], L = mul(ortho(6.2, 5.2, 1, 24), look([c[0] + sun[0] * 12, c[1] + sun[1] * 12, c[2] + sun[2] * 12], c));
    const night = part(s, 2.15, 2.8), bg = RED.map((v, i) => mix(v, INK[i], night)), list = things(s, pull);

    gl.enable(gl.DEPTH_TEST); gl.disable(gl.BLEND);
    gl.bindFramebuffer(gl.FRAMEBUFFER, fb); gl.viewport(0, 0, SIZE, SIZE); gl.clear(gl.DEPTH_BUFFER_BIT); gl.useProgram(depth.p); gl.uniformMatrix4fv(depth.u.L, false, L);
    list.forEach((o) => { gl.uniformMatrix4fv(depth.u.M, false, o.m); gl.uniform1f(depth.u.bend, o.bend || 0); gl.bindVertexArray(o.mesh.a); gl.drawElements(gl.TRIANGLES, o.mesh.n, gl.UNSIGNED_SHORT, 0); });

    gl.bindFramebuffer(gl.FRAMEBUFFER, null); gl.viewport(0, 0, w, h); gl.clearColor(...bg, 1); gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    const { u } = main; gl.useProgram(main.p); gl.uniformMatrix4fv(u.V, false, V); gl.uniformMatrix4fv(u.L, false, L); gl.uniform3fv(u.eye, eye); gl.uniform3fv(u.sun, sun); gl.uniform3fv(u.ground, bg); gl.uniform1f(u.gate, 0);
    [u.A, u.B, u.C, u.D, u.S].forEach((l, i) => gl.uniform1i(l, i)); gl.activeTexture(gl.TEXTURE4); gl.bindTexture(gl.TEXTURE_2D, shadow);
    const one = (o) => {
      gl.uniformMatrix4fv(u.M, false, o.m); gl.uniform1i(u.kind, o.kind); gl.uniform1f(u.bend, o.bend || 0); gl.uniform3fv(u.inv, (o.size || [1, 1, 1]).map((v) => 1 / (v * v)));
      gl.uniform3fv(u.col, o.col || [1, 1, 1]); gl.uniform4fv(u.cut, o.cut || [0, 0, 1, 1]); gl.uniform1f(u.left, o.left || 0); gl.uniform1f(u.right, o.right || 0); gl.uniform1f(u.alpha, o.alpha || 0);
      (o.tex || [T.raw]).forEach((x, i) => { gl.activeTexture(gl.TEXTURE0 + i); gl.bindTexture(gl.TEXTURE_2D, x); });
      gl.bindVertexArray(o.mesh.a); gl.drawElements(gl.TRIANGLES, o.mesh.n, gl.UNSIGNED_SHORT, 0);
    };
    one({ mesh: floorMesh, kind: 0, m: place([at[0], FLOOR, 0], [-Math.PI / 2, 0, 0], [60, 60, 1]) });
    list.forEach(one);
    gl.enable(gl.BLEND); gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA); gl.depthMask(false);
    const words = (tex, x, alpha, z = 2.35) => alpha > 0 && one({ mesh: floorMesh, kind: 4, tex: [tex], alpha, m: place([x, FLOOR + 0.004, z], [-Math.PI / 2, 0, 0], [3.0, 0.75, 1]) });
    words(T.home, -2.1, 0.3 * part(s, 1.2, 1.9) * (1 - part(s, 2.2, 2.6) * (1 - part(s, 3.4, 3.8))), mix(2.35, 1.5, part(s, 2.6, 3.4))); words(T.ai, 5.3, 0.3 * part(s, 2.5, 2.95) * (1 - part(s, 3.05, 3.3)));
    gl.depthMask(true); onColour(bg);
  }
  return { state, draw, canvas };
}
