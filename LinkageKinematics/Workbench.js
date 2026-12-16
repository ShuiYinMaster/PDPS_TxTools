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
const hasAxisPoint = member => member.type === "cylinder" && !state.model.xgun &&
  !!previewFrames()[LinkagePlan.cylinderAxisKey(member.id)];
const measuredAxis = member => state.compiled?.measurements.get(member.id) ?? state.axisPreviews?.get(member.id);
const pinOffset = member => hasAxisPoint(member) ? measuredAxis(member)?.offset ?? 0 : member.pinOffset || 0;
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
  const owner=selection?.kind==="member" && state.model.mechanism?.joints.find(j=>j.node===item.a);
  if(owner && owner.member!==item.id) {
    const primary=findItem({kind:"member",id:owner.member});
    post({type:"selection",kind:"member",id:primary.id,name:primary.name,role:primary.type,color:primary.color});
    return;
  }
  post(item ? { type: "selection", ...selection, name: item.name, role: item.type,
    color: selection.part === "barrel" ? item.barrelColor : item.color }
    : { type: "selection", count: state.selections.size });
}

function setSelection(items, additive = false, toggle = false, notifyHost = true) {
  state.baseSelected = false;
  if (!additive) state.selections.clear();
  for (const item of items) {
    const wasSelected = state.selections.delete(item.id);
    if (!toggle || !wasSelected) state.selections.set(item.id, item);
  }
  if (notifyHost) notifySelection();
  if(state.model.mechanism) renderStatus();
  renderProperties();
  renderCaption();
  draw();
}

function select(kind, id, additive, toggle, part) {
  setSelection(id ? [{ kind, id, part }] : [], additive, toggle);
}

function locateItem(item) {
  const node = !item.a;
  select(node?"node":"member",item.id);
  const points=positions();
  const a=points[node?item.id:item.a], b=node?a:points[item.b];
  view.autoFit=false;
  view.zoom=Math.max(view.zoom,Math.min(1.5,view.width*.65/Math.max(1,distance(a,b))));
  view.x=view.width/2-(a.x+b.x)*view.zoom/2;
  view.y=view.height/2+(a.y+b.y)*view.zoom/2;
  draw();
}
$("find-item").onkeydown=e=>{
  if(e.key!=="Enter") return;
  e.preventDefault();
  const q=e.target.value.trim().toLowerCase();
  if(!q) return;
  const matches=[...state.model.nodes,...state.model.members].filter(item=>
    [item.name,item.id,item.driver].some(s=>s?.toLowerCase().includes(q)));
  if(!matches.length) { $("status").textContent="没有匹配的节点或杆件";return; }
  const exact=matches.filter(item=>item.name.toLowerCase()===q);
  const list=exact.length?exact:matches;
  locateItem(list[(list.indexOf(selected())+1)%list.length]);
};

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

function remember(before, replacing = false) {
  if (before.model === JSON.stringify(state.model)) return;
  if (!replacing && state.model.mechanism) {
    const previous = JSON.parse(before.model);
    if (previous.mechanism && DeviceSketch.signature(previous) !== DeviceSketch.signature(state.model)) {
      delete state.model.mechanism;
    }
  }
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

function importSketch(text, restore = false, device = false) {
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
    low, high, autoLimits, ref = "", length = 1, angle = 0, bindingCaption, color, barrelColor, pinOffset = 0, third }) => {
    const estimate = type === "cylinder" && (autoLimits === true || (low == null && high == null));
    const range = type === "linear" || type === "cylinder" ? 10 : 30;
    low ??= Math.min(-range, value);
    high ??= Math.max(range, value);
    if (typeof driver !== "string" || typeof ref !== "string" || ![low, high].every(Number.isFinite))
      throw new Error("杆件 " + id + " 的驱动参数格式无效。");
    return { id, name, type, a, b, third, driver, gain, value, low, high, ref, length, angle,
      autoLimits: type === "cylinder" ? estimate : undefined, pinOffset: type === "cylinder" ? pinOffset : undefined,
      color: readColor(color), barrelColor: readColor(barrelColor),
      bindingCaption: typeof bindingCaption === "string" ? bindingCaption : undefined };
  });
  const model = { nodes, members, outputs: [], requirePhysicalBindings: source.requirePhysicalBindings === true,
    createPoses: source.createPoses === true };
  if (source.xgun != null) {
    if (members.some(member => member.pinOffset)) throw new Error("完整 X 枪向导仅支持同轴气缸。");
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
  DeviceSketch.remap(model, source.mechanism, nodeIds, memberIds);
  for (const node of nodes) node.id = nodeIds.get(node.id);
  for (const member of members) {
    member.id = memberIds.get(member.id);
    member.a = nodeIds.get(member.a);
    member.b = nodeIds.get(member.b);
    if (member.third) member.third = nodeIds.get(member.third);
    if (member.ref) member.ref = memberIds.get(member.ref);
  }

  const before = snapshot();
  cancelGesture();
  state.model = model;
  state.next = next;
  state.exampleFrames = null;
  state.compiled = null;
  state.scene = { ...state.scene, frames: {}, bodies: {} };
  post({ type: "sketchImportResult", bindings: device ? model.mechanism.joints.map(j=>({
    joint:j.id,node:j.node,member:j.member,axis:!!j.axis
  })) : undefined });
  select(null);
  if (restore || device) state.undo.length = state.redo.length = 0;
  else remember(before, true);
  setView("sketch");
}

