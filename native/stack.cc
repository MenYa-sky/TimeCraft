// Dedicated hardware device owned by the Rust stack worker. No UI handles.
#define NOMINMAX
#include <windows.h>
#include <wrl/client.h>
#include <d3d11.h>
#include <dxgi1_4.h>
#include <d3dcompiler.h>
#include <algorithm>
#include <cmath>
#include <memory>
#include <vector>
#include <cstdint>
#include <cstring>
#include "stack.inc"

namespace {
using Microsoft::WRL::ComPtr;
struct Warp { float matrix[8]; UINT w,h,sky,ground; float curve[24]; };
static_assert(sizeof(Warp)==144);
struct Constants { Warp warp; UINT firstRow,sourceOffset,useMask,pad; };
static_assert(sizeof(Constants)==160);
#define OK(expr) do {if(FAILED(expr))return false;}while(false)
struct Input {
    ComPtr<ID3D11Buffer> buffer;
    ComPtr<ID3D11ShaderResourceView> view;
    UINT key=0;
};
struct Stack {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<ID3D11ComputeShader> compute;
    ComPtr<ID3D11Buffer> mask,sums,params,staging[2],upload[3];
    ComPtr<ID3D11ShaderResourceView> boundary;
    ComPtr<ID3D11UnorderedAccessView> output;
    Input source,exclusion;
    std::vector<Input> ring,recent;
    UINT width,height,terrain,offset=0,nextUpload=0;
    static constexpr UINT rows=256;
    bool transfer(ID3D11Buffer* dest,UINT first,UINT length,const float* src) {
        if(!upload[0]){
            D3D11_BOX range{first,0,0,first+length,1,1};
            ctx->UpdateSubresource(dest,0,first?&range:nullptr,src,0,0);
            return true;
        }
        const UINT band=width*12*rows;
        for(UINT start=0;start<length;start+=band) {
            auto* buf=upload[nextUpload++%3].Get();
            const UINT size=std::min(band,length-start);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            OK(ctx->Map(buf,0,D3D11_MAP_WRITE,0,&mapped));
            std::memcpy(mapped.pData,src+start/sizeof(float),size);
            ctx->Unmap(buf,0);
            D3D11_BOX range{0,0,0,size,1,1};
            ctx->CopySubresourceRegion(dest,0,first+start,0,0,buf,0,&range);
        }
        return true;
    }
    bool allocate(Input& input,UINT pixels) {
        D3D11_BUFFER_DESC d{};
        d.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
        d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        d.ByteWidth=pixels*12; d.StructureByteStride=12;
        OK(device->CreateBuffer(&d,nullptr,&input.buffer));
        OK(device->CreateShaderResourceView(input.buffer.Get(),nullptr,&input.view));
        return true;
    }
    uint64_t available() {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIAdapter3> modern;
        OK(device.As(&dxgi));
        OK(dxgi->GetAdapter(&adapter));
        OK(adapter.As(&modern));
        DXGI_QUERY_VIDEO_MEMORY_INFO info{};
        OK(modern->QueryVideoMemoryInfo(0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&info));
        // Some drivers report allocations only after their first dispatch.
        // Count every buffer even when it hasn't been made resident yet.
        const uint64_t pixels=uint64_t(width)*height;
        const uint64_t minimum=pixels*28+(pixels-offset)*12*ring.size()+pixels*12*recent.size();
        const uint64_t busy=std::max<uint64_t>(info.CurrentUsage,minimum)+1500000000ULL;
        DXGI_ADAPTER_DESC desc{};
        OK(adapter->GetDesc(&desc));
        // DXGI's process budget can be nearly the whole board. Also leave
        // headroom for the encoder, the preview and other desktop processes.
        const uint64_t cap=desc.DedicatedVideoMemory*5ull/8;
        if(cap<=minimum||info.Budget<=busy)return 0;
        return std::min<uint64_t>(cap-minimum,info.Budget-busy);
    }
    // Either a complete small proxy window or just the lower rows of
    // exposures that have permanently left the moving sky window.
    bool reserve(UINT count,bool bottom) {
        if(!count||count>31||!ring.empty())return false;
        const UINT skip=bottom?terrain*width:0;
        const UINT pixels=width*height-skip;
        const uint64_t bytes=uint64_t(pixels)*12*count;
        if(!pixels||bytes>2500000000ULL)return false;
        if(bytes>available())return false;
        std::vector<Input> pool(count);
        for(auto& slot:pool)if(!allocate(slot,pixels))return false;
        ring.swap(pool);
        offset=skip;
        return true;
    }
    UINT reserveRecent(UINT limit) {
        if(!limit||limit>15||!recent.empty())return 0;
        const UINT n=UINT(std::min<uint64_t>(limit,available()/(uint64_t(width)*height*12)));
        std::vector<Input> pool(n);
        for(auto& slot:pool)if(!allocate(slot,width*height))return 0;
        recent.swap(pool);
        return n;
    }
    Input* find(UINT key) {
        if(!key||recent.empty())return nullptr;
        auto& item=recent[key%recent.size()];
        return item.key==key?&item:nullptr;
    }
    bool pin(UINT key,const float* data) {
        if(!key||!data||recent.empty())return false;
        auto& item=recent[key%recent.size()];
        if(!transfer(item.buffer.Get(),0,width*height*12,data))return false;
        item.key=key;
        return SUCCEEDED(device->GetDeviceRemovedReason());
    }
    bool store(UINT key,const float* data) {
        if(!key||ring.empty())return false;
        auto& input=ring[key%ring.size()];
        if(input.key!=key) {
            if(data) {
                if(!transfer(input.buffer.Get(),0,(width*height-offset)*12,data+3*offset))return false;
            } else {
                // The exposure just left the sky window. Retain only the
                // ground rows on the same device, at their original precision.
                auto* whole=find(key);
                if(!whole)return false;
                D3D11_BOX box{offset*12,0,0,width*height*12,1,1};
                ctx->CopySubresourceRegion(input.buffer.Get(),0,0,0,0,whole->buffer.Get(),0,&box);
            }
            input.key=key;
        }
        return SUCCEEDED(device->GetDeviceRemovedReason());
    }
    bool start(UINT w,UINT h,const float* line) {
        width=w;height=h;
        terrain=h;
        for(UINT i=0;i<w;i++){
            if(!(line[i]>=0&&line[i]<=h))return false;
            terrain=std::min(terrain,UINT(std::ceil(line[i])));
        }
        D3D_FEATURE_LEVEL level=D3D_FEATURE_LEVEL_11_0;
        OK(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&level,1,D3D11_SDK_VERSION,&device,nullptr,&ctx));
        ComPtr<ID3DBlob> code,errors;
        OK(D3DCompile(shader,sizeof(shader)-1,nullptr,nullptr,nullptr,"main","cs_5_0",
           D3DCOMPILE_ENABLE_STRICTNESS|D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&code,&errors));
        OK(device->CreateComputeShader(code->GetBufferPointer(),code->GetBufferSize(),nullptr,&compute));
        D3D11_BUFFER_DESC d{};
        d.ByteWidth=sizeof(Constants);
        d.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        OK(device->CreateBuffer(&d,nullptr,&params));
        d.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
        d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        if(!allocate(source,w*h))return false;
        d.ByteWidth=w*4;d.StructureByteStride=4;
        D3D11_SUBRESOURCE_DATA data{line,0,0};
        OK(device->CreateBuffer(&d,&data,&mask));
        OK(device->CreateShaderResourceView(mask.Get(),nullptr,&boundary));
        d.BindFlags=D3D11_BIND_UNORDERED_ACCESS;
        d.ByteWidth=w*h*16;d.StructureByteStride=16;
        OK(device->CreateBuffer(&d,nullptr,&sums));
        OK(device->CreateUnorderedAccessView(sums.Get(),nullptr,&output));
        d={};
        d.ByteWidth=w*16*rows;d.Usage=D3D11_USAGE_STAGING;d.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        for(auto& buffer:staging) { OK(device->CreateBuffer(&d,nullptr,&buffer)); }
        if(w*h>16000000){
            d.ByteWidth=w*12*rows;d.CPUAccessFlags=D3D11_CPU_ACCESS_WRITE;
            for(auto& buffer:upload){ OK(device->CreateBuffer(&d,nullptr,&buffer)); }
        }
        return reset();
    }
    bool reset() {
        const UINT zero[4]={};
        ctx->ClearUnorderedAccessViewUint(output.Get(),zero);
        ctx->CSSetShader(compute.Get(),nullptr,0);
        ctx->CSSetConstantBuffers(0,1,params.GetAddressOf());
        ctx->CSSetUnorderedAccessViews(0,1,output.GetAddressOf(),nullptr);
        return SUCCEEDED(device->GetDeviceRemovedReason());
    }
    bool add(const float* src,const Warp& warp,UINT key=0,const UINT* bits=nullptr) {
        if(warp.w!=width||warp.h!=height)return false;
        const UINT top=warp.sky?0:terrain;
        if(top==height)return true;
        auto* input=&source;
        UINT skip=0;
        if(key&&!src&&find(key)) {
            input=find(key);
        } else if(key) {
            if(ring.empty()||(warp.sky&&offset))return false;
            if(src&&!store(key,src))return false;
            input=&ring[key%ring.size()];
            if(input->key!=key)return false;
            skip=offset;
        } else {
            if(!src)return false;
            // A ground-only tap cannot read any sample above the ridge.
            if(!transfer(source.buffer.Get(),top*width*12,(height-top)*width*12,src+3*top*width))return false;
        }
        if(bits){
            if(!exclusion.view){
                D3D11_BUFFER_DESC d{};
                d.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
                d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
                d.ByteWidth=((width*height+31)/32)*4; d.StructureByteStride=4;
                OK(device->CreateBuffer(&d,nullptr,&exclusion.buffer));
                OK(device->CreateShaderResourceView(exclusion.buffer.Get(),nullptr,&exclusion.view));
            }
            ctx->UpdateSubresource(exclusion.buffer.Get(),0,nullptr,bits,0,0);
        }
        Constants constants{warp,top,skip,bits?1u:0u,0};
        ctx->UpdateSubresource(params.Get(),0,nullptr,&constants,0,0);
        ID3D11ShaderResourceView* views[]={input->view.Get(),boundary.Get(),bits?exclusion.view.Get():nullptr};
        ctx->CSSetShaderResources(0,3,views);
        ctx->Dispatch((width+15)/16,(height-top+15)/16,1);
        ID3D11ShaderResourceView* empty[3]={};
        ctx->CSSetShaderResources(0,3,empty);
        return SUCCEEDED(device->GetDeviceRemovedReason());
    }
    bool read(float* dest) {
        ctx->ClearState();
        // Queue the next readback before waiting for the current band.
        auto queue=[&](UINT y) {
            const UINT end=std::min(y+rows,height);
            D3D11_BOX box{y*width*16,0,0,end*width*16,1,1};
            ctx->CopySubresourceRegion(staging[y/rows%2].Get(),0,0,0,0,sums.Get(),0,&box);
        };
        queue(0);
        for(UINT y=0;y<height;y+=rows){
            if(y+rows<height)queue(y+rows);
            auto* band=staging[y/rows%2].Get();
            D3D11_MAPPED_SUBRESOURCE map{};
            OK(ctx->Map(band,0,D3D11_MAP_READ,0,&map));
            std::memcpy(dest+y*width*4,map.pData,std::min(rows,height-y)*width*16);
            ctx->Unmap(band,0);
        }
        return SUCCEEDED(device->GetDeviceRemovedReason());
    }
};
}
#define API extern "C" __declspec(dllexport)
API Stack* tc_stack_create(UINT w,UINT h,const float* line) noexcept {
    try {
        auto s=std::make_unique<Stack>();
        if(!line||!w||!h||uint64_t(w)*h>64000000||!s->start(w,h,line))return nullptr;
        return s.release();
    }catch(...){return nullptr;}
}
API int tc_stack_add_v6(Stack* s,const float* src,const Warp* warp) noexcept {
    if(!s||!src||!warp)return false;
    Warp unweighted=*warp;
    unweighted.sky=unweighted.sky!=0;
    unweighted.ground=unweighted.ground!=0;
    return s->add(src,unweighted);
}
API int tc_stack_add_v7(Stack* s,const float* src,const Warp* warp) noexcept {
    if(!s||!src||!warp||warp->sky>193)return false;
    Warp adaptive=*warp;
    adaptive.ground=adaptive.ground?2:0;
    return s->add(src,adaptive);
}
API int tc_stack_read(Stack* s,float* dest) noexcept {return s&&dest&&s->read(dest);}
API int tc_stack_reset_v78(Stack* s) noexcept {return s&&s->reset();}
API int tc_stack_reserve_v78(Stack* s,UINT count,int bottom) noexcept {
    try { return s&&s->reserve(count,bottom!=0); } catch(...) {return 0;}
}
API int tc_stack_keep_v78(Stack* s,UINT key,const float* src) noexcept {return s&&s->store(key,src);}
API UINT tc_stack_recent_v78(Stack* s,UINT limit) noexcept {
    try{return s?s->reserveRecent(limit):0;}catch(...){return 0;}
}
API int tc_stack_pin_v78(Stack* s,UINT key,const float* src) noexcept {return s&&s->pin(key,src);}
API int tc_stack_cached_v78(Stack* s,UINT key,const float* src,const Warp* warp) noexcept {
    if(!s||!key||!warp||warp->sky>193)return false;
    Warp adaptive=*warp;
    adaptive.ground=adaptive.ground?2:0;
    return s->add(src,adaptive,key);
}
API int tc_stack_masked_v78(Stack* s,UINT key,const float* src,const Warp* warp,const UINT* bits,UINT words) noexcept {
    if(!s||!bits||!warp||!warp->sky||warp->sky>193||words!=(s->width*s->height+31)/32)return false;
    Warp adaptive=*warp;
    adaptive.ground=adaptive.ground?2:0;
    return s->add(src,adaptive,key,bits);
}
API void tc_stack_free(Stack* s) noexcept {delete s;}
