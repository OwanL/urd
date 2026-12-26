'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const { activate } = require('../extension.js');

function fixture({ savedRoot = null, launcher, readHandoff, selected = null, platform = 'win32' } = {}) {
  const commands = new Map();
  const errors = [];
  const focused = [];
  const dialogOptions = [];
  const values = new Map();
  const updates = [];
  if (savedRoot) values.set('urd.copyRoot', savedRoot);
  let provider;
  let uriHandler;
  const vscode = {
    window: {
      registerWebviewViewProvider: (id, value) => {
        assert.equal(id, 'urd.workspace');
        provider = value;
        return { dispose() {} };
      },
      registerUriHandler: value => {
        uriHandler = value;
        return { dispose() {} };
      },
      showOpenDialog: async options => {
        dialogOptions.push(options);
        return selected ? [selected] : undefined;
      },
      showErrorMessage: async message => { errors.push(message); },
    },
    commands: {
      executeCommand: async command => { focused.push(command); },
      registerCommand: (id, callback) => {
        commands.set(id, callback);
        return { dispose() {} };
      },
    },
  };
  const context = {
    subscriptions: [],
    globalState: {
      get: key => values.get(key),
      update: async (key, value) => {
        updates.push([key, value]);
        values.set(key, value);
      },
    },
  };
  const runningLauncher = launcher || {
    calls: [],
    validateRoot: async root => root,
    launch: async root => {
      runningLauncher.calls.push(root);
      return 'http://127.0.0.1:45678';
    },
  };
  activate(context, {
    vscode,
    platform,
    launcher: runningLauncher,
    readHandoff: readHandoff || (async () => { throw new Error('invalid handoff'); }),
  });
  return { context, commands, errors, updates, values, focused, dialogOptions, launcher: runningLauncher, get provider() { return provider; }, get uriHandler() { return uriHandler; } };
}

function resolve(controller) {
  const view = {
    webview: { html: '', options: null },
    onDidDispose: callback => { view.dispose = callback; },
  };
  controller.resolveWebviewView(view);
  return view;
}

test('activation and view resolution never launch a saved copy', () => {
  const app = fixture({ savedRoot: 'C:\\Urd' });
  assert.equal(app.launcher.calls.length, 0);
  const view = resolve(app.provider);
  assert.equal(app.launcher.calls.length, 0);
  assert.match(view.webview.html, /command:urd.open/);
  assert.doesNotMatch(view.webview.html, /<iframe/);
  assert.deepEqual(view.webview.options.enableCommandUris, ['urd.open', 'urd.chooseCopy']);
});

test('choose copy uses an explicit single-folder picker and persists only the approved root', async () => {
  const selected = { scheme: 'file', authority: '', fsPath: 'C:\\Chosen\\Urd' };
  const app = fixture({ selected });
  await app.commands.get('urd.chooseCopy')();
  assert.equal(app.values.get('urd.copyRoot'), 'C:\\Chosen\\Urd');
  assert.equal(app.launcher.calls.length, 0);
  assert.deepEqual(app.updates, [['urd.copyRoot', 'C:\\Chosen\\Urd']]);
  assert.deepEqual(app.dialogOptions, [{
    canSelectFolders: true,
    canSelectFiles: false,
    canSelectMany: false,
    openLabel: 'Choose Urd Copy',
    title: 'Choose the local folder containing Start.exe',
  }]);
  assert.match(resolve(app.provider).webview.html, /C:\\Chosen\\Urd/);
});

test('open launches only after selection and reuses the in-memory origin on later views', async () => {
  const app = fixture({ savedRoot: 'C:\\Urd' });
  const first = resolve(app.provider);
  first.dispose();
  await app.commands.get('urd.open')();
  assert.deepEqual(app.launcher.calls, ['C:\\Urd']);
  assert.match(resolve(app.provider).webview.html, /<iframe/);
  resolve(app.provider);
  assert.deepEqual(app.launcher.calls, ['C:\\Urd']);
});

