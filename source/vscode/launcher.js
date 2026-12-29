'use strict';

const { execFile, spawn } = require('node:child_process');
const { setTimeout: delay } = require('node:timers/promises');
const { promisify } = require('node:util');
const fs = require('node:fs');
const path = require('node:path');

const LAUNCH_OUTPUT_MAX_CHARS = 16 * 1024;
const LAUNCH_PROGRESS = new Set(['Installing portable Git...', 'Portable Git is ready.']);

function launcherName(platform) {
  if (platform === 'win32') return 'Start.exe';
  if (platform === 'linux' || platform === 'darwin') return 'Start.sh';
  return null;
}

function normalizeCopyRoot(root, platform = process.platform) {
  const name = launcherName(platform);
  if (!name) throw new Error('Urd for VS Code requires Windows, Linux or macOS.');
  const windows = platform === 'win32';
  const paths = windows ? path.win32 : path.posix;
  const local = windows ? /^[A-Za-z]:[\\/]/ : /^\/(?!\/)/;
  if (typeof root !== 'string' || root !== root.trim() || root.includes('\0') || !local.test(root))
    throw new Error(`Choose a local folder containing ${name}.`);

  const normalized = paths.normalize(root);
  return normalized.endsWith(paths.sep) && normalized !== paths.parse(normalized).root
    ? normalized.slice(0, -1) : normalized;
}

function parseLoopbackOrigin(output) {
  if (typeof output !== 'string')
    throw new Error('Urd returned an invalid address.');
  const text = output.trim();
  if (!/^http:\/\/127\.0\.0\.1:\d{1,5}$/.test(text))
    throw new Error('Urd returned an invalid address.');

  const port = Number(text.slice(text.lastIndexOf(':') + 1));
  if (!Number.isInteger(port) || port < 1 || port > 65535)
    throw new Error('Urd returned an invalid address.');
  const origin = new URL(text);
  if (origin.protocol !== 'http:' || origin.hostname !== '127.0.0.1' ||
      origin.username || origin.password || origin.pathname !== '/' ||
      origin.search || origin.hash || text !== `http://127.0.0.1:${port}`)
    throw new Error('Urd returned an invalid address.');
  return text;
}

function errorMessage(error) {
  const message = error instanceof Error ? error.message : String(error);
  return message.replace(/[\x00-\x1f\x7f]/g, ' ').trim().slice(0, 500) || 'Urd could not be opened.';
}

function launcherEnvironment(environment, managed = false) {
  return Object.fromEntries(Object.entries(environment).filter(([name]) => {
    const normalized = name.toUpperCase();
    // VS Code itself could have been started by a chat in a different, supervised profile.
    if (managed && normalized.startsWith('URD_')) return false;
    return !normalized.startsWith('VSCODE_') && !normalized.startsWith('ELECTRON_') &&
      !normalized.startsWith('URD_HOST_') && normalized !== 'URD_PROFILE_ROOT' && normalized !== 'URD_SESSION_ID' &&
      normalized !== 'NODE_OPTIONS' && normalized !== 'NODE_PATH';
  }));
}

function managedLauncherEnvironment(environment, root, platform) {
  const result = launcherEnvironment(environment, true);
  const paths = platform === 'win32' ? path.win32 : path.posix;
  if (root.includes(paths.delimiter)) throw new Error(`Urd's installation path cannot contain '${paths.delimiter}'.`);
  const pathName = platform === 'win32' && Object.keys(result).find(name => name.toUpperCase() === 'PATH') || 'PATH';
  // Skipping profile-wide CLI registration also skips the server's usual chat PATH setup.
  result[pathName] = [paths.join(root, 'app', 'agent-bin'), result[pathName]].filter(Boolean).join(paths.delimiter);
  result.URD_SKIP_CLI_SETUP = '1';
  return result;
}

