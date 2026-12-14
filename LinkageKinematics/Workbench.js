"use strict";

const { isDrive, validate } = Kinematics;
const { compile, bindingChecklist, cylinderEnds, xgunLoop, xgunReferencePlan, pointKey, axisKey, bodyKey, barrelKey } = LinkagePlan;
const $ = id => document.getElementById(id);
const canvas = $("canvas");
const ctx = canvas.getContext("2d");
const nodeTypes = { free: "活动点", fixed: "固定点", guide: "导轨滑块" };
const memberTypes = { rigid: "刚性连杆", rotary: "旋转驱动", linear: "定轴直线驱动", cylinder: "铰接伸缩驱动" };
const sketchFormat = "TxTools.LinkageSketch";
const memberColors = ["#ac3349", "#18699d", "#24734d", "#86459a", "#9c5517", "#08777d", "#5446a0",
  "#a43677", "#5c6d17", "#0d5792", "#a34e36", "#41783a", "#6d4278", "#826112", "#463f85", "#973b29"];
const state = {
  model: { nodes: [], members: [], outputs: [] },
  scene: { frames: {}, bodies: {}, target: false },
  selections: new Map(), surface: "sketch", next: 1,
  exampleFrames: null, lastSetup: "",
  undo: [], redo: [], gesture: null, space: false, snap: false, compiled: null, collapsed: false, editMotion: false
};
const view = { x: 0, y: 0, zoom: 1, width: 0, height: 0 };
const post = message => window.chrome?.webview?.postMessage(message);
const format = (number, digits = 2) => Number.isFinite(number) ? Number(number.toFixed(digits)).toString() : "";
const findItem = ({ kind, id }) => state.model[kind === "node" ? "nodes" : "members"].find(item => item.id === id);
const selected = () => state.selections.size === 1 ? findItem(state.selections.values().next().value) : null;
const snapshot = () => ({ model: JSON.stringify(state.model), selections: [...state.selections.values()],
  exampleFrames: state.exampleFrames });
const previewFrames = () => {
  const frames = state.scene.frames;
  return state.exampleFrames && !state.scene.target ? state.exampleFrames : frames;
};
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
  const selection = item && state.selections.get(item.id);
  post(item ? { type: "selection", ...selection, name: item.name, role: item.type,
    color: selection.part === "barrel" ? item.barrelColor : item.color }
    : { type: "selection", count: state.selections.size });
}

function setSelection(items, additive = false, toggle = false, notifyHost = true) {
  if (!additive) state.selections.clear();
  for (const item of items) {
    const wasSelected = state.selections.delete(item.id);
    if (!toggle || !wasSelected) state.selections.set(item.id, item);
  }
  if (notifyHost) notifySelection();
  renderProperties();
  renderCaption();
  draw();
}

function select(kind, id, additive, toggle, part) {
  setSelection(id ? [{ kind, id, part }] : [], additive, toggle);
}

function setView(surface) {
  cancelGesture();
  if (state.surface !== surface) state.editMotion = false;
  state.surface = surface;
  for (const button of document.querySelectorAll("[data-view]")) button.setAttribute("aria-pressed", button.dataset.view === surface);
  $("structure").hidden = surface !== "structure";
  $("tools").hidden = $("caption").hidden = canvas.hidden = surface === "structure";
  $("snap").hidden = surface !== "sketch";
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
  state.exampleFrames = previous.exampleFrames;
  state.compiled = null;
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
  if (existing) return select("member", existing.id);
  const before = snapshot();
  const b = second ? state.model.nodes.find(node => node.id === second) : addNode(endpoint);
  const member = addMember(a, b);
  select("member", member.id);
  remember(before);
}

function randomMemberColor(members) {
  const used = new Set(members.flatMap(member => [member.color, member.barrelColor]));
  const unused = memberColors.filter(color => !used.has(color));
  const choices = unused.length ? unused : memberColors;
  return choices[Math.floor(Math.random() * choices.length)];
}

function addMember(a, b, attributes = { color: randomMemberColor(state.model.members) }) {
  const id = "L" + state.next++;
  const prefix = "drive_" + id;
  const names = new Set(state.model.members.map(member => member.driver.toLowerCase()));
  let driver = prefix;
  for (let suffix = 2; names.has(driver.toLowerCase()); suffix++) driver = prefix + "_" + suffix;
  const member = { id, name: id, a: a.id, b: b.id, type: "rigid", driver,
    gain: 1, value: 0, low: -30, high: 30, ref: "", length: 1, angle: 0, ...attributes };
  state.model.members.push(member);
  return member;
}