test('tray rechecks the launcher but only reloads the iframe when the origin changes', async () => {
  let origin = 'http://127.0.0.1:4001';
  const app = fixture({ readHandoff: async () => 'C:\\Urd', launcher: {
    validateRoot: async root => root, launch: async () => origin,
  } });
  const assignments = [];
  const view = resolve(app.provider);
  Object.defineProperty(view.webview, 'html', {
    get: () => assignments.at(-1), set: html => assignments.push(html),
  });
  await app.uriHandler.handleUri({});
  assert.match(assignments.at(-1), /127\.0\.0\.1:4001/);
  assignments.splice(0, assignments.length - 1);
  await app.uriHandler.handleUri({});
  assert.equal(assignments.length, 1);
  origin = 'http://127.0.0.1:4002';
  await app.uriHandler.handleUri({});
  assert.equal(assignments.length, 2);
  assert.match(assignments.at(-1), /127\.0\.0\.1:4002/);
  assert.deepEqual(app.focused, Array(3).fill('urd.workspace.focus'));
});

test('concurrent open requests share one launcher invocation', async () => {
  let finish;
  let validations = 0;
  const launcher = {
    calls: [],
    validateRoot: async root => { validations += 1; return root; },
    launch: root => {
      launcher.calls.push(root);
      return new Promise(resolve => { finish = resolve; });
    },
  };
  const app = fixture({ savedRoot: 'C:\\Urd', launcher });
  const first = app.commands.get('urd.open')();
  const second = app.commands.get('urd.open')();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(validations, 1);
  assert.deepEqual(launcher.calls, ['C:\\Urd']);
  finish('http://127.0.0.1:45678');
  await Promise.all([first, second]);
});

test('a valid Windows tray handoff is validated before selection and launch', async () => {
  const order = [];
  const launcher = {
    validateRoot: async root => { order.push(`validate:${root}`); return root; },
    launch: async root => { order.push(`launch:${root}`); return 'http://127.0.0.1:45678'; },
  };
  const app = fixture({
    savedRoot: 'C:\\Old',
    launcher,
    readHandoff: async () => { order.push('handoff'); return 'C:\\Tray'; },
  });
  await app.uriHandler.handleUri({ any: 'uri data is opaque to the controller' });
  assert.deepEqual(order, ['handoff', 'validate:C:\\Tray', 'launch:C:\\Tray']);
  assert.equal(app.values.get('urd.copyRoot'), 'C:\\Tray');
});

test('an invalid tray handoff preserves selection and does not launch', async () => {
  const app = fixture({ savedRoot: 'C:\\Old' });
  await app.uriHandler.handleUri({});
  assert.equal(app.values.get('urd.copyRoot'), 'C:\\Old');
  assert.equal(app.launcher.calls.length, 0);
  assert.deepEqual(app.updates, []);
  assert.deepEqual(app.errors, ['invalid handoff']);
});

test('launch failure leaves retry and change actions reachable', async () => {
  const launcher = {
    validateRoot: async root => root,
    launch: async () => { throw new Error('start failed'); },
  };
  const app = fixture({ savedRoot: 'C:\\Urd', launcher });
  const view = resolve(app.provider);
  await app.commands.get('urd.open')();
  assert.match(view.webview.html, /start failed/);
  assert.match(view.webview.html, /command:urd.open/);
  assert.match(view.webview.html, /command:urd.chooseCopy/);
});

for (const platform of ['linux', 'darwin']) {
  test(`${platform} opens a chosen local copy without changing manual launches`, async () => {
    const selected = { scheme: 'file', authority: '', fsPath: '/Tools/Urd Copy' };
    const app = fixture({ platform, selected });
    const view = resolve(app.provider);
    assert.equal(Boolean(app.uriHandler), platform === 'linux');
    assert.match(view.webview.html, /Start\.sh/);
    assert.doesNotMatch(view.webview.html, /Start\.exe|ZIP/);
    await app.commands.get('urd.chooseCopy')();
    assert.match(app.dialogOptions[0].title, /Start\.sh/);
    assert.deepEqual(app.launcher.calls, []);
    await app.commands.get('urd.open')();
    assert.deepEqual(app.launcher.calls, [selected.fsPath]);
    assert.match(view.webview.html, /<iframe/);
    assert.deepEqual(app.updates, [['urd.copyRoot', selected.fsPath]]);
  });
}

