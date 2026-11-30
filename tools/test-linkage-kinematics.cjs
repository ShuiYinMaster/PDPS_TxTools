"use strict";

const assert = require("node:assert/strict");
const { bindingChecklist, compile, xgunReferencePlan } = require("../LinkageKinematics/Plan");

const sketch = {
  requirePhysicalBindings: true,
  xgun: { stroke: 100, opening: 185, wear: 10 },
  nodes: [
    { id: "N1", name: "O", type: "fixed" },
    { id: "N2", name: "C", type: "free" },
    { id: "N3", name: "A", type: "fixed" }
  ].map(node => ({ x: 0, y: 0, axis: 0, side: 0, ...node })),
  members: [
    { id: "L4", name: "气缸", a: "N3", b: "N2", type: "cylinder", driver: "j1", gain: 100 / 185 },
    { id: "L5", name: "动臂", a: "N1", b: "N2", type: "rigid" }
  ].map(member => ({ length: 1, angle: 0, value: 0, gain: 1, low: -185, high: 10, ref: "", ...member }))
};

const frames = {
  "point:N1": { point: [220, 0, 1] },
  "point:N2": { point: [184, 185, 9] },
  "point:N3": { point: [0, 0, 4], normal: [0, 0, 1] },
  plane: { point: [0, 0, 30], x: [1, 0, 0], y: [0, 1, 0], normal: [0, 0, 1] }
};
const worldPlan = compile(sketch, frames, true);
assert.ok(worldPlan.plan.joints.every(joint => joint.pivot[2] === 4));
assert.ok(worldPlan.plan.joints.filter(joint => joint.type === "R").every(({ axis }) =>
  axis[0] === 0 && axis[1] === 0 && axis[2] === -1));

const reversed = structuredClone(frames);
reversed.plane.normal[2] = -1;
reversed.plane.y[1] = -1;
assert.equal(JSON.stringify(compile(sketch, reversed, true).plan), JSON.stringify(worldPlan.plan));

delete reversed.plane;
assert.equal(JSON.stringify(compile(sketch, reversed, true).plan), JSON.stringify(worldPlan.plan));
assert.deepEqual(frames["point:N2"].point, [184, 185, 9]);

const drawing = xgunReferencePlan(sketch, worldPlan.result.reference.positions);
assert.deepEqual([drawing.links.length, drawing.joints.length, drawing.formulas.length], [7, 6, 5]);
assert.equal(drawing.joints.find(joint => joint.name === "coup_output_j1").parent, "coupler_link");
assert.equal(drawing.formulas.find(row => row.name === "j2").formula, "((D(j1)>=0)*(D(j1)/2))");
assert.deepEqual(drawing.joints.find(joint => joint.name === "j1").limits, [-185, 10]);
assert.equal(bindingChecklist(sketch).find(task => task.key === "barrel:L4").tone, "barrel");
assert.equal(bindingChecklist(sketch).find(task => task.key === "body:L4").tone, "rod");

for (const j1 of [-185, -90, 0, 10]) {
  const result = worldPlan.result.sampleDrives({ j1 });
  assert.deepEqual(result.problems, []);
  const { N1: o, N2: c, N3: a } = result.positions;
  const stroke = Math.hypot(c.x - a.x, c.y - a.y) - worldPlan.lengths.L4;
  assert.ok(Math.abs(stroke - j1 * 100 / 185) < 1e-8);
  assert.ok(Math.abs(Math.hypot(c.x - o.x, c.y - o.y) - worldPlan.lengths.L5) < 1e-8);
}
console.log("LinkageKinematics X-gun plane, full structure preview and opening/stroke relation verified.");