function importSketch(text, restore = false) {
  const file = JSON.parse(text);
  if (!file || typeof file !== "object") throw new Error("草图文件须包含 JSON 对象。");
  if (file.format !== undefined && (file.format !== sketchFormat || file.version !== 1))
    throw new Error("草图文件格式或版本不受支持。");
  const source = file.format === sketchFormat ? file.model : file;
  if (!Array.isArray(source?.nodes) || !Array.isArray(source?.members))
    throw new Error("草图文件缺少节点或杆件列表。");
  if (source.nodes.concat(source.members).some(item => !item || typeof item !== "object" || Array.isArray(item)))
    throw new Error("节点或杆件格式无效。");
  const readColor = value => typeof value === "string" && /^#[0-9a-f]{6}$/i.test(value) ? value.toLowerCase() : undefined;

  const nodes = source.nodes.map(({ id, name, type, x, y, axis = 0, side = 0, bindingCaption }) => ({
    id, name, type, x, y, axis, side, bindingCaption: typeof bindingCaption === "string" ? bindingCaption : undefined
  }));
  const members = source.members.map(({ id, name, type, a, b, driver = "drive_" + id, gain = 1, value = 0,
    low, high, autoLimits, ref = "", length = 1, angle = 0, bindingCaption, color, barrelColor }) => {
    const estimate = type === "cylinder" && (autoLimits === true || (low == null && high == null));
    const range = type === "linear" || type === "cylinder" ? 10 : 30;
    low ??= Math.min(-range, value);
    high ??= Math.max(range, value);
    if (typeof driver !== "string" || typeof ref !== "string" || ![low, high].every(Number.isFinite))
      throw new Error("杆件 " + id + " 的驱动参数格式无效。");
    return { id, name, type, a, b, driver, gain, value, low, high, ref, length, angle,
      autoLimits: type === "cylinder" ? estimate : undefined,
      color: readColor(color), barrelColor: readColor(barrelColor),
      bindingCaption: typeof bindingCaption === "string" ? bindingCaption : undefined };
  });
  const model = { nodes, members, outputs: [], requirePhysicalBindings: source.requirePhysicalBindings === true,
    createPoses: source.createPoses === true };
  if (source.xgun != null) {
    const { stroke, opening, wear } = source.xgun;
    if (![stroke, opening, wear].every(Number.isFinite) || stroke <= 0 || opening <= 0 || wear < 0)
      throw new Error("X 枪的行程、开口或磨量无效。");
    model.xgun = { stroke, opening, wear };
  }
  validate(model, { draft: true });
  for (const member of members) {
    if (file.format === undefined && !member.color) member.color = randomMemberColor(members);
    if (member.type === "cylinder" && member.color && !member.barrelColor) member.barrelColor = randomMemberColor(members);
  }

  // Bindings in PS are keyed by canvas ID. Allocate fresh IDs even when a file was saved from this window.
  let next = state.next;
  function allocate(id, prefix) {
    if (!restore) return prefix + next++;
    if (!new RegExp("^" + prefix + "[1-9][0-9]{0,8}$").test(id)) throw new Error("已保存的机构编号无效。");
    next = Math.max(next, Number(id.slice(1)) + 1);
    return id;
  }
  const nodeIds = new Map(nodes.map(node => [node.id, allocate(node.id, "N")]));
  const memberIds = new Map(members.map(member => [member.id, allocate(member.id, "L")]));
  for (const node of nodes) node.id = nodeIds.get(node.id);
  for (const member of members) {
    member.id = memberIds.get(member.id);
    member.a = nodeIds.get(member.a);
    member.b = nodeIds.get(member.b);
    if (member.ref) member.ref = memberIds.get(member.ref);
  }

  const before = snapshot();
  cancelGesture();
  state.model = model;
  state.next = next;
  state.exampleFrames = null;
  state.compiled = null;
  state.scene = { ...state.scene, frames: {}, bodies: {} };
  post({ type: "sketchImportResult" });
  select(null);
  if (restore) state.undo.length = state.redo.length = 0;
  else remember(before);
  setView("sketch");
}

const examples = {
  fourbar: {
    nodes: [["A", 0, 0, "fixed"], ["B", 65, 38], ["C", 190, 90], ["D", 235, 0, "fixed"]],
    members: [[0, 1, "曲柄", "rotary", -10, 10], [1, 2, "连杆"], [3, 2, "摇杆"]]
  },
  xgun: {
    nodes: [["A", 0, 0, "fixed", "A 缸体固定铰"], ["O", 220, 0, "fixed", "O 动臂固定铰"],
      ["C", 184, 185, "free", "C 活塞杆与动臂共用铰"]],
    members: [[0, 2, "气缸 A–C", "cylinder", -60, 60], [1, 2, "动臂 O–C", "rigid", -30, 30, "动臂几何"]]
  },
  slider: {
    nodes: [["A", 0, 0, "fixed"], ["B", 65, 38], ["C", 190, 0, "guide"]],
    members: [[0, 1, "曲柄", "rotary", -25, 25], [1, 2, "连杆"]]
  },
  cascade: {
    nodes: [["A", 0, 0, "fixed"], ["O", 220, 0, "fixed"], ["C", 184.493, 184.617],
      ["P1", 297.395, 92.545], ["P2", 258.204, 0, "fixed"], ["P3", 383.353, 87.275],
      ["P4", 384.671, 1.317, "fixed"], ["P5", 436.707, 139.311], ["P6", 454.162, 82.335, "fixed"]],
    members: [[0, 2, "气缸", "cylinder", -40, 25], [1, 2, "一级摇杆"], [2, 3, "级间连杆一"],
      [4, 3, "二级摇杆"], [3, 5, "级间连杆二"], [6, 5, "三级摇杆"], [5, 7, "级间连杆三"], [8, 7, "末端摇杆"]]
  }
};

