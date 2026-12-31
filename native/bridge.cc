// Windows x64 C ABI for one isolated, serial rtengine 5.13 session.
// The companion build adapter runs the staged processor synchronously.
#include <algorithm>
#include <chrono>
#include <charconv>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <vector>
#include <giomm/init.h>
#include <glibmm/miscutils.h>
#include "rtengine/rtengine.h"
#include "rtengine/rtapp.h"
#include "rtengine/imagesource.h"
#include "rtengine/iimage.h"
#include "rtengine/procparams.h"
#include "rtengine/refreshmap.h"
#include "rtgui/options.h"
#include "rtengine/imagefloat.h"
#include "rtengine/labimage.h"
#include "rtengine/iccstore.h"
#include "rtengine/dcp.h"
#include "rtengine/iccmatrices.h"
#include "rtengine/imagedimensions.h"
#include "preview.h"
#include <immintrin.h>
#include <omp.h>
#include <share.h>
#ifndef NOMINMAX
#define NOMINMAX
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

extern unsigned tc_demosaics;
extern unsigned tc_camera_files;
extern thread_local unsigned tc_mosaic_frames;
// Valid only during the synchronous load on this same thread. The RawImage
// adapter takes an owned copy via rtengine's in-memory fopen overload.
thread_local const char* tc_input_name=nullptr;
thread_local unsigned char* tc_input_bytes=nullptr;
thread_local int tc_input_size=0;
thread_local unsigned tc_input_frames=0;
bool tc_headroom=false;
namespace {
using namespace rtengine;
using namespace rtengine::procparams;

struct InputScope {
    InputScope(const char* path,unsigned char* data,size_t length) {
        tc_input_name=path;
        tc_input_bytes=data;
        tc_input_size=int(length);
    }
    InputScope(const InputScope&)=delete;
    ~InputScope() {tc_input_name=nullptr;tc_input_bytes=nullptr;tc_input_size=0;}
};

// Standalone photos, the WB anchor and non-stack sequences don't have a
// prefetch producer. Avoid page-by-page faults on SMB when the NEF fits.
// Preserve the real name for camera metadata, sidecars and profile lookup.
InitialImage* openInitial(const char* name,bool raw,int* err) {
    auto load=[&]{return InitialImage::load(name,raw,err,nullptr);};
    const auto* mode=std::getenv("TIMECRAFT_RAW_BUFFER");
    if(!raw||tc_input_name||(mode&&!std::strcmp(mode,"0")))return load();
    const auto path=std::filesystem::u8path(name);
    if(_wcsicmp(path.extension().c_str(),L".nef"))return load();
    // MinGW does not classify all UNC paths as absolute drive paths.
    const auto& native=path.native();
    const bool unc=(native.size()>2&&native[0]=='\\'&&native[1]=='\\'&&native[2]!='?'&&native[2]!='.')||
        !_wcsnicmp(native.c_str(),L"\\\\?\\UNC\\",8);
    if(!unc&&(!path.is_absolute()||GetDriveTypeW(path.root_path().c_str())!=DRIVE_REMOTE))return load();
    std::unique_ptr<FILE,decltype(&std::fclose)> file(_wfsopen(path.c_str(),L"rb",_SH_DENYWR),std::fclose);
    if(!file||_fseeki64(file.get(),0,SEEK_END))return load();
    const auto bytes=_ftelli64(file.get());
    if(bytes<=0||bytes>128*1024*1024||_fseeki64(file.get(),0,SEEK_SET))return load();
    std::unique_ptr<unsigned char[]> data(new(std::nothrow) unsigned char[size_t(bytes)]);
    if(!data)return load();
    for(size_t at=0;at<size_t(bytes);){
        const size_t n=std::min<size_t>(1024*1024,size_t(bytes)-at);
        if(std::fread(data.get()+at,1,n,file.get())!=n)return load();
        at+=n;
    }
    InputScope scope(name,data.get(),size_t(bytes));
    return load();
}

// The isolated worker reads these settings before opening a source.
enum class InputProfile { Automatic, Matrix, Embedded, DcpFile, IccFile };
enum class WhiteBalance { Legacy, Camera, Automatic, Manual };

struct RawColorSettings {
    InputProfile profile=InputProfile::Automatic;
    Glib::ustring path;
    WhiteBalance wb=WhiteBalance::Legacy;
    int kelvin=0;
    double green=1.;
    bool highlights=false;
    bool dcpStyle=false;
    uint32_t photoIcc=0;
} colorSettings;

constexpr int invalidColorSettings=27;
constexpr int incompatibleColorSource=28;
constexpr int unavailableInputProfile=29;
constexpr int unavailableWhiteBalance=30;
constexpr uint32_t maxProfileBytes=32u*1024*1024;
using IccProfile=std::unique_ptr<void,decltype(&cmsCloseProfile)>;
using IccTransform=std::unique_ptr<void,decltype(&cmsDeleteTransform)>;

int colorError(int code,const char* message) {
    std::fprintf(stderr,"TimeCraft RAW color: %s\n",message);
    return code;
}

std::string colorEnvironment(const wchar_t* name) {
    const auto* value=_wgetenv(name); // UTF-16 environment inherited at launch.
    return value?std::filesystem::path(value).u8string():std::string{};
}

bool parseColorNumber(const std::string& value,double low,double high,double& result) {
    const char* end=value.data()+value.size();
    auto parsed=std::from_chars(value.data(),end,result,std::chars_format::general);
    return parsed.ec==std::errc{} && parsed.ptr==end &&
        std::isfinite(result) && result>=low && result<=high;
}

int readColorSettings() {
    RawColorSettings next;
    const auto profile=colorEnvironment(L"TC_INPUT_PROFILE");
    if(profile=="matrix")next.profile=InputProfile::Matrix;
    else if(profile=="embedded")next.profile=InputProfile::Embedded;
    else if(profile=="dcp")next.profile=InputProfile::DcpFile;
    else if(profile=="icc")next.profile=InputProfile::IccFile;
    else if(!profile.empty() && profile!="auto")
        return colorError(invalidColorSettings,"Unknown TC_INPUT_PROFILE.");

    next.path=colorEnvironment(L"TC_INPUT_PROFILE_PATH");
    const bool needsPath=next.profile==InputProfile::DcpFile || next.profile==InputProfile::IccFile;
    if(needsPath?!std::filesystem::u8path(next.path.raw()).is_absolute():!next.path.empty())
        return colorError(invalidColorSettings,"DCP and ICC modes require an absolute TC_INPUT_PROFILE_PATH.");

    const auto wb=colorEnvironment(L"TC_RAW_WB");
    if(wb=="camera")next.wb=WhiteBalance::Camera;
    else if(wb=="auto")next.wb=WhiteBalance::Automatic;
    else if(wb=="manual")next.wb=WhiteBalance::Manual;
    else if(!wb.empty())return colorError(invalidColorSettings,"Unknown TC_RAW_WB.");

    const auto kelvin=colorEnvironment(L"TC_RAW_KELVIN");
    const auto tint=colorEnvironment(L"TC_RAW_TINT");
    if(next.wb==WhiteBalance::Manual) {
        double temperature=0.;
        if(!parseColorNumber(kelvin,MINTEMP,MAXTEMP,temperature) ||
            !parseColorNumber(tint,MINGREEN,MAXGREEN,next.green))
            return colorError(invalidColorSettings,"Manual RAW white balance requires valid TC_RAW_KELVIN and TC_RAW_TINT.");
        // Accept the fractional estimate from tc_get_wb_v58 for replay.
        // Both renderers use the staged processor's whole-Kelvin precision.
        next.kelvin=std::lround(temperature);
    } else if(!kelvin.empty() || !tint.empty()){
        return colorError(invalidColorSettings,"TC_RAW_KELVIN and TC_RAW_TINT require manual RAW white balance.");
    }

    const auto highlights=colorEnvironment(L"TC_RAW_HIGHLIGHTS");
    if(highlights=="1")next.highlights=true;
    else if(!highlights.empty() && highlights!="0")
        return colorError(invalidColorSettings,"TC_RAW_HIGHLIGHTS must be 0 or 1.");

    const auto dcpStyle=colorEnvironment(L"TC_DCP_STYLE");
    if(dcpStyle=="1"){
        if(next.profile!=InputProfile::DcpFile)
            return colorError(invalidColorSettings,"TC_DCP_STYLE=1 requires TC_INPUT_PROFILE=dcp.");
        next.dcpStyle=true;
    } else if(!dcpStyle.empty() && dcpStyle!="0"){
        return colorError(invalidColorSettings,"TC_DCP_STYLE must be 0 or 1.");
    }

    const auto photoIcc=colorEnvironment(L"TC_PHOTO_ICC");
    if(photoIcc=="1")next.photoIcc=1;
    else if(photoIcc=="2")next.photoIcc=2;
    else if(!photoIcc.empty() && photoIcc!="0")
        return colorError(invalidColorSettings,"TC_PHOTO_ICC must be 0, 1 or 2.");

    colorSettings=std::move(next);
    return 0;
}

bool isRgbIcc(cmsHPROFILE profile) {
    if(!profile || cmsGetColorSpace(profile)!=cmsSigRgbData)return false;
    const auto pcs=cmsGetPCS(profile);
    return pcs==cmsSigLabData || pcs==cmsSigXYZData;
}

bool usableInputIcc(cmsHPROFILE profile,const ColorManagementParams& params,bool raw) {
    if(!isRgbIcc(profile))return false;
    const auto destination=ICCStore::getInstance()->workingSpace(raw?"ProPhoto":params.workingProfile);
    MyMutex::MyLock lock(*lcmsMutex);
    const auto flags=cmsFLAGS_NOOPTIMIZE | cmsFLAGS_NOCACHE;
    IccTransform rgb(cmsCreateTransform(profile,TYPE_RGB_FLT,destination,TYPE_RGB_FLT,
        INTENT_RELATIVE_COLORIMETRIC,flags),cmsDeleteTransform);
    return bool(rgb);
}

bool supportedProfileFile(const Glib::ustring& path,uint32_t minimumBytes) {
    std::error_code error;
    const auto size=std::filesystem::file_size(std::filesystem::u8path(path.raw()),error);
    return !error && size>=minimumBytes && size<=maxProfileBytes;
}

int selectInputProfile(ImageSource& source,ColorManagementParams& params) {
    const bool raw=source.isRAW();
    const auto mode=colorSettings.profile;
    const auto& path=colorSettings.path;
    if(!raw && (mode==InputProfile::Matrix || mode==InputProfile::DcpFile ||
        colorSettings.wb==WhiteBalance::Automatic || colorSettings.wb==WhiteBalance::Manual ||
        colorSettings.highlights))
        return colorError(incompatibleColorSource,"This color setting requires a RAW source.");

    switch(mode) {
    case InputProfile::Automatic:
        // Match rtengine's existing camera DCP, camera ICC, then matrix fallback.
        return 0;
    case InputProfile::Matrix:
        params.inputProfile="(camera)";
        return 0;
    case InputProfile::Embedded: {
        params.inputProfile="(embedded)";
        if(auto embedded=source.getEmbeddedProfile()) {
            if(usableInputIcc(embedded,params,raw)) {
                // A DNG can carry both an ICC and DCP. RT uses the ICC for the
                // primary conversion, so keep the DCP's exposure offset out.
                params.applyBaselineExposureOffset=false;
                return 0;
            }
            return colorError(unavailableInputProfile,"Embedded ICC cannot convert RGB to the working space.");
        }
        if(raw && DCPStore::isValidDCPFileName(source.getFileName()) &&
            DCPStore::getInstance()->getProfile(source.getFileName()))return 0;
        return colorError(unavailableInputProfile,"Source has no usable embedded ICC or DCP.");
    }
    case InputProfile::DcpFile:
        if(!supportedProfileFile(path,8) || !DCPStore::isValidDCPFileName(path) ||
            std::filesystem::u8path(path.casefold().raw()).extension()!=L".dcp" ||
            !DCPStore::getInstance()->getProfile(path))
            return colorError(unavailableInputProfile,"Selected DCP could not be loaded.");
        params.inputProfile="file:"+path;
        // The technical conversion includes the DCP matrix, illuminant
        // interpolation, calibration hue/sat map and baseline exposure.
        params.toneCurve=colorSettings.dcpStyle;
        params.applyLookTable=colorSettings.dcpStyle;
        return 0;
    case InputProfile::IccFile: {
        if(!supportedProfileFile(path,128))
            return colorError(unavailableInputProfile,"Selected ICC is missing or outside the supported profile size.");
        // Rtengine gives DCP-looking filenames precedence in its RAW decoder.
        if(raw && DCPStore::isValidDCPFileName(path))
            return colorError(unavailableInputProfile,"Use an ICC/ICM filename for a RAW input ICC.");
        params.inputProfile="file:"+path;
        if(!usableInputIcc(ICCStore::getInstance()->getProfile(params.inputProfile),params,raw))
            return colorError(unavailableInputProfile,"Selected ICC cannot convert RGB to the working space.");
        return 0;
    }
    }
    return invalidColorSettings;
}

void configureHotPixels(RAWParams& params) {
    params.hotPixelFilter=true;
    params.hotdeadpix_thresh=100;
}

void configureHighlights(ToneCurveParams& params) {
    params.hrenabled=colorSettings.highlights;
    // Blend estimates clipped channels from channels with remaining detail.
    // It cannot recover information when all channels are saturated.
    if(params.hrenabled)params.method="Blend";
}

bool validWhiteBalance(const ColorTemp& wb) {
    return std::isfinite(wb.getTemp()) && wb.getTemp()>=MINTEMP && wb.getTemp()<=MAXTEMP &&
        std::isfinite(wb.getGreen()) && wb.getGreen()>=MINGREEN && wb.getGreen()<=MAXGREEN;
}

ColorTemp estimateWhiteBalance(ImageSource& source,const WBParams& params) {
    double r=0.,g=0.,b=0.;
    source.getAutoWBMultipliers(r,g,b);
    if(!(r>0. && g>0. && b>0.) || !std::isfinite(r+g+b))return ColorTemp();
    // RGB grey estimates a scene average. Strongly colored illumination or
    // subjects can bias it, especially in night scenes.
    ColorTemp wb;
    wb.update(r,g,b,params.equal,params.observer,params.tempBias);
    return wb;
}

ColorTemp manualWhiteBalance(const WBParams& params) {
    return ColorTemp(colorSettings.kelvin,colorSettings.green,params.equal,"Custom",params.observer);
}

void configurePhotoWhiteBalance(WBParams& params,unsigned legacyKelvin) {
    params.enabled=true;
    params.equal=1.;
    params.green=1.;
    switch(colorSettings.wb) {
    case WhiteBalance::Legacy:
        params.method=legacyKelvin?"Custom":"Camera";
        if(legacyKelvin)params.temperature=legacyKelvin;
        break;
    case WhiteBalance::Camera:
        params.method="Camera";
        break;
    case WhiteBalance::Automatic:
        params.method="autold"; // Same RGB-grey estimator as the linear sequence.
        break;
    case WhiteBalance::Manual:
        params.method="Custom";
        params.temperature=colorSettings.kelvin;
        params.green=colorSettings.green;
        break;
    }
}

// The old LUT cannot model these choices while a slider is moving.
bool useFastBase() {
    return colorSettings.profile==InputProfile::Automatic &&
        colorSettings.wb==WhiteBalance::Legacy && !colorSettings.highlights;
}


IccProfile outputColorProfile(uint32_t preset) {
    if(preset==0)return IccProfile(cmsCreate_sRGBProfile(),cmsCloseProfile);

    const bool adobe=preset==1;
    const cmsCIExyY d65{0.3127,0.3290,1.0};
    const cmsCIExyYTRIPLE adobePrimaries{{0.64,0.33,1.},{0.21,0.71,1.},{0.15,0.06,1.}};
    const cmsCIExyYTRIPLE rommPrimaries{{0.7347,0.2653,1.},{0.1596,0.8404,1.},{0.0366,0.0001,1.}};
    // Adobe RGB (1998) uses gamma 563/256. ROMM RGB uses gamma 1.8
    // with a linear toe below the encoded level 1/32.
    const double rommCurve[]{1.8,1.,0.,1./16.,1./32.};
    std::unique_ptr<cmsToneCurve,decltype(&cmsFreeToneCurve)> curve(
        adobe?cmsBuildGamma(nullptr,563./256.):cmsBuildParametricToneCurve(nullptr,4,rommCurve),
        cmsFreeToneCurve);
    if(!curve)return IccProfile(nullptr,cmsCloseProfile);
    cmsToneCurve* curves[]{curve.get(),curve.get(),curve.get()};
    IccProfile profile(cmsCreateRGBProfile(adobe?&d65:cmsD50_xyY(),
        adobe?&adobePrimaries:&rommPrimaries,curves),cmsCloseProfile);
    if(!profile)return profile;

    const char* name=adobe?"Adobe RGB (1998)":"ProPhoto RGB";
    std::unique_ptr<cmsMLU,decltype(&cmsMLUfree)> description(cmsMLUalloc(nullptr,1),cmsMLUfree);
    if(!description || !cmsMLUsetASCII(description.get(),"en","US",name) ||
        !cmsWriteTag(profile.get(),cmsSigProfileDescriptionTag,description.get()))
        profile.reset();
    return profile;
}

struct Preview final : PreviewImageListener {
    IImage8* image = nullptr;
    bool ready = false;
    void setImage(IImage8* p, double, const CropParams&, const CropGuideParams&) override {
        image = p;
    }
    void delImage(IImage8* p) override {
        if (image == p) image = nullptr;
        delete p;
    }
    void imageReady(const CropParams&, const CropGuideParams&) override {
        ready = true;
    }
} preview;

struct Output {
    uint32_t width, height, loads, demosaics, stage, scale, extra;
};
static_assert(sizeof(Output)==28);

StagedImageProcessor* editor=nullptr;
ImageSource* input=nullptr; // borrowed for the lifetime of editor
const LabImage* photoLab=nullptr; // published only by the synchronous coordinator
ColorManagementParams photoColor;
ColorTemp effectiveWhiteBalance; // published only after a successful render
int longest=0;
bool rawSource=false;
unsigned loads=0;
struct Recipe {
    double ev;
    unsigned kelvin;
    int contrast;
    unsigned edge;
} last{};

// Apply the same output ICC conversion as the RT save path, with LCMS
// writing directly to a 16-bit destination. Only a row of floats per
// worker is needed in addition to the existing Lab and shared output.
bool displayPhoto16(uint16_t* pixels,int width,int height) {
    if(!photoLab || photoLab->W!=width || photoLab->H!=height)return false;
    ProcParams params;
    editor->getParams(&params,true);
    auto profile=ICCStore::getInstance()->getProfile(params.icm.outputProfile);
    std::vector<uint8_t> outputIcc;
    IccProfile target(nullptr,cmsCloseProfile);
    IccProfile lab(nullptr,cmsCloseProfile);
    IccTransform transform(nullptr,cmsDeleteTransform);
    {
        MyMutex::MyLock lock(*lcmsMutex);
        if(colorSettings.photoIcc){
            // Use the same serialized profile as tc_export_icc_v59. Converting
            // from Lab preserves colors outside sRGB until the target ICC.
            auto generated=outputColorProfile(colorSettings.photoIcc);
            cmsUInt32Number size=0;
            if(!generated || !cmsSaveProfileToMem(generated.get(),nullptr,&size) || !size)return false;
            outputIcc.resize(size);
            if(!cmsSaveProfileToMem(generated.get(),outputIcc.data(),&size))return false;
            target.reset(cmsOpenProfileFromMem(outputIcc.data(),size));
            profile=target.get();
        }
        if(!profile)return false;
        lab.reset(cmsCreateLab4Profile(nullptr));
        if(!lab)return false;
        auto flags=cmsFLAGS_NOOPTIMIZE | cmsFLAGS_NOCACHE;
        if(params.icm.outputBPC)flags|=cmsFLAGS_BLACKPOINTCOMPENSATION;
        transform.reset(cmsCreateTransform(lab.get(),TYPE_Lab_FLT,profile,TYPE_RGBA_16,
            params.icm.outputIntent,flags));
    }
    if(!transform)return false;
    const int workers=std::clamp(omp_get_max_threads(),1,6);
    const size_t stride=size_t(width)*3;
    std::vector<float> scratch(stride*workers);
    #pragma omp parallel for schedule(static) num_threads(workers)
    for(int y=0;y<height;y++){
        auto* row=scratch.data()+stride*omp_get_thread_num();
        auto* dest=pixels+size_t(y)*width*4;
        for(int x=0;x<width;x++){
            row[3*x]=photoLab->L[y][x]/327.68f;
            row[3*x+1]=photoLab->a[y][x]/327.68f;
            row[3*x+2]=photoLab->b[y][x]/327.68f;
        }
        cmsDoTransform(transform.get(),row,dest,width);
        for(int x=0;x<width;x++)dest[4*x+3]=65535;
    }
    return true;
}

// Export only on a request for a new source/scale. Reuse the demosaiced
// ImageSource. Keep this pass independent of all three slider positions.
__attribute__((target("f16c")))
void packRow(const Imagefloat& src,int y,int w,uint16_t* dest) {
    const auto scale=_mm_set1_ps(1.f/65535.f);
    for(int x=0;x<w;++x){
        auto rgb=_mm_set_ps(65535.f,src.b(y,x),src.g(y,x),src.r(y,x));
        auto half=_mm_cvtps_ph(_mm_mul_ps(rgb,scale),_MM_FROUND_TO_NEAREST_INT|_MM_FROUND_NO_EXC);
        _mm_storel_epi64(reinterpret_cast<__m128i*>(dest+4*x),half);
    }
}

uint32_t makeBase(uint8_t* bytes,size_t available,int w,int h) {
    const auto len=sizeof(tc::PreviewData)+size_t(w)*h*8;
    if(len>available || w>16384 || h>16384 || !__builtin_cpu_supports("f16c"))return 0;
    ProcParams p;
    editor->getParams(&p,true);
    int tr=getCoarseBitMask(p.coarse);
    int fw=0,fh=0,pw=0,ph=0;
    input->getFullSize(fw,fh,tr);
    PreviewProps pp(0,0,fw,fh,editor->getPreviewScale());
    input->getSize(pp,pw,ph);
    if(pw!=w || ph!=h)return 0;
    auto& data=*new(bytes) tc::PreviewData;
    data.width=w;data.height=h;data.headroom=tc_headroom;data.version=3;
    auto work=ICCStore::getInstance()->workingSpaceMatrix(p.icm.workingProfile);
    data.luminance={float(work[1][0]),float(work[1][1]),float(work[1][2]),0};
    for(int i=0;i<3;++i){
        double v[3]={};
        for(int j=0;j<3;++j)for(int k=0;k<3;++k)v[j]+=sRGB_xyz[i][k]*work[k][j];
        data.toScreen[i]={float(v[0]),float(v[1]),float(v[2]),0};
    }
    auto camera=input->getWB();
    if(camera.getTemp()>=0)camera=camera.convertObserver(p.wb.observer);
    for(int i=0;i<tc::balances;++i) {
        auto wb=i?ColorTemp(2000.+(i-1)*50,1.,1.,"Custom",p.wb.observer):camera;
        double r=1,g=1,b=1;
        if(wb.getTemp()>=0){
            wb.getMultipliers(r,g,b);
            if(rawSource)input->wbMul2Camera(r,g,b);
            else{
                r=1/r;g=1/g;b=1/b;
                double y=.299*r+.587*g+.114*b;
                r/=y;g/=y;b/=y;
            }
        }
        if(!std::isfinite(r+g+b))return 0;
        data.gains[i]={float(r),float(g),float(b),0};
    }

    // Sample rtengine's actual input profile, including the TIFF embedded ICC.
    // A dual-illuminant DCP is approximated at camera WB until the exact pass.
    constexpr int n=tc::grid;
    Imagefloat cube(n*n,n);
    for(int z=0;z<n;z++)for(int y=0;y<n;y++)for(int x=0;x<n;x++){
        int u=y*n+x;
        cube.r(z,u)=x*(65535.f/(n-1));
        cube.g(z,u)=y*(65535.f/(n-1));
        cube.b(z,u)=z*(65535.f/(n-1));
    }
    input->convertColorSpace(&cube,p.icm,camera);
    auto sample=[](const Imagefloat& src,int y,int x){
        return tc::Vec{src.r(y,x)/65535.f,src.g(y,x)/65535.f,src.b(y,x)/65535.f,1};
    };
    for(int z=0;z<n;z++)for(int u=0;u<n*n;u++)data.profile[z*n*n+u]=sample(cube,z,u);

    Imagefloat src(w,h);
    p.toneCurve.clampOOG=false;
    p.toneCurve.hrenabled=false;
    // In RawImageSource a negative temperature selects a different RAW
    // normalization. Use a real baseline WB and relative gains for NEFs.
    if(rawSource){
        auto base=data.gains[0];
        if(camera.getTemp()<0 || base.r<=0 || base.g<=0 || base.b<=0)return 0;
        for(auto& gain:data.gains){
            gain.r/=base.r;gain.g/=base.g;gain.b/=base.b;
        }
    }
    input->getImage(rawSource?camera:ColorTemp(),tr,&src,pp,p.toneCurve,p.raw);
    for(int i=0;i<tc::samples;i++)data.probe[i]=sample(src,((i/64)*2+1)*h/80,((i%64)*2+1)*w/128);
    auto* dest=reinterpret_cast<uint16_t*>(bytes+sizeof(data));
    #pragma omp parallel for schedule(static)
    for(int y=0;y<h;++y)packRow(src,y,w,dest+size_t(y)*w*4);
    return uint32_t(len);
}

// Scale in memory from the nearest higher integer preview level. Full-size
// display always uses an exact RGB -> BGRA copy with no interpolation.
struct Sample { int a,b,t; };
Sample sample(int dst, int in, int out) {
    double x=std::clamp((dst+0.5)*in/out-0.5,0.,double(in-1));
    int a=int(x);
    return {a,std::min(a+1,in-1),int((x-a)*256+0.5)};
}
void display(const unsigned char* rgb,int w,int h,uint8_t* bgra,int width,int height) {
    std::vector<Sample> horizontal(width);
    for(int x=0;x<width;++x) horizontal[x]=sample(x,w,width);
    #pragma omp parallel for schedule(static)
    for(int y=0;y<height;++y){
        auto* dst=bgra+size_t(y)*width*4;
        if(w==width && h==height){
            const auto* row=rgb+size_t(y)*w*3;
            for(int x=0;x<w;++x){
                dst[4*x]=row[3*x+2]; dst[4*x+1]=row[3*x+1];
                dst[4*x+2]=row[3*x]; dst[4*x+3]=255;
            }
            continue;
        }
        const auto s=sample(y,h,height);
        const auto* top=rgb+size_t(s.a)*w*3;
        const auto* bottom=rgb+size_t(s.b)*w*3;
        for(int x=0;x<width;++x){
            const auto p=horizontal[x];
            for(int c=0;c<3;++c) {
                int l=p.a*3+c, r=p.b*3+c;
                int a=top[l]*(256-p.t)+top[r]*p.t;
                int b=bottom[l]*(256-p.t)+bottom[r]*p.t;
                dst[4*x+2-c]=uint8_t((a*(256-s.t)+b*s.t+32768)>>16);
            }
            dst[4*x+3]=255;
        }
    }
}
}

