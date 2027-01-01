param([string]$W)
$ErrorActionPreference='Stop'; $t=[Diagnostics.Stopwatch]::StartNew()
function Say($m){'{0,6:n1}s {1}' -f $t.Elapsed.TotalSeconds,$m}
$base='https://cloud.debian.org/images/cloud/trixie/latest/'; $f='debian-13-genericcloud-amd64.tar.xz'
$curl="$env:windir\System32\curl.exe"
& $curl -fsSL --proto-redir '=https' -o "$W\dl\SHA512SUMS" ($base+'SHA512SUMS'); if($LASTEXITCODE){throw 'sums'}
$want=(Get-Content "$W\dl\SHA512SUMS" | Where-Object {$_ -match "\s\*?$([regex]::Escape($f))$"}) -replace '\s.*'
if($want -notmatch '^[0-9a-f]{128}$'){throw 'no checksum line'}
& $curl -fsSL --proto-redir '=https' --retry 2 -o "$W\dl\$f" ($base+$f); if($LASTEXITCODE){throw 'download'}
Say "downloaded $([math]::Round((Get-Item "$W\dl\$f").Length/1MB)) MB"
if((Get-FileHash "$W\dl\$f" -Algorithm SHA512).Hash -ne $want){throw 'CHECKSUM MISMATCH'}
Say 'SHA512 matches'
& "$env:windir\System32\tar.exe" -tvf "$W\dl\$f"
& "$env:windir\System32\tar.exe" -xf "$W\dl\$f" -C "$W\x" disk.raw; if($LASTEXITCODE){throw 'extract'}
Say 'extracted'
# Fixed VHD = raw bytes + 512-byte footer. Copy to a fresh, non-sparse file.
$vhd="$W\image.vhd"
$in=[IO.File]::OpenRead("$W\x\disk.raw"); $out=[IO.File]::Create($vhd)
try{
 $size=$in.Length; if($size % 1MB){throw 'raw size not MiB aligned'}
 $in.CopyTo($out,4MB)
 function BE([uint64]$v,[int]$n){$b=[BitConverter]::GetBytes($v);[array]::Reverse($b);,[byte[]]$b[(8-$n)..7]}
 $foot=New-Object byte[] 512
 function Put([int]$o,[byte[]]$b){[array]::Copy($b,0,$foot,$o,$b.Length)}
 $asc=[Text.Encoding]::ASCII
 Put 0 $asc.GetBytes('conectix'); Put 8 (BE 2 4); Put 12 (BE 0x10000 4); Put 16 ([byte[]](,0xFF*8))
 Put 24 (BE ([uint64]([DateTime]::UtcNow-[DateTime]'2000-01-01').TotalSeconds) 4)
 Put 28 $asc.GetBytes('dnet'); Put 32 (BE 0x10000 4); Put 36 $asc.GetBytes('Wi2k'); Put 40 (BE $size 8); Put 48 (BE $size 8)
 $sec=[math]::Min($size/512,65535*16*255); $spt=63;$h=16
 if($sec -ge 65535*16*63){$spt=255}; $cyl=[math]::Floor([math]::Floor($sec/$spt)/$h)
 Put 56 (BE $cyl 2); $foot[58]=$h; $foot[59]=$spt; Put 60 (BE 2 4); Put 68 ([guid]::NewGuid().ToByteArray())
 $sum=0; foreach($b in $foot){$sum+=$b}; Put 64 (BE ([uint64](4294967295-$sum)) 4)
 $out.Write($foot,0,512)
}finally{$in.Dispose();$out.Dispose()}
Say 'VHD footer written'
Import-Module Hyper-V
Convert-VHD -Path $vhd -DestinationPath "$W\disk.vhdx" -VHDType Dynamic
Resize-VHD -Path "$W\disk.vhdx" -SizeBytes 16GB
Say 'converted and resized'
Get-VHD "$W\disk.vhdx" | Select-Object VhdFormat,VhdType,@{n='SizeGB';e={$_.Size/1GB}},@{n='FileMB';e={[math]::Round($_.FileSize/1MB)}} | Format-List
