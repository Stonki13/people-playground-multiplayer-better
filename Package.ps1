# Builds the plugin, the one-file installer and the ZIP into the Release folder.
param([string]$Game="C:\Program Files (x86)\Steam\steamapps\common\People Playground",
      [string]$Loader="$env:LOCALAPPDATA\PlayLinkPPG\27681857",
      [switch]$SkipPlugin)
$ErrorActionPreference='Stop'
if(!$SkipPlugin){& "$PSScriptRoot\Build.ps1" -Game $Game -Loader $Loader}
$plugin=Get-Content "$PSScriptRoot\Source\Session.cs" -Raw
if($plugin -notmatch '"PlayLink", "(\d+\.\d+)\.\d+"'){throw 'Plugin version not found'}
$version=$Matches[1]
if((Get-Content "$PSScriptRoot\Installer\Setup.cs" -Raw) -notmatch "Version = `"$([regex]::Escape($version))\."){throw 'Installer and plugin versions differ'}
$out="$PSScriptRoot\Release"
New-Item $out -ItemType Directory -Force | Out-Null
$framework="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$resources='PlayLink.dll','Launch.ps1','README.md' | ForEach-Object {"/resource:$PSScriptRoot\$_,$_"}
& "$framework\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu "/out:$out\PlayLink-Setup.exe" "/win32icon:$PSScriptRoot\Installer\PlayLink.ico" "/win32manifest:$PSScriptRoot\Installer\app.manifest" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Microsoft.CSharp.dll @resources "$PSScriptRoot\Installer\Setup.cs"
if($LASTEXITCODE){throw 'Installer build failed'}
$zip="$out\PlayLink-$version.zip"
Compress-Archive -LiteralPath "$PSScriptRoot\Play Multiplayer.cmd","$PSScriptRoot\Launch.ps1","$PSScriptRoot\PlayLink.dll","$PSScriptRoot\README.md" -DestinationPath $zip -Force
Get-FileHash "$out\PlayLink-Setup.exe",$zip | ForEach-Object {"$($_.Hash)  $(Split-Path $_.Path -Leaf)"}
