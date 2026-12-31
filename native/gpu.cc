// UI-thread, hardware-only Direct3D 11 path for WinUI 3. No device context
// crosses into the process that opened the photograph.
#define NOMINMAX
#include <windows.h>
#include <wrl/client.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <d3dcompiler.h>
#include <algorithm>
#include <cmath>
#include <memory>
#include <cstring>
#include <immintrin.h>
#include "preview.h"
#include "grade.inc"

// External linkage is essential. The implementation lives in WinUI. With
// internal linkage GCC may devirtualize SetSwapChain to a pure virtual call.
struct ISwapChainPanelNative: IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetSwapChain(IDXGISwapChain*)=0;
};
namespace {
using Microsoft::WRL::ComPtr;
using tc::Vec;
// ISwapChainPanelNative from Windows App SDK microsoft.ui.xaml.media.dxinterop.h
constexpr IID panelId={0x63aad0b8,0x7c24,0x40ff,{0x85,0xa8,0x64,0x0d,0x94,0x4c,0xc3,0x25}};
constexpr auto format=DXGI_FORMAT_B8G8R8A8_UNORM;
struct Params { Vec rect, gains, tone, screen[3], basis[3]; };
static_assert(sizeof(Params)==144);
#define TRY(call) do { HRESULT hr_=(call); if(FAILED(hr_))return hr_; } while(0)

// A settled frame is already display-referred BGRA. It never passes
// through the RAW shader. These targets share only the final view transform.
struct Plane {
    UINT w=0,h=0;
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11ShaderResourceView> view;
    bool mips=false;
    void reset() {view.Reset();target.Reset();texture.Reset();w=h=0;mips=false;}
    HRESULT ensure(ID3D11Device* device,UINT width,UINT height,bool levels=true) {
        if(texture && w==width && h==height)return S_OK;
        reset();
        D3D11_TEXTURE2D_DESC t{};
        t.Width=width;t.Height=height;t.MipLevels=levels?0:1;
        t.ArraySize=t.SampleDesc.Count=1;t.Format=format;
        t.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
        if(levels)t.MiscFlags=D3D11_RESOURCE_MISC_GENERATE_MIPS;
        TRY(device->CreateTexture2D(&t,nullptr,&texture));
        TRY(device->CreateRenderTargetView(texture.Get(),nullptr,&target));
        TRY(device->CreateShaderResourceView(texture.Get(),nullptr,&view));
        w=width;h=height;
        return S_OK;
    }
};

// Identify linear transforms by validating the entire input profile against
// its three primary axes. A non-linear ICC/DCP must still go through the LUT.
bool linearProfile(const tc::PreviewData& data,Vec* basis) {
    constexpr int n=tc::grid;
    const auto* p=data.profile;
    auto r=p[n-1],g=p[(n-1)*n],b=p[(n-1)*n*n];
    for(int k=0;k<n;++k)for(int j=0;j<n;++j)for(int i=0;i<n;++i){
        auto s=p[i+n*(j+n*k)];
        auto match=[&](float value,float a,float u,float v){
            return std::abs(value-(i*a+j*u+k*v)/(n-1))<2.e-6f;
        };
        if(!match(s.r,r.r,g.r,b.r)||!match(s.g,r.g,g.g,b.g)||!match(s.b,r.b,g.b,b.b))return false;
    }
    basis[0]=r;basis[1]=g;basis[2]=b;basis[0].a=1;
    return true;
}

// Matrix/TRC profiles (such as a typical embedded sRGB profile) have
// independent nonlinear axes. Validate every grid node before using this
// property, and leave interacting ICC or DCP colors on the full 3D LUT.
bool independentAxes(const tc::PreviewData& data) {
    constexpr int n=tc::grid;
    const auto* p=data.profile;
    if(std::abs(p[0].r)+std::abs(p[0].g)+std::abs(p[0].b)>1.e-7f)return false;
    for(int k=0;k<n;++k)for(int j=0;j<n;++j)for(int i=0;i<n;++i){
        auto c=p[i+n*(j+n*k)],r=p[i],g=p[n*j],b=p[n*n*k];
        if(std::abs(c.r-r.r-g.r-b.r)>2.e-6f || std::abs(c.g-r.g-g.g-b.g)>2.e-6f ||
           std::abs(c.b-r.b-g.b-b.b)>2.e-6f)return false;
    }
    return true;
}

constexpr int rows=160, cols=256;
__attribute__((target("f16c")))
void sampleGrid(const tc::PreviewData* src,Vec* pixels){
    const auto* texels=reinterpret_cast<const uint16_t*>(src+1);
    for(int y=0;y<rows;++y)for(int x=0;x<cols;++x){
        UINT i=(2*x+1)*src->width/(2*cols),j=(2*y+1)*src->height/(2*rows);
        auto* sample=texels+4*(j*src->width+i);
        auto f=_mm_cvtph_ps(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(sample)));
        std::memcpy(pixels+y*cols+x,&f,sizeof(Vec));
    }
}

