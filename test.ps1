# Chạy test bằng một lệnh:  pwsh test.ps1 [-Service product|order|inventory|notification|payment] [tham số thêm cho dotnet test]
#   Đã đặt ECOM_TEST_PG: dùng luôn máy chủ PostgreSQL đó (test từ chối nếu là cổng 5432 của máy này).
#   Chưa đặt: tự dựng PostgreSQL tạm (initdb, cổng ngẫu nhiên, -A trust), chạy xong luôn tắt và xóa, kể cả khi test lỗi.
#   Đặt ECOM_TEST_KAFKA (bootstrap servers) thì chạy thêm test qua Kafka thật; không đặt thì test đó bị bỏ qua.
#   -Service chỉ build và test một service. Cần nó khi dùng --filter: project không có test nào khớp bị tính là lỗi.
# Build ra thư mục riêng trong TEMP, không ghi bin/obj vào repo. Không đụng DB thật (5432).
# Mã thoát là mã thoát của dotnet test (hoặc của bước build nếu build lỗi).
[CmdletBinding(PositionalBinding = $false)]
param(
    [ValidateSet('product', 'order', 'inventory', 'notification', 'payment')][string]$Service,
    [Parameter(ValueFromRemainingArguments)][string[]]$TestArgs = @()
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$repo = $PSScriptRoot
$target = Join-Path $repo 'Ecommerce.All.sln'
if ($Service) {
    $name = $Service.Substring(0, 1).ToUpperInvariant() + $Service.Substring(1).ToLowerInvariant()
    $target = Join-Path $repo "services/$($Service.ToLowerInvariant())/tests/$name.Tests/$name.Tests.csproj"
}
$pgBin = if ($env:ECOM_PG_BIN) { $env:ECOM_PG_BIN } else { 'C:\Program Files\PostgreSQL\18\bin' }
$started = Get-Date

# Mỗi bản checkout một thư mục build riêng; các lượt chạy cùng bản checkout dùng chung và chạy lần lượt
$repoHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($repo.ToLowerInvariant()))).Substring(0, 12)
$artifacts = Join-Path ([IO.Path]::GetTempPath()) "ecom-tests-build-$repoHash"

$savedEnv = @{}
function Set-RunEnv($name, $value) {
    if (-not $savedEnv.ContainsKey($name)) { $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name) }
    [Environment]::SetEnvironmentVariable($name, $value)
}

function Assert-DotnetSdk {
    try { $sdk = "$(& dotnet --version 2>$null)" } catch { $sdk = '' }
    if ($sdk -notmatch '^(\d+)\.' -or [int]$Matches[1] -lt 8) { throw 'Không tìm thấy .NET SDK 8 trở lên. Cài SDK rồi thử lại.' }
}

function Get-FreePort {
    for ($i = 0; $i -lt 50; $i++) {
        # Dải 56000-56999: ngoài 5432 (DB thật) và cổng của docker-compose.yml (5000-5299, 6379, 8090, 9092, 9101)
        $port = Get-Random -Minimum 56000 -Maximum 57000
        try {
            $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
            $listener.Start(); $listener.Stop()
            return $port
        } catch { }
    }
    throw 'Không tìm được cổng trống trong dải 56000-56999.'
}

function Start-Hidden($file, $arguments, $logName, $logDir = $root) {
    # Chạy riêng và ghi log ra file: postgres kế thừa stdout của pg_ctl, chạy trực tiếp sẽ làm treo
    $p = Start-Process $file $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput "$logDir\$logName.log" -RedirectStandardError "$logDir\$logName.err.log"
    $null = $p.Handle   # giữ handle để đọc được ExitCode
    $p
}

function Show-Log($names) {
    foreach ($n in $names) {
        foreach ($f in "$root\$n.log", "$root\$n.err.log") {
            if (Test-Path $f) { "----- $f"; Get-Content $f -Tail 30 }
        }
    }
}

