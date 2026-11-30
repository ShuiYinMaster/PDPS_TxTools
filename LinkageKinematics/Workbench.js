"use strict";

const { isDrive } = Kinematics;
const { compile, pointKey, bodyKey, barrelKey } = LinkagePlan;
const $ = id => document.getElementById(id);
const canvas = $("canvas");
const ctx = canvas.getContext("2d");
const nodeTypes = { free: "活动点", fixed: "固定点", guide: "导轨滑块" };
const memberTypes = { rigid: "刚性连杆", rotary: "旋转驱动", linear: "定轴直线驱动", cylinder: "铰接伸缩驱动" };
const modeHints = {
  select: "单击选中 · 从节点拉出连杆 · 在空白处拖动框选",
  node: "单击空白处添加节点 · 在下方设置固定、活动或导轨",
  member: "从节点拖出连杆，或先点击一个起点",
  move: "拖动选中的节点 · 在草图中调整布局",
  pan: "拖动平移 · 滚轮缩放"
};
const state = {
  model: { nodes: [], members: [], outputs: [] },
  scene: { frames: {}, bodies: {}, target: false },
  selections: new Map(), start: null, mode: "select", surface: "sketch", next: 1,
  undo: [], redo: [], gesture: null, space: false, snap: false, compiled: null
};
const view = { x: 0, y: 0, zoom: 1, width: 0, height: 0 };
const post = message => window.chrome?.webview?.postMessage(message);
const format = (number, digits = 2) => Number.isFinite(number) ? Number(number.toFixed(digits)).toString() : "";
const findItem = ({ kind, id }) => state.model[kind === "node" ? "nodes" : "members"].find(item => item.id === id);
const selected = () => state.selections.size === 1 ? findItem(state.selections.values().next().value) : null;
const snapshot = () => ({ model: JSON.stringify(state.model), selections: [...state.selections.values()] });
function point(event) {
  const rect = canvas.getBoundingClientRect();
  return { x: event.clientX - rect.left, y: event.clientY - rect.top };
}
const screen = ({ x, y }) => ({ x: view.x + x * view.zoom, y: view.y - y * view.zoom });
const world = ({ x, y }) => ({ x: (x - view.x) / view.zoom, y: (view.y - y) / view.zoom });
const distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
const snapPosition = p => state.snap ? { x: Math.round(p.x / 10) * 10, y: Math.round(p.y / 10) * 10 } : p;

function notifySelection() {
  const item = selected();
  post(item ? { type: "selection", ...state.selections.get(item.id), name: item.name, role: item.type }
    : { type: "selection", count: state.selections.size });
}

function setSelection(items, additive = false, toggle = false) {
  if (!additive) state.selections.clear();
  for (const item of items) {
    const wasSelected = state.selections.delete(item.id);
    if (!toggle || !wasSelected) state.selections.set(item.id, item);
  }
  notifySelection();
  renderProperties();
  renderCaption();
  draw();
}

function select(kind, id, additive, toggle) {
  setSelection(id ? [{ kind, id }] : [], additive, toggle);
}

function setMode(mode) {
  cancelGesture();
  state.mode = mode;
  if (mode !== "select" && mode !== "pan" && state.surface !== "sketch") setView("sketch");
  for (const button of document.querySelectorAll("[data-mode]")) button.setAttribute("aria-pressed", button.dataset.mode === mode);
  renderCaption();
  draw();
}

function setView(surface) {
  state.surface = surface;
  if (surface !== "sketch") setMode("select");
  else cancelGesture();
  for (const button of document.querySelectorAll("[data-view]")) button.setAttribute("aria-pressed", button.dataset.view === surface);
  $("structure").hidden = surface !== "structure";
  $("caption").hidden = canvas.hidden = surface === "structure";
  if (surface !== "sketch") post({ type: "refresh" });
  render();
  if (surface !== "structure") resize(true);
}

function remember(before) {
  if (before.model === JSON.stringify(state.model)) return;
  state.undo.push(before);
  if (state.undo.length > 60) state.undo.shift();
  state.redo.length = 0;
  render();
}

function travelHistory(from, to) {
  if (!from.length) return;
  cancelGesture();
  to.push(snapshot());
  const previous = from.pop();
  state.model = JSON.parse(previous.model);
  setSelection(previous.selections.filter(item => findItem(item)));
  render();
}

