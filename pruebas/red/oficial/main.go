// Solo para las pruebas de Puente: el cliente oficial de Tailscale (tsnet), que hace de otro equipo de la red. No forma parte de
// Puente ni se entrega con el. Se maneja con una orden en JSON por linea y contesta igual:
//
//	ordenes  start (la primera), status, send (datagrama a otro equipo), ping (a otro equipo, de la clase que se diga)
//	avisos   gate (puerto local para usar la red), status (como "tailscale status --json"), data (datagrama recibido), pong, error
//
// Por el puerto local, despues de presentar la clave (16) y una 'U', pasan datagramas en los dos sentidos: longitud (2),
// longitud (1), direccion:puerto, datos.
package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/subtle"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"flag"
	"io"
	"log"
	"net"
	"net/netip"
	"os"
	"sync"
	"time"

	"tailscale.com/client/local"
	"tailscale.com/envknob"
	"tailscale.com/ipn"
	"tailscale.com/ipn/ipnstate"
	"tailscale.com/net/netns"
	"tailscale.com/tailcfg"
	"tailscale.com/tsnet"
)

type order struct {
	Do     string `json:"do"`
	Secret string `json:"secret"` // start: la clave
	Listen int    `json:"listen"` // start: puerto en la red privada
	To     string `json:"to"`     // send, ping
	Data   []byte `json:"data"`   // send
	Kind   string `json:"kind"`   // ping: disco, ICMP...
}

type notice struct {
	Is     string           `json:"is"`
	Status *ipnstate.Status `json:"status,omitempty"`
	Port   int              `json:"port,omitempty"`
	From   string           `json:"from,omitempty"`
	Data   []byte           `json:"data,omitempty"`
	Ms     float64          `json:"ms,omitempty"`
	Error  string           `json:"error,omitempty"`
}

type node struct {
	srv    *tsnet.Server
	lc     *local.Client
	secret []byte
	listen int
	news   chan struct{}

	mu    sync.Mutex
	pc    net.PacketConn
	pcFor netip.Addr
}

var outMu sync.Mutex

func say(n notice) {
	b, err := json.Marshal(n)
	if err != nil {
		return
	}
	outMu.Lock()
	defer outMu.Unlock()
	os.Stdout.Write(append(b, '\n'))
}

func fail(err error) { say(notice{Is: "error", Error: err.Error()}) }

func main() {
	dir := flag.String("dir", "", "carpeta donde se guarda la identidad de este equipo")
	name := flag.String("name", "", "nombre de este equipo en la red")
	control := flag.String("control", "", "servidor de coordinacion")
	inside := flag.Bool("local", false, "puede hablar con 127.0.0.1: normalmente se ata a la tarjeta de red")
	verbose := flag.Bool("v", false, "escribe lo que hace en la salida de errores")
	flag.Parse()

	envknob.SetNoLogsNoSupport()
	envknob.Setenv("TS_DISABLE_PORTMAPPER", "true")
	if *inside {
		netns.SetEnabled(false)
	}
	log.SetFlags(log.Ltime | log.Lmicroseconds)
	logf := func(string, ...any) {}
	if *verbose {
		logf = log.Printf
	} else {
		log.SetOutput(io.Discard)
	}

	n := &node{news: make(chan struct{}, 1)}
	n.srv = &tsnet.Server{Dir: *dir, Hostname: *name, ControlURL: *control, Logf: logf, UserLogf: logf}

	in := bufio.NewScanner(os.Stdin)
	in.Buffer(make([]byte, 64<<10), 1<<20)
	for in.Scan() {
		var o order
		line := bytes.TrimPrefix(in.Bytes(), []byte("\xef\xbb\xbf")) // .NET puede empezar con una marca de codificacion
		if len(line) == 0 {
			continue
		}
		if err := json.Unmarshal(line, &o); err != nil {
			fail(err)
			continue
		}
		if n.lc == nil {
			if o.Do == "start" {
				if err := n.start(o); err != nil {
					fail(err)
					os.Exit(1)
				}
			}
			continue
		}
		switch o.Do {
		case "status":
			n.changed()
		case "send":
			n.send(o)
		case "ping":
			go n.ping(o)
		}
	}
	time.AfterFunc(2*time.Second, func() { os.Exit(0) })
	n.srv.Close()
}

func (n *node) start(o order) (err error) {
	n.listen = o.Listen
	if n.secret, err = hex.DecodeString(o.Secret); err != nil || len(n.secret) != 16 {
		return errors.New("clave no valida")
	}
	if err = n.srv.Start(); err != nil {
		return err
	}
	gate, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		return err
	}
	if n.lc, err = n.srv.LocalClient(); err != nil {
		return err
	}
	say(notice{Is: "gate", Port: gate.Addr().(*net.TCPAddr).Port})
	go n.accept(gate)
	go n.watch()
	go n.report()
	n.changed()
	return nil
}

