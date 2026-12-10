# install.ps1 - point this bundle at the local Node runtime and this folder.
#
# The bundle is a DSH profile bundle: cordis.patch.yml inserts one MCP client row
# that spawns `node server.mjs`. Those two paths differ per machine, so this
# script rewrites them in place. Run it once after unzipping:
#
#     pwsh -ExecutionPolicy Bypass -File .\install.ps1
#
# Optional: -NodePath 'C:\path\to\node.exe' to force a specific runtime.
# Optional: -Rebuild to force recompiling gui-helper.exe and gui-overlay.exe.
param(
    [string]$NodePath = '',
    [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$server = Join-Path $here 'server.mjs'
if (-not (Test-Path -LiteralPath $server)) {
    throw "server.mjs not found next to install.ps1 (expected $server)"
}

$helperExe = Join-Path $here 'gui-helper.exe'
$overlayExe = Join-Path $here 'gui-overlay.exe'
if ($Rebuild -or -not (Test-Path -LiteralPath $helperExe) -or -not (Test-Path -LiteralPath $overlayExe)) {
    & (Join-Path $here 'build.ps1')
}

function Find-Node {
    if ($NodePath) {
        if (-not (Test-Path -LiteralPath $NodePath)) { throw "no node.exe at $NodePath" }
        return (Resolve-Path -LiteralPath $NodePath).Path
    }
    $cmd = Get-Command node -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) { return $cmd.Source }

    $roots = @(
        (Join-Path $env:USERPROFILE '.dsh\dsh-runtimes'),
        (Join-Path $env:LOCALAPPDATA 'Programs\DeepSeek Harness'),
        'C:\Program Files\DeepSeek Harness'
    )
    $found = @()
    foreach ($root in $roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        $found += Get-ChildItem -LiteralPath $root -Recurse -Filter node.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\node\\bin\\node\.exe$' }
    }
    if ($found.Count -gt 0) {
        return ($found | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
    }
    throw 'Could not find node.exe. Re-run with -NodePath <path to node.exe>.'
}

$node = Find-Node
$nodeYaml = $node.Replace("'", "''")
$serverYaml = $server.Replace("'", "''")
$cwdYaml = $here.Replace("'", "''")

$yaml = @"
- insert:
    - id: gui-control
      name: '@deepseek-ai/dsh-mcp-client'
      config:
        serverName: gui
        transport: stdio
        command: '$nodeYaml'
        args:
          - '$serverYaml'
        cwd: '$cwdYaml'
        toolCallTimeoutMs: 120000
        failOnStartupError: true
"@

$patch = Join-Path $here 'cordis.patch.yml'
$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($patch, $yaml + "`r`n", $utf8)

Write-Host "node    : $node"
Write-Host "server  : $server"
Write-Host "wrote   : $patch"
Write-Host ''
Write-Host 'Next: enable the bundle in DSH (Settings -> Plugins), or ask the agent to run'
Write-Host "  plugin_manager install_bundle with target 'link:$here'"
Write-Host '  plugin_manager set_bundle enabled for @local/gui-control'