function addNode(position) {
  position = snapPosition(position);
  const id = "N" + state.next++;
  const node = { id, name: id, x: position.x, y: position.y, axis: 0, side: 0,
    type: state.model.nodes.length === 0 ? "fixed" : "free" };
  state.model.nodes.push(node);
  return node;
}

function connect(first, second, endpoint) {
  const a = state.model.nodes.find(node => node.id === first);
  if (!a || first === second || (!second && distance(a, snapPosition(endpoint)) < .001)) return;
  const existing = state.model.members.find(member => [member.a, member.b].includes(first) && [member.a, member.b].includes(second));
  state.start = null;
  if (existing) return select("member", existing.id);
  const before = snapshot();
  const b = second ? state.model.nodes.find(node => node.id === second) : addNode(endpoint);
  const id = "L" + state.next++;
  state.model.members.push({ id, name: id, a: a.id, b: b.id, type: "rigid", driver: "drive_" + id,
    gain: 1, value: 0, low: -30, high: 30, ref: "", length: 1, angle: 0 });
  select("member", id);
  remember(before);
}

function remove() {
  if (!state.selections.size) return;
  cancelGesture();
  const before = snapshot();
  const deleted = state.selections;
  state.model.nodes = state.model.nodes.filter(node => !deleted.has(node.id));
  state.model.members = state.model.members.filter(member =>
    !deleted.has(member.id) && !deleted.has(member.a) && !deleted.has(member.b));
  const remaining = new Set(state.model.members.map(member => member.id));
  for (const member of state.model.members) if (!remaining.has(member.ref)) member.ref = "";
  select(null);
  remember(before);
}

function field(panel, label, value, onChange, choices) {
  const wrapper = document.createElement("label");
  wrapper.textContent = label;
  const input = document.createElement(choices ? "select" : "input");
  if (choices) {
    for (const [key, caption] of choices) input.add(new Option(caption, key));
  } else {
    input.type = typeof value === "number" ? "number" : "text";
    if (input.type === "number") input.step = "any";
    else input.maxLength = 60;
  }
  input.value = value;
  input.addEventListener("change", () => {
    const next = input.type === "number" ? input.valueAsNumber : input.value.trim();
    if ((next === "" && !choices) || (typeof next === "number" && !Number.isFinite(next))) {
      input.value = value;
      return;
    }
    const before = snapshot();
    onChange(next);
    notifySelection();
    remember(before);
  });
  wrapper.append(input);
  panel.append(wrapper);
}

function renderProperties() {
  const panel = $("properties");
  panel.replaceChildren();
  const item = selected();
  if (state.selections.size > 1) {
    const nodes = [...state.selections.values()].filter(entry => entry.kind === "node").map(findItem);
    panel.append("已选 " + nodes.length + " 个节点、" + (state.selections.size - nodes.length) + " 根杆件");
    if (nodes.length > 1 && state.surface === "sketch") {
      for (const axis of ["x", "y"]) {
        panel.append(actionButton("对齐 " + axis.toUpperCase(), () => {
          const before = snapshot();
          const anchor = nodes.at(-1)[axis];
          for (const node of nodes) node[axis] = anchor;
          remember(before);
        }));
      }
    }
    panel.append(actionButton("删除所选", remove));
    return;
  }
  if (!item) {
    panel.textContent = state.model.nodes.length + " 个节点 · " + state.model.members.length + " 根杆件";
    return;
  }
  const isNode = state.selections.get(item.id).kind === "node";
  const prop = (key, label, choices) => field(panel, label, item[key], value => {
    item[key] = value;
    if (key === "type" && !isNode) {
      if (!["rotary", "linear"].includes(value)) item.ref = "";
      if (value === "linear") {
        for (const member of state.model.members) if (member.ref === item.id) member.ref = "";
      }
      item.value = 0;
      item.low = value === "rotary" ? -30 : -10;
      item.high = -item.low;
    }
    if ((key === "low" || key === "high") && item.low <= item.high) {
      item.value = Math.max(item.low, Math.min(item.high, item.value));
    }
  }, choices);
  prop("name", "名称");
  prop("type", isNode ? "约束" : "类型", Object.entries(isNode ? nodeTypes : memberTypes));
  if (!isNode) {
    for (const [key, other] of [["a", "b"], ["b", "a"]]) {
      prop(key, key.toUpperCase(), state.model.nodes.filter(node => node.id !== item[other]).map(node => [node.id, node.name]));
    }
    panel.append(actionButton("交换 A/B", () => {
      const before = snapshot();
      [item.a, item.b] = [item.b, item.a];
      remember(before);
    }));
    if (isDrive(item)) {
      prop("driver", "关节名");
      prop("gain", "倍率");
      const unit = item.type === "rotary" ? "°" : "mm";
      prop("low", "下限 " + unit);
      prop("high", "上限 " + unit);
      if (item.type === "rotary" || item.type === "linear") {
        prop("ref", "方向参考", [["", "固定方向"], ...state.model.members
          .filter(member => member.id !== item.id && member.type !== "linear").map(member => [member.id, member.name])]);
      }
    }
    const a = state.scene.frames[pointKey(item.a)]?.point;
    const b = state.scene.frames[pointKey(item.b)]?.point;
    if (a && b) {
      const length = state.compiled?.lengths[item.id] ?? Math.hypot(...a.map((value, i) => value - b[i]));
      panel.append("PS 零位长度 " + format(length) + " mm");
    }
    const count = (state.scene.bodies[bodyKey(item.id)] || 0) +
      (item.type === "cylinder" ? state.scene.bodies[barrelKey(item.id)] || 0 : 0);
    if (count) panel.append("已绑 " + count + " 件几何");
  }
  panel.append(actionButton("删除", remove));
}

