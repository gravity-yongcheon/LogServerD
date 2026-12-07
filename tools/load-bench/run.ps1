# 단계별 부하 실행. 단계마다 LogServerD 프로세스의 CPU 시간·최대 메모리를 함께 남긴다(docs/load-test-results.md).
#   .\run.ps1 -Steps main:200:30:10,anon:500:30:10        # 모드:목표 요청/초:초:요청당 이벤트
#   서버가 다른 포트면 -Port 와 환경 변수 LOG_BASE_URL 을 함께 준다.
param([string[]]$Steps, [int]$Port = 18081)

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$pidLsd = (Get-NetTCPConnection -LocalPort $Port -State Listen).OwningProcess
foreach ($s in $Steps) {
    $a = $s.Split(':')   # mode:rate:seconds:epr
    $p = Get-Process -Id $pidLsd
    $cpu0 = $p.TotalProcessorTime.TotalSeconds
    $peak = 0
    $job = Start-Process node -ArgumentList @("$dir\load.mjs", $a[0], $a[1], $a[2], $a[3]) -NoNewWindow -PassThru -RedirectStandardOutput "$dir\out-$($a[0])-$($a[1]).txt"
    $t0 = Get-Date
    while (-not $job.HasExited) {
        $p.Refresh(); if ($p.WorkingSet64 -gt $peak) { $peak = $p.WorkingSet64 }
        Start-Sleep -Milliseconds 500
    }
    $p.Refresh()
    $wall = ((Get-Date) - $t0).TotalSeconds
    $cpu = $p.TotalProcessorTime.TotalSeconds - $cpu0
    $line = Get-Content "$dir\out-$($a[0])-$($a[1]).txt" | Select-Object -Last 1
    "{0} | cpuCores={1:N2} | peakMB={2:N0}" -f $line, ($cpu / $wall), ($peak / 1MB)
    Add-Content "$dir\server.jsonl" ("{{""step"":""{0}"",""cpuCores"":{1:N2},""peakMB"":{2:N0}}}" -f $s, ($cpu / $wall), ($peak / 1MB))
    Start-Sleep -Seconds 5
}
