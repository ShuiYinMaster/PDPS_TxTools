(function (root) {
  "use strict";

  const Kinematics = typeof module === "undefined" ? root.Kinematics : require("./Solver");
  const { solve, validate, isDrive, DEG } = Kinematics;
  const BASE = "base";
  const tolerance = 0.05;
  const add = (a, b) => a.map((value, i) => value + b[i]);
  const subtract = (a, b) => a.map((value, i) => value - b[i]);
  const scale = (a, factor) => a.map(value => value * factor);
  const dot = (a, b) => a.reduce((sum, value, i) => sum + value * b[i], 0);
  const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
  const unit = a => scale(a, 1 / Math.hypot(...a));
  const pointKey = id => "point:" + id;
  const axisKey = id => "axis:" + id;
  const cylinderAxisKey = id => "caxis:" + id;
  const bodyKey = id => "body:" + id;
  const barrelKey = id => "barrel:" + id;
  const sliderKey = id => "slider:" + id;
  const direction = (a, b) => Math.atan2(b.y - a.y, b.x - a.x);

  // Positive e puts the barrel pin A to the left of the axis pointing toward B.
  function cylinderAxis(a, b, e = 0) {
    const span = Math.hypot(b.x - a.x, b.y - a.y);
    if (span <= Math.abs(e)) return null;
    const length = Math.sqrt((span - Math.abs(e)) * (span + Math.abs(e)));
    const angle = direction(a, b) + Math.atan2(e, length);
    const x = Math.cos(angle), y = Math.sin(angle);
    return { length, angle, x, y, foot: { x: a.x + e * y, y: a.y - e * x } };
  }

  // C is a point on the zero-position axis, not a joint. It can be on either side of B.
  function measureAxis(member, a, b, c) {
    const dx = b.x - c.x, dy = b.y - c.y;
    const span = Math.hypot(dx, dy);
    if (!(span > tolerance)) throw new Error(member.name + " 的轴向参考点 C 与杆端投影重合，请沿中心线另选一点。");
    const abX = b.x - a.x, abY = b.y - a.y;
    const sign = abX * dx + abY * dy < 0 ? -1 : 1;
    const x = sign * dx / span, y = sign * dy / span;
    const length = abX * x + abY * y;
    if (!(length > tolerance)) throw new Error(member.name + " 的轴向长度过小，请检查缸体铰点、杆端和轴向参考点 C。");
    const offset = abX * y - abY * x;
    return { offset: Math.abs(offset) < 1e-9 ? 0 : offset, length, station: length - sign * span };
  }

  function projectionAnchor(model, loop = xgunLoop(model)) {
    return loop ? model.nodes.find(node => node.id === loop.a)
      : model.nodes.find(node => node.type === "fixed") || model.nodes[0];
  }

  function cylinderEnds(member, fixed) {
    return member.type === "cylinder" && !fixed.has(member.a) && fixed.has(member.b)
      ? [member.b, member.a] : [member.a, member.b];
  }

  function xgunLoop(sketch) {
    const fixed = new Set(sketch.nodes.filter(node => node.type === "fixed").map(node => node.id));
    const loops = [];
    for (const cylinder of sketch.members.filter(member => member.type === "cylinder")) {
      const [a, c] = cylinderEnds(cylinder, fixed);
      if (!fixed.has(a) || fixed.has(c)) continue;
      for (const arm of sketch.members.filter(member => member.type === "rigid" && [member.a, member.b].includes(c))) {
        const o = arm.a === c ? arm.b : arm.a;
        if (o !== a && fixed.has(o)) loops.push({ a, o, c, cylinder, arm });
      }
    }
    return loops.length === 1 ? loops[0] : null;
  }

  // Preview of the dedicated wizard's closed-zero, negative-opening setup.
  function xgunReferencePlan(sketch, positions) {
    const { a, o, c } = xgunLoop(sketch);
    const distance = (p, q) => Math.hypot(positions[p].x - positions[q].x, positions[p].y - positions[q].y);
    const base = distance(a, o), piston = distance(a, c), arm = distance(o, c);
    const { stroke, opening, wear } = sketch.xgun;
    const a2 = base * base, b2 = arm * arm;
    const alpha = Math.acos(Math.max(-1, Math.min(1, (a2 + piston * piston - b2) / (2 * base * piston))));
    const beta = Math.atan2(base * Math.sin(alpha), (piston * piston + b2 - a2) / (2 * piston));
    const n = value => value.toFixed(6);
    const d = "(D(input_j1)+(" + n(piston) + "))";
    const links = ["base_link", "input_link", "coupler_link", "output_link", "dummy_link", "lnk1", "lnk2"]
      .map(name => ({ name, id: name === "base_link" ? BASE : name, bindings: [] }));
    const joints = [
      { name: "j1", type: "P", parent: BASE, child: "lnk1", limits: [-opening, wear] },
      { name: "input_j1", type: "P", parent: "input_link", child: "coupler_link" },
      { name: "fixed_Input_j1", type: "R", parent: BASE, child: "input_link" },
      { name: "coup_output_j1", type: "R", parent: "coupler_link", child: "output_link" },
      { name: "output_j1", type: "R", parent: "output_link", child: "dummy_link" },
      { name: "j2", type: "P", parent: BASE, child: "lnk2" }
    ];
    const formulas = [
      { name: "input_j1", formula: "((D(j1))(" + n(stroke) + ")/(" + n(opening) + "))" },
      { name: "fixed_Input_j1", formula: "(acos((((" + n(a2) + ")+(" + d + d + ")+(-1)(" + n(b2) +
        "))/(2(" + n(base) + ")(" + d + "))))+(-1)(" + n(alpha) + "))" },
      { name: "coup_output_j1", formula: "(atan2(((" + n(base) + ")sin((T(fixed_Input_j1)+(" + n(alpha) +
        ")))),(((" + d + d + ")+(" + n(b2 - a2) + "))/(2" + d + ")))+(-1)(" + n(beta) + "))" },
      { name: "output_j1", formula: "((-1)(T(coup_output_j1)+T(fixed_Input_j1)))" },
      { name: "j2", formula: "((D(j1)>=0)*(D(j1)/2))" }
    ];
    return { links, joints, formulas };
  }

  function bindingChecklist(sketch) {
    const physical = sketch.requirePhysicalBindings === true;
    const tasks = [{ key: BASE, caption: "BASE 机架（未选自动归入）", required: false, tone: "base" }];
    const anchor = projectionAnchor(sketch);
    const fixed = new Set(sketch.nodes.filter(node => node.type === "fixed").map(node => node.id));
    for (const node of sketch.nodes) {
      tasks.push({ key: pointKey(node.id), caption: (node.bindingCaption || node.name + " 零位铰点") +
        (node === anchor ? " · 投影基准" : ""), required: true });
      if (node.type === "guide") {
        tasks.push({ key: axisKey(node.id), caption: node.name + " 导轨方向点", required: true });
        tasks.push({ key: sliderKey(node.id), caption: node.name + " 滑块几何", required: physical, tone: "slider" });
      }
    }
    const showMember = sketch.members.filter(member => member.type === "cylinder").length > 1;
    for (const member of sketch.members) {
      if (member.type === "cylinder") {
        if (!sketch.xgun) tasks.push({ key: cylinderAxisKey(member.id),
          caption: "轴向参考点 C" + (showMember ? " · " + member.name : ""), required: false });
        tasks.push({ key: barrelKey(member.id), caption: (showMember ? member.name + " " : "") + "缸体几何",
          required: physical, tone: "barrel", color: member.barrelColor });
      }
      tasks.push({ key: bodyKey(member.id),
        caption: member.type === "cylinder" ? (showMember ? member.name + " " : "") + "活塞杆几何" :
          member.bindingCaption || member.name + " 几何",
        required: physical && !(fixed.has(member.a) && fixed.has(member.b)), color: member.color,
        tone: member.type === "cylinder" ? "rod" : fixed.has(member.a) && fixed.has(member.b) ? "base" : "arm" });
    }
    return tasks;
  }

  function project(model, frames, previewXY) {
    const missing = model.nodes.filter(node => !frames[pointKey(node.id)]);
    if (missing.length) throw new Error("回到当前 PS 工程，拾取节点坐标：" + missing.map(node => node.name).join("、"));
    const loop = xgunLoop(model);
    const anchorNode = projectionAnchor(model, loop);
    const anchor = frames[pointKey(anchorNode.id)];
    const origin = anchor.point;
    const offsets = model.nodes.map(node => subtract(frames[pointKey(node.id)].point, origin));
    // A fixes the plane origin. O→A × O→C resolves the sign independently of the side picked.
    const indexOf = id => model.nodes.findIndex(node => node.id === id);
    const longest = vectors => vectors.reduce((best, v) =>
      Math.hypot(...v) > Math.hypot(...best) ? v : best, [0, 0, 0]);
    let reference;
    if (loop) {
      const o = offsets[indexOf(loop.o)];
      reference = cross(scale(o, -1), subtract(offsets[indexOf(loop.c)], o));
    } else {
      const fixed = offsets.filter((v, i) => model.nodes[i].type === "fixed");
      let o = longest(fixed);
      if (Math.hypot(...o) <= tolerance) o = longest(offsets);
      const oa = scale(o, -1);
      reference = longest(offsets.map(c => cross(oa, subtract(c, o))));
      if (Math.hypot(...reference) <= 1e-6) {
        const guides = model.nodes.filter(node => node.type === "guide" && frames[axisKey(node.id)]);
        reference = longest(guides.map(node =>
          cross(oa, subtract(frames[axisKey(node.id)].point, frames[pointKey(node.id)].point))));
      }
    }
    // In the absence of a hinge plane, the side pin and the cylinder axis can define it.
    if (Math.hypot(...reference) <= 1e-6 && !anchor.normal && !model.xgun) {
      const fixed = new Set(model.nodes.filter(n => n.type === "fixed").map(n => n.id));
      reference = longest(model.members.filter(m => m.type === "cylinder" && frames[cylinderAxisKey(m.id)]).map(m => {
        const [a, b] = cylinderEnds(m, fixed);
        const end = frames[pointKey(b)].point;
        return cross(subtract(end, frames[pointKey(a)].point), subtract(end, frames[cylinderAxisKey(m.id)].point));
      }));
    }
    const hasReference = Math.hypot(...reference) > 1e-6;
    let normal;
    if (previewXY) {
      normal = [0, 0, 1];
    } else if (anchor.normal && Math.hypot(...anchor.normal) > 0.5) {
      normal = unit(anchor.normal);
      if (hasReference && dot(normal, reference) < 0) normal = scale(normal, -1);
    } else {
      if (!hasReference) throw new Error("铰点共线，请在 " + anchorNode.name + " 拾取带运动面法向的 Frame 或面。");
      normal = unit(reference);
    }
    const up = Math.abs(normal[2]) < 0.9 ? [0, 0, 1] : [1, 0, 0];
    const x = previewXY ? [1, 0, 0] : unit(cross(up, normal));
    if (![...x, ...normal].every(Number.isFinite)) throw new Error("铰点法向无效，请重新拾取 " + anchorNode.name + "。");
    const y = cross(normal, x);
    const toPlane = vector => ({ x: dot(vector, x), y: dot(vector, y) });
    const vectorToWorld = (u, v) => add(scale(x, u), scale(y, v));
    const nodes = model.nodes.map((node, index) => {
      const position = toPlane(offsets[index]);
      let axis = 0;
      if (node.type === "guide") {
        const end = frames[axisKey(node.id)];
        if (!end) throw new Error("请在当前 PS 工程拾取 " + node.name + " 的导轨正向第二点。");
        const vector = toPlane(subtract(end.point, frames[pointKey(node.id)].point));
        if (Math.hypot(vector.x, vector.y) <= tolerance)
          throw new Error(node.name + " 的导轨第二点投影后与节点过近，请沿导轨方向选取更远的点。");
        axis = Math.atan2(vector.y, vector.x) / DEG;
      }
      return { ...node, ...position, side: 0, axis };
    });
    const byNode = new Map(nodes.map(node => [node.id, node]));
    const fixed = new Set(nodes.filter(node => node.type === "fixed").map(node => node.id));
    const axes = new Map();
    const measurements = new Map();
    for (const member of model.members.filter(m => m.type === "cylinder")) {
      const [a, b] = cylinderEnds(member, fixed);
      const referencePoint = !model.xgun && frames[cylinderAxisKey(member.id)];
      if (referencePoint) {
        const c = toPlane(subtract(referencePoint.point, origin));
        measurements.set(member.id, measureAxis(member, byNode.get(a), byNode.get(b), c));
      }
      const axis = cylinderAxis(byNode.get(a), byNode.get(b), measurements.get(member.id)?.offset ?? member.pinOffset);
      if (!axis || axis.length <= tolerance)
        throw new Error(member.name + " 的侧铰偏置绝对值须小于投影铰距，轴向长度须大于 0.05 mm。");
      axes.set(member.id, axis);
    }
    const members = model.members.map(member => {
      const [aId, bId] = cylinderEnds(member, fixed);
      const a = byNode.get(aId);
      const b = byNode.get(bId);
      const ref = member.ref && model.members.find(item => item.id === member.ref);
      const length = Math.hypot(b.x - a.x, b.y - a.y);
      if (length <= tolerance) throw new Error(member.name + " 投影后的端点间距须大于 0.05 mm。");
      const axis = axes.get(member.id);
      const angle = (axis?.angle ?? direction(a, b)) -
        (ref ? axes.get(ref.id)?.angle ?? direction(byNode.get(ref.a), byNode.get(ref.b)) : 0);
      return { ...member, a: aId, b: bId, length: axis?.length ?? length, angle: angle / DEG,
        pinOffset: measurements.get(member.id)?.offset ?? member.pinOffset };
    });
    return {
      model: { nodes, members, outputs: [] }, axes, measurements, normal, origin, xgunAnchor: loop?.a, anchorName: anchorNode.name, vectorToWorld,
      toWorld: point => add(origin, vectorToWorld(point.x, point.y))
    };
  }

  // The sketch can show a measured axis before the rest of the mechanism is solvable.
  // Never use this local preview to construct PS joints.
  function previewAxis(member, frames, model) {
    const fixed = new Set(model.nodes.filter(n => n.type === "fixed").map(n => n.id));
    const [start, end] = cylinderEnds(member, fixed);
    const a = frames[pointKey(start)]?.point, b = frames[pointKey(end)]?.point;
    const c = frames[cylinderAxisKey(member.id)]?.point;
    if (!a || !b || !c) return null;
    const ab = subtract(b, a), cb = subtract(b, c);
    const picked = frames[pointKey(projectionAnchor(model)?.id)]?.normal;
    const normal = picked && Math.hypot(...picked) > .5 ? unit(picked) : null;
    const projectVector = v => normal ? subtract(v, scale(normal, dot(normal, v))) : v;
    const axis = projectVector(cb);
    if (Math.hypot(...axis) <= tolerance) return null;
    const u = unit(axis);
    const directed = dot(ab, u) < 0 ? scale(u, -1) : u;
    const length = dot(ab, directed);
    if (length <= tolerance) return null;
    const side = cross(projectVector(ab), directed);
    return { length, offset: normal ? dot(side, normal) : Math.hypot(...side),
      station: length - dot(cb, directed), provisional: true };
  }

  function estimateCylinderLimits(member, frames, compiled, model) {
    const a = frames[pointKey(member.a)]?.point;
    const b = frames[pointKey(member.b)]?.point;
    if (!a || !b || !Number.isFinite(member.gain) || !member.gain) return null;
    let delta = subtract(b, a);
    const picked = frames[pointKey(model ? projectionAnchor(model)?.id : member.a)]?.normal;
    if (picked && Math.hypot(...picked) > 0.5) {
      const n = unit(picked);
      delta = subtract(delta, scale(n, dot(delta, n)));
    }
    const c = frames[cylinderAxisKey(member.id)]?.point;
    let length = compiled?.lengths[member.id];
    if (length == null && c) {
      length = previewAxis(member, frames, model || { nodes: [], members: [member] })?.length;
      if (length == null) return null;
    }
    length ??= Math.sqrt(dot(delta, delta) - (member.pinOffset || 0) ** 2);
    if (!Number.isFinite(length) || length <= tolerance) return null;
    // Two pin centers establish the installed length, not the physical stroke.
    const range = length * 0.1 / Math.abs(member.gain);
    const travel = compiled?.result.travelLimits.find(entry => entry.driver === member.driver);
    const [min, max] = travel ? travel.endpoints : [-Infinity, Infinity];
    const low = Math.ceil(Math.max(-range, min * 0.9) * 100) / 100;
    const high = Math.floor(Math.min(range, max * 0.9) * 100) / 100;
    if (![low, high].every(Number.isFinite) || low > 0 || high < 0 || low >= high) return null;
    return { low, high, length };
  }

  function compile(sketch, frames, strict = false, onProjection, previewXY = false) {
    if (sketch.xgun && sketch.members.some(m => m.type === "cylinder" && m.pinOffset))
      throw new Error("完整 X 枪向导仅支持同轴气缸，请使用通用连杆模式设置侧铰偏置。");
    const { byMember: sketchMembers } = validate({ ...sketch, outputs: [] });
    if (!sketchMembers.size) throw new Error("请在画布上添加连杆。");
    const projection = project(sketch, frames, previewXY);
    // A measured C remains drawable even if a downstream loop is underconstrained.
    onProjection?.(projection.measurements);
    const model = projection.model;
    const { byNode, byMember } = validate(model);
    const drivers = model.members.filter(isDrive);
    if (!drivers.length) throw new Error("请把至少一根杆件设为旋转、直线或铰接伸缩驱动。");
    const reserved = new Set(drivers.map(member => member.driver.toLowerCase()));
    function jointName(prefix) {
      let name = prefix;
      let suffix = 2;
      while (reserved.has(name.toLowerCase())) name = prefix + "_" + suffix++;
      reserved.add(name.toLowerCase());
      return name;
    }

    const links = [{ id: BASE, name: "base_link", bindings: [BASE] }];
    const joints = [];
    const attached = [{ id: BASE, orientation: "", anchors: model.nodes.filter(node => node.type === "fixed").map(node => node.id) }];
    const pending = [];
    const fixed = id => byNode.get(id).type === "fixed";

    function orientation(id) {
      if (!id) return "";
      const member = byMember.get(id);
      if (member.type === "rigid" && fixed(member.a) && fixed(member.b)) return "";
      return member.type === "linear" ? orientation(member.ref) : id;
    }

    function addJoint(parent, child, name, type, pivot, axis, output, driver, sign = 1) {
      const bounds = driver && [driver.low, driver.high];
      if (driver && (!bounds.every(Number.isFinite) || bounds[0] > 0 || bounds[1] < 0 || bounds[0] >= bounds[1])) {
        throw new Error(driver.name + " 的驱动限位须递增且包含零位。");
      }
      const limits = bounds && bounds.map(value => value * (type === "R" ? DEG : 1));
      joints.push({ parent: parent.id, child: child.id, name, type, pivot, axis: scale(axis, sign),
        output: output?.id, limits: limits || null });
      if (output) model.outputs.push(output);
    }

    function addLink(name, id, anchors, orientationId, bindings) {
      const link = { id, name, anchors, orientation: orientationId };
      links.push({ id, name, bindings });
      return link;
    }

    function output(name, type, target, ref = "") {
      return { id: name, name, type, target, ref, sign: 1 };
    }

    function driven(parent, child, member, type, pivot, axis, reference) {
      const direct = Math.abs(member.gain) === 1 && (type === "P" || parent.orientation === reference);
      if (direct) {
        addJoint(parent, child, member.driver, type, pivot, axis, null, member, member.gain);
        return;
      }
      const input = addLink("drive_" + member.id, "drive:" + member.id, [], "", []);
      addJoint(attached[0], input, member.driver, type, pivot, axis, null, member);
      const name = jointName("j_" + member.id);
      addJoint(parent, child, name, type, pivot, axis,
        output(name, type === "R" ? "angle" : "stroke", member.id, type === "R" ? parent.orientation : ""));
    }

    const normal = projection.normal;
    const world = id => projection.toWorld(byNode.get(id));
    const worldAxis = (a, b) => unit(subtract(world(b), world(a)));

    for (const node of model.nodes.filter(node => node.type === "guide")) {
      const link = addLink("slider_" + node.id, sliderKey(node.id), [node.id], "", [sliderKey(node.id)]);
      const name = jointName("j_slider_" + node.id);
      const radians = node.axis * DEG;
      addJoint(attached[0], link, name, "P", world(node.id), projection.vectorToWorld(Math.cos(radians), Math.sin(radians)),
        output(name, "guide", node.id));
      attached.push(link);
    }

    for (const member of model.members) {
      if (fixed(member.a) && fixed(member.b)) {
        if (isDrive(member)) throw new Error(member.name + " 的两端都是固定点，无法驱动。");
        links[0].bindings.push(bodyKey(member.id));
        if (member.third) attached[0].anchors.push(member.third);
      } else {
        pending.push(member);
      }
    }

    // 每条实体 Link 仅由一个关节连接。闭环中省去重复连接，用解析公式保持闭合。
    while (pending.length) {
      let progressed = false;
      for (const member of [...pending].sort((a, b) => Number(isDrive(b)) - Number(isDrive(a)))) {
        const ends = member.type === "linear" || member.type === "cylinder" ? [member.a] : [member.a, member.b];
        const ref = orientation(member.ref);
        const candidates = attached.filter(link => ends.some(id => link.anchors.includes(id)) &&
          (member.type !== "linear" || link.orientation === ref));
        const parent = (member.type === "rotary" && candidates.find(link => link.orientation === ref)) || candidates[0];
        if (!parent) continue;
        const pivot = world(ends.find(id => parent.anchors.includes(id)));
        const anchors = member.type === "linear" || member.type === "cylinder" ? [member.b] : [member.a, member.b];
        if (member.third) anchors.push(member.third);
        const child = addLink("link_" + member.id, bodyKey(member.id), anchors, orientation(member.id), [bodyKey(member.id)]);
        if (member.type === "cylinder") {
          const barrel = addLink("barrel_" + member.id, barrelKey(member.id), [member.a], member.id, [barrelKey(member.id)]);
          const name = jointName("j_barrel_" + member.id);
          addJoint(parent, barrel, name, "R", pivot, normal, output(name, "angle", member.id, parent.orientation));
          const axis = projection.axes.get(member.id);
          driven(barrel, child, member, "P", projection.toWorld(axis.foot), projection.vectorToWorld(axis.x, axis.y));
          attached.push(barrel);
        } else if (member.type === "rotary" || member.type === "linear") {
          const rotating = member.type === "rotary";
          driven(parent, child, member, rotating ? "R" : "P", pivot, rotating ? normal : worldAxis(member.a, member.b), ref);
        } else {
          const name = jointName("j_" + member.id);
          addJoint(parent, child, name, "R", pivot, normal, output(name, "angle", member.id, parent.orientation));
        }
        attached.push(child);
        pending.splice(pending.indexOf(member), 1);
        progressed = true;
      }
      if (!progressed) {
        throw new Error("无法从固定端建立这些杆件的 PS 父子链：" + pending.map(member => member.name).join("、") +
          "。确认伸缩杆的 A 端接在上游，且直线驱动的方向参考与上游杆件一致。");
      }
    }

    const result = solve(model);
    if (result.reference.problems.length) throw new Error(result.reference.problems.join(" "));
    for (const node of model.nodes) {
      const solved = result.reference.positions[node.id];
      if (!solved || Math.hypot(solved.x - node.x, solved.y - node.y) > tolerance)
        throw new Error(node.name + " 的求解零位与 PS 拾取坐标不一致，请检查机构约束。");
    }
    const failed = result.formulas.find(row => row.error);
    if (failed) throw new Error(failed.name + " · " + failed.error);
    if (sketch.requirePhysicalBindings) {
      const required = new Map(bindingChecklist(sketch).filter(task => task.required).map(task => [task.key, task.caption]));
      for (const link of links) {
        link.requiredBindings = link.bindings.filter(key => required.has(key))
          .map(key => ({ key, caption: required.get(key) }));
      }
    }
    function validateLimits() {
      for (const member of drivers) {
        if (member.type === "cylinder" && member.length + Math.min(member.low * member.gain, member.high * member.gain) <= 0)
          throw new Error(member.name + " 的限位会使轴向长度降至零或反向，请缩小行程。");
        const travel = result.travelLimits.find(item => item.driver === member.driver);
        if (sketch.requirePhysicalBindings && travel) {
          const [low, high] = travel.endpoints;
          if (member.low <= low || member.high >= high) {
            const range = !Number.isFinite(low) ? "小于 " + high.toFixed(3) :
              !Number.isFinite(high) ? "大于 " + low.toFixed(3) : "严格位于 " + low.toFixed(3) + " ～ " + high.toFixed(3);
            throw new Error(member.name + " 的上下限须" + range + " mm，避开几何行程边界。");
          }
        }
        for (const value of [member.low, member.low / 2, member.high / 2, member.high]) {
          const sample = result.sampleDrives({ [member.driver]: value * (member.type === "rotary" ? DEG : 1) });
          const problems = sketch.requirePhysicalBindings ? [...sample.problems, ...sample.warnings] : sample.problems;
          if (problems.length) throw new Error(member.name + " 的限位内存在不可达姿态（" + value + "） · " + problems.join(" "));
        }
      }
    }
    if (strict) validateLimits();

    const formulas = result.formulas.map(({ name, formula }) => ({ name, formula }));
    const lengths = Object.fromEntries(model.members.map(member => [member.id, member.length]));
    const plane = { origin: projection.origin, normal, xgunAnchor: projection.xgunAnchor, anchorName: projection.anchorName };
    plane.offsets = Object.fromEntries(sketch.nodes.map(node =>
      [node.id, dot(subtract(frames[pointKey(node.id)].point, plane.origin), normal)]));
    const guideAngles = Object.fromEntries(model.nodes.filter(n => n.type === "guide").map(n => [n.id, n.axis * DEG]));
    return { plan: { links, joints, formulas }, measurements: projection.measurements, lengths, guideAngles, result, plane, validateLimits };
  }

  const api = { compile, estimateCylinderLimits, bindingChecklist, cylinderEnds, cylinderAxis, cylinderAxisKey, previewAxis, xgunLoop, xgunReferencePlan, pointKey, axisKey, bodyKey, barrelKey, sliderKey };
  if (typeof module === "undefined") root.LinkagePlan = api;
  else module.exports = api;
})(globalThis);