function actionButton(label, activate) {
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = label;
  button.addEventListener("click", activate);
  return button;
}

function renderDrives() {
  const panel = $("drives");
  const drivers = state.model.members.filter(isDrive);
  panel.hidden = state.surface !== "motion" || !drivers.length;
  panel.replaceChildren();
  for (const member of drivers) {
    const label = document.createElement("label");
    const slider = document.createElement("input");
    const number = document.createElement("input");
    slider.type = "range";
    number.type = "number";
    slider.step = "any";
    number.step = "any";
    slider.min = number.min = member.low;
    slider.max = number.max = member.high;
    slider.disabled = member.low >= member.high;
    slider.value = number.value = member.value;
    slider.setAttribute("aria-label", member.name + " 驱动");
    function apply(value) {
      if (!Number.isFinite(value)) return;
      member.value = Math.max(member.low, Math.min(member.high, value));
      slider.value = number.value = member.value;
      compute();
      renderStatus();
      draw();
    }
    slider.addEventListener("input", () => apply(slider.valueAsNumber));
    number.addEventListener("change", () => apply(number.valueAsNumber));
    label.append(member.name + " " + (member.type === "rotary" ? "°" : "mm"), slider, number);
    panel.append(label);
  }
  if (drivers.length) {
    const zero = document.createElement("button");
    zero.textContent = "归零";
    zero.addEventListener("click", () => { for (const member of drivers) member.value = 0; render(); });
    panel.append(zero);
  }
}

function renderStructure() {
  if (state.surface !== "structure") return;
  const panel = $("structure");
  panel.replaceChildren();
  if (!state.compiled) {
    panel.textContent = state.error || "拾取 PS 零位坐标后，预览将显示 Link、Joint 和从动公式。";
    return;
  }
  const { links, joints, formulas } = state.compiled.plan;
  const names = new Map(links.map(link => [link.id, link.name]));
  const byJoint = new Map(formulas.map(row => [row.name, row.formula]));
  const list = document.createElement("ul");
  const title = document.createElement("h2");
  title.textContent = names.get("base");
  panel.append(title, list);
  function branch(parent, into) {
    for (const joint of joints.filter(item => item.parent === parent)) {
      const li = document.createElement("li");
      const details = document.createElement("details");
      const heading = document.createElement("summary");
      const formula = byJoint.get(joint.name);
      heading.textContent = joint.name + " · " + joint.type + " · " + (formula ? "从动" : "驱动") + " → " + names.get(joint.child);
      details.append(heading);
      if (formula) {
        const field = document.createElement("textarea");
        field.readOnly = true;
        field.setAttribute("aria-label", joint.name + " Joint Dependency");
        field.value = formula;
        details.append(field);
      } else {
        const unit = joint.type === "R" ? " rad" : " mm";
        details.append(joint.limits.map(value => format(value, 4)).join(" 至 ") + unit);
      }
      li.append(details);
      const children = document.createElement("ul");
      branch(joint.child, children);
      if (children.childElementCount) li.append(children);
      into.append(li);
    }
  }
  branch("base", list);
}

