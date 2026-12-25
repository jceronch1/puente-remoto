// Archivos desde el visor: pide listados y mantiene la cola de copias en los dos sentidos.
//
// Una carpeta se copia archivo a archivo. Si se corta la conexion, sigue por donde iba; si uno no se deja copiar, se
// apunta y se sigue con los demas; y si se repite otro dia, lo que ya esta igual en el destino se da por copiado.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Puente.Net;
using Puente.Shared;

namespace Puente.Viewer
{
    public enum CopyState { Waiting, Running, Done, Failed, Cancelled }

    /// <summary>Una copia pedida por el usuario: un archivo o una carpeta entera.</summary>
    public sealed class CopyJob
    {
        public bool Upload;
        public string Source, Target; // Target es la carpeta de destino
        public string Name;
        public long Total, Done;
        public int Files, FilesDone;
        public CopyState State;
        public string Error = "", Current = "";
        /// <summary>De una carpeta, lo que no se ha podido copiar, cada cosa con su motivo.</summary>
        public List<string> Failures = new List<string>();
        /// <summary>Lo que se ha contestado sobre los archivos que ya existen: vale para toda la copia, tambien tras un corte.</summary>
        internal IfExists Policy;
        internal readonly HashSet<string> Arrived = new HashSet<string>(StringComparer.Ordinal); // ya copiados, si hay que volver a empezar
        internal bool Again;
        internal double Speed, SpeedAt; internal long SpeedBytes;
        internal volatile bool Cancel;
        public double BytesPerSecond { get { return Speed; } }
    }

    public sealed class FileClient : IDisposable
    {
        sealed class Pending
        {
            public readonly ManualResetEvent Ready = new ManualResetEvent(false);
            public Packet Reply;
            public Action<FileResult, Reader> Stream; // respuestas sucesivas de una copia
            public Action<Reader> Data;
            public FileSender Sender;
            public string Broken;
        }

        /// <summary>El otro equipo no contesta: no merece la pena seguir probando con los demas archivos.</summary>
        sealed class NoAnswerException : IOException { public NoAnswerException() : base("El otro equipo tarda demasiado en responder.") { } }

        const int ReplyMs = 30000;
        readonly object gate = new object();
        readonly Dictionary<uint, Pending> pending = new Dictionary<uint, Pending>();
        readonly List<CopyJob> jobs = new List<CopyJob>();
        readonly Thread worker;
        Channel channel;
        uint nextId;
        int cuts, cutsBefore; // cuantas veces se ha perdido la conexion, y cuantas al empezar la copia en marcha
        bool disposed;

        /// <summary>Retardo de la conexion en ms; lo pone el cliente.</summary>
        internal volatile int Rtt = -1;

        /// <summary>La cola ha cambiado. Puede llegar desde cualquier hilo y con mucha frecuencia.</summary>
        public event Action Changed;
        /// <summary>Pregunta que hacer si el archivo ya existe en el destino. Se llama desde el hilo de copias.</summary>
        public Func<CopyJob, string, IfExists?> AskReplace;

        public FileClient() { worker = Util.Start("Copias", ThreadPriority.BelowNormal, Work); }

        internal void Attach(Channel c) { lock (gate) { channel = c; Monitor.PulseAll(gate); } }
        internal void Detach()
        {
            List<Pending> all;
            lock (gate) { if (channel != null) cuts++; channel = null; all = new List<Pending>(pending.Values); pending.Clear(); }
            foreach (Pending p in all) { p.Broken = "Se ha cortado la conexión."; if (p.Sender != null) p.Sender.Cancel(); p.Ready.Set(); if (p.Stream != null) p.Stream(FileResult.Error, null); }
        }

        void Raise() { Action h = Changed; if (h != null) h(); }

        // ------------------------------------------------------------ mensajes

