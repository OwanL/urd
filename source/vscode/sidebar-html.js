'use strict';

const { randomBytes } = require('node:crypto');
const { parseLoopbackOrigin } = require('./launcher.js');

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
  .setup { max-width: 360px; margin: 0 auto; padding: 32px 20px; }
  .setup p { line-height: 1.5; }
  .setup output { float: right; color: var(--vscode-descriptionForeground); font-variant-numeric: tabular-nums; }
  progress { display: block; width: 100%; height: 3px; margin: 0 0 12px; appearance: none; }
  progress::-webkit-progress-bar { background: var(--vscode-widget-border, #8884); }
  progress::-webkit-progress-value { background: var(--vscode-progressBar-background); }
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

function setupHtml(phase, percent, failure) {
  if (failure || phase === 'cancelled') {
    const message = failure ? `<p role="alert" class="error">${escapeHtml(failure)}</p>` : '<p>Installation cancelled.</p>';
    return webviewHtml(`<main class="setup">${message}<a href="command:urd.open">Try again</a></main>`);
  }
  if (phase === 'handoff')
    return webviewHtml('<main class="setup"><p>Waiting for VS Code to open Urd…</p><a href="command:urd.open">Start Urd now</a></main>');
  if (phase === 'starting' || phase === 'checking')
    return webviewHtml(`<main class="setup"><p role="status">${phase === 'starting' ? 'Starting Urd…' : 'Opening Urd…'}</p></main>`);

  const cancel = '<a href="command:urd.cancelInstall">Cancel</a>';
  if (phase === 'waiting' || phase === 'extracting') {
    const label = phase === 'waiting' ? 'Waiting for installation in another window…' : 'Installing Urd…';
    return webviewHtml(`<main class="setup"><p role="status">${label}</p>${cancel}</main>`);
  }
  // Update the meter in place so a download never steals focus from Cancel. The
  // embedded chat is a different document with no script permission or bridge.
  const nonce = randomBytes(16).toString('hex');
  const progress = `<progress aria-label="Download" max="100" value="${percent}"></progress>
<script nonce="${nonce}">
  window.addEventListener('message', ({ data }) => {
    if (!Number.isInteger(data) || data < 0 || data > 100) return;
    document.querySelector('progress').value = data;
    document.querySelector('output').value = data + '%';
  });
</script>`;
  return webviewHtml(`<main class="setup"><p><output>${percent}%</output>Downloading Urd…</p>${progress}${cancel}</main>`, null, nonce);
}

module.exports = { setupHtml, welcomeHtml, selectedHtml, pendingHtml, failureHtml, embeddedHtml };
