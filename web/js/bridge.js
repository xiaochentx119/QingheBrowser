/* 轻和浏览器 v5 · 内置页面与外壳的通信桥
 *
 * 页面 -> 外壳：QH.post(type, payload)   =>  window.chrome.webview.postMessage({t:type, ...payload})
 * 外壳 -> 页面：QH.on(type, handler)     =>  {t:type, d:payload}
 *
 * v5 说明：
 *   · 外壳现在会校验消息来源（只接受 https://qinghe.local/），第三方页面无法再调用这里的
 *     任何能力；页面侧不需要额外改动。
 *   · 提示信息改为两条通道：QH.toast() 只在页面内显示，QH.shellToast() 才交给原生 snackbar，
 *     避免 v4 那种「页面浮层 + 状态栏」两处同时出字。
 *   · 新增极简 i18n：关于页的语言开关通过 QH.t() / data-i18n 立即生效。
 */

(function () {
  "use strict";

  const bridge = window.chrome && window.chrome.webview ? window.chrome.webview : null;
  const handlers = new Map();
  let initResolvers = [];
  let state = null;

  function post(type, payload) {
    if (!bridge) {
      console.warn("[QH] 无外壳桥接，忽略消息：" + type);
      return;
    }
    bridge.postMessage(Object.assign({ t: type }, payload || {}));
  }

  function on(type, fn) {
    if (!handlers.has(type)) handlers.set(type, []);
    handlers.get(type).push(fn);
  }

  function emit(type, data) {
    const list = handlers.get(type);
    if (!list) return;
    for (const fn of list) {
      try { fn(data); } catch (err) { console.error("[QH] handler error", err); }
    }
  }

  if (bridge) {
    bridge.addEventListener("message", function (event) {
      const message = event.data;
      if (!message || !message.t) return;

      if (message.t === "init") {
        state = message.d;
        applyLanguage();
        emit("init", message.d);
        const pending = initResolvers;
        initResolvers = [];
        for (const resolve of pending) resolve(message.d);
        return;
      }

      // state 还没收到 init 时为 null，直接写 state.settings 会报错。
      if ((message.t === "saved" || message.t === "reset") && message.d && message.d.settings) {
        if (!state) state = {};
        state.settings = message.d.settings;
      }

      emit(message.t, message.d);
    });
  }

  /* Ask the shell for the initial state; resolves with the payload of {t:"init"}. */
  function ready(page) {
    return new Promise(function (resolve) {
      if (state) { resolve(state); return; }
      initResolvers.push(resolve);
      post("ready", { page: page || "" });
      setTimeout(function () {
        if (state) return;
        resolve(null);
      }, 2500);
    });
  }

  function refreshState() { post("state"); }

  /* ------------------------------------------------------------------ i18n */

  const STRINGS = {
    "zh-CN": {
      "page.settings": "设置",
      "settings.search": "搜索设置",
      "settings.noMatch": "没有找到匹配的设置",
      "page.history": "历史记录",
      "page.bookmarks": "收藏夹",
      "page.downloads": "下载内容",
      "page.about": "关于轻和",
      "page.home": "轻和主页",
      "nav.general": "常规",
      "nav.appearance": "外观",
      "nav.search": "搜索",
      "nav.newtab": "新标签页",
      "nav.memory": "省内存",
      "nav.privacy": "隐私与数据",
      "nav.advanced": "高级",
      "nav.about": "关于",
      "common.open": "打开",
      "common.delete": "删除",
      "common.clear": "清空",
      "common.search": "搜索",
      "common.cancel": "取消",
      "common.done": "完成",
      "common.restart": "需要重启浏览器生效",
      "about.version": "浏览器版本",
      "about.kernel": "内核版本",
      "about.developer": "开发者",
      "about.language": "界面语言",
      "about.dataDir": "数据目录",
      "about.os": "操作系统",
      "about.memory": "当前内存占用",
      "history.empty": "还没有历史记录",
      "history.emptyHint": "浏览网页后这里会自动记录",
      "history.noMatch": "没有匹配的记录",
      "history.noMatchHint": "换个关键词试试",
      "history.count": "共 {n} 条记录",
      "bookmarks.empty": "还没有收藏",
      "bookmarks.emptyHint": "按 Ctrl+D 把当前页面加入收藏夹",
      "downloads.empty": "还没有下载",
      "downloads.emptyHint": "下载的文件会出现在这里",
      "home.searchPlaceholder": "搜索或输入网址",
      "home.addQuick": "添加常用"
    },
    "en-US": {
      "page.settings": "Settings",
      "settings.search": "Search settings",
      "settings.noMatch": "No matching settings",
      "page.history": "History",
      "page.bookmarks": "Bookmarks",
      "page.downloads": "Downloads",
      "page.about": "About Qinghe",
      "page.home": "Qinghe Home",
      "nav.general": "General",
      "nav.appearance": "Appearance",
      "nav.search": "Search",
      "nav.newtab": "New tab",
      "nav.memory": "Memory saver",
      "nav.privacy": "Privacy & data",
      "nav.advanced": "Advanced",
      "nav.about": "About",
      "common.open": "Open",
      "common.delete": "Delete",
      "common.clear": "Clear",
      "common.search": "Search",
      "common.cancel": "Cancel",
      "common.done": "Done",
      "common.restart": "Restart required",
      "about.version": "Browser version",
      "about.kernel": "Engine version",
      "about.developer": "Developer",
      "about.language": "Language",
      "about.dataDir": "Data folder",
      "about.os": "Operating system",
      "about.memory": "Memory in use",
      "history.empty": "No history yet",
      "history.emptyHint": "Pages you visit will show up here",
      "history.noMatch": "No matching entries",
      "history.noMatchHint": "Try a different keyword",
      "history.count": "{n} entries",
      "bookmarks.empty": "No bookmarks yet",
      "bookmarks.emptyHint": "Press Ctrl+D to bookmark the current page",
      "downloads.empty": "No downloads yet",
      "downloads.emptyHint": "Files you download will show up here",
      "home.searchPlaceholder": "Search or type a URL",
      "home.addQuick": "Add site"
    }
  };

  function lang() {
    const fromSettings = state && state.settings && state.settings.language;
    if (fromSettings && STRINGS[fromSettings]) return fromSettings;
    return "zh-CN";
  }

  function t(key, vars) {
    const table = STRINGS[lang()] || STRINGS["zh-CN"];
    let text = table[key];
    if (text == null) text = STRINGS["zh-CN"][key];
    if (text == null) return key;
    if (vars) {
      for (const name in vars) text = text.replace("{" + name + "}", String(vars[name]));
    }
    return text;
  }

  /* Replaces the text of every [data-i18n] node and the placeholder of every
     [data-i18n-placeholder] node under `root`. */
  function applyI18n(root) {
    const scope = root || document;
    scope.querySelectorAll("[data-i18n]").forEach(function (node) {
      node.textContent = t(node.dataset.i18n);
    });
    scope.querySelectorAll("[data-i18n-placeholder]").forEach(function (node) {
      node.setAttribute("placeholder", t(node.dataset.i18nPlaceholder));
    });
    document.documentElement.lang = lang();
  }

  function applyLanguage() {
    applyI18n(document);
    emit("language", lang());
  }

  /* ------------------------------------------------------------------ util */

  function esc(value) {
    return String(value == null ? "" : value)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  function hostOf(url) {
    try { return new URL(url).host.replace(/^www\./, ""); }
    catch (e) { return url || ""; }
  }

  function initial(text, url) {
    const source = (text && text.trim()) || hostOf(url) || "·";
    const ch = Array.from(source)[0];
    return /[\u4e00-\u9fa5A-Za-z]/.test(ch) ? ch.toUpperCase() : "·";
  }

  /* v5: the same muted MD3 tonal family the native side panel uses
     (Shell/ExplorerBar.AvatarColor), so avatars never look like a different product. */
  const PALETTE = ["#535f70", "#6b5778", "#5a6e64", "#78645a", "#646982", "#735f69"];

  function colorFor(seed) {
    let hash = 17;
    const text = String(seed || "");
    for (let i = 0; i < text.length; i++) hash = (hash * 31 + text.charCodeAt(i)) | 0;
    return PALETTE[Math.abs(hash) % PALETTE.length];
  }

  function relativeTime(unixSeconds) {
    if (!unixSeconds) return "";
    const diff = Date.now() / 1000 - unixSeconds;
    if (diff < 60) return lang() === "en-US" ? "just now" : "刚刚";
    if (diff < 3600) return Math.floor(diff / 60) + (lang() === "en-US" ? " min ago" : " 分钟前");
    if (diff < 86400) return Math.floor(diff / 3600) + (lang() === "en-US" ? " h ago" : " 小时前");
    if (diff < 86400 * 7) return Math.floor(diff / 86400) + (lang() === "en-US" ? " d ago" : " 天前");
    const date = new Date(unixSeconds * 1000);
    return (date.getMonth() + 1) + "月" + date.getDate() + "日";
  }

  function dayLabel(dayText) {
    const today = new Date();
    const pad = (n) => String(n).padStart(2, "0");
    const todayText = today.getFullYear() + "-" + pad(today.getMonth() + 1) + "-" + pad(today.getDate());
    if (dayText === todayText) return lang() === "en-US" ? "Today" : "今天";

    const yesterday = new Date(Date.now() - 86400000);
    const yText = yesterday.getFullYear() + "-" + pad(yesterday.getMonth() + 1) + "-" + pad(yesterday.getDate());
    if (dayText === yText) return lang() === "en-US" ? "Yesterday" : "昨天";

    return dayText;
  }

  /* ----------------------------------------------------------------- toast */

  let toastTimer = null;

  /* In-page MD3 snackbar. v4 also posted this to the shell, which (once v5 added a real
     native snackbar) would print every message twice. */
  function toast(text, seconds) {
    if (!text) return;
    let node = document.getElementById("qh-toast");
    if (!node) {
      node = document.createElement("div");
      node.id = "qh-toast";
      node.className = "toast";
      document.body.appendChild(node);
    }
    node.textContent = text;
    node.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { node.classList.remove("show"); }, (seconds || 2.4) * 1000);
  }

  /* Native snackbar in the shell frame (for messages the shell owns). */
  function shellToast(text, seconds) {
    if (!text) return;
    post("toast", { text: text, seconds: seconds || 3 });
  }

  /* Internal pages are always opened at the top: Chromium restores the scroll offset
     of previously visited pages, which made the settings page open mid-way. */
  if ("scrollRestoration" in history) {
    try { history.scrollRestoration = "manual"; } catch (e) { /* ignore */ }
  }
  window.addEventListener("load", function () {
    try { window.scrollTo(0, 0); } catch (e) { /* ignore */ }
  });

  window.QH = {
    post: post,
    on: on,
    ready: ready,
    refreshState: refreshState,
    toast: toast,
    shellToast: shellToast,
    t: t,
    lang: lang,
    applyI18n: applyI18n,
    applyLanguage: applyLanguage,
    esc: esc,
    hostOf: hostOf,
    initial: initial,
    colorFor: colorFor,
    relativeTime: relativeTime,
    dayLabel: dayLabel,
    get state() { return state; },
    get settings() { return state ? state.settings : null; },
    get app() { return state ? state.app : null; },
    get swatches() { return state ? state.swatches : null; }
  };
})();
