const $ = (s, r = document) => [...r.querySelectorAll(s)];

// The invoice: find the private details, then really take them out of the page.
const sheet = document.getElementById('sheet'), say = document.getElementById('say');
const main = document.getElementById('act'), back = document.getElementById('back');
const pii = $('.pii', sheet), kept = pii.map((e) => e.textContent), start = say.textContent;
pii.forEach((e, i) => e.style.setProperty('--i', i));
function show(step) {
  sheet.classList.toggle('is-found', step === 1);
  sheet.classList.toggle('is-gone', step === 2);
  main.hidden = step === 2; back.hidden = step === 0;
  main.textContent = step ? `Black out all ${pii.length}` : 'Find private data';
  main.dataset.step = step;
  if (step === 0) say.textContent = start;
  if (step === 1) say.textContent = `${pii.length} places found: tax numbers, e-mail, phone, address and bank account. In the app you can untick any of them.`;
  if (step === 2) {
    const left = pii.filter((e, i) => sheet.textContent.includes(kept[i])).length;
    say.textContent = left ? `${left} places are still there.` : 'Gone. Select the invoice and copy it: the numbers are no longer in it.';
  }
}
main.addEventListener('click', () => {
  if (main.dataset.step === '1') {
    pii.forEach((e) => { e.style.width = `${e.getBoundingClientRect().width}px`; e.textContent = ''; });
    show(2); back.focus({ preventScroll: true });
  } else show(1);
});
back.addEventListener('click', () => {
  pii.forEach((e, i) => { e.textContent = kept[i]; e.style.width = ''; });
  show(0); main.focus({ preventScroll: true });
});
show(0);

// The tools: one picture at a time, arrow keys move between them.
const tabs = $('[role=tab]');
function pick(t, focus) {
  tabs.forEach((x) => {
    const on = x === t; x.setAttribute('aria-selected', on); x.tabIndex = on ? 0 : -1;
    document.getElementById(x.getAttribute('aria-controls')).hidden = !on;
  });
  if (focus) t.focus();
}
tabs.forEach((t, i) => {
  t.addEventListener('click', () => pick(t));
  t.addEventListener('keydown', (e) => {
    const to = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: tabs.length - 1 }[e.key];
    if (to === undefined) return;
    e.preventDefault(); pick(tabs[(to + tabs.length) % tabs.length], true);
  });
});
pick(tabs[0]);

const copy = document.getElementById('copy');
copy.addEventListener('click', async () => {
  try { await navigator.clipboard.writeText(document.getElementById('cmd').textContent); copy.textContent = 'Copied'; }
  catch { copy.textContent = 'Not copied'; }
  setTimeout(() => { copy.textContent = 'Copy'; }, 2000);
});

// The tray of paper, loaded only when it comes near.
const tray = document.getElementById('tray');
new IntersectionObserver((es, io) => {
  if (!es.some((e) => e.isIntersecting)) return;
  io.disconnect();
  import('./riffle.js').then(({ riffle }) => riffle(tray, { label: 'A tray of paper. Move over it to lift a sheet.' })).catch(() => tray.remove());
}, { rootMargin: '400px' }).observe(tray);
