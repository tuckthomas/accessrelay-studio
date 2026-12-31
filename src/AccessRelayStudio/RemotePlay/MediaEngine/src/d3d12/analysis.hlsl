// BT.709 limited-range NV12. Each invocation owns exactly one packed mask word.
Texture2D<float> Y : register(t0);
Texture2D<float2> UV : register(t1);
RWBuffer<uint> Result : register(u0);
cbuffer Rules : register(b0) {
    uint Width, Height, Classify, Reserved;
    float Hue, Tolerance, Peak, Chroma;
    float FloorValue, NeutralLimit, RedFloor, RedBlue;
    float GreenBlue, RedGreenMin, RedGreenMax, Pad;
};

[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    uint x = id.x * 8, y = id.y;
    if (x >= Width || y >= Height) return;
    uint mask = 0;
    [unroll] for (uint i = 0; i < 8; i++) {
        if (x + i >= Width) break;
        float l = 1.16438356f * (Y.Load(int3(x+i, y, 0))*255.0f - 16.0f);
        float2 uv = UV.Load(int3((x+i)>>1, y>>1, 0))*255.0f - 128.0f;
        float r = clamp(round(l + 1.79274107f*uv.y), 0.0f, 255.0f);
        float g = clamp(round(l - 0.21324861f*uv.x - 0.53290933f*uv.y), 0.0f, 255.0f);
        float b = clamp(round(l + 2.11240179f*uv.x), 0.0f, 255.0f);
        Result[y*Width+x+i] = 0xff000000u | ((uint)r<<16) | ((uint)g<<8) | (uint)b;
        if (Classify != 0) {
            float hi = max(max(r,g),b), lo = min(min(r,g),b), d = hi - lo;
            uint match = (lo >= FloorValue && d < NeutralLimit) ? 2 : 0;
            if (r >= RedFloor && r-b >= RedBlue && g-b >= GreenBlue && r-g >= RedGreenMin && r-g <= RedGreenMax) match |= 4;
            if (hi >= Peak && d >= Chroma && d > 0) {
                float angle = hi == r ? 60*(g-b)/d : hi == g ? 120+60*(b-r)/d : 240+60*(r-g)/d;
                float dist = abs((angle < 0 ? angle + 360 : angle) - Hue);
                dist = min(dist, 360 - dist);
                match |= abs(dist - Tolerance) < 0.001 ? 8 : (dist < Tolerance ? 1 : 0);
            }
            mask |= match << (4*i);
        }
    }
    if (Classify != 0) Result[Width*Height + id.x + y*((Width+7)/8)] = mask;
}
