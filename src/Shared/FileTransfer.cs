// Transferencia de archivos. Los dos extremos comparten el envio y la recepcion; el equipo controlado
// atiende peticiones (FileService) y el visor las hace (FileClient, en Viewer).
//
// Un archivo se escribe con el sufijo ".puente-parcial" y solo toma su nombre al completarse. Si la conexion se
// corta, el siguiente intento continua donde quedo, siempre que el original no haya cambiado.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Host;
using Puente.Net;

namespace Puente.Shared
{
    public enum FileOp : byte { List = 1, Tree = 2, Get = 3, Put = 4, MakeFolder = 5, Delete = 6, Rename = 7, Cancel = 8, Ack = 9 }

    public enum FileResult : byte { Ok = 0, Error = 1, Ready = 2, Done = 3, Exists = 4, Cancelled = 5, Ack = 6 }

    public enum IfExists : byte { Ask = 0, Replace = 1, KeepBoth = 2 }

    public sealed class FileEntry
    {
        public string Name;
        public bool Folder;
        public long Size;
        public long Modified; // UTC, ticks
        /// <summary>Texto que ve el usuario si no coincide con el nombre (unidades, carpetas conocidas).</summary>
        public string Label = "";

        public void Write(Packet p) { p.Str(Name).U8((Folder ? 1 : 0) | (Label != "" ? 2 : 0)).I64(Size).I64(Modified); if (Label != "") p.Str(Label); }
        public static FileEntry Read(Reader r)
        {
            var e = new FileEntry();
            e.Name = r.Str(65536);
            int f = r.U8();
            e.Folder = (f & 1) != 0; e.Size = r.I64(); e.Modified = r.I64();
            if ((f & 2) != 0) e.Label = r.Str(1024);
            return e;
        }
    }

    public static class FileText
    {
        /// <summary>Explica un error de disco en palabras normales.</summary>
        public static string Describe(Exception e)
        {
            if (e is UnauthorizedAccessException) return "Sin permiso para acceder a ese sitio.";
            if (e is DirectoryNotFoundException) return "La carpeta no existe.";
            if (e is FileNotFoundException) return "El archivo no existe.";
            if (e is PathTooLongException) return "La ruta es demasiado larga.";
            int code = Marshal.GetHRForException(e) & 0xFFFF;
            if (InUse(e)) return "Otro programa está usando el archivo.";
            if (code == 112 || code == 39) return "No queda espacio en el disco.";
            if (code == 21) return "La unidad no está lista.";
            return e.Message.Trim(); // los de Windows acaban con un salto de linea
        }

        /// <summary>Misma version de un archivo: igual tamano y fecha, con los dos segundos de margen de los discos FAT.</summary>
        public static bool Same(long size, long modified, long otherSize, long otherModified) { return size == otherSize && Math.Abs(modified - otherModified) < 20000001; }

        public static bool InUse(Exception e) { int code = Marshal.GetHRForException(e) & 0xFFFF; return e is IOException && (code == 32 || code == 33); }

        /// <summary>Nombre valido como ultimo tramo de una ruta: sin barras, "..", ni flujos alternativos.</summary>
        public static bool ValidName(string n)
        {
            return !string.IsNullOrEmpty(n) && n != "." && n != ".." && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        /// <summary>Ruta relativa segura (tramos validos separados por barra invertida).</summary>
        public static bool ValidRelative(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            foreach (string part in path.Split('\\')) if (!ValidName(part)) return false;
            return true;
        }

        public static string Free(string path)
        {
            string folder = Path.GetDirectoryName(path), name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            for (int i = 2; File.Exists(path) || Directory.Exists(path); i++) path = Path.Combine(folder, name + " (" + i + ")" + ext);
            return path;
        }
    }

    /// <summary>Lee un archivo y lo envia sin llenar la conexion: el resto de la sesion sigue siendo agil.</summary>
    public sealed class FileSender
    {
        const int MinChunk = 8 * 1024, MaxChunk = 128 * 1024;
        readonly Channel channel;
        readonly uint id;
        readonly LinkMeter link = new LinkMeter();
        volatile bool cancelled;
        public Action<long> Progress;