function compute() {
  state.compiled = null;
  state.error = "";
  try {
    if (state.model.members.length) state.compiled = compile(state.model, state.scene.frames);
  } catch (error) {
    state.error = error.message;
  }
}

function renderCaption() {
  $("caption").textContent = state.surface === "motion" ? "PS 实测投影 · 虚线为零位"
    : state.start ? "选择末端节点，或单击空白处创建末端 · Esc 取消" : modeHints[state.mode];
}

function renderStatus() {
  const panel = $("status");
  const result = state.compiled?.result;
  const problems = state.surface === "motion" && result?.current.problems.join(" ");
  panel.classList.toggle("error", Boolean(state.surface !== "sketch" && (state.error || problems)));
  panel.textContent = problems || (state.scene.target ? state.error : "在右栏原生选取框中选取当前 PS 工程的目标设备。") || (result
    ? "已生成 " + state.compiled.plan.joints.length + " 个关节和 " + result.formulas.length + " 条从动公式。" +
      (result.conditional ? " 驱动组合须同时满足闭环约束。" : "") +
      (result.reference.warnings.length ? " " + result.reference.warnings.join(" ") : "")
    : "添加节点和连杆，然后在当前 PS 工程绑定零位坐标与几何。");
}

function render() {
  compute();
  renderProperties();
  renderDrives();
  renderStructure();
  renderStatus();
  renderCaption();
  $("undo").disabled = !state.undo.length;
  $("redo").disabled = !state.redo.length;
  draw();
}

function positions() {
  const result = state.compiled?.result;
  if (state.surface === "motion" && result) return result.current.problems.length ? result.reference.positions : result.current.positions;
  return Object.fromEntries(state.model.nodes.map(node => [node.id, node]));
}

function fit() {
  const points = Object.values(positions());
  if (points.length === 0) {
    view.zoom = 1;
    view.x = view.width / 2;
    view.y = view.height / 2;
  } else {
    const xs = points.map(p => p.x), ys = points.map(p => p.y);
    const left = Math.min(...xs), right = Math.max(...xs), bottom = Math.min(...ys), top = Math.max(...ys);
    view.zoom = Math.min(Math.max(1, view.width - 92) / Math.max(70, right - left),
      Math.max(1, view.height - 76) / Math.max(70, top - bottom));
    view.x = view.width / 2 - view.zoom * (left + right) / 2;
    view.y = view.height / 2 + view.zoom * (top + bottom) / 2;
  }
  draw();
}

function resize(refit = false) {
  if (canvas.hidden) return;
  const dpr = window.devicePixelRatio || 1;
  const width = canvas.clientWidth, height = canvas.clientHeight;
  canvas.width = Math.round(width * dpr);
  canvas.height = Math.round(height * dpr);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  view.x += (width - view.width) / 2;
  view.y += (height - view.height) / 2;
  view.width = width;
  view.height = height;
  if (refit) fit();
  else draw();
}

function line(a, b, color, width, dash = []) {
  ctx.beginPath();
  ctx.setLineDash(dash);
  ctx.lineWidth = width;
  ctx.strokeStyle = color;
  ctx.moveTo(a.x, a.y);
  ctx.lineTo(b.x, b.y);
  ctx.stroke();
  ctx.setLineDash([]);
}

