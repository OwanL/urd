'use strict';

const { spawn } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const LAUNCH_OUTPUT_MAX_CHARS = 16 * 1024;
const LAUNCH_PROGRESS = new Set(['Installing portable Git...', 'Portable Git is ready.']);

function normalizeCopyRoot(root, platform = process.platform) {
  if (platform !== 'win32')
    throw new Error('Urd for VS Code supports local Windows copies only.');
  if (typeof root !== 'string' || root.length === 0 || root !== root.trim() || root.includes('\0'))
    throw new Error('Choose a local folder containing Start.exe.');

  const normalized = path.win32.normalize(root);
  if (!/^[A-Za-z]:\\/.test(normalized))
    throw new Error('Choose a local folder containing Start.exe.');

  const parsed = path.win32.parse(normalized);
  return normalized.length > parsed.root.length ? normalized.replace(/[\\/]+$/, '') : normalized;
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

function launcherEnvironment(environment) {
  return Object.fromEntries(Object.entries(environment).filter(([name]) => {
    const normalized = name.toUpperCase();
    return !normalized.startsWith('VSCODE_') && !normalized.startsWith('ELECTRON_') &&
      normalized !== 'NODE_OPTIONS' && normalized !== 'NODE_PATH';
  }));
}

class StartLauncher {
  constructor({
    spawnProcess = spawn,
    fileSystem = fs.promises,
    platform = process.platform,
    environment = process.env,
    startupTimeoutMs = 150000,
  } = {}) {
    this.spawnProcess = spawnProcess;
    this.fileSystem = fileSystem;
    this.platform = platform;
    this.environment = environment;
    this.startupTimeoutMs = startupTimeoutMs;
  }

  async validateRoot(root) {
    const normalized = normalizeCopyRoot(root, this.platform);
    const executable = path.win32.join(normalized, 'Start.exe');
    let stat;
    try {
      stat = await this.fileSystem.stat(executable);
    } catch {
      throw new Error('The selected folder does not contain Start.exe.');
    }
    if (!stat.isFile())
      throw new Error('The selected folder does not contain Start.exe.');
    return normalized;
  }

  async launch(root) {
    const normalized = await this.validateRoot(root);
    const executable = path.win32.join(normalized, 'Start.exe');
    return new Promise((resolve, reject) => {
      let child;
      try {
        child = this.spawnProcess(executable, ['--no-open'], {
          cwd: normalized,
          env: launcherEnvironment(this.environment),
          windowsHide: true,
          shell: false,
          stdio: ['ignore', 'pipe', 'pipe'],
        });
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

module.exports = { StartLauncher, errorMessage, launcherEnvironment, normalizeCopyRoot, parseLoopbackOrigin };
