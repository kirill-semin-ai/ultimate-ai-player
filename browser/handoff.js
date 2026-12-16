"use strict";

const extension = globalThis.browser ?? globalThis.chrome;
const nativeHost = "org.kirill_semin_ai.ultimate_ai_player";

async function sendLink(raw, tabId, media = false) {
    const url = uaiPublicUrl(raw, media);
    let accepted = false;
    if (url) {
        try {
            const response = await extension.runtime.sendNativeMessage(nativeHost, { url });
            accepted = response?.accepted === true;
        } catch {
            // An unregistered or unavailable native host is reported to the user.
        }
    }
    if (tabId !== undefined) {
        try {
            await extension.action.setBadgeText({ tabId, text: accepted ? "OK" : "!" });
            await extension.action.setTitle({ tabId, title: accepted ? "Ссылка передана в Ultimate AI Player" :
                "Ссылка не передана. Проверьте публичный адрес и регистрацию плеера." });
        } catch {
            // The tab can close while the launcher starts.
        }
    }
    return accepted;
}