test('Linux URI handoff uses its validated origin and remembers its root without launching', async () => {
  const launcher = {
    validateRoot: async () => assert.fail('URI handoff must not validate or launch the executable'),
    launch: async () => assert.fail('URI handoff must not launch the executable'),
  };
  const app = fixture({
    platform: 'linux',
    savedRoot: '/Old/Urd',
    launcher,
    readHandoff: async () => ({ root: '/Tools/Urd', origin: 'http://127.0.0.1:45678' }),
  });
  const view = resolve(app.provider);
  await app.uriHandler.handleUri({});
  assert.equal(app.values.get('urd.copyRoot'), '/Tools/Urd');
  assert.deepEqual(app.updates, [['urd.copyRoot', '/Tools/Urd']]);
  assert.deepEqual(app.focused, ['urd.workspace.focus']);
  assert.match(view.webview.html, /127\.0\.0\.1:45678/);
});

test('Linux URI handoffs reject reentrant requests while the first is being read', async () => {
  let finishRead;
  let reads = 0;
  const app = fixture({
    platform: 'linux',
    readHandoff: () => {
      reads += 1;
      return new Promise(resolve => { finishRead = resolve; });
    },
  });
  const first = app.uriHandler.handleUri({});
  await app.uriHandler.handleUri({});
  assert.equal(reads, 1);
  assert.deepEqual(app.errors, ['Finish the current Urd action, then try again.']);
  finishRead({ root: '/Tools/Urd', origin: 'http://127.0.0.1:45678' });
  await first;
  assert.deepEqual(app.updates, [['urd.copyRoot', '/Tools/Urd']]);
  assert.deepEqual(app.launcher.calls, []);
});

test('Linux URI handoff is rejected while a manual launch is pending', async () => {
  let finishLaunch;
  const calls = [];
  const launcher = {
    validateRoot: async root => root,
    launch: root => {
      calls.push(root);
      return new Promise(resolve => { finishLaunch = resolve; });
    },
  };
  let handoffReads = 0;
  const app = fixture({
    platform: 'linux',
    savedRoot: '/Tools/Urd',
    launcher,
    readHandoff: async () => { handoffReads += 1; return { root: '/Other/Urd', origin: 'http://127.0.0.1:45679' }; },
  });
  const opening = app.commands.get('urd.open')();
  await new Promise(resolve => setImmediate(resolve));
  await app.uriHandler.handleUri({});
  assert.equal(handoffReads, 0);
  finishLaunch('http://127.0.0.1:45678');
  await opening;
  assert.deepEqual(calls, ['/Tools/Urd']);
  assert.deepEqual(app.errors, ['Finish the current Urd action, then try again.']);
});

test('Unix refuses remote and file authority URIs before persisting or starting a copy', async () => {
  for (const scheme of ['vscode-remote', 'file']) {
    const selected = { scheme, authority: 'other-host', fsPath: '/Tools/Urd' };
    const app = fixture({ platform: 'linux', selected });
    await app.commands.get('urd.open')();
    assert.deepEqual(app.errors, ['Choose a local folder containing Start.sh.']);
    assert.deepEqual(app.updates, []);
    assert.deepEqual(app.launcher.calls, []);
  }
});

test('unsupported platforms do not register runtime capabilities', () => {
  const app = fixture({ platform: 'freebsd' });
  assert.equal(app.provider, undefined);
  assert.equal(app.uriHandler, undefined);
  assert.equal(app.commands.size, 0);
  assert.equal(app.context.subscriptions.length, 0);
});
