#!/usr/bin/env python3
"""Servidor de Puente (relé) para Linux, o para cualquier equipo con Python 3.8 o posterior.

    sudo python3 rele.py --instalar      lo deja en marcha para siempre (con systemd) y muestra el código
    python3 rele.py                      en marcha hasta cerrar la ventana
    sudo python3 rele.py --codigo        vuelve a mostrar el código

El código, puente://dirección/clave, se pega en los equipos: Ajustes, «Por Internet». Con él se encuentran por su número.

Une las conexiones de dos equipos que no se pueden alcanzar directamente. Por aquí solo pasan datos ya cifrados de extremo
a extremo: el relé no puede verlos ni alterarlos, ni conoce las contraseñas. Es equivalente al que lleva Puente.exe y usa
el mismo archivo de números.
"""
import argparse
import asyncio
import base64
import hashlib
import hmac
import ipaddress
import json
import os
import re
import secrets
import shutil
import socket
import subprocess
import sys
import time
import urllib.parse

PUERTO = 21910
LINEA_MAX = 8192
CONEXIONES_MAX, POR_IP_MAX = 2000, 60

# ---------------------------------------------------------------- firma ECDSA P-256
# Solo se comprueban firmas, con datos públicos, así que no importa cuánto tarde cada operación.

P = 2**256 - 2**224 + 2**192 + 2**96 - 1
N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
     0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)


def _sumar(a, b):
    if a is None:
        return b
    if b is None:
        return a
    if a[0] == b[0]:
        if (a[1] + b[1]) % P == 0:
            return None
        m = (3 * a[0] * a[0] - 3) * pow(2 * a[1], -1, P) % P
    else:
        m = (b[1] - a[1]) * pow(b[0] - a[0], -1, P) % P
    x = (m * m - a[0] - b[0]) % P
    return x, (m * (a[0] - x) - a[1]) % P


def firma_valida(publica, resumen, firma):
    if len(publica) != 64 or len(firma) != 64:
        return False
    q = int.from_bytes(publica[:32], "big"), int.from_bytes(publica[32:], "big")
    r, s = int.from_bytes(firma[:32], "big"), int.from_bytes(firma[32:], "big")
    if not (q[0] < P and q[1] < P and 0 < r < N and 0 < s < N):
        return False
    if (q[1] * q[1] - (q[0] ** 3 - 3 * q[0] + B)) % P != 0:
        return False
    w = pow(s, -1, N)
    u1, u2 = int.from_bytes(resumen, "big") * w % N, r * w % N
    suma, total = _sumar(G, q), None
    for i in range(255, -1, -1):
        total = _sumar(total, total)
        k = (u1 >> i & 1) | (u2 >> i & 1) << 1
        if k:
            total = _sumar(total, (None, G, q, suma)[k])
    return total is not None and total[0] % N == r


# ---------------------------------------------------------------- mensajes


class Fin(Exception):
    """Conexión terminada o mensaje no válido."""


async def recibir(lector, segundos):
    try:
        linea = await asyncio.wait_for(lector.readline(), segundos)
        dato = json.loads(linea.decode("utf-8"))
    except (asyncio.TimeoutError, ValueError, OSError, asyncio.IncompleteReadError, RecursionError) as e:
        raise Fin() from e
    if not isinstance(dato, dict):
        raise Fin()
    return dato


async def enviar(escritor, **dato):
    try:
        escritor.write(json.dumps(dato).encode("utf-8") + b"\n")
        await asyncio.wait_for(escritor.drain(), 10)
    except (OSError, asyncio.TimeoutError, RuntimeError) as e:
        raise Fin() from e


def texto(d, k):
    v = d.get(k)
    return v if isinstance(v, str) else ""


def octetos(d, k):
    try:
        return base64.b64decode(texto(d, k), validate=True)
    except ValueError:
        return b""


def grupo_de(ip):
    """En IPv6 cuenta la red /64, porque un solo equipo dispone de toda ella."""
    a = ipaddress.ip_address(ip.split("%")[0])
    if a.version == 6 and a.ipv4_mapped:
        a = a.ipv4_mapped
    return str(a) if a.version == 4 else str(ipaddress.ip_network((a, 64), strict=False))


