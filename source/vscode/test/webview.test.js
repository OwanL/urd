'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const {
  welcomeHtml,
  selectedHtml,
  pendingHtml,
  failureHtml,
  setupHtml,
  embeddedHtml,
} = require('../sidebar-html.js');

test('embedding has an exact-origin CSP and a minimal sandbox without a message bridge', () => {
  const origin = 'http://127.0.0.1:45678';
  const html = embeddedHtml(origin);
  assert.match(html, /default-src 'none'/);
  assert.match(html, /script-src 'none'/);
  assert.match(html, new RegExp(`frame-src ${origin.replace(/[.]/g, '\\.')}`));
  assert.match(html, /src="http:\/\/127\.0\.0\.1:45678"/);
  assert.match(html, /sandbox="allow-scripts allow-same-origin allow-forms allow-downloads allow-popups"/);
  assert.match(html, /referrerpolicy="no-referrer"/);
  assert.doesNotMatch(html, /allow-top-navigation|allow-modals|allow-popups-to-escape-sandbox/);
  assert.doesNotMatch(html, /acquireVsCodeApi|postMessage|onDidReceiveMessage/);
  assert.doesNotMatch(html, /frame-src[^;]*\*/);
});

test('non-embedded states have no frame permission and expose keyboard commands', () => {
  const welcome = welcomeHtml('Start.exe');
  assert.doesNotMatch(welcome, /frame-src|<iframe/);
  assert.match(welcome, /href="command:urd.chooseCopy"/);
  assert.match(welcome, /Start\.exe/);
  assert.match(selectedHtml('C:\\Urd'), /href="command:urd.open"/);
  assert.match(selectedHtml('C:\\Urd'), /Change Urd Copy/);
  assert.match(pendingHtml('C:\\Urd'), /Opening Urd/);
  assert.match(failureHtml('C:\\Urd', 'failed'), /Retry Open Urd/);
  assert.match(failureHtml('C:\\Urd', 'failed'), /Change Urd Copy/);
});

test('automatic setup shows the raven and status without actions, scripts only for progress', () => {
  for (const phase of ['checking', 'waiting', 'downloading', 'extracting', 'starting']) {
    const html = setupHtml(phase, 42);
    assert.match(html, /<svg /);
    assert.match(html, /role="status"/);
    assert.doesNotMatch(html, /<a |<button|Cancel|<iframe/);
    if (phase === 'downloading') {
      const nonce = html.match(/script-src 'nonce-([a-f0-9]+)'/)[1];
      assert.ok(html.includes(`<script nonce="${nonce}">`));
    } else {
      assert.doesNotMatch(html, /<script|<progress/);
    }
  }
});

test('paths and errors cannot inject webview content', () => {
  const html = failureHtml('C:\\<img src=x>', '<script>alert("x")</script>');
  assert.doesNotMatch(html, /<img src=x|<script>alert/);
  assert.match(html, /&lt;script&gt;/);
  assert.match(html, /&lt;img src=x&gt;/);
  assert.throws(() => embeddedHtml('https://example.com'), /invalid address/);
});
