// Maintainer workflow: build portable archives from one committed tree, on any supported build host.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { cp, lstat, mkdir, mkdtemp, readFile, rename, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { pathToFileURL } from 'node:url';
import { buildTarget, releaseTargets } from './package-target.mjs';

const help = `Usage: node scripts/package.mjs (--all | --target <rid>) [--version <version>]

Build portable release archives from a clean Git checkout. Targets: ${releaseTargets.join(', ')}.
Writes builds/releases/<version-or-commit>/ without replacing an existing set. Does not publish.`;

export function releaseOptions(args) {
  const { values } = parseArgs({ args, options: {
    all: { type: 'boolean' }, target: { type: 'string' }, version: { type: 'string' }, help: { type: 'boolean' }
  } });
  if (values.help) return { help };
  if (Boolean(values.all) === (values.target !== undefined) || (values.target !== undefined && !releaseTargets.includes(values.target)))
    throw Error(help);
  if (values.version !== undefined && !/^\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$/.test(values.version))
    throw Error('Expected a version such as 0.1.0 or 0.1.0-trial.1.');
  return { targets: values.all ? releaseTargets : [values.target], version: values.version };
}

function command(file, args, cwd, capture = false) {
  const result = spawnSync(file, args, { cwd, encoding: 'utf8', stdio: capture ? ['ignore', 'pipe', 'inherit'] : 'inherit',
    env: { ...process.env, DOTNET_GENERATE_ASPNET_CERTIFICATE: 'false', DOTNET_CLI_TELEMETRY_OPTOUT: '1' } });
  if (result.error) throw result.error;
  if (result.status !== 0) throw Error(`${basename(file)} ${args[0]} failed (${result.signal ?? result.status}).`);
  return result.stdout?.trimEnd();
}
const run = (file, args, { cwd }) => command(file, args, cwd);

export function cleanRevision(root) {
  if (command('git', ['rev-parse', '--show-prefix'], root, true) !== '')
    throw Error('Run from a Urd Git checkout, not an extracted source folder.');
  if (command('git', ['status', '--porcelain=v1', '--untracked-files=normal'], root, true))
    throw Error('Release packaging needs a clean checkout. Commit the intended inputs, or use the local Build or Package command for edits.');
  return command('git', ['rev-parse', '--verify', 'HEAD^{commit}'], root, true);
}

export async function captureCommit(root, revision, scratch) {
  // Read only the immutable tree, never ignored files from the maintainer's checkout.
  const tree = command('git', ['ls-tree', '-rz', '--format=%(objectmode) %(path)', revision], root, true).split('\0').filter(Boolean);
  if (tree.some(entry => !/^(100644|100755) /.test(entry)))
    throw Error('Release inputs must be regular Git files, not links or submodules.');
  // A Windows filesystem cannot convey Unix modes. Use the same immutable tree as the capture.
  await writeFile(join(scratch, 'executables'), tree.filter(entry => entry.startsWith('100755 ')).map(entry => entry.slice(7)).join('\0'));
  const snapshot = join(scratch, 'snapshot');
  await mkdir(snapshot);
  const tar = join(scratch, 'source.tar');
  command('git', ['archive', '--format=tar', '-o', tar, revision], root);
  command('tar', ['-xf', '../source.tar'], snapshot);
  const capture = join(scratch, 'capture');
  command(process.execPath, [join(snapshot, 'scripts/capture-source.mjs'), capture], snapshot);
  if ((await readFile(join(capture, 'scripts/.urd-base'), 'utf8')).trimEnd() !== revision)
    throw Error('Release source capture did not retain the selected commit.');
  await rm(snapshot, { recursive: true });
  await rm(tar);
  return capture;
}

async function checksum(file) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  return hash.digest('hex');
}

