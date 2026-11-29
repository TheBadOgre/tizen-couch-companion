<#
  Tests for CouchCompanion.Core.ps1 (config save/load, MAC parsing, HTTP reader, WebSocket frames).
  Run them with tests\Run-Tests.ps1. Nothing here talks to the TV.
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\src\CouchCompanion.Core.ps1')
$script:failed = 0
function Check($Name, $Got, $Want) {
    if ("$Got" -ceq "$Want") { "  ok    $Name" } else { "  FAIL  $Name : got '$Got', want '$Want'"; $script:failed++ }
}

"MAC"
Check 'colons'        (ConvertTo-TvMac 'AA:BB:CC:00:11:22') 'AA:BB:CC:00:11:22'
Check 'dashes, lower' (ConvertTo-TvMac 'aa-bb-cc-00-11-22') 'AA:BB:CC:00:11:22'
Check 'bare'          (ConvertTo-TvMac 'AABBCC001122') 'AA:BB:CC:00:11:22'
Check 'empty'         (ConvertTo-TvMac '') ''
Check 'null'          (ConvertTo-TvMac $null) ''
Check 'too short'     (ConvertTo-TvMac 'AA:BB:CC') ''
Check 'not hex'       (ConvertTo-TvMac 'ZZ:BB:CC:00:11:22') ''
$e = $null; try { Send-WakeOnLan '' '192.0.2.1' } catch { $e = $_.Exception.Message }
Check 'WoL with a bad MAC: clear error, nothing sent' ($e -like 'invalid MAC*') 'True'

"config save / load"
$dir = Join-Path $env:TEMP ('cc-test-' + [guid]::NewGuid())
New-Item -ItemType Directory $dir | Out-Null
$p = Join-Path $dir 'config.json'
$name = 'Couch Companion (KOMPUTER-' + [char]0x141 + [char]0xD3 + 'D' + [char]0x179 + ' & <x>)'   # Ł Ó Ź: non-ASCII
$cfg = [pscustomobject]@{ name = $name; ip = '192.0.2.10'; mac = 'AA:BB:CC:00:11:22'; token = '123'
    keepOnRestart = $true; wakeOnInput = $true; wakeOnInputGraceSeconds = 15; keepOffAfterRemote = $false
    pcInput = 'HDMI1'; ipControlToken = 'abc'; tvApps = @('3201234567890'); _path = $p }
Save-TvConfig $cfg
Check 'first save: no temp file left' (Test-Path "$p.tmp") 'False'
$c = Get-TvConfig $p
Check 'non-ASCII name round-trips' $c.name $name
Check 'tvApps round-trip' (@($c.tvApps) -join ',') '3201234567890'
$c.ip = '192.0.2.11'
Save-TvConfig $c
Check 'second save keeps a .bak' (Test-Path "$p.bak") 'True'
Check '.bak holds the previous version' ((Get-Content "$p.bak" -Raw) -match '192\.0\.2\.10"') 'True'
[IO.File]::WriteAllText($p, '{ "name": "Couch Com')          # cut off, as after a power loss mid-write
$c2 = Get-TvConfig $p
Check 'damaged config: the .bak is used' $c2.ip '192.0.2.10'
Check 'damaged config: restored from the .bak' ((Get-Content $p -Raw) -match '"ip"') 'True'
[IO.File]::WriteAllText($p, '')
[IO.File]::WriteAllText("$p.bak", '')
$e = $null; try { [void](Get-TvConfig $p) } catch { $e = $_.Exception.Message }
Check 'both damaged: clear error' ($e -like 'Config damaged*backup too*') 'True'
Push-Location $dir
Save-TvConfig $cfg
$c3 = Get-TvConfig 'config.json'
Check 'relative path resolved' $c3._path $p
Pop-Location
Remove-Item $dir -Recurse -Force

"HTTP reader"
function Read-Http([string]$Raw, [int]$Max = 262144) {
    $ms = New-Object IO.MemoryStream (, [Text.Encoding]::UTF8.GetBytes($Raw))
    $st = 0
    $b = [CouchCompanionNet]::ReadHttpResponse($ms, $Max, [ref]$st)
    "$st|$b"
}
Check 'content-length'    (Read-Http "HTTP/1.1 200 OK`r`nContent-Length: 5`r`n`r`nhelloEXTRA") '200|hello'
Check 'chunked'           (Read-Http "HTTP/1.1 200 OK`r`nTransfer-Encoding: chunked`r`n`r`n5`r`nhello`r`n6;x=1`r`n world`r`n0`r`n`r`n") '200|hello world'
Check 'until close'       (Read-Http "HTTP/1.0 404 Not Found`r`n`r`nnope") '404|nope'
$utf = [string][char]0x141 + [char]0x17A                     # 2 characters, 4 bytes in UTF-8
Check 'UTF-8 body'        (Read-Http "HTTP/1.1 200 OK`r`nContent-Length: 4`r`n`r`n$utf") "200|$utf"
Check 'cut off body'      (Read-Http "HTTP/1.1 200 OK`r`nContent-Length: 50`r`n`r`nshort") '200|'
Check 'not HTTP'          (Read-Http "garbage`r`n`r`n") '0|'
Check 'closed in headers' (Read-Http "HTTP/1.1 200 OK`r`nContent-Le") '200|'
$e = $null; try { [void](Read-Http ("HTTP/1.1 200 OK`r`n`r`n" + ('x' * 5000)) 1000) } catch { $e = $_.Exception.InnerException.Message }
Check 'too big throws'    $e 'the answer is too big'

"WebSocket frames"
$ms = New-Object IO.MemoryStream (, [byte[]](0x81, 0x85, 1, 2, 3, 4, (104 -bxor 1), (105 -bxor 2), (33 -bxor 3), (33 -bxor 4), (33 -bxor 1)))
$f = Read-WsFrame $ms
Check 'masked frame decoded' "$($f.Opcode)|$($f.Text)" '1|hi!!!'
$ms = New-Object IO.MemoryStream (, [byte[]](0x81, 0x7F, 0x80, 0, 0, 0, 0, 0, 0, 1))
$e = $null; try { [void](Read-WsFrame $ms) } catch { $e = $_.Exception.Message }
Check 'negative length rejected' $e 'invalid frame from the TV'

''
if ($script:failed) { "$script:failed FAILED"; exit 1 }
'all passed'
exit 0
