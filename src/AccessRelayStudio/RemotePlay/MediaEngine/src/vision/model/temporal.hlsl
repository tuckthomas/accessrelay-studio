struct AxisSample { uint first; uint second; float fraction; uint padding; };
Texture2D<float4> Source : register(t0);
StructuredBuffer<AxisSample> Horizontal : register(t1);
StructuredBuffer<AxisSample> Vertical : register(t2);
StructuredBuffer<float> Previous : register(t3);
RWStructuredBuffer<float> Output : register(u0);
RWStructuredBuffer<uint> Flags : register(u1);
cbuffer Settings : register(b0) {
    uint Width; uint Height; uint SourceWidth; uint SourceHeight;
    uint HasPrevious; uint Pad0; uint Pad1; uint Pad2;
    float4 Mean; float4 StandardDeviation;
};
float3 Bytes(uint x, uint y) { return round(Source.Load(int3(x, y, 0)).rgb * 255.0f); }
uint2 HashByte(uint2 hash, uint value) {
    hash.x ^= value;
    // Split the small multiplier into 16-bit limbs: FXC/SM5 has no GLSL
    // umulExtended intrinsic, and each intermediate fits in a uint.
    uint lowWord = (hash.x & 65535u) * 435u;
    uint highWord = (hash.x >> 16u) * 435u + (lowWord >> 16u);
    uint low = (highWord << 16u) | (lowWord & 65535u), high = highWord >> 16u;
    hash.y = hash.y * 435u + hash.x * 256u + high;
    hash.x = low;
    return hash;
}
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= Width || id.y >= Height) return;
    AxisSample sx = Horizontal[id.x], sy = Vertical[id.y];
    precise float3 p00 = Bytes(sx.first, sy.first), p10 = Bytes(sx.second, sy.first);
    precise float3 p01 = Bytes(sx.first, sy.second), p11 = Bytes(sx.second, sy.second);
    precise float3 first = p00 + (p10 - p00) * sx.fraction;
    precise float3 second = p01 + (p11 - p01) * sx.fraction;
    precise float3 unit = (first + (second - first) * sy.fraction) / 255.0f;
    precise float3 rgb = (unit - Mean.rgb) / StandardDeviation.rgb;
    if (!all(isfinite(rgb))) { uint ignored; InterlockedOr(Flags[3], 1u, ignored); }
    uint offset = id.y * Width + id.x, plane = Width * Height;
    Output[offset] = rgb.r; Output[plane + offset] = rgb.g; Output[2 * plane + offset] = rgb.b;
    if (!HasPrevious || rgb.r != Previous[offset] || rgb.g != Previous[plane + offset] || rgb.b != Previous[2 * plane + offset]) {
        uint ignored; InterlockedOr(Flags[0], 1u, ignored);
    }
    // Same sparse full-window FNV hint as the CPU source. Selected-player freeze
    // comparison above remains exact and independent of animated outside overlays.
    if (id.x == 0 && id.y == 0) {
        uint2 hash = uint2(0x84222325u, 0xcbf29ce4u);
        for (uint y = 0; y < SourceHeight; y += max(1u, SourceHeight / 36u)) {
            for (uint x = 0; x < SourceWidth; x += max(1u, SourceWidth / 64u)) {
                uint3 pixel = (uint3)Bytes(x, y);
                hash = HashByte(hash, pixel.b); hash = HashByte(hash, pixel.g); hash = HashByte(hash, pixel.r);
            }
        }
        Flags[1] = hash.x; Flags[2] = hash.y;
    }
}
