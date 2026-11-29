import { copyFileSync, chmodSync, lstatSync, mkdirSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';

// Only authored inputs belong in a distributable, never the running copy or its profile.
const root = dirname(import.meta.dirname);
const destination = process.argv[2];
const directories = ['source', 'docs', 'scripts'];
const files = ['README.md', 'LICENSE', 'AGENTS.md', '.editorconfig', '.gitattributes', '.gitignore',
  'Build.cmd', 'Run Staged Build.cmd', 'Package.cmd', 'Start.sh', 'Build.sh', 'Package.sh'];
const excludedDirectories = new Set(['.git', '.tools', 'node_modules', 'bin', 'obj', 'dist', 'build', 'builds',
  'artifacts', 'coverage', 'testresults', 'scratch', 'data', 'logs', 'log', 'cache', '.cache', 'tmp', 'temp',
  'backup', 'backups', 'staged', '.vs', '.vscode', '.idea']);
const privateName = /^(?:\.env(?:$|\.)|(?:secrets?|credentials?|passwords?|tokens?|settings|auth)\.(?:json|toml|ya?ml|ini|txt)$)/i;
const privateExtension = /\.(?:db(?:-journal|-shm|-wal)?|sqlite\d*(?:-journal|-shm|-wal)?|log|bak|backup|old|tmp|zip|7z|tar|gz|pfx|p12|pem|key)$/i;

function copy(parent, target, name) {
  const source = join(parent, name);
  const path = join(target, name);
  const stat = lstatSync(source);
  if (stat.isSymbolicLink()) throw new Error(`Cannot capture link: ${source}`);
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

mkdirSync(destination); // Refuse to mix a capture with pre-existing files.
for (const name of directories) {
  if (!lstatSync(join(root, name)).isDirectory()) throw new Error(`Expected input directory: ${name}`);
  copy(root, destination, name);
}
for (const name of files) {
  if (!lstatSync(join(root, name)).isFile()) throw new Error(`Expected input file: ${name}`);
  copy(root, destination, name);
}
