param(
  [string]$PackagePath = (Split-Path -Parent $MyInvocation.MyCommand.Path)
)
$ErrorActionPreference = 'Stop'
$PackagePath = [IO.Path]::GetFullPath($PackagePath)
$Manifest = Join-Path $PackagePath 'SHA256SUMS.txt'
if (-not (Test-Path -LiteralPath $Manifest -PathType Leaf)) { throw "Missing SHA256SUMS.txt in $PackagePath" }

$expected = @{}
foreach ($line in Get-Content -LiteralPath $Manifest) {
  if ([string]::IsNullOrWhiteSpace($line)) { continue }
  if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { throw "Malformed SHA256SUMS line: $line" }
  $hash = $Matches[1]
  $rel = $Matches[2].Replace('/', [IO.Path]::DirectorySeparatorChar)
  if ([IO.Path]::IsPathRooted($rel) -or $rel.Split([IO.Path]::DirectorySeparatorChar) -contains '..') { throw "Unsafe manifest path: $rel" }
  $full = [IO.Path]::GetFullPath((Join-Path $PackagePath $rel))
  $prefix = $PackagePath.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
  if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Manifest path escapes package: $rel" }
  if ($expected.ContainsKey($rel)) { throw "Duplicate manifest path: $rel" }
  $expected[$rel] = $hash
}
if ($expected.Count -eq 0) { throw 'SHA256SUMS.txt contains no entries.' }

foreach ($rel in $expected.Keys) {
  $full = Join-Path $PackagePath $rel
  if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { throw "Missing package file: $rel" }
  $actual = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
  if ($actual -ne $expected[$rel]) { throw "SHA256 mismatch: $rel" }
}

$actualFiles = Get-ChildItem -LiteralPath $PackagePath -File -Recurse | ForEach-Object {
  $_.FullName.Substring($PackagePath.Length + 1)
} | Where-Object { $_ -ne 'SHA256SUMS.txt' }
foreach ($rel in $actualFiles) {
  if (-not $expected.ContainsKey($rel)) { throw "Unmanifested package file: $rel" }
}
if ($actualFiles.Count -ne $expected.Count) { throw "Manifest/file count mismatch: manifest=$($expected.Count) files=$($actualFiles.Count)" }

Write-Host "PACKAGE VERIFY PASS ($($expected.Count) files)" -ForegroundColor Green
