[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('scaffold', 'server', 'web', 'browser')]
    [string] $Suite
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
$buildConfiguration = 'Release'

function Install-Web {
    & $npm ci
}

function Invoke-DotNetTests {
    param(
        [Parameter(Mandatory)]
        [string] $Filter,

        [switch] $NoBuild
    )

    $results = [IO.Directory]::CreateTempSubdirectory('ups-label-check-')
    $options = @()
    if ($NoBuild) {
        $options += '--no-build'
    }
    try {
        dotnet test -c $buildConfiguration --no-restore --filter $Filter --logger trx --results-directory $results.FullName @options

        $executed = 0L
        foreach ($report in Get-ChildItem -LiteralPath $results.FullName -Filter '*.trx' -File) {
            $run = [xml](Get-Content -LiteralPath $report.FullName -Raw)
            $counter = $run.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='ResultSummary']/*[local-name()='Counters']/@executed")
            $count = 0L
            if (!$counter -or ![long]::TryParse($counter.Value, [ref]$count) -or $count -lt 0) {
                throw 'The .NET test report has no valid executed count.'
            }
            $executed += $count
        }
        if ($executed -le 0) {
            throw ".NET test suite executed zero tests for filter '$Filter'."
        }
        Write-Output "Verified $executed executed .NET tests."
    }
    finally {
        $directory = Get-Item -LiteralPath $results.FullName
        if ($directory.FullName -ne $results.FullName -or
            ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The temporary .NET results path changed.'
        }
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force
    }
}

Push-Location $root
try {
    switch ($Suite) {
        'scaffold' {
            git check-ignore --no-index --quiet sample-files/synthetic-marker.pdf
            git check-ignore --no-index --quiet src/Server/bin/synthetic-marker.dll
            git check-ignore --no-index --quiet src/Web/dist/synthetic-marker.js

            $excluded = Get-Content .dockerignore
            foreach ($pattern in 'sample-files', '**/bin', '**/obj', '**/node_modules', '**/dist') {
                if ($pattern -cnotin $excluded) {
                    throw "Missing Docker build-context exclusion: $pattern"
                }
            }
            $tracked = @(git ls-files -- sample-files/)
            if ($tracked.Count) {
                throw 'Private sample files must be excluded from Git.'
            }

            dotnet restore --locked-mode
            dotnet build -c $buildConfiguration --no-restore
            dotnet format --verify-no-changes --no-restore

            Push-Location src/Web
            try {
                Install-Web
                & $npm run format:check
                & $npm run build
            }
            finally {
                Pop-Location
            }

            $previousWebRoot = $env:UPS_TEST_WEB_ROOT
            try {
                $env:UPS_TEST_WEB_ROOT = (Resolve-Path src/Web/dist/web/browser).Path
                Invoke-DotNetTests -Filter 'FullyQualifiedName~HealthTests|FullyQualifiedName~ScaffoldShellTests' -NoBuild
            }
            finally {
                $env:UPS_TEST_WEB_ROOT = $previousWebRoot
            }
        }
        'server' {
            dotnet restore --locked-mode
            Invoke-DotNetTests -Filter 'FullyQualifiedName!~ScaffoldShellTests'
        }
        'web' {
            Push-Location src/Web
            try {
                Install-Web
                & $npm test
            }
            finally {
                Pop-Location
            }
        }
        'browser' {
            $browserRunner = Join-Path $PSScriptRoot 'browser/check.ps1'
            if (!(Test-Path -LiteralPath $browserRunner -PathType Leaf)) {
                throw 'Browser checks require the browser test bootstrap.'
            }
            & $browserRunner
        }
    }
}
finally {
    Pop-Location
}
