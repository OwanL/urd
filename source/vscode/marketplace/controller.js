'use strict';

const { promises: fs, watchFile, unwatchFile } = require('node:fs');
const path = require('node:path');
const { errorMessage, launcherName } = require('../launcher.js');
const { ReleaseUnavailable } = require('../runtime/release.js');
const { Sidebar } = require('../sidebar.js');
const { setupHtml } = require('../sidebar-html.js');
const { installLatest } = require('../runtime/installer.js');
const { pendingHandoff } = require('../tray-handoff.js');

const LAST_HANDOFF = 'urd.lastHandoff';
const targets = { 'win32-x64': 'win-x64', 'linux-x64': 'linux-x64', 'darwin-arm64': 'osx-arm64' };

class ManagedCopy extends Sidebar {
  constructor(options, { arch = process.arch, install = installLatest, environment = process.env }) {
    super(options, 'urd.connectRunning');
    this.environment = environment;
    this.target = targets[`${this.platform}-${arch}`];
    this.storage = this.context.globalStorageUri.fsPath;
    this.cancelFile = path.join(this.storage, 'install-cancelled');
    this.install = install;
    this.managedRoot = null;
    this.phase = 'checking';
    this.percent = 0;
    this.failure = null;
    this.canConnect = false;
    this.operation = null;
    this.download = null;
  }

  start() {
    this.context.subscriptions.push(this.vscode.window.onDidChangeWindowState(state => {
      if (state.focused) this.resumeSharedRetry();
    }));
    // New windows share storage but can activate simultaneously. Claim the
    // first reveal once, independently of which window installs the runtime.
    this.revealOnce().catch(error => console.warn('Could not reveal Urd:', errorMessage(error)));
    this.open(true);
  }

  async revealOnce() {
    await fs.mkdir(this.storage, { recursive: true });
    try {
      await fs.writeFile(path.join(this.storage, 'sidebar-opened'), '', { flag: 'wx' });
    } catch (error) {
      if (error.code === 'EEXIST') return;
      throw error;
    }
    if (!this.disposed && !this.view) await this.focus();
  }

  resolveWebviewView(view) {
    // A background launch may be hours old. Verify it before embedding its port.
    if (this.managedRoot && this.origin) {
      this.origin = null;
      this.open(false);
    }
    super.resolveWebviewView(view);
    this.resumeSharedRetry();
    view.onDidChangeVisibility(() => {
      if (!view.visible || this.view !== view) return;
      if (this.managedRoot && this.origin) this.open(false);
      else if (this.phase === 'downloading') this.render();
      else this.resumeSharedRetry();
    });
  }

  // Another window may have retried while this one was hidden or still cancelling.
  // Rejoin on demand without polling or clearing a user's cancellation.
  async resumeSharedRetry() {
    if (!this.view?.visible || this.origin || (this.phase !== 'cancelled' && !this.download?.signal.aborted)) return;
    await this.operation;
    if (this.phase !== 'cancelled') return;
    try {
      await fs.stat(this.cancelFile);
    } catch (error) {
      if (error.code === 'ENOENT' && this.view?.visible && this.phase === 'cancelled') this.open(true);
    }
  }

  statusHtml() {
    return setupHtml(this.phase, this.percent, this.failure, this.canConnect);
  }

  setPhase(phase) {
    this.phase = phase;
    this.render();
  }

  report({ phase, received, total }) {
    if (this.disposed || this.origin || this.download?.signal.aborted) return;
    const percent = total ? Math.floor(received / total * 100) : 0;
    if (this.phase !== phase) {
      this.percent = percent;
      this.setPhase(phase);
    } else if (this.percent !== percent) {
      this.percent = percent;
      this.view?.webview.postMessage(percent);
    }
  }

  async openSelected() {
    await this.focus();
    if (this.origin && !this.managedRoot) return;
    if (this.download?.signal.aborted) await this.operation;
    return this.open(false);
  }

  open(automatic) {
    if (this.disposed || (this.origin && !this.managedRoot)) return;
    if (!this.operation)
      this.operation = this.prepare(automatic).finally(() => { this.operation = null; });
    return this.operation;
  }

