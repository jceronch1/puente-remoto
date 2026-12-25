# Puente

Controla un PC desde Android o Windows con el número del equipo y una contraseña. Entre equipos Windows también puedes copiar archivos. El programa de PC ocupa 0,7 MB y funciona sin instalación.

**[Puente para Android](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.apk)** · **[Puente para Windows](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.exe)** · [Guía de Windows](LEEME.md)

## Manejar el PC desde Android

Abre Puente en el PC y activa **Permitir conexiones**. Instala [Puente.apk](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.apk) en un celular con Android 8 o posterior, escribe el número de 9 cifras y la contraseña que muestra el PC y pulsa **Conectar**. Es igual en la misma red que desde otra, también con datos móviles.

<img src="imagenes/android-inicio.png" width="22%" alt="Puente en el celular: número del PC, contraseña y botón Conectar"> <img src="imagenes/android-sesion.png" width="75%" alt="El escritorio del PC en el celular en horizontal, con la fila de atajos y la barra de controles">

*Los datos de las imágenes son de ejemplo.*

Algunas redes no permiten la conexión directa. En ese caso, prueba con otra o usa tu propio servidor de Puente. [Guía de Android, gestos y compilación](android/README.md).

## Puente para Windows

![Ventana principal, con el número y la contraseña de este equipo y la lista de los demás](imagenes/principal.png)

*Los nombres, los números y la contraseña de la imagen son de ejemplo.*

### Qué hace

- Ver y manejar otro PC, con sonido y portapapeles compartido.
- Copiar archivos y carpetas en los dos sentidos, también sin abrir la pantalla. Si se corta, la copia sigue donde estaba.
- Conectar por el número en la misma red y desde otra, sin configurar nada.
- En las redes que no lo permitan, conectar con Tailscale o con un servidor tuyo.
- Entrar sin nadie delante, con una contraseña permanente y un servicio de Windows opcional.

### Instalación

Hace falta Windows 11 de 64 bits. En Windows 10 debería funcionar, pero no está comprobado.

1. Descarga [Puente.exe](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.exe) en los dos equipos y guárdalo en una carpeta fija.
2. Ábrelo. No está firmado, así que Windows puede avisar la primera vez. Pulsa **Más información** y, en la ventana que sale después, **Ejecutar de todas formas**:

   <img src="imagenes/aviso-1.png" width="48%" alt="Aviso «Windows protegió su PC»: pulsa Más información"> <img src="imagenes/aviso-2.png" width="48%" alt="El mismo aviso con la aplicación Puente.exe: pulsa Ejecutar de todas formas">

3. En el equipo al que quieres entrar, permite el acceso si Windows pregunta por el cortafuegos.

Usa la misma versión en los dos equipos.

## Uso

### Conectar

1. En el otro equipo, mira su **número** y su **contraseña temporal**.
2. En el tuyo, escribe el número, pulsa **Conectar** y pon la contraseña.

Es igual si los dos están en la misma red o en redes distintas. La próxima vez lo tendrás en **Tus equipos**. Durante la sesión, Ctrl+Alt+Intro pone la pantalla completa.

### Copiar archivos

Escribe el número y pulsa **Archivos**, o pulsa la carpeta en la tarjeta del equipo. A la izquierda está tu equipo y a la derecha el otro: selecciona lo que quieras y pulsa la flecha, o arrástralo.

![Ventana para copiar archivos entre los dos equipos](imagenes/archivos.webp)

### Entrar cuando no hay nadie delante

En el equipo al que quieres entrar, abre **Ajustes → Acceso a este equipo**, pon una contraseña permanente e instala el servicio. Ahí también decides qué puede hacer quien se conecte.

![Ajustes de acceso a este equipo](imagenes/ajustes.png)

### Si desde otra red no conecta

Fuera de tu red, los equipos se localizan en la red pública de BitTorrent y se conectan directamente entre ellos. No todas las redes lo permiten. Para esas hay otras dos maneras en **Ajustes → Por Internet**, que se activan igual en los dos equipos:

| Manera | Cuándo conviene |
|---|---|
| **Con Tailscale** | Conecta casi siempre. Hay que iniciar sesión con la misma cuenta en los dos, pero no instalar nada más |
| **Con un servidor tuyo** | Uno de tus PC, o un Linux con [rele.py](rele/rele.py) |

Los pasos de cada una están en la [guía](LEEME.md#entrar-desde-internet).

## Seguridad

- La contraseña no viaja por la red (SRP-6a) y todo va cifrado (AES-256-GCM).
- Tras varios fallos seguidos hay que esperar para volver a probar.
- Quien sepa tu número puede llegar desde Internet hasta la petición de contraseña. Si pones una permanente, que sea larga.
- Mientras Puente está abierto, la dirección de Internet del equipo se ve en la red pública de BitTorrent; su número y su nombre, no. Viene así de fábrica. Se apaga en **Ajustes → Por Internet**, por ejemplo si en tu trabajo no se permite BitTorrent.
- Nadie ha auditado el código y no hay segundo factor.

## Estado

Funciona entre dos PC en la misma red, y entre redes distintas ha conectado directamente por IPv6. Por IPv4 solo está probada con routers simulados, y la parte de Tailscale, contra su programa oficial en un solo PC, pero todavía no con una cuenta real. La APK ya ha funcionado en un celular. Con datos móviles, que se pueda conectar depende de la operadora. El resto está en [Límites](LEEME.md#límites), y los problemas habituales, en [Si algo falla](LEEME.md#si-algo-falla).

## Compilar

Se compila con el compilador de C# que ya trae Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\compilar.ps1
```

## Licencia

[MIT](LICENSE). La parte de Tailscale está escrita a partir de su código y del de WireGuard, que conservan sus [licencias](src/LICENCIAS.txt). Puente no tiene relación con Tailscale Inc.
