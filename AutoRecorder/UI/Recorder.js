"use strict";

const bridge = window.chrome?.webview;
const byId = id => document.getElementById(id);
const all = selector => Array.from(document.querySelectorAll(selector));
const state = {};
const timeline = byId("timeline");
const timelineGrid = byId("timelineGrid");
const list = byId("shotList");
const locations = byId("locationList");
const settings = byId("settings");
let tab = "shots";
let shotRows = "";
let locationRows = "";
let timelineRows = "";
let drag;
let dropMark;
let scrubFrame = 0;

function post(type, values = {}) {
    bridge?.postMessage({
        type,
        version: state.editor?.version,
        shot: state.editor?.selected,
        location: state.locations?.selected,
        ...values
    });
}

function text(id, value) {
    const target = byId(id);
    const next = value ?? "";
    if (target.textContent !== next) target.textContent = next;
}

function element(tag, className, value) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (value != null) node.textContent = value;
    return node;
}

function applyField(input, field, force) {
    if (!field) return;
    const label = input.closest("label");
    if (label && input.dataset.shotField) label.hidden = !field.visible;
    input.disabled = !field.enabled;
    if (field.warning) input.setAttribute("aria-invalid", "true");
    else input.removeAttribute("aria-invalid");
    if (input.tagName === "SELECT") {
        const options = JSON.stringify(field.options);
        if (input.dataset.options !== options) {
            input.replaceChildren(...field.options.map(value => new Option(value)));
            input.dataset.options = options;
        }
        input.selectedIndex = field.value;
    } else if (input.type === "checkbox") {
        input.checked = field.value;
    } else {
        if (input.type === "number") {
            input.min = field.min;
            input.max = field.max;
            input.step = Number.isInteger(field.step) ? field.step : "any";
        }
        const value = String(field.value);
        const focused = document.hasFocus() && document.activeElement === input;
        if (force || !focused || (input.type === "number" && input.dataset.committed === "true")) {
            if (input.value !== value) input.value = value;
            delete input.dataset.committed;
        }
        input.dataset.hostValue = value;
    }
}

function readField(input) {
    if (input.tagName === "SELECT") return input.selectedIndex;
    if (input.type === "checkbox") return input.checked;
    if (input.type === "number") return input.valueAsNumber;
    return input.value;
}

function setShotButton(button, action) {
    if (!action) return;
    button.disabled = !action.enabled;
    button.hidden = !action.visible;
    button.dataset.active = action.active;
    const key = button.dataset.shotAction;
    if (key === "captureStart" || key === "Pause") button.textContent = action.label;
}

function selectTab(next, notify = true) {
    tab = next;
    byId("shotsPage").hidden = next !== "shots";
    byId("locationsPage").hidden = next !== "locations";
    for (const button of all("[data-tab]")) button.setAttribute("aria-pressed", button.dataset.tab === next);
    if (notify) post("tab", { key: next });
}

function renderOutput(output) {
    text("operation", output.operation || "尚未选择操作");
    byId("operation").title = output.operation;
    text("pathLabel", output.pathLabel);
    text("readiness", output.hint);
    for (const input of all("[data-field]")) applyField(input, output.fields[input.dataset.field]);
    for (const key of ["browse", "start", "cancel"]) {
        document.querySelector(`[data-action="${key}"]`).disabled = !output[key];
    }
    byId("settingsButton").disabled = !output.settings;
    if (settings.open && !output.settings) settings.close();
}