PRIVADAS = [ipaddress.ip_network(r) for r in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16",
                                               "100.64.0.0/10", "127.0.0.0/8", "::1/128", "fe80::/10", "fc00::/7")]


def es_privada(ip):
    """De la misma casa u oficina, o de una red privada como Tailscale."""
    a = ipaddress.ip_address(ip.split("%")[0])
    if a.version == 6 and a.ipv4_mapped:
        a = a.ipv4_mapped
    return any(a.version == r.version and a in r for r in PRIVADAS)


def es_numero(n):
    return len(n) == 9 and n.isascii() and n.isdigit() and n[0] != "0"


# ---------------------------------------------------------------- servidor


class Uso:
    def __init__(self):
        self.desde, self.abiertas, self.fallos, self.nuevos = 0.0, 0, 0, 0


class Equipo:
    def __init__(self, numero, huella, escritor, grupo, cerca, m):
        self.numero, self.huella, self.escritor, self.grupo, self.cerca = numero, huella, escritor, grupo, cerca
        ips = m.get("ips")
        self.ips = [x for x in ips if isinstance(x, str) and len(x) < 64][:8] if isinstance(ips, list) else []
        self.puerto = m.get("port") if isinstance(m.get("port"), int) else 0
        self.etiqueta = texto(m, "tag")[:64]


