// Hachidori for FFXIV WebView2 chrome.* shim and host bridge.
// Runs before Hachidori's unmodified content scripts, loads them dynamically from
// manifest.json, routes runtime RPCs to C# HachidoriWebBridge, plays pronunciation
// audio via Hachidori's own audio-offscreen.js, tracks popup bounding rects for
// transparent overlay hit-testing, injects the themed NPC picture camera button,
// and handles controller/gamepad actions.
// SPDX-License-Identifier: GPL-3.0-or-later
(function () {
  "use strict";

  const ASSET_BASE = "https://hachidori.ffxiv.local/";
  const OVERLAY_BASE = "https://ffxiv-host.local/";
  const HOST_TAG = "hachidori-host";
  const webview = globalThis.chrome?.webview ?? null;
  const postToHost = (payload) => {
    try {
      webview?.postMessage(payload);
    } catch (error) {
      console.error("hachidori-ffxiv: postMessage failed", error);
    }
  };

  // Capture the shadow root attached to <hachidori-host> (or fallback to any custom element
  // inside this dedicated host page if upstream renames the tag) so we can measure popup rects,
  // inject the themed NPC picture action button, and drive controller nav.
  let hachidoriShadow = null;
  let hachidoriHostEl = null;
  let usedFallbackHostTag = false;
  let usedFallbackPopupSelector = false;
  let smokeTestActive = false;
  const nativeAttachShadow = Element.prototype.attachShadow;
  Element.prototype.attachShadow = function (init) {
    const root = nativeAttachShadow.call(this, init);
    const isExpectedHost = this.localName === HOST_TAG;
    const isFallbackHost = !hachidoriShadow && typeof this.localName === "string" && this.localName.includes("-");
    if (isExpectedHost || isFallbackHost) {
      hachidoriHostEl = this;
      hachidoriShadow = root;
      usedFallbackHostTag = !isExpectedHost;
      observeShadow(root);
    }
    return root;
  };

  // Respect plugin AudioVolume on any <audio> playback inside the WebView,
  // and report active playback intervals so game voice recording avoids bleed.
  let audioVolume = 0.8;
  const activeMediaElements = new Set();
  const activeSpeechUtterances = new Set();
  let lastAudioPlayingReported = false;

  function syncAudioPlaybackState() {
    const playing = activeMediaElements.size > 0 || activeSpeechUtterances.size > 0;
    if (playing !== lastAudioPlayingReported) {
      lastAudioPlayingReported = playing;
      postToHost({ kind: "audioPlayback", playing });
    }
  }

  function trackMediaElement(el) {
    if (!el || activeMediaElements.has(el)) return;
    activeMediaElements.add(el);
    syncAudioPlaybackState();
    const stop = () => {
      if (activeMediaElements.delete(el)) syncAudioPlaybackState();
    };
    el.addEventListener("ended", stop, { once: true });
    el.addEventListener("pause", stop, { once: true });
    el.addEventListener("error", stop, { once: true });
    el.addEventListener("emptied", stop, { once: true });
  }

  const nativeMediaPlay = HTMLMediaElement.prototype.play;
  HTMLMediaElement.prototype.play = function (...args) {
    try {
      this.volume = Math.max(0, Math.min(1, audioVolume));
    } catch { /* ignore */ }
    trackMediaElement(this);
    const result = nativeMediaPlay.apply(this, args);
    if (result && typeof result.catch === "function") {
      result.catch(() => {
        if (activeMediaElements.delete(this)) syncAudioPlaybackState();
      });
    }
    return result;
  };

  if (globalThis.speechSynthesis && typeof globalThis.speechSynthesis.speak === "function") {
    const synth = globalThis.speechSynthesis;
    const nativeSpeak = synth.speak.bind(synth);
    const nativeCancel = typeof synth.cancel === "function" ? synth.cancel.bind(synth) : null;
    synth.speak = function (utterance, ...rest) {
      if (utterance) {
        activeSpeechUtterances.add(utterance);
        syncAudioPlaybackState();
        const done = () => {
          if (activeSpeechUtterances.delete(utterance)) syncAudioPlaybackState();
        };
        utterance.addEventListener?.("end", done, { once: true });
        utterance.addEventListener?.("error", done, { once: true });
      }
      return nativeSpeak(utterance, ...rest);
    };
    if (nativeCancel) {
      synth.cancel = function (...args) {
        if (activeSpeechUtterances.size > 0) {
          activeSpeechUtterances.clear();
          syncAudioPlaybackState();
        }
        return nativeCancel(...args);
      };
    }
  }

  let manifest = { manifest_version: 3, name: "Hachidori", version: "0.0.0", content_scripts: [] };
  let storageState = { options: {}, dictionaryState: null, lookupStats: null, wordStatusOverrides: null };
  let npcPicturesAvailable = false;
  let vocabKnownAvailable = false;
  let vocabIgnoreAvailable = false;
  let syncKnownToJiten = false;
  let syncIgnoreToJiten = false;
  let knownWordSet = new Set();
  let ignoredWordSet = new Set();
  let bundleCacheKey = "";
  let readerApi = null;
  let audioService = null;
  let audioServicePromise = null;
  let booted = false;

  const pendingRpc = new Map();
  let nextRpcId = 1;
  const messageListeners = new Set();
  const storageListeners = new Set();

  function dispatchListeners(listeners, ...args) {
    for (const listener of [...listeners]) {
      try {
        listener(...args);
      } catch (error) {
        console.warn("hachidori-ffxiv: listener error", error);
      }
    }
  }

  function callHostRpc(message) {
    return new Promise((resolve, reject) => {
      const id = nextRpcId++;
      pendingRpc.set(id, { resolve, reject, type: message?.type });
      postToHost({ kind: "rpc", id, message });
    });
  }

  function settle(promise, callback) {
    if (typeof callback !== "function") return promise;
    promise.then(
      (value) => { callback(value); },
      (error) => {
        runtime.lastError = { message: error?.message || String(error) };
        try {
          callback();
        } finally {
          runtime.lastError = undefined;
        }
      },
    );
    return undefined;
  }

  async function ensureAudioService() {
    if (audioService) return audioService;
    if (!audioServicePromise) {
      audioServicePromise = import(`${ASSET_BASE}audio-offscreen.js`)
        .then((mod) => {
          audioService = mod.createAudioService(window);
          return audioService;
        })
        .catch((error) => {
          audioServicePromise = null;
          throw error;
        });
    }
    return audioServicePromise;
  }

  function currentAudioSources() {
    const opts = globalThis.HDReaderOptions?.normaliseOptions?.(storageState.options) ?? storageState.options ?? {};
    return Array.isArray(opts.audioSources) ? opts.audioSources : [];
  }

  async function handleAudioMessage(message) {
    const type = message.type;
    const requestId = message.requestId;
    try {
      const service = await ensureAudioService();
      const enriched = {
        ...message,
        owner: message.owner ?? "ffxiv-host",
        sources: Array.isArray(message.sources) ? message.sources : currentAudioSources(),
        language: message.language ?? "ja",
      };
      const result = await service(enriched);
      return { ok: true, type: `${type}_result`, requestId, ...result };
    } catch (error) {
      return { ok: false, type: `${type}_result`, requestId, error: error?.message || String(error) };
    }
  }

  function runPageUserScripts() {
    // Arbitrary page-world JavaScript execution is disabled inside the privileged FFXIV WebView2 host.
  }

  function syntheticSmokeRpcReply(message) {
    const type = message?.type;
    const requestId = message?.requestId;
    if (type === "hd_lookup") {
      return {
        ok: true,
        type: "hd_lookup_result",
        requestId,
        generation: 1,
        dictionaryCount: 1,
        results: [{
          matched: "テスト",
          deinflected: "テスト",
          trace: [],
          preprocessorSteps: 0,
          term: {
            expression: "テスト",
            reading: "てすと",
            rules: "n",
            score: 100,
            furigana: [{ text: "テスト", reading: "てすと" }],
            glossaries: [
              { dictionary: "SmokeTest", glossary: "[\"test\"]", definitionTags: "n", termTags: "", tags: [] },
            ],
            frequencies: [],
            pitches: [],
          },
        }],
      };
    }
    if (type === "hd_styles") return { ok: true, requestId, generation: 1, styles: [] };
    if (type === "hd_anki_status") return { ok: true, requestId, available: false, configKey: "" };
    if (type === "hd_anki_preflight" || type === "hd_anki_view") {
      return { ok: true, requestId, state: "unavailable", canAdd: false, screenshot: false, noteIds: [] };
    }
    if (type === "hd_lookup_stats_read" || type === "hd_lookup_stats_record") {
      return { ok: true, requestId, descriptor: { generation: "smoke", revision: 1 }, statistics: { term: "テスト", reading: "てすと", lookupCount: 1 } };
    }
    return { ok: true, requestId };
  }

  async function handleSendMessage(message) {
    if (!message || typeof message !== "object") {
      return { ok: false, error: "empty message" };
    }
    if (smokeTestActive) {
      return syntheticSmokeRpcReply(message);
    }
    const { target, type, requestId } = message;

    if (target === "hachidori-audio-events" && type === "hd_audio_playing") {
      dispatchListeners(messageListeners, message, { id: runtime.id }, () => {});
      return { ok: true };
    }

    if (target === "hachidori-audio-ui") {
      return { ok: true };
    }

    if (target === "hachidori-audio") {
      return handleAudioMessage(message);
    }

    if (target === "hachidori-page-zoom" && type === "hd_page_zoom") {
      return { ok: true, type: "hd_page_zoom_result", requestId, zoomFactor: 1 };
    }

    if (target === "hachidori-page-user-scripts" && type === "hd_user_scripts_run") {
      runPageUserScripts();
      return { ok: true, type: "hd_user_scripts_run_result", requestId };
    }

    if (type === "hd_open_external") {
      postToHost({ kind: "openExternal", url: message.url || "" });
      return { ok: true, type: "hd_open_external_result", requestId };
    }

    if (type === "hd_open_settings") {
      postToHost({ kind: "openSettings", section: message.section || "" });
      return { ok: true, type: "hd_open_settings_result", requestId };
    }

    return callHostRpc(message);
  }

  function readStorage(keys) {
    if (keys == null) return { ...storageState };
    if (typeof keys === "string") {
      return Object.hasOwn(storageState, keys) ? { [keys]: storageState[keys] } : {};
    }
    if (Array.isArray(keys)) {
      const out = {};
      for (const key of keys) {
        if (Object.hasOwn(storageState, key)) out[key] = storageState[key];
      }
      return out;
    }
    if (typeof keys === "object") {
      const out = {};
      for (const [key, fallback] of Object.entries(keys)) {
        out[key] = Object.hasOwn(storageState, key) && storageState[key] !== undefined ? storageState[key] : fallback;
      }
      return out;
    }
    return {};
  }

  const eventApi = (listeners) => ({
    addListener(listener) { listeners.add(listener); },
    removeListener(listener) { listeners.delete(listener); },
    hasListener(listener) { return listeners.has(listener); },
  });

  const runtime = {
    lastError: undefined,
    id: "hachidori-ffxiv-host",
    getURL(path) {
      const clean = String(path ?? "").replace(/^\/+/u, "");
      if (clean === "startup.html") return `${OVERLAY_BASE}host.html`;
      if (clean === "overlay-mode.js") return `${OVERLAY_BASE}overlay-mode.js`;
      return new URL(clean, ASSET_BASE).href;
    },
    getManifest() {
      return manifest;
    },
    sendMessage(message, callback) {
      return settle(handleSendMessage(message), callback);
    },
    onMessage: eventApi(messageListeners),
  };

  globalThis.chrome = {
    ...(globalThis.chrome ?? {}),
    runtime,
    storage: {
      local: {
        get(keys, callback) {
          return settle(Promise.resolve(readStorage(keys)), callback);
        },
      },
      onChanged: eventApi(storageListeners),
    },
    tabs: {
      create(info) {
        if (info?.url) postToHost({ kind: "openExternal", url: info.url });
        return Promise.resolve({});
      },
    },
    dom: {
      openOrClosedShadowRoot(el) {
        return el === hachidoriHostEl ? hachidoriShadow : el?.shadowRoot ?? null;
      },
    },
  };

  // ------------------------------------------------------------------ Shadow DOM tracking (rects + NPC camera)

  const DEFINITION_TEXT_SELECTOR = ".gsm-hoshidicts-glossary-content, .gsm-hoshidicts-compact-definition-summary";
  const SCROLLER_SELECTOR = ".gsm-hoshidicts-scroll, .jl-scroll, .nazeka-scroll, .plain-scroll, .crystal-scroll, .gsm-hoshidicts-content";

  let rectsFrame = 0;
  let rectsTimer = 0;
  let lastRectsJson = "";
  let lastVisibleCount = 0;
  let lastPopupTextsJson = "";
  let controllerMode = false;
  let controllerCursorOverlay = null;
  const observedScrollers = new WeakSet();
  const observedPopups = new WeakSet();
  let shadowObserver = null;
  let shadowResizeObserver = null;
  let lastReportedMatch = "";

  function visiblePopups() {
    if (!hachidoriShadow) return [];
    const nodes = hachidoriShadow.querySelectorAll(".gsm-hoshidicts-popup, [data-hachidori-role='popup']");
    if (nodes.length > 0) {
      const primary = [];
      for (let i = 0; i < nodes.length; i++) {
        if (!nodes[i].hidden) primary.push(nodes[i]);
      }
      if (primary.length > 0) {
        usedFallbackPopupSelector = false;
        return primary;
      }
      // Known popup elements exist and are all hidden — no need for expensive getComputedStyle fallback.
      usedFallbackPopupSelector = false;
      return primary;
    }
    // Structural fallback if upstream renames .gsm-hoshidicts-popup: detect visible dialog/card containers
    // inside the dedicated shadow root so hit-testing and mouse input stay functional.
    const candidates = hachidoriShadow.querySelectorAll("[role='dialog'], :scope > div, :scope > section, :scope > aside");
    const structural = [];
    for (const el of candidates) {
      if (el.hidden) continue;
      if (el.matches(".gsm-hoshidicts-image-hover-preview, .gsm-hoshidicts-audio-menu")) continue;
      const st = window.getComputedStyle(el);
      if (st.display === "none" || st.visibility === "hidden" || Number(st.opacity) === 0) continue;
      const r = el.getBoundingClientRect();
      if (r.width >= 40 && r.height >= 20) structural.push(el);
    }
    if (structural.length > 0) {
      usedFallbackPopupSelector = true;
    }
    return structural;
  }

  function computeRects(popups = visiblePopups()) {
    const rects = [];
    const layerRects = [];
    const dpr = window.devicePixelRatio || 1;
    const isCrystal = hachidoriHostEl?.dataset?.hoshidictsRenderer === "crystal";
    for (const el of popups) {
      const r = el.getBoundingClientRect();
      if (r.width <= 0 || r.height <= 0) continue;
      layerRects.push({
        left: Math.floor(r.left * dpr),
        top: Math.floor(r.top * dpr),
        right: Math.ceil(r.right * dpr),
        bottom: Math.ceil(r.bottom * dpr),
      });
      // Include protruding shadow / Crystal top crest so hover and paint aren't clipped.
      const padTop = isCrystal ? 26 : 8;
      const padSide = 8;
      rects.push({
        left: Math.floor((r.left - padSide) * dpr),
        top: Math.floor((r.top - padTop) * dpr),
        right: Math.ceil((r.right + padSide) * dpr),
        bottom: Math.ceil((r.bottom + padSide) * dpr),
      });
    }
    if (hachidoriShadow) {
      for (const extra of hachidoriShadow.querySelectorAll(".gsm-hoshidicts-image-hover-preview, .gsm-hoshidicts-audio-menu")) {
        if (extra.hidden) continue;
        const style = window.getComputedStyle(extra);
        if (style.display === "none" || style.visibility === "hidden") continue;
        const r = extra.getBoundingClientRect();
        if (r.width <= 0 || r.height <= 0) continue;
        rects.push({
          left: Math.floor((r.left - 4) * dpr),
          top: Math.floor((r.top - 4) * dpr),
          right: Math.ceil((r.right + 4) * dpr),
          bottom: Math.ceil((r.bottom + 4) * dpr),
        });
      }
    }
    return { rects, layerRects, visibleCount: popups.length };
  }

  function ensureScrollerListeners(popups) {
    if (!controllerMode) return;
    for (const popup of popups) {
      const scroller = popup.querySelector(SCROLLER_SELECTOR) ?? popup;
      if (!observedScrollers.has(scroller)) {
        observedScrollers.add(scroller);
        scroller.addEventListener("scroll", () => {
          if (controllerMode) scheduleRectsSync();
        }, { passive: true });
      }
    }
  }

  function isSkippedDefinitionNode(node, rootEl) {
    let cur = node.parentElement;
    while (cur && cur !== rootEl) {
      const tag = cur.localName;
      if (tag === "rt" || tag === "rp" || tag === "script" || tag === "style" || cur.hidden) return true;
      const st = window.getComputedStyle(cur);
      if (st.display === "none" || st.visibility === "hidden") return true;
      cur = cur.parentElement;
    }
    return false;
  }

  function extractPopupBlocks(popup) {
    const blocks = [];
    const pr = popup.getBoundingClientRect();
    if (pr.width <= 0 || pr.height <= 0) return blocks;
    const dpr = window.devicePixelRatio || 1;
    const visTop = pr.top - 240;
    const visBottom = pr.bottom + 240;
    const containers = popup.querySelectorAll(DEFINITION_TEXT_SELECTOR);
    const range = document.createRange();

    for (const container of containers) {
      const parentMatch = container.parentElement?.closest(DEFINITION_TEXT_SELECTOR);
      if (parentMatch && popup.contains(parentMatch)) continue;

      let text = "";
      const cells = [];
      const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT);
      let node;
      while ((node = walker.nextNode())) {
        const val = node.nodeValue;
        if (!val) continue;
        if (isSkippedDefinitionNode(node, container)) continue;

        const baseOffset = text.length;
        text += val;

        range.selectNodeContents(node);
        const nr = range.getBoundingClientRect();
        if (nr.width <= 0 && nr.height <= 0) continue;
        if (nr.bottom < visTop || nr.top > visBottom) continue;

        for (let i = 0; i < val.length;) {
          const cp = val.codePointAt(i);
          const step = cp > 0xffff ? 2 : 1;
          const ch = val.slice(i, i + step);
          if (!/^\s$/u.test(ch)) {
            range.setStart(node, i);
            range.setEnd(node, i + step);
            const rects = range.getClientRects();
            if (rects.length > 0) {
              const r = rects[0];
              if (r.width > 0 && r.height > 0 && r.bottom >= visTop && r.top <= visBottom) {
                cells.push([
                  baseOffset + i,
                  Math.round(r.left * dpr),
                  Math.round(r.top * dpr),
                  Math.round(r.right * dpr),
                  Math.round(r.bottom * dpr),
                ]);
              }
            }
          }
          i += step;
        }
      }

      if (text.trim().length > 0 && cells.length > 0) {
        blocks.push({ text, cells });
      }
    }
    return blocks;
  }

  function syncPopupTexts(force = false, popups = null) {
    if (!controllerMode) {
      if (lastPopupTextsJson !== "") {
        lastPopupTextsJson = "";
        postToHost({ kind: "popupTexts", layers: [] });
      }
      return;
    }
    const list = popups ?? visiblePopups();
    ensureScrollerListeners(list);
    const layers = list.map((popup, depth) => ({
      depth,
      blocks: extractPopupBlocks(popup),
    }));
    const json = JSON.stringify(layers);
    if (force || json !== lastPopupTextsJson) {
      lastPopupTextsJson = json;
      postToHost({ kind: "popupTexts", layers });
    }
  }

  function clearControllerCursor() {
    if (controllerCursorOverlay) {
      controllerCursorOverlay.replaceChildren();
      controllerCursorOverlay.hidden = true;
    }
  }

  function setControllerCursor(rectsPx, colorCss) {
    if (!Array.isArray(rectsPx) || rectsPx.length === 0) {
      clearControllerCursor();
      return;
    }
    if (!controllerCursorOverlay) {
      controllerCursorOverlay = document.createElement("div");
      controllerCursorOverlay.id = "ffxiv-controller-cursor";
      controllerCursorOverlay.style.cssText = "position:fixed;inset:0;pointer-events:none;z-index:2147483647;";
      document.body.appendChild(controllerCursorOverlay);
    }
    const dpr = window.devicePixelRatio || 1;
    const color = typeof colorCss === "string" && colorCss.length > 0 ? colorCss : "#a89ce4";
    controllerCursorOverlay.replaceChildren();
    for (const r of rectsPx) {
      const left = (Number(r.left) || 0) / dpr;
      const top = (Number(r.top) || 0) / dpr;
      const right = (Number(r.right) || 0) / dpr;
      const bottom = (Number(r.bottom) || 0) / dpr;
      const width = Math.max(4, right - left);
      const height = Math.max(2, Math.round((bottom - top) / 10));
      const bar = document.createElement("div");
      bar.style.cssText = `position:fixed;left:${left}px;top:${bottom + 1}px;width:${width}px;height:${height}px;background:${color};border-radius:1px;box-shadow:0 0 3px rgba(0,0,0,0.65);pointer-events:none;`;
      controllerCursorOverlay.appendChild(bar);
    }
    controllerCursorOverlay.hidden = false;
  }

  function scanPopupPoint(depth, xPx, yPx) {
    const popups = visiblePopups();
    const popup = popups[depth];
    if (!popup || !hachidoriShadow) return;
    const dpr = window.devicePixelRatio || 1;
    const clientX = (Number(xPx) || 0) / dpr;
    const clientY = (Number(yPx) || 0) / dpr;
    const target = hachidoriShadow.elementFromPoint?.(clientX, clientY) ?? popup;
    const dispatchTarget = popup.contains(target) ? target : popup;
    const opts = globalThis.HDReaderOptions?.normaliseOptions?.(storageState.options) ?? storageState.options ?? {};

    if (opts.definitionLookupMode === "click") {
      dispatchTarget.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, composed: true, button: 0, buttons: 1, clientX, clientY }));
      dispatchTarget.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, composed: true, button: 0, buttons: 0, clientX, clientY }));
      dispatchTarget.dispatchEvent(new MouseEvent("click", { bubbles: true, composed: true, button: 0, buttons: 0, clientX, clientY }));
    } else {
      const init = { bubbles: true, composed: true, clientX, clientY };
      if (opts.definitionLookupMode === "activation") {
        const key = String(opts.activationKey || "shift").toLowerCase();
        if (key === "ctrl" || key === "control") init.ctrlKey = true;
        else if (key === "alt") init.altKey = true;
        else if (key === "meta") init.metaKey = true;
        else if (key === "middle") init.buttons = 4;
        else if (key === "mouse4" || key === "back") init.buttons = 8;
        else if (key === "mouse5" || key === "forward") init.buttons = 16;
        else init.shiftKey = true;
      }
      dispatchTarget.dispatchEvent(new MouseEvent("mousemove", init));
    }
    scheduleRectsSync();
  }

  function flushRectsSync() {
    if (rectsFrame) {
      window.cancelAnimationFrame(rectsFrame);
      rectsFrame = 0;
    }
    if (rectsTimer) {
      window.clearTimeout(rectsTimer);
      rectsTimer = 0;
    }
    if (smokeTestActive) return;
    const popups = visiblePopups();
    if (popups.length > 0) {
      if (shadowResizeObserver) {
        for (const el of popups) {
          if (!observedPopups.has(el)) {
            observedPopups.add(el);
            shadowResizeObserver.observe(el);
          }
        }
      }
      injectCustomActionButtons();
    }
    const state = computeRects(popups);
    lastVisibleCount = state.visibleCount;
    const json = JSON.stringify(state);
    if (json !== lastRectsJson) {
      lastRectsJson = json;
      postToHost({ kind: "rects", rects: state.rects, layerRects: state.layerRects, visibleCount: state.visibleCount });
    }
    reportMatchedText(popups);
    if (controllerMode) {
      syncPopupTexts(false, popups);
    }
  }

  function scheduleRectsSync() {
    if (!rectsFrame) rectsFrame = window.requestAnimationFrame(flushRectsSync);
    // Safety fallback in case Chromium skips rAF while the overlay HWND is SW_HIDE; use a tighter window for 0 -> 1 first-popup transitions.
    if (!rectsTimer) rectsTimer = window.setTimeout(flushRectsSync, lastVisibleCount === 0 ? 8 : 16);
  }

  function reportMatchedText(popups = visiblePopups()) {
    // Report the root popup's first expression / matched text length so FFXIV highlights the word.
    const rootPopup = popups[0];
    if (!rootPopup) {
      if (lastReportedMatch !== "") {
        lastReportedMatch = "";
        postToHost({ kind: "match", length: 0, expression: "", reading: "" });
      }
      return;
    }
    const exprEl = rootPopup.querySelector(".gsm-hoshidicts-expression, .jl-spelling, .nazeka-word, .crystal-spelling");
    const readEl = rootPopup.querySelector(".gsm-hoshidicts-reading, .jl-reading, .nazeka-reading, .crystal-reading");
    const expression = extractBaseText(exprEl);
    const reading = (readEl?.textContent || "").trim();
    const key = `${expression}\u0001${reading}`;
    if (key !== lastReportedMatch) {
      lastReportedMatch = key;
      postToHost({ kind: "match", length: currentMatchLength || expression.length, expression, reading });
    }
  }

  function extractBaseText(el) {
    if (!el) return "";
    // Fast path when headword contains no <rt>/<rp> ruby annotations (avoids cloning DOM subtree).
    if (!el.querySelector("rt, rp")) return (el.textContent || "").trim();
    const clone = el.cloneNode(true);
    for (const rt of clone.querySelectorAll("rt, rp")) rt.remove();
    return (clone.textContent || "").trim();
  }

  function createCameraIconSvg() {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 20 20");
    svg.setAttribute("width", "16");
    svg.setAttribute("height", "16");
    svg.setAttribute("fill", "none");
    svg.setAttribute("stroke", "currentColor");
    svg.setAttribute("stroke-width", "1.6");
    svg.setAttribute("stroke-linecap", "round");
    svg.setAttribute("stroke-linejoin", "round");
    svg.setAttribute("aria-hidden", "true");
    svg.style.display = "block";
    const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
    path.setAttribute("d", "M3.5 6.5h2.2l1.2-2h6.2l1.2 2h2.2a1.5 1.5 0 0 1 1.5 1.5v7a1.5 1.5 0 0 1-1.5 1.5h-13A1.5 1.5 0 0 1 2 15V8a1.5 1.5 0 0 1 1.5-1.5Z");
    const circle = document.createElementNS("http://www.w3.org/2000/svg", "circle");
    circle.setAttribute("cx", "10");
    circle.setAttribute("cy", "11");
    circle.setAttribute("r", "2.8");
    svg.append(path, circle);
    return svg;
  }

  function setWordSet(words) {
    return new Set(Array.isArray(words) ? words.map((w) => String(w ?? "").trim()).filter(Boolean) : []);
  }

  function createKnownIconSvg() {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 20 20");
    svg.setAttribute("width", "16");
    svg.setAttribute("height", "16");
    svg.setAttribute("fill", "none");
    svg.setAttribute("stroke", "currentColor");
    svg.setAttribute("stroke-width", "1.6");
    svg.setAttribute("stroke-linecap", "round");
    svg.setAttribute("stroke-linejoin", "round");
    svg.setAttribute("aria-hidden", "true");
    svg.style.display = "block";
    const circle = document.createElementNS("http://www.w3.org/2000/svg", "circle");
    circle.setAttribute("cx", "10");
    circle.setAttribute("cy", "10");
    circle.setAttribute("r", "6.5");
    const check = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
    check.setAttribute("points", "6.8,10.2 9.1,12.5 13.4,7.8");
    svg.append(circle, check);
    return svg;
  }

  function createIgnoreIconSvg() {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 20 20");
    svg.setAttribute("width", "16");
    svg.setAttribute("height", "16");
    svg.setAttribute("fill", "none");
    svg.setAttribute("stroke", "currentColor");
    svg.setAttribute("stroke-width", "1.6");
    svg.setAttribute("stroke-linecap", "round");
    svg.setAttribute("stroke-linejoin", "round");
    svg.setAttribute("aria-hidden", "true");
    svg.style.display = "block";
    const circle = document.createElementNS("http://www.w3.org/2000/svg", "circle");
    circle.setAttribute("cx", "10");
    circle.setAttribute("cy", "10");
    circle.setAttribute("r", "6.5");
    const slash = document.createElementNS("http://www.w3.org/2000/svg", "line");
    slash.setAttribute("x1", "5.4");
    slash.setAttribute("y1", "5.4");
    slash.setAttribute("x2", "14.6");
    slash.setAttribute("y2", "14.6");
    svg.append(circle, slash);
    return svg;
  }

  function updateKnownButtonVisual(btn, expression) {
    const known = knownWordSet.has(expression);
    if (known) {
      btn.dataset.known = "true";
      btn.style.opacity = "0.45";
      btn.title = syncKnownToJiten
        ? "Marked as known on FFXIV & Jiten.moe (click to undo)"
        : "Marked as known (click to undo)";
    } else {
      delete btn.dataset.known;
      btn.style.opacity = "";
      btn.title = syncKnownToJiten
        ? "Mark word as known (also syncs to Jiten.moe)"
        : "Mark word as known in highlighting";
    }
    btn.setAttribute("aria-label", btn.title);
    btn.setAttribute("aria-pressed", known ? "true" : "false");
  }

  function updateIgnoreButtonVisual(btn, expression) {
    const ignored = ignoredWordSet.has(expression);
    if (ignored) {
      btn.dataset.ignored = "true";
      btn.style.opacity = "0.45";
      btn.title = syncIgnoreToJiten
        ? "Ignored for highlighting & Jiten.moe (click to un-ignore)"
        : "Ignored for highlighting (click to un-ignore)";
    } else {
      delete btn.dataset.ignored;
      btn.style.opacity = "";
      btn.title = syncIgnoreToJiten
        ? "Ignore word in highlighting & blacklist on Jiten.moe"
        : "Ignore word in highlighting";
    }
    btn.setAttribute("aria-label", btn.title);
    btn.setAttribute("aria-pressed", ignored ? "true" : "false");
  }

  function extractEntryTerm(entry, popup) {
    if (!entry || entry.querySelector(".gsm-hoshidicts-kanji-back")) return null;
    const exprEl = entry.querySelector(".gsm-hoshidicts-expression, .jl-spelling, .nazeka-word, .crystal-spelling")
      ?? popup?.querySelector(".gsm-hoshidicts-expression, .jl-spelling, .nazeka-word, .crystal-spelling");
    const readEl = entry.querySelector(".gsm-hoshidicts-reading, .jl-reading, .nazeka-reading, .crystal-reading")
      ?? popup?.querySelector(".gsm-hoshidicts-reading, .jl-reading, .nazeka-reading, .crystal-reading");
    const expression = extractBaseText(exprEl);
    if (!expression) return null;
    return { expression, reading: (readEl?.textContent || "").trim() };
  }

  function applyLocalVocabToggle(action, expression, reading) {
    if (!expression) return;
    if (action === "markKnown") {
      if (knownWordSet.has(expression)) knownWordSet.delete(expression);
      else { knownWordSet.add(expression); ignoredWordSet.delete(expression); }
      postToHost({ kind: "markKnown", expression, reading });
    } else {
      if (ignoredWordSet.has(expression)) ignoredWordSet.delete(expression);
      else { ignoredWordSet.add(expression); knownWordSet.delete(expression); }
      postToHost({ kind: "ignoreWord", expression, reading });
    }
    injectCustomActionButtons();
  }

  function triggerSelectedVocabAction(action) {
    const popups = visiblePopups();
    const popup = popups[popups.length - 1];
    if (!popup) return;
    const scroller = popup.querySelector(SCROLLER_SELECTOR) ?? popup;
    const scrollerTop = scroller.getBoundingClientRect().top;
    const candidates = [...popup.querySelectorAll(".gsm-hoshidicts-entry, .jl-entry, .crystal-result, .crystal-block")]
      .filter((el) => !el.hidden && !el.querySelector(".gsm-hoshidicts-kanji-back"));
    let target = candidates.find((el) => el.matches("[data-selected='true'], .is-selected, .active")) ?? null;
    if (!target && candidates.length > 0) {
      target = candidates.find((el) => {
        const r = el.getBoundingClientRect();
        return r.height > 0 && r.bottom > scrollerTop + 4;
      }) ?? candidates[0];
    }
    const term = extractEntryTerm(target ?? popup, popup);
    if (term) applyLocalVocabToggle(action, term.expression, term.reading);
  }

  function injectCustomActionButtons() {
    if (!hachidoriShadow) return;
    const actionBars = hachidoriShadow.querySelectorAll(".gsm-hoshidicts-entry-actions");
    for (const bar of actionBars) {
      // Skip nested .gsm-hoshidicts-entry-actions containers (render/popup.js nests a child row).
      if (bar.parentElement?.closest(".gsm-hoshidicts-entry-actions")) continue;
      const existingCam = bar.querySelector(".ffxiv-npc-camera-btn");
      const existingKnown = bar.querySelector(".ffxiv-known-word-btn");
      const existingIgn = bar.querySelector(".ffxiv-ignore-word-btn");
      if (!npcPicturesAvailable && existingCam) existingCam.remove();
      if (!vocabKnownAvailable && existingKnown) existingKnown.remove();
      if (!vocabIgnoreAvailable && existingIgn) existingIgn.remove();
      if (!npcPicturesAvailable && !vocabKnownAvailable && !vocabIgnoreAvailable) continue;

      // Avoid adding term action buttons inside kanji view (no term expression/reading pair).
      const entry = bar.closest(".gsm-hoshidicts-entry, .jl-entry, .crystal-result, .crystal-block, .gsm-hoshidicts-popup");
      const term = extractEntryTerm(entry, bar.closest(".gsm-hoshidicts-popup"));
      if (!term) continue;
      const { expression, reading } = term;

      if (npcPicturesAvailable && !existingCam) {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "gsm-hoshidicts-text-action-button ffxiv-npc-camera-btn";
        btn.title = "Attach an NPC picture in Hachidori (FFXIV)";
        btn.setAttribute("aria-label", btn.title);
        btn.style.display = "inline-flex";
        btn.style.alignItems = "center";
        btn.style.justifyContent = "center";
        btn.append(createCameraIconSvg());
        btn.addEventListener("click", (e) => {
          e.preventDefault();
          e.stopPropagation();
          postToHost({ kind: "npcCapture", expression, reading });
        });
        bar.append(btn);
      }

      if (vocabKnownAvailable) {
        if (existingKnown) {
          existingKnown.dataset.expression = expression;
          existingKnown.dataset.reading = reading;
          updateKnownButtonVisual(existingKnown, expression);
        } else {
          const btn = document.createElement("button");
          btn.type = "button";
          btn.className = "gsm-hoshidicts-text-action-button ffxiv-known-word-btn";
          btn.dataset.expression = expression;
          btn.dataset.reading = reading;
          btn.style.display = "inline-flex";
          btn.style.alignItems = "center";
          btn.style.justifyContent = "center";
          btn.append(createKnownIconSvg());
          updateKnownButtonVisual(btn, expression);
          btn.addEventListener("click", (e) => {
            e.preventDefault();
            e.stopPropagation();
            applyLocalVocabToggle("markKnown", btn.dataset.expression || expression, btn.dataset.reading || reading);
          });
          bar.append(btn);
        }
      }

      if (vocabIgnoreAvailable) {
        if (existingIgn) {
          existingIgn.dataset.expression = expression;
          existingIgn.dataset.reading = reading;
          updateIgnoreButtonVisual(existingIgn, expression);
        } else {
          const btn = document.createElement("button");
          btn.type = "button";
          btn.className = "gsm-hoshidicts-text-action-button ffxiv-ignore-word-btn";
          btn.dataset.expression = expression;
          btn.dataset.reading = reading;
          btn.style.display = "inline-flex";
          btn.style.alignItems = "center";
          btn.style.justifyContent = "center";
          btn.append(createIgnoreIconSvg());
          updateIgnoreButtonVisual(btn, expression);
          btn.addEventListener("click", (e) => {
            e.preventDefault();
            e.stopPropagation();
            applyLocalVocabToggle("ignoreWord", btn.dataset.expression || expression, btn.dataset.reading || reading);
          });
          bar.append(btn);
        }
      }
    }
  }

  // ------------------------------------------------------------------ Optimistic mining button

  const MINE_BUTTON_SELECTOR = ".gsm-hoshidicts-mine-button, .gsm-hoshidicts-custom-anki-button";
  const CHECKED_MINE_STATES = new Set(["ready", "overwrite", "add-duplicate"]);
  let mineButtonObserver = null;

  function mineFeedback(button) {
    for (let row = button.closest(".gsm-hoshidicts-entry-actions"); row; row = row.parentElement?.closest(".gsm-hoshidicts-entry-actions")) {
      if (row.nextElementSibling?.matches(".gsm-hoshidicts-mining-feedback")) return row.nextElementSibling;
    }
    return null;
  }

  // Anki was already asked whether this note can be added, so show the card as saved on the click
  // and let the write finish behind it. Only the look changes: Hachidori keeps the real state, and
  // whatever it sets next (saved, duplicate or error) replaces this one.
  function showOptimisticMine(button) {
    button.dataset.ffxivOptimistic = "true";
    button.title = "Saved — finishing in Anki";
    button.setAttribute("aria-label", button.title);
    button.setAttribute("aria-busy", "false");
    const icon = button.querySelector(".hd-icon");
    if (icon) icon.dataset.icon = "book-search";
    const feedback = mineFeedback(button);
    if (feedback) feedback.dataset.ffxivOptimistic = "true";
  }

  function clearOptimisticMine(button) {
    delete button.dataset.ffxivOptimistic;
    const feedback = mineFeedback(button);
    if (feedback && !feedback.previousElementSibling?.querySelector("[data-ffxiv-optimistic]")) {
      delete feedback.dataset.ffxivOptimistic;
    }
  }

  function observeMineButtons(root) {
    mineButtonObserver?.disconnect();
    // Observer callbacks run before the next paint, so the working state is never drawn.
    mineButtonObserver = new MutationObserver((records) => {
      for (const { target, oldValue } of records) {
        if (!target.matches?.(MINE_BUTTON_SELECTOR)) continue;
        if (target.dataset.state !== "mining") {
          if (target.dataset.ffxivOptimistic) clearOptimisticMine(target);
        } else if (CHECKED_MINE_STATES.has(oldValue)) {
          showOptimisticMine(target);
        }
      }
    });
    mineButtonObserver.observe(root, { subtree: true, attributes: true, attributeOldValue: true, attributeFilter: ["data-state"] });
    const style = document.createElement("style");
    style.textContent = `
      [data-ffxiv-optimistic]:is(${MINE_BUTTON_SELECTOR}) { opacity: 1 !important; }
      [data-ffxiv-optimistic]:is(${MINE_BUTTON_SELECTOR}) .hd-icon { animation: none !important; }
      .gsm-hoshidicts-custom-anki-button[data-ffxiv-optimistic]::before { display: none !important; }
      .gsm-hoshidicts-mining-feedback[data-ffxiv-optimistic] { display: none !important; }
    `;
    root.append(style);
  }

  function observeShadow(root) {
    observeMineButtons(root);
    shadowObserver?.disconnect();
    shadowResizeObserver?.disconnect();
    shadowObserver = new MutationObserver(() => {
      if (!smokeTestActive) {
        scheduleRectsSync();
      }
    });
    shadowObserver.observe(root, { childList: true, subtree: true, attributes: true, attributeFilter: ["hidden", "style", "class", "data-hoshidicts-renderer"] });
    if (typeof ResizeObserver === "function") {
      shadowResizeObserver = new ResizeObserver(() => scheduleRectsSync());
    }
    window.addEventListener("hachidori-popup-shown", scheduleRectsSync);
    window.addEventListener("hachidori-popup-hidden", scheduleRectsSync);
  }

  // Track latest lookup match length returned from hd_lookup.
  let currentMatchLength = 0;

  // ------------------------------------------------------------------ Host commands from C#

  function applySnapshot(nextSnapshot, notifyChanged) {
    if (!nextSnapshot || typeof nextSnapshot !== "object") return;
    const changes = {};
    const keys = new Set([...Object.keys(storageState), ...Object.keys(nextSnapshot)]);
    for (const key of keys) {
      const oldValue = storageState[key];
      const newValue = nextSnapshot[key];
      const oldJson = JSON.stringify(oldValue);
      const newJson = JSON.stringify(newValue);
      if (oldJson !== newJson) {
        changes[key] = { oldValue, newValue };
        if (newValue === undefined) delete storageState[key];
        else storageState[key] = newValue;
      }
    }
    if (notifyChanged && Object.keys(changes).length > 0) {
      dispatchListeners(storageListeners, changes, "local");
      scheduleRectsSync();
    }
  }

  function showLookup(payload) {
    if (!readerApi || !payload) return;
    const sentence = String(payload.sentence ?? "");
    const charIndex = Math.max(0, Math.min(sentence.length, Number(payload.charIndex) || 0));
    const rect = payload.anchorRect ?? { left: 100, top: 100, width: 16, height: 20 };
    const dpr = window.devicePixelRatio || 1;
    if (payload.documentTitle) document.title = String(payload.documentTitle);

    const anchorEl = document.getElementById("ffxiv-anchor");
    const beforeEl = document.getElementById("ffxiv-before");
    const targetEl = document.getElementById("ffxiv-target");
    if (!anchorEl || !beforeEl || !targetEl) return;

    const beforeText = sentence.slice(0, charIndex);
    const targetText = sentence.slice(charIndex);
    if (!targetText) return;

    beforeEl.textContent = beforeText;
    targetEl.textContent = targetText;
    const cssLeft = (rect.left || 0) / dpr;
    const cssTop = (rect.top || 0) / dpr;
    const cssWidth = Math.max(8, (rect.width || 16) / dpr);
    const cssHeight = Math.max(12, (rect.height || 20) / dpr);
    anchorEl.style.left = `${cssLeft}px`;
    anchorEl.style.top = `${cssTop}px`;
    targetEl.style.minWidth = `${cssWidth}px`;
    targetEl.style.height = `${cssHeight}px`;
    targetEl.style.fontSize = `${cssHeight}px`;

    const textNode = targetEl.firstChild;
    if (!textNode) return;

    const sel = window.getSelection();
    if (!sel) return;
    const range = document.createRange();
    const firstStep = textNode.data.codePointAt(0) > 0xffff ? 2 : 1;
    const selectLen = Math.min(textNode.length, Math.max(firstStep, Number(payload.tokenLength) || firstStep));
    range.setStart(textNode, 0);
    range.setEnd(textNode, selectLen);
    sel.removeAllRanges();
    sel.addRange(range);

    currentMatchLength = 0;
    readerApi.act("scanTextAtSelection");
    scheduleRectsSync();
  }

  function closeAllPopups() {
    clearControllerCursor();
    window.getSelection()?.removeAllRanges();
    if (!readerApi) return;
    for (let i = 0; i < 8; i++) {
      if (visiblePopups().length === 0) break;
      if (!readerApi.act("close")) break;
    }
    flushRectsSync();
  }

  function closeFromDepth(depth) {
    const targetDepth = Math.max(0, Number(depth) || 0);
    if (targetDepth === 0) {
      closeAllPopups();
      return;
    }
    if (!readerApi) return;
    for (let i = 0; i < 8; i++) {
      if (visiblePopups().length <= targetDepth) break;
      if (!readerApi.act("close")) break;
    }
    flushRectsSync();
  }

  function scrollPopup(depth, deltaY) {
    const popups = visiblePopups();
    const target = popups[Math.min(depth, popups.length - 1)];
    if (!target) return;
    const scroller = target.querySelector(SCROLLER_SELECTOR) ?? target;
    scroller.scrollTop += Number(deltaY) || 0;
    if (controllerMode) scheduleRectsSync();
  }

  function handleHostMessage(msg) {
    if (!msg || typeof msg !== "object") return;
    switch (msg.kind) {
      case "rpcReply": {
        const entry = pendingRpc.get(msg.id);
        if (!entry) return;
        pendingRpc.delete(msg.id);
        if (msg.error) {
          entry.reject(new Error(msg.error));
        } else {
          const reply = msg.reply ?? {};
          // Capture primary hd_lookup matched length for native hover highlight.
          if (entry.type === "hd_lookup") {
            if (Array.isArray(reply.results) && reply.results.length > 0) {
              const matched = reply.results[0]?.matched;
              if (typeof matched === "string" && matched.length > 0) {
                currentMatchLength = matched.length;
                scheduleRectsSync();
              }
            } else if (visiblePopups().length === 0) {
              postToHost({ kind: "lookupMiss" });
            }
          }
          entry.resolve(reply);
        }
        return;
      }
      case "init": {
        if (typeof msg.audioVolume === "number") audioVolume = msg.audioVolume;
        if (typeof msg.npcPicturesAvailable === "boolean") npcPicturesAvailable = msg.npcPicturesAvailable;
        if (typeof msg.vocabKnownAvailable === "boolean") vocabKnownAvailable = msg.vocabKnownAvailable;
        if (typeof msg.vocabIgnoreAvailable === "boolean") vocabIgnoreAvailable = msg.vocabIgnoreAvailable;
        if (typeof msg.syncKnownToJiten === "boolean") syncKnownToJiten = msg.syncKnownToJiten;
        if (typeof msg.syncIgnoreToJiten === "boolean") syncIgnoreToJiten = msg.syncIgnoreToJiten;
        if (Array.isArray(msg.knownWords)) knownWordSet = setWordSet(msg.knownWords);
        if (Array.isArray(msg.ignoredWords)) ignoredWordSet = setWordSet(msg.ignoredWords);
        if (typeof msg.bundleKey === "string") bundleCacheKey = msg.bundleKey;
        applySnapshot(msg.snapshot, booted);
        if (!booted) void bootHachidori();
        return;
      }
      case "storageUpdate": {
        if (typeof msg.audioVolume === "number") audioVolume = msg.audioVolume;
        if (typeof msg.npcPicturesAvailable === "boolean") npcPicturesAvailable = msg.npcPicturesAvailable;
        if (typeof msg.vocabKnownAvailable === "boolean") vocabKnownAvailable = msg.vocabKnownAvailable;
        if (typeof msg.vocabIgnoreAvailable === "boolean") vocabIgnoreAvailable = msg.vocabIgnoreAvailable;
        if (typeof msg.syncKnownToJiten === "boolean") syncKnownToJiten = msg.syncKnownToJiten;
        if (typeof msg.syncIgnoreToJiten === "boolean") syncIgnoreToJiten = msg.syncIgnoreToJiten;
        if (Array.isArray(msg.knownWords)) knownWordSet = setWordSet(msg.knownWords);
        if (Array.isArray(msg.ignoredWords)) ignoredWordSet = setWordSet(msg.ignoredWords);
        applySnapshot(msg.snapshot, true);
        injectCustomActionButtons();
        return;
      }
      case "ignoredWordsUpdate": {
        if (typeof msg.vocabKnownAvailable === "boolean") vocabKnownAvailable = msg.vocabKnownAvailable;
        if (typeof msg.vocabIgnoreAvailable === "boolean") vocabIgnoreAvailable = msg.vocabIgnoreAvailable;
        if (typeof msg.syncKnownToJiten === "boolean") syncKnownToJiten = msg.syncKnownToJiten;
        if (typeof msg.syncIgnoreToJiten === "boolean") syncIgnoreToJiten = msg.syncIgnoreToJiten;
        if (Array.isArray(msg.knownWords)) knownWordSet = setWordSet(msg.knownWords);
        if (Array.isArray(msg.ignoredWords)) ignoredWordSet = setWordSet(msg.ignoredWords);
        injectCustomActionButtons();
        return;
      }
      case "wordStatusChanged": {
        dispatchListeners(messageListeners, {
          target: "hachidori-anki-content",
          type: "hd_anki_word_status_changed",
          revision: msg.revision ?? null,
        }, { id: runtime.id }, () => {});
        return;
      }
      case "showLookup": {
        showLookup(msg);
        return;
      }
      case "closeAll": {
        closeAllPopups();
        return;
      }
      case "closeFrom": {
        closeFromDepth(msg.depth);
        return;
      }
      case "controllerMode": {
        controllerMode = Boolean(msg.active);
        if (!controllerMode) {
          clearControllerCursor();
        }
        syncPopupTexts(true);
        return;
      }
      case "scanPopup": {
        scanPopupPoint(Number(msg.depth) || 0, msg.x, msg.y);
        return;
      }
      case "controllerCursor": {
        setControllerCursor(msg.rects, msg.color);
        return;
      }
      case "command": {
        if (msg.action === "markKnown" || msg.action === "ignoreWord") {
          triggerSelectedVocabAction(msg.action);
          return;
        }
        if (msg.action) readerApi?.act(msg.action);
        scheduleRectsSync();
        return;
      }
      case "scroll": {
        scrollPopup(Number(msg.depth) || 0, msg.deltaY);
        return;
      }
      case "inspect": {
        injectCustomActionButtons();
        const popups = visiblePopups();
        const root = popups[0] ?? null;
        const computed = root ? window.getComputedStyle(root) : null;
        const npcButtons = root ? root.querySelectorAll(".ffxiv-npc-camera-btn") : [];
        const knownButtons = root ? root.querySelectorAll(".ffxiv-known-word-btn") : [];
        const ignoreButtons = root ? root.querySelectorAll(".ffxiv-ignore-word-btn") : [];
        let maxNpcPerBar = 0;
        if (root) {
          for (const bar of root.querySelectorAll(".gsm-hoshidicts-entry-actions")) {
            if (bar.parentElement?.closest(".gsm-hoshidicts-entry-actions")) continue;
            const c = bar.querySelectorAll(".ffxiv-npc-camera-btn").length;
            if (c > maxNpcPerBar) maxNpcPerBar = c;
          }
        }
        const mineBtn = root?.querySelector(".gsm-hoshidicts-mine-button") ?? null;
        const audioButtons = root ? [...root.querySelectorAll(".gsm-hoshidicts-audio-button")] : [];
        const audioVisible = audioButtons.some((b) => !b.hidden && window.getComputedStyle(b).display !== "none");
        const dpr = window.devicePixelRatio || 1;
        let npcButtonRect = null;
        if (npcButtons.length > 0) {
          const br = npcButtons[0].getBoundingClientRect();
          if (br.width > 0 && br.height > 0) {
            npcButtonRect = {
              left: Math.floor(br.left * dpr),
              top: Math.floor(br.top * dpr),
              right: Math.ceil(br.right * dpr),
              bottom: Math.ceil(br.bottom * dpr),
            };
          }
        }
        postToHost({
          kind: "inspectReply",
          id: msg.id,
          renderer: hachidoriHostEl?.dataset?.hoshidictsRenderer ?? "",
          theme: hachidoriHostEl?.dataset?.hoshidictsTheme ?? "",
          variant: hachidoriHostEl?.dataset?.hoshidictsThemeVariant ?? "",
          visibleCount: popups.length,
          text: root?.textContent?.slice(0, 600) ?? "",
          background: computed?.backgroundColor ?? "",
          borderColor: computed?.borderColor ?? "",
          color: computed?.color ?? "",
          hasNpcButton: npcButtons.length > 0,
          npcButtonCount: npcButtons.length,
          maxNpcButtonsPerBar: maxNpcPerBar,
          hasMineButton: Boolean(mineBtn),
          mineButtonState: mineBtn?.dataset?.state ?? "",
          hasAudioButton: audioButtons.length > 0,
          audioButtonVisible: audioVisible,
          rects: computeRects().rects,
          npcButtonRect,
          hasIgnoreButton: ignoreButtons.length > 0,
          ignoreButtonCount: ignoreButtons.length,
          hasKnownButton: knownButtons.length > 0,
          knownButtonCount: knownButtons.length,
        });
        return;
      }
    }
  }

  webview?.addEventListener("message", (event) => handleHostMessage(event.data));

  // ------------------------------------------------------------------ Dynamic manifest loader

  function loadCss(url) {
    return new Promise((resolve) => {
      const link = document.createElement("link");
      link.rel = "stylesheet";
      link.href = url;
      link.onload = () => resolve();
      link.onerror = () => resolve();
      document.head.appendChild(link);
    });
  }

  function loadScript(url) {
    return new Promise((resolve, reject) => {
      const script = document.createElement("script");
      script.src = url;
      script.async = false;
      script.onload = () => resolve();
      script.onerror = () => reject(new Error(`Failed to load ${url}`));
      document.head.appendChild(script);
    });
  }

  async function runBootSmokeTest() {
    if (!readerApi || typeof readerApi.act !== "function") {
      throw new Error("Boot smoke test failed: HDReaderReady did not expose readerApi.act().");
    }
    smokeTestActive = true;
    try {
      showLookup({
        sentence: "テスト",
        charIndex: 0,
        anchorRect: { left: 40, top: 40, width: 24, height: 24 },
        documentTitle: "hachidori-boot-smoke-test",
        tokenLength: 3,
      });

      const deadline = Date.now() + 2500;
      let popups = [];
      let state = { rects: [], layerRects: [], visibleCount: 0 };
      while (Date.now() < deadline) {
        popups = visiblePopups();
        state = computeRects(popups);
        if (hachidoriShadow && popups.length > 0 && state.rects.length > 0) {
          const text = (popups[0].textContent || "").trim();
          if (text.length > 0) break;
        }
        await new Promise((resolve) => {
          let done = false;
          const finish = () => { if (!done) { done = true; resolve(); } };
          window.requestAnimationFrame(finish);
          window.setTimeout(finish, 8);
        });
      }

      if (!hachidoriShadow) {
        throw new Error(`Boot smoke test failed: no shadow root captured (expected <${HOST_TAG}>).`);
      }
      if (popups.length === 0 || state.rects.length === 0) {
        throw new Error(`Boot smoke test failed: lookup rendered no measurable popup rects (popups=${popups.length}, rects=${state.rects.length}).`);
      }
      const rootText = (popups[0].textContent || "").trim();
      if (rootText.length === 0) {
        throw new Error("Boot smoke test failed: rendered popup contained no text.");
      }
    } finally {
      try {
        closeAllPopups();
      } catch { /* ignore */ }
      lastRectsJson = "";
      lastReportedMatch = "";
      currentMatchLength = 0;
      smokeTestActive = false;
      try { flushRectsSync(); } catch { /* ignore */ }
    }
  }

  function cacheBust(url) {
    if (!bundleCacheKey) return url;
    const sep = url.includes("?") ? "&" : "?";
    return `${url}${sep}_hdv=${encodeURIComponent(bundleCacheKey)}`;
  }

  async function bootHachidori() {
    if (booted) return;
    booted = true;
    try {
      const resp = await fetch(cacheBust(runtime.getURL("manifest.json")), { cache: "no-store" });
      if (!resp.ok) throw new Error(`manifest.json HTTP ${resp.status}`);
      manifest = await resp.json();
      const [cs] = manifest.content_scripts ?? [];
      await Promise.all((cs?.css ?? []).map((css) => loadCss(cacheBust(runtime.getURL(css)))));
      // Dynamic scripts with async=false fetch/parse in parallel while executing in exact insertion order.
      await Promise.all((cs?.js ?? []).map((js) => loadScript(cacheBust(runtime.getURL(js)))));
      readerApi = await globalThis.HDReaderReady;
      await runBootSmokeTest();
      postToHost({
        kind: "ready",
        version: manifest.version || "unknown",
        hostTag: hachidoriHostEl?.localName ?? "",
        usedFallbackHostTag,
        usedFallbackSelector: usedFallbackPopupSelector,
      });
    } catch (error) {
      console.error("hachidori-ffxiv: boot failed", error);
      postToHost({ kind: "bootError", error: error?.stack || error?.message || String(error) });
    }
  }

  // Expose for debugging/automated tests.
  globalThis.__ffxivHachidori = {
    handleHostMessage,
    get shadow() { return hachidoriShadow; },
    get host() { return hachidoriHostEl; },
    get reader() { return readerApi; },
    get storage() { return storageState; },
  };

  window.addEventListener("DOMContentLoaded", () => {
    postToHost({ kind: "loaded" });
  });
}());