#define API extern "C" __declspec(dllexport)
void tc_set_photo_lab(const rtengine::LabImage* lab) noexcept {
    photoLab=lab;
}

API int tc_start_v5(const char* root,const char* work) noexcept {
    try {
        if (editor || !root || !work) return 1;
        Gio::init();
        if(const int rc=readColorSettings())return rc;
        auto& app=App::get();
        app.setArgv0(root);
        Options::rtdir=work;
        Options::cacheBaseDir=work;
        auto& options=app.mut_options();
        options.prevdemo=PD_Sidecar;
        auto& s=options.rtSettings;
        s.lensfunDbDirectory=Glib::build_filename(root,"share","lensfun");
        s.lensfunDbBundleDirectory=s.lensfunDbDirectory;
        if (rtengine::init(&s,root,work,false)!=0) return 2;
        if (tc_camera_files!=4) return 7;
        return 0;
    } catch(const std::exception& e){std::fprintf(stderr,"%s\n",e.what());return 6;}
      catch(...){return 6;}
}

// Return the white balance actually used. Manual replay accepts both values
// and rounds only the temperature to the nearest Kelvin.
API int tc_get_wb_v58(double* kelvin,double* green) noexcept {
    if(!kelvin || !green)return 1;
    if(!validWhiteBalance(effectiveWhiteBalance))return 24;
    *kelvin=effectiveWhiteBalance.getTemp();
    *green=effectiveWhiteBalance.getGreen();
    return 0;
}

