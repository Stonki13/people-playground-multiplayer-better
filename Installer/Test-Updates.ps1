# Run after Package.ps1. This test never executes the game or modifies the Steam folder.
param([string]$Game="C:\Program Files (x86)\Steam\steamapps\common\People Playground")
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
$manager=Join-Path $root 'Release\PlayLink-Manager.exe'
$dir=Join-Path ([IO.Path]::GetTempPath()) ("PlayLink-Test-"+[guid]::NewGuid().ToString('N'))
$launcherDir=Join-Path ([IO.Path]::GetTempPath()) ("PlayLink-Launcher-"+[guid]::NewGuid().ToString('N'))
$plugin=Join-Path $dir 'Mods\PlayLink\plugins\PlayLink.dll'
$backup=Join-Path $dir 'Mods\PlayLink\previous.bin'
$expected=(Get-FileHash "$root\Release\PlayLink-27681857.dll").Hash
$managerHash=(Get-FileHash $manager).Hash
function Invoke-ManagerTest([string]$options,[int]$code=0,[string]$exe=$manager){
    $proc=Start-Process $exe -ArgumentList ('/quiet /game="'+$dir+'" '+$options) -WindowStyle Hidden -PassThru -Wait
    if($proc.ExitCode -ne $code){throw "Unexpected exit $($proc.ExitCode) for $options"}
}
function Assert-PluginHash([string]$hash){
    if((Get-FileHash $plugin).Hash -ne $hash){throw 'Unexpected plugin after update'}
}
New-Item "$dir\People Playground_Data\Managed","$dir\Contraptions",$launcherDir -ItemType Directory | Out-Null
$permanent=Join-Path $launcherDir 'PlayLink-Permanent.exe'
Copy-Item $manager $permanent
Set-Content "$permanent.old" 'stale'
try {
Write-Host "Test files in $dir"
New-Item "$dir\People Playground.exe" -ItemType File | Out-Null
Copy-Item "$Game\People Playground_Data\Managed\Assembly-CSharp.dll" "$dir\People Playground_Data\Managed"
Set-Content "$dir\config.json" 'settings'
Set-Content "$dir\Contraptions\example" 'save'
Set-Content "$dir\doorstop_config.ini" 'foreign'
Invoke-ManagerTest '' 1
if((Get-Content "$dir\doorstop_config.ini") -ne 'foreign'){throw 'Conflict overwritten'}
Remove-Item -LiteralPath "$dir\doorstop_config.ini"
Invoke-ManagerTest '' 0 $permanent
if(Test-Path "$permanent.old"){throw 'Stale .old file was not cleaned up on permanent launcher startup'}
if((Get-FileHash "$dir\Mods\PlayLink\PlayLink-Manager.exe").Hash -ne $managerHash){throw 'Installed manager hash mismatch'}
Assert-PluginHash $expected
Set-Content "$dir\fixture.cs" '[assembly:System.Reflection.AssemblyVersion("2.4.0.0")] public class Fixture {}'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:library "/out:$plugin" "$dir\fixture.cs"
if($LASTEXITCODE){throw 'Fixture compilation failed'}
$old=(Get-FileHash $plugin).Hash
Invoke-ManagerTest '' 0 $permanent
Assert-PluginHash $expected
Invoke-ManagerTest '/rollback'
Assert-PluginHash $old
Invoke-ManagerTest '/rollback'
Assert-PluginHash $expected
$bytes=[IO.File]::ReadAllBytes($backup)
$bytes[112]=$bytes[112] -bxor 8
[IO.File]::WriteAllBytes($backup,$bytes)
Invoke-ManagerTest '/rollback' 1
Assert-PluginHash $expected
Invoke-ManagerTest '/uninstall'
if(Test-Path $plugin){throw 'Uninstall failed'}
if((Get-Content "$dir\config.json") -ne 'settings' -or (Get-Content "$dir\Contraptions\example") -ne 'save'){throw 'Unrelated files changed'}
Write-Host 'PASS permanent launcher .old cleanup, conflict, install, upgrade, rollback, restore, corrupt backup, uninstall and user data'
} finally {
    Remove-Item $launcherDir -Recurse -Force -ErrorAction SilentlyContinue
}
