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
  const bodyKey = id => "body:" + id;
  const barrelKey = id => "barrel:" + id;
  const sliderKey = id => "slider:" + id;
  const direction = (a, b) => Math.atan2(b.y - a.y, b.x - a.x);

  function project(model, frames) {
    const missing = model.nodes.filter(node => !frames[pointKey(node.id)]);
    if (missing.length) throw new Error("回到当前 PS 工程，拾取节点坐标：" + missing.map(node => node.name).join("、"));
    const origin = frames[pointKey(model.nodes[0].id)].point;
    const offsets = model.nodes.map(node => subtract(frames[pointKey(node.id)].point, origin));
    const plane = frames.plane;
    let x;
    let normal;
    if (plane) {
      x = unit(plane.x);
      normal = unit(cross(x, plane.y));
    } else {
      const longest = offsets.reduce((best, next) => Math.hypot(...next) > Math.hypot(...best) ? next : best);
      if (Math.hypot(...longest) <= tolerance) throw new Error("PS 拾取点过于接近，无法确定机构平面。");
      x = unit(longest);
      const areas = offsets.map(offset => cross(x, offset));
      const widest = areas.reduce((best, next) => Math.hypot(...next) > Math.hypot(...best) ? next : best);
      if (Math.hypot(...widest) <= tolerance) {
        const guide = model.nodes.find(node => node.type === "guide" && frames[axisKey(node.id)]);
        const guideOffset = guide && subtract(frames[axisKey(guide.id)].point, frames[pointKey(guide.id)].point);
        const guideNormal = guideOffset && cross(x, guideOffset);
        if (guideNormal && Math.hypot(...guideNormal) > tolerance) normal = unit(guideNormal);
        else throw new Error("拾取点共线，请用右栏的「机构平面」选取平行于运动平面的 PS 坐标系。");
      } else {
        normal = unit(widest);
      }
      const major = normal.reduce((best, value, index) => Math.abs(value) > Math.abs(normal[best]) ? index : best, 0);
      if (normal[major] < 0) normal = scale(normal, -1);
    }
    const y = cross(normal, x);
    const vectorToWorld = (u, v) => add(scale(x, u), scale(y, v));
    const nodes = model.nodes.map((node, index) => {
      const offset = offsets[index];
      if (Math.abs(dot(offset, normal)) > tolerance) throw new Error(node.name + " 偏离机构平面超过 0.05 mm，请重选坐标或平面。");
      let axis = 0;
      if (node.type === "guide") {
        const end = frames[axisKey(node.id)];
        if (!end) throw new Error("请在当前 PS 工程拾取 " + node.name + " 的导轨正向第二点。");
        const vector = subtract(end.point, frames[pointKey(node.id)].point);
        if (Math.hypot(...vector) <= tolerance || Math.abs(dot(vector, normal)) > tolerance)
          throw new Error(node.name + " 的导轨第二点须位于机构平面内，且与节点分开。");
        axis = Math.atan2(dot(vector, y), dot(vector, x)) / DEG;
      }
      return { ...node, x: dot(offset, x), y: dot(offset, y), side: 0, axis };
    });
    const byNode = new Map(nodes.map(node => [node.id, node]));
    const members = model.members.map(member => {
      const a = byNode.get(member.a);
      const b = byNode.get(member.b);
      const ref = member.ref && model.members.find(item => item.id === member.ref);
      const length = Math.hypot(b.x - a.x, b.y - a.y);
      if (length <= tolerance) throw new Error(member.name + " 的 PS 端点间距须大于 0.05 mm。");
      const angle = direction(a, b) - (ref ? direction(byNode.get(ref.a), byNode.get(ref.b)) : 0);
      return { ...member, length, angle: angle / DEG };
    });
    return {
      model: { nodes, members, outputs: [] }, normal, vectorToWorld,
      toWorld: point => add(origin, vectorToWorld(point.x, point.y))
    };
  }

  function compile(sketch, frames, strict = false) {
    const { byMember: sketchMembers } = validate({ ...sketch, outputs: [] });
    if (!sketchMembers.size) throw new Error("请在画布上添加连杆。");
    const projection = project(sketch, frames);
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
        const child = addLink("link_" + member.id, bodyKey(member.id), anchors, orientation(member.id), [bodyKey(member.id)]);
        if (member.type === "cylinder") {
          const barrel = addLink("barrel_" + member.id, barrelKey(member.id), [member.a], member.id, [barrelKey(member.id)]);
          const name = jointName("j_barrel_" + member.id);
          addJoint(parent, barrel, name, "R", pivot, normal, output(name, "angle", member.id, parent.orientation));
          driven(barrel, child, member, "P", pivot, worldAxis(member.a, member.b));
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
    if (strict) {
      for (const member of drivers) {
        for (const value of [member.low, member.low / 2, member.high / 2, member.high]) {
          const problems = result.sampleDrives({ [member.driver]: value * (member.type === "rotary" ? DEG : 1) }).problems;
          if (problems.length) throw new Error(member.name + " 的限位内存在不可达姿态（" + value + "） · " + problems.join(" "));
        }
      }
    }

    const formulas = result.formulas.map(({ name, formula }) => ({ name, formula }));
    const lengths = Object.fromEntries(model.members.map(member => [member.id, member.length]));
    return { plan: { links, joints, formulas }, lengths, result };
  }

  const api = { compile, pointKey, axisKey, bodyKey, barrelKey, sliderKey };
  if (typeof module === "undefined") root.LinkagePlan = api;
  else module.exports = api;
})(globalThis);
