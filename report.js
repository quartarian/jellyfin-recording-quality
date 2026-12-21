function healthButton(classes) {
  // Jellyfin Web's custom-elements polyfill only accepts the legacy string type extension.
  const button = document.createElement('button', 'emby-button');
  button.type = 'button';
  button.className = classes + ' emby-button';
  return button;
}

function healthIcon(element, name) {
  // Jellyfin supplies Material icons via class names. Keep text in the standalone page.
  if (!customElements.get('emby-button')) return;
  const icon = document.createElement('span');
  icon.className = 'material-icons ' + name;
  icon.setAttribute('aria-hidden', 'true');
  element.replaceChildren(icon);
}

function themeColors(el) {
  const ink = getComputedStyle(el).color;
  for (let node = el; node; node = node.parentElement) {
    const background = getComputedStyle(node).backgroundColor;
    if (background !== 'transparent' && !/^rgba\(.*,\s*0\)$/.test(background)) {
      return {ink, background};
    }
  }
  return {ink, background:getComputedStyle(document.body).backgroundColor};
}

function drawReport(detail, record, saved, onChange) {
  const d = record.d, p = record.p, el = detail;
  el.textContent = '';
  const heading = document.createElement('div');
  heading.className = 'sectionTitleContainer flex align-items-center';
  const h2 = document.createElement('h2');
  h2.className = 'sectionTitle';
  h2.textContent = record.title || '';
  heading.appendChild(h2);
  el.appendChild(heading);
  const pp = document.createElement('p'); pp.className = 'secondaryText'; pp.textContent = record.path || ''; el.appendChild(pp);
  if (record.dateLabel) {
    const dt = document.createElement('p'); dt.textContent = record.dateLabel; el.appendChild(dt);
  }
  // Single anchor wraps thumbnail + link text; textContent only (Jellyfin
  // translates dollar-brace strings), image hides itself on load error.
  if (record.mediaUrl && record.imageUrl) {
    const link = document.createElement('a'); link.href = record.mediaUrl;
    link.className = 'media-link button-link emby-button';
    const img = document.createElement('img'); img.src = record.imageUrl; img.alt = '';
    img.addEventListener('error', () => { img.hidden = true; });
    const txt = document.createElement('span'); txt.textContent = 'View in Jellyfin';
    link.appendChild(img); link.appendChild(txt); el.appendChild(link);
  }
  const note = document.createElement('p');
  note.className = 'fieldDescription';
  note.textContent = record.samples && record.samples.length
    ? 'Signal readings captured by the HDHomeRun during recording.'
    : 'Historical scan report. No HDHomeRun signal history. Timing is approximate.';
  el.appendChild(note);
  const cards = document.createElement('div'); cards.className = 'cards'; el.appendChild(cards);
  function card(b, s) {
    const a = document.createElement('article');
    a.className = 'paperList';
    const bb = document.createElement('b');
    bb.textContent = b;
    const sm = document.createElement('small');
    sm.className = 'secondaryText';
    sm.textContent = s;
    a.append(bb, sm);
    cards.appendChild(a);
  }
  function num(v) { return typeof v === 'number' && isFinite(v) ? v : null; }
  function fmt(s) {
    if (s == null) return '—';
    s = Math.round(s);
    const hours = Math.floor(s / 3600);
    const minutes = Math.floor(s / 60) % 60;
    const seconds = String(s % 60).padStart(2, '0');
    return hours ? hours + ':' + String(minutes).padStart(2, '0') + ':' + seconds
      : minutes + ':' + seconds;
  }
  const complete = d && !d.error && !d.incomplete && !d.ffmpeg_exit;
  if (complete) {
    const dur = num(d.duration_s) || 0;
    card('Picture', record.grade === 'No picture errors' ? '✓ Healthy' : record.grade || '—');
    card('Duration', fmt(dur));
    card('Video Damaged', (num(d.video_damaged_seconds) != null ? num(d.video_damaged_seconds) + 's' : '—'));
    card('Sound', d.audio_checked ? (num(d.audio_damaged_seconds) != null ? num(d.audio_damaged_seconds) + 's affected' : '—') : 'Unavailable');
    // Jellyfin Web treats dollar-brace expressions as localization tokens.
    card('Minutes with picture damage', num(d.minutes_damaged) == null || num(d.minutes) == null
      ? 'Unavailable' : d.minutes_damaged + ' of ' + d.minutes + ' minutes had at least one damaged second.');
    card('Longest Run', num(d.longest_damaged_run_s) != null ? d.longest_damaged_run_s + 's' : '—');
    card('Patched', num(d.patched_pct) != null ? d.patched_pct + '%' : '—');
  } else {
    const analysis = record.c && record.c.analysis;
    const pending = { queued: 'Analysis queued', running: 'Analyzing now', failed: 'Analysis failed' }[analysis];
    card(record.c ? 'Picture' : 'Decode', record.c && !d ? (pending || 'Not analyzed yet') : (d ? 'Analysis incomplete or failed' : 'Unavailable'));
    if (record.c) card('Duration', fmt(record.c.seconds));
    else if (p) card('Duration', fmt(p.duration_s));
  }
  if (record.c) {
    const c = record.c, parts = [];
    const pct = v => typeof v === 'number' && isFinite(v) ? Math.round(v) + '%' : null;
    if (c.tuner != null) parts.push(String(c.tuner));
    if (c.channel != null) parts.push('ch ' + c.channel + (c.channel_name ? ' ' + c.channel_name : ''));
    if (c.status === 'recording') parts.push('recording now');
    const ms = pct(c.min_strength); if (ms) parts.push('min strength ' + ms);
    const mq = pct(c.min_quality); if (mq) parts.push('min quality ' + mq);
    const msym = pct(c.min_symbol); if (msym) parts.push('min symbol quality ' + msym);
    if (c.symbol_dips > 0) parts.push(c.symbol_dips + (c.symbol_dips === 1 ? ' second' : ' seconds') + ' below 100% symbol quality');
    // coverage is a 0..1 fraction; readings above are already percentages.
    const cov = pct(c.coverage * 100); if (cov) parts.push('signal recorded for ' + cov + ' of the recording');
    card('Reception', parts.join(' · '));
  }
  if (p) {
    card('Transport TEI', num(p.tei) != null ? String(p.tei) : '—');
    card('CC Errors', num(p.cc_errors) != null ? String(p.cc_errors) : '—');
    card('Resyncs', num(p.resyncs) != null ? String(p.resyncs) : '—');
    card('Suspected gaps', num(p.dropout_s) != null ? p.dropout_s + 's' : '—');
  } else card('Transport', 'Not checked');
  const dm = d && Array.isArray(d.damage_map) ? d.damage_map : null;
  const samples = Array.isArray(record.samples) ? record.samples : null;
  // Packet evidence read live from the DVR file: [[t, tei, continuity, sync]] and gaps [[t, seconds]].
  const transport = record.transport && Array.isArray(record.transport.seconds) ? record.transport : null;
  const captured = record.c ? Math.max(record.c.seconds || 0, Math.ceil((record.c.transport && record.c.transport.position) || 0)) : 0;
  const dur = complete ? Math.ceil(d.duration_s) : ((samples && samples.length) || transport ? captured : 0);
  if (dur > 0 && ((dm && complete) || (samples && samples.length) || transport)) {
    const skip = 2, tail = 5;
    const hasDamage = !!(dm && complete);
    const entries = hasDamage ? dm.map(([s, ...values]) => [Math.round(s), ...values])
      .filter(e => e[0] >= skip && e[0] < dur - tail) : [];
    const maxSec = entries.length ? entries[entries.length - 1][0] : 0;
    const truncated = hasDamage && (d.damage_truncated != null ? !!d.damage_truncated : dm.length >= 3000);
    const end = truncated ? Math.min(maxSec + 1, dur - tail) : dur - tail;
    const hint = document.createElement('p');
    hint.className = 'fieldDescription';
    hint.textContent = 'Tap to select a second. Pinch to zoom, then swipe left or right to scroll. Gray areas were not measured. ' +
      (truncated ? 'This scan saved only its first 3,000 affected seconds.' : '');
    el.appendChild(hint);
    const lanes = [];
    if (samples && samples.length) {
      lanes.push({ name: 'Signal strength', idx: 1, kind: 'signal', color: '#239a88' });
      lanes.push({ name: 'Signal quality', idx: 2, kind: 'signal', color: '#c98138' });
      lanes.push({ name: 'Symbol quality', idx: 3, kind: 'signal', color: '#9570cb' });
    }
    if (transport) lanes.push({ name: 'Packet errors', kind: 'packets', color: '#d0505a' });
    if (hasDamage) {
      lanes.push({ name: 'Concealed Blocks', idx: 1, color: '#398ace' });
      lanes.push({ name: 'Video Errors', idx: 2, color: '#d35c52' });
      if (d.audio_checked) lanes.push({ name: 'Audio Errors', idx: 3, color: '#be609d' });
    }
    const W = 1000, H = 62;
    let cursor;
    const secMap = new Map();
    entries.forEach(e => {
      const existing = secMap.get(e[0]);
      if (existing) lanes.forEach(lane => { existing[lane.idx] += e[lane.idx]; });
      else secMap.set(e[0], e);
    });
    const sampleMap = new Map();
    // The tuner reports symbol quality 0 until it has locked onto a newly tuned channel.
    const firstLock = samples ? (samples.find(r => r[5] === 0 && r[3] > 0) || [Infinity])[0] : Infinity;
    const tuning = row => row[5] === 0 && row[0] < firstLock;
    if (samples) samples.forEach(row => sampleMap.set(row[0], row));
    const packetMap = new Map();
    const gaps = transport ? transport.gaps.filter(g => Array.isArray(g) && isFinite(g[0]) && isFinite(g[1])) : [];
    if (transport) transport.seconds.forEach(row => packetMap.set(row[0], (row[1] || 0) + (row[2] || 0) + (row[3] || 0)));
    const gapAt = t => gaps.find(g => t >= g[0] && t < g[0] + Math.max(1, g[1]));
    let viewStart = 0, viewEnd = dur;
    const plot = document.createElement('div'); plot.className = 'plot'; plot.tabIndex = 0;
    const canvases = [], labels = [];
    lanes.forEach(ln => {
      const lbl = document.createElement('div'); lbl.className = 'label';
      const nm = document.createElement('span'); nm.textContent = ln.name;
      const bv = document.createElement('b'); bv.textContent = '—';
      lbl.appendChild(nm); lbl.appendChild(bv); plot.appendChild(lbl);
      const cv = document.createElement('canvas'); cv.width = W; cv.height = H;
      plot.appendChild(cv); canvases.push(cv); labels.push(bv);
    });
    const blank = document.createElement('span'); plot.appendChild(blank);
    const axis = document.createElement('div'); axis.className = 'axis';
    const aS = document.createElement('span'), aM = document.createElement('span'), aE = document.createElement('span');
    axis.appendChild(aS); axis.appendChild(aM); axis.appendChild(aE); plot.appendChild(axis);
    function drawLane(ci, ln, colors) {
      const cv = canvases[ci], ctx = cv.getContext('2d');
      ctx.clearRect(0, 0, W, H); ctx.fillStyle = colors.background; ctx.fillRect(0, 0, W, H);
      const span = viewEnd - viewStart || 1;
      ctx.save();
      ctx.strokeStyle = colors.ink;
      ctx.globalAlpha = .15;
      for (let q = 1; q < 4; q++) { const x = Math.round(q * W / 4); ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, H); ctx.stroke(); }
      ctx.fillStyle = colors.ink;
      ctx.globalAlpha = .2;
      ctx.fillRect(0, H - 1, W, 1);
      if (!ln.kind) {
        if (skip > viewStart) ctx.fillRect(0,0,(skip-viewStart)*W/span,H);
        if (end < viewEnd) ctx.fillRect((end-viewStart)*W/span,0,W,H);
      }
      ctx.globalAlpha = 1;
      if (ln.kind === 'signal') {
        const crow = sampleMap.get(cursor);
        let label = 'No data';
        if (crow) {
          const st = crow[5];
          if (tuning(crow)) label = 'Tuning';
          else if (st === 0 && crow[ln.idx] != null) label = Math.round(crow[ln.idx]) + '%';
          else if (st === 2) label = 'Tuner uncertain';
          else if (st === 3) label = 'Tuner unreachable';
        }
        labels[ci].textContent = label;
        ctx.lineWidth = 2; ctx.strokeStyle = ln.color;
        samples.forEach(row => {
          const s = row[0];
          if (s < viewStart || s >= viewEnd) return;
          const x1 = (s - .5 - viewStart) / span * W, x2 = (s + .5 - viewStart) / span * W;
          if (tuning(row)) {
            ctx.globalAlpha = .2; ctx.fillRect(x1, 0, x2 - x1, H); ctx.globalAlpha = 1;
          } else if (row[5] === 0 && row[ln.idx] != null) {
            const y = H - 2 - row[ln.idx] / 100 * (H - 4);
            ctx.beginPath(); ctx.moveTo(x1, y); ctx.lineTo(x2, y); ctx.stroke();
          } else if (row[5] !== 0) {
            ctx.globalAlpha = .2; ctx.fillRect(x1, 0, x2 - x1, H); ctx.globalAlpha = 1;
          }
        });
      } else if (ln.kind === 'packets') {
        let laneMax = 0;
        packetMap.forEach((v, t) => { if (t >= viewStart && t < viewEnd && v > laneMax) laneMax = v; });
        const gap = gapAt(cursor);
        labels[ci].textContent = gap ? 'Signal gap · ' + Math.round(gap[1]) + ' s missing'
          : (packetMap.get(cursor) || 0) + ' · max ' + laneMax;
        ctx.fillStyle = ln.color;
        gaps.forEach(g => {
          const x1 = (g[0] - viewStart) / span * W, x2 = (g[0] + Math.max(1, g[1]) - viewStart) / span * W;
          if (x2 < 0 || x1 > W) return;
          ctx.globalAlpha = .3; ctx.fillRect(x1, 0, Math.max(3, x2 - x1), H); ctx.globalAlpha = 1;
        });
        packetMap.forEach((v, t) => {
          if (t < viewStart || t >= viewEnd || v <= 0) return;
          const x = Math.round((t - viewStart - .5) / span * W);
          const bh = Math.max(4, Math.round(v / laneMax * (H - 4)));
          ctx.fillRect(x, H - bh, Math.max(4, Math.round(W / span)), bh);
        });
      } else {
      let laneMax = 0;
      secMap.forEach((e, s) => { if (s >= viewStart && s < viewEnd && e[ln.idx] > laneMax) laneMax = e[ln.idx]; });
      const value = secMap.get(cursor)?.[ln.idx] ?? 0;
      labels[ci].textContent = cursor < skip || cursor >= end ? 'No data' : value + ' · max ' + laneMax;
      secMap.forEach((e, s) => {
        if (s < viewStart || s >= viewEnd) return;
        const v = e[ln.idx] || 0; if (v <= 0) return;
        const x = Math.round((s - viewStart - .5) / span * W);
        const bh = Math.max(4, Math.round(v / laneMax * (H - 4)));
        ctx.fillStyle = ln.color; ctx.fillRect(x, H - bh, Math.max(4, Math.round(W / span)), bh);
      });
      }
      const cx = Math.round((cursor - viewStart) / span * W);
      ctx.globalAlpha = .8;
      ctx.strokeStyle = colors.ink; ctx.lineWidth = 1; ctx.beginPath(); ctx.moveTo(cx, 0); ctx.lineTo(cx, H); ctx.stroke();
      ctx.restore();
    }
    const minWidth = 5;
    const clampWidth = n => Math.max(minWidth, Math.min(dur, Math.round(n)));
    function setWindow(start, width) {
      viewStart = Math.max(0, Math.min(dur - width, Math.round(start)));
      viewEnd = viewStart + width;
    }
    function update(persist = true) {
      cursor = Math.max(0, Math.min(Math.round(cursor), dur - 1));
      const width = viewEnd - viewStart;
      plot.classList.toggle('pannable', width < dur);
      if (cursor < viewStart || cursor >= viewEnd) {
        setWindow(cursor < viewStart ? cursor : cursor - width + 1, width);
      }
      aS.textContent = fmt(viewStart); aM.textContent = fmt(Math.round((viewStart + viewEnd) / 2)); aE.textContent = fmt(viewEnd);
      const colors = themeColors(plot);
      lanes.forEach((ln, i) => drawLane(i, ln, colors));
      out.textContent = fmt(cursor);
      if (playButton) playButton.textContent = 'Play from ' + fmt(cursor);
      zoomIn.disabled = width <= minWidth;
      zoomOut.disabled = whole.disabled = width === dur;
      if (persist) onChange({cursor, viewStart, viewEnd});
    }
    const tools = document.createElement('div'); tools.className = 'tools';
    const out = document.createElement('output'); out.textContent = fmt(0);
    function zoomTo(seconds) {
      const width = clampWidth(seconds);
      setWindow(cursor - Math.floor(width / 2), width);
      update();
    }
    function zoomBtn(label, factor, icon) {
      const b = healthButton('paper-icon-button-light');
      b.textContent = b.title = label;
      b.setAttribute('aria-label', label);
      healthIcon(b, icon);
      b.addEventListener('click', () => zoomTo(factor ? (viewEnd - viewStart) * factor : dur));
      tools.appendChild(b); return b;
    }
    if (saved && saved.viewStart >= 0 && saved.viewEnd <= dur &&
        saved.cursor >= saved.viewStart && saved.cursor < saved.viewEnd) {
      ({cursor, viewStart, viewEnd} = saved);
    }
    const whole = zoomBtn('Whole', null, 'fit_screen');
    const zoomOut = zoomBtn('− Zoom out', 2, 'zoom_out');
    const zoomIn = zoomBtn('+ Zoom in', .5, 'zoom_in');
    tools.appendChild(out); el.appendChild(tools);
    // Playback starts the media at the selected second through Jellyfin's remote control API.
    let playButton = null;
    if (record.player) {
      const playRow = document.createElement('div'); playRow.className = 'tools play-row';
      const message = document.createElement('span'); message.className = 'fieldDescription';
      const start = (target, label) => {
        message.textContent = 'Starting playback' + (label ? ' on ' + label : '') + '…';
        record.player.play(target, cursor).then(
          () => { message.textContent = label ? 'Playing on ' + label + '.' : ''; },
          () => { message.textContent = 'Could not start playback.'; });
      };
      playButton = healthButton('raised button-submit');
      playButton.addEventListener('click', () => start(null, ''));
      const elsewhere = healthButton('raised');
      elsewhere.textContent = 'Play on…';
      elsewhere.addEventListener('click', () => {
        elsewhere.disabled = true;
        record.player.targets().then(list => {
          elsewhere.remove();
          if (!list.length) message.textContent = 'No other devices can be controlled right now.';
          list.forEach(t => {
            const b = healthButton('raised');
            b.textContent = t.name;
            b.addEventListener('click', () => start(t.id, t.name));
            playRow.insertBefore(b, message);
          });
        }, () => { elsewhere.disabled = false; message.textContent = 'Could not list devices.'; });
      });
      playRow.appendChild(playButton); playRow.appendChild(elsewhere); playRow.appendChild(message);
      el.appendChild(playRow);
    }
    el.appendChild(plot);
    plot.addEventListener('keydown', e => {
      if (e.altKey || e.ctrlKey || e.metaKey) return;
      if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
        e.preventDefault();
        cursor += e.key === 'ArrowRight' ? 1 : -1;
        update();
      } else if (e.key === '+' || e.key === '=' || e.key === '-') {
        e.preventDefault();
        (e.key === '-' ? zoomOut : zoomIn).click();
      }
    });
    // Anchor the scrubber on screen while all lanes move together. Persist
    // once per gesture so dragging never floods the browser history API.
    const pointers = new Map();
    let drag, pinch;
    function geometry() {
      const [a, b] = pointers.values();
      const rect = drag.rect;
      return {
        distance: Math.max(1, Math.hypot(a.x - b.x, a.y - b.y)),
        center: ((a.x + b.x) / 2 - rect.left) / rect.width
      };
    }
    function beginDrag(point, rect, moved) {
      drag = {x:point.x, y:point.y, rect, start:viewStart,
        width:viewEnd-viewStart, second:cursor, moved};
    }
    plot.addEventListener('pointerdown', e => {
      if (e.button !== 0 || pointers.size >= 2 || !canvases.includes(e.target)) return;
      const point = {x:e.clientX, y:e.clientY};
      pointers.set(e.pointerId, point);
      e.target.setPointerCapture(e.pointerId);
      if (pointers.size === 1) {
        beginDrag(point, e.target.getBoundingClientRect(), false);
      } else {
        const {distance, center} = geometry();
        const width = viewEnd - viewStart;
        pinch = {distance, width, anchor:viewStart + center * width, second:cursor};
      }
    });
    function pan(e) {
      if (!pointers.has(e.pointerId)) return;
      pointers.set(e.pointerId, {x:e.clientX, y:e.clientY});
      if (pinch) {
        // Derive each frame from the original span to avoid cumulative rounding.
        const {distance, center} = geometry();
        const width = clampWidth(pinch.width * pinch.distance / distance);
        setWindow(pinch.anchor - center * width, width);
        cursor = pinch.second >= viewStart && pinch.second < viewEnd ? pinch.second :
          Math.max(viewStart, Math.min(viewEnd - 1, Math.round(pinch.anchor)));
        update(false);
        return;
      }
      const dx = drag.x - e.clientX;
      if (!drag.moved && Math.abs(dx) < 6) return;
      drag.moved = true;
      const offset = Math.round(dx * drag.width / drag.rect.width);
      const previous = viewStart;
      setWindow(drag.start + offset, drag.width);
      if (previous === viewStart) return;
      cursor = drag.second + viewStart - drag.start;
      update(false);
    }
    plot.addEventListener('pointermove', pan);
    function finish(e) {
      if (!pointers.has(e.pointerId)) return;
      if (e.type === 'pointerup') pan(e);
      pointers.delete(e.pointerId);
      if (pointers.size) {
        pinch = null;
        // The remaining finger can pan immediately, but lifting it isn't a tap.
        beginDrag(pointers.values().next().value, drag.rect, true);
        return;
      }
      const gesture = drag;
      drag = null;
      if (!gesture.moved) {
        if (e.type !== 'pointerup' || Math.abs(e.clientY - gesture.y) >= 6) return;
        const x = (e.clientX - gesture.rect.left) / gesture.rect.width;
        cursor = Math.max(viewStart, Math.min(viewEnd - 1, Math.round(viewStart + x * gesture.width)));
        plot.focus({preventScroll:true});
      }
      update();
    }
    for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) {
      plot.addEventListener(type, finish);
    }
    const sorted = [...secMap.entries()].sort((a,b) =>
      b[1][1]-a[1][1] || b[1][2]-a[1][2] || b[1][3]-a[1][3]);
    let initialCursor = 0;
    if (entries.length) initialCursor = sorted[0]?.[0] ?? skip;
    else {
      let worstSym = Infinity;
      if (samples) for (const r of samples) {
        if (r[5] === 0 && r[3] != null && !tuning(r) && r[3] < worstSym) { worstSym = r[3]; initialCursor = r[0]; }
      }
    }
    cursor ??= initialCursor;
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
        const b = healthButton('raised'); b.textContent = fmt(s);
        b.addEventListener('click', () => { cursor = s; zoomTo(Math.min(viewEnd - viewStart, 60)); });
        evDiv.appendChild(b);
      });
      el.appendChild(evDiv);
    }
  }
  if (record.remove) deleteSection(el, record);
}

