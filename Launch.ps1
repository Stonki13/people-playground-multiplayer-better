param([string]$Game,[switch]$PrepareOnly)
$ErrorActionPreference='Stop'
if(!$Game){
    $steam=(Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if(!$steam){$steam="${env:ProgramFiles(x86)}\Steam"}
    $roots=@($steam)
    foreach($line in (Get-Content "$steam\steamapps\libraryfolders.vdf" -ErrorAction SilentlyContinue)){
        if($line -match '"path"\s+"([^"]+)"'){$roots+=$Matches[1].Replace('\\','\')}
    }
    foreach($root in $roots){
        $path=Join-Path $root 'steamapps\common\People Playground'
        if(Test-Path "$path\People Playground.exe"){$Game=$path;break}
    }
}
if(!$Game){throw 'Install People Playground in Steam first or pass -Game with its folder.'}
$assembly='People Playground_Data\Managed\Assembly-CSharp.dll'
$expected='D27C34AE29805CD1EBC4419F8C6BA3621357C7BA38FF16706FB6E85674DD1D97'
if((Get-FileHash -LiteralPath "$Game\$assembly").Hash -ne $expected){throw 'This release needs the unmodified Steam build 27681857 (1.28.81).'}
$cache=Join-Path $env:LOCALAPPDATA 'PlayLinkPPG'
$target=Join-Path $cache '27681857'
New-Item $cache -ItemType Directory -Force | Out-Null
if(!(Test-Path "$target\.playlink")){
    if(Test-Path $target){throw "Unexpected existing folder $target"}
    $zip=Join-Path $cache 'BepInEx-5.4.23.2.zip'
    if(!(Test-Path $zip)){
        Write-Host 'Downloading BepInEx 5.4.23.2 from GitHub...'
        $tmp="$zip.$([guid]::NewGuid()).part"
        Invoke-WebRequest 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x64_5.4.23.2.zip' -UseBasicParsing -OutFile $tmp
        Move-Item -LiteralPath $tmp -Destination $zip
    }
    if((Get-FileHash $zip).Hash -ne 'F752CE4E838F4C305B9DA1404B6745F2CFF23B8BFD494F79F0C84D0A01F59B46'){throw "Loader checksum mismatch. Check $zip"}
    Write-Host 'Preparing independent game folder...'
    $stage=Join-Path $cache ([guid]::NewGuid().ToString())
    Expand-Archive -LiteralPath $zip -DestinationPath $stage
    foreach($name in 'People Playground.exe','UnityPlayer.dll','MonoBleedingEdge','People Playground_Data','steam_appid.txt'){
        Copy-Item -LiteralPath (Join-Path $Game $name) -Destination $stage -Recurse
    }
    New-Item "$stage\BepInEx\plugins" -ItemType Directory -Force | Out-Null
    New-Item "$stage\.playlink" -ItemType File | Out-Null
    Move-Item -LiteralPath $stage -Destination $target
}
if((Get-FileHash "$target\$assembly").Hash -ne $expected){throw 'Game copy has changed. Check the PlayLinkPPG folder.'}
if(!(Test-Path "$PSScriptRoot\PlayLink.dll")){throw 'Build the plugin with Build.ps1 or use the compiled PlayLink ZIP from GitHub Releases.'}
Copy-Item -LiteralPath "$PSScriptRoot\PlayLink.dll" -Destination "$target\BepInEx\plugins\PlayLink.dll" -Force
Write-Host 'PlayLink ready. Open a map and press F4 to toggle the multiplayer panel.'
if(!$PrepareOnly){Start-Process -FilePath "$target\People Playground.exe" -WorkingDirectory $target}
