(function (root) {
  "use strict";

  const DEG = Math.PI / 180;
  const ZERO = Object.freeze({ value: 0 });
  const ONE = Object.freeze({ value: 1 });
  const constant = value => value === 0 ? ZERO : value === 1 ? ONE : { value };
  const isConstant = term => Object.hasOwn(term, "value");
  // The PS exporter and the device reader share function names, arities and domain handling.
  const formulaFunctions = Object.freeze({
    sin: Math.sin,
    cos: Math.cos,
    sqrt: Math.sqrt,
    pow: Math.pow,
    acos: value => Math.abs(value) <= 1 + 1e-12
      ? Math.acos(Math.max(-1, Math.min(1, value))) : NaN,
    atan2: Math.atan2,
    tan: Math.tan,
    asin: Math.asin,
    atan: Math.atan,
    abs: Math.abs,
    sgn: Math.sign
  });
  const operations = {
    ...formulaFunctions,
    "+": (a, b) => a + b,
    "-": (a, b) => a - b,
    "*": (a, b) => a * b,
    "/": (a, b) => a / b
  };

  function expression(op, ...terms) {
    if (terms.every(isConstant)) return constant(operations[op](...terms.map(term => term.value)));
    if (op === "+" && terms.includes(ZERO)) return terms[0] === ZERO ? terms[1] : terms[0];
    if (op === "-" && terms[1] === ZERO) return terms[0];
    if (op === "*" && terms.includes(ZERO)) return ZERO;
    if (op === "*" && terms.includes(ONE)) return terms[0] === ONE ? terms[1] : terms[0];
    if (op === "*" && terms[0].value === -1 && terms[1].op === "*" && terms[1].terms[0].value === -1) {
      return terms[1].terms[1];
    }
    if (op === "/" && terms[1] === ONE) return terms[0];
    return { op, terms };
  }

  const add = (a, b) => expression("+", a, b);
  const sub = (a, b) => expression("-", a, b);
  const mul = (a, b) => expression("*", a, b);
  const div = (a, b) => expression("/", a, b);
  const square = term => term.op === "sqrt" ? term.terms[0] : expression("pow", term, constant(2));
  const sin = term => expression("sin", term);
  const cos = term => expression("cos", term);
  const acos = term => expression("acos", term);
  const atan = (y, x) => expression("atan2", y, x);
  const triangleAngle = (y, x) => ({ source: atan(y, x), range: [0, Math.PI] });
  const jointValue = (name, type) => ({ input: name, type });
  const vector = (x, y) => ({ x, y });
  const plus = (a, b) => vector(add(a.x, b.x), add(a.y, b.y));
  const minus = (a, b) => vector(sub(a.x, b.x), sub(a.y, b.y));
  const scale = (a, k) => vector(mul(a.x, k), mul(a.y, k));
  const perpendicular = a => vector(mul(constant(-1), a.y), a.x);
  const dot = (a, b) => add(mul(a.x, b.x), mul(a.y, b.y));
  const axis = angle => vector(cos(angle), sin(angle));
  const normSquared = a => dot(a, a);
  const point = node => vector(constant(node.x), constant(node.y));

  function evaluator(inputs) {
    const cache = new Map();
    return function evaluate(term) {
      if (isConstant(term)) return term.value;
      if (term.input) return inputs[term.input] ?? 0;
      if (term.source) return evaluate(term.source);
      if (!cache.has(term)) cache.set(term, operations[term.op](...term.terms.map(evaluate)));
      return cache.get(term);
    };
  }

  function decimal(value) {
    const [mantissa, power] = String(Number(value.toPrecision(15))).split("e");
    if (!power) return mantissa;
    const unsigned = mantissa.replace("-", "");
    const digits = unsigned.replace(".", "");
    const index = (unsigned.indexOf(".") === -1 ? unsigned.length : unsigned.indexOf(".")) + Number(power);
    const sign = value < 0 ? "-" : "";
    if (index <= 0) return sign + "0." + "0".repeat(-index) + digits;
    if (index >= digits.length) return sign + digits + "0".repeat(index - digits.length);
    return sign + digits.slice(0, index) + "." + digits.slice(index);
  }

  function angleRange(term) {
    if (term.range) return term.range;
    if (term.source) return angleRange(term.source);
    if (isConstant(term)) return [term.value, term.value];
    if (term.op === "acos") return [0, Math.PI];
    if (term.op === "atan2") return [-Math.PI, Math.PI];
    if (term.op === "+" || term.op === "-") {
      const [a, b] = angleRange(term.terms[0]);
      const [c, d] = angleRange(term.terms[1]);
      return term.op === "+" ? [a + c, b + d] : [a - d, b - c];
    }
    if (term.op === "*" && isConstant(term.terms[0])) {
      const scaled = angleRange(term.terms[1]).map(value => value * term.terms[0].value);
      return [Math.min(...scaled), Math.max(...scaled)];
    }
    return [-Infinity, Infinity];
  }

  function principalAngle(delta) {
    const [lower, upper] = angleRange(delta);
    return lower > -Math.PI && upper < Math.PI ? delta : atan(sin(delta), cos(delta));
  }

  function zeroed(term, atZero) {
    if (isConstant(term)) return ZERO;
    if (term.frame) return zeroed(term.source, atZero);
    if (term.op === "+" || term.op === "-") {
      const [left, right] = term.terms;
      if (isConstant(right)) return zeroed(left, atZero);
      if (isConstant(left)) return mul(constant(term.op === "-" ? -1 : 1), zeroed(right, atZero));
    }
    if (term.op === "*" && isConstant(term.terms[0])) return mul(term.terms[0], zeroed(term.terms[1], atZero));
    return sub(term, constant(atZero(term)));
  }

  // The aliases contain only driving joints and dependent joints already scheduled for export.
  function exportFormulas(entries, drivingAngles, atZero) {
    const graph = new Map();
    const displacements = new Map();
    const ground = "";
    const formulaLimit = 150000;

    function addRotation(from, to, value, sign = 1, exact = true) {
      if (from === to) return;
      for (const [parent, child, factor] of [[from, to, sign], [to, from, -sign]]) {
        if (!graph.has(parent)) graph.set(parent, []);
        graph.get(parent).push({ child, value: mul(constant(factor), value), exact });
      }
    }
    for (const { from, to, value } of drivingAngles) addRotation(from, to, value);

    const pending = entries.filter(item => !item.error);
    const rows = [];
    while (pending.length) {
      const paths = new Map();
      function pathsFrom(parent) {
        if (paths.has(parent)) return paths.get(parent);
        const found = new Map([[parent, { value: ZERO, exact: true }]]);
        const queue = [parent];
        for (let i = 0; i < queue.length; i++) {
          const at = queue[i];
          for (const { child, value, exact } of graph.get(at) || []) {
            if (found.has(child)) continue;
            const previous = found.get(at);
            found.set(child, { value: add(previous.value, value), exact: previous.exact && exact });
            queue.push(child);
          }
        }
        paths.set(parent, found);
        return found;
      }
      const context = { rotations: pathsFrom(ground), displacements, atZero, cache: new Map(), limit: formulaLimit };
      const render = term => psFormula(term, context);
      let best = null;
      for (const [index, item] of pending.entries()) {
        const { term, rotation, sign, requiresWrap } = item;
        const candidates = [render(term)];
        const path = rotation && pathsFrom(rotation.from).get(rotation.to);
        if (path) {
          // A single signed angular joint is already in the required range unless it is a rotary input.
          const related = path.value;
          const direct = related.type === "T" && related.dependent ||
            related.op === "*" && related.terms[0].value === -1 && related.terms[1].dependent;
          const normalize = !direct && (requiresWrap || !path.exact);
          candidates.push(render(mul(constant(sign), normalize ? principalAngle(related) : related)));
        }
        const shortest = candidates.filter(text => text !== null).sort((a, b) => a.length - b.length)[0];
        if (shortest !== undefined && (!best || item.priority < best.priority ||
            (item.priority === best.priority && shortest.length < best.text.length))) {
          best = { index, text: shortest, priority: item.priority };
        }
      }
      if (!best) break;
      const [item] = pending.splice(best.index, 1);
      const formula = "(" + best.text + ")";
      const dependencies = [...new Set([...formula.matchAll(/[DT]\(([A-Za-z_]\w*)\)/g)].map(match => match[1]))];
      rows.push({ id: item.id, name: item.name, value: item.value, unit: item.unit, formula, dependencies });
      if (item.rotation) {
        addRotation(item.rotation.from, item.rotation.to, { ...jointValue(item.name, "T"), dependent: true },
          item.sign, !item.requiresWrap);
      }
      if (item.translation && !displacements.has(item.translation)) {
        displacements.set(item.translation, mul(constant(item.sign), jointValue(item.name, "D")));
      }
    }
    const errors = entries.filter(item => item.error).map(({ id, name, error }) => ({ id, name, error }));
    for (const { id, name } of pending) {
      errors.push({ id, name, error: "公式仍超过 150,000 字符。请给前一级杆件添加转角输出，作为可复用的 PS 从动关节。" });
    }
    return [...rows, ...errors];
  }

  function psFormula(term, context, periodic = false) {
    const { rotations, displacements, atZero, cache, limit } = context;
    if (!cache.has(term)) cache.set(term, []);
    const versions = cache.get(term);
    const mode = Number(periodic);
    if (mode in versions) return versions[mode];
    const format = (child, allowAlias = periodic) => psFormula(child, context, allowAlias);
    let result;
    if (isConstant(term)) {
      if (!Number.isFinite(term.value)) throw new Error("公式含无效常数。");
      result = term.value < 0 ? "(" + decimal(term.value) + ")" : decimal(term.value);
    } else if (term.input) {
      result = term.type + "(" + term.input + ")";
    } else if (term.source) {
      const alias = periodic && rotations.get(term.frame)?.value;
      // Frame angles reconstructed from other joints are equivalent modulo a full turn.
      // Frame consumers are directions, or joint deltas normalized below.
      result = alias ? format(add(constant(atZero(term.source)), alias)) : format(term.source);
      if (displacements.has(term.movement)) {
        const compact = format(displacements.get(term.movement));
        if (compact !== null && (result === null || compact.length < result.length)) result = compact;
      }
      if (periodic && term.alternative) {
        const compact = format(term.alternative);
        if (compact !== null && (result === null || compact.length < result.length)) result = compact;
      }
    } else {
      const args = term.terms.map(child => format(child, periodic || term.op === "sin" || term.op === "cos"));
      if (args.some(arg => arg === null) || args.reduce((length, arg) => length + arg.length, 0) > limit) result = null;
      else if (term.op === "*") result = term.terms[0].value === -1
        ? "((-1)(" + args[1] + "))" : "((" + args[0] + ")(" + args[1] + "))";
      else if (term.op === "-") result = "(" + args[0] + "+(-1)(" + args[1] + "))";
      else if (["+", "/"].includes(term.op)) result = "(" + args.join(term.op) + ")";
      else result = term.op + "(" + args.join(",") + ")";
    }
    if (result !== null && result.length > limit) result = null;
    versions[mode] = result;
    return result;
  }

  const DRIVE_TYPES = ["rotary", "linear", "cylinder"];
  const MEMBER_TYPES = ["rigid", ...DRIVE_TYPES];
  const NODE_TYPES = ["free", "fixed", "guide"];
  const OUTPUT_TYPES = ["angle", "stroke", "guide"];
  const isDrive = member => DRIVE_TYPES.includes(member.type);
  const namePattern = /^[A-Za-z_][A-Za-z_0-9]*$/;

  function validate(model, { draft = false } = {}) {
    const { nodes, members, outputs } = model;
    if (!Array.isArray(nodes) || !Array.isArray(members) || !Array.isArray(outputs)) {
      throw new Error("工程需要 nodes、members、outputs 三个列表。");
    }
    for (const list of [nodes, members, outputs]) {
      const ids = new Set();
      for (const item of list) {
        if (!item || typeof item.id !== "string" || !namePattern.test(item.id) || ids.has(item.id)) {
          throw new Error("工程对象编号缺失、重复或格式错误。");
        }
        ids.add(item.id);
      }
    }
    const byNode = new Map(nodes.map(node => [node.id, node]));
    const byMember = new Map(members.map(member => [member.id, member]));
    const jointNames = new Set();
    function checkJointName(name) {
      if (typeof name !== "string" || !namePattern.test(name)) throw new Error("PS 关节名须以英文字母或下划线开头，并且只能包含英文字母、数字和下划线。");
      const key = name.toLowerCase();
      if (jointNames.has(key)) throw new Error("PS 关节名重复：" + name);
      jointNames.add(key);
    }
    for (const node of nodes) {
      if (typeof node.name !== "string" || !node.name.trim() || !NODE_TYPES.includes(node.type) ||
          ![node.x, node.y, node.axis].every(Number.isFinite) || ![-1, 0, 1].includes(node.side)) {
        throw new Error("节点 " + node.id + " 的坐标或类型无效。");
      }
    }
    for (const member of members) {
      if (member.third && (member.type !== "rigid" || !byNode.has(member.third) ||
          [member.a, member.b].includes(member.third) || byNode.get(member.third).type !== "free"))
        throw new Error(member.name + " 的第三铰点须为独立的活动点。");
      if (member.type === "cylinder" && !Number.isFinite(member.pinOffset ?? 0))
        throw new Error(member.name + " 的侧铰偏置必须是有限数值。");
      if (typeof member.name !== "string" || !member.name.trim() || !MEMBER_TYPES.includes(member.type) ||
          !byNode.has(member.a) || !byNode.has(member.b) || member.a === member.b ||
          ![member.length, member.angle, member.value, member.gain].every(Number.isFinite) ||
          (member.type !== "linear" && member.length <= 0)) {
        throw new Error("杆件 " + member.id + " 需要两个不同的节点和有效尺寸。");
      }
      if (member.ref && (!byMember.has(member.ref) || member.ref === member.id ||
          !["rotary", "linear"].includes(member.type) || byMember.get(member.ref).type === "linear")) {
        throw new Error("杆件 " + member.name + " 的方向参考无效。");
      }
      if (!draft && isDrive(member)) {
        if (member.gain === 0) throw new Error("驱动 " + member.driver + " 的传动倍率不能为零。");
        checkJointName(member.driver);
      }
    }
    for (const output of outputs) {
      const member = byMember.get(output.target);
      if (!OUTPUT_TYPES.includes(output.type) || ![-1, 1].includes(output.sign) ||
          (output.type === "angle" && (!member || member.type === "linear")) ||
          (output.type === "stroke" && !["linear", "cylinder"].includes(member?.type)) ||
          (output.type === "guide" && byNode.get(output.target)?.type !== "guide") ||
          (output.ref && (output.type !== "angle" || !byMember.has(output.ref) || byMember.get(output.ref).type === "linear"))) {
        throw new Error("输出 " + output.name + " 的目标或参考无效。");
      }
      checkJointName(output.name);
    }
    return { byNode, byMember };
  }

  function solve(model) {
    const { byNode, byMember } = validate(model);
    const { nodes, members, outputs } = model;
    const poses = new Map();
    const inputs = Object.create(null);
    const lengths = new Map();
    const axialLengths = new Map();
    const corrections = new Map();
    const translations = new Map();
    const directions = new Map();
    const solvedAngles = new Map();
    const relativeAngles = new Map();
    const drivingAngles = [];
    const exportPriority = new Map();
    const travelLimits = [];
    const constraints = [];
    const used = new Set();
    const guideUsed = new Set();
    const intersections = [];
    const atZero = evaluator(Object.create(null));
    const label = id => byNode.get(id).name;
    const direction = member => minus(poses.get(member.b), poses.get(member.a));

    for (const node of nodes) {
      if (node.type === "fixed") poses.set(node.id, point(node));
    }
    for (const member of members) {
      let travel = isDrive(member)
        ? mul(constant(member.gain), jointValue(member.driver, member.type === "rotary" ? "T" : "D")) : ZERO;
      if (isDrive(member)) inputs[member.driver] = member.value * (member.type === "rotary" ? DEG : 1);
      if (member.type === "linear" || member.type === "cylinder") {
        travel = { source: travel, movement: member.id };
        translations.set(member.id, travel);
      }
      const length = ["linear", "cylinder"].includes(member.type)
        ? add(constant(member.length), travel) : constant(member.length);
      lengths.set(member.id, length);
      if (member.type === "cylinder" && member.pinOffset) {
        // B - A = L*u - e*perp(u). Intersections use the pin span, joints use u.
        const e = constant(member.pinOffset);
        axialLengths.set(member.id, length);
        lengths.set(member.id, expression("sqrt", add(square(length), square(e))));
        corrections.set(member.id, atan(e, length));
      }
      if (["rotary", "linear"].includes(member.type)) {
        const angle = add(constant(member.angle * DEG), member.type === "rotary" ? travel : ZERO);
        directions.set(member.id, angle);
      }
    }

    // Never substitute an exported barrel rotation for a pin-to-pin angle.
    const chordFrame = member => corrections.has(member.id) ? undefined : member.id;
    function memberAngle(member) {
      if (!solvedAngles.has(member.id)) {
        const span = direction(member);
        solvedAngles.set(member.id, { frame: chordFrame(member), source: atan(span.y, span.x) });
      }
      return add(solvedAngles.get(member.id), corrections.get(member.id) || ZERO);
    }

    function drivenAngle(member) {
      let angle = directions.get(member.id);
      if (member.ref) {
        const base = byMember.get(member.ref);
        if (!poses.has(base.a) || !poses.has(base.b)) return null;
        angle = add(memberAngle(base), angle);
      }
      return angle;
    }

    function choose(node, foot, height, sideAxis, ratio, sources) {
      const projected = atZero(ratio);
      const delta = scale(sideAxis, height);
      const a = plus(foot, delta);
      const b = minus(foot, delta);
      const distance = candidate => Math.hypot(atZero(candidate.x) - node.x, atZero(candidate.y) - node.y);
      if (!Number.isFinite(projected) || Math.abs(projected) > 1 + 1e-12 ||
          !Number.isFinite(distance(a)) || !Number.isFinite(distance(b))) {
        throw new Error("零位节点 " + node.name + " 在 " + sources + " 上没有有效交点。请检查长度和零位几何。");
      }
      const side = node.side || (distance(a) <= distance(b) ? 1 : -1);
      intersections.push({ node, ratio, side, sources });
      poses.set(node.id, side === 1 ? a : b);
      return constant(side);
    }

    function saveIntersectionAngle(circle, node, angle) {
      if (circle.member.a === node.id) angle = add(angle, constant(Math.PI));
      const frame = { frame: chordFrame(circle.member), source: angle };
      solvedAngles.set(circle.member.id, frame);
      return frame;
    }

    function recordTravel(cylinder, minSpan, maxSpan) {
      const endpoints = [minSpan, maxSpan].map(span =>
        (Math.sqrt(Math.max(0, span ** 2 - (cylinder.pinOffset || 0) ** 2)) - cylinder.length) / cylinder.gain);
      travelLimits.push({ driver: cylinder.driver, endpoints: endpoints.sort((a, b) => a - b) });
    }

    function intersect(node, first, second) {
      const origin = poses.get(first.center);
      const r = lengths.get(first.member.id);
      if (node.type === "guide") {
        const unit = axis(constant(node.axis * DEG));
        const initial = point(node);
        const normal = perpendicular(unit);
        const span = minus(origin, initial);
        const gap = dot(span, normal);
        if (first.member.type === "cylinder" && isConstant(gap))
          recordTravel(first.member, Math.abs(gap.value), Infinity);
        const ratio = div(gap, r);
        const foot = plus(initial, scale(unit, dot(span, unit)));
        const height = mul(r, sin(acos(ratio)));
        const side = choose(node, foot, height, unit, ratio, first.member.name + " 与导轨");
        const angle = add(constant(node.axis * DEG), atan(mul(constant(-1), ratio), mul(side, sin(acos(ratio)))));
        saveIntersectionAngle(first, node, angle);
        guideUsed.add(node.id);
        used.add(first.member.id);
        return true;
      }
      const span = minus(poses.get(second.center), origin);
      const spanX = atZero(span.x);
      const spanY = atZero(span.y);
      if (Math.hypot(spanX, spanY) <= 1e-9) return false;
      const s = lengths.get(second.member.id);
      const phi = atan(span.y, span.x);
      const unit = axis(phi);
      const distanceSquared = normSquared(span);
      const distance = expression("sqrt", distanceSquared);
      if (isConstant(distance)) {
        const cylinder = first.member.type === "cylinder" && isConstant(s) ? first.member
          : second.member.type === "cylinder" && isConstant(r) ? second.member : null;
        if (cylinder) {
          const fixedRadius = cylinder === first.member ? s.value : r.value;
          recordTravel(cylinder, Math.abs(distance.value - fixedRadius), distance.value + fixedRadius);
        }
        // Preserve the RPRR dependency pattern: solve the actuator angle, then the local joint angle.
        if (cylinder === first.member) {
          const primary = outputs.find(output => output.type === "angle" && output.target === first.member.id && !output.ref);
          const local = outputs.find(output => output.type === "angle" &&
            output.target === second.member.id && output.ref === first.member.id);
          if (primary && local) {
            exportPriority.set(primary.id, 0);
            exportPriority.set(local.id, 1);
          }
        }
      }
      const ratio = div(add(sub(distanceSquared, square(s)), square(r)), mul(constant(2), mul(distance, r)));
      const pivotAngle = acos(ratio);
      const foot = plus(origin, scale(unit, mul(r, ratio)));
      const side = choose(node, foot, mul(r, sin(pivotAngle)), perpendicular(unit), ratio,
        first.member.name + " 与 " + second.member.name);
      const firstFrame = saveIntersectionAngle(first, node, add(phi, mul(side, pivotAngle)));
      const firstBaseline = first.member.a === node.id ? add(phi, constant(Math.PI)) : phi;
      const fromBaseline = isConstant(firstBaseline)
        ? { frame: firstFrame.frame, source: sub(firstFrame.source, firstBaseline) }
        : sub(firstFrame, firstBaseline);
      const pivot = { source: pivotAngle, alternative: mul(side, fromBaseline) };
      const sine = sin(pivot);
      const projection = div(add(sub(square(s), distanceSquared), square(r)), mul(constant(2), r));
      const relative = add(mul(side, triangleAngle(mul(distance, sine), projection)),
        sub(corrections.get(second.member.id) || ZERO, corrections.get(first.member.id) || ZERO));
      relativeAngles.set(first.member.id + ":" + second.member.id, relative);
      relativeAngles.set(second.member.id + ":" + first.member.id, mul(constant(-1), relative));

      const counterRatio = div(add(sub(distanceSquared, square(r)), square(s)), mul(constant(2), mul(distance, s)));
      const counterAngle = acos(counterRatio);
      const secondFrame = saveIntersectionAngle(second, node, sub(add(phi, constant(Math.PI)), mul(side, counterAngle)));
      // Use the fixed pivot when possible so the next loop can rebuild this point from a short angular reference.
      const anchor = byNode.get(second.center).type === "fixed" ? second : first;
      const frame = anchor === second ? secondFrame : firstFrame;
      const oriented = scale(axis(frame), mul(constant(anchor.member.a === node.id ? -1 : 1), lengths.get(anchor.member.id)));
      poses.set(node.id, plus(poses.get(anchor.center), oriented));
      intersections.at(-1).span = span;
      used.add(first.member.id);
      used.add(second.member.id);
      return true;
    }

    const thirdPins = new Map();
    for (const m of members.filter(m => m.third)) {
      if (thirdPins.has(m.third)) throw new Error("第三铰点只能由一根刚性杆确定。");
      thirdPins.set(m.third, m);
    }
    let progressed;
    do {
      progressed = false;
      for (const member of members) {
        if (!directions.has(member.id) || poses.has(member.a) === poses.has(member.b)) continue;
        const angle = drivenAngle(member);
        if (!angle) continue;
        const shift = scale(axis(angle), lengths.get(member.id));
        if (poses.has(member.a)) poses.set(member.b, plus(poses.get(member.a), shift));
        else poses.set(member.a, minus(poses.get(member.b), shift));
        if (member.type === "rotary") {
          solvedAngles.set(member.id, { frame: member.id, source: angle });
          drivingAngles.push({ from: member.ref || "", to: member.id,
            value: mul(constant(member.gain), jointValue(member.driver, "T")) });
        }
        used.add(member.id);
        progressed = true;
      }
      for (const node of nodes) {
        if (poses.has(node.id)) continue;
        // A ternary link carries the third pin in its own rigid coordinate frame.
        const link = thirdPins.get(node.id);
        if (link) {
          if (!poses.has(link.a) || !poses.has(link.b)) continue;
          const a = byNode.get(link.a), b = byNode.get(link.b);
          const angle = Math.atan2(node.y - a.y, node.x - a.x) - Math.atan2(b.y - a.y, b.x - a.x);
          const radius = Math.hypot(node.x - a.x, node.y - a.y);
          if (Math.min(radius, Math.hypot(node.x - b.x, node.y - b.y)) <= .05)
            throw new Error(link.name + " 的第三铰点与端点过近。");
          poses.set(node.id, plus(poses.get(link.a), scale(axis(add(memberAngle(link), constant(angle))), constant(radius))));
          progressed = true;
          continue;
        }
        const circles = [];
        for (const member of members) {
          if (directions.has(member.id)) continue;
          const center = member.a === node.id ? member.b : member.b === node.id ? member.a : null;
          if (poses.has(center)) circles.push({ center, member });
        }
        if (node.type === "guide" && circles.length > 0) {
          intersect(node, circles[0]);
        } else {
          let located = false;
          for (let i = 0; i < circles.length && !located; i++) {
            for (let j = i + 1; j < circles.length && !located; j++) {
              located = intersect(node, circles[i], circles[j]);
            }
          }
          if (!located) continue;
        }
        progressed = true;
      }
    } while (progressed);

    const unresolved = nodes.filter(node => !poses.has(node.id));
    if (unresolved.length) {
      throw new Error("无法构造节点 " + unresolved.map(node => node.name).join("、") +
        "。请补充固定点、驱动、导轨或独立长度约束。节点已完全约束时，拓扑可能需要通用闭环求解。");
    }

    for (const member of members) {
      const length = lengths.get(member.id);
      if (member.type === "cylinder") {
        constraints.push({
          terms: [axialLengths.get(member.id) || length],
          check: ([value]) => value > 0,
          message: member.name + " 的缸长必须大于零。"
        });
      }
      if (used.has(member.id)) continue;
      const actual = direction(member);
      if (directions.has(member.id)) {
        const residual = minus(actual, scale(axis(drivenAngle(member)), length));
        constraints.push({
          terms: [residual.x, residual.y],
          check: ([x, y]) => Math.hypot(x, y) <= 1e-6,
          message: member.name + " 的驱动方向或位移与闭环约束不相容。",
          closure: true
        });
      } else {
        constraints.push({
          terms: [actual.x, actual.y, length],
          check: ([x, y, expected]) => Math.abs(Math.hypot(x, y) - expected) <= 1e-6,
          message: member.name + " 的端点距离与指定长度不一致。",
          closure: true
        });
      }
    }
    for (const node of nodes) {
      if (node.type !== "guide" || guideUsed.has(node.id)) continue;
      const normal = perpendicular(axis(constant(node.axis * DEG)));
      constraints.push({
        terms: [dot(minus(poses.get(node.id), point(node)), normal)],
        check: ([value]) => Math.abs(value) <= 1e-6,
        message: node.name + " 脱离指定导轨。",
        closure: true
      });
    }

    function sample(evaluate) {
      const positions = Object.create(null);
      const problems = [];
      const warnings = [];
      for (const { node, ratio, sources, span } of intersections) {
        const value = evaluate(ratio);
        if (span && Math.hypot(evaluate(span.x), evaluate(span.y)) <= 1e-9) {
          problems.push(node.name + " 的两个圆心重合。");
        } else if (!Number.isFinite(value) || Math.abs(value) > 1 + 1e-12) {
          problems.push(node.name + " 在 " + sources + " 上无交点。");
        } else if (Math.abs(value) >= 1 - 1e-9) {
          warnings.push(node.name + " 位于切点附近，两条装配分支汇合。");
        }
      }
      for (const check of constraints) {
        const values = check.terms.map(evaluate);
        if (values.every(Number.isFinite) && !check.check(values)) problems.push(check.message);
      }
      for (const [id, position] of poses) {
        const x = evaluate(position.x);
        const y = evaluate(position.y);
        if (Number.isFinite(x) && Number.isFinite(y)) positions[id] = { x, y };
        else if (!problems.length) problems.push(label(id) + " 的坐标无法计算。");
      }
      return { positions, problems, warnings };
    }

    const reference = sample(atZero);
    if (reference.problems.length) throw new Error("零位不可装配。" + reference.problems.join(" "));
    const evaluate = evaluator(inputs);
    const current = sample(evaluate);
    const entries = outputs.map(output => {
      try {
        const member = byMember.get(output.target);
        let term;
        let rotation;
        let translation;
        let requiresWrap = false;
        const rotational = output.type === "angle";
        if (rotational) {
          const target = direction(member);
          const parent = output.ref ? direction(byMember.get(output.ref)) : vector(ONE, ZERO);
          const norm = (span, evaluateTerm) => Math.hypot(evaluateTerm(span.x), evaluateTerm(span.y));
          if (norm(target, atZero) <= 1e-9 || norm(parent, atZero) <= 1e-9) {
            throw new Error("零位杆件方向无定义。");
          }
          const absolute = memberAngle(member);
          const relative = output.ref
            ? relativeAngles.get(output.ref + ":" + output.target) || sub(absolute, memberAngle(byMember.get(output.ref)))
            : absolute;
          const delta = zeroed(relative, atZero);
          term = principalAngle(delta);
          requiresWrap = term !== delta;
          rotation = { from: output.ref || "", to: output.target };
          if (norm(target, evaluate) <= 1e-9 || norm(parent, evaluate) <= 1e-9) {
            current.problems.push(output.name + " 的当前杆件方向无定义。");
          }
        } else if (output.type === "stroke") {
          term = translations.get(member.id);
          translation = member.id;
        } else {
          const node = byNode.get(output.target);
          const position = dot(minus(poses.get(node.id), point(node)), axis(constant(node.axis * DEG)));
          term = sub(position, constant(atZero(position)));
        }
        term = mul(constant(output.sign), term);
        return {
          id: output.id, name: output.name, unit: rotational ? "rad" : "mm", term, rotation, translation, requiresWrap,
          sign: output.sign, priority: translation ? -1 : exportPriority.get(output.id) ?? 2, value: evaluate(term)
        };
      } catch (error) {
        return { id: output.id, name: output.name, error: error.message };
      }
    });

    const conditional = constraints.some(check => check.closure && check.terms.some(term => !isConstant(term)));
    const branches = Object.fromEntries(intersections.map(({ node, side }) => [node.id, side]));
    const sampleDrives = values => sample(evaluator(values));
    return { reference, current, formulas: exportFormulas(entries, drivingAngles, atZero), conditional, branches, travelLimits, sampleDrives };
  }

  const api = { solve, validate, isDrive, DEG, formulaFunctions };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else root.Kinematics = api;
})(globalThis);