function renderEditor(editor, previous) {
    const identityChanged = editor.version !== previous?.version || editor.selected !== previous?.selected;
    for (const input of all("[data-shot-field]")) applyField(input, editor.fields[input.dataset.shotField], identityChanged);
    for (const button of all("[data-mode]")) {
        button.disabled = !editor.fields.mode.enabled;
        button.setAttribute("aria-pressed", Number(button.dataset.mode) === editor.fields.mode.value);
    }
    for (const button of all("[data-shot-action]")) setShotButton(button, editor.actions[button.dataset.shotAction]);
    byId("quickMessage").hidden = !editor.quick;
    text("quickDescription", editor.fields.mode.enabled || editor.busy
        ? "可直接选择输出位置并录制。添加镜头后自动进入编排模式。"
        : "在左侧拾取操作后设置输出。");
    byId("emptyShots").hidden = editor.quick || editor.shots.length > 0;
    list.hidden = editor.quick || editor.shots.length === 0;
    byId("shotFields").hidden = editor.quick || !editor.selected;
    byId("capture").hidden = editor.quick || !editor.selected;
    byId("focusNote").hidden = !editor.focus;
    text("focusNote", editor.focus ? `在左侧拾取 · ${editor.focus}` : "");
    text("propertiesTitle", editor.quick ? "录像选项" : "镜头属性");
    text("instruction", editor.quick ? "" : editor.instruction);
    text("editorStatus", editor.quick ? "" : editor.status);
    byId("editorStatus").classList.toggle("issue", Boolean(editor.issue));
    text("summary", editor.summary);
    const interactive = !editor.busy && !editor.quick && editor.fields.mode.enabled;
    timeline.dataset.interactive = interactive;
    timeline.setAttribute("aria-disabled", !interactive);
    timeline.tabIndex = interactive ? 0 : -1;
    renderShots(editor);
    renderTimeline(editor);
}

function renderShots(editor) {
    const signature = JSON.stringify([editor.shots, editor.selected, editor.busy, editor.version]);
    if (shotRows === signature) return;
    shotRows = signature;
    const focused = list.contains(document.activeElement) ? document.activeElement.dataset.id : null;
    const scrollTop = list.scrollTop;
    list.replaceChildren(...editor.shots.map((shot, index) => {
        const button = element("button", "shot");
        button.type = "button";
        button.dataset.id = shot.id;
        button.dataset.index = index;
        button.draggable = !editor.busy;
        button.setAttribute("role", "option");
        button.setAttribute("aria-selected", shot.id === editor.selected);
        button.setAttribute("aria-disabled", editor.busy);
        button.tabIndex = !editor.busy && (editor.selected ? shot.id === editor.selected : index === 0) ? 0 : -1;
        const label = element("span");
        const detail = [shot.trigger, !shot.enabled ? "已停用" : shot.issue].filter(Boolean).join(" · ");
        label.append(element("strong", "", shot.name), element("small", shot.issue ? "issue" : "", detail));
        button.append(element("span", "index", String(index + 1).padStart(2, "0")), label, element("span", "kind", shot.kind));
        button.title = [shot.name, shot.kind, detail].join(" · ");
        return button;
    }));
    if (focused && !editor.busy) {
        const next = Array.from(list.children).find(row => row.dataset.id === focused) || list.querySelector('[tabindex="0"]');
        next?.focus({ preventScroll: true });
    }
    list.scrollTop = scrollTop;
}

function renderTimeline(editor) {
    const signature = JSON.stringify([editor.quick, editor.maximum, editor.shots, editor.selected]);
    if (timelineRows === signature) return;
    timelineRows = signature;
    const ticks = element("div", "ticks");
    for (let i = 0; i <= 4; i++) ticks.append(element("span", "", (editor.maximum * i / 4).toFixed(1)));
    timelineGrid.replaceChildren(element("span", "", "s"), ticks);
    for (const [channel, label] of ["视角", "旋转", "推拉"].entries()) {
        const lane = element("div", "lane");
        lane.dataset.lane = channel;
        if (!editor.quick) editor.shots.forEach((shot, index) => {
            if (!shot.enabled || shot.start === null || shot.channel !== channel) return;
            const clip = element("span", "clip", index + 1);
            clip.classList.toggle("selected", shot.id === editor.selected);
            clip.classList.toggle("invalid", Boolean(shot.issue));
            clip.style.left = `${100 * shot.start / editor.maximum}%`;
            clip.style.width = `${100 * shot.duration / editor.maximum}%`;
            clip.title = shot.name;
            lane.append(clip);
        });
        timelineGrid.append(element("span", "", label), lane);
    }
    const events = editor.quick ? [] : editor.shots.filter(shot => shot.enabled && shot.start === null);
    byId("events").hidden = events.length === 0;
    text("events", events.length ? "事件触发 · " + events.map(shot => shot.name).join("、") : "");
    byId("events").title = byId("events").textContent;
}

