'use strict';

const { embeddedHtml } = require('./sidebar-html.js');

const VIEW_ID = 'urd.workspace';

class Sidebar {
  constructor({ vscode, context, launcher, readHandoff, platform }, action) {
    this.vscode = vscode;
    this.context = context;
    this.launcher = launcher;
    this.readHandoff = readHandoff;
    this.platform = platform;
    this.action = action;
    this.origin = null;
    this.view = null;
    this.disposed = false;
  }

  resolveWebviewView(view) {
    this.view = view;
    view.webview.options = {
      enableScripts: true,
      enableCommandUris: ['urd.open', this.action],
      localResourceRoots: [],
    };
    view.onDidDispose(() => {
      if (this.view === view) this.view = null;
    });
    this.render();
  }

  render() {
    if (!this.view || this.disposed) return;
    const html = this.origin ? embeddedHtml(this.origin) : this.statusHtml();
    // Repeat handoffs must not reload a chat or discard a draft.
    if (this.view.webview.html !== html) this.view.webview.html = html;
  }

  focus() {
    return this.vscode.commands.executeCommand(`${VIEW_ID}.focus`);
  }

  dispose() {
    this.disposed = true;
    this.view = null;
  }
}

module.exports = { Sidebar, VIEW_ID };
