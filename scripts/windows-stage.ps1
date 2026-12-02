function Get-StageAttributes([string]$Path) {
  try { [IO.File]::GetAttributes($Path) }
  catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { $null }
}

function Get-StagedImages([string]$Stage) {
  $app = Join-Path $Stage 'app'
  $snapshot = Join-Path $Stage 'snapshot'
  $images = @((Join-Path $Stage 'Start.exe'), (Join-Path $app 'Urd.Server.exe'), (Join-Path $app 'Urd.Server.dll'))
  $unknown = "Unrecognized staged tree; it was left untouched: $Stage. Close it and move it aside before rebuilding."
  $directory = [IO.FileAttributes]::Directory
  $directoryOrLink = $directory -bor [IO.FileAttributes]::ReparsePoint
  foreach ($path in @($Stage, $app, $snapshot)) {
    if (((Get-StageAttributes $path) -band $directoryOrLink) -ne $directory) { throw $unknown }
  }
  # Older builds used the same layout. Do not infer ownership of a different layout (e.g. custom/app).
  if ([IO.Directory]::GetFileSystemEntries($Stage).Length -ne 3) { throw $unknown }
  foreach ($image in $images) {
    $attributes = Get-StageAttributes $image
    if ($null -eq $attributes -or ($attributes -band $directoryOrLink)) { throw $unknown }
  }
  $images
}

function Move-StagedTree([string]$Source, [string]$Destination) {
  # Rename to this exact path; never move into a directory that appeared at the destination.
  [IO.Directory]::Move($Source, $Destination)
}

function Remove-StageWork([string]$Path) {
  try {
    if ([IO.Directory]::Exists($Path)) { [IO.Directory]::Delete($Path, $true) }
  } catch {
    Write-Warning "Could not remove staged build files at '$Path': $_"
  }
}

function Replace-StagedBuild([string]$Root, [string]$Output) {
  $staged = Join-Path $Root 'staged'
  $id = [guid]::NewGuid().ToString('N')
  $next = Join-Path $Root "staged-next-$id"
  $previous = Join-Path $Root "staged-previous-$id"
  $builds = [IO.Directory]::CreateDirectory((Join-Path $Root 'builds')).FullName
  $guardDirectory = Join-Path $builds "staged-guards-$id"
  # Keep the lock file: deleting it after release can split concurrent owners.
  try {
    $lock = [IO.File]::Open((Join-Path $builds 'staged-build.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
  } catch {
    throw "Cannot reserve staged promotion in '$builds': $_"
  }
  $guards = @()
  try {
    $replacing = $null -ne (Get-StageAttributes $staged)
    if ($replacing) {
      $volume = Get-Volume -FilePath $Root
      if ($volume.FileSystemType -ne 'NTFS' -or $volume.DriveType -ne 'Fixed') {
        throw 'Replacing a stage requires a local fixed NTFS volume. Use Package.cmd on other volumes.'
      }
      $images = @(Get-StagedImages $staged)
    }
    # Prepare on the target volume before excluding launches of the old tree.
    Copy-Item -LiteralPath $Output -Destination $next -Recurse -Force
    if ($replacing) {
      [IO.Directory]::CreateDirectory($guardDirectory) | Out-Null
      foreach ($image in $images) {
        try {
          # An NTFS hard link shares the image's open state, but a handle opened outside
          # staged/ does not hold that directory open. Write access rejects mapped images;
          # withholding read/execute sharing rejects launches until the old names are gone.
          $link = Join-Path $guardDirectory ([IO.Path]::GetFileName($image) + '.lock')
          $target = [Management.Automation.WildcardPattern]::Escape($image)
          New-Item -ItemType HardLink -Path $link -Target $target | Out-Null
          $guards += [IO.File]::Open($link, 'Open', 'ReadWrite', 'Delete')
        } catch {
          throw "Staged image is in use or could not be reserved: '$image'. Close the staged build before retrying. $_"
        }
      }
      Move-StagedTree $staged $previous
    }
    try {
      Move-StagedTree $next $staged
    } catch {
      $promotionError = $_
      if ($replacing) {
        try { Move-StagedTree $previous $staged } catch {
          throw "Staged promotion failed and could not be restored. Previous build remains at '$previous'. Promotion: $promotionError. Restore: $_"
        }
      }
      throw $promotionError
    }
    if ($replacing) { Remove-StageWork $previous }
  } finally {
    foreach ($guard in $guards) { $guard.Dispose() }
    Remove-StageWork $guardDirectory
    Remove-StageWork $next
    $lock.Dispose()
  }
}
