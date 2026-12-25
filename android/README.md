# Puente para Android

**[Descargar Puente.apk](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.apk)** · [Puente.exe para el PC](https://github.com/jceronch1/puente-remoto/raw/main/dist/Puente.exe)

La versión 1.1.0 permite ver y controlar un PC con Puente 1.3 desde un celular o una tableta con Android 8.0 o posterior. Solo hacen falta el número y la contraseña del PC, también con datos móviles. El PC conserva el control de los permisos y puede terminar la sesión en cualquier momento.

## Primera conexión

1. Abre `Puente.exe` en el PC y comprueba que **Permitir conexiones** está activado. Si aparece una pregunta del cortafuegos de Windows, permite el acceso en tu red privada.
2. Descarga `Puente.apk` con el navegador del celular o cópiala desde el PC. Ábrela desde **Archivos** e instálala. Android puede pedir permiso para instalar aplicaciones desde esa fuente. Si ya tienes la 1.0.0, instala esta encima.
3. En el celular, escribe el número de 9 cifras del PC. Es el mismo en su red y fuera de ella. Si los dos están en la misma, también puedes elegir el PC en **En esta red** o escribir el valor de **Dirección en esta red** que aparece en Windows.
4. Escribe la contraseña temporal o permanente y pulsa **Conectar**. Si Puente pide autorización en Windows, acepta allí.

<img src="../imagenes/android-inicio.png" width="230" alt="Formulario de conexión de Puente en Android, con el último PC de prueba y el botón para buscar equipos">

La app recuerda el último equipo, su identificador, si usaste un servidor y unas direcciones de la red pública para encontrarlo antes la próxima vez. Pulsa **Olvidar** para borrarlo. La contraseña y el código del servidor no se guardan. La sesión se cierra cuando la app deja de estar visible.

## Manejar el escritorio

| Acción | Gesto o botón |
| --- | --- |
| Clic, doble clic y clic derecho | Toca una vez, dos veces o mantén pulsado y suelta. |
| Mover una ventana o seleccionar | Arrastra con un dedo. |
| Desplazar una página | Con la imagen ajustada, desliza dos dedos a la vez. |
| Ampliar o reducir | Separa o junta dos dedos. Con zoom, desliza ambos para mover la vista. Las cuatro esquinas restablecen el tamaño. |
| Apuntar con precisión | Toca el ratón para activar el panel táctil. Desliza un dedo y toca para hacer clic donde esté el puntero. Para arrastrar, mantén pulsado y mueve el dedo tras la vibración. |
| Escribir | Toca el teclado. La flecha abre una fila desplazable con Esc, Tab, Win, Alt+Tab, Ctrl+C, Ctrl+V, las flechas y F1 a F12. |
| Ver más espacio | Gira el celular y elige **… → Pantalla completa**. El botón flotante recupera la barra. |
| Cambiar de monitor o bajar el consumo | Abre **…** y elige **Cambiar de pantalla** o **Ahorrar datos**. |
| Salir | Pulsa el botón rojo y confirma **Desconectar**. |

![Visor Android en horizontal con la fila de atajos desplegada](../imagenes/android-sesion.png)

Ambas capturas son del emulador. El PC de prueba transmite la [imagen de ejemplo de Windows](../imagenes/principal.png) con datos ficticios.

## Desde otra red

Con datos móviles o desde otra wifi se conecta igual, con el número y la contraseña. La app busca el PC a la vez en la red del celular y por Internet, y usa el primer camino que se abre. Por Internet, los dos se localizan en la red pública de BitTorrent y se conectan directamente, sin cuentas ni servidores. En Puente 1.3 viene activado de fábrica.

- **Qué se ve del celular**. Mientras conecta, su dirección de Internet se ve en esa red. El número del PC y la contraseña, no.
- **Qué gasta**. Casi todo es la imagen. Para reducirla, abre **…** y elige **Ahorrar datos**. La app no busca por Internet hasta que pulsas **Conectar**.
- **Si se corta**. La sesión vuelve sola si la cobertura regresa antes de 3 minutos. También al pasar de la wifi a los datos móviles, si conectaste por el número o desde la lista.

No hay servidor de reserva, así que no funciona en todas las redes. Ayuda que el celular y el PC tengan IPv6. Si los routers no dejan abrir un camino directo, la app te lo dice. En ese caso, prueba con otra red o de una de estas dos maneras:

- **Con tu servidor de Puente**. Si ya [configuraste el servidor](../LEEME.md#con-uno-de-tus-pc-como-servidor), escribe el número del PC, pulsa **Usar mi servidor** y pega el código completo `puente://…`. La contraseña del PC se escribe en su propio campo. El código contiene la clave del servidor y debes mantenerlo en privado.
- **Por dirección**. Usa una IP o nombre al que puedas llegar desde el celular, por ejemplo la dirección privada de una VPN instalada en ambos dispositivos. Puente usa TCP 21900 por defecto y admite `nombre:puerto` y `[IPv6]:puerto`.

La APK no incluye el cliente de Tailscale de Windows, audio, transferencia de archivos ni sincronización del portapapeles. Ctrl+C y Ctrl+V operan dentro del PC.

## Si algo falla

- Si el PC no sale en **En esta red**, escribe su número. Algunas redes de invitados aíslan sus dispositivos y otras filtran la búsqueda por UDP 21900.
- **«…no aparece ni en esta red ni por Internet»**. Comprueba el número, y que el PC esté encendido y con Puente abierto. Si debajo de su número pone **Usarlo también desde Internet**, púlsalo.
- **«…los routers no dejan abrir un camino directo»**. Cambia de red en el celular, por ejemplo de datos móviles a una wifi, o usa tu servidor.
- **«…desde aquí no se le puede buscar por Internet»**. El celular no tiene conexión o esa red bloquea BitTorrent.
- Si el equipo guardado ya no coincide, confirma su identidad en el PC antes de pulsar **Olvidar** y conectar de nuevo.
- Si ves la pantalla pero no puedes actuar, revisa **Ajustes → Acceso a este equipo** en Windows. Para la pantalla de inicio y avisos de administrador, consulta el [servicio opcional](../LEEME.md#entrar-cuando-no-hay-nadie-delante).
- Si la imagen se detiene, pulsa **… → Actualizar imagen**. El visor admite escritorios de hasta 9 437 184 píxeles y usa el decodificador H.264 del dispositivo. Si el decodificador no admite la resolución, baja la del monitor en Windows.

## Compilar y verificar

Desde la carpeta `puente`, con PowerShell, JDK 17, Android SDK Platform 36 y Build Tools 36.1.0, ejecuta

```powershell
.\android\build.ps1 -Sdk 'C:\ruta\al\Android\Sdk' -Jdk 'C:\ruta\al\jdk'
.\android\tests\probar.ps1 -Jdk 'C:\ruta\al\jdk'
.\android\tests\internet.ps1 -Jdk 'C:\ruta\al\jdk'
```

Puedes omitir las rutas si están configuradas `ANDROID_HOME` y `JAVA_HOME` o si las herramientas se encuentran en `..\herramientas-android\sdk` y `..\herramientas-android\jdk`. El script compila el paquete `es.puente`, firma y verifica `dist\Puente.apk`. Guarda una copia privada de la carpeta `android\.signing` para firmar futuras actualizaciones con la misma clave. Está excluida de Git.

Las pruebas automáticas ejecutan con Java todo lo que no depende de Android. `probar.ps1` lo conecta al servidor C# en la dirección de bucle local y comprueba búsqueda, contraseñas, rechazo de otro equipo, mensajes cifrados, vídeo, baldosas exactas y controles. `internet.ps1` llama por el número a través de un Internet simulado, con diez combinaciones de routers, datos móviles, cortes de cobertura y el paso de la red local a Internet. Con `-Real` lo hace por la red pública de BitTorrent y por IPv6, con los dos extremos en el mismo PC.

La 1.0.0 se probó en un emulador con Android 16, con conexión directa y con relé local. La 1.1.0 ya ha funcionado en un celular. Con datos móviles, que se pueda conectar depende de la operadora.

Para repetir la prueba manual sin tocar el escritorio real, ejecuta `.\android\tests\host.ps1 -Seconds 180 -Relay`. Usa el puerto TCP y la contraseña temporal que imprime el servidor. En el emulador de Android Studio, la dirección es `10.0.2.2:PUERTO`. Para probar el relé, usa el número de prueba y `puente://10.0.2.2:PUERTO_DEL_RELE/prueba-rele`. Con `-Demo` se transmite la imagen de ejemplo en lugar del patrón animado. Con `-ViewOnly` se inhabilita el control.