// Return a standalone ICC. The caller first queries the byte count, then
// uses the same returned bytes for both conversion and the output file tag.
API int tc_export_icc_v59(uint32_t preset,uint8_t* destination,uint32_t* size) noexcept {
    try {
        if(!size || preset>2)return 1;
        auto profile=outputColorProfile(preset);
        if(!profile)return 2;
        cmsUInt32Number required=0;
        if(!cmsSaveProfileToMem(profile.get(),nullptr,&required) || !required)return 2;
        if(!destination){
            *size=required;
            return 0;
        }
        if(*size<required){
            *size=required;
            return 3;
        }
        if(!cmsSaveProfileToMem(profile.get(),destination,&required))return 2;
        *size=required;
        return 0;
    } catch(...){return 2;}
}

// Convert RGBA16 in place using the exact RGB profiles supplied by the caller.
// This entry point is independent of rtengine initialization.
API int tc_convert_icc16_v59(uint16_t* rgba,size_t pixelCount,const uint8_t* sourceIcc,
                             uint32_t sourceSize,const uint8_t* targetIcc,uint32_t targetSize) noexcept {
    try {
        if(!rgba || !pixelCount || pixelCount>SIZE_MAX/(4*sizeof(uint16_t)))return 1;
        if(!sourceIcc || sourceSize<128 || sourceSize>maxProfileBytes)return 2;
        if(!targetIcc || targetSize<128 || targetSize>maxProfileBytes)return 3;

        IccProfile source(cmsOpenProfileFromMem(sourceIcc,sourceSize),cmsCloseProfile);
        if(!isRgbIcc(source.get()))return 2;
        IccProfile target(cmsOpenProfileFromMem(targetIcc,targetSize),cmsCloseProfile);
        if(!isRgbIcc(target.get()))return 3;

        // Use LCMS's full-precision pipeline for saturated colors and
        // near-black samples. NOCACHE permits parallel batches.
        const auto flags=cmsFLAGS_COPY_ALPHA | cmsFLAGS_BLACKPOINTCOMPENSATION |
            cmsFLAGS_NOOPTIMIZE | cmsFLAGS_NOCACHE;
        IccTransform transform(cmsCreateTransform(source.get(),TYPE_RGBA_16,target.get(),TYPE_RGBA_16,
            INTENT_RELATIVE_COLORIMETRIC,flags),cmsDeleteTransform);
        if(!transform)return 4;
        if(sourceSize==targetSize && std::memcmp(sourceIcc,targetIcc,sourceSize)==0)return 0;

        // LCMS takes a 32-bit pixel count. Fixed-size batches bound its offsets.
        constexpr size_t batch=size_t(1)<<20;
        const int workers=std::clamp(omp_get_max_threads(),1,6);
        #pragma omp parallel for schedule(static) num_threads(workers) if(pixelCount>batch)
        for(size_t offset=0;offset<pixelCount;offset+=batch){
            const auto count=std::min(pixelCount-offset,batch);
            auto* pixels=rgba+4*offset;
            cmsDoTransform(transform.get(),pixels,pixels,static_cast<cmsUInt32Number>(count));
        }
        return 0;
    } catch(...){return 5;}
}

