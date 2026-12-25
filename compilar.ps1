# Compila Puente con el compilador de C# que ya trae Windows. No necesita instalar nada.
#   .\compilar.ps1            -> dist\Puente.exe
#   .\compilar.ps1 -Pruebas   -> ademas, pruebas\dist\PuentePruebas.exe
#   .\compilar.ps1 -Salida C:\otra\carpeta   -> los deja ahi (por ejemplo, si el de dist esta abierto)
param([switch]$Pruebas, [switch]$SoloPruebas, [string]$Salida)
$ErrorActionPreference = 'Stop'
$raiz = $PSScriptRoot
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $net 'csc.exe'
if (-not (Test-Path $csc)) { throw 'No se encuentra el compilador de .NET Framework 4 (csc.exe).' }
$dist = if ($Salida) { $Salida } else { Join-Path $raiz 'dist' }
New-Item -ItemType Directory -Force $dist | Out-Null

$refs = 'System.dll', 'System.Core.dll', 'System.Xml.dll', 'System.Numerics.dll', 'System.Security.dll', 'System.ServiceProcess.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Web.Extensions.dll', 'System.Xaml.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll' | ForEach-Object { "/reference:$(Join-Path $net $_)" }
$comunes = @('/nologo', '/unsafe', '/optimize+', '/platform:x64', '/warn:4', '/nowarn:1591', '/utf8output', '/codepage:65001', "/win32manifest:$raiz\app.manifest") + $refs
$recursos = @(Get-ChildItem "$raiz\src" -Recurse -File -Include *.hlsl, *.xaml, *.ico, LICENCIAS.txt | ForEach-Object { "/resource:$($_.FullName),$($_.Name)" })
$fuentes = Get-ChildItem "$raiz\src" -Recurse -Filter *.cs | ForEach-Object FullName
$icono = Join-Path $raiz 'src\puente.ico'

function Invoke-Csc([string[]]$opciones) {
    # Las opciones van en un archivo de respuesta: la linea de comandos se quedaria corta.
    $rsp = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllLines($rsp, ($opciones | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }))
        & $csc '/noconfig' "@$rsp"
        if ($LASTEXITCODE -ne 0) { throw "La compilacion ha fallado ($LASTEXITCODE)" }
    } finally { Remove-Item $rsp -ErrorAction SilentlyContinue }
}

if (-not $SoloPruebas) {
    $op = $comunes + $recursos + @('/target:winexe', "/out:$dist\Puente.exe", '/main:Puente.App.Program')
    if (Test-Path $icono) { $op += "/win32icon:$icono" }
    Invoke-Csc ($op + $fuentes)
    '{0}  {1:N0} KB' -f "$dist\Puente.exe", ((Get-Item "$dist\Puente.exe").Length / 1KB)
}
if ($Pruebas -or $SoloPruebas) {
    $dist = Join-Path $raiz 'pruebas\dist'
    New-Item -ItemType Directory -Force $dist | Out-Null
    $test = Get-ChildItem "$raiz\pruebas" -Recurse -Filter *.cs | ForEach-Object FullName
    Invoke-Csc ($comunes + $recursos + @('/target:exe', "/out:$dist\PuentePruebas.exe", '/main:Puente.Pruebas.Programa') + $fuentes + $test)
    '{0}  {1:N0} KB' -f "$dist\PuentePruebas.exe", ((Get-Item "$dist\PuentePruebas.exe").Length / 1KB)
}
