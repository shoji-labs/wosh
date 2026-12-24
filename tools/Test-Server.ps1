#Requires -PSEdition Core
#Requires -Version 7.0
<#
.SYNOPSIS
Starts a published mosh-server as SSH would and checks that it announces a
port and key, returns, and leaves its server running.
#>
[CmdletBinding()]
param(
    # The folder the program was published to.
    [Parameter(Mandatory)]
    [string] $Directory,

    [string] $Address = '127.0.0.1',

    # mosh's own range.
    [string] $Ports = '60000:61000'
)

$ErrorActionPreference = 'Stop'

function Get-ServerProcess {
    Get-Process -Name mosh-server -ErrorAction Ignore
}

$program = Join-Path (Resolve-Path $Directory) ($IsWindows ? 'mosh-server.exe' : 'mosh-server')
$runningBefore = @((Get-ServerProcess).Id)

$output = & $program new -i $Address -p $Ports
$exitCode = $LASTEXITCODE
$started = @(Get-ServerProcess | Where-Object Id -NotIn $runningBefore)
$started | Stop-Process -Force

if ($exitCode) { throw "mosh-server exited with $exitCode." }

# The key is 16 bytes in base64 without its padding: 22 characters.
if (-not ($output -match '^MOSH CONNECT \d+ [A-Za-z0-9+/]{22}$')) { throw 'mosh-server announced no port and key.' }
if ($started.Count -ne 1) { throw "Expected one server left running, found $($started.Count)." }
'mosh-server started, announced its port and key, and kept running.'
exit 0
