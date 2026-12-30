const youtube = /^https:\/\/(?:(?:www|m)\.)?youtube\.com\//;

chrome.action.onClicked.addListener(async tab => {
  if (!youtube.test(tab.url || "")) {
    await chrome.action.setBadgeText({ tabId: tab.id, text: "YT?" });
    return;
  }
  await chrome.action.setBadgeText({ tabId: tab.id, text: "" });
  await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ["markers.js"] });
});

// Keep the native job alive even if the user navigates away from the tab.
const jobs = new Set();
chrome.runtime.onConnect.addListener(panel => {
  const sender = panel.sender;
  if (panel.name !== "clip" || sender?.id !== chrome.runtime.id || sender.frameId !== 0 ||
      !youtube.test(sender.url || "")) {
    panel.disconnect();
    return;
  }
  let native, closed = false;
  panel.onDisconnect.addListener(() => { closed = true; });
  function report(message) {
    if (!closed) panel.postMessage(message);
  }
  panel.onMessage.addListener(request => {
    if (native) {
      if (request.cancel === true) native.postMessage({ cancel: true });
      return;
    }
    const { id, mode, resolution, from, to, file } = request;
    const isClip = mode === "clip" || mode === "clipLocal";
    if (mode === "folder" && file !== undefined &&
        (typeof file !== "string" || file.length > 255 || !/^[^\\/:"*?<>|\x00-\x1f]+\.mp4$/i.test(file))) {
      report({ state: "invalid" });
      return;
    }
    if (mode !== "info" && mode !== "folder" && (typeof id !== "string" || !/^[a-zA-Z0-9_-]{11}$/.test(id) ||
        ![0, 2160, 1440, 1080, 720, 480, 360].includes(resolution) ||
        !((mode === "full" || mode === "check") && !("from" in request) && !("to" in request) ||
          isClip && Number.isInteger(from) && Number.isInteger(to) &&
          from >= 0 && to > from && to <= 2147483647))) {
      report({ state: "invalid" });
      return;
    }
    native = chrome.runtime.connectNative("ru.anipard.renderpard");
    jobs.add(native);
    native.onMessage.addListener(report);
    native.onDisconnect.addListener(() => {
      const error = chrome.runtime.lastError;
      jobs.delete(native);
      if (!closed) {
        if (error) report({ state: "unavailable" });
        panel.disconnect();
      }
    });
    const message = mode === "info" || mode === "folder" ? { mode } : { id, mode, resolution, progress: request.progress === true };
    if (mode === "folder" && file) message.file = file;
    if (isClip) Object.assign(message, { from, to });
    native.postMessage(message);
  });
});
