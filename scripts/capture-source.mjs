import { spawnSync } from 'node:child_process';
import { copyFileSync, chmodSync, existsSync, lstatSync, mkdirSync, readFileSync, readdirSync, realpathSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';

// Only authored inputs belong in a distributable, never the running copy or its profile.
const root = dirname(import.meta.dirname);
const destination = process.argv[2];
const directories = ['source', 'docs', 'scripts'];
const files = ['README.md', 'LICENSE', 'AGENTS.md', '.editorconfig', '.gitattributes', '.gitignore',
  'Build.cmd', 'Package.cmd', 'Start.sh', 'Host.sh', 'Build.sh', 'Package.sh'];
const excludedDirectories = new Set(['.tools', 'node_modules', 'bin', 'obj', 'dist', 'build', 'builds',
  'artifacts', 'coverage', 'testresults', 'scratch', 'data', 'logs', 'log', 'cache', '.cache', 'tmp', 'temp',
  'backup', 'backups', 'staged', '.vs', '.vscode', '.idea']);
const privateName = /^(?:\.git-credentials$|[._]netrc$|\.ds_store$|\.env(?:$|\.)|(?:secrets?|credentials?|passwords?|tokens?|settings|auth)\.(?:json|toml|ya?ml|ini|txt)$)/i;
const privateExtension = /\.(?:db(?:-journal|-shm|-wal)?|sqlite\d*(?:-journal|-shm|-wal)?|log|bak|backup|old|tmp|zip|7z|tar|gz|pfx|p12|pem|key)$/i;

const placeholder = '$Format:%H$\n';
const revisionPattern = /^(?:[0-9a-f]{40}|[0-9a-f]{64})\n$/;

function packagedRevision() {
  const values = ['.urd-base', 'git-archive-revision'].map(name => {
    const path = join(root, 'scripts', name);
    if (!existsSync(path)) return null;
    const stat = lstatSync(path);
    if (!stat.isFile() || stat.size > 65) return false;
    const value = readFileSync(path, 'utf8');
    if (name === 'git-archive-revision' && value === placeholder) return null;
    return revisionPattern.test(value) ? value : false;
  });
  if (values.includes(false)) return null;
  const revisions = [...new Set(values.filter(Boolean))];
  return revisions.length === 1 ? revisions[0] : null;
}

function revision() {
  // A repository rooted here owns the baseline, even when its working tree is edited.
  // Ancestor repositories do not describe this copy; packaged metadata can instead.
  if (!existsSync(join(root, '.git'))) return packagedRevision();
  const resolve = ref => spawnSync('git', ['--git-dir', join(root, '.git'), 'rev-parse', '--verify', ref], { encoding: 'utf8' });
  // A packaged repository owns its own private history. Retain its upstream provenance,
  // if known, rather than advertising a local customization commit as an upstream revision.
  const seed = resolve('refs/tags/urd-base^{commit}');
  if (seed.status === 0 || seed.error?.code === 'ENOENT') return packagedRevision();
  const head = resolve('HEAD^{commit}');
  return head.status === 0 && revisionPattern.test(head.stdout) ? head.stdout : null;
}

function copy(parent, target, name) {
  const source = join(parent, name);
  const path = join(target, name);
  const stat = lstatSync(source);
  if (stat.isSymbolicLink()) throw new Error(`Cannot capture link: ${source}`);
  if (name.toLowerCase() === '.git') return; // A nested repository can use a gitdir pointer file.
  if (parent === join(root, 'scripts') && (name === '.urd-base' || name === 'git-archive-revision')) return;
  if (stat.isDirectory()) {
    if (excludedDirectories.has(name.toLowerCase())) return;
    mkdirSync(path);
    for (const child of readdirSync(source)) copy(source, path, child);
    return;
  }
  if (!stat.isFile()) throw new Error(`Cannot capture special file: ${source}`);
  if (privateName.test(name) || privateExtension.test(name)) return;
  copyFileSync(source, path);
  if (process.platform !== 'win32') chmodSync(path, stat.mode & 0o777);
}

const destinationParent = realpathSync(dirname(resolve(destination)));
if (directories.includes(relative(realpathSync(root), destinationParent).split(sep, 1)[0].toLowerCase())) {
  throw new Error('The capture destination must be outside source, docs and scripts.');
}
const base = revision();
mkdirSync(destination); // Refuse to mix a capture with pre-existing files.
for (const name of directories) {
  if (!lstatSync(join(root, name)).isDirectory()) throw new Error(`Expected input directory: ${name}`);
  copy(root, destination, name);
}
for (const name of files) {
  if (!lstatSync(join(root, name)).isFile()) throw new Error(`Expected input file: ${name}`);
  copy(root, destination, name);
}
const capturedScripts = join(destination, 'scripts');
writeFileSync(join(capturedScripts, 'git-archive-revision'), placeholder);
if (base) writeFileSync(join(capturedScripts, '.urd-base'), base);
