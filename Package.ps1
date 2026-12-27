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
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipOk=$false
for($attempt=1;$attempt -le 10;$attempt++){
  try{
    if(Test-Path $zip){Remove-Item $zip -Force -ErrorAction Stop}
    Compress-Archive -LiteralPath "$out\PlayLink-Manager.exe","$PSScriptRoot\README.md" -DestinationPath $zip -Force -ErrorAction Stop
    $archive=[System.IO.Compression.ZipFile]::OpenRead($zip)
    try{
      $names=$archive.Entries | ForEach-Object {$_.FullName}
      $exeEntry=$archive.Entries | Where-Object {$_.FullName -eq 'PlayLink-Manager.exe'}
      $readmeEntry=$archive.Entries | Where-Object {$_.FullName -eq 'README.md'}
      if(!$exeEntry -or $exeEntry.Length -le 0 -or !$readmeEntry -or $readmeEntry.Length -le 0){
        throw "Incomplete zip entries: $($names -join ', ')"
      }
    }finally{
      $archive.Dispose()
    }
    $zipOk=$true
    break
  }catch{
    if($attempt -eq 10){throw "Failed to create complete $zip after 10 attempts: $($_.Exception.Message)"}
    Start-Sleep -Milliseconds 500
  }
}
if(!$zipOk){throw "Failed to verify $zip"}
Get-FileHash "$out\PlayLink-Manager.exe","$out\PlayLink-27681857.dll",$zip | ForEach-Object {"$($_.Hash)  $(Split-Path $_.Path -Leaf)"}