        /// <summary>rtt: retardo de la conexion en ms, o -1 si no se conoce.</summary>
        public FileSender(Channel channel, uint id, double rtt) { this.channel = channel; this.id = id; link.Observe(rtt); }

        public void Cancel() { cancelled = true; link.Wake(); }
        public void Acked(uint n) { link.Acked(n, 0); }

        /// <summary>Devuelve falso si se cancela o se corta.</summary>
        public bool Run(Stream source, long offset)
        {
            source.Position = offset;
            uint n = 0;
            while (true)
            {
                // Trozos de unos 20 ms: en una conexion lenta, uno grande retrasaria el raton y la imagen.
                int chunk = (int)Util.Clamp(link.Rate * 20, MinChunk, MaxChunk);
                var p = Packet.Create(Msg.FileData, chunk + 32);
                p.U32(id).U32(++n).I64(offset);
                p.Reserve(chunk);
                int got = source.Read(p.Data, p.Size, chunk);
                p.Size += got;
                if (got == 0) { p.Dispose(); return !cancelled; }
                offset += got;
                while (!cancelled && !channel.Closed && !link.HasRoomFor(p.Size)) link.Wait(200);
                if (cancelled || channel.Closed) { p.Dispose(); return false; }
                uint number = n;
                link.Queued(number, p.Size, true);
                channel.Send(Lane.Files, p, delegate { link.Started(number); });
                if (Progress != null) Progress(offset);
            }
        }
    }

    /// <summary>Recibe un archivo en su copia parcial y la convierte en definitiva al terminar.</summary>
    public sealed class FileReceiver : IDisposable
    {
        public const string Suffix = ".puente-parcial";
        readonly string target, partial;
        readonly long size, modified;
        FileStream file;
        public long Offset { get; private set; }
        public string Target { get { return target; } }
        public bool Complete { get { return Offset == size; } }

        public FileReceiver(string target, long size, long modified)
        {
            this.target = target; this.size = size; this.modified = modified;
            partial = target + Suffix;
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            // Tras un corte, la conexion anterior puede tardar un momento en soltar la copia parcial.
            for (int left = 20; !Open(left == 0); left--) Thread.Sleep(150);
        }

        bool Open(bool last)
        {
            // La fecha de la copia parcial identifica la version del original de la que procede.
            var info = new FileInfo(partial);
            bool resume = info.Exists && info.Length <= size && info.LastWriteTimeUtc.Ticks / 20000000 == Stamp().Ticks / 20000000;
            var free = FreeSpace(partial);
            if (free >= 0 && free < size - (resume ? info.Length : 0)) throw new IOException("No queda espacio en el disco.");
            try { file = new FileStream(partial, resume ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20); }
            catch (IOException e) { if (last || !FileText.InUse(e)) throw; return false; }
            if (resume) { Offset = info.Length; file.Position = Offset; }
            return true;
        }

        // Fecha derivada del original y su tamano; no puede confundirse con una descarga de otra version.
        DateTime Stamp() { return new DateTime(Math.Max(new DateTime(1990, 1, 1).Ticks, modified - (size % 1000) * 20000000L), DateTimeKind.Utc); }

        static long FreeSpace(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace; }
            catch (Exception) { return -1; } // recursos de red
        }

        // Los datos llegan por un hilo y se cancela o se corta desde otro: sin turnos, la copia parcial podria borrarse o
        // fecharse con una escritura a medias, que la mantiene abierta, y quedarse ahi.
        readonly object turn = new object();

        /// <summary>Lo que llegue despues de cerrar se ignora.</summary>
        public void Write(long offset, byte[] data, int start, int count)
        {
            lock (turn)
            {
                if (file == null) return;
                if (offset != Offset || count < 0 || Offset + count > size) throw new InvalidDataException("El archivo ha cambiado mientras se copiaba.");
                file.Write(data, start, count);
                Offset += count;
            }
        }

