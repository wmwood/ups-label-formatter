$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }

Push-Location $root
try {
    dotnet restore src/Server/Server.csproj --locked-mode
    dotnet build src/Server/Server.csproj -c Release --no-restore

    Push-Location src/Web
    try {
        & $npm ci
        & $npm run build
    }
    finally {
        Pop-Location
    }

    Push-Location tests/Browser
    $previousBrowserPath = $env:PLAYWRIGHT_BROWSERS_PATH
    try {
        if (!$previousBrowserPath) {
            $env:PLAYWRIGHT_BROWSERS_PATH = Join-Path $PWD '.browsers'
        }

        & $npm ci
        node ./node_modules/playwright/cli.js install --only-shell chromium
        & $npm test
    }
    finally {
        $env:PLAYWRIGHT_BROWSERS_PATH = $previousBrowserPath
        Pop-Location
    }
}
finally {
    Pop-Location
}