class StartLauncher {
  constructor({
    spawnProcess = spawn,
    runCommand = promisify(execFile),
    fileSystem = fs.promises,
    platform = process.platform,
    environment = process.env,
    startupTimeoutMs = 150000,
  } = {}) {
    this.spawnProcess = spawnProcess;
    this.runCommand = runCommand;
    this.fileSystem = fileSystem;
    this.platform = platform;
    this.environment = environment;
    this.startupTimeoutMs = startupTimeoutMs;
  }

  async validateRoot(root, { managed = false, statusOnly = false, missing } = {}) {
    const normalized = normalizeCopyRoot(root, this.platform);
    const windows = this.platform === 'win32';
    const paths = windows ? path.win32 : path.posix;
    const files = windows ? ['Start.exe'] : ['Start.sh', 'app/Urd.Server'];
    if (windows && (managed || statusOnly)) files.push('app/Urd.Server.exe');
    if (managed) files.push('app/agent-bin/urd');
    const stat = managed || statusOnly ? this.fileSystem.lstat : this.fileSystem.stat;
    for (const file of files) {
      const executable = paths.join(normalized, file);
      const entry = await stat(executable).catch(error => {
        if (managed && error.code !== 'ENOENT') throw error;
      });
      if (!entry && managed && missing) {
        missing.push(file);
        continue;
      }
      if (!entry?.isFile())
        throw new Error(`${managed ? 'The cached Urd copy' : 'The selected folder'} does not contain ${file}.`);
      if (!windows) {
        try {
          await this.fileSystem.access(executable, fs.constants.X_OK);
        } catch {
          throw new Error(`${file} is not executable. Check the extracted copy's permissions.`);
        }
      }
    }
    return normalized;
  }

  async launch(root, { managed = false } = {}) {
    const normalized = await this.validateRoot(root, { managed });
    const environment = managed
      ? managedLauncherEnvironment(this.environment, normalized, this.platform)
      : launcherEnvironment(this.environment);
    const options = { cwd: normalized, env: environment, shell: false };
    const windows = this.platform === 'win32';
    // Start.exe only accepts its own generation. The managed package must
    // also reconnect to a different running build without switching it.
    if (!windows || managed) {
      const running = await this.status(options);
      if (running) return running;
    }
    if (windows) return this.launchWindows(normalized, environment, managed);

    // Urd's profile leases arbitrate simultaneous launches.
    const origin = await this.startUnix(options);
    if (origin) return origin;
    // Another window may have won the lease but not yet opened profile discovery.
    for (const wait of [0, 250, 750, 1500, 3000, 5000]) {
      if (wait) await delay(wait);
      const verified = await this.status(options);
      if (verified) return verified;
    }
    throw new Error('Could not start Urd or verify a running profile. Run ./Start.sh in the selected folder to check the error.');
  }

  // A user-approved local copy may verify the normal profile, never start or upgrade it.
  async running(root) {
    const cwd = await this.validateRoot(root, { statusOnly: true });
    return this.status({ cwd, env: launcherEnvironment(this.environment, true), shell: false });
  }

  async status(options) {
    const executable = this.platform === 'win32'
      ? path.win32.join(options.cwd, 'app/Urd.Server.exe') : path.posix.join(options.cwd, 'app/Urd.Server');
    try {
      const { stdout } = await this.runCommand(executable, ['--cli', 'status'], {
        ...options, windowsHide: true, timeout: 5000, maxBuffer: LAUNCH_OUTPUT_MAX_CHARS,
      });
      return parseLoopbackOrigin(stdout);
    } catch (error) {
      if (error.code === 1) return null; // Unverified, not necessarily stopped.
      throw error;
    }
  }