        public void Finish()
        {
            lock (turn)
            {
                if (Offset != size) throw new InvalidDataException("El archivo ha cambiado mientras se copiaba.");
                file.Dispose(); file = null;
                File.SetLastWriteTimeUtc(partial, new DateTime(modified, DateTimeKind.Utc));
                if (File.Exists(target)) File.Delete(target);
                File.Move(partial, target);
            }
        }

        /// <summary>Si no se termino, deja la copia parcial preparada para continuar otro dia.</summary>
        public void Dispose()
        {
            lock (turn)
            {
                if (file == null) return;
                try { file.Dispose(); File.SetLastWriteTimeUtc(partial, Stamp()); if (Offset == 0) File.Delete(partial); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                file = null;
            }
        }

        public void Discard()
        {
            lock (turn)
            {
                if (file != null) { file.Dispose(); file = null; }
                try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Atiende en el equipo controlado las peticiones de archivos del visor, con los permisos del usuario.</summary>
    public sealed class FileService : IDisposable
    {
        const int MaxTree = 200000;
        const string Off = "En el otro equipo están desactivados los archivos.";
        sealed class Job { public FileSender Sender; public FileReceiver Receiver; public readonly object Gate = new object(); }

        readonly Channel channel;
        readonly bool service;
        readonly Dictionary<uint, Job> jobs = new Dictionary<uint, Job>();
        bool disposed;

        readonly LinkMeter link;

        public FileService(Channel channel, LinkMeter link, bool service) { this.channel = channel; this.link = link; this.service = service; }

        /// <summary>Hay alguna copia en marcha.</summary>
        public bool Busy { get { lock (jobs) return jobs.Count > 0; } }

        Packet Reply(uint id, FileResult r) { return Packet.Create(Msg.FileReply).U32(id).U8((int)r); }
        void Send(Packet p) { channel.Send(Lane.Files, p); }
        void Fail(uint id, Exception e) { Fail(id, FileText.Describe(e)); }
        void Fail(uint id, string text) { Send(Reply(id, FileResult.Error).Str(text)); }

        public void Refuse(Packet p)
        {
            if (p.Type != Msg.FileRequest) return;
            Reader r = p.Read();
            uint id = r.U32();
            if ((FileOp)r.U8() != FileOp.Ack) Fail(id, Off);
        }

        public void Handle(Packet p)
        {
            Reader r = p.Read();
            uint id = r.U32();
            if (p.Type == Msg.FileData) { Data(id, r); return; }
            if (p.Type != Msg.FileRequest) return;
            var op = (FileOp)r.U8();
            Job job;
            switch (op)
            {
                case FileOp.Ack: lock (jobs) jobs.TryGetValue(id, out job); if (job != null && job.Sender != null) job.Sender.Acked(r.U32()); return;
                case FileOp.Cancel: Cancel(id, r.Bool()); return;
            }
            string path = r.Str(65536), extra = "";
            long a = 0, b = 0; int c = 0;
            if (op == FileOp.Get) a = r.I64();
            else if (op == FileOp.Put) { a = r.I64(); b = r.I64(); c = r.U8(); }
            else if (op == FileOp.Rename) extra = r.Str(65536);
            // Cada peticion en su hilo: una carpeta de red lenta no detiene lo demas.
            Util.Start("Archivos", ThreadPriority.BelowNormal, delegate
            {
                try
                {
                    using (Service.UserContext.Enter(service))
                        switch (op)
                        {
                            case FileOp.List: List(id, path); break;
                            case FileOp.Tree: Tree(id, path); break;
                            case FileOp.Get: Get(id, path, a); break;
                            case FileOp.Put: Put(id, path, a, b, (IfExists)c); break;
                            case FileOp.MakeFolder: Directory.CreateDirectory(path); Send(Reply(id, FileResult.Ok)); break;
                            case FileOp.Delete: Delete(id, path); break;
                            case FileOp.Rename:
                                if (!FileText.ValidName(extra)) throw new IOException("Ese nombre no es válido.");
                                string to = Path.Combine(Path.GetDirectoryName(path), extra);
                                if (Directory.Exists(path)) Directory.Move(path, to); else File.Move(path, to);
                                Send(Reply(id, FileResult.Ok)); break;
                            default: Fail(id, "Petición desconocida."); break;
                        }
                }
                catch (Exception e)
                {
                    if (!(e is IOException) && !(e is UnauthorizedAccessException)) Log.Error("Archivos", e);
                    Fail(id, e);
                }
            });
        }

        // ------------------------------------------------------------ carpetas

        void List(uint id, string path)
        {
            List<FileEntry> list = path == "" ? Folders.Roots() : Folders.Read(path);
            var p = Reply(id, FileResult.Ok);
            p.I32(list.Count);
            foreach (FileEntry e in list) e.Write(p);
            Send(p);
        }

        void Tree(uint id, string path)
        {
            var list = Folders.Tree(path, MaxTree);
            Packet p = Reply(id, FileResult.Ok);
            p.I32(list.Count);
            foreach (FileEntry e in list) e.Write(p);
            if (p.Size > 3 << 20) { p.Dispose(); throw new IOException("La carpeta tiene demasiados archivos. Cópiala por partes o comprímela antes."); }
            Send(p);
        }

        void Delete(uint id, string path)
        {
            // A la papelera, para que un descuido tenga arreglo.
            Folders.Recycle(path);
            Send(Reply(id, FileResult.Ok));
        }

        // ------------------------------------------------------------ equipo -> visor

        void Get(uint id, string path, long offset)
        {
            var job = new Job(); job.Sender = new FileSender(channel, id, link.Rtt);
            Register(id, job);
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
                {
                    if (offset < 0 || offset > f.Length) offset = 0;
                    Send(Reply(id, FileResult.Ready).I64(offset).I64(f.Length).I64(File.GetLastWriteTimeUtc(path).Ticks));
                    bool ok = job.Sender.Run(f, offset);
                    Send(Reply(id, ok ? FileResult.Done : FileResult.Cancelled));
                }
            }
            finally { Remove(id); }
        }

        // ------------------------------------------------------------ visor -> equipo

        void Put(uint id, string path, long size, long modified, IfExists policy)
        {
            if (size < 0 || !Path.IsPathRooted(path)) throw new IOException("Ruta no válida.");
            if (File.Exists(path))
            {
                if (policy == IfExists.Ask) { Send(Reply(id, FileResult.Exists).I64(new FileInfo(path).Length).I64(File.GetLastWriteTimeUtc(path).Ticks)); return; }
                if (policy == IfExists.KeepBoth) path = FileText.Free(path);
            }
            var job = new Job(); job.Receiver = new FileReceiver(path, size, modified);
            Register(id, job);
            Send(Reply(id, FileResult.Ready).I64(job.Receiver.Offset));
            if (job.Receiver.Offset == size) Complete(id, job, size);
        }

        void Data(uint id, Reader r)
        {
            Job job;
            lock (jobs) jobs.TryGetValue(id, out job);
            uint n = r.U32();
            Send(Reply(id, FileResult.Ack).U32(n));
            if (job == null || job.Receiver == null) return;
            long offset = r.I64();
            lock (job.Gate)
            {
                if (job.Receiver == null) return;
                try
                {
                    job.Receiver.Write(offset, r.Data, r.Pos, r.Remaining);
                    Complete(id, job, -1);
                }
                catch (Exception e) { job.Receiver.Dispose(); job.Receiver = null; Remove(id); Fail(id, e); }
            }
        }

        void Complete(uint id, Job job, long force)
        {
            lock (job.Gate)
            {
                if (job.Receiver == null || (force < 0 && !job.Receiver.Complete)) return;
                using (Service.UserContext.Enter(service)) job.Receiver.Finish();
                string name = job.Receiver.Target;
                job.Receiver = null;
                Remove(id);
                Send(Reply(id, FileResult.Done).Str(name));
            }
        }

        void Cancel(uint id, bool discard)
        {
            Job job;
            lock (jobs) jobs.TryGetValue(id, out job);
            if (job == null) return;
            if (job.Sender != null) job.Sender.Cancel();
            lock (job.Gate)
                if (job.Receiver != null)
                {
                    using (Service.UserContext.Enter(service)) { if (discard) job.Receiver.Discard(); else job.Receiver.Dispose(); }
                    job.Receiver = null;
                    Remove(id);
                    Send(Reply(id, FileResult.Cancelled));
                }
        }

        void Register(uint id, Job job) { lock (jobs) { if (disposed) throw new IOException("Sesión cerrada."); jobs[id] = job; } }
        void Remove(uint id) { lock (jobs) jobs.Remove(id); }

        Dictionary<uint, Job> Halt(bool forever)
        {
            Dictionary<uint, Job> all;
            lock (jobs) { disposed |= forever; all = new Dictionary<uint, Job>(jobs); jobs.Clear(); }
            foreach (Job j in all.Values)
            {
                if (j.Sender != null) j.Sender.Cancel();
                lock (j.Gate) if (j.Receiver != null) { using (Service.UserContext.Enter(service)) j.Receiver.Dispose(); j.Receiver = null; }
            }
            return all;
        }

        /// <summary>En este equipo han desactivado los archivos: detiene las copias en marcha y explica por que.</summary>
        public void Stop() { foreach (uint id in Halt(false).Keys) Fail(id, Off); }

        public void Dispose() { Halt(true); }
    }

    /// <summary>Lectura de carpetas, igual en los dos extremos.</summary>
    public static class Folders
    {
        /// <summary>Solo para pruebas: otra carpeta en lugar del escritorio de verdad.</summary>
        public static string TestDesktop;

        /// <summary>Punto de partida: carpetas habituales y unidades.</summary>
        public static List<FileEntry> Roots()
        {
            var list = new List<FileEntry>();
            AddKnown(list, "Escritorio", TestDesktop ?? Known("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"));
            AddKnown(list, "Descargas", Known("374DE290-123F-4565-9164-39C4925E467B"));
            AddKnown(list, "Documentos", Known("FDD39AD0-238F-46AF-ADB4-6C85480369C7"));
            AddKnown(list, "Imágenes", Known("33E28130-4E1E-4676-835A-98395C3BC3BB"));
            AddKnown(list, "Vídeos", Known("18989B1D-99B5-455B-841C-AB7C74E4DDFC"));
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                var e = new FileEntry(); e.Name = d.Name; e.Folder = true;
                string label = "";
                try { if (!d.IsReady) continue; label = d.VolumeLabel; e.Size = d.AvailableFreeSpace; } catch (IOException) { continue; } catch (UnauthorizedAccessException) { }
                e.Label = (label != "" ? label : d.DriveType == DriveType.Network ? "Unidad de red" : d.DriveType == DriveType.Removable ? "Unidad extraíble" : "Disco") + " (" + d.Name.TrimEnd('\\') + ")";
                list.Add(e);
            }
            return list;
        }

        static void AddKnown(List<FileEntry> list, string label, string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            var e = new FileEntry(); e.Name = path; e.Folder = true; e.Label = label;
            list.Add(e);
        }

        // Si el hilo actua en nombre de un usuario (servicio), hay que decir de quien se quieren las carpetas.
        static string Known(string folder)
        {
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent(true))
            {
                IntPtr p; var id = new Guid(folder);
                if (SHGetKnownFolderPath(ref id, 0, user == null ? IntPtr.Zero : user.Token, out p) != 0) return "";
                string s = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
                return s;
            }
        }

        public static List<FileEntry> Read(string path)
        {
            var folders = new List<FileEntry>(); var files = new List<FileEntry>();
            foreach (FileSystemInfo i in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if ((i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System)) continue;
                var e = new FileEntry(); e.Name = i.Name;
                var f = i as FileInfo;
                e.Folder = f == null;
                try { e.Modified = i.LastWriteTimeUtc.Ticks; if (f != null) e.Size = f.Length; } catch (IOException) { }
                (e.Folder ? folders : files).Add(e);
            }
            Comparison<FileEntry> byName = (a, b) => StrCmpLogicalW(a.Name, b.Name);
            folders.Sort(byName); files.Sort(byName);
            folders.AddRange(files);
            return folders;
        }

        /// <summary>
        /// Todo el contenido de una carpeta con rutas relativas. Una subcarpeta que no se deja leer no impide copiar lo demas:
        /// va en la lista con el motivo en Label. Tampoco se siguen los enlaces a otras carpetas, para no entrar en bucles.
        /// </summary>
        public static List<FileEntry> Tree(string root, int max)
        {
            var list = new List<FileEntry>();
            var pending = new Stack<FileEntry>();
            pending.Push(null);
            while (pending.Count > 0)
            {
                FileEntry from = pending.Pop(); string rel = from == null ? "" : from.Name;
                try
                {
                    foreach (FileSystemInfo i in new DirectoryInfo(Path.Combine(root, rel)).EnumerateFileSystemInfos())
                    {
                        var e = new FileEntry(); e.Name = rel == "" ? i.Name : rel + "\\" + i.Name;
                        var f = i as FileInfo;
                        e.Folder = f == null; e.Modified = i.LastWriteTimeUtc.Ticks;
                        if (f != null) e.Size = f.Length;
                        else if ((i.Attributes & FileAttributes.ReparsePoint) != 0 && IsLink(i.FullName))
                        {
                            const FileAttributes own = FileAttributes.Hidden | FileAttributes.System; // los que Windows pone por compatibilidad
                            if ((i.Attributes & own) == own) continue;
                            e.Label = "Es un enlace a otra carpeta, y no se sigue.";
                        }
                        else pending.Push(e);
                        list.Add(e);
                        if (list.Count > max) throw new TooManyException();
                    }
                }
                catch (TooManyException) { throw; }
                catch (IOException e) { if (from == null) throw; from.Label = FileText.Describe(e); }
                catch (UnauthorizedAccessException e) { if (from == null) throw; from.Label = FileText.Describe(e); }
            }
            return list;
        }

        // Las carpetas de OneDrive llevan la misma marca que los enlaces: lo que los distingue es la etiqueta, que en estos dice
        // que representan a otra cosa.
        internal static bool IsLink(string path)
        {
            WIN32_FIND_DATA d; IntPtr h = FindFirstFileW(path, out d);
            if (h == new IntPtr(-1)) return false; // al leerla se vera por que
            FindClose(h);
            return (d.Attributes & (uint)FileAttributes.ReparsePoint) != 0 && (d.Tag & 0x20000000) != 0;
        }

        sealed class TooManyException : IOException { public TooManyException() : base("La carpeta tiene demasiados archivos. Cópiala por partes o comprímela antes.") { } }

        public static void Recycle(string path)
        {
            path = Path.GetFullPath(path);
            if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException();
            // Las unidades extraibles y de red no tienen papelera: ahi Windows lo borraria para siempre.
            string root = Path.GetPathRoot(path);
            if (root.StartsWith("\\") || new DriveInfo(root).DriveType != DriveType.Fixed) throw new IOException("Esa unidad no tiene papelera y se perdería para siempre. Si de verdad quieres eliminarlo, hazlo desde el Explorador de ese equipo.");
            var op = new SHFILEOPSTRUCT();
            // Papelera, sin preguntas ni ventanas. Si algo no cupiera en ella, Windows si pregunta en ese equipo.
            op.Func = 3; op.From = path + "\0\0"; op.Flags = 0x40 | 0x10 | 0x4 | 0x400 | 0x4000;
            int r = SHFileOperation(ref op);
            if (r != 0 || op.Aborted) throw new IOException("No se ha podido eliminar.");
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr Hwnd; public int Func; public string From, To; public short Flags;
            [MarshalAs(UnmanagedType.Bool)] public bool Aborted; public IntPtr Mappings; public string Title;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATA
        {
            public uint Attributes; public long Created, Accessed, Written; public uint SizeHigh, SizeLow, Tag, Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Short;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstFileW(string path, out WIN32_FIND_DATA d);
        [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr h);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, int flags, IntPtr token, out IntPtr path);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
    }
}
