(function (global) {
  "use strict";

  var ANILIST_ENDPOINT = "https://graphql.anilist.co";
  var CACHE_TTL_MS = 15 * 60 * 1000;
  var STATE_KEY = "anigap_v2_state";
  var CACHE_PREFIX = "anigap_v2_user_";

  var RECAP_RE = /\b(recap|compilation|summary)\b/i;
  var STANDALONE_SKIP_RE = /\b(season|part|vol\.?|volume|recap|compilation|summary)\b|[:\-]\s*the movie\b/i;

  var memCache = {};

  function defaultState() {
    return {
      titleLang: "english",
      tagline: "Love thy Latina",
      lastUsernames: [],
      lastFormat: "TV+OVA",
      lastMode: "discover",
      lastMaxEpisodes: 14,
      lastLimit: 20,
      lastIncludeSequels: false,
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
      hidden: []
    };
  }

  function loadState() {
    try {
      var raw = localStorage.getItem(STATE_KEY);
      if (raw) {
        var parsed = JSON.parse(raw);
        var def = defaultState();
        if (!parsed.settings) parsed.settings = def.settings;
        if (!Array.isArray(parsed.presets)) parsed.presets = [];
        if (!Array.isArray(parsed.hidden)) parsed.hidden = [];
        return parsed;
      }
    } catch (e) {}
    return defaultState();
  }

  function saveState(st) {
    try {
      localStorage.setItem(STATE_KEY, JSON.stringify(st));
    } catch (e) {}
  }

  function readUserCache(key) {
    if (memCache[key] && (Date.now() - memCache[key].ts) < CACHE_TTL_MS) {
      return memCache[key].data;
    }
    try {
      var raw = localStorage.getItem(CACHE_PREFIX + key);
      if (raw) {
        var entry = JSON.parse(raw);
        if (entry && entry.ts && (Date.now() - entry.ts) < CACHE_TTL_MS && entry.data) {
          memCache[key] = entry;
          return entry.data;
        }
      }
    } catch (e) {}
    return null;
  }

  function writeUserCache(key, compactData) {
    var entry = { ts: Date.now(), data: compactData };
    memCache[key] = entry;
    try {
      localStorage.setItem(CACHE_PREFIX + key, JSON.stringify(entry));
    } catch (e) {
      // Storage quota full — keep in memory for this session.
    }
  }

  function clearCache() {
    memCache = {};
    try {
      var toRemove = [];
      for (var i = 0; i < localStorage.length; i++) {
        var k = localStorage.key(i);
        if (k && k.indexOf(CACHE_PREFIX) === 0) toRemove.push(k);
      }
      toRemove.forEach(function (k) { localStorage.removeItem(k); });
    } catch (e) {}
  }

  function sleep(ms) {
    return new Promise(function (resolve) { setTimeout(resolve, ms); });
  }

  function aniListQuery(query, variables, counters) {
    var maxAttempts = 3;
    function attempt(n) {
      counters.apiCalls++;
      return fetch(ANILIST_ENDPOINT, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Accept": "application/json"
        },
        body: JSON.stringify({ query: query, variables: variables })
      }).then(function (resp) {
        if (resp.status === 429 && n < maxAttempts) {
          var retryHeader = parseInt(resp.headers.get("Retry-After"), 10);
          var waitSec = isFinite(retryHeader) ? Math.max(1, Math.min(retryHeader, 15)) : (2 * n);
          return sleep(waitSec * 1000).then(function () { return attempt(n + 1); });
        }
        if ((resp.status === 502 || resp.status === 503 || resp.status === 504) && n < maxAttempts) {
          return sleep(1000 * n).then(function () { return attempt(n + 1); });
        }
        return resp.json().catch(function () {
          throw new Error("AniList HTTP " + resp.status);
        });
      }).catch(function (err) {
        if (n < maxAttempts) {
          return sleep(700 * n).then(function () { return attempt(n + 1); });
        }
        throw new Error("Could not reach AniList: " + (err && err.message ? err.message : "Network error"));
      });
    }
    return attempt(1);
  }

  function extractGraphQLError(resp) {
    if (resp && Array.isArray(resp.errors) && resp.errors.length > 0) {
      return resp.errors[0].message || "AniList API error";
    }
    return null;
  }

  function hydrateSnapshot(requestedName, compact, cached) {
    var snap = {
      requestedName: requestedName,
      displayName: compact.n || requestedName,
      avatar: compact.a || "",
      cached: cached,
      error: "",
      completed: new Set(),
      current: new Set(),
      repeating: new Set(),
      paused: new Set(),
      dropped: new Set(),
      planning: new Set(),
      relations: {}
    };
    var entries = compact.e || [];
    for (var i = 0; i < entries.length; i++) {
      var item = entries[i]; // [mediaId, statusCode, [[type, targetId, format], ...]]
      var id = item[0];
      var code = item[1];
      if (code === "C") snap.completed.add(id);
      else if (code === "W") snap.current.add(id);
      else if (code === "R") snap.repeating.add(id);
      else if (code === "H") snap.paused.add(id);
      else if (code === "D") snap.dropped.add(id);
      else if (code === "P") snap.planning.add(id);
      if (item[2] && !snap.relations[id]) {
        snap.relations[id] = item[2].map(function (r) {
          return { type: r[0], targetId: r[1], targetFormat: r[2] || "" };
        });
      }
    }
    return snap;
  }

  function statusToCode(s) {
    s = String(s || "").toUpperCase();
    if (s === "COMPLETED") return "C";
    if (s === "CURRENT") return "W";
    if (s === "REPEATING") return "R";
    if (s === "PAUSED") return "H";
    if (s === "DROPPED") return "D";
    if (s === "PLANNING") return "P";
    return "";
  }

  function fetchUserSnapshot(username, bypassCache, counters) {
    var key = username.trim().toLowerCase();
    if (!bypassCache) {
      var cached = readUserCache(key);
      if (cached) {
        counters.cacheHits++;
        return Promise.resolve(hydrateSnapshot(username, cached, true));
      }
    }

    var query = [
      "query($u: String) {",
      "  MediaListCollection(userName: $u, type: ANIME) {",
      "    user { name avatar { medium } }",
      "    lists {",
      "      entries {",
      "        status",
      "        mediaId",
      "        media {",
      "          relations {",
      "            edges {",
      "              relationType",
      "              node { id format }",
      "            }",
      "          }",
      "        }",
      "      }",
      "    }",
      "  }",
      "}"
    ].join("\n");

    return aniListQuery(query, { u: username }, counters).then(function (resp) {
      var gErr = extractGraphQLError(resp);
      if (gErr) {
        return {
          requestedName: username,
          displayName: username,
          avatar: "",
          cached: false,
          error: /not found/i.test(gErr) ? "User not found" : gErr,
          completed: new Set(), current: new Set(), repeating: new Set(),
          paused: new Set(), dropped: new Set(), planning: new Set(), relations: {}
        };
      }
      var mlc = resp && resp.data ? resp.data.MediaListCollection : null;
      if (!mlc) {
        return {
          requestedName: username,
          displayName: username,
          avatar: "",
          cached: false,
          error: "User not found or private",
          completed: new Set(), current: new Set(), repeating: new Set(),
          paused: new Set(), dropped: new Set(), planning: new Set(), relations: {}
        };
      }

      var compactEntries = [];
      var seenEntry = {};
      var lists = mlc.lists || [];
      for (var i = 0; i < lists.length; i++) {
        var entries = lists[i].entries || [];
        for (var j = 0; j < entries.length; j++) {
          var e = entries[j];
          var id = e.mediaId;
          if (!id) continue;
          var code = statusToCode(e.status);
          if (!code) continue;
          var rels = [];
          if (!seenEntry[id] && e.media && e.media.relations && Array.isArray(e.media.relations.edges)) {
            seenEntry[id] = true;
            var edges = e.media.relations.edges;
            for (var k = 0; k < edges.length; k++) {
              var ed = edges[k];
              if (!ed || !ed.node || !ed.node.id) continue;
              var rt = String(ed.relationType || "").toUpperCase();
              if (rt === "SEQUEL" || rt === "PREQUEL" || rt === "PARENT") {
                rels.push([rt, ed.node.id, String(ed.node.format || "").toUpperCase()]);
              }
            }
          }
          compactEntries.push(rels.length ? [id, code, rels] : [id, code]);
        }
      }

      var compact = {
        n: (mlc.user && mlc.user.name) ? mlc.user.name : username,
        a: (mlc.user && mlc.user.avatar && mlc.user.avatar.medium) ? mlc.user.avatar.medium : "",
        e: compactEntries
      };
      writeUserCache(key, compact);
      return hydrateSnapshot(username, compact, false);
    });
  }

  function resolveFormats(choice) {
    switch (String(choice || "TV+OVA").toUpperCase()) {
      case "TV": return ["TV"];
      case "OVA": return ["OVA", "ONA", "SPECIAL"];
      case "TV+OVA": return ["TV", "OVA", "ONA"];
      case "MOVIE": return ["MOVIE"];
      default: return ["TV", "OVA", "ONA", "SPECIAL", "MOVIE"];
    }
  }

  function parseRelations(mediaObj) {
    var out = [];
    var edges = mediaObj && mediaObj.relations && Array.isArray(mediaObj.relations.edges)
      ? mediaObj.relations.edges : [];
    for (var i = 0; i < edges.length; i++) {
      var ed = edges[i];
      if (!ed || !ed.node || !ed.node.id) continue;
      out.push({
        type: String(ed.relationType || "").toUpperCase(),
        targetId: ed.node.id,
        targetFormat: String(ed.node.format || "").toUpperCase()
      });
    }
    return out;
  }

  function passesMovieTitleFilter(tEng, tRom, isSequelMovie, includeSequels) {
    var eng = tEng || "";
    var rom = tRom || "";
    if (isSequelMovie && includeSequels) {
      return !(RECAP_RE.test(eng) || RECAP_RE.test(rom));
    }
    return !(STANDALONE_SKIP_RE.test(eng) || STANDALONE_SKIP_RE.test(rom));
  }

  function verifyAncestors(prereqs, graph, perUserCompleted, visited) {
    for (var i = 0; i < prereqs.length; i++) {
      var p = prereqs[i];
      if (p.targetFormat === "MANGA" || p.targetFormat === "NOVEL" || p.targetFormat === "ONE_SHOT") {
        continue;
      }
      for (var u = 0; u < perUserCompleted.length; u++) {
        if (!perUserCompleted[u].has(p.targetId)) return false;
      }
      if (visited.has(p.targetId)) continue;
      visited.add(p.targetId);

      var parentEdges = graph[p.targetId];
      if (parentEdges) {
        var grand = parentEdges.filter(function (e) { return e.type === "PREQUEL"; });
        if (grand.length > 0) {
          if (!verifyAncestors(grand, graph, perUserCompleted, visited)) return false;
        }
      }
    }
    return true;
  }

  function isPrequelChainCompleted(startId, graph, perUserCompleted, visited) {
    if (visited.has(startId)) return true;
    visited.add(startId);
    var edges = graph[startId];
    if (!edges) return false;
    var prereqs = edges.filter(function (e) { return e.type === "PREQUEL"; });
    if (prereqs.length === 0) return false;
    return verifyAncestors(prereqs, graph, perUserCompleted, visited);
  }

  function cleanDescription(desc) {
    if (!desc) return "";
    var txt = String(desc)
      .replace(/<br\s*\/?>/gi, "\n")
      .replace(/<[^>]+>/g, "");
    var ta = document.createElement("textarea");
    ta.innerHTML = txt;
    return ta.value.replace(/\n{3,}/g, "\n\n").trim();
  }

  function buildCard(m, isSequel, users, titleLang) {
    var id = m.id;
    var titleObj = m.title || {};
    var tEng = titleObj.english || "";
    var tRom = titleObj.romaji || "";
    var year = (m.startDate && m.startDate.year) ? m.startDate.year : 0;
    var cover = (m.coverImage && (m.coverImage.large || m.coverImage.medium)) || "";
    var studio = (m.studios && Array.isArray(m.studios.nodes) && m.studios.nodes[0]) ? (m.studios.nodes[0].name || "") : "";
    var trailerUrl = "";
    if (m.trailer && m.trailer.id && m.trailer.site) {
      var site = String(m.trailer.site).toLowerCase();
      if (site === "youtube") trailerUrl = "https://www.youtube.com/watch?v=" + m.trailer.id;
      else if (site === "dailymotion") trailerUrl = "https://www.dailymotion.com/video/" + m.trailer.id;
    }

    var planningBy = [], pausedBy = [], droppedBy = [];
    for (var i = 0; i < users.length; i++) {
      var u = users[i];
      if (u.planning.has(id)) planningBy.push(u.displayName);
      if (u.paused.has(id)) pausedBy.push(u.displayName);
      if (u.dropped.has(id)) droppedBy.push(u.displayName);
    }

    var prequelTitle = "";
    if (isSequel && m.relations && Array.isArray(m.relations.edges)) {
      for (var j = 0; j < m.relations.edges.length; j++) {
        var ed = m.relations.edges[j];
        if (String(ed.relationType || "").toUpperCase() === "PREQUEL" && ed.node && ed.node.title) {
          var pe = ed.node.title.english || "";
          var pr = ed.node.title.romaji || "";
          prequelTitle = titleLang === "romaji" ? (pr || pe) : (pe || pr);
          break;
        }
      }
    }

    return {
      id: id,
      titleEnglish: tEng,
      titleRomaji: tRom,
      score: m.averageScore || 0,
      popularity: m.popularity || 0,
      favourites: m.favourites || 0,
      year: year,
      season: m.season || "",
      episodes: m.episodes || 0,
      duration: m.duration || 0,
      format: m.format || "",
      coverImage: cover,
      bannerImage: m.bannerImage || "",
      description: cleanDescription(m.description),
      genres: m.genres || [],
      studio: studio,
      trailerUrl: trailerUrl,
      siteUrl: "https://anilist.co/anime/" + id,
      isSequel: isSequel,
      prequelTitle: prequelTitle,
      planningBy: planningBy,
      pausedBy: pausedBy,
      droppedBy: droppedBy
    };
  }

  function matchesCommonFilters(m, allowedFormats, minEps, maxEps, minScore, minYear, maxYear, incSet, excSet) {
    var fmt = String(m.format || "").toUpperCase();
    if (allowedFormats.size > 0 && !allowedFormats.has(fmt)) return false;
    var eps = m.episodes || 0;
    if (maxEps > 0 && eps > maxEps) return false;
    if (minEps > 0 && eps < minEps) return false;
    var score = m.averageScore || 0;
    if (minScore > 0 && score < minScore) return false;
    var year = (m.startDate && m.startDate.year) ? m.startDate.year : 0;
    if (minYear > 0 && (year === 0 || year < minYear)) return false;
    if (maxYear > 0 && (year === 0 || year > maxYear)) return false;
    if (incSet.size > 0 || excSet.size > 0) {
      var gs = new Set((m.genres || []).map(function (g) { return g.toLowerCase(); }));
      var ok = true;
      incSet.forEach(function (g) { if (!gs.has(g)) ok = false; });
      excSet.forEach(function (g) { if (gs.has(g)) ok = false; });
      if (!ok) return false;
    }
    if (m.nextAiringEpisode) return false;
    return true;
  }

  function sortCards(cards, sort) {
    var copy = cards.slice();
    if (sort === "POPULARITY_DESC" || sort === "TRENDING_DESC") {
      copy.sort(function (a, b) { return (b.popularity || 0) - (a.popularity || 0); });
    } else if (sort === "START_DATE_DESC") {
      copy.sort(function (a, b) { return ((b.year || 0) - (a.year || 0)) || ((b.score || 0) - (a.score || 0)); });
    } else if (sort === "START_DATE") {
      copy.sort(function (a, b) { return ((a.year || 9999) - (b.year || 9999)) || ((b.score || 0) - (a.score || 0)); });
    } else if (sort === "EPISODES") {
      copy.sort(function (a, b) { return ((a.episodes || 9999) - (b.episodes || 9999)) || ((b.score || 0) - (a.score || 0)); });
    } else {
      copy.sort(function (a, b) { return (b.score || 0) - (a.score || 0); });
    }
    return copy;
  }

  var MEDIA_FIELDS = [
    "id",
    "title { english romaji }",
    "episodes",
    "duration",
    "averageScore",
    "popularity",
    "favourites",
    "format",
    "season",
    "startDate { year }",
    "coverImage { large medium }",
    "bannerImage",
    "description(asHtml: false)",
    "genres",
    "studios(isMain: true) { nodes { name } }",
    "trailer { id site }",
    "nextAiringEpisode { id }",
    "relations { edges { relationType node { id format title { english romaji } } } }"
  ].join("\n");

  function fetchMediaByIds(ids, includeAdult, counters) {
    var map = {};
    if (!ids || !ids.length) return Promise.resolve(map);
    var adultClause = includeAdult ? "" : "isAdult: false, ";
    var query = "query($ids: [Int]) { Page(page: 1, perPage: 50) { media(" + adultClause + "id_in: $ids, status: FINISHED) {\n" + MEDIA_FIELDS + "\n} } }";
    var chunks = [];
    for (var i = 0; i < ids.length; i += 50) {
      chunks.push(ids.slice(i, i + 50));
    }
    return Promise.all(chunks.map(function (chunk) {
      return aniListQuery(query, { ids: chunk }, counters).then(function (resp) {
        var media = resp && resp.data && resp.data.Page ? (resp.data.Page.media || []) : [];
        media.forEach(function (m) { if (m && m.id) map[m.id] = m; });
      });
    })).then(function () { return map; });
  }

  function hasBadMovieRel(edges) {
    for (var i = 0; i < edges.length; i++) {
      var e = edges[i];
      if ((e.type === "ADAPTATION" || e.type === "SOURCE") &&
          (e.targetFormat === "TV" || e.targetFormat === "OVA" || e.targetFormat === "ONA" || e.targetFormat === "SPECIAL" || e.targetFormat === "TV_SHORT")) {
        return true;
      }
    }
    return false;
  }

  function search(req) {
    var start = performance.now ? performance.now() : Date.now();
    var counters = { apiCalls: 0, cacheHits: 0 };

    var seenNames = {};
    var usernames = (req.usernames || []).map(function (s) { return String(s || "").trim(); })
      .filter(function (s) {
        if (!s) return false;
        var k = s.toLowerCase();
        if (seenNames[k]) return false;
        seenNames[k] = true;
        return true;
      }).slice(0, 4);

    if (!usernames.length) {
      return Promise.reject(new Error("At least one AniList username is required."));
    }

    var mode = String(req.mode || "discover").toLowerCase();
    var formatChoice = String(req.format || "TV+OVA").toUpperCase();
    var includeSequels = !!req.includeSequels || mode === "sequels_only";
    var sequelsOnly = mode === "sequels_only";
    var bypassCache = !!req.bypassCache;
    var maxEps = parseInt(req.maxEpisodes, 10) || 0;
    var minEps = parseInt(req.minEpisodes, 10) || 0;
    var limit = Math.max(1, Math.min(100, parseInt(req.limit, 10) || 20));
    var minScore = parseInt(req.minScore, 10) || 0;
    var minYear = parseInt(req.minYear, 10) || 0;
    var maxYear = parseInt(req.maxYear, 10) || 0;
    var sort = req.sort || "SCORE_DESC";
    var incGenres = req.includeGenres || [];
    var excGenres = req.excludeGenres || [];
    var incSet = new Set(incGenres.map(function (g) { return g.toLowerCase(); }));
    var excSet = new Set(excGenres.map(function (g) { return g.toLowerCase(); }));

    var st = loadState();
    st.lastUsernames = usernames;
    st.lastFormat = formatChoice;
    st.lastMode = mode;
    st.lastMaxEpisodes = maxEps;
    st.lastLimit = limit;
    st.lastIncludeSequels = !!req.includeSequels;
    saveState(st);

    var titleLang = st.titleLang || "english";
    var settings = st.settings || defaultState().settings;
    var hiddenIds = new Set();
    if (settings.hideDismissed) {
      (st.hidden || []).forEach(function (h) { if (h && h.id) hiddenIds.add(h.id); });
    }

    return Promise.all(usernames.map(function (u) {
      return fetchUserSnapshot(u, bypassCache, counters);
    })).then(function (allUsers) {
      var warnings = [];
      var validUsers = [];
      var userStats = allUsers.map(function (u) {
        if (u.error) warnings.push(u.requestedName + ": " + u.error);
        else validUsers.push(u);
        return {
          username: u.displayName || u.requestedName,
          avatar: u.avatar || "",
          completedCount: u.completed.size,
          cached: !!u.cached,
          error: u.error || ""
        };
      });

      if (!validUsers.length) {
        throw new Error("No valid AniList users could be loaded. " + warnings.join("; "));
      }

      var excluded = new Set(hiddenIds);
      var perUserCompleted = [];
      var globalRelations = {};

      validUsers.forEach(function (u) {
        u.completed.forEach(function (id) { excluded.add(id); });
        if (settings.excludeCurrent) u.current.forEach(function (id) { excluded.add(id); });
        if (settings.excludeRepeating) u.repeating.forEach(function (id) { excluded.add(id); });
        if (settings.excludePaused) u.paused.forEach(function (id) { excluded.add(id); });
        if (settings.excludeDropped) u.dropped.forEach(function (id) { excluded.add(id); });
        if (settings.excludePlanning && mode !== "shared_planning") u.planning.forEach(function (id) { excluded.add(id); });
        perUserCompleted.push(u.completed);
        Object.keys(u.relations).forEach(function (k) {
          if (!globalRelations[k]) globalRelations[k] = u.relations[k];
        });
      });

      var formatsArr = resolveFormats(formatChoice);
      var allowedFormats = new Set(formatsArr);

      function finish(results) {
        var now = performance.now ? performance.now() : Date.now();
        return {
          results: results,
          users: userStats,
          warnings: warnings,
          stats: {
            elapsedMs: Math.round(now - start),
            apiCalls: counters.apiCalls,
            cacheHits: counters.cacheHits,
            excludedCount: excluded.size
          }
        };
      }

      if (mode === "shared_planning") {
        var ptwCounts = {};
        validUsers.forEach(function (u) {
          u.planning.forEach(function (mid) {
            if (excluded.has(mid)) return;
            ptwCounts[mid] = (ptwCounts[mid] || 0) + 1;
          });
        });
        var rankedIds = Object.keys(ptwCounts).map(Number)
          .sort(function (a, b) { return ptwCounts[b] - ptwCounts[a]; })
          .slice(0, 250);

        return fetchMediaByIds(rankedIds, !!settings.includeAdult, counters).then(function (mediaMap) {
          var cards = [];
          rankedIds.forEach(function (id) {
            var m = mediaMap[id];
            if (!m) return;
            if (!matchesCommonFilters(m, allowedFormats, minEps, maxEps, minScore, minYear, maxYear, incSet, excSet)) return;
            var card = buildCard(m, false, validUsers, titleLang);
            card.ptwCount = ptwCounts[id];
            cards.push(card);
          });
          cards.sort(function (a, b) { return (b.ptwCount - a.ptwCount) || ((b.score || 0) - (a.score || 0)); });
          return finish(cards.slice(0, limit));
        });
      }

      if (sequelsOnly) {
        var commonCompleted = new Set();
        perUserCompleted[0].forEach(function (id) {
          var inAll = true;
          for (var i = 1; i < perUserCompleted.length; i++) {
            if (!perUserCompleted[i].has(id)) { inAll = false; break; }
          }
          if (inAll) commonCompleted.add(id);
        });

        var candidateIds = new Set();
        commonCompleted.forEach(function (cid) {
          var edges = globalRelations[cid];
          if (!edges) return;
          edges.forEach(function (e) {
            if (e.type === "SEQUEL" && !excluded.has(e.targetId)) {
              if (allowedFormats.size === 0 || !e.targetFormat || allowedFormats.has(e.targetFormat)) {
                candidateIds.add(e.targetId);
              }
            }
          });
        });

        return fetchMediaByIds(Array.from(candidateIds), !!settings.includeAdult, counters).then(function (mediaMap) {
          var cards = [];
          Object.keys(mediaMap).forEach(function (k) {
            var id = Number(k);
            var m = mediaMap[id];
            if (!matchesCommonFilters(m, allowedFormats, minEps, maxEps, minScore, minYear, maxYear, incSet, excSet)) return;
            var edges = parseRelations(m);
            globalRelations[id] = edges;

            if (formatChoice === "MOVIE") {
              if (hasBadMovieRel(edges)) return;
              var to = m.title || {};
              if (!passesMovieTitleFilter(to.english, to.romaji, true, true)) return;
            }
            if (!isPrequelChainCompleted(id, globalRelations, perUserCompleted, new Set())) return;
            cards.push(buildCard(m, true, validUsers, titleLang));
          });
          return finish(sortCards(cards, sort).slice(0, limit));
        });
      }

      // DISCOVER mode
      var varDefs = ["$fmts: [MediaFormat]", "$page: Int", "$sort: [MediaSort]"];
      var mediaArgs = ["format_in: $fmts", "sort: $sort", "status: FINISHED"];
      var variables = { fmts: formatsArr, sort: [sort] };
      if (!settings.includeAdult) mediaArgs.push("isAdult: false");
      if (maxEps > 0) { varDefs.push("$maxEps: Int"); mediaArgs.push("episodes_lesser: $maxEps"); variables.maxEps = maxEps + 1; }
      if (minEps > 0) { varDefs.push("$minEps: Int"); mediaArgs.push("episodes_greater: $minEps"); variables.minEps = minEps - 1; }
      if (minScore > 0) { varDefs.push("$minScore: Int"); mediaArgs.push("averageScore_greater: $minScore"); variables.minScore = minScore - 1; }
      if (minYear > 0) { varDefs.push("$after: FuzzyDateInt"); mediaArgs.push("startDate_greater: $after"); variables.after = (minYear - 1) * 10000 + 1231; }
      if (maxYear > 0) { varDefs.push("$before: FuzzyDateInt"); mediaArgs.push("startDate_lesser: $before"); variables.before = (maxYear + 1) * 10000 + 101; }
      if (incGenres.length) { varDefs.push("$genreIn: [String]"); mediaArgs.push("genre_in: $genreIn"); variables.genreIn = incGenres; }
      if (excGenres.length) { varDefs.push("$genreNotIn: [String]"); mediaArgs.push("genre_not_in: $genreNotIn"); variables.genreNotIn = excGenres; }

      var query = "query(" + varDefs.join(", ") + ") {\n" +
        "  Page(page: $page, perPage: 50) {\n" +
        "    pageInfo { hasNextPage }\n" +
        "    media(" + mediaArgs.join(", ") + ") {\n" + MEDIA_FIELDS + "\n}\n  }\n}";

      var foundIds = new Set();
      var results = [];
      var maxPages = 15;

      function scanPage(page) {
        if (results.length >= limit || page > maxPages) return Promise.resolve(finish(results));
        variables.page = page;
        return aniListQuery(query, variables, counters).then(function (resp) {
          var pageErr = extractGraphQLError(resp);
          if (pageErr) {
            warnings.push("AniList query error: " + pageErr);
            return finish(results);
          }
          var pageNode = resp && resp.data ? resp.data.Page : null;
          if (!pageNode) return finish(results);
          var list = pageNode.media || [];
          for (var i = 0; i < list.length; i++) {
            if (results.length >= limit) break;
            var m = list[i];
            var id = m.id;
            if (!id || foundIds.has(id) || excluded.has(id) || m.nextAiringEpisode) continue;
            var edges = parseRelations(m);
            globalRelations[id] = edges;

            var hasPrereq = edges.some(function (e) { return e.type === "PREQUEL" || e.type === "PARENT"; });
            var isSeq = false;
            if (formatChoice === "MOVIE") {
              if (hasBadMovieRel(edges)) continue;
              if (hasPrereq) {
                if (!includeSequels) continue;
                if (!isPrequelChainCompleted(id, globalRelations, perUserCompleted, new Set())) continue;
                isSeq = true;
              }
              var to = m.title || {};
              if (!passesMovieTitleFilter(to.english, to.romaji, isSeq, includeSequels)) continue;
            } else if (hasPrereq) {
              if (!includeSequels) continue;
              if (!isPrequelChainCompleted(id, globalRelations, perUserCompleted, new Set())) continue;
              isSeq = true;
            }
            foundIds.add(id);
            results.push(buildCard(m, isSeq, validUsers, titleLang));
          }
          if (!pageNode.pageInfo || !pageNode.pageInfo.hasNextPage) return finish(results);
          return scanPage(page + 1);
        });
      }

      return scanPage(1);
    });
  }

  function handleLocalRequest(method, path, body) {
    var st = loadState();
    if (method === "GET" && path === "/api/state") return Promise.resolve(st);
    if (method === "POST" && path === "/api/settings") {
      if (body.titleLang) st.titleLang = body.titleLang;
      if (body.tagline) st.tagline = body.tagline;
      if (body.settings) st.settings = body.settings;
      saveState(st);
      return Promise.resolve(st);
    }
    if (method === "POST" && path === "/api/presets") {
      var name = String(body.name || "").trim();
      if (!name) return Promise.reject(new Error("Preset name required"));
      st.presets = (st.presets || []).filter(function (p) { return String(p.name || "").toLowerCase() !== name.toLowerCase(); });
      st.presets.push(body);
      saveState(st);
      return Promise.resolve({ presets: st.presets });
    }
    if (method === "DELETE" && path.indexOf("/api/presets") === 0) {
      var mName = path.match(/[?&]name=([^&]+)/);
      var target = mName ? decodeURIComponent(mName[1]) : "";
      st.presets = (st.presets || []).filter(function (p) { return String(p.name || "").toLowerCase() !== target.toLowerCase(); });
      saveState(st);
      return Promise.resolve({ presets: st.presets });
    }
    if (method === "POST" && path === "/api/hidden") {
      var hid = parseInt(body.id, 10) || 0;
      if (hid > 0 && !(st.hidden || []).some(function (h) { return h.id === hid; })) {
        st.hidden.push({ id: hid, title: body.title || "" });
        saveState(st);
      }
      return Promise.resolve({ hidden: st.hidden });
    }
    if (method === "DELETE" && path.indexOf("/api/hidden") === 0) {
      if (path.indexOf("all=1") !== -1) {
        st.hidden = [];
      } else {
        var mId = path.match(/[?&]id=(\d+)/);
        if (mId) {
          var delId = parseInt(mId[1], 10);
          st.hidden = (st.hidden || []).filter(function (h) { return h.id !== delId; });
        }
      }
      saveState(st);
      return Promise.resolve({ hidden: st.hidden });
    }
    if (method === "POST" && path === "/api/cache/clear") {
      clearCache();
      return Promise.resolve({ ok: true });
    }
    if (method === "POST" && path === "/api/search") {
      return search(body);
    }
    return Promise.resolve({ ok: true });
  }

  global.AniGapEngine = {
    request: handleLocalRequest,
    search: search,
    clearCache: clearCache,
    _test: {
      passesMovieTitleFilter: passesMovieTitleFilter,
      isPrequelChainCompleted: isPrequelChainCompleted
    }
  };
})(window);
