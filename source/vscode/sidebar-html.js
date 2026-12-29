'use strict';

const { randomBytes } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { parseLoopbackOrigin } = require('./launcher.js');

// Inline the packaged mark without granting the webview file access.
const raven = readFileSync(require.resolve('./icon.svg'), 'utf8');

function escapeHtml(value) {
  return String(value).replace(/[&<>"']/g, character => ({
    '&': '&amp;',
    '<': '&lt;',
    '>': '&gt;',
    '"': '&quot;',
    "'": '&#39;',
  })[character]);
}

function webviewHtml(content, frameOrigin, nonce) {
  const scriptSource = nonce ? `'nonce-${nonce}'` : "'none'";
  const frameSource = frameOrigin ? `; frame-src ${frameOrigin}` : '';
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src ${scriptSource}; style-src 'unsafe-inline'; object-src 'none'; base-uri 'none'; form-action 'none'${frameSource}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>Urd</title>
<style>
  :root { color-scheme: light dark; }
  * { box-sizing: border-box; }
  html, body { width: 100%; height: 100%; margin: 0; }
  body { padding: 0; font-family: var(--vscode-font-family); color: var(--vscode-foreground); }
  body.embedded { overflow: hidden; }
  main { padding: 12px; }
  p { margin: 0 0 12px; }
  a { display: inline-block; margin: 0 8px 8px 0; color: var(--vscode-textLink-foreground); }
  @media (forced-colors: none) {
    :is(a, summary):focus-visible { outline: none; text-decoration: underline 2px; text-underline-offset: 3px; }
  }
  code { display: block; overflow-wrap: anywhere; color: var(--vscode-descriptionForeground); }
  .error { color: var(--vscode-errorForeground); overflow-wrap: anywhere; }
  .setup {
    display: grid;
    align-content: center;
    justify-items: center;
    grid-template-columns: 100%;
    grid-template-rows: auto auto minmax(1.5em, auto);
    gap: 12px;
    min-height: 100%;
    max-width: 360px;
    margin: auto;
    padding: 16px min(6%, 20px);
    text-align: center;
    overflow-wrap: anywhere;
  }
  .setup svg { display: block; width: 24px; height: 24px; color: var(--vscode-descriptionForeground); }
  .setup p, .setup a { margin: 0; line-height: 1.5; }
  .meter { display: flex; align-items: center; gap: 9px; width: min(100%, 220px); }
  .meter output {
    min-width: calc(3ch + 1em);
    text-align: left;
    color: var(--vscode-descriptionForeground);
    font-size: 0.92em;
    font-variant-numeric: tabular-nums;
  }
  progress { flex: 1; min-width: 0; height: 4px; border: 0; appearance: none; }
  progress::-webkit-progress-bar { background: #8884; }
  progress::-webkit-progress-value { background: var(--vscode-charts-blue, var(--vscode-progressBar-background)); }
  iframe { display: block; width: 100%; height: 100%; border: 0; }
</style>
</head>
<body${frameOrigin ? ' class="embedded"' : ''}>${content}</body>
</html>`;
}

function welcomeHtml(executable) {
  return webviewHtml(`<main><p><a href="command:urd.chooseCopy">Choose Urd Copy</a></p><p>Select the folder containing ${escapeHtml(executable)}.</p><details><summary>Set up Urd</summary><p>Extract your Urd archive, then choose that folder.</p></details></main>`);
}

function selectedHtml(root) {
  return webviewHtml(`<main><p><a href="command:urd.open">Open Urd</a></p><code title="${escapeHtml(root)}">${escapeHtml(root)}</code><p><a href="command:urd.chooseCopy">Change Urd Copy</a></p></main>`);
}

function pendingHtml(root) {
  return webviewHtml(`<main><p>Opening Urd…</p><code>${escapeHtml(root)}</code></main>`);
}

function failureHtml(root, message) {
  return webviewHtml(`<main><p class="error">${escapeHtml(message)}</p><p><a href="command:urd.open">Retry Open Urd</a></p><p><a href="command:urd.chooseCopy">Change Urd Copy</a></p><code>${escapeHtml(root)}</code></main>`);
}

function embeddedHtml(origin) {
  const verifiedOrigin = parseLoopbackOrigin(origin);
  const iframe = `<iframe title="Urd workspace" src="${verifiedOrigin}" sandbox="allow-scripts allow-same-origin allow-forms allow-downloads allow-popups" allow="clipboard-write" referrerpolicy="no-referrer"></iframe>`;
  return webviewHtml(iframe, verifiedOrigin);
}

function setupPage(content, nonce) {
  return webviewHtml(`<main class="setup"><span aria-hidden="true">${raven}</span>${content}</main>`, null, nonce);
}

function setupHtml(phase, percent, failure, canConnect = false) {
  if (failure || phase === 'cancelled') {
    const message = failure ? `<p role="alert" class="error">${escapeHtml(failure)}</p>` : '<p>Installation cancelled.</p>';
    const connect = canConnect ? '<a href="command:urd.connectRunning">Connect to running Urd…</a>' : '';
    return setupPage(`${message}<a href="command:urd.open">Try again</a>${connect}`);
  }
  if (phase === 'handoff')
    return setupPage('<p>Waiting for VS Code to open Urd…</p><a href="command:urd.open">Start Urd now</a>');

  const label = {
    checking: 'Opening Urd…',
    waiting: 'Waiting for installation in another window…',
    downloading: 'Downloading Urd…',
    extracting: 'Installing Urd…',
    starting: 'Starting Urd…',
  }[phase];
  const status = `<p id="status" role="status">${label}</p>`;
  if (phase !== 'downloading') return setupPage(status);

  // Only the download page needs a script to update progress in place.
  const nonce = randomBytes(16).toString('hex');
  return setupPage(`${status}
<div class="meter">
  <progress aria-labelledby="status" max="100" value="${percent}"></progress>
  <output aria-hidden="true">${percent}%</output>
</div>
<script nonce="${nonce}">
  window.addEventListener('message', ({ data }) => {
    if (!Number.isInteger(data) || data < 0 || data > 100) return;
    document.querySelector('progress').value = data;
    document.querySelector('output').value = data + '%';
  });
</script>`, nonce);
}

module.exports = { setupHtml, welcomeHtml, selectedHtml, pendingHtml, failureHtml, embeddedHtml };