// Destructive action at the very bottom of the report, behind a confirmation dialog.
function deleteSection(el, record) {
  const section = document.createElement('div');
  section.className = 'verticalSection delete-section';
  const button = healthButton('raised button-delete');
  button.textContent = 'Delete recording';
  const note = document.createElement('p');
  note.className = 'fieldDescription';
  const recording = record.c && record.c.status === 'recording';
  if (recording) {
    button.disabled = true;
    note.textContent = 'Stop the recording in Jellyfin\u2019s DVR before deleting it.';
  } else {
    note.textContent = 'Deletes the file from disk and removes it from Jellyfin, together with this report.';
  }

  button.addEventListener('click', () => {
    const dialog = document.createElement('dialog');
    dialog.className = 'rh-dialog';
    dialog.setAttribute('aria-labelledby', 'rhDeleteTitle');
    const title = document.createElement('h2');
    title.id = 'rhDeleteTitle';
    title.textContent = 'Delete recording?';
    const what = document.createElement('p');
    what.textContent = [record.title, record.dateLabel, record.sizeLabel].filter(Boolean).join(' \u00b7 ');
    const warning = document.createElement('p');
    warning.textContent = 'This permanently deletes the recording file from disk, its signal readings and its health report. Any queued analysis is cancelled. This can\u2019t be undone.';
    const status = document.createElement('p');
    status.className = 'fieldDescription';
    status.setAttribute('role', 'status');
    const actions = document.createElement('div');
    actions.className = 'tools';
    const cancel = healthButton('raised');
    cancel.textContent = 'Cancel';
    cancel.autofocus = true;
    const confirm = healthButton('raised button-delete');
    confirm.textContent = 'Delete';
    cancel.addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => dialog.remove());
    confirm.addEventListener('click', () => {
      cancel.disabled = confirm.disabled = true;
      status.textContent = 'Deleting\u2026';
      record.remove().then(() => {
        dialog.close();
        if (record.onDeleted) record.onDeleted();
      }, () => {
        status.textContent = 'Jellyfin could not delete this recording. Check that it still exists and that you can delete media.';
        cancel.disabled = confirm.disabled = false;
      });
    });
    actions.appendChild(cancel);
    actions.appendChild(confirm);
    [title, what, warning, status, actions].forEach(n => dialog.appendChild(n));
    el.appendChild(dialog);
    // Native dialogs default to black on white; match the active Jellyfin theme instead.
    const colors = themeColors(el);
    dialog.style.background = colors.background;
    dialog.style.color = colors.ink;
    dialog.showModal();
    cancel.focus();
  });

  section.appendChild(button);
  section.appendChild(note);
  el.appendChild(section);
}