function draw() {
  if (canvas.hidden) return;
  ctx.clearRect(0, 0, view.width, view.height);
  ctx.fillStyle = "#e0e9ec";
  const snapStep = 10 * view.zoom;
  const grid = state.snap && state.surface === "sketch" ? snapStep * Math.ceil(20 / snapStep) : 24;
  for (let x = (view.x % grid + grid) % grid; x < view.width; x += grid) {
    for (let y = (view.y % grid + grid) % grid; y < view.height; y += grid) ctx.fillRect(x, y, 1.4, 1.4);
  }
  ctx.font = '12px "Segoe UI", "Microsoft YaHei", sans-serif';
  ctx.lineCap = "round";
  const points = positions();
  const drag = state.gesture;
  if (drag?.kind === "move" && drag.moved) {
    for (const node of drag.nodes) points[node.id] = { x: node.x + drag.delta.x, y: node.y + drag.delta.y };
  }
  const reference = state.surface === "motion" && state.compiled?.result.reference.positions;
  for (const member of state.model.members) {
    if (reference) line(screen(reference[member.a]), screen(reference[member.b]), "#a1b7bf", 2, [5, 4]);
    const a = screen(points[member.a]), b = screen(points[member.b]);
    const active = state.selections.has(member.id);
    const color = isDrive(member) ? "#007766" : "#385867";
    if (active) line(a, b, "#bce5df", 12);
    line(a, b, color, isDrive(member) ? 5 : 3);
    ctx.fillStyle = color;
    const label = memberLabel(a, b);
    ctx.fillText(member.name, label.x, label.y);
  }
  for (const node of state.model.nodes) {
    const p = screen(points[node.id]);
    const active = state.start === node.id || state.selections.has(node.id) || drag?.kind === "connect" && drag.node.id === node.id;
    const bound = state.scene.frames[pointKey(node.id)];
    if (node.type === "fixed") line({ x: p.x - 10, y: p.y + 8 }, { x: p.x + 10, y: p.y + 8 }, "#557680", 1.5);
    ctx.beginPath();
    if (node.type === "free") ctx.arc(p.x, p.y, 5, 0, 2 * Math.PI);
    else ctx.rect(p.x - 5, p.y - 5, 10, 10);
    ctx.fillStyle = active ? "#007766" : bound ? "#a1d8cf" : "#fff";
    ctx.strokeStyle = "#385867";
    ctx.lineWidth = 1.7;
    ctx.fill();
    ctx.stroke();
    ctx.fillStyle = "#284c59";
    const label = nodeLabel(p);
    ctx.fillText(node.name, label.x, label.y);
  }
  const start = drag?.kind === "connect" && drag.moved ? drag.node.id : state.start;
  const pointer = drag?.to ?? state.pointer;
  if (start && pointer) {
    const end = hitNode(pointer, points);
    const to = end ? screen(points[end.id]) : screen(snapPosition(world(pointer)));
    line(screen(points[start]), to, "#007766", 2, [6, 4]);
    ctx.beginPath();
    ctx.arc(to.x, to.y, 8, 0, 2 * Math.PI);
    ctx.lineWidth = 1.5;
    ctx.strokeStyle = "#007766";
    ctx.stroke();
  }
  if (drag?.kind === "box" && drag.moved) {
    const box = bounds(drag.at, drag.to);
    const crossing = drag.to.x < drag.at.x;
    const w = box.right - box.x, h = box.bottom - box.y;
    ctx.fillStyle = crossing ? "#0b806b22" : "#287ea026";
    ctx.strokeStyle = crossing ? "#077a64" : "#1b7597";
    ctx.lineWidth = 1;
    ctx.setLineDash(crossing ? [5, 4] : []);
    ctx.fillRect(box.x, box.y, w, h);
    ctx.strokeRect(box.x, box.y, w, h);
    ctx.setLineDash([]);
  }
}

const nodeLabel = p => ({ x: p.x + 9, y: p.y - 7 });
const memberLabel = (a, b) => ({ x: (a.x + b.x) / 2 + 6, y: (a.y + b.y) / 2 - 8 });
function hitLabel(at, label, name) {
  return at.y >= label.y - 13 && at.y <= label.y + 2 &&
    at.x >= label.x - 3 && at.x <= label.x + ctx.measureText(name).width + 3;
}

function hitNode(at, points) {
  let best = 16, hit;
  for (const node of state.model.nodes) {
    const gap = distance(at, screen(points[node.id]));
    if (gap >= best) continue;
    hit = node;
    best = gap;
  }
  return hit;
}

function hitMember(at, points) {
  let best = 10, hit;
  for (const member of state.model.members) {
    const a = screen(points[member.a]), b = screen(points[member.b]);
    if (hitLabel(at, memberLabel(a, b), member.name)) return member;
    const dx = b.x - a.x, dy = b.y - a.y, square = dx * dx + dy * dy;
    const t = square ? Math.max(0, Math.min(1, ((at.x - a.x) * dx + (at.y - a.y) * dy) / square)) : 0;
    const gap = distance(at, { x: a.x + t * dx, y: a.y + t * dy });
    if (gap >= best) continue;
    hit = member;
    best = gap;
  }
  return hit;
}

