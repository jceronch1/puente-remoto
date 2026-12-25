# Puente

Escritorio remoto y copia de archivos entre equipos con Windows, al estilo de AnyDesk o RustDesk. Te conectas con un número de 9 cifras y una contraseña. Es un solo archivo de 0,7 MB, sin instalación ni cuentas obligatorias.

**[Descargar Puente.exe](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.exe)** · [Guía completa](LEEME.md)

![Ventana principal, con el número y la contraseña de este equipo y la lista de los demás](imagenes/principal.png)

*El número y la contraseña de la imagen son de ejemplo.*

## Qué hace

- Ver y manejar otro PC, con sonido y portapapeles compartido.
- Copiar archivos y carpetas en los dos sentidos, también sin abrir la pantalla. Si se corta, la copia sigue donde estaba.
- Encontrar los equipos de tu red sin configurar nada.
- Conectar desde fuera de tu red de tres maneras: directamente, con Tailscale o con un servidor tuyo.
- Entrar sin nadie delante, con una contraseña permanente y un servicio de Windows opcional.

## Instalación

Hace falta Windows 11 de 64 bits. En Windows 10 debería funcionar, pero no está comprobado.

1. Descarga [Puente.exe](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.exe) en los dos equipos y guárdalo en una carpeta fija.
2. Ábrelo. No está firmado, así que Windows puede avisar: pulsa **Más información** y **Ejecutar de todas formas**.
3. En el equipo al que quieres entrar, permite el acceso si Windows pregunta por el cortafuegos.

Usa la misma versión en los dos equipos.

## Uso

### Conectar en la misma red

1. En el otro equipo, mira su **número** y su **contraseña temporal**.
2. En el tuyo, escribe el número, pulsa **Conectar** y pon la contraseña.

La próxima vez lo tendrás en **Tus equipos**. Durante la sesión, Ctrl+Alt+Intro pone la pantalla completa.

### Copiar archivos

Escribe el número y pulsa **Archivos**, o pulsa la carpeta en la tarjeta del equipo. A la izquierda está tu equipo y a la derecha el otro: selecciona lo que quieras y pulsa la flecha, o arrástralo.

![Ventana para copiar archivos entre los dos equipos](imagenes/archivos.webp)

### Entrar cuando no hay nadie delante

En el equipo al que quieres entrar, abre **Ajustes → Acceso a este equipo**, pon una contraseña permanente e instala el servicio. Ahí también decides qué puede hacer quien se conecte.

![Ajustes de acceso a este equipo](imagenes/ajustes.png)

### Conectar desde Internet

Actívalo en **Ajustes → Por Internet**, igual en los dos equipos:

| Manera | Cuándo conviene |
|---|---|
| **Sin cuentas ni servidores** | Lo primero que conviene probar. No todas las redes lo permiten |
| **Con Tailscale** | Conecta casi siempre. Hay que iniciar sesión con la misma cuenta en los dos, pero no instalar nada más |
| **Con un servidor tuyo** | Uno de tus PC, o un Linux con [rele.py](rele/rele.py) |

Los pasos de cada una están en la [guía](LEEME.md#entrar-desde-internet).

## Seguridad

- La contraseña no viaja por la red (SRP-6a) y todo va cifrado (AES-256-GCM).
- Tras varios fallos seguidos hay que esperar para volver a probar.
- Si dejas un equipo accesible desde Internet, pon una contraseña permanente larga.
- Nadie ha auditado el código y no hay segundo factor.

## Estado

Funciona entre dos PC en la misma red, y entre redes distintas ha conectado directamente por IPv6. Por IPv4 solo está probada con routers simulados, y la parte de Tailscale, contra su programa oficial en un solo PC, pero todavía no con una cuenta real. El resto está en [Límites](LEEME.md#límites), y los problemas habituales, en [Si algo falla](LEEME.md#si-algo-falla).

## Compilar

Se compila con el compilador de C# que ya trae Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\compilar.ps1
```

## Licencia

[MIT](LICENSE). La parte de Tailscale está escrita a partir de su código y del de WireGuard, que conservan sus [licencias](src/LICENCIAS.txt). Puente no tiene relación con Tailscale Inc.
