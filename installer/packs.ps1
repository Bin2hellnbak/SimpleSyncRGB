# Split the online installer into independently reusable, hash-checked components.
# The release workflow supplies the preceding index when one exists.
param($Payload,$Output,$Version,$Previous)
$ErrorActionPreference='Stop'
$old=@{}
if($Previous){$old=Get-Content -LiteralPath $Previous -Raw|ConvertFrom-Json -AsHashtable}
$index=[ordered]@{}
$packs=@{runtime=@();winui=@()}
$files=Get-ChildItem -LiteralPath $Payload -Recurse -File | Where-Object Extension -ne '.pdb'
foreach($f in $files){
    $name=[IO.Path]::GetRelativePath($Payload,$f.FullName)
    if($name -in 'SimpleSyncRGB.exe','SimpleSyncRGB.dll','SimpleSyncRGB.deps.json','SimpleSyncRGB.runtimeconfig.json','SimpleSyncRGB.ico','SimpleSyncRGB.pri','App.xbf'){continue}
    if($name -match '[^a-zA-Z0-9 _.\\()-]'){throw "Unexpected release filename $name"}
    $key=if($name -match '^(System\.|Microsoft\.(AspNetCore|Extensions|Net|CSharp|VisualBasic|Win32)|core|clr|host|mscor|netstandard|WindowsBase|createdump|msquic|dbg|mscord)'){'runtime'}else{'winui'}
    $packs[$key]+=$name
}
$stage=New-Item -Type Directory -Path "$Payload-packs"
$code=@()
$entries=@()
foreach($key in 'runtime','winui'){
    $paths=$packs[$key]|Sort-Object
    if(!$paths){throw "Empty pack $key"}
    $lines=@(foreach($name in $paths){"$((Get-FileHash -LiteralPath "$Payload\$name").Hash) $name"})
    $inputs=$lines -join '|'
    $id=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($inputs)))
    $prior=$old[$key]
    if($prior.id -ceq $id -and $prior.version -cmatch '^\d+\.\d+\.\d+$' -and
       $prior.hash -cmatch '^[A-F0-9]{64}$' -and $prior.size -is [long] -and $prior.size -gt 0 ){
        $item=$prior
        Write-Host "Reusing $key from $($item.version)"
    }else{
        $zip="$Output\SimpleSyncRGB-$key.zip"
        $archive=[IO.Compression.ZipFile]::Open($zip,'Create')
        $size=0L
        try{
            foreach($name in $paths){
                $source="$Payload\$name"
                $size+=(Get-Item -LiteralPath $source).Length
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$source,$name.Replace('\','/'),'SmallestSize')
            }
        }finally{$archive.Dispose()}
        $item=@{id=$id;version=$Version;hash=(Get-FileHash $zip).Hash;size=$size}
    }
    $index[$key]=$item
    $lines|Set-Content "$stage\$key.txt" -Encoding ascii
    $entries+="Source: ""$stage\$key.txt""; Flags: dontcopy"
    $entries+="Source: ""{tmp}\$key.zip""; DestDir: ""{app}""; ExternalSize: $($item.size); Hash: $($item.hash); Flags: external extractarchive recursesubdirs ignoreversion; Check: FileExists(ExpandConstant('{tmp}\$key.zip'))"
    $code+="    EnsurePack('$key', '$($item.version)', '$($item.hash)');"
}
$index|ConvertTo-Json|Set-Content "$Output\SimpleSyncRGB-packs.json" -Encoding utf8
$entries|Set-Content "$stage\files.iss"
$code|Set-Content "$stage\prepare.iss"
return $stage.FullName