struct Renderer {
    ComPtr<ISwapChainPanelNative> panel;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<IDXGISwapChain2> chain;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps,resample,toPreview;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11ShaderResourceView> image,profile;
    Plane stage,live,exact;
    Vec basis[3]{},probes[cols*rows];
    float gamma[65536];
    bool hasGrade=false,lastExact=false;
    Params previous{};
    ComPtr<ID3D11Query> fence;
    std::unique_ptr<tc::PreviewData> data;
    UINT width=0,height=0;
    float scaleX=0,scaleY=0;
    Params last{};
    bool attached=false;

    ~Renderer(){
        if(attached)panel->SetSwapChain(nullptr);
        if(ctx)ctx->ClearState();
    }
    HRESULT open(IUnknown* control,wchar_t* name) {
        TRY(control->QueryInterface(panelId,reinterpret_cast<void**>(panel.GetAddressOf())));
        D3D_FEATURE_LEVEL levels[]={D3D_FEATURE_LEVEL_11_0};
        TRY(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels,1,D3D11_SDK_VERSION,&device,nullptr,&ctx));
        ComPtr<IDXGIDevice1> dxgi;
        TRY(device.As(&dxgi));
        TRY(dxgi->SetMaximumFrameLatency(1));
        ComPtr<IDXGIAdapter> adapter;
        TRY(dxgi->GetAdapter(&adapter));
        DXGI_ADAPTER_DESC desc{};
        TRY(adapter->GetDesc(&desc));
        std::memcpy(name,desc.Description,sizeof(desc.Description));
        ComPtr<IDXGIFactory2> factory;
        TRY(adapter->GetParent(IID_PPV_ARGS(&factory)));
        DXGI_SWAP_CHAIN_DESC1 options{};
        options.Width=options.Height=8;
        options.Format=format;
        options.SampleDesc.Count=1;
        options.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;
        options.BufferCount=2;
        options.Scaling=DXGI_SCALING_STRETCH;
        options.SwapEffect=DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        options.AlphaMode=DXGI_ALPHA_MODE_PREMULTIPLIED;
        ComPtr<IDXGISwapChain1> swap;
        TRY(factory->CreateSwapChainForComposition(device.Get(),&options,nullptr,&swap));
        TRY(swap.As(&chain));
        ComPtr<ID3DBlob> v,p;
        TRY(D3DCompile(shader,sizeof(shader)-1,nullptr,nullptr,nullptr,"vertex","vs_5_0",
            D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&v,nullptr));
        TRY(D3DCompile(shader,sizeof(shader)-1,nullptr,nullptr,nullptr,"pixel","ps_5_0",
            D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&p,nullptr));
        TRY(device->CreateVertexShader(v->GetBufferPointer(),v->GetBufferSize(),nullptr,&vs));
        TRY(device->CreatePixelShader(p->GetBufferPointer(),p->GetBufferSize(),nullptr,&ps));
        p.Reset();
        TRY(D3DCompile(shader,sizeof(shader)-1,nullptr,nullptr,nullptr,"resample","ps_5_0",
            D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&p,nullptr));
        TRY(device->CreatePixelShader(p->GetBufferPointer(),p->GetBufferSize(),nullptr,&resample));
        p.Reset();
        TRY(D3DCompile(shader,sizeof(shader)-1,nullptr,nullptr,nullptr,"toPreview","ps_5_0",
            D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&p,nullptr));
        TRY(device->CreatePixelShader(p->GetBufferPointer(),p->GetBufferSize(),nullptr,&toPreview));
        for(int i=0;i<65536;++i) {
            double v=i/65535.;
            gamma[i]=float(v<=.003040?v*12.92310:1.055*std::pow(v,1./2.4)-.055);
        }
        D3D11_BUFFER_DESC b{};
        b.ByteWidth=sizeof(Params);b.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        TRY(device->CreateBuffer(&b,nullptr,&constants));
        D3D11_SAMPLER_DESC s{};
        s.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        s.MaxLOD=D3D11_FLOAT32_MAX;
        s.AddressU=s.AddressV=s.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP;
        s.ComparisonFunc=D3D11_COMPARISON_NEVER;
        TRY(device->CreateSamplerState(&s,&sampler));
        D3D11_QUERY_DESC q{D3D11_QUERY_EVENT,0};
        TRY(device->CreateQuery(&q,&fence));
        return S_OK;
    }
    HRESULT resize(UINT w,UINT h,float sx,float sy) {
        if(!w||!h||sx<=0||sy<=0)return E_INVALIDARG;
        if(width!=w || height!=h) {
            ctx->OMSetRenderTargets(0,nullptr,nullptr);
            target.Reset();
            TRY(chain->ResizeBuffers(2,w,h,format,0));
            ComPtr<ID3D11Texture2D> buffer;
            TRY(chain->GetBuffer(0,IID_PPV_ARGS(&buffer)));
            TRY(device->CreateRenderTargetView(buffer.Get(),nullptr,&target));
            width=w;height=h;
        }
        if(sx!=scaleX || sy!=scaleY) {
            DXGI_MATRIX_3X2_F matrix{1/sx,0,0,1/sy,0,0};
            TRY(chain->SetMatrixTransform(&matrix));
            scaleX=sx;scaleY=sy;
        }
        if(!attached){
            TRY(panel->SetSwapChain(chain.Get()));
            attached=true;
        }
        return S_OK;
    }
    void clear(bool keepExact=false) {
        ID3D11ShaderResourceView* blank[2]={};
        ctx->PSSetShaderResources(0,2,blank);
        image.Reset();profile.Reset();data.reset();live.reset();stage.reset();
        if(!keepExact)exact.reset();
        hasGrade=false;
    }
    HRESULT upload(const tc::PreviewData* src,size_t bytes) {
        if(!src || bytes<sizeof(*src) || src->version!=3 || !src->width || !src->height ||
           src->width>16384 || src->height>16384 ||
           bytes!=sizeof(*src)+size_t(src->width)*src->height*8)return E_INVALIDARG;
        clear();
        data.reset(new(std::nothrow) tc::PreviewData(*src));
        if(!data)return E_OUTOFMEMORY;
        D3D11_TEXTURE2D_DESC t{};
        t.Width=src->width;t.Height=src->height;t.ArraySize=t.MipLevels=t.SampleDesc.Count=1;
        t.Usage=D3D11_USAGE_IMMUTABLE;t.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        t.Format=DXGI_FORMAT_R16G16B16A16_FLOAT;
        D3D11_SUBRESOURCE_DATA bytes2{src+1,t.Width*8,0};
        ComPtr<ID3D11Texture2D> texture;
        TRY(device->CreateTexture2D(&t,&bytes2,&texture));
        TRY(device->CreateShaderResourceView(texture.Get(),nullptr,&image));
        basis[0].a=0;
        if(!linearProfile(*data,basis) && independentAxes(*data))basis[0].a=-1;
        if(basis[0].a!=0)sampleGrid(src,probes);
        D3D11_TEXTURE3D_DESC cube{};
        cube.Width=cube.Height=cube.Depth=tc::grid;cube.MipLevels=1;
        cube.Usage=t.Usage;cube.BindFlags=t.BindFlags;cube.Format=DXGI_FORMAT_R32G32B32A32_FLOAT;
        D3D11_SUBRESOURCE_DATA bytes3{src->profile,tc::grid*16,tc::grid*tc::grid*16};
        ComPtr<ID3D11Texture3D> lut;
        TRY(device->CreateTexture3D(&cube,&bytes3,&lut));
        return device->CreateShaderResourceView(lut.Get(),nullptr,&profile);
    }
    HRESULT accept(UINT w,UINT h,const uint8_t* bgra,UINT count){
        if(!bgra||!w||!h||w>16384||h>16384||size_t(w)*h*4!=count)return E_INVALIDARG;
        if(w!=exact.w || h!=exact.h){
            live.reset();stage.reset();hasGrade=false;
        }
        TRY(exact.ensure(device.Get(),w,h));
        ctx->UpdateSubresource(exact.texture.Get(),0,nullptr,bgra,w*4,0);
        exact.mips=false;
        return S_OK;
    }
    // Match firstAnalysis and complexCurve: quantize working-space Y before
    // applying exposure and indexing the RT gamma table. Linear profiles use
    // a denser source sample. Nonlinear profiles keep the ICC lookup.
    float pivot(const Vec& g) const {
        constexpr int n=tc::grid;
        const auto& y=data->luminance;
        auto luma=[&](Vec a){return y.r*a.r+y.g*a.g+y.b*a.b;};
        auto value=[&](float v){
            if(!(v>0))return 0.f;
            int i=int(std::min(v,1.f)*65535.f);
            return gamma[std::min(65535,int(i*g.a))];
        };
        auto unit=[](float v){return std::clamp(v,0.f,1.f);};
        double sum=0;
        if(basis[0].a>0){
            Vec weights{luma(basis[0]),luma(basis[1]),luma(basis[2]),0};
            for(auto sample:probes){
                float r=sample.r*g.r,u=sample.g*g.g,b=sample.b*g.b;
                if(!data->headroom){r=unit(r);u=unit(u);b=unit(b);}
                sum+=value(r*weights.r+u*weights.g+b*weights.b);
            }
            return std::clamp(float(sum/(cols*rows)),.0001f,.9999f);
        }
        if(basis[0].a<0){
            float axes[3][n];
            for(int i=0;i<n;++i){
                axes[0][i]=luma(data->profile[i]);axes[1][i]=luma(data->profile[n*i]);axes[2][i]=luma(data->profile[n*n*i]);
            }
            auto axis=[&](int channel,float v){
                if(!std::isfinite(v))return 0.f;
                float x=unit(v)*(n-1);
                int i=std::clamp(int(x+.5f),1,n-2);
                float t=x-i,l=axes[channel][i-1],m=axes[channel][i],h=axes[channel][i+1];
                return m+.5f*t*((h-l)+t*(l+h-2*m));
            };
            for(auto s:probes){
                float r=s.r*g.r,u=s.g*g.g,b=s.b*g.b;
                float head=data->headroom?std::max({1.f,r,u,b}):1.f;
                sum+=value(head*(axis(0,r/head)+axis(1,u/head)+axis(2,b/head)));
            }
            return std::clamp(float(sum/(cols*rows)),.0001f,.9999f);
        }
        auto mix=[](float a,float b,float t){return a+(b-a)*t;};
        for(const auto& v:data->probe){
            float head=data->headroom?std::max({1.f,v.r*g.r,v.g*g.g,v.b*g.b}):1.f;
            float r=unit(v.r*g.r/head)*(n-1),green=unit(v.g*g.g/head)*(n-1),b=unit(v.b*g.b/head)*(n-1);
            if(!std::isfinite(r+green+b))continue;
            int i=std::min(n-2,int(r)),j=std::min(n-2,int(green)),k=std::min(n-2,int(b));
            auto row=[&](int p){return mix(luma(data->profile[p]),luma(data->profile[p+1]),r-i);};
            auto plane=[&](int p){return mix(row(p),row(p+n),green-j);};
            int idx=i+n*(j+n*k);
            sum+=value(mix(plane(idx),plane(idx+n*n),b-k)*head);
        }
        return std::clamp(float(sum/tc::samples),.0001f,.9999f);
    }
    HRESULT prepare(Params p,bool reference) {
        if(!exact.view)return E_INVALIDARG;
        if(reference)return S_OK;
        if(!data||!profile||!image)return E_INVALIDARG;
        if(direct(p))return S_OK;
        if(hasGrade && !std::memcmp(&p.gains,&previous.gains,sizeof(Vec)) &&
            p.tone.r==previous.tone.r && p.tone.g==previous.tone.g)return S_OK;
        hasGrade=false;
        TRY(live.ensure(device.Get(),exact.w,exact.h));
        bool resize=data->width!=exact.w || data->height!=exact.h;
        if(resize)TRY(stage.ensure(device.Get(),data->width,data->height,false));
        auto& source=resize?stage:live;
        p.rect={0,0,float(source.w),float(source.h)};
        p.tone.b=0;
        pass(source.target.Get(),source.w,source.h,p,ps.Get(),image.Get());
        if(resize){
            p.rect={0,0,float(exact.w),float(exact.h)};
            pass(live.target.Get(),exact.w,exact.h,p,toPreview.Get(),stage.view.Get());
        }
        live.mips=false;previous=p;hasGrade=true;
        return S_OK;
    }
    bool direct(const Params& p) const {
        return data && data->width==exact.w && data->height==exact.h &&
            p.rect.b==exact.w && p.rect.a==exact.h;
    }
    void paint(ID3D11RenderTargetView* output,UINT w,UINT h,Params p,bool reference) {
        if(!reference && direct(p)){
            // At native scale one source pixel maps to one physical pixel.
            // Avoid grading or allocating an entire full-sized secondary frame.
            pass(output,w,h,p,ps.Get(),image.Get());
            return;
        }
        auto& source=reference?exact:live;
        float ratio=source.w/p.rect.b;
        if(ratio>2 && !source.mips){
            ctx->GenerateMips(source.view.Get());
            source.mips=true;
        }
        p.tone.a=(p.rect.b==source.w && p.rect.a==source.h)?-1.f:ratio;
        pass(output,w,h,p,resample.Get(),source.view.Get());
    }
    void pass(ID3D11RenderTargetView* output,UINT w,UINT h,Params p,ID3D11PixelShader* shaderPass,ID3D11ShaderResourceView* src) {
        D3D11_VIEWPORT vp{0,0,float(w),float(h),0,1};
        ctx->RSSetViewports(1,&vp);
        ctx->OMSetRenderTargets(1,&output,nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vs.Get(),nullptr,0);
        ctx->PSSetShader(shaderPass,nullptr,0);
        ctx->UpdateSubresource(constants.Get(),0,nullptr,&p,0,0);
        ctx->PSSetConstantBuffers(0,1,constants.GetAddressOf());
        ctx->PSSetSamplers(0,1,sampler.GetAddressOf());
        ID3D11ShaderResourceView* views[]={src,shaderPass==ps.Get()?profile.Get():nullptr};
        ctx->PSSetShaderResources(0,2,views);
        ctx->Draw(3,0);
        ID3D11ShaderResourceView* blank[2]={};
        ctx->PSSetShaderResources(0,2,blank);
        ctx->OMSetRenderTargets(0,nullptr,nullptr);
    }
};
}