class Rele:
    def __init__(self, clave, carpeta):
        self.clave = clave.encode("utf-8")
        self.archivo = os.path.join(carpeta, "rele-numeros.json")
        os.makedirs(carpeta, exist_ok=True)
        try:
            with open(self.archivo, encoding="utf-8") as f:
                self.numeros = json.load(f)
        except FileNotFoundError:
            self.numeros = {}
        self.equipos, self.llamadas, self.usos = {}, {}, {}
        self.conexiones = 0

    def uso(self, grupo):
        u = self.usos.setdefault(grupo, Uso())
        ahora = time.monotonic()
        if ahora - u.desde > 60:
            u.desde, u.fallos, u.nuevos = ahora, 0, 0
        return u

    def guardar(self):
        tmp = self.archivo + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(self.numeros, f, indent=1)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, self.archivo)

    async def atender(self, lector, escritor):
        s = escritor.get_extra_info("socket")
        try:
            ip = escritor.get_extra_info("peername")[0]
            grupo = grupo_de(ip)
        except (TypeError, ValueError):
            escritor.close()
            return
        u = self.uso(grupo)
        if self.conexiones >= CONEXIONES_MAX or u.abiertas >= POR_IP_MAX:
            escritor.close()
            return
        self.conexiones += 1
        u.abiertas += 1
        try:
            s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            s.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
            for nombre, valor in (("TCP_KEEPIDLE", 20), ("TCP_KEEPINTVL", 5), ("TCP_KEEPCNT", 4)):
                if hasattr(socket, nombre):
                    s.setsockopt(socket.IPPROTO_TCP, getattr(socket, nombre), valor)
            escritor.transport.set_write_buffer_limits(high=128 * 1024)
            await self.conversar(lector, escritor, ip, grupo)
        except (Fin, OSError):
            pass
        finally:
            self.conexiones -= 1
            u.abiertas -= 1
            escritor.close()

    async def conversar(self, lector, escritor, ip, grupo):
        reto = secrets.token_bytes(32)
        await enviar(escritor, puente=1, nonce=base64.b64encode(reto).decode(), key=bool(self.clave))
        m = await recibir(lector, 10)
        op = texto(m, "op")
        if op == "accept":
            await self.unir(lector, escritor, m)
            return
        if op not in ("host", "call", "test"):
            return
        if self.clave:
            buena = base64.b64encode(hmac.new(self.clave, b"puente-rele" + reto, hashlib.sha256).digest())
            if not hmac.compare_digest(buena, texto(m, "mac").encode("utf-8")):
                await asyncio.sleep(0.3)
                await enviar(escritor, error="clave")
                return
        if op == "test":
            await enviar(escritor, ok=True)
        elif op == "host":
            await self.equipo(lector, escritor, ip, grupo, m, reto)
        else:
            await self.visor(lector, escritor, ip, grupo, m)

    def numero_para(self, huella, pedido, grupo):
        """El que propone el equipo, si no es de otro; si lo es, el que ya tenía aquí o uno nuevo. None si pide demasiados."""
        actual, usados = self.numeros.get(huella), set(self.numeros.values())
        libre = es_numero(pedido) and pedido not in usados
        if actual is not None and (actual == pedido or not libre):
            return actual
        u = self.uso(grupo)
        u.nuevos += 1
        if u.nuevos > 10:
            return None
        while not libre:
            pedido = str(100000000 + secrets.randbelow(900000000))
            libre = pedido not in usados
        self.numeros[huella] = pedido
        self.guardar()
        return pedido

    async def equipo(self, lector, escritor, ip, grupo, m, reto):
        publica = octetos(m, "pub")
        if not firma_valida(publica, hashlib.sha256(b"puente-rele host" + reto + publica).digest(), octetos(m, "sig")):
            await enviar(escritor, error="firma")
            return
        huella = base64.b64encode(hashlib.sha256(publica).digest()).decode()
        numero = self.numero_para(huella, texto(m, "id"), grupo)
        if numero is None:
            await enviar(escritor, error="espera")
            return
        e = Equipo(numero, huella, escritor, grupo, es_privada(ip), m)
        for anterior in [x for x in self.equipos.values() if x.huella == huella]:
            del self.equipos[anterior.numero]
            anterior.escritor.close()  # el mismo equipo ha vuelto a conectar
        self.equipos[numero] = e
        print("equipo", numero, "disponible desde", grupo, flush=True)
        try:
            await enviar(escritor, ok=True, id=numero)
            while True:
                await recibir(lector, 70)  # solo llegan respuestas a los avisos
        finally:
            if self.equipos.get(numero) is e:
                del self.equipos[numero]

    async def visor(self, lector, escritor, ip, grupo, m):
        u, e = self.uso(grupo), self.equipos.get(texto(m, "id"))
        if u.fallos >= 20:
            await enviar(escritor, error="espera")
            return
        if e is None:
            u.fallos += 1
            await asyncio.sleep(0.2)
            await enviar(escritor, error="desconectado")
            return
        ficha = secrets.token_urlsafe(16)
        llegada, final = asyncio.get_running_loop().create_future(), asyncio.Event()
        self.llamadas[ficha] = (lector, escritor, llegada, final)
        try:
            # Las direcciones internas solo se dan a quien llama desde la misma red: ahí sirven para conectar directamente.
            juntos = e.grupo == grupo or (e.cerca and es_privada(ip))
            await enviar(escritor, ok=True, ips=e.ips if juntos else [], port=e.puerto, tag=e.etiqueta)
            a = ipaddress.ip_address(ip.split("%")[0])
            await enviar(e.escritor, op="call", token=ficha, ip=str(a.ipv4_mapped if a.version == 6 and a.ipv4_mapped else a))
            await asyncio.wait_for(llegada, 20)
        except (Fin, asyncio.TimeoutError):
            await enviar(escritor, error="desconectado")
            return
        finally:
            self.llamadas.pop(ficha, None)
        await final.wait()

    async def unir(self, lector, escritor, m):
        llamada = self.llamadas.pop(texto(m, "token"), None)
        if llamada is None:
            await enviar(escritor, error="token")
            return
        lector_v, escritor_v, llegada, final = llamada
        if llegada.done():
            return
        llegada.set_result(True)
        try:
            await enviar(escritor, ok=True)
            await enviar(escritor_v, go=True)
            await asyncio.gather(self.pasar(lector, escritor_v), self.pasar(lector_v, escritor))
        finally:
            final.set()

    @staticmethod
    async def pasar(lector, escritor):
        try:
            while True:
                d = await lector.read(65536)
                if not d:
                    break
                escritor.write(d)
                await escritor.drain()
        except (OSError, RuntimeError):
            pass
        try:
            escritor.write_eof()
        except (OSError, RuntimeError):
            pass

    async def avisar(self):
        """Mantiene abiertas las conexiones con los equipos y olvida las cuentas antiguas."""
        while True:
            await asyncio.sleep(25)
            for e in list(self.equipos.values()):
                try:
                    await enviar(e.escritor, op="ping")
                except Fin:
                    e.escritor.close()
            ahora = time.monotonic()
            for g in [g for g, u in self.usos.items() if u.abiertas == 0 and ahora - u.desde > 120]:
                del self.usos[g]


