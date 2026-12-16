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