function loadExample(key) {
  const full = key === "xgunFull";
  const example = examples[full ? "xgun" : key];
  if (!example) return;
  const before = snapshot();
  cancelGesture();
  state.model = { nodes: [], members: [], outputs: [], requirePhysicalBindings: key === "xgun" || full };
  if (full) state.model.xgun = { stroke: 100, opening: 185, wear: 10 };
  state.compiled = null;
  const nodes = example.nodes.map(([name, x, y, type = "free", bindingCaption]) => {
    const node = addNode({ x, y });
    return Object.assign(node, { name, x, y, type, bindingCaption });
  });
  for (const [a, b, name, type = "rigid", low = -30, high = 30, bindingCaption] of example.members) {
    addMember(nodes[a], nodes[b], { name, type, low, high, bindingCaption });
  }
  if (full) {
    Object.assign(state.model.members[0], { driver: "j1" });
    applyXGunParameters();
  }
  state.exampleFrames = Object.fromEntries(nodes.map(({ id, x, y }) => [pointKey(id), { point: [x, y, 0] }]));
  for (const node of nodes.filter(item => item.type === "guide"))
    state.exampleFrames[axisKey(node.id)] = { point: [node.x + 80, node.y, 0] };
  select(null);
  remember(before);
  setView("motion");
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
  state.compiled = null;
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
  const container = $("properties");
  container.replaceChildren();
  const item = selected();
  const count = state.selections.size;
  const motion = state.surface === "motion" && state.model.members.some(isDrive);
  const structure = state.surface === "structure";
  const hasControls = !!state.model.xgun || (!structure && (count > 0 || motion));
  $("edit-motion").hidden = !motion || !count || state.collapsed;
  $("edit-motion").textContent = state.editMotion ? "只看驱动" : "编辑参数";
  $("edit-motion").setAttribute("aria-expanded", String(state.editMotion));
  $("details").hidden = structure && !state.model.xgun;
  $("selection").textContent = !structure && item ? item.name :
    !structure && count ? "已选 " + count + " 项" : state.model.xgun ? "X 枪参数" : motion ? "驱动预览" : "草图";
  $("counts").textContent = state.model.nodes.length + " 个节点 · " + state.model.members.length + " 根杆件";
  $("toggle-properties").hidden = !hasControls;
  $("toggle-properties").textContent = state.collapsed ? "展开面板" : "收起面板";
  $("example-guide").hidden = !state.model.xgun && (count > 0 || !xgunLoop(state.model) || !state.model.requirePhysicalBindings);
  $("toggle-properties").setAttribute("aria-expanded", String(!state.collapsed));
  $("inspector").hidden = !hasControls || state.collapsed;
  container.hidden = structure || !count || (motion && !state.editMotion);
  if (container.hidden) return;
  function row() {
    const line = document.createElement("div");
    line.className = "fields";
    container.append(line);
    return line;
  }
  let panel = row();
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
  if (!item) return;
  const isNode = state.selections.get(item.id).kind === "node";
  const prop = (key, label, choices) => field(panel, label, item[key], value => {
    item[key] = value;
    if (key === "type" && !isNode) {
      item.autoLimits = value === "cylinder" ? true : undefined;
      if (!["rotary", "linear"].includes(value)) item.ref = "";
      if (value === "cylinder" && item.color && !item.barrelColor) item.barrelColor = randomMemberColor(state.model.members);
      if (value === "linear") {
        for (const member of state.model.members) if (member.ref === item.id) member.ref = "";
      }
      item.value = 0;
      item.low = value === "rotary" ? -30 : -10;
      item.high = -item.low;
    }
    if (item.type === "cylinder" && (key === "low" || key === "high")) item.autoLimits = false;
    if ((key === "low" || key === "high") && item.low <= item.high) {
      item.value = Math.max(item.low, Math.min(item.high, item.value));
    }
  }, choices);
  prop("name", "名称");
  prop("type", isNode ? "约束" : "类型", Object.entries(isNode ? nodeTypes : memberTypes));
  const removeButton = actionButton("删除", remove);
  removeButton.className = "remove";
  if (!isNode) {
    for (const [key, other] of [["a", "b"], ["b", "a"]]) {
      prop(key, key.toUpperCase(), state.model.nodes.filter(node => node.id !== item[other]).map(node => [node.id, node.name]));
    }
    panel.append(actionButton("交换 A/B", () => {
      const before = snapshot();
      [item.a, item.b] = [item.b, item.a];
      remember(before);
    }));
    panel.append(removeButton);
    if (isDrive(item) && !state.model.xgun) {
      panel = row();
      prop("driver", "关节名");
      prop("gain", "倍率");
      const unit = item.type === "rotary" ? "°" : "mm";
      prop("low", "下限 " + unit);
      prop("high", "上限 " + unit);
      if (item.type === "cylinder") {
        panel = row();
        panel.append(actionButton("反向驱动", () => {
          const before = snapshot();
          item.gain = -item.gain;
          item.value = -item.value;
          [item.low, item.high] = [-item.high, -item.low];
          remember(before);
        }));
        const span = item.high - item.low;
        if (span > 0) {
          for (const [label, low] of [["零位为下限", 0], ["零位为上限", -span]]) {
            panel.append(actionButton(label, () => {
              const before = snapshot();
              Object.assign(item, { low, high: low + span, value: 0, autoLimits: false });
              remember(before);
            }));
          }
        }
        panel = row();
        const estimate = cylinderEstimate(item);
        if (estimate && item.autoLimits !== false) {
          panel.classList.add("estimate");
          panel.append("预估限位 · 按安装长度 ±10% 和机构行程计算，请核对实物");
          panel.append(actionButton("采用当前值", () => {
            const before = snapshot();
            item.autoLimits = false;
            remember(before);
          }));
        } else if (estimate) {
          panel.append(actionButton("重新估算", () => {
            const before = snapshot();
            item.autoLimits = true;
            remember(before);
          }));
        } else if (item.autoLimits !== false) panel.append("在 PS 拾取两个铰点后预估限位");
      }
      if (item.type === "rotary" || item.type === "linear") {
        prop("ref", "方向参考", [["", "固定方向"], ...state.model.members
          .filter(member => member.id !== item.id && member.type !== "linear").map(member => [member.id, member.name])]);
      }
    }
    panel = row();
    panel.classList.add("muted");
    const frames = previewFrames();
    const a = frames[pointKey(item.a)]?.point;
    const b = frames[pointKey(item.b)]?.point;
    if (a && b) {
      const length = state.compiled?.lengths[item.id] ?? Math.hypot(...a.map((value, i) => value - b[i]));
      panel.append((frames === state.exampleFrames ? "示例" : "PS") + " 零位长度 " + format(length) + " mm");
    }
    if (item.type === "cylinder") {
      const part = state.selections.get(item.id).part;
      if (part) {
        const barrel = part === "barrel";
        const count = state.scene.bodies[(barrel ? barrelKey : bodyKey)(item.id)] || 0;
        panel.append("　" + (barrel ? "缸体" : "活塞杆") + (count ? " · 已绑 " + count + " 件" : " · 待绑定"));
      }
    } else {
      const count = state.scene.bodies[bodyKey(item.id)] || 0;
      if (count) panel.append("　已绑 " + count + " 件几何");
    }
    if (!panel.hasChildNodes()) panel.remove();
  } else panel.append(removeButton);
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
    const label = document.createElement("div");
    label.className = "drive";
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
    number.setAttribute("aria-label", member.name + " 驱动值");
    function apply(value) {
      if (!Number.isFinite(value) || member.low >= member.high) { number.value = member.value; return; }
      member.value = Math.max(member.low, Math.min(member.high, value));
      slider.value = number.value = member.value;
      compute();
      renderStatus();
      draw();
    }
    slider.addEventListener("input", () => apply(slider.valueAsNumber));
    number.addEventListener("change", () => apply(number.valueAsNumber));
    const limitButton = (name, value) => {
      const button = actionButton(format(value), () => apply(value));
      button.title = member.name + " · 预览" + name;
      button.setAttribute("aria-label", button.title);
      button.disabled = slider.disabled;
      return button;
    };
    label.append(member.name, limitButton("下限", member.low), slider, limitButton("上限", member.high),
      number, member.type === "rotary" ? "°" : "mm");
    panel.append(label);
  }
  if (drivers.length) {
    const zero = document.createElement("button");
    zero.textContent = drivers.length > 1 ? "全部归零" : "归零";
    zero.addEventListener("click", () => { for (const member of drivers) member.value = 0; render(); });
    panel.append(zero);
  }
}

