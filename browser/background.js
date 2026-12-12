"use strict";

const extension = globalThis.browser ?? globalThis.chrome;
const host = "org.kirill_semin_ai.ultimate_ai_player";

function browserUrl(value) {
    if (typeof value !== "string" || value.length > 8192 || /[\\\u0000-\u001f\u007f]/u.test(value)) {
        return null;
    }
    try {
        const url = new URL(value);
        return (url.protocol === "http:" || url.protocol === "https:") &&
            !url.username && !url.password && url.href.length <= 8192 ? url.href : null;
    } catch {
        return null;
    }
}

async function showResult(tabId, accepted) {
    if (tabId === undefined) {
        return;
    }
    try {
        await extension.action.setBadgeText({ tabId, text: accepted ? "OK" : "!" });
        await extension.action.setTitle({
            tabId,
            title: accepted ? "Ссылка передана в Ultimate AI Player" :
                "Ссылка не передана. Проверьте HTTP/HTTPS и установку Native Messaging Host."
        });
    } catch {
        // The tab may have closed while the host was starting.
    }
}

async function send(raw, tabId) {
    const url = browserUrl(raw);
    if (url === null) {
        await showResult(tabId, false);
        return;
    }
    try {
        const response = await extension.runtime.sendNativeMessage(host, { url });
        await showResult(tabId, response?.accepted === true);
    } catch {
        await showResult(tabId, false);
    }
}

extension.runtime.onInstalled.addListener(() => {
    extension.contextMenus.create({
        id: "open-page",
        title: "Открыть страницу в Ultimate AI Player",
        contexts: ["page"],
        documentUrlPatterns: ["http://*/*", "https://*/*"]
    });
    extension.contextMenus.create({
        id: "open-link",
        title: "Открыть ссылку в Ultimate AI Player",
        contexts: ["link"],
        targetUrlPatterns: ["http://*/*", "https://*/*"]
    });
});

extension.contextMenus.onClicked.addListener((event, tab) => {
    if (event.menuItemId === "open-link" || event.menuItemId === "open-page") {
        void send(event.menuItemId === "open-link" ? event.linkUrl : event.pageUrl, tab?.id);
    }
});

extension.action.onClicked.addListener(tab => {
    void send(tab.url, tab.id);
});
