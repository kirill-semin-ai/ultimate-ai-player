"use strict";

// Arguments point to the pinned Chrome for Testing executable and the unpacked release extension ZIP.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const http = require("node:http");
const { execFileSync, spawn, spawnSync } = require("node:child_process");
const { once } = require("node:events");
const { setTimeout: delay } = require("node:timers/promises");

const host = "org.kirill_semin_ai.ultimate_ai_player";
const id = "lgbmppdhcminikdagbdlamffkoednpek";
const [chrome, unpacked] = process.argv.slice(2);
const temp = fs.mkdtempSync(path.join(os.tmpdir(), "uai-chromium-"));
const ledger = path.join(temp, "received.ndjson");
const registered = [];

function registerReceiver() {
    // The test never replaces an existing registration or runs against an owner's Windows account.
    assert.equal(process.platform, "win32");
    assert.equal(process.env.GITHUB_ACTIONS, "true");
    assert.equal(process.env.UAI_BROWSER_RUNNER, "github-hosted");
    const source = path.join(temp, "Receiver.cs");
    const exe = path.join(temp, "Receiver.exe");
    fs.writeFileSync(source, `using System;
using System.IO;
using System.Text;
class Receiver {
    static int Main() {
        using (var r = new BinaryReader(Console.OpenStandardInput()))
        using (var w = new BinaryWriter(Console.OpenStandardOutput())) {
            int size = r.ReadInt32();
            if (size <= 0 || size > 16384) return 2;
            var bytes = r.ReadBytes(size);
            if (bytes.Length != size) return 2;
            File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"received.ndjson"),
                Encoding.UTF8.GetString(bytes) + Environment.NewLine);
            var reply = Encoding.UTF8.GetBytes("{\\"accepted\\":true}");
            w.Write(reply.Length); w.Write(reply); w.Flush();
        }
        return 0;
    }
}`);
    execFileSync(path.join(process.env.SystemRoot, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe"),
        ["/nologo", "/target:exe", "/out:" + exe, source]);
    const manifest = path.join(temp, "host.json");
    fs.writeFileSync(manifest, JSON.stringify({ name: host, description: "Isolated acceptance receiver",
        path: exe, type: "stdio", allowed_origins: ["chrome-extension://" + id + "/"] }));
    for (const vendor of ["Google\\Chrome", "Google\\Chrome for Testing", "Chromium"]) {
        const key = "HKCU\\Software\\" + vendor + "\\NativeMessagingHosts\\" + host;
        for (const view of ["32", "64"])
            assert.equal(spawnSync("reg.exe", ["query", key, "/reg:" + view], {stdio: "ignore"}).status, 1,
                "The disposable account already has a host registration");
        execFileSync("reg.exe", ["add", key, "/ve", "/d", manifest, "/reg:64"]);
        registered.push(key);
    }
}

function devTools(browser) {
    let serial = 0, buffered = Buffer.alloc(0);
    const pending = new Map();
    browser.stdio[4].on("data", chunk => {
        buffered = Buffer.concat([buffered, chunk]);
        let end;
        while ((end = buffered.indexOf(0)) !== -1) {
            const message = JSON.parse(buffered.subarray(0, end).toString());
            buffered = buffered.subarray(end + 1);
            const complete = pending.get(message.id);
            if (complete) {
                pending.delete(message.id);
                complete(message);
            }
        }
    });
    return (method, params = {}, sessionId) => new Promise((resolve, reject) => {
        const index = ++serial;
        const timer = setTimeout(() => { pending.delete(index); reject(new Error(method + " timed out")); }, 18000);
        pending.set(index, response => {
            clearTimeout(timer);
            if (response.error) reject(new Error(method + ": " + response.error.message));
            else resolve(response.result);
        });
        browser.stdio[3].write(JSON.stringify({ id: index, method, params, sessionId }) + "\0");
    });
}

async function until(label, read) {
    const limit = Date.now() + 15000;
    do {
        const value = await read();
        if (value) return value;
        await delay(100);
    } while (Date.now() < limit);
    throw new Error(label + " did not appear");
}

const embedRoute = "/public/embed/42";
const episodeFragment = "#/episode/42";
const server = http.createServer((request, response) => {
    const port = server.address().port;
    const url = (label, route) => "http://" + label + ".uai.test:" + port + route;
    const video = (label, route = "/clip.mp4") => '<video src="' + url(label, route) + '"></video>';
    const embed = label => '<iframe allowfullscreen src="' + url(label, embedRoute + episodeFragment) + '"></iframe>';
    let html;
    if (request.url === "/fixture") {
        html = video("first") + video("second") + '<iframe src="/nested"></iframe>' + embed("provider") +
            '<iframe allow="fullscreen http://other.uai.test" src="' + url("restricted", "/public/embed/42") + '"></iframe>' +
            '<iframe allowfullscreen src="' + url("signed", "/public/embed/42?sig=fixture") + '"></iframe>' +
            '<div id="openShadow"></div><div id="closedShadow"></div><script>' +
            'document.querySelector("#openShadow").attachShadow({mode:"open"}).innerHTML=' + JSON.stringify(video("open-shadow")) + ';' +
            'document.querySelector("#closedShadow").attachShadow({mode:"closed"}).innerHTML=' + JSON.stringify(video("closed-shadow")) + ';<\/script>';
    } else if (request.url === "/nested") html = '<iframe src="/inner"></iframe>';
    else if (request.url === "/inner") html = video("nested");
    else if (request.url === embedRoute) html = video("cross-private");
    if (html) {
        response.writeHead(200, {"Content-Type": "text/html; charset=utf-8"}); response.end(html);
    } else { response.writeHead(404); response.end(); }
});

async function run() {
    assert.ok(chrome && unpacked, "Expected Chrome executable and unpacked extension paths");
    registerReceiver();
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    const port = server.address().port;
    const fixture = "http://page.uai.test:" + port + "/fixture";
    const browser = spawn(chrome, ["--headless=new", "--no-first-run", "--no-default-browser-check",
        "--enable-automation", "--remote-debugging-pipe", "--enable-unsafe-extension-debugging",
        "--user-data-dir=" + path.join(temp, "profile"),
        "--host-resolver-rules=MAP *.uai.test 127.0.0.1", "--proxy-bypass-list=*.uai.test", "about:blank"],
        {stdio: ["ignore", "ignore", "ignore", "pipe", "pipe"]});
    browser.on("error", console.error);
    const call = devTools(browser);
    async function evalIn(session, expression) {
        const reply = await call("Runtime.evaluate", {expression, awaitPromise:true, returnByValue:true}, session);
        if (reply.exceptionDetails) throw new Error(reply.exceptionDetails.text);
        return reply.result.value;
    }
    const received = () => fs.existsSync(ledger) ? fs.readFileSync(ledger, "utf8").trim().split(/\r?\n/u).map(s => JSON.parse(s)) : [];
    try {
        console.log("Testing " + (await call("Browser.getVersion")).product);
        assert.equal((await call("Extensions.loadUnpacked", {path: path.resolve(unpacked)})).id, id);
        const {targetId} = await call("Target.createTarget", {url: fixture});
        await call("Target.activateTarget", {targetId});
        const {sessionId: site} = await call("Target.attachToTarget", {targetId, flatten:true});
        await until("fixture, media selection and nested frames", () => evalIn(site,
            'location.pathname === "/fixture" && document.readyState === "complete" && !!document.querySelector("video")?.currentSrc && !!document.querySelector("iframe")?.contentDocument?.querySelector("iframe")?.contentDocument?.querySelector("video")?.currentSrc'));
        // TriggerAction takes the browser tab target, not its primary page target.
        const tabTarget = await until("active tab target", async () =>
            (await call("Target.getTargets", {filter: [{type: "tab"}, {exclude: true}]})).targetInfos.find(t => t.url === fixture));
        await call("Extensions.triggerAction", {id, targetId:tabTarget.targetId});
        const popup = await until("toolbar popup", async () => (await call("Target.getTargets")).targetInfos.find(
            t => t.url === "chrome-extension://" + id + "/popup.html"));
        const {sessionId: chooser} = await call("Target.attachToTarget", {targetId:popup.targetId, flatten:true});
        const ui = expr => evalIn(chooser, expr);
        const options = () => ui('[...document.querySelectorAll("#videos option")].map(o=>o.textContent)');
        const initial = await until("initial scan", async () => { const rows = await options(); return rows.length && rows; });
        console.log("Real toolbar scan:", initial);
        for (const label of ["first","second","nested","open-shadow","provider"])
            assert.ok(initial.some(row => row.includes(label + ".uai.test")), "Expected " + label);
        for (const label of ["cross-private","closed-shadow","restricted","signed"])
            assert.ok(initial.every(row => !row.includes(label + ".uai.test")), "Must not inspect " + label);
        assert.deepEqual(received(), []);
        const click = button => ui('document.getElementById(' + JSON.stringify(button) + ').click()');
        const select = label => ui('(()=>{const s=document.getElementById("videos"); s.selectedIndex=[...s.options].findIndex(o=>o.textContent.includes(' + JSON.stringify(label + ".uai.test") + ')); s.dispatchEvent(new Event("change")); return s.selectedIndex})()');
        assert.ok(await select("second") >= 0);
        await evalIn(site, 'document.querySelectorAll("video")[1].src="http://late.uai.test:' + port + '/episode.webm"');
        await until("replacement currentSrc", () => evalIn(site, 'document.querySelectorAll("video")[1].currentSrc.includes("late.uai.test")'));
        await click("open-video");
        await until("stale-source notice", () => ui('document.getElementById("status").textContent.includes("Источник изменился")'));
        assert.deepEqual(received(), []);
        await click("refresh");
        await until("refreshed selection", async () => (await options()).some(row => row.includes("late.uai.test")));
        assert.ok(await select("late") >= 0);
        await click("open-video");
        await until("native receipt", () => received().length === 1);
        await until("native acknowledgement", () => ui('document.getElementById("status").textContent.includes("Адрес передан")'));
        await click("open-page");
        await until("page fallback receipt", () => received().length === 2);
        assert.deepEqual(received(), [{url:"http://late.uai.test:" + port + "/episode.webm"}, {url:fixture}]);
        await until("page acknowledgement", () => ui('!document.getElementById("open-page").disabled'));
        assert.ok(await select("provider") >= 0);
        await click("open-embed");
        await until("separate public embed tab", async () => (await call("Target.getTargets")).targetInfos.some(
            t => t.type === "page" && t.url === "http://provider.uai.test:" + port + embedRoute + episodeFragment));
        assert.equal(received().length, 2);
        console.log("PASS Chromium action, same-origin frames, open/closed shadow, refresh, stale source rejection, explicit native media/page and separate embed tab.");
    } finally {
        const exit = browser.pid && browser.exitCode === null && browser.signalCode === null ? once(browser, "exit") : Promise.resolve();
        try { await call("Browser.close"); } catch { browser.kill(); }
        await exit;
    }
}

run().catch(error => { console.error(error); process.exitCode = 1; }).finally(() => {
    if (server.listening) server.close();
    for (const key of registered.reverse()) execFileSync("reg.exe", ["delete", key, "/f", "/reg:64"]);
    fs.rmSync(temp, {recursive:true, force:true, maxRetries:4, retryDelay:250});
});