function bounds(a, b) {
  return { x: Math.min(a.x, b.x), y: Math.min(a.y, b.y), right: Math.max(a.x, b.x), bottom: Math.max(a.y, b.y) };
}

function segmentCrosses(a, b, box) {
  let start = 0, end = 1;
  for (const [axis, min, max] of [["x", box.x, box.right], ["y", box.y, box.bottom]]) {
    const step = b[axis] - a[axis];
    if (!step) {
      if (a[axis] < min || a[axis] > max) return false;
      continue;
    }
    const t1 = (min - a[axis]) / step, t2 = (max - a[axis]) / step;
    start = Math.max(start, Math.min(t1, t2));
    end = Math.min(end, Math.max(t1, t2));
    if (start > end) return false;
  }
  return true;
}

function selectBox(drag) {
  const box = bounds(drag.at, drag.to);
  const crossing = drag.to.x < drag.at.x;
  const projected = Object.fromEntries(Object.entries(positions()).map(([id, position]) => [id, screen(position)]));
  const inside = p => p.x >= box.x && p.x <= box.right && p.y >= box.y && p.y <= box.bottom;
  const members = state.model.members.filter(({ a, b }) =>
    crossing ? segmentCrosses(projected[a], projected[b], box) : inside(projected[a]) && inside(projected[b]));
  const nodes = state.model.nodes.filter(node => inside(projected[node.id]));
  setSelection([...members.map(({ id }) => ({ kind: "member", id })), ...nodes.map(({ id }) => ({ kind: "node", id }))],
    drag.additive);
}

function beginGesture(event) {
  if (state.gesture || (event.button !== 0 && event.button !== 1)) return;
  const at = point(event);
  const points = positions();
  const node = hitNode(at, points) ?? state.model.nodes.find(item => hitLabel(at, nodeLabel(screen(points[item.id])), item.name));
  const member = node ? null : hitMember(at, points);
  const toggle = event.ctrlKey || event.metaKey;
  const drag = { kind: member ? "pick-member" : "box", at, to: at, pointer: event.pointerId, node, member,
    toggle, additive: toggle || event.shiftKey };
  if (state.space || event.button === 1 || state.mode === "pan") {
    Object.assign(drag, { kind: "pan", x: view.x, y: view.y });
  } else if (state.surface === "sketch") {
    if (state.mode === "node" && !node && !member) drag.kind = "place";
    else if (state.mode === "member" && state.start && node?.id !== state.start) drag.kind = "end";
    else if (node && (state.mode === "move" || event.altKey)) {
      drag.kind = "move";
      drag.nodes = state.selections.has(node.id) ? state.model.nodes.filter(item => state.selections.has(item.id)) : [node];
    } else if (node && state.mode !== "node") drag.kind = "connect";
    else if (node) drag.kind = "pick-node";
  } else if (node) drag.kind = "pick-node";
  event.preventDefault();
  canvas.focus({ preventScroll: true });
  canvas.setPointerCapture(event.pointerId);
  state.gesture = drag;
}

function updateGesture(event) {
  const at = state.pointer = point(event);
  const drag = state.gesture;
  if (!drag) {
    if (state.start) draw();
    return;
  }
  if (drag.pointer !== event.pointerId || (!drag.moved && distance(drag.at, at) < 5)) return;
  drag.to = at;
  drag.moved = true;
  const dx = at.x - drag.at.x, dy = at.y - drag.at.y;
  if (drag.kind === "pick-member") drag.kind = "box";
  if (drag.kind === "pan") {
    view.x = drag.x + dx;
    view.y = drag.y + dy;
  } else if (drag.kind === "move") {
    const { x, y } = drag.node;
    const target = snapPosition({ x: x + dx / view.zoom, y: y - dy / view.zoom });
    drag.delta = { x: target.x - x, y: target.y - y };
  }
  draw();
}