// The stack worker initializes rtengine once. Return linear sRGB without
// a display tone curve or quantization. Only the landscape route subsamples.
struct LinearInfo {
    int64_t time;
    uint32_t width,height,iso,temperature;
    double shutter,aperture,focal;
};
static_assert(sizeof(LinearInfo)==48);
// One serial decoder per process. Read totals only after the final call.
static uint64_t raw_us[4]{};
API void tc_timing_v7(uint64_t* totals) noexcept {
    std::copy_n(raw_us,4,totals);
}
API unsigned tc_mosaic_count_v78() noexcept { return tc_mosaic_frames; }
API unsigned tc_input_count_v78() noexcept { return tc_input_frames; }
static int linearFrame(const char* path,float* out,size_t capacity,LinearInfo* info,bool landscape,
                       bool automaticRead=true) noexcept {
    try {
        using Clock=std::chrono::steady_clock;
        auto last=Clock::now();
        auto mark=[&](int stage){
            auto next=Clock::now();
            raw_us[stage]+=std::chrono::duration_cast<std::chrono::microseconds>(next-last).count();
            last=next;
        };
        static ColorTemp wb;
        static std::string camera,orientation;
        if(!path || !out || !info || editor)return 1;
        if(colorSettings.dcpStyle)
            return colorError(incompatibleColorSource,"TC_DCP_STYLE=1 is available only for photo rendering.");
        int err=0;
        auto release=[](InitialImage* p){p->decreaseRef();};
        std::unique_ptr<InitialImage,decltype(release)> photo(automaticRead
            ?openInitial(path,true,&err):InitialImage::load(path,true,&err,nullptr),release);
        if(!photo || err)return 100+err;
        mark(0);
        auto* src=photo->getImageSource();
        const auto* meta=src->getMetaData();
        if(!meta || src->getSensorType()!=ST_BAYER)return 21;
        if(!loads){camera=meta->getCamera();orientation=meta->getOrientation();}
        if(camera!=meta->getCamera() || orientation!=meta->getOrientation())return 22;
        ProcParams p;
        if(const int rc=selectInputProfile(*src,p.icm))return rc;
        int tr=getCoarseBitMask(p.coarse),w=0,h=0;
        auto& bayer=p.raw.bayersensor;
        src->setBorder(bayer.border);
        src->getFullSize(w,h,tr);
        if(w<128 || h<128 || w>16384 || h>16384 || size_t(w)*h>64000000)return 23;
        // Keep full sensor processing and a single WB anchor. For a time
        // preview ask rtengine for its linear reduced sampling grid.
        int skip=landscape?(std::max(w,h)+1279)/1280:1;
        PreviewProps pp(0,0,w,h,skip);
        if(landscape){
            static int originalWidth=0,originalHeight=0;
            if(!loads){originalWidth=w;originalHeight=h;}
            if(originalWidth!=w || originalHeight!=h)return 22;
            src->getSize(pp,w,h);
        }
        if(w<1 || h<1 || size_t(w)*h>capacity/3)return 23;
        src->setCurrentFrame(0);
        float r=0,g=0,b=0;
        configureHotPixels(p.raw);
        src->preprocess(p.raw,p.lensProf,p.coarse,r,g,b,false);
        mark(1);
        double limit=bayer.dualDemosaicContrast;
        src->demosaic(p.raw,bayer.dualDemosaicAutoContrast,limit,false);
        mark(2);
        if(!loads){
            switch(colorSettings.wb) {
            case WhiteBalance::Legacy:
            case WhiteBalance::Camera:
                wb=src->getWB().convertObserver(p.wb.observer);
                break;
            case WhiteBalance::Automatic:
                wb=estimateWhiteBalance(*src,p.wb);
                if(!validWhiteBalance(wb))
                    return colorError(unavailableWhiteBalance,"Could not estimate RAW white balance from the anchor frame.");
                break;
            case WhiteBalance::Manual:
                wb=manualWhiteBalance(p.wb);
                break;
            }
        }
        if(!(wb.getTemp()>0))return 24;
        p.toneCurve.clampOOG=false;
        configureHighlights(p.toneCurve);
        Imagefloat image(w,h);
        src->getImage(wb,tr,&image,pp,p.toneCurve,p.raw);
        src->convertColorSpace(&image,p.icm,wb);
        // Like the staged photo, apply the baseline exposure of a selected
        // DCP. The historical automatic path keeps its existing linear gains.
        DCPProfileApplyState dcpState;
        DCPProfile* dcp=nullptr;
        if(p.icm.applyBaselineExposureOffset &&
            (colorSettings.profile==InputProfile::DcpFile || colorSettings.profile==InputProfile::Embedded))
            dcp=src->getDCP(p.icm,dcpState);
        auto work=ICCStore::getInstance()->workingSpaceMatrix(p.icm.workingProfile);
        float m[3][3]={};
        for(int i=0;i<3;i++)for(int j=0;j<3;j++)for(int k=0;k<3;k++)
            m[i][j]+=float(sRGB_xyz[i][k]*work[k][j]/65535.);
        #pragma omp parallel for schedule(static)
        for(int y=0;y<h;y++){
            if(dcp)dcp->step2ApplyTile(&image.r(y,0),&image.g(y,0),&image.b(y,0),w,1,w,dcpState);
            for(int x=0;x<w;x++){
                float* rgb=out+3*(size_t(y)*w+x);
                for(int i=0;i<3;i++)rgb[i]=m[i][0]*image.r(y,x)+m[i][1]*image.g(y,x)+m[i][2]*image.b(y,x);
            }
        }
        *info={meta->getDateTimeAsTS(),unsigned(w),unsigned(h),unsigned(meta->getISOSpeed()),
            unsigned(wb.getTemp()+.5),meta->getShutterSpeed(),meta->getFNumber(),meta->getFocalLen()};
        mark(3);
        effectiveWhiteBalance=wb;
        ++loads;
        return 0;
    }catch(const std::exception& e){std::fprintf(stderr,"%s\n",e.what());return 25;}
    catch(...){return 26;}
}

