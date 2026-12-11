# Fetches VST3 SDK reference headers/sources via the GitHub contents API.
# raw.githubusercontent.com is unreachable on this network; api.github.com works.
$ErrorActionPreference = 'Stop'
$root = 'C:\Users\10998\Downloads\SNAP_Standalone\ref\vst3sdk'
$headers = @{ 'User-Agent' = 'dsh-agent'; 'Accept' = 'application/vnd.github+json' }

$files = @(
  # --- interfaces (SteinbergMedia/vst3_pluginterfaces) ---
  @{ repo = 'vst3_pluginterfaces'; path = 'base/funknown.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'base/ftypes.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'base/fplatform.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'base/fstrdefs.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/vsttypes.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/vstspeaker.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstcomponent.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstaudioprocessor.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstprocesscontext.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstevents.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstparameterchanges.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivsteditcontroller.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivsthostapplication.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstmessage.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/iplugview.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/iplugframe.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/iplugviewcontentscalesupport.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/iplugfactory.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstunits.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstpluginterfacesupport.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/vstpresetkeys.h' }
  @{ repo = 'vst3_pluginterfaces'; path = 'vst/ivstmidicontrollers.h' }
  # --- hosting samples / helpers (SteinbergMedia/vst3_public_sdk) ---
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/hostclasses.h' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/hostclasses.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/plugprovider.h' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/plugprovider.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/connectionproxy.h' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/connectionproxy.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/module.h' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/module_win32.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/eventlist.h' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/eventlist.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/parameterchanges.h' }
  @{ repo = 'vst3_public_sdk'; path = 'source/vst/hosting/parameterchanges.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'samples/vst-hosting/editorhost/source/editorhost.cpp' }
  @{ repo = 'vst3_public_sdk'; path = 'samples/vst-hosting/audiohost/source/audiohost.cpp' }
)

$ok = 0; $fail = 0
foreach ($f in $files) {
  $dest = Join-Path $root $f.path.Replace('/', '\')
  $destDir = Split-Path $dest -Parent
  if (-not (Test-Path $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
  $url = "https://api.github.com/repos/SteinbergMedia/$($f.repo)/contents/$($f.path)?ref=master"
  $done = $false
  for ($attempt = 1; $attempt -le 4 -and -not $done; $attempt++) {
    try {
      $r = Invoke-RestMethod -Uri $url -Headers $headers -TimeoutSec 60
      if ($r.content -and $r.encoding -eq 'base64') {
        $txt = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($r.content))
        [System.IO.File]::WriteAllText($dest, $txt, (New-Object System.Text.UTF8Encoding($false)))
        Write-Output ("OK   {0,-45} {1,8} bytes" -f $f.path, $r.size)
        $ok++; $done = $true
      } else { throw "unexpected payload (encoding=$($r.encoding))" }
    } catch {
      if ($attempt -eq 4) { Write-Output ("FAIL {0,-45} {1}" -f $f.path, $_.Exception.Message); $fail++ }
      else { Start-Sleep -Milliseconds (400 * $attempt) }
    }
  }
}
Write-Output "----"
Write-Output "downloaded=$ok failed=$fail"
