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
    this.commandUris = action ? ['urd.open', action] : ['urd.open'];
    this.origin = null;
    this.view = null;
    this.disposed = false;
  }

  resolveWebviewView(view) {
    this.view = view;
    view.webview.options = {
      enableScripts: true,
      enableCommandUris: this.commandUris,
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

  async chooseFolder(executable, openLabel, title = `Choose the local folder containing ${executable}`) {
    const selected = await this.vscode.window.showOpenDialog({
      canSelectFolders: true,
      canSelectFiles: false,
      canSelectMany: false,
      openLabel,
      title,
    });
    if (this.disposed || selected?.length !== 1) return;
    const [uri] = selected;
    if (uri.scheme !== 'file' || uri.authority)
      throw new Error(`Choose a local folder containing ${executable}.`);
    return uri.fsPath;
  }

  dispose() {
    this.disposed = true;
    this.view = null;
  }
}

module.exports = { Sidebar, VIEW_ID };
