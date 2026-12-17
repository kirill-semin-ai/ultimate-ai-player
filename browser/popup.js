"use strict";

const list = document.getElementById("videos");
const refresh = document.getElementById("refresh");
const openVideo = document.getElementById("open-video");
const openPublished = document.getElementById("open-published");
const openEmbed = document.getElementById("open-embed");
const embedNote = document.getElementById("embed-check-note");
const inspectEmbed = document.getElementById("inspect-embed");
const revokeAccess = document.getElementById("revoke-frame-access");
const openPage = document.getElementById("open-page");
const continueBrowser = document.getElementById("continue-browser");
const statusLine = document.getElementById("status");
const reasons = {
    drm: "защищённое видео (DRM)",
    stream: "внутренний поток браузера (blob/MediaSource)",
    notStarted: "источник ещё не выбран браузером",
    unavailable: "прямой публичный адрес недоступен или содержит временные параметры"
};
let tabId;
let rawPageUrl;
let pageUrl;
let documentId;
let entries = [];
let busy = false;
let scopedEmbed = null;
let grantedScopes = [];
let discoverTimer;
let attempts = 0;
let openedEmbed = false;
const supportedPlayerPermissions = extension.runtime.getManifest?.().optional_host_permissions ?? [];
function supportedFramePermission(entry) {
    if (!extension.permissions || !supportedPlayerPermissions.length) return null;
    const pattern = uaiFramePermission(entry);
    return supportedPlayerPermissions.includes(pattern) ? pattern : null;
}

function selectedEntry() {
    return entries[list.selectedIndex];
}

function updateButtons() {
    const entry = selectedEntry();
    list.disabled = busy || !entries.length;
    refresh.disabled = busy || !pageUrl;
    openPage.disabled = busy || !pageUrl;
    openVideo.disabled = busy || !pageUrl || entry?.kind !== "video" || !entry?.url;
    openVideo.hidden = entry?.kind === "published";
    openPublished.disabled = busy || !pageUrl || entry?.kind !== "published" || !entry?.url;
    openPublished.hidden = entry?.kind !== "published";
    openEmbed.disabled = busy || !pageUrl || entry?.kind !== "embed" || !entry?.url;
    embedNote.hidden = entry?.kind !== "embed" && !openedEmbed;
    if (openedEmbed) embedNote.textContent = "Проверяется вкладка встроенного плеера. Для неё действует временный доступ Brave.";
    const framePermission = supportedFramePermission(entry);
    inspectEmbed.hidden = !framePermission;
    inspectEmbed.disabled = busy || !pageUrl || !framePermission;
    if (framePermission) inspectEmbed.textContent = "Проверить плеер на " + new URL(entry.url).hostname;
    revokeAccess.hidden = !grantedScopes.length;
    revokeAccess.disabled = busy || !grantedScopes.length;
    continueBrowser.disabled = busy || !rawPageUrl;
}

async function inspectDocument(target, expectedUrl) {
    const [frame] = await extension.scripting.executeScript({
        target, world: "ISOLATED", files: ["public-link.js", "inspect-videos.js"]
    });
    if (frame?.result?.pageUrl !== expectedUrl) throw new Error("Page changed");
    return { ...frame.result, documentId: frame.documentId };
}

async function inspect() {
    const result = await inspectDocument({ tabId }, pageUrl);
    if (!scopedEmbed) return result;
    const candidate = result.embeds.find(embed => uaiSameFrame(scopedEmbed, embed));
    if (!candidate || !result.documentId || !await isCurrentPage()) return { ...result, scopeUnavailable: true };
    try {
        const match = await uaiLocateFrame(extension, tabId, pageUrl, candidate);
        if (!match || !await isCurrentPage()) return { ...result, scopeUnavailable: true };
        const target = { tabId, documentIds: [match.documentId] };
        const inside = await inspectDocument(target, uaiPublicUrl(candidate.url));
        const rechecked = await uaiLocateFrame(extension, tabId, pageUrl, candidate);
        const top = await inspectDocument({ tabId }, pageUrl);
        if (inside.documentId !== match.documentId || rechecked?.documentId !== match.documentId ||
            rechecked.frameId !== match.frameId || top.documentId !== result.documentId ||
            !top.embeds.some(embed => uaiSameFrame(candidate, embed)) || !await isCurrentPage()) {
            return { ...top, scopeUnavailable: true };
        }
        const scoped = inside.videos.map(video => ({
            ...video, frameDocumentId: match.documentId, frameHost: new URL(candidate.url).hostname
        }));
        return { ...top, videos: [...scoped, ...top.videos], scopeEmpty: !scoped.some(video => video.url) };
    } catch {
        return { ...result, scopeUnavailable: true };
    }
}