  async startUnix(options) {
    // Start.sh execs the foreground server. Its short-lived readiness helper prints
    // the origin; neither server lifetime nor later diagnostics should depend on VS Code.
    const child = this.spawnProcess(path.posix.join(options.cwd, 'Start.sh'), ['--no-open'], {
      ...options, detached: true, stdio: ['ignore', 'pipe', 'ignore'],
    });
    child.unref();
    const { stdout } = child;
    child.once('error', error => stdout.destroy(new Error(`Could not run Start.sh. ${errorMessage(error)}`)));
    const timeout = setTimeout(() => {
      stdout.destroy(new Error('Urd may still be starting. Try Open Urd again.'));
    }, this.startupTimeoutMs);
    try {
      let output = '';
      for await (const chunk of stdout.setEncoding('utf8')) {
        output += chunk;
        if (output.length > LAUNCH_OUTPUT_MAX_CHARS) throw new Error('Urd returned too much launch output.');
        if (output.includes('\n')) return parseLoopbackOrigin(output);
      }
      return null;
    } finally {
      clearTimeout(timeout);
    }
  }

  launchWindows(normalized, environment, managed) {
    const executable = path.win32.join(normalized, 'Start.exe');
    return new Promise((resolve, reject) => {
      let child;
      try {
        child = this.spawnProcess(executable, ['--no-open'], {
          cwd: normalized,
          env: environment,
          windowsHide: true,
          shell: false,
          stdio: ['ignore', 'pipe', 'pipe'],
          ...(managed ? { detached: true } : {}),
        });
        if (managed) child.unref();
      } catch (error) {
        reject(new Error(`Could not run Start.exe. ${errorMessage(error)}`));
        return;
      }

      let stdout = '';
      let stderr = '';
      let settled = false;
      let exitedSuccessfully = false;
      let outputTooLong = false;
      const capture = (current, chunk) => {
        if (current.length + chunk.length > LAUNCH_OUTPUT_MAX_CHARS) {
          outputTooLong = true;
          return current.slice(0, LAUNCH_OUTPUT_MAX_CHARS);
        }
        return current + chunk;
      };
      const finish = (error, origin) => {
        if (settled) return;
        settled = true;
        clearTimeout(timeout);
        child.stdout.destroy();
        child.stderr.destroy();
        if (error) reject(error);
        else resolve(origin);
      };
      const timeout = setTimeout(() => {
        child.kill();
        finish(new Error('Urd did not become ready in time. Try Open Urd again.'));
      }, this.startupTimeoutMs);

      // Earlier Windows packages leak the caller's pipe handles to the server. The
      // launcher has still finished once it exits successfully and its one line arrives.
      const acceptExitedLauncher = () => {
        if (!exitedSuccessfully || !stdout.endsWith('\n')) return;
        try {
          if (outputTooLong) throw new Error('Urd returned too much launch output.');
          finish(null, parseLoopbackOrigin(stdout));
        } catch (error) {
          finish(error);
        }
      };
      child.once('exit', code => {
        exitedSuccessfully = code === 0;
        acceptExitedLauncher();
      });
      child.stdout.setEncoding('utf8');
      child.stderr.setEncoding('utf8');
      child.stdout.on('data', chunk => {
        stdout = capture(stdout, chunk);
        acceptExitedLauncher();
      });
      child.stderr.on('data', chunk => {
        stderr = capture(stderr, chunk);
      });
      child.once('error', error => {
        finish(new Error(`Could not run Start.exe. ${errorMessage(error)}`));
      });
      child.once('close', code => {
        if (outputTooLong) {
          finish(new Error('Urd returned too much launch output.'));
          return;
        }
        if (code !== 0) {
          const detail = stderr.split(/\r?\n/).map(line => line.trim())
            .find(line => line && !LAUNCH_PROGRESS.has(line));
          finish(new Error(detail || `Start.exe exited with code ${code}.`));
          return;
        }
        try {
          finish(null, parseLoopbackOrigin(stdout));
        } catch (error) {
          finish(error);
        }
      });
    });
  }
}

module.exports = { StartLauncher, errorMessage, launcherEnvironment, launcherName, normalizeCopyRoot, parseLoopbackOrigin };
