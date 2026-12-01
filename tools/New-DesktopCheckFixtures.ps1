#requires -Version 7.2
<#
.SYNOPSIS
Creates disposable folders for the File Organizer desktop check (docs/DESKTOP-CHECK.md).

.DESCRIPTION
Inputs: -Root, a parent folder for this run (default D:\LimitedUnderground\Build\fo-desktop-check).
Outputs: a new dated folder under -Root holding a marked profile folder, Left and Right test
folders, an empty folder, a nested folder, a 5,000-file folder, a junction and a folder the
current user cannot read. It prints the exact launch command and the paths to type.
It never touches anything outside the new dated folder. Exit code 0 on success.
To remove the run later, first give back read access to the denied folder
(icacls "<path>" /remove:d "$env:USERNAME"), then move the dated folder to the Deleted folder.
#>
param(
    [string]$Root = 'D:\LimitedUnderground\Build\fo-desktop-check',
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$run = Join-Path ([IO.Path]::GetFullPath($Root)) (Get-Date -Format 'yyyyMMdd-HHmmss')
if (Test-Path -LiteralPath $run) { throw "Run folder already exists: $run" }
[IO.Directory]::CreateDirectory($run) | Out-Null
[IO.File]::WriteAllText((Join-Path $run '.file-organizer-smoke-root'), 'File Organizer disposable validation')

function New-File([string]$Path, [int]$Bytes, [datetime]$Modified) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    $data = [byte[]]::new($Bytes)
    [Random]::new($Bytes).NextBytes($data)
    [IO.File]::WriteAllBytes($Path, $data)
    [IO.File]::SetLastWriteTimeUtc($Path, $Modified.ToUniversalTime())
}

$base = [datetime]::new(2026, 1, 15, 12, 0, 0, [DateTimeKind]::Utc)
$left = Join-Path $run 'Left'
$right = Join-Path $run 'Right'
New-File (Join-Path $left 'alpha.txt') 300 $base.AddDays(-3)
New-File (Join-Path $left 'bravo.bin') 50000 $base.AddDays(-1)
New-File (Join-Path $left 'Charlie.dat') 7 $base.AddDays(-7)
New-File (Join-Path $left 'Nested\Level2\Level3\deep.txt') 12 $base
New-File (Join-Path $left 'Nested\sibling.txt') 34 $base
New-File (Join-Path $left 'Branch B\other.txt') 56 $base
[IO.Directory]::CreateDirectory((Join-Path $left 'Empty')) | Out-Null
New-File (Join-Path $right 'right-small.txt') 10 $base.AddDays(-2)
New-File (Join-Path $right 'right-large.bin') 900000 $base.AddDays(-5)
New-File (Join-Path $right 'right-medium.txt') 4000 $base.AddDays(-9)
New-File (Join-Path $right 'Right folder\inside.txt') 1 $base

$large = Join-Path $left 'Large 5000'
[IO.Directory]::CreateDirectory($large) | Out-Null
for ($index = 0; $index -lt 5000; $index++) {
    [IO.File]::WriteAllText((Join-Path $large ('file-{0:D4}.txt' -f $index)), "$index")
}

$junction = Join-Path $left 'Link to Right'
New-Item -ItemType Junction -Path $junction -Target $right | Out-Null

$denied = Join-Path $left 'Denied'
[IO.Directory]::CreateDirectory($denied) | Out-Null
New-File (Join-Path $denied 'hidden.txt') 5 $base
& icacls.exe $denied /deny "${env:USERNAME}:(OI)(CI)(RX)" | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not deny read access; mark check 15 Blocked.' }

$profile = Join-Path $run 'profile'
$exe = Join-Path $projectRoot "src\FileOrganizer.Desktop\bin\$Configuration\net10.0\FileOrganizer.Desktop.exe"
$summary = [ordered]@{
    'Run folder' = $run
    'Left' = $left
    'Right' = $right
    'Nested' = (Join-Path $left 'Nested\Level2\Level3')
    'Missing (does not exist)' = (Join-Path $left 'Missing')
    'Denied' = $denied
    'Junction' = $junction
    'Large' = $large
    'Launch' = "& '$exe' --smoke-test --data-root '$profile' --stay-open"
}
$summary.GetEnumerator() | ForEach-Object { '{0,-26} {1}' -f $_.Key, $_.Value }
$summary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'paths.json') -Encoding utf8
if (-not (Test-Path -LiteralPath $exe)) { Write-Warning "Build $Configuration first: $exe is missing." }
