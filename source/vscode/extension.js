'use strict';

const { StartLauncher, launcherName } = require('./launcher.js');
const { readLinuxHandoff, readTrayHandoff } = require('./tray-handoff.js');
const { VIEW_ID } = require('./sidebar.js');

function activate(context, dependencies = {}) {
  const vscode = dependencies.vscode || require('vscode');
  const platform = dependencies.platform || process.platform;
  const executable = launcherName(platform);
  if (!executable || vscode.workspace?.isTrusted === false) return;

  const launcher = dependencies.launcher || new StartLauncher({ ...dependencies, platform });
  const read = platform === 'linux' ? readLinuxHandoff : readTrayHandoff;
  const readHandoff = dependencies.readHandoff || (uri => read(uri, dependencies));
  const options = { vscode, context, launcher, readHandoff, platform };
  // Only the separately packaged Marketplace build includes the installer.
  const managed = context.extension?.packageJSON.urdManaged === true;
  let sidebar;
  if (managed) {
    const { ManagedCopy } = require('./marketplace/controller.js');
    sidebar = new ManagedCopy(options, dependencies);
  } else {
    const { LocalCopy } = require('./local-copy.js');
    sidebar = new LocalCopy(options, executable);
  }

  context.subscriptions.push(
    sidebar,
    vscode.window.registerWebviewViewProvider(VIEW_ID, sidebar),
    vscode.commands.registerCommand('urd.open', () => sidebar.openSelected()),
    managed ? vscode.commands.registerCommand('urd.cancelInstall', () => sidebar.cancel())
      : vscode.commands.registerCommand('urd.chooseCopy', () => sidebar.chooseCopy()),
  );
  if (platform === 'win32' || platform === 'linux')
    context.subscriptions.push(vscode.window.registerUriHandler({ handleUri: uri => sidebar.handleUri(uri) }));

  // Don't hold activation open while focusing a view that itself activates this extension.
  if (managed) {
    context.subscriptions.push(vscode.commands.registerCommand('urd.connectRunning', () => sidebar.connectRunning()));
    sidebar.start();
  }
}

module.exports = { activate };
