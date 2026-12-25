// Solo para las pruebas de Puente: un "Tailscale" entero dentro de este equipo (coordinacion, servidor de reserva y STUN),
// para probar sin cuenta y sin salir a Internet. Escribe en la primera linea su direccion. Cada linea que
// recibe es la direccion de una pagina de inicio de sesion, que da por aceptada, o una orden:
//
//	derp [puerto]       por que puerto deben llegar los equipos al servidor de reserva, para poner en medio una linea lenta;
//	                    sin puerto, contesta con el de verdad
//	caducar | valer     las sesiones de todos caducan, o dejan de estar caducadas
//	exigir | aprobar    los equipos nuevos necesitan que alguien los apruebe, o se aprueban todos
//	tls                 abre tres servidores seguros que devuelven lo que reciben y dice sus puertos: el primero es como debe ser;
//	                    los otros enseñan el mismo certificado, pero no tienen su clave
package main

import (
	"bufio"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/rsa"
	"crypto/tls"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"testing"
	"time"

	"tailscale.com/derp/derpserver"
	"tailscale.com/net/stun/stuntest"
	"tailscale.com/tailcfg"
	"tailscale.com/tstest/integration/testcontrol"
	"tailscale.com/types/key"
	"tailscale.com/types/logger"
)

type local struct{}

func (local) ListenPacket(ctx context.Context, network, address string) (net.PacketConn, error) {
	return net.ListenPacket("udp4", "127.0.0.1:0")
}

type tb struct{ testing.TB }

func (tb) Helper()                   {}
func (tb) Logf(string, ...any)       {}
func (tb) Errorf(f string, a ...any) { fmt.Fprintf(os.Stderr, f+"\n", a...) }
func (tb) Fatal(a ...any)            { fmt.Fprintln(os.Stderr, a...); os.Exit(1) }
func (tb) Fatalf(f string, a ...any) { fmt.Fprintf(os.Stderr, f+"\n", a...); os.Exit(1) }
func (tb) Cleanup(func())            {}
func (tb) Failed() bool              { return false }

func echo(c tls.Certificate) int {
	l, err := tls.Listen("tcp4", "127.0.0.1:0", &tls.Config{Certificates: []tls.Certificate{c}})
	if err != nil {
		return 0
	}
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			go func() { io.Copy(c, c); c.Close() }()
		}
	}()
	return l.Addr().(*net.TCPAddr).Port
}

func main() {
	d := derpserver.New(key.NewNode(), logger.Discard)
	h := httptest.NewUnstartedServer(derpserver.Handler(d))
	h.Config.ErrorLog = logger.StdLogger(logger.Discard)
	h.Config.TLSNextProto = make(map[string]func(*http.Server, *tls.Conn, http.Handler))
	h.StartTLS()
	h.TLS.Certificates[0].Certificate = append(h.TLS.Certificates[0].Certificate, d.MetaCert()) // como los de verdad
	stun, _ := stuntest.ServeWithPacketListener(tb{}, local{})
	derp := &tailcfg.DERPMap{Regions: map[tailcfg.DERPRegionID]*tailcfg.DERPRegion{1: {RegionID: 1, RegionCode: "test", Nodes: []*tailcfg.DERPNode{{
		Name: "t1", RegionID: 1, HostName: "127.0.0.1", IPv4: "127.0.0.1", IPv6: "none", STUNPort: stun.Port,
		DERPPort: h.Listener.Addr().(*net.TCPAddr).Port, InsecureForTests: true, STUNTestIP: "127.0.0.1",
	}}}}}

	control := &testcontrol.Server{DERPMap: derp, RequireAuth: true, AllNodesSameUser: true, AllOnline: true, Logf: logger.Discard}
	control.HTTPTestServer = httptest.NewUnstartedServer(control)
	control.HTTPTestServer.Start()
	fmt.Println(control.HTTPTestServer.URL)
	for in := bufio.NewScanner(os.Stdin); in.Scan(); {
		at := &derp.Regions[1].Nodes[0].DERPPort
		switch in.Text() {
		case "derp":
			fmt.Println("derp", *at)
		case "caducar", "valer":
			for _, n := range control.AllNodes() {
				n.KeyExpiry = time.Time{}
				if in.Text() == "caducar" {
					n.KeyExpiry = time.Now().Add(-time.Minute)
				}
				control.UpdateNode(n)
			}
		case "tls":
			good := h.TLS.Certificates[0]
			one, _ := rsa.GenerateKey(rand.Reader, 2048)
			two, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
			fmt.Println("tls", echo(good), echo(tls.Certificate{Certificate: good.Certificate, PrivateKey: one}), echo(tls.Certificate{Certificate: good.Certificate, PrivateKey: two}))
		case "exigir":
			control.RequireMachineAuth = true
		case "aprobar":
			for _, n := range control.AllNodes() {
				n.MachineAuthorized = true
				control.UpdateNode(n)
			}
		default:
			if _, err := fmt.Sscanf(in.Text(), "derp %d", at); err != nil {
				fmt.Println(control.CompleteAuth(in.Text()))
			}
		}
	}
}
