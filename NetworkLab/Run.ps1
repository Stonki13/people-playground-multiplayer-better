param([string]$Game="C:\Program Files (x86)\Steam\steamapps\common\People Playground",
      [string]$LabRoot=(Join-Path ([IO.Path]::GetTempPath()) "PlayLink-$([guid]::NewGuid())"),
      [ValidateSet('actions','world','builds','feel','drag')][string[]]$Scenario=@('actions','world','builds','feel','drag'),
      [ValidateRange(0,254)][int]$Slot=0, # Different slots can run at the same time.
      [string]$Plugin)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
if(!$Plugin){$Plugin="$root\PlayLink.dll"}
if(Test-Path $LabRoot){throw "Use a fresh lab folder to avoid stale session data."}
if(!(Test-Path $Plugin)){throw "Build PlayLink.dll first."}
$core=Join-Path $Game 'Mods\PlayLink\core'
if(!(Test-Path "$core\BepInEx.dll")){$core=Join-Path $Game 'BepInEx\core'}
if(!(Test-Path "$core\BepInEx.dll")){throw "Install PlayLink first."}
New-Item $LabRoot -ItemType Directory | Out-Null
$LabRoot=(Resolve-Path $LabRoot).Path
Write-Host "Keeping test copies and logs in $LabRoot"
$managed=Join-Path $Game 'People Playground_Data\Managed'
$refs='mscorlib','System','System.Core','netstandard','UnityEngine','UnityEngine.CoreModule','UnityEngine.AudioModule','UnityEngine.Physics2DModule','UnityEngine.ParticleSystemModule','UnityEngine.UI','UnityEngine.UIModule','Assembly-CSharp','Assembly-CSharp-firstpass' | ForEach-Object { "/reference:$managed\$_.dll" }
$refs+="/reference:$core\BepInEx.dll"
$refs+="/reference:$core\0Harmony.dll"
$sdk=dotnet --version
$csc=Join-Path (Split-Path (Get-Command dotnet.exe).Source) "sdk\$sdk\Roslyn\bincore\csc.dll"
[array]$sources=(Get-ChildItem "$PSScriptRoot\*.cs").FullName
dotnet $csc /nologo /target:library /optimize+ /nostdlib "/out:$LabRoot\Lab.dll" @refs @sources
if($LASTEXITCODE){throw 'Lab build failed'}
foreach($name in $Scenario){foreach($role in 'host','guest'){
    $dir="$LabRoot\$name\$role"
    New-Item "$dir\Mods\PlayLink\plugins" -ItemType Directory -Force | Out-Null
    foreach($part in 'People Playground.exe','UnityPlayer.dll','MonoBleedingEdge','People Playground_Data','steam_appid.txt','winhttp.dll','doorstop_config.ini'){
        Copy-Item -LiteralPath (Join-Path $Game $part) -Destination $dir -Recurse
    }
    Copy-Item -LiteralPath $core -Destination "$dir\Mods\PlayLink" -Recurse
    (Get-Content "$dir\doorstop_config.ini" -Raw).Replace('target_assembly=BepInEx\core','target_assembly=Mods\PlayLink\core') | Set-Content "$dir\doorstop_config.ini" -Encoding ASCII
    Copy-Item -LiteralPath $Plugin -Destination "$dir\Mods\PlayLink\plugins\PlayLink.dll"
    Copy-Item -LiteralPath "$LabRoot\Lab.dll" -Destination "$dir\Mods\PlayLink\plugins"
}}
$processes=@()
try{
    foreach($name in $Scenario){foreach($role in 'host','guest'){
        $dir="$LabRoot\$name\$role"
        $processes+=Start-Process -FilePath "$dir\People Playground.exe" -WorkingDirectory $dir -WindowStyle Hidden -PassThru -ArgumentList "-batchmode -nosound -logFile run.log -screen-width 640 -screen-height 480 -lab-$name -lab-address=127.0.$Slot.$(1+[array]::IndexOf(@('actions','world','builds','feel','drag'),$name))"
    }}
    $limit=(Get-Date).AddSeconds(180)
    foreach($process in $processes){
        if(!$process.WaitForExit([Math]::Max(1,[int]($limit-(Get-Date)).TotalMilliseconds))){throw 'Game test timed out'}
    }
}finally{
    foreach($process in $processes){if(!$process.HasExited){$process.Kill()}}
}
function Read-Number($line,$field){
    if($line -notmatch "\b$field=([-0-9.,E]+)"){throw "Missing $field in: $line"}
    [double]::Parse($Matches[1].Replace(',','.'),[Globalization.CultureInfo]::InvariantCulture)
}
$logs=@{}
$problems=@()
foreach($name in $Scenario){foreach($role in 'host','guest'){
    $text=Get-Content "$LabRoot\$name\$role\run.log"
    $logs["$name/$role"]=@($text | Where-Object {$_ -like 'LAB *'})
    Write-Host "--- $name $role"
    $logs["$name/$role"] | Out-Host
    if($logs["$name/$role"] -notcontains 'LAB finished'){$problems+="Incomplete $name $role run"}
    $broken=@($text | Where-Object {$_ -match 'Sync failed|Link overloaded|Exception:'})
    if($broken){$problems+="$name $role reported: $($broken[0])"}
}}
if($Scenario -contains 'actions'){
    foreach($role in 'host','guest'){foreach($k in 0..2){
        $results=$logs["actions/$role"]
        $status=$results | Where-Object {$_ -like "LAB k=$k ms=*"}
        $drag=$results | Where-Object {$_ -like "LAB k=$k hold=*"}
        if($status -notmatch 'spawned=7 fired=6 wire=1 cut=0' -or $status -notmatch 'held=-1 ' -or $status -notmatch "count=$($k*7+10)$"){$problems+="Action mismatch on $role profile $k"}
        if($role -eq 'guest' -and $status -notmatch "repairs=$($k+1) "){$problems+="Replica recovery failed in profile $k"}
        if(!$drag -or (Read-Number $drag 'error') -gt 0.001){$problems+="Grab drift on $role profile $k"}
    }}
    $motion=$logs['actions/guest'] | Where-Object {$_ -like 'LAB dynamic*'}
    if(!$motion -or (Read-Number $motion 'samples') -lt 1 -or (Read-Number $motion 'max') -gt 0.001){$problems+='Moving wire mismatch'}
}
if($Scenario -contains 'world'){
    $results=$logs['world/guest']
    $wires=$results | Where-Object {$_ -like 'LAB wires=*'}
    foreach($k in 0..2){
        $motion=$results | Where-Object {$_ -like "LAB motion k=$k *"}
        if(!$motion -or (Read-Number $motion 'jump') -gt 0.2){$problems+="Remote motion jumps in profile $k"}
    }
    if(!$wires -or (Read-Number $wires 'wires') -ne 10 -or (Read-Number $wires 'gap') -gt 0.001){$problems+='Wire ends left their bodies'}
    if($results -notcontains 'LAB menu live=True resumed=True nativeBlocked=True spring=True'){$problems+='Guest menu, selection or spring check failed'}
    if(!($logs['world/host'] -like 'LAB menu live=True resumed=True*')){$problems+='Host menu froze time'}
    foreach($role in 'host','guest'){
        if($logs["world/$role"] -notcontains 'LAB resize=True temperature=31'){$problems+="Resize or environment edit mismatch on $role"}
        if($logs["world/$role"] -notcontains 'LAB group=True'){$problems+="Group drag mismatch on $role"}
        if($logs["world/$role"] -notcontains 'LAB appearance=True'){$problems+="Sprite mismatch on $role"}
        if($logs["world/$role"] -notcontains 'LAB copy=2 moved=True rotated=True'){$problems+="Paste or paused move failed on $role"}
        if($logs["world/$role"] -notcontains 'LAB edits frozen=True undone=True cleared=True respawn=1'){$problems+="Guest controls failed on $role"}
        if($logs["world/$role"] -notcontains 'LAB linked=True'){$problems+="Flipped paste or spring attachment failed on $role"}
        if(!($logs["world/$role"] -like 'LAB parity parts=2 wires=1 blasts=1 env=True')){$problems+="Guest paste, blast or weather mismatch on $role"}
    }
    $hotfixGuest=$results | Where-Object {$_ -like 'LAB hotfix *'}
    if(!$hotfixGuest -or $hotfixGuest -notmatch 'wallStay=True stretchStay=True slowSmooth=True wallPinOK=True goreOK=True laserOK=True motorOK=True debrisOK=True debrisDragOK=True shatterOK=True metronomeOK=True pauseSingleOK=True selectionOK=True secretGunOK=True machineryOK=True clearDebrisOK=True flipOK=True'){$problems+="Hotfix check failed on guest: $hotfixGuest"}
    $hotfixHost=$logs['world/host'] | Where-Object {$_ -like 'LAB hotfix *'}
    if(!$hotfixHost -or $hotfixHost -notmatch 'wallStay=True stretchStay=True slowSmooth=True wallPinOK=True goreOK=True laserOK=True motorOK=True debrisOK=True debrisDragOK=True shatterOK=True metronomeOK=True pauseSingleOK=True selectionOK=True secretGunOK=True machineryOK=True clearDebrisOK=True flipOK=True'){$problems+="Hotfix check failed on host: $hotfixHost"}
    $state=$results | Where-Object {$_ -like 'LAB world *'}
    if(!$state -or (Read-Number $state 'differs') -ne 0 -or (Read-Number $state 'wounds') -lt 1){$problems+='Worlds differ'}
    else{foreach($field in 'position','angle','health','wound'){if((Read-Number $state $field) -gt $(if($field -eq 'health'){0.1}else{0.01})){$problems+="Worlds differ in $field"}}}
}
if($Scenario -contains 'builds'){
    $results=$logs['builds/guest']
    foreach($k in 0..3){
        $motion=$results | Where-Object {$_ -like "LAB lowfps k=$k *"}
        if(!$motion -or (Read-Number $motion 'frozen') -gt 0.08 -or (Read-Number $motion 'jump') -gt 0.25){$problems+="Motion stutters with a slow host in window $k"}
    }
    foreach($role in 'host','guest'){
        $lines=$logs["builds/$role"]
        if(!($lines -like 'LAB people settled alive=15/15 *')){$problems+="People in a build died on $role"}
        if(!($lines -like 'LAB format lost=0 *')){$problems+="A guest paste loses saved values on $role"}
    }
    $loadHost=$logs['builds/host'] | Where-Object {$_ -like 'LAB load *'}
    if(!$loadHost -or (Read-Number $loadHost 'bodies') -lt 350 -or (Read-Number $loadHost 'stateBytes') -ge 2000){$problems+="Heavy-world delta state check failed: $loadHost"}
    $crowdGuest=$logs['builds/guest'] | Where-Object {$_ -like 'LAB crowd *'}
    if(!$crowdGuest -or (Read-Number $crowdGuest 'posErr') -ge 0.15){$problems+="Heavy-world crowd drag/motion check failed: $crowdGuest"}
}
if($Scenario -contains 'feel'){
    $most=0.12,0.35,0.6,0.25
    foreach($k in 0..3){
        $late=$logs['feel/guest'] | Where-Object {$_ -like "LAB late k=$k *"}
        if(!$late -or (Read-Number $late 'error') -gt $most[$k]){$problems+="Guest is behind or off in window ${k}: $late"}
        if($k -in 0,3 -and $late -and (Read-Number $late 'late') -gt (Read-Number $late 'trip')+20){$problems+="Guest adds delay in window ${k}: $late"}
    }
    $ends=foreach($role in 'host','guest'){$logs["feel/$role"] | Where-Object {$_ -like 'LAB feel *'}}
    if($ends.Count -ne 2){$problems+='Feel run is incomplete'}
    else{
        if([Math]::Abs((Read-Number $ends[0] 'creeper')-(Read-Number $ends[1] 'creeper')) -gt 0.005){$problems+='Slow movement drifts apart'}
        if($ends[1] -notmatch 'frozen=False'){$problems+='A short state change got stuck'}
        foreach($end in $ends){if((Read-Number $end 'scale') -ne 1){$problems+='Guest resized without permission'}}
    }
}
if($Scenario -contains 'drag'){
    # Metres off from what the host's physics makes of the same mouse movement. 3.2.3 was 0.8 off on the normal connection.
    $most=@{loose=0.25;heavy=0.25;tied=0.25;group=0.25;turned=0.25;frozen=0.01;floor=0.4;head=0.6;foot=0.5;push=0.2;cut=0.8;gone=0.6;crowd=0.4}
    foreach($k in 0..16){
        $line=$logs['drag/guest'] | Where-Object {$_ -like "LAB drag k=$k *"}
        if(!$line){$problems+="Drag case $k is missing";continue}
        $kind=($line -split ' ')[3]
        if($most[$kind] -and (Read-Number $line 'error') -gt $most[$kind]*$(if($k -lt 9){1}else{1.8})){$problems+="Dragging is off: $line"}
        if((Read-Number $line 'leap') -gt 0.5){$problems+="Dragging jumps: $line"}
        if($kind -in 'loose','heavy','head','foot','turned' -and (Read-Number $line 'start') -gt 110){$problems+="Dragging starts late: $line"}
    }
}
if($problems){throw ($problems -join '; ')}
Write-Host 'PASS two-player network lab'