// ---------------------------------------------------------------- estado

func (n *node) changed() {
	select {
	case n.news <- struct{}{}:
	default:
	}
}

func (n *node) watch() {
	for {
		w, err := n.lc.WatchIPNBus(context.Background(), ipn.NotifyInitialState|ipn.NotifyPeerChanges|ipn.NotifyPeerPatches)
		if err == nil {
			for {
				if _, err = w.Next(); err != nil {
					break
				}
				n.changed()
			}
			w.Close()
		}
		time.Sleep(time.Second)
	}
}

func (n *node) report() {
	for range n.news {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		st, err := n.lc.Status(ctx)
		cancel()
		if err != nil {
			fail(err)
		} else {
			n.answer(st)
			say(notice{Is: "status", Status: st})
		}
		time.Sleep(100 * time.Millisecond) // varios cambios seguidos se cuentan de una vez
	}
}

func (n *node) ping(o order) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	to, err := netip.ParseAddr(o.To)
	if err != nil {
		fail(err)
		return
	}
	r, err := n.lc.Ping(ctx, to, tailcfg.PingType(o.Kind))
	if err != nil {
		say(notice{Is: "pong", Error: err.Error()})
		return
	}
	from := r.Endpoint
	if from == "" && r.DERPRegionID != 0 {
		from = "reserva"
	}
	say(notice{Is: "pong", From: from, Ms: r.LatencySeconds * 1000, Error: r.Err})
}

// ---------------------------------------------------------------- datagramas

// answer escucha lo que llega de otros equipos, en cuanto se conoce la direccion propia.
func (n *node) answer(st *ipnstate.Status) {
	own, _ := n.srv.TailscaleIPs()
	n.mu.Lock()
	defer n.mu.Unlock()
	if st.BackendState != ipn.Running.String() || !own.IsValid() || own == n.pcFor {
		return
	}
	if n.pc != nil {
		n.pc.Close()
		n.pc = nil
	}
	pc, err := n.srv.ListenPacket("udp", netip.AddrPortFrom(own, uint16(n.listen)).String())
	if err != nil {
		fail(err)
		return
	}
	n.pc, n.pcFor = pc, own
	go func() {
		b := make([]byte, 2048)
		for {
			size, from, err := pc.ReadFrom(b)
			if err != nil {
				return
			}
			say(notice{Is: "data", From: from.String(), Data: b[:size]})
		}
	}()
}

func (n *node) send(o order) {
	to, err := netip.ParseAddrPort(o.To)
	n.mu.Lock()
	pc := n.pc
	n.mu.Unlock()
	if err == nil && pc != nil {
		pc.WriteTo(o.Data, net.UDPAddrFromAddrPort(to))
	}
}

func (n *node) accept(gate net.Listener) {
	for {
		c, err := gate.Accept()
		if err != nil {
			fail(err)
			return
		}
		go func() {
			defer c.Close()
			hello := make([]byte, 17)
			c.SetDeadline(time.Now().Add(10 * time.Second))
			if _, err := io.ReadFull(c, hello); err == nil && subtle.ConstantTimeCompare(hello[:16], n.secret) == 1 && hello[16] == 'U' {
				c.SetDeadline(time.Time{})
				n.lend(c)
			}
		}()
	}
}

// lend presta un puerto UDP de la red privada mientras dure la conexion local.
func (n *node) lend(near net.Conn) {
	own, _ := n.srv.TailscaleIPs()
	if !own.IsValid() {
		return
	}
	pc, err := n.srv.ListenPacket("udp", netip.AddrPortFrom(own, 0).String())
	if err != nil {
		return
	}
	defer pc.Close()
	go func() {
		b := make([]byte, 2048)
		for {
			size, from, err := pc.ReadFrom(b)
			if err != nil {
				return
			}
			who := from.String()
			frame := binary.LittleEndian.AppendUint16(nil, uint16(1+len(who)+size))
			frame = append(append(append(frame, byte(len(who))), who...), b[:size]...)
			if _, err := near.Write(frame); err != nil {
				return
			}
		}
	}()
	r := bufio.NewReader(near)
	for {
		var head [2]byte
		if _, err := io.ReadFull(r, head[:]); err != nil {
			return
		}
		frame := make([]byte, binary.LittleEndian.Uint16(head[:]))
		if _, err := io.ReadFull(r, frame); err != nil || len(frame) == 0 || len(frame) < 1+int(frame[0]) {
			return
		}
		if to, err := netip.ParseAddrPort(string(frame[1 : 1+frame[0]])); err == nil {
			pc.WriteTo(frame[1+int(frame[0]):], net.UDPAddrFromAddrPort(to))
		}
	}
}