API int tc_linear_v5(const char* path,float* out,size_t capacity,LinearInfo* info) noexcept {
    return linearFrame(path,out,capacity,info,false);
}
API int tc_linear_buffer_v78(const char* path,float* out,size_t capacity,LinearInfo* info,
                             unsigned char* data,size_t length) noexcept {
    // The batch producer owns all read-ahead decisions, including a deliberate
    // file mapping when memory is tight or the input cannot be staged.
    if(!data&&!length)return linearFrame(path,out,capacity,info,false,false);
    if(!path||!data||!length||length>128u*1024*1024||tc_input_name)return 1;
    InputScope scope(path,data,length);
    return linearFrame(path,out,capacity,info,false);
}
API int tc_landscape_v9(const char* path,float* out,size_t capacity,LinearInfo* info) noexcept {
    return linearFrame(path,out,capacity,info,true);
}

API int tc_open_v3(const char* root,const char* work,const char* source,int raw) noexcept {
    try {
        if(!source)return 1;
        int initResult=tc_start_v5(root,work);
        if(initResult)return initResult;
        int err=0;
        rawSource=raw!=0;
        ++loads;
        auto release=[](InitialImage* p){p->decreaseRef();};
        std::unique_ptr<InitialImage,decltype(release)> initial(openInitial(source,rawSource,&err),release);
        if(!initial || err) return 100+err;
        auto* image=initial->getImageSource();
        if(const int rc=selectInputProfile(*image,photoColor))return rc;
        int w=0,h=0;
        image->getFullSize(w,h,0);
        if(w<1 || h<1 || uint64_t(w)*h>105000000)return 3;
        editor=StagedImageProcessor::create(initial.get());
        if(!editor)return 4;
        initial.release(); // Owned by the staged processor after creation.
        input=image;
        longest=std::max(w,h);
        editor->setPreviewImageListener(&preview);
        editor->setMonitorProfile("",RI_RELATIVE);
        editor->setSoftProofing(false,false);
        return 0;
    } catch(const std::exception& e){ std::fprintf(stderr,"%s\n",e.what()); return 5; }
      catch(...){return 6;}
}