class EnSuRed(asyncio.DatagramProtocol):
    """Contesta a los equipos de su misma red que lo buscan, y demuestra que tiene la clave sin darla. Hace falta porque muchos
    routers no dejan llegar desde dentro de casa a la dirección que la casa tiene en Internet."""

    def __init__(self, clave, puerto):
        self.clave, self.puerto = clave.encode("utf-8"), puerto.to_bytes(2, "little")
        self.desde, self.cuantas, self.transporte = 0.0, 0, None

    def connection_made(self, transporte):
        self.transporte = transporte

    def datagram_received(self, dato, origen):
        if len(dato) != 14 or not dato.startswith(b"PNTE?3") or not es_privada(origen[0]):
            return
        ahora = time.monotonic()
        if ahora - self.desde > 1:
            self.desde, self.cuantas = ahora, 0
        self.cuantas += 1
        if self.cuantas <= 20:
            reto = dato[6:]
            prueba = hmac.new(self.clave, b"puente-servidor" + reto + self.puerto, hashlib.sha256).digest()[:16]
            self.transporte.sendto(b"PNTE!3" + reto + self.puerto + prueba, origen)

    def error_received(self, e):
        pass


# ---------------------------------------------------------------- clave y código

ALFABETO = "abcdefghjkmnpqrstuvwxyz23456789"  # sin caracteres que se confundan al leerlos


