# Prueba de extremo a extremo sin telefono ni SDK de Android.
param([string]$Jdk = $env:JAVA_HOME)
$ErrorActionPreference = 'Stop'
if (!$Jdk) { $Jdk = "$PSScriptRoot\..\..\..\herramientas-android\jdk" }
if (!(Test-Path -LiteralPath "$Jdk\bin\javac.exe")) { throw 'Indica un JDK 17 con -Jdk.' }
$src = "$PSScriptRoot\..\src\es\puente"
$temp = [IO.Path]::GetTempPath()
$work = (New-Item -ItemType Directory -Path (Join-Path $temp ("PuenteJVM-" + [guid]::NewGuid().ToString('N')))).FullName
$before = [Console]::OutputEncoding
$server = $null
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    & "$Jdk\bin\javac.exe" --release 8 -encoding UTF-8 -d $work -sourcepath "$PSScriptRoot\..\src" "$PSScriptRoot\Interop.java"
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo compilar la prueba Java.' }

    $socket = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    try { $udp = $socket.Client.LocalEndPoint.Port } finally { $socket.Dispose() }
    $run = [Diagnostics.ProcessStartInfo]::new('powershell.exe')
    $run.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSScriptRoot\host.ps1`" -Seconds 90 -UdpPort $udp -StopFile `"$work\stop`""
    $run.UseShellExecute = $false
    $run.CreateNoWindow = $true
    $run.RedirectStandardOutput = $true
    $run.StandardOutputEncoding = [Text.Encoding]::UTF8
    $server = [Diagnostics.Process]::Start($run)
    $first = $server.StandardOutput.ReadLineAsync()
    if (!$first.Wait(20000)) { throw 'El PC de prueba no se inicio a tiempo.' }
    $ready = $first.Result
    if ($ready -notlike 'READY *') { throw "Fallo el arranque del PC de prueba. $ready" }
    & "$Jdk\bin\java.exe" '-Dfile.encoding=UTF-8' -cp $work es.puente.Interop $ready
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la prueba de interoperabilidad.' }
} finally {
    [Console]::OutputEncoding = $before
    if ($server) {
        [IO.File]::WriteAllText("$work\stop", '')
        $events = $server.StandardOutput.ReadToEnd() -split '\r?\n'
        $server.WaitForExit()
        $result = $server.ExitCode
        $server.Dispose()
    }
    $folder = (Resolve-Path -LiteralPath $work).Path
    if ((Split-Path $folder) -eq (Resolve-Path -LiteralPath $temp).Path.TrimEnd('\') -and (Split-Path -Leaf $folder) -match '^PuenteJVM-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $folder -Recurse -Force
    }
}

# Verifica el destino de la entrada mediante el TestSink de Windows.
if ($result -ne 0 -or $events -notcontains 'STOP') { throw 'Cierre inesperado del PC simulado.' }
foreach ($expected in 'SESSION open *', 'MOUSE * flags=2 *', 'MOUSE * flags=4 *', 'MOUSE * flags=2048 data=-120',
        'KEY vk=17 * flags=0', 'KEY vk=17 * flags=2', 'KEY vk=65 * flags=0', 'KEY vk=65 * flags=2',
        'KEY vk=0 scan=241 flags=4', 'KEY vk=0 scan=8364 flags=4', 'SESSION closed') {
    if (@($events -like $expected).Count -ne 2) { throw "Falta un evento en el PC de prueba ($expected)." }
}
Write-Output 'OK  Dos sesiones, clic, rueda, Ctrl+A y texto Unicode recibidos en Windows'
