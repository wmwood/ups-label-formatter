[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [uri] $BaseUri,

    [ValidatePattern('^[a-f0-9]{64}$')]
    [string] $RestartContainer
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if (!$BaseUri.IsAbsoluteUri -or $BaseUri.Scheme -ne 'http' -or !$BaseUri.IsLoopback -or
    $BaseUri.AbsolutePath -ne '/' -or $BaseUri.Query -or $BaseUri.Fragment -or $BaseUri.UserInfo) {
    throw 'Use the HTTP root URL of a loopback-only container endpoint.'
}

$fixtures = Join-Path $PSScriptRoot '../../tests/Fixtures/files'
$accessHeader = 'X-Batch-Access'

function New-SmokeClient {
    param([uri] $Endpoint)

    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseProxy = $false
    $connection = [Net.Http.HttpClient]::new($handler)
    $connection.BaseAddress = $Endpoint
    $connection.Timeout = [TimeSpan]::FromSeconds(10)
    return $connection
}

function Get-ContainerBinding {
    $binding = docker port $RestartContainer 8080/tcp
    if ($binding -isnot [string] -or $binding -notmatch '^127\.0\.0\.1:\d+$') {
        throw 'The specified container must publish port 8080 on exactly one IPv4 loopback port.'
    }
    return $binding
}

function Wait-ForHealth {
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        try {
            $response = $client.GetAsync('health').GetAwaiter().GetResult()
            try {
                if ($response.StatusCode -eq 200 -and
                    ($response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json).status -eq 'ok') {
                    return
                }
            }
            finally {
                $response.Dispose()
            }
        }
        catch [Net.Http.HttpRequestException], [Threading.Tasks.TaskCanceledException] {
            # A starting or restarting HTTP server may not yet accept requests.
        }
        Start-Sleep -Milliseconds 500
    }
    throw 'The container did not become healthy.'
}

function Send-BatchRequest {
    param(
        [Net.Http.HttpMethod] $Method,
        [string] $Path,
        [string] $AccessToken,
        [int] $ExpectedStatus
    )

    $request = [Net.Http.HttpRequestMessage]::new($Method, $Path)
    try {
        if ($AccessToken) {
            $request.Headers.Add($accessHeader, $AccessToken)
        }
        $response = $client.SendAsync($request).GetAwaiter().GetResult()
        if ([int] $response.StatusCode -ne $ExpectedStatus) {
            $status = [int] $response.StatusCode
            $response.Dispose()
            throw "Batch request returned HTTP $status, expected $ExpectedStatus."
        }
        return $response
    }
    finally {
        $request.Dispose()
    }
}

function Start-SyntheticBatch {
    $form = [Net.Http.MultipartFormDataContent]::new()
    try {
        foreach ($name in 'near-edge.png', 'sideways-letter.pdf') {
            $stream = [IO.File]::OpenRead((Join-Path $fixtures $name))
            $part = [Net.Http.StreamContent]::new($stream)
            $form.Add($part, 'files', $name)
        }

        $response = $client.PostAsync('api/batches', $form).GetAwaiter().GetResult()
        try {
            if ($response.StatusCode -ne 202) {
                throw "Synthetic upload returned HTTP $([int] $response.StatusCode), expected 202."
            }
            return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        }
        finally {
            $response.Dispose()
        }
    }
    finally {
        $form.Dispose()
    }
}

function Wait-ForLabels {
    param($Batch)

    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $response = Send-BatchRequest Get "api/batches/$($Batch.batchId)" $Batch.accessToken 200
        try {
            $snapshot = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        }
        finally {
            $response.Dispose()
        }
        if ($snapshot.state -eq 'Completed' -and $snapshot.labels.Count -eq 2 -and $snapshot.archiveAvailable) {
            return $snapshot
        }
        if ($snapshot.state -in 'Completed', 'Partial', 'Failed') {
            throw 'The synthetic raster and PDF did not both produce a label.'
        }
        Start-Sleep -Milliseconds 500
    }
    throw 'The worker did not finish the synthetic batch.'
}