def leer_clave(o):
    """La que se indique o la guardada en la carpeta de datos, que se crea la primera vez."""
    if o.sin_clave:
        return ""
    clave = os.environ.get("PUENTE_CLAVE", "")
    archivo = o.clave_archivo or os.path.join(o.datos, "clave.txt")
    if clave and not o.clave_archivo:
        return clave
    if not o.clave_archivo and not os.path.exists(archivo):
        os.makedirs(o.datos, exist_ok=True)
        with os.fdopen(os.open(archivo, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w", encoding="utf-8") as f:
            f.write("".join(secrets.choice(ALFABETO) for _ in range(24)) + "\n")
    with open(archivo, encoding="utf-8-sig") as f:
        clave = f.read().strip()
    if not clave:
        raise SystemExit("El archivo de la clave está vacío. Para no usar ninguna, añade --sin-clave.")
    return clave


def direccion_publica():
    """La de este equipo si está directamente en Internet; si está detrás de un router, None. No envía nada."""
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("203.0.113.1", 9))
            ip = s.getsockname()[0]
        return None if es_privada(ip) else ip
    except OSError:
        return None


def codigo(direccion, puerto, clave):
    if ":" in direccion and not direccion.startswith("[") and direccion.count(":") > 1:
        direccion = "[" + direccion + "]"  # IPv6
    con_puerto = direccion.rpartition(":")[2].isdigit() and not direccion.endswith("]") and ":" in direccion
    if puerto != PUERTO and not con_puerto:
        direccion += ":" + str(puerto)
    return "puente://" + direccion + "/" + urllib.parse.quote(clave, safe="")


def mostrar_codigo(o, clave):
    direccion = o.direccion or direccion_publica()
    print("\nCódigo para tus equipos (en Puente: Ajustes, «Por Internet»):\n\n    " + codigo(direccion or "DIRECCIÓN", o.puerto, clave) + "\n")
    if not direccion:
        print("Pon en lugar de DIRECCIÓN el nombre o la IP pública de este servidor. También puedes indicarla con --direccion.")


# ---------------------------------------------------------------- instalación (Linux con systemd)

SERVICIO, PROGRAMA, DATOS = "/etc/systemd/system/puente-rele.service", "/opt/puente-rele/rele.py", "/var/lib/puente-rele"


def unidad(o):
    python = sys.executable or ""
    if not python or python.startswith(("/home/", "/root/")):
        python = "/usr/bin/python3"  # el servicio no puede entrar en las carpetas personales
    permiso = "AmbientCapabilities=CAP_NET_BIND_SERVICE\n" if o.puerto < 1024 else ""
    resto = (f" --escuchar {o.escuchar}" if o.escuchar else "") + (" --sin-clave" if o.sin_clave else "")
    return f"""[Unit]
Description=Servidor de Puente (relé)
After=network-online.target
Wants=network-online.target

[Service]
ExecStart={python} {PROGRAMA} --puerto {o.puerto} --datos {DATOS}{resto}
DynamicUser=yes
StateDirectory=puente-rele
StateDirectoryMode=0700
{permiso}NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateDevices=yes
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
"""


def cortafuegos(puerto, ejecutar, existe):
    """Abre el puerto en ufw o firewalld si están en marcha. Dice qué ha hecho."""
    p = str(puerto) + "/tcp"
    if existe("ufw") and "Status: active" in ejecutar(["ufw", "status"]).stdout:
        ejecutar(["ufw", "allow", p])
        return "Puerto abierto en el cortafuegos (ufw)."
    if existe("firewall-cmd") and ejecutar(["firewall-cmd", "--state"]).returncode == 0:
        ejecutar(["firewall-cmd", "--permanent", "--add-port=" + p])
        ejecutar(["firewall-cmd", "--reload"])
        return "Puerto abierto en el cortafuegos (firewalld)."
    return "No hay ningún cortafuegos conocido en marcha en este equipo."


def responde(direccion, puerto):
    """Hay un servidor de Puente atendiendo en este equipo."""
    try:
        with socket.create_connection((direccion or "127.0.0.1", puerto), 2) as s:
            return b'"puente"' in s.recv(200)
    except OSError:
        return False


def orden(argumentos):
    return subprocess.run(argumentos, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, universal_newlines=True,
                          env=dict(os.environ, LC_ALL="C"), check=False)


def instalar(o, ejecutar=orden, existe=shutil.which, raiz="", espera=15):
    """Lo deja funcionando como servicio, con un usuario propio sin ningún permiso. raiz solo cambia en las pruebas."""
    os.makedirs(raiz + os.path.dirname(PROGRAMA), exist_ok=True)
    if os.path.abspath(__file__) != raiz + PROGRAMA:
        shutil.copyfile(os.path.abspath(__file__), raiz + PROGRAMA)
    os.chmod(raiz + PROGRAMA, 0o644)
    with open(raiz + SERVICIO, "w", encoding="utf-8") as f:
        f.write(unidad(o))
    ejecutar(["systemctl", "daemon-reload"])
    ejecutar(["systemctl", "enable", "puente-rele"])
    r = ejecutar(["systemctl", "restart", "puente-rele"])
    limite = time.monotonic() + espera
    while r.returncode == 0 and not responde(o.escuchar, o.puerto) and time.monotonic() < limite:
        time.sleep(0.3)
    if r.returncode != 0 or not responde(o.escuchar, o.puerto):
        print("El servidor no arranca. Mira el motivo con:  journalctl -u puente-rele -n 30\n" + (r.stdout or ""))
        return 1
    print("En marcha, y arrancará solo cada vez que se encienda el servidor.")
    print(cortafuegos(o.puerto, ejecutar, existe))
    print("Si tu proveedor tiene además un cortafuegos en su web, abre en él el puerto", o.puerto, "(TCP).")
    o.datos = raiz + DATOS
    mostrar_codigo(o, leer_clave(o))  # la creó el propio servidor al arrancar por primera vez
    return 0


def desinstalar(ejecutar=orden, raiz=""):
    ejecutar(["systemctl", "disable", "--now", "puente-rele"])
    for f in (raiz + SERVICIO, raiz + PROGRAMA):
        if os.path.exists(f):
            os.remove(f)
    if os.path.isdir(raiz + os.path.dirname(PROGRAMA)) and not os.listdir(raiz + os.path.dirname(PROGRAMA)):
        os.rmdir(raiz + os.path.dirname(PROGRAMA))
    ejecutar(["systemctl", "daemon-reload"])
    print("Quitado. La clave y los números siguen en", DATOS, "por si lo vuelves a instalar; si no, puedes borrar esa carpeta.")
    return 0


# ---------------------------------------------------------------- arranque


async def servir(o, clave):
    rele = Rele(clave, o.datos)
    servidor = await asyncio.start_server(rele.atender, o.escuchar, o.puerto, limit=LINEA_MAX, backlog=128)
    puerto = servidor.sockets[0].getsockname()[1]
    if clave and ":" not in (o.escuchar or ""):
        try:
            await asyncio.get_running_loop().create_datagram_endpoint(lambda: EnSuRed(clave, puerto), local_addr=(o.escuchar or "0.0.0.0", puerto))
        except OSError as e:
            print("No se podrá encontrar este servidor buscando en su red:", e, flush=True)
    print("Servidor de Puente en el puerto", puerto, "" if clave else "SIN clave: puede usarlo cualquiera", flush=True)
    if sys.stdout.isatty():
        mostrar_codigo(o, clave)  # nunca en el registro del sistema: lleva la clave
    aviso = asyncio.ensure_future(rele.avisar())
    async with servidor:
        await servidor.serve_forever()
    aviso.cancel()


def principal():
    a = argparse.ArgumentParser(description="Servidor de Puente (relé)")
    a.add_argument("--instalar", action="store_true", help="lo deja siempre en marcha (Linux con systemd, como administrador)")
    a.add_argument("--desinstalar", action="store_true", help="lo quita")
    a.add_argument("--codigo", action="store_true", help="muestra el código para los equipos y termina")
    a.add_argument("--direccion", help="nombre o IP con que se llega a este servidor desde Internet, para el código")
    a.add_argument("--puerto", type=int, help="por defecto, " + str(PUERTO))
    a.add_argument("--escuchar", default=None, help="dirección en la que escuchar (por defecto, todas)")
    a.add_argument("--datos", help="carpeta para la clave y los números asignados (por defecto, la actual)")
    a.add_argument("--clave-archivo", help="archivo con la clave, en lugar de crear una; también vale la variable PUENTE_CLAVE")
    a.add_argument("--sin-clave", action="store_true", help="permite usarlo a cualquiera")
    o = a.parse_args()
    instalado = ""
    if o.codigo and os.path.exists(SERVICIO):
        with open(SERVICIO, encoding="utf-8") as f:
            instalado = f.read()
    en_uso = re.search(r"--puerto (\d+)", instalado)
    o.puerto = o.puerto or (int(en_uso.group(1)) if en_uso else PUERTO)
    if o.instalar or o.desinstalar:
        if not os.path.isdir("/run/systemd/system"):
            raise SystemExit("Solo se puede instalar en un Linux con systemd. En otros sistemas, ejecútalo sin --instalar.")
        if os.geteuid() != 0:
            raise SystemExit("Hace falta ser administrador:  sudo python3 " + sys.argv[0] + (" --instalar" if o.instalar else " --desinstalar"))
        return instalar(o) if o.instalar else desinstalar()
    o.datos = o.datos or (DATOS if instalado else ".")
    try:
        clave = leer_clave(o)
    except OSError as e:
        raise SystemExit("No se puede leer la clave: " + str(e))
    if o.codigo:
        mostrar_codigo(o, clave)
        return 0
    try:
        asyncio.run(servir(o, clave))
    except KeyboardInterrupt:
        pass
    except OSError as e:
        raise SystemExit("No se puede abrir el puerto " + str(o.puerto) + ": " + str(e))
    return 0


if __name__ == "__main__":
    sys.exit(principal())
