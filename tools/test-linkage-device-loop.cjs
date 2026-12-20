"use strict";

const assert = require("node:assert/strict");
const Kinematics = require("../LinkageKinematics/Solver.js");

global.Kinematics = Kinematics;
global.isDrive = Kinematics.isDrive;
global.distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
global.memberColors = Array.from({ length: 12 }, (_, i) => "#" + i);
const DeviceSketch = require("../LinkageKinematics/DeviceSketch.js");
const DEG = Math.PI / 180;

// Planar parallelogram four-bar: ground -> crank (j2, drive) -> coupler (j3)
// and ground -> rocker (j5) closing the loop on the shared rocker link.
function deviceSnapshot() {
  const axis = (x, y) => [x, y, 0, x, y, 10];
  const joints = [
    { id: "j0", name: "j0", type: "Revolute", parent: "base", child: "ground",
      drive: false, enabled: false, formula: "0", value: 0, low: -Math.PI, high: Math.PI, axis: axis(-40, 0) },
    { id: "j1", name: "j1", type: "Revolute", parent: "ground", child: "crank",
      drive: true, enabled: true, formula: "驱动", value: 0, low: -Math.PI, high: Math.PI, axis: axis(0, 0) },
    { id: "j2", name: "j2", type: "Revolute", parent: "crank", child: "coupler",
      drive: true, enabled: false, formula: "驱动", value: 0, low: -6, high: 6, axis: axis(20, 60) },
    { id: "j3", name: "j3", type: "Revolute", parent: "coupler", child: "rocker",
      drive: true, enabled: false, formula: "驱动", value: 0, low: -6, high: 6, axis: axis(120, 60) },
    { id: "j4", name: "j4", type: "Revolute", parent: "ground", child: "rocker",
      drive: true, enabled: false, formula: "驱动", value: 0, low: -6, high: 6, axis: axis(100, 0) },
    { id: "j5", name: "j5", type: "Revolute", parent: "rocker", child: "pointer",
      drive: false, enabled: false, formula: "(T(j1))", value: 0, low: -Math.PI, high: Math.PI, axis: axis(130, 60) }
  ];
  const links = [
    { id: "base", name: "Base" }, { id: "ground", name: "ground" }, { id: "crank", name: "crank" },
    { id: "coupler", name: "coupler" }, { id: "rocker", name: "rocker" }, { id: "pointer", name: "pointer" }
  ];
  return { links, joints };
}

const sketch = DeviceSketch.convert(deviceSnapshot());
assert.equal(sketch.nodes.length, 7);
assert.equal(sketch.members.length, 7);
assert.deepEqual(sketch.members.filter(Kinematics.isDrive).map(member => member.driver), ["j1"]);
assert.ok(sketch.mechanism.joints.find(joint => joint.name === "j3").child ===
  sketch.mechanism.joints.find(joint => joint.name === "j4").child, "rocker link keeps two parent joints");

const compiled = DeviceSketch.solve(sketch, {});
assert.deepEqual(compiled.result.current.problems, []);
assert.equal(compiled.spatial, true);
const nodeOf = Object.fromEntries(sketch.mechanism.joints.map(joint => [joint.name, joint.node]));
const angle = (result, name) => result.values[nodeOf[name]];
const approx = (actual, expected, label) =>
  assert.ok(Math.abs(actual - expected) < 0.05, `${label}: ${actual} != ${expected}`);

for (const value of [0, 15, 30, 45, 30, 15, 0, -15, -30, -15, 0]) {
  const result = compiled.result.sampleDrives({ j1: value * DEG });
  assert.deepEqual(result.problems, [], `j1=${value}`);
  approx(angle(result, "j2"), -value, `j2 @ ${value}`);
  approx(angle(result, "j3"), value, `j3 @ ${value}`);
  approx(angle(result, "j4"), value, `j4 @ ${value}`);
  approx(angle(result, "j5"), value, `j5 formula @ ${value}`);
  assert.ok(Object.values(result.positions).every(point => Number.isFinite(point.x) && Number.isFinite(point.y)));
}

// A large single step still closes the loop (continuation from the loaded pose).
const jump = DeviceSketch.solve(DeviceSketch.convert(deviceSnapshot()), {}).result.sampleDrives({ j1: 180 * DEG });
assert.deepEqual(jump.problems, []);
approx(Math.abs(angle(jump, "j2")), 180, "j2 @ 180");
approx(Math.abs(angle(jump, "j3")), 180, "j3 @ 180");
approx(Math.abs(angle(jump, "j4")), 180, "j4 @ 180");

// Dependent formula joints are still checked against the loaded PS value.
const broken = DeviceSketch.convert(deviceSnapshot());
broken.mechanism.joints.find(joint => joint.name === "j5").value = 1;
broken.mechanism.joints.find(joint => joint.name === "j5").formula = "(T(j1))";
assert.throws(() => DeviceSketch.solve(broken, {}), /公式初值与 PS 不一致/);

console.log("LinkageKinematics closed-loop device sketch verified.");
