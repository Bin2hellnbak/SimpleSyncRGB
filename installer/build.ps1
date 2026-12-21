param([string]$Compiler = 'ISCC.exe', [string]$Output = 'bin\Setup', [switch]$Online, [string]$Previous, [switch]$SkipAura, [switch]$CheckPacks)
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
$scratch=$null
try {
    if($CheckPacks -and (!$Online -or $Previous)){throw 'Use -CheckPacks with -Online and no previous inventory'}
    & (Join-Path $PSScriptRoot 'icue.ps1')
    $version = ([xml](Get-Content SimpleSyncRGB.csproj -Raw)).Project.PropertyGroup.Version
    $scratch = Join-Path $PWD ("bin\publish-" + [guid]::NewGuid().ToString('N'))
    $payload = Join-Path $scratch 'app'
    $out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    dotnet publish SimpleSyncRGB.csproj -c Release -r win-x64 --self-contained true -p:WindowsAppSDKSelfContained=true -o $payload
    if ($LASTEXITCODE) { throw 'Windows publish failed' }
    foreach ($file in @('SimpleSyncRGB.exe','SimpleSyncRGB.pri','App.xbf','SimpleSyncRGB.ico','coreclr.dll','Microsoft.UI.Xaml.dll','Microsoft.UI.pri')) {
        if (!(Test-Path -LiteralPath (Join-Path $payload $file))) { throw "Missing $file" }
    }
    $options=@()
    if($Online){
        if(Get-ChildItem $out -Filter 'SimpleSyncRGB-*.zip'){throw 'Use an empty online output directory'}
        $stage=& "$PSScriptRoot\packs.ps1" -Payload $payload -Output $out -Version $version -Previous $Previous
        $options+=("/DPacks=$stage")
    }
    & $Compiler @options /Qp "/O$out" "/DAppVersion=$version" "/DPayload=$payload" "$PSScriptRoot\SimpleSyncRGB.iss"
    if ($LASTEXITCODE) { throw 'Inno Setup failed' }
    Get-FileHash (Join-Path $out 'SimpleSyncRGB-Setup-x64.exe')
    if($CheckPacks){
        & "$PSScriptRoot\..\tests\check_packs.ps1" -Compiler $Compiler -Payload $payload -Assets $out
    }
    if($SkipAura){return}
    # Compile the isolated Aura service against Windows' built-in .NET Framework.
    $aura=Join-Path $scratch 'Aura'
    New-Item -ItemType Directory -Path $aura -Force | Out-Null
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x86 /optimize+ /target:winexe "/out:$aura\DeskLinkAura.exe" /reference:System.ServiceProcess.dll /reference:Microsoft.CSharp.dll installer\AuraHost.cs Rainbow.cs
    if ($LASTEXITCODE) { throw 'Aura service build failed' }
    & $Compiler /Qp "/O$out" "/DAppVersion=$version" "/DPayload=$aura" "$PSScriptRoot\Aura.iss"
    if ($LASTEXITCODE) { throw 'Aura setup failed' }
    $direct=Join-Path $out 'SimpleSyncRGB-Aura-Setup.exe'
    "$((Get-FileHash $direct).Hash)  SimpleSyncRGB-Aura-Setup.exe" | Set-Content "$direct.sha256" -Encoding ascii
} finally {
    try {
        if($scratch -and (Test-Path -LiteralPath $scratch)){
            $dir=Get-Item -LiteralPath $scratch
            if($dir.Parent.FullName -ne (Join-Path $PWD 'bin') -or $dir.Name -notmatch '^publish-[0-9a-f]{32}$' -or
               $dir.LinkType -or $dir.Parent.LinkType){throw 'Unexpected publish directory'}
            Remove-Item -LiteralPath $dir.FullName -Recurse -Force
        }
    } finally {Pop-Location}
}
