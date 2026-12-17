"use strict";

const list = document.getElementById("videos");
const refresh = document.getElementById("refresh");
const openVideo = document.getElementById("open-video");
const openPublished = document.getElementById("open-published");
const openEmbed = document.getElementById("open-embed");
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
    continueBrowser.disabled = busy || !rawPageUrl;
}

async function inspect() {
    const [frame] = await extension.scripting.executeScript({
        target: { tabId }, files: ["public-link.js", "inspect-videos.js"]
    });
    if (frame?.result?.pageUrl !== pageUrl) throw new Error("Page changed");
    return { ...frame.result, documentId: frame.documentId };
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
    entries = [];
    list.replaceChildren();
    statusLine.textContent = "Активная страница изменилась. Откройте расширение снова.";
}

function canKeepSelection(a, b) {
    return a?.url && a.kind === b?.kind && a.url === b.url &&
        (a.kind !== "published" || a.revision === b.revision);
}

function showEntries(result) {
    const previous = selectedEntry();
    const previousIndex = list.selectedIndex;
    entries = [
        ...result.videos.map(item => {
            if (item.kind === "published") {
                const url = uaiPublishedMediaUrl(item.url);
                if (url && typeof item.revision === "string")
                    return { ...item, url };
                return { ...item, kind: "video", url: null, reason: "stream" };
            }
            return { ...item, kind: "video", url: uaiPublicUrl(item.url, true) };
        }),
        ...result.embeds.map(item => ({ kind: "embed", url: uaiPublicEmbedUrl(item.url) })).filter(item => item.url)
    ];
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
        const playing = entry.playing ? " · воспроизводится" : "";
        list.add(new Option(`Видео ${++videoNumber}${size}${playing} · ${description}${formatHint}`, String(i)));
    }
    const playing = entries.findIndex(entry => entry.kind !== "embed" && entry.url && entry.playing);
    const usable = entries.findIndex(entry => entry.kind !== "embed" && entry.url);
    const matches = entries.flatMap((entry, i) => canKeepSelection(previous, entry) ? [i] : []);
    if (matches.includes(previousIndex)) list.selectedIndex = previousIndex;
    else if (matches.length === 1) list.selectedIndex = matches[0];
    else list.selectedIndex = playing >= 0 ? playing : usable >= 0 ? usable : entries.length ? 0 : -1;
    describeSelection(result.hiddenFrames);
}

function describeSelection(hiddenFrames = false) {
    const entry = selectedEntry();
    if (entry?.kind === "embed") {
        statusLine.textContent = "Это объявленный адрес встроенной страницы, не видео. Ее можно открыть в браузере и снова проверить расширением; отдельное воспроизведение не гарантируется.";
    } else if (entry?.kind === "published") {
        statusLine.textContent = /\.uap-mse\.json$/iu.test(new URL(entry.url).pathname)
            ? "Страница предоставила список открытых фрагментов. Плеер проверит их перед воспроизведением. При отказе можно вернуться к этой вкладке."
            : "Страница предоставила публичный адрес этого видео. Ultimate AI Player проверит его в отдельном сеансе.";
    } else if (entry?.url) {
        statusLine.textContent = "Выберите видео и подтвердите передачу в Ultimate AI Player.";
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

async function refreshEntries(initial = false) {
    if (busy) return;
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
        }
        if (!await isCurrentPage()) {
            invalidatePage();
            return;
        }
        if (!pageUrl) {
            statusLine.textContent = "Адрес этой страницы нельзя передать в плеер. Продолжите просмотр в браузере.";
            return;
        }
        statusLine.textContent = "Ищем видео в активной вкладке…";
        const result = await inspect();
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
    }
}

async function openSelection(kind) {
    if (busy || !pageUrl) return;
    const index = list.selectedIndex;
    const selected = selectedEntry();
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
            const candidates = [...current.videos, ...current.embeds];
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
            await extension.tabs.create({ url, active: true });
            statusLine.textContent = "Встроенная страница открыта в браузере. Если на ней доступно видео, откройте расширение на новой вкладке.";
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
openPage.addEventListener("click", () => void openSelection("page"));
continueBrowser.addEventListener("click", () => void continueInBrowser());
void refreshEntries(true);
