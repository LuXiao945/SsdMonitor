$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'UpdateProbe.csproj'
$bin = Join-Path $PSScriptRoot 'bin'
foreach ($version in '1.8.0','1.9.0') {
    dotnet publish $project -c Release "-p:Version=$version" -p:NuGetAudit=false -o (Join-Path $bin $version) -v:q
    if ($LASTEXITCODE -ne 0) { throw '测试程序构建失败' }
}
foreach ($fail in $false,$true) {
    $folder = Join-Path $bin ("更新 测试 " + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path (Join-Path $folder 'SmartData\records') -Force
    $exe = Join-Path $folder 'SsdMonitor.exe'
    $old = Join-Path $bin '1.8.0\SsdMonitor.exe'
    $new = Join-Path $bin '1.9.0\SsdMonitor.exe'
    Copy-Item -LiteralPath $old -Destination $exe
    Copy-Item -LiteralPath $new -Destination (Join-Path $folder 'candidate.exe')
    $config = Join-Path $folder 'config.json'
    $records = Join-Path $folder 'SmartData\records\test.jsonl'
    Set-Content -LiteralPath $config -Value '{"IntervalValue":27,"AutoCheckUpdates":false}'
    Set-Content -LiteralPath $records -Value '{"TempC":31}'
    $before = (Get-FileHash -LiteralPath $config,$records).Hash -join ','
    Set-Content -LiteralPath (Join-Path $folder 'probe.marker') -Value 'test'
    if ($fail) { Set-Content -LiteralPath (Join-Path $folder 'fail.marker') -Value 'fail' }
    $proc = Start-Process -FilePath $exe -ArgumentList '--begin' -WorkingDirectory $folder -WindowStyle Hidden -PassThru
    if (!$proc.WaitForExit(25000) -or $proc.ExitCode -ne 0) { throw "旧版未正常退出 $folder" }
    $result = Join-Path $folder 'result.txt'
    for ($i = 0; $i -lt 320 -and !(Test-Path -LiteralPath $result); $i++) { Start-Sleep -Milliseconds 100 }
    $text = Get-Content -LiteralPath $result -Raw
    $expected = if ($fail) { $old } else { $new }
    $mode = if ($fail) { '--update-restored' } else { '--update-complete' }
    if (!$text.StartsWith($mode) -or (Get-FileHash -LiteralPath $exe).Hash -ne (Get-FileHash -LiteralPath $expected).Hash) { throw '运行版本不匹配' }
    if ($before -ne ((Get-FileHash -LiteralPath $config,$records).Hash -join ',')) { throw '配置或数据被改动' }
    if (Get-ChildItem -LiteralPath $folder -Force -Filter '.SsdMonitor-update-*') { throw '更新临时目录未清理' }
    "$text 配置和记录校验一致，更新临时目录已清理。"
}