#define API extern "C" __declspec(dllexport)
API HRESULT tc_gpu_create(IUnknown* control,Renderer** result,wchar_t* name) {
    if(!control || !result || !name)return E_POINTER;
    std::unique_ptr<Renderer> instance(new(std::nothrow) Renderer);
    if(!instance)return E_OUTOFMEMORY;
    TRY(instance->open(control,name));
    *result=instance.release();
    return S_OK;
}
API void tc_gpu_destroy(Renderer* r){delete r;}
API void tc_gpu_clear(Renderer* r){if(r)r->clear();}
API HRESULT tc_gpu_upload(Renderer* r,const tc::PreviewData* src,UINT len) {
    return r?r->upload(src,len):E_POINTER;
}
API HRESULT tc_gpu_accept(Renderer* r,UINT w,UINT h,const uint8_t* bgra,UINT count) {
    return r?r->accept(w,h,bgra,count):E_POINTER;
}
API void tc_gpu_drop_base(Renderer* r){if(r)r->clear(true);}
API HRESULT tc_gpu_draw4(Renderer* r,UINT w,UINT h,float sx,float sy,
        float x,float y,float width,float height,float split,float ev,int kelvin,int contrast,int reference) {
    if(!r || (!reference && !r->data) || width<=0 || height<=0)return E_INVALIDARG;
    TRY(r->resize(w,h,sx,sy));
    Params p{};
    p.rect={x,y,width,height};p.tone.b=split;
    if(!reference) {
        int slot=kelvin?1+std::clamp((kelvin-2000+25)/50,0,200):0;
        p.gains=r->data->gains[slot];p.gains.a=std::exp2(ev);
        p.tone.r=contrast?r->pivot(p.gains):.5f;p.tone.g=contrast/250.f;
        std::copy_n(r->data->toScreen,3,p.screen);
        std::copy_n(r->basis,3,p.basis);
        p.screen[0].a=r->data->headroom?1.f:0.f;
    }
    TRY(r->prepare(p,reference!=0));
    r->paint(r->target.Get(),w,h,p,reference!=0);
    TRY(r->chain->Present(0,0));
    r->last=p;r->lastExact=reference!=0;
    return S_OK;
}