function finishGesture(event) {
  const drag = state.gesture;
  if (!drag || drag.pointer !== event.pointerId) return;
  updateGesture(event);
  state.gesture = null;
  const { kind, node, member, moved, additive, toggle } = drag;
  const at = state.pointer;
  if (kind === "move" && moved) {
    const before = snapshot();
    for (const item of drag.nodes) {
      item.x += drag.delta.x;
      item.y += drag.delta.y;
    }
    if (!state.selections.has(node.id)) select("node", node.id);
    remember(before);
  } else if (kind === "connect" && moved) {
    connect(node.id, hitNode(at, positions())?.id, world(at));
  } else if (kind === "place" && !moved) {
    const before = snapshot();
    select("node", addNode(world(at)).id);
    remember(before);
  } else if (kind === "end" && !moved) {
    if (node?.id === state.start) state.start = null;
    else connect(state.start, node?.id, world(at));
  } else if (kind === "box" && moved) {
    selectBox(drag);
  } else if (kind !== "pan" && !moved) {
    if (node) {
      if (state.mode === "member") state.start = state.start === node.id ? null : node.id;
      select("node", node.id, additive, toggle);
    } else if (member) select("member", member.id, additive, toggle);
    else if (!additive) select(null);
  }
  renderCaption();
  draw();
}

function cancelGesture() {
  const drag = state.gesture;
  state.gesture = null;
  state.start = null;
  if (drag && canvas.hasPointerCapture(drag.pointer)) canvas.releasePointerCapture(drag.pointer);
  renderCaption();
  draw();
}

canvas.addEventListener("pointerdown", beginGesture);
canvas.addEventListener("pointermove", updateGesture);
canvas.addEventListener("pointerup", finishGesture);
for (const type of ["pointercancel", "lostpointercapture"]) {
  canvas.addEventListener(type, event => { if (state.gesture && state.gesture.pointer === event.pointerId) cancelGesture(); });
}
canvas.addEventListener("pointerleave", () => {
  if (state.gesture) return;
  state.pointer = null;
  if (state.start) draw();
});
canvas.addEventListener("auxclick", event => { if (event.button === 1) event.preventDefault(); });
canvas.addEventListener("wheel", event => {
  event.preventDefault();
  if (state.gesture) return;
  const at = point(event);
  const anchor = world(at);
  view.zoom = Math.max(.003, Math.min(75, view.zoom * Math.exp(-event.deltaY * .0015)));
  view.x = at.x - anchor.x * view.zoom;
  view.y = at.y + anchor.y * view.zoom;
  draw();
}, { passive: false });

for (const button of document.querySelectorAll("[data-mode]")) button.onclick = () => setMode(button.dataset.mode);
for (const button of document.querySelectorAll("[data-view]")) button.onclick = () => setView(button.dataset.view);
$("fit").onclick = fit;
$("undo").onclick = () => travelHistory(state.undo, state.redo);
$("redo").onclick = () => travelHistory(state.redo, state.undo);
$("snap").onclick = () => {
  state.snap = !state.snap;
  $("snap").setAttribute("aria-pressed", state.snap);
  draw();
};
window.addEventListener("keydown", event => {
  if (event.target.matches?.("input,select,textarea,button,summary")) return;
  const key = event.key.toLowerCase();
  const modes = { v: "select", n: "node", l: "member", m: "move", h: "pan" };
  if (key === " ") { state.space = true; event.preventDefault(); }
  else if ((event.ctrlKey || event.metaKey) && key === "z") { event.preventDefault(); (event.shiftKey ? $("redo") : $("undo")).click(); }
  else if ((event.ctrlKey || event.metaKey) && key === "y") { event.preventDefault(); $("redo").click(); }
  else if (key === "escape") cancelGesture();
  else if (key === "delete") { event.preventDefault(); remove(); }
  else if (key === "f") fit();
  else if (key === "g") $("snap").click();
  else if (modes[key]) setMode(modes[key]);
});
window.addEventListener("keyup", event => { if (event.key === " ") state.space = false; });
window.addEventListener("blur", () => { state.space = false; });
new ResizeObserver(() => resize()).observe(canvas);

window.compileLinkageForPs = scene => {
  try { return { plan: compile(state.model, scene.frames, true).plan }; }
  catch (error) { return { error: error.message }; }
};

window.chrome?.webview?.addEventListener("message", event => {
  if (event.data.type !== "scene") return;
  const fitMotion = state.surface === "motion" && !state.compiled;
  state.scene = event.data.scene;
  render();
  if (fitMotion && state.compiled) fit();
});
render();
post({ type: "ready" });