async function activeTab() {
    const [tab] = await extension.tabs.query({ active: true, currentWindow: true });
    return tab;
}

async function isCurrentPage() {
    const tab = await activeTab();
    // Fragments can select episodes in single-page applications. Compare the
    // raw browser URL in memory, but send only the sanitized public URL.
    return tab?.id === tabId && tab.url === rawPageUrl && (!tab.pendingUrl || tab.pendingUrl === rawPageUrl);
}

function invalidatePage() {
    tabId = undefined;
    pageUrl = null;
    rawPageUrl = null;
    documentId = undefined;
    scopedEmbed = null;
    openedEmbed = false;
    stopDiscovery();
    entries = [];
    list.replaceChildren();
    statusLine.textContent = "Активная страница изменилась. Откройте расширение снова.";
}

function canKeepSelection(a, b) {
    return a?.url && a.kind === b?.kind && a.url === b.url &&
        a.frameDocumentId === b.frameDocumentId &&
        (a.kind !== "published" || a.revision === b.revision);
}

function validatedEntries(result) {
    return [
        ...result.videos.map(item => {
            if (item.kind === "published") {
                const url = uaiPublishedMediaUrl(item.url);
                if (url && typeof item.revision === "string")
                    return { ...item, url };
                return { ...item, kind: "video", url: null, reason: "stream" };
            }
            return { ...item, kind: "video", url: uaiPublicUrl(item.url, true) };
        }),
        ...result.embeds.map(item => ({ ...item, kind: "embed", url: uaiPublicEmbedUrl(item.url) })).filter(item => item.url)
    ];
}

function showEntries(result, preferScoped = false) {
    const previous = selectedEntry();
    const previousIndex = list.selectedIndex;
    entries = validatedEntries(result);
    documentId = result.documentId;
    list.replaceChildren();
    let videoNumber = 0;
    let embedNumber = 0;
    for (const [i, entry] of entries.entries()) {
        if (entry.kind === "embed") {
            list.add(new Option(`Встроенная страница ${++embedNumber} · ${new URL(entry.url).hostname}`, String(i)));
            continue;
        }
        const source = !entry.reason && entry.url ? new URL(entry.url) : null;
        const description = entry.kind === "published" ? `опубликованный поток · ${source.hostname}` :
            source?.hostname ?? reasons[entry.reason] ?? reasons.unavailable;
        let formatHint = "";
        if (source && /\.m3u8$/iu.test(source.pathname)) formatHint = " · возможно, HLS";
        else if (source && /\.mpd$/iu.test(source.pathname)) formatHint = " · возможно, DASH";
        else if (entry.kind === "published" && source && /\.uap-mse\.json$/iu.test(source.pathname))
            formatHint = " · MediaSource";
        const size = entry.width && entry.height ? ` · ${entry.width}×${entry.height}` : "";
        const playing = entry.playing ? " · воспроизводится" : entry.declared ? " · объявлено страницей" : "";
        const frame = entry.frameHost ? ` · плеер ${entry.frameHost}` : "";
        list.add(new Option(`Видео ${++videoNumber}${size}${playing} · ${description}${formatHint}${frame}`, String(i)));
    }
    const score = entry => !entry.url || entry.kind === "embed" ? 0 :
        (preferScoped && entry.frameDocumentId ? 8 : 0) + (entry.playing ? 4 : entry.declared ? 1 : 2);
    const best = entries.reduce((index, entry, i) =>
        score(entry) > (index < 0 ? 0 : score(entries[index])) ? i : index, -1);
    const matches = entries.flatMap((entry, i) => canKeepSelection(previous, entry) ? [i] : []);
    const preferNew = (preferScoped && best >= 0 && !!entries[best].frameDocumentId) ||
        (previous?.declared && best >= 0 && !entries[best].declared);
    if (!preferNew && matches.includes(previousIndex)) list.selectedIndex = previousIndex;
    else if (!preferNew && matches.length === 1) list.selectedIndex = matches[0];
    else list.selectedIndex = best >= 0 ? best : entries.length ? 0 : -1;
    if (result.scopeUnavailable)
        statusLine.textContent = "Не удалось подтвердить выбранный кадр. Возможно, он ещё загружается, сменил адрес или браузер ограничил доступ. Откройте встроенную страницу отдельно либо вернитесь к просмотру.";
    else if (result.scopeEmpty)
        statusLine.textContent = "Во встроенном плеере пока нет доступного публичного источника. Запустите видео на странице и обновите список.";
    else describeSelection(result.hiddenFrames);
}

