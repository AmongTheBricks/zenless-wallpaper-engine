# Sequentially run the second (final) denoise pass over every 6K denoiser tree.
#
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\run_denoise_final.ps1
#
# Per tree: python -u scripts\denoise_final_pass.py --tree "model-testing-6k-denoised\<tree>"
#   stdout -> model-testing-6k-denoised\_logs\final-<tree>.log
#   stderr -> model-testing-6k-denoised\_logs\final-<tree>.err.log
# Status  -> model-testing-6k-denoised\_logs\final-status.json (rewritten after each run)
#
# Writes <tree>\_denoise-final\<Character>\<cN>\<model>.png (RGBA) and
# <tree>\_denoise-final\_preview\<Character>\<cN>\<model>.png (32 px checker, RGB).
# Read-only with respect to the raw trees, the library and originalArt.

$ErrorActionPreference = 'Continue'
$root = 'C:\Users\wstap\Documents\dev\Git\background-zenless'
$logs = Join-Path $root 'model-testing-6k-denoised\_logs'
$statusPath = Join-Path $logs 'final-status.json'
$passScript = 'scripts\denoise_final_pass.py'

Set-Location $root
New-Item -ItemType Directory -Force -Path $logs | Out-Null

$trees = @('Archiver-Soft', 'Archiver-Medium', 'SCUNet')

$status = @()
$driverStarted = (Get-Date).ToString('o')
Write-Output ("[{0}] driver start: {1} tree(s)" -f $driverStarted, $trees.Count)
Write-Output ("root:   {0}" -f $root)
Write-Output ("logs:   {0}" -f $logs)
Write-Output ("status: {0}" -f $statusPath)

foreach ($tree in $trees) {
    $treeArg = 'model-testing-6k-denoised\{0}' -f $tree
    $out = Join-Path $logs ('final-{0}.log' -f $tree)
    $err = Join-Path $logs ('final-{0}.err.log' -f $tree)
    $entry = [ordered]@{
        tree = $tree
        command = ('python -u {0} --tree "{1}"' -f $passScript, $treeArg)
        stdout = ('model-testing-6k-denoised\_logs\final-{0}.log' -f $tree)
        stderr = ('model-testing-6k-denoised\_logs\final-{0}.err.log' -f $tree)
        output = ('model-testing-6k-denoised\{0}\_denoise-final' -f $tree)
        started = $null
        finished = $null
        exit_code = $null
        seconds = $null
        state = 'running'
    }

    Write-Output ("[{0}] start {1}" -f (Get-Date).ToString('o'), $tree)
    $entry.started = (Get-Date).ToString('o')
    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $proc = Start-Process -FilePath 'python' `
            -ArgumentList @('-u', $passScript, '--tree', ('"{0}"' -f $treeArg)) `
            -WorkingDirectory $root -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $out -RedirectStandardError $err
        $entry.exit_code = $proc.ExitCode
        $entry.state = if ($proc.ExitCode -eq 0) { 'ok' } else { 'failed' }
    } catch {
        $entry.exit_code = -1
        $entry.state = 'failed'
        Add-Content -Path $err -Value ("driver exception: {0}" -f $_)
    }
    $timer.Stop()
    $entry.seconds = [math]::Round($timer.Elapsed.TotalSeconds, 1)
    $entry.finished = (Get-Date).ToString('o')
    $status += [pscustomobject]$entry
    $status | ConvertTo-Json -Depth 5 | Set-Content -Path $statusPath -Encoding UTF8
    Write-Output ("[{0}] done  {1}: exit={2} {3}s state={4}" -f `
        $entry.finished, $tree, $entry.exit_code, $entry.seconds, $entry.state)
}

$summary = [ordered]@{
    generated_at = (Get-Date).ToString('o')
    driver_started = $driverStarted
    root = $root
    script = $passScript
    status = ('model-testing-6k-denoised\_logs\final-status.json')
    failed = @($status | Where-Object { $_.state -ne 'ok' }).Count
    runs = $status
}
$summary | ConvertTo-Json -Depth 5 | Set-Content -Path $statusPath -Encoding UTF8
Write-Output ("[{0}] driver finish: {1} failed run(s)" -f `
    (Get-Date).ToString('o'), $summary.failed)
