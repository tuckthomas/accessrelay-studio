// Test data comes from the implementation under test. Never execute a file from an installed package.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');

module.exports = function gameFixture(home) {
  const file = process.env.ACCESSRELAY_GAME_FIXTURE;
  assert(file && path.isAbsolute(file), 'Set ACCESSRELAY_GAME_FIXTURE to the absolute path of the add-on test JSON.');
  const { gameId, profile, expected } = JSON.parse(fs.readFileSync(file, 'utf8'));
  assert(/^[a-z0-9][a-z0-9-]{0,59}$/.test(gameId));
  const descriptor = home.gamePlugins.find(item => item.id === gameId);
  assert(descriptor && !home.controller.gamePackErrors.length, 'Missing or damaged test add-on');
  const trainer = home.controller.trainerPacks.find(pack => pack.manifest.gameId === gameId && pack.manifest.version === descriptor.version);
  assert(trainer && trainer.manifest.id === descriptor.packageId, 'The active trainer and runtime disagree');
  return {
    gameId,
    profile: name => ({ ...profile, id: randomUUID(), name }),
    check(actual) {
      assert(Object.keys(expected).length, 'Provide expected values for the saved profile.');
      for (const [field, value] of Object.entries(expected)) assert.deepEqual(actual[field], value, field);
    }
  };
};