function renderPlayback(playback, editor) {
    text("transportTime", playback.time);
    const scrub = byId("scrub");
    scrub.disabled = !playback.scrub;
    if (!scrubFrame) scrub.value = playback.progress;
    for (const button of all("[data-shot-action]")) setShotButton(button, playback.actions[button.dataset.shotAction]);
    for (const lane of timelineGrid.querySelectorAll(".lane")) {
        let cursor = lane.querySelector(".timeline-cursor");
        if (playback.cursor === null || !editor) { cursor?.remove(); continue; }
        if (!cursor) { cursor = element("span", "timeline-cursor"); lane.append(cursor); }
        const fraction = Math.max(0, Math.min(100, playback.cursor / editor.maximum * 100));
        cursor.style.left = `clamp(0px, ${fraction}%, calc(100% - 2px))`;
    }
}

function renderLocations(data, busy) {
    text("locationHint", data.hint);
    for (const key of ["recordLocation", "previewLocation", "clearLocation"]) {
        document.querySelector(`[data-action="${key}"]`).disabled = !data[key];
    }
    const signature = JSON.stringify([data.rows, data.selected, busy]);
    if (signature === locationRows) return;
    locationRows = signature;
    const focused = locations.contains(document.activeElement);
    const scrollTop = locations.scrollTop;
    locations.replaceChildren(...data.rows.map((cells, index) => {
        const button = element("button", "location-row");
        button.type = "button";
        button.dataset.index = index;
        button.setAttribute("role", "option");
        button.setAttribute("aria-selected", data.selected === index);
        button.disabled = busy;
        const name = cells[2] === "—" ? "起始视角" : cells[2];
        button.append(element("span", "", cells[1]), element("span", "", name), element("span", "", cells[3]));
        button.title = name;
        return button;
    }));
    if (focused && !busy) locations.children[data.selected]?.focus({ preventScroll: true });
    locations.scrollTop = scrollTop;
}

function renderStatus(status) {
    text("statusText", status.text);
    text("elapsed", status.elapsed);
    byId("logPanel").hidden = !status.showLog;
    byId("logButton").hidden = !status.logAvailable;
    byId("logButton").setAttribute("aria-expanded", status.showLog);
    const log = byId("logText");
    const atEnd = log.scrollHeight - log.scrollTop <= log.clientHeight + 5;
    text("logText", status.log);
    if (atEnd) log.scrollTop = log.scrollHeight;
}

function receive(patch) {
    const previous = state.editor;
    Object.assign(state, patch);
    if (patch.output) renderOutput(state.output);
    if (patch.editor) renderEditor(state.editor, previous);
    if (state.playback && (patch.editor || patch.playback)) renderPlayback(state.playback, state.editor);
    if (state.locations && (patch.editor || patch.locations)) renderLocations(state.locations, state.editor?.busy);
    if (patch.status) renderStatus(state.status);
    byId("workspace").hidden = false;
}

document.addEventListener("change", event => {
    const input = event.target;
    const key = input.dataset.shotField || input.dataset.field;
    if (!key || input.disabled || key === "path") return;
    const value = readField(input);
    if (Number.isNaN(value)) { input.value = input.dataset.hostValue; return; }
    post(input.dataset.shotField ? "shotField" : "field", { key, value });
    if (input.type === "number") {
        input.value = Math.min(Number(input.max), Math.max(Number(input.min), value));
        input.dataset.committed = "true";
    }
});

byId("outputPath").addEventListener("input", event => post("field", { key: "path", value: event.target.value }));

document.addEventListener("click", event => {
    const button = event.target.closest("button");
    if (!button || button.disabled || button.getAttribute("aria-disabled") === "true") return;
    if (button.dataset.tab) selectTab(button.dataset.tab);
    if (button.dataset.action) post("action", { key: button.dataset.action });
    if (button.dataset.shotAction) post("shotAction", { key: button.dataset.shotAction });
    if (button.dataset.mode !== undefined) post("shotField", { key: "mode", value: Number(button.dataset.mode) });
    if (button.dataset.id) post("selectShot", { shot: button.dataset.id });
    if (button.classList.contains("location-row")) post("location", { value: Number(button.dataset.index) });
});
byId("settingsButton").addEventListener("click", () => settings.showModal());
byId("settingsDone").addEventListener("click", () => settings.close());
byId("scrub").addEventListener("input", event => {
    if (scrubFrame) return;
    const source = state.editor;
    scrubFrame = requestAnimationFrame(() => {
        scrubFrame = 0;
        if (source.version === state.editor.version && source.selected === state.editor.selected)
            post("scrub", { value: Number(event.target.value) });
    });
});

