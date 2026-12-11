$ErrorActionPreference = 'Stop'
$path = 'C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3'
$fs = [System.IO.File]::OpenRead($path)
$br = New-Object System.IO.BinaryReader($fs)

function Read-At([long]$off, [int]$len) {
    $fs.Position = $off
    return $br.ReadBytes($len)
}

$fs.Position = 0x3C
$peOff = $br.ReadInt32()
$fs.Position = $peOff
$sig = $br.ReadUInt32()
$machine = $br.ReadUInt16()
$numSections = $br.ReadUInt16()
$fs.Position = $peOff + 20
$optSize = $br.ReadUInt16()
$fs.Position = $peOff + 24
$magic = $br.ReadUInt16()

# data directories
if ($magic -eq 0x20b) { $ddOff = $peOff + 24 + 112 } else { $ddOff = $peOff + 24 + 96 }
$fs.Position = $ddOff
$dirs = @{}
$names = @('Export','Import','Resource','Exception','Security','Reloc','Debug','Arch','GlobalPtr','TLS','LoadConfig','BoundImport','IAT','DelayImport','CLR','Reserved')
for ($i = 0; $i -lt 16; $i++) {
    $rva = $br.ReadUInt32(); $size = $br.ReadUInt32()
    $dirs[$names[$i]] = @{ RVA = $rva; Size = $size }
}

# section table
$sections = @()
$fs.Position = $peOff + 24 + $optSize
for ($i = 0; $i -lt $numSections; $i++) {
    $nameBytes = $br.ReadBytes(8)
    $name = ([System.Text.Encoding]::ASCII.GetString($nameBytes)).TrimEnd([char]0)
    $vsize = $br.ReadUInt32(); $vaddr = $br.ReadUInt32(); $rawSize = $br.ReadUInt32(); $rawPtr = $br.ReadUInt32()
    $br.ReadBytes(16) | Out-Null
    $sections += @{ Name = $name; VA = $vaddr; VSize = $vsize; RawPtr = $rawPtr; RawSize = $rawSize }
}
function RvaToOff([long]$rva) {
    foreach ($s in $sections) {
        if ($rva -ge $s.VA -and $rva -lt ($s.VA + $s.VSize)) {
            return $s.RawPtr + ($rva - $s.VA)
        }
    }
    return -1
}
function Read-StrAt([long]$rva) {
    $off = RvaToOff $rva
    if ($off -lt 0) { return '<bad rva>' }
    $fs.Position = $off
    $sb = New-Object System.Text.StringBuilder
    while ($true) {
        $b = $br.ReadByte()
        if ($b -eq 0) { break }
        [void]$sb.Append([char]$b)
        if ($sb.Length -gt 300) { break }
    }
    return $sb.ToString()
}

Write-Output "sections: $(($sections | ForEach-Object { $_.Name }) -join ', ')"
Write-Output "Export dir RVA=0x$('{0:X}' -f $dirs['Export'].RVA) size=$($dirs['Export'].Size)"
Write-Output "Import dir RVA=0x$('{0:X}' -f $dirs['Import'].RVA) size=$($dirs['Import'].Size)"
Write-Output ""
Write-Output "===== EXPORTS ====="
$expOff = RvaToOff $dirs['Export'].RVA
if ($expOff -ge 0) {
    $fs.Position = $expOff
    $null = $br.ReadUInt32(); $null = $br.ReadUInt32(); $null = $br.ReadUInt16(); $null = $br.ReadUInt16()
    $nameRva = $br.ReadUInt32(); $base = $br.ReadUInt32()
    $numFuncs = $br.ReadUInt32(); $numNames = $br.ReadUInt32()
    $addrFuncs = $br.ReadUInt32(); $addrNames = $br.ReadUInt32(); $addrOrds = $br.ReadUInt32()
    Write-Output ("  dllName: " + (Read-StrAt $nameRva))
    Write-Output ("  numFuncs=$numFuncs numNames=$numNames")
    for ($i = 0; $i -lt $numNames; $i++) {
        $fs.Position = (RvaToOff $addrNames) + (4 * $i)
        $nRva = $br.ReadUInt32()
        $nm = Read-StrAt $nRva
        $fs.Position = (RvaToOff $addrOrds) + (2 * $i)
        $ord = $br.ReadUInt16()
        $fs.Position = (RvaToOff $addrFuncs) + (4 * $ord)
        $fRva = $br.ReadUInt32()
        Write-Output ("  {0,-28} ordinal={1,-3} rva=0x{2:X}" -f $nm, ($ord + $base), $fRva)
    }
}

Write-Output ""
Write-Output "===== IMPORTS ====="
$impOff = RvaToOff $dirs['Import'].RVA
if ($impOff -ge 0) {
    $fs.Position = $impOff
    while ($true) {
        $iltRva = $br.ReadUInt32(); $tds = $br.ReadUInt32(); $fwd = $br.ReadUInt32(); $nameRva = $br.ReadUInt32(); $iatRva = $br.ReadUInt32()
        if ($iltRva -eq 0 -and $nameRva -eq 0) { break }
        $dll = Read-StrAt $nameRva
        $count = 0
        $sample = @()
        if ($iltRva -ne 0) {
            $o = RvaToOff $iltRva
            $k = 0
            while ($true) {
                $fs.Position = $o + ($k * 8)
                $qw = $br.ReadUInt64()
                if ($qw -eq 0) { break }
                if (($qw -band 0x8000000000000000) -eq 0) {
                    $hintRva = [long]($qw -band 0x7FFFFFFF)
                    $hint = Read-StrAt ($hintRva + 2)
                    if ($sample.Count -lt 6) { $sample += $hint }
                } else { $sample += ('#' + ($qw -band 0xFFFF)) }
                $count++; $k++
                if ($k -gt 500) { break }
            }
        }
        Write-Output ("  {0,-32} {1,4} funcs   e.g. {2}" -f $dll, $count, ($sample -join ', '))
    }
}
$br.Close(); $fs.Close()
