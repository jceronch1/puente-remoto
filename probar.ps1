# Ejecuta a la vez varias pruebas independientes y muestra la salida de cada una al terminar.
#   .\probar.ps1 "red" "sesion acceso" "sesion lenta 20/20"
param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Pruebas)
$exe = Join-Path $PSScriptRoot 'pruebas\dist\PuentePruebas.exe'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('puente-probar-' + $PID)
New-Item -ItemType Directory -Force $tmp | Out-Null
$lista = @(); $n = 0
foreach ($p in $Pruebas) {
    $n++; $sal = "$tmp\$n.txt"
    $lista += [pscustomobject]@{ Nombre = $p; Salida = $sal; Inicio = Get-Date; Proceso = Start-Process $exe -ArgumentList $p -NoNewWindow -PassThru -RedirectStandardOutput $sal -RedirectStandardError "$sal.err" }
    $null = $lista[-1].Proceso.Handle
}
$mal = 0
foreach ($x in $lista) {
    if (-not $x.Proceso.WaitForExit(170000)) { $x.Proceso.Kill(); "=== $($x.Nombre): NO TERMINA"; $mal++ }
    else { "=== {0}: codigo {1}, {2:0} s" -f $x.Nombre, $x.Proceso.ExitCode, ($x.Proceso.ExitTime - $x.Inicio).TotalSeconds; if ($x.Proceso.ExitCode -ne 0) { $mal++ } }
    [IO.File]::ReadAllText($x.Salida); $e = [IO.File]::ReadAllText("$($x.Salida).err"); if ($e) { $e }
}
Remove-Item -Recurse -Force $tmp
"PRUEBAS CON FALLOS: $mal"