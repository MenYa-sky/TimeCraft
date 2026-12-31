#pragma once
#include <cstdint>

// TC3 shared frame layout: BGRA8, optional PreviewData, then width*height
// RGBA16F texels in source RGB. Red is the fastest axis in the profile cube.
namespace tc {
constexpr int grid = 33, samples = 64*40, balances = 202;
struct Vec { float r,g,b,a; };
struct PreviewData {
    uint32_t width, height, headroom, version;
    Vec toScreen[3], luminance;
    Vec gains[balances];  // camera, then 2000..12000 K by 50 K
    Vec probe[samples];
    Vec profile[grid*grid*grid];
};
static_assert(sizeof(PreviewData)==(5+balances+samples+grid*grid*grid)*16);
}
