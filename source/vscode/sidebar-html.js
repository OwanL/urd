'use strict';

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

function webviewHtml(content, frameOrigin) {
  const frameSource = frameOrigin ? `; frame-src ${frameOrigin}` : '';
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; object-src 'none'; base-uri 'none'; form-action 'none'${frameSource}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>Urd</title>
<style>
  :root { color-scheme: light dark; }
  * { box-sizing: border-box; }
  html, body { width: 100%; height: 100%; margin: 0; }
  body { font-family: var(--vscode-font-family); color: var(--vscode-foreground); }
  body.embedded { overflow: hidden; }
  main { padding: 12px; }
  p { margin: 0 0 12px; }
  a { display: inline-block; margin: 0 8px 8px 0; color: var(--vscode-textLink-foreground); }
  @media (forced-colors: none) {
    :is(a, summary):focus-visible { outline: none; text-decoration: underline 2px; text-underline-offset: 3px; }
  }
  code { display: block; overflow-wrap: anywhere; color: var(--vscode-descriptionForeground); }
  .error { color: var(--vscode-errorForeground); }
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

module.exports = { welcomeHtml, selectedHtml, pendingHtml, failureHtml, embeddedHtml };
