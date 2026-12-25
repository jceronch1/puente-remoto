// Shaders de Puente. Se compilan al arrancar con el compilador incluido en Windows.
// Color: BT.709 de rango limitado en los dos extremos, para que lo que se ve sea lo que hay.

cbuffer Params : register(b0)
{
    float4 p0;
    float4 p1;
};

Texture2D<float4> texA : register(t0);
Texture2D<float4> texB : register(t1);
Texture2D<float>  texY : register(t0);
Texture2D<float2> texUV : register(t1);
Texture2D<uint>   texMask : register(t2);
SamplerState linearClamp : register(s0);

struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VsOut VsFull(uint id : SV_VertexID)
{
    VsOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

// --- Pantalla girada -> imagen derecha. p0.x = giro (2, 3, 4), p0.yz = tamano de la textura de origen.
float4 PsRotate(VsOut i) : SV_Target
{
    int2 d = int2(i.pos.xy);
    int2 s = int2(p0.yz);
    int2 c = d;
    if (p0.x == 2) c = int2(d.y, s.y - 1 - d.x);
    else if (p0.x == 3) c = s - 1 - d;
    else if (p0.x == 4) c = int2(s.x - 1 - d.y, d.x);
    return float4(texA.Load(int3(c, 0)).rgb, 1);
}

// --- Que baldosas han cambiado entre dos imagenes (1 bit por baldosa). p0.x = baldosas por fila, p0.yz = tamano.
RWByteAddressBuffer changed : register(u0);
[numthreads(16, 16, 1)]
void CsDiff(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)p0.y || id.y >= (uint)p0.z) return;
    float3 d = abs(texA.Load(int3(id.xy, 0)).rgb - texB.Load(int3(id.xy, 0)).rgb);
    if (d.r + d.g + d.b > 0)
    {
        uint t = (id.y >> 6) * (uint)p0.x + (id.x >> 6);
        uint prev;
        changed.InterlockedOr((t >> 5) * 4, 1u << (t & 31), prev);
    }
}

// --- BGRA -> luma y croma (4:2:0, croma centrada). p0.xy = 1 / tamano de salida del plano.
float PsLuma(VsOut i) : SV_Target
{
    float3 c = texA.Sample(linearClamp, i.pos.xy * p0.xy).rgb;
    return dot(c, float3(0.2126, 0.7152, 0.0722)) * (219.0 / 255.0) + 16.0 / 255.0;
}

float2 PsChroma(VsOut i) : SV_Target
{
    float3 c = texA.Sample(linearClamp, i.pos.xy * p0.xy).rgb;
    float y = dot(c, float3(0.2126, 0.7152, 0.0722));
    return float2((c.b - y) / 1.8556, (c.r - y) / 1.5748) * (224.0 / 255.0) + 128.0 / 255.0;
}

// --- Video decodificado -> BGRA, solo en las baldosas marcadas; las demas conservan su imagen exacta.
// p0.xy = 1 / tamano del escritorio, p0.zw = parte util de la textura Y, p1.xy = parte util de la UV, p1.zw = medio texel de UV.
float4 PsVideo(VsOut i) : SV_Target
{
    int2 d = int2(i.pos.xy);
    if (texMask.Load(int3(d >> 6, 0)) == 0) discard;
    float2 uv = i.pos.xy * p0.xy;
    float y = (texY.Sample(linearClamp, uv * p0.zw) - 16.0 / 255.0) * (255.0 / 219.0);
    float2 c = (texUV.Sample(linearClamp, min(uv * p1.xy, p1.xy - p1.zw)) - 128.0 / 255.0) * (255.0 / 224.0);
    float r = y + 1.5748 * c.y;
    float b = y + 1.8556 * c.x;
    float g = (y - 0.2126 * r - 0.0722 * b) / 0.7152;
    return float4(saturate(float3(r, g, b)), 1);
}

// --- Dibujo en ventana: 1:1 o reescalado separable (Catmull-Rom con soporte ampliado al reducir).
float4 PsCopy(VsOut i) : SV_Target
{
    return float4(texA.Load(int3(int2(i.pos.xy) - int2(p0.xy) + int2(p0.zw), 0)).rgb, 1);
}

float Kernel(float x)
{
    x = abs(x);
    if (x < 1) return (1.5 * x - 2.5) * x * x + 1;
    if (x < 2) return ((-0.5 * x + 2.5) * x - 4) * x + 2;
    return 0;
}

// p0.x = destino inicial, p0.y = paso (origen / destino), p0.z = tamano del origen, p0.w = 1 vertical, 0 horizontal; p1.x = origen inicial, p1.y = desplazamiento en el otro eje
float4 PsScale(VsOut i) : SV_Target
{
    bool vertical = p0.w > 0.5;
    int2 d = int2(i.pos.xy);
    float pos = vertical ? i.pos.y : i.pos.x;
    float c = (pos - p0.x) * p0.y - 0.5 + p1.x;
    float s = clamp(p0.y, 1.0, 8.0);
    int first = (int)ceil(c - 2 * s), last = (int)floor(c + 2 * s);
    float3 sum = 0;
    float weight = 0;
    [loop] for (int k = first; k <= last; k++)
    {
        float w = Kernel((k - c) / s);
        int q = clamp(k, 0, (int)p0.z - 1);
        sum += texA.Load(int3(vertical ? int2(d.x + (int)p1.y, q) : int2(q, d.y + (int)p1.y), 0)).rgb * w;
        weight += w;
    }
    return float4(saturate(sum / weight), 1);
}

// --- Puntero remoto sobre la imagen. p0.xy = esquina, p0.zw = 1 / tamano. Se mezcla con alfa premultiplicada.
float4 PsSprite(VsOut i) : SV_Target
{
    float4 c = texA.Sample(linearClamp, (i.pos.xy - p0.xy) * p0.zw);
    return float4(c.rgb * c.a, c.a);
}