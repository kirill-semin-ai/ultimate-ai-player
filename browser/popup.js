"use strict";

const list = document.getElementById("videos");
const refresh = document.getElementById("refresh");
const openVideo = document.getElementById("open-video");
const openEmbed = document.getElementById("open-embed");
const openPage = document.getElementById("open-page");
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
    openEmbed.disabled = busy || !pageUrl || entry?.kind !== "embed" || !entry?.url;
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
    return tab?.id === tabId && tab.url === rawPageUrl && uaiPublicUrl(tab.url) === pageUrl;
}

function invalidatePage() {
    pageUrl = null;
    rawPageUrl = null;
    documentId = undefined;
    entries = [];
    list.replaceChildren();
    statusLine.textContent = "Активная страница изменилась. Откройте расширение снова.";
}

function canKeepSelection(a, b) {
    return a?.url && a.kind === b?.kind && a.url === b.url;
}

function showEntries(result) {
    const previous = selectedEntry();
    const previousIndex = list.selectedIndex;
    entries = [
        ...result.videos.map(item => ({ ...item, kind: "video", url: uaiPublicUrl(item.url, true) })),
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
        const description = entry.reason || !entry.url ? reasons[entry.reason] ?? reasons.unavailable : new URL(entry.url).hostname;
        const size = entry.width && entry.height ? ` · ${entry.width}×${entry.height}` : "";
        const playing = entry.playing ? " · воспроизводится" : "";
        list.add(new Option(`Видео ${++videoNumber}${size}${playing} · ${description}`, String(i)));
    }
    const playing = entries.findIndex(entry => entry.kind === "video" && entry.url && entry.playing);
    const usable = entries.findIndex(entry => entry.kind === "video" && entry.url);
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
    } else if (entry?.url) {
        statusLine.textContent = "Выберите видео и подтвердите передачу в Ultimate AI Player.";
    } else if (entry) {
        const reason = reasons[entry.reason] ?? reasons.unavailable;
        statusLine.textContent = "Передача недоступна — " + reason + ". Начните просмотр, обновите список или передайте исходную страницу."
            + (entries.some(item => item.kind === "embed") ? " Можно также выбрать встроенную страницу." : "");
    } else if (hiddenFrames) {
        statusLine.textContent = "Встроенные плееры другого сайта недоступны расширению. Можно передать исходную страницу.";
    } else {
        statusLine.textContent = "Видео пока не найдено. Начните просмотр, затем обновите список или передайте исходную страницу.";
    }
}

async function refreshEntries(initial = false) {
    if (busy) return;
    busy = true;
    updateButtons();
    try {
        if (initial) {
            const tab = await activeTab();
            pageUrl = uaiPublicUrl(tab?.url);
            if (!pageUrl || !Number.isInteger(tab?.id)) {
                pageUrl = null;
                statusLine.textContent = "Выберите вкладку с публичным адресом HTTP или HTTPS без данных доступа.";
                return;
            }
            tabId = tab.id;
            rawPageUrl = tab.url;
        }
        if (!await isCurrentPage()) {
            invalidatePage();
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
        statusLine.textContent = "Браузер ограничил доступ к плееру. Можно обновить список или передать публичную страницу.";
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
            url = kind === "embed" ? uaiPublicEmbedUrl(match.url) : uaiPublicUrl(match.url, true);
            if (!url || url !== selected.url) {
                statusLine.textContent = "Источник недоступен. Обновите список.";
                return;
            }
        }
        if (kind === "embed") {
            await extension.tabs.create({ url, active: true });
            statusLine.textContent = "Встроенная страница открыта в браузере. Если на ней доступно видео, откройте расширение на новой вкладке.";
        } else {
            statusLine.textContent = await sendLink(url, tabId, kind === "video")
                ? "Адрес передан. В Ultimate AI Player подтвердите открытие и нажмите «Смотреть»."
                : "Не удалось передать ссылку. Проверьте установку плеера и регистрацию браузерного хоста.";
        }
    } catch {
        if (pageUrl && !await isCurrentPage().catch(() => false)) invalidatePage();
        else statusLine.textContent = "Источник недоступен. Обновите список или передайте исходную страницу.";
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
openEmbed.addEventListener("click", () => void openSelection("embed"));
openPage.addEventListener("click", () => void openSelection("page"));
void refreshEntries(true);
