"""Pruebas del servidor de Python (rele/rele.py): código, clave, números, instalación con dobles de systemd y, si está
compilado pruebas\\dist\\PuentePruebas.exe, las mismas pruebas que pasa el servidor incluido en Puente.

    python pruebas/prueba_rele.py

Todo ocurre en 127.0.0.1 y en una carpeta temporal: no instala nada ni toca el cortafuegos.
"""
import argparse
import contextlib
import hashlib
import hmac
import importlib.util
import io
import os
import re
import socket
import subprocess
import sys
import tempfile
import time

AQUI = os.path.dirname(os.path.abspath(__file__))
RELE = os.path.join(AQUI, "..", "rele", "rele.py")
spec = importlib.util.spec_from_file_location("rele", RELE)
rele = importlib.util.module_from_spec(spec)
sys.dont_write_bytecode = True
spec.loader.exec_module(rele)
sys.stdout.reconfigure(encoding="utf-8")

fallos = 0


def comprobar(nombre, bien):
    global fallos
    print(("  bien   " if bien else "  FALLO  ") + nombre)
    fallos += not bien


def puerto_libre():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def opciones(**o):
    base = dict(puerto=rele.PUERTO, escuchar=None, datos=".", clave_archivo=None, sin_clave=False, direccion=None)
    base.update(o)
    return argparse.Namespace(**base)


def lo_que_dice(f, *a, **k):
    salida = io.StringIO()
    with contextlib.redirect_stdout(salida):
        r = f(*a, **k)
    return r, salida.getvalue()


def piezas(carpeta):
    print("Código y clave")
    comprobar("código con el puerto de siempre", rele.codigo("casa.example.com", 21910, "abc") == "puente://casa.example.com/abc")
    comprobar("código con otro puerto", rele.codigo("83.45.1.2", 443, "abc") == "puente://83.45.1.2:443/abc")
    comprobar("no repite un puerto ya escrito", rele.codigo("casa.example.com:5000", 443, "abc") == "puente://casa.example.com:5000/abc")
    comprobar("IPv6 entre corchetes", rele.codigo("2a01:4f8::1", 443, "abc") == "puente://[2a01:4f8::1]:443/abc")
    comprobar("clave con letras y signos raros", rele.codigo("h", 21910, "relé/ñ 1") == "puente://h/rel%C3%A9%2F%C3%B1%201")
    o = opciones(datos=os.path.join(carpeta, "clave"))
    una = rele.leer_clave(o)
    comprobar("crea una clave larga y la conserva", len(una) == 24 and set(una) <= set(rele.ALFABETO) and rele.leer_clave(o) == una)
    comprobar("sin clave solo si se pide", rele.leer_clave(opciones(sin_clave=True)) == "")
    vacio = os.path.join(carpeta, "vacia.txt")
    open(vacio, "w").close()
    try:
        rele.leer_clave(opciones(clave_archivo=vacio))
        comprobar("un archivo de clave vacío no deja el servidor abierto", False)
    except SystemExit:
        comprobar("un archivo de clave vacío no deja el servidor abierto", True)

    print("Redes y números")
    comprobar("distingue las redes privadas", all(map(rele.es_privada, ["192.168.1.5", "10.1.1.1", "172.20.0.1", "100.72.1.1", "127.0.0.1", "::ffff:192.168.1.5", "fe80::1%3", "fd00::1"]))
              and not any(map(rele.es_privada, ["83.45.1.2", "172.32.0.1", "100.20.0.1", "2a01:4f8::1", "::ffff:8.8.8.8"])))
    r = rele.Rele("x", os.path.join(carpeta, "numeros"))
    comprobar("da a cada equipo el número que propone", r.numero_para("A", "482913770", "g") == "482913770" and r.numero_para("A", "482913770", "g") == "482913770")
    otro = r.numero_para("B", "482913770", "g")
    comprobar("si ya es de otro, le da uno distinto y se lo conserva", otro != "482913770" and rele.es_numero(otro) and r.numero_para("B", "482913770", "g") == otro)
    comprobar("puede cambiar a uno libre", r.numero_para("A", "555666777", "g") == "555666777" and r.numero_para("C", "482913770", "g") == "482913770")
    comprobar("a las versiones que no proponen ninguno les da uno", rele.es_numero(r.numero_para("D", "", "g")) and r.numero_para("D", "", "g") == r.numeros["D"])
    comprobar("un número mal escrito no cuela", rele.es_numero(r.numero_para("E", "12345678x", "g")) and rele.es_numero(r.numero_para("F", "012345678", "g")))
    comprobar("los recuerda al volver a arrancar", rele.Rele("x", os.path.join(carpeta, "numeros")).numeros == r.numeros)
    comprobar("no reparte números sin fin a la misma dirección", [r.numero_para("Z" + str(i), "", "h") is None for i in range(12)].count(True) == 2)