        internal void Handle(Packet p)
        {
            Reader r = p.Read();
            uint id = r.U32();
            Pending w;
            lock (gate) pending.TryGetValue(id, out w);
            if (p.Type == Msg.FileData)
            {
                uint n = r.U32();
                Send(Packet.Create(Msg.FileRequest).U32(id).U8((int)FileOp.Ack).U32(n));
                if (w != null && w.Data != null) w.Data(r);
                return;
            }
            if (w == null) return;
            var result = (FileResult)r.U8();
            if (result == FileResult.Ack) { if (w.Sender != null) w.Sender.Acked(r.U32()); return; }
            if (w.Stream != null) { w.Stream(result, r); return; }
            lock (gate) pending.Remove(id);
            p.Kept = true; w.Reply = p;
            w.Ready.Set();
        }

        void Send(Packet p) { Channel c; lock (gate) c = channel; if (c == null) p.Dispose(); else c.Send(Lane.Files, p); }

        uint Register(Pending w)
        {
            lock (gate)
            {
                if (channel == null) throw new IOException("No hay conexión.");
                pending[++nextId] = w;
                return nextId;
            }
        }
        void Forget(uint id) { lock (gate) pending.Remove(id); }

        // Peticion con una sola respuesta.
        Packet Ask(FileOp op, string path, string extra)
        {
            var w = new Pending();
            uint id = Register(w);
            var p = Packet.Create(Msg.FileRequest).U32(id).U8((int)op).Str(path);
            if (extra != null) p.Str(extra);
            Send(p);
            if (!w.Ready.WaitOne(ReplyMs)) { Forget(id); throw new NoAnswerException(); }
            if (w.Broken != null) throw new IOException(w.Broken);
            Reader r = w.Reply.Read(); r.U32();
            if ((FileResult)r.U8() == FileResult.Error) { string text = r.Str(4096); w.Reply.Dispose(); throw new IOException(text); }
            return w.Reply;
        }

        static List<FileEntry> ReadEntries(Packet p)
        {
            Reader r = p.Read(); r.U32(); r.U8();
            int n = r.I32();
            var list = new List<FileEntry>();
            for (int i = 0; i < n; i++) list.Add(FileEntry.Read(r));
            p.Dispose();
            return list;
        }

        // Llamadas que esperan la respuesta: no usarlas desde el hilo de la ventana.
        public List<FileEntry> List(string path) { return ReadEntries(Ask(FileOp.List, path, null)); }
        public List<FileEntry> Tree(string path) { return ReadEntries(Ask(FileOp.Tree, path, null)); }
        public void MakeFolder(string path) { Ask(FileOp.MakeFolder, path, null).Dispose(); }
        public void Delete(string path) { Ask(FileOp.Delete, path, null).Dispose(); }
        public void Rename(string path, string name) { Ask(FileOp.Rename, path, name).Dispose(); }

        // ------------------------------------------------------------ cola de copias

        public List<CopyJob> Jobs { get { lock (gate) return new List<CopyJob>(jobs); } }

        public CopyJob Copy(bool upload, string source, string targetFolder)
        {
            var j = new CopyJob();
            j.Upload = upload; j.Source = source; j.Target = targetFolder;
            j.Name = Path.GetFileName(source.TrimEnd('\\'));
            if (j.Name == "") j.Name = source;
            lock (gate) { jobs.Add(j); Monitor.PulseAll(gate); }
            Raise();
            return j;
        }

        public void Cancel(CopyJob j)
        {
            j.Cancel = true;
            lock (gate) { if (j.State == CopyState.Waiting) j.State = CopyState.Cancelled; foreach (Pending p in pending.Values) if (p.Sender != null && j.State == CopyState.Running) p.Sender.Cancel(); Monitor.PulseAll(gate); }
            Raise();
        }
        /// <summary>Lo que ya llego se vuelve a mirar en el destino: entre tanto puede haberse borrado de alli.</summary>
        public void Retry(CopyJob j) { lock (gate) { j.Cancel = false; j.Error = ""; j.Again = true; j.Arrived.Clear(); j.State = CopyState.Waiting; Monitor.PulseAll(gate); } Raise(); }
        public void ClearFinished() { lock (gate) jobs.RemoveAll(j => j.State != CopyState.Waiting && j.State != CopyState.Running); Raise(); }

