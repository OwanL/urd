// Package the managed Marketplace extension.
import { spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { copyFile, lstat, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const extensionVersion = '0.1.4';
const repository = 'https://github.com/OwanL/urd';
const projectRoot = fileURLToPath(new URL('..', import.meta.url));
const requiredFiles = ['marketplace/controller.js', 'runtime/installer.js', 'runtime/release.js'];
const excludedFiles = new Set(['local-copy.js']);
const usage = 'Usage: node scripts/package-vscode.mjs <output.vsix>';

async function regularFile(file) {
  let info;
  try {
    info = await lstat(file);
  } catch (error) {
    if (error.code === 'ENOENT') throw Error(`Missing file: ${file}`);
    throw error;
  }
  if (!info.isFile()) throw Error(`Not a regular file: ${file}`);
  return info;
}

async function copyStagedFile(source, stage, relative) {
  if (path.isAbsolute(relative) || relative.split(/[\\/]/).includes('..'))
    throw Error(`Unsafe Marketplace package path: ${relative}`);
  const from = path.join(source, relative);
  const info = await lstat(from);
  if (!info.isFile()) throw Error(`Not a regular Marketplace package file: ${from}`);
  const to = path.join(stage, relative);
  await mkdir(path.dirname(to), { recursive: true });
  await copyFile(from, to);
}

async function stagePackage(stage, root) {
  const source = path.join(root, 'source/vscode');
  const manifest = JSON.parse(await readFile(path.join(source, 'package.json'), 'utf8'));
  if (!Array.isArray(manifest.files) || manifest.files.some(file => typeof file !== 'string'))
    throw Error('VS Code package.json must have a string files array.');
  if (!manifest.contributes?.commands?.some(command => command.command === 'urd.open'))
    throw Error('VS Code package.json must contribute urd.open.');

  const files = new Set([...manifest.files.filter(file => !excludedFiles.has(file)), ...requiredFiles, 'README.md', 'LICENSE']);
  await mkdir(stage, { recursive: true });
  for (const relative of files) {
    if (relative === 'README.md' || relative === 'LICENSE') continue;
    await copyStagedFile(source, stage, relative);
  }

  manifest.name = 'urd';
  manifest.publisher = 'urd';
  manifest.version = extensionVersion;
  manifest.displayName = 'Urd';
  manifest.description = 'An AI coding agent with parallel subagents, an integrated browser and your choice of models in the VS Code sidebar.';
  manifest.categories = ['AI', 'Chat'];
  manifest.keywords = ['coding agent', 'parallel agents', 'browser automation', 'local models', 'MCP'];
  if (manifest.capabilities?.untrustedWorkspaces)
    manifest.capabilities.untrustedWorkspaces.description = 'Urd runs locally under your account, with your permissions.';
  manifest.repository = { type: 'git', url: `${repository}.git` };
  manifest.homepage = repository;
  manifest.license = 'SEE LICENSE IN LICENSE';
  manifest.urdManaged = true;
  delete manifest.urdRelease;
  manifest.files = [...files];
  manifest.activationEvents = [...new Set([...(manifest.activationEvents ?? []), 'onStartupFinished'])];
  manifest.contributes.commands = manifest.contributes.commands.filter(command =>
    !['urd.chooseCopy', 'urd.cancelInstall'].includes(command.command));
  if (manifest.contributes.menus) {
    delete manifest.contributes.menus['view/title'];
    if (!Object.keys(manifest.contributes.menus).length) delete manifest.contributes.menus;
  }

  await copyFile(path.join(source, 'marketplace/README.md'), path.join(stage, 'README.md'));
  await copyFile(path.join(root, 'LICENSE'), path.join(stage, 'LICENSE'));
  await writeFile(path.join(stage, 'package.json'), `${JSON.stringify(manifest, null, 2)}\n`);
}

// npm's Windows shim is a batch file. Run the adjacent JS entry point with
// Node instead of passing arbitrary output paths through a command shell.
export function windowsVsce(directories) {
  for (const directory of directories) {
    if (!path.isAbsolute(directory) || !existsSync(path.join(directory, 'vsce.cmd'))) continue;
    const modules = path.basename(directory) === '.bin' ? '..' : 'node_modules';
    const cli = path.join(directory, modules, '@vscode/vsce/vsce');
    if (existsSync(cli)) return cli;
  }
  throw Error('Put the npm installation of @vscode/vsce on PATH.');
}

function runVsce(file, args, { cwd }) {
  if (process.platform === 'win32') {
    file = process.execPath;
    args = [windowsVsce(process.env.PATH.split(path.delimiter)), ...args];
  }
  const result = spawnSync(file, args, { cwd, encoding: 'utf8', stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw Error(`${file} ${args[0]} failed (${result.signal ?? result.status}).`);
}

export async function packageVsCode({ output, root = projectRoot, run = runVsce }) {
  if (typeof output !== 'string' || !output) throw Error(usage);
  const destination = path.resolve(output);
  const stage = await mkdtemp(path.join(tmpdir(), 'urd-vscode-package-'));
  try {
    await stagePackage(stage, root);
    await mkdir(path.dirname(destination), { recursive: true });
    await run('vsce', ['package', '--no-dependencies', '--pre-release', '--out', destination], { cwd: stage });
    if (!(await regularFile(destination)).size) throw Error(`vsce created an empty VSIX: ${destination}`);
    return { output: destination };
  } finally {
    await rm(stage, { recursive: true, force: true });
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  try {
    const args = process.argv.slice(2);
    if (args.length !== 1) throw Error(usage);
    const result = await packageVsCode({ output: args[0] });
    console.log(`Packaged ${result.output}`);
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
