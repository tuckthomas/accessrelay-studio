import assert from "node:assert/strict";
import test from "node:test";
import {
  AnimationClip, BufferGeometry, InterleavedBuffer, Material,
  MathUtils, Object3D, Skeleton, Texture
} from "three";

test("viewer object and buffer IDs use Web Crypto and retain UUID v4 formatting", t => {
  t.mock.method(Math, "random", () => assert.fail("UUID generation used Math.random"));
  const random = t.mock.method(globalThis.crypto, "getRandomValues");

  const texture = new Texture();
  const buffer = new InterleavedBuffer(new Float32Array(3), 3);
  const ids = [
    texture.source.uuid, texture.uuid, new Object3D().uuid, new BufferGeometry().uuid,
    buffer.uuid, buffer.toJSON({}).buffer, new Material().uuid,
    new Skeleton().uuid, new AnimationClip("test", 1, []).uuid
  ];
  for (const id of ids) {
    assert.match(id, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  }
  assert.equal(new Set(ids).size, ids.length);
  assert.equal(random.mock.callCount(), ids.length);
});

test("UUID generation propagates Web Crypto failures", t => {
  const unavailable = new Error("Web Crypto unavailable");
  t.mock.method(globalThis.crypto, "getRandomValues", () => { throw unavailable; });
  assert.throws(() => MathUtils.generateUUID(), unavailable);
});
