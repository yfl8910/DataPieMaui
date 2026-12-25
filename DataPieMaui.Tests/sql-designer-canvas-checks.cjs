const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { spawn } = require("node:child_process");
const { pathToFileURL } = require("node:url");

(async () => {
    const browser = [
        "C:/Program Files/Google/Chrome/Application/chrome.exe",
        "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe"
    ].find(file => fs.existsSync(file));
    assert.ok(browser, "Install Chrome or Edge to run the canvas interaction checks.");
    const root = path.resolve(__dirname, "..");
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "datapie-canvas-"));
    const styles = ["workspace.css", "sql-workbench.css"].map(file => fs.readFileSync(path.join(root, "DataPieMaui/wwwroot", file), "utf8")).join("\n");
    const moduleUrl = "data:text/javascript;base64," + fs.readFileSync(path.join(root, "DataPieMaui/wwwroot/sql-design.js")).toString("base64");
    const first = "11111111-1111-1111-1111-111111111111", second = "22222222-2222-2222-2222-222222222222";
    const card = (id, x, title) => `<article class="sql-design-card sql-design-node" data-node="${id}" style="left:${x}px;top:16px">
        <div class="sql-design-card-heading sql-design-node-header"><button class="sql-design-grip">⠿</button><strong>${title}</strong></div>
        <div class="sql-design-columns">${["Id", "CustomerId", ...Array.from({ length: 15 }, (_, i) => "Field" + i)].map(field =>
            `<div class="sql-design-column"><label><input type="checkbox">${field}</label><button class="sql-design-port" data-table="${id}" data-field="${field}">○</button></div>`).join("")}</div>
    </article>`;
    const html = `<!doctype html><html><head><meta charset="utf-8"><style>${styles}</style></head><body style="padding:20px">
      <fieldset class="sql-designer"><div class="sql-design-scroll" style="width:1050px;height:550px"><div class="sql-design-stage"><div id="canvas" class="sql-design-canvas">
      <svg class="sql-design-wires"></svg>${card(first, 16, "Customers")}${card(second, 400, "Orders")}</div></div></div></fieldset>
      <script type="module">
      window.module = await import(${JSON.stringify(moduleUrl)});
      window.calls = [];
      window.receiver = { invokeMethodAsync: async (method, ...args) => {
          window.calls.push({ method, args });
          if (method === "ConnectFields") {
              const span = document.createElement("span"); span.hidden = true;
              Object.assign(span.dataset, { joinLeft: args[0], leftField: args[1], joinRight: args[2], rightField: args[3], leftJoin: "false" });
              document.getElementById("canvas").append(span);
          }
      }};
      module.attach("canvas", receiver); window.ready = true;
      </script></body></html>`;
    const harness = path.join(directory, "canvas.html");
    fs.writeFileSync(harness, html);
    const child = spawn(browser, ["--headless=new", "--disable-gpu", "--no-sandbox", "--no-first-run", "--no-default-browser-check", "--remote-debugging-port=0",
        "--user-data-dir=" + directory, pathToFileURL(harness).href], { windowsHide: true, stdio: ["ignore", "ignore", "pipe"] });
    let diagnostics = "";
    child.stderr.on("data", chunk => diagnostics += chunk.toString());
    let socket;
    try {
        const activePort = path.join(directory, "DevToolsActivePort");
        for (let i = 0; !fs.existsSync(activePort) && i < 150; i++) await new Promise(resolve => setTimeout(resolve, 100));
        assert.ok(fs.existsSync(activePort), "Headless browser did not start. " + diagnostics.slice(-1500));
        const port = fs.readFileSync(activePort, "utf8").split("\n")[0].trim();
        const pages = await (await fetch("http://127.0.0.1:" + port + "/json")).json();
        const page = pages.find(page => page.type === "page");
        socket = new WebSocket(page.webSocketDebuggerUrl);
        await new Promise((resolve, reject) => { socket.addEventListener("open", resolve); socket.addEventListener("error", reject); });
        let sequence = 0;
        const pending = new Map();
        socket.addEventListener("message", event => {
            const response = JSON.parse(event.data);
            const request = pending.get(response.id);
            if (!request) return;
            pending.delete(response.id);
            response.error ? request.reject(new Error(JSON.stringify(response.error))) : request.resolve(response.result);
        });
        const send = (method, params = {}) => new Promise((resolve, reject) => {
            const id = ++sequence;
            pending.set(id, { resolve, reject });
            socket.send(JSON.stringify({ id, method, params }));
        });
        const evaluate = async expression => {
            const result = await send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
            if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
            return result.result.value;
        };
        await send("Emulation.setDeviceMetricsOverride", { width: 1200, height: 900, deviceScaleFactor: 1, mobile: false });
        for (let i = 0; !(await evaluate("window.ready === true")) && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 100));
        assert.equal(await evaluate("window.ready"), true);
        const settle = () => new Promise(resolve => setTimeout(resolve, 100));
        const point = selector => evaluate(`(() => { const r = document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect(); return {x:r.left+r.width/2,y:r.top+r.height/2}; })()`);
        const mouse = (type, p, extra = {}) => send("Input.dispatchMouseEvent", { type, x: p.x, y: p.y, ...extra });
        const click = async p => { await mouse("mousePressed", p, { button: "left", buttons: 1, clickCount: 1 }); await mouse("mouseReleased", p, { button: "left", clickCount: 1 }); await settle(); };
        const drag = async (from, to) => {
            await mouse("mouseMoved", from);
            await mouse("mousePressed", from, { button: "left", buttons: 1, clickCount: 1 });
            await mouse("mouseMoved", { x: (from.x + to.x) / 2, y: (from.y + to.y) / 2 }, { buttons: 1 });
            await mouse("mouseMoved", to, { buttons: 1 });
            await mouse("mouseReleased", to, { button: "left", clickCount: 1 });
            await settle();
        };
        await settle();
        const header = await point(`[data-node="${first}"] strong`);
        await drag(header, { x: header.x + 48, y: header.y + 32 });
        assert.equal(await evaluate("calls.filter(c=>c.method==='MoveTable').length"), 1);
        assert.equal(await evaluate(`document.querySelector('[data-node="${first}"]').offsetLeft`), 64);
        const a = await point(`[data-table="${first}"][data-field="Id"]`);
        const b = await point(`[data-table="${second}"][data-field="CustomerId"]`);
        await drag(a, b);
        assert.deepEqual(await evaluate("calls.find(c=>c.method==='ConnectFields').args"), [first, "Id", second, "CustomerId"]);
        assert.equal(await evaluate("document.querySelectorAll('.sql-design-wire-hit').length"), 1);
        const linePoint = await evaluate("(() => { const p=document.querySelector('.sql-design-wire-hit'); const q=p.getPointAtLength(p.getTotalLength()/2); const r=p.ownerSVGElement.getBoundingClientRect(); return {x:q.x+r.left,y:q.y+r.top}; })()");
        await click(linePoint);
        assert.equal(await evaluate("calls.filter(c=>c.method==='SelectWire').length"), 1);
        await evaluate(`(() => {
            const menu=document.createElement("div");
            menu.className="sql-design-wire-menu";
            menu.style.cssText="left:704px;top:240px";
            menu.innerHTML='<div class="sql-design-card-heading sql-design-wire-header"><button class="sql-design-wire-grip">⠿</button><strong>Join fields</strong><button>×</button></div><label>Field<select><option value="Id">Id</option><option value="CustomerId">CustomerId</option></select></label>';
            document.getElementById("canvas").append(menu);
            module.attach("canvas",receiver);
        })()`);
        await settle();
        const tableMoveCount = await evaluate("calls.filter(c=>c.method==='MoveTable').length");
        const popupHeader = await point(".sql-design-wire-header strong");
        await drag(popupHeader, { x: popupHeader.x + 48, y: popupHeader.y + 32 });
        assert.deepEqual(await evaluate("calls.find(c=>c.method==='MoveWireMenu').args"), [752,272]);
        assert.equal(await evaluate("calls.filter(c=>c.method==='MoveTable').length"), tableMoveCount);
        await evaluate("document.querySelector('.sql-design-wire-grip').focus()");
        await send("Input.dispatchKeyEvent", { type:"keyDown", key:"ArrowRight", code:"ArrowRight", windowsVirtualKeyCode:39 });
        await send("Input.dispatchKeyEvent", { type:"keyUp", key:"ArrowRight", code:"ArrowRight", windowsVirtualKeyCode:39 });
        await settle();
        assert.equal(await evaluate("calls.filter(c=>c.method==='MoveWireMenu').length"), 2);
        await click(await point(".sql-design-wire-menu select"));
        await send("Input.dispatchKeyEvent", { type:"keyDown", key:"ArrowDown", code:"ArrowDown", windowsVirtualKeyCode:40 });
        await send("Input.dispatchKeyEvent", { type:"keyDown", key:"Enter", code:"Enter", windowsVirtualKeyCode:13 });
        await settle();
        assert.equal(await evaluate("document.querySelector('.sql-design-wire-menu select').value"), "CustomerId");
        assert.equal(await evaluate("calls.filter(c=>c.method==='MoveWireMenu').length"), 2);
        const before = await evaluate("document.querySelector('.sql-design-wire-hit').getAttribute('d')");
        await evaluate(`document.querySelector('[data-node="${first}"] .sql-design-columns').scrollTop=90`);
        await settle();
        assert.notEqual(await evaluate("document.querySelector('.sql-design-wire-hit').getAttribute('d')"), before);
        await evaluate("document.querySelector('[data-join-left]').dataset.leftJoin='true'; module.attach('canvas', receiver)");
        await settle();
        assert.equal(await evaluate("document.querySelectorAll('path.is-left').length"), 1);
        await evaluate("module.attach('canvas', receiver); module.attach('canvas', receiver); module.arrange('canvas')");
        await settle();
        assert.equal(await evaluate("calls.filter(c=>c.method==='MoveTables').length"), 1);
        const previousMoves = await evaluate("calls.filter(c=>c.method==='MoveTable').length");
        await evaluate("document.querySelector('.sql-design-grip').focus()");
        await send("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowRight", code: "ArrowRight", windowsVirtualKeyCode: 39 });
        await send("Input.dispatchKeyEvent", { type: "keyUp", key: "ArrowRight", code: "ArrowRight", windowsVirtualKeyCode: 39 });
        await settle();
        assert.equal(await evaluate("calls.filter(c=>c.method==='MoveTable').length"), previousMoves + 1);
        await evaluate("document.querySelector('fieldset').disabled=true");
        const count = await evaluate("calls.length");
        const busyHeader = await point(`[data-node="${first}"] strong`);
        await drag(busyHeader, { x: busyHeader.x + 48, y: busyHeader.y + 32 });
        assert.equal(await evaluate("calls.length"), count);
        // A size taken from the visible area is rounded: it can show a scroll bar, change that area and flicker on every frame.
        const sizes = await evaluate(`(async () => {
            const scroller = document.querySelector(".sql-design-scroll"), stage = scroller.firstElementChild, found = [];
            for (const width of [1050, 1150.7]) {
                scroller.style.width = width + "px";
                for (let i = 0; i < 3; i++) await new Promise(requestAnimationFrame);
                found.push(stage.style.width + " " + stage.style.height);
            }
            scroller.style.width = "1050px";
            return { found, fills: stage.offsetWidth >= scroller.clientWidth };
        })()`);
        assert.equal(sizes.found[0], sizes.found[1], "The canvas size depends on the visible area");
        assert.ok(sizes.fills, "The canvas does not fill the visible area");
        await settle();
        await evaluate("document.querySelector('fieldset').disabled=false; module.detach('canvas')");
        const detached = await point(`[data-node="${first}"] strong`);
        await drag(detached, { x: detached.x + 48, y: detached.y + 32 });
        assert.equal(await evaluate("calls.length"), count);
        console.log("PASS browser table and join-settings dragging, field selection, connections, clickable lines, scroll redraw, LEFT JOIN styling, arrange, keyboard movement, busy protection, stable sizes and detach");
    } finally {
        socket?.close();
        child.kill();
    }
})().catch(error => { console.error(error); process.exitCode = 1; });
