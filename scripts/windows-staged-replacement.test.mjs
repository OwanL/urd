import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { once } from 'node:events';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { promisify } from 'node:util';

const run = promisify(execFile);
const windowsOnly = { skip: process.platform !== 'win32' };
const script = join(import.meta.dirname, 'windows-stage.ps1');
const cmd = join(process.env.SystemRoot ?? '', 'System32', 'cmd.exe');
const images = ['Start.exe', 'app/Urd.Server.exe', 'app/Urd.Server.dll'];

function fixture(t, withStage = true) {
  const root = mkdtempSync(join(tmpdir(), 'urd stage [fixture] '));
  t.after(() => rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 }));
  for (const name of withStage ? ['output', 'staged'] : ['output']) {
    const tree = join(root, name);
    mkdirSync(join(tree, 'app'), { recursive: true });
    mkdirSync(join(tree, 'snapshot'));
    for (const image of images) copyFileSync(cmd, join(tree, image));
    writeFileSync(join(tree, 'snapshot', 'revision'), name);
  }
  return root;
}

async function powershell(root, command) {
  const { stdout } = await run('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command',
    `$ErrorActionPreference = 'Stop'; ${command}`], {
    env: { ...process.env, URD_ROOT: root, URD_STAGE_SCRIPT: script }, timeout: 20_000,
  });
  return stdout;
}

function replace(root, beforePromotion = '') {
  return powershell(root, `. $env:URD_STAGE_SCRIPT
${beforePromotion}
Replace-StagedBuild $env:URD_ROOT (Join-Path $env:URD_ROOT 'output')`);
}

async function expectRefusal(promotion, reason) {
  await assert.rejects(promotion, ({ stderr }) => {
    assert.match(stderr, reason);
    return true;
  });
}

function revision(root, tree = 'staged') {
  return readFileSync(join(root, tree, 'snapshot', 'revision'), 'utf8');
}

function assertNoPromotionScratch(root) {
  assert.deepEqual(readdirSync(root).filter((name) => name.startsWith('staged-')), []);
  assert.deepEqual(readdirSync(join(root, 'builds')), ['staged-build.lock']);
}

for (const withStage of [false, true]) {
  test(`promotion ${withStage ? 'replaces a stopped legacy stage' : 'creates the first stage'}`, windowsOnly, async (t) => {
    const root = fixture(t, withStage);
    mkdirSync(join(root, 'custom', 'app'), { recursive: true });
    writeFileSync(join(root, 'custom', 'app', 'Urd.Server.exe'), 'legacy custom');
    await replace(root);
    assert.equal(revision(root), 'output');
    assert.equal(readFileSync(join(root, 'custom', 'app', 'Urd.Server.exe'), 'utf8'), 'legacy custom');
    assertNoPromotionScratch(root);
  });
}

for (const image of images.slice(0, 2)) {
  test(`promotion refuses while staged ${image} is running`, windowsOnly, async (t) => {
    const root = fixture(t);
    const child = spawn(join(root, 'staged', image), ['/d', '/c', 'echo READY & pause >nul'],
      { cwd: root, stdio: ['pipe', 'pipe', 'pipe'] });
    const exit = once(child, 'exit', { signal: AbortSignal.timeout(30_000) });
    try {
      const [output] = await once(child.stdout, 'data', { signal: AbortSignal.timeout(5000) });
      assert.match(output.toString(), /READY/);
      const reservedImage = RegExp.escape(image.split('/').at(-1));
      await expectRefusal(replace(root), new RegExp(`Staged image is in use or could not be reserved: '[^']*${reservedImage}'`, 'i'));
      assert.equal(revision(root), 'staged');
      assert.equal(child.exitCode, null);
      assertNoPromotionScratch(root);
      child.stdin.end('\n');
      assert.deepEqual(await exit, [0, null]);
    } finally {
      child.kill();
      await exit;
    }
  });
}