def instalacion(carpeta):
    print("Instalación, con dobles de systemd y del cortafuegos")
    raiz, puerto, hechas, procesos = os.path.join(carpeta, "raiz"), puerto_libre(), [], []
    os.makedirs(raiz + "/etc/systemd/system")

    def ejecutar(a):
        hechas.append(" ".join(a))
        if a[:2] == ["systemctl", "restart"]:
            # Lo que haría systemd: la orden del archivo del servicio, en la carpeta de pruebas y sin salir de este equipo.
            for p in procesos:
                p.kill()
                p.wait()
            linea = re.search(r"^ExecStart=(.*)$", open(raiz + rele.SERVICIO, encoding="utf-8").read(), re.M).group(1)
            resto = linea.split(rele.PROGRAMA)[1].replace(rele.DATOS, raiz + rele.DATOS).split()
            procesos.append(subprocess.Popen([sys.executable, raiz + rele.PROGRAMA] + resto, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
        return subprocess.CompletedProcess(a, 0, stdout="Status: active\n" if a == ["ufw", "status"] else "")

    try:
        o = opciones(puerto=puerto, escuchar="127.0.0.1", direccion="casa.example.com")
        r, dicho = lo_que_dice(rele.instalar, o, ejecutar, lambda x: x == "ufw", raiz)
        codigo = re.search(r"puente://\S+", dicho)
        clave = open(raiz + rele.DATOS + "/clave.txt", encoding="utf-8").read().strip()
        comprobar("deja el servidor en marcha y da su código", r == 0 and codigo and codigo.group(0) == f"puente://casa.example.com:{puerto}/{clave}")
        comprobar("arranca con el sistema y abre el puerto", "systemctl enable puente-rele" in hechas and f"ufw allow {puerto}/tcp" in hechas)
        unidad = open(raiz + rele.SERVICIO, encoding="utf-8").read()
        comprobar("sin permisos de más", "DynamicUser=yes" in unidad and "CAP_NET_BIND_SERVICE" not in unidad)
        comprobar("un puerto reservado pide solo ese permiso", "AmbientCapabilities=CAP_NET_BIND_SERVICE\n" in rele.unidad(opciones(puerto=443)))
        r, dicho = lo_que_dice(rele.instalar, o, ejecutar, lambda x: False, raiz)
        comprobar("volver a instalarlo conserva la clave", r == 0 and codigo.group(0) in dicho)

        print("Búsqueda en su red")
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.settimeout(3)
            reto = os.urandom(8)
            s.sendto(b"PNTE?3" + reto, ("127.0.0.1", puerto))
            d = s.recv(100)
            prueba = hmac.new(clave.encode(), b"puente-servidor" + reto + puerto.to_bytes(2, "little"), hashlib.sha256).digest()[:16]
            comprobar("contesta y demuestra que tiene la clave", d == b"PNTE!3" + reto + puerto.to_bytes(2, "little") + prueba)
            s.settimeout(0.5)
            s.sendto(b"PNTE?1" + reto, ("127.0.0.1", puerto))
            s.sendto(b"basura", ("127.0.0.1", puerto))
            try:
                s.recv(100)
                comprobar("a lo demás no contesta", False)
            except (socket.timeout, ConnectionResetError):
                comprobar("a lo demás no contesta", True)

        ocupado = socket.socket()
        ocupado.bind(("127.0.0.1", 0))
        ocupado.listen()
        r, dicho = lo_que_dice(rele.instalar, opciones(puerto=ocupado.getsockname()[1], escuchar="127.0.0.1"), ejecutar, lambda x: False, raiz, 3)
        ocupado.close()
        comprobar("si no puede arrancar, lo dice", r == 1 and "no arranca" in dicho)
        lo_que_dice(rele.desinstalar, ejecutar, raiz)
        comprobar("al quitarlo no deja nada salvo la clave y los números", not os.path.exists(raiz + rele.SERVICIO) and not os.path.exists(raiz + "/opt/puente-rele") and os.path.exists(raiz + rele.DATOS + "/clave.txt"))
    finally:
        for p in procesos:
            p.kill()
            p.wait()


def con_puente(carpeta):
    exe = os.path.join(AQUI, "dist", "PuentePruebas.exe")
    if not os.path.exists(exe):
        print("Sin compilar pruebas\\dist\\PuentePruebas.exe: no se prueba con Puente")
        return
    print("Con equipos y visores de Puente")
    puerto, entorno = puerto_libre(), dict(os.environ, PUENTE_CLAVE="clave del relé ñ")
    servidor = subprocess.Popen([sys.executable, RELE, "--puerto", str(puerto), "--escuchar", "127.0.0.1", "--datos", os.path.join(carpeta, "externo")], env=entorno, stdout=subprocess.DEVNULL)
    try:
        limite = time.monotonic() + 10
        while not rele.responde(None, puerto) and time.monotonic() < limite:
            time.sleep(0.1)
        r = subprocess.run([exe, "sesion", "rele", str(puerto)], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=150)
        print("\n".join("  | " + x for x in r.stdout.decode("utf-8", "replace").strip().splitlines()))
        comprobar("pasa las mismas pruebas que el servidor de Puente.exe", r.returncode == 0)
    finally:
        servidor.kill()
        servidor.wait()


with tempfile.TemporaryDirectory(prefix="puente-rele-") as t:
    piezas(t)
    instalacion(t)
    con_puente(t)
print("RESULTADO: CORRECTO" if not fallos else "RESULTADO: " + str(fallos) + " FALLOS")
sys.exit(fallos)