function renderStructure() {
  if (state.surface !== "structure") return;
  const panel = $("structure");
  const expanded = new Set(Array.from(panel.querySelectorAll("details[open]"), d => d.dataset.joint));
  const scroll = panel.scrollTop;
  panel.replaceChildren();
  if (!state.model.xgun) {
    const options = document.createElement("div");
    options.className = "bar";
    for (const [key, caption] of [["requirePhysicalBindings", "要求运动件绑定几何"],
      ["createPoses", "生成 HOME 和各驱动轴极限姿态"]]) {
      const label = document.createElement("label");
      const check = document.createElement("input");
      check.type = "checkbox";
      check.checked = Boolean(state.model[key]);
      check.onchange = () => {
        const before = snapshot();
        state.model[key] = check.checked;
        remember(before);
      };
      label.append(check, caption);
      options.append(label);
    }
    panel.append(options);
  }
  if (!state.compiled) {
    panel.append(state.error || "拾取 PS 零位坐标后，预览将显示 Link、Joint 和从动公式。");
    return;
  }
  const { links, joints, formulas } = displayPlan();
  const names = new Map(links.map(link => [link.id, link.name]));
  const byJoint = new Map(formulas.map(row => [row.name, row.formula]));
  const list = document.createElement("ul");
  const title = document.createElement("h2");
  title.textContent = names.get("base");
  panel.append(title);
  const { plane } = state.compiled;
  const vector = values => "(" + values.map(value => format(value, 4)).join(", ") + ")";
  const planeInfo = document.createElement("p");
  planeInfo.textContent = (plane.xgunAnchor ? "X 枪投影基准 A " : "投影基准点 " + plane.anchorName + " ") + vector(plane.origin) +
    " mm · 法向 " + vector(plane.normal);
  const deviations = document.createElement("p");
  deviations.textContent = "到平面的有向距离（mm） · " + state.model.nodes
    .map(node => node.name + " " + format(plane.offsets[node.id], 3)).join(" / ");
  panel.append(planeInfo, deviations, list);
  function branch(parent, into) {
    for (const joint of joints.filter(item => item.parent === parent)) {
      const li = document.createElement("li");
      const details = document.createElement("details");
      details.dataset.joint = joint.name;
      details.open = expanded.has(joint.name);
      const heading = document.createElement("summary");
      const formula = byJoint.get(joint.name);
      heading.textContent = joint.name + " · " + joint.type + " · " + (formula ? "从动" : "驱动") + " → " + names.get(joint.child);
      details.append(heading);
      if (joint.pivot && joint.axis) {
        const axis = document.createElement("div");
        axis.textContent = "轴上一点 " + vector(joint.pivot) + " mm · 方向 " + vector(joint.axis);
        details.append(axis);
      }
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
  panel.scrollTop = scroll;
}

function displayPlan() {
  return state.model.xgun && xgunLoop(state.model)
    ? xgunReferencePlan(state.model, state.compiled.result.reference.positions) : state.compiled.plan;
}

function applyXGunParameters() {
  const loop = xgunLoop(state.model);
  if (!loop) return;
  const { stroke, opening, wear } = state.model.xgun;
  Object.assign(loop.cylinder, { gain: stroke / opening, low: -opening, high: wear,
    value: Math.max(-opening, Math.min(wear, loop.cylinder.value)) });
}

function renderXGunParameters() {
  const panel = $("xgun-parameters");
  panel.replaceChildren();
  panel.hidden = !state.model.xgun;
  if (panel.hidden) return;
  const loop = state.model.nodes.length === 3 && state.model.members.length === 2 ? xgunLoop(state.model) : null;
  for (const [key, caption] of [["stroke", "活塞行程 mm"], ["opening", "焊钳开口 mm"], ["wear", "磨量 mm"]]) {
    field(panel, caption, state.model.xgun[key], value => {
      if (key === "wear" ? value >= 0 : value > 0) {
        state.model.xgun[key] = value;
        applyXGunParameters();
      }
    });
  }
  const button = actionButton("继续完整 X 枪向导", () => {
    post({ type: "xgunWizard", a: loop.a, o: loop.o, c: loop.c, cylinder: loop.cylinder.id, arm: loop.arm.id,
      ...state.model.xgun });
  });
  button.disabled = !loop || !state.scene.target || ![loop.a, loop.o, loop.c].every(id => state.scene.frames[pointKey(id)]);
  panel.append(button);
}

function cylinderEstimate(member) {
  if (!state.scene.target || state.model.xgun || member.type !== "cylinder") return null;
  return LinkagePlan.estimateCylinderLimits(member, state.scene.frames, state.compiled, state.model);
}

function prefillCylinderLimits() {
  let changed = false;
  for (const member of state.model.members) {
    if (member.autoLimits === false) continue;
    const estimate = cylinderEstimate(member);
    if (!estimate || (member.low === estimate.low && member.high === estimate.high)) continue;
    member.low = estimate.low;
    member.high = estimate.high;
    member.value = Math.max(member.low, Math.min(member.high, member.value));
    changed = true;
  }
  return changed;
}

function compute() {
  state.compiled = null;
  state.error = "";
  try {
    if (state.model.members.length) state.compiled = compile(state.model, previewFrames());
  } catch (error) {
    state.error = error.message;
  }
}

function notifySetup() {
  const tasks = bindingChecklist(state.model);
  const estimates = [];
  for (const member of state.model.members) {
    if (member.autoLimits !== false && cylinderEstimate(member))
      estimates.push(member.name + " " + format(member.low) + " ～ " + format(member.high) + " mm");
  }
  for (const task of tasks) {
    if (task.key.startsWith("point:")) task.offset = state.compiled?.plane.offsets[task.key.slice(6)];
  }
  // Keep sketch colors intact. Give repeated PS geometry roles their own preview colors.
  const used = new Set(tasks.map(task => task.color).filter(Boolean));
  const roles = new Set();
  const available = memberColors.filter(color => !used.has(color));
  for (const task of tasks) {
    if (!task.tone || task.color) continue;
    if (roles.has(task.tone) && available.length) task.color = available.shift();
    roles.add(task.tone);
  }
  const scene = state.scene;
  const bindingsComplete = state.model.members.length > 0 && scene.target && tasks.every(task =>
    !task.required || Boolean(scene.frames[task.key] || scene.bodies[task.key]));
  let problem = state.model.members.length ? "" : "请先在草图添加连杆。";
  if (bindingsComplete) {
    try {
      if (!state.compiled || previewFrames() !== scene.frames) throw new Error(state.error || "机构暂未通过零位校核。");
      state.compiled.validateLimits();
    } catch (error) {
      problem = error.message;
    }
  }
  const full = Boolean(state.model.xgun);
  if (full) problem = "通过左侧「继续完整 X 枪向导」完成建模。";
  const message = { type: "setup", tasks, estimates, ready: !full && bindingsComplete && !problem, problem, revision: scene.revision };
  const signature = JSON.stringify(message);
  if (signature === state.lastSetup) return;
  state.lastSetup = signature;
  post(message);
}

function renderCaption() {
  $("empty").hidden = state.model.nodes.length > 0 || state.surface !== "sketch";
  $("caption").textContent = state.surface === "motion"
    ? (!state.compiled ? "等待有效零位 · 当前显示草图" :
      (previewFrames() === state.exampleFrames ? "示例坐标" : "PS 实测投影") + " · 虚线为零位 · 点击滑条两端预览限位")
    : "空白单击加点 · 从节点拖出连杆 · 空白拖动框选 · 右键拖节点移动 · 中键平移";
}

function renderStatus() {
  const panel = $("status");
  const result = state.compiled?.result;
  const problems = state.surface === "motion" && result?.current.problems.join(" ");
  panel.classList.toggle("error", Boolean(state.surface !== "sketch" && (state.error || problems)));
  panel.textContent = problems || (state.surface !== "sketch" && state.error && (state.scene.target || state.exampleFrames) ? state.error : "") || (result
    ? (state.model.xgun ? "X 枪参考 · " : "方案 · ") + displayPlan().joints.length + " 个关节 · " +
      displayPlan().formulas.length + " 条公式" +
      (previewFrames() === state.exampleFrames ? "　示例坐标，创建前请在当前设备拾取。" : "") +
      (result.conditional ? " 驱动组合须同时满足闭环约束。" : "") +
      (result.reference.warnings.length ? " " + result.reference.warnings.join(" ") : "")
    : "绘制节点和连杆，然后在右栏选取目标设备，绑定零位坐标与几何。");
}

function render() {
  compute();
  if (prefillCylinderLimits()) compute();
  notifySetup();
  const exampleGuide = $("example-guide");
  exampleGuide.textContent = state.model.xgun ?
    "完整流程示例以闭合零位、负向开口为基准。先拾取 A、O、C 和几何，再继续原向导选电极帽、TCP 与开闭姿态。" :
    "可点选图中的缸体或活塞杆分别绑定几何。右栏清单显示 A、O、C 铰点和各组几何的完成状态。";
  renderXGunParameters();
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
  if (canvas.hidden) return;
  view.autoFit = true;
  const points = Object.values(positions());
  const result = state.surface === "motion" && state.compiled?.result;
  if (result) {
    points.push(...Object.values(result.reference.positions));
    for (const driver of state.model.members.filter(isDrive)) {
      for (const value of [driver.low, driver.high]) {
        const sample = result.sampleDrives({ [driver.driver]: value * (driver.type === "rotary" ? Kinematics.DEG : 1) });
        if (!sample.problems.length) points.push(...Object.values(sample.positions));
      }
    }
  }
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
  if (canvas.hidden || !canvas.clientWidth || !canvas.clientHeight) return;
  const dpr = window.devicePixelRatio || 1;
  const width = canvas.clientWidth, height = canvas.clientHeight;
  canvas.width = Math.round(width * dpr);
  canvas.height = Math.round(height * dpr);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  view.x += (width - view.width) / 2;
  view.y += (height - view.height) / 2;
  view.width = width;
  view.height = height;
  if (refit || (view.autoFit && !state.gesture)) fit();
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

function cylinderParts(member, a, b) {
  const length = distance(a, b);
  if (length < 1) return null;
  const along = { x: (b.x - a.x) / length, y: (b.y - a.y) / length };
  const side = { x: -along.y, y: along.x };
  const reference = state.surface === "motion" && state.compiled?.result.reference.positions;
  const zeroLength = reference ? distance(reference[member.a], reference[member.b]) * view.zoom : length;
  const shoulder = Math.min(zeroLength * .58, length * .76);
  const start = Math.min(shoulder * .3, 13);
  const halfWidth = Math.min(12, Math.max(6, length * .04));
  const at = (position, offset = 0) => ({
    x: a.x + along.x * position + side.x * offset,
    y: a.y + along.y * position + side.y * offset
  });
  const front = at(shoulder);
  const labels = length < 96 ? [] : [
    { part: "barrel", text: "缸体", point: memberLabel(at(start), at(shoulder), "缸体", halfWidth) },
    { part: "body", text: "活塞杆", point: memberLabel(front, b, "活塞杆", 0, -1) }
  ];
  return { start, front, shoulder, length, halfWidth, at, labels };
}

function drawCylinder(member, a, b, selection) {
  const parts = cylinderParts(member, a, b);
  if (!parts) return;
  const { start, front, shoulder, halfWidth, at, labels } = parts;
  const active = part => selection && (!selection.part || selection.part === part);
  const bound = part => state.scene.bodies[(part === "barrel" ? barrelKey : bodyKey)(member.id)] > 0;
  const color = member.barrelColor || "#007766";
  if (active("body")) line(front, b, "#bce5df", 13);
  line(front, b, member.color || "#79581a", 6);
  line(front, b, member.color ? "#ffffff99" : active("body") || bound("body") ? "#edc645" : "#e1b547", 3);
  line(a, at(start), color, 3);
  const corners = [at(start, halfWidth), at(shoulder, halfWidth), at(shoulder, -halfWidth), at(start, -halfWidth)];
  ctx.beginPath();
  ctx.moveTo(corners[0].x, corners[0].y);
  for (const corner of corners.slice(1)) ctx.lineTo(corner.x, corner.y);
  ctx.closePath();
  ctx.fillStyle = member.barrelColor ? color + (active("barrel") ? "6b" : bound("barrel") ? "48" : "24")
    : active("barrel") ? "#91d4c7" : bound("barrel") ? "#caebe3" : "#edf5f5";
  ctx.strokeStyle = color;
  ctx.lineWidth = active("barrel") ? 3 : 1.6;
  ctx.fill();
  ctx.stroke();
  line(at(shoulder, halfWidth), at(shoulder, -halfWidth), color, 2.5);
  for (const label of labels) {
    ctx.fillStyle = label.part === "barrel" ? color : member.color || "#765414";
    drawLabel(label.text, label.point);
  }
}

function draw() {
  if (canvas.hidden) return;
  $("zoom").textContent = format(view.zoom * 100, view.zoom < .1 ? 1 : 0) + "%";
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
  const fixed = new Set(state.model.nodes.filter(node => node.type === "fixed").map(node => node.id));
  for (const member of state.model.members) {
    if (reference) line(screen(reference[member.a]), screen(reference[member.b]), "#a1b7bf", 2, [5, 4]);
    const [start, end] = cylinderEnds(member, fixed);
    const a = screen(points[start]), b = screen(points[end]);
    const selected = state.selections.get(member.id);
    if (member.type === "cylinder") {
      drawCylinder(member, a, b, selected);
      continue;
    }
    const color = member.color || (fixed.has(start) && fixed.has(end) ? "#a95a21" : isDrive(member) ? "#007766" : "#265d9a");
    if (selected) line(a, b, "#bce5df", 12);
    line(a, b, color, isDrive(member) ? 5 : 3);
    ctx.fillStyle = color;
    drawLabel(member.name, memberLabel(a, b, member.name));
  }
  for (const node of state.model.nodes) {
    const p = screen(points[node.id]);
    const active = state.selections.has(node.id) || drag?.kind === "connect" && drag.node.id === node.id;
    const bound = state.scene.frames[pointKey(node.id)];
    if (node.type === "fixed") line({ x: p.x - 10, y: p.y + 8 }, { x: p.x + 10, y: p.y + 8 }, "#aa641a", 2);
    ctx.beginPath();
    if (node.type === "free") ctx.arc(p.x, p.y, 5, 0, 2 * Math.PI);
    else ctx.rect(p.x - 5, p.y - 5, 10, 10);
    ctx.fillStyle = active ? "#007766" : bound ? (node.type === "fixed" ? "#f5c78b" : "#a1d8cf") : "#fff";
    ctx.strokeStyle = "#385867";
    ctx.lineWidth = 1.7;
    ctx.fill();
    ctx.stroke();
    ctx.fillStyle = "#284c59";
    const label = nodeLabel(p, node.name);
    drawLabel(node.name, label);
  }
  if (drag?.kind === "connect" && drag.moved) {
    const end = hitNode(drag.to, points);
    const to = end ? screen(points[end.id]) : screen(snapPosition(world(drag.to)));
    line(screen(points[drag.node.id]), to, "#007766", 2, [6, 4]);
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

function nodeLabel(p, name) {
  const width = ctx.measureText(name).width;
  const x = p.x < view.width / 2 ? p.x - width - 9 : p.x + 9;
  return { x: Math.max(4, Math.min(x, view.width - width - 4)), y: p.y < 22 ? p.y + 17 : p.y - 7 };
}
function drawLabel(name, at) {
  ctx.save();
  ctx.lineWidth = 3;
  ctx.strokeStyle = "#ffffffee";
  ctx.lineJoin = "round";
  ctx.strokeText(name, at.x, at.y);
  ctx.fillText(name, at.x, at.y);
  ctx.restore();
}

function memberLabel(a, b, name, clearance = 0, direction = 1) {
  const width = ctx.measureText(name).width;
  const length = Math.max(1, distance(a, b));
  const side = b.x < a.x ? -1 : 1;
  const nx = side * (b.y - a.y) / length, ny = -Math.abs(b.x - a.x) / length;
  const gap = direction * (clearance + 6 + Math.abs(nx) * width / 2 + Math.abs(ny) * 6);
  const x = (a.x + b.x - width) / 2 + nx * gap, y = (a.y + b.y) / 2 + ny * gap + 4;
  return { x: Math.max(4, Math.min(x, view.width - width - 4)), y: Math.max(14, Math.min(y, view.height - 5)) };
}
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
  let best = Infinity, hit;
  const fixed = new Set(state.model.nodes.filter(node => node.type === "fixed").map(node => node.id));
  for (const member of state.model.members) {
    const [start, end] = cylinderEnds(member, fixed);
    const a = screen(points[start]), b = screen(points[end]);
    const parts = member.type === "cylinder" && cylinderParts(member, a, b);
    const hitPartLabel = parts?.labels?.find(label => hitLabel(at, label.point, label.text));
    if (hitPartLabel) return { member, part: hitPartLabel.part };
    if (!parts && hitLabel(at, memberLabel(a, b, member.name), member.name)) return { member };
    const dx = b.x - a.x, dy = b.y - a.y, square = dx * dx + dy * dy;
    const t = square ? Math.max(0, Math.min(1, ((at.x - a.x) * dx + (at.y - a.y) * dy) / square)) : 0;
    const gap = distance(at, { x: a.x + t * dx, y: a.y + t * dy });
    const part = parts ? (t * parts.length <= parts.shoulder ? "barrel" : "body") : undefined;
    if (gap >= best || gap > (part === "barrel" ? parts.halfWidth + 4 : 10)) continue;
    hit = { member, part };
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
  if (state.gesture || ![0, 1, 2].includes(event.button)) return;
  const at = point(event);
  const points = positions();
  const node = hitNode(at, points) ?? state.model.nodes.find(item => hitLabel(at, nodeLabel(screen(points[item.id]), item.name), item.name));
  const { member, part } = node ? {} : hitMember(at, points) || {};
  const toggle = event.ctrlKey || event.metaKey;
  const drag = { kind: member ? "pick-member" : "box", at, to: at, pointer: event.pointerId, node, member, part,
    toggle, additive: toggle || event.shiftKey };
  if (state.space || event.button === 1) {
    Object.assign(drag, { kind: "pan", x: view.x, y: view.y });
  } else if (state.surface === "sketch" && node && (event.button === 2 || event.altKey)) {
    drag.kind = "move";
    drag.nodes = state.selections.has(node.id) ? state.model.nodes.filter(item => state.selections.has(item.id)) : [node];
  } else if (event.button === 2) {
    return;
  } else if (node) {
    drag.kind = state.surface === "sketch" ? "connect" : "pick-node";
  }
  event.preventDefault();
  canvas.focus({ preventScroll: true });
  canvas.setPointerCapture(event.pointerId);
  state.gesture = drag;
}

function updateGesture(event) {
  const drag = state.gesture;
  if (!drag) return;
  const at = point(event);
  if (drag.pointer !== event.pointerId || (!drag.moved && distance(drag.at, at) < 5)) return;
  drag.to = at;
  drag.moved = true;
  const dx = at.x - drag.at.x, dy = at.y - drag.at.y;
  if (drag.kind === "pick-member") drag.kind = "box";
  if (drag.kind === "pan") {
    view.autoFit = false;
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
  const { kind, node, member, part, moved, additive, toggle } = drag;
  const at = point(event);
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
  } else if (kind === "box" && moved) {
    selectBox(drag);
  } else if (kind !== "pan" && !moved) {
    if (node) select("node", node.id, additive, toggle);
    else if (member) select("member", member.id, additive, toggle, part);
    else if (!additive && state.surface === "sketch") {
      const before = snapshot();
      select("node", addNode(world(at)).id);
      remember(before);
    } else if (!additive) select(null);
  }
  renderCaption();
  draw();
}

function cancelGesture() {
  const drag = state.gesture;
  state.gesture = null;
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
canvas.addEventListener("auxclick", event => { if (event.button === 1) event.preventDefault(); });
canvas.addEventListener("contextmenu", event => event.preventDefault());
canvas.addEventListener("wheel", event => {
  event.preventDefault();
  zoomAt(point(event), Math.exp(-event.deltaY * .0015));
}, { passive: false });

function zoomAt(at, factor) {
  if (state.gesture || canvas.hidden) return;
  view.autoFit = false;
  const anchor = world(at);
  view.zoom = Math.max(.003, Math.min(75, view.zoom * factor));
  view.x = at.x - anchor.x * view.zoom;
  view.y = at.y + anchor.y * view.zoom;
  draw();
}

$("zoom-in").onclick = () => zoomAt({ x: view.width / 2, y: view.height / 2 }, 1.25);
$("zoom-out").onclick = () => zoomAt({ x: view.width / 2, y: view.height / 2 }, 0.8);
$("edit-motion").onclick = () => {
  state.editMotion = !state.editMotion;
  renderProperties();
};
$("toggle-properties").onclick = () => {
  state.collapsed = !state.collapsed;
  renderProperties();
};

for (const button of document.querySelectorAll("[data-view]")) button.onclick = () => setView(button.dataset.view);
$("example").onchange = event => {
  loadExample(event.target.value);
  event.target.value = "";
};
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
  if (key === " ") { state.space = true; event.preventDefault(); }
  else if ((event.ctrlKey || event.metaKey) && key === "z") { event.preventDefault(); (event.shiftKey ? $("redo") : $("undo")).click(); }
  else if ((event.ctrlKey || event.metaKey) && key === "y") { event.preventDefault(); $("redo").click(); }
  else if (key === "escape") {
    if (state.gesture) cancelGesture();
    else select(null);
  }
  else if (key === "delete") { event.preventDefault(); remove(); }
  else if (key === "f") fit();
  else if (key === "g") $("snap").click();
});
window.addEventListener("keyup", event => { if (event.key === " ") state.space = false; });
window.addEventListener("blur", () => { state.space = false; });
new ResizeObserver(() => resize()).observe(canvas);

window.compileLinkageForPs = scene => {
  try { return { plan: compile(state.model, scene.frames, true).plan, model: state.model }; }
  catch (error) { return { error: error.message }; }
};

window.chrome?.webview?.addEventListener("message", event => {
  if (event.data.type === "scene") {
    const fitMotion = state.surface === "motion" && !state.compiled;
    state.scene = event.data.scene;
    render();
    if (fitMotion && state.compiled) fit();
  } else if (event.data.type === "importSketch") {
    try { importSketch(event.data.text, event.data.restore === true); }
    catch (error) { post({ type: "sketchImportResult", error: error.message }); }
  } else if (event.data.type === "bindingSelection") {
    const [role, id] = event.data.key.split(":");
    const kind = ["point", "axis", "slider"].includes(role) ? "node" : "member";
    if (state.surface === "structure") setView("sketch");
    const item = id && findItem({ kind, id });
    setSelection(item ? [{ kind, id, part: item.type === "cylinder" ? role : undefined }] : [], false, false, false);
  }
});
$("save-sketch").onclick = () => post({ type: "saveSketch", sketch: {
  format: sketchFormat, version: 1, model: state.model
} });
$("import-sketch").onclick = () => post({ type: "openSketch" });
render();
post({ type: "ready" });
