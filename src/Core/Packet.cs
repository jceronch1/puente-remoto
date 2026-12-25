// Mensajes binarios: escritura sin copias intermedias y lectura con limites comprobados.
using System;
using System.IO;
using System.Text;

namespace Puente
{
    /// <summary>
    /// Mensaje en construccion o recibido. El primer byte es el tipo. Es tambien un Stream de solo escritura,
    /// de modo que se puede comprimir directamente sobre el. Dispose devuelve la memoria al fondo comun.
    /// </summary>
    public sealed class Packet : Stream
    {
        public byte[] Data;
        public int Size;
        /// <summary>Quien recibe el mensaje lo activa si se lo queda; si no, el canal lo libera al terminar.</summary>
        public bool Kept;

        public Packet(int capacity) { Data = Pool.Rent(Math.Max(64, capacity)); }

        public static Packet Create(byte type) { return Create(type, 256); }
        public static Packet Create(byte type, int capacity) { var p = new Packet(capacity); p.U8(type); return p; }

        public byte Type { get { return Size > 0 ? Data[0] : (byte)0; } }
        public Reader Read() { return new Reader(Data, 1, Size); }

        public void Reserve(int extra)
        {
            if (Size + extra <= Data.Length) return;
            byte[] bigger = Pool.Rent(Math.Max(Size + extra, Data.Length * 2));
            Buffer.BlockCopy(Data, 0, bigger, 0, Size);
            Pool.Return(Data);
            Data = bigger;
        }

        public Packet U8(int v) { Reserve(1); Data[Size++] = (byte)v; return this; }
        public Packet Bool(bool v) { return U8(v ? 1 : 0); }
        public Packet U16(int v) { Reserve(2); Data[Size] = (byte)v; Data[Size + 1] = (byte)(v >> 8); Size += 2; return this; }
        public Packet I32(int v)
        {
            Reserve(4);
            Data[Size] = (byte)v; Data[Size + 1] = (byte)(v >> 8); Data[Size + 2] = (byte)(v >> 16); Data[Size + 3] = (byte)(v >> 24);
            Size += 4; return this;
        }
        public Packet U32(uint v) { return I32((int)v); }
        public Packet I64(long v) { I32((int)v); return I32((int)(v >> 32)); }
        public Packet F64(double v) { return I64(BitConverter.DoubleToInt64Bits(v)); }
        public Packet Raw(byte[] b, int offset, int count) { Reserve(count); Buffer.BlockCopy(b, offset, Data, Size, count); Size += count; return this; }
        public Packet Blob(byte[] b) { I32(b.Length); return Raw(b, 0, b.Length); }
        public Packet Str(string s) { return Blob(Encoding.UTF8.GetBytes(s ?? "")); }
        /// <summary>Texto recortado a lo que admite quien lo lee, que rechaza los mas largos.</summary>
        public Packet Str(string s, int maxBytes)
        {
            while (Encoding.UTF8.GetByteCount(s) > maxBytes) s = s.Substring(0, s.Length - 1);
            return Str(s);
        }

        // --- Stream
        public override void Write(byte[] b, int offset, int count) { Raw(b, offset, count); }
        public override void WriteByte(byte value) { U8(value); }
        public override bool CanRead { get { return false; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return true; } }
        public override void Flush() { }
        public override long Length { get { return Size; } }
        public override long Position { get { return Size; } set { throw new NotSupportedException(); } }
        public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        protected override void Dispose(bool disposing)
        {
            byte[] d = Data; Data = null;
            if (d != null) Pool.Return(d);
            base.Dispose(disposing);
        }
    }

    /// <summary>Lector con limites: cualquier dato que no cabe lanza InvalidDataException en vez de leer de mas.</summary>
    public sealed class Reader
    {
        public readonly byte[] Data;
        public int Pos;
        public readonly int End;

        public Reader(byte[] data, int start, int end) { Data = data; Pos = start; End = end; }
        public int Remaining { get { return End - Pos; } }

        void Need(int n) { if (n < 0 || End - Pos < n) throw new InvalidDataException("Mensaje incompleto"); }
        public int U8() { Need(1); return Data[Pos++]; }
        public bool Bool() { return U8() != 0; }
        public int U16() { Need(2); int v = Data[Pos] | (Data[Pos + 1] << 8); Pos += 2; return v; }
        public int I32() { Need(4); int v = Data[Pos] | (Data[Pos + 1] << 8) | (Data[Pos + 2] << 16) | (Data[Pos + 3] << 24); Pos += 4; return v; }
        public uint U32() { return (uint)I32(); }
        public long I64() { uint lo = U32(); return lo | ((long)I32() << 32); }
        public double F64() { return BitConverter.Int64BitsToDouble(I64()); }
        public byte[] Raw(int n) { Need(n); var b = new byte[n]; Buffer.BlockCopy(Data, Pos, b, 0, n); Pos += n; return b; }
        public byte[] Blob(int max) { int n = I32(); if (n < 0 || n > max) throw new InvalidDataException("Campo demasiado grande"); return Raw(n); }
        public string Str(int maxBytes) { return Encoding.UTF8.GetString(Blob(maxBytes)); }
        public MemoryStream Rest() { return new MemoryStream(Data, Pos, End - Pos, false); }
    }
}
