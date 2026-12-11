$ErrorActionPreference = 'Stop'
$f = 'C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3'
$bytes = [System.IO.File]::ReadAllBytes($f)
$lat = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)
Write-Output "loaded $($bytes.Length) bytes"

function Find-Bytes {
    param([string]$label, [byte[]]$needle)
    $s = [System.Text.Encoding]::GetEncoding(28591).GetString($needle)
    $idx = $lat.IndexOf($s)
    if ($idx -lt 0) { Write-Output ("{0,-42} NOT FOUND" -f $label) }
    else {
        $all = @()
        $pos = $idx
        while ($pos -ge 0 -and $all.Count -lt 6) { $all += $pos; $pos = $lat.IndexOf($s, $pos + 1) }
        Write-Output ("{0,-42} found at {1}" -f $label, (($all | ForEach-Object { '0x{0:X}' -f $_ }) -join ', '))
    }
}

$hexToBytes = {
    param($h)
    $b = New-Object byte[] ($h.Length / 2)
    for ($i = 0; $i -lt $b.Length; $i++) { $b[$i] = [Convert]::ToByte($h.Substring($i * 2, 2), 16) }
    return $b
}

Find-Bytes 'CID class0 (binary)' (& $hexToBytes '01EFCDAB8291EBFA4B636861536E4E6D')
Find-Bytes 'CID class1 (binary)' (& $hexToBytes '01EFCDAB3412CDAB4B636861536E4E6D')
Find-Bytes 'CID class0 (text)'   ([System.Text.Encoding]::ASCII.GetBytes('01EFCDAB8291EBFA4B636861536E4E6D'))
Find-Bytes 'IComponent iid (binary)' (& $hexToBytes 'E831FF31F2D54301928EBBEE25697802')
Find-Bytes 'IComponent iid (text)'   ([System.Text.Encoding]::ASCII.GetBytes('E831FF31F2D54301928EBBEE25697802'))
Find-Bytes 'literal 594D92DC...' ([System.Text.Encoding]::ASCII.GetBytes('594D92DCABEEABABE349C650F31FA89C'))
Find-Bytes 'Audio Module Class' ([System.Text.Encoding]::ASCII.GetBytes('Audio Module Class'))
Find-Bytes 'Component Controller Class' ([System.Text.Encoding]::ASCII.GetBytes('Component Controller Class'))
Find-Bytes 'Kaichi' ([System.Text.Encoding]::ASCII.GetBytes('Kaichi'))
Find-Bytes 'SNAP.vst3' ([System.Text.Encoding]::ASCII.GetBytes('SNAP.vst3'))
