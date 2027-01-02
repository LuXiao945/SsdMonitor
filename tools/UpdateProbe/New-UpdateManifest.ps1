param([Parameter(Mandatory)][string]$Package)

$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Package
if ($file.Name -cnotmatch '^SsdMonitor-\d+\.\d+\.\d+-win-x64\.zip$' -or
    $file.Length -le 0 -or $file.Length -gt 128MB) {
    throw '请指定正式版 Windows x64 发行包。'
}

# 与 GitHub Releases 的 assets 字段共用校验逻辑，不在清单中指定下载地址。
$manifest = @{
    assets = @(@{
        name = $file.Name
        state = 'uploaded'
        size = $file.Length
        digest = 'sha256:' + (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    })
}
$path = Join-Path $file.DirectoryName 'update.json'
[IO.File]::WriteAllText($path, ($manifest | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
Get-Item -LiteralPath $path
