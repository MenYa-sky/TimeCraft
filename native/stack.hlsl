// Reference pixel -> source pixel. Separate fixed and moving samples
// share one accumulator because their destination masks are disjoint.
StructuredBuffer<float3> source : register(t0);
StructuredBuffer<float> ridge : register(t1);
StructuredBuffer<uint> excluded : register(t2);
RWStructuredBuffer<float4> sums : register(u0);
cbuffer Warp : register(b0) {
    float4 p, q;
    uint width, height, sky, ground;
    float4 cx0,cx1,cx2,cy0,cy1,cy2;
    uint firstRow, sourceOffset, useMask;
};
bool masked(uint i) { return (excluded[i>>5] & (1u<<(i&31)))!=0; }
float offsetAt(float a,float b,float4 r,float4 s,float4 t) {
    return r.x+a*(r.y+a*(r.w+a*s.z+b*s.w)+b*(s.x+b*t.x))+b*(r.z+b*(s.y+b*t.y));
}
[numthreads(16,16,1)]
void main(uint3 tid : SV_DispatchThreadID) {
    uint x=tid.x, y=tid.y+firstRow;
    if (x>=width || y>=height) return;
    uint dst=y*width+x;
    float3 rgb;
    float weight=1.0, coverage=1.0;
    if (y>=ridge[x]) {
        if (!ground) return;
        rgb=source[dst-sourceOffset];
        if (ground==2) {
            // Match the temporal peak stored in the fractional CPU coverage.
            const float4 previous=sums[dst];
            const float count=floor(previous.w);
            float peak=0.0;
            if (count>0.0) {
                const float3 mean=previous.xyz/count;
                const float3 difference=abs(rgb-mean)/sqrt(max(max(rgb,mean),0.001));
                const float largest=min(max(max(difference.x,difference.y),difference.z),0.9375);
                const float quantized=floor(largest*1024.0+0.5)/1024.0;
                peak=max(previous.w-count,quantized);
            }
            sums[dst]=float4(previous.xyz+rgb,count+1.0+peak);
            return;
        }
    } else {
        if (!sky) return;
        // Match the quantized weight and integer tap count in stack/quality.rs.
        float deficit=sky-1;
        weight-=deficit/256.0;
        coverage+=deficit/8192.0;
        // Evaluate small offsets, not absolute positions near 8000 px.
        precise float dz=x*q.z+y*q.w;
        precise float u=(x*(p.x-1)+y*p.y+p.z-x*dz)/(1+dz);
        precise float v=(x*p.w+y*(q.x-1)+q.y-y*dz)/(1+dz);
        precise float ax=(2.0*x+1.0)/width-1.0, ay=(2.0*y+1.0)/height-1.0;
        u+=offsetAt(ax,ay,cx0,cx1,cx2);
        v+=offsetAt(ax,ay,cy0,cy1,cy2);
        int sx=int(x)+int(floor(u)), sy=int(y)+int(floor(v));
        if (sx<0 || sy<0 || sx>=int(width)-1 || sy>=int(height)-1) return;
        uint a=sx, b=sy;
        if (b+1>=min(ridge[a],ridge[a+1])) return;
        uint i=b*width+a;
        // Match the CPU predicate at every nonzero bilinear tap. A track
        // in an adjacent pixel cannot mask an exact integer sample.
        [branch] if (useMask) {
            if (masked(i) || (frac(u)>0 && masked(i+1)) ||
                (frac(v)>0 && masked(i+width)) ||
                (frac(u)>0 && frac(v)>0 && masked(i+width+1))) return;
        }
        rgb=lerp(lerp(source[i],source[i+1],frac(u)),
                 lerp(source[i+width],source[i+width+1],frac(u)),frac(v));
    }
    if (weight==1.0) {
        sums[dst]=sums[dst]+float4(rgb,1.0);
    } else {
        sums[dst]=sums[dst]+float4(weight*rgb,coverage);
    }
}
