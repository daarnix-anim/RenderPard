// Run with node RenderPard.Tests/ChromeTests.cjs. No browser, installed settings or network needed.
const assert = require("node:assert/strict");
const crypto = require("node:crypto");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const manifest = require("../RenderPard.Chrome/manifest.json");
const host = require("../RenderPard.UI/ru.anipard.renderpard.json");
const id = crypto.createHash("sha256").update(Buffer.from(manifest.key, "base64"))
  .digest("hex").slice(0, 32).replace(/./g, c => String.fromCharCode(97 + parseInt(c, 16)));
assert.deepEqual(host.allowed_origins, ["chrome-extension://" + id + "/"]);
assert(manifest.permissions.includes("nativeMessaging"));

function event() {
  const handlers = [];
  return { addListener: fn => handlers.push(fn), emit: value => handlers.forEach(fn => fn(value)) };
}
const elements = [];
function element(tag) {
  const node = { tag, style: {}, setAttribute() {}, hasAttribute(key) { return key in this; }, removeAttribute(key) { delete this[key]; },
    append() {}, attachShadow: () => element("shadow"), isConnected: true };
  elements.push(node);
  return node;
}
function video(top, currentTime) {
  return { currentTime, readyState: 4, closest: () => null,
    getBoundingClientRect: () => ({ top, bottom: top + 800, left: 80, right: 400 }) };
}
const videos = [video(-780, 10), video(10, 4.2345), video(810, 2)];
const document = { createElement: element, documentElement: element("html"),
  getElementById: () => null, querySelectorAll: () => videos };
const location = { href: "https://www.youtube.com/shorts/abcde_12-34" };
let tick, native, request, now = 0;
const runtime = {
  id, onConnect: event(), getManifest: () => manifest,
  connectNative(name) {
    assert.equal(name, host.name);
    native = { onMessage: event(), onDisconnect: event(), postMessage: value => request = value };
    return native;
  },
  connect({ name }) {
    const sender = { url: location.href, id, frameId: 0 };
    const worker = { sender, name, onMessage: event(), onDisconnect: event() };
    const panel = { onMessage: event(), onDisconnect: event() };
    panel.postMessage = worker.onMessage.emit;
    worker.postMessage = panel.onMessage.emit;
    panel.disconnect = worker.onDisconnect.emit;
    worker.disconnect = panel.onDisconnect.emit;
    runtime.onConnect.emit(worker);
    return panel;
  }
};
const chrome = { runtime, action: { onClicked: event() } };
function load(script, globals) {
  const source = fs.readFileSync(path.join(__dirname, "../RenderPard.Chrome", script), "utf8");
  vm.runInNewContext(source, { chrome, ...globals });
}
load(manifest.background.service_worker);
load("markers.js", { document, innerWidth: 1000, innerHeight: 800, location, URL, Date: { now: () => now },
  setInterval: fn => tick = fn });
