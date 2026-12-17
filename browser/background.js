"use strict";

if (typeof importScripts === "function") importScripts("public-link.js", "handoff.js");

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
        void sendLink(event.menuItemId === "open-link" ? event.linkUrl : event.pageUrl, tab?.id);
    }
});

const embedChecks = new Map();
const embedCheckLifetime = 60_000;

async function openEmbedCheck(message) {
    const url = uaiPublicEmbedUrl(message.url);
    if (!url || !Number.isInteger(message.tabId)) return { opened: false };
    const source = await extension.tabs.get(message.tabId);
    if (!source.active || source.url !== message.sourceUrl || !uaiPublicUrl(source.url) ||
        (source.pendingUrl && source.pendingUrl !== source.url))
        return { opened: false };

    const tab = await extension.tabs.create({ url, active: true, windowId: source.windowId });
    if (!Number.isInteger(tab.id)) return { opened: false };
    const now = Date.now();
    for (const [id, check] of embedChecks)
        if (check.expiresAt <= now || embedChecks.size >= 8) embedChecks.delete(id);
    embedChecks.set(tab.id, { url, expiresAt: now + embedCheckLifetime });
    return { opened: true };
}

async function consumeEmbedCheck(message) {
    const check = embedChecks.get(message.tabId);
    if (!check) return { recognized: false };
    embedChecks.delete(message.tabId);
    const tab = await extension.tabs.get(message.tabId);
    return { recognized: tab.active && Date.now() < check.expiresAt && tab.url === check.url &&
        (!tab.pendingUrl || tab.pendingUrl === check.url) };
}

extension.runtime.onMessage.addListener((message, sender, reply) => {
    if (sender.id !== extension.runtime.id || sender.url !== extension.runtime.getURL("popup.html")) return;
    let operation;
    if (message?.type === "open-embed-check") operation = openEmbedCheck(message);
    else if (message?.type === "consume-embed-check") operation = consumeEmbedCheck(message);
    else return;
    operation.then(reply, () => reply({}));
    return true;
});
