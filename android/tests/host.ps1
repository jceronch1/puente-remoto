# PC de pruebas en 127.0.0.1. Para probar el rele y la busqueda, por ejemplo:
#   .\host.ps1 -Seconds 90 -Relay -UdpPort 21901
# El puerto TCP se elige al arrancar salvo que se especifique -Port.
param(
    [ValidateRange(1,86400)][int]$Seconds = 120,
    [ValidateRange(0,65535)][int]$Port = 0,
    [ValidateRange(0,65535)][int]$UdpPort = 0,
    [switch]$Relay, [switch]$Quiet, [switch]$ViewOnly, [switch]$Demo,
    [string]$StopFile = '-'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..\..").Path
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("PuenteAndroid-" + [guid]::NewGuid().ToString('N')))).FullName
$beforeEncoding = [Console]::OutputEncoding
try {
    # Solo las copias de prueba cambian. TestSink intercepta raton y teclado, pero
    # Lock y Ctrl+Alt+Supr se ejecutarian por otro camino. Tampoco se anuncia la
    # identidad del PC real (nombre, usuario, MAC, direcciones de red).
    $fixtures = @{
        'HostSession.cs' = @{
            'Run((HostCommand)r.U8());' = 'Console.WriteLine("COMMAND ignored={0}", r.U8());'
            'server.Describe().Write(w);' = 'AndroidHost.Describe(server).Write(w);'
        }
        'Discovery.cs' = @{
            's.Discoverable ? Environment.MachineName' = 's.Discoverable ? "PC de prueba"'
            's.Discoverable ? Host.HostServer.SystemName()' = 's.Discoverable ? "Windows"'
        }
        'Relay.cs' = @{ 'HostServer.LocalAddresses()' = 'new IPAddress[0]' }
    }
    $sources = Get-ChildItem "$root\src" -Recurse -File -Filter *.cs | ForEach-Object {
        $path = $_.FullName
        if ($fixtures.ContainsKey($_.Name)) {
            $code = [IO.File]::ReadAllText($path)
            foreach ($item in $fixtures[$_.Name].GetEnumerator()) {
                if (!$code.Contains($item.Key)) { throw "Revisa el aislamiento de la prueba en $path." }
                $code = $code.Replace($item.Key, $item.Value)
            }
            $path = Join-Path $work $_.Name
            [IO.File]::WriteAllText($path, $code)
        }
        $path
    }
    $references = 'System', 'System.Core', 'System.Xml', 'System.Numerics', 'System.Security', 'System.ServiceProcess', 'System.Drawing', 'System.Windows.Forms', 'System.Web.Extensions', 'System.Xaml', 'WPF\WindowsBase', 'WPF\PresentationCore', 'WPF\PresentationFramework' | ForEach-Object { "/reference:$net\$_.dll" }
    $options = @('/nologo', '/unsafe', '/optimize+', '/platform:x64', '/nowarn:0649', '/codepage:65001', '/utf8output', '/target:exe',
        '/define:ANDROID_TEST_HOST', '/main:Puente.AndroidHost', "/out:$work\Host.exe", "/win32manifest:$root\app.manifest",
        "/resource:$root\src\Video\shaders.hlsl,shaders.hlsl", "$PSScriptRoot\Host.cs") + $references + $sources
    [IO.File]::WriteAllLines("$work\host.rsp", [string[]]($options | ForEach-Object { '"' + $_ + '"' }))
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    & "$net\csc.exe" '/noconfig' "@$work\host.rsp"
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la compilacion del PC de pruebas.' }
    $image = if ($Demo) { Join-Path $root 'imagenes\principal.png' } else { '-' }
    & "$work\Host.exe" $Seconds $Port $UdpPort $Relay.IsPresent $Quiet.IsPresent $ViewOnly.IsPresent $StopFile $image
    if ($LASTEXITCODE -ne 0) { throw "El PC de pruebas termino con codigo $LASTEXITCODE." }
} finally {
    [Console]::OutputEncoding = $beforeEncoding
    # La carpeta es exclusiva de esta ejecucion. No se borran subcarpetas.
    Get-ChildItem -LiteralPath $work -File | ForEach-Object { Remove-Item -LiteralPath $_.FullName }
    [IO.Directory]::Delete($work)
}