API int tc_render_v3(double ev,uint32_t kelvin,int contrast,uint32_t edge,uint8_t* pixels,
                     size_t capacity,uint32_t wantBase,Output* out) noexcept {
    try {
        if(!editor || !pixels || !out || (edge!=0 && edge!=1024 && edge!=2560) ||
            wantBase>2 || (wantBase==2 && edge!=0))return 10;
        const auto legacyKelvin=colorSettings.wb==WhiteBalance::Legacy?kelvin:0u;
        bool first=last.edge==0 && !preview.image;
        bool resize=first || edge!=last.edge;
        int stage=first?1:resize?2:legacyKelvin!=last.kelvin?3:(ev!=last.ev||contrast!=last.contrast)?4:5;
        if(stage!=5){
            if(colorSettings.profile==InputProfile::DcpFile && !DCPStore::isValidDCPFileName(colorSettings.path))
                return colorError(unavailableInputProfile,"Selected DCP is no longer accessible.");
            if(colorSettings.profile==InputProfile::Embedded && rawSource && !input->getEmbeddedProfile() &&
                !DCPStore::isValidDCPFileName(input->getFileName()))
                return colorError(unavailableInputProfile,"Source's embedded DCP is no longer accessible.");
            photoLab=nullptr;
            if (resize) editor->setPreviewScale(edge==0?1:std::max(1,longest/int(edge)));
            auto* p=editor->beginUpdateParams();
            p->toneCurve.autoexp=false;
            p->toneCurve.histmatching=false;
            p->toneCurve.expcomp=ev;
            p->toneCurve.contrast=contrast;
            configurePhotoWhiteBalance(p->wb,legacyKelvin);
            const auto wbParams=p->wb;
            configureHighlights(p->toneCurve);
            const bool explicitDcp=colorSettings.profile==InputProfile::DcpFile;
            if(explicitDcp){
                // Retain channel headroom through the technical DCP stage,
                // as in the linear worker.
                p->toneCurve.clampOOG=false;
            }
            if(explicitDcp || colorSettings.wb==WhiteBalance::Automatic || colorSettings.wb==WhiteBalance::Manual)
                configureHotPixels(p->raw);
            p->icm.inputProfile=photoColor.inputProfile;
            p->icm.applyBaselineExposureOffset=photoColor.applyBaselineExposureOffset;
            p->icm.applyLookTable=photoColor.applyLookTable;
            p->icm.toneCurve=photoColor.toneCurve;
            p->icm.outputProfile="RTv4_sRGB";
            int change=first?FIRST:resize?COMPR:stage==3?WB:AUTOEXP;
            if(!first && legacyKelvin!=last.kelvin)change|=WB;
            preview.ready=false;
            editor->endUpdateParams(change);
            if(!preview.ready || !preview.image)return 11;
            if(rawSource){
                ColorTemp wb;
                if(colorSettings.wb==WhiteBalance::Automatic){
                    wb=estimateWhiteBalance(*input,wbParams);
                    if(!validWhiteBalance(wb))
                        return colorError(unavailableWhiteBalance,"Could not estimate RAW white balance.");
                } else if(wbParams.method=="Camera"){
                    wb=input->getWB().convertObserver(wbParams.observer);
                } else {
                    wb=ColorTemp(wbParams.temperature,wbParams.green,wbParams.equal,"Custom",wbParams.observer);
                }
                effectiveWhiteBalance=wb;
            }
            last={ev,legacyKelvin,contrast,edge};
        }
        auto* image=preview.image;
        if(!image)return 12;
        MyMutex::MyLock read(image->getMutex());
        int w=image->getWidth(),h=image->getHeight();
        if(w<=0 || h<=0 || !image->getData())return 13;
        // Use the full frame's ratio at every level, not the rounded sampling grid.
        int fw=editor->getFullWidth(),fh=editor->getFullHeight();
        if(fw<=0 || fh<=0 || (!edge && (fw!=w || fh!=h)))return 17;
        if(wantBase==2){
            const size_t bytes=size_t(w)*h*8;
            if(bytes>capacity || bytes>UINT32_MAX)return 14;
            if(!displayPhoto16(reinterpret_cast<uint16_t*>(pixels),w,h))return 18;
            *out={unsigned(w),unsigned(h),loads,rawSource?tc_demosaics:0u,
                unsigned(stage),unsigned(editor->getPreviewScale()),uint32_t(bytes)};
            return 0;
        }
        double ratio=edge?std::min(1.,double(edge)/std::max(fw,fh)):1.;
        int ow=std::max(1,int(std::round(fw*ratio))), oh=std::max(1,int(std::round(fh*ratio)));
        if(size_t(ow)*oh>capacity/4)return 14;
        display(image->getData(),w,h,pixels,ow,oh);
        *out={unsigned(ow),unsigned(oh),loads,rawSource?tc_demosaics:0u,unsigned(stage),unsigned(editor->getPreviewScale()),0};
        if(wantBase && useFastBase()){
            auto used=size_t(ow)*oh*4;
            try{ out->extra=makeBase(pixels+used,capacity-used,w,h); }
            catch(...){ std::fprintf(stderr,"GPU preview unavailable\n"); }
        }
        return 0;
    } catch(const std::exception& e){std::fprintf(stderr,"%s\n",e.what());return 15;}
      catch(...){return 16;}
}

API void tc_close_v3() noexcept {
    try {
        photoLab=nullptr;
        effectiveWhiteBalance=ColorTemp();
        if(editor)StagedImageProcessor::destroy(editor);
        editor=nullptr;
        rtengine::cleanup();
    } catch(...){std::fprintf(stderr,"rtengine cleanup failed\n");}
}