const examples = {
  rrrr: {
    nodes: [["A", 0, 0, "fixed"], ["B", 0, 140], ["C", 200, 110], ["D", 200, 0, "fixed"]],
    members: [[0, 1, "输入曲柄", "rotary", -20, 25], [1, 2, "连杆"], [3, 2, "输出摇杆"]]
  },
  rprr: {
    nodes: [["A", 200, 0, "fixed"], ["O", 0, 0, "fixed"], ["B", 200, 140]],
    members: [[0, 2, "摆动气缸", "cylinder", -35, 35], [1, 2, "摇臂"]]
  },
  prrr: {
    nodes: [["O", 200, 0, "fixed"], ["A", 200, 140], ["B", 0, 0]],
    members: [[0, 1, "直线滑块", "linear", -35, 35], [1, 2, "连杆"], [0, 2, "摇臂"]]
  },
  rrrp: {
    nodes: [["O", 200, 0, "fixed"], ["A", 0, 0], ["B", 200, 140, "guide"]],
    members: [[0, 1, "输入曲柄", "rotary", -15, 15], [1, 2, "连杆"]]
  },
  threePoints: {
    nodes: [["A", 210, -155, "fixed"], ["O", 190, 0, "fixed"], ["B", 300, 0],
      ["D", 190, 105], ["E", 0, 135], ["F", 0, 0, "fixed"]],
    members: [[0, 2, "气缸", "cylinder", -24, 24], [1, 2, "三点摇臂", "rigid", -30, 30, "三点摇臂几何", 3],
      [3, 4, "连杆"], [5, 4, "输出臂"]]
  },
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
  offset: {
    nodes: [["A", 0, 0, "fixed"], ["O", 230, 0, "fixed"], ["B", 190, 155]],
    members: [[0, 2, "侧铰气缸", "cylinder", -55, 55], [1, 2, "摇臂"]]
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
  for (const [a, b, name, type = "rigid", low = -30, high = 30, bindingCaption, third] of example.members) {
    addMember(nodes[a], nodes[b], { name, type, low, high, bindingCaption, third: nodes[third]?.id });
  }
  if (key === "offset") state.model.members[0].pinOffset = 45;
  if (full) {
    Object.assign(state.model.members[0], { driver: "j1" });
    applyXGunParameters();
  }
  state.exampleFrames = Object.fromEntries(nodes.map(({ id, x, y }) => [pointKey(id), { point: [x, y, 0] }]));
  for (const node of nodes.filter(item => item.type === "guide")) {
    node.axis = key === "rrrp" ? 90 : 0;
    state.exampleFrames[axisKey(node.id)] = { point: key === "rrrp" ? [node.x, node.y + 80, 0] : [node.x + 80, node.y, 0] };
  }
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
  for (const member of state.model.members) if (deleted.has(member.third)) delete member.third;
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

function driveInfo(member) {
  const info = document.createElement("div");
  info.className = "drive-info";
  const name = id => state.model.nodes.find(n => n.id === id)?.name;
  const [a, b] = cylinderEnds(member, new Set(state.model.nodes.filter(n => n.type === "fixed").map(n => n.id)));
  const ref = state.model.members.find(m => m.id === member.ref)?.name || "机架";
  const e = pinOffset(member);
  info.textContent = member.type === "cylinder"
    ? "缸体绕 " + name(a) + " 摆动，杆端接 " + name(b) + " · " +
      (hasAxisPoint(member) && !measuredAxis(member) ? "轴向 C 待校核" :
        (hasAxisPoint(member) ? (measuredAxis(member)?.provisional ? "C 预览 · " : "C 实测 · ") : "") +
        (e ? "侧铰偏置 " + format(e) + " mm" : "同轴安装")) +
      (member.gain < 0 ? " · 正向缩回" : " · 正向伸出")
    : member.type === "linear" ? "相对" + ref + "沿 " + name(a) + " → " + name(b) + " 零位轴线平移 · 正向" +
      (member.gain < 0 ? "缩回" : "伸出")
    : "相对" + ref + "旋转 · 正向" + (member.gain < 0 ? "顺时针" : "逆时针");
  return info;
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
  const joint = state.model.mechanism?.joints.find(j=>j.node===item.id || j.member===item.id);
  if (joint) {
    panel.append(joint.name+" · "+(joint.type==="Revolute"?"旋转":"移动")+
      (joint.drive?"驱动":"从动"));
    if (!joint.drive) {
      const formula = document.createElement("textarea");
      formula.value = joint.formula || "";
      formula.setAttribute("aria-label","从动公式");
      formula.onchange = () => {
        const before = snapshot();
        joint.formula = formula.value.trim();
        joint.edited = joint.formula!==joint.originalFormula;
        remember(before);
      };
      panel.append(formula);
    }
    panel = row();
  }
  const prop = (key, label, choices) => field(panel, label, item[key] ?? "", value => {
    item[key] = value;
    if (key === "type" && !isNode) {
      delete item.third;
      item.pinOffset = value === "cylinder" ? 0 : undefined;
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
  }, choices);
  prop("name", "名称");
  prop("type", isNode ? "约束" : "类型", Object.entries(isNode ? nodeTypes : memberTypes));
  const removeButton = actionButton("删除", remove);
  removeButton.className = "remove";
  if (!isNode) {
    for (const [key, other] of [["a", "b"], ["b", "a"]]) {
      prop(key, key.toUpperCase(), state.model.nodes.filter(node => node.id !== item[other] && node.id !== item.third).map(node => [node.id, node.name]));
    }
    if (item.type === "rigid") prop("third", "第三铰点", [["", "无"], ...state.model.nodes
      .filter(n => n.type === "free" && n.id !== item.a && n.id !== item.b).map(n => [n.id, n.name])]);
    panel.append(actionButton("交换 A/B", () => {
      const before = snapshot();
      [item.a, item.b] = [item.b, item.a];
      remember(before);
    }));
    panel.append(removeButton);
    if (isDrive(item) && !state.model.xgun) {
      if (item.type === "cylinder" && hasAxisPoint(item)) {
        panel = row();
        panel.classList.add("offset");
        if (motion) container.prepend(panel);
        const axis = measuredAxis(item);
        panel.append(axis?.provisional ? "轴向 C 预览 · 运动平面确定后校核偏置方向" :
          axis ? "轴向 C 实测 · 侧铰偏置 " + format(axis.offset, 3) + " mm" : state.error || "轴向 C 待校核");
        const note = document.createElement("div");
        note.className = "drive-info";
        note.textContent = "在右侧清除 C 坐标可恢复手动偏置。";
        panel.append(note);
      } else if (item.type === "cylinder") {
        panel = row();
        panel.classList.add("offset");
        if (motion) container.prepend(panel);
        const e = item.pinOffset || 0;
        const span = pinSpan(item);
        const changeOffset = value => {
          const before = snapshot();
          item.pinOffset = value;
          remember(before);
          if (view.autoFit) fit();
        };
        field(panel, "侧铰偏置 mm", e, value => {
          item.pinOffset = value;
          if (view.autoFit) requestAnimationFrame(() => { if (view.autoFit) fit(); });
        });
        if (e) panel.append(actionButton("换侧", () => changeOffset(-e)), actionButton("恢复同轴", () => changeOffset(0)));
        else panel.append(actionButton("添加侧铰", () => changeOffset(Number((span * .15).toPrecision(3)))));
        const note = driveInfo(item);
        note.textContent = Math.abs(e) >= span ? "偏置绝对值须小于铰距 " + format(span) + " mm" :
          "沿伸出方向看平面图，缸体铰点在轴线左侧为正，右侧为负。";
        panel.append(note);
      }
      if (!motion) panel.append(driveInfo(item));
      panel = row();
      prop("driver", "关节名");
      prop("gain", "倍率");
      const unit = item.type === "rotary" ? "°" : "mm";
      panel.append(actionButton("限位 " + format(item.low, 4) + " ～ " + format(item.high, 4) + " " + unit,
        () => editLimits(item)));
      if (item.type === "cylinder") {
        panel = row();
        panel.append(actionButton("反向驱动", () => {
          const before = snapshot();
          item.gain = -item.gain;
          item.value = -item.value;
          [item.low, item.high] = [-item.high, -item.low];
          remember(before);
        }));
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
      const length = state.compiled?.lengths[item.id] ?? (hasAxisPoint(item) ? NaN : Math.sqrt(pinSpan(item) ** 2 - pinOffset(item) ** 2));
      if (Number.isFinite(length)) panel.append((frames === state.exampleFrames ? "示例" : "PS") +
        (item.type === "cylinder" ? " 零位轴向长度 " : " 零位长度 ") + format(length) + " mm");
    }
    if (item.type === "cylinder") {
      const part = state.selections.get(item.id).part;
      if (part && part !== "caxis") {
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

function pinSpan(member) {
  const measurement = measuredAxis(member);
  if (measurement) return Math.hypot(measurement.length, measurement.offset);
  const ref = state.compiled?.result.reference.positions;
  if (ref?.[member.a] && ref[member.b]) return distance(ref[member.a], ref[member.b]);
  const frames = previewFrames();
  const a = frames[pointKey(member.a)]?.point, b = frames[pointKey(member.b)]?.point;
  if (a && b) return Math.hypot(...a.map((value, i) => value - b[i]));
  const node = id => state.model.nodes.find(n => n.id === id);
  return distance(node(member.a), node(member.b));
}

function actionButton(label, activate) {
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = label;
  button.addEventListener("click", activate);
  return button;
}

function editLimits(member) {
  const dialog = $("limits"), form = dialog.querySelector("form");
  const left = $("limit-low"), right = $("limit-high"), info = $("limit-info");
  const unit = member.type === "rotary" ? "°" : "mm";
  const current = member.value;
  $("limit-title").textContent = member.name + " · 运动限位 (" + unit + ")";
  $("limit-current").textContent = "当前预览 " + format(current, 4) + " " + unit + " · 区间须包含零位";
  function check() {
    const low = left.valueAsNumber, high = right.valueAsNumber;
    const span = high - low;
    let error = !Number.isFinite(span) ? "请输入有效的上下限。" : span <= 0 ? "上限须大于下限。" :
      low > 0 || high < 0 ? "限位区间须包含零位。" : "";
    const travel = state.compiled?.result.travelLimits.find(r => r.driver === member.driver)?.endpoints;
    const bound = n => Number.isFinite(n) ? format(n, 4) : n < 0 ? "−∞" : "+∞";
    const hint = travel ? " · 几何边界 " + travel.map(bound).join(" ～ ") + " " + unit : "";
    if (!error && travel && (low <= travel[0] || high >= travel[1])) error = "限位须在几何边界以内";
    if (!error && state.compiled) {
      for (const v of [low, low/2, high/2, high]) {
        const sample = state.compiled.result.sampleDrives({ [member.driver]: v * (unit === "°" ? Kinematics.DEG : 1) });
        error = sample.problems[0] || (state.model.requirePhysicalBindings && sample.warnings[0]) || "";
        if (error) break;
      }
    }
    info.classList.toggle("error", !!error);
    info.textContent = (error || "行程 " + format(span, 4) + " " + unit +
      (current < low || current > high ? " · 应用后预览归零" : "")) + hint;
    $("limit-apply").disabled = !!error;
    return !error;
  }
  function set(lo, hi) { left.value = lo; right.value = hi; check(); }
  form.oninput = check;
  $("take-low").onclick = () => { left.value = current; check(); };
  $("take-high").onclick = () => { right.value = current; check(); };
  for (const [id, ratio] of [["from-zero",0],["to-zero",1],["symmetric",.5]]) {
    $(id).onclick = () => {
      const span = right.valueAsNumber - left.valueAsNumber;
      if (Number.isFinite(span) && span > 0) set(-ratio * span, (1 - ratio) * span);
    };
  }
  $("limit-reset").onclick = () => set(member.low, member.high);
  $("limit-cancel").onclick = () => dialog.close();
  form.onsubmit = event => {
    event.preventDefault();
    if (!state.model.members.includes(member) || !check()) return;
    const before = snapshot();
    member.low = left.valueAsNumber;
    member.high = right.valueAsNumber;
    if (member.type === "cylinder") member.autoLimits = false;
    if (current < member.low || current > member.high) member.value = 0;
    dialog.close();
    remember(before);
    if (view.autoFit) fit();
  };
  dialog.onclose = notifySetup;
  set(member.low, member.high);
  dialog.showModal();
  notifySetup();
  left.select();
}

function renderDrives() {
  const panel = $("drives");
  const drivers = state.model.members.filter(isDrive);
  panel.classList.toggle("many",drivers.length>3);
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
    const unavailable=state.model.mechanism && !state.compiled;
    slider.disabled = number.disabled = member.low >= member.high || !!unavailable;
    slider.value = number.value = member.value;
    const displayName=state.model.mechanism ? member.driver : member.name;
    slider.setAttribute("aria-label", displayName + " 驱动");
    number.setAttribute("aria-label", displayName + " 驱动值");
    function apply(value) {
      if (!Number.isFinite(value) || member.low >= member.high) { number.value = member.value; return; }
      const previous = member.value;
      const lastValid = state.compiled && !state.compiled.result.current.problems.length;
      member.value = Math.max(member.low, Math.min(member.high, value));
      compute();
      const problem = state.error || state.compiled?.result.current.problems.join(" ");
      if (problem && lastValid) {
        member.value = previous;
        compute();
        $("status").classList.add("error");
        $("status").textContent = problem + " 已保留上一个可达姿态。";
      } else renderStatus();
      slider.value = number.value = member.value;
      draw();
    }
    slider.addEventListener("input", () => apply(slider.valueAsNumber));
    number.addEventListener("change", () => apply(number.valueAsNumber));
    function adjustWheel(event) {
      if (event.ctrlKey || event.metaKey || slider.disabled || state.surface !== "motion") return;
      // Chromium can redirect Shift + wheel to the horizontal axis.
      const delta = event.deltaY || (event.shiftKey ? event.deltaX : 0);
      if (!delta) return;
      event.preventDefault();
      const step = Math.min(1, (member.high - member.low) / 10) * (event.shiftKey ? .1 : 1);
      const current = document.activeElement === number && Number.isFinite(number.valueAsNumber)
        ? number.valueAsNumber : member.value;
      apply(Number((current - Math.sign(delta) * step).toPrecision(14)));
    }
    for (const control of [slider, number]) {
      control.title = unavailable ? state.error : "滚轮上下调整驱动值 · Shift + 滚轮精调";
      control.addEventListener("wheel", adjustWheel, { passive: false });
    }
    const limitButton = (name, value) => {
      const button = actionButton(format(value), () => apply(value));
      button.title = member.name + " · 预览" + name;
      button.setAttribute("aria-label", button.title);
      button.disabled = slider.disabled;
      return button;
    };
    label.append(displayName, limitButton("下限", member.low), slider, limitButton("上限", member.high),
      number, member.type === "rotary" ? "°" : "mm");
    if (!state.model.xgun) label.append(actionButton("限位", () => editLimits(member)));
    panel.append(label);
    if (drivers.length > 1) label.title = driveInfo(member).textContent;
  }
  if (drivers.length) {
    const zero = document.createElement("button");
    zero.textContent = drivers.length > 1 ? "全部归零" : "归零";
    zero.addEventListener("click", () => { for (const member of drivers) member.value = 0; render(); });
    panel.append(zero);
    if (drivers.length === 1) panel.append(driveInfo(drivers[0]));
  }
}

function renderStructure() {
  if (state.surface !== "structure") return;
  const panel = $("structure");
  const expanded = new Set(Array.from(panel.querySelectorAll("details[open]"), d => d.dataset.joint));
  const scroll = panel.scrollTop;
  panel.replaceChildren();
  if (state.model.mechanism) {
    const {links,joints}=state.model.mechanism;
    const names=new Map(links.map(l=>[l.id,l.name]));
    for(const j of joints) {
      const row=document.createElement("div");
      row.className="bar";
      row.append(actionButton(j.name,()=>{
        setView("sketch");
        locateItem(findItem({kind:"node",id:j.node}));
      }),j.type+" · "+names.get(j.parent)+" → "+names.get(j.child)+" · "+j.formula);
      panel.append(row);
    }
    panel.scrollTop=scroll;
    return;
  }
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
  button.disabled = !loop || !!loop.cylinder.pinOffset || !state.scene.target || ![loop.a, loop.o, loop.c].every(id => state.scene.frames[pointKey(id)]);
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
  state.axisPreviews = new Map();
  state.error = "";
  try {
    if (state.model.mechanism) {
      state.compiled=DeviceSketch.solve(state.model,state.scene.frames);
      return;
    }
    if (state.model.members.length) state.compiled = compile(state.model, previewFrames(), false,
      measurements => { state.axisPreviews = measurements; }, previewFrames() === state.exampleFrames);
  } catch (error) {
    state.error = error.message;
    const frames = previewFrames();
    if (state.model.nodes.some(n => !frames[pointKey(n.id)])) {
      for (const m of state.model.members.filter(hasAxisPoint)) {
        const local = LinkagePlan.previewAxis(m, frames, state.model);
        if (local) state.axisPreviews.set(m.id, local);
      }
    }
  }
}

function notifySetup() {
  let tasks = bindingChecklist(state.model);
  let changes;
  if (state.model.mechanism) {
    const keys=new Set(["base"]);
    for(const j of state.model.mechanism.joints) { keys.add(pointKey(j.node)); keys.add(bodyKey(j.member)); }
    changes=DeviceSketch.changes(state.model);
    tasks=tasks.filter(t=>keys.has(t.key));
    for(const task of tasks) {
      const j=state.model.mechanism.joints.find(j=>pointKey(j.node)===task.key);
      task.required=!!j?.axis;
      if(j) task.caption=j.name+" 关节轴起点";
    }
  }
  const estimates = [];
  for (const member of state.model.members) {
    if (member.autoLimits !== false && cylinderEstimate(member))
      estimates.push(member.name + " " + format(member.low) + " ～ " + format(member.high) + " mm");
  }
  for (const task of tasks) {
    if (task.key.startsWith("point:")) task.offset = state.compiled?.plane.offsets[task.key.slice(6)];
    if (task.key.startsWith("caxis:")) task.offset = state.compiled?.measurements.get(task.key.slice(6))?.offset;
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
  if ($("limits").open) problem = "请先应用或取消限位编辑。";
  if (full) problem = "通过左侧「继续完整 X 枪向导」完成建模。";
  const message = { type: "setup", tasks, estimates, changes, ready: !full && bindingsComplete && !problem, problem, revision: scene.revision };
  const signature = JSON.stringify(message);
  if (signature === state.lastSetup) return;
  state.lastSetup = signature;
  post(message);
}

function renderCaption() {
  $("empty").hidden = state.model.nodes.length > 0 || state.surface !== "sketch";
  if (state.model.mechanism) {
    $("caption").textContent=state.surface==="sketch"?
      "关节展开布局 · 右键拖动节点 · 修改拓扑将转为普通草图，可撤销":
      (!state.compiled?"试动不可用，请检查下方提示":(state.compiled.spatial?"PS 轴线投影":
        state.model.mechanism.offline?"示意布局":"轴线数据不完整，按示意布局试动")+" · 驱动值相对载入姿态");
    return;
  }
  if (selected()?.type === "cylinder" && !state.model.xgun && state.surface === "sketch") {
    $("caption").textContent = hasAxisPoint(selected())
      ? "轴向 C 已拾取 · 清除右侧 C 坐标后可手动调整偏置"
      : "点击轴向 C 拾取中心线参考点 · 拖动橙色菱形手动调整偏置";
    return;
  }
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
  if(state.model.mechanism) {
    const graph=state.model.mechanism;
    const j=graph.joints.find(j=>j.node===selected()?.id || j.member===selected()?.id);
    const value=j && result?.current.values?.[j.node];
    panel.textContent=state.error||problems|| (graph.joints.length+" 个关节 · "+graph.joints.filter(j=>!j.drive).length+
      " 条从动公式 · "+(graph.offline?"示意初值和限位":"试动不改变 PS 姿态")+
      (Number.isFinite(value)?" · "+j.name+" "+format(value,4)+(j.type==="Revolute"?"°":" mm"):""));
    return;
  }
  panel.textContent = (problems && problems + " 当前显示零位。") || (state.surface !== "sketch" && state.error && (state.scene.target || state.exampleFrames) ? state.error : "") || (result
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
    "点选缸体或活塞杆分别绑定几何。需要实测偏置时，在草图点击「轴向 C」，选取伸缩轴线上区别于杆端的一点。";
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
  const points = [];
  const fixed = new Set(state.model.nodes.filter(n => n.type === "fixed").map(n => n.id));
  function include(pose) {
    points.push(...Object.values(pose));
    for (const member of state.model.members.filter(m => m.type === "cylinder" && (pinOffset(m) || measuredAxis(m)))) {
      const [a, b] = cylinderEnds(member, fixed);
      const axis = LinkagePlan.cylinderAxis(pose[a], pose[b], pinOffset(member) * sketchScale(member));
      if (!axis) continue;
      points.push(axis.foot);
      const measurement = measuredAxis(member);
      if (state.surface === "sketch" && measurement) {
        const d = measurement.station * sketchScale(member);
        points.push({ x: axis.foot.x + d * axis.x, y: axis.foot.y + d * axis.y });
      }
    }
  }
  include(positions());
  const result = state.surface === "motion" && state.compiled?.result;
  if (result) {
    include(result.reference.positions);
    for (const driver of state.model.mechanism ? [] : state.model.members.filter(isDrive)) {
      for (const value of [driver.low, driver.high]) {
        const sample = result.sampleDrives({ [driver.driver]: value * (driver.type === "rotary" ? Kinematics.DEG : 1) });
        if (!sample.problems.length) include(sample.positions);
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

function sketchScale(member) {
  if (state.surface === "motion" && state.compiled) return 1;
  const node = id => state.model.nodes.find(n => n.id === id);
  return distance(node(member.a), node(member.b)) / (pinSpan(member) || 1);
}

function cylinderParts(member, a, b) {
  const drag = state.gesture;
  const offset = drag?.kind === "offset" && drag.member === member ? drag.offset : pinOffset(member);
  const scale = view.zoom * sketchScale(member);
  // Canvas Y points down, so reverse the signed perpendicular.
  const along = LinkagePlan.cylinderAxis(a, b, -offset * scale);
  if (!along || along.length < 1) return null;
  const { length, foot } = along;
  const side = { x: -along.y, y: along.x };
  const zeroLength = state.surface === "motion" && state.compiled ? state.compiled.lengths[member.id] * scale : length;
  const shortest = zeroLength + Math.min(0, member.low * member.gain, member.high * member.gain) * scale;
  const shoulder = Math.min(zeroLength * .58, (shortest > 0 ? shortest : zeroLength) * .77);
  const start = offset ? -Math.min(shoulder * .3, 24) : Math.min(shoulder * .25, 13);
  const halfWidth = Math.min(13, Math.max(5, zeroLength * .045));
  const at = (position, offset = 0) => ({
    x: foot.x + along.x * position + side.x * offset,
    y: foot.y + along.y * position + side.y * offset
  });
  const front = at(shoulder);
  const labels = zeroLength < 86 ? [] : [
    { part: "barrel", text: "缸体", point: memberLabel(at(start), at(shoulder), "缸体", halfWidth) },
    { part: "body", text: "活塞杆", point: memberLabel(front, b, "活塞杆", 0, -1) }
  ];
  const handle = state.surface === "sketch" && !state.model.xgun && !hasAxisPoint(member) && selected() === member && length > 58
    ? at(Math.max(20, shoulder * .55)) : null;
  return { start, front, shoulder, length, halfWidth, at, labels, foot, offset, handle, scale };
}

function drawCylinder(member, a, b, selection) {
  const parts = cylinderParts(member, a, b);
  if (!parts) {
    line(a, b, "#b34d27", 2, [4, 4]);
    drawLabel("检查侧铰偏置", memberLabel(a, b, "检查侧铰偏置"));
    return;
  }
  const { start, front, shoulder, halfWidth, at, labels, foot, offset, handle } = parts;
  const active = part => selection && (!selection.part || selection.part === part);
  const bound = part => state.scene.bodies[(part === "barrel" ? barrelKey : bodyKey)(member.id)] > 0;
  const color = member.barrelColor || "#007766";
  if (active("body")) line(front, b, "#bce5df", 13);
  line(front, b, member.color || "#79581a", 6);
  line(front, b, member.color ? "#ffffff99" : active("body") || bound("body") ? "#edc645" : "#e1b547", 3);
  line(a, offset ? foot : at(start), color, offset ? 6 : 3);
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
  line(at(start, halfWidth), at(start, -halfWidth), color, 2.5);
  line(at(shoulder, halfWidth), at(shoulder, -halfWidth), color, 2.5);
  line(at(start - 5), at(parts.length + 8), "#42607088", 1, [7, 3, 1, 3]);
  if (offset) {
    line(a, foot, "#f8fbfc", 1.5, [3, 3]);
    ctx.fillStyle = "#94501f";
    const text = "e " + format(offset);
    drawLabel(text, memberLabel(a, foot, text, 5, distance(a, foot) < 36 ? -1 : 1));
  }
  if (handle) {
    ctx.save();
    ctx.translate(handle.x, handle.y);
    ctx.rotate(Math.PI / 4);
    ctx.fillStyle = "#fff";
    ctx.fillRect(-5, -5, 10, 10);
    ctx.lineWidth = 2;
    ctx.strokeStyle = "#be540f";
    ctx.strokeRect(-5, -5, 10, 10);
    ctx.restore();
  }
  for (const label of labels) {
    ctx.fillStyle = label.part === "barrel" ? color : member.color || "#765414";
    drawLabel(label.text, label.point);
  }
}

// Keep the marker and its label clickable even when C is close to another joint.
const axisMarkers = [];
const labelBounds = [];
function axisLabelPosition(p, width, segments) {
  let best, score = Infinity;
  for (const dx of [-30 - width, 30]) {
    for (const dy of [-43, 21, -11, -72, 50]) {
      const x = Math.max(3, Math.min(view.width - width - 3, p.x + dx));
      const y = Math.max(3, Math.min(view.height - 25, p.y + dy));
      const rect = { x: x - 8, y: y - 8, right: x + width + 8, bottom: y + 30 };
      const edge = p.x > x + width / 2 ? x + width : x;
      let cost = Math.hypot(p.x - edge, p.y - y - 11);
      for (const [a, b] of segments) if (segmentCrosses(a, b, rect)) cost += 200;
      for (const box of labelBounds) {
        if (box.right >= rect.x && box.x <= rect.right && box.bottom >= rect.y && box.y <= rect.bottom) cost += 500;
        if (segmentCrosses(p, { x: edge, y: y + 11 }, box)) cost += 50;
      }
      if (cost < score) { score = cost; best = { x, y, edge }; }
    }
  }
  return best;
}
function drawAxisMarkers(points, fixed) {
  axisMarkers.length = 0;
  if (state.surface !== "sketch" || state.model.xgun) return;
  const cylinders = state.model.members.filter(m => m.type === "cylinder");
  if (!cylinders.length) return;
  const segments = state.model.members.flatMap(m => memberSegments(m, points, fixed).segments);
  for (const member of cylinders) {
    const [start, end] = cylinderEnds(member, fixed);
    const a = screen(points[start]), b = screen(points[end]);
    const parts = cylinderParts(member, a, b);
    const measured = measuredAxis(member);
    const picked = hasAxisPoint(member);
    const p = parts ? parts.at(measured ? measured.station * parts.scale : parts.length * .52)
      : { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
    const active = state.selections.get(member.id)?.part === "caxis";
    const label = measured?.provisional ? "轴向 C · 预览" :
      measured ? "轴向 C" : picked ? "轴向 C · 待校核" : "轴向 C · 待拾取";
    const width = Math.ceil(ctx.measureText(label).width) + 14;
    const { x, y, edge } = axisLabelPosition(p, width, segments);
    labelBounds.push({ x, y, right: x + width, bottom: y + 22 });
    const ink = picked && !measured ? "#a54213" : "#06649d";
    if (measured && parts && (measured.station < 0 || measured.station > measured.length))
      line(measured.station < 0 ? parts.foot : b, p, ink, 1, [5, 3]);
    line(p, { x: edge, y: y + 11 }, ink, 1.2, picked ? [] : [3, 3]);
    ctx.fillStyle = active ? ink : "#eef8ff";
    ctx.strokeStyle = ink;
    ctx.lineWidth = 1;
    ctx.fillRect(x, y, width, 22);
    ctx.strokeRect(x + .5, y + .5, width - 1, 21);
    ctx.fillStyle = active ? "#fff" : ink;
    ctx.fillText(label, x + 7, y + 15);
    ctx.beginPath();
    ctx.arc(p.x, p.y, 5, 0, Math.PI * 2);
    ctx.fillStyle = "#fff";
    ctx.fill();
    ctx.lineWidth = 2;
    ctx.stroke();
    if (measured || active) {
      ctx.fillStyle = ink;
      ctx.fillRect(p.x - 2, p.y - 2, 4, 4);
    }
    axisMarkers.push({ member, p, x, y, width });
  }
}

let baseTag = null;
function drawBase(points, fixed) {
  baseTag = null;
  if ($("base").getAttribute("aria-pressed") !== "true" || !fixed.size) return;
  const anchors = [...fixed].map(id => screen(points[id]));
  const ink = "#647580";
  function support(a, b) {
    const length = distance(a, b);
    ctx.save();
    ctx.translate(a.x, a.y);
    ctx.rotate(Math.atan2(b.y - a.y, b.x - a.x));
    ctx.fillStyle = "#e2e8ec";
    ctx.fillRect(0, -4, length, 8);
    for (let x = 0; x < length - 6; x += Math.max(6, length / 500)) line({ x, y: 4 }, { x: x + 6, y: -4 }, "#9aaab3", 1);
    for (const y of [-4, 4]) line({ x: 0, y }, { x: length, y }, ink, 1);
    ctx.restore();
  }
  anchors.forEach((p, i) => {
    if (!i) return;
    const near = anchors.slice(0, i).reduce((a, b) => distance(a, p) < distance(b, p) ? a : b);
    support(near, p);
  });
  if (anchors.length === 1) {
    const p = anchors[0];
    support({ x: p.x - 19, y: p.y + 9 }, { x: p.x + 19, y: p.y + 9 });
  }
  for (const node of state.model.nodes.filter(n => n.type === "guide")) {
    const motion = state.surface === "motion" && state.compiled;
    const p = screen(motion ? motion.result.reference.positions[node.id] : points[node.id]);
    const angle = motion ? motion.guideAngles[node.id] : node.axis * Kinematics.DEG;
    ctx.save();
    ctx.translate(p.x, p.y);
    ctx.rotate(-angle);
    for (const y of [-10, 10]) line({ x: -30, y }, { x: 30, y }, ink, 2);
    ctx.restore();
  }
  const p = anchors.reduce((a, b) => a.x > b.x ? a : b);
  const x = Math.min(view.width - 54, p.x + 28), y = Math.min(view.height - 24, p.y + 15);
  baseTag = { x, y, right: x + 48, bottom: y + 20 };
  line(p, { x, y: y + 10 }, ink, 1, [3, 2]);
  ctx.fillStyle = state.baseSelected ? ink : "#f2f5f7";
  ctx.fillRect(x, y, 48, 20);
  ctx.strokeStyle = ink;
  ctx.strokeRect(x, y, 48, 20);
  ctx.fillStyle = state.baseSelected ? "#fff" : ink;
  ctx.fillText("BASE", x + 9, y + 14);
  labelBounds.push(baseTag);
}

function draw() {
  if (canvas.hidden) return;
  labelBounds.length = 0;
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
  const sidePins = new Set();
  drawBase(points, fixed);
  for (const member of state.model.members) {
    const [start, end] = cylinderEnds(member, fixed);
    if (reference) {
      const from = screen(reference[start]), to = screen(reference[end]);
      const foot = member.type === "cylinder" && pinOffset(member)
        ? LinkagePlan.cylinderAxis(from, to, -pinOffset(member) * view.zoom)?.foot : null;
      if (foot) line(from, foot, "#a1b7bf", 1.5, [5, 4]);
      line(foot || from, to, "#a1b7bf", 1.5, [5, 4]);
    }
    const a = screen(points[start]), b = screen(points[end]);
    const selected = state.selections.get(member.id);
    if (member.type === "cylinder") {
      if (pinOffset(member) || (drag?.kind === "offset" && drag.member === member && drag.offset)) sidePins.add(start);
      drawCylinder(member, a, b, selected);
      continue;
    }
    const color = member.color || (fixed.has(start) && fixed.has(end) ? "#a95a21" : isDrive(member) ? "#007766" : "#265d9a");
    if (selected) line(a, b, "#bce5df", 12);
    if (member.third) {
      const c = screen(points[member.third]);
      if (selected) line(a, c, "#bce5df", 12);
      if (reference) line(screen(reference[start]), screen(reference[member.third]), "#a1b7bf", 1.5, [5, 4]);
      line(a, c, color, 3);
    }
    line(a, b, color, isDrive(member) ? 5 : 3);
    if (isDrive(member) && distance(a, b) > 30) {
      ctx.save();
      ctx.translate(a.x, a.y);
      ctx.rotate(Math.atan2(b.y - a.y, b.x - a.x));
      ctx.strokeStyle = color;
      ctx.lineWidth = 1.8;
      if (member.type === "linear") {
        const rail = reference ? state.compiled.lengths[member.id] * view.zoom : distance(a, b);
        for (const y of [-7, 7]) line({ x: 8, y }, { x: rail + 9, y }, color, 1.5);
        ctx.strokeRect(distance(a, b) - 9, -10, 18, 20);
      } else {
        const sign = Math.sign(member.gain);
        ctx.beginPath();
        ctx.arc(0, 0, 17, 0, -sign * Math.PI / 2, sign > 0);
        ctx.stroke();
        for (const dy of [-3, 3]) line({ x: 0, y: -sign * 17 }, { x: 5, y: -sign * 17 + dy }, color, 2);
      }
      ctx.restore();
    }
    ctx.fillStyle = color;
    drawLabel(member.name, memberLabel(a, b, member.name, member.third ? 13 : 0));
  }
  for (const node of state.model.nodes) {
    const p = screen(points[node.id]);
    const active = state.selections.has(node.id) || drag?.kind === "connect" && drag.node.id === node.id;
    const bound = state.scene.frames[pointKey(node.id)];
    const radius=active || state.model.nodes.length<40 ? 5 : Math.min(5,Math.max(1.8,view.zoom*18));
    if (node.type === "fixed" && radius>=4) line({ x: p.x - 10, y: p.y + 8 }, { x: p.x + 10, y: p.y + 8 }, "#aa641a", 2);
    ctx.beginPath();
    if (node.type === "free" || sidePins.has(node.id)) ctx.arc(p.x, p.y, radius, 0, 2 * Math.PI);
    else ctx.rect(p.x-radius,p.y-radius,2*radius,2*radius);
    ctx.fillStyle = active ? "#007766" : bound ? (node.type === "fixed" ? "#f5c78b" : "#a1d8cf") : "#fff";
    ctx.strokeStyle = "#385867";
    ctx.lineWidth = 1.7;
    ctx.fill();
    ctx.stroke();
    ctx.fillStyle = "#284c59";
    if (sidePins.has(node.id)) {
      ctx.beginPath();
      ctx.arc(p.x, p.y, 2, 0, 2 * Math.PI);
      ctx.fillStyle = active ? "#fff" : "#b54c12";
      ctx.fill();
      ctx.fillStyle = "#284c59";
    }
    const label = nodeLabel(p, node.name);
    drawLabel(node.name, label);
  }
  drawAxisMarkers(points, fixed);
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
  if(state.model.nodes.length>40 && selected()?.name!==name) {
    const right=at.x+ctx.measureText(name).width;
    if(view.zoom<.5 || labelBounds.some(b=>at.x<b.right && right>b.x && at.y-13<b.bottom && at.y+3>b.y)) return;
  }
  labelBounds.push({ x: at.x, y: at.y - 13, right: at.x + ctx.measureText(name).width, bottom: at.y + 3 });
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
  if(state.model.nodes.length>40 && !labelBounds.some(b=>b.x===label.x && b.y===label.y-13)) return false;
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

function memberSegments(member, points, fixed) {
  const [start, end] = cylinderEnds(member, fixed);
  const a = screen(points[start]), b = screen(points[end]);
  const parts = member.type === "cylinder" && cylinderParts(member, a, b);
  return { a, b, parts, segments: parts ? [[a, parts.foot, "barrel"], [parts.at(parts.start), parts.front, "barrel"],
    [parts.front, b, "body"]] : member.third ? [[a, b], [a, screen(points[member.third])]] : [[a, b]] };
}

function hitMember(at, points) {
  let best = Infinity, hit;
  const fixed = new Set(state.model.nodes.filter(node => node.type === "fixed").map(node => node.id));
  for (const member of state.model.members) {
    const { a, b, parts, segments } = memberSegments(member, points, fixed);
    if (parts?.handle && distance(at, parts.handle) < 10) return { member, part: "barrel", handle: parts };
    const hitPartLabel = parts?.labels?.find(label => hitLabel(at, label.point, label.text));
    if (hitPartLabel) return { member, part: hitPartLabel.part };
    if (!parts && hitLabel(at, memberLabel(a, b, member.name, member.third ? 13 : 0), member.name)) return { member };
    for (const [from, to, part] of segments) {
      const dx = to.x - from.x, dy = to.y - from.y, square = dx * dx + dy * dy;
      const t = square ? Math.max(0, Math.min(1, ((at.x - from.x) * dx + (at.y - from.y) * dy) / square)) : 0;
      const gap = distance(at, { x: from.x + t * dx, y: from.y + t * dy });
      if (gap >= best || gap > (part === "barrel" ? parts.halfWidth + 4 : 10)) continue;
      hit = { member, part };
      best = gap;
    }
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
  const pose = positions();
  const projected = Object.fromEntries(Object.entries(pose).map(([id, position]) => [id, screen(position)]));
  const inside = p => p.x >= box.x && p.x <= box.right && p.y >= box.y && p.y <= box.bottom;
  const fixed = new Set(state.model.nodes.filter(n => n.type === "fixed").map(n => n.id));
  const members = state.model.members.filter(member => {
    const { segments } = memberSegments(member, pose, fixed);
    return crossing ? segments.some(([a, b]) => segmentCrosses(a, b, box)) :
      segments.every(([a, b]) => inside(a) && inside(b));
  });
  const nodes = state.model.nodes.filter(node => inside(projected[node.id]));
  setSelection([...members.map(({ id }) => ({ kind: "member", id })), ...nodes.map(({ id }) => ({ kind: "node", id }))],
    drag.additive);
}

function beginGesture(event) {
  if (state.gesture || ![0, 1, 2].includes(event.button)) return;
  const at = point(event);
  if (baseTag && event.button === 0 && !state.space && at.x >= baseTag.x && at.x <= baseTag.right &&
      at.y >= baseTag.y && at.y <= baseTag.bottom) {
    event.preventDefault();
    setSelection([], false, false, false);
    state.baseSelected = true;
    draw();
    post({ type: "selectBase" });
    return;
  }
  const points = positions();
  const marker = axisMarkers.find(m => at.x >= m.x && at.x <= m.x + m.width && at.y >= m.y && at.y <= m.y + 22)
    || axisMarkers.find(m => distance(at, m.p) <= 8);
  const node = marker ? null : hitNode(at, points) ?? state.model.nodes.find(item => hitLabel(at, nodeLabel(screen(points[item.id]), item.name), item.name));
  const { member, part, handle } = marker ? { member: marker.member, part: "caxis" } : node ? {} : hitMember(at, points) || {};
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
  } else if (handle) {
    const [a, b] = cylinderEnds(member, new Set(state.model.nodes.filter(n => n.type === "fixed").map(n => n.id)));
    Object.assign(drag, { kind: "offset", a: screen(points[a]), b: screen(points[b]),
      offset: handle.offset, scale: handle.scale, handle: handle.handle });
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
  } else if (drag.kind === "offset") {
    const { a, b, handle, scale } = drag;
    const ux = b.x - handle.x - dx, uy = b.y - handle.y - dy;
    const len = Math.hypot(ux, uy);
    if (len > 1 && ux * (b.x - a.x) + uy * (b.y - a.y) > 0) {
      const e = (ux * (b.y - a.y) - uy * (b.x - a.x)) / len / scale;
      const limit = Math.floor(distance(a, b) / scale * .99 * 10) / 10;
      drag.offset = Math.max(-limit, Math.min(limit, Math.round(e * 10) / 10));
      $("caption").textContent = "侧铰偏置 " + format(drag.offset) + " mm · 松开应用，Esc 取消";
    }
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
  if (kind === "offset" && moved) {
    const before = snapshot();
    member.pinOffset = drag.offset;
    remember(before);
    if (view.autoFit) fit();
  } else if (kind === "move" && moved) {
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
function showGallery(open) {
  $("gallery").hidden = !open;
  $("example").setAttribute("aria-expanded", String(open));
  if (open) $("standards").firstElementChild.focus();
}
function exampleIcon(key) {
  const { nodes, members } = examples[key];
  const xs = nodes.map(n => n[1]), ys = nodes.map(n => n[2]);
  const scale = Math.min(64 / (Math.max(...xs) - Math.min(...xs)), 42 / (Math.max(...ys) - Math.min(...ys)));
  const px = xs.map(x => 44 + (x - (Math.min(...xs) + Math.max(...xs)) / 2) * scale);
  const py = ys.map(y => 29 - (y - (Math.min(...ys) + Math.max(...ys)) / 2) * scale);
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("viewBox", "0 0 88 58");
  svg.setAttribute("aria-hidden", "true");
  function shape(name, attrs) {
    const el = document.createElementNS(svg.namespaceURI, name);
    for (const [k,v] of Object.entries(attrs)) el.setAttribute(k, v);
    svg.append(el);
  }
  const bar = (i,j,color,width=4) => shape("line",{ x1:px[i],y1:py[i],x2:px[j],y2:py[j],stroke:color,"stroke-width":width });
  const fixed = nodes.map((n,i)=>n[3]==="fixed"?i:-1).filter(i=>i>=0);
  fixed.slice(1).forEach((n,i)=>bar(fixed[i],n,"#8b99a4",6));
  if (key==="prrr" || key==="rrrp")
    shape("rect",{x:px[0]-6,y:10,width:12,height:40,fill:"#d0d8dd",stroke:"#83919b"});
  members.forEach(([a,b,,type,,,,third],i)=>{
    const color = ["#2875aa","#c87849","#679657","#916bb2"][i];
    bar(a,b,color);
    if (third != null) bar(a,third,color);
    if (type==="cylinder") shape("line",{x1:px[a],y1:py[a],x2:(px[a]+px[b])/2,y2:(py[a]+py[b])/2,stroke:"#418773","stroke-width":9});
  });
  nodes.forEach((n,i)=>shape("circle",{cx:px[i],cy:py[i],r:3.3,stroke:"#233948",fill:n[3]==="fixed"?"#233948":"white","stroke-width":1.5}));
  return svg;
}
for (const [key, caption, description] of [
  ["rrrr","RRRR","旋转四杆"],["rprr","RPRR","铰接气缸驱动摇臂"],["prrr","PRRR","滑块输入，摇臂输出"],
  ["rrrp","RRRP","曲柄输入，滑块输出"],["threePoints","Three Points","气缸驱动三铰点摇臂"],
  ["fourbar","旋转四杆 · RRRR"],["slider","曲柄滑块 · RRRP"],["xgun","X 枪 · RPRR"],
  ["offset","侧铰偏置 · 摆臂"],["xgunFull","快速 X 枪 · 完整流程"],["cascade","气缸驱动 · 串联闭环"]
]) {
  const button = actionButton(caption, () => {
    showGallery(false);
    loadExample(key);
    canvas.focus({ preventScroll: true });
  });
  button.dataset.example = key;
  if (description) {
    button.prepend(exampleIcon(key));
    button.title = description;
  }
  $(description ? "standards" : "extras").append(button);
}
$("example").onclick = () => showGallery($("gallery").hidden);
document.addEventListener("pointerdown", e => {
  if (!e.target.closest("#gallery,#example")) showGallery(false);
});
document.addEventListener("keydown", e => {
  if (e.key === "Escape" && !$("gallery").hidden) {
    e.stopPropagation();
    showGallery(false);
    $("example").focus();
  }
});
$("fit").onclick = fit;
$("base").onclick = () => {
  const button = $("base");
  button.setAttribute("aria-pressed", String(button.getAttribute("aria-pressed") !== "true"));
  draw();
};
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
  if ($("limits").open) return { error: "请先应用或取消限位编辑。" };
  try {
    if(state.model.mechanism) {
      const result=DeviceSketch.solve(state.model,scene.frames);
      result.validateLimits();
      return {changes:DeviceSketch.changes(state.model)};
    }
    const {plan}=compile(state.model, scene.frames, true);
    DeviceSketch.verifyPlan(plan);
    return {plan,model:state.model};
  }
  catch (error) { return { error: error.message }; }
};

window.chrome?.webview?.addEventListener("message", event => {
  if (event.data.type === "buttonTheme") {
    for (const [key, value] of Object.entries(event.data.colors))
      document.documentElement.style.setProperty("--" + key, value);
  } else if (event.data.type === "scene") {
    const fitMotion = state.surface === "motion" && !state.compiled;
    state.scene = event.data.scene;
    if(event.data.device && state.device!==event.data.device && !state.model.nodes.length)
      post({type:"loadDevice",id:event.data.device});
    state.device=event.data.device;
    render();
    if ((fitMotion && state.compiled) || (view.autoFit && state.surface === "sketch")) fit();
  } else if (event.data.type === "driverDraft" && !state.model.mechanism) {
    const before=snapshot();
    for(const {driver,original,edit} of event.data.limits) {
      const m=state.model.members.find(m=>isDrive(m)&&m.driver===driver);
      if(!m) continue;
      const k=m.type==="rotary"?180/Math.PI:1;
      m.low=edit?.low??original[0]*k;
      m.high=edit?.high??original[1]*k;
      if(m.value<m.low || m.value>m.high) m.value=0;
    }
    remember(before);
  } else if (event.data.type === "jointDraft" && state.model.mechanism) {
    const before=snapshot();
    DeviceSketch.stage(state.model,event.data.changes);
    remember(before);
  } else if (event.data.type === "deviceSketch") {
    try { importSketch(JSON.stringify(DeviceSketch.convert(event.data.snapshot)),false,true); }
    catch(error) { post({type:"sketchImportResult",error:error.message}); }
  } else if (event.data.type === "importSketch") {
    try { importSketch(event.data.text, event.data.restore === true); }
    catch (error) { post({ type: "sketchImportResult", error: error.message }); }
  } else if (event.data.type === "bindingSelection") {
    const [role, id] = event.data.key.split(":");
    const kind = ["point", "axis", "slider"].includes(role) ? "node" : "member";
    if (state.surface === "structure") setView("sketch");
    const item = id && findItem({ kind, id });
    setSelection(item ? [{ kind, id, part: item.type === "cylinder" ? role : undefined }] : [], false, false, false);
    if (role === "base") {
      state.baseSelected = true;
      $("base").setAttribute("aria-pressed", "true");
      draw();
    }
  }
});
$("save-sketch").onclick = () => post({ type: "saveSketch", sketch: {
  format: sketchFormat, version: 1, model: state.model
} });
$("import-sketch").onclick = () => post({ type: "openSketch" });
render();
post({ type: "ready" });