timeline.addEventListener("click", event => {
    const lane = event.target.closest(".lane");
    if (!lane || timeline.dataset.interactive !== "true") return;
    const bounds = lane.getBoundingClientRect();
    const fraction = Math.max(0, Math.min(1, (event.clientX - bounds.left) / bounds.width));
    timeline.focus({ preventScroll: true });
    post("timeline", { value: fraction * state.editor.maximum, lane: Number(lane.dataset.lane) });
});

function shotShortcut(event) {
    if (!state.editor || state.editor.busy || state.editor.quick) return false;
    const keys = { Delete: "DeleteShot", ArrowUp: "MoveUp", ArrowDown: "MoveDown" };
    const key = keys[event.key];
    if (!key || (event.key !== "Delete" && !event.ctrlKey)) return false;
    if (state.editor.actions[key].enabled) post("shotAction", { key });
    event.preventDefault();
    return true;
}

timeline.addEventListener("keydown", event => {
    if (shotShortcut(event) || timeline.dataset.interactive !== "true") return;
    const time = state.playback?.cursor ?? 0;
    const step = event.ctrlKey ? 1 : 0.1;
    const maximum = state.editor.maximum;
    const values = { Home: 0, End: maximum, ArrowLeft: time - step, ArrowRight: time + step };
    if (!Object.hasOwn(values, event.key)) return;
    event.preventDefault();
    post("timeline", { value: Math.max(0, Math.min(maximum, values[event.key])) });
});

list.addEventListener("keydown", event => {
    if (shotShortcut(event) || state.editor.busy || !["ArrowUp", "ArrowDown"].includes(event.key)) return;
    const index = Number(event.target.dataset.index) + (event.key === "ArrowUp" ? -1 : 1);
    const next = list.children[index];
    if (!next) return;
    event.preventDefault();
    next.focus();
    post("selectShot", { shot: next.dataset.id });
});

function clearDropMark() {
    dropMark?.classList.remove("drop-before", "drop-after");
    dropMark = null;
}

function dropPosition(row, y) {
    const bounds = row.getBoundingClientRect();
    return Number(row.dataset.index) + Number(y >= bounds.top + bounds.height / 2);
}

list.addEventListener("dragstart", event => {
    const row = event.target.closest(".shot");
    if (!row || state.editor.busy) { event.preventDefault(); return; }
    drag = { shot: row.dataset.id, version: state.editor.version };
    event.dataTransfer.setData("application/x-txtools-shot", row.dataset.id);
    event.dataTransfer.effectAllowed = "move";
});
list.addEventListener("dragover", event => {
    const row = event.target.closest(".shot");
    if (!row || !drag || drag.version !== state.editor.version || state.editor.busy) return;
    event.preventDefault();
    clearDropMark();
    dropMark = row;
    row.classList.add(dropPosition(row, event.clientY) === Number(row.dataset.index) ? "drop-before" : "drop-after");
    event.dataTransfer.dropEffect = "move";
});
list.addEventListener("drop", event => {
    const row = event.target.closest(".shot");
    if (!row || !drag || state.editor.busy || drag.version !== state.editor.version) return;
    if (event.dataTransfer.getData("application/x-txtools-shot") === drag.shot) {
        event.preventDefault();
        post("reorderShot", { ...drag, value: dropPosition(row, event.clientY) });
    }
    clearDropMark();
    drag = null;
});
list.addEventListener("dragleave", event => { if (!list.contains(event.relatedTarget)) clearDropMark(); });
list.addEventListener("dragend", () => { clearDropMark(); drag = null; });

bridge?.addEventListener("message", event => receive(event.data));
post("ready");
