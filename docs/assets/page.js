const $ = (s, r = document) => [...r.querySelectorAll(s)], id = (x) => document.getElementById(x);
const clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));
const calm = matchMedia('(prefers-reduced-motion: reduce)');

/* One loop for everything that moves. It runs only while something still has to move. */
const follow = []; let busy = 0;
function wake() { if (!busy) busy = requestAnimationFrame(step); }
function step() {
  let on = false;
  follow.forEach((f) => {
    const to = f.goal(), d = to - f.now; if (f.now === to) return;
    f.now = calm.matches || Math.abs(d) < (f.end || 0.0008) ? to : f.now + d * (f.speed || 0.13); f.set(f.now); on = true;
  });
  busy = 0; if (on) wake();
}
const add = (goal, set, now, speed) => { const f = { goal, set, now, speed }; follow.push(f); set(now); return f; };
addEventListener('scroll', wake, { passive: true }); addEventListener('resize', wake);

/* The story: the chapters move the 3D scene. */
const chapters = $('.chapter'), stage = id('scene').parentElement;
function chapterNow() {
  const mid = innerHeight / 2, at = chapters.map((c) => { const r = c.getBoundingClientRect(); return innerWidth <= 960 ? r.bottom - mid : r.top + r.height / 2; });
  if (at[0] <= mid || scrollY > 0) for (let i = 0; i < at.length - 1; i++) if (at[i + 1] > mid) { const s = clamp(i + (mid - at[i]) / (at[i + 1] - at[i]), 0, 4); return calm.matches ? Math.round(s) : s; }
  return scrollY > 0 ? 4 : 0;
}
import('./scene.js').then(({ scene }) => scene(id('scene'), { onColour: (c) => document.documentElement.style.setProperty('--stage', `rgb(${c.map((v) => Math.round(v * 255)).join(' ')})`) })).then((view) => {
  if (!view) throw Error('no WebGL');
  const { state, draw } = view; let seen = true, wanted = 0;
  const paint = () => { if (seen && !wanted) wanted = requestAnimationFrame(() => { wanted = 0; draw(); }); };
  let pull = 0.05, turn = 0;
  add(chapterNow, (v) => { state.s = v; paint(); }, chapterNow(), 0.11);
  add(() => pull, (v) => { state.pull = v; paint(); }, calm.matches ? 0.05 : -1.9, 0.045);
  add(() => turn, (v) => { state.turn = v; paint(); }, 0, 0.08);
  if (matchMedia('(hover: hover)').matches && !calm.matches) id('story').addEventListener('pointermove', (e) => {
    const x = e.clientX / innerWidth; pull = clamp((x - 0.66) * 2.6, -0.8, 0.8); turn = (x - 0.5) * 0.22; wake();
  });
  new IntersectionObserver(([e]) => { seen = e.isIntersecting; paint(); }).observe(stage);
  new ResizeObserver(paint).observe(stage);
  id('scene').addEventListener('webglcontextlost', () => document.documentElement.classList.add('flat'));
  document.documentElement.classList.add('live'); wake();
}).catch(() => document.documentElement.classList.add('flat'));

/* Sections further down get --p, from 0 (coming in) to 1 (in the middle of the window). */
if (!calm.matches) $('[data-scroll]').forEach((el) => {
  const goal = () => { const r = el.getBoundingClientRect(); return clamp((innerHeight - r.top) / (innerHeight * 0.5 + Math.min(r.height, innerHeight * 1.2) * 0.5)); };
  add(goal, (v) => el.style.setProperty('--p', v.toFixed(4)), goal());
});

/* The invoice in three versions. The private words are really taken out of the page. */
const sheet = id('sheet'), pii = $('.pii', sheet), kept = pii.map((e) => e.textContent), say = id('say'), first = say.textContent;
$('.seg button').forEach((b) => b.addEventListener('click', () => {
  const v = +b.dataset.v;
  $('.seg button').forEach((x) => x.setAttribute('aria-pressed', x === b));
  pii.forEach((e, i) => { if (v === 1 && e.textContent === kept[i]) e.style.width = `${e.getBoundingClientRect().width}px`; else if (v !== 1) e.style.width = ''; });
  sheet.className = `sheet v${v}`;
  pii.forEach((e, i) => { e.textContent = v === 0 ? kept[i] : v === 1 ? '' : `[${e.dataset.k}]`; e.style.setProperty('--i', i); });
  const left = kept.filter((k) => sheet.textContent.includes(k)).length;
  say.textContent = v === 0 ? first : left ? `${left} places are still there.` : v === 1 ? `${pii.length} places taken out. Copy the text: the words are no longer in it.` : `${pii.length} places replaced. The items, amounts and dates are still there to ask about.`;
}));
const tilt = id('tilt');
if (matchMedia('(hover: hover)').matches && !calm.matches) {
  let rx = 8, ry = -16; const rest = () => { rx = 8; ry = -16; wake(); };
  add(() => rx, (v) => tilt.style.setProperty('--rx', `${v.toFixed(2)}deg`), rx).end = 0.02;
  add(() => ry, (v) => tilt.style.setProperty('--ry', `${v.toFixed(2)}deg`), ry).end = 0.02;
  tilt.addEventListener('pointermove', (e) => { const r = tilt.getBoundingClientRect(); ry = ((e.clientX - r.left) / r.width - 0.5) * 18; rx = (0.5 - (e.clientY - r.top) / r.height) * 12; wake(); });
  tilt.addEventListener('pointerleave', rest);
}

/* The tools: a ring of windows. Tabs, arrow keys, a click on a side window or a swipe turn it. */
const tabs = $('[role=tab]'), cards = $('.card'), ring = id('ring'); let here = 0;
function pick(i, focus) {
  here = (i + tabs.length) % tabs.length;
  tabs.forEach((t, k) => { const on = k === here; t.setAttribute('aria-selected', on); t.tabIndex = on ? 0 : -1; });
  cards.forEach((c, k) => { let o = k - here; if (o > 3) o -= 7; if (o < -3) o += 7; c.style.setProperty('--o', o); c.classList.toggle('is-far', Math.abs(o) > 2); c.setAttribute('aria-hidden', o !== 0); });
  if (focus) tabs[here].focus({ preventScroll: true });
  const t = tabs[here], bar = t.parentElement; bar.scrollTo({ left: t.offsetLeft - (bar.clientWidth - t.offsetWidth) / 2, behavior: calm.matches ? 'auto' : 'smooth' });
}
tabs.forEach((t, i) => {
  t.addEventListener('click', () => pick(i));
  t.addEventListener('keydown', (e) => { const to = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: tabs.length - 1 }[e.key]; if (to !== undefined) { e.preventDefault(); pick(to, true); } });
});
let down = null;
ring.addEventListener('pointerdown', (e) => { down = e.clientX; });
addEventListener('pointerup', (e) => {
  if (down === null) return; const d = e.clientX - down; down = null;
  if (Math.abs(d) > 40) pick(here - Math.sign(d)); else { const c = e.target.closest?.('.card'); if (c) pick(cards.indexOf(c)); }
});
addEventListener('pointercancel', () => { down = null; });
pick(0);

const copy = id('copy');
copy.addEventListener('click', async () => {
  try { await navigator.clipboard.writeText(id('cmd').textContent); copy.textContent = 'Copied'; } catch { copy.textContent = 'Not copied'; }
  setTimeout(() => { copy.textContent = 'Copy'; }, 2000);
});