function describeSelection(hiddenFrames = false) {
    const entry = selectedEntry();
    if (entry?.kind === "embed") {
        statusLine.textContent = supportedFramePermission(entry)
            ? "Браузер может запросить доступ к этому HTTPS-сайту. Разрешение действует до отзыва. Расширение проверяет выбранный кадр на текущей вкладке."
            : "Откройте плеер в отдельной вкладке и нажмите в ней значок расширения. Если плеер работает только внутри сайта, продолжите просмотр там.";
    } else if (entry?.kind === "published") {
        statusLine.textContent = /\.uap-mse\.json$/iu.test(new URL(entry.url).pathname)
            ? "Страница предоставила список открытых фрагментов. Плеер проверит их перед воспроизведением. При отказе можно вернуться к этой вкладке."
            : "Страница предоставила публичный адрес этого видео. Ultimate AI Player проверит его в отдельном сеансе.";
    } else if (entry?.url) {
        statusLine.textContent = entry.declared
            ? "Страница объявила этот источник. Ultimate AI Player проверит, доступен ли он без входа."
            : "Выберите видео и подтвердите передачу в Ultimate AI Player.";
    } else if (entry) {
        const reason = reasons[entry.reason] ?? reasons.unavailable;
        const next = entry.reason === "notStarted"
            ? "Продолжите в браузере, запустите видео и откройте расширение снова."
            : "Чтобы вернуться к просмотру на этой вкладке, нажмите «Продолжить в браузере».";
        statusLine.textContent = `Передача видео недоступна (${reason}). ${next}`;
    } else if (hiddenFrames) {
        statusLine.textContent = "Расширение не видит видео во встроенном плеере другого сайта. Продолжите просмотр в браузере.";
    } else {
        statusLine.textContent = "Видео пока не найдено. Продолжите в браузере, запустите видео и откройте расширение снова.";
    }
}

function stopDiscovery() {
    if (discoverTimer !== undefined) clearTimeout(discoverTimer);
    discoverTimer = undefined;
}

function scheduleDiscovery(result) {
    if (attempts <= 0 || !result || typeof setTimeout !== "function") return;
    if (!result.scopeUnavailable && !result.scopeEmpty && entries.some(entry =>
        entry.kind !== "embed" && entry.url && !entry.declared)) return;
    if (entries.length && entries.every(entry => entry.reason === "drm")) return;
    attempts--;
    discoverTimer = setTimeout(() => {
        discoverTimer = undefined;
        void refreshEntries(false, true);
    }, 750);
}

async function updatePermissions() {
    if (!extension.permissions) return;
    const granted = await Promise.all(supportedPlayerPermissions.map(pattern =>
        extension.permissions.contains({ origins: [pattern] }).catch(() => false)));
    grantedScopes = supportedPlayerPermissions.filter((_, index) => granted[index]);
}

async function refreshEntries(initial = false, automatic = false) {
    if (busy) return;
    stopDiscovery();
    if (!automatic) attempts = 5;
    let result;
    busy = true;
    updateButtons();
    try {
        if (initial) {
            const tab = await activeTab();
            if (!Number.isInteger(tab?.id) || !tab.url) {
                statusLine.textContent = "Выберите вкладку с публичным адресом HTTP или HTTPS без данных доступа.";
                return;
            }
            tabId = tab.id;
            rawPageUrl = tab.url;
            pageUrl = uaiPublicUrl(rawPageUrl);
            if (pageUrl) {
                try {
                    const reply = await extension.runtime.sendMessage({ type: "consume-embed-check", tabId });
                    openedEmbed = reply?.recognized === true;
                } catch {
                    // The ordinary activeTab chooser works without the in-memory note.
                }
            }
            await updatePermissions();
        }
        if (!await isCurrentPage()) {
            invalidatePage();
            return;
        }
        if (!pageUrl) {
            statusLine.textContent = "Адрес этой страницы нельзя передать в плеер. Продолжите просмотр в браузере.";
            return;
        }
        if (!automatic) statusLine.textContent = "Ищем видео в активной вкладке…";
        result = await inspect();
        if (!await isCurrentPage()) {
            invalidatePage();
            return;
        }
        showEntries(result);
    } catch {
        if (pageUrl && !await isCurrentPage().catch(() => false)) {
            invalidatePage();
            return;
        }
        entries = [];
        documentId = undefined;
        list.replaceChildren();
        statusLine.textContent = "Расширение не получило доступ к видео. Можно обновить список или продолжить в браузере.";
    } finally {
        busy = false;
        updateButtons();
        scheduleDiscovery(result);
    }
}