  connectRunning() {
    if (this.disposed || !this.canConnect || this.origin || this.operation) return;
    this.operation = this.chooseRunningCopy().finally(() => { this.operation = null; });
    return this.operation;
  }

  async chooseRunningCopy() {
    const executable = launcherName(this.platform);
    try {
      const folder = await this.chooseFolder(executable, 'Run Urd Status',
        `Choose a trusted Urd folder containing ${executable}`);
      if (!folder || this.origin) return;
      this.failure = null;
      this.setPhase('checking');
      // Check the default profile once. A desktop handoff takes precedence.
      const origin = await this.launcher.running(folder);
      if (this.disposed || this.origin) return;
      if (!origin) throw new Error('Could not verify a running Urd. Start the trusted copy with its default profile first.');
      this.origin = origin;
      this.canConnect = false;
    } catch (error) {
      if (this.disposed || this.origin) return;
      this.failure = errorMessage(error);
    }
    this.render();
  }

  async installCopy(download, automatic) {
    // Extension hosts in different windows share the cache, not their abort
    // signals. Watch only while installing, including time spent waiting on the lock.
    const cancelled = stat => { if (stat.nlink) download.abort(); };
    const check = async () => {
      try {
        cancelled(await fs.stat(this.cancelFile));
      } catch (error) {
        if (error.code !== 'ENOENT') throw error;
      }
      download.signal.throwIfAborted();
    };
    if (!automatic) await fs.rm(this.cancelFile, { force: true });
    watchFile(this.cancelFile, { persistent: false, interval: 200 }, cancelled);
    try {
      await check();
      const root = await this.install(this.storage, this.target, {
        signal: download.signal, report: progress => this.report(progress),
      });
      await check();
      return root;
    } finally {
      unwatchFile(this.cancelFile, cancelled);
    }
  }

  async prepare(automatic) {
    this.canConnect = false;
    this.failure = null;
    this.setPhase('checking');
    const download = new AbortController();
    this.download = download;
    try {
      const lastHandoff = this.context.globalState.get(LAST_HANDOFF) ?? 0;
      if (automatic && await pendingHandoff(this.platform, this.environment, lastHandoff)) {
        this.phase = 'handoff';
        return;
      }
      if (download.signal.aborted) return;
      if (!this.target && this.platform === 'darwin')
        throw new Error('Urd requires the Apple silicon build of VS Code on macOS.');
      if (!this.target) throw new Error('Urd requires Windows x64, Linux x64 or macOS on Apple silicon.');
      const root = this.managedRoot ?? await this.installCopy(download, automatic);
      this.download = null;
      if (this.disposed || download.signal.aborted) return;
      this.managedRoot = root;
      this.setPhase('starting');
      const origin = await this.launcher.launch(root, { managed: true });
      if (this.managedRoot === root) this.origin = origin;
    } catch (error) {
      if (download.signal.aborted) this.phase = 'cancelled';
      else if (this.managedRoot || !this.origin) {
        this.managedRoot = null;
        this.origin = null;
        this.canConnect = error instanceof ReleaseUnavailable;
        this.failure = errorMessage(error);
      }
    } finally {
      this.download = null;
      this.render();
    }
  }

  async cancel() {
    if (!this.download || this.origin) return;
    const download = this.download;
    try {
      await fs.writeFile(this.cancelFile, '');
    } finally {
      download.abort();
      if (this.download === download) this.setPhase('cancelled');
    }
  }

  async handleUri(uri) {
    // An explicit desktop handoff takes priority even during installation. Its
    // folder never becomes a saved or automatically executed managed copy.
    try {
      const request = await this.readHandoff(uri);
      if (this.disposed) return;
      this.download?.abort();
      const origin = this.platform === 'linux' ? request.origin : await this.launcher.launch(request);
      if (this.disposed) return;
      this.managedRoot = null;
      this.origin = origin;
      this.render();
      await this.focus();
      await this.context.globalState.update(LAST_HANDOFF, Date.now());
    } catch (error) {
      if (!this.disposed) await this.vscode.window.showErrorMessage(errorMessage(error));
    }
  }

  dispose() {
    this.download?.abort();
    super.dispose();
  }
}

module.exports = { ManagedCopy };
