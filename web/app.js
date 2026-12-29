(function () {
  "use strict";

  var GENRES = [
    "Action", "Adventure", "Comedy", "Drama", "Ecchi", "Fantasy",
    "Horror", "Mahou Shoujo", "Mecha", "Music", "Mystery", "Psychological",
    "Romance", "Sci-Fi", "Slice of Life", "Sports", "Supernatural", "Thriller"
  ];

  var state = {
    mode: "discover",
    format: "TV+OVA",
    view: "grid",
    titleLang: "english",
    tagline: "Love thy Latina",
    genreStates: {}, // name -> "include" | "exclude"
    settings: {
      excludeCurrent: true,
      excludeRepeating: true,
      excludePaused: false,
      excludeDropped: false,
      excludePlanning: false,
      hideDismissed: true,
      includeAdult: false
    },
    presets: [],
    hidden: [], // [{ id, title }]
    results: [],
    filtered: [],
    lastUserStats: [],
    searching: false
  };

  var $ = function (id) { return document.getElementById(id); };
  var toastTimer = null;
  var backendMode = "detecting"; // "server" | "browser"

  var backendReady = (function () {
    if (location.protocol !== "http:" && location.protocol !== "https:") {
      backendMode = "browser";
      return Promise.resolve("browser");
    }
    if (location.hostname !== "127.0.0.1" && location.hostname !== "localhost") {
      backendMode = "browser";
      return Promise.resolve("browser");
    }
    return fetch("/api/health", { method: "GET" })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (d) {
        backendMode = (d && d.ok) ? "server" : "browser";
        return backendMode;
      })
      .catch(function () {
        backendMode = "browser";
        return "browser";
      });
  })();

  function api(method, path, body) {
    return backendReady.then(function (mode) {
      if (mode === "browser" && window.AniGapEngine) {
        return window.AniGapEngine.request(method, path, body);
      }
      var opts = { method: method, headers: { "Content-Type": "application/json" } };
      if (body !== undefined) opts.body = JSON.stringify(body);
      return fetch(path, opts).then(function (r) {
        return r.json().catch(function () { return {}; }).then(function (data) {
          if (!r.ok) throw new Error(data.error || ("Request failed (" + r.status + ")"));
          return data;
        });
      });
    });
  }

  function showToast(msg) {
    var el = $("toast");
    el.textContent = msg;
    el.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { el.classList.add("hidden"); }, 2400);
  }

  function esc(str) {
    return String(str == null ? "" : str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  function displayTitle(item) {
    if (state.titleLang === "romaji") {
      return item.titleRomaji || item.titleEnglish || "Untitled";
    }
    return item.titleEnglish || item.titleRomaji || "Untitled";
  }

  function scoreClass(score) {
    if (!score) return "score-none";
    if (score >= 75) return "score-high";
    if (score >= 60) return "score-mid";
    return "score-low";
  }

  function buildGenreChips() {
    var wrap = $("genreChips");
    wrap.innerHTML = "";
    GENRES.forEach(function (g) {
      var btn = document.createElement("button");
      btn.type = "button";
      btn.className = "genre-chip" + (state.genreStates[g] ? " " + state.genreStates[g] : "");
      btn.textContent = g;
      btn.addEventListener("click", function () {
        var cur = state.genreStates[g];
        if (!cur) state.genreStates[g] = "include";
        else if (cur === "include") state.genreStates[g] = "exclude";
        else delete state.genreStates[g];
        buildGenreChips();
        updateGenreSummary();
      });
      wrap.appendChild(btn);
    });
    updateGenreSummary();
  }

  function updateGenreSummary() {
    var inc = 0, exc = 0;
    Object.keys(state.genreStates).forEach(function (k) {
      if (state.genreStates[k] === "include") inc++;
      else if (state.genreStates[k] === "exclude") exc++;
    });
    var text = "(Any)";
    if (inc || exc) {
      var parts = [];
      if (inc) parts.push("+" + inc);
      if (exc) parts.push("-" + exc);
      text = "(" + parts.join(", ") + ")";
    }
    $("genreSummary").textContent = text;
  }

  function getUsernames() {
    var out = [];
    for (var i = 0; i < 4; i++) {
      var v = $("user-" + i).value.trim();
      if (v) out.push(v);
    }
    return out;
  }

  function setUsernames(list) {
    for (var i = 0; i < 4; i++) {
      $("user-" + i).value = (list && list[i]) ? list[i] : "";
    }
  }

  function setMode(mode) {
    state.mode = mode;
    document.querySelectorAll("#modeControl .seg-btn").forEach(function (b) {
      b.classList.toggle("active", b.dataset.mode === mode);
    });
    var seqRow = $("includeSequelsRow");
    seqRow.classList.toggle("disabled", mode !== "discover");
  }

  function setFormat(fmt) {
    state.format = fmt;
    document.querySelectorAll("#formatControl .pill-btn").forEach(function (b) {
      b.classList.toggle("active", b.dataset.fmt === fmt);
    });
  }

  function setView(v) {
    state.view = v;
    $("btnViewGrid").classList.toggle("active", v === "grid");
    $("btnViewList").classList.toggle("active", v === "list");
    renderResults();
  }

  function updateHiddenBadge() {
    var count = state.hidden.length;
    $("hiddenCountBadge").textContent = count > 0 ? ("Hidden (" + count + ")") : "Hidden";
  }

  function applyClientFilterAndSort() {
    var q = $("inpQuickFilter").value.trim().toLowerCase();
    var sort = $("selClientSort").value;
    var items = state.results.slice();

    if (q) {
      items = items.filter(function (a) {
        var hay = [
          a.titleEnglish || "",
          a.titleRomaji || "",
          (a.genres || []).join(" "),
          a.studio || "",
          a.year || "",
          a.prequelTitle || ""
        ].join(" ").toLowerCase();
        return hay.indexOf(q) !== -1;
      });
    }

    if (sort === "score_desc") items.sort(function (a, b) { return (b.score || 0) - (a.score || 0); });
    else if (sort === "year_desc") items.sort(function (a, b) { return (b.year || 0) - (a.year || 0); });
    else if (sort === "year_asc") items.sort(function (a, b) { return (a.year || 9999) - (b.year || 9999); });
    else if (sort === "eps_asc") items.sort(function (a, b) { return (a.episodes || 9999) - (b.episodes || 9999); });
    else if (sort === "pop_desc") items.sort(function (a, b) { return (b.popularity || 0) - (a.popularity || 0); });
    else if (sort === "title_asc") items.sort(function (a, b) { return displayTitle(a).localeCompare(displayTitle(b)); });

    state.filtered = items;
  }

  function renderResults() {
    applyClientFilterAndSort();
    var wrap = $("resultsContainer");
    var items = state.filtered;

    $("resultsCount").textContent = items.length + (items.length !== state.results.length ? (" / " + state.results.length) : "");
    $("resultsCount").classList.toggle("hidden", state.results.length === 0);
    $("btnSpin").disabled = items.length === 0;
    $("btnExport").disabled = items.length === 0;

    if (items.length === 0) {
      if (state.results.length > 0) {
        wrap.innerHTML = '<div class="empty-state"><h3>No matches for that filter</h3><p>Try clearing the quick search box.</p></div>';
      } else {
        wrap.innerHTML = '<div class="empty-state"><div class="empty-orb"></div><h3>No titles matched your criteria</h3><p>Try widening the year range, raising max episodes, lowering min score, or switching modes.</p></div>';
      }
      return;
    }

    if (state.view === "list") {
      var list = document.createElement("div");
      list.className = "results-list";
      items.forEach(function (a) { list.appendChild(createRowCard(a)); });
      wrap.innerHTML = "";
      wrap.appendChild(list);
    } else {
      var grid = document.createElement("div");
      grid.className = "results-grid";
      items.forEach(function (a) { grid.appendChild(createPosterCard(a)); });
      wrap.innerHTML = "";
      wrap.appendChild(grid);
    }
  }

  function createPosterCard(a) {
    var el = document.createElement("article");
    el.className = "card" + (a.isSequel ? " is-sequel" : "");
    var title = displayTitle(a);
    var scoreTxt = a.score ? (a.score + "%") : "N/A";
    var epsTxt = a.episodes ? (a.episodes + (a.episodes === 1 ? " ep" : " eps")) : "? eps";
    var yearTxt = a.year || "????";
    var metaParts = [yearTxt, a.format || "", epsTxt];
    if (a.studio) metaParts.push(a.studio);

    var badgesHtml = "";
    if (a.isSequel) {
      var seqLabel = a.prequelTitle ? ("NEXT AFTER: " + a.prequelTitle) : "NEXT SEASON";
      badgesHtml += '<span class="badge badge-sequel" title="' + esc(seqLabel) + '">' + esc(seqLabel) + '</span>';
    }
    if (a.planningBy && a.planningBy.length > 0) {
      badgesHtml += '<span class="badge badge-ptw" title="Planned by ' + esc(a.planningBy.join(", ")) + '">PTW: ' + esc(a.planningBy.join(", ")) + '</span>';
    }
    if (a.pausedBy && a.pausedBy.length > 0) {
      badgesHtml += '<span class="badge badge-warn">Paused: ' + esc(a.pausedBy.join(", ")) + '</span>';
    }
    if (a.droppedBy && a.droppedBy.length > 0) {
      badgesHtml += '<span class="badge badge-warn">Dropped: ' + esc(a.droppedBy.join(", ")) + '</span>';
    }

    var genresHtml = (a.genres || []).slice(0, 3).map(function (g) {
      return '<span class="card-genre">' + esc(g) + '</span>';
    }).join("");

    el.innerHTML =
      '<div class="card-poster" data-detail="' + a.id + '">' +
        (a.coverImage ? '<img src="' + esc(a.coverImage) + '" alt="" loading="lazy" />' : '') +
        '<span class="score-badge ' + scoreClass(a.score) + '">' + esc(scoreTxt) + '</span>' +
      '</div>' +
      '<div class="card-body">' +
        '<a class="card-title" href="' + esc(a.siteUrl) + '" target="_blank" rel="noopener" title="' + esc(title) + '">' + esc(title) + '</a>' +
        '<div class="card-meta">' + esc(metaParts.filter(Boolean).join(" • ")) + '</div>' +
        (badgesHtml ? '<div class="card-badges">' + badgesHtml + '</div>' : '') +
        (genresHtml ? '<div class="card-genres">' + genresHtml + '</div>' : '') +
        '<div class="card-actions">' +
          '<button class="card-action-btn" data-detail="' + a.id + '">Details</button>' +
          '<button class="card-action-btn" data-copy="' + esc(a.siteUrl) + '">Link</button>' +
          '<button class="card-action-btn hide" data-hide="' + a.id + '" title="Hide from future searches">Hide</button>' +
        '</div>' +
      '</div>';

    bindCardActions(el, a);
    return el;
  }

  function createRowCard(a) {
    var el = document.createElement("div");
    el.className = "row-card";
    var title = displayTitle(a);
    var scoreTxt = a.score ? (a.score + "%") : "N/A";
    var epsTxt = a.episodes ? (a.episodes + " eps") : "? eps";
    var extra = "";
    if (a.isSequel) extra += " • Next Season";
    if (a.planningBy && a.planningBy.length) extra += " • PTW: " + a.planningBy.join(", ");

    el.innerHTML =
      '<div class="row-score ' + scoreClass(a.score) + '">' + esc(scoreTxt) + '</div>' +
      (a.coverImage ? '<img class="row-thumb" data-detail="' + a.id + '" src="' + esc(a.coverImage) + '" alt="" loading="lazy" />' : '<div class="row-thumb"></div>') +
      '<div class="row-main">' +
        '<div class="row-title-line">' +
          '<a class="row-title" href="' + esc(a.siteUrl) + '" target="_blank" rel="noopener">' + esc(title) + '</a>' +
          (a.isSequel ? '<span class="badge badge-sequel">SEQUEL</span>' : '') +
        '</div>' +
        '<div class="row-sub">' + esc((a.year || "????") + " • " + (a.format || "") + " • " + epsTxt + extra) + '</div>' +
      '</div>' +
      '<div class="row-genres">' + esc((a.genres || []).slice(0, 3).join(" • ")) + '</div>' +
      '<div class="row-actions">' +
        '<button class="card-action-btn" data-detail="' + a.id + '">Info</button>' +
        '<button class="card-action-btn hide" data-hide="' + a.id + '">Hide</button>' +
      '</div>';

    bindCardActions(el, a);
    return el;
  }

  function bindCardActions(el, a) {
    el.querySelectorAll("[data-detail]").forEach(function (btn) {
      btn.addEventListener("click", function () { openDetails(a); });
    });
    el.querySelectorAll("[data-copy]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        copyText(a.siteUrl).then(function () { showToast("Copied link to clipboard"); });
      });
    });
    el.querySelectorAll("[data-hide]").forEach(function (btn) {
      btn.addEventListener("click", function () { hideAnime(a); });
    });
  }

  function openDetails(a) {
    var title = displayTitle(a);
    var alt = (state.titleLang === "romaji" ? a.titleEnglish : a.titleRomaji) || "";
    var bannerStyle = a.bannerImage ? ('style="background-image:url(\'' + esc(a.bannerImage) + '\')"') : "";
    var malUrl = "https://myanimelist.net/anime.php?q=" + encodeURIComponent(a.titleRomaji || title);
    var stats = [];
    if (a.score) stats.push('<span class="badge badge-sequel">' + a.score + '% Score</span>');
    if (a.year) stats.push('<span class="badge badge-ptw">' + esc((a.season ? a.season + " " : "") + a.year) + '</span>');
    if (a.episodes) stats.push('<span class="card-genre">' + a.episodes + ' eps' + (a.duration ? " • " + a.duration + "m" : "") + '</span>');
    if (a.studio) stats.push('<span class="card-genre">' + esc(a.studio) + '</span>');
    if (a.format) stats.push('<span class="card-genre">' + esc(a.format) + '</span>');

    $("detailContent").innerHTML =
      '<div class="detail-banner" ' + bannerStyle + '></div>' +
      '<div class="detail-main">' +
        '<div class="detail-top">' +
          (a.coverImage ? '<img class="detail-poster" src="' + esc(a.coverImage) + '" alt="" />' : '') +
          '<div class="detail-head">' +
            '<h2>' + esc(title) + '</h2>' +
            (alt && alt !== title ? '<div class="detail-alt">' + esc(alt) + '</div>' : '') +
            '<div class="detail-stats">' + stats.join("") + '</div>' +
          '</div>' +
        '</div>' +
        (a.prequelTitle ? '<p class="modal-desc" style="margin-top:12px;color:#8ceeff;"><b>Follows:</b> ' + esc(a.prequelTitle) + '</p>' : '') +
        '<div class="detail-desc">' + esc(a.description || "No synopsis available.") + '</div>' +
        '<div class="card-genres" style="margin-bottom:14px;">' + (a.genres || []).map(function (g) {
          return '<span class="card-genre">' + esc(g) + '</span>';
        }).join("") + '</div>' +
        '<div class="detail-actions">' +
          '<a class="btn-primary btn-sm" href="' + esc(a.siteUrl) + '" target="_blank" rel="noopener">Open AniList</a>' +
          (a.trailerUrl ? '<a class="btn-outline pink" href="' + esc(a.trailerUrl) + '" target="_blank" rel="noopener">Watch Trailer</a>' : '') +
          '<a class="btn-outline cyan" href="' + esc(malUrl) + '" target="_blank" rel="noopener">Search MAL</a>' +
        '</div>' +
      '</div>';

    $("detailModal").classList.remove("hidden");
  }

  function hideAnime(a) {
    var title = displayTitle(a);
    api("POST", "/api/hidden", { id: a.id, title: title }).then(function (res) {
      state.hidden = res.hidden || [];
      updateHiddenBadge();
      state.results = state.results.filter(function (x) { return x.id !== a.id; });
      renderResults();
      showToast("Hidden: " + title);
    }).catch(function (err) { showToast(err.message); });
  }

  function updateUserAvatars(users) {
    var bar = $("userStatsBar");
    bar.innerHTML = "";
    for (var i = 0; i < 4; i++) {
      var av = $("avatar-" + i);
      var slot = av.parentNode;
      slot.classList.remove("error");
      var uName = $("user-" + i).value.trim().toLowerCase();
      var match = (users || []).find(function (u) { return (u.username || "").toLowerCase() === uName; });
      if (match && match.avatar) {
        av.innerHTML = '<img src="' + esc(match.avatar) + '" alt="" />';
      } else {
        av.textContent = String(i + 1);
      }
      if (match && match.error) {
        slot.classList.add("error");
      }
    }
    if (users && users.length) {
      users.forEach(function (u) {
        var chip = document.createElement("span");
        chip.className = "user-chip" + (u.error ? " bad" : "");
        chip.textContent = u.error
          ? (u.username + ": " + u.error)
          : (u.username + " • " + u.completedCount + " done" + (u.cached ? " (cached)" : ""));
        bar.appendChild(chip);
      });
      bar.classList.remove("hidden");
    } else {
      bar.classList.add("hidden");
    }
  }

  function runSearch() {
    if (state.searching) return;
    var usernames = getUsernames();
    if (!usernames.length) {
      showToast("Enter at least 1 AniList username");
      $("user-0").focus();
      return;
    }

    var includeGenres = [], excludeGenres = [];
    Object.keys(state.genreStates).forEach(function (k) {
      if (state.genreStates[k] === "include") includeGenres.push(k);
      else if (state.genreStates[k] === "exclude") excludeGenres.push(k);
    });

    var payload = {
      usernames: usernames,
      mode: state.mode,
      format: state.format,
      includeSequels: $("chkIncludeSequels").checked,
      bypassCache: $("chkBypassCache").checked,
      maxEpisodes: parseInt($("inpMaxEps").value, 10) || 0,
      minEpisodes: parseInt($("inpMinEps").value, 10) || 0,
      limit: Math.min(100, Math.max(1, parseInt($("inpLimit").value, 10) || 20)),
      minScore: parseInt($("inpMinScore").value, 10) || 0,
      minYear: parseInt($("inpMinYear").value, 10) || 0,
      maxYear: parseInt($("inpMaxYear").value, 10) || 0,
      sort: $("selSort").value,
      includeGenres: includeGenres,
      excludeGenres: excludeGenres
    };

    state.searching = true;
    $("btnSearch").disabled = true;
    $("btnSearch").querySelector(".btn-label").textContent = "SCANNING GRID...";
    $("btnSearch").querySelector(".btn-spinner").classList.remove("hidden");
    $("warningsBanner").classList.add("hidden");
    $("resultsContainer").innerHTML = '<div class="skeleton-grid">' +
      '<div class="skeleton-card"></div><div class="skeleton-card"></div>' +
      '<div class="skeleton-card"></div><div class="skeleton-card"></div>' +
      '<div class="skeleton-card"></div><div class="skeleton-card"></div></div>';

    api("POST", "/api/search", payload).then(function (data) {
      state.results = data.results || [];
      $("chkBypassCache").checked = false;

      var modeTitles = {
        discover: "RESULTS",
        sequels_only: "READY NEXT SEASONS",
        shared_planning: "SHARED PLANNING OVERLAP"
      };
      $("resultsTitle").textContent = modeTitles[state.mode] || "RESULTS";

      updateUserAvatars(data.users || []);

      var warns = data.warnings || [];
      if (warns.length) {
        $("warningsBanner").textContent = warns.join(" | ");
        $("warningsBanner").classList.remove("hidden");
      }

      var stats = data.stats || {};
      var label = (stats.elapsedMs != null ? stats.elapsedMs + " ms" : "done")
        + " · " + (stats.apiCalls || 0) + " API"
        + (stats.cacheHits ? (" · " + stats.cacheHits + " cached") : "");
      $("statusText").textContent = label;
      $("statusPill").classList.remove("hidden");

      renderResults();
    }).catch(function (err) {
      $("resultsContainer").innerHTML = '<div class="empty-state"><h3>Search Error</h3><p>' + esc(err.message) + '</p></div>';
      showToast(err.message);
    }).finally(function () {
      state.searching = false;
      $("btnSearch").disabled = false;
      $("btnSearch").querySelector(".btn-label").textContent = "INITIATE SEARCH";
      $("btnSearch").querySelector(".btn-spinner").classList.add("hidden");
    });
  }

  function spinPick() {
    if (!state.filtered.length) return;
    var pick = state.filtered[Math.floor(Math.random() * state.filtered.length)];
    var title = displayTitle(pick);
    $("spinContent").innerHTML =
      (pick.coverImage ? '<img src="' + esc(pick.coverImage) + '" alt="" />' : '') +
      '<div class="spin-title">' + esc(title) + '</div>' +
      '<div class="spin-meta">' + esc((pick.score ? pick.score + "% • " : "") + (pick.year || "????") + " • " + (pick.episodes || "?") + " eps") + '</div>';
    $("spinOpenLink").href = pick.siteUrl;
    $("spinModal").classList.remove("hidden");
  }

  function copyText(text) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      return navigator.clipboard.writeText(text).catch(function () { return fallbackCopy(text); });
    }
    return fallbackCopy(text);
  }

  function fallbackCopy(text) {
    var ta = document.createElement("textarea");
    ta.value = text;
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand("copy"); } catch (e) {}
    document.body.removeChild(ta);
    return Promise.resolve();
  }

  function exportResults(kind) {
    var items = state.filtered;
    if (!items.length) return;
    var text = "";
    if (kind === "text") {
      text = items.map(function (a) {
        return (a.score || 0) + "% - " + displayTitle(a) + " (" + (a.year || "????") + ", " + (a.episodes || "?") + " eps) - " + a.siteUrl;
      }).join("\n");
    } else if (kind === "markdown") {
      text = "| Score | Title | Format | Year | Eps | Link |\n|---|---|---|---|---|---|\n" +
        items.map(function (a) {
          return "| " + (a.score || 0) + "% | " + displayTitle(a).replace(/\|/g, "/") + " | " + (a.format || "") + " | " + (a.year || "") + " | " + (a.episodes || "?") + " | [AniList](" + a.siteUrl + ") |";
        }).join("\n");
    } else if (kind === "urls") {
      text = items.map(function (a) { return a.siteUrl; }).join("\n");
    } else if (kind === "json") {
      text = JSON.stringify(items, null, 2);
    }
    copyText(text).then(function () {
      $("exportMenu").classList.add("hidden");
      showToast("Copied " + items.length + " results (" + kind + ")");
    });
  }

  function renderPresets() {
    var wrap = $("presetsList");
    if (!state.presets.length) {
      wrap.innerHTML = '<p class="modal-desc">No presets saved yet. Enter your squad and save one above!</p>';
      return;
    }
    wrap.innerHTML = "";
    state.presets.forEach(function (p, idx) {
      var row = document.createElement("div");
      row.className = "list-item";
      row.innerHTML =
        '<div class="list-item-info">' +
          '<div class="list-item-title">' + esc(p.name) + '</div>' +
          '<div class="list-item-sub">' + esc((p.usernames || []).join(", ") + " • " + (p.format || "TV+OVA") + " • " + (p.mode || "discover")) + '</div>' +
        '</div>' +
        '<div class="list-item-actions">' +
          '<button class="card-action-btn" data-load="' + idx + '">Load</button>' +
          '<button class="card-action-btn hide" data-del="' + idx + '">Delete</button>' +
        '</div>';
      row.querySelector("[data-load]").addEventListener("click", function () {
        setUsernames(p.usernames || []);
        if (p.format) setFormat(p.format);
        if (p.mode) setMode(p.mode);
        if (p.maxEpisodes) $("inpMaxEps").value = p.maxEpisodes;
        if (p.limit) $("inpLimit").value = p.limit;
        $("presetsModal").classList.add("hidden");
        showToast("Loaded preset: " + p.name);
      });
      row.querySelector("[data-del]").addEventListener("click", function () {
        api("DELETE", "/api/presets?name=" + encodeURIComponent(p.name)).then(function (res) {
          state.presets = res.presets || [];
          renderPresets();
        });
      });
      wrap.appendChild(row);
    });
  }

  function renderHidden() {
    var wrap = $("hiddenList");
    if (!state.hidden.length) {
      wrap.innerHTML = '<p class="modal-desc">No dismissed titles.</p>';
      return;
    }
    wrap.innerHTML = "";
    state.hidden.forEach(function (h) {
      var row = document.createElement("div");
      row.className = "list-item";
      row.innerHTML =
        '<div class="list-item-info">' +
          '<div class="list-item-title">' + esc(h.title || ("ID " + h.id)) + '</div>' +
          '<div class="list-item-sub">AniList #' + h.id + '</div>' +
        '</div>' +
        '<div class="list-item-actions">' +
          '<button class="card-action-btn" data-restore="' + h.id + '">Restore</button>' +
        '</div>';
      row.querySelector("[data-restore]").addEventListener("click", function () {
        api("DELETE", "/api/hidden?id=" + h.id).then(function (res) {
          state.hidden = res.hidden || [];
          updateHiddenBadge();
          renderHidden();
        });
      });
      wrap.appendChild(row);
    });
  }

  function hydrateState() {
    api("GET", "/api/state").then(function (s) {
      if (s.lastUsernames) setUsernames(s.lastUsernames);
      if (s.lastFormat) setFormat(s.lastFormat);
      if (s.lastMode) setMode(s.lastMode);
      if (s.lastMaxEpisodes) $("inpMaxEps").value = s.lastMaxEpisodes;
      if (s.lastLimit) $("inpLimit").value = s.lastLimit;
      if (typeof s.lastIncludeSequels === "boolean") $("chkIncludeSequels").checked = s.lastIncludeSequels;
      if (s.titleLang) state.titleLang = s.titleLang;
      if (s.tagline) {
        state.tagline = s.tagline;
        document.querySelector(".brand-sub").textContent = s.tagline;
      }
      if (s.settings) Object.assign(state.settings, s.settings);
      state.presets = s.presets || [];
      state.hidden = s.hidden || [];
      updateHiddenBadge();
    }).catch(function () {});
  }

  function bindEvents() {
    document.querySelectorAll("#modeControl .seg-btn").forEach(function (b) {
      b.addEventListener("click", function () { setMode(b.dataset.mode); });
    });
    document.querySelectorAll("#formatControl .pill-btn").forEach(function (b) {
      b.addEventListener("click", function () { setFormat(b.dataset.fmt); });
    });
    document.querySelectorAll("[data-clear]").forEach(function (b) {
      b.addEventListener("click", function () {
        $("user-" + b.dataset.clear).value = "";
        $("user-" + b.dataset.clear).focus();
      });
    });

    $("btnToggleGenres").addEventListener("click", function () {
      this.classList.toggle("open");
      $("genreDrawer").classList.toggle("hidden");
    });

    $("btnResetFilters").addEventListener("click", function () {
      $("inpMaxEps").value = "14";
      $("inpMinEps").value = "";
      $("inpLimit").value = "20";
      $("inpMinScore").value = "";
      $("inpMinYear").value = "";
      $("inpMaxYear").value = "";
      $("selSort").value = "SCORE_DESC";
      state.genreStates = {};
      buildGenreChips();
      showToast("Filters reset");
    });

    $("btnSearch").addEventListener("click", runSearch);
    $("inpQuickFilter").addEventListener("input", renderResults);
    $("selClientSort").addEventListener("change", renderResults);
    $("btnViewGrid").addEventListener("click", function () { setView("grid"); });
    $("btnViewList").addEventListener("click", function () { setView("list"); });
    $("btnSpin").addEventListener("click", spinPick);
    $("btnSpinAgain").addEventListener("click", spinPick);

    $("btnExport").addEventListener("click", function (e) {
      e.stopPropagation();
      $("exportMenu").classList.toggle("hidden");
    });
    document.querySelectorAll("#exportMenu button").forEach(function (b) {
      b.addEventListener("click", function () { exportResults(b.dataset.export); });
    });
    document.addEventListener("click", function () { $("exportMenu").classList.add("hidden"); });

    // Modals
    document.querySelectorAll("[data-close]").forEach(function (b) {
      b.addEventListener("click", function () { $(b.dataset.close).classList.add("hidden"); });
    });
    document.querySelectorAll(".modal-backdrop").forEach(function (m) {
      m.addEventListener("click", function (e) { if (e.target === m) m.classList.add("hidden"); });
    });

    $("btnPresets").addEventListener("click", function () {
      renderPresets();
      $("presetsModal").classList.remove("hidden");
    });
    $("btnSavePresetInline").addEventListener("click", function () {
      renderPresets();
      $("presetsModal").classList.remove("hidden");
      $("inpPresetName").focus();
    });
    $("btnCreatePreset").addEventListener("click", function () {
      var name = $("inpPresetName").value.trim();
      var users = getUsernames();
      if (!name) { showToast("Enter a preset name"); return; }
      if (!users.length) { showToast("Enter at least 1 username first"); return; }
      api("POST", "/api/presets", {
        name: name,
        usernames: users,
        mode: state.mode,
        format: state.format,
        maxEpisodes: parseInt($("inpMaxEps").value, 10) || 14,
        limit: parseInt($("inpLimit").value, 10) || 20
      }).then(function (res) {
        state.presets = res.presets || [];
        $("inpPresetName").value = "";
        renderPresets();
        showToast("Saved preset: " + name);
      }).catch(function (err) { showToast(err.message); });
    });

    $("btnHidden").addEventListener("click", function () {
      renderHidden();
      $("hiddenModal").classList.remove("hidden");
    });
    $("btnClearHidden").addEventListener("click", function () {
      api("DELETE", "/api/hidden?all=1").then(function (res) {
        state.hidden = res.hidden || [];
        updateHiddenBadge();
        renderHidden();
        showToast("Cleared dismissed list");
      });
    });

    $("btnSettings").addEventListener("click", function () {
      $("setTitleLang").value = state.titleLang;
      $("setTagline").value = state.tagline;
      $("setExcludeCurrent").checked = !!state.settings.excludeCurrent;
      $("setExcludeRepeating").checked = !!state.settings.excludeRepeating;
      $("setExcludePaused").checked = !!state.settings.excludePaused;
      $("setExcludeDropped").checked = !!state.settings.excludeDropped;
      $("setExcludePlanning").checked = !!state.settings.excludePlanning;
      $("setHideDismissed").checked = !!state.settings.hideDismissed;
      $("setIncludeAdult").checked = !!state.settings.includeAdult;
      $("settingsModal").classList.remove("hidden");
    });

    $("btnSaveSettings").addEventListener("click", function () {
      var payload = {
        titleLang: $("setTitleLang").value,
        tagline: $("setTagline").value.trim() || "Love thy Latina",
        settings: {
          excludeCurrent: $("setExcludeCurrent").checked,
          excludeRepeating: $("setExcludeRepeating").checked,
          excludePaused: $("setExcludePaused").checked,
          excludeDropped: $("setExcludeDropped").checked,
          excludePlanning: $("setExcludePlanning").checked,
          hideDismissed: $("setHideDismissed").checked,
          includeAdult: $("setIncludeAdult").checked
        }
      };
      api("POST", "/api/settings", payload).then(function () {
        state.titleLang = payload.titleLang;
        state.tagline = payload.tagline;
        state.settings = payload.settings;
        document.querySelector(".brand-sub").textContent = state.tagline;
        renderResults();
        $("settingsModal").classList.add("hidden");
        showToast("Settings saved");
      }).catch(function (err) { showToast(err.message); });
    });

    $("btnClearCache").addEventListener("click", function () {
      api("POST", "/api/cache/clear").then(function () {
        showToast("Disk cache cleared");
      }).catch(function (err) { showToast(err.message); });
    });

    document.addEventListener("keydown", function (e) {
      if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
        e.preventDefault();
        runSearch();
      } else if (e.key === "Escape") {
        document.querySelectorAll(".modal-backdrop").forEach(function (m) { m.classList.add("hidden"); });
      }
    });

    for (var i = 0; i < 4; i++) {
      $("user-" + i).addEventListener("keydown", function (e) {
        if (e.key === "Enter") runSearch();
      });
    }
  }

  // Heartbeat only runs when hosted by the native C# .exe server.
  function startLifecycle() {
    backendReady.then(function (mode) {
      if (mode !== "server") return;
      setInterval(function () {
        fetch("/api/heartbeat", { method: "POST" }).catch(function () {});
      }, 3000);
      window.addEventListener("pagehide", function () {
        try { navigator.sendBeacon("/api/bye", ""); } catch (e) {}
      });
    });
  }

  buildGenreChips();
  bindEvents();
  hydrateState();
  startLifecycle();
})();
