# Exercise the actual Inno extraction and reuse checks without touching the installed app.
param([string]$Compiler,[string]$Payload,[string]$Assets)
$ErrorActionPreference="Stop"
$Payload=(Resolve-Path $Payload).Path
$Assets=(Resolve-Path $Assets).Path
$test=New-Item -Type Directory (Join-Path $PWD ("bin\packtest-"+[guid]::NewGuid().ToString("N")))
try {
    $source=Get-Content installer/SimpleSyncRGB.iss -Raw
    $source=$source.Replace('AppId={{21D971E7-A1DA-481E-846F-22500CD4A353}',"AppId=Test$($test.Name)"+[Environment]::NewLine+"Uninstallable=no")
    $source=$source.Replace('..\SimpleSyncRGB.ico',"$PWD\SimpleSyncRGB.ico").Replace('{localappdata}\Programs\SimpleSyncRGB',"$test\app")
    $source=$source.Substring(0,$source.IndexOf('[Icons]'))+$source.Substring($source.IndexOf('[Code]'))
    $source=$source.Substring(0,$source.IndexOf('  if not StopSimpleSyncRGB()'))+"end;"
    $source=$source -replace "(?s)Required := True;\s*Downloads\.Add\(.*?Digest\);",@'
          if not FileCopy(ExpandConstant('{src}\') + 'SimpleSyncRGB-' + Name + '.zip',ExpandConstant('{tmp}\') + Name + '.zip',False) then RaiseException('Missing test component');
'@
    if($source.Contains('StopSimpleSyncRGB() then') -or $source.Contains('[Run]') -or !$source.Contains("Uninstallable=no") -or !$source.Contains("$test\app")){throw "Unsafe fixture"}
    $source|Set-Content "$test\test.iss"
    & $Compiler /Qp "/O$test" "/DPacks=$Payload-packs" "/DAppVersion=1.2.0" "/DPayload=$Payload" "$test\test.iss"
    if($LASTEXITCODE){throw 'Fixture compile failed'}
    function Invoke-PackInstall($Name){
        $p=Start-Process "$test\SimpleSyncRGB-Setup-x64.exe" -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=$test\$Name.log" -WindowStyle Hidden -Wait -PassThru
        if($p.ExitCode){throw "Test exit $($p.ExitCode), see $test\$Name.log"}
    }
    foreach($key in 'runtime','winui'){Copy-Item "$Assets\SimpleSyncRGB-$key.zip" "$test\SimpleSyncRGB-$key.zip"}
    Invoke-PackInstall 'fresh'
    foreach($key in 'runtime','winui'){
        foreach($line in Get-Content "$Payload-packs\$key.txt"){
            if((Get-FileHash -LiteralPath "$test\app\$($line.Substring(65))").Hash -ne $line.Substring(0,64)){throw 'Bad component'}
        }
        Rename-Item -LiteralPath "$test\SimpleSyncRGB-$key.zip" -NewName "$key.saved"
    }
    Invoke-PackInstall 'reuse'
    Set-Content "$test\app\coreclr.dll" 'corrupt'
    Copy-Item "$test\runtime.saved" "$test\SimpleSyncRGB-runtime.zip"
    Invoke-PackInstall 'repair'
    if((Get-FileHash "$test\app\coreclr.dll").Hash -ne (Get-FileHash "$Payload\coreclr.dll").Hash){throw 'Repair failed'}
    Write-Host 'Fresh install, no-download reuse and repair passed'
} finally {
    if($test.Parent.FullName -ne (Join-Path $PWD 'bin') -or $test.Name -notmatch '^packtest-[0-9a-f]{32}$' -or
       $test.LinkType -or $test.Parent.LinkType){throw 'Unexpected installer test directory'}
    Remove-Item -LiteralPath $test.FullName -Recurse -Force
}
