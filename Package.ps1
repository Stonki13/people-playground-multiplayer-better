# Builds the plugin, the one-file installer and the ZIP into the Release folder.
param([string]$Game="C:\Program Files (x86)\Steam\steamapps\common\People Playground",
      [string]$Loader,
      [switch]$SkipPlugin)
$ErrorActionPreference='Stop'
if(!$SkipPlugin){& "$PSScriptRoot\Build.ps1" -Game $Game -Loader $Loader}
$plugin=Get-Content "$PSScriptRoot\Source\Session.cs" -Raw
if($plugin -notmatch '"PlayLink", "(\d+\.\d+)\.\d+"'){throw 'Plugin version not found'}
$version=$Matches[1]
$pluginVersion=[Reflection.AssemblyName]::GetAssemblyName("$PSScriptRoot\PlayLink.dll").Version.ToString(3)
if(!$plugin.Contains('"PlayLink", "'+$pluginVersion+'"') -or !(Get-Content "$PSScriptRoot\Installer\Setup.cs" -Raw).Contains('Version = "'+$pluginVersion+'"')){throw 'Plugin metadata and manager versions differ'}
if((Get-Content "$PSScriptRoot\Installer\Setup.cs" -Raw) -notmatch "Version = `"$([regex]::Escape($version))\."){throw 'Installer and plugin versions differ'}
$out="$PSScriptRoot\Release"
New-Item $out -ItemType Directory -Force | Out-Null
$framework="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$resources='PlayLink.dll','README.md' | ForEach-Object {"/resource:$PSScriptRoot\$_,$_"}
& "$framework\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu "/out:$out\PlayLink-Setup.exe" "/win32icon:$PSScriptRoot\Installer\PlayLink.ico" "/win32manifest:$PSScriptRoot\Installer\app.manifest" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll /reference:System.Web.Extensions.dll @resources "$PSScriptRoot\Installer\Setup.cs" "$PSScriptRoot\Installer\Updates.cs" "$PSScriptRoot\Installer\Window.cs"
if($LASTEXITCODE){throw 'Installer build failed'}
Copy-Item "$out\PlayLink-Setup.exe" "$out\PlayLink-Manager.exe" -Force
Copy-Item "$PSScriptRoot\PlayLink.dll" "$out\PlayLink-27681857.dll" -Force
$zip="$out\PlayLink-$version.zip"
Compress-Archive -LiteralPath "$out\PlayLink-Manager.exe","$PSScriptRoot\README.md" -DestinationPath $zip -Force
Get-FileHash "$out\PlayLink-Manager.exe","$out\PlayLink-27681857.dll",$zip | ForEach-Object {"$($_.Hash)  $(Split-Path $_.Path -Leaf)"}
