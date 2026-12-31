// Source RGB (linear camera RGB for NEF, file samples for TIFF) -> working RGB
// -> display sRGB. The reference pass after release always belongs to rtengine.
Texture2D<float4> photo : register(t0);
Texture3D<float4> profile : register(t1);
SamplerState linearEdge : register(s0);
cbuffer Recipe : register(b0) {
    float4 rect;      // top left + size in backing pixels
    float4 gains;     // source-space white balance + linear exposure
    float4 tone;      // mean after exposure, contrast/250, split, supersample
    float4 red, green, blue; // red.a allows source values above nominal white
    float4 basisR, basisG, basisB; // source to working columns, basisR.a: matrix validated
};

float4 vertex(uint i : SV_VertexID) : SV_Position {
    return float4(i == 2 ? 3 : -1, i == 1 ? 3 : -1, 0, 1);
}

float3 encode(float3 v) {
    return min(1,lerp(12.92310*v,1.055*pow(max(0,v),1.0/2.4)-0.055,step(0.003040,v)));
}
float3 decode(float3 v) {
    return lerp(v/12.92310,pow((v+0.055)/1.055,2.4),step(0.039286,v));
}

// Two quadratic spans of the four-control-point contrast curve. Solve x(t)
// before evaluating y(t). The endpoints remain defined even at contrast +/-100.
float curve(float x) {
    float2 c = float2(tone.y,-tone.y);
    float2 p = tone.x*(0.4+c);
    float2 q = tone.x+(1-tone.x)*(0.6-c);
    float2 mid = (p+q)*0.5;
    float2 a = x<mid.x ? float2(0,0) : mid;
    float2 b = x<mid.x ? p : q;
    float2 d = x<mid.x ? mid : float2(1,1);
    float s=b.x-a.x;
    float t=saturate((x-a.x)/max(1e-9,s+sqrt(max(0,s*s+(d.x-2*b.x+a.x)*(x-a.x)))));
    return lerp(lerp(a.y,b.y,t),lerp(b.y,d.y,t),t);
}

// Fit three adjacent nodes of each independent transfer curve. Retain
// the measured black endpoint and the shallow slope near black.
float3 axisValue(int3 axis,float value) {
    float x=saturate(value)*32;
    int i=clamp(int(x+0.5),1,31);
    float t=x-i;
    float3 l=profile.Load(int4(axis*(i-1),0)).rgb;
    float3 m=profile.Load(int4(axis*i,0)).rgb;
    float3 h=profile.Load(int4(axis*(i+1),0)).rgb;
    return m+0.5*t*((h-l)+t*(l+h-2*m));
}

// Point samples only. Preserve signed values on the linear matrix path
// unless the camera's current RT pipeline explicitly clips before conversion.
float3 grade(int2 coord) {
    float3 inputRGB=photo.Load(int3(coord,0)).rgb*gains.rgb;
    if(red.a==0)inputRGB=saturate(inputRGB);
    float3 working;
    if(basisR.a>0) {
        working=inputRGB.r*basisR.rgb+inputRGB.g*basisG.rgb+inputRGB.b*basisB.rgb;
    } else {
        float head=max(1,max(inputRGB.r,max(inputRGB.g,inputRGB.b)));
        float3 u=saturate(inputRGB/head);
        if(basisR.a<0)
            working=(axisValue(int3(1,0,0),u.r)+axisValue(int3(0,1,0),u.g)+axisValue(int3(0,0,1),u.b))*head;
        else
            working=profile.SampleLevel(linearEdge,(u*32+0.5)/33,0).rgb*head;
    }
    float3 v=max(0,working*gains.a);
    float high=max(v.r,max(v.g,v.b)), low=min(v.r,min(v.g,v.b));
    if(high>1) v=low>=1 ? float3(1,1,1) : low+(v-low)*((1-low)/max(1e-9,high-low));
    if(tone.y!=0) {
        float3 e=encode(v);
        v=decode(float3(curve(e.r),curve(e.g),curve(e.b)));
    }
    float3 rgb=encode(saturate(float3(dot(red.rgb,v),dot(green.rgb,v),dot(blue.rgb,v))));
    // Match rtengine's truncation to u16 followed by uint16ToUint8Rounded.
    uint3 q=(uint3)(rgb*65535)+128u;
    return (float3)((q-(q>>8))>>8)/255.0;
}

float4 pixel(float4 pos : SV_Position) : SV_Target {
    float2 local=pos.xy-rect.xy;
    if(pos.x<tone.z || any(local<0) || any(local>=rect.zw))return 0;
    return float4(grade(int2(local)),1);
}

// Logical image grid: reproduce bridge.cc display() at 8-bit precision,
// including both half-pixel offsets and fixed-point interpolation weights.
float4 toPreview(float4 pos : SV_Position) : SV_Target {
    uint width,height;
    photo.GetDimensions(width,height);
    int2 size=int2(width,height);
    int2 outSize=int2(rect.zw);
    int2 numer=(2*int2(pos.xy)+1)*size-outSize;
    int2 base=max(numer,0)/(outSize*2);
    int2 next=min(base+1,size-1);
    int2 f=((max(numer,0)-base*outSize*2)*128+outSize/2)/outSize;
    int3 a=int3(photo.Load(int3(base,0)).rgb*255+0.5);
    int3 b=int3(photo.Load(int3(next.x,base.y,0)).rgb*255+0.5);
    int3 c=int3(photo.Load(int3(base.x,next.y,0)).rgb*255+0.5);
    int3 d=int3(photo.Load(int3(next,0)).rgb*255+0.5);
    int3 top=a*(256-f.x)+b*f.x, bottom=c*(256-f.x)+d*f.x;
    return float4(((top*(256-f.y)+bottom*f.y+32768)>>16)/255.0,1);
}

// Both live and exact frames use this same final pass, including at 1:1.
// Keep small point sources sharp with a four-sample reconstruction at fit.
float4 resample(float4 pos : SV_Position) : SV_Target {
    float2 uv=(pos.xy-rect.xy)/rect.zw;
    if(pos.x<tone.z || any(uv<0) || any(uv>=1)) return 0;
    if(tone.w<0)return photo.Load(int3(int2(pos.xy-rect.xy),0));
    if(tone.w<=1.2)return photo.SampleLevel(linearEdge,uv,0);
    float2 delta=(0.25/rect.zw)*saturate((tone.w-1.2)*1.25);
    float lod=max(0,log2(tone.w*0.5));
    return (photo.SampleLevel(linearEdge,uv-delta,lod)+photo.SampleLevel(linearEdge,uv+delta,lod)+
            photo.SampleLevel(linearEdge,uv+float2(delta.x,-delta.y),lod)+
            photo.SampleLevel(linearEdge,uv+float2(-delta.x,delta.y),lod))*0.25;
}
