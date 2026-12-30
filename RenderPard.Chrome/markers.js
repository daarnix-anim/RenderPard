(() => {
  const existing = document.getElementById("renderpard-markers");
  if (existing) {
    existing.hidden = !existing.hidden;
    return;
  }
  const host = document.createElement("div");
  host.id = "renderpard-markers";
  host.style.cssText = "position:fixed;left:16px;bottom:72px;z-index:2147483647";
  const root = host.attachShadow({ mode: "closed" });
  function add(tag, text, parent = root) {
    const node = document.createElement(tag);
    node.textContent = text;
    parent.append(node);
    return node;
  }
  add("style", [
    "section{font:13px/1.5 system-ui;color:#eee;background:#171819;border:1px solid #444;",
    "border-radius:12px;padding:14px;box-shadow:0 6px 25px #0006;width:264px;max-height:70vh;overflow:auto}",
    "header,div,label{display:flex;align-items:center;justify-content:space-between;gap:8px}",
    "[hidden]{display:none}header,label{margin-bottom:12px}label{margin-top:12px;color:#ccc}",
    "select{font:inherit;background:#242629;color:#eee;border:1px solid #48494a;border-radius:6px;padding:6px}",
    "button[aria-pressed=true]{color:#ffb640;border-color:#ffb640;background:#362b19}",
    "header{font-weight:600}button{background:#242629;color:#eee;font:inherit;cursor:pointer;",
    "padding:6px;border-radius:6px;border:1px solid #48494a;flex:1;white-space:pre-line}",
    "button:hover{border-color:#f39c12}header button{flex:none;padding:0 6px;border:none}",
    "p{color:#bbb;margin:8px 0;overflow-wrap:anywhere}section>button{margin-top:8px;width:100%}",
    "section>button:first-of-type{background:#ffb640;color:#181818;font-weight:600;padding:9px}",
    "progress{width:100%;height:9px;accent-color:#ffb640;margin-top:12px;display:block}",
    "progress+p{white-space:pre-line;font-variant-numeric:tabular-nums;margin:6px 0 0;color:#ddd}",
    "small{display:block;color:#b9bbc1;font-size:11px;overflow-wrap:anywhere;margin:4px 0 10px}",
    "p[data-waiting=true]{color:#ffb640}header{margin-bottom:4px}",
    "button:disabled{opacity:.45;cursor:default}"
  ].join(""));
  const panel = add("section", "");
  const header = add("header", "RenderPard · Расширение " + chrome.runtime.getManifest().version, panel);
  add("button", "✕", header).onclick = () => { host.hidden = true; };
  const connection = add("small", "Проверка версии приложения…", panel);
  const modes = add("div", "", panel);
  const full = add("button", "Весь ролик", modes);
  const clip = add("button", "Фрагмент", modes);
  const quality = add("select", "", add("label", "Разрешение", panel));
  for (const size of [0, 2160, 1440, 1080, 720, 480, 360]) {
    const text = size ? "До " + size + "p" + (size === 2160 ? " · 4K" : "") : "Лучшее доступное";
    add("option", text, quality).value = String(size);
  }
  const status = add("p", "", panel);
  const buttons = add("div", "", panel);
  const start = add("button", "", buttons);
  const end = add("button", "", buttons);
  const download = add("button", "Скачать", panel);
  const retry = add("button", "Скачать целиком и вырезать", panel);
  retry.title = "Временно скачать весь ролик и сохранить только отмеченный фрагмент";
  retry.hidden = true;
  const copy = add("button", "Скопировать ссылку с метками", panel);
  const check = add("button", "Проверить связь", panel);
  const folder = add("button", "Открыть папку", panel);
  const folderStatus = add("small", "", panel);
  folderStatus.hidden = true;
  const bar = add("progress", "", panel);
  bar.max = 100;
  bar.hidden = true;
  bar.setAttribute("aria-label", "Ход загрузки");
  const progress = add("p", "", panel);
  progress.setAttribute("role", "status");
  progress.hidden = true;
  document.documentElement.append(host);

  let id, from, to, job, mode = "full", checking = false;
  let savedFile, folderPort, folderStarted, activeRequest, switchToLocal = false;
  function finishFolder(state) {
    const port = folderPort;
    folderPort = null;
    port?.disconnect();
    folder.disabled = false;
    folderStatus.hidden = state === "opened";
    folderStatus.textContent = state === "invalid" ? "Обновите RenderPard до 1.8.4 или новее." :
      "Не удалось открыть «Загрузки → RenderPard». Проверьте подключение к приложению.";
  }
  folder.onclick = event => {
    if (!event.isTrusted || folder.disabled) return;
    folder.disabled = true;
    folderStatus.hidden = true;
    folderStarted = Date.now();
    try {
      const port = folderPort = chrome.runtime.connect({ name: "clip" });
      port.onMessage.addListener(({ state }) => {
        if (folderPort === port) finishFolder(state);
      });
      port.onDisconnect.addListener(() => {
        void chrome.runtime.lastError;
        if (folderPort === port) finishFolder("unavailable");
      });
      port.postMessage(savedFile ? { mode: "folder", file: savedFile } : { mode: "folder" });
    } catch { finishFolder("unavailable"); }
  };
  let infoPort, infoStarted;
  function readVersion() {
    infoStarted = Date.now();
    try {
      const port = infoPort = chrome.runtime.connect({ name: "clip" });
      port.onMessage.addListener(({ state, version, proxy }) => {
        if (infoPort !== port) return;
        infoPort = null;
        connection.textContent = state === "info"
          ? "Приложение " + version + (proxy ? " · Прокси среды " + proxy : " · Прокси среды не задан")
          : state === "invalid" ? "Обновите приложение RenderPard" : "Приложение недоступно";
        port.disconnect();
      });
      port.onDisconnect.addListener(() => {
        void chrome.runtime.lastError;
        if (infoPort !== port) return;
        infoPort = null;
        connection.textContent = "Нет связи с приложением";
      });
      port.postMessage({ mode: "info" });
    } catch {
      infoPort = null;
      connection.textContent = "Обновите вкладку YouTube";
    }
  }
  const stages = {
    Downloader: "Подготовка yt-dlp…", Runtime: "Подготовка Deno…",
    Connecting: "Подключение к YouTube, поиск форматов…",
    Waiting: "Формат выбран. Ожидание первых данных…",
    Video: "Загрузка видео", Audio: "Загрузка звука", Clip: "Обработка фрагмента",
    Merging: "Сборка MP4…", Checking: "Проверка MP4…"
  };
  const results = {
    invalid: "Проверьте параметры и обновите RenderPard.",
    cancelled: "Загрузка отменена.",
    ffmpeg: "Откройте RenderPard и установите FFmpeg.",
    folder: "Нет доступа к папке загрузок.",
    proxy: "Прокси не подключился к YouTube. Проверьте настройки сети.",
    proxy502: "Прокси вернул 502 при подключении к YouTube. Проверьте доступ через этот прокси.",
    gateway502: "Шлюз вернул HTTP 502. Повторите проверку позже.",
    available: "Формат доступен через RenderPard. Проверены метаданные, видео не скачивалось.",
    checkTimeout: "Проверка остановлена. YouTube не ответил за 45 с.",
    limited: "YouTube временно ограничил запросы. Повторите позже.",
    restricted: "YouTube ограничил доступ. Проверьте, открывается ли ролик без входа.",
    network: "Не удалось получить данные с YouTube. Проверьте соединение.",
    format: "Для этого разрешения нет подходящего MP4. Выберите «Лучшее доступное».",
    timeout: "Загрузка остановлена. За 90 с не было прогресса. Проверьте подключение и повторите попытку.",
    clipTimeout: "Загрузка фрагмента остановлена. Сервер не передал данные вовремя. Повторите попытку или скачайте целиком для обрезки.",
    failed: "Проверьте доступ к ролику и попробуйте другое разрешение.",
    unavailable: "В RenderPard нажмите YouTube → Подключить браузер. Затем повторите загрузку."
  };
  let lastUpdate, currentStatus;
  function size(bytes) {
    const mb = bytes / 1048576;
    return mb < 0.1 ? Math.max(1, Math.round(bytes / 1024)) + " КБ" :
      mb.toLocaleString("ru-RU", { maximumFractionDigits: 1 }) + " МБ";
  }
  function updateStatus(text, percent) {
    retry.hidden = true;
    lastUpdate = Date.now();
    progress.setAttribute("data-waiting", "false");
    progress.hidden = bar.hidden = false;
    if (Number.isFinite(percent)) bar.value = percent;
    else bar.removeAttribute("value");
    currentStatus = progress.textContent = text;
  }
  function showStage({ state, percent, bytes, total, speed }) {
    let text = stages[state];
    if (activeRequest.mode === "clip" && state === "Waiting") text = "Запрашиваем фрагмент по меткам In и Out…";
    if (activeRequest.mode === "clipLocal" && ["Video", "Audio", "Waiting"].includes(state))
      text = "Весь ролик для обрезки · " + text;
    if (state === "Video" && !bytes) text = "Ожидание данных от RenderPard…";
    if (Number.isFinite(percent)) text += " · " + Math.floor(percent) + "%";
    if (bytes > 0) text += "\n" + size(bytes) + (total > 0 ? " из " + size(total) : "");
    if (speed > 0) text += " · " + size(speed) + "/с";
    updateStatus(text, percent);
  }
  function finish(state, file) {
    const port = job;
    const request = activeRequest;
    activeRequest = null;
    job = null;
    port?.disconnect();
    const restart = switchToLocal && state === "cancelled" && request.id === id;
    switchToLocal = false;
    if (restart) {
      begin({ ...request, mode: "clipLocal" });
      return;
    }
    if (state === "saved") savedFile = file;
    retry.hidden = !(request.mode === "clip" && request.id === id &&
      ["clipTimeout", "timeout", "failed", "network", "format"].includes(state));
    bar.hidden = true;
    progress.setAttribute("data-waiting", "false");
    checking = false;
    progress.textContent = state === "saved" ? "Сохранено в Загрузки → RenderPard → " + file :
      results[state] || results.failed;
    refresh();
  }
  function refresh() {
    const partial = mode === "clip";
    full.setAttribute("aria-pressed", String(!partial));
    clip.setAttribute("aria-pressed", String(partial));
    full.disabled = clip.disabled = start.disabled = end.disabled = quality.disabled = !!job;
    check.disabled = !!job || !id;
    buttons.hidden = copy.hidden = !partial;
    status.hidden = !partial && !!id;
    start.textContent = "In · Начало\n" + (from / 1000).toFixed(3);
    end.textContent = "Out · Конец\n" + (to == null ? "—" : (to / 1000).toFixed(3));
    copy.disabled = !id || !(to > from);
    if (!job) {
      download.disabled = !id || (partial && copy.disabled);
      download.textContent = partial ? "Скачать фрагмент" : "Скачать видео целиком";
    }
    status.textContent = !id ? "Откройте ролик или Shorts" :
      to == null ? "Отметьте границы при просмотре" :
      to <= from ? "Конец должен быть позже начала" :
      "Длительность " + ((to - from) / 1000).toFixed(3) + " с";
  }
  function choose(next) {
    mode = next;
    retry.hidden = true;
    progress.hidden = true;
    refresh();
  }
  full.onclick = () => choose("full");
  clip.onclick = () => choose("clip");
  function sync() {
    const url = new URL(location.href);
    const current = url.pathname === "/watch" ? url.searchParams.get("v") :
      url.pathname.match(/^\/shorts\/([^/]+)/)?.[1];
    const next = /^[a-zA-Z0-9_-]{11}$/.test(current || "") ? current : null;
    if (id === next) return;
    id = next;
    retry.hidden = true;
    mode = "full";
    if (!job) progress.hidden = true;
    from = 0;
    to = null;
    refresh();
  }
  function visibleArea(video) {
    const r = video.getBoundingClientRect();
    return Math.max(0, Math.min(innerWidth, r.right) - Math.max(0, r.left)) *
           Math.max(0, Math.min(innerHeight, r.bottom) - Math.max(0, r.top));
  }
  function mark(isStart) {
    sync();
    const video = [...document.querySelectorAll("video")]
      .filter(v => v.readyState >= 1 && visibleArea(v) > 0)
      .sort((a, b) => visibleArea(b) - visibleArea(a))[0];
    if (!id || !video || video.closest(".ad-showing")) {
      status.textContent = "Дождитесь воспроизведения ролика";
      return;
    }
    const ms = Math.round(video.currentTime * 1000);
    retry.hidden = true;
    if (isStart) from = ms;
    else to = ms;
    refresh();
  }
  start.onclick = () => mark(true);
  end.onclick = () => mark(false);
  download.onclick = event => run(event, false);
  check.onclick = event => run(event, true);
  retry.onclick = event => {
    if (!event.isTrusted || retry.hidden) return;
    sync();
    if (retry.hidden || mode !== "clip" || !id || !(to > from)) return;
    if (job) {
      if (activeRequest.mode !== "clip" || activeRequest.id !== id || download.disabled) return;
      switchToLocal = true;
      download.disabled = true;
      updateStatus("Останавливаем запрос фрагмента перед загрузкой целиком…");
      job.postMessage({ cancel: true });
    } else {
      begin({ id, mode: "clipLocal", resolution: Number(quality.value), from, to, progress: true });
    }
  };
  function run(event, checkOnly) {
    if (!event.isTrusted) return;
    if (job) {
      if (checkOnly) return;
      download.disabled = true;
      updateStatus("Отмена…");
      job.postMessage({ cancel: true });
      return;
    }
    const previous = id;
    sync();
    if (previous !== id || !id || (!checkOnly && download.disabled)) return;
    const request = { id, mode: checkOnly ? "check" : mode, resolution: Number(quality.value), progress: true };
    if (request.mode === "clip") Object.assign(request, { from, to });
    begin(request);
  }
  function begin(request) {
    activeRequest = request;
    checking = request.mode === "check";
    download.disabled = false;
    updateStatus("Подключение к RenderPard…");
    download.textContent = checking ? "Отменить проверку" : "Отменить загрузку";
    try {
      const port = job = chrome.runtime.connect({ name: "clip" });
      refresh();
      port.onMessage.addListener(message => {
        if (job !== port) return;
        const { state, file } = message;
        if (stages[state]) showStage(message);
        else finish(state, file);
      });
      port.onDisconnect.addListener(() => {
        void chrome.runtime.lastError;
        if (job === port) finish("unavailable");
      });
      port.postMessage(request);
    } catch { finish("unavailable"); }
  };
  copy.onclick = async () => {
    sync();
    if (copy.disabled) return;
    const link = "https://www.youtube.com/watch?v=" + id + "&start=" + from / 1000 + "&end=" + to / 1000;
    try {
      await navigator.clipboard.writeText(link);
      status.textContent = "RenderPard → YouTube → Вставить";
    } catch {
      window.prompt("Скопируйте ссылку в RenderPard", link);
    }
  };
  sync();
  readVersion();
  const timer = setInterval(() => {
    if (!host.isConnected) return clearInterval(timer);
    sync();
    if (folderPort && Date.now() - folderStarted >= 10000) finishFolder("timeout");
    if (infoPort && Date.now() - infoStarted >= 10000) {
      connection.textContent = "Приложение не ответило за 10 с";
      infoPort.disconnect();
      infoPort = null;
    }
    if (!job || host.hidden) return;
    const seconds = Math.floor((Date.now() - lastUpdate) / 1000);
    if (seconds >= 10) {
      retry.hidden = download.disabled || activeRequest.mode !== "clip" || activeRequest.id !== id || mode !== "clip";
      const phase = currentStatus.split("\n")[0];
      progress.setAttribute("data-waiting", "true");
      progress.textContent = phase + "\nНет обновлений " + seconds + " с. " +
        (download.disabled ? "Ожидаем отмены." : checking ? "Можно отменить проверку." : "Можно отменить загрузку.");
    } else if (seconds > 0 && !bar.hasAttribute("value")) {
      progress.textContent = currentStatus + " " + seconds + " с";
    }
  }, 500);
})();
