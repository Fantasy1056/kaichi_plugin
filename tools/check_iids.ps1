$ErrorActionPreference = 'Stop'
$f = 'C:\Users\10998\Downloads\SNAP_v1.2.4_Windows.vst3'
$bytes = [System.IO.File]::ReadAllBytes($f)
$lat = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)

function Hex($h) {
    $b = New-Object byte[] ($h.Length / 2)
    for ($i = 0; $i -lt $b.Length; $i++) { $b[$i] = [Convert]::ToByte($h.Substring($i * 2, 2), 16) }
    return $b
}
function FindHex([string]$label, [string]$hex) {
    $needle = Hex $hex
    $s = [System.Text.Encoding]::GetEncoding(28591).GetString($needle)
    $idx = $lat.IndexOf($s)
    if ($idx -lt 0) { Write-Output ("{0,-34} NOT FOUND  ({1})" -f $label, $hex) }
    else { Write-Output ("{0,-34} found @0x{1:X}  ({2})" -f $label, $idx, $hex) }
}

FindHex 'FUnknown (BE)'          '0000000000000000C000000000000046'
FindHex 'FUnknown (COM)'         '0000000000000000000000C046000000'
FindHex 'IComponent (BE)'        'E831FF31F2D54301928EBBEE25697802'
FindHex 'IComponent (COM)'       '31FF31E80143D5F2EEBB8E9202786925'
FindHex 'IComponent first8'      'E831FF31F2D54301'
FindHex 'IAudioProcessor (BE)'   '42043F99B7DA453CA569E79D9AAEC33D'
FindHex 'IEditController (BE)'   'DCD7BBE37742448DA874AACC979C759E'
FindHex 'IPlugView (BE)'         '5BC32507D06049EAA6151B522B755B29'
FindHex 'IPluginBase (BE)'       '22888DDB156E45AE8358B34808190625'
FindHex 'IConnectionPoint (BE)'  '70A4156F6E6E4026989148BFAA60D8D1'
FindHex 'IComponentHandler (BE)' '93A0BEA30BD045DB8E890B0CC1E46AC6'
FindHex 'IHostApplication (BE)'  '58E595CCDB2D49698B6AAF8C36A664E5'