function Confirm-Downloads {
    param($Batch, $Snapshot)

    $path = "api/batches/$($Batch.batchId)"
    $expected = 'file-01-page-01-label-01.jpg', 'file-02-page-01-label-01.jpg'
    $jpegByName = @{}
    for ($index = 0; $index -lt $expected.Count; $index++) {
        $label = $Snapshot.labels[$index]
        if ($label.fileName -cne $expected[$index]) {
            throw 'The label names or source ordering did not match the fixtures.'
        }
        $response = Send-BatchRequest Get "$path/labels/$($label.labelId)" $Batch.accessToken 200
        try {
            $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            if ($response.Content.Headers.ContentType.MediaType -ne 'image/jpeg' -or $bytes.Length -lt 4 -or
                $bytes[0] -ne 255 -or $bytes[1] -ne 216 -or $bytes[-2] -ne 255 -or $bytes[-1] -ne 217) {
                throw 'The label response did not contain JPEG bytes.'
            }
            $jpegByName[$label.fileName] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
        }
        finally {
            $response.Dispose()
        }
    }

    $response = Send-BatchRequest Get "$path/archive" $Batch.accessToken 200
    try {
        if ($response.Content.Headers.ContentType.MediaType -ne 'application/zip') {
            throw 'The archive response did not have ZIP content type.'
        }
        $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        $stream = [IO.MemoryStream]::new($bytes)
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
        try {
            if ($zip.Entries.Count -ne $expected.Count) {
                throw 'The archive did not contain exactly the two successful labels.'
            }
            for ($index = 0; $index -lt $expected.Count; $index++) {
                $entry = $zip.Entries[$index]
                if ($entry.FullName -cne $expected[$index]) {
                    throw 'The archive names or order did not match the individual downloads.'
                }
                $entryStream = $entry.Open()
                try {
                    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entryStream))
                    if ($digest -cne $jpegByName[$entry.FullName]) {
                        throw 'An archive entry differed from its individual JPEG.'
                    }
                }
                finally {
                    $entryStream.Dispose()
                }
            }
        }
        finally {
            $zip.Dispose()
        }
    }
    finally {
        $response.Dispose()
    }
}

$client = New-SmokeClient $BaseUri
try {
    if ($RestartContainer) {
        $expectedBinding = "127.0.0.1:$($BaseUri.Port)"
        $binding = Get-ContainerBinding
        if ($BaseUri.Host -ne '127.0.0.1' -or $binding -cne $expectedBinding) {
            throw 'The specified container does not own the expected loopback port.'
        }
    }
    Wait-ForHealth
    $html = $client.GetStringAsync('./').GetAwaiter().GetResult()
    $bundle = [regex]::Match($html, '<script\s+src="(main-[A-Za-z0-9]+\.js)"')
    if ($html -notmatch '<app-root' -or !$bundle.Success -or
        !$client.GetStringAsync($bundle.Groups[1].Value).GetAwaiter().GetResult().Length) {
        throw 'The server did not return the built Angular app and main bundle.'
    }
    Write-Output 'Container health and Angular assets verified.'

    $batch = Start-SyntheticBatch
    $snapshot = Wait-ForLabels $batch
    Confirm-Downloads $batch $snapshot
    Write-Output 'Synthetic PNG and PDF produced two JPEGs and a matching ordered ZIP.'

    $path = "api/batches/$($batch.batchId)"
    (Send-BatchRequest Get $path '' 404).Dispose()
    (Send-BatchRequest Delete $path $batch.accessToken 204).Dispose()
    (Send-BatchRequest Get $path $batch.accessToken 404).Dispose()
    (Send-BatchRequest Get "$path/archive" $batch.accessToken 404).Dispose()
    (Send-BatchRequest Get "$path/labels/$($snapshot.labels[0].labelId)" $batch.accessToken 404).Dispose()
    Write-Output 'Missing access and cleared results returned unavailable.'

    if ($RestartContainer) {
        $batch = Start-SyntheticBatch
        $snapshot = Wait-ForLabels $batch
        docker restart $RestartContainer | Out-Null
        $binding = Get-ContainerBinding
        $afterRestart = New-SmokeClient "http://$binding/"
        $client.Dispose()
        $client = $afterRestart
        Wait-ForHealth
        $path = "api/batches/$($batch.batchId)"
        (Send-BatchRequest Get $path $batch.accessToken 404).Dispose()
        (Send-BatchRequest Get "$path/archive" $batch.accessToken 404).Dispose()
        (Send-BatchRequest Get "$path/labels/$($snapshot.labels[0].labelId)" $batch.accessToken 404).Dispose()
        Write-Output 'Container restart removed the completed batch and its downloads.'
    }
}
finally {
    $client.Dispose()
}