// Verification only. Production draws never wait for a GPU query or copy
// pixels to the host. Event completion does not measure monitor scan-out.
API HRESULT tc_gpu_wait(Renderer* r) {
    r->ctx->End(r->fence.Get());
    r->ctx->Flush();
    const auto start=GetTickCount64();
    HRESULT hr;
    while((hr=r->ctx->GetData(r->fence.Get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH))==S_FALSE){
        if(GetTickCount64()-start>5000)return DXGI_ERROR_WAIT_TIMEOUT;
        SwitchToThread();
    }
    return hr;
}
API HRESULT tc_gpu_read(Renderer* r,UINT w,UINT h,uint8_t* dst,UINT len,int viewport) {
    if(!r || !r->exact.view || !dst || !w || !h || w>16384 || h>16384 || size_t(w)*h*4!=len)return E_INVALIDARG;
    D3D11_TEXTURE2D_DESC t{};
    t.Width=w;t.Height=h;t.MipLevels=t.ArraySize=t.SampleDesc.Count=1;
    t.Format=format;t.BindFlags=D3D11_BIND_RENDER_TARGET;
    ComPtr<ID3D11Texture2D> texture,staging;
    ComPtr<ID3D11RenderTargetView> view;
    auto p=r->last;
    if(viewport){
        if(w!=r->width || h!=r->height)return E_INVALIDARG;
        TRY(r->chain->GetBuffer(0,IID_PPV_ARGS(&texture)));
        r->paint(r->target.Get(),w,h,p,r->lastExact);
    }else{
        TRY(r->device->CreateTexture2D(&t,nullptr,&texture));
        TRY(r->device->CreateRenderTargetView(texture.Get(),nullptr,&view));
        p.rect={0,0,float(w),float(h)};p.tone.b=0;p.tone.a=0;
        TRY(r->prepare(p,r->lastExact));
        r->paint(view.Get(),w,h,p,r->lastExact);
    }
    t.Usage=D3D11_USAGE_STAGING;t.CPUAccessFlags=D3D11_CPU_ACCESS_READ;t.BindFlags=0;
    TRY(r->device->CreateTexture2D(&t,nullptr,&staging));
    r->ctx->CopyResource(staging.Get(),texture.Get());
    if(viewport)TRY(r->chain->Present(0,0));
    D3D11_MAPPED_SUBRESOURCE mapped{};
    TRY(r->ctx->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped));
    for(UINT i=0;i<h;++i)std::memcpy(dst+size_t(i)*w*4,static_cast<uint8_t*>(mapped.pData)+size_t(i)*mapped.RowPitch,w*4);
    r->ctx->Unmap(staging.Get(),0);
    return S_OK;
}
