// Test-only live-pose prototype. Coordinates are the nearest source pixels of
// the fitted thumbnail. Its longest side is already the model side, so the
// subsequent full-thumbnail RTMO scale is 1.0, with right/bottom padding.
Texture2D<float4> Source : register(t0);
StructuredBuffer<uint> Column : register(t1);
StructuredBuffer<uint> Row : register(t2);
RWStructuredBuffer<float> Tensor : register(u0);
cbuffer Settings : register(b0) {
    uint Side;
    uint ContentWidth;
    uint ContentHeight;
    uint Reserved;
};

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= Side || id.y >= Side) return;
    precise float3 bgr = float3(114, 114, 114);
    if (id.x < ContentWidth && id.y < ContentHeight) {
        bgr = round(Source.Load(int3(Column[id.x], Row[id.y], 0)).bgr * 255.0f);
    }
    uint offset = id.y * Side + id.x, plane = Side * Side;
    Tensor[offset] = bgr.x;
    Tensor[plane + offset] = bgr.y;
    Tensor[2 * plane + offset] = bgr.z;
}