const [, full, clip, start, end, download] = elements.filter(el => el.tag === "button");
const quality = elements.find(el => el.tag === "select");
assert(elements.some(el => el.textContent?.includes(manifest.version)), "extension version is visible on open");
assert.equal(request.mode, "info");
native.onMessage.emit({ state: "info", version: "2.3.4", proxy: "127.0.0.1:8080" });
assert(elements.some(el => el.textContent?.includes("2.3.4")), "version from the actual host");
native.onDisconnect.emit();
assert.deepEqual(elements.filter(el => el.tag === "option").map(el => el.value), ["0","2160","1440","1080","720","480","360"]);
const progress = elements.at(-1);
const folder = elements.find(el => el.textContent === "Открыть папку");
assert(folder && !folder.disabled, "can open Downloads/RenderPard even before saving");
folder.onclick({ isTrusted: false });
assert.equal(request.mode, "info");
folder.onclick({ isTrusted: true });
assert.equal(request.mode, "folder");
assert.equal(request.file, undefined);
native.onMessage.emit({ state: "opened" });
native.onDisconnect.emit();
const click = () => download.onclick({ isTrusted: true });
assert(!download.disabled);
assert.match(download.textContent, /целиком/);
quality.value = "1080";
click();
assert.deepEqual({ ...request }, { id: "abcde_12-34", mode: "full", resolution: 1080, progress: true });
const bar = elements.find(el => el.tag === "progress");
native.onMessage.emit({ state: "Connecting" });
assert.match(progress.textContent, /YouTube/);
native.onMessage.emit({ state: "Video", bytes: 1048576, total: 4194304, speed: 524288, percent: 25 });
assert.equal(bar.value, 25);
assert.match(progress.textContent, /25%/);
assert.match(progress.textContent, /МБ\/с/);
now += 9000;
tick();
assert.doesNotMatch(progress.textContent, /Нет обновлений/);
now += 1000;
tick();
assert.match(progress.textContent, /Нет обновлений 10 с/);
assert.match(progress.textContent, /25%/);
native.onMessage.emit({ state: "Audio", bytes: 1024 });
assert.doesNotMatch(progress.textContent, /Нет обновлений/);
assert.match(progress.textContent, /звук/i);
assert.equal(bar.value, undefined);
native.onMessage.emit({ state: "Merging" });
assert.match(progress.textContent, /MP4/);
native.onMessage.emit({ state: "saved", file: "full.mp4" });
native.onDisconnect.emit();
request = undefined;
clip.onclick();
quality.value = "720";
assert(download.disabled);
start.onclick();
videos[1].currentTime = 1;
end.onclick();
assert(download.disabled);
videos[1].currentTime = 8.5;
end.onclick();
assert(!download.disabled);
download.onclick({ isTrusted: false });
assert.equal(request, undefined);
click();
assert.deepEqual({ ...request }, { id: "abcde_12-34", mode: "clip", resolution: 720, from: 4235, to: 8500, progress: true });
native.onMessage.emit({ state: "Clip", percent: 42 });
assert.match(progress.textContent, /42%/);
native.onMessage.emit({ state: "saved", file: "clip.mp4" });
native.onDisconnect.emit();
assert.match(progress.textContent, /clip\.mp4/);
folder.onclick({ isTrusted: true });
assert.deepEqual({ ...request }, { mode: "folder", file: "clip.mp4" });
native.onMessage.emit({ state: "opened" });
native.onDisconnect.emit();
assert.match(progress.textContent, /clip\.mp4/);
const retry = elements.find(el => el.textContent === "Скачать целиком и вырезать");
assert(retry.hidden);
click();
native.onMessage.emit({ state: "Waiting" });
now += 10500;
tick();
assert(!retry.hidden);
retry.onclick({ isTrusted: true });
assert.equal(request.cancel, true);
native.onMessage.emit({ state: "cancelled" });
assert.deepEqual({ ...request }, { id: "abcde_12-34", mode: "clipLocal", resolution: 720, from: 4235, to: 8500, progress: true });
native.onMessage.emit({ state: "Video", bytes: 1200, percent: 5 });
assert.match(progress.textContent, /5%/);
native.onMessage.emit({ state: "saved", file: "local.mp4" });
assert(retry.hidden);
click();
native.onMessage.emit({ state: "clipTimeout" });
assert(!retry.hidden);
assert.match(progress.textContent, /фрагмент/i);
click();
click();
assert.equal(request.cancel, true);
native.onMessage.emit({ state: "cancelled" });
assert(!download.disabled);
click();
runtime.lastError = { message: "host missing" };
native.onDisconnect.emit();
assert.match(progress.textContent, /Подключить браузер/);
full.onclick();
click();
assert.deepEqual({ ...request }, { id: "abcde_12-34", mode: "full", resolution: 720, progress: true });
native.onMessage.emit({ state: "timeout" });
assert.match(progress.textContent, /остановлена/);
const probe = elements.find(el => el.textContent === "Проверить связь");
probe.onclick({ isTrusted: true });
assert.equal(request.mode, "check");
assert.equal(request.id, "abcde_12-34");
native.onMessage.emit({ state: "proxy502" });
assert.match(progress.textContent, /502/);
assert.match(progress.textContent, /прокси/i);
probe.onclick({ isTrusted: true });
native.onMessage.emit({ state: "available" });
assert.match(progress.textContent, /доступ/i);
clip.onclick();
location.href = "https://www.youtube.com/watch?v=abcde_12-35";
tick();
assert(!download.disabled && download.textContent.includes("целиком"));
assert(start.textContent.endsWith("0.000"));
console.log("Passed Chrome marker, connection, progress, save, cancel and navigation checks");