async function inspectSelectedEmbed() {
    const selected = selectedEntry();
    const pattern = supportedFramePermission(selected);
    if (busy || !pageUrl || !pattern) return;
    stopDiscovery();
    busy = true;
    updateButtons();
    let result;
    try {
        // Chromium requires the original popup click, before any asynchronous check.
        const granted = await extension.permissions.request({ origins: [pattern] });
        await updatePermissions();
        if (!await isCurrentPage()) return invalidatePage();
        if (!granted) {
            statusLine.textContent = "Доступ к встроенному плееру не предоставлен. Откройте его отдельно или продолжите просмотр в Brave.";
            return;
        }
        scopedEmbed = selected;
        attempts = 5;
        result = await inspect();
        if (!await isCurrentPage()) return invalidatePage();
        showEntries(result, true);
    } catch {
        statusLine.textContent = "Brave не смог подтвердить доступ к этому кадру. Откройте его отдельно или продолжите просмотр.";
    } finally {
        busy = false;
        updateButtons();
        scheduleDiscovery(result);
    }
}

async function revokeFrameAccess() {
    if (busy || !grantedScopes.length) return;
    stopDiscovery();
    busy = true;
    updateButtons();
    try {
        await extension.permissions.remove({ origins: grantedScopes });
        await updatePermissions();
        scopedEmbed = null;
        if (pageUrl && await isCurrentPage()) showEntries(await inspect());
        else invalidatePage();
        statusLine.textContent = grantedScopes.length ? "Проверьте доступ расширения на странице настроек Brave." :
            "Доступ к сторонним плеерам отозван.";
    } catch {
        statusLine.textContent = "Не удалось отозвать доступ. Проверьте разрешения расширения в Brave.";
    } finally {
        busy = false;
        updateButtons();
    }
}

async function openSelection(kind) {
    if (busy || !pageUrl) return;
    const index = list.selectedIndex;
    const selected = selectedEntry();
    stopDiscovery();
    if (kind !== "page" && (selected?.kind !== kind || !selected.url)) return;
    busy = true;
    updateButtons();
    try {
        if (!await isCurrentPage()) {
            invalidatePage();
            return;
        }
        let url = pageUrl;
        if (kind !== "page") {
            const current = await inspect();
            // The selected row must still refer to the same URL and kind.
            // Avoid guessing which duplicate/moved/replaced item the user meant.
            const candidates = validatedEntries(current);
            const match = candidates[index];
            if (!await isCurrentPage()) {
                invalidatePage();
                return;
            }
            if ((documentId !== undefined && documentId !== current.documentId) || !canKeepSelection(selected, match)) {
                statusLine.textContent = "Источник изменился. Обновите список и выберите нужную запись снова.";
                return;
            }
            url = kind === "embed" ? uaiPublicEmbedUrl(match.url) :
                kind === "published" ? uaiPublishedMediaUrl(match.url) : uaiPublicUrl(match.url, true);
            if (!url || url !== selected.url) {
                statusLine.textContent = "Источник недоступен. Обновите список.";
                return;
            }
        }
        if (kind === "embed") {
            const created = await extension.runtime.sendMessage({ type: "open-embed-check", url, tabId, sourceUrl: rawPageUrl });
            statusLine.textContent = created?.opened
                ? "Откройте меню Ultimate AI Player в новой вкладке."
                : "Не удалось открыть встроенный плеер. Продолжите просмотр в исходной вкладке.";
        } else {
            statusLine.textContent = await sendLink(url, tabId, kind === "video" || kind === "published")
                ? "Адрес передан. В Ultimate AI Player подтвердите открытие и нажмите «Смотреть»."
                : "Не удалось передать ссылку. Проверьте установку плеера и регистрацию браузерного хоста.";
        }
    } catch {
        if (pageUrl && !await isCurrentPage().catch(() => false)) invalidatePage();
        else statusLine.textContent = "Источник недоступен. Обновите список или продолжите в браузере.";
    } finally {
        busy = false;
        updateButtons();
    }
}

async function continueInBrowser() {
    if (busy || !rawPageUrl) return;
    busy = true;
    updateButtons();
    try {
        if (await isCurrentPage().catch(() => false)) window.close();
        else invalidatePage();
    } finally {
        busy = false;
        updateButtons();
    }
}

list.addEventListener("change", () => {
    if (busy) return;
    describeSelection();
    updateButtons();
});
refresh.addEventListener("click", () => void refreshEntries());
openVideo.addEventListener("click", () => void openSelection("video"));
openPublished.addEventListener("click", () => void openSelection("published"));
openEmbed.addEventListener("click", () => void openSelection("embed"));
inspectEmbed.addEventListener("click", () => void inspectSelectedEmbed());
revokeAccess.addEventListener("click", () => void revokeFrameAccess());
openPage.addEventListener("click", () => void openSelection("page"));
continueBrowser.addEventListener("click", () => void continueInBrowser());
void refreshEntries(true);
