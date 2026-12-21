function drawReport(detail, record, saved, onChange) {
  const d = record.d, p = record.p, el = detail;
  el.textContent = '';
  const h2 = document.createElement('h2'); h2.textContent = record.title || ''; el.appendChild(h2);
  const pp = document.createElement('p'); pp.textContent = record.path || ''; el.appendChild(pp);
  const note = document.createElement('p'); note.textContent = 'Historical scan report. No HDHomeRun signal history. Timing is approximate.'; el.appendChild(note);
  const cards = document.createElement('div'); cards.className = 'cards'; el.appendChild(cards);
  function card(b, s) { const a = document.createElement('article'); const bb = document.createElement('b'); bb.textContent = b; const sm = document.createElement('small'); sm.textContent = s; a.appendChild(bb); a.appendChild(sm); cards.appendChild(a); }
  function num(v) { return typeof v === 'number' && isFinite(v) ? v : null; }
  function fmt(s) { if (s == null) return '—'; s = Math.round(s); return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0'); }
  const complete = d && !d.error && !d.incomplete && !d.ffmpeg_exit;
  if (complete) {
    const dur = num(d.duration_s) || 0;
    card('Picture Grade', record.grade || '—');
    card('Duration', fmt(dur));
    card('Video Damaged', (num(d.video_damaged_seconds) != null ? num(d.video_damaged_seconds) + 's' : '—'));
    card('Sound', d.audio_checked ? (num(d.audio_damaged_seconds) != null ? num(d.audio_damaged_seconds) + 's affected' : '—') : 'Unavailable');
    card('Affected minutes', `${d.minutes_damaged ?? '—'} of ${d.minutes ?? '—'}`);
    card('Longest Run', num(d.longest_damaged_run_s) != null ? d.longest_damaged_run_s + 's' : '—');
    card('Patched', num(d.patched_pct) != null ? d.patched_pct + '%' : '—');
  } else {
    card('Decode', d ? 'Analysis incomplete or failed' : 'Unavailable');
    if (p) card('Duration', fmt(p.duration_s));
  }
  if (p) {
    card('Transport TEI', num(p.tei) != null ? String(p.tei) : '—');
    card('CC Errors', num(p.cc_errors) != null ? String(p.cc_errors) : '—');
    card('Resyncs', num(p.resyncs) != null ? String(p.resyncs) : '—');
    card('Suspected gaps', num(p.dropout_s) != null ? p.dropout_s + 's' : '—');
  } else card('Transport', 'Not checked');
  const dm = d && Array.isArray(d.damage_map) ? d.damage_map : null;
  const dur = complete ? Math.ceil(d.duration_s) : 0;
  if (dm && dur > 7) {
    const skip = 2, tail = 5;
    const entries = dm.filter(e => Array.isArray(e) && e[0] >= skip && e[0] < dur - tail);
    const maxSec = entries.length ? entries[entries.length - 1][0] : 0;
    const truncated = dm.length >= 3000;
    const end = truncated ? Math.min(maxSec + 1, dur - tail) : dur - tail;
    const hint = document.createElement('p');
    hint.textContent = 'Select a second to compare counts. Gray areas were not measured. ' +
      (truncated ? 'This scan saved only its first 3,000 affected seconds.' : '');
    el.appendChild(hint);
    const lanes = [
      { name: 'Concealed Blocks', idx: 1, color: 'rgba(0,220,220,0.7)' },
      { name: 'Video Errors', idx: 2, color: 'rgba(255,120,100,0.7)' }
    ];
    if (d.audio_checked) lanes.push({ name: 'Audio Errors', idx: 3, color: 'rgba(180,120,255,0.7)' });
    const W = 1000, H = 62;
    let cursor;
    const secMap = new Map();
    entries.forEach(e => secMap.set(e[0], e));
    let viewStart = 0, viewEnd = dur;
    const plot = document.createElement('div'); plot.className = 'plot'; plot.tabIndex = 0;
    const canvases = [], labels = [];
    lanes.forEach(ln => {
      const lbl = document.createElement('div'); lbl.className = 'label';
      const nm = document.createElement('span'); nm.textContent = ln.name;
      const bv = document.createElement('b'); bv.textContent = '—';
      lbl.appendChild(nm); lbl.appendChild(bv); plot.appendChild(lbl);
      const cv = document.createElement('canvas'); cv.width = W; cv.height = H; cv.style.width = '100%'; cv.style.height = H + 'px';
      plot.appendChild(cv); canvases.push(cv); labels.push(bv);
    });
    const blank = document.createElement('span'); plot.appendChild(blank);
    const axis = document.createElement('div'); axis.className = 'axis';
    const aS = document.createElement('span'), aM = document.createElement('span'), aE = document.createElement('span');
    axis.appendChild(aS); axis.appendChild(aM); axis.appendChild(aE); plot.appendChild(axis);
    function drawLane(ci, ln) {
      const cv = canvases[ci], ctx = cv.getContext('2d');
      ctx.clearRect(0, 0, W, H); ctx.fillStyle = '#1a1a2e'; ctx.fillRect(0, 0, W, H);
      const span = viewEnd - viewStart || 1;
      for (let q = 1; q < 4; q++) { const x = Math.round(q * W / 4); ctx.strokeStyle = 'rgba(255,255,255,0.1)'; ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, H); ctx.stroke(); }
      ctx.fillStyle = '#465369';
      if (skip > viewStart) ctx.fillRect(0,0,(skip-viewStart)*W/span,H);
      if (end < viewEnd) ctx.fillRect((end-viewStart)*W/span,0,W,H);
      let laneMax = 0;
      secMap.forEach((e, s) => { if (s >= viewStart && s < viewEnd && e[ln.idx] > laneMax) laneMax = e[ln.idx]; });
      const value = secMap.get(cursor)?.[ln.idx] ?? 0;
      labels[ci].textContent = cursor < skip || cursor >= end ? 'No data' : `${value} · max ${laneMax}`;
      secMap.forEach((e, s) => {
        if (s < viewStart || s >= viewEnd) return;
        const v = e[ln.idx] || 0; if (v <= 0) return;
        const x = Math.round((s - viewStart) / span * W);
        const bh = Math.max(4, Math.round(v / laneMax * (H - 4)));
        ctx.fillStyle = ln.color; ctx.fillRect(x, H - bh, Math.max(4, Math.round(W / span)), bh);
      });
      const cx = Math.round((cursor + .5 - viewStart) / span * W);
      ctx.strokeStyle = 'rgba(255,255,255,0.8)'; ctx.lineWidth = 1; ctx.beginPath(); ctx.moveTo(cx, 0); ctx.lineTo(cx, H); ctx.stroke();
    }
    let zoom = 'Whole';
    function update(persist = true) {
      cursor = Math.max(0, Math.min(cursor, dur - 1));
      const width = viewEnd - viewStart;
      if (cursor < viewStart || cursor >= viewEnd) {
        viewStart = Math.min(dur-width, Math.max(0, cursor - Math.floor(width/2)));
        viewEnd = viewStart + width;
      }
      aS.textContent = fmt(viewStart); aM.textContent = fmt(Math.round((viewStart + viewEnd) / 2)); aE.textContent = fmt(viewEnd);
      lanes.forEach((ln, i) => drawLane(i, ln));
      out.textContent = fmt(cursor);
      if (persist) onChange({cursor, viewStart, viewEnd, zoom});
    }
    const tools = document.createElement('div'); tools.className = 'tools';
    const out = document.createElement('output'); out.textContent = fmt(0);
    function zoomBtn(label, span) {
      const b = document.createElement('button'); b.textContent = label;
      b.setAttribute('aria-pressed', String(zoom === label));
      b.addEventListener('click', () => {
        zoom = label;
        viewStart = Math.max(0, cursor - Math.floor(span / 2));
        viewEnd = Math.min(dur, viewStart + span);
        viewStart = Math.max(0, viewEnd - span);
        tools.querySelectorAll('[aria-pressed]').forEach(x => x.setAttribute('aria-pressed', String(x === b)));
        update();
      });
      tools.appendChild(b); return b;
    }
    if (saved && saved.viewStart >= 0 && saved.viewEnd <= dur &&
        saved.cursor >= saved.viewStart && saved.cursor < saved.viewEnd) {
      ({cursor, viewStart, viewEnd, zoom} = saved);
    }
    zoomBtn('Whole', dur);
    zoomBtn('5 min', 300);
    const minute = zoomBtn('1 min', 60);
    const prevB = document.createElement('button'); prevB.textContent = '◀'; prevB.addEventListener('click', () => { cursor = Math.max(0, cursor - 1); update(); }); tools.appendChild(prevB);
    const nextB = document.createElement('button'); nextB.textContent = '▶'; nextB.addEventListener('click', () => { cursor = Math.min(dur - 1, cursor + 1); update(); }); tools.appendChild(nextB);
    tools.appendChild(out); el.appendChild(tools); el.appendChild(plot);
    plot.addEventListener('keydown', e => {
      if (e.key === 'ArrowRight') { e.preventDefault(); cursor = Math.min(dur - 1, cursor + 1); update(); }
      else if (e.key === 'ArrowLeft') { e.preventDefault(); cursor = Math.max(0, cursor - 1); update(); }
    });
    canvases.forEach(cv => cv.addEventListener('click', e => {
      const rect = cv.getBoundingClientRect();
      const x = (e.clientX - rect.left) / rect.width;
      cursor = Math.min(viewEnd - 1, Math.floor(viewStart + x * (viewEnd - viewStart)));
      plot.focus({preventScroll:true});
      update();
    }));
    const sorted = [...secMap.entries()].sort((a,b) =>
      b[1][1]-a[1][1] || b[1][2]-a[1][2] || b[1][3]-a[1][3]);
    cursor ??= sorted[0]?.[0] ?? skip;
    update(false);
    if (entries.length > 0) {
      const evDiv = document.createElement('div'); evDiv.className = 'events';
      const moments = [];
      evDiv.textContent = 'Inspect peaks: ';
      for (const [s] of sorted) {
        if (moments.length >= 3) break;
        let ok = true; for (const m of moments) if (Math.abs(s - m) < 30) { ok = false; break; }
        if (ok) moments.push(s);
      }
      moments.forEach(s => {
        const b = document.createElement('button'); b.textContent = fmt(s);
        b.addEventListener('click', () => { cursor = s; minute.click(); });
        evDiv.appendChild(b);
      });
      el.appendChild(evDiv);
    }
  }
}
