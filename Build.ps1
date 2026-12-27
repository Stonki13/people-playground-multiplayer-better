param([string]$Game="C:\Program Files (x86)\Steam\steamapps\common\People Playground",[string]$Loader)
$ErrorActionPreference="Stop"
$managed=Join-Path $Game 'People Playground_Data\Managed'
$core=if($Loader){Join-Path $Loader 'BepInEx\core'}else{Join-Path $Game 'Mods\PlayLink\core'}
$refs= 'mscorlib','System','System.Core','netstandard','UnityEngine','UnityEngine.CoreModule','UnityEngine.Physics2DModule','UnityEngine.IMGUIModule','UnityEngine.InputLegacyModule','UnityEngine.AudioModule','UnityEngine.ParticleSystemModule','Facepunch.Steamworks.Win64','UnityEngine.TextRenderingModule','UnityEngine.UI','Assembly-CSharp','Assembly-CSharp-firstpass','ModModels' | ForEach-Object { "/reference:$managed\$_.dll" }
$refs+="/reference:$core\BepInEx.dll"
$refs+="/reference:$core\0Harmony.dll"
$sdk=dotnet --version
$csc=Join-Path (Split-Path (Get-Command dotnet.exe).Source) "sdk\$sdk\Roslyn\bincore\csc.dll"
[array]$files=(Get-ChildItem "$PSScriptRoot\Source\*.cs").FullName
$out="$PSScriptRoot\PlayLink.dll"
dotnet $csc /nologo /target:library /optimize+ /nostdlib "/out:$out" @refs @files
if($LASTEXITCODE){throw 'Compilation failed'}
