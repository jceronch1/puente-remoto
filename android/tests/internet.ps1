# La APK llama a un PC por su numero en un Internet simulado, con routers de varios tipos, cortes y perdidas.
#   .\internet.ps1          -> todas las pruebas, en menos de un minuto
#   .\internet.ps1 -Real    -> por la red publica de BitTorrent, con un numero al azar (este PC necesita IPv6)
param([string]$Jdk = $env:JAVA_HOME, [switch]$Real)
$ErrorActionPreference = 'Stop'
if (!$Jdk) { $Jdk = "$PSScriptRoot\..\..\..\herramientas-android\jdk" }
if (!(Test-Path -LiteralPath "$Jdk\bin\javac.exe")) { throw 'Indica un JDK 17 con -Jdk.' }
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..\..").Path
$java = (Resolve-Path -LiteralPath "$Jdk\bin\java.exe").Path
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("PuenteInternet-" + [guid]::NewGuid().ToString('N')))).FullName
try {
    & "$Jdk\bin\javac.exe" --release 8 -encoding UTF-8 -d "$work\java" -sourcepath "$root\android\src" "$PSScriptRoot\Interop.java"
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo compilar la parte Java.' }
    & "$root\compilar.ps1" -SoloPruebas | Out-Null
    $tests = if ($Real) { 'real 6' } else { 0..9 | ForEach-Object { "encuentro $_" }; 0..11 | ForEach-Object { "casos $_" } }
    # De nueve en nueve, porque miden tiempos y con el equipo cargado fallarian.
    $runs = @()
    foreach ($test in $tests) {
        while (@($runs | Where-Object { !$_.Process.HasExited }).Count -ge 9) { Start-Sleep -Milliseconds 200 }
        $output = "$work\$($runs.Count).txt"
        $process = Start-Process "$root\pruebas\dist\PuentePruebas.exe" -ArgumentList "internet movil `"$java`" `"$work\java`" $test" -NoNewWindow -PassThru -RedirectStandardOutput $output
        $null = $process.Handle
        $runs += [pscustomobject]@{ Process = $process; Output = $output }
    }
    $failed = 0
    foreach ($run in $runs) {
        $run.Process.WaitForExit()
        if ($run.Process.ExitCode -ne 0) { $failed++ }
        Get-Content -LiteralPath $run.Output -Encoding UTF8 | Where-Object { $_ -match '^\s+(bien|FALLO)|EXCEP' }
    }
    if ($failed) { throw "Fallan $failed de $($runs.Count) pruebas." }
    "Todo bien, $($runs.Count) pruebas."
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
