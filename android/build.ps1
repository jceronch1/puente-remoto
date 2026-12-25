# Desde la raiz de Puente: .\android\build.ps1 [-Sdk C:\Android\Sdk] [-Jdk C:\jdk-17]
param(
    [string]$Sdk = $env:ANDROID_HOME,
    [string]$Jdk = $env:JAVA_HOME,
    [string]$BuildTools = '36.1.0'
)
$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$local = Join-Path (Split-Path $project) 'herramientas-android'
if (!$Sdk) { $Sdk = $env:ANDROID_SDK_ROOT }
if (!$Sdk -and (Test-Path -LiteralPath "$local/sdk")) { $Sdk = "$local/sdk" }
if (!$Sdk) { $Sdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
if (!$Jdk -and (Test-Path -LiteralPath "$local/jdk")) { $Jdk = "$local/jdk" }
if (!$Jdk) {
    $compiler = Get-Command javac.exe -ErrorAction SilentlyContinue
    if ($compiler) { $Jdk = Split-Path (Split-Path $compiler.Source) }
}
if (!$Jdk) { throw 'Indica la ruta de un JDK 17 o posterior con -Jdk o JAVA_HOME.' }

$tools = Join-Path $Sdk "build-tools/$BuildTools"
$platform = Join-Path $Sdk 'platforms/android-36/android.jar'
$java = Join-Path $Jdk 'bin/java.exe'
$javac = Join-Path $Jdk 'bin/javac.exe'
$jar = Join-Path $Jdk 'bin/jar.exe'
$keytool = Join-Path $Jdk 'bin/keytool.exe'
$aapt2 = Join-Path $tools 'aapt2.exe'
$zipalign = Join-Path $tools 'zipalign.exe'
$signer = Join-Path $tools 'lib/apksigner.jar'
$d8 = Join-Path $tools 'lib/d8.jar'
foreach ($path in @($platform, $java, $javac, $jar, $keytool, $aapt2, $zipalign, $signer, $d8)) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Falta la herramienta $path" }
}

function Invoke-BuildTool([string]$Tool, [string[]]$ToolArgs) {
    & $Tool @ToolArgs
    if ($LASTEXITCODE -ne 0) { throw "Error al ejecutar $Tool (codigo $LASTEXITCODE)." }
}

$buildRoot = Join-Path $PSScriptRoot 'build'
$work = Join-Path $buildRoot ([guid]::NewGuid().ToString('N'))
$signing = Join-Path $PSScriptRoot '.signing'
$dist = Join-Path $project 'dist'
New-Item -ItemType Directory -Force -Path "$work/generated", "$work/classes", "$work/dex", $signing, $dist | Out-Null
try {
    Invoke-BuildTool $aapt2 @('compile', '--dir', "$PSScriptRoot/res", '-o', "$work/res.zip")
    Invoke-BuildTool $aapt2 @('link', '-I', $platform, '--manifest', "$PSScriptRoot/AndroidManifest.xml",
        '--java', "$work/generated", '-o', "$work/linked.apk", "$work/res.zip")
    $sources = @(Get-ChildItem -LiteralPath "$PSScriptRoot/src", "$work/generated" -Recurse -File -Filter '*.java' | ForEach-Object FullName)
    Invoke-BuildTool $javac (@('--release', '8', '-encoding', 'UTF-8', '-cp', $platform, '-d', "$work/classes") + $sources)
    Invoke-BuildTool $jar @('cf', "$work/classes.jar", '-C', "$work/classes", '.')
    Invoke-BuildTool $java @('-cp', $d8, 'com.android.tools.r8.D8', '--release', '--min-api', '26',
        '--lib', $platform, '--output', "$work/dex", "$work/classes.jar")
    Invoke-BuildTool $jar @('uf', "$work/linked.apk", '-C', "$work/dex", 'classes.dex')
    Invoke-BuildTool $zipalign @('-f', '4', "$work/linked.apk", "$work/aligned.apk")

    # La misma clave identifica las actualizaciones. Guardar aparte la carpeta .signing completa.
    $key = Join-Path $signing 'puente.p12'
    $secret = Join-Path $signing 'password.txt'
    if (!(Test-Path -LiteralPath $key)) {
        if (Test-Path -LiteralPath $secret) { throw 'Falta puente.p12. Restaura la copia privada de .signing.' }
        $bytes = New-Object byte[] 32
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
        [IO.File]::WriteAllText($secret, [Convert]::ToBase64String($bytes), [Text.Encoding]::ASCII)
        Invoke-BuildTool $keytool @('-genkeypair', '-storetype', 'PKCS12', '-keystore', $key,
            '-alias', 'puente', '-storepass:file', $secret, '-keyalg', 'RSA',
            '-keysize', '3072', '-validity', '10000', '-dname', 'CN=Puente')
    }
    if (!(Test-Path -LiteralPath $secret)) { throw 'Falta password.txt. Restaura la copia privada de .signing.' }
    $artifact = "$work/Puente.apk"
    Invoke-BuildTool $java @('-jar', $signer, 'sign', '--ks', $key, '--ks-key-alias', 'puente',
        '--ks-pass', "file:$secret", '--out', $artifact, "$work/aligned.apk")
    Invoke-BuildTool $java @('-jar', $signer, 'verify', '--verbose', $artifact)
    Invoke-BuildTool $zipalign @('-c', '4', $artifact)
    Copy-Item -LiteralPath $artifact -Destination $dist -Force
    Write-Host "APK verificada: $dist\Puente.apk"
} finally {
    $resolvedWork = (Resolve-Path -LiteralPath $work).Path
    $resolvedRoot = (Resolve-Path -LiteralPath $buildRoot).Path
    if ($resolvedWork.StartsWith($resolvedRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
}
