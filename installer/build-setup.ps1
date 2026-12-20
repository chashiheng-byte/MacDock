# Builds the ONE installer: ..\release\MacDock-Setup.exe (C# v3.2 dock, icon embedded). Payload is gathered from the live mac-dock folder.
param([string]$Exe = "$env:LOCALAPPDATA\MacDock\MacDock.exe")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = (Resolve-Path "$PSScriptRoot\..").Path; $md = "$root\mac-dock"
& "$md\check-icon.ps1" $Exe; if ($LASTEXITCODE -ne 0) { throw "no icon" }
$out = "$root\release"; New-Item -ItemType Directory -Force $out | Out-Null
$tmp = "$PSScriptRoot\payload.zip"; if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -ErrorAction Stop }
$z = $null
$zipOk = $false
try {
    $z = [IO.Compression.ZipFile]::Open($tmp, 'Create')
    function Add($file, $name) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $file, $name, 'Optimal') }
    Add (Resolve-Path $Exe).Path 'bin/MacDock.exe'
    Add "$md\macdock.ico" 'bin/macdock.ico'
    foreach ($f in Get-ChildItem "$md\fonts" -File) { Add $f.FullName "bin/fonts/$($f.Name)" }
    foreach ($f in Get-ChildItem "$md\icons" -File) { Add $f.FullName "bin/icons/$($f.Name)" }
    foreach ($f in Get-ChildItem "$md\icons-dark" -File) { Add $f.FullName "bin/icons-dark/$($f.Name)" }
    # Wallpaper photographs are downloaded by the user; only their list and tiny previews ship.
    foreach ($n in 'catalog.tsv', 'CREDITS.txt') { Add "$md\photos\$n" "bin/photos/$n" }
    foreach ($f in Get-ChildItem "$md\photos\thumbs" -File) { Add $f.FullName "bin/photos/thumbs/$($f.Name)" }
    foreach ($d in 'icons','dark-icons') { foreach ($f in Get-ChildItem "$root\$d" -File) { Add $f.FullName "$d/$($f.Name)" } }
    $zipOk = $true
} finally {
    if ($z) { $z.Dispose() }
    if (-not $zipOk -and (Test-Path -LiteralPath $tmp)) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
}
$setup = "$out\MacDock-Setup.exe"
try {
    if (Test-Path -LiteralPath $setup) { Remove-Item -LiteralPath $setup -ErrorAction Stop }
    $cscOutput = & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ "/win32icon:$md\macdock.ico" "/win32manifest:$PSScriptRoot\setup.manifest" /r:System.Windows.Forms.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll "/resource:$tmp,payload.zip" "/out:$setup" "$PSScriptRoot\Setup.cs" 2>&1
    $cscExitCode = $LASTEXITCODE
    if ($cscOutput) { $cscOutput | ForEach-Object { Write-Host $_ } }
    if ($cscExitCode -ne 0 -or -not (Test-Path -LiteralPath $setup)) { throw "Installer compilation failed (csc exit code $cscExitCode)." }
} finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -ErrorAction Stop } }
& "$md\check-icon.ps1" "$out\MacDock-Setup.exe"
if ($LASTEXITCODE -ne 0) { throw "installer icon check failed (exit code $LASTEXITCODE)" }
"{0} MB -> $out\MacDock-Setup.exe" -f [math]::Round((Get-Item "$out\MacDock-Setup.exe").Length/1MB,1)
& "$PSScriptRoot\sign.ps1" "$out\MacDock-Setup.exe"
if ($LASTEXITCODE -ne 0) { throw "installer signing failed (exit code $LASTEXITCODE)" }
