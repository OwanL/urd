'use strict';

const { StartLauncher, errorMessage, launcherName } = require('./launcher.js');
const { readLinuxHandoff, readTrayHandoff } = require('./tray-handoff.js');
const { welcomeHtml, selectedHtml, pendingHtml, failureHtml, embeddedHtml } = require('./sidebar-html.js');

const VIEW_ID = 'urd.workspace';
const OPEN_COMMAND = 'urd.open';
const CHOOSE_COPY_COMMAND = 'urd.chooseCopy';
const COPY_ROOT_KEY = 'urd.copyRoot';

class WorkspaceController {
  constructor(vscode, context, launcher, executable, readHandoff, platform) {
    this.vscode = vscode;
    this.context = context;
    this.launcher = launcher;
    this.executable = executable;
    this.readHandoff = readHandoff;
    this.platform = platform;
    this.view = null;
    this.root = context.globalState.get(COPY_ROOT_KEY) || null;
    this.origin = null;
    this.failure = null;
    this.pending = null;
    this.choosing = false;
    this.handoffPending = false;
    this.disposed = false;
  }

  resolveWebviewView(view) {
    this.view = view;
    view.webview.options = {
      enableScripts: true,
      enableCommandUris: [OPEN_COMMAND, CHOOSE_COPY_COMMAND],
      localResourceRoots: [],
    };
    view.onDidDispose(() => {
      if (this.view === view) this.view = null;
    });
    this.render();
  }

  render() {
    if (!this.view || this.disposed) return;
    const html = this.origin ? embeddedHtml(this.origin)
      : this.pending ? pendingHtml(this.pending.root)
      : this.failure ? failureHtml(this.root, this.failure)
      : this.root ? selectedHtml(this.root) : welcomeHtml(this.executable);
    // A repeat handoff to the same origin must not reload the user's chat.
    if (this.view.webview.html !== html) this.view.webview.html = html;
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

  dispose() {
    this.disposed = true;
    this.view = null;
  }

  async focus() {
    await this.vscode.commands.executeCommand(`${VIEW_ID}.focus`);
  }
}

function activate(context, dependencies = {}) {
  const vscode = dependencies.vscode || require('vscode');
  const platform = dependencies.platform || process.platform;
  const executable = launcherName(platform);
  if (!executable) return;

  const launcher = dependencies.launcher || new StartLauncher({
    spawnProcess: dependencies.spawnProcess,
    fileSystem: dependencies.fileSystem,
    platform,
    environment: dependencies.environment,
    startupTimeoutMs: dependencies.startupTimeoutMs,
  });
  const readHandoff = dependencies.readHandoff || (uri => (platform === 'linux' ? readLinuxHandoff : readTrayHandoff)(uri, {
    fileSystem: dependencies.fileSystem,
    environment: dependencies.environment,
    now: dependencies.now,
  }));
  const controller = new WorkspaceController(vscode, context, launcher, executable, readHandoff, platform);
  if (platform === 'win32' || platform === 'linux')
    context.subscriptions.push(vscode.window.registerUriHandler({ handleUri: uri => controller.handleUri(uri) }));
  context.subscriptions.push(
    vscode.window.registerWebviewViewProvider(VIEW_ID, controller),
    vscode.commands.registerCommand(OPEN_COMMAND, () => controller.openSelected()),
    vscode.commands.registerCommand(CHOOSE_COPY_COMMAND, () => controller.chooseCopy()),
    { dispose: () => controller.dispose() },
  );
}

// Closing VS Code only releases editor resources. Urd runs independently.
module.exports = { activate };
