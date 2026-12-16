"use strict";

const list = document.getElementById("videos");
const openVideo = document.getElementById("open-video");
const openPage = document.getElementById("open-page");
const statusLine = document.getElementById("status");
const reasons = {
    drm: "защищённое видео (DRM)",
    stream: "внутренний поток браузера (blob/MediaSource)",
    unavailable: "публичный адрес не выбран или содержит временные параметры"
};
let tabId;
let pageUrl;
let entries = [];
let busy = false;

function updateButtons() {
    openPage.disabled = busy || !pageUrl;
    openVideo.disabled = busy || !entries[list.selectedIndex]?.url;
}

async function inspect() {
    const [frame] = await extension.scripting.executeScript({
        target: { tabId }, files: ["public-link.js", "inspect-videos.js"]
    });
    return frame.result;
}

async function activeTab() {
    const [tab] = await extension.tabs.query({ active: true, currentWindow: true });
    return tab;
}

async function initialize() {
    try {
        const tab = await activeTab();
        pageUrl = uaiPublicUrl(tab?.url);
        if (!pageUrl) {
            statusLine.textContent = "Выберите вкладку с публичным адресом HTTP или HTTPS без данных доступа.";
            return;
        }
        tabId = tab.id;
        const { videos, hiddenFrames } = await inspect();
        entries = videos;
        for (const [i, video] of entries.entries()) {
            const description = video.reason ? reasons[video.reason] : new URL(video.url).hostname;
            const size = video.width && video.height ? ` · ${video.width}×${video.height}` : "";
            const playing = video.playing ? " · воспроизводится" : "";
            list.add(new Option(`Видео ${i + 1}${size}${playing} · ${description}`, String(i)));
        }
        if (entries.length) {
            const playing = entries.findIndex(v => v.url && v.playing);
            const usable = entries.findIndex(v => v.url);
            list.selectedIndex = playing >= 0 ? playing : Math.max(0, usable);
            list.disabled = false;
        }
        if (entries.some(v => v.url)) statusLine.textContent = "Выберите видео и подтвердите передачу в плеер.";
        else if (entries.length) statusLine.textContent = "У видео нет доступного прямого адреса. Плеер может проверить исходную страницу.";
        else if (hiddenFrames) statusLine.textContent = "Встроенный плеер другого сайта недоступен расширению. Можно передать страницу.";
        else statusLine.textContent = "Видео пока не найдено. Начните просмотр и откройте расширение снова или передайте страницу.";
    } catch {
        statusLine.textContent = "Браузер ограничил доступ к плееру. Можно передать публичную страницу.";
    } finally {
        updateButtons();
    }
}

async function openSelection(media) {
    if (busy) return;
    const selected = list.selectedIndex;
    busy = true;
    updateButtons();
    try {
        const tab = await activeTab();
        if (tab?.id !== tabId || uaiPublicUrl(tab.url) !== pageUrl) {
            statusLine.textContent = "Активная страница изменилась. Откройте расширение снова.";
            return;
        }
        let url = pageUrl;
        if (media) {
            const current = await inspect();
            url = current.videos[selected]?.url;
            if (!url || url !== entries[selected]?.url) {
                statusLine.textContent = "Источник видео изменился. Откройте расширение снова или передайте страницу.";
                return;
            }
        }
        statusLine.textContent = await sendLink(url, tabId, media)
            ? "Ссылка передана. Подтвердите открытие в Ultimate AI Player."
            : "Не удалось передать ссылку. Проверьте установку плеера и регистрацию браузерного хоста.";
    } catch {
        statusLine.textContent = "Источник недоступен. Откройте расширение снова или передайте страницу.";
    } finally {
        busy = false;
        updateButtons();
    }
}

list.addEventListener("change", () => {
    const reason = entries[list.selectedIndex]?.reason;
    statusLine.textContent = reason ? "Передача недоступна — " + reasons[reason] + ". Можно передать страницу."
        : "Выберите «Открыть выбранное видео» для передачи.";
    updateButtons();
});
openVideo.addEventListener("click", () => void openSelection(true));
openPage.addEventListener("click", () => void openSelection(false));
void initialize();
