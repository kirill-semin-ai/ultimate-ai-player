"use strict";

(() => {
    // The activeTab grant covers the top page. DOM access to a child requires
    // the browser's same-origin check. Never inject into third-party frames.
    const documents = [document];
    const videos = [];
    let hiddenFrames = false;
    for (let i = 0; i < documents.length && videos.length < 32; i++) {
        const doc = documents[i];
        for (const video of doc.getElementsByTagName("video")) {
            if (videos.length === 32) break;
            let reason = null;
            let url = null;
            if (video.mediaKeys) reason = "drm";
            else if (video.srcObject || video.currentSrc.startsWith("blob:")) reason = "stream";
            else if (!(url = uaiPublicUrl(video.currentSrc, true))) reason = "unavailable";
            videos.push({ url, reason, width: video.videoWidth, height: video.videoHeight, playing: !video.paused && !video.ended });
        }
        const frames = doc.getElementsByTagName("iframe");
        for (let j = 0; j < Math.min(frames.length, 16); j++) {
            if (documents.length >= 16) break;
            try {
                const child = frames[j].contentDocument;
                if (child) documents.push(child);
                else hiddenFrames = true;
            } catch {
                hiddenFrames = true;
            }
        }
    }
    return { videos, hiddenFrames };
})();
