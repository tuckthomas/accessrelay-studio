import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

const read = file => {
  const data = readFileSync(new URL(`../Model/${file}`, import.meta.url));
  return JSON.parse(data.subarray(20, 20 + data.readUInt32LE(12)));
};

for (const file of ["XboxOne.glb", "EliteSeries2Articulated.glb", "DualShock4.glb", "SwitchPro.glb"])
  test(`${file} moves every part of a stick together`, () => {
    const { nodes, meshes, accessors } = read(file);
    const children = new Set(nodes.flatMap(node => node.children ?? []));
    for (const stick of ["LeftStick", "RightStick"]) {
      const { translation: [x, y], children: parts } = nodes.find(node => node.name === stick);
      assert.ok(parts.length, `${stick} has no parts.`);
      const left = nodes.filter((node, index) => {
        if (node.mesh === undefined || children.has(index)) return false;
        const [dx, dy] = node.translation ?? [0, 0];
        return meshes[node.mesh].primitives.every(({ attributes }) => {
          const { min, max } = accessors[attributes.POSITION];
          return Math.abs((min[0] + max[0]) / 2 + dx - x) < .05 && Math.abs((min[1] + max[1]) / 2 + dy - y) < .05
            && max[0] - min[0] < .35;
        });
      });
      assert.deepEqual(left.map(node => node.name), [], `These parts stay still when ${stick} moves.`);
    }
  });
