function initHealth(root, api) {
  var liveTimer = null, liveGen = 0, allRecords = [], filtered = [], page = 0, perPage = 50;
  var $ = function(sel) { return root.querySelector('[data-rh="' + sel + '"]'); };
  let archiveGen = 0, reportGen = 0;
  let route, selected = null, graph = null;
  var setText = function(sel, txt) { var el = $(sel); if (el) el.textContent = txt; };
  var basename = function(p) { return p ? p.replace(/\\/g, '/').replace(/\/+$/, '').split('/').pop() || p : ''; };

  healthIcon($('refresh'), 'refresh');
  healthIcon($('previousReport'), 'chevron_left');
  healthIcon($('nextReport'), 'chevron_right');

  function gradeRecord(d) {
    if (!d || d.incomplete || d.error || d.ffmpeg_exit || !d.minutes) return 'Unknown';
    var pct = d.minutes > 0 ? (d.minutes_heavy / d.minutes) * 100 : 0;
    var pp = d.patched_pct || 0;
    var dmgPct = d.minutes > 0 ? (d.minutes_damaged / d.minutes) * 100 : 0;
    var lr = d.longest_damaged_run_s || 0;
    if (pct >= 20 || pp >= 2) return 'Severe';
    if (pct >= 5 || pp >= 0.5 || lr >= 30) return 'Heavy';
    if ((d.minutes_heavy || 0) > 0 || pp >= 0.05 || dmgPct >= 25) return 'Moderate';
    if (d.minutes_damaged || d.video_damaged_seconds || pp > 0) return 'Minor';
    return 'No picture errors';
  }

  function hasIssues(d, p) {
    if (!d && !p) return false;
    if (d) {
      if ((d.video_damaged_seconds || 0) > 0 || (d.audio_damaged_seconds || 0) > 0) return true;
      if ((d.minutes_damaged || 0) > 0 || (d.minutes_heavy || 0) > 0) return true;
      if ((d.patched_pct || 0) > 0) return true;
    }
    if (p) {
      if ((p.tei || 0) > 0 || (p.cc_errors || 0) > 0 || (p.dropout_s || 0) > 0 || (p.resyncs || 0) > 0) return true;
    }
    return false;
  }

  function isPartial(d) {
    return gradeRecord(d) === 'Unknown' || !d.audio_checked;
  }

  // Start playback at a recording second via Jellyfin's session remote-control API.
  // A null target means this browser's own session.
  function thisBrowser(session) {
    // 12.4's createApiClient encodes the header parameters; Sessions can return
    // the decoded device ID (notably for IDs containing base64 padding).
    const id = api.deviceId();
    if (session.DeviceId === id) return true;
    try { return session.DeviceId === decodeURIComponent(id); }
    catch { return false; }
  }
  function controllableSessions() {
    return api.getJSON(api.getUrl('Sessions', {controllableByUserId: api.getCurrentUserId(), activeWithinSeconds: 960}))
      .then(list => (Array.isArray(list) ? list : []).filter(s => s.SupportsRemoteControl !== false));
  }
  function mediaPlayer(itemId) {
    return {
      targets: () => controllableSessions().then(list => list
        .filter(s => !thisBrowser(s))
        .map(s => ({id: s.Id, name: (s.DeviceName || s.Client || 'Device') + (s.Client ? ' · ' + s.Client : '')}))),
      play: (target, seconds) => (target ? Promise.resolve(target) : controllableSessions().then(list => {
        const own = list.find(thisBrowser);
        if (!own) throw new Error('This browser has no controllable session');
        return own.Id;
      })).then(id => api.ajax({type: 'POST', url: api.getUrl('Sessions/' + id + '/Playing', {
        playCommand: 'PlayNow', itemIds: itemId, startPositionTicks: Math.max(0, Math.round(seconds)) * 10000000
      })}))
    };
  }

  const dateFormat = new Intl.DateTimeFormat(undefined, {dateStyle:'medium', timeStyle:'short'});
  function mergeRecords(decodeRows, transportRows, captures) {
    var map = {};
    var i, r, key;
    for (i = 0; i < decodeRows.length; i++) {
      r = decodeRows[i];
      key = r.path + '|' + (r.size || 0);
      if (!map[key]) map[key] = { title: basename(r.path), path: r.path, d: null, p: null, grade: '', issues: false, partial: false };
      map[key].d = r;
    }
    for (i = 0; i < transportRows.length; i++) {
      r = transportRows[i];
      key = r.path + '|' + (r.bytes || 0);
      if (!map[key]) map[key] = { title: basename(r.path), path: r.path, d: null, p: null, grade: '', issues: false, partial: false };
      map[key].p = r;
    }
    // DVR captures are unique per path; attach them to the matching scan record.
    (captures || []).forEach(function(c) {
      if (!c || typeof c.path !== 'string') return;
      var existing = Object.keys(map).find(function(k) { return map[k].path === c.path; });
      var target = existing ? map[existing] : (map[c.path + '|capture'] =
        { title: c.title || basename(c.path), path: c.path, d: null, p: null, grade: '', issues: false, partial: false });
      target.c = c;
      // Live packet scans stand in for an imported packet scan.
      var t = c.transport;
      if (t && !target.p && (t.state === 'complete' || t.state === 'scanning')) {
        target.p = { path: c.path, tei: t.tei, cc_errors: t.continuity, resyncs: t.sync_losses,
          dropout_s: Math.round(t.gap_seconds * 10) / 10, duration_s: t.position, live: true };
      }
    });
    var records = [];
    var keys = Object.keys(map);
    for (i = 0; i < keys.length; i++) {
      const rec = map[keys[i]]; // const: per-iteration binding for the callbacks below
      rec.grade = !rec.d && rec.c ? 'Not analyzed' : gradeRecord(rec.d);
      rec.issues = hasIssues(rec.d, rec.p) || !!(rec.c && (rec.c.symbol_dips > 0 ||
        (rec.c.min_symbol != null && rec.c.min_symbol < 100)));
      rec.partial = isPartial(rec.d);
      const info = rec.d || rec.p || {};
      // A DVR capture's start time is exact; prefer it over imported dates.
      const date = Date.parse(rec.c ? rec.c.started_at : info.recorded_at);
      if (Number.isFinite(date)) {
        rec.recorded = new Date(date);
        rec.dateLabel = 'Recorded · ' + dateFormat.format(rec.recorded);
      }
      const itemId = info.item_id || (rec.c && rec.c.item_id);
      if (/^[a-f0-9]{32}$/i.test(itemId) && api?.serverId && api.getImageUrl) {
        rec.mediaUrl = '#/details?id=' + itemId + '&serverId=' + encodeURIComponent(api.serverId());
        rec.imageUrl = api.getImageUrl(itemId, {type:'Primary', maxWidth:480, quality:85});
        rec.player = mediaPlayer(itemId);
        // Jellyfin deletes the file; the plugin's removal handler cancels analysis and drops the report.
        rec.remove = () => api.ajax({type: 'DELETE', url: api.getUrl('Items/' + itemId)});
        rec.onDeleted = () => {
          allRecords = allRecords.filter(r => r !== rec);
          setText('status', 'Deleted ' + rec.title + '.');
          history.back();
        };
        const bytes = rec.c && rec.c.size || (rec.d && rec.d.size) || (rec.p && rec.p.bytes);
        if (bytes) rec.sizeLabel = (bytes / 1073741824).toFixed(2) + ' GB';
      }
      records.push(rec);
    }
    records.sort((a,b) => (b.recorded?.getTime() ?? -Infinity) - (a.recorded?.getTime() ?? -Infinity));
    return records;
  }

  function parseJsonLines(text) {
    var decodeRows = [], transportRows = [], malformed = 0;
    if (!text) return { decodeRows: decodeRows, transportRows: transportRows, malformed: malformed };
    var lines = text.split('\n');
    for (var i = 0; i < lines.length; i++) {
      var line = lines[i].trim();
      if (!line) continue;
      try {
        var obj = JSON.parse(line);
        if (typeof obj.path !== 'string' || !obj.path || !Number.isFinite(obj.duration_s) || obj.duration_s < 0) { malformed++; continue; }
        if (Number.isSafeInteger(obj.bytes) && Number.isSafeInteger(obj.packets)) {
          transportRows.push(obj);
        } else if (Number.isSafeInteger(obj.size) && Number.isFinite(obj.video_damaged_seconds)
          && (!obj.damage_map || (Array.isArray(obj.damage_map) && obj.damage_map.every(row =>
            Array.isArray(row) && row.length >= 4 && row.every(Number.isFinite))))) {
          decodeRows.push(obj);
        } else {
          malformed++;
        }
      } catch (e) { malformed++; }
    }
    return { decodeRows: decodeRows, transportRows: transportRows, malformed: malformed };
  }

  function renderSummary() {
    var el = $('summary');
    if (!el) return;
    while (el.firstChild) el.removeChild(el.firstChild);
    var total = allRecords.length;
    var issues = 0, partial = 0, gaps = 0;
    for (var i = 0; i < allRecords.length; i++) {
      if (allRecords[i].issues) issues++;
      if (allRecords[i].partial) partial++;
      if (allRecords[i].p && (allRecords[i].p.dropout_s || 0) > 0) gaps++;
    }
    var stats = [
      { n: total, l: 'Total' },
      { n: issues, l: 'With issues' },
      { n: partial, l: 'Partial' },
      { n: gaps, l: 'Suspected gaps' }
    ];
    for (var j = 0; j < stats.length; j++) {
      var art = document.createElement('article');
      art.className = 'paperList';
      var b = document.createElement('b');
      b.textContent = String(stats[j].n);
      var sm = document.createElement('small');
      sm.className = 'secondaryText';
      sm.textContent = stats[j].l;
      art.appendChild(b);
      art.appendChild(sm);
      el.appendChild(art);
    }
  }

  function listBody(row, title) {
    const body = document.createElement('div');
    body.className = 'listItemBody two-line';
    const heading = document.createElement('div');
    heading.className = 'listItemBodyText';
    heading.textContent = title;
    body.appendChild(heading);
    row.appendChild(body);
    return body;
  }

  function renderList() {
    var el = $('list');
    if (!el) return;
    while (el.firstChild) el.removeChild(el.firstChild);
    if (!filtered.length) el.textContent = $('filter').value === 'issues' && allRecords.length
      ? 'No matching issues. Choose All recordings to see the full list.' : 'No matching reports.';
    var start = page * perPage;
    var end = Math.min(start + perPage, filtered.length);
    for (var i = start; i < end; i++) {
      var rec = filtered[i];
      var btn = healthButton('listItem listItem-button listItem-border');
      btn.setAttribute('data-idx', String(i));
      const body = listBody(btn, rec.title);
      const meta = document.createElement('div');
      meta.className = 'listItemBodyText secondary';
      const time = document.createElement('time');
      if (rec.recorded) time.dateTime = rec.recorded.toISOString();
      time.textContent = rec.dateLabel || 'Date unknown';
      meta.appendChild(time);
      const badges = [];
      if (rec.d?.audio_damaged_seconds > 0) badges.push('Audio');
      if (rec.c?.status === 'recording') badges.push('Recording');
      else if (rec.c?.symbol_dips > 0) badges.push('Signal');
      if (hasIssues(null, rec.p)) badges.push(rec.p.dropout_s ? 'Gap' : 'Transport');
      if (badges.length) {
        const flags = document.createElement('span');
        flags.textContent = ' · ' + badges.join(' · ');
        meta.appendChild(flags);
      }
      body.appendChild(meta);
      var bg = document.createElement('b');
      if (rec.grade === 'No picture errors' && !rec.issues && !rec.partial) {
        bg.textContent = '✓';
        bg.className = 'healthy';
        bg.title = 'No errors detected in completed checks';
        bg.setAttribute('role', 'img');
        bg.setAttribute('aria-label', bg.title);
        healthIcon(bg, 'check_circle');
      } else {
        bg.textContent = rec.grade === 'No picture errors' ? (rec.partial ? 'Partial' : '') : rec.grade;
      }
      if (bg.textContent || bg.firstElementChild) btn.appendChild(bg);
      btn.addEventListener('click', onRowClick);
      el.appendChild(btn);
    }
    updatePagination();
  }

  // Jellyfin owns the URL and router state. Keep plugin navigation in one
  // namespaced field and never copy the report payload into history.
  function saveView(push = false) {
    if (!route || location.href !== route) return;
    const recordingHealth = {
      search: $('search').value, filter: $('filter').value,
      page, selected, graph
    };
    const state = { ...history.state, recordingHealth };
    if (push) history.pushState(state, '');
    else history.replaceState(state, '');
  }

  function showReport(rec, savedGraph) {
    const index = filtered.indexOf(rec);
    $('listView').hidden = true;
    $('reportView').hidden = false;
    $('previousReport').disabled = index <= 0;
    $('nextReport').disabled = index >= filtered.length - 1;
    setText('position', (index + 1) + ' of ' + filtered.length);
    const detail = $('detail');
    const generation = ++reportGen;
    const draw = () => {
      if (generation !== reportGen) return;
      drawReport(detail, rec, savedGraph, view => {
        graph = view;
        saveView();
      });
      detail.focus({preventScroll:true});
    };
    $('reportView').scrollIntoView({block:'start'});
    // Signal samples are loaded per report; refetch while the recording is still running.
    if (rec.c && api && (!rec.samples || rec.c.status === 'recording')) {
      detail.textContent = 'Loading signal readings…';
      const base = 'RecordingHealth/Captures/' + rec.c.capture_id;
      Promise.all([
        api.getJSON(api.getUrl(base + '/Samples'))
          .then(rows => { rec.samples = Array.isArray(rows) ? rows : []; }, () => { rec.samples = []; }),
        rec.c.transport ? api.getJSON(api.getUrl(base + '/Transport'))
          .then(data => { rec.transport = data && Array.isArray(data.seconds) ? data : null; }, () => { rec.transport = null; })
          : Promise.resolve()
      ]).then(draw);
    } else draw();
  }

  function sizeOf(r) {
    return r.d?.size ?? r.p?.bytes ?? null;
  }

  function onRowClick(e) {
    openReport(Number(e.currentTarget.dataset.idx), true);
  }

  function indexOfReport(target) {
    return target ? filtered.findIndex(r => r.path === target.path && sizeOf(r) === target.size) : -1;
  }

  function openReport(index, push) {
    const rec = filtered[index];
    if (!rec) return;
    selected = {path:rec.path, size:sizeOf(rec)};
    page = Math.floor(index / perPage);
    graph = null;
    // Adjacent reports share one history entry so Back always returns to the list.
    saveView(push);
    showReport(rec, null);
  }

  $('previousReport').onclick = () => openReport(indexOfReport(selected) - 1, false);
  $('nextReport').onclick = () => openReport(indexOfReport(selected) + 1, false);
  $('returnList').onclick = () => history.back();

  function restoreView(state, navigating = false) {
    const previous = selected;
    const view = state ?? null;
    $('search').value = view?.search ?? '';
    $('filter').value = view?.filter ?? 'issues';
    applyFilter(view?.page ?? 0);
    const target = view?.selected;
    const rec = filtered[indexOfReport(target)];
    if (rec) {
      selected = target;
      graph = view.graph;
      showReport(rec, graph);
    } else if (navigating) {
      const idx = indexOfReport(previous);
      if (idx >= 0 && Math.floor(idx / perPage) !== page) {
        page = Math.floor(idx / perPage);
        renderList();
        saveView();
      }
      const row = $('list').querySelector('[data-idx="' + idx + '"]') || $('list').firstElementChild;
      row?.focus({preventScroll:true});
      row?.scrollIntoView({block:'nearest'});
    }
  }

  function onPopState(event) {
    if (root.isConnected && location.href === route && event.state?.recordingHealth) {
      restoreView(event.state.recordingHealth, true);
    }
  }

  function changePage(next) {
    applyFilter(next);
    saveView(true);
    $('list').scrollIntoView({block:'start'});
  }

  function changeFilter() {
    applyFilter();
    saveView();
  }

  function updatePagination() {
    var totalPages = Math.max(1, Math.ceil(filtered.length / perPage));
    var pageLabel = $('page');
    if (pageLabel) pageLabel.textContent = (page + 1) + ' / ' + totalPages;
    var back = $('back');
    if (back) back.disabled = page <= 0;
    var more = $('more');
    if (more) more.disabled = page >= totalPages - 1;
  }

  function applyFilter(requestedPage = 0) {
    var searchEl = $('search');
    var filterEl = $('filter');
    var q = searchEl ? searchEl.value.toLowerCase() : '';
    var mode = filterEl ? filterEl.value : 'issues';
    filtered = allRecords.filter(function(r) {
      if (q && r.path.toLowerCase().indexOf(q) === -1) return false;
      // Recordings not yet analyzed aren't known to be healthy, so keep them visible.
      if (mode === 'issues' && !r.issues && !(r.c && !r.d)) return false;
      if (mode === 'partial' && !r.partial) return false;
      return true;
    });
    page = Math.max(0, Math.min(requestedPage, Math.ceil(filtered.length / perPage) - 1));
    selected = graph = null;
    renderSummary();
    renderList();
    $('reportView').hidden = true;
    $('listView').hidden = false;
    $('detail').replaceChildren();
  }

  function loadArchive() {
    const generation = ++archiveGen;
    if (!api) {
      setText('status', 'Live data unavailable.');
      return;
    }
    setText('status', 'Loading reports…');
    var p1 = api.ajax({ type: 'GET', url: api.getUrl('RecordingHealth/Reports', { packets: false }), dataType: 'text' });
    var p2 = api.ajax({ type: 'GET', url: api.getUrl('RecordingHealth/Reports', { packets: true }), dataType: 'text' });
    // Older servers lack the capture endpoint; treat that as no captures.
    var p3 = api.getJSON(api.getUrl('RecordingHealth/Captures')).catch(function() { return []; });
    Promise.all([p1, p2, p3]).then(function(results) {
      if (generation !== archiveGen) return;
      var captures = Array.isArray(results[2]) ? results[2] : [];
      var d1 = parseJsonLines(results[0]);
      var d2 = parseJsonLines(results[1]);
      var allDecode = d1.decodeRows.concat(d2.decodeRows);
      var allTransport = d1.transportRows.concat(d2.transportRows);
      var totalMalformed = d1.malformed + d2.malformed;
      if (!allDecode.length && !allTransport.length && !captures.length) {
        setText('status', 'No reports yet. Signal readings are saved automatically during DVR recordings.');
        allRecords = [];
        restoreView(history.state?.recordingHealth);
        return;
      }
      allRecords = mergeRecords(allDecode, allTransport, captures);
      var statusParts = ['Reports loaded'];
      if (totalMalformed > 0) statusParts.push(totalMalformed + ' malformed entries skipped');
      setText('status', statusParts.join(', ') + '.');
      restoreView(history.state?.recordingHealth);
    }).catch(function(err) {
      console.error('Recording Health: report refresh failed', err);
      if (generation === archiveGen) setText('status', 'Could not refresh reports. Check administrator access and the plugin database.');
    });
  }

  function refreshLive() {
    if (!api) {
      var activeEl = $('active');
      if (activeEl) activeEl.textContent = 'Live data unavailable in standalone preview.';
      var tunersEl = $('tuners');
      if (tunersEl) tunersEl.textContent = 'Live data unavailable in standalone preview.';
      return;
    }
    var gen = ++liveGen;
    var p1 = api.getJSON(api.getUrl('LiveTv/Timers'));
    var p2 = api.getJSON(api.getUrl('RecordingHealth/Tuners'));
    Promise.all([p1, p2]).then(function(results) {
      if (gen !== liveGen) return;
      var timers = results[0];
      var activeEl = $('active');
      if (activeEl) {
        while (activeEl.firstChild) activeEl.removeChild(activeEl.firstChild);
        var items = timers && timers.Items ? timers.Items : [];
        var inProgress = items.filter(function(t) { return t.Status === 'InProgress'; });
        if (!inProgress.length) {
          var em = document.createElement('em');
          em.textContent = 'No active recordings.';
          activeEl.appendChild(em);
        } else {
          for (var i = 0; i < inProgress.length; i++) {
            var li = document.createElement('li');
            li.textContent = inProgress[i].Name || 'Unknown';
            activeEl.appendChild(li);
          }
        }
      }
      var tuners = results[1];
      var tunersEl = $('tuners');
      if (tunersEl) {
        while (tunersEl.firstChild) tunersEl.removeChild(tunersEl.firstChild);
        if (!tuners || !tuners.length) {
          var em2 = document.createElement('em');
          em2.textContent = 'No tuner data available.';
          tunersEl.appendChild(em2);
          return;
        }
        for (var j = 0; j < tuners.length; j++) {
          var dev = tuners[j];
          var tunersArr = dev.tuners || [];
          for (const t of dev.offline || !tunersArr.length ? [null] : tunersArr) {
            const row = document.createElement('div');
            row.className = 'listItem listItem-border';
            const body = listBody(row, 'HDHomeRun ' + dev.device + (t ? ' · ' + t.resource : ''));
            const line = document.createElement('div');
            line.className = 'listItemBodyText secondary';
            body.appendChild(line);
            tunersEl.appendChild(row);
            if (!t) {
              line.textContent = dev.offline ? 'Offline' : 'No tuners';
              continue;
            }
            var parts = [];
            if (t.name) parts.push(t.name);
            parts.push(t.channel != null ? 'Ch ' + t.channel : 'No channel reported');
            parts.push(t.strength != null ? 'Strength: ' + t.strength + '%' : 'Strength: n/a');
            parts.push(t.quality != null ? 'Quality: ' + t.quality + '%' : 'Quality: n/a');
            parts.push(t.symbol != null ? 'Symbols: ' + t.symbol + '%' : 'Symbols: n/a');
            if (t.rate != null) parts.push('Rate: ' + (t.rate / 1e6).toFixed(1) + ' Mbps');
            line.textContent = parts.join(' · ');
          }
        }
      }
    }).catch(function(err) {
      if (gen !== liveGen) return;
      setText('active', 'Live data error: ' + (err && err.message ? err.message : String(err)));
      setText('tuners', 'Live data error.');
    }).finally(function() {
      if (gen === liveGen && root.isConnected) liveTimer = setTimeout(refreshLive, 5000);
    });
  }

  function startPolling() {
    stopPolling();
    refreshLive();
  }

  function stopPolling() {
    if (liveTimer !== null) {
      clearTimeout(liveTimer);
      liveTimer = null;
    }
    liveGen++;
  }

  function onPageshow(e) {
    route = location.href;
    window.addEventListener('popstate', onPopState);
    if (!history.state?.recordingHealth) saveView();
    startPolling();
    loadArchive();
  }

  function onPagehide() {
    window.removeEventListener('popstate', onPopState);
    route = null;
    stopPolling();
    archiveGen++;
    reportGen++;
  }

  root.addEventListener('viewshow', onPageshow);
  root.addEventListener('viewhide', onPagehide);

  var refreshBtn = $('refresh');
  if (refreshBtn) {
    refreshBtn.addEventListener('click', function() {
      startPolling();
      loadArchive();
    });
  }

  var searchInput = $('search');
  if (searchInput) {
    searchInput.addEventListener('input', changeFilter);
  }

  var filterSelect = $('filter');
  if (filterSelect) {
    filterSelect.addEventListener('change', changeFilter);
  }

  var backBtn = $('back');
  if (backBtn) {
    backBtn.addEventListener('click', function() {
      if (page > 0) changePage(page - 1);
    });
  }

  var moreBtn = $('more');
  if (moreBtn) {
    moreBtn.addEventListener('click', function() {
      var totalPages = Math.max(1, Math.ceil(filtered.length / perPage));
      if (page < totalPages - 1) changePage(page + 1);
    });
  }

  if (!api) onPageshow();
}