export async function writeRelease(releases, label, assemble) {
  await mkdir(releases, { recursive: true });
  const destination = join(releases, label);
  const lock = `${destination}.lock`;
  try { await mkdir(lock); } catch (error) {
    if (error.code !== 'EEXIST') throw error;
    throw Error(`Another build owns ${lock}. If it was interrupted, inspect that directory before removing it.`);
  }
  try {
    if (await lstat(destination).catch(error => { if (error.code !== 'ENOENT') throw error; }))
      throw Error(`Release output already exists: ${destination}`);
    const pending = join(lock, 'artifacts');
    await mkdir(pending);
    const names = await assemble(pending);
    const sums = [];
    for (const name of names) sums.push(`${await checksum(join(pending, name))}  ${name}\n`);
    await writeFile(join(pending, 'SHA256SUMS'), sums.join(''));
    await rename(pending, destination);
    return destination;
  } finally {
    await rm(lock, { recursive: true, force: true });
  }
}

async function buildRelease(root, options) {
  const revision = cleanRevision(root);
  const label = options.version ?? revision.slice(0, 12);
  return writeRelease(join(root, 'builds/releases'), label, async pending => {
    const scratch = await mkdtemp(join(tmpdir(), 'urd-release-'));
    try {
      console.log(`Packaging ${revision} for ${options.targets.join(', ')}`);
      const capture = await captureCommit(root, revision, scratch);
      const tools = join(scratch, 'builder/source');
      await cp(join(capture, 'source'), tools, { recursive: true });
      const ui = join(tools, 'ui');
      const { engines } = JSON.parse(await readFile(join(ui, 'package.json'), 'utf8'));
      const { sdk } = JSON.parse(await readFile(join(tools, 'global.json'), 'utf8'));
      // npm.cmd isn't an executable. On Windows use the npm CLI shipped beside node.exe.
      const npm = process.platform === 'win32' ? process.execPath : 'npm';
      const npmArgs = process.platform === 'win32' ? [join(dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js')] : [];
      if (process.versions.node !== engines.node || command(npm, [...npmArgs, '--version'], ui, true) !== engines.npm ||
          command('dotnet', ['--version'], tools, true) !== sdk.version)
        throw Error(`Release builds require Node ${engines.node}, npm ${engines.npm} and .NET SDK ${sdk.version}.`);
      command(npm, [...npmArgs, 'ci', '--ignore-scripts', '--no-audit', '--no-fund'], ui);
      command(npm, [...npmArgs, 'run', 'build'], ui);
      const helper = (folder, name) => {
        const project = join(tools, 'tools', folder, `${name}.csproj`);
        command('dotnet', ['build', project, '-c', 'Release', '--disable-build-servers'], tools);
        return join(dirname(project), 'bin/Release/net10.0', `${name}.dll`);
      };
      const archiveDll = helper('portable-archive', 'PortableArchive');
      const seedDll = helper('release-repository', 'ReleaseRepository');
      const names = [];
      for (const target of options.targets) {
        console.log(`Packaging ${target}`);
        const work = join(scratch, 'work');
        const output = join(scratch, 'layout');
        await cp(join(capture, 'source'), join(work, 'source'), { recursive: true });
        await cp(join(ui, 'dist'), join(work, 'source/ui/dist'), { recursive: true });
        await cp(capture, output, { recursive: true });
        const modes = target === 'win-x64' ? [] : ['--executables', join(scratch, 'executables')];
        command('dotnet', [seedDll, output, '--target', target, ...modes], tools);
        await buildTarget({ target, capture, work, output, archiveDll, run });
        const extension = target === 'win-x64' ? '.zip' : '.tar.gz';
        const name = `Urd-${target}-${label}${extension}`;
        command('dotnet', [archiveDll, 'archive', target, output, join(pending, name)], tools);
        names.push(name);
        await rm(work, { recursive: true, force: true });
        await rm(output, { recursive: true, force: true });
      }
      await writeFile(join(pending, 'REVISION'), `${revision}\n`);
      return names;
    } finally {
      await rm(scratch, { recursive: true, force: true });
    }
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    const options = releaseOptions(process.argv.slice(2));
    if (options.help) console.log(help);
    else console.log(`Release set: ${await buildRelease(dirname(import.meta.dirname), options)}`);
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
