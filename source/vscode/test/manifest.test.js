'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const manifest = require('../package.json');

test('manifest declares the webview sidebar, stable URI owner and UI-only runtime', () => {
  assert.equal(`${manifest.publisher}.${manifest.name}`, 'urd.urd');
  assert.equal(manifest.version, '0.1.0');
  assert.equal(manifest.main, './extension.js');
  assert.equal(manifest.icon, 'icon.png');
  assert.deepEqual(manifest.extensionKind, ['ui']);
  assert.equal(manifest.capabilities.untrustedWorkspaces.supported, false);
  assert.equal(manifest.capabilities.virtualWorkspaces.supported, false);
  assert.ok(manifest.activationEvents.includes('onUri'));
  assert.ok(manifest.activationEvents.includes('onView:urd.workspace'));
  assert.equal(manifest.contributes.views.urd[0].id, 'urd.workspace');
  assert.equal(manifest.contributes.views.urd[0].type, 'webview');
  assert.ok(manifest.contributes.commands.some(command => command.command === 'urd.open'));
  assert.ok(manifest.contributes.commands.some(command => command.command === 'urd.chooseCopy'));
});

test('package runtime allowlist contains only existing literal files', () => {
  for (const file of manifest.files) {
    assert.equal(file.includes('*'), false);
    assert.equal(fs.statSync(path.join(__dirname, '..', file)).isFile(), true);
  }
});
