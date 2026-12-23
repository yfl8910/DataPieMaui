const canvases = new Map();
const svgNs = "http://www.w3.org/2000/svg";
const grid = 8, keyStep = 16, padding = 16, clearance = 20, dragThreshold = 4;


export function attach(id, receiver) {
    const canvas = document.getElementById(id);
    const existing = canvases.get(id);
    if (existing?.canvas === canvas) {
        existing.schedule();
        return;
    }
    detach(id);
    if (!canvas) return;

    const stage = canvas.parentElement;
    const scroller = stage.parentElement;
    const wires = canvas.querySelector("svg");
    let wireDrawing = wires;
    const events = new AbortController();
    let frame = 0, scale = 1;
    let source, pointer, hover, moving, linking, suppressClick = false;
    const disabled = () => !!canvas.closest("fieldset")?.disabled;
    const call = (method, ...args) => void receiver.invokeMethodAsync(method, ...args).catch(() => {});

    // Everything is measured in unscaled canvas coordinates, whatever the zoom.
    const origin = () => canvas.getBoundingClientRect();
    const box = (element, bounds) => {
        const rect = element.getBoundingClientRect();
        return { left: (rect.left - bounds.left) / scale, right: (rect.right - bounds.left) / scale, top: (rect.top - bounds.top) / scale, bottom: (rect.bottom - bounds.top) / scale };
    };
    const toCanvas = (clientX, clientY, bounds = origin()) => [(clientX - bounds.left) / scale, (clientY - bounds.top) / scale];
    const rowY = (port, bounds) => { const r = box(port, bounds); return (r.top + r.bottom) / 2; };

    // Right-angle route between two cards: leave one card's side at the field's row, turn once in the gap,
    // and enter the other card's facing side. Cards stacked over each other share a detour on the right.
    // `lane` spreads parallel wires 8px apart so two joins between the same cards stay distinguishable.
    const route = (from, fromY, to, toY, lane = 0) => {
        if (to.left >= from.right + clearance) {
            const mid = Math.round((from.right + to.left) / 2) + lane * 8;
            return [[from.right, fromY], [mid, fromY], [mid, toY], [to.left, toY]];
        }
        if (to.right <= from.left - clearance) {
            const mid = Math.round((to.right + from.left) / 2) + lane * 8;
            return [[from.left, fromY], [mid, fromY], [mid, toY], [to.right, toY]];
        }
        const out = Math.max(from.right, to.right) + clearance + Math.max(0, lane + 2) * 8;
        return [[from.right, fromY], [out, fromY], [out, toY], [to.right, toY]];
    };
    const draw = (points, { join, draft, left, relationshipKind } = {}) => {
        const d = points.map(([x, y], i) => `${i ? "L" : "M"} ${x} ${y}`).join(" ");
        if (join) {
            // A wide transparent twin makes the 2px line easy to click or tap.
            const hit = document.createElementNS(svgNs, "path");
            hit.setAttribute("d", d);
            hit.setAttribute("class", "sql-design-wire-hit");
            Object.assign(hit.dataset, join);
            wireDrawing.append(hit);
        }
        const line = document.createElementNS(svgNs, "path");
        line.setAttribute("d", d);
        // LEFT JOIN is dashed so the two join types can be told apart without opening the settings.
        const relationshipClass = relationshipKind === "Manual" ? "is-manual" : relationshipKind === "Suggested" ? "is-suggested" : "";
        line.setAttribute("class", draft ? "is-draft" : left ? "is-left" : relationshipClass);
        wireDrawing.append(line);
        for (const [x, y] of [points[0], points.at(-1)]) {
            const dot = document.createElementNS(svgNs, "circle");
            dot.setAttribute("cx", x); dot.setAttribute("cy", y); dot.setAttribute("r", draft ? 2 : 3);
            if (relationshipClass) dot.setAttribute("class", relationshipClass);
            wireDrawing.append(dot);
        }
    };

    const nodes = () => [...canvas.querySelectorAll(".sql-design-node")];
    const content = () => {
        let width = 0, height = 0;
        for (const node of canvas.querySelectorAll(".sql-design-node, .sql-design-wire-menu")) {
            width = Math.max(width, node.offsetLeft + node.offsetWidth);
            height = Math.max(height, node.offsetTop + node.offsetHeight);
        }
        return [width + padding * 2, height + padding * 2];
    };
    const fit = () => {
        // The canvas holds every card and at least fills the visible area; the stage carries the zoomed size
        // so the scroll container scrolls exactly as far as the zoomed canvas reaches.
        const [width, height] = content();
        const w = Math.max(width, scroller.clientWidth / scale), h = Math.max(height, scroller.clientHeight / scale, 320);
        const setStyle = (element, name, value) => { if (element.style[name] !== value) element.style[name] = value; };
        setStyle(canvas, "width", `${w}px`);
        setStyle(canvas, "height", `${h}px`);
        setStyle(canvas, "transform", scale === 1 ? "" : `scale(${scale})`);
        setStyle(stage, "width", `${w * scale}px`);
        setStyle(stage, "height", `${h * scale}px`);
    };

    const render = () => {
        frame = 0;
        if (!canvas.isConnected) return;
        fit();
        const bounds = origin();
        const endpoints = new Map([...canvas.querySelectorAll(".sql-design-port")]
            .map(port => [port.dataset.table + ":" + port.dataset.field, port]));
        wireDrawing = wires.cloneNode(false);
        const pairs = [...canvas.querySelectorAll("[data-join-left]")];
        const lanes = new Map(), used = new Map();
        for (const node of pairs) { const key = node.dataset.joinLeft + ">" + node.dataset.joinRight; lanes.set(key, (lanes.get(key) ?? 0) + 1); }
        for (const node of pairs) {
            const { joinLeft, leftField, joinRight, rightField, leftJoin, relationshipKind } = node.dataset;
            const left = endpoints.get(joinLeft + ":" + leftField);
            const right = endpoints.get(joinRight + ":" + rightField);
            if (!left || !right) continue;
            const key = joinLeft + ">" + joinRight, count = lanes.get(key), index = used.get(key) ?? 0;
            used.set(key, index + 1);
            const from = box(left.closest(".sql-design-node"), bounds), to = box(right.closest(".sql-design-node"), bounds);
            draw(route(from, rowY(left, bounds), to, rowY(right, bounds), index - (count - 1) / 2),
                { join: { target: joinRight, left: joinLeft, leftField, rightField }, left: leftJoin === "true", relationshipKind });
        }
        if (source?.isConnected && pointer) {
            const from = box(source.closest(".sql-design-node"), bounds);
            const [x, y] = toCanvas(pointer[0], pointer[1], bounds);
            draw(route(from, rowY(source, bounds), { left: x, right: x }, y), { draft: true });
        }
        if (!wires.isEqualNode(wireDrawing)) wires.replaceChildren(...wireDrawing.childNodes);
    };
    const schedule = () => { if (!frame) frame = requestAnimationFrame(render); };
    const listen = (name, handler, target = canvas, options = {}) => target.addEventListener(name, handler, { signal: events.signal, ...options });

    // Moving cards: drag the header (mouse, pen or touch) or focus the grip and use the arrow keys.
    const place = (node, x, y) => {
        node.style.left = `${Math.max(0, Math.round(x / grid) * grid)}px`;
        node.style.top = `${Math.max(0, Math.round(y / grid) * grid)}px`;
        schedule();
    };
    const save = node => node.matches(".sql-design-wire-menu")
        ? call("MoveWireMenu", node.offsetLeft, node.offsetTop)
        : call("MoveTable", node.dataset.node, node.offsetLeft, node.offsetTop);

    // Joining fields: press a field's connection point and release it over a field in another table.
    // Pointer events (not HTML drag and drop) so this also works with touch and pen.
    const portAt = (x, y) => {
        const port = document.elementFromPoint(x, y)?.closest(".sql-design-port");
        return port && canvas.contains(port) && port !== source && port.dataset.table !== source?.dataset.table && !port.matches(":disabled") ? port : null;
    };
    const clearHover = () => { hover?.classList.remove("is-target"); hover = null; };
    const suppressDragClick = () => {
        suppressClick = true;
        setTimeout(() => suppressClick = false, 0);
    };

    listen("pointerdown", event => {
        if (event.button !== 0 || disabled()) return;
        const port = event.target.closest(".sql-design-port");
        if (port) {
            linking = { port, id: event.pointerId, x: event.clientX, y: event.clientY, moved: false };
            port.setPointerCapture(event.pointerId);
            return;
        }
        const header = event.target.closest(".sql-design-node-header, .sql-design-wire-header");
        const titleButton = event.target.closest("button[data-drag-table-title]");
        if (!header || event.target.closest("button:not(.sql-design-grip):not(.sql-design-wire-grip):not([data-drag-table-title]), input, select, a")) return;
        const node = header.closest(".sql-design-node, .sql-design-wire-menu");
        // A title button keeps its native click and focus behavior until the gesture becomes a drag.
        const capture = titleButton ?? header;
        moving = { node, capture, id: event.pointerId, x: event.clientX, y: event.clientY, left: node.offsetLeft, top: node.offsetTop, moved: false };
        capture.setPointerCapture(event.pointerId);
        if (!titleButton) event.preventDefault();
    });
    listen("pointermove", event => {
        if (linking && event.pointerId === linking.id) {
            if (!linking.moved && Math.hypot(event.clientX - linking.x, event.clientY - linking.y) < dragThreshold) return;
            linking.moved = true;
            source = linking.port;
            pointer = [event.clientX, event.clientY];
            const target = portAt(event.clientX, event.clientY);
            if (hover !== target) { clearHover(); hover = target; hover?.classList.add("is-target"); }
            schedule();
            return;
        }
        if (!moving || event.pointerId !== moving.id) return;
        if (!moving.moved && Math.hypot(event.clientX - moving.x, event.clientY - moving.y) < dragThreshold) return;
        moving.moved = true;
        moving.node.classList.add("is-dragging");
        place(moving.node, moving.left + (event.clientX - moving.x) / scale, moving.top + (event.clientY - moving.y) / scale);
    });
    const end = event => {
        if (linking && event.pointerId === linking.id) {
            const { port, moved } = linking;
            linking = null;
            if (port.hasPointerCapture(event.pointerId)) port.releasePointerCapture(event.pointerId);
            if (moved) {
                // The click that follows a drag must not also select the connection point.
                suppressDragClick();
                const target = event.type === "pointerup" ? portAt(event.clientX, event.clientY) : null;
                source = pointer = null;
                clearHover();
                schedule();
                if (target) call("ConnectFields", port.dataset.table, port.dataset.field, target.dataset.table, target.dataset.field);
            }
            return;
        }
        if (!moving || event.pointerId !== moving.id) return;
        const { node, capture, moved } = moving;
        moving = null;
        node.classList.remove("is-dragging");
        if (capture.hasPointerCapture(event.pointerId)) capture.releasePointerCapture(event.pointerId);
        if (moved && event.type === "pointerup") {
            suppressDragClick();
            save(node);
        } else schedule();
    };
    listen("pointerup", end);
    listen("pointercancel", end);
    listen("click", event => { if (suppressClick) { event.stopPropagation(); event.preventDefault(); } }, window, { capture: true });
    listen("keydown", event => {
        const grip = event.target.closest(".sql-design-grip, .sql-design-wire-grip");
        const delta = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key];
        if (!grip || !delta || disabled()) return;
        event.preventDefault();
        const node = grip.closest(".sql-design-node, .sql-design-wire-menu");
        const step = event.shiftKey ? keyStep * 4 : keyStep;
        place(node, node.offsetLeft + delta[0] * step, node.offsetTop + delta[1] * step);
        save(node);
        node.scrollIntoView({ block: "nearest", inline: "nearest" });
    });
    listen("click", event => {
        const wire = event.target.closest?.(".sql-design-wire-hit");
        if (!wire) {
            if (!event.target.closest(".sql-design-wire-menu, .sql-design-node") && canvas.querySelector(".sql-design-wire-menu")) call("DismissWireMenu");
            return;
        }
        if (disabled()) return;
        const { target, left, leftField, rightField } = wire.dataset;
        const [x, y] = toCanvas(event.clientX, event.clientY);
        call("SelectWire", target, left, leftField, rightField, x + 8, y + 8);
    });

    listen("scroll", schedule, canvas, { capture: true });
    const resize = new ResizeObserver(schedule);
    resize.observe(scroller);
    const observed = new Set();
    const observeNodes = () => {
        const current = new Set(nodes());
        for (const node of observed) {
            if (!current.has(node)) { resize.unobserve(node); observed.delete(node); }
        }
        for (const node of current) {
            if (!observed.has(node)) { resize.observe(node); observed.add(node); }
        }
    };
    observeNodes();
    const mutations = new MutationObserver(() => { observeNodes(); schedule(); });
    mutations.observe(canvas, { childList: true });

    const state = {
        canvas, schedule,
        arrange() {
            // Columns follow the joins: the main table first, each joined table one column right of the
            // furthest table it joins to. Cards in a column stack top to bottom in join order.
            const parents = new Map(), depth = new Map(), columnTop = new Map(), positions = [];
            for (const { dataset: { joinRight, joinLeft } } of canvas.querySelectorAll("[data-join-left]")) {
                if (!parents.has(joinRight)) parents.set(joinRight, []);
                parents.get(joinRight).push(joinLeft);
            }
            for (const node of nodes()) {
                const id = node.dataset.node;
                let column = positions.length ? 1 : 0;
                for (const parent of parents.get(id) ?? [])
                    column = Math.max(column, (depth.get(parent) ?? -1) + 1);
                depth.set(id, column);
                const x = padding + column * (node.offsetWidth + 64), y = columnTop.get(column) ?? padding;
                columnTop.set(column, y + Math.ceil((node.offsetHeight + 32) / grid) * grid);
                place(node, x, y);
                positions.push({ id, x, y });
            }
            call("MoveTables", positions);
        },
        dispose() { events.abort(); resize.disconnect(); mutations.disconnect(); cancelAnimationFrame(frame); }
    };
    canvases.set(id, state);
    schedule();
}

export function detach(id) {
    canvases.get(id)?.dispose();
    canvases.delete(id);
}

export function arrange(id) {
    canvases.get(id)?.arrange();
}