test('a launch that races after image reservation cannot start the old stage', windowsOnly, async (t) => {
  const root = fixture(t);
  const result = await replace(root, `function Move-StagedTree([string]$Source, [string]$Destination) {
  if ([IO.Path]::GetFileName($Source) -eq 'staged') {
    foreach ($image in @('Start.exe', 'app/Urd.Server.exe')) {
      $start = New-Object System.Diagnostics.ProcessStartInfo
      $start.FileName = Join-Path $Source $image
      $start.Arguments = '/d /c exit'
      $start.UseShellExecute = $false
      try { $child = [Diagnostics.Process]::Start($start) }
      catch [ComponentModel.Win32Exception] {
        if ($_.Exception.GetBaseException().NativeErrorCode -notin @(5, 32)) { throw }
        Write-Host "Blocked $image"
        continue
      }
      try { $child.WaitForExit() } finally { $child.Dispose() }
      throw "Racing launch opened $image"
    }
  }
  [IO.Directory]::Move($Source, $Destination)
}`);
  assert.match(result, /Blocked Start.exe/);
  assert.match(result, /Blocked app\/Urd.Server.exe/);
  assert.equal(revision(root), 'output');
  await run(join(root, 'staged', 'Start.exe'), ['/d', '/c', 'exit'], { timeout: 5000 });
  assertNoPromotionScratch(root);
});

test('promotion leaves an unrecognized legacy layout or a junction untouched', windowsOnly, async (t) => {
  const root = fixture(t);
  mkdirSync(join(root, 'staged', 'custom'));
  await expectRefusal(replace(root), /unrecognized staged tree/i);
  assert.equal(revision(root), 'staged');
  renameSync(join(root, 'staged'), join(root, 'legacy'));
  symlinkSync(join(root, 'legacy'), join(root, 'staged'), 'junction');
  await expectRefusal(replace(root), /unrecognized staged tree/i);
  assert.equal(revision(root, 'legacy'), 'staged');
  assertNoPromotionScratch(root);
});

test('a failed promotion restores the previous tree and releases image reservations', windowsOnly, async (t) => {
  const root = fixture(t);
  await expectRefusal(replace(root, `function Move-StagedTree([string]$Source, [string]$Destination) {
  if ([IO.Path]::GetFileName($Source).StartsWith('staged-next-')) { throw 'induced rename failure' }
  [IO.Directory]::Move($Source, $Destination)
}`), /induced rename failure/);
  assert.equal(revision(root), 'staged');
  await run(join(root, 'staged', 'Start.exe'), ['/d', '/c', 'exit'], { timeout: 5000 });
  assertNoPromotionScratch(root);
});

test('a destination collision leaves the previous tree recoverable without clobbering the destination', windowsOnly, async (t) => {
  const root = fixture(t);
  await expectRefusal(replace(root, `function Move-StagedTree([string]$Source, [string]$Destination) {
  if ([IO.Path]::GetFileName($Source).StartsWith('staged-next-')) {
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    [IO.File]::WriteAllText((Join-Path $Destination 'collision'), 'untouched')
  }
  [IO.Directory]::Move($Source, $Destination)
}`), /Previous build remains at .*staged-previous-/is);
  const previous = readdirSync(root).filter((name) => name.startsWith('staged-'));
  assert.equal(previous.length, 1);
  assert.equal(revision(root, previous[0]), 'staged');
  assert.equal(readFileSync(join(root, 'staged', 'collision'), 'utf8'), 'untouched');
  assert.ok(!existsSync(join(root, 'staged', 'Start.exe')));
});

test('a second promoter cannot modify the staged tree', windowsOnly, async (t) => {
  const root = fixture(t);
  mkdirSync(join(root, 'builds'));
  const holder = powershell(root, `
$lease = [IO.File]::Open((Join-Path $env:URD_ROOT 'builds/staged-build.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
  . $env:URD_STAGE_SCRIPT
  try { Replace-StagedBuild $env:URD_ROOT (Join-Path $env:URD_ROOT 'output') }
  catch { if ($_ -notmatch 'Cannot reserve staged promotion') { throw }; Write-Host 'Blocked' }
} finally { $lease.Dispose() }`);
  assert.match(await holder, /Blocked/);
  assert.equal(revision(root), 'staged');
  assertNoPromotionScratch(root);
});
