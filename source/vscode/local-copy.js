'use strict';

const { errorMessage } = require('./launcher.js');
const { Sidebar } = require('./sidebar.js');
const { welcomeHtml, selectedHtml, pendingHtml, failureHtml } = require('./sidebar-html.js');

const COPY_ROOT_KEY = 'urd.copyRoot';

class LocalCopy extends Sidebar {
  constructor(options, executable) {
    super(options, 'urd.chooseCopy');
    this.executable = executable;
    this.root = this.context.globalState.get(COPY_ROOT_KEY) || null;
    this.failure = null;
    this.pending = null;
    this.choosing = false;
    this.handoffPending = false;
  }

  statusHtml() {
    return this.pending ? pendingHtml(this.pending.root)
      : this.failure ? failureHtml(this.root, this.failure)
      : this.root ? selectedHtml(this.root) : welcomeHtml(this.executable);
  }

  async chooseCopy() {
    if (this.pending || this.choosing || this.handoffPending || this.disposed) return;
    this.choosing = true;
    try {
      await this.focus();
      const selected = await this.vscode.window.showOpenDialog({
        canSelectFolders: true,
        canSelectFiles: false,
        canSelectMany: false,
        openLabel: 'Choose Urd Copy',
        title: `Choose the local folder containing ${this.executable}`,
      });
      if (!selected || selected.length !== 1 || this.disposed) return;
      if (this.pending)
        throw new Error('Urd is opening a copy. Try choosing again when it finishes.');
      const uri = selected[0];
      if (uri.scheme !== 'file' || uri.authority)
        throw new Error(`Choose a local folder containing ${this.executable}.`);
      const root = await this.launcher.validateRoot(uri.fsPath);
      if (this.pending)
        throw new Error('Urd is opening a copy. Try choosing again when it finishes.');
      if (this.root !== root) {
        await this.context.globalState.update(COPY_ROOT_KEY, root);
        this.root = root;
        this.origin = null;
      }
      this.failure = null;
      this.render();
    } catch (error) {
      if (!this.disposed)
        await this.vscode.window.showErrorMessage(errorMessage(error));
    } finally {
      this.choosing = false;
    }
  }

  async openSelected() {
    if (this.choosing || this.handoffPending || this.disposed) return;
    const root = this.root;
    await this.focus();
    if (this.disposed || this.handoffPending || this.root !== root) return;
    if (!this.root) {
      await this.chooseCopy();
      if (!this.root) return;
    }
    await this.openApprovedRoot(this.root);
  }

  async openApprovedRoot(root) {
    if (this.disposed || this.handoffPending) return;
    if (this.choosing) {
      await this.vscode.window.showErrorMessage('Finish choosing a Urd copy, then try again.');
      return;
    }
    if (this.pending) {
      if (this.pending.root !== root)
        await this.vscode.window.showErrorMessage('Urd is already opening a copy. Try again when it finishes.');
      else
        await this.pending.promise;
      return;
    }

    const pending = { root, promise: null };
    this.pending = pending;
    this.failure = null;
    if (this.root !== root) this.origin = null;
    this.render();
    pending.promise = (async () => {
      try {
        const normalized = await this.launcher.validateRoot(root);
        if (this.root !== normalized) {
          await this.context.globalState.update(COPY_ROOT_KEY, normalized);
          this.root = normalized;
        }
        this.origin = await this.launcher.launch(normalized);
      } catch (error) {
        this.origin = null;
        this.failure = errorMessage(error);
      } finally {
        if (this.pending === pending) this.pending = null;
        this.render();
      }
    })();
    await pending.promise;
  }

  async handleUri(uri) {
    if (this.platform === 'linux') return this.handleLinuxUri(uri);
    try {
      const root = await this.readHandoff(uri);
      await this.focus();
      await this.openApprovedRoot(root);
    } catch (error) {
      if (!this.disposed)
        await this.vscode.window.showErrorMessage(errorMessage(error));
    }
  }

  async handleLinuxUri(uri) {
    if (this.disposed) return;
    if (this.pending || this.choosing || this.handoffPending) {
      await this.vscode.window.showErrorMessage('Finish the current Urd action, then try again.');
      return;
    }
    this.handoffPending = true;
    try {
      const { root, origin } = await this.readHandoff(uri);
      await this.focus();
      if (this.disposed) return;
      await this.context.globalState.update(COPY_ROOT_KEY, root);
      if (this.disposed) return;
      this.root = root;
      this.origin = origin;
      this.failure = null;
      this.render();
    } catch (error) {
      if (!this.disposed)
        await this.vscode.window.showErrorMessage(errorMessage(error));
    } finally {
      this.handoffPending = false;
    }
  }
}

module.exports = { LocalCopy };