# Tắt PostgreSQL tạm của một thư mục lượt chạy rồi xóa thư mục đó.
# Chỉ in bằng Write-Host: hàm này chạy trong finally, kể cả khi bị Ctrl+C (lúc đó ghi ra output sẽ cắt ngang phần dọn).
function Clear-RunDir($dir) {
    $data = Join-Path $dir 'pgdata'
    # Các postgres đang chạy trên đúng thư mục dữ liệu này.
    # pg_ctl đổi \ thành / trong dòng lệnh của postgres nên so sánh sau khi đưa về cùng một kiểu.
    $needle = $data.Replace('\', '/')
    $findOwn = {
        @(Get-CimInstance Win32_Process -Filter "Name = 'postgres.exe'" -ErrorAction Ignore |
            Where-Object { $_.CommandLine -and $_.CommandLine.Replace('\', '/').IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
    }
    # pg_ctl stop gửi lệnh tắt tới PID ghi trong postmaster.pid mà không kiểm tra PID đó là của ai.
    # File cũ (lượt bị tắt ngang, máy khởi động lại) có thể ghi PID nay thuộc postgres khác, kể cả DB thật:
    # chỉ gọi pg_ctl khi PID đó đúng là postgres của thư mục này.
    $pidLine = "$(Get-Content "$data\postmaster.pid" -TotalCount 1 -ErrorAction Ignore)".Trim()
    if ($pidLine -match '^\d+$' -and ((& $findOwn).ProcessId -contains [int]$pidLine)) {
        $stop = Start-Hidden "$pgBin\pg_ctl.exe" "-D `"$data`" -m immediate -w -t 20 stop" 'pg-stop' $dir
        if (-not $stop.WaitForExit(30000)) { $stop.Kill($true) }
    }
    # Còn sót (pg_ctl lỗi hoặc không được gọi) thì tắt hẳn, chỉ đúng các process trỏ vào thư mục đó
    & $findOwn | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction Ignore }
    for ($i = 0; $i -lt 10 -and (Test-Path $dir); $i++) {
        try { Remove-Item $dir -Recurse -Force } catch { Start-Sleep -Milliseconds 500 }
    }
    if (Test-Path $dir) { Write-Host "CẢNH BÁO: chưa xóa được thư mục tạm $dir, hãy xóa tay." -ForegroundColor Yellow }
    else { Write-Host "Đã tắt PostgreSQL tạm và xóa $dir" }
}

# Lượt chạy trước bị tắt ngang (hết giờ, đóng cửa sổ) không kịp dọn: dọn giúp.
# Chỉ đụng thư mục ecom-tests-<12 ký tự> có file owner.txt mà tiến trình ghi trong đó đã chết.
function Remove-StaleRuns {
    Get-ChildItem ([IO.Path]::GetTempPath()) -Directory -Filter 'ecom-tests-*' -ErrorAction Ignore | ForEach-Object {
        $dir = $_.FullName
        $ownerFile = Join-Path $dir 'owner.txt'
        if ($_.Name -notmatch '^ecom-tests-[0-9a-f]{12}$' -or -not (Test-Path $ownerFile)) { return }
        # Dọn giúp mà lỗi (lượt khác cũng đang dọn thư mục này, không đọc được tiến trình) thì bỏ qua, không làm hỏng lượt test này
        try {
            $owner = "$(Get-Content $ownerFile -TotalCount 1 -ErrorAction Ignore)"
            if ($owner -notmatch '^(\d+)\|(\d+)$') { return }
            $ownerPid = [int]$Matches[1]; $ownerStart = $Matches[2]
            $proc = Get-Process -Id $ownerPid -ErrorAction Ignore
            if ($proc) {
                # Không đọc được giờ khởi động (tiến trình hệ thống) thì coi như chủ còn sống, không đụng
                try { $procStart = "$($proc.StartTime.ToFileTimeUtc())" } catch { return }
                if ($procStart -eq $ownerStart) { return }
            }
            Write-Host "Dọn lượt chạy cũ bị ngắt: $dir"
            Clear-RunDir $dir
        } catch {
            Write-Host "CẢNH BÁO: chưa dọn được lượt chạy cũ ở $dir ($($_.Exception.Message)). Bỏ qua." -ForegroundColor Yellow
        }
    }
}

$root = $null; $initdb = $null
$exitCode = 1
try {
    Assert-DotnetSdk
    Set-RunEnv 'MSBUILDDISABLENODEREUSE' '1'   # không để MSBuild node sống sau khi chạy xong
    Set-RunEnv 'DOTNET_CLI_TELEMETRY_OPTOUT' '1'

    $useTempPg = [string]::IsNullOrWhiteSpace($env:ECOM_TEST_PG)
    if ($useTempPg) {
        if (-not (Test-Path "$pgBin\initdb.exe")) { throw "Không thấy PostgreSQL ở $pgBin. Cài PostgreSQL 18 hoặc đặt ECOM_PG_BIN, hoặc đặt ECOM_TEST_PG." }
        Remove-StaleRuns
        $root = Join-Path ([IO.Path]::GetTempPath()) ("ecom-tests-" + [Guid]::NewGuid().ToString('N').Substring(0, 12))
        $pgData = Join-Path $root 'pgdata'
        $null = New-Item -ItemType Directory -Force $root
        # Ghi chủ của thư mục (PID và giờ khởi động) để lượt sau biết thư mục này còn dùng hay đã bị bỏ lại
        [IO.File]::WriteAllText("$root\owner.txt", "$PID|$((Get-Process -Id $PID).StartTime.ToFileTimeUtc())")
        # Tạo cụm DB song song với bước build
        $initdb = Start-Hidden "$pgBin\initdb.exe" "-D `"$pgData`" -U postgres -A trust -E UTF8 --locale=C --no-sync" 'initdb'
    }

    # Các lượt chạy cùng bản checkout dùng chung thư mục build, nên giữ khóa từ lúc build tới khi test xong:
    # lượt khác không ghi đè DLL đang được test. Bản checkout khác (worktree) có khóa riêng, chạy song song được.
    $mutex = [Threading.Mutex]::new($false, "Local\ecom-tests-build-$repoHash")
    try {
        try {
            $acquired = $mutex.WaitOne(0)
            if (-not $acquired) {
                'Một lượt test khác của cùng thư mục code đang chạy, chờ tới lượt (tối đa 10 phút)...'
                # Chờ từng nhịp ngắn để Ctrl+C có tác dụng ngay
                $deadline = (Get-Date).AddMinutes(10)
                while (-not $acquired -and (Get-Date) -lt $deadline) { $acquired = $mutex.WaitOne(500) }
            }
        } catch [Threading.AbandonedMutexException] { $acquired = $true }
        if (-not $acquired) { throw 'Lượt chạy test khác giữ khóa quá 10 phút. Thử lại sau.' }
        Push-Location $repo
        try {
            & dotnet build $target --artifacts-path $artifacts -nologo -v minimal -nodeReuse:false
            if ($LASTEXITCODE -ne 0) { $exitCode = $LASTEXITCODE; throw "Build lỗi (mã $LASTEXITCODE)." }

            if ($useTempPg) {
                if (-not $initdb.WaitForExit(120000)) { throw 'initdb quá 120 giây.' }
                if ($initdb.ExitCode -ne 0) { Show-Log 'initdb'; throw "initdb lỗi (mã $($initdb.ExitCode))." }

                # Cổng có thể bị lượt chạy khác lấy mất giữa lúc kiểm tra và lúc postgres mở: thử lại với cổng khác
                $port = $null
                for ($attempt = 1; $attempt -le 3 -and -not $port; $attempt++) {
                    $candidate = Get-FreePort
                    $pgOpts = "-p $candidate -c listen_addresses=127.0.0.1 -c fsync=off -c synchronous_commit=off -c full_page_writes=off"
                    $pg = Start-Hidden "$pgBin\pg_ctl.exe" "-D `"$pgData`" -o `"$pgOpts`" -l `"$root\postgres.log`" -w -t 30 start" "pg-start-$attempt"
                    if (-not $pg.WaitForExit(40000)) { $pg.Kill($true) }
                    elseif ($pg.ExitCode -eq 0) { $port = $candidate }
                }
                if (-not $port) { Show-Log 'postgres', 'pg-start-3'; throw 'PostgreSQL tạm không lên sau 3 lần thử.' }

                Set-RunEnv 'ECOM_TEST_PG' "Host=127.0.0.1;Port=$port;Username=postgres"
                "PostgreSQL tạm: 127.0.0.1:$port, thư mục $root"
            }

            # -m:1: lần lượt từng project test, cho nhẹ máy và kết quả in ra không xen kẽ
            & dotnet test $target --no-build --artifacts-path $artifacts -nologo -m:1 @TestArgs
            $exitCode = $LASTEXITCODE
        } finally { Pop-Location; $mutex.ReleaseMutex() }
    } finally { $mutex.Dispose() }
}
catch {
    Write-Host "LỖI: $($_.Exception.Message)" -ForegroundColor Red
    if ($exitCode -eq 0) { $exitCode = 1 }
}
finally {
    # Trả biến môi trường trước rồi mới dọn: bị Ctrl+C giữa chừng cũng không để lại ECOM_TEST_PG trỏ vào cổng đã tắt
    foreach ($k in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($k, $savedEnv[$k]) }
    if ($initdb -and -not $initdb.HasExited) { $initdb.Kill($true); $null = $initdb.WaitForExit(10000) }
    if ($root -and (Test-Path $root)) { Clear-RunDir $root }
    Write-Host ("Tổng thời gian: {0:N0} giây, mã thoát $exitCode" -f ((Get-Date) - $started).TotalSeconds)
}
exit $exitCode
