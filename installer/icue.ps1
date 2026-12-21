# Get the x64 redistributable from Corsair's pinned SDK archive.
$ErrorActionPreference='Stop'
$target=Join-Path $PSScriptRoot '..\obj\icue'
$dll=Join-Path $target 'iCUESDK.x64_2019.dll'
$expected='D72FD819B91FD1D3B0C3DB2EA17A47DCFE3B38E26269AA967ECFEE10D2E93884'
if ((Test-Path $dll) -and (Get-FileHash $dll).Hash -eq $expected) { return }
New-Item -ItemType Directory -Path $target -Force | Out-Null
$zip=Join-Path $target 'sdk.zip'
Invoke-WebRequest -UseBasicParsing 'https://github.com/CorsairOfficial/cue-sdk/releases/download/v4.0.84/iCUESDK_4.0.84.zip' -OutFile $zip
if ((Get-FileHash $zip).Hash -ne 'EB4414CF505145F3E507DC839AD587BF7CA684D64BE3D9A834F416A136736D5D') { throw 'Unexpected iCUE SDK archive' }
Expand-Archive -LiteralPath $zip -DestinationPath $target -Force
$source=Join-Path $target 'iCUESDK\redist\x64\iCUESDK.x64_2019.dll'
if ((Get-FileHash $source).Hash -ne $expected) { throw 'Unexpected iCUE library' }
Copy-Item $source $dll -Force
