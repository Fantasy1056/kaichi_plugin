# Publishes this project to GitHub through the REST API - no git installation required.
#
#   powershell -ExecutionPolicy Bypass -File tools\publish_to_github.ps1 -Token <PAT>
#
# Optional: -Owner Fantasy1056 -RepoName snap-standalone -Private -Message "..."
#
# The token needs, for a fine-grained token: "Administration: Read and write" (create the repo)
# and "Contents: Read and write" (push files). A classic token needs the "repo" scope.
# Revoke the token on GitHub once you are done.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Token,
    [string]$Owner = 'Fantasy1056',
    [string]$RepoName = 'snap-standalone',
    [switch]$Private,
    [string]$SourceDir = '',
    [string]$Description = 'Standalone VST3 host GUI for the SNAP guitar plug-in (Windows, C#)',
    [string]$Message = ''
)

$ErrorActionPreference = 'Stop'
$api = 'https://api.github.com'
$headers = @{
    Authorization          = "Bearer $Token"
    Accept                 = 'application/vnd.github+json'
    'User-Agent'           = 'snap-standalone-publisher'
    'X-GitHub-Api-Version' = '2022-11-28'
}

function Invoke-GH {
    param([string]$Method, [string]$Uri, $Body, [switch]$AllowFail)
    $json = $null
    if ($null -ne $Body) { $json = $Body | ConvertTo-Json -Depth 12 -Compress }
    try {
        if ($null -ne $json) {
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
            return Invoke-RestMethod -Method $Method -Uri $Uri -Headers $headers -Body $bytes `
                -ContentType 'application/json; charset=utf-8' -TimeoutSec 60
        }
        return Invoke-RestMethod -Method $Method -Uri $Uri -Headers $headers -TimeoutSec 60
    }
    catch {
        $detail = ''
        if ($_.ErrorDetails -and $_.ErrorDetails.Message) { $detail = $_.ErrorDetails.Message }
        $status = ''
        if ($_.Exception.Response) { $status = [int]$_.Exception.Response.StatusCode }
        if ($AllowFail) {
            Write-Host ("  ! {0} {1} -> {2} {3}" -f $Method, $Uri.Replace($api, ''), $status, $detail)
            return $null
        }
        throw ("GitHub API {0} {1} failed: {2} {3}" -f $Method, $Uri.Replace($api, ''), $status, $detail)
    }
}

if (-not $SourceDir) {
    $SourceDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'repo'
}

# ---------------------------------------------------------------- token check
Write-Host '== checking token =='
$me = Invoke-GH -Method GET -Uri "$api/user"
Write-Host ("   authenticated as {0} ({1})" -f $me.login, $me.name)
if ($me.login -ne $Owner) {
    Write-Host ("   note: token belongs to '{0}' but -Owner is '{1}'" -f $me.login, $Owner)
    $Owner = $me.login
}

# ---------------------------------------------------------------- repository
Write-Host '== repository =='
$repoUrl = "$api/repos/$Owner/$RepoName"
$existing = Invoke-GH -Method GET -Uri $repoUrl -AllowFail
if ($existing) {
    Write-Host ("   already exists: {0} (private={1})" -f $existing.full_name, $existing.private)
}
else {
    $payload = @{
        name        = $RepoName
        description = $Description
        private     = [bool]$Private
        auto_init   = $false
        has_issues  = $true
        has_wiki    = $false
    }
    $created = Invoke-GH -Method POST -Uri "$api/user/repos" -Body $payload
    Write-Host ("   created {0}" -f $created.full_name)
}

# ---------------------------------------------------------------- parent commit / base tree
$parentSha = $null
$baseTree = $null
$ref = Invoke-GH -Method GET -Uri "$repoUrl/git/ref/heads/main" -AllowFail
if ($ref) {
    $parentSha = $ref.object.sha
    $parentCommit = Invoke-GH -Method GET -Uri "$repoUrl/git/commits/$parentSha"
    $baseTree = $parentCommit.tree.sha
    Write-Host ("   existing branch main at {0}" -f $parentSha.Substring(0, 7))
}
else {
    $ref = Invoke-GH -Method GET -Uri "$repoUrl/git/ref/heads/master" -AllowFail
    if ($ref) {
        $parentSha = $ref.object.sha
        $parentCommit = Invoke-GH -Method GET -Uri "$repoUrl/git/commits/$parentSha"
        $baseTree = $parentCommit.tree.sha
        Write-Host ("   existing branch master at {0}" -f $parentSha.Substring(0, 7))
    }
    else {
        Write-Host '   empty repository, will create the first commit'
    }
}

# ---------------------------------------------------------------- blobs
Write-Host '== uploading blobs =='
$files = Get-ChildItem -Path $SourceDir -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\\.git\\' } |
    Sort-Object FullName
if ($files.Count -eq 0) { throw "no files to publish in $SourceDir" }

$treeEntries = New-Object System.Collections.Generic.List[object]
$i = 0
foreach ($f in $files) {
    $i++
    $rel = $f.FullName.Substring($SourceDir.TrimEnd('\').Length + 1).Replace('\', '/')
    $ext = $f.Extension.ToLowerInvariant()
    $isBinary = $ext -in @('.png', '.jpg', '.jpeg', '.gif', '.ico', '.zip', '.exe', '.dll', '.pdf', '.wav')

    if ($isBinary) {
        $content = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($f.FullName))
        $body = @{ content = $content; encoding = 'base64' }
    }
    else {
        $content = [System.IO.File]::ReadAllText($f.FullName, [System.Text.Encoding]::UTF8)
        $body = @{ content = $content; encoding = 'utf-8' }
    }

    $blob = Invoke-GH -Method POST -Uri "$repoUrl/git/blobs" -Body $body
    $treeEntries.Add(@{ path = $rel; mode = '100644'; type = 'blob'; sha = $blob.sha })
    Write-Host ("   [{0,3}/{1}] {2}" -f $i, $files.Count, $rel)
}

# ---------------------------------------------------------------- tree + commit
Write-Host '== creating tree and commit =='
$treeBody = @{ tree = $treeEntries.ToArray() }
if ($baseTree) { $treeBody.base_tree = $baseTree }
$tree = Invoke-GH -Method POST -Uri "$repoUrl/git/trees" -Body $treeBody

if (-not $Message) {
    $Message = "Import sources, docs and screenshots ($($files.Count) files)"
}
$commitBody = @{
    message = $Message
    tree    = $tree.sha
    parents = @()
}
if ($parentSha) { $commitBody.parents = @($parentSha) }
$commit = Invoke-GH -Method POST -Uri "$repoUrl/git/commits" -Body $commitBody

# ---------------------------------------------------------------- ref
Write-Host '== updating branch =='
if ($parentSha) {
    $update = @{ sha = $commit.sha; force = $false }
    Invoke-GH -Method PATCH -Uri "$repoUrl/git/refs/heads/main" -Body $update | Out-Null
}
else {
    $newRef = @{ ref = 'refs/heads/main'; sha = $commit.sha }
    Invoke-GH -Method POST -Uri "$repoUrl/git/refs" -Body $newRef | Out-Null
}

Write-Host ''
Write-Host '== done =='
Write-Host ("   commit : {0}" -f $commit.sha)
Write-Host ("   files  : {0}" -f $files.Count)
Write-Host ("   repo   : https://github.com/{0}/{1}" -f $Owner, $RepoName)