        void Work()
        {
            while (true)
            {
                CopyJob j;
                lock (gate)
                {
                    while (!disposed && (channel == null || jobs.Find(x => x.State == CopyState.Waiting) == null)) Monitor.Wait(gate, 1000);
                    if (disposed) return;
                    j = jobs.Find(x => x.State == CopyState.Waiting);
                    j.State = CopyState.Running;
                    cutsBefore = cuts;
                }
                Raise();
                try
                {
                    Run(j);
                    j.State = j.Cancel ? CopyState.Cancelled : CopyState.Done;
                }
                catch (Exception e)
                {
                    bool lost = Lost(); j.Again = true;
                    if (j.Cancel) j.State = CopyState.Cancelled;
                    else if (lost && !disposed) { j.State = CopyState.Waiting; j.Error = "Seguirá al recuperar la conexión."; } // continua donde quedo
                    else { j.State = CopyState.Failed; j.Error = FileText.Describe(e); if (!(e is IOException) && !(e is UnauthorizedAccessException)) Log.Error("Copia", e); }
                }
                Raise();
            }
        }

        bool Lost() { lock (gate) return channel == null || cuts != cutsBefore; }

        void Run(CopyJob j)
        {
            j.Error = ""; j.Failures = new List<string>(); j.Done = 0; j.FilesDone = 0; j.Speed = 0; j.SpeedAt = 0;
            // Lista de archivos con rutas relativas al destino.
            var files = new List<FileEntry>();
            bool folder;
            if (j.Upload)
            {
                folder = Directory.Exists(j.Source);
                if (folder) files = Folders.Tree(j.Source, 200000);
                else { var f = new FileInfo(j.Source); if (!f.Exists) throw new FileNotFoundException(); var e = new FileEntry(); e.Name = ""; e.Size = f.Length; e.Modified = f.LastWriteTimeUtc.Ticks; files.Add(e); }
            }
            else
            {
                try { files = Tree(j.Source); folder = true; }
                catch (IOException)
                {
                    // Si no es una carpeta, se busca en la lista de la que la contiene.
                    string parent = Path.GetDirectoryName(j.Source), name = Path.GetFileName(j.Source);
                    if (parent == null) throw;
                    FileEntry e = List(parent).Find(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (e == null) throw new IOException("Ese archivo ya no existe.");
                    if (e.Folder) throw; // lo es, pero no se deja leer
                    e.Name = ""; files.Add(e); folder = false;
                }
            }
            long total = 0; int count = 0;
            foreach (FileEntry e in files) if (!e.Folder) { total += e.Size; count++; }
            j.Total = total; j.Files = count;
            Raise();

            string root = Path.Combine(j.Target, FileText.ValidName(j.Name) ? j.Name : "Unidad " + j.Name.Substring(0, 1));
            if (folder) { if (j.Upload) MakeFolder(root); else Directory.CreateDirectory(root); }
            foreach (FileEntry e in files)
            {
                if (j.Cancel) return;
                // Los nombres vienen del otro equipo: no pueden salirse de la carpeta elegida.
                if (e.Name != "" && !FileText.ValidRelative(e.Name)) throw new IOException("Nombre de archivo no válido: " + e.Name);
                string source = e.Name == "" ? j.Source : Path.Combine(j.Source, e.Name), target = e.Name == "" ? root : Path.Combine(root, e.Name);
                long before = j.Done;
                try
                {
                    if (e.Folder)
                    {
                        if (e.Label != "") { j.Failures.Add(e.Name + ": " + e.Label); continue; } // vacia pareceria copiada
                        if (j.Upload) MakeFolder(target); else Directory.CreateDirectory(target);
                        continue;
                    }
                    j.Current = e.Name == "" ? j.Name : e.Name;
                    bool sent = !j.Arrived.Contains(e.Name) && (j.Upload ? Upload(j, source, target, folder) : Download(j, source, target, e, folder));
                    if (j.Cancel) return;
                    if (!sent) j.SpeedBytes += e.Size; // lo que no ha hecho falta enviar no cuenta en la velocidad
                    j.Arrived.Add(e.Name); j.FilesDone++;
                }
                catch (Exception x)
                {
                    // De una carpeta, lo que no se deje copiar no impide seguir con lo demas.
                    if (!folder || j.Cancel || Lost() || x is NoAnswerException || !(x is IOException || x is UnauthorizedAccessException || x is InvalidDataException)) throw;
                    j.Failures.Add(e.Name + ": " + FileText.Describe(x));
                    j.SpeedBytes += before + e.Size - j.Done;
                }
                j.Done = before + e.Size;
                Report(j, true);
            }
            if (j.Failures.Count == 0) return;
            string first = j.Failures[0]; int cut = first.IndexOf(": "); first = "«" + Path.GetFileName(first.Substring(0, cut)) + "»" + first.Substring(cut);
            throw new IOException((j.Failures.Count == 1 ? "Todo copiado menos " : "Todo copiado menos " + j.Failures.Count + " cosas. ") + first);
        }

        void Report(CopyJob j, bool force)
        {
            double now = Clock.Ms;
            if (!force && now - j.SpeedAt < 200) return;
            Native.Win32.SetThreadExecutionState(1); // que el equipo no se suspenda a media copia
            if (j.SpeedAt > 0 && now > j.SpeedAt + 50)
            {
                double v = Math.Max(0, j.Done - j.SpeedBytes) * 1000.0 / (now - j.SpeedAt);
                j.Speed = j.Speed == 0 ? v : j.Speed * 0.7 + v * 0.3;
            }
            if (j.SpeedAt == 0 || now > j.SpeedAt + 50) { j.SpeedAt = now; j.SpeedBytes = j.Done; }
            Raise();
        }

        IfExists Decide(CopyJob j, string target)
        {
            if (j.Policy != IfExists.Ask) return j.Policy;
            IfExists? a = AskReplace != null ? AskReplace(j, target) : IfExists.KeepBoth;
            if (a == null) { j.Cancel = true; throw new OperationCanceledException(); }
            return j.Policy = a.Value; // vale para el resto de esta copia
        }

        // Falso si no hacia falta porque en el destino ya estaba igual. Eso solo se mira en una carpeta o al volver a empezar:
        // quien copia otra vez un archivo suelto espera que se le pregunte.
        bool Upload(CopyJob j, string source, string target, bool folder)
        {
            bool skip = folder || j.Again;
            using (var f = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            {
                long size = f.Length, modified = File.GetLastWriteTimeUtc(source).Ticks, start = j.Done;
                IfExists mode = skip ? IfExists.Ask : j.Policy;
                while (true)
                {
                    var w = new Pending();
                    var answered = new ManualResetEvent(false); var finished = new ManualResetEvent(false);
                    FileResult first = FileResult.Error, end = FileResult.Error; string error = "Se ha cortado la conexión."; long offset = 0; bool same = false;
                    w.Stream = delegate(FileResult k, Reader r)
                    {
                        if (k == FileResult.Error && r != null) error = r.Str(4096);
                        if (k == FileResult.Ready) offset = r.I64();
                        if (k == FileResult.Exists) same = FileText.Same(r.I64(), r.I64(), size, modified);
                        if (!answered.WaitOne(0)) { first = k; answered.Set(); if (k == FileResult.Ready) return; }
                        end = k; finished.Set();
                        if (w.Sender != null && k != FileResult.Done) w.Sender.Cancel();
                    };
                    uint id = Register(w);
                    try
                    {
                        Channel c; lock (gate) c = channel;
                        if (c == null) throw new IOException(error);
                        w.Sender = new FileSender(c, id, Rtt);
                        w.Sender.Progress = delegate(long at) { j.Done = start + at; Report(j, false); };
                        Send(Packet.Create(Msg.FileRequest).U32(id).U8((int)FileOp.Put).Str(target).I64(size).I64(modified).U8((int)mode));
                        if (!answered.WaitOne(ReplyMs)) throw new NoAnswerException();
                        if (first == FileResult.Exists) { if (skip && same) return false; mode = Decide(j, target); continue; }
                        if (first != FileResult.Ready) throw new IOException(error);
                        j.SpeedBytes += offset;
                        bool sent = offset >= size || w.Sender.Run(f, offset);
                        if (j.Cancel) { Send(Packet.Create(Msg.FileRequest).U32(id).U8((int)FileOp.Cancel).Bool(true)); return true; }
                        if (!finished.WaitOne(sent ? 60000 : 2000) || end != FileResult.Done) throw new IOException(error);
                        return true;
                    }
                    finally { Forget(id); }
                }
            }
        }

        bool Download(CopyJob j, string source, string target, FileEntry e, bool folder)
        {
            if (File.Exists(target))
            {
                var there = new FileInfo(target);
                if ((folder || j.Again) && FileText.Same(there.Length, there.LastWriteTimeUtc.Ticks, e.Size, e.Modified)) return false;
                if (Decide(j, target) == IfExists.KeepBoth) target = FileText.Free(target);
            }
            long start = j.Done;
            var receiver = new FileReceiver(target, e.Size, e.Modified); j.SpeedBytes += receiver.Offset;
            var w = new Pending();
            var finished = new ManualResetEvent(false);
            FileResult end = FileResult.Error; string error = "Se ha cortado la conexión.";
            w.Stream = delegate(FileResult k, Reader r)
            {
                if (k == FileResult.Ready)
                {
                    long offset = r.I64(), size = r.I64(), modified = r.I64();
                    if (offset != receiver.Offset || size != e.Size || modified != e.Modified) { error = "El archivo ha cambiado mientras se copiaba."; finished.Set(); }
                    return;
                }
                if (k == FileResult.Error && r != null) error = r.Str(4096);
                end = k; finished.Set();
            };
            w.Data = delegate(Reader r)
            {
                if (finished.WaitOne(0)) return;
                try { receiver.Write(r.I64(), r.Data, r.Pos, r.Remaining); }
                catch (Exception x) { error = FileText.Describe(x); finished.Set(); return; }
                j.Done = start + receiver.Offset; Report(j, false);
            };
            uint id = Register(w);
            try
            {
                Send(Packet.Create(Msg.FileRequest).U32(id).U8((int)FileOp.Get).Str(source).I64(receiver.Offset));
                while (!finished.WaitOne(200)) if (j.Cancel) { Send(Packet.Create(Msg.FileRequest).U32(id).U8((int)FileOp.Cancel).Bool(true)); receiver.Discard(); return true; }
                if (end != FileResult.Done) { Send(Packet.Create(Msg.FileRequest).U32(id).U8((int)FileOp.Cancel).Bool(true)); throw new IOException(error); }
                // Cancelada mientras llegaba el final: lo que hubiera en el destino se queda como estaba. Al cerrar, lo que llego entero vale.
                bool closing; lock (gate) closing = disposed;
                if (j.Cancel && !closing) { receiver.Discard(); return true; }
                receiver.Finish();
                return true;
            }
            finally { Forget(id); receiver.Dispose(); }
        }

        public void Dispose()
        {
            lock (gate) { disposed = true; foreach (CopyJob j in jobs) j.Cancel = true; Monitor.PulseAll(gate); }
            Detach();
        }
    }
}
