function initHealth(root, api) {
  var liveTimer = null, liveGen = 0, allRecords = [], filtered = [], page = 0, perPage = 8;
  var $ = function(sel) { return root.querySelector('[data-rh="' + sel + '"]'); };
  let archiveGen = 0, reportGen = 0;
  let source = 'server', route, selected = null, graph = null;
  var setText = function(sel, txt) { var el = $(sel); if (el) el.textContent = txt; };
  var basename = function(p) { return p ? p.replace(/\\/g, '/').replace(/\/+$/, '').split('/').pop() || p : ''; };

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
    });
    var records = [];
    var keys = Object.keys(map);
    for (i = 0; i < keys.length; i++) {
      var rec = map[keys[i]];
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
      if (source === 'server' && /^[a-f0-9]{32}$/i.test(itemId) && api?.serverId && api.getImageUrl) {
        rec.mediaUrl = '#/details?id=' + itemId + '&serverId=' + encodeURIComponent(api.serverId());
        rec.imageUrl = api.getImageUrl(itemId, {type:'Primary', maxWidth:480, quality:85});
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
      var b = document.createElement('b');
      b.textContent = String(stats[j].n);
      var sm = document.createElement('small');
      sm.textContent = stats[j].l;
      art.appendChild(b);
      art.appendChild(sm);
      el.appendChild(art);
    }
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
      var btn = document.createElement('button');
      btn.setAttribute('data-idx', String(i));
      var sp = document.createElement('span');
      sp.textContent = rec.title;
      btn.appendChild(sp);
      const time = document.createElement('time');
      if (rec.recorded) time.dateTime = rec.recorded.toISOString();
      time.textContent = rec.dateLabel || 'Date unknown';
      btn.appendChild(time);
      var bg = document.createElement('b');
      if (rec.grade === 'No picture errors' && !rec.issues && !rec.partial) {
        bg.textContent = '✓';
        bg.className = 'healthy';
        bg.title = 'No errors detected in completed checks';
        bg.setAttribute('aria-label', bg.title);
      } else {
        bg.textContent = rec.grade === 'No picture errors' ? (rec.partial ? 'Partial' : '') : rec.grade;
      }
      btn.appendChild(bg);
      if (rec.d && (rec.d.audio_damaged_seconds || 0) > 0) {
        var si = document.createElement('small');
        si.textContent = 'Audio';
        btn.appendChild(si);
      }
      if (rec.c && rec.c.status === 'recording') {
        var live = document.createElement('small');
        live.textContent = 'Recording';
        btn.appendChild(live);
      } else if (rec.c && rec.c.symbol_dips > 0) {
        var sig = document.createElement('small');
        sig.textContent = 'Signal';
        btn.appendChild(sig);
      }
      if (hasIssues(null, rec.p)) {
        var ti = document.createElement('small');
        ti.textContent = rec.p.dropout_s ? 'Gap' : 'Transport';
        btn.appendChild(ti);
      }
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
      source, search: $('search').value, filter: $('filter').value,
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
      api.getJSON(api.getUrl('RecordingHealth/Captures/' + rec.c.capture_id + '/Samples'))
        .then(rows => { rec.samples = Array.isArray(rows) ? rows : []; }, () => { rec.samples = []; })
        .then(draw);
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
    const view = state?.source === source ? state : null;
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
      setText('status', 'Local-only preview \u2013 live data unavailable.');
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
      if (source !== 'server') {
        source = 'server';
        changeFilter();
      }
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
      if (generation === archiveGen) setText('status', 'Could not refresh reports. Check administrator access and the plugin database.');
    });
  }

  function loadFiles(files) {
    if (!files || !files.length) return;
    const generation = ++archiveGen;
    var maxSize = 32 * 1024 * 1024;
    var promises = [];
    var names = [];
    for (var i = 0; i < files.length; i++) {
      if (files[i].size > maxSize) {
        names.push(files[i].name + ' (exceeds 32 MiB, skipped)');
        continue;
      }
      names.push(files[i].name);
      promises.push(files[i].text());
    }
    Promise.all(promises).then(function(texts) {
      if (generation !== archiveGen) return;
      source = 'local-' + Date.now();
      var allDecode = [], allTransport = [], totalMalformed = 0;
      for (var j = 0; j < texts.length; j++) {
        var parsed = parseJsonLines(texts[j]);
        allDecode = allDecode.concat(parsed.decodeRows);
        allTransport = allTransport.concat(parsed.transportRows);
        totalMalformed += parsed.malformed;
      }
      if (!allDecode.length && !allTransport.length) {
        setText('status', 'No valid JSON Lines data in selected files.');
        allRecords = [];
        changeFilter();
        return;
      }
      allRecords = mergeRecords(allDecode, allTransport);
      var statusParts = ['Loaded from: ' + names.join(', ')];
      if (totalMalformed > 0) statusParts.push(totalMalformed + ' malformed entries skipped');
      setText('status', statusParts.join(', ') + '.');
      changeFilter();
    }).catch(function(err) {
      if (generation === archiveGen) setText('status', 'Could not open selected scan files.');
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
          var card = document.createElement('article');
          var b = document.createElement('b');
          b.textContent = 'HDHomeRun ' + dev.device;
          card.appendChild(b);
          if (dev.offline) {
            var off = document.createElement('small');
            off.textContent = 'Offline';
            card.appendChild(off);
            tunersEl.appendChild(card);
            continue;
          }
          var tunersArr = dev.tuners || [];
          if (!tunersArr.length) {
            var noT = document.createElement('small');
            noT.textContent = 'No tuners';
            card.appendChild(noT);
            tunersEl.appendChild(card);
            continue;
          }
          for (var k = 0; k < tunersArr.length; k++) {
            var t = tunersArr[k];
            var line = document.createElement('small');
            var parts = [];
            parts.push(t.resource);
            if (t.name) parts.push(t.name);
            parts.push(t.channel != null ? 'Ch ' + t.channel : 'No channel reported');
            parts.push(t.strength != null ? 'Strength: ' + t.strength + '%' : 'Strength: n/a');
            parts.push(t.quality != null ? 'Quality: ' + t.quality + '%' : 'Quality: n/a');
            parts.push(t.symbol != null ? 'Symbols: ' + t.symbol + '%' : 'Symbols: n/a');
            if (t.rate != null) parts.push('Rate: ' + (t.rate / 1e6).toFixed(1) + ' Mbps');
            line.textContent = parts.join(' | ');
            card.appendChild(line);
          }
          tunersEl.appendChild(card);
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
  }

  root.addEventListener('pageshow', onPageshow);
  root.addEventListener('pagehide', onPagehide);

  var refreshBtn = $('refresh');
  if (refreshBtn) {
    refreshBtn.addEventListener('click', function() {
      startPolling();
      loadArchive();
    });
  }

  var filesInput = $('files');
  if (filesInput) {
    filesInput.addEventListener('change', function() {
      loadFiles(filesInput.files);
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
